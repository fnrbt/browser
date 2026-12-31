module Browser.FSharpHtmlLayoutBench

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

let private scoreMutableDomRootId (node: MutableDom.DomNode) =
    int64 node.id

let private scoreMutableDomRootChildCount (node: MutableDom.DomNode) =
    int64 node.children.Length

let private scoreMutableDomRootKind (node: MutableDom.DomNode) =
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

let private scoreMutableDomFactoryNextId () =
    let factory = MutableDom.createFactory ()
    int64 factory.nextId

let private scoreMutableDomCreateElementIds () =
    let factory = MutableDom.createFactory ()
    let first = MutableDom.createElement factory "main" []
    let second = MutableDom.createElement factory "section" []
    int64 first.id * 100L + int64 second.id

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

let private scoreMutableQueryFirst selectorWeight selector root =
    match Query.querySelector root selector with
    | Some node -> selectorWeight + int64 node.id * 31L
    | None -> selectorWeight

let private scoreMutableQueryAll selectorWeight selector root =
    let nodes = Query.querySelectorAll root selector
    selectorWeight
    + int64 nodes.Length * 37L
    + (nodes |> List.fold (fun acc node -> acc * 17L + int64 node.id) 0L)

let private scoreMutableQueryTags selectorWeight tag root =
    let nodes = Query.getElementsByTagName root tag
    selectorWeight
    + int64 nodes.Length * 41L
    + (nodes |> List.fold (fun acc node -> acc + int64 node.id * 43L) 0L)

let private scoreMutableQueryClasses selectorWeight className root =
    let nodes = Query.getElementsByClassName root className
    selectorWeight
    + int64 nodes.Length * 47L
    + (nodes |> List.fold (fun acc node -> acc + int64 node.id * 53L) 0L)

let private scoreMutableDomQuery (root: MutableDom.DomNode) =
    scoreMutableQueryFirst 101L "#app" root
    + scoreMutableQueryFirst 103L "main.page > section.card" root
    + scoreMutableQueryFirst 107L "section.card div.thumb[style]" root
    + scoreMutableQueryAll 109L ".tile" root
    + scoreMutableQueryAll 113L "section.grid > div.wide" root
    + scoreMutableQueryAll 127L "section.card div + div" root
    + scoreMutableQueryAll 131L "main :nth-child(2)" root
    + scoreMutableQueryTags 137L "div" root
    + scoreMutableQueryClasses 139L "wide" root
    + match Query.querySelector root ".tile" with
      | Some node ->
          if Query.matches node "div.tile" then 149L else 151L
      | None -> 157L

let private scoreMutableDomQueryFirstOnly (root: MutableDom.DomNode) =
    scoreMutableQueryFirst 101L "#app" root
    + scoreMutableQueryFirst 103L "main.page > section.card" root
    + scoreMutableQueryFirst 107L "section.card div.thumb[style]" root

let private scoreMutableDomQueryAllOnly (root: MutableDom.DomNode) =
    scoreMutableQueryAll 109L ".tile" root
    + scoreMutableQueryAll 113L "section.grid > div.wide" root
    + scoreMutableQueryAll 127L "section.card div + div" root
    + scoreMutableQueryAll 131L "main :nth-child(2)" root

let private scoreMutableDomQueryAllTileOnly (root: MutableDom.DomNode) =
    scoreMutableQueryAll 109L ".tile" root

let private scoreMutableDomQueryAllTileCountOnly (root: MutableDom.DomNode) =
    Query.querySelectorAll root ".tile" |> List.length |> int64

let private scoreMutableDomQueryAllTileIdSumOnly (root: MutableDom.DomNode) =
    Query.querySelectorAll root ".tile" |> List.fold (fun acc node -> acc + int64 node.id) 0L

let private scoreMutableDomQueryAllTileIdFoldOnly (root: MutableDom.DomNode) =
    Query.querySelectorAll root ".tile" |> List.fold (fun acc node -> acc * 17L + int64 node.id) 0L

let private scoreMutableDomQueryAllGridWideOnly (root: MutableDom.DomNode) =
    scoreMutableQueryAll 113L "section.grid > div.wide" root

let private scoreMutableDomQueryAllAdjacentOnly (root: MutableDom.DomNode) =
    scoreMutableQueryAll 127L "section.card div + div" root

let private scoreMutableDomQueryAllNthOnly (root: MutableDom.DomNode) =
    scoreMutableQueryAll 131L "main :nth-child(2)" root

let private scoreMutableDomQueryTagsOnly (root: MutableDom.DomNode) =
    scoreMutableQueryTags 137L "div" root
    + scoreMutableQueryClasses 139L "wide" root

let private scoreMutableDomQueryMatchesOnly (root: MutableDom.DomNode) =
    match Query.querySelector root ".tile" with
    | Some node ->
        int64 node.id * 167L + if Query.matches node "div.tile" then 149L else 151L
    | None -> 157L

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

let rec private scoreBoxDepth remainingDepth (box: IncrementalLayout.MLayoutBox) =
    int64 box.nodeId * 17L
    + int64 box.tag.Length * 31L
    + scaled box.x * 3L
    + scaled box.y * 5L
    + scaled box.width * 7L
    + scaled box.height * 11L
    + (if box.recomputed then 13L else 0L)
    + if remainingDepth <= 0 then int64 box.children.Length * 41L else scoreChildrenDepth (remainingDepth - 1) 1 box.children

and private scoreChildrenDepth remainingDepth index boxes =
    match boxes with
    | [] -> 0L
    | child :: rest ->
        int64 index * 997L + scoreBoxDepth remainingDepth child + scoreChildrenDepth remainingDepth (index + 1) rest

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

let private scoreRootBoxGeometryComponents (box: IncrementalLayout.MLayoutBox) =
    scaled box.x * 1000000000000000L
    + scaled box.y * 1000000000000L
    + scaled box.width * 1000000L
    + scaled box.height

let private scoreBoxGeometryComponents (box: IncrementalLayout.MLayoutBox) =
    scaled box.x * 1000000000000L
    + scaled box.y * 1000000000L
    + scaled box.width * 1000L
    + scaled box.height

let private scoreChildGeometryAt index (box: IncrementalLayout.MLayoutBox) =
    match index, box.children with
    | 0, child :: _ -> scoreBoxGeometryComponents child
    | 1, _ :: child :: _ -> scoreBoxGeometryComponents child
    | _ -> -1L

let private scoreNestedChildCountAt parentIndex (box: IncrementalLayout.MLayoutBox) =
    match parentIndex, box.children with
    | 0, child :: _ -> int64 child.children.Length
    | 1, _ :: child :: _ -> int64 child.children.Length
    | _ -> -1L

let private scoreNestedChildGeometryAt parentIndex childIndex (box: IncrementalLayout.MLayoutBox) =
    match parentIndex, childIndex, box.children with
    | 0, 0, parent :: _ -> scoreChildGeometryAt 0 parent
    | 0, 1, parent :: _ -> scoreChildGeometryAt 1 parent
    | 1, 0, _ :: parent :: _ -> scoreChildGeometryAt 0 parent
    | 1, 1, _ :: parent :: _ -> scoreChildGeometryAt 1 parent
    | _ -> -1L

let private scoreNestedGrandchildCountAt parentIndex childIndex (box: IncrementalLayout.MLayoutBox) =
    match parentIndex, childIndex, box.children with
    | 0, 0, parent :: _ ->
        match parent.children with
        | child :: _ -> int64 child.children.Length
        | _ -> -1L
    | 0, 1, parent :: _ ->
        match parent.children with
        | _ :: child :: _ -> int64 child.children.Length
        | _ -> -1L
    | 1, 0, _ :: parent :: _ ->
        match parent.children with
        | child :: _ -> int64 child.children.Length
        | _ -> -1L
    | 1, 1, _ :: parent :: _ ->
        match parent.children with
        | _ :: child :: _ -> int64 child.children.Length
        | _ -> -1L
    | _ -> -1L

let private scoreNestedGrandchildGeometryAt parentIndex childIndex grandchildIndex (box: IncrementalLayout.MLayoutBox) =
    match parentIndex, childIndex, grandchildIndex, box.children with
    | 1, 0, 0, _ :: parent :: _ ->
        match parent.children with
        | child :: _ -> scoreChildGeometryAt 0 child
        | _ -> -1L
    | 1, 0, 1, _ :: parent :: _ ->
        match parent.children with
        | child :: _ -> scoreChildGeometryAt 1 child
        | _ -> -1L
    | _ -> -1L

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
    | Style.InlineGrid -> 7L
    | Style.Table -> 8L
    | Style.InlineTable -> 9L
    | Style.TableRow -> 10L
    | Style.TableCell -> 11L
    | Style.TableRowGroup -> 12L
    | Style.TableColumn -> 13L
    | Style.TableColumnGroup -> 14L
    | Style.TableCaption -> 15L
    | Style.ListItem -> 16L
    | Style.RunIn -> 17L
    | Style.FlowRoot -> 18L
    | Style.Contents -> 19L
    | Style.DisplayNone -> 20L

let private scoreFloatOption value =
    match value with
    | Some v -> 100000L + scaled v
    | None -> 0L

let rec private scoreCssValue value =
    match value with
    | CssParser.Keyword text ->
        11L + scoreString text * 3L
    | CssParser.Length (amount, unit) ->
        23L + scaled amount * 5L + scoreString unit * 7L
    | CssParser.Color (r, g, b, a) ->
        31L
        + int64 r * 37L
        + int64 g * 41L
        + int64 b * 43L
        + int64 a * 47L
    | CssParser.CurrentColor ->
        53L
    | CssParser.Gradient _ ->
        59L
    | CssParser.Gradients values ->
        61L + int64 values.Length * 67L
    | CssParser.Calc _ ->
        71L
    | CssParser.Unresolved tokens | CssParser.PendingShorthand (_, tokens) ->
        73L + int64 tokens.Length * 79L
    | CssParser.WithUrlBase (_, value) ->
        89L + scoreCssValue value

let private scoreCssValueCase value =
    match value with
    | CssParser.Keyword _ -> 1L
    | CssParser.Length _ -> 9L
    | CssParser.Color _ -> 17L
    | CssParser.CurrentColor -> 25L
    | CssParser.Gradient _ -> 33L
    | CssParser.Gradients _ -> 41L
    | CssParser.Calc _ -> 49L
    | CssParser.Unresolved _ | CssParser.PendingShorthand _ -> 57L

let private scoreCssValueForward value =
    scoreCssValue value

let private scoreCssToken token =
    match token with
    | CssParser.TNumber (value, raw) ->
        1000003L + scaled value * 1009L + scoreString raw * 1019L
    | CssParser.TIdent text ->
        1000033L + scoreString text * 1013L
    | CssParser.TWhitespace ->
        1000037L
    | CssParser.TPercent ->
        1000039L
    | CssParser.TEof ->
        1000081L
    | _ ->
        1000099L

let rec private scoreCssTokens index tokens =
    match tokens with
    | [] -> 0L
    | token :: rest ->
        int64 index * 101L + scoreCssToken token + scoreCssTokens (index + 1) rest

let private scoreTokenize text =
    CssParser.tokenize text |> scoreCssTokens 1

let private scoreSerializedComponents text =
    CssParser.tokenize text
    |> CssParser.parseComponentValues
    |> CssParser.serializeComponentValues
    |> scoreString

let private scoreDirectToken360 () =
    CssParser.TNumber (360.0, "360") |> scoreCssToken

let private scoreDirectSerializedDimension360 () =
    [CssParser.CvDimension (360.0, "360", "px")]
    |> CssParser.serializeComponentValues
    |> scoreString

let private scoreDirectParsedComponent360 () =
    [CssParser.TNumber (360.0, "360"); CssParser.TIdent "px"]
    |> CssParser.parseComponentValues
    |> CssParser.serializeComponentValues
    |> scoreString

let private scoreDirectParsedComponentValue360 () =
    [CssParser.TNumber (360.0, "360"); CssParser.TIdent "px"]
    |> CssParser.parseComponentValues
    |> CssParser.parseValueFromComponents
    |> scoreCssValue

let private scoreDirectParsedComponentValueCalc () =
    [ CssParser.CvFunction(
          "calc",
          [ CssParser.CvPercentage (100.0, "100")
            CssParser.CvWhitespace
            CssParser.CvDelim "-"
            CssParser.CvWhitespace
            CssParser.CvDimension(20.0, "20", "px") ]) ]
    |> CssParser.parseValueFromComponents
    |> scoreCssValue

let private scoreDirectParsedComponentValueLinearGradient () =
    [ CssParser.CvFunction(
          "linear-gradient",
          [ CssParser.CvIdent "to"
            CssParser.CvWhitespace
            CssParser.CvIdent "right"
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "red"
            CssParser.CvWhitespace
            CssParser.CvPercentage (0.0, "0")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "blue"
            CssParser.CvWhitespace
            CssParser.CvPercentage (100.0, "100") ]) ]
    |> CssParser.parseValueFromComponents
    |> scoreCssValue

let private scoreCssSplitRadialGradientParts () =
    int64 (CssParser.splitRadialGradientPartsBenchmarkShape "")

let private scoreCssSplitGradientParts () =
    int64 (CssParser.splitGradientPartsBenchmarkShape "")

let private scoreCssParseColorValueShape () =
    int64 (CssParser.parseColorValueBenchmarkShape "")

let private scoreCssParseRadialGradientShape () =
    int64 (CssParser.parseRadialGradientBenchmarkShape "")

let private scoreCssParseRadialGradientStatusShape () =
    int64 (CssParser.parseRadialGradientStatusBenchmarkShape "")

let private scoreCssParseGradientStopsShape () =
    int64 (CssParser.parseGradientStopsBenchmarkShape "")

let private scoreCssParseGradientStopColorCountShape () =
    int64 (CssParser.parseGradientStopColorCountBenchmarkShape "")

let private scoreCssParseRadialGradientValueShape () =
    int64 (CssParser.parseRadialGradientValueBenchmarkShape "")

let private scoreGradientStop index (stop: CssParser.GradientStop) =
    let r, g, b, a = stop.Color
    int64 index * 101L
    + int64 r * 103L
    + int64 g * 107L
    + int64 b * 109L
    + int64 a * 113L
    + scoreFloatOption stop.Position * 127L
    + scoreFloatOption stop.PositionPx * 131L
    + scoreFloatOption stop.InterpolationHint * 137L

let private scoreGradientStops stops =
    stops
    |> List.mapi (fun index stop -> scoreGradientStop (index + 1) stop)
    |> List.sum

let private scoreRadialExtent extent =
    match extent with
    | CssParser.RadialPx px -> 2L * scaled px
    | CssParser.RadialPct pct -> 2L * scaled pct + 1L

let private scoreGradientValueDetailed value =
    match value with
    | CssParser.LinearGradientValue (angle, stops, repeating) ->
        1009L
        + scaled angle * 1013L
        + scoreGradientStops stops * 1019L
        + (if repeating then 1021L else 0L)
    | CssParser.RadialGradientValue (isCircle, atX, atY, sizeKeyword, radii, stops, repeating) ->
        let radiusScore =
            match radii with
            | None -> 0L
            | Some (x, y) -> 1L + scoreRadialExtent x * 31L + scoreRadialExtent y
        2003L
        + (if isCircle then 20011L else 0L)
        + scaled atX * 2011L
        + scaled atY * 2017L
        + scoreString sizeKeyword * 2027L
        + radiusScore * 2029L
        + scoreGradientStops stops * 2039L
        + (if repeating then 2053L else 0L)
    | CssParser.ConicGradientValue (fromAngle, atX, atY, stops, repeating) ->
        3001L
        + scaled fromAngle * 3011L
        + scaled atX * 3019L
        + scaled atY * 3023L
        + scoreGradientStops stops * 3037L
        + (if repeating then 3041L else 0L)

let private scoreCssGradientValueDetailed value =
    match value with
    | CssParser.Gradient gradient ->
        scoreGradientValueDetailed gradient
    | CssParser.Gradients gradients ->
        gradients
        |> List.mapi (fun index gradient -> int64 (index + 1) * 3079L + scoreGradientValueDetailed gradient)
        |> List.sum
    | other ->
        -scoreCssValue other

let private scoreParsedValueRadialGradientString () =
    CssParser.parseValue "radial-gradient(circle at 25% 75%, red 0%, blue 10rem)"
    |> scoreCssGradientValueDetailed

let private scoreDirectParsedComponentValueRadialPercentGradient () =
    [ CssParser.CvFunction(
          "radial-gradient",
          [ CssParser.CvIdent "circle"
            CssParser.CvWhitespace
            CssParser.CvIdent "at"
            CssParser.CvWhitespace
            CssParser.CvPercentage (25.0, "25")
            CssParser.CvWhitespace
            CssParser.CvPercentage (75.0, "75")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "red"
            CssParser.CvWhitespace
            CssParser.CvPercentage (0.0, "0")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "blue"
            CssParser.CvWhitespace
            CssParser.CvPercentage (100.0, "100") ]) ]
    |> CssParser.parseValueFromComponents
    |> scoreCssGradientValueDetailed

let private scoreDirectParsedComponentValueRadialGradient () =
    [ CssParser.CvFunction(
          "radial-gradient",
          [ CssParser.CvIdent "circle"
            CssParser.CvWhitespace
            CssParser.CvIdent "at"
            CssParser.CvWhitespace
            CssParser.CvPercentage (25.0, "25")
            CssParser.CvWhitespace
            CssParser.CvPercentage (75.0, "75")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "red"
            CssParser.CvWhitespace
            CssParser.CvPercentage (0.0, "0")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "blue"
            CssParser.CvWhitespace
            CssParser.CvDimension (10.0, "10", "rem") ]) ]
    |> CssParser.parseValueFromComponents
    |> scoreCssGradientValueDetailed

let private scoreDirectParsedComponentValueConicGradient () =
    [ CssParser.CvFunction(
          "conic-gradient",
          [ CssParser.CvIdent "from"
            CssParser.CvWhitespace
            CssParser.CvDimension (45.0, "45", "deg")
            CssParser.CvWhitespace
            CssParser.CvIdent "at"
            CssParser.CvWhitespace
            CssParser.CvPercentage (20.0, "20")
            CssParser.CvWhitespace
            CssParser.CvPercentage (80.0, "80")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "red"
            CssParser.CvWhitespace
            CssParser.CvDimension (0.0, "0", "deg")
            CssParser.CvComma
            CssParser.CvWhitespace
            CssParser.CvIdent "blue"
            CssParser.CvWhitespace
            CssParser.CvDimension (270.0, "270", "deg") ]) ]
    |> CssParser.parseValueFromComponents
    |> scoreCssGradientValueDetailed

let private scoreDirectParsedComponentValueRadialConicGradient () =
    let radial = scoreDirectParsedComponentValueRadialGradient ()
    let conic = scoreDirectParsedComponentValueConicGradient ()
    radial * 3L + conic * 5L

let private scoreDirectParsedComponentValueColorFunctions () =
    let rgbModern =
        [ CssParser.CvFunction(
              "rgb",
              [ CssParser.CvNumber (255.0, "255")
                CssParser.CvWhitespace
                CssParser.CvNumber (0.0, "0")
                CssParser.CvWhitespace
                CssParser.CvNumber (128.0, "128")
                CssParser.CvWhitespace
                CssParser.CvDelim "/"
                CssParser.CvWhitespace
                CssParser.CvPercentage (50.0, "50") ]) ]
        |> CssParser.parseValueFromComponents
        |> scoreCssValue
    let rgbaLegacy =
        [ CssParser.CvFunction(
              "rgba",
              [ CssParser.CvNumber (12.0, "12")
                CssParser.CvComma
                CssParser.CvWhitespace
                CssParser.CvNumber (34.0, "34")
                CssParser.CvComma
                CssParser.CvWhitespace
                CssParser.CvNumber (56.0, "56")
                CssParser.CvComma
                CssParser.CvWhitespace
                CssParser.CvNumber (0.25, ".25") ]) ]
        |> CssParser.parseValueFromComponents
        |> scoreCssValue
    let hslModern =
        [ CssParser.CvFunction(
              "hsl",
              [ CssParser.CvDimension (120.0, "120", "deg")
                CssParser.CvWhitespace
                CssParser.CvPercentage (100.0, "100")
                CssParser.CvWhitespace
                CssParser.CvPercentage (25.0, "25")
                CssParser.CvWhitespace
                CssParser.CvDelim "/"
                CssParser.CvWhitespace
                CssParser.CvNumber (0.5, ".5") ]) ]
        |> CssParser.parseValueFromComponents
        |> scoreCssValue
    rgbModern * 3L + rgbaLegacy * 5L + hslModern * 7L

let private scoreDirectRawNumberPreservation () =
    let source = "var(--x, +001.2300e+2px .500% -0.0)"
    let serialized =
        CssParser.tokenize source
        |> CssParser.parseComponentValues
        |> CssParser.serializeComponentValues
    if serialized = source then
        scoreString serialized
    else
        -scoreString serialized

let private scoreSpecificity (a, b, c, d) =
    int64 a * 3L + int64 b * 5L + int64 c * 7L + int64 d * 11L

let private scoreMatchedDecl (decl: Cascade.MatchedDecl) =
    scoreString decl.Property * 13L
    + scoreCssValue decl.Value * 17L
    + scoreSpecificity decl.Specificity * 19L
    + int64 decl.Order * 23L
    + (if decl.Important then 29L else 0L)

let rec private scoreMatchedDecls index decls =
    match decls with
    | [] -> 0L
    | decl :: rest ->
        int64 index * 1009L + scoreMatchedDecl decl + scoreMatchedDecls (index + 1) rest

let rec private scoreMatchedDeclNames index (decls: Cascade.MatchedDecl list) =
    match decls with
    | [] -> 0L
    | decl :: rest ->
        int64 index * 1013L + scoreString decl.Property * 1019L + scoreMatchedDeclNames (index + 1) rest

let private directMatchedDecl : Cascade.MatchedDecl =
    { Property = "width"
      Value = CssParser.Length(360.0, "px")
      Specificity = (0, 0, 0, 1)
      Order = 1
      Important = false
      LayerOrder = -1
      Origin = Cascade.Author }

let private scoreDirectMatchedDeclValue () =
    scoreCssValue directMatchedDecl.Value

let private scoreDirectMatchedDeclFull () =
    scoreMatchedDecl directMatchedDecl

let private directDeclarations : CssParser.Declaration list =
    [
        { Property = "display"; Value = CssParser.Keyword "block"; Important = false }
        { Property = "width"; Value = CssParser.Length(360.0, "px"); Important = false }
    ]

let private scoreMappedMatchedDeclValue () =
    let decls : Cascade.MatchedDecl list =
        directDeclarations
        |> List.mapi (fun (declIdx: int) (decl: CssParser.Declaration) ->
            ({ Property = decl.Property
               Value = decl.Value
               Specificity = (0, 0, 0, 1)
               Order = declIdx
               Important = decl.Important
               LayerOrder = -1
               Origin = Cascade.Author } : Cascade.MatchedDecl))
    match decls |> List.tryItem 1 with
    | Some decl -> scoreCssValue decl.Value
    | None -> -1L

let private scoreIndexedMainRuleDeclValue
    (stylesheet: CssParser.StyleSheet) =
    let indexed = Cascade.indexStylesheet stylesheet
    match Map.tryFind "main" indexed.ByTag with
    | Some (rule :: _) ->
        match rule.Rule.Declarations |> List.tryItem 1 with
        | Some decl -> scoreCssValue decl.Value
        | None -> -1L
    | _ -> -2L

let private scoreIndexedMainRuleDeclValueAfterResizeArray
    (stylesheet: CssParser.StyleSheet) =
    let indexed = Cascade.indexStylesheet stylesheet
    let candidates = ResizeArray<Cascade.IndexedRule>()
    match Map.tryFind "main" indexed.ByTag with
    | Some rules ->
        for rule in rules do
            candidates.Add rule
    | None -> ()
    match candidates |> Seq.toList with
    | rule :: _ ->
        match rule.Rule.Declarations |> List.tryItem 1 with
        | Some decl -> scoreCssValue decl.Value
        | None -> -1L
    | [] -> -2L

let private scoreIndexedMainRuleDeclValueAfterAllocation
    (stylesheet: CssParser.StyleSheet) =
    let indexed = Cascade.indexStylesheet stylesheet
    let noise = CssParser.parse cssFixture |> List.length
    match Map.tryFind "main" indexed.ByTag with
    | Some (rule :: _) ->
        match rule.Rule.Declarations |> List.tryItem 1 with
        | Some decl -> int64 noise + scoreCssValue decl.Value
        | None -> -1L
    | _ -> -2L

let private scoreIndexedStylesheetRuleBuckets
    (stylesheet: CssParser.StyleSheet) =
    let indexed = Cascade.indexStylesheet stylesheet
    let byTagMain =
        match Map.tryFind "main" indexed.ByTag with
        | Some rules -> rules.Length
        | None -> 0
    int64 byTagMain * 1000000L
    + int64 indexed.Universal.Length * 10000L
    + int64 indexed.MediaRules.Length * 100L
    + int64 indexed.OtherRules.Length * 10L
    + int64 indexed.ContainerRules.Length

let private scoreIndexedMainRuleDeclValueAfterSeqCollect
    (stylesheet: CssParser.StyleSheet) =
    let indexed = Cascade.indexStylesheet stylesheet
    let candidates = ResizeArray<Cascade.IndexedRule>()
    match Map.tryFind "main" indexed.ByTag with
    | Some rules ->
        for rule in rules do
            candidates.Add rule
    | None -> ()
    let decls =
        candidates
        |> Seq.collect (fun ir ->
            ir.Rule.Declarations
            |> List.mapi (fun declIdx decl ->
                ({ Property = decl.Property
                   Value = decl.Value
                   Specificity = (0, 0, 0, 1)
                   Order = declIdx
                   Important = decl.Important
                   LayerOrder = -1
                   Origin = Cascade.Author } : Cascade.MatchedDecl)))
        |> Seq.toList
    match decls |> List.tryItem 1 with
    | Some decl -> scoreCssValue decl.Value
    | None -> -1L

let private scoreComputedKey weight key (computed: Map<string, CssParser.Value>) =
    match Map.tryFind key computed with
    | Some value -> weight + scoreCssValue value
    | None -> 0L

let private scoreComputedStyleMap (computed: Map<string, CssParser.Value>) =
    int64 computed.Count * 101L
    + scoreComputedKey 1000003L "display" computed
    + scoreComputedKey 1000033L "width" computed
    + scoreComputedKey 1000037L "height" computed
    + scoreComputedKey 1000039L "padding-top" computed
    + scoreComputedKey 1000081L "padding-right" computed
    + scoreComputedKey 1000099L "padding-bottom" computed
    + scoreComputedKey 1000117L "padding-left" computed
    + scoreComputedKey 1000121L "border-top-width" computed
    + scoreComputedKey 1000133L "border-right-width" computed
    + scoreComputedKey 1000151L "border-bottom-width" computed
    + scoreComputedKey 1000159L "border-left-width" computed
    + scoreComputedKey 1000171L "margin-top" computed
    + scoreComputedKey 1000183L "margin-right" computed
    + scoreComputedKey 1000187L "margin-bottom" computed
    + scoreComputedKey 1000193L "margin-left" computed

let private valueToStyleReadKeys =
    [
        "align-content"; "align-items"; "align-self"; "background"; "background-attachment"
        "background-clip"; "background-color"; "background-image"; "background-origin"
        "background-position"; "background-repeat"; "background-size"; "border-bottom-left-radius"
        "border-bottom-left-radius-y"; "border-bottom-right-radius"; "border-bottom-right-radius-y"
        "border-image"; "border-image-outset"; "border-image-repeat"; "border-image-slice"
        "border-image-source"; "border-image-width"; "border-radius"; "border-radius-y"
        "border-top-left-radius"; "border-top-left-radius-y"; "border-top-right-radius"
        "border-top-right-radius-y"; "box-sizing"; "color"; "column-gap"; "direction"; "display"
        "flex-basis"; "flex-direction"; "flex-grow"; "flex-shrink"; "flex-wrap"; "float"
        "font-family"; "font-size"; "font-style"; "font-weight"; "gap"; "grid-template-columns"
        "grid-template-rows"; "height"; "justify-content"; "justify-items"; "justify-self"
        "letter-spacing"; "line-height"; "margin"; "margin-bottom"; "margin-left"; "margin-right"
        "margin-top"; "max-height"; "max-width"; "min-height"; "min-width"; "order"
        "overflow-wrap"; "padding"; "padding-bottom"; "padding-left"; "padding-right"; "padding-top"
        "position"; "row-gap"; "text-align"; "text-align-last"; "text-decoration"
        "text-decoration-color"; "text-decoration-line"; "text-decoration-style"
        "text-decoration-thickness"; "text-indent"; "text-overflow"; "text-transform"
        "white-space"; "width"; "word-break"; "word-spacing"
    ]

let private scoreValueToStyleKeyLookups (computed: Map<string, CssParser.Value>) =
    let rec loop index keys =
        match keys with
        | [] -> int64 computed.Count * 101L
        | key :: rest ->
            int64 index * 1009L
            + scoreComputedKey (int64 index * 100003L) key computed
            + loop (index + 1) rest
    loop 1 valueToStyleReadKeys

let rec private scoreIndexedRules (index: int) (rules: Cascade.IndexedRule list) =
    match rules with
    | [] -> 0L
    | rule :: rest ->
        int64 index * 257L
        + int64 rule.RuleIndex * 263L
        + int64 rule.Rule.Selectors.Length * 269L
        + int64 rule.Rule.Declarations.Length * 271L
        + scoreIndexedRules (index + 1) rest

let private scoreIndexedBucket key (bucket: Map<string, Cascade.IndexedRule list>) =
    match Map.tryFind key bucket with
    | Some rules -> 100000L + scoreIndexedRules 1 rules
    | None -> 0L

let private scoreIndexedStylesheet iteration =
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheet stylesheet
    int64 stylesheet.Length * 101L
    + int64 indexed.ByTag.Count * 103L
    + int64 indexed.ByClass.Count * 107L
    + int64 indexed.ById.Count * 109L
    + int64 indexed.Universal.Length * 113L
    + int64 indexed.MediaRules.Length * 127L
    + int64 indexed.ContainerRules.Length * 131L
    + int64 indexed.OtherRules.Length * 137L
    + scoreIndexedBucket "main" indexed.ByTag * 139L
    + scoreIndexedBucket "compact" indexed.ByClass * 149L
    + scoreIndexedBucket "card" indexed.ByClass * 151L
    + int64 (iteration % 7) * 157L

let private scoreIndexedMapKeys (bucket: Map<string, Cascade.IndexedRule list>) =
    let mutable score = 0L
    for KeyValue(key, rules) in bucket do
        score <- score + scoreString key * 163L + int64 rules.Length * 167L
    score

let private scoreIndexedStylesheetKeys iteration =
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheet stylesheet
    scoreIndexedMapKeys indexed.ByTag * 173L
    + scoreIndexedMapKeys indexed.ByClass * 179L
    + scoreIndexedMapKeys indexed.ById * 181L
    + int64 indexed.Universal.Length * 191L
    + int64 (iteration % 7) * 193L

let private shallowElementFromMutable (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.TextNode text -> Dom.Text text
    | MutableDom.CommentNode text -> Dom.Comment text
    | MutableDom.ElementNode (tag, attrs, _, _) ->
        Dom.Element(tag, Dom.HTML, Map.toList attrs, [])

let private scoreRootShallowElement (root: MutableDom.DomNode) =
    match shallowElementFromMutable root with
    | Dom.Element (tag, _, attrs, children) ->
        int64 tag.Length * 101L
        + int64 attrs.Length * 103L
        + int64 children.Length * 107L
        + match Map.tryFind "id" (Map.ofList attrs) with
          | Some id -> scoreString id * 109L
          | None -> 0L
        + match Map.tryFind "class" (Map.ofList attrs) with
          | Some cls -> scoreString cls * 113L
          | None -> 0L
    | Dom.Text text ->
        211L + scoreString text
    | Dom.Comment text ->
        307L + scoreString text

let private rootMatchContext (root: MutableDom.DomNode) =
    Some {
        Cascade.Ancestors = []
        Cascade.AncestorSiblingCtxs = []
        Cascade.PrecedingSiblings = []
        Cascade.FollowingSiblings = []
        Cascade.SiblingCtx = None
        Cascade.ChildCount = root.children.Length
        Cascade.IsRoot = true
        Cascade.HasFocusedDescendant = false
        Cascade.ShadowHost = None
        Cascade.AncestorBloom = ValueNone
    }

let private rootUnitsContext viewportWidth viewportHeight : Units.Context =
    { Units.Context.defaults with
        ViewportWidth = viewportWidth
        ViewportHeight = viewportHeight
        ContainingWidth = Some viewportWidth
        ContainingHeight = Some viewportHeight }

let private rootStyleInputs html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let ctx = rootUnitsContext viewportWidth viewportHeight
    root, stylesheet, ctx

let private rootMatchedDecls
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let indexed = Cascade.indexStylesheet stylesheet
    Cascade.matchRulesIndexed
        indexed
        (shallowElementFromMutable root)
        (Some root.interactiveState)
        None
        (rootMatchContext root)
        ctx.ViewportWidth
        ctx.ViewportHeight
        []

let private noOpMatchRulesIndexed
    (_indexed: Cascade.IndexedStylesheet)
    (_elem: Dom.Element)
    (_interactiveState: MutableDom.InteractiveState option)
    (_siblingCtx: Cascade.SiblingContext option)
    (_matchCtx: Cascade.MatchContext option)
    (_viewportWidth: float)
    (_viewportHeight: float)
    (_containers: Cascade.ContainerInfo list)
    : Cascade.MatchedDecl list =
    []

let private htmlAttrLike key elem =
    match Dom.Node.ns elem with
    | Some Dom.HTML ->
        Dom.Node.attrs elem
        |> List.tryPick (fun (k, v) ->
            if k = key || System.String.Equals(k, key, System.StringComparison.OrdinalIgnoreCase) then Some v else None)
    | _ ->
        Dom.Node.attr key elem

let private rootComputedStyleMap
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let indexed = Cascade.indexStylesheet stylesheet
    Cascade.computeElementStyleIndexed
        ctx
        indexed
        (shallowElementFromMutable root)
        Map.empty
        (Some root.interactiveState)
        None
        (rootMatchContext root)
        []

let private scoreRootMatchedDecls
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let decls = rootMatchedDecls root stylesheet ctx
    int64 decls.Length * 100003L + scoreMatchedDecls 1 decls

let private scoreRootComputedStyleMap
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    rootComputedStyleMap root stylesheet ctx |> scoreComputedStyleMap

let private scoreRootValueToStyleKeyLookups
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    rootComputedStyleMap root stylesheet ctx |> scoreValueToStyleKeyLookups

let private scoreStyleParts childCount (style: Style.Style) =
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

let private scoreRootCascadeStyleParts
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let childCount = root.children.Length
    let indexed = Cascade.indexStylesheet stylesheet
    let style, _computed =
        Cascade.computeElementStyleIndexedCached
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            (Cascade.createStyleCache ())
            []
    scoreStyleParts childCount style

let private scoreRootCascadeStylePartsDirect
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let childCount = root.children.Length
    let indexed = Cascade.indexStylesheet stylesheet
    let style, _computed =
        Cascade.computeElementStyleIndexedResolved
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            []
    scoreStyleParts childCount style

let private scoreRootCascadeValueToStyleOnly
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let indexed = Cascade.indexStylesheet stylesheet
    let computed =
        Cascade.computeElementStyleIndexed
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            []
    let _style = Cascade.valueToStyle ctx computed
    int64 root.children.Length * 1009L + int64 computed.Count

let private scoreRootCascadeValueToStyleDisplay
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let indexed = Cascade.indexStylesheet stylesheet
    let computed =
        Cascade.computeElementStyleIndexed
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            []
    let style = Cascade.valueToStyle ctx computed
    displayCode style.Display * 1000L + int64 root.children.Length

let private valueToStyleSubsetKeys group =
    match group with
    | 1 ->
        [
            "display"; "width"; "height"; "padding"; "padding-top"; "padding-right"; "padding-bottom"; "padding-left"
            "margin"; "margin-top"; "margin-right"; "margin-bottom"; "margin-left"; "border-top-width"
            "border-top-style"; "border-top-color"; "border-right-width"; "border-right-style"; "border-right-color"
            "border-bottom-width"; "border-bottom-style"; "border-bottom-color"; "border-left-width"; "border-left-style"
            "border-left-color"; "box-sizing"; "min-width"; "max-width"; "min-height"; "max-height"
        ]
    | 2 ->
        [
            "color"; "font-size"; "font-family"; "font-weight"; "font-style"; "line-height"; "text-align"
            "text-align-last"; "text-indent"; "text-overflow"; "white-space"; "word-break"; "overflow-wrap"
            "text-decoration"; "text-decoration-line"; "text-decoration-style"; "text-decoration-color"
            "text-decoration-thickness"; "text-transform"; "letter-spacing"; "word-spacing"; "direction"
        ]
    | 3 ->
        [
            "background"; "background-color"; "background-image"; "background-size"; "background-position"
            "background-repeat"; "background-clip"; "background-origin"; "background-attachment"; "border-radius"
            "border-radius-y"; "border-top-left-radius"; "border-top-right-radius"; "border-bottom-left-radius"
            "border-bottom-right-radius"; "border-top-left-radius-y"; "border-top-right-radius-y"
            "border-bottom-left-radius-y"; "border-bottom-right-radius-y"; "border-image"; "border-image-source"
            "border-image-slice"; "border-image-width"; "border-image-outset"; "border-image-repeat"
        ]
    | _ ->
        [
            "float"; "position"; "top"; "right"; "bottom"; "left"; "z-index"; "overflow"; "overflow-x"
            "overflow-y"; "opacity"; "cursor"; "caret-color"; "accent-color"; "flex-direction"; "flex-wrap"
            "justify-content"; "align-items"; "align-content"; "align-self"; "gap"; "row-gap"; "column-gap"
            "flex-grow"; "flex-shrink"; "flex-basis"; "order"; "grid-template-columns"; "grid-template-rows"
            "justify-items"; "justify-self"
        ]

let private scoreRootCascadeValueToStyleSubset
    group
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let keys = valueToStyleSubsetKeys group |> Set.ofList
    let computed =
        rootComputedStyleMap root stylesheet ctx
        |> Map.filter (fun key _ -> Set.contains key keys)
    let style = Cascade.valueToStyle ctx computed
    displayCode style.Display * 1000000L
    + scoreFloatOption style.Width * 1000L
    + int64 computed.Count

let private scoreRootCascadeThenTinyValueToStyle
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let computed = rootComputedStyleMap root stylesheet ctx
    let tiny =
        Map.empty
        |> Map.add "display" (CssParser.Keyword "block")
        |> Map.add "width" (CssParser.Length(300.0, "px"))
    let style = Cascade.valueToStyle ctx tiny
    int64 computed.Count * 101L + displayCode style.Display * 1000L + scoreFloatOption style.Width

let private tinyComputedStyleMap =
    Map.empty
    |> Map.add "display" (CssParser.Keyword "block")
    |> Map.add "width" (CssParser.Length(300.0, "px"))

let private scoreTinyValueToStyle (ctx: Units.Context) =
    let style = Cascade.valueToStyle ctx tinyComputedStyleMap
    displayCode style.Display * 1000L + scoreFloatOption style.Width

let private scoreRootCascadeThenTinyWidthOnly
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let computed = rootComputedStyleMap root stylesheet ctx
    int64 computed.Count * 101L + scoreTinyValueToStyle ctx

let private scoreTinyThenRootCascade
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let tinyScore = scoreTinyValueToStyle ctx
    let computed = rootComputedStyleMap root stylesheet ctx
    tinyScore * 100000L + int64 computed.Count

let private scoreRootCascadeTwice
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let first = rootComputedStyleMap root stylesheet ctx
    let second = rootComputedStyleMap root stylesheet ctx
    int64 first.Count * 1009L + int64 second.Count

let rec private tryFindMutableTag tag (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.ElementNode (nodeTag, _, _, _) when nodeTag = tag -> Some node
    | _ ->
        let rec findChild children =
            match children with
            | [] -> None
            | child :: rest ->
                match tryFindMutableTag tag child with
                | Some found -> Some found
                | None -> findChild rest
        findChild node.children

let private scoreMainCascadeStyleParts
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let style, _computed =
            Cascade.computeElementStyleIndexedResolved
                ctx
                indexed
                (shallowElementFromMutable main)
                Map.empty
                (Some main.interactiveState)
                None
                None
                []
        scoreStyleParts main.children.Length style
    | None -> -1L

let private scoreMainMatchedDecls
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let elem = shallowElementFromMutable main
        let decls =
            Cascade.matchRulesIndexed
                indexed
                elem
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        scoreRootShallowElement main * 1000000000L
        + int64 decls.Length * 100003L
        + scoreMatchedDecls 1 decls
    | None -> -1L

let private scoreMainMatchedDeclNames
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        int64 decls.Length * 100003L + scoreMatchedDeclNames 1 decls
    | None -> -1L

let private scoreMainMatchedDeclCount
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        Cascade.matchRulesIndexed
            indexed
            (shallowElementFromMutable main)
            (Some main.interactiveState)
            None
            None
            ctx.ViewportWidth
            ctx.ViewportHeight
            []
        |> List.length
        |> int64
    | None -> -1L

let private scoreMainMatchedDeclNameAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        match decls |> List.tryItem slot with
        | Some decl -> scoreString decl.Property
        | None -> -1L
    | None -> -1L

let private mainMatchedDeclAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context)
    : Cascade.MatchedDecl option =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        Cascade.matchRulesIndexed
            indexed
            (shallowElementFromMutable main)
            (Some main.interactiveState)
            None
            None
            ctx.ViewportWidth
            ctx.ViewportHeight
            []
        |> List.tryItem slot
    | None -> None

let private scoreMainMatchedDeclValueAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        match decls |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -1L
    | None -> -1L

let private scoreMainMatchedDeclValueStringAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        match decls |> List.tryItem slot with
        | Some decl -> Cascade.valueToString decl.Value |> scoreString
        | None -> -1L
    | None -> -1L

let private scoreMainRuleDeclValueAfterSelectorMatchAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (_ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let elem = shallowElementFromMutable main
        let indexed = Cascade.indexStylesheet stylesheet
        let candidates = ResizeArray<Cascade.IndexedRule>()
        match Map.tryFind "main" indexed.ByTag with
        | Some rules ->
            for rule in rules do
                candidates.Add rule
        | None -> ()
        let collectRuleDecls (rule: CssParser.Rule) =
            let matched = rule.Selectors |> List.tryFind (Cascade.matches elem (Some main.interactiveState) None None)
            match matched with
            | Some selector ->
                let spec = Cascade.specificity selector
                rule.Declarations
                |> List.mapi (fun declIdx decl ->
                    ({ Property = decl.Property
                       Value = decl.Value
                       Specificity = spec
                       Order = declIdx
                       Important = decl.Important
                       LayerOrder = -1
                       Origin = Cascade.Author } : Cascade.MatchedDecl))
            | None -> []
        let decls =
            candidates
            |> Seq.collect (fun ir -> collectRuleDecls ir.Rule)
            |> Seq.toList
        match decls |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -1L
    | None -> -2L

let private scoreMainRuleDeclValueAfterSelectorMatchAppendAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (_ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let elem = shallowElementFromMutable main
        let indexed = Cascade.indexStylesheet stylesheet
        let candidates = ResizeArray<Cascade.IndexedRule>()
        match Map.tryFind "main" indexed.ByTag with
        | Some rules ->
            for rule in rules do
                candidates.Add rule
        | None -> ()
        let collectRuleDecls (rule: CssParser.Rule) =
            let matched = rule.Selectors |> List.tryFind (Cascade.matches elem (Some main.interactiveState) None None)
            match matched with
            | Some selector ->
                let spec = Cascade.specificity selector
                rule.Declarations
                |> List.mapi (fun declIdx decl ->
                    ({ Property = decl.Property
                       Value = decl.Value
                       Specificity = spec
                       Order = declIdx
                       Important = decl.Important
                       LayerOrder = -1
                       Origin = Cascade.Author } : Cascade.MatchedDecl))
            | None -> []
        let normalDecls =
            candidates
            |> Seq.collect (fun ir -> collectRuleDecls ir.Rule)
            |> Seq.toList
        let groupedDecls : Cascade.MatchedDecl list = []
        let containerDecls : Cascade.MatchedDecl list = []
        let decls = normalDecls @ groupedDecls @ containerDecls
        match decls |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -1L
    | None -> -2L

let private scoreMainMatchedDeclValueCaseAt
    slot
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        match decls |> List.tryItem slot with
        | Some decl -> scoreCssValueCase decl.Value
        | None -> -1L
    | None -> -1L

let private scoreMainMatchedDeclOrderPack
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let slotOrder slot =
        match mainMatchedDeclAt slot root stylesheet ctx with
        | Some decl -> int64 decl.Order
        | None -> -1L
    slotOrder 0 * 100000000L
    + slotOrder 1 * 1000000L
    + slotOrder 2 * 10000L
    + slotOrder 3 * 100L
    + slotOrder 4

let private scoreMainMatchedDeclSpecificityPack
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let slotSpecificity slot =
        match mainMatchedDeclAt slot root stylesheet ctx with
        | Some decl -> scoreSpecificity decl.Specificity
        | None -> -1L
    slotSpecificity 0 * 100000000L
    + slotSpecificity 1 * 1000000L
    + slotSpecificity 2 * 10000L
    + slotSpecificity 3 * 100L
    + slotSpecificity 4

let private scoreMainMatchedDeclNamePack
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let slotScore slot =
        let score = scoreMainMatchedDeclNameAt slot root stylesheet ctx
        if score < 0L then 0L else score
    scoreMainMatchedDeclCount root stylesheet ctx * 100000000000000000L
    + slotScore 0 * 100000000000000L
    + slotScore 1 * 100000000000L
    + slotScore 2 * 100000000L
    + slotScore 3 * 100000L
    + slotScore 4 * 100L
    + (slotScore 5 % 100L)
    + (slotScore 6 % 10L)
    + (slotScore 7 % 10L)

let private scoreMainComputedStyleMap
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        Cascade.computeElementStyleIndexed
            ctx
            indexed
            (shallowElementFromMutable main)
            Map.empty
            (Some main.interactiveState)
            None
            None
            []
        |> scoreComputedStyleMap
    | None -> -1L

let private scoreMainComputedLengthParts resolveValues
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let computed =
            Cascade.computeElementStyleIndexed
                ctx
                indexed
                (shallowElementFromMutable main)
                Map.empty
                (Some main.interactiveState)
                None
                None
                []
        let scoreKey weight key =
            match Map.tryFind key computed with
            | Some value ->
                let value = if resolveValues then Cascade.resolveVar computed value else value
                weight * (scoreCssValue value + 1L)
            | None -> 0L
        int64 computed.Count * 101L
        + scoreKey 1009L "width"
        + scoreKey 1013L "padding-top"
        + scoreKey 1019L "padding-right"
        + scoreKey 1021L "margin-top"
        + scoreKey 1031L "border-top-width"
        + scoreKey 1033L "border-top-style"
    | None -> -1L

let private scoreMainCascadedLengthParts
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        let cascaded = Cascade.cascade decls
        let scoreKey weight key =
            match Map.tryFind key cascaded with
            | Some value -> weight * (scoreCssValue value + 1L)
            | None -> 0L
        int64 cascaded.Count * 101L
        + scoreKey 1009L "width"
        + scoreKey 1013L "padding-top"
        + scoreKey 1019L "padding-right"
        + scoreKey 1021L "margin-top"
        + scoreKey 1031L "border-top-width"
        + scoreKey 1033L "border-top-style"
    | None -> -1L

let private scoreMainCascadedLengthPresence
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        let cascaded = Cascade.cascade decls
        let bit index key =
            match Map.tryFind key cascaded with
            | Some (CssParser.Length _) -> 1L <<< index
            | Some (CssParser.Keyword _) -> 1L <<< (index + 8)
            | Some _ -> 1L <<< (index + 16)
            | None -> 0L
        int64 cascaded.Count * 1000000L
        + bit 0 "width"
        + bit 1 "padding-top"
        + bit 2 "padding-right"
        + bit 3 "margin-top"
        + bit 4 "border-top-width"
        + bit 5 "border-top-style"
    | None -> -1L

let private runHtmlLayoutMainCompactLengthPack html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    match tryFindMutableTag "main" root with
    | Some main ->
        let indexed = Cascade.indexStylesheet stylesheet
        let decls =
            Cascade.matchRulesIndexed
                indexed
                (shallowElementFromMutable main)
                (Some main.interactiveState)
                None
                None
                ctx.ViewportWidth
                ctx.ViewportHeight
                []
        let cascaded = Cascade.cascade decls
        let lengthPart key =
            match Map.tryFind key cascaded with
            | Some (CssParser.Length (amount, _)) -> scaled amount
            | _ -> -1L
        int64 decls.Length * 1000000000000000L
        + int64 cascaded.Count * 1000000000000L
        + lengthPart "width" * 100000000L
        + lengthPart "padding-top" * 10000L
        + lengthPart "padding-right"
    | None -> -1L

let private scoreRootCascadeStyleCacheTryOnly
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let indexed = Cascade.indexStylesheet stylesheet
    let computed =
        Cascade.computeElementStyleIndexed
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            []
    let cache = Cascade.createStyleCache ()
    match cache.Cache.TryGetValue(Cascade.internStyleKey ctx computed) with
    | true, (_, style) -> scoreStyleParts root.children.Length style + 17L
    | false, _ -> int64 root.children.Length * 1009L + 23L

let private scoreRootCascadeStyleCacheSetOnly
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let childCount = root.children.Length
    let indexed = Cascade.indexStylesheet stylesheet
    let computed =
        Cascade.computeElementStyleIndexed
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            []
    let style = Cascade.valueToStyle ctx computed
    let cache = Cascade.createStyleCache ()
    cache.Cache.[Cascade.internStyleKey ctx computed] <- (computed, style)
    scoreStyleParts childCount style

let private runHtmlLayoutRootStyleParts html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeStyleParts root stylesheet ctx

let private runHtmlLayoutRootStylePartsDirect html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeStylePartsDirect root stylesheet ctx

let private runHtmlLayoutRootValueToStyleOnly html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeValueToStyleOnly root stylesheet ctx

let private runHtmlLayoutRootValueToStyleDisplay html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeValueToStyleDisplay root stylesheet ctx

let private runHtmlLayoutRootValueToStyleSubset group html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeValueToStyleSubset group root stylesheet ctx

let private runHtmlLayoutRootCascadeThenTinyValueToStyle html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeThenTinyValueToStyle root stylesheet ctx

let private runHtmlLayoutTinyValueToStyle html viewportWidth viewportHeight =
    let _root, _stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreTinyValueToStyle ctx

let private runHtmlLayoutRootCascadeThenTinyWidthOnly html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeThenTinyWidthOnly root stylesheet ctx

let private runHtmlLayoutTinyThenRootCascade html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreTinyThenRootCascade root stylesheet ctx

let private runHtmlLayoutRootCascadeTwice html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeTwice root stylesheet ctx

let private runHtmlLayoutTinyValueToStyleWithCascadeBranch iteration html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    if iteration < 0 then
        scoreRootComputedStyleMap root stylesheet ctx
    else
        scoreTinyValueToStyle ctx

let private runHtmlLayoutRootCascadeWithTinyStyleBranch iteration html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    if iteration < 0 then
        scoreTinyValueToStyle ctx
    else
        scoreRootComputedStyleMap root stylesheet ctx

let private runHtmlLayoutMainStyleParts html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainCascadeStyleParts root stylesheet ctx

let private runHtmlLayoutMainMatchedDecls html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDecls root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclNames html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclNames root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclCount html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclCount root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclNameAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclNameAt slot root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclNamePack html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclNamePack root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclValueAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclValueAt slot root stylesheet ctx

let private runHtmlLayoutMainRootInputIndexedValueAt slot html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    rootMatchedDecls root stylesheet ctx |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueBeforeMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let elem = shallowElementFromMutable root
    let interactiveState = Some root.interactiveState
    let matchCtx = rootMatchContext root
    let setupSalt =
        int64 indexed.UaRuleCount
        + int64 indexed.UserRuleCount
        + int64 indexed.MediaRules.Length
        + int64 indexed.OtherRules.Length
        + int64 indexed.ContainerRules.Length
        + (if Dom.Node.tagName elem = "" then 1L else 0L)
        + (match interactiveState with Some _ -> 0L | None -> 1L)
        + (match matchCtx with Some _ -> 0L | None -> 1L)
        + (if ctx.ViewportWidth < 0.0 || ctx.ViewportHeight < 0.0 then 1L else 0L)
    let valueScore =
        match stylesheet with
        | CssParser.NormalRule rule :: _ ->
            match rule.Declarations |> List.tryItem slot with
            | Some decl -> scoreCssValue decl.Value
            | None -> -int64 slot
        | _ ->
            -100L
    valueScore + setupSalt

let private runHtmlLayoutMainRootInputIndexedValueAfterEmptyMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let emptyIndexed =
        { indexed with
            ById = Map.empty
            ByClass = Map.empty
            ByTag = Map.empty
            Universal = []
            MediaRules = []
            ContainerRules = []
            OtherRules = [] }
    Cascade.matchRulesIndexed
        emptyIndexed
        (shallowElementFromMutable root)
        (Some root.interactiveState)
        None
        (rootMatchContext root)
        ctx.ViewportWidth
        ctx.ViewportHeight
        []
    |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainSlotAfterEmptyMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let emptyIndexed =
        { indexed with
            ById = Map.empty
            ByClass = Map.empty
            ByTag = Map.empty
            Universal = []
            MediaRules = []
            ContainerRules = []
            OtherRules = [] }
    Cascade.matchRulesIndexed
        emptyIndexed
        (shallowElementFromMutable root)
        (Some root.interactiveState)
        None
        (rootMatchContext root)
        ctx.ViewportWidth
        ctx.ViewportHeight
        []
    |> ignore
    ignore stylesheet
    int64 slot

let private runHtmlLayoutMainSecondDeclAfterEmptyMatchAt html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let emptyIndexed =
        { indexed with
            ById = Map.empty
            ByClass = Map.empty
            ByTag = Map.empty
            Universal = []
            MediaRules = []
            ContainerRules = []
            OtherRules = [] }
    Cascade.matchRulesIndexed
        emptyIndexed
        (shallowElementFromMutable root)
        (Some root.interactiveState)
        None
        (rootMatchContext root)
        ctx.ViewportWidth
        ctx.ViewportHeight
        []
    |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterMatchClosureAllocAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let matcher = Cascade.matchRulesIndexed
    ignore matcher
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterMatchPropertyAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let matcher = Cascade.matchRulesIndexed
    ignore matcher
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreString second.Property
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterMatchPropertyAndValueAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let matcher = Cascade.matchRulesIndexed
    ignore matcher
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreString second.Property * 1000003L + scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterMediaEnvAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    Cascade.getMediaEnvironment () |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterSupportsDisplayAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    Cascade.evaluateSupportsCondition "(display: block)" |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclAfterSupportsBorderAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    Cascade.evaluateSupportsCondition "(border-style: solid)" |> ignore
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclValueCaseAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreCssValueCase second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclPatternPropertyAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ -> scoreString second.Property
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclTryItemPropertyAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem 1 with
        | Some second -> scoreString second.Property
        | None -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclPatternPropertyAndValueAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            scoreString second.Property * 1000003L + scoreCssValue second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclPatternValueThenPropertyAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            let valueScore = scoreCssValue second.Value
            valueScore * 1000003L + scoreString second.Property
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclPatternCaptureValueThenPropertyAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            let value = second.Value
            scoreString second.Property * 1000003L + scoreCssValue value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclValueCaseThenScoreAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            let value = second.Value
            scoreCssValueCase value * 1000003L + scoreCssValue value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclScoreThenScoreAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            let value = second.Value
            scoreCssValue value * 1000003L + scoreCssValue value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclForwardScoreAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations with
        | _ :: second :: _ ->
            scoreCssValueForward second.Value
        | _ -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainSecondDeclTryItemPropertyAndValueAt html viewportWidth viewportHeight =
    let _root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem 1 with
        | Some second ->
            scoreString second.Property * 1000003L + scoreCssValue second.Value
        | None -> -1L
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterNoOpMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let emptyIndexed =
        { indexed with
            ById = Map.empty
            ByClass = Map.empty
            ByTag = Map.empty
            Universal = []
            MediaRules = []
            ContainerRules = []
            OtherRules = [] }
    let noOpCount =
        noOpMatchRulesIndexed
            emptyIndexed
            (shallowElementFromMutable root)
            (Some root.interactiveState)
            None
            (rootMatchContext root)
            ctx.ViewportWidth
            ctx.ViewportHeight
            []
        |> List.length
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + int64 noOpCount
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterAttrProbeAt slot html viewportWidth viewportHeight =
    let root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let elem = shallowElementFromMutable root
    let salt =
        (match htmlAttrLike "id" elem with Some value -> int64 value.Length | None -> 0L)
        + (match htmlAttrLike "class" elem with Some value -> int64 value.Length | None -> 0L)
        + int64 (Dom.Node.tagName elem).Length
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + salt
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterBucketProbeAt slot html viewportWidth viewportHeight =
    let root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let emptyIndexed =
        { indexed with
            ById = Map.empty
            ByClass = Map.empty
            ByTag = Map.empty
            Universal = []
            MediaRules = []
            ContainerRules = []
            OtherRules = [] }
    let elem = shallowElementFromMutable root
    let elemId = htmlAttrLike "id" elem
    let elemClasses =
        htmlAttrLike "class" elem
        |> Option.map (fun s -> s.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
        |> Option.defaultValue []
    let elemTag = Dom.Node.tagName elem
    let seen = System.Collections.Generic.HashSet<int>()
    let candidates = ResizeArray<Cascade.IndexedRule>()
    match elemId with
    | Some id ->
        match Map.tryFind id emptyIndexed.ById with
        | Some rules ->
            for r in rules do
                if seen.Add(r.RuleIndex) then candidates.Add(r)
        | None -> ()
    | None -> ()
    for cls in elemClasses do
        match Map.tryFind cls emptyIndexed.ByClass with
        | Some rules ->
            for r in rules do
                if seen.Add(r.RuleIndex) then candidates.Add(r)
        | None -> ()
    match Map.tryFind elemTag emptyIndexed.ByTag with
    | Some rules ->
        for r in rules do
            if seen.Add(r.RuleIndex) then candidates.Add(r)
    | None -> ()
    for r in emptyIndexed.Universal do
        if seen.Add(r.RuleIndex) then candidates.Add(r)
    let salt = int64 candidates.Count + int64 seen.Count + int64 elemClasses.Length
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + salt
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterEmptySeqCollectProbeAt slot html viewportWidth viewportHeight =
    let root, stylesheet, _ctx = rootStyleInputs html viewportWidth viewportHeight
    let elem = shallowElementFromMutable root
    let candidates = ResizeArray<Cascade.IndexedRule>()
    let collectRuleDecls origin orderBase (rule: CssParser.Rule) =
        let matched = rule.Selectors |> List.tryFind (Cascade.matches elem (Some root.interactiveState) None (rootMatchContext root))
        match matched with
        | Some selector ->
            let spec = Cascade.specificity selector
            rule.Declarations
            |> List.mapi (fun declIdx decl ->
                ({ Property = decl.Property
                   Value = decl.Value
                   Specificity = spec
                   Order = orderBase + declIdx
                   Important = decl.Important
                   LayerOrder = -1
                   Origin = origin } : Cascade.MatchedDecl))
        | None -> []
    let normalDecls =
        candidates
        |> Seq.collect (fun ir -> collectRuleDecls Cascade.Author (ir.RuleIndex * 100000) ir.Rule)
        |> Seq.toList
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + int64 normalDecls.Length
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterLayeredProbeAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let elem = shallowElementFromMutable root
    let collectRuleDecls origin orderBase (rule: CssParser.Rule) =
        let matched = rule.Selectors |> List.tryFind (Cascade.matches elem (Some root.interactiveState) None (rootMatchContext root))
        match matched with
        | Some selector ->
            let spec = Cascade.specificity selector
            rule.Declarations
            |> List.mapi (fun declIdx decl ->
                ({ Property = decl.Property
                   Value = decl.Value
                   Specificity = spec
                   Order = orderBase + declIdx
                   Important = decl.Important
                   LayerOrder = -1
                   Origin = origin } : Cascade.MatchedDecl))
        | None -> []
    let groupedDecls =
        Cascade.collectLayeredIndexedDeclsForDiagnostics
            ctx.ViewportWidth
            ctx.ViewportHeight
            collectRuleDecls
            (indexed.MediaRules @ indexed.OtherRules |> List.take 0)
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + int64 groupedDecls.Length
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainRootInputIndexedValueAfterLayeredConstProbeAt slot html viewportWidth viewportHeight =
    let _root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    let indexed = Cascade.indexStylesheet stylesheet
    let groupedDecls =
        Cascade.collectLayeredIndexedDeclsForDiagnostics
            ctx.ViewportWidth
            ctx.ViewportHeight
            (fun _origin _orderBase _rule -> [])
            (indexed.MediaRules @ indexed.OtherRules |> List.take 0)
    match stylesheet with
    | CssParser.NormalRule rule :: _ ->
        match rule.Declarations |> List.tryItem slot with
        | Some decl -> scoreCssValue decl.Value + int64 groupedDecls.Length
        | None -> -int64 slot
    | _ ->
        -100L

let private runHtmlLayoutMainMatchedDeclValueStringAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclValueStringAt slot root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclValueCaseAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclValueCaseAt slot root stylesheet ctx

let private runHtmlLayoutMainRuleDeclValueAfterSelectorMatchAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainRuleDeclValueAfterSelectorMatchAt slot root stylesheet ctx

let private runHtmlLayoutMainRuleDeclValueAfterSelectorMatchAppendAt slot html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainRuleDeclValueAfterSelectorMatchAppendAt slot root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclOrderPack html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclOrderPack root stylesheet ctx

let private runHtmlLayoutMainMatchedDeclSpecificityPack html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainMatchedDeclSpecificityPack root stylesheet ctx

let private runHtmlLayoutMainComputedMap html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainComputedStyleMap root stylesheet ctx

let private runHtmlLayoutMainComputedLengthParts html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainComputedLengthParts false root stylesheet ctx

let private runHtmlLayoutMainResolvedLengthParts html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainComputedLengthParts true root stylesheet ctx

let private runHtmlLayoutMainCascadedLengthParts html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainCascadedLengthParts root stylesheet ctx

let private runHtmlLayoutMainCascadedLengthPresence html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreMainCascadedLengthPresence root stylesheet ctx

let private runHtmlLayoutRootStyleCacheTryOnly html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeStyleCacheTryOnly root stylesheet ctx

let private runHtmlLayoutRootStyleCacheSetOnly html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootCascadeStyleCacheSetOnly root stylesheet ctx

let private runHtmlLayoutRootMatchedDecls html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootMatchedDecls root stylesheet ctx

let private runHtmlLayoutRootComputedStyleMap html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootComputedStyleMap root stylesheet ctx

let private runHtmlLayoutRootValueToStyleKeyLookups html viewportWidth viewportHeight =
    let root, stylesheet, ctx = rootStyleInputs html viewportWidth viewportHeight
    scoreRootValueToStyleKeyLookups root stylesheet ctx

let private runHtmlLayoutRootElement html =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    scoreRootShallowElement root

let private parsedDomForIteration iteration =
    let html = if iteration % 2 = 0 then htmlA else htmlB
    HtmlParser.parse html

let private mutableDomForIteration iteration =
    let parsed = parsedDomForIteration iteration
    let factory = MutableDom.createFactory ()
    MutableDom.fromDomNode factory parsed

let private scoreMutableDomFirstGrandchildDirectChildIdPack (root: MutableDom.DomNode) =
    match root.children with
    | _ :: secondRootChild :: _ ->
        match secondRootChild.children with
        | firstChild :: _ ->
            match firstChild.children with
            | firstGrandchild :: _ ->
                let childIdAt index =
                    match index, firstGrandchild.children with
                    | 0, child :: _ -> int64 child.id
                    | 1, _ :: child :: _ -> int64 child.id
                    | 2, _ :: _ :: child :: _ -> int64 child.id
                    | _ -> 0L
                int64 firstChild.id * 1000000000000000L
                + int64 firstGrandchild.id * 1000000000000L
                + childIdAt 0 * 1000000000L
                + childIdAt 1 * 1000000L
                + childIdAt 2 * 1000L
                + int64 firstGrandchild.children.Length
            | [] ->
                0L
        | [] ->
            0L
    | _ ->
        0L

let private scoreStylesheet iteration =
    let stylesheet = CssParser.parse cssFixture
    int64 stylesheet.Length * 101L + int64 (iteration % 7) * 17L

let rec private scoreSelector selector =
    match selector with
    | CssParser.Element tag ->
        101L + scoreString tag * 3L
    | CssParser.Class cls ->
        103L + scoreString cls * 5L
    | CssParser.Id id ->
        107L + scoreString id * 7L
    | CssParser.Universal ->
        109L
    | CssParser.Attribute (name, _, value) ->
        113L + scoreString name * 11L + scoreAttributeValueOption value * 13L
    | CssParser.WithPseudoClass (baseSelector, _) ->
        127L + scoreSelector baseSelector * 17L
    | CssParser.WithPseudoElement (baseSelector, _) ->
        131L + scoreSelector baseSelector * 19L
    | CssParser.WithAttribute (baseSelector, name, _, value) ->
        137L + scoreSelector baseSelector * 23L + scoreString name * 29L + scoreAttributeValueOption value * 31L
    | CssParser.Compound (left, right) ->
        139L + scoreSelector left * 37L + scoreSelector right * 41L
    | CssParser.Combined (left, _, right) ->
        149L + scoreSelector left * 43L + scoreSelector right * 47L

and private scoreAttributeValueOption value =
    match value with
    | Some (text, caseInsensitive) ->
        151L + scoreString text + if caseInsensitive then 157L else 0L
    | None -> 0L

and private scoreStringOption (value: string option) =
    match value with
    | Some text -> 163L + scoreString text
    | None -> 0L

and private scoreImportLayer (value: CssParser.ImportLayer option) =
    match value with
    | Some (CssParser.NamedImportLayer name) -> 167L + scoreString name
    | Some CssParser.AnonymousImportLayer -> 173L
    | None -> 0L

let rec private scoreSelectorList index selectors =
    match selectors with
    | [] -> 0L
    | selector :: rest ->
        int64 index * 157L + scoreSelector selector + scoreSelectorList (index + 1) rest

let rec private scoreStringList index values =
    match values with
    | [] -> 0L
    | value :: rest ->
        int64 index * 167L + scoreString value + scoreStringList (index + 1) rest

let private scoreDeclaration (decl: CssParser.Declaration) =
    scoreString decl.Property * 163L
    + scoreCssValue decl.Value * 167L
    + (if decl.Important then 173L else 0L)

let rec private scoreDeclarationList index declarations =
    match declarations with
    | [] -> 0L
    | decl :: rest ->
        int64 index * 179L + scoreDeclaration decl + scoreDeclarationList (index + 1) rest

let private scoreCssRule (rule: CssParser.Rule) =
    int64 rule.Selectors.Length * 181L
    + int64 rule.Declarations.Length * 191L
    + scoreSelectorList 1 rule.Selectors * 193L
    + scoreDeclarationList 1 rule.Declarations * 197L

let rec private scoreStylesheetDetailsList index items =
    match items with
    | [] -> 0L
    | item :: rest ->
        let itemScore =
            match item with
            | CssParser.NormalRule rule -> 211L + scoreCssRule rule
            | CssParser.MediaRule rule -> 223L + int64 rule.Items.Length
            | CssParser.ContainerRule rule -> 227L + int64 rule.Items.Length
            | CssParser.SupportsRule rule -> 229L + int64 rule.Items.Length
            | CssParser.LayerRule rule -> 233L + int64 rule.Items.Length
            | CssParser.LayerStatement names -> 237L + scoreStringList 1 names
            | CssParser.KeyframesRule rule -> 239L + scoreString rule.Name
            | CssParser.FontFaceRule rule -> 241L + int64 rule.Declarations.Length
            | CssParser.ImportRule rule ->
                251L + scoreString rule.Url + scoreImportLayer rule.Layer + scoreStringOption rule.MediaQuery
            | CssParser.PageRule rule -> 257L + scoreStringOption rule.Selector
            | CssParser.PropertyRule rule -> 263L + scoreString rule.Name
            | CssParser.ScopeRule rule ->
                269L + scoreStringOption rule.Root + scoreStringOption rule.Limit + int64 rule.Items.Length
            | CssParser.NestedSelectorRule (selectorText, declarations) ->
                271L + scoreString selectorText + int64 declarations.Length
        int64 index * 277L + itemScore + scoreStylesheetDetailsList (index + 1) rest

let private scoreStylesheetDetails iteration =
    let stylesheet = CssParser.parse cssFixture
    scoreStylesheetDetailsList 1 stylesheet + int64 (iteration % 7) * 281L

let private scoreCssFirstSelector iteration =
    let baseScore =
        match CssParser.parse cssFixture with
        | CssParser.NormalRule rule :: _ ->
            match rule.Selectors with
            | CssParser.Element tag :: _ -> 1009L + scoreString tag * 101L
            | CssParser.Class cls :: _ -> 1013L + scoreString cls * 103L
            | CssParser.Id id :: _ -> 1019L + scoreString id * 107L
            | _ -> 1021L
        | _ ->
            0L
    baseScore + int64 (iteration % 7) * 109L

let rec private scoreCssDeclarationNames (index: int) (declarations: CssParser.Declaration list) =
    match declarations with
    | [] -> 0L
    | decl :: rest ->
        int64 index * 1103L + scoreString decl.Property * 1109L + scoreCssDeclarationNames (index + 1) rest

let private scoreCssFirstDeclarationNames iteration =
    let baseScore =
        match CssParser.parse cssFixture with
        | CssParser.NormalRule rule :: _ ->
            int64 rule.Declarations.Length * 1117L
            + scoreCssDeclarationNames 1 rule.Declarations
        | _ ->
            0L
    baseScore + int64 (iteration % 7) * 1123L

let rec private tryDeclarationAt index declarations =
    match declarations with
    | [] -> None
    | decl :: rest ->
        if index = 0 then Some decl
        else tryDeclarationAt (index - 1) rest

let private scoreCssFirstDeclarationValueAt declIndex iteration =
    let baseScore =
        match CssParser.parse cssFixture with
        | CssParser.NormalRule rule :: _ ->
            match tryDeclarationAt declIndex rule.Declarations with
            | Some decl ->
                int64 (declIndex + 1) * 1301L
                + scoreString decl.Property * 1303L
                + scoreCssValue decl.Value * 1307L
            | None ->
                19L
        | _ ->
            0L
    baseScore + int64 (iteration % 7) * 1319L

let private runHtmlLayoutWithStylesheet stylesheet html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    scoreBox layoutBox
    + int64 stats.layoutsComputed * 101L
    + int64 stats.cacheHits * 103L

let private runHtmlLayout html viewportWidth viewportHeight =
    runHtmlLayoutWithStylesheet (CssParser.parse cssFixture) html viewportWidth viewportHeight

let private runHtmlLayoutWithUa html viewportWidth viewportHeight =
    runHtmlLayoutWithStylesheet (CssParser.parse (UserAgentCss.css + "\n" + cssFixture)) html viewportWidth viewportHeight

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
            (IncrementalLayout.emptyLayoutCache ())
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    let identity = scoreRootBoxIdentity layoutBox
    let geometry = scoreRootBoxGeometry layoutBox
    let childrenAndStats = scoreRootBoxChildrenAndStats layoutBox stats
    identity * 1000000000000L + geometry * 1000000L + childrenAndStats

let private runHtmlLayoutRootGeometry html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    scoreRootBoxGeometry layoutBox

let private runHtmlLayoutRootGeometryComponents html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    scoreRootBoxGeometryComponents layoutBox

let private runHtmlLayoutRootUnoptimizedGeometryComponents html viewportWidth viewportHeight =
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
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutRoot
            root
            viewportWidth
            viewportHeight
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
    scoreRootBoxGeometryComponents layoutBox

let private runHtmlLayoutFlowGeometryComponents html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreRootBoxGeometryComponents layoutBox

let private runHtmlLayoutFlowChildrenSummary html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    int64 layoutBox.children.Length * 1000000000000000L
    + scoreChildGeometryAt 0 layoutBox * 1000000L
    + scoreChildGeometryAt 1 layoutBox

let private runHtmlLayoutFlowFirstChildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreChildGeometryAt 0 layoutBox

let private runHtmlLayoutFlowSecondChildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreChildGeometryAt 1 layoutBox

let private runHtmlLayoutFlowSecondChildChildCount html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedChildCountAt 1 layoutBox

let private runHtmlLayoutFlowSecondChildFirstGrandchildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedChildGeometryAt 1 0 layoutBox

let private runHtmlLayoutFlowSecondChildGrandchildSummary html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedChildCountAt 1 layoutBox * 1000000000000L
    + scoreNestedChildGeometryAt 1 0 layoutBox

let private runHtmlLayoutFlowSecondChildFirstGrandchildChildCount html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedGrandchildCountAt 1 0 layoutBox

let private runHtmlLayoutFlowSecondChildFirstGrandchildFirstChildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedGrandchildGeometryAt 1 0 0 layoutBox

let private runHtmlLayoutFlowSecondChildFirstGrandchildSecondChildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedGrandchildGeometryAt 1 0 1 layoutBox

let private runHtmlLayoutFlowSecondChildSecondGrandchildGeometry html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    scoreNestedChildGeometryAt 1 1 layoutBox

let private runHtmlLayoutFlowThenAbsGeometryComponents html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    let rootContainingBlock = IncrementalLayout.ContainingBlock.viewport viewportWidth viewportHeight
    let positionedBox = IncrementalLayout.positionAbsoluteElements layoutBox rootContainingBlock 0.0 0.0 viewportWidth viewportHeight
    let finalBox = { positionedBox with height = max positionedBox.height viewportHeight }
    scoreRootBoxGeometryComponents finalBox

let private runHtmlLayoutViewportGeometryParams viewportWidth viewportHeight =
    scaled viewportWidth * 1000000L + scaled viewportHeight

let private runFloatPipelineMinMaxProbe () =
    let rawWidth = 388.0
    let maxW = System.Double.MaxValue
    let minW = 0.0
    scaled (rawWidth |> min maxW |> max minW)

let private runBlockAutoWidthProbe () =
    let style = Style.Style.defaults
    let padding = style.BoxModel.Padding
    let border = style.BoxModel.Border
    let borderH = border.Left.Width + border.Right.Width
    let margin = style.BoxModel.Margin
    let availWidth = 420.0
    let contentWidth = 183.0
    let rawWidth =
        match style.Width with
        | Some w ->
            match style.BoxModel.BoxSizing with
            | BoxModel.ContentBox -> w + padding.Left + padding.Right + borderH
            | BoxModel.BorderBox -> w
        | None ->
            let shrinkToFitMode = availWidth > 50000.0
            let isOutOfFlow = style.Position = Style.Absolute || style.Position = Style.Fixed
            let isFloated = style.Float <> Style.FloatNone
            match style.WidthKeyword with
            | Some Style.MaxContent | Some Style.MinContent -> contentWidth
            | Some Style.FitContent -> min contentWidth availWidth
            | None ->
                match style.Display with
                | Style.Block when not shrinkToFitMode && not isOutOfFlow && not isFloated ->
                    availWidth - margin.Left - margin.Right
                | _ -> min contentWidth availWidth
    let width =
        let minW =
            match style.BoxModel.MinWidth with
            | Some w ->
                match style.BoxModel.BoxSizing with
                | BoxModel.ContentBox -> w + padding.Left + padding.Right + borderH
                | BoxModel.BorderBox -> w
            | None -> 0.0
        let maxW =
            match style.BoxModel.MaxWidth with
            | Some w ->
                match style.BoxModel.BoxSizing with
                | BoxModel.ContentBox -> w + padding.Left + padding.Right + borderH
                | BoxModel.BorderBox -> w
            | None -> System.Double.MaxValue
        rawWidth |> min maxW |> max minW
    scaled width

let private runStyleDefaultsMarginProbe () =
    let style = Style.Style.defaults
    let boxModel = style.BoxModel
    let margin = boxModel.Margin
    scaled margin.Top * 1000000000L
    + scaled margin.Right * 1000000L
    + scaled margin.Bottom * 1000L
    + scaled margin.Left

let private scoreSides (sides: BoxModel.Sides<float>) =
    scaled sides.Top * 1000000000L
    + scaled sides.Right * 1000000L
    + scaled sides.Bottom * 1000L
    + scaled sides.Left

let private runSidesZeroProbe () =
    let sides = BoxModel.Sides.zero
    scoreSides sides

let private runBoxModelDefaultsMarginProbe () =
    let boxModel = BoxModel.BoxModel.defaults
    let margin = boxModel.Margin
    scoreSides margin

let private runStyleDefaultsBranchProbe () =
    let style = Style.Style.defaults
    (if style.Width.IsNone then 1L else 0L) * 100000L
    + (if style.WidthKeyword.IsNone then 1L else 0L) * 10000L
    + (if style.Display = Style.Block then 1L else 0L) * 1000L
    + (if style.Position = Style.Static then 1L else 0L) * 100L
    + (if style.Float = Style.FloatNone then 1L else 0L) * 10L
    + (if style.BoxModel.MaxWidth.IsNone then 1L else 0L)

let private runBlockAutoRawWidthProbe () =
    let style = Style.Style.defaults
    let margin = style.BoxModel.Margin
    let availWidth = 420.0
    let contentWidth = 183.0
    let rawWidth =
        let shrinkToFitMode = availWidth > 50000.0
        let isOutOfFlow = style.Position = Style.Absolute || style.Position = Style.Fixed
        let isFloated = style.Float <> Style.FloatNone
        match style.Display with
        | Style.Block when not shrinkToFitMode && not isOutOfFlow && not isFloated ->
            availWidth - margin.Left - margin.Right
        | _ -> min contentWidth availWidth
    scaled rawWidth

let private runMLayoutBoxGeometryRecordProbe () =
    let box: IncrementalLayout.MLayoutBox =
        {
            nodeId = 1
            tag = "main"
            text = None
            attrs = Map.empty
            computed = Map.empty
            style = Style.Style.defaults
            x = 0.0
            y = 0.0
            width = 420.0
            height = 640.0
            children = []
            recomputed = true
            textPaint = IncrementalLayout.NoText
        }
    scoreRootBoxGeometryComponents box

let private mLayoutBoxLeaf nodeId : IncrementalLayout.MLayoutBox =
    {
        nodeId = nodeId
        tag = "div"
        text = None
        attrs = Map.empty
        computed = Map.empty
        style = Style.Style.defaults
        x = 0.0
        y = 0.0
        width = 10.0
        height = 5.0
        children = []
        recomputed = true
        textPaint = IncrementalLayout.NoText
    }

let private runMLayoutBoxPositionedChildrenRecordUpdateProbe () =
    let childList = [mLayoutBoxLeaf 6; mLayoutBoxLeaf 7]
    let positionedItems = ResizeArray<IncrementalLayout.MLayoutBox>()
    let mutable y = 3.0
    for child in childList do
        let positioned = { child with x = 2.0; y = y }
        positionedItems.Add(positioned)
        y <- y + child.height
    let parent =
        {
            mLayoutBoxLeaf 5 with
                children = positionedItems |> List.ofSeq
        }
    match parent.children with
    | first :: second :: _ ->
        int64 parent.nodeId * 1000000000000L
        + int64 first.nodeId * 1000000000L
        + int64 second.nodeId * 1000000L
        + scaled first.x * 1000L
        + scaled second.y
    | first :: _ ->
        int64 parent.nodeId * 1000000000000L
        + int64 first.nodeId * 1000000000L
    | [] ->
        0L

let private runHtmlLayoutFirstChildShallow html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | [] -> 0L
    | child :: _ -> scoreRootBoxShallow child

let private runHtmlLayoutDirectChildrenShallow html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    let rec loop index boxes =
        match boxes with
        | [] -> 0L
        | child :: rest ->
            int64 index * 997L + scoreRootBoxShallow child + loop (index + 1) rest
    loop 1 layoutBox.children

let private runHtmlLayoutOptimizedChildDepthDeltaPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    let childDelta child =
        scoreBoxDepth 1 child - scoreRootBoxShallow child
    match layoutBox.children with
    | first :: second :: _ ->
        childDelta first * 1000000L + childDelta second
    | first :: _ ->
        childDelta first * 1000000L - 1L
    | [] ->
        -1L

let private runHtmlLayoutOptimizedSecondChildGrandchildScorePack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | _ :: second :: _ ->
        let firstScore, secondScore =
            match second.children with
            | first :: second :: _ -> scoreBoxDepth 0 first, scoreBoxDepth 0 second
            | first :: _ -> scoreBoxDepth 0 first, 0L
            | [] -> 0L, 0L
        int64 second.children.Length * 1000000000000L
        + firstScore * 1000000L
        + secondScore
    | _ ->
        -1L

let private runHtmlLayoutOptimizedChildShallowDepthScorePack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | first :: second :: _ ->
        scoreRootBoxShallow first * 1000000000000L
        + scoreRootBoxShallow second * 1000000L
        + scoreBoxDepth 1 second
    | first :: _ ->
        scoreRootBoxShallow first * 1000000000000L - 1L
    | [] ->
        -1L

let private runHtmlLayoutDepth depth html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    scoreBoxDepth depth layoutBox
    + int64 stats.layoutsComputed * 101L
    + int64 stats.cacheHits * 103L

type private DepthFrontierIdentity =
    { NodeTotal: int64
      IndexSum: int64
      NodeIdSum: int64
      TagLengthSum: int64
      ChildCountSum: int64
      RecomputedCount: int64 }

let private emptyDepthFrontierIdentity =
    { NodeTotal = 0L
      IndexSum = 0L
      NodeIdSum = 0L
      TagLengthSum = 0L
      ChildCountSum = 0L
      RecomputedCount = 0L }

let private addDepthFrontierIdentity left right =
    { NodeTotal = left.NodeTotal + right.NodeTotal
      IndexSum = left.IndexSum + right.IndexSum
      NodeIdSum = left.NodeIdSum + right.NodeIdSum
      TagLengthSum = left.TagLengthSum + right.TagLengthSum
      ChildCountSum = left.ChildCountSum + right.ChildCountSum
      RecomputedCount = left.RecomputedCount + right.RecomputedCount }

let rec private collectDepthFrontierIdentity remainingDepth (box: IncrementalLayout.MLayoutBox) =
    if remainingDepth <= 0 then
        collectDepthFrontierChildrenIdentity 1 box.children
    else
        collectDepthFrontierDescendantsIdentity (remainingDepth - 1) box.children

and private collectDepthFrontierDescendantsIdentity remainingDepth boxes =
    match boxes with
    | [] -> emptyDepthFrontierIdentity
    | child :: rest ->
        addDepthFrontierIdentity
            (collectDepthFrontierIdentity remainingDepth child)
            (collectDepthFrontierDescendantsIdentity remainingDepth rest)

and private collectDepthFrontierChildrenIdentity index boxes =
    match boxes with
    | [] -> emptyDepthFrontierIdentity
    | child :: rest ->
        let current =
            { NodeTotal = 1L
              IndexSum = int64 index
              NodeIdSum = int64 child.nodeId
              TagLengthSum = int64 child.tag.Length
              ChildCountSum = int64 child.children.Length
              RecomputedCount = if child.recomputed then 1L else 0L }
        addDepthFrontierIdentity current (collectDepthFrontierChildrenIdentity (index + 1) rest)

let private packDepthFrontierIdentity summary =
    summary.NodeTotal * 1000000000000000L
    + summary.IndexSum * 1000000000000L
    + summary.NodeIdSum * 1000000000L
    + summary.TagLengthSum * 1000000L
    + summary.ChildCountSum * 1000L
    + summary.RecomputedCount

let private runHtmlLayoutDepth4FrontierIdentityPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    collectDepthFrontierIdentity 3 layoutBox |> packDepthFrontierIdentity

let rec private collectDepthFrontierNodeIdPack remainingDepth (box: IncrementalLayout.MLayoutBox) =
    if remainingDepth <= 0 then
        collectDepthFrontierChildrenNodeIdPack 0 box.children
    else
        collectDepthFrontierDescendantsNodeIdPack (remainingDepth - 1) box.children

and private collectDepthFrontierDescendantsNodeIdPack remainingDepth boxes =
    match boxes with
    | [] -> 0L
    | child :: rest ->
        collectDepthFrontierNodeIdPack remainingDepth child
        + collectDepthFrontierDescendantsNodeIdPack remainingDepth rest

and private collectDepthFrontierChildrenNodeIdPack slot boxes =
    match boxes with
    | [] -> 0L
    | child :: rest ->
        let weight =
            if slot = 0 then 1000000000L
            elif slot = 1 then 1000000L
            elif slot = 2 then 1000L
            else 1L
        int64 child.nodeId * weight + collectDepthFrontierChildrenNodeIdPack (slot + 1) rest

let private runHtmlLayoutDepth4FrontierNodeIdPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    collectDepthFrontierNodeIdPack 3 layoutBox

let private runHtmlLayoutDepth4FrontierRootChildNodeIdPairPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | first :: second :: _ ->
        (collectDepthFrontierNodeIdPack 2 first / 1000000L) * 1000000L
        + (collectDepthFrontierNodeIdPack 2 second / 1000000L)
    | first :: _ ->
        (collectDepthFrontierNodeIdPack 2 first / 1000000L) * 1000000L
    | [] ->
        0L

let private runHtmlLayoutDepth4FrontierSecondRootChildSplitPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | _ :: second :: _ ->
        match second.children with
        | firstChild :: secondChild :: thirdChild :: _ ->
            (collectDepthFrontierNodeIdPack 1 firstChild / 1000000L) * 1000000000000L
            + (collectDepthFrontierNodeIdPack 1 secondChild / 1000000L) * 1000000L
            + (collectDepthFrontierNodeIdPack 1 thirdChild / 1000000L)
        | firstChild :: secondChild :: _ ->
            (collectDepthFrontierNodeIdPack 1 firstChild / 1000000L) * 1000000000000L
            + (collectDepthFrontierNodeIdPack 1 secondChild / 1000000L) * 1000000L
        | firstChild :: _ ->
            (collectDepthFrontierNodeIdPack 1 firstChild / 1000000L) * 1000000000000L
        | [] ->
            0L
    | _ ->
        0L

let private runHtmlLayoutDepth4FrontierSecondRootFirstChildSplitPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | _ :: second :: _ ->
        match second.children with
        | firstChild :: _ ->
            match firstChild.children with
            | firstGrandchild :: secondGrandchild :: thirdGrandchild :: _ ->
                (collectDepthFrontierNodeIdPack 0 firstGrandchild / 1000000L) * 1000000000000L
                + (collectDepthFrontierNodeIdPack 0 secondGrandchild / 1000000L) * 1000000L
                + (collectDepthFrontierNodeIdPack 0 thirdGrandchild / 1000000L)
            | firstGrandchild :: secondGrandchild :: _ ->
                (collectDepthFrontierNodeIdPack 0 firstGrandchild / 1000000L) * 1000000000000L
                + (collectDepthFrontierNodeIdPack 0 secondGrandchild / 1000000L) * 1000000L
            | firstGrandchild :: _ ->
                (collectDepthFrontierNodeIdPack 0 firstGrandchild / 1000000L) * 1000000000000L
            | [] ->
                0L
        | [] ->
            0L
    | _ ->
        0L

let private runHtmlLayoutDepth4FrontierSecondRootFirstChildDirectChildIdPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | _ :: secondRootChild :: _ ->
        match secondRootChild.children with
        | firstChild :: _ ->
            match firstChild.children with
            | _ :: secondGrandchild :: _ ->
                let childIdAt index =
                    match index, secondGrandchild.children with
                    | 0, child :: _ -> int64 child.nodeId
                    | 1, _ :: child :: _ -> int64 child.nodeId
                    | 2, _ :: _ :: child :: _ -> int64 child.nodeId
                    | _ -> 0L
                int64 firstChild.nodeId * 1000000000000000L
                + int64 secondGrandchild.nodeId * 1000000000000L
                + childIdAt 0 * 1000000000L
                + childIdAt 1 * 1000000L
                + childIdAt 2 * 1000L
                + int64 secondGrandchild.children.Length
            | _ ->
                0L
        | [] ->
            0L
    | _ ->
        0L

let private runHtmlLayoutDepth4FrontierSecondRootFirstChildFirstGrandchildDirectChildIdPack html viewportWidth viewportHeight =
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
            (IncrementalLayout.emptyLayoutCache ())
            stats
    match layoutBox.children with
    | _ :: secondRootChild :: _ ->
        match secondRootChild.children with
        | firstChild :: _ ->
            match firstChild.children with
            | firstGrandchild :: _ ->
                let childIdAt index =
                    match index, firstGrandchild.children with
                    | 0, child :: _ -> int64 child.nodeId
                    | 1, _ :: child :: _ -> int64 child.nodeId
                    | 2, _ :: _ :: child :: _ -> int64 child.nodeId
                    | _ -> 0L
                int64 firstChild.nodeId * 1000000000000000L
                + int64 firstGrandchild.nodeId * 1000000000000L
                + childIdAt 0 * 1000000000L
                + childIdAt 1 * 1000000L
                + childIdAt 2 * 1000L
                + int64 firstGrandchild.children.Length
            | [] ->
                0L
        | [] ->
            0L
    | _ ->
        0L

let private runHtmlLayoutFlowSecondRootFirstChildFirstGrandchildDirectChildIdPack html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache = Cascade.createStyleCache ()
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let layoutBox, _layoutCache =
        IncrementalLayout.layoutIncremental
            root
            viewportWidth
            Map.empty
            stylesheet
            ctx
            (IncrementalLayout.emptyLayoutCache ())
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    match layoutBox.children with
    | _ :: secondRootChild :: _ ->
        match secondRootChild.children with
        | firstChild :: _ ->
            match firstChild.children with
            | firstGrandchild :: _ ->
                let childIdAt index =
                    match index, firstGrandchild.children with
                    | 0, child :: _ -> int64 child.nodeId
                    | 1, _ :: child :: _ -> int64 child.nodeId
                    | 2, _ :: _ :: child :: _ -> int64 child.nodeId
                    | _ -> 0L
                int64 firstChild.nodeId * 1000000000000000L
                + int64 firstGrandchild.nodeId * 1000000000000L
                + childIdAt 0 * 1000000000L
                + childIdAt 1 * 1000000L
                + childIdAt 2 * 1000L
                + int64 firstGrandchild.children.Length
            | [] ->
                0L
        | [] ->
            0L
    | _ ->
        0L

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

let htmlLayoutMutableDomRootIdBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomRootId)

let htmlLayoutMutableDomRootChildCountBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomRootChildCount)

let htmlLayoutMutableDomRootKindBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomRootKind)

let htmlLayoutMutableDomFactoryNextIdBench (iterations: int) =
    runBench iterations (fun _ -> scoreMutableDomFactoryNextId ())

let htmlLayoutMutableDomCreateElementIdsBench (iterations: int) =
    runBench iterations (fun _ -> scoreMutableDomCreateElementIds ())

let htmlLayoutMutableDomShapeBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomShape)

let htmlLayoutMutableDomFirstGrandchildDirectChildIdPackBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomFirstGrandchildDirectChildIdPack)

let htmlLayoutMutableDomAttrsBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomAttrs)

let htmlLayoutMutableDomStylesBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomStyles)

let htmlLayoutQueryBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQuery)

let htmlLayoutQueryFirstBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryFirstOnly)

let htmlLayoutQueryAllBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllOnly)

let htmlLayoutQueryAllTileBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllTileOnly)

let htmlLayoutQueryAllTileCountBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllTileCountOnly)

let htmlLayoutQueryAllTileIdSumBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllTileIdSumOnly)

let htmlLayoutQueryAllTileIdFoldBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllTileIdFoldOnly)

let htmlLayoutQueryAllGridWideBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllGridWideOnly)

let htmlLayoutQueryAllAdjacentBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllAdjacentOnly)

let htmlLayoutQueryAllNthBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryAllNthOnly)

let htmlLayoutQueryTagsBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryTagsOnly)

let htmlLayoutQueryMatchesBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomQueryMatchesOnly)

let htmlLayoutCssBench (iterations: int) =
    runBench iterations scoreStylesheet

let htmlLayoutCssDetailsBench (iterations: int) =
    runBench iterations scoreStylesheetDetails

let htmlLayoutDirectMatchedDeclValueBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectMatchedDeclValue ())

let htmlLayoutDirectMatchedDeclFullBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectMatchedDeclFull ())

let htmlLayoutMappedMatchedDeclValueBench (iterations: int) =
    runBench iterations (fun _ -> scoreMappedMatchedDeclValue ())

let htmlLayoutIndexedMainRuleDeclValueBench (iterations: int) =
    runBench iterations (fun _ -> scoreIndexedMainRuleDeclValue (CssParser.parse cssFixture))

let htmlLayoutIndexedMainRuleDeclValueAfterResizeArrayBench (iterations: int) =
    runBench iterations (fun _ -> scoreIndexedMainRuleDeclValueAfterResizeArray (CssParser.parse cssFixture))

let htmlLayoutIndexedMainRuleDeclValueAfterAllocationBench (iterations: int) =
    runBench iterations (fun _ -> scoreIndexedMainRuleDeclValueAfterAllocation (CssParser.parse cssFixture))

let htmlLayoutIndexedMainRuleDeclValueAfterSeqCollectBench (iterations: int) =
    runBench iterations (fun _ -> scoreIndexedMainRuleDeclValueAfterSeqCollect (CssParser.parse cssFixture))

let htmlLayoutDoubleTryParse360Bench (iterations: int) =
    runBench iterations (fun _ ->
        match System.Double.TryParse("360", System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | true, value -> 1000L + scaled value
        | _ -> 17L)

let htmlLayoutCssParseValue360PxBench (iterations: int) =
    runBench iterations (fun _ -> CssParser.parseValue "360px" |> scoreCssValue)

let htmlLayoutCssParseValueOnePxBench (iterations: int) =
    runBench iterations (fun _ -> CssParser.parseValue "1px" |> scoreCssValue)

let htmlLayoutCssParseValueZeroBench (iterations: int) =
    runBench iterations (fun _ -> CssParser.parseValue "0" |> scoreCssValue)

let htmlLayoutCssParseValueBorderBench (iterations: int) =
    runBench iterations (fun _ -> CssParser.parseValue "1px solid #ddd" |> scoreCssValue)

let htmlLayoutCssParseValueCalcBench (iterations: int) =
    runBench iterations (fun _ -> CssParser.parseValue "calc(100% - 20px)" |> scoreCssValue)

let htmlLayoutCssTokenize360PxBench (iterations: int) =
    runBench iterations (fun _ -> scoreTokenize "360px")

let htmlLayoutCssSerialize360PxBench (iterations: int) =
    runBench iterations (fun _ -> scoreSerializedComponents "360px")

let htmlLayoutCssSerialize12PxBench (iterations: int) =
    runBench iterations (fun _ -> scoreSerializedComponents "12px")

let htmlLayoutCssDirectToken360Bench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectToken360 ())

let htmlLayoutCssDirectSerializedDimension360Bench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectSerializedDimension360 ())

let htmlLayoutCssDirectParsedComponent360Bench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponent360 ())

let htmlLayoutCssDirectParsedComponentValue360Bench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValue360 ())

let htmlLayoutCssDirectParsedComponentValueCalcBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueCalc ())

let htmlLayoutCssDirectParsedComponentValueLinearGradientBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueLinearGradient ())

let htmlLayoutCssSplitRadialGradientPartsBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssSplitRadialGradientParts ())

let htmlLayoutCssSplitGradientPartsBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssSplitGradientParts ())

let htmlLayoutCssParseColorValueShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseColorValueShape ())

let htmlLayoutCssParseRadialGradientShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseRadialGradientShape ())

let htmlLayoutCssParseRadialGradientStatusShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseRadialGradientStatusShape ())

let htmlLayoutCssParseGradientStopsShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseGradientStopsShape ())

let htmlLayoutCssParseGradientStopColorCountShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseGradientStopColorCountShape ())

let htmlLayoutCssParseRadialGradientValueShapeBench (iterations: int) =
    runBench iterations (fun _ -> scoreCssParseRadialGradientValueShape ())

let htmlLayoutCssParsedValueRadialGradientStringBench (iterations: int) =
    runBench iterations (fun _ -> scoreParsedValueRadialGradientString ())

let htmlLayoutCssDirectParsedComponentValueRadialPercentGradientBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueRadialPercentGradient ())

let htmlLayoutCssDirectParsedComponentValueRadialGradientBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueRadialGradient ())

let htmlLayoutCssDirectParsedComponentValueConicGradientBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueConicGradient ())

let htmlLayoutCssDirectParsedComponentValueRadialConicGradientBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueRadialConicGradient ())

let htmlLayoutCssDirectParsedComponentValueColorFunctionsBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectParsedComponentValueColorFunctions ())

let htmlLayoutCssDirectRawNumberPreservationBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectRawNumberPreservation ())

let htmlLayoutCssFirstSelectorBench (iterations: int) =
    runBench iterations scoreCssFirstSelector

let htmlLayoutCssFirstDeclarationNamesBench (iterations: int) =
    runBench iterations scoreCssFirstDeclarationNames

let htmlLayoutCssFirstDeclarationValue0Bench (iterations: int) =
    runBench iterations (fun i -> scoreCssFirstDeclarationValueAt 0 i)

let htmlLayoutCssFirstDeclarationValue1Bench (iterations: int) =
    runBench iterations (fun i -> scoreCssFirstDeclarationValueAt 1 i)

let htmlLayoutCssFirstDeclarationValue2Bench (iterations: int) =
    runBench iterations (fun i -> scoreCssFirstDeclarationValueAt 2 i)

let htmlLayoutCssFirstDeclarationValue3Bench (iterations: int) =
    runBench iterations (fun i -> scoreCssFirstDeclarationValueAt 3 i)

let htmlLayoutCssFirstDeclarationValue4Bench (iterations: int) =
    runBench iterations (fun i -> scoreCssFirstDeclarationValueAt 4 i)

let htmlLayoutIndexedStylesheetBench (iterations: int) =
    runBench iterations scoreIndexedStylesheet

let htmlLayoutIndexedStylesheetKeysBench (iterations: int) =
    runBench iterations scoreIndexedStylesheetKeys

let htmlLayoutIndexedStylesheetRuleBucketsBench (iterations: int) =
    runBench iterations (fun _ -> scoreIndexedStylesheetRuleBuckets (CssParser.parse cssFixture))

let htmlLayoutRootElementBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        runHtmlLayoutRootElement html)

let htmlLayoutRootMatchedDeclsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootMatchedDecls html width 640.0)

let htmlLayoutRootComputedMapBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootComputedStyleMap html width 640.0)

let htmlLayoutRootValueToStyleKeyLookupsB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootValueToStyleKeyLookups htmlB 360.0 640.0)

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

let htmlLayoutRootGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootGeometry html width 640.0)

let htmlLayoutRootGeometryComponentsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootGeometryComponents html width 640.0)

let htmlLayoutRootUnoptimizedGeometryComponentsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootUnoptimizedGeometryComponents html width 640.0)

let htmlLayoutFlowGeometryComponentsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowGeometryComponents html width 640.0)

let htmlLayoutFlowChildrenSummaryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowChildrenSummary html width 640.0)

let htmlLayoutFlowFirstChildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowFirstChildGeometry html width 640.0)

let htmlLayoutFlowSecondChildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildGeometry html width 640.0)

let htmlLayoutFlowSecondChildChildCountBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildChildCount html width 640.0)

let htmlLayoutFlowSecondChildFirstGrandchildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildFirstGrandchildGeometry html width 640.0)

let htmlLayoutFlowSecondChildGrandchildSummaryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildGrandchildSummary html width 640.0)

let htmlLayoutFlowSecondChildFirstGrandchildChildCountBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildFirstGrandchildChildCount html width 640.0)

let htmlLayoutFlowSecondChildFirstGrandchildFirstChildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildFirstGrandchildFirstChildGeometry html width 640.0)

let htmlLayoutFlowSecondChildFirstGrandchildSecondChildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildFirstGrandchildSecondChildGeometry html width 640.0)

let htmlLayoutFlowSecondChildSecondGrandchildGeometryBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondChildSecondGrandchildGeometry html width 640.0)

let htmlLayoutFlowThenAbsGeometryComponentsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowThenAbsGeometryComponents html width 640.0)

let htmlLayoutViewportGeometryParamsBench (iterations: int) =
    runBench iterations (fun i ->
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutViewportGeometryParams width 640.0)

let floatPipelineMinMaxProbeBench (iterations: int) =
    runBench iterations (fun _ -> runFloatPipelineMinMaxProbe ())

let blockAutoWidthProbeBench (iterations: int) =
    runBench iterations (fun _ -> runBlockAutoWidthProbe ())

let styleDefaultsMarginProbeBench (iterations: int) =
    runBench iterations (fun _ -> runStyleDefaultsMarginProbe ())

let sidesZeroProbeBench (iterations: int) =
    runBench iterations (fun _ -> runSidesZeroProbe ())

let boxModelDefaultsMarginProbeBench (iterations: int) =
    runBench iterations (fun _ -> runBoxModelDefaultsMarginProbe ())

let styleDefaultsBranchProbeBench (iterations: int) =
    runBench iterations (fun _ -> runStyleDefaultsBranchProbe ())

let blockAutoRawWidthProbeBench (iterations: int) =
    runBench iterations (fun _ -> runBlockAutoRawWidthProbe ())

let mLayoutBoxGeometryRecordProbeBench (iterations: int) =
    runBench iterations (fun _ -> runMLayoutBoxGeometryRecordProbe ())

let mLayoutBoxPositionedChildrenRecordUpdateProbeBench (iterations: int) =
    runBench iterations (fun _ -> runMLayoutBoxPositionedChildrenRecordUpdateProbe ())

let htmlLayoutFirstChildShallowBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFirstChildShallow html width 640.0)

let htmlLayoutDirectChildrenShallowBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDirectChildrenShallow html width 640.0)

let htmlLayoutOptimizedChildDepthDeltaPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutOptimizedChildDepthDeltaPack html width 640.0)

let htmlLayoutOptimizedSecondChildGrandchildScorePackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutOptimizedSecondChildGrandchildScorePack html width 640.0)

let htmlLayoutOptimizedChildShallowDepthScorePackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutOptimizedChildShallowDepthScorePack html width 640.0)

let htmlLayoutDepth2Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth 2 html width 640.0)

let htmlLayoutDepth3Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth 3 html width 640.0)

let htmlLayoutDepth4FrontierIdentityPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierIdentityPack html width 640.0)

let htmlLayoutDepth4FrontierNodeIdPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierNodeIdPack html width 640.0)

let htmlLayoutDepth4FrontierRootChildNodeIdPairPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierRootChildNodeIdPairPack html width 640.0)

let htmlLayoutDepth4FrontierSecondRootChildSplitPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierSecondRootChildSplitPack html width 640.0)

let htmlLayoutDepth4FrontierSecondRootFirstChildSplitPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierSecondRootFirstChildSplitPack html width 640.0)

let htmlLayoutDepth4FrontierSecondRootFirstChildDirectChildIdPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierSecondRootFirstChildDirectChildIdPack html width 640.0)

let htmlLayoutDepth4FrontierSecondRootFirstChildFirstGrandchildDirectChildIdPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth4FrontierSecondRootFirstChildFirstGrandchildDirectChildIdPack html width 640.0)

let htmlLayoutFlowSecondRootFirstChildFirstGrandchildDirectChildIdPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutFlowSecondRootFirstChildFirstGrandchildDirectChildIdPack html width 640.0)

let htmlLayoutDepth4Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutDepth 4 html width 640.0)

let htmlLayoutDepthPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        let depth2 = runHtmlLayoutDepth 2 html width 640.0
        let depth3 = runHtmlLayoutDepth 3 html width 640.0
        let depth4 = runHtmlLayoutDepth 4 html width 640.0
        depth2 * 1000000000000L + depth3 * 1000000L + depth4)

let htmlLayoutCaseA360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayout htmlA 360.0 640.0)

let htmlLayoutCaseA420Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayout htmlA 420.0 640.0)

let htmlLayoutCaseAPackBench (iterations: int) =
    runBench iterations (fun _ ->
        runHtmlLayout htmlA 360.0 640.0 * 1000000L
        + runHtmlLayout htmlA 420.0 640.0)

let htmlLayoutCaseB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayout htmlB 360.0 640.0)

let htmlLayoutCaseB420Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayout htmlB 420.0 640.0)

let htmlLayoutCaseBPackBench (iterations: int) =
    runBench iterations (fun _ ->
        runHtmlLayout htmlB 360.0 640.0 * 1000000L
        + runHtmlLayout htmlB 420.0 640.0)

let htmlLayoutCaseBDepthPackBench (iterations: int) =
    runBench iterations (fun _ ->
        let depth2 = runHtmlLayoutDepth 2 htmlB 360.0 640.0
        let depth3 = runHtmlLayoutDepth 3 htmlB 360.0 640.0
        let depth4 = runHtmlLayoutDepth 4 htmlB 360.0 640.0
        depth2 * 1000000000000L + depth3 * 1000000L + depth4)

let htmlLayoutCaseBMainCompactLengthPackBench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutMainCompactLengthPack htmlB 360.0 640.0)

let htmlLayoutRootStylePartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootStyleParts html width 640.0)

let htmlLayoutRootStylePartsA360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootStyleParts htmlA 360.0 640.0)

let htmlLayoutRootStylePartsA420Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootStyleParts htmlA 420.0 640.0)

let htmlLayoutRootStylePartsB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootStyleParts htmlB 360.0 640.0)

let htmlLayoutRootStyleCacheTryB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootStyleCacheTryOnly htmlB 360.0 640.0)

let htmlLayoutRootStyleCacheSetB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootStyleCacheSetOnly htmlB 360.0 640.0)

let htmlLayoutRootStylePartsDirectBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootStylePartsDirect html width 640.0)

let htmlLayoutRootValueToStyleOnlyB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootValueToStyleOnly htmlB 360.0 640.0)

let htmlLayoutRootValueToStyleDisplayB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootValueToStyleDisplay htmlB 360.0 640.0)

let htmlLayoutRootValueToStyleSubsetB360Bench (group: int) =
    runHtmlLayoutRootValueToStyleSubset group htmlB 360.0 640.0

let htmlLayoutRootCascadeThenTinyValueToStyleB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootCascadeThenTinyValueToStyle htmlB 360.0 640.0)

let htmlLayoutTinyValueToStyleB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutTinyValueToStyle htmlB 360.0 640.0)

let htmlLayoutRootCascadeThenTinyWidthOnlyB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootCascadeThenTinyWidthOnly htmlB 360.0 640.0)

let htmlLayoutTinyThenRootCascadeB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutTinyThenRootCascade htmlB 360.0 640.0)

let htmlLayoutRootCascadeTwiceB360Bench (iterations: int) =
    runBench iterations (fun _ -> runHtmlLayoutRootCascadeTwice htmlB 360.0 640.0)

let htmlLayoutTinyValueToStyleWithCascadeBranchB360Bench (iterations: int) =
    runBench iterations (fun i -> runHtmlLayoutTinyValueToStyleWithCascadeBranch i htmlB 360.0 640.0)

let htmlLayoutRootCascadeWithTinyStyleBranchB360Bench (iterations: int) =
    runBench iterations (fun i -> runHtmlLayoutRootCascadeWithTinyStyleBranch i htmlB 360.0 640.0)

let htmlLayoutMainStylePartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainStyleParts html width 640.0)

let htmlLayoutMainMatchedDeclsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDecls html width 640.0)

let htmlLayoutMainMatchedDeclNamesBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNames html width 640.0)

let htmlLayoutMainMatchedDeclCountBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclCount html width 640.0)

let htmlLayoutMainMatchedDeclName0Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 0 html width 640.0)

let htmlLayoutMainMatchedDeclName1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 1 html width 640.0)

let htmlLayoutMainMatchedDeclName2Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 2 html width 640.0)

let htmlLayoutMainMatchedDeclName3Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 3 html width 640.0)

let htmlLayoutMainMatchedDeclName4Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 4 html width 640.0)

let htmlLayoutMainMatchedDeclName5Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 5 html width 640.0)

let htmlLayoutMainMatchedDeclName6Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 6 html width 640.0)

let htmlLayoutMainMatchedDeclName7Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNameAt 7 html width 640.0)

let htmlLayoutMainMatchedDeclNamePackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclNamePack html width 640.0)

let htmlLayoutMainMatchedDeclValue0Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueAt 0 html width 640.0)

let htmlLayoutMainMatchedDeclValue1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueAt 1 html width 640.0)

let htmlLayoutMainMatchedDeclValue2Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueAt 2 html width 640.0)

let htmlLayoutMainMatchedDeclValue3Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueAt 3 html width 640.0)

let htmlLayoutMainMatchedDeclValue4Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueAt 4 html width 640.0)

let htmlLayoutMainRootInputIndexedValue1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterMatchAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueBeforeMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueBeforeMatchAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterEmptyMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterEmptyMatchAt 1 html width 640.0)

let htmlLayoutMainSlotAfterEmptyMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSlotAfterEmptyMatchAt 1 html width 640.0)

let htmlLayoutMainSecondDeclAfterEmptyMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterEmptyMatchAt html width 640.0)

let htmlLayoutMainSecondDeclAfterMatchClosureAlloc1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterMatchClosureAllocAt html width 640.0)

let htmlLayoutMainSecondDeclAfterMatchProperty1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterMatchPropertyAt html width 640.0)

let htmlLayoutMainSecondDeclAfterMatchPropertyAndValue1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterMatchPropertyAndValueAt html width 640.0)

let htmlLayoutMainSecondDeclAfterMediaEnv1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterMediaEnvAt html width 640.0)

let htmlLayoutMainSecondDeclAfterSupportsDisplay1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterSupportsDisplayAt html width 640.0)

let htmlLayoutMainSecondDeclAfterSupportsBorder1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclAfterSupportsBorderAt html width 640.0)

let htmlLayoutMainSecondDeclValueCase1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclValueCaseAt html width 640.0)

let htmlLayoutMainSecondDeclPatternProperty1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclPatternPropertyAt html width 640.0)

let htmlLayoutMainSecondDeclTryItemProperty1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclTryItemPropertyAt html width 640.0)

let htmlLayoutMainSecondDeclPatternPropertyAndValue1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclPatternPropertyAndValueAt html width 640.0)

let htmlLayoutMainSecondDeclPatternValueThenProperty1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclPatternValueThenPropertyAt html width 640.0)

let htmlLayoutMainSecondDeclPatternCaptureValueThenProperty1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclPatternCaptureValueThenPropertyAt html width 640.0)

let htmlLayoutMainSecondDeclValueCaseThenScore1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclValueCaseThenScoreAt html width 640.0)

let htmlLayoutMainSecondDeclScoreThenScore1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclScoreThenScoreAt html width 640.0)

let htmlLayoutMainSecondDeclForwardScore1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclForwardScoreAt html width 640.0)

let htmlLayoutMainSecondDeclTryItemPropertyAndValue1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainSecondDeclTryItemPropertyAndValueAt html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterNoOpMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterNoOpMatchAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterAttrProbe1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterAttrProbeAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterBucketProbe1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterBucketProbeAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterEmptySeqCollectProbe1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterEmptySeqCollectProbeAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterLayeredProbe1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterLayeredProbeAt 1 html width 640.0)

let htmlLayoutMainRootInputIndexedValueAfterLayeredConstProbe1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRootInputIndexedValueAfterLayeredConstProbeAt 1 html width 640.0)

let htmlLayoutMainMatchedDeclValueString1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueStringAt 1 html width 640.0)

let htmlLayoutMainMatchedDeclValueCase1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclValueCaseAt 1 html width 640.0)

let htmlLayoutMainRuleDeclValueAfterSelectorMatch1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRuleDeclValueAfterSelectorMatchAt 1 html width 640.0)

let htmlLayoutMainRuleDeclValueAfterSelectorMatchAppend1Bench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainRuleDeclValueAfterSelectorMatchAppendAt 1 html width 640.0)

let htmlLayoutMainMatchedDeclOrderPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclOrderPack html width 640.0)

let htmlLayoutMainMatchedDeclSpecificityPackBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainMatchedDeclSpecificityPack html width 640.0)

let htmlLayoutMainComputedMapBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainComputedMap html width 640.0)

let htmlLayoutMainComputedLengthPartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainComputedLengthParts html width 640.0)

let htmlLayoutMainResolvedLengthPartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainResolvedLengthParts html width 640.0)

let htmlLayoutMainCascadedLengthPartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainCascadedLengthParts html width 640.0)

let htmlLayoutMainCascadedLengthPresenceBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutMainCascadedLengthPresence html width 640.0)

let htmlLayoutBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayout html width 640.0)

let htmlLayoutWithUaBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutWithUa html width 640.0)

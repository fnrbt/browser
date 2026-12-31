module Browser.FSharpDirectLayoutBench

open Browser

let private scaled value =
    int64 (value * 10.0)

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

let private scoreDirectBlockTreeSummary (box: IncrementalLayout.MLayoutBox) =
    let firstChild =
        match box.children with
        | child :: _ -> child
        | [] -> box
    let secondChild =
        match box.children with
        | _ :: child :: _ -> child
        | _ -> box
    scoreBoxGeometryComponents box
    + int64 box.children.Length * 1000003L
    + scoreChildGeometryAt 0 box * 3L
    + scoreChildGeometryAt 1 box * 5L
    + int64 firstChild.children.Length * 1000033L
    + scoreChildGeometryAt 0 firstChild * 7L
    + scoreChildGeometryAt 1 firstChild * 11L
    + int64 secondChild.children.Length * 1000037L
    + scoreChildGeometryAt 0 secondChild * 13L
    + scoreChildGeometryAt 1 secondChild * 17L

let private scoreDirectBlockVerticalMetrics (box: IncrementalLayout.MLayoutBox) =
    let firstChild =
        match box.children with
        | child :: _ -> child
        | [] -> box
    let secondChild =
        match box.children with
        | _ :: child :: _ -> child
        | _ -> box
    scaled box.height * 1000000000L
    + scaled firstChild.height * 1000000L
    + scaled secondChild.y * 1000L
    + scaled secondChild.height

let private scoreDirectBlockDiagnosticMetrics (box: IncrementalLayout.MLayoutBox) =
    let firstChild =
        match box.children with
        | child :: _ -> child
        | [] -> box
    let secondChild =
        match box.children with
        | _ :: child :: _ -> child
        | _ -> box
    int64 box.children.Length * 10000000000000000L
    + int64 firstChild.children.Length * 1000000000000000L
    + int64 secondChild.children.Length * 100000000000000L
    + scoreDirectBlockVerticalMetrics box

let private scoreDirectBlockVerticalParityFlags (box: IncrementalLayout.MLayoutBox) =
    let firstChild =
        match box.children with
        | child :: _ -> child
        | [] -> box
    let secondChild =
        match box.children with
        | _ :: child :: _ -> child
        | _ -> box
    let mutable flags = 0L
    if box.children.Length = 2 then flags <- flags + 1L
    if firstChild.children.Length = 2 then flags <- flags + 2L
    if secondChild.children.Length = 2 then flags <- flags + 4L
    if box.height = 175.0 then flags <- flags + 8L
    if firstChild.height = 71.0 then flags <- flags + 16L
    if secondChild.y = 97.0 then flags <- flags + 32L
    if secondChild.height = 60.0 then flags <- flags + 64L
    flags

let private scoreDirectBlockDetailedParityFlags (box: IncrementalLayout.MLayoutBox) =
    let at index items fallback =
        match index, items with
        | 0, item :: _ -> item
        | 1, _ :: item :: _ -> item
        | _ -> fallback
    let card = at 0 box.children box
    let grid = at 1 box.children box
    let cardA = at 0 card.children card
    let cardB = at 1 card.children card
    let gridA = at 0 grid.children grid
    let gridB = at 1 grid.children grid
    let hasHeight expected (style: Style.Style) =
        match style.Height with
        | Some h -> h = expected
        | None -> false
    let mutable flags = scoreDirectBlockVerticalParityFlags box
    if card.style.Width = Some 180.0 then flags <- flags + 128L
    if grid.style.Width = Some 260.0 then flags <- flags + 256L
    if hasHeight 40.0 cardA.style then flags <- flags + 512L
    if hasHeight 18.0 cardB.style then flags <- flags + 1024L
    if hasHeight 22.0 gridA.style then flags <- flags + 2048L
    if hasHeight 22.0 gridB.style then flags <- flags + 4096L
    if cardA.height = 40.0 then flags <- flags + 8192L
    if cardB.height = 18.0 then flags <- flags + 16384L
    if gridA.height = 24.0 then flags <- flags + 32768L
    if gridB.height = 24.0 then flags <- flags + 65536L
    if card.height = 71.0 then flags <- flags + 131072L
    if grid.height = 60.0 then flags <- flags + 262144L
    flags

let private runBench iterations body =
    let mutable acc = 0L
    for i in 0 .. iterations - 1 do
        acc <- acc + body i
    acc

let private createElement factory tag styleText =
    MutableDom.createElement factory tag ["style", styleText]

let private append parent child =
    MutableDom.appendChild parent child
    child

let private createDirectBlockTree () =
    let factory = MutableDom.createFactory ()
    let root =
        createElement
            factory
            "main"
            "display:block;width:360px;padding:12px;margin:0;border:2px solid #224466"
    let card =
        append root (
            createElement
                factory
                "section"
                "display:block;width:180px;margin:6px;padding:4px;border:1px solid #336699")
    append card (
        createElement
            factory
            "div"
            "display:block;width:64px;height:40px;margin-bottom:3px")
    |> ignore
    append card (
        createElement
            factory
            "div"
            "display:block;width:120px;height:18px;margin-left:5px")
    |> ignore
    let grid =
        append root (
            createElement
                factory
                "section"
                "display:block;width:260px;margin:4px;padding:3px")
    append grid (
        createElement
            factory
            "div"
            "display:block;width:70px;height:22px;margin:2px;border:1px solid #222")
    |> ignore
    append grid (
        createElement
            factory
            "div"
            "display:block;width:110px;height:22px;margin:2px;border:1px solid #222")
    |> ignore
    root

let private layoutDirectBlockRootWithStyleCache useStyleCache viewportWidth viewportHeight =
    let root = createDirectBlockTree ()
    let stylesheet : CssParser.StyleSheet = []
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache =
        if useStyleCache then
            Some (Cascade.createStyleCache ())
        else
            None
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
            styleCache
            []
            []
            []
            []
    layoutBox

let private layoutDirectBlockRoot viewportWidth viewportHeight =
    layoutDirectBlockRootWithStyleCache true viewportWidth viewportHeight

let private scoreDirectBlockDomChildSummary () =
    let root = createDirectBlockTree ()
    let children = MutableDom.effectiveChildren root
    let mutable idSum = 0L
    let mutable tagScore = 0L
    for (idx, child) in children |> List.indexed do
        idSum <- idSum + int64 (idx + 1) * int64 child.id
        match child.kind with
        | MutableDom.ElementNode (tag, _, _, _) ->
            tagScore <- tagScore + int64 tag.Length * int64 (idx + 1)
        | MutableDom.TextNode text ->
            tagScore <- tagScore + int64 text.Length * int64 (idx + 1) * 10L
        | MutableDom.CommentNode text ->
            tagScore <- tagScore + int64 text.Length * int64 (idx + 1) * 100L
    int64 children.Length * 1000000L + idSum * 1000L + tagScore

let private scoreDirectBlockRootChildStyles useStyleCache =
    let root = createDirectBlockTree ()
    let stylesheet : CssParser.StyleSheet = []
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let styleCache =
        if useStyleCache then Some (Cascade.createStyleCache ())
        else None
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = 420.0
                ViewportHeight = 640.0
                ContainingWidth = Some 420.0
                ContainingHeight = Some 640.0
        }
    let shallowElement (node: MutableDom.DomNode) =
        match node.kind with
        | MutableDom.ElementNode (tag, attrs, _, _) -> Dom.Element(tag, Dom.HTML, Map.toList attrs, [])
        | MutableDom.TextNode text -> Dom.Text text
        | MutableDom.CommentNode text -> Dom.Comment text
    let rootElem = shallowElement root
    let rootStyle, rootComputed =
        match styleCache with
        | Some cache ->
            Cascade.computeElementStyleIndexedCached ctx indexed rootElem Map.empty (Some root.interactiveState) None None cache []
        | None ->
            Cascade.computeElementStyleResolved ctx stylesheet rootElem Map.empty (Some root.interactiveState) None None
    let childWidthScore =
        MutableDom.effectiveChildren root
        |> List.indexed
        |> List.sumBy (fun (idx, child) ->
            let childElem = shallowElement child
            let childStyle, _ =
                match styleCache with
                | Some cache ->
                    Cascade.computeElementStyleIndexedCached ctx indexed childElem rootComputed (Some child.interactiveState) None None cache []
                | None ->
                    Cascade.computeElementStyleResolved ctx stylesheet childElem rootComputed (Some child.interactiveState) None None
            let displayScore =
                match childStyle.Display with
                | Style.Block -> 1L
                | Style.DisplayNone -> 99L
                | _ -> 10L
            let widthScore =
                childStyle.Width
                |> Option.map scaled
                |> Option.defaultValue -1L
            int64 (idx + 1) * (displayScore * 1000000L + widthScore))
    let rootWidthScore = rootStyle.Width |> Option.map scaled |> Option.defaultValue -1L
    rootWidthScore * 1000000000L + childWidthScore

let directBlockRootGeometryBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreBoxGeometryComponents)

let directBlockDomChildSummaryBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectBlockDomChildSummary ())

let directBlockRootChildStylesBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectBlockRootChildStyles true)

let directBlockRootChildStylesNoStyleCacheBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectBlockRootChildStyles false)

let directBlockRootChildCountBench (iterations: int) =
    runBench iterations (fun _ ->
        let box = layoutDirectBlockRoot 420.0 640.0
        int64 box.children.Length)

let directBlockRootChildCountNoStyleCacheBench (iterations: int) =
    runBench iterations (fun _ ->
        let box = layoutDirectBlockRootWithStyleCache false 420.0 640.0
        int64 box.children.Length)

let directBlockRootFirstChildGeometryBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreChildGeometryAt 0)

let directBlockRootSecondChildGeometryBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreChildGeometryAt 1)

let directBlockTreeSummaryBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreDirectBlockTreeSummary)

let directBlockVerticalMetricsBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreDirectBlockVerticalMetrics)

let directBlockVerticalMetricsNoStyleCacheBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRootWithStyleCache false 420.0 640.0
        |> scoreDirectBlockVerticalMetrics)

let directBlockDiagnosticMetricsBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreDirectBlockDiagnosticMetrics)

let directBlockVerticalParityFlagsBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreDirectBlockVerticalParityFlags)

let directBlockDetailedParityFlagsBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreDirectBlockDetailedParityFlags)

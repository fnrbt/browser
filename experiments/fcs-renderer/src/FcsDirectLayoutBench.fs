module Browser.FcsDirectLayoutBench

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

let private layoutDirectBlockRoot viewportWidth viewportHeight =
    let root = createDirectBlockTree ()
    let stylesheet : CssParser.StyleSheet = []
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
            Map.empty
            stats
            None
            (Some indexed)
            (Some styleCache)
            []
            []
            []
            []
    layoutBox

let directBlockRootGeometryBench (iterations: int) =
    runBench iterations (fun _ ->
        layoutDirectBlockRoot 420.0 640.0
        |> scoreBoxGeometryComponents)

let directBlockRootChildCountBench (iterations: int) =
    runBench iterations (fun _ ->
        let box = layoutDirectBlockRoot 420.0 640.0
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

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

let htmlLayoutBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        checksum <- checksum + runHtmlLayout html width 640.0
        i <- i + 1
    checksum

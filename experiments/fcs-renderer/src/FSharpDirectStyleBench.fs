module Browser.FSharpDirectStyleBench

open Browser

let private scaled value =
    int64 (value * 10.0)

let private scoreFloatOption value =
    match value with
    | Some v -> 100000L + scaled v
    | None -> 0L

let private displayCode display =
    match display with
    | Style.Block -> 1L
    | Style.Inline -> 2L
    | Style.DisplayNone -> 3L
    | _ -> 97L

let private shallowElementFromMutable (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.TextNode text -> Dom.Text text
    | MutableDom.CommentNode text -> Dom.Comment text
    | MutableDom.ElementNode (tag, attrs, _, _) ->
        Dom.Element(tag, Dom.HTML, Map.toList attrs, [])

let private rootUnitsContext viewportWidth viewportHeight : Units.Context =
    {
        Units.Context.defaults with
            ViewportWidth = viewportWidth
            ViewportHeight = viewportHeight
            ContainingWidth = Some viewportWidth
            ContainingHeight = Some viewportHeight
    }

let private scoreInlineStyleSize () =
    let factory = MutableDom.createFactory ()
    let node =
        MutableDom.createElement
            factory
            "div"
            ["style", "display:block;width:64px;height:40px;margin-bottom:3px"]
    let stylesheet : CssParser.StyleSheet = []
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let style, _computed =
        Cascade.computeElementStyleIndexedCached
            (rootUnitsContext 420.0 640.0)
            indexed
            (shallowElementFromMutable node)
            Map.empty
            (Some node.interactiveState)
            None
            None
            (Cascade.createStyleCache ())
            []
    scoreFloatOption style.Width * 1000000000000L
    + scoreFloatOption style.Height * 1000000000L
    + scoreFloatOption style.BoxModel.MinHeight * 1000000L
    + scoreFloatOption style.BoxModel.MaxHeight * 1000L
    + scaled style.BoxModel.Margin.Bottom * 10L
    + displayCode style.Display
    + int64 node.children.Length

let private scoreInlineStyleHeightClamp () =
    let factory = MutableDom.createFactory ()
    let node =
        MutableDom.createElement
            factory
            "div"
            ["style", "display:block;width:64px;height:40px;margin-bottom:3px"]
    let stylesheet : CssParser.StyleSheet = []
    let indexed = Cascade.indexStylesheetWithOrigin stylesheet Cascade.documentUaRuleCount
    let style, _computed =
        Cascade.computeElementStyleIndexedCached
            (rootUnitsContext 420.0 640.0)
            indexed
            (shallowElementFromMutable node)
            Map.empty
            (Some node.interactiveState)
            None
            None
            (Cascade.createStyleCache ())
            []
    let padding = style.BoxModel.Padding
    let border = style.BoxModel.Border
    let borderV = border.Top.Width + border.Bottom.Width
    let rawHeight =
        match style.Height with
        | Some h ->
            match style.BoxModel.BoxSizing with
            | BoxModel.ContentBox -> h + padding.Top + padding.Bottom + borderV
            | BoxModel.BorderBox -> h
        | None -> 0.0
    let height =
        let minH = style.BoxModel.MinHeight |> Option.defaultValue 0.0
        let maxH = style.BoxModel.MaxHeight |> Option.defaultValue System.Double.MaxValue
        rawHeight |> min maxH |> max minH
    scaled rawHeight * 1000000L + scaled height

let private scoreStyleCacheDefaultsSet () =
    let computed : Map<string, CssParser.Value> = Map.empty
    let ctx = rootUnitsContext 420.0 640.0
    let cache = Cascade.createStyleCache ()
    cache.Cache.[Cascade.internStyleKey ctx computed] <- (computed, Style.Style.defaults)
    int64 cache.Cache.Count * 1009L + scoreFloatOption Style.Style.defaults.Width

let private scoreStyleCacheDefaultsGetAfterSet () =
    let computed : Map<string, CssParser.Value> = Map.empty
    let ctx = rootUnitsContext 420.0 640.0
    let cache = Cascade.createStyleCache ()
    let key = Cascade.internStyleKey ctx computed
    cache.Cache.[key] <- (computed, Style.Style.defaults)
    match cache.Cache.TryGetValue(key) with
    | true, (_, style) -> int64 cache.Cache.Count * 1009L + scoreFloatOption style.Width + displayCode style.Display
    | false, _ -> -17L

let private runBench iterations body =
    let mutable acc = 0L
    for i in 0 .. iterations - 1 do
        acc <- acc + body i
    acc

let directInlineStyleSizeBench (iterations: int) =
    runBench iterations (fun _ -> scoreInlineStyleSize ())

let directInlineStyleHeightClampBench (iterations: int) =
    runBench iterations (fun _ -> scoreInlineStyleHeightClamp ())

let directStyleCacheDefaultsSetBench (iterations: int) =
    runBench iterations (fun _ -> scoreStyleCacheDefaultsSet ())

let directStyleCacheDefaultsGetAfterSetBench (iterations: int) =
    runBench iterations (fun _ -> scoreStyleCacheDefaultsGetAfterSet ())

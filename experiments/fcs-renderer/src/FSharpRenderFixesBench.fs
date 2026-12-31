/// Sweep rows for the rendering fixes: each runs the engine code a fix touched, on .NET and
/// through the typed front-end, and the checksums must agree.
module Browser.FSharpRenderFixesBench

open Browser.TextLayout

/// DeclaringType gives this module to the harness's `render:` selector lookup.
type RenderModuleMarker = class end

let private scaled (value: float) =
    int64 (value * 1000.0)

let private style : Browser.Style.Style =
    { Browser.Style.Style.defaults with FontSize = 20.0 }

/// A measurer a font could be: not the built-in estimate, so a row only passes if the installed
/// closures are what layout really called.
let private tableMeasurer : Browser.TextMetrics.TextMeasurer =
    { MeasureWidth = fun s text ->
          let mutable units = 0
          for c in text do
              units <- units + (if c = ' ' then 3 elif c = '-' then 4 else 6 + int c % 3)
          float units * s.FontSize / 10.0
      Metrics = fun s ->
          { Ascender = s.FontSize * 0.75; Descender = s.FontSize * -0.25; LineGap = 0.0; UnitsPerEm = 1000.0 } }

let private scoreLines (lines: TextLine list) =
    let mutable acc = 0L
    for line in lines do
        acc <- acc * 31L + scaled line.Width + scaled line.Y * 3L
        for (word, x) in line.Words do
            acc <- acc * 17L + scaled word.Width + scaled x * 5L + int64 word.Text.Length
        acc <- acc * 13L + int64 line.Text.Length
    acc

let private layoutScore () =
    let segments =
        breakWords "Active Recent Comments 2026-10-20 08:00:50 caches" Normal
        |> List.map (measureSegment style)
    let lines = layoutSegmentsWithBreak segments 260.0 Left Normal None 23.0 WordBreakNormal OverflowWrapNormal (Some style)
    let m = Browser.TextMetrics.metricsForStyle style
    scoreLines lines + scaled m.Ascender * 7L + scaled m.Descender * 11L

/// The layout paths with a measurer installed and with the built-in estimate, and that
/// clearing the measurer restores the estimate.
let textMeasurerBench (iterations: int) =
    let mutable total = 0L
    for i in 1 .. iterations do
        Browser.TextMetrics.clearMeasurer ()
        let before = layoutScore ()
        Browser.TextMetrics.installMeasurer tableMeasurer
        let installed = layoutScore ()
        Browser.TextMetrics.clearMeasurer ()
        let after = layoutScore ()
        total <- total + before * 3L + installed * 5L + (if before = after then int64 i else -1L)
    total

open Browser.CssParser

let private scoreText (text: string) =
    let mutable score = int64 text.Length
    for c in text do
        score <- score * 131L + int64 (int c)
    score

let private scoreTexts (texts: string list) =
    let mutable score = int64 texts.Length
    for text in texts do
        score <- score * 257L + scoreText text
    score

let private flag (value: bool) = if value then 1L else 2L

let private cssScanInputs =
    [ "30.5% 1. .5 7fill"; "1.2.3"; "a url( 'x y.png' ) b"; "a url(x"; "url()"; "url(a(b)c)"; "URL(x)"
      "x url( \"a b.png\" ) y"; "url('a.png')"; "url(a.png )"; "url(\"a'b) url(c)"; "url(  )"
      "min-width: 500 px and 1.5\t em"; "5 pt 6px"; "50 % 7 rem"; "\"a b\"  \"c\""; "\"\" \"a\""; "\"a\" \"b"
      "rotate3d(1, 2) translateX(1px)"; "translate(calc(1px + 2px)) scale(2)"; "a() b(1)"; "a(1"
      "drop-shadow(0 0 1px red) blur(2px)"; "min(a(b))"; "min(a(b)"; "a)(" ]

let private scoreCssScan (s: string) =
    let isTransformName (c: char) = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '3'
    let isFilterName (c: char) = (c >= 'a' && c <= 'z') || c = '-'
    let url =
        match CssScan.firstUrlArgument s with
        | Some value -> scoreText value
        | None -> -1L
    scoreTexts (CssScan.numberTokens s) * 3L
    + scoreText (CssScan.stripUrlFunctions s) * 5L
    + url * 7L
    + scoreText (CssScan.collapseUnitSpacing s) * 11L
    + scoreTexts (CssScan.functionCalls isTransformName s) * 17L
    + scoreTexts (CssScan.functionCalls isFilterName s) * 19L
    + flag (CssScan.parensBalanced s) * 23L

let private scoreLanguage (range: string) (language: string) =
    flag (CssScan.matchesExtendedLanguageRange (range.Split('-')) language)

/// The CSS value scanners that replaced Regex in Cascade and Paint, including the parenthesis
/// check of the math function parser.
let cssScanBench (iterations: int) =
    let mutable total = 0L
    for i in 1 .. iterations do
        for s in cssScanInputs do
            total <- total * 3L + scoreCssScan s
        total <- total
                 + scoreLanguage "*-ch" "de-ch"
                 + scoreLanguage "de-*-ch" "de-latn-ch" * 3L
                 + scoreLanguage "de-*-ch" "de-ch" * 5L
                 + scoreLanguage "de-*-ch" "de-latn-ch-1996" * 7L
                 + scoreLanguage "de-*" "fr-ch" * 11L
                 + scoreLanguage "de-*-c" "de-x-ch" * 13L
                 + int64 i
    total

/// Pieces of one word (split at a hyphen or solidus) touch; whole words keep their space.
let textPiecesGluedBench (iterations: int) =
    let wrap align =
        let segments =
            breakWords "2026-10-20 see.example/a/b well-known \u4e2d\u6587" Normal
            |> List.map (measureSegment style)
        layoutSegmentsWithBreak segments 900.0 align Normal None 23.0 WordBreakNormal OverflowWrapNormal (Some style)
    let mutable total = 0L
    for i in 1 .. iterations do
        total <- total + scoreLines (wrap Left) + scoreLines (wrap Justify) * 3L + int64 i
    total

/// Inline max-content: collapsed spaces between items count, those at either end do not.
let inlineMaxContentBench (iterations: int) =
    let isSpace (item: string) = item = " "
    let width (item: string) = float item.Length * 7.5
    let leading (item: string) = if item.Length > 1 && item.[0] = ' ' then 4.5 else 0.0
    let measure (lineEnds: bool) (items: string list) = inlineMaxContentWidth lineEnds isSpace (fun _ -> 4.5) leading width items
    let mutable total = 0L
    for i in 1 .. iterations do
        total <- total
                 + scaled (measure true [ "Story"; " "; "nine" ]) * 3L
                 + scaled (measure true [ " "; "Story"; " "; " " ]) * 5L
                 + scaled (measure false [ " "; "Story"; " "; " " ]) * 13L
                 + scaled (measure true [ " "; " " ]) * 7L
                 + scaled (measure true []) * 11L
                 + scaled (measure true [ "Title"; " ("; "site"; ")" ]) * 17L
                 + scaled (measure true [ " (lead"; "x" ]) * 19L
                 + int64 i
    total

/// Nested flex rows through the real IncrementalLayout: geometry, and how many boxes were laid out.
/// Before the per-width cache a depth of n laid out about 2^n boxes; now it is linear.
let flexCacheBench (iterations: int) =
    let rule (selector: Browser.CssParser.Selector) (decls: (string * Browser.CssParser.Value) list) =
        Browser.CssParser.NormalRule
            { Selectors = [ selector ]
              Declarations = decls |> List.map (fun (p, v) -> { Property = p; Value = v; Important = false }) }
    let sheet : Browser.CssParser.StyleSheet =
        [ rule (Browser.CssParser.Element "div") [ "display", Browser.CssParser.Keyword "flex" ]
          rule (Browser.CssParser.Element "span") [ "display", Browser.CssParser.Keyword "inline" ] ]
    let factory = Browser.MutableDom.createFactory ()
    let depth = 12
    let leaf = Browser.MutableDom.createElement factory "span" []
    Browser.MutableDom.appendChild leaf (Browser.MutableDom.createText factory "x")
    let mutable node = leaf
    for _ in 1 .. depth do
        let parent = Browser.MutableDom.createElement factory "div" []
        Browser.MutableDom.appendChild parent node
        node <- parent
    let root = node
    let mutable total = 0L
    for i in 1 .. iterations do
        let stats = Browser.IncrementalLayout.createStats ()
        let (box, _) =
            Browser.IncrementalLayout.layoutIncremental
                root 400.0 Map.empty sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec score (b: Browser.IncrementalLayout.MLayoutBox) =
            scaled b.x + scaled b.y * 3L + scaled b.width * 5L + scaled b.height * 7L
            + (b.children |> List.sumBy score) * 11L
        total <- total + score box + int64 stats.layoutsComputed * 1000003L + int64 i
    total

let gridPlacementBench (iterations: int) =
    let check gridStyle items =
        let factory = Browser.MutableDom.createFactory ()
        let grid = Browser.MutableDom.createElement factory "section" ["style", "display:grid;align-items:start;" + gridStyle]
        let mutable expected = []
        for itemStyle, contentStyle, x, y, w in items do
            let item = Browser.MutableDom.createElement factory "div" ["style", "height:20px;" + itemStyle]
            Browser.MutableDom.appendChild grid item
            match contentStyle with
            | Some css -> Browser.MutableDom.appendChild item (Browser.MutableDom.createElement factory "span" ["style", css])
            | None -> ()
            expected <- (x, y, w) :: expected
        let stats = Browser.IncrementalLayout.createStats ()
        let (box, _) =
            Browser.IncrementalLayout.layoutIncremental
                grid 800.0 Map.empty [] Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let mutable score = 0L
        if box.children.Length <> expected.Length then failwith "Missing or unexpected grid item"
        let actual = List.toArray box.children
        let mutable index = 0
        for x, y, w in List.rev expected do
            let item = actual.[index]
            index <- index + 1
            if item.x <> x || item.y <> y || item.width <> w then
                failwithf "Grid item: expected (%g, %g) width %g, got (%g, %g) width %g" x y w item.x item.y item.width
            score <- score * 31L + scaled item.x + scaled item.y * 3L + scaled item.width * 5L
        score
    let mutable total = 0L
    for _ in 1 .. iterations do
        total <- total + check
            "width:200px;grid-auto-flow:column;grid-template-columns:40px;grid-template-rows:30px 30px;grid-auto-columns:60px;gap:8px 10px"
            [ "", None, 0.0, 0.0, 40.0
              "", None, 0.0, 38.0, 40.0
              "", None, 50.0, 0.0, 60.0
              "", None, 50.0, 38.0, 60.0 ]
        let spans = "width:420px;grid-template-columns:repeat(4,90px);grid-template-rows:30px;grid-auto-rows:30px;gap:8px 20px"
        total <- total + check spans
            [ "grid-column:span 3", None, 0.0, 0.0, 310.0
              "grid-column:span 2", None, 0.0, 38.0, 200.0
              "", None, 220.0, 38.0, 90.0 ]
        total <- total + check (spans + ";grid-auto-flow:dense")
            [ "grid-column:span 3", None, 0.0, 0.0, 310.0
              "grid-column:span 2", None, 0.0, 38.0, 200.0
              "", None, 330.0, 0.0, 90.0 ]
        total <- total + check
            "width:420px;grid-template-columns:[logo-start] 200px 200px [logo-end];grid-template-rows:30px 30px;column-gap:20px"
            [ "grid-column:logo-start/logo-end;grid-row:1;width:fit-content", Some "display:block;width:80px;height:20px", 0.0, 0.0, 80.0
              "grid-column:logo-start/logo-end;grid-row:2;width:80px", None, 0.0, 30.0, 80.0
              "grid-column:1/-1;grid-row:1", None, 0.0, 0.0, 420.0
              "grid-column:2;grid-row:1;width:20px", None, 220.0, 0.0, 20.0 ]
    total

/// url() rewriting skips strings, comments and data: addresses.
let cssUrlRewriteBench (iterations: int) =
    let css = ".a{background:url(img/a.png)} .b{--icon:url(\"data:image/svg+xml,%3Csvg mask='url(%23m)'%3E\")} .c{content:\"url(x)\"} /* url(y) */ .d{background:url( 'img/d.png' )} .e{x:url(unclosed"
    let mutable total = 0L
    for i in 1 .. iterations do
        total <- total * 3L + scoreText (CssScan.rewriteUrls (fun u -> "https://h/" + u) css) + int64 i
    total

/// The computed font-size is absolute: an em / % / larger size resolved against the parent's,
/// along each chain of inheriting elements.
let fontSizeCanonicalBench (iterations: int) =
    let values =
        [ Browser.CssParser.Length (1.8, "em"); Browser.CssParser.Length (150.0, "%"); Browser.CssParser.Keyword "larger"
          Browser.CssParser.Keyword "smaller"; Browser.CssParser.Length (2.0, "rem"); Browser.CssParser.Keyword "0.75em"
          Browser.CssParser.Length (13.0, "px"); Browser.CssParser.Unresolved [ Browser.CssParser.CvFunction ("var", [ Browser.CssParser.CvIdent "--size" ]) ] ]
    let mutable total = 0L
    for i in 1 .. iterations do
        let mutable ctx = { Browser.Units.Context.defaults with FontSize = 10.0 + float (i % 7) }
        for v in values do
            let computed =
                Map.ofList [ "font-size", v; "--size", Browser.CssParser.Length (1.25, "em"); "line-height", Browser.CssParser.Length (1.5, "em") ]
                |> Browser.Cascade.canonicalizeFontSize ctx
                |> Browser.Cascade.canonicalizeLineHeight ctx
            let px = match Map.tryFind "font-size" computed with Some (Browser.CssParser.Length (p, "px")) -> p | _ -> -1.0
            let lh = match Map.tryFind "line-height" computed with Some (Browser.CssParser.Length (p, "px")) -> p | _ -> -1.0
            total <- total * 7L + scaled px + scaled lh * 3L
            ctx <- { ctx with FontSize = px }
        total <- total + int64 i
    total

/// Media queries with calc() values, range syntax and "or" (Wikipedia's and MDN's), evaluated
/// across widths.
let mediaQueryBench (iterations: int) =
    let queries =
        [ "screen and (max-width:calc(1120px - 1px))"; "screen and (min-width:1120px)"
          "(width <= 769px) or (width < calc(1rem * 2 + 15rem + 2rem + 31rem))"
          "(width >= calc(1rem * 2 + (15rem + 2rem) * 2 + 31rem))"; "not (width <= 769px)"; "print" ]
    let mutable total = 0L
    for i in 1 .. iterations do
        let width = 600.0 + float (i % 9) * 80.0
        for q in queries do
            total <- total * 3L + (if Browser.Cascade.evaluateMediaQuery q width 768.0 then 1L else 2L)
        total <- total + int64 i
    total

/// Responsive image selection (engine/ImageSource.fs): srcset parsing with commas in URLs and
/// malformed entries, sizes with media conditions and calc(), x and w descriptors across device
/// pixel ratios, and <picture> sources by type and media.
let imageSourceBench (iterations: int) =
    let srcsets =
        [ "a.jpg 1x, b.jpg 2x, c.jpg 3x"; "a.jpg?x=1,2 480w, b.jpg 800w, c.jpg 1600w"; "bad 1y, ok.jpg, 2w 3x"
          "data:image/png;base64,AAAA 2x"; ",, a.jpg 1.5x ,b.jpg (x) 2x" ]
    let sizes = [ None; Some "(max-width: 600px) 480px, 800px"; Some "calc(50vw + 100px)"; Some "bogus, min(50vw, 300px)" ]
    let mutable total = 0L
    for i in 1 .. iterations do
        let vw = 400.0 + float (i % 7) * 150.0
        let dpr = 1.0 + float (i % 4) * 0.5
        let env : Browser.ImageSource.Environment =
            { ViewportWidth = vw; ViewportHeight = 800.0; DevicePixelRatio = dpr
              MediaMatches = fun q -> Browser.Cascade.evaluateMediaQuery q vw 800.0 }
        for ss in srcsets do
            let parsed = Browser.ImageSource.parseSrcset ss
            total <- total * 31L + int64 parsed.Length
            for sz in sizes do
                let img = Map.ofList [ "src", "s.jpg"; "srcset", ss ]
                let img2 = match sz with Some z -> Map.add "sizes" z img | None -> img
                let sources =
                    [ Map.ofList [ "type", "image/avif"; "srcset", "x.avif" ]
                      Map.ofList [ "media", "(min-width: 1000px)"; "type", "image/webp"; "srcset", ss ] ]
                let picked = Browser.ImageSource.selectSource env img2 sources
                let len = match picked with Some u -> int64 u.Length * 7L + int64 (u.[0]) | None -> 1L
                total <- total * 31L + len
        total <- total + int64 (Browser.ImageSource.sourceSize env (Some "calc(100vw - 2em)") |> int) + int64 i
    total

let svgAutoWidthBench (iterations: int) =
    let html =
        "<!doctype html><style>body{margin:0}a svg{width:auto;height:20px;vertical-align:top}</style>"
        + "<a href='#details'><svg width='600' height='200' viewBox='0 0 600 200'>"
        + "<rect width='600' height='200' fill='red'/></svg></a>"
    Browser.StaticRender.installOracleHost ()
    let mutable total = 0L
    for _ in 1 .. iterations do
        let ops = Browser.StaticRender.render html 120.0 60.0
        let fit =
            ops |> List.exists (function
                | Browser.DrawOp.SaveClip (_, _, w, h) -> abs (w - 60.0) < 0.01 && abs (h - 20.0) < 0.01
                | _ -> false)
        if not fit then
            failwithf "svgAutoWidthBench: the SVG did not paint into a 60×20 viewport:\n%s" (Browser.StaticRender.toText ops)
        total <- total + int64 ops.Length
    total

let flexResponsiveImagesBench (iterations: int) =
    let html =
        "<!doctype html><style>body{margin:0}section{display:flex;width:200px;gap:20px}"
        + "section div{flex-basis:50%}img{display:block}"
        + "#fluid{width:100%}#capped{width:400px;max-width:100%}</style><section>"
        + "<div><img id=fluid src=wide.png></div><div><img id=capped src=wide.png></div></section>"
    Browser.StaticRender.installOracleHost ()
    let mutable total = 0L
    for _ in 1 .. iterations do
        let store = Browser.ResourceStore.create ()
        let bitmap: Browser.DrawOp.ImageBitmap = { W = 400; H = 200; Pixels = box 1 }
        Browser.ResourceStore.deliverImage store "wide.png" (Browser.ResourceStore.Decoded bitmap)
        Browser.ResourceStore.install store
        let ops = Browser.StaticRender.render html 200.0 120.0
        let images = ops |> List.choose (function Browser.DrawOp.DrawImage(x, y, w, h, _) -> Some (x, y, w, h) | _ -> None)
        if images <> [ (0.0, 0.0, 90.0, 45.0); (110.0, 0.0, 90.0, 45.0) ] then
            failwithf "Responsive images did not fit their flex columns: %A" images
        total <- total + int64 ops.Length
    Browser.ResourceStore.install (Browser.ResourceStore.offline "oracle host: no resources")
    total

/// The static document path of the engine in the VM (docs/ARCHITECTURE-BOUNDARY.md, plan for item
/// 5): HTML to display list through Browser.StaticRender under the oracle's host, scored on the
/// canonical text form the oracle compares.
let staticRenderBench (iterations: int) =
    let html =
        "<html><head><style>body{margin:8px;font-family:sans-serif} .box{display:flex;gap:6px;padding:4px;border:2px solid #369;background:#eef}"
        + " .box div{flex:1;padding:3px;background:rgb(200,220,240)} h1{font-size:24px;color:#a00} ul{margin:4px 0} a{color:#06c;text-decoration:underline}</style></head>"
        + "<body><h1>Static render</h1><p>The engine in the VM renders <a href='#'>this page</a> without scripts, from its HTML to the display list.</p>"
        + "<div class='box'><div>one</div><div>two two</div><div>three three three</div></div>"
        + "<ul><li>first item</li><li>second, a longer item that wraps across the line at this width</li></ul>"
        + "<table border='1'><tr><td>a</td><td>bb</td></tr><tr><td colspan='2'>wide cell</td></tr></table></body></html>"
    Browser.StaticRender.installOracleHost ()
    let mutable total = 0L
    for i in 1 .. iterations do
        let text = Browser.StaticRender.toText (Browser.StaticRender.render html 480.0 360.0)
        let mutable h = int64 text.Length
        for c in text do
            h <- h * 31L + int64 c
        total <- total * 7L + h + int64 i
    total

/// SVG images: Paint reaches its SVG renderer through a function slot that a module-level `do` at
/// the end of engine/Paint.fs fills. An SVG file and an SVG data URL, delivered to the store as the
/// host delivers them, are painted to the display list: their shapes, not only their size.
let svgImagePaintBench (iterations: int) =
    let markup (color: string) =
        "<svg xmlns='http://www.w3.org/2000/svg' width='40' height='30' viewBox='0 0 40 30'>"
        + "<rect x='2' y='3' width='30' height='20' fill='" + color + "'/><circle cx='30' cy='15' r='8' fill='#0a8'/></svg>"
    let dataUrl = "data:image/svg+xml,%3Csvg%3E"
    let html =
        "<html><head><style>body{margin:0} img{position:absolute;top:5px}</style></head><body>"
        + "<img src='shape.svg' style='left:4px;width:80px;height:60px'>"
        + "<img src='" + dataUrl + "' style='left:100px'></body></html>"
    Browser.StaticRender.installOracleHost ()
    let mutable total = 0L
    for i in 1 .. iterations do
        let store = Browser.ResourceStore.create ()
        Browser.ResourceStore.deliverImage store "shape.svg" (Browser.ResourceStore.Undecoded ("image/svg+xml", markup "rgb(200,10,140)"))
        Browser.ResourceStore.deliverImage store dataUrl (Browser.ResourceStore.Undecoded ("", markup "#123456"))
        Browser.ResourceStore.install store
        let text = Browser.StaticRender.toText (Browser.StaticRender.render html 300.0 200.0)
        // Both images' own fill colours are in the display list, or the row fails on either leg.
        if not (text.Contains "SetFillColor #200,10,140,255" && text.Contains "SetFillColor #18,52,86,255") then
            failwithf "svgImagePaintBench: an SVG image drew nothing:\n%s" text
        let mutable h = int64 text.Length
        for c in text do
            h <- h * 31L + int64 c
        total <- total * 7L + h + int64 i + int64 (text.Split('\n').Length) * 1000003L
    Browser.ResourceStore.install (Browser.ResourceStore.offline "oracle host: no resources")
    total

let videoIntrinsicSizeBench (iterations: int) =
    let html =
        "<!doctype html><style>body{margin:0}section{display:flex;width:320px;align-items:flex-start}"
        + "video{display:block} #wide{width:100%} #tall{height:60px}</style>"
        + "<section><video id=wide poster=poster.png></video></section>"
        + "<video id=tall poster=poster.png></video>"
    Browser.StaticRender.installOracleHost ()
    let mutable total = 0L
    for i in 1 .. iterations do
        let store = Browser.ResourceStore.create ()
        let bitmap: Browser.DrawOp.ImageBitmap = { W = 40; H = 30; Pixels = box 1 }
        Browser.ResourceStore.deliverImage store "poster.png" (Browser.ResourceStore.Decoded bitmap)
        Browser.ResourceStore.install store
        let ops = Browser.StaticRender.render html 320.0 400.0
        let images = ops |> List.choose (function Browser.DrawOp.DrawImage(x, y, w, h, _) -> Some (x, y, w, h) | _ -> None)
        if images <> [ (0.0, 0.0, 320.0, 240.0); (0.0, 240.0, 80.0, 60.0) ] then
            failwithf "Unexpected width- and height-constrained video poster placement: %A" images
        total <- total * 7L + int64 ops.Length + int64 i
    Browser.ResourceStore.install (Browser.ResourceStore.offline "oracle host: no resources")
    total

/// A string pattern against the empty literal, and the unitless zero it decides (`margin: 0` is
/// Length (0.0, "")). Found by App --engine-diff on the sim suite: `match s with "" -> ...` never
/// took that branch on the typed leg.
let emptyStringMatchBench (iterations: int) =
    let classify (u: string) =
        match u with
        | "px" | "" -> 1L
        | "em" -> 2L
        | _ -> 3L
    let alone (u: string) = match u with | "" -> 5L | _ -> 7L
    let mutable total = 0L
    for i in 1 .. iterations do
        let made = "8px".Substring(3)
        for u in [ "px"; ""; "em"; made; "e" ] do
            total <- total * 7L + classify u * 3L + alone u
        let resolved = Browser.Units.resolve Browser.Units.Context.defaults (Browser.CssParser.Length (0.0, ""))
        total <- total * 11L + (match resolved with Some v -> int64 v + 1L | None -> 0L) + int64 i
    total

/// The empty literal in other places, and strings that are null at run time: tuple and union
/// patterns, `when` guards, `null` and "" patterns together, `=` / `<>` / String.Equals against
/// "" and a longer literal, and `compare` / `=` on null strings (a null sorts first). Before the
/// fix the typed leg compared a null-or-empty test with str_eq, which reads its operands as strings.
type EmptyPatternTok =
    | Word of string
    | Pair of string * int
    | Eof

let emptyStringPatternVariantsBench (iterations: int) =
    let tupled (a: string, b: string) =
        match a, b with
        | "", "" -> 1L
        | "", _ -> 2L
        | _, "" -> 3L
        | "ab", "cd" -> 4L
        | _ -> 5L
    let ofTok (t: EmptyPatternTok) =
        match t with
        | Word "" -> 10L
        | Word "longer-word" -> 11L
        | Word _ -> 12L
        | Pair ("", n) -> 20L + int64 n
        | Pair (_, n) -> 30L + int64 n
        | Eof -> 40L
    let guarded (s: string) =
        match s with
        | x when x = "" -> 1L
        | x when x.Length = 1 -> 2L
        | _ -> 3L
    let nullable (s: string) =
        match s with
        | null -> 1L
        | "" -> 2L
        | "a-long-literal" -> 3L
        | _ -> 4L
    let ops (s: string) =
        (if s = "" then 1L else 0L)
        + (if "" = s then 2L else 0L)
        + (if s <> "" then 4L else 0L)
        + (if s = null then 8L else 0L)
        + (if isNull s then 16L else 0L)
        + (if System.String.IsNullOrEmpty s then 32L else 0L)
        + (if s = "a-long-literal" then 64L else 0L)
        + (if System.String.Equals(s, "") then 128L else 0L)
        + (if s = String.replicate 0 "x" then 256L else 0L)
    let mutable total = 0L
    for i in 1 .. iterations do
        let empty = "8px".Substring(3)
        let longer = "a-long-literal!".Substring(0, 14)
        let values : string list = [ ""; empty; "a"; "ab"; longer; null ]
        for a in values do
            total <- total * 3L + nullable a + ops a * 5L
            if not (isNull a) then total <- total * 7L + guarded a
            for b in [ ""; empty; "cd"; "ab" ] do
                total <- total * 5L + tupled (a, b)
            for b in values do
                total <- total * 13L + (let c = compare a b in if c < 0 then 1L elif c > 0 then 2L else 0L) + (if a = b then 100L else 0L)
        for t in [ Word ""; Word empty; Word "longer-word"; Word "x"; Pair ("", 3); Pair (empty, 4); Pair ("q", 5); Eof ] do
            total <- total * 11L + ofTok t
        total <- total + int64 i
    total

/// `String.Split` with string separators, as Cascade.evaluateSupportsCondition used it on
/// `@supports ((a:none) or (b:none))` (found by App --engine-diff on Wikipedia: the VM stack
/// overflowed, because the `string[]` overload returned the input whole). Every overload: several
/// separators (the first that matches at a position wins), a count, RemoveEmptyEntries and
/// TrimEntries, the whitespace split of an empty separator array, an empty separator string, char
/// separators with a count (Cascade's unicode-range `Split([|'-'|], 2, TrimEntries)`).
let stringArraySeparatorSplitBench (iterations: int) =
    let shape (parts: string[]) =
        let mutable h = int64 parts.Length
        for p in parts do h <- h * 31L + int64 p.Length + (if p.Length > 0 then int64 p.[0] else 0L)
        h
    let mutable total = 0L
    for i in 1 .. iterations do
        let c = (" ((-webkit-mask-image:none) or (mask-image:none)) ").Trim()
        total <- total * 7L + shape (c.Split([| ") or (" |], System.StringSplitOptions.RemoveEmptyEntries))
        total <- total * 7L + shape (c.Split([| ") or (" |], System.StringSplitOptions.None))
        total <- total * 7L + shape ("a, b,, c".Split([| ", " |], System.StringSplitOptions.None))
        total <- total * 7L + shape ("a, b;; c, ".Split([| ", "; ";; " |], System.StringSplitOptions.RemoveEmptyEntries))
        let none = System.StringSplitOptions.None
        let remove = System.StringSplitOptions.RemoveEmptyEntries
        let trim = System.StringSplitOptions.TrimEntries
        let both = remove ||| trim
        for text in [ ""; " "; "a"; "a, ,b,,c"; " a - b - c "; ",,x,,"; "abab"; "a\tb  c\n"; "one; two ;three" ] do
            for options in [ none; remove; trim; both ] do
                total <- total * 7L + shape (text.Split([| ","; ";" |], options))
                total <- total * 7L + shape (text.Split([| ", "; "," |], 2, options))
                total <- total * 7L + shape (text.Split([| "b"; "ab" |], 3, options))
                total <- total * 7L + shape (text.Split(([||]: string[]), options))
                total <- total * 7L + shape (text.Split([| ""; "-" |], options))
                total <- total * 7L + shape (text.Split("", options))
                total <- total * 7L + shape (text.Split(",", 2, options))
                total <- total * 7L + shape (text.Split([| '-'; ',' |], 2, options))
                total <- total * 7L + shape (("a>??b\u00a0," + text).Split([| '>'; ','; '\000' |], 3, options))
                total <- total * 7L + shape (("a>??b\u00a0," + text).Split([| '>'; '?'; '\u00a0' |], 3, options))
                total <- total * 7L + shape (text.Split([| ','; ' ' |], options))
                total <- total * 7L + shape (text.Split(',', options))
                total <- total * 7L + shape (text.Split(' ', 2, options))
            total <- total * 7L + shape (text.Split([| ","; ";" |], 0, none))
            total <- total * 7L + shape (text.Split([| ","; ";" |], 1, trim))
            total <- total * 7L + shape (text.Split())
            let seps = text.ToCharArray() |> Array.filter (fun c -> c = ',' || c = ' ')
            total <- total * 7L + shape (text.Split(seps, remove))
        total <- total * 7L + (try shape ("a,b".Split([| "," |], -1, none)) with :? System.ArgumentOutOfRangeException -> 99L)
        total <- total + int64 i
    total

/// The single-string overload the engine uses instead (a sweep row: green).
let stringSeparatorSplitBench (iterations: int) =
    let shape (parts: string[]) =
        let mutable h = int64 parts.Length
        for p in parts do h <- h * 31L + int64 p.Length + (if p.Length > 0 then int64 p.[0] else 0L)
        h
    let mutable total = 0L
    for i in 1 .. iterations do
        let c = (" ((-webkit-mask-image:none) or (mask-image:none)) ").Trim()
        total <- total * 7L + shape (c.Split(") or (", System.StringSplitOptions.RemoveEmptyEntries))
        total <- total * 7L + shape (c.Split(") or (", System.StringSplitOptions.None))
        total <- total * 7L + shape ("(a) and (b) and ((c))".Split(") and (", System.StringSplitOptions.RemoveEmptyEntries))
        total <- total * 7L + shape ("x) and () and (y".Split(") and (", System.StringSplitOptions.RemoveEmptyEntries))
        total <- total * 7L + shape ("a, b,, c".Split(", "))
        total <- total + int64 i
    total

/// Trim / TrimStart / TrimEnd with several characters (a `params char[]`), as IncrementalLayout's
/// parseAttrFloat strips units (`"100%".TrimEnd('p', 'x', 'e', 'm', '%')`).
let trimCharsParamsBench (iterations: int) =
    let units (s: string) = s.TrimEnd('p', 'x', 'e', 'm', '%')
    let mutable total = 0L
    for i in 1 .. iterations do
        for s in [ "100%"; "300px"; "2em"; "12"; "x%"; ""; "pxp" ] do
            let t = units s
            total <- total * 7L + int64 t.Length + (if t.Length > 0 then int64 t.[t.Length - 1] else 0L)
        total <- total * 7L + int64 ("xx  abc  xx".TrimStart(' ', 'x').Length)
        total <- total * 7L + int64 ("ab-cd-ba".Trim('a', 'b').Length)
        total <- total * 7L + int64 ("100%".TrimEnd([| '%'; 'p' |]).Length)
        total <- total + int64 i
    total

/// `float s` (Double.Parse) on text that is not a number must throw FormatException, and
/// `Double.TryParse` must return false; the engine relies on both (`try Some (float s) with _ ->
/// None` in IncrementalLayout's parseAttrFloat; `Double.TryParse(h.TrimEnd('p','x'))` in
/// Cascade.applyPresentationalAttributes, where `height="100%"` must NOT parse). Found by App
/// --engine-diff on react.dev: <svg width="100%" height="100%"> got height 100px in the VM (the
/// logo 112x100 instead of 112x112, the page 12px shorter), because the parse read a numeric
/// prefix as JS parseFloat does. Also the NumberStyles: TryParse(s) and Double.Parse(s) accept
/// thousands separators, `float s` and TryParse(s, NumberStyles.Float, ..) do not (but `float`
/// drops every '_'); the NaN / Infinity symbols in any case, with a sign.
let floatParseInvalidBench (iterations: int) =
    let num (s: string) = try Some (float s) with _ -> None
    let mutable total = 0L
    for i in 1 .. iterations do
        for s in [ ""; " "; "x"; "-"; "."; "1e"; "12"; " 7 "; "1.5"; "-0.25"; "1e3" ] do
            total <- total * 7L + (match num s with Some v when System.Double.IsNaN v -> 3L | Some v -> 5L + int64 (v * 4.0) | None -> 1L)
        for s in [ "100%"; "12px"; ""; "1.5"; "-3"; "4 5"; "7e" ] do
            match System.Double.TryParse s with
            | true, v -> total <- total * 11L + 2L + int64 (v * 4.0)
            | _ -> total <- total * 11L + 1L
        let code (v: float) =
            if System.Double.IsNaN v then 3L
            elif v > 1e308 then 4L
            elif v < -1e308 then 6L
            elif abs v >= 1e15 then 7L + int64 (v / 1e12)
            else 8L + int64 (v * 16.0) + (if v = 0.0 && 1.0 / v < 0.0 then 1L else 0L)
        for s in [ "1,000"; ",5"; "1,"; "1,,5"; "1.5,3"; "1e+"; " - 1"; "-0"; "1."; ".5e-2"; "1E+05"; "0x10"
                   "nan"; " NaN "; "+Infinity"; "-infinity"; "-NaN"; "Infinityx"; "\u00A0NaN"; "\u00A01"; "(1)"
                   "1-"; "+-1"; "1 e5"; "00012.5000"; "\t7\r\n"; "1e1000"; "-1e1000"; "1e-400"; "1_000"; "_1"
                   "0.1"; "0.3"; "2.675"; "123.456"; "1e22"; "1e23"; "9007199254740993"; "0.30000000000000004" ] do
            total <- total * 13L + (try code (float s) with :? System.FormatException -> 1L)
            total <- total * 13L + (try code (System.Double.Parse s) with :? System.FormatException -> 1L)
            total <- total * 13L + (match System.Double.TryParse s with | true, v -> code v | _ -> 2L)
            total <- total * 13L
                     + (match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                        | true, v -> code v
                        | _ -> 2L)
            let mutable parsed = 0.0
            total <- total * 13L + (if System.Double.TryParse(s, &parsed) then code parsed else 5L + code parsed)
        // Correctly rounded (the literals are the compiler's own parse).
        for s, v in [ "0.1", 0.1; "0.3", 0.3; "2.675", 2.675; "1e23", 1e23; "0.30000000000000004", 0.30000000000000004
                      "123.456", 123.456; "33.333333333333336", 33.333333333333336; "1.5e-10", 1.5e-10; "-7.25E+3", -7250.0 ] do
            total <- total * 3L + (if float s = v then 1L else 0L) + (if System.Double.Parse s = v then 1L else 0L)
        total <- total + int64 i
    total

/// `Math.Round(x, MidpointRounding.AwayFromZero)` (CssParser.roundByte: rgba alpha and color
/// channels). TypedLower used to lower the two-argument Round as `Math.Round(x, digits)`, so the
/// MidpointRounding constant (AwayFromZero = 1) reached it as one decimal digit: 221.85 stayed
/// 221.9 and `byte` truncated it to 221 (.NET 222). Found by App --engine-diff on
/// docs.python.org: rgba(255,255,255,0.7) gave alpha 178 instead of 179. Every mode, with and
/// without digits.
let mathRoundMidpointBench (iterations: int) =
    let mutable total = 0L
    for i in 1 .. iterations do
        for x in [ 0.7 * 255.0; 0.87 * 255.0; 2.5; -2.5; 3.5; 0.49; 127.5; 1.25 ] do
            let away = System.Math.Round(x, System.MidpointRounding.AwayFromZero)
            let even = System.Math.Round(x, System.MidpointRounding.ToEven)
            let digits = System.Math.Round(x, 1)
            total <- total * 7L + int64 (away * 8.0) + int64 (even * 8.0) * 3L + int64 (digits * 8.0) * 5L
            total <- total * 3L + int64 (byte (min 255.0 (max 0.0 away)))
        for x in [ 2.5; -2.5; 0.5; -0.5; 1.5; 0.49999999999999994; -0.2; 1.005; 2.675; -2.675; 0.125; 1e16 + 2.0; 4503599627370495.5 ] do
            let f (v: float) =
                (if abs v >= 1e15 then int64 (v - 4e15) else int64 (v * 1000.0))
                + (if v = 0.0 && 1.0 / v < 0.0 then 7L else 0L)
            for mode in [ System.MidpointRounding.ToEven; System.MidpointRounding.AwayFromZero; System.MidpointRounding.ToZero
                          System.MidpointRounding.ToNegativeInfinity; System.MidpointRounding.ToPositiveInfinity ] do
                total <- total * 5L + f (System.Math.Round(x, mode))
                total <- total * 5L + f (System.Math.Round(x, 2, mode))
            total <- total * 5L + f (System.Math.Round(x, 2)) + f (System.Math.Round x) + f (round x)
            total <- total * 5L + f (System.Math.Round(x, 1, System.MidpointRounding.AwayFromZero))
        total <- total + int64 i
    total

/// An iframe re-enters the engine's static HTML tokenizer while the mutable
/// parent parser is advancing. The child must retain its raw-text settings and
/// produce an accessible, parsed iframe document.
let vmNestedIframeBench (iterations: int) =
    let iframeUrl = "file:///child.html"
    let bodyStyle = "margin:8px;background:#b4edbc;font:20px sans-serif"
    let bodyText = "VM iframe content"
    let childHtml =
        "<!doctype html><html><body style='" + bodyStyle + "'>" + bodyText + "</body></html>"
    let parentHtml =
        "<!doctype html><html><body><iframe src='" + iframeUrl + "'></iframe></body></html>"
    let host: Browser.VmDocument.Host =
        { Resolve = fun _ target -> target
          Fetch = fun url -> Ok (childHtml, url)
          FetchSheets = fun _ -> ()
          FetchScript = fun url -> Ok (Some (Browser.VmDocument.ScriptText childHtml, url))
          FontFace = fun _ -> Browser.VmDocument.FontFailed }
    let rec scoreDom node =
        match node with
        | Browser.Dom.Text text -> scoreText text * 3L + 1L
        | Browser.Dom.Comment text -> scoreText text * 5L + 2L
        | Browser.Dom.Element (tag, _, attrs, children) ->
            let mutable score = scoreText tag * 7L + int64 attrs.Length * 11L + int64 children.Length * 13L
            for key, value in attrs do
                score <- score + scoreText key * 17L + scoreText value * 19L
            for child in children do
                score <- score + scoreDom child * 23L
            score
    let rec findBody node =
        match node with
        | Browser.Dom.Element ("body", _, attrs, children) -> Some (attrs, children)
        | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick findBody
        | _ -> None
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        match Browser.VmDocument.create host "file:///parent.html" parentHtml with
        | Error reason -> failwith reason
        | Ok document ->
            match Browser.VmDocument.advance document with
            | Browser.VmDocument.ParsingComplete -> ()
            | Browser.VmDocument.WaitingResource when document.ParserFinished -> ()
            | _ -> failwith "Script-free iframe fixture did not finish parsing"
            if document.Iframes.Count <> 1 then failwith "missing iframe cache entry"
            match Map.tryFind iframeUrl document.Iframes with
            | Some (Ok frame) ->
                match findBody frame.Dom with
                | Some (attrs, children) ->
                    let style = attrs |> List.tryPick (fun (key, value) -> if key = "style" then Some value else None)
                    let text = children |> List.choose (function Browser.Dom.Text value -> Some value | _ -> None) |> String.concat ""
                    if style <> Some bodyStyle || text <> bodyText then failwith "incorrect iframe body"
                    checksum <- checksum + scoreDom frame.Dom + scoreText text * 29L
                                + scoreText bodyStyle * 31L + int64 document.Iframes.Count * 37L
                | None -> failwith "missing iframe body"
            | Some (Error reason) -> failwith reason
            | None -> failwith "missing iframe document"
    checksum

/// Exercise the mutable parser's real bound-node insertion path and resulting DOM.
let mutableParserDocumentBench (iterations: int) =
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        let factory = Browser.MutableDom.createFactory ()
        let state = Browser.HtmlParser.startMutableDocument factory "<!doctype html><html><head></head><body><div>hello</div></body></html>"
        match Browser.HtmlParser.advanceMutableDocument state with
        | Browser.HtmlParser.Complete -> ()
        | _ -> failwith "script-free mutable document did not complete"
        match state.DocumentElement, state.Head, state.Body with
        | Some html, Some head, Some body ->
            match body.children with
            | [ div ] ->
                match div.kind, div.children with
                | Browser.MutableDom.ElementNode ("div", _, _, _), [ text ] ->
                    match text.kind, text.parent, div.parent, body.parent, head.parent with
                    | Browser.MutableDom.TextNode "hello", Some textParent, Some divParent, Some bodyParent, Some headParent
                        when obj.ReferenceEquals(textParent, div) && obj.ReferenceEquals(divParent, body)
                             && obj.ReferenceEquals(bodyParent, html) && obj.ReferenceEquals(headParent, html) ->
                        checksum <- checksum + int64 factory.nextId
                    | _ -> failwith "incorrect mutable document text or parent links"
                | _ -> failwith "incorrect mutable document body"
            | _ -> failwith "incorrect mutable document children"
        | _ -> failwith "missing mutable document elements"
    checksum

// ---------------------------------------------------------------------------
// Fonts in the engine (engine/Fonts.fs): selection, measurement, metrics, glyph positions,
// shaping, per-glyph fallback, web fonts and synthetic bold, on small TrueType fonts built here
// (the VM has no file system). Both legs parse the same bytes and must agree on every number.
// ---------------------------------------------------------------------------

/// A minimal sfnt: head, hhea, maxp, hmtx and a format 12 cmap mapping `ranges` (first code
/// point, last code point) to consecutive glyphs from 1; glyph 0 is .notdef. `width g` is glyph
/// g's advance in units of a 1000-unit em.
let private buildFontWith (ranges: (int * int) list) (width: int -> int)
                          (extra: int -> (string -> ((int -> unit) -> (int -> unit) -> unit) -> unit) -> unit) : byte[] =
    let glyphCount = 1 + (ranges |> List.sumBy (fun (a, b) -> b - a + 1))
    let out = ResizeArray<byte>()
    let u16 (v: int) = out.Add(byte ((v >>> 8) &&& 255)); out.Add(byte (v &&& 255))
    let u32 (v: int) = u16 ((v >>> 16) &&& 65535); u16 (v &&& 65535)
    let tables = ResizeArray<string * byte[]>()
    let table (tag: string) (build: unit -> unit) =
        out.Clear()
        build ()
        tables.Add((tag, out.ToArray()))
    table "cmap" (fun () ->
        u16 0; u16 1
        u16 3; u16 10; u32 12
        u16 12; u16 0; u32 (16 + 12 * ranges.Length); u32 0; u32 ranges.Length
        let mutable glyph = 1
        for (a, b) in ranges do
            u32 a; u32 b; u32 glyph
            glyph <- glyph + (b - a + 1))
    table "head" (fun () ->
        u32 0x00010000; u32 0x00010000; u32 0; u32 0x5F0F3CF5; u16 0; u16 1000
        for _ in 1 .. 8 do u16 0
        u16 0; u16 65336; u16 1000; u16 900
        u16 0; u16 8; u16 2; u16 0; u16 0)
    table "hhea" (fun () ->
        u32 0x00010000; u16 800; u16 65336; u16 90
        u16 1000; u16 0; u16 0; u16 1000
        u16 1; u16 0; u16 0
        for _ in 1 .. 4 do u16 0
        u16 0; u16 glyphCount)
    table "hmtx" (fun () ->
        for g in 0 .. glyphCount - 1 do
            u16 (width g); u16 0)
    table "maxp" (fun () -> u32 0x00005000; u16 glyphCount)
    extra glyphCount (fun tag build -> table tag (fun () -> build u16 u32))
    let header = 12 + 16 * tables.Count
    let font = ResizeArray<byte>()
    let put16 (v: int) = font.Add(byte ((v >>> 8) &&& 255)); font.Add(byte (v &&& 255))
    let put32 (v: int) = put16 ((v >>> 16) &&& 65535); put16 (v &&& 65535)
    put32 0x00010000; put16 tables.Count; put16 64; put16 2; put16 16
    let mutable offset = header
    for (tag, data) in tables do
        for c in tag do font.Add(byte c)
        put32 0; put32 offset; put32 data.Length
        offset <- offset + ((data.Length + 3) / 4) * 4
    for (_, data) in tables do
        font.AddRange data
        for _ in 1 .. (((data.Length + 3) / 4) * 4 - data.Length) do font.Add 0uy
    font.ToArray()

let private buildFont (ranges: (int * int) list) (width: int -> int) : byte[] =
    buildFontWith ranges width (fun _ _ -> ())

/// A variable font: `buildFont` plus a wght axis 100..900 with its default at 100 (Noto Sans JP's
/// shape), an avar map (0.375 -> 0.5) and HVAR deltas `delta g` at wght 900.
let private buildVariableFont (ranges: (int * int) list) (width: int -> int) (delta: int -> int) : byte[] =
    buildFontWith ranges width (fun glyphCount table ->
        let f2dot14 (v: float) = int (System.Math.Round(v * 16384.0)) &&& 0xFFFF
        table "fvar" (fun u16 u32 ->
            u16 1; u16 0; u16 16; u16 2; u16 1; u16 20; u16 0; u16 8
            u32 0x77676874; u32 (100 <<< 16); u32 (100 <<< 16); u32 (900 <<< 16); u16 0; u16 256)
        table "avar" (fun u16 _ ->
            u16 1; u16 0; u16 0; u16 1
            u16 4
            for (a, b) in [ -1.0, -1.0; 0.0, 0.0; 0.375, 0.5; 1.0, 1.0 ] do
                u16 (f2dot14 a); u16 (f2dot14 b))
        table "HVAR" (fun u16 u32 ->
            u16 1; u16 0; u32 20; u32 0; u32 0; u32 0
            u16 1; u32 12; u16 1; u32 22
            u16 1; u16 1; u16 0; u16 16384; u16 16384
            u16 glyphCount; u16 1; u16 1; u16 0
            for g in 0 .. glyphCount - 1 do u16 (delta g &&& 0xFFFF)))

let private scoreOps (ops: Browser.DrawOp.DrawOp list) =
    let mutable acc = int64 ops.Length
    for op in ops do
        match op with
        | Browser.DrawOp.DrawGlyphs(ids, positions, face, size, weight, _, text) ->
            acc <- acc * 31L + int64 face * 7L + scaled size + int64 weight + int64 text.Length
            for i in 0 .. ids.Length - 1 do
                let x, y = positions.[i]
                acc <- acc * 17L + int64 ids.[i] + scaled x * 3L + scaled y
        | Browser.DrawOp.SetFont(families, size, weight, _) -> acc <- acc * 13L + int64 families.Length + scaled size + int64 weight
        | Browser.DrawOp.FillText(text, x, y) -> acc <- acc * 11L + int64 text.Length + scaled x + scaled y
        | _ -> acc <- acc * 5L + 1L
    acc

let fontsBench (iterations: int) =
    let latin = [ 32, 126 ]
    // Proportional (handle 1), monospace (2), Hebrew only (3), a web font with digits only (4).
    let proportional = buildFont latin (fun g -> if g = 0 then 500 else 300 + (g * 37) % 400)
    let monospace = buildFont latin (fun _ -> 601)
    let hebrew = buildFont [ 0x05D0, 0x05EA ] (fun g -> 450 + g * 3)
    let digits = buildFont [ 48, 57 ] (fun g -> 520 + g)
    let styleOf families size bold italic =
        { Browser.Style.Style.defaults with
            FontFamily = families; FontSize = size
            FontWeight = (if bold then Browser.Style.Bold else Browser.Style.Normal)
            FontStyle = (if italic then Browser.Style.Italic else Browser.Style.NormalStyle) }
    let mutable checksum = 0L
    for i in 1 .. iterations do
        let store = Browser.Fonts.create ()
        Browser.Fonts.install store
        Browser.TextMetrics.clearMeasurer ()
        // The catalog and every system answer: "mono" families are the monospace face, "hebrew"
        // the Hebrew one, everything else the proportional face; "absent" is not installed.
        Browser.Fonts.deliverCatalog store (Some 1)
        let answer (spec: string) =
            let family = spec.Split(':').[0]
            if family = "absent" then Browser.Fonts.makeSystemMatch (Some 1) [ "Proportional" ]
            elif family.Contains "mono" then Browser.Fonts.makeSystemMatch (Some 2) [ family ]
            elif family = "hebrew" then Browser.Fonts.makeSystemMatch (Some 3) [ family ]
            else Browser.Fonts.makeSystemMatch (Some 1) [ family ]
        let settle () =
            for key, spec in Browser.Fonts.pendingMatches store do Browser.Fonts.deliverMatch store key (answer spec)
            for handle in Browser.Fonts.pendingFaces store do
                match handle with
                | 1 -> Browser.Fonts.deliverFace store 1 proportional
                | 2 -> Browser.Fonts.deliverFace store 2 monospace
                | 3 -> Browser.Fonts.deliverFace store 3 hebrew
                | _ -> Browser.Fonts.failFace store handle "none"
        settle ()
        let texts = [ "Hello, world"; "abc def ghi"; "x"; ""; "Shalom שלום end"; "mixed 123 א" ]
        let families = [ [ "serif" ]; [ "monospace" ]; [ "hebrew"; "serif" ]; [ "absent"; "Web Digits"; "serif" ]; [ "Web Digits" ] ]
        // Everything twice: first with lookups pending (stand-ins), then settled.
        for round in 0 .. 1 do
            if round = 1 then
                Browser.Fonts.registerWebFont store "Web Digits" 400 false 4 digits |> ignore
                settle ()
            checksum <- checksum * 3L + int64 (Browser.Fonts.generation ())
            for fams in families do
                for bold in [ false; true ] do
                    for text in texts do
                        let style = styleOf fams (12.0 + float i) bold false
                        checksum <- checksum * 7L + scaled (Browser.TextMetrics.measureTextForStyle style text)
                        let m = Browser.TextMetrics.metricsForStyle style
                        checksum <- checksum * 5L + scaled m.Ascender + scaled m.Descender * 3L
                        for g in Browser.TextMetrics.glyphsForStyle style text do
                            checksum <- checksum * 3L + scaled g.XOffset + scaled g.Advance + int64 g.Cluster
                        match Browser.Fonts.shapeForRendering fams style.FontSize (if bold then 700 else 400) false text 10.0 20.0 with
                        | Some run ->
                            checksum <- checksum * 11L + int64 run.Face + scaled run.TotalAdvance + (if run.SyntheticBold then 1L else 2L)
                            for k in 0 .. run.GlyphIds.Length - 1 do
                                let x, y = run.Positions.[k]
                                checksum <- checksum * 13L + int64 run.GlyphIds.[k] + scaled x + scaled y
                        | None -> checksum <- checksum * 11L + 9L
                        checksum <- checksum * 19L + scoreOps (Browser.Fonts.fallbackTextOps fams style.FontSize (if bold then 700 else 400) false text 1.0 2.0)
        let faces, applied = Browser.Fonts.webFontStats store
        checksum <- checksum * 23L + int64 faces * 3L + int64 applied
        Browser.Fonts.install (Browser.Fonts.offline ())
    checksum

/// A real font's tables inflated (Rbt.OpenType.Inflate) into sfnt.
let fontInflateBench (iterations: int) =
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        let sfnt = Browser.FSharpFontFixture.sourceCodeProSfnt ()
        checksum <- checksum * 7L + int64 sfnt.Length
        for i in 0 .. sfnt.Length - 1 do
            checksum <- checksum * 31L + int64 sfnt.[i] + int64 i
    checksum

/// A real font (with GSUB and GPOS) registered as a web font,, measured and shaped in the engine.
let webFontShapingBench (iterations: int) =
    let sfnt = Browser.FSharpFontFixture.sourceCodeProSfnt ()
    let mutable checksum = 0L
    for i in 1 .. iterations do
        let store = Browser.Fonts.create ()
        Browser.Fonts.install store
        Browser.TextMetrics.clearMeasurer ()
        Browser.Fonts.deliverCatalog store None
        for key, _ in Browser.Fonts.pendingMatches store do
            Browser.Fonts.deliverMatch store key (Browser.Fonts.makeSystemMatch None [])
        checksum <- checksum * 3L + (if Browser.Fonts.registerWebFont store "Source Code Pro" 400 false 9 sfnt then 1L else 2L)
        for text in [ "let x = 42; // regular"; "office fluffy final"; "-> != => <= ->"; "Shalom שלום"; "éè ł ж" ] do
            for bold in [ false; true ] do
                let style =
                    { Browser.Style.Style.defaults with
                        FontFamily = [ "Source Code Pro"; "monospace" ]; FontSize = 13.0 + float i
                        FontWeight = (if bold then Browser.Style.Bold else Browser.Style.Normal) }
                checksum <- checksum * 7L + scaled (Browser.TextMetrics.measureTextForStyle style text)
                let m = Browser.TextMetrics.metricsForStyle style
                checksum <- checksum * 5L + scaled m.Ascender + scaled m.Descender * 3L
                match Browser.Fonts.shapeForRendering style.FontFamily style.FontSize (if bold then 700 else 400) false text 3.0 4.0 with
                | Some run ->
                    checksum <- checksum * 11L + int64 run.Face + scaled run.TotalAdvance + (if run.SyntheticBold then 1L else 2L)
                    for k in 0 .. run.GlyphIds.Length - 1 do
                        let x, y = run.Positions.[k]
                        checksum <- checksum * 13L + int64 run.GlyphIds.[k] + scaled x + scaled y
                | None -> checksum <- checksum * 11L + 9L
                checksum <- checksum * 19L + scoreOps (Browser.Fonts.fallbackTextOps style.FontFamily style.FontSize (if bold then 700 else 400) false text 1.0 2.0)
        Browser.Fonts.install (Browser.Fonts.offline ())
    checksum

/// @import rules (lobste.rs's system-system.css): parsed after the url rewrite the VM document
/// applies, with their media queries evaluated.
let cssImportBench (iterations: int) =
    let css =
        "/* system color scheme (system contrast) */\n\n@import url(\"assets/light-normal.css\"); /* default */\n"
        + "@import url(\"assets/light-high.css\") (not (prefers-color-scheme: dark)) and (prefers-contrast: more);\n"
        + "@import url(\"assets/dark-normal.css\") (prefers-color-scheme: dark) and (not (prefers-contrast: more));\n"
        + "@import 'plain.css' screen; @import url(x.css) layer(base); @import url(y.css) layer;\na { color: red }\n"
    let mutable total = 0L
    for i in 1 .. iterations do
        for text in [ css; CssScan.rewriteUrls (fun u -> "https://h/lob/" + u) css ] do
            let items = Browser.CssParser.parse text
            total <- total * 3L + int64 items.Length
            for item in items do
                match item with
                | ImportRule rule ->
                    total <- total * 5L + scoreText rule.Url
                    match rule.MediaQuery with
                    | Some m ->
                        total <- total * 7L + scoreText m + flag (Browser.Cascade.evaluateMediaQuery m 1024.0 768.0)
                    | None -> total <- total * 7L + 1L
                    match rule.Layer with
                    | Some AnonymousImportLayer -> total <- total * 11L + 1L
                    | Some (NamedImportLayer n) -> total <- total * 11L + scoreText n
                    | None -> total <- total * 11L + 2L
                | _ -> total <- total * 13L + 1L
        total <- total + int64 i
    total

/// The text fixes of branch text-fixes, through Browser.Fonts and Browser.Cascade in both builds:
/// caret offsets are glyph pens; display-order text (as layout hands it over) is shaped without a
/// second reordering; a variable face is measured at the requested weight (fvar, avar, HVAR); web
/// font load order and ranked registration; a measurement independent of earlier ones.
let textFixesBench (iterations: int) =
    let latin = [ 32, 126 ]
    let proportional = buildFont latin (fun g -> if g = 0 then 500 else 300 + (g * 37) % 400)
    let hebrew = buildFont [ 0x05D0, 0x05EA ] (fun g -> 450 + g * 3)
    let variable = buildVariableFont latin (fun g -> 500 + g * 5) (fun g -> 100 + g * 3)
    let mutable checksum = 0L
    for i in 1 .. iterations do
        let store = Browser.Fonts.create ()
        Browser.Fonts.install store
        Browser.TextMetrics.clearMeasurer ()
        Browser.Fonts.deliverCatalog store (Some 1)
        let settle () =
            for key, spec in Browser.Fonts.pendingMatches store do
                let family = spec.Split(':').[0]
                let face = if family = "hebrew" then 3 else 1
                Browser.Fonts.deliverMatch store key (Browser.Fonts.makeSystemMatch (Some face) [ family ])
            for handle in Browser.Fonts.pendingFaces store do
                match handle with
                | 1 -> Browser.Fonts.deliverFace store 1 proportional
                | 3 -> Browser.Fonts.deliverFace store 3 hebrew
                | _ -> Browser.Fonts.failFace store handle "none"
        Browser.Fonts.registerWebFontAt store 0 "Variable" 400 false 5 variable |> ignore
        Browser.Fonts.registerWebFontAt store 1 "Variable" 700 false 5 variable |> ignore
        for _ in 1 .. 2 do
            ignore (Browser.Fonts.resolvedFace [ "serif" ] 400 false)
            ignore (Browser.Fonts.resolvedFace [ "hebrew" ] 400 false)
            settle ()
        let styleOf families size weight =
            { Browser.Style.Style.defaults with FontFamily = families; FontSize = size; FontWeight = Browser.Style.Weight weight }
        // Caret offsets: the pens, each the sum of the advances before it.
        for text in [ "Wave office"; "a"; "" ] do
            let mutable pen = 0.0
            for g in Browser.TextMetrics.glyphsForStyle (styleOf [ "serif" ] (13.0 + float i) 400) text do
                checksum <- checksum * 3L + scaled g.XOffset + scaled g.Advance + (if abs (g.XOffset - pen) < 1e-9 then 1L else 2L)
                pen <- pen + g.Advance
        // Display order: "שלום" as layout hands it over (reversed) is drawn as it stands.
        for text in [ "םולש"; "abc בא def"; "א 12 ב" ] do
            match Browser.Fonts.shapeForRendering [ "hebrew"; "serif" ] 16.0 400 false text 0.0 0.0 with
            | Some run ->
                for k in 0 .. run.GlyphIds.Length - 1 do
                    checksum <- checksum * 13L + int64 run.GlyphIds.[k] + scaled (fst run.Positions.[k])
            | None -> checksum <- checksum * 13L + 7L
            checksum <- checksum * 19L + scoreOps (Browser.Fonts.fallbackTextOps [ "hebrew"; "serif" ] 16.0 400 false text 1.0 2.0)
        // A variable face at several weights: advances move with wght (avar-mapped HVAR).
        for weight in [ 100; 250; 400; 700; 900 ] do
            let style = styleOf [ "Variable" ] 20.0 weight
            checksum <- checksum * 7L + scaled (Browser.TextMetrics.measureTextForStyle style "Wave A0")
            match Browser.Fonts.shapeForRendering [ "Variable" ] 20.0 weight false "Wave" 0.0 0.0 with
            | Some run -> checksum <- checksum * 11L + int64 run.Weight + scaled run.TotalAdvance
            | None -> checksum <- checksum * 11L + 9L
        let axis : Rbt.OpenType.Variation.VariationAxis = { Tag = "wght"; MinValue = 100.0; DefaultValue = 100.0; MaxValue = 900.0; NameID = 0 }
        for weight in [ 50; 100; 1000 ] do
            checksum <- checksum * 5L + (match Browser.Fonts.weightCoordinate [| axis |] weight with
                                         | Some c -> int64 c
                                         | None -> 3L)
        // Web font load order and ranked registration.
        let face family src weight weightMax ranges : Browser.Cascade.FontFaceDescriptor =
            { Family = family; Src = src; Weight = weight; WeightMax = weightMax; Style = "normal"; UnicodeRanges = ranges }
        let loads =
            Browser.Cascade.webFontLoads
                (fun url -> if url.Contains "blocked" then None else Some ("https://f.example/" + url))
                [ face "Web" "url(web-cyrillic.woff2)" 400 400 [ 0x400, 0x4FF ]
                  face "Web" "url(web-latin-ext.woff2)" 400 400 [ 0x100, 0x24F ]
                  face "Web" "url(web-latin.woff2), url(web-latin.ttf)" 400 400 [ 0x0, 0xFF ]
                  face "Web" "url(web-latin-copy.woff2)" 400 400 [ 0x0, 0xFF ]
                  face "Web" "url(blocked.woff2)" 400 400 [ 0x370, 0x3FF ]
                  face "Var" "url(var-latin.ttf)" 100 900 []
                  face "Var" "url(var-latin-ext.ttf)" 100 900 [] ]
        for load in loads do
            checksum <- checksum * 29L + scoreText load.Url + int64 load.Weight * 3L + int64 load.Rank + scoreText load.Key
        Browser.Fonts.registerWebFontAt store 6 "Ranked" 400 false 1 proportional |> ignore
        checksum <- checksum * 3L + int64 (Browser.Fonts.resolvedFace [ "Ranked" ] 400 false |> Option.defaultValue 0)
        Browser.Fonts.registerWebFontAt store 0 "Ranked" 400 false 3 hebrew |> ignore
        checksum <- checksum * 3L + int64 (Browser.Fonts.resolvedFace [ "Ranked" ] 400 false |> Option.defaultValue 0)
        // History: the same width at 16 px after other sizes as alone in a new store.
        let text = "The quick brown fox jumps over the lazy dog 0123456789"
        let mutable afterOthers = 0.0
        for size in [ 7.3; 13.0; 16.0 ] do
            afterOthers <- Browser.TextMetrics.measureTextForStyle (styleOf [ "serif" ] size 400) text
        let fresh = Browser.Fonts.create ()
        Browser.Fonts.install fresh
        Browser.Fonts.deliverCatalog fresh (Some 1)
        Browser.Fonts.deliverFace fresh 1 proportional
        let alone = Browser.TextMetrics.measureTextForStyle (styleOf [ "nothing-installed" ] 16.0 400) text
        checksum <- checksum * 31L + int64 (afterOthers * 1e9) + (if afterOthers = alone then 1L else 2L)
        Browser.Fonts.install (Browser.Fonts.offline ())
    checksum

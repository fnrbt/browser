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
    + scoreTexts (CssScan.doubleQuotedStrings s) * 13L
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
                root 400.0 Map.empty sheet Browser.Units.Context.defaults Map.empty stats None None None [] [] [] []
        let rec score (b: Browser.IncrementalLayout.MLayoutBox) =
            scaled b.x + scaled b.y * 3L + scaled b.width * 5L + scaled b.height * 7L
            + (b.children |> List.sumBy score) * 11L
        total <- total + score box + int64 stats.layoutsComputed * 1000003L + int64 i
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
          Browser.CssParser.Length (13.0, "px"); Browser.CssParser.Var ("--size", None) ]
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
          FetchScript = fun url -> Ok (Some (childHtml, url))
          FontFace = fun _ _ _ _ -> () }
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

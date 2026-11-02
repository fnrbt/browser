open Browser
open Browser.Dom
open Browser.HtmlParser
open Browser.CssParser
open Browser.MutableDom
open Browser.IncrementalLayout
open Browser.Paint
open Browser.RendererBackend

[<EntryPoint>]
let main args =
    Browser.FontCache.installLayoutMeasurer ()
    // Read HTML from file or use demo
    let (html, css) =
        if args.Length > 0 && System.IO.File.Exists(args.[0]) then
            let fullHtml = System.IO.File.ReadAllText(args.[0])
            // Extract CSS from <style> tags
            let styleStart = fullHtml.IndexOf("<style>")
            let styleEnd = fullHtml.IndexOf("</style>")
            let extractedCss =
                if styleStart >= 0 && styleEnd > styleStart then
                    fullHtml.Substring(styleStart + 7, styleEnd - styleStart - 7)
                else
                    ""
            // Remove style tags from HTML
            let cleanHtml =
                if styleStart >= 0 && styleEnd > styleStart then
                    fullHtml.Substring(0, styleStart) + fullHtml.Substring(styleEnd + 8)
                else
                    fullHtml
            (cleanHtml, extractedCss)
        else
            // Demo HTML and CSS
            let demoHtml = """
    <div class="container">
        <div class="header">
            <h1>Browser Engine Demo</h1>
        </div>
        <div class="content">
            <p class="intro">
                This is a real HTML/CSS layout engine!
            </p>
            <p>
                It supports: <span class="highlight">cascading styles</span>,
                <span class="highlight">specificity</span>, and
                <span class="highlight">inheritance</span>.
            </p>
            <div class="box">Nested boxes work too!</div>
        </div>
    </div>
    """
            let demoCss = """
    .container {
        padding: 20px;
        margin: 10px;
        background-color: #f5f5f5;
    }

    .header {
        margin: 0px;
        padding: 15px;
        background-color: #333;
    }

    h1 {
        margin: 0px;
        font-size: 24px;
        color: white;
    }

    .content {
        padding: 20px;
        background-color: white;
    }

    .intro {
        font-size: 20px;
        color: #0066cc;
    }

    p {
        margin: 10px;
        font-size: 16px;
        color: #333;
    }

    .highlight {
        background-color: yellow;
        font-weight: bold;
    }

    .box {
        margin: 15px;
        padding: 20px;
        background-color: #e0e0e0;
    }
    """
            (demoHtml, demoCss)

    printfn "=== Parsing HTML and CSS ==="
    let dom = HtmlParser.parse html
    let stylesheet = CssParser.parse css
    printfn "Parsed DOM and %d CSS rules\n" stylesheet.Length

    printfn "=== Converting to MutableDom ==="
    let factory = createFactory()
    let mutableRoot = fromDomNode factory dom
    printfn "Converted to mutable DOM with %d nodes\n" factory.nextId

    printfn "=== Layout Phase ==="
    let ctx = Units.Context.defaults
    let stats = createStats()
    let (layoutBox, _) = layoutIncremental mutableRoot 1200.0 Map.empty stylesheet ctx Map.empty stats None None None [] [] [] []
    printfn "Layout complete: %.0fx%.0f (computed: %d, cache hits: %d)\n" layoutBox.width layoutBox.height stats.layoutsComputed stats.cacheHits

    printfn "=== Paint Phase ==="
    let drawOps = paint layoutBox
    printfn "Generated %d draw operations\n" drawOps.Length

    printfn "=== Render Phase ==="
    let outputPath = "output.png"
    printfn "Generated %d ops (render to %s requires app entry point)" drawOps.Length outputPath

    printfn "\n✓ Phase 0.1 Complete: CSS Cascade & Specificity"
    printfn "  - Selector matching"
    printfn "  - Specificity calculation"
    printfn "  - Cascade algorithm"
    printfn "  - Property inheritance"
    printfn "  - Initial values"

    printfn "\n✓ Phase 0.2 Complete: Unit System"
    printfn "  - Absolute units: px, pt, cm, mm, in"
    printfn "  - Relative units: em, rem"
    printfn "  - Viewport units: vw, vh, vmin, vmax"
    printfn "  - Percentage: %%"
    printfn "  - calc() expressions"

    printfn "\n✓ Phase 0.3 Complete: Box Model"
    printfn "  - Per-side padding/margin (top, right, bottom, left)"
    printfn "  - Borders with width, style, color"
    printfn "  - Border styles: solid, dashed, dotted, double"
    printfn "  - Box-sizing: content-box, border-box"
    printfn "  - Width/height constraints: min/max"

    printfn "\n✓ Phase 1.1 Complete: Text Layout Improvements"
    printfn "  - Word breaking (split on whitespace)"
    printfn "  - Line wrapping with word boundaries"
    printfn "  - text-align: left, center, right, justify"
    printfn "  - white-space: normal, nowrap, pre, pre-wrap"
    printfn "  - line-height support"

    printfn "\n✓ Phase 1.2 Complete: Typography & Text Decoration"
    printfn "  - font-weight: normal, bold, 100-900"
    printfn "  - font-style: normal, italic, oblique"
    printfn "  - text-decoration: underline, line-through, overline"
    printfn "  - text-transform: uppercase, lowercase, capitalize"
    printfn "  - letter-spacing, word-spacing"

    0

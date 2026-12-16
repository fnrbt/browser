module Rbt.Html.Engine.Tests

open System
open Browser

let private assertTrue (label: string) (cond: bool) =
    if not cond then failwithf "ASSERTION FAILED: %s" label

let private layoutDoc (html: string) (css: string) (w: float) (h: float) =
    let dom = HtmlParser.parse html
    let root = MutableDom.fromDomNode (MutableDom.createFactory ()) dom
    let uaSheet = CssParser.parse UserAgentCss.css
    Cascade.documentUaRuleCount <- uaSheet.Length
    Cascade.documentUserRuleCount <- 0
    let sheet = uaSheet @ CssParser.parse css
    let ctx = { Units.Context.defaults with ViewportWidth = w; ViewportHeight = h }
    let stats = IncrementalLayout.createStats ()
    let (box, _, _, _) = IncrementalLayout.layoutRootOptimized root w h sheet ctx Map.empty stats
    root, box

[<EntryPoint>]
let main _argv =
    StaticRender.installOracleHost ()

    // 1. HTML + CSS Flexbox/Grid layout -> FillRect + FillText display list
    let flexOps =
        StaticRender.renderDocument
            "<div id='box' style='display:flex;gap:8px;padding:10px;background:#112233'><span style='color:#fff'>Hello</span><span>World</span></div>"
            "" 400.0 200.0
    let flexText = StaticRender.toText flexOps
    assertTrue "flexbox produces FillRect" (flexText.Contains("FillRect"))
    assertTrue "flexbox produces FillText" (flexText.Contains("FillText"))

    // 2. Inline SVG -> path/rect draw ops
    let svgOps =
        StaticRender.renderDocument
            "<svg width='40' height='40' viewBox='0 0 40 40'><rect x='2' y='2' width='20' height='20' fill='red'/></svg>"
            "" 200.0 200.0
    let svgText = StaticRender.toText svgOps
    assertTrue "inline SVG produces DrawOp output" (not (String.IsNullOrWhiteSpace svgText))
    assertTrue "inline SVG renders red fill" (svgText.Contains("#255,0,0,255"))

    // 3. Inline MathML -> fraction layout & draw ops
    let mathOps =
        StaticRender.renderDocument
            "<math display='block'><mfrac><mi>a</mi><mi>b</mi></mfrac></math>"
            "" 300.0 200.0
    let mathText = StaticRender.toText mathOps
    assertTrue "inline MathML produces FillText" (mathText.Contains("FillText"))

    // 4. Interactive hit-testing on pure CLR layout tree
    let root, box =
        layoutDoc
            "<button id='btn' style='position:absolute;left:20px;top:30px;width:100px;height:40px'>Click</button>"
            "" 400.0 300.0
    let btn = MutableDom.getElementById root "btn" |> Option.get
    let hitInside = Interactive.hitTest 50.0 45.0 box 0.0 0.0
    let hitOutside = Interactive.hitTest 350.0 250.0 box 0.0 0.0
    assertTrue "hitTest finds button nodeId" (hitInside = Some btn.id)
    assertTrue "hitTest outside button does not return button" (hitOutside <> Some btn.id)

    printfn "PASS Rbt.Html.Engine standalone CLR tests"
    0

#I "../../app/bin/Debug/net10.0"
#r "../../engine/bin/Debug/net10.0/Engine.dll"
open Browser
open Browser.CssParser

let ctx = {Units.Context.defaults with ViewportWidth=800.}
let node tag attrs = Dom.Element(tag, Dom.HTML, attrs, [])
let ancestor = node "section" ["class","parent"]
let check selector tag attrs parents expected =
    let sheet = parse (selector + " { margin-left:31px }")
    let index = Cascade.indexStylesheet sheet
    let el = node tag attrs
    let mc: Cascade.MatchContext = { Ancestors=parents; AncestorSiblingCtxs=[]; PrecedingSiblings=[]; FollowingSiblings=[]; SiblingCtx=None; ChildCount=0; IsRoot=false; HasFocusedDescendant=false }
    let style fn = fn () |> Map.tryFind "margin-left"
    let raw = style (fun () -> Cascade.computeElementStyle ctx sheet el Map.empty None None (Some mc))
    let got = style (fun () -> Cascade.computeElementStyleIndexed ctx index el Map.empty None None (Some mc) [])
    if raw <> got || (got = Some (Length(31.,"px"))) <> expected then failwithf "%s %s %A: raw=%A indexed=%A" selector tag attrs raw got

let nested = ":where(:is(.parent .leaf, #target), ARTICLE)"
for sep in [" "; "\t"; "\n"; "\r"; "\u000C"] do
    check nested "div" ["class","a"+sep+"leaf"] [ancestor] true
check nested "div" ["class","leaf"] [] false
check nested "div" ["id","target"] [] true
check nested "Article" [] [] true
check nested "div" [] [ancestor] false
check ":is(.leaf,[data-ok])" "div" ["data-ok","yes"] [] true
check ":where(.leaf,*)" "div" [] [] true
check ":is(.leaf,:not(.off))" "div" [] [] true
check ".gate:is(.leaf,[data-ok])" "div" ["data-ok","yes"] [] false
check ".gate:is(.leaf,[data-ok])" "div" ["class","gate";"data-ok","yes"] [] true
let el = node "span" ["class","leaf\tother"]
let sheet = parse "@media(min-width:300px){:where(.leaf,#target){margin-left:1px}:where(.other,.leaf){margin-left:2px}} :is(.leaf,.other)::before{content:'yes'}"
let idx = Cascade.indexStylesheet sheet
let raw = Cascade.computeElementStyle ctx sheet el Map.empty None None None
let got = Cascade.computeElementStyleIndexed ctx idx el Map.empty None None None []
if raw <> got || got.["margin-left"] <> Length(2.,"px") then failwith "grouped rule order or duplicate key admission"
let content style = style |> Option.bind (fun (s: Style.Style) -> s.Content)
let a = Cascade.computePseudoElementStyle ctx sheet el Map.empty Before |> content
let b = Cascade.computePseudoElementStyleIndexed ctx idx el Map.empty Before |> content
if a.IsNone || a <> b then failwithf "pseudo content: %A vs %A" a b
printfn "PASS indexed vs unindexed :is/:where subjects, ancestors, nested alternatives, unkeyed fallback, class whitespace, mixed-case tags, groups, order, and generated content"

// After building app/App.fsproj: tools/heavy.sh -t 60 -m 2 dotnet fsi tests/repro/universal-cascade.fsx
#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.CssParser

let ctx = Units.Context.defaults
let index css = Cascade.indexStylesheet (parse css)
let node attrs = Dom.Element("div", Dom.HTML, attrs, [])
let equal label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

// The raw matcher returns original declaration blocks, including the universal ones.
// Resolve its result with the same parent as the indexed path; compare publicly visible
// properties, not the representation used to defer logical sides until direction is known.
let computed label idx el parent =
    let matches = Cascade.matchRulesIndexed idx el None None None ctx.ViewportWidth ctx.ViewportHeight []
    let expected =
        Cascade.cascade (matches @ Cascade.getInlineStyle el)
        |> fun cascaded -> Cascade.computeStyleWithRegistrations ctx idx.CustomProperties cascaded parent "div" (Some el)
        |> Cascade.resolvePendingShorthands parent
        |> Cascade.canonicalizeFontSize ctx |> Cascade.canonicalizeLineHeight ctx
    let actual = Cascade.computeElementStyleIndexed ctx idx el parent None None None []
    if expected <> actual then
        let differences a b = a |> Map.filter (fun k v -> Map.tryFind k b <> Some v)
        failwithf "%s: only in raw %A; only in indexed %A" label (differences expected actual) (differences actual expected)
    actual

let lengths label expected style =
    for prop, px in expected do equal (label + " " + prop) (Some (Length(px, "px"))) (Map.tryFind prop style)

let mixed = index """
    ::before, *, ::after { --gap:7px; width:var(--gap); padding:3px; content:'marker' }
    ::before, ::after { padding-left:11px }
    ::after { content:'tail' }
"""
let parent = computed "inline parent" mixed (node ["style", "--gap:41px"]) Map.empty
let child = node []
let childStyle = computed "reset child" mixed child parent
let resolved style = Cascade.valueToStyle ctx style
equal "inline parent var()" (Some 41.) (resolved parent).Width
equal "universal child resets inherited var()" (Some 7.) (resolved childStyle).Width
equal "bare pseudos do not style element" 3. (resolved childStyle).BoxModel.Padding.Left
for pseudo, text in [ Before, "marker"; After, "tail" ] do
    match Cascade.computePseudoElementStyleIndexed ctx mixed child childStyle pseudo with
    | None -> failwithf "missing generated %A" pseudo
    | Some style ->
        equal (sprintf "%A content" pseudo) (Some (Style.ContentString text)) style.Content
        equal (sprintf "%A padding" pseudo) 11. style.BoxModel.Padding.Left

let declarations = index """
    :where(.hit) { top:1px }
    * { width:4px !important; min-width:5px; max-width:6px !important; top:7px; bottom:8px }
    :where(.hit) { bottom:9px }
    #target, * { height:10px }
    .hit { height:11px }
"""
for id, height in [ "target", 10.; "other", 11. ] do
    let el = node [ "class", "hit"; "id", id; "style", "width:20px;min-width:21px;max-width:22px !important" ]
    computed id declarations el Map.empty
    |> lengths id [ "width", 4.; "min-width", 21.; "max-width", 22.; "top", 7.; "bottom", 9.; "height", height ]

let ua = parse "* { min-width:1px; max-width:2px !important }"
let user = parse "#target { min-width:11px; max-width:12px !important; min-height:13px !important }"
let author = parse """
    * { min-width:21px; max-width:22px !important; min-height:23px !important; top:24px; bottom:25px !important }
    @layer theme { #target { top:34px; bottom:35px !important } }
"""
let origins = Cascade.indexStylesheetWithOrigins (ua @ user @ author) ua.Length user.Length
computed "origin and layer" origins (node ["id", "target"]) Map.empty
|> lengths "origin and layer" [ "min-width", 21.; "max-width", 2.; "min-height", 13.; "top", 24.; "bottom", 35. ]

// Physical-only universal winners still compete when a matching rule introduces a logical
// side. Conversely, universal logical declarations must resolve even without a keyed match.
let physical = index "* { margin:1px 2px 3px 4px; padding-right:6px !important } .hit { margin-inline-start:9px; padding-inline-start:10px }"
let logical = index "* { padding-inline-start:5px; padding-inline-end:7px } .hit { padding-right:12px }"
for direction in [ "ltr"; "rtl" ] do
    let inherited = Map.ofList [ "direction", Keyword direction ]
    let rtl = direction = "rtl"
    let hit = node [ "class", "hit" ]
    computed direction physical hit inherited
    |> lengths direction [ "margin-left", (if rtl then 4. else 9.); "margin-right", (if rtl then 9. else 2.); "padding-right", 6. ]
    for el, right in [ child, (if rtl then 5. else 7.); hit, 12. ] do
        computed direction logical el inherited
        |> lengths direction [ "padding-left", (if rtl then 7. else 5.); "padding-right", right ]

let noUniversal = index ".hit { padding-left:13px } ::before { padding-left:99px }"
computed "no seed" noUniversal (node [ "class", "hit" ]) Map.empty |> lengths "no seed" [ "padding-left", 13. ]
computed "no seed or matches" noUniversal child Map.empty |> ignore
printfn "PASS universal cascade matches raw declarations, including pseudo boxes, inheritance, precedence and logical sides"

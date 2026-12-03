#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.IncrementalLayout
let s = { Style.Style.defaults with FontSize=16.; WhiteSpace=Some "pre-wrap"; FontFamily=["witness"] }
let source = "Alpha\twide  beta\ngamma/delta soft\u00adhyphen"
let lines style text width =
    match paintLinesForText style text width with MeasuredText(ls,_) -> ls | _ -> failwith "missing lines"
let cases =
    [ s,400.; s,75.
      {s with FontSize=22.; LineHeight=Some 2.; LetterSpacing=Some 2.},75.
      {s with TabSize=Some 2; WhiteSpace=Some "pre"; TextTransform=Style.Uppercase},75.
      {s with WordBreak=Some "break-all"; OverflowWrap=Some "anywhere"; TextAlign=Some "right"},36. ]
let oracle = cases |> List.map(fun (style,width)->lines style source width)
if oracle.[0].Length>=oracle.[1].Length then failwith "fixture needs different line breaks"
let cached = withTextPreparation(fun () -> cases |> List.map(fun (style,width)->lines style source width))
if cached<>oracle then failwith "prepared and fresh text differ in breaks, word positions, or metrics"
// A scrollbar changes the containing width, not left-aligned unwrapped line geometry.
// Alignment, final-line overrides, spacing and wrapping still change word positions.
let modes =
    [ for ws in ["pre"; "nowrap"; "pre-wrap"; "normal"; "break-spaces"] do
        for align,last,dir in ["start","auto","ltr"; "start","auto","rtl"; "left","center","ltr"; "justify","right","ltr"; "end","end","rtl"] do
            for spacing in [0.; 3.; 0.] do
                for width in [180.; 42.; 165.] do
                    yield {s with WhiteSpace=Some ws; TextAlign=Some align; TextAlignLast=Some last
                                  Direction=Some dir; WordSpacing=Some spacing},width ]
let compare () = modes |> List.map(fun (style,width)->lines style source width)
let fresh = compare ()
if withTextPreparation compare <> fresh then failwith "stale breaks, spacing or alignment after width/style change"
let font=System.IO.File.ReadAllBytes(System.IO.Path.Combine(__SOURCE_DIRECTORY__,"../../app/assets/NotoSans-Regular.ttf"))
let checkFont () =
    let old=Fonts.installed()
    let store=Fonts.create()
    let measure () = lines {s with WhiteSpace=Some "pre"} "iiiiimmmmm" 500.
    try
        Fonts.install store
        let before,after=withTextPreparation(fun () ->
            let before=measure()
            if not(Fonts.registerWebFont store "witness" 400 false 99 font) then failwith "font registration failed"
            before,measure())
        if before=after || after<>measure() then failwith "font delivery reused stale advances"
    finally Fonts.install old
checkFont()
printfn "PASS fresh and cached line geometry agrees across wrapping widths, typography, whitespace, tabs, word breaks and font delivery"

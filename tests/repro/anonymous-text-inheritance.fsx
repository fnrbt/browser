#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.IncrementalLayout
let host : VmDocument.Host = {Resolve=(fun _ u->u); Fetch=(fun _->Error "offline");FetchSheets=ignore;FetchScript=(fun _->Ok None);FontFace=(fun _->None)}
let run prefix =
    let html = "<!doctype html><style>"+prefix+"#parent{font-size:32px;color:red;white-space:pre;line-height:1.5;padding:11px;border:3px solid;position:relative}</style><div id='parent'>Hello  world</div>"
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    let root = VmDocument.layout d 320. 120.
    let rec boxes (b:MLayoutBox) = seq {yield b; for c in b.children do yield! boxes c}
    let p = boxes root |> Seq.find(fun b -> b.attrs.TryFind "id" = Some "parent")
    let text = boxes p |> Seq.find(fun b -> b.tag="text" && b.text=Some "Hello  world")
    let check (style:Style.Style) =
        if style.FontSize<>32. || style.Color.R<>255uy || style.Color.B<>0uy || style.LineHeight<>Some 1.5 || style.WhiteSpace<>Some "pre" then failwithf "wrong inherited typography: %A" style
        let box=style.BoxModel
        if style.Position<>Style.Static || box.Padding<>BoxModel.Sides.zero || BoxModel.BoxModel.borderWidth box<>0. || BoxModel.BoxModel.borderHeight box<>0. then
            failwithf "unexpected anonymous box geometry: %A %A" style.Position box
    check text.style
    let unindexed,_ = Cascade.computeElementStyleResolved Units.Context.defaults d.Sheet (Dom.Text "Hello  world") p.computed None None None
    check unindexed
    text.width,text.height
let control=run ""
let actual=run "*{font-size:10px;color:blue}*::before{content:'!'}"
if actual<>control || snd actual<>48. then failwithf "expected 32px inherited metrics %A, got %A" control actual
printfn "PASS anonymous text inherits font, color, line height and whitespace but not box geometry; measured %A" actual

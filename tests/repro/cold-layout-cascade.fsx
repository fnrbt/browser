#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom
open Browser.IncrementalLayout
let host : VmDocument.Host = { Resolve=(fun _ u->u); Fetch=(fun _->Error "offline"); FetchSheets=ignore; FetchScript=(fun _->Ok None); FontFace=(fun _->None) }
let html = """<!doctype html><html><head><style>*{margin:0;padding:0}section{container-type:inline-size}article:has(i) > b:nth-child(2){display:block;width:50%;height:32px}section .cq{height:3px}@container (min-width:312px){section .cq{height:7px}}.row{display:flex}.row>div{flex:1}.grid{display:grid;grid-template-columns:1fr 2fr}.code{white-space:pre}.center{white-space:nowrap;text-align:center}.wrap{font:16px monospace;white-space:pre-wrap}</style></head><body><section><div id=c class=cq></div></section>""" + String.replicate 12 "<article><i></i><b>text</b><div class=row><div class=code> a  b\n c</div><div class=center> a  b\n c</div></div><div class=grid><div class=wrap>wrap me at different widths please</div><div>two</div></div></article>" + "</body></html>"
let run optimize =
    let d = VmDocument.create host "https://test.invalid/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    ResourceStore.install d.Resources; Fonts.install d.Fonts
    let ctx = { Units.Context.defaults with ViewportWidth=320.; ViewportHeight=120. }
    let memo = if optimize then Some(layoutSelectors()) else None
    let pass w cache =
        let stats=createStats()
        stats.selectors <- memo
        let box, entries, _, _ = layoutInViewport d.Root w 120. d.Sheet ctx cache stats
        box, entries, stats.matchReuses
    let both () =
        let first,cache,r1=pass 320. (Browser.IncrementalLayout.emptyLayoutCache ())
        let second,_,r2=pass 305. (if optimize then cache else Browser.IncrementalLayout.emptyLayoutCache ())
        first,r1,second,r2
    let first,r1,second,r2 = if optimize then withTextPreparation both else both ()
    let rec boxes (b:MLayoutBox) = seq {yield b;for c in b.children do yield! boxes c}
    let sample root = boxes root |> Seq.map(fun b->b.nodeId,b.tag,b.x,b.y,b.width,b.height,b.computed,b.textPaint) |> Seq.toList
    let cq root = (boxes root |> Seq.find(fun b->b.attrs.TryFind "id"=Some "c")).height
    if cq first<>7. || cq second<>3. then failwithf "container query held across widths: %g/%g" (cq first) (cq second)
    let item root = boxes root |> Seq.find(fun b->b.tag="b")
    if (item first).width<>160. || (item second).width<>152.5 || (item second).height<>32. then
        failwithf "expected widths 160/152.5 and height 32; got %g/%g and %g" (item first).width (item second).width (item second).height
    (sample first,sample second),r1,r2
let plain,_,_ = run false
let cached,full,narrow = run true
if plain<>cached || narrow=0 then failwithf "geometry/style mismatch or no reused cascade: %d/%d" full narrow
printfn "PASS identical boxes and computed maps at both widths; %d full / %d narrow selector matches reused" full narrow

#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.IncrementalLayout

let host : VmDocument.Host = { Resolve=(fun _ u -> u); Fetch=(fun _ -> Error "offline"); FetchSheets=ignore; FetchScript=(fun _ -> Ok None); FontFace=(fun _ -> None) }
let html = """<!doctype html><style>
* { margin:0; padding:0 }
.grid { display:grid; grid-template-columns:80px 1fr 60px }
.cell { height:12px }
.cell:nth-child(2) { height:30px }
.lead + .cell { padding-top:4px }
.cell:has(+ .tail) { padding-bottom:6px }
.cell > div { width:50%; height:2px }
</style><main><section class='grid'><div class='cell lead'><div></div></div>
<!-- not an element sibling --><div class='cell'><div></div></div><div class='cell tail'><div></div></div></section></main>"""

let rec boxes (b:MLayoutBox) = seq { yield b; for child in b.children do yield! boxes child }
let run memoize =
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    ResourceStore.install d.Resources; Fonts.install d.Fonts
    let ctx = { Units.Context.defaults with ViewportWidth=320.; ViewportHeight=120. }
    let memo = if memoize then Some(layoutSelectors()) else None
    let mutable cache = Browser.IncrementalLayout.emptyLayoutCache ()
    for width in [320.;305.] do
        let stats = createStats()
        stats.selectors <- memo
        let root, next, _, _ = layoutInViewport d.Root width 120. d.Sheet ctx cache stats
        cache <- next
        let got = boxes root |> Seq.filter (fun b -> b.attrs.ContainsKey "class" && b.tag="div") |> Seq.map (fun b ->
            b.width, b.style.BoxModel.Padding.Top, b.style.BoxModel.Padding.Bottom, b.computed.TryFind "height", b.children.Head.width) |> Seq.toList
        let row w t b h = w,t,b,Some(CssParser.Length(h,"px")),w/2.
        let expected = [row 80. 0. 0. 12.;row (width-140.) 4. 6. 30.;row 60. 0. 0. 12.]
        if got <> expected then failwithf "grid stretch at %g (memo=%b): expected %A; got %A" width memoize expected got
run false
run true
printfn "PASS direct grid stretch preserves nth-child, + and :has(+ ...) across both widths and recomputes percentage geometry with or without selector reuse"

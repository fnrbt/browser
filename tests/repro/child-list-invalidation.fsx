#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom
open Browser.IncrementalLayout
open System.Text.RegularExpressions
let host : VmDocument.Host = {Resolve=(fun _ u->u); Fetch=(fun _->Error "offline"); FetchSheets=ignore;FetchScript=(fun _->Ok None);FontFace=(fun _->None)}
let make css =
    let html="<!doctype html><html><head><style>*{margin:0;padding:0}article{height:12px}aside{display:none}"+css+"</style></head><body id='body'>"+String.replicate 80 "<article><b>x</b></article>"+"</body></html>"
    let d=VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    VmDocument.layout d 320. 120. |> ignore
    d,(getElementById d.DocumentNode "body").Value
let compare (d: VmDocument.Document) label =
    let trace=ResizeArray<string>()
    d.TraceLayout<-Some trace.Add
    let incremental=VmDocument.layout d 320. 120.
    let counts=trace |> Seq.filter(fun s->s.StartsWith("end frame")) |> Seq.map(fun s->int(Regex.Match(s,@"boxes=(\d+)").Groups.[1].Value)) |> Seq.toList
    d.TraceLayout<-None; d.Cache<-Browser.IncrementalLayout.emptyLayoutCache (); d.ScrollbarProbe<-None; d.Layout<-None
    let cold=VmDocument.layout d 320. 120.
    let rec geometry (b:MLayoutBox) = seq { yield b.nodeId,b.x,b.y,b.width,b.height,b.computed; for c in b.children do yield! geometry c }
    if Seq.toList(geometry incremental) <> Seq.toList(geometry cold) || counts.Length<>2 then failwithf "%s: stale style or geometry, counts %A" label counts
    printfn "%s recomputed %A" label counts
    counts
let add (d:VmDocument.Document) parent tag = let n=createElement d.Factory tag [] in appendChild parent n; n
for name,css,localized in ["independent","",true; "positional","article:last-child b{font-size:30px}",true; "ancestor-has","body:has(aside) b{font-size:30px}",false] do
    let d,body=make css
    let n=add d body "aside"
    let counts=compare d (name+" append")
    if localized && List.max counts>15 then failwithf "unrelated article subtrees were relaid out: %A" counts
    removeChild body n
    let counts=compare d (name+" removal")
    if localized && List.max counts>15 then failwithf "unrelated article caches lost after removal: %A" counts
let d,body=make ".marker+article b{font-size:19px}article:has(+ .marker) b{font-size:22px}article:nth-last-of-type(2n) b{height:27px}body.active b{font-size:33px}"
let marker=createElement d.Factory "article" [("class","marker")]
insertBefore body marker body.children.[2]
compare d "middle insertion" |> ignore
let before=body.children.[5]
insertBefore body marker before
compare d "move within parent" |> ignore
removeChild body marker
compare d "middle removal" |> ignore
add d body "aside" |> ignore
setAttribute body "class" "active"
compare d "attribute after child-list edit" |> ignore
setAttribute body "class" ""
add d body "aside" |> ignore
compare d "attribute before child-list edit" |> ignore
printfn "PASS paired-width incremental splices agree with cold layout"

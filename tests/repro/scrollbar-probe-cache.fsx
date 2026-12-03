// Run after building app/App.fsproj: dotnet fsi tests/repro/scrollbar-probe-cache.fsx
#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom

let host : VmDocument.Host =
    { Resolve = fun _ url -> url
      FetchSheets = ignore
      FetchScript = fun _ -> Ok None
      FontFace = fun _ -> None
      Fetch = fun _ -> Error "not found" }
let html = "<!doctype html><html><head><style>*{margin:0;padding:0}section{height:5px}.seed + aside{width:50%}</style></head><body><main id='siblings'>" + String.replicate 60 "<section></section>" + "</main><aside id='target' style='height:2px'></aside></body></html>"
let make () =
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    VmDocument.advance d |> ignore
    d
let cached,control = make(),make()
let target (d: VmDocument.Document) = (getElementById d.DocumentNode "target").Value
let main (d: VmDocument.Document) = (getElementById d.DocumentNode "siblings").Value
let draw width height d = VmDocument.layout d width height |> ignore; VmDocument.layoutNode d (target d)
let equal expected actual = if expected <> actual then failwithf "expected %A, got %A" expected actual
let check width height =
    control.ScrollbarProbe <- None
    let actual = draw width height cached
    equal (draw width height control) actual
    actual
let _,_,narrow,_ = check 320. 120.
equal (320. - Style.ClassicScrollbarWidth) narrow
let change value = for d in [cached;control] do setAttribute (target d) "style" value
change "height:4px"
let work (d: VmDocument.Document) =
    let boxes = ResizeArray<int>()
    d.TraceLayout <- Some (fun line ->
        if line.StartsWith("end frame boxes=") then boxes.Add(int (line.Split(' ').[2].Substring(6))))
    boxes
let a,b = work cached,work control
let _,_,_,h = check 320. 120.
equal 4. h
equal 2 a.Count
equal 2 b.Count
for i in 0..1 do
    if a.[i] < 1 || a.[i] >= b.[i] then failwithf "pass %d computed %d boxes, control %d" i a.[i] b.[i]
// The target itself is untouched: selector-dependent dirtiness from the full-width
// probe must still reach its old narrow entry, including when the match stops.
for d in [cached;control] do setAttribute (main d) "class" "seed"
let _,_,half,_ = check 320. 120.
equal (narrow / 2.) half
for d in [cached;control] do setAttribute (main d) "class" ""
let _,_,back,_ = check 320. 120.
equal narrow back
for d in [cached;control] do setAttribute (main d) "style" "display:none"
let _,_,wide,_ = check 320. 120.
equal 320. wide
for d in [cached;control] do setAttribute (main d) "style" "display:block"
check 320. 120. |> ignore
for d in [cached;control] do VmDocument.invalidateResourceLayout d
check 320. 120. |> ignore
let _,_,resized,_ = check 280. 600.
equal 280. resized
printfn "PASS scrollbar transitions, resize, cache eviction; localized edit full/narrow boxes %d/%d vs %d/%d" a.[0] a.[1] b.[0] b.[1]

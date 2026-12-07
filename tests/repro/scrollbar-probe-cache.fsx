// Run after building app/App.fsproj: dotnet fsi tests/repro/scrollbar-probe-cache.fsx
#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom

let host : VmDocument.Host =
    { Resolve = fun _ url -> url
      FetchSheets = ignore
      FetchScript = fun _ -> Ok None
      FontFace = fun _ -> VmDocument.FontFailed
      Fetch = fun _ -> Error "not found" }
let html = "<!doctype html><html><head><style>*{margin:0;padding:0}section{height:5px}.seed + aside{width:50%}</style></head><body><main id='siblings'>" + String.replicate 60 "<section></section>" + "</main><aside id='target' style='height:2px'></aside></body></html>"
let make html =
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    VmDocument.advance d |> ignore
    d
let cached,control = make html,make html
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

let contentsHtml =
    """<!doctype html><html><head><style>
        * { margin:0; padding:0 }
        section { height:5px }
        #grid { display:grid; grid-template-columns:auto 1fr; aspect-ratio:2/1 }
        .contents { display:contents; height:50% }
        #target { grid-column:2; height:50% }
        #sizer { grid-column:1; width:40px; min-width:40px }
        </style></head><body><div id="grid"><div id="sizer"></div><div class="contents"><div id="target">item</div></div></div>"""
    + String.replicate 60 "<section></section>" + "</body></html>"
let contentsCached, contentsCold = make contentsHtml, make contentsHtml
let drawContents (d: VmDocument.Document) =
    let id = (target d).id
    let rec find (box: IncrementalLayout.MLayoutBox) =
        if box.nodeId = id then Some (box.width, box.height)
        else box.children |> List.tryPick find
    let mutable wideTarget = None
    d.CaptureScrollbar <- Some (fun wide _ _ -> wideTarget <- find wide)
    let narrowTarget = draw 320. 120. d
    Option.get wideTarget, narrowTarget
let checkContents () =
    VmDocument.invalidateResourceLayout contentsCold
    let expected = drawContents contentsCold
    let actual = drawContents contentsCached
    equal expected actual
    actual
let (beforeWideWidth,beforeWideHeight), (_,_,beforeWidth,beforeHeight) = checkContents ()
equal (320. - 40.) beforeWideWidth
if beforeWideHeight <= beforeHeight then failwith "fixture must give the two passes different height bases"
equal (narrow - 40.) beforeWidth
let pairedBoxes, coldBoxes = work contentsCached, work contentsCold
for d in [contentsCached; contentsCold] do
    let sizer = (getElementById d.DocumentNode "sizer").Value
    setAttribute sizer "style" "width:80px;min-width:80px"
let (afterWideWidth,afterWideHeight), (_,_,afterWidth,afterHeight) = checkContents ()
// The dirty sibling changes the track width, while the clean contents wrapper
// reuses the callback whose percentage-height basis comes from its own pass.
equal (320. - 80.) afterWideWidth
equal beforeWideHeight afterWideHeight
equal (narrow - 80.) afterWidth
equal beforeHeight afterHeight
equal 2 pairedBoxes.Count
equal 2 coldBoxes.Count
for i in 0..1 do
    if pairedBoxes.[i] < 1 || pairedBoxes.[i] >= coldBoxes.[i] then
        failwithf "contents pass %d computed %d boxes, cold %d" i pairedBoxes.[i] coldBoxes.[i]
printfn "PASS display:contents grid relayout; localized edit full/narrow boxes %d/%d vs %d/%d" pairedBoxes.[0] pairedBoxes.[1] coldBoxes.[0] coldBoxes.[1]

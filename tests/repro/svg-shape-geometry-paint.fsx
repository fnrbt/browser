// After building app/App.fsproj: tools/heavy.sh -t 60 -m 2 dotnet fsi tests/repro/svg-shape-geometry-paint.fsx
#I "../../app/bin/Debug/net10.0"
#r "Rbt.Html.Engine.dll"
#r "Engine.dll"
open Browser
open Browser.MutableDom

let host : VmDocument.Host =
    { Resolve = fun _ url -> url
      Fetch = fun _ -> Error "offline"
      FetchSheets = ignore
      FetchScript = fun _ -> Ok None
      FontFace = fun _ -> VmDocument.FontFailed }
let pageWith host css body =
    let html = "<!doctype html><style>*{margin:0;padding:0}svg{display:block}" + css + "</style>" + body
    let doc = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not doc.ParserFinished do VmDocument.advance doc |> ignore
    doc, VmDocument.layout doc 320. 200.
let page css body = pageWith host css body
let check label expected actual =
    if expected <> actual then failwithf "%s: expected %A; got %A" label expected actual
let node (d: VmDocument.Document) id = (getElementById d.DocumentNode id).Value
let hit (d: VmDocument.Document) x y id =
    VmDocument.input d (VmWire.PointerDown (x,y)) |> ignore
    let target = d.PressedTarget |> Option.map (fun n -> n.id)
    VmDocument.input d (VmWire.PointerUp (x,y)) |> ignore
    check (sprintf "target at %g,%g" x y) (Some (node d id).id) target

let d,tree = page "" """<svg id="viewport" width="100" height="100" viewBox="0 0 10 10"><circle id="circle" cx="7" cy="7" r="2"/></svg>"""
check "viewBox bounds" (50.,50.,40.,40.) (VmDocument.layoutNode d (node d "circle"))
hit d 70. 70. "circle"
hit d 51. 51. "viewport"
for x,y,id in [70.,70.,"circle";51.,51.,"viewport"] do
    check ("development hit " + id) (Some (node d id).id) (Interactive.hitTest x y tree 0. 0.)
setAttribute (node d "circle") "cx" "3"
check "circle mutation invalidates geometry" (10.,50.,40.,40.) (VmDocument.layoutNode d (node d "circle"))
hit d 30. 70. "circle"
hit d 70. 70. "viewport"

let icons = String.concat "" [for i in 1..100 -> sprintf "<svg width='10' height='10'><circle id='c%d' cx='5' cy='5' r='2'/></svg>" i]
let lazyDoc,_ = page "" ("<div id='heading' style='width:80px;height:10px'></div>" + icons)
let heading,icon = node lazyDoc "heading",node lazyDoc "c1"
check "HTML bounds with unrelated icons" (0.,0.,80.,10.) (VmDocument.layoutNode lazyDoc heading)
check "HTML read builds no SVG scenes" 0 lazyDoc.SvgScenes.Count
let observed = VmDocument.intersectionBoxes lazyDoc (Set.ofList [heading.id;icon.id])
check "observer expands only requested SVG" 1 lazyDoc.SvgScenes.Count
check "observed shape Y" 13. observed.[icon.id].Head.Bounds.y
check "shape bounds from shared index" (3.,13.,4.,4.) (VmDocument.layoutNode lazyDoc icon)
setAttribute icon "cx" "7"
check "only mutated shape requested after layout" (5.,13.,4.,4.) (VmDocument.layoutNode lazyDoc icon)
check "unrelated icons remain lazy" 1 lazyDoc.SvgScenes.Count

let ring,_ = page ".ring{fill:none;stroke:blue;stroke-width:2}" """<svg id="v" width="100" height="100" viewBox="0 0 10 10"><circle class="ring" fill="red" id="r" cx="5" cy="5" r="3"/></svg>"""
hit ring 50. 50. "v"
hit ring 84. 50. "r"
check "client bounds exclude stroke" (20.,20.,60.,60.) (VmDocument.layoutNode ring (node ring "r"))

let nested,_ = page "svg{margin-left:12px}" """<svg id="v" width="120" height="80" viewBox="0 0 12 8"><g transform="translate(2 1)"><rect id="back" x="1" y="1" width="4" height="4"/><circle id="front" cx="3" cy="3" r="2"/></g></svg>"""
check "group transform + viewport origin" (42.,20.,40.,40.) (VmDocument.layoutNode nested (node nested "front"))
hit nested 62. 40. "front"
hit nested 43. 21. "back"

let overflow,_ = page "#inner{overflow:visible}" """<svg id="outer" width="100" height="60"><svg id="inner" x="10" width="20" height="20" viewBox="0 0 10 10"><rect id="wide" x="5" width="15" height="10"/></svg><svg x="10" y="30" width="20" height="20" viewBox="0 0 10 10"><rect id="clipped" x="5" width="15" height="10"/></svg></svg>"""
hit overflow 42. 10. "wide"
hit overflow 42. 40. "outer"
hit overflow 25. 40. "clipped"
setAttribute (node overflow "inner") "style" "overflow:hidden"
hit overflow 42. 10. "outer"

let rotated,_ = page "" """<svg id="v" width="100" height="100"><g transform="translate(50 50)"><circle id="r" r="10" transform="rotate(45)"/></g></svg>"""
let rx,ry,rw,rh = VmDocument.layoutNode rotated (node rotated "r")
let near actual expected = abs (actual - expected) < 0.001
check "rotated object box" true (near rx 35.85786 && near ry 35.85786 && near rw 28.28427 && near rh 28.28427)
hit rotated 50. 50. "r"
hit rotated 39. 50. "v"
let letterbox,_ = page "" """<svg width="200" height="100" viewBox="0 0 10 10"><rect id="p" width="50%" height="25%"/></svg>"""
check "letterbox percentage basis" (50.,0.,50.,25.) (VmDocument.layoutNode letterbox (node letterbox "p"))
let dash,_ = page "" """<svg id="v" width="100" height="100"><line id="d" x1="0" y1="10" x2="90" y2="10" stroke="blue" stroke-width="4" stroke-dasharray="10 10"/></svg>"""
for x,id in [5.,"d";15.,"v";25.,"d"] do hit dash x 10. id
let oddDash,_ = page "" """<svg id="v" width="100" height="100"><line id="d" x2="90" y1="10" y2="10" stroke="blue" stroke-width="4" stroke-dasharray="10% 4px 6" stroke-dashoffset="-2"/></svg>"""
for x,id in [1.,"v";6.,"d";14.,"v";19.,"d";26.,"v";34.,"d";39.,"v";46.,"d"] do hit oddDash x 10. id
let clip,_ = page "" """<svg id="v" width="100" height="100"><svg x="20" y="20" width="30" height="30"><rect id="r" width="60" height="20"/></svg></svg>"""
hit clip 40. 30. "r"
hit clip 55. 30. "v"

// Use a linked sheet with a real base URL: a local fragment stays local,
// including when tokenized with quotes and inherited via a custom property.
let clipSheet = "https://example.test/styles/clip.css"
let clipHost = { host with
                    Resolve = fun (baseUrl: string) (url: string) -> System.Uri(System.Uri(baseUrl), url).AbsoluteUri
                    Fetch = fun url ->
                        if url = clipSheet then
                            Ok ("svg{--cut:url('#Tri')} .trim{clip-path:var(--cut)} .cancel{clip-path:none}", url)
                        else Error url }
let clipped,clippedTree = pageWith clipHost "" """<link rel="stylesheet" href="styles/clip.css"><svg width="160" height="40" viewBox="0 0 80 20">
  <defs><clipPath id="Tri"><path d="M0 0H12L0 16Z"/></clipPath><g id="notAClip"><path d="M0 0H2V2H0Z"/></g></defs>
  <rect id="under" width="80" height="20"/>
  <g class="trim" transform="translate(2 2)"><path id="groupChild" d="M0 0H16V16H0Z"/></g>
  <path id="trimPath" class="trim" clip-path="none" transform="translate(22 2)" d="M0 0H16V16H0Z"/>
  <path id="uncut" class="cancel" clip-path="url(#Tri)" transform="translate(42 2)" d="M0 0H16V16H0Z"/>
  <path id="wrongType" clip-path="url(#notAClip)" transform="translate(62 2)" d="M0 0H16V16H0Z"/></svg>"""
check "clipping does not shrink client bounds" (4.,4.,32.,32.) (VmDocument.layoutNode clipped (node clipped "groupChild"))
check "paint uses both winning CSS clips, not the overridden attribute"
    ["M0 0H12L0 16Z";"M0 0H12L0 16Z"]
    (Paint.paint clippedTree |> List.choose (function DrawOp.SaveClipPath d -> Some d | _ -> None))
for x,y,id in [10.,10.,"groupChild";22.,30.,"under";50.,10.,"trimPath";62.,30.,"under";110.,30.,"uncut";150.,30.,"wrongType"] do
    hit clipped x y id
    check ("development clip hit " + id) (Some (node clipped id).id) (Interactive.hitTest x y clippedTree 0. 0.)
printfn "PASS CSS clip-path paint and hits: group, path, none, transformed triangle"

// Implicit coordinate pairs following M are lines, not new subpaths. Invalid
// numeric data after Z ends the path; the valid prefix still has a fill region.
let pathPage,_ = page "" """<svg id="v" width="100" height="100" viewBox="0 0 10 10"><path id="p" d="M1 1 8 1 8 8 1 8z 4"/></svg>"""
check "path geometry" (10.,10.,70.,70.) (VmDocument.layoutNode pathPage (node pathPage "p"))
hit pathPage 40. 40. "p"
hit pathPage 85. 85. "v"

// A smooth curve reflects a control only when the previous curve is of the same kind.
let smooth = SvgPath.parse "M0 0 Q2 8 4 0 S8 8 10 0 T12 0" |> SvgPath.toRenderCommands
check "mixed smooth controls"
    ["M",[0.;0.]; "Q",[2.;8.;4.;0.]; "C",[4.;0.;8.;8.;10.;0.]; "Q",[10.;0.;12.;0.]]
    smooth.Head.Commands

let colors ops =
    let mutable fill,stroke = None,None
    [ for op in ops do
        match op with
        | DrawOp.SetFillColor c -> fill <- Some (c.R,c.G,c.B)
        | DrawOp.SetStrokeColor c -> stroke <- Some (c.R,c.G,c.B)
        | DrawOp.FillCircle _ -> yield "fill",fill
        | DrawOp.StrokeCircle _ -> yield "stroke",stroke
        | _ -> () ]
let paint css attrs group expected =
    let _,b = page css ("<svg width='32' height='32'><g " + group + "><circle cx='16' cy='16' r='8' " + attrs + " /></g></svg>")
    check (css + " " + attrs + " " + group) expected (colors (Paint.paint b))
let blue = Some (0uy,0uy,255uy)
let red = Some (255uy,0uy,0uy)
paint "" "fill='red' style='fill:blue'" "" ["fill",blue]
paint ".ink{fill:blue;stroke:red}" "class='ink' fill='red' stroke='blue'" "" ["fill",blue;"stroke",red]
paint "circle{fill:blue!important}" "style='fill:red'" "" ["fill",blue]
paint ".ink{fill:blue}" "" "class='ink' fill='red'" ["fill",blue]
paint ".ink{fill:blue}" "fill='red'" "class='ink'" ["fill",red]
let image = """<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><style>.ink{fill:blue;stroke:red}</style><circle class="ink" cx="16" cy="16" r="8" fill="red"/></svg>"""
check "external SVG document uses its own stylesheet" ["fill",blue;"stroke",red]
    (Paint.renderSvgImage image 0. 0. 32. 32. |> colors)
let images,imgTree = page "" """<img src="dot.svg" width="20" height="16"><img src="dot.svg" width="40" height="16">"""
let savedStore = ResourceStore.installed()
try
    ResourceStore.install images.Resources
    let deliver color =
        let text = "<svg><style>circle{fill:" + color + "}</style><circle cx='50%' cy='8' r='2'/></svg>"
        ResourceStore.deliverImage images.Resources "dot.svg" (ResourceStore.Undecoded("image/svg+xml",text))
    let painted expected =
        let ops = Paint.paint imgTree
        check "independent SVG viewport widths" [10.;20.] (ops |> List.choose (function DrawOp.FillCircle(x,_,_) -> Some x | _ -> None))
        check "both images use delivered sheet" ["fill",expected;"fill",expected] (colors ops)
        match ResourceStore.image "dot.svg" with
        | ResourceStore.SvgReady ({ State = ResourceStore.ParsedSvg (Some (root,_)) }, _) -> root
        | _ -> failwith "image paint did not retain its parsed source"
    deliver "red"
    let first = painted red
    check "repaint retains parsed root" true (obj.ReferenceEquals(first, painted red))
    deliver "blue"
    check "same URL replacement gets a new source" false (obj.ReferenceEquals(first, painted blue))
finally ResourceStore.install savedStore
printfn "PASS SVG client bounds, shape hits, stacking, transforms, fill and stroke cascade"

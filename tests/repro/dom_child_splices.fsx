// Run with tools/heavy.sh -t 60 -m 2 dotnet fsi tests/repro/dom_child_splices.fsx
#load "../../engine/Dom.fs"
#load "../../engine/SharedJsObject.fs"
#load "../../engine/MutableDom.fs"
#load "../../engine/HtmlParser.fs"

open System
open Browser.MutableDom
open Browser.HtmlParser

let require label condition = if not condition then failwith label
let ids (nodes: DomNode list) = List.map (fun n -> n.id) nodes
let optId (node: DomNode option) = Option.map (fun n -> n.id) node
let f = createFactory ()
let element tag = createElement f tag []
let checkChildren (parent: DomNode) (expected: DomNode list) =
    let a = Array.ofList expected
    require "ordered children" (ids parent.children = ids expected && parent.childCount = a.Length)
    let elements = expected |> List.sumBy (fun n -> if nodeKind n = 1 then 1 else 0)
    require "element child count" (parent.elementChildCount = elements)
    let at i = if i < 0 || i >= a.Length then None else Some a.[i].id
    require "endpoints" (optId parent.firstChild = at 0 && optId parent.lastChild = at (a.Length - 1))
    require "out-of-range lookup" ((tryChildAt parent -1).IsNone && (tryChildAt parent a.Length).IsNone)
    for i in 0 .. a.Length - 1 do
        let n = a.[i]
        require "parent" (isChildOf parent n)
        require "previous sibling" (optId n.previousSibling = at (i - 1))
        require "next sibling" (optId n.nextSibling = at (i + 1))
        require "child index" (optId (tryChildAt parent i) = at i)

let p, other, fragment = element "p", element "aside", element "#fragment"
let a, b, c, d = element "a", element "b", element "c", element "d"
for n in [a; b; c; d] do appendChild p n
let snapshot = p.children
insertBefore p d a
appendChild p b
insertBefore p d d
appendChild other a
checkChildren p [d; c; b]
checkChildren other [a]
require "snapshot survived moves" (ids snapshot = ids [a; b; c; d])
let x, y = createText f "x", createComment f "y"
appendChild fragment x
appendChild fragment y
let records = ResizeArray<_>()
f.hooks.record <- Some (fun kind target _ _ added removed prev next ->
    require "childList record" (kind = "childList")
    records.Add((target.id, ids added, ids removed, optId prev, optId next)))
insertBefore p fragment c
require "fragment splice records" (List.ofSeq records =
    [fragment.id, [], [x.id], None, Some y.id
     fragment.id, [], [y.id], None, None
     p.id, [x.id; y.id], [], Some d.id, Some c.id])
checkChildren fragment []
checkChildren p [d; x; y; c; b]
records.Clear()
clearChildren p
require "clear record" (List.ofSeq records = [p.id, [], ids [d;x;y;c;b], None, None])
f.hooks.record <- None
checkChildren p []
for n in [d;x;y;c;b] do
    require "detached after clear" (n.parent.IsNone && n.previousSibling.IsNone && n.nextSibling.IsNone)

let host, light, grandchild = element "host", element "light", element "inner"
appendChild host light
appendChild light grandchild
let shadow = createShadowRoot f host "closed"
let leaf = element "leaf"
appendChild shadow leaf
require "inclusive containment" (contains host host && contains host grandchild && contains shadow shadow && contains shadow leaf)
require "light/shadow boundary" (not (contains host leaf || contains host shadow || contains shadow light || contains grandchild light))
try removeChild host shadow; failwith "host removed a non-child shadow root" with :? ArgumentException -> ()
checkChildren host [light]
appendChild shadow grandchild
require "containment follows moves" (contains shadow grandchild && not (contains host grandchild))

let deepLeaf = element "leaf"
let mutable deepRoot = deepLeaf
for _ in 1 .. 8192 do
    let outer = element "i"
    appendChild outer deepRoot
    deepRoot <- outer
require "deep containment" (contains deepRoot deepLeaf && not (contains deepLeaf deepRoot))

let cycleFragment = element "#fragment"
appendChild cycleFragment host
try appendChild leaf cycleFragment; failwith "fragment inserted through its own shadow tree" with :? ArgumentException -> ()
checkChildren cycleFragment [host]

// Static parser nodes also splice around a table and reparent an existing
// formatting subtree (the adoption agency algorithm) without losing order.
let staticTree =
    Browser.HtmlParser.parse "<body id='check'><table>before<tr><td>one</td></tr></table><b><p>in</b>out</p>"
    |> fromDomNode (createFactory ())
let staticBody = (getElementById staticTree "check").Value
require "static foster and adoption order"
    (serializeInnerHTML staticBody = "before<table><tbody><tr><td>one</td></tr></tbody></table><b></b><p><b>in</b>out</p>")

// Live parsing consults the actual neighbors, including a script-created text
// node the tree builder has never wrapped. Foster insertion occurs before table.
let live = startMutableDocument f "<body><script></script>after<table>more<tr><td>cell</td></tr></table>"
match advanceMutableDocument live with PausedScript _ -> () | _ -> failwith "expected parser pause"
let body = live.Body.Value
let scriptText = createText f "before/"
appendChild body scriptText
match resumeMutableDocument live with Complete -> () | _ -> failwith "parser did not finish"
require "merged into actual preceding text" (getTextContent scriptText = "before/aftermore")
require "fostered text precedes table" (body.childCount = 3 && optId scriptText.nextSibling = optId body.lastChild)

// Four times the width must not approach sixteen times the allocations. Use
// thread allocation, not a wall-clock threshold; warm up JIT and parser tables.
let allocated work width =
    let before = GC.GetAllocatedBytesForCurrentThread()
    work width
    GC.GetAllocatedBytesForCurrentThread() - before
let spliceWide width =
    let factory = createFactory ()
    let parent = createElement factory "main" []
    let nodes = Array.init width (fun _ -> createElement factory "i" [])
    for n in nodes do appendChild parent n
    for i in 1 .. 2 .. width - 1 do removeChild parent nodes.[i]
    for i in 0 .. 2 .. width - 1 do removeChild parent nodes.[i]
    require "wide removal" (parent.firstChild.IsNone && parent.childCount = 0)
let parseWide width =
    let state = startMutableDocument (createFactory ()) ("<body>" + String.replicate width "<i></i>x")
    match advanceMutableDocument state with Complete -> () | _ -> failwith "unexpected script"
    require "all wide parser children retained" (state.Body.Value.childCount = 2 * width)
for label, work in ["append/remove", spliceWide; "live parse", parseWide] do
    work 32
    let small, large = allocated work 256, allocated work 1024
    require (sprintf "%s allocation growth: %d -> %d bytes" label small large) (large < 7L * small)
printfn "PASS DOM child splices, shadow containment and linear allocation growth"

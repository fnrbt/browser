#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom
let host : VmDocument.Host = { Resolve=(fun _ u->u); Fetch=(fun _->Error "offline"); FetchSheets=ignore;FetchScript=(fun _->Ok None);FontFace=(fun _->None) }
let make css =
    let html = "<!doctype html><html><head id='head'></head><body id='body'><style>body{margin:0;width:300px}"+css+"</style><article class='group'><div id='a'></div> <!--gap--> <div class='next' id='b'></div><div class='last' id='c'></div></article>" + String.replicate 64 "<section></section>" + "</body></html>"
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    VmDocument.layout d 800. 600. |> ignore
    d
let get (d:VmDocument.Document) id=(getElementById d.DocumentNode id).Value
let width d id = let _,_,w,_ = VmDocument.layoutNode d (get d id) in w
let eq expected actual = if expected <> actual then failwithf "expected %A got %A" expected actual
let append (d:VmDocument.Document) = let n=createElement d.Factory "script" [] in appendChild (get d "head") n; n
let css=".on + .next{width:61px}.on + .next + .last{width:77px}.group > .on ~ .last{height:4px}:is(.scope .stack)>:not([hidden])~:not([hidden]){width:1px}[class*=space-]:where([dir=rtl])>*~*{width:2px}"
let d=make css
let lines=ResizeArray<string>()
d.TraceLayout <- Some lines.Add
append d |> ignore
eq 300. (width d "body")
if lines |> Seq.exists(fun s -> s.StartsWith("mark:sibling") && s.Contains("node=body#")) then failwith "unrelated head edit invalidated body"
let boxes = lines |> Seq.find(fun s -> s.StartsWith("end geometry boxes=")) |> fun s -> int (s.Split(' ').[2].Substring(6))
if boxes >= 8 then failwithf "unrelated edit recomputed %d boxes" boxes
setAttribute (get d "a") "class" "on"
eq 61. (width d "b"); eq 77. (width d "c")
let _,_,_,h = VmDocument.layoutNode d (get d "c")
eq 4. h
setAttribute (get d "a") "class" ""
eq 300. (width d "b"); eq 300. (width d "c")
let dependent=make (css+"head:empty + body{width:111px}")
eq 111. (width dependent "body")
let script=append dependent
eq 300. (width dependent "body")
removeChild (get dependent "head") script
eq 111. (width dependent "body")
printfn "PASS unrelated head edit recomputed %d boxes; actual head:empty dependency, adjacent chain, scoped general sibling and removed class updated geometry" boxes

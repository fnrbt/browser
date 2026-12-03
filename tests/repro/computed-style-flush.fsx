#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom
let host : VmDocument.Host = { Resolve=(fun _ u->u); Fetch=(fun _->Error "offline"); FetchSheets=ignore; FetchScript=(fun _->Ok None); FontFace=(fun _->None) }
let doc css =
    let html="<!doctype html><html><head><style>"+css+"</style></head><body id='body'><main id='parent' style='width:240px'><div id='child'></div></main></body></html>"
    let d=VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    VmDocument.layout d 800. 600. |> ignore
    d
let get (d:VmDocument.Document) id=(getElementById d.DocumentNode id).Value
let read d p = VmDocument.computedStyle d (get d "child") p
let eq exp actual = if actual<>exp then failwithf "expected %A got %A" exp actual
let d=doc "#child{padding:7px}.changed:has(.marker) main > #child{padding-top:var(--pad);color:#123456}"
let parent,body=get d "parent",get d "body"
eq "7px" (read d "paddingTop")
let initial=d.LayoutPass
let marker=createElement d.Factory "aside" ["class","marker"]
appendChild body marker
setAttribute body "style" "--pad:11px"
setAttribute body "class" "changed"
eq "11px" (read d "paddingTop")
eq "7px" (read d "padding-left")
eq "rgb(18, 52, 86)" (read d "color")
eq initial d.LayoutPass
eq true d.Root.subtreeDirty
removeChild body marker
eq "7px" (read d "paddingTop")
eq initial d.LayoutPass
setAttribute (get d "child") "style" "padding-top:10%"
setAttribute parent "style" "width:310px"
eq "31px" (read d "paddingTop")
if d.LayoutPass<=initial then failwith "percentage read skipped layout"
let laid=d.LayoutPass
eq "31px" (read d "paddingTop"); eq laid d.LayoutPass
setAttribute parent "style" "width:270px"
eq "27px" (read d "paddingTop")
let c=doc "main{container-type:inline-size}#child{padding-top:2px}@container (min-width:300px){#child{padding-top:9px}}"
eq "2px" (read c "paddingTop")
setAttribute (get c "parent") "style" "width:320px"
eq "9px" (read c "paddingTop")
printfn "PASS style-only fixed padding, fresh ancestor/child/relational selectors and variables, preserved geometry dirtiness, percentage resolution and container-query fallback"

let focusedDoc = doc "main,div,button{padding-top:2px}main:focus-within,div:focus-within,button:focus-within{padding-top:9px}"
let left = get focusedDoc "parent"
let branch = get focusedDoc "child"
let right = createElement focusedDoc.Factory "main" []
let button = createElement focusedDoc.Factory "button" []
appendChild (get focusedDoc "body") right
appendChild branch button
let checkFocus node expected =
    eq (if expected then "9px" else "2px") (VmDocument.computedStyle focusedDoc node "paddingTop")
setFocused button true
checkFocus button true
checkFocus left true
appendChild right branch
checkFocus left false
checkFocus right true
removeChild right branch
checkFocus right false
appendChild left branch
let shadow = createShadowRoot focusedDoc.Factory left "open"
checkFocus left false
appendChild shadow branch
checkFocus left true
setFocused button false
checkFocus left false
setFocused button true
clearChildren shadow
checkFocus left false
printfn "PASS :focus-within on self, reparent, detach, shadow replacement, blur and bulk removal"

let live = doc "#child{padding-top:1px;padding-bottom:10%}#child:hover{padding-top:2px}#child:active{padding-top:3px}@media(min-width:900px){#child{padding-top:4px}}"
let target = get live "child"
setAttribute target "class" "dirty"
eq "1px" (read live "paddingTop")
setHovered target true
eq "2px" (read live "paddingTop")
setActive target true
eq "3px" (read live "paddingTop")
setActive target false
setHovered target false
live.ViewWidth <- 1000.
eq "4px" (read live "paddingTop")
eq "24px" (read live "paddingBottom")
printfn "PASS live style reads across hover, active, viewport changes and percentage padding on the same element"

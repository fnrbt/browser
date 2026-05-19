#r "js/bin/Debug/net10.0/Js.dll"

let run name code =
    printfn "-- %s" name
    try
        let result = Js.Program.runPageScript code
        printfn "result=%s" (Js.Runtime.LegacyManagedRuntime.valueToString result)
    with ex ->
        printfn "error=%s" ex.Message
    match Js.Runtime.Context.flushConsoleOutput() with
    | Some output -> printf "%s" output
    | None -> ()

run "single Td" "function Td(){function a(){throw Error('x');} Object.setPrototypeOf(a,a.prototype); return a}; var x=Td(); typeof x"
run "many Td" "function Td(){function a(){throw Error('x');} Object.setPrototypeOf(a,a.prototype); return a}; var a=Td(),b=Td(),c=Td(),d=Td(),e=Td(),f=Td(),g=Td(),h=Td(),i=Td(),j=Td(),k=Td(),l=Td(); typeof l"
run "assign Td to object property" "var _={}; function Td(){function a(){throw Error('x');} Object.setPrototypeOf(a,a.prototype); return a}; _.Qr=Td(); typeof _.Qr"
run "assign repeated Td to object properties" "var _={}; function Td(){function a(){throw Error('x');} Object.setPrototypeOf(a,a.prototype); return a}; _.Qr=Td(); _.Rr=Td(); _.Sr=Td(); _.Tr=Td(); typeof _.Tr"
run "Td with pre declaration log" "function Td(){console.log('td-enter'); function a(){throw Error('x');} console.log('td-after-decl'); Object.setPrototypeOf(a,a.prototype); console.log('td-after-setproto'); return a}; var x=Td(); typeof x"
run "Td assigned with pre declaration log" "var _={}; function Td(){console.log('td-enter'); function a(){throw Error('x');} console.log('td-after-decl'); Object.setPrototypeOf(a,a.prototype); console.log('td-after-setproto'); return a}; _.Qr=Td(); typeof _.Qr"
run "Td with typeof prototype log" "function Td(){console.log('td-enter'); function a(){throw Error('x');} console.log('td-before-setproto typeof-a-proto=' + typeof a.prototype); Object.setPrototypeOf(a,a.prototype); console.log('td-after-setproto'); return a}; var x=Td(); typeof x"
run "Td assigned with typeof prototype log" "var _={}; function Td(){console.log('td-enter'); function a(){throw Error('x');} console.log('td-before-setproto typeof-a-proto=' + typeof a.prototype); Object.setPrototypeOf(a,a.prototype); console.log('td-after-setproto'); return a}; _.Qr=Td(); typeof _.Qr"
run "call custom proto function" "function Td(){function a(){throw Error('x');} Object.setPrototypeOf(a,a.prototype); return a}; var x=Td(); var ok=0; try { x(); } catch(e) { ok = e instanceof Error ? 1 : 2; } ok"

let filler = String.replicate 12000 "var __pad=0;"
let largeWrappedTd =
    "\"use strict\";this.default_base=this.default_base||{};(function(_){var window=this;" +
    filler +
    "console.log('large-before-Td');Td=function(){console.log('large-td-enter');function a(){throw Error();}console.log('large-td-after-decl');Object.setPrototypeOf(a,a.prototype);console.log('large-td-after-setproto');return a};var Gd={};var xd;console.log('large-before-Qr');_.Qr=Td();console.log('large-after-Qr');_.Rr=Td();console.log('large-after-Rr');typeof _.Qr}).call(this,this.default_base);"
run "large wrapped Td" largeWrappedTd

let distinctVarFiller =
    [ for i in 0 .. 2500 -> sprintf "var p%d=%d;function f%d(){return p%d};" i i i i ]
    |> String.concat ""
let manyBindingsWrappedTd =
    "\"use strict\";this.default_base=this.default_base||{};(function(_){var window=this;" +
    distinctVarFiller +
    "console.log('many-bindings-before-Td');Td=function(){console.log('many-bindings-td-enter');function a(){throw Error();}console.log('many-bindings-td-after-decl');Object.setPrototypeOf(a,a.prototype);console.log('many-bindings-td-after-setproto');return a};var Gd={};var xd;console.log('many-bindings-before-Qr');_.Qr=Td();console.log('many-bindings-after-Qr');typeof _.Qr}).call(this,this.default_base);"
run "many bindings wrapped Td" manyBindingsWrappedTd

let mapThenTd =
    "var _={}; console.log('map-then-td-before-map'); var h=Object.seal({x:4}); var m=new Map([[h,'s']][Symbol.iterator]()); var it=m.entries(); console.log('map-then-td-next=' + it.next().value[1]); function Td(){console.log('map-then-td-enter'); function a(){throw Error('x');} console.log('map-then-td-after-decl'); Object.setPrototypeOf(a,a.prototype); console.log('map-then-td-after-setproto'); return a}; console.log('map-then-td-before-Qr'); _.Qr=Td(); console.log('map-then-td-after-Qr'); typeof _.Qr"
run "map iterator then Td" mapThenTd

let wrappedMapThenTd =
    "\"use strict\";this.default_base=this.default_base||{};(function(_){var window=this; console.log('wrapped-map-then-td-before-map'); var h=Object.seal({x:4}); var m=new Map([[h,'s']][Symbol.iterator]()); var it=m.entries(); console.log('wrapped-map-then-td-next=' + it.next().value[1]); Td=function(){console.log('wrapped-map-then-td-enter'); function a(){throw Error('x');} console.log('wrapped-map-then-td-after-decl'); Object.setPrototypeOf(a,a.prototype); console.log('wrapped-map-then-td-after-setproto'); return a}; console.log('wrapped-map-then-td-before-Qr'); _.Qr=Td(); console.log('wrapped-map-then-td-after-Qr'); typeof _.Qr}).call(this,this.default_base);"
run "wrapped map iterator then Td" wrappedMapThenTd

#r "js/bin/Debug/net10.0/Js.dll"

let run source =
    let result = Js.Program.runPageScript source
    match Js.Runtime.Context.flushConsoleOutput() with
    | Some output -> printf "%s" output
    | None -> ()
    if result.IsString then printfn "%s" (Js.Runtime.LegacyManagedRuntime.valueToString result)
    elif result.IsUndefined then printfn "undefined"
    elif result.IsObject then printfn "object"
    elif result.IsFunction then printfn "function"
    else printfn "bits=0x%X" (uint64 result.Bits)

run "var C=function(){}; C.Ib=undefined; var k={}; k.na=function(){C.Ib.na.call(this);}; 'ok';"
run "var k={}; k.isAvailable=function(){try{}catch(c){return c instanceof DOMException && c.name === 'x'}}; 'domex-ok';"
run "typeof Uint8Array + ':' + (function(){try{new Uint8Array(1); return 'new-ok'}catch(e){return e.name + ':' + e.message}})();"
run "Array(576).length + ':' + (function(){var a=[]; a.length=576; return a.length})() + ':' + (function(){var a=[]; a[575]=1; return a.length})();"
run "(function(){return arguments[0]})(576) + ':' + (function(n){return n})(576) + ':' + (typeof 576);"
run "[].length + ':' + [1].length + ':' + [1,2,3].length;"
run "(function(){var a=[]; return a.length + ':' + (a.length=5) + ':' + a.length})();"
run "new Array(5).length + ':' + Array(5).length + ':' + Array.of(1,2,3).length;"

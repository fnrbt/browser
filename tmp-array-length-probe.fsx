#r "js/bin/Debug/net10.0/Js.dll"

let run source =
    printfn "SOURCE: %s" source
    let result = Js.Program.runPageScript source
    match Js.Runtime.Context.flushConsoleOutput() with
    | Some output -> printf "%s" output
    | None -> ()
    printfn "RESULT: %s" (Js.Runtime.LegacyManagedRuntime.valueToString result)

run "[].length"
run "(function(){var a=[]; return a.length + ':' + (a.length=5) + ':' + a.length})();"
run "(function(){var a=[]; a.length=5; a[4]=1; return a.length + ':' + a[4]})();"
run "Array(5).length"
run "new Array(5).length"
run "(function(){var o={}; o.x=5; return o.x})();"

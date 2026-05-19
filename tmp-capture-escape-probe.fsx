#r "js/bin/Debug/net10.0/Js.dll"

let run label source =
    try
        let result = Js.Program.runPageScript source
        let text =
            if result.IsString then Js.Runtime.LegacyManagedRuntime.valueToString result
            elif result.IsUndefined then "undefined"
            else sprintf "bits=0x%X" (uint64 result.Bits)
        printfn "%s => %s" label text
    with ex ->
        printfn "%s EXN %s" label ex.Message

run "direct captured number" "function f(){ var x = 4; function g(){ return x + 1; } return g(); } f()"
run "property escaped captured number" "function f(){ var x = 4; function g(){ return x + 1; } var o = {}; o.m = g; return o.m(); } f()"
run "object literal escaped captured number" "function f(){ var x = 4; function g(){ return x + 1; } var o = { m: g }; return o.m(); } f()"
run "array escaped captured number" "function f(){ var x = 4; function g(){ return x + 1; } var a = []; a[0] = g; return a[0](); } f()"
run "property escaped captured raw" "function f(){ var x = 4; function g(){ return x; } var o = {}; o.m = g; return o.m(); } f()"
run "property escaped captured plus constant" "function f(){ var x = 4; function g(){ return x + 1; } var o = {}; o.m = g; return String(x) + ':' + String(o.m()); } f()"
run "property escaped mutated captured plus" "function f(){ var x = 4; function g(){ return x + 1; } var o = {}; o.m = g; x = 6; return o.m(); } f()"

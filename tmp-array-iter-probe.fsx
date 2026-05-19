#r "js/bin/Debug/net10.0/Js.dll"

let run label source =
    printfn "-- %s --" label
    let result = Js.Program.runPageScript source
    match Js.Runtime.Context.flushConsoleOutput() with
    | Some output -> printf "%s" output
    | None -> ()
    if result.IsString then printfn "%s" (Js.Runtime.LegacyManagedRuntime.valueToString result)
    elif result.IsUndefined then printfn "undefined"
    elif result.IsObject then printfn "object"
    else printfn "bits=0x%X" (uint64 result.Bits)

run "split only" """
var ns="absolute_experiments client_dev_domain client_dev_expflag client_dev_regex_map client_dev_root_url client_rollout_override expflag forcedCapability jsfeat jsmode mods theme".split(" ");
'len=' + ns.length;
"""

run "split instanceof isolated" """
var ns="a b c".split(" ");
'inst=' + (ns instanceof Array);
"""

run "split symbol typeof isolated" """
var ns="a b c".split(" ");
'sym=' + typeof Symbol + ',iterSym=' + String(Symbol.iterator);
"""

run "split iterator lookup isolated" """
var ns="a b c".split(" ");
'iter=' + typeof ns[Symbol.iterator];
"""

run "split instanceof only" """
var ns="a b c".split(" ");
'len=' + ns.length + ',inst=' + (ns instanceof Array) + ',iter=' + typeof ns[Symbol.iterator];
"""

run "manual array iterator next" """
var ns="a b c".split(" ");
var it = ns[Symbol.iterator]();
var a = it.next();
var b = it.next();
var c = it.next();
var d = it.next();
'vals=' + a.value + b.value + c.value + ',done=' + d.done;
"""

run "manual sa loop" """
var sa=function(a){var b=0;return function(){return b<a.length?{done:!1,value:a[b++]}:{done:!0}}};
var ns="a b c".split(" ");
var z={next:sa(ns)};
var b,c=[];
while(!(b=z.next()).done) c.push(b.value);
'len=' + c.length + ',vals=' + c.join(',');
"""

run "ta native array only" """
var _ = {};
_.ta=function(a){if(!(a instanceof Array)){throw Error('not array')}return a};
var ns="a b c".split(" ");
var r=_.ta(ns);
'len=' + r.length;
"""

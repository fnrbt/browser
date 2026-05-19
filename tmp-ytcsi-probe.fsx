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

let setup = "globalThis.window = globalThis; globalThis.ytcsi = { tick: function(a){ globalThis.hit = a; return 'tickret'; } };"

run "direct" (setup + " window.ytcsi.tick('x')")
run "and-chain" (setup + " window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x')")
run "and-chain-string" (setup + " try { window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); String(globalThis.hit); } catch(e) { 'caught:' + e.name + ':' + e.message; }")
run "with-prefix" (setup + " try { console.log('before'); window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); console.log('after'); 'ok'; } catch(e) { 'caught:' + e.name + ':' + e.message; }")
run "cached" (setup + " var y = window.ytcsi; y && y.tick && y.tick('x')")
run "plain-global" (setup + " ytcsi && ytcsi.tick && ytcsi.tick('x')")
run "if-form" (setup + " if (window.ytcsi && window.ytcsi.tick) window.ytcsi.tick('x'); String(globalThis.hit)")
run "missing-chain" "globalThis.window = globalThis; delete globalThis.ytcsi; try { window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); 'ok'; } catch(e) { 'caught:' + e.name + ':' + e.message; }"
run "missing-chain-expr" "globalThis.window = globalThis; delete globalThis.ytcsi; window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x')"
run "local-window-missing" "globalThis.window = globalThis; delete globalThis.ytcsi; (function(){ var window = this; try { window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); return 'ok'; } catch(e) { return 'caught:' + e.name + ':' + e.message; } }).call(this)"
run "local-window-strict-prefix-missing" "try{}catch(e){} \"use strict\"; globalThis.window = globalThis; delete globalThis.ytcsi; (function(){ var window = this; try { window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); return 'ok'; } catch(e) { return 'caught:' + e.name + ':' + e.message; } }).call(this)"

let manyVars = String.concat ";" [ for i in 0..1200 -> sprintf "var v%d=%d" i i ]
run "large-local-window-missing" ("try{}catch(e){} \"use strict\"; globalThis.window = globalThis; delete globalThis.ytcsi;" + manyVars + ";(function(){ var window = this; try { console.log('large-before y=' + typeof window.ytcsi); window.ytcsi && window.ytcsi.tick && window.ytcsi.tick('x'); console.log('large-after'); return 'ok'; } catch(e) { return 'caught:' + e.name + ':' + e.message; } }).call(this)")

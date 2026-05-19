#r "js/bin/Debug/net10.0/Js.dll"

let script = System.IO.File.ReadAllText("/tmp/opencode/yt-latest-dump/script-00.js")

ignore (Js.Program.runPageScript """
globalThis.window = globalThis;
globalThis.self = globalThis;
globalThis.document = { readyState: 'loading' };
globalThis.bridgeDocumentGetElementById = function(){ return null; };
globalThis.bridgeDocumentQuerySelector = function(){ return null; };
globalThis.bridgeDocumentQuerySelectorAll = function(){ return []; };
globalThis.bridgeDocumentCreateElement = function(name){ return { nodeName: String(name).toUpperCase() }; };
""")

printfn "[script00] running len=%d" script.Length
let result = Js.Program.runPageScript script
let text =
    if result.IsString then Js.Runtime.LegacyManagedRuntime.valueToString result
    elif result.IsUndefined then "undefined"
    else sprintf "bits=0x%X" (uint64 result.Bits)
printfn "[script00] done result=%s" text

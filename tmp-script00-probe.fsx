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
let text = Js.Program.runPageScriptToString script
printfn "[script00] done result=%s" text

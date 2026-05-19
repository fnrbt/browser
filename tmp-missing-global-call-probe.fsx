#r "js/bin/Debug/net10.0/Js.dll"

let probe code =
    let result = Js.Program.runPageScript code
    printfn "%s => %s" code (Js.Runtime.LegacyManagedRuntime.valueToString result)

probe "(function(){ var out; try { missingGlobalFunction(); out = 'after'; } catch(e) { out = 'caught:' + e.name; } return out; })()"
probe "(function(){ var out; try { var x = missingGlobalFunction(); out = 'after:' + x; } catch(e) { out = 'caught:' + e.name; } return out; })()"
probe "(function(){ return String(Object.prototype.hasOwnProperty.call(globalThis, 'missingGlobalFunction')) + ':' + String('missingGlobalFunction' in globalThis); })()"
probe "var out; try { missingGlobalFunction(); out = 'after'; } catch(e) { out = 'caught:' + e.name; } out"

#r "js/bin/Debug/net10.0/Js.dll"
#r "app/bin/Debug/net10.0/App.dll"

let show label value =
    let text = Js.Runtime.LegacyManagedRuntime.valueToString value
    printfn "%s => %s" label text

let run label source =
    try
        let value = Js.Program.run source
        show label value
    with ex ->
        printfn "%s EXN %s" label ex.Message

let html = """<html><body><div id="target"></div><script>
window.__probeRan = 'yes';
document = window.document;
var node = document.querySelector ? document.querySelector('#target') : null;
if (node) node.setAttribute('data-hit', 'yes');
</script></body></html>"""

printfn "before dom bridge"
run "unshift length" "var a = [1,2,3]; a.unshift(0)"

printfn "install dom bridge"
let _state = App.BrowserApp.TestHelpers.createTestBrowser 800 600 html

printfn "after dom bridge"
run "unshift length" "var a = [1,2,3]; a.unshift(0)"
run "push length" "var a = []; for (var i = 0; i < 100; i++) a.push(i); a.length"
run "object keys" "var s = Symbol('x'); var obj = { a: 1 }; obj[s] = 2; Object.keys(obj).join(',')"

printfn "after reset"
Js.Program.resetForNavigation()
run "unshift length" "var a = [1,2,3]; a.unshift(0)"
run "push length" "var a = []; for (var i = 0; i < 100; i++) a.push(i); a.length"
run "object keys" "var s = Symbol('x'); var obj = { a: 1 }; obj[s] = 2; Object.keys(obj).join(',')"

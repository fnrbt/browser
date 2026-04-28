/// Regression tests for the JS runtime (heap, arrays, prototypes, etc.)
/// These run actual JS code through the JIT and check results.
module App.Sim.JsRuntimeTests

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

let private test (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let result = Js.Program.run code
        let resultStr = Js.Runtime.NetRuntime.valueToString result
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testGlobalAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.run code |> ignore
        let result = Js.Runtime.NetRuntime.getGlobalProperty globalName
        let resultStr = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 result))
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testGlobalPromiseValueAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.run code |> ignore
        let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty globalName |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        let raw = int32 promiseBits
        if raw <> 0 && Js.Value.Tagged.isHeap raw then
            let ptr = nativeint (int64 Js.Value.Tagged.heapBase + int64 raw)
            let marker = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 32n)
            let valueBits = int64 (System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 12n))
            let resultStr =
                if marker = Js.Runtime.Promise.PromiseMarkerVal then
                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 valueBits))
                else "<not-promise>"
            if resultStr = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
                printfn "FAIL: expected %s, got %s" expected resultStr
        else
            results <- results @ [{ Name = name; Passed = false; Message = "global was not a promise" }]
            printfn "FAIL: global was not a promise"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let runAll () =
    results <- []
    printfn ""
    printfn "JS Runtime Regression Tests"
    printfn "==========================="

    printfn ""
    printfn "--- Array.unshift heap safety ---"

    // Regression: unshift used to write beyond array capacity, corrupting adjacent heap objects
    test "unshift preserves adjacent object prototype"
        "var proto = { stateText: function() { return 'ok'; }, other: function() { return 1; } }; var obj = Object.create(proto); obj.x = 1; var arr = []; for (var i = 0; i < 20; i++) { arr.unshift({ tag: 'tag' + i, children: [] }); if (typeof obj.stateText !== 'function') { throw 'CORRUPT at ' + i; } } typeof obj.stateText"
        "function"

    test "unshift preserves class methods"
        "function C() { this.x = 1; } C.prototype.m1 = function() { return 1; }; C.prototype.m2 = function() { return 2; }; C.prototype.m3 = function() { return 3; }; C.prototype.m4 = function() { return 4; }; C.prototype.m5 = function() { return 5; }; var obj = new C(); var arr = []; for (var i = 0; i < 20; i++) { arr.unshift({v:i}); } typeof obj.m5"
        "function"

    test "unshift returns correct length"
        "var a = [1,2,3]; a.unshift(0)"
        "4"

    test "unshift prepends element"
        "var a = [2,3]; a.unshift(1); a[0]"
        "1"

    test "unshift preserves existing elements"
        "var a = [2,3]; a.unshift(1); a[1] + ',' + a[2]"
        "2,3"

    test "unshift multiple times"
        "var a = []; for (var i = 5; i >= 1; i--) a.unshift(i); a.join(',')"
        "1,2,3,4,5"

    test "unshift with objects"
        "var a = []; a.unshift({x:1}); a.unshift({x:2}); a[0].x + ',' + a[1].x"
        "2,1"

    test "unshift interleaved with push"
        "var a = [3]; a.unshift(1); a.push(5); a.unshift(0); a.push(6); a.join(',')"
        "0,1,3,5,6"

    printfn ""
    printfn "--- Array.push heap safety ---"

    test "push grows array correctly"
        "var a = []; for (var i = 0; i < 100; i++) a.push(i); a.length"
        "100"

    test "push preserves adjacent objects"
        "var obj = {x:1,y:2,z:3}; var a = []; for (var i = 0; i < 50; i++) a.push(i); obj.x + obj.y + obj.z"
        "6"

    printfn ""
    printfn "--- Class prototype integrity ---"

    test "class with many methods"
        "function BigClass() { this.x = 1; } for (var i = 0; i < 30; i++) { BigClass.prototype['m' + i] = (function(n) { return function() { return n; }; })(i); } var obj = new BigClass(); typeof obj.m0 + ',' + typeof obj.m15 + ',' + typeof obj.m29"
        "function,function,function"

    test "Object.create preserves prototype chain"
        "var base = { a: function() { return 1; }, b: function() { return 2; } }; var child = Object.create(base); child.c = 3; child.a() + child.b() + child.c"
        "6"

    printfn ""
    printfn "--- Symbol property keys ---"

    test "getOwnPropertySymbols returns symbol keys"
        "var s1 = Symbol('a'); var s2 = Symbol('b'); var obj = {}; obj[s1] = 'v1'; obj[s2] = 'v2'; obj.normal = 'v3'; Object.getOwnPropertySymbols(obj).length"
        "2"

    test "getOwnPropertySymbols values accessible"
        "var s = Symbol('x'); var obj = {}; obj[s] = 'hello'; var syms = Object.getOwnPropertySymbols(obj); obj[syms[0]]"
        "hello"

    test "Object.keys excludes symbol properties"
        "var s = Symbol('x'); var obj = { a: 1 }; obj[s] = 2; Object.keys(obj).join(',')"
        "a"

    test "symbol computed property in object literal"
        "var s = Symbol('k'); var obj = { [s]: 'val' }; obj[s]"
        "val"

    printfn ""
    printfn "--- String.split with regex capture groups ---"

    test "split with regex capture group"
        "'display:flex'.split(/:([^]+)/).join(',')"
        "display,flex,"

    test "split with regex capture group multiple"
        "'a1b2c'.split(/([0-9])/).join(',')"
        "a,1,b,2,c"

    printfn ""
    printfn "--- var hoisting (declaration without initializer) ---"

    // Regression: var x; without initializer was overwriting previously assigned value
    test "var without init doesn't clobber assignment"
        "function f() { q = 42; var q; return q; } f()"
        "42"

    test "var without init in ternary pattern"
        "function f() { typeof Date == 'function' ? (q = Date) : 0; var q; return typeof q; } f()"
        "function"

    test "multiple var without init"
        "function f() { a = 1; b = 2; c = a + b; var a, b, c; return c; } f()"
        "3"

    test "var with init still works"
        "function f() { var x = 10; return x; } f()"
        "10"

    if System.Environment.GetEnvironmentVariable("JS_BASELINE_V3_AWAIT_OSR_SCAFFOLD") = "1"
       && System.Environment.GetEnvironmentVariable("JS_BASELINE_V3_OSR_PROMISE_RESUME_SCAFFOLD") = "1" then
        printfn ""
        printfn "--- baseline-v3 await OSR scaffold ---"
        testGlobalPromiseValueAfterRun "async await resolves scaffold promise"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } globalThis.__osr_async_promise = f(); resolveP(5);"
            "__osr_async_promise"
            "7"
        testGlobalAfterRun "async await scaffold promise then observes value"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__osr_async_then = v; }); resolveP(5);"
            "__osr_async_then"
            "7"
        testGlobalAfterRun "async return await resumes through OSR"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return await p; } f().then(function(v){ globalThis.__osr_return_await = v; }); resolveP(9);"
            "__osr_return_await"
            "9"
        testGlobalAfterRun "async await assigned value return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; return y; } f().then(function(v){ globalThis.__osr_assign_return = v; }); resolveP(11);"
            "__osr_assign_return"
            "11"
        testGlobalAfterRun "async await multiply local"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 3; let y = await p; return x * y; } f().then(function(v){ globalThis.__osr_mul = v; }); resolveP(4);"
            "__osr_mul"
            "12"
        testGlobalAfterRun "async await rejection propagates"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ var y = await p; return y; } f().then(null, function(e){ globalThis.__osr_rejected = e; }); rejectP(13);"
            "__osr_rejected"
            "13"
        testGlobalAfterRun "async post-await throw rejects"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; throw y; } f().then(null, function(e){ globalThis.__osr_thrown = e; }); resolveP(17);"
            "__osr_thrown"
            "17"
        testGlobalAfterRun "async await uses parameter after resume"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(a){ var y = await p; return a + y; } f(6).then(function(v){ globalThis.__osr_param = v; }); resolveP(7);"
            "__osr_param"
            "13"
        testGlobalAfterRun "async expression await then return local"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 4; await p; return x + 3; } f().then(function(v){ globalThis.__osr_expr_await = v; }); resolveP(99);"
            "__osr_expr_await"
            "7"
        testGlobalAfterRun "async expression await then throw local"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 21; await p; throw x; } f().then(null, function(e){ globalThis.__osr_expr_throw = e; }); resolveP(99);"
            "__osr_expr_throw"
            "21"
        testGlobalAfterRun "async post-await assignment before return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 1; var y = await p; x = y + 4; return x; } f().then(function(v){ globalThis.__osr_assign_tail = v; }); resolveP(6);"
            "__osr_assign_tail"
            "10"
        testGlobalAfterRun "async post-await var before return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; var z = y * 2; return z; } f().then(function(v){ globalThis.__osr_var_tail = v; }); resolveP(6);"
            "__osr_var_tail"
            "12"

    // Summary
    let passed = results |> List.filter (fun r -> r.Passed) |> List.length
    let failed = results |> List.filter (fun r -> not r.Passed) |> List.length
    let total = results.Length
    printfn ""
    printfn "=========================================="
    printfn " Results: %d/%d passed, %d failed" passed total failed
    printfn "=========================================="

    if failed > 0 then
        printfn ""
        printfn "Failed tests:"
        for r in results do
            if not r.Passed then
                printfn "  - %s: %s" r.Name r.Message

    failed = 0

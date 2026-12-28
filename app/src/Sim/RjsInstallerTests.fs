/// The RJS1 path as rbt-os runs it: scripts compiled by the real Js.CompilerWorker
/// process, installed by the shared Platform.RjsInstaller, executed in the live
/// runtime. `--rjs-installer-test`; needs the worker binary (RBT_RJS_WORKER_PATH).
module App.Sim.RjsInstallerTests

open System.Runtime.InteropServices
open System.Text
open Platform.RjsInstaller

let private execute (entry: nativeint) =
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(entry)
    Js.Compile.Compile.runWithHeapNamed "rjs-installer-test" func |> ignore

let private run (session: RjsSession) (source: string) =
    compilePageScript session "test.js" (Encoding.UTF8.GetBytes source)
    |> App.RjsSharedHost.entryOrFail
    |> execute

/// Object literals with `count` distinct static shapes: the worker reserves one
/// shape-table entry for each.
let private literalShapes prefix count =
    [ for i in 1 .. count -> sprintf "{%s%d:1,z%s%d:2}" prefix i prefix i ]
    |> String.concat ","
    |> sprintf "globalThis.%sLits=[%s];" prefix

let private wideLiteral prefix count =
    [ for i in 1 .. count -> sprintf "%s%d:%d" prefix i i ]
    |> String.concat ","
    |> sprintf "{%s}"

/// Language features whose code depends on constants that the compiler and the
/// runtime image must agree on. A worker built from other compiler sources than the
/// image fails here.
let private languageProbes = [
    "class instance", "new (class A { constructor(x) { this.x = x } get() { return this.x } })(5).get()", "5"
    "derived class", "new (class B extends (class A { constructor(x) { this.x = x } }) { constructor() { super(3) } })().x", "3"
    "function constructor", "(function () { function F() { this.x = 1 } return new F().x })()", "1"
    "new.target", "(function () { let r = 0; function F() { r = new.target === F } new F(); return r })()", "true"
    "arrow is no constructor", "(function () { const f = () => 1; try { new f() } catch (e) { return e instanceof TypeError } return 'ok' })()", "true"
    "array and Set spread", "[...[1, 2], ...new Set([3])].join()", "1,2,3"
    "string spread", "[...'abc'].join()", "a,b,c"
    "Map destructuring", "(function () { const [[k, v]] = new Map([[1, 2]]); return k + ':' + v })()", "1:2"
    "for-of entries", "(function () { let s = 0; for (const [k, v] of new Map([[1, 2], [3, 4]])) s += k * v; return s })()", "14"
    "generator", "[...(function* () { yield 1; yield 2 })()].join()", "1,2"
    "class with an iterator", "[...new (class { *[Symbol.iterator]() { yield 7 } })()].join()", "7"
    "arguments spread", "(function () { return [...arguments].join() })(1, 2)", "1,2"
    "matchAll", "[...'a1b2'.matchAll(/\\d/g)].join()", "1,2"
    "accessor", "({ get a() { return 3 } }).a", "3"
]

let runAll () : bool =
    Js.Program.ensureJitInitialized () |> ignore
    let mutable ok = true
    let check name expected actual =
        if actual = expected then printfn "PASS rjs-installer %s" name
        else
            ok <- false
            printfn "FAIL rjs-installer %s: expected %s, got %s" name expected actual
    let guarded name expected (f: unit -> string) =
        check name expected (try f () with ex -> ex.Message)
    let result () = Js.Program.globalPropertyToString "result"
    // Compile the completion thunk natively before the session takes its seed.
    result () |> ignore

    let session = App.RjsSharedHost.createLiveSession None ignore

    guarded "language probes compile and run" "ok" (fun () ->
        languageProbes
        |> List.mapi (fun i (_, expr, _) ->
            sprintf "globalThis.probe%d = (function () { try { return String(%s) } catch (e) { return 'threw ' + e } })();" i expr)
        |> String.concat "\n"
        |> run session
        "ok")
    languageProbes |> List.iteri (fun i (name, _, expected) ->
        guarded name expected (fun () -> Js.Program.globalPropertyToString (sprintf "probe%d" i)))

    // The page creates shapes between two compiles. The next install must not take
    // their shape-table entries: a lookup through an overwritten shape misses, and an
    // object that is iterable is "not iterable" (excalidraw.com on rbt-os).
    guarded "runtime shapes survive the next install" "1,2|own60" (fun () ->
        run session """
            globalThis.list = {};
            for (let i = 0; i < 20; i++) list['own' + i] = i;
            list[Symbol.iterator] = function* () { yield 1; yield 2 };
            globalThis.wide = [];
            for (let i = 0; i < 80; i++) { const o = {}; o['own' + i] = 'own' + i; wide.push(o) }"""
        run session (
            literalShapes "a" 200
            + "try { globalThis.result = [...list].join() + '|' + wide[60].own60 } catch (e) { globalThis.result = String(e) }")
        result ())

    // The first literal needs overflow blocks, which the installer (not the worker)
    // places after the worker's shapes. The next compile must start behind them.
    guarded "overflow blocks survive the next install" "1,60,100" (fun () ->
        run session ("globalThis.big = " + wideLiteral "b" 100 + ";")
        run session (literalShapes "c" 50 + "globalThis.result = [big.b1, big.b60, big.b100].join();")
        result ())

    // A global read caches that no lexical binding shadows the property. Declaring one
    // in a later script must invalidate that cache.
    guarded "a later global lexical shadows a cached global read" "property,lexical" (fun () ->
        run session """
            globalThis.rjsShadowed = 'property';
            globalThis.readRjsShadowed = () => rjsShadowed;
            globalThis.before = ''; for (let i = 0; i < 5; i++) before = readRjsShadowed();"""
        run session "let rjsShadowed = 'lexical'; globalThis.result = before + ',' + readRjsShadowed();"
        result ())

    // A name that an earlier script introduced keeps its symbol.
    guarded "a name has one symbol across scripts" "41,42" (fun () ->
        run session "let rjsLexical = 41; globalThis.readRjsLexical = () => rjsLexical;"
        let known = session.NextSymbolId
        run session "globalThis.result = rjsLexical + ',' + (readRjsLexical() + 1);"
        let introduced = session.NextSymbolId - known
        if introduced <> 0 then sprintf "%d names interned again" introduced else result ())

    // Exercise both hot entries and an on-demand child across request boundaries.
    guarded "deferred closures, method receiver and loop tail" "50005000,501500,7" (fun () ->
        run session """
            function rjsSum(n) { var s = 0; while (n > 0) { s = s + n; n = n - 1; } return s; }
            function rjsStep(n) { return this.offset + n; }
            function rjsClosure(n) { return function (x) { return n + x; }; }
            globalThis.holder = {offset: 2, step: rjsStep};
            globalThis.incRjs = rjsClosure(1);"""
        run session """
            var total = 0;
            for (var j = 0; j < 1000; j++) total += holder.step(j);
            globalThis.result = [rjsSum(10000), total, incRjs(6)].join();"""
        if not (Js.Compile.BaselineV4.waitForIdlePageTierCompilerForTesting 10000) then
            failwith "timed out waiting for page compiler"
        Js.Compile.BaselineV4.drainCompletedPageTiers ()
        run session """
            if (holder.step(5) !== 7 || rjsSum(10000) !== 50005000)
                globalThis.result = 'bad promoted entry';"""
        Js.Compile.BaselineV4.reportEnteredPageTiers ()
        result ())
    ok

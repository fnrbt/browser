// From the repo root, after building App (start either command in the background):
// tools/heavy.sh -t 120 -m 3 dotnet fsi tests/repro/baseline-stack-dispatch.fsx alloc
// tools/heavy.sh -t 120 -m 3 env JS_GC_STRESS=4096 JS_GC_POISON=1 JS_GC_VERIFY=1 JS_B4_STACK_CHECK=1 JS_B4_EFFECT_CHECK=1 JS_BASELINE_V4_DEFER_BODIES=1 JS_BASELINE_V4_LAZY_FORCE_GC_IN_CALLBACK=1 dotnet fsi tests/repro/baseline-stack-dispatch.fsx diff
#r "../../app/bin/Debug/net10.0/Asm.dll"
#r "../../app/bin/Debug/net10.0/Compiler.dll"
#r "../../app/bin/Debug/net10.0/Js.dll"

open System
open System.Diagnostics
open Js.Compile
open Js.Runtime

AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", IO.Path.GetFullPath("app/bin/Debug/net10.0/"))
Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
Compile.useBaselineJIT <- true
let jit = Js.Program.ensureJitInitialized()
let equal name expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" name expected actual

let oracle (source: string) =
    let info = ProcessStartInfo("node", UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true)
    info.ArgumentList.Add("-e")
    info.ArgumentList.Add("process.stdout.write(String(eval(require('fs').readFileSync(0,'utf8'))))")
    use proc = Process.Start(info)
    proc.StandardInput.Write(source)
    proc.StandardInput.Close()
    let answer = proc.StandardOutput.ReadToEnd()
    proc.WaitForExit()
    equal "Node exit" 0 proc.ExitCode
    answer

let diff name body =
    let source = "(function(){" + body + "})()"
    let expected = oracle source
    equal name expected (Js.Program.runToString source)
    printfn "%s: %s" name expected

let differential () =
    diff "receiver, environment, argument evaluation, lazy entry, forwarding" """
        var order = '';
        function make(c) { return function(a,b) {
          var live = []; for (var i=0; i<40; ++i) live.push({value:i});
          return [this.tag,c.value,a.value,b.value,arguments.length,live[39].value].join(':');
        }; }
        var fn = make({value:13});
        var holder = {tag:11, get m(){ order += 'g'; return fn; }};
        function next(i) { order += i; return {value:i}; }
        var one = holder.m(next(1), next(2));
        var bound = fn.bind(holder, {value:3});
        var proxy = new Proxy(fn, {});
        holder.p = proxy;
        return [order,one,bound({value:4}),holder.p({value:5},{value:6})].join('|');
    """
    diff "zero/odd/even frames and native closures" """
        function f(a,b,c){return [arguments.length,a,b,c].join(':');}
        var o={f:f};
        return [f(),f(-3),f(1,2),f(1,2,3),o.f(),o.f(-3),o.f(1,2),o.f(1,2,3),
                Math.max(-11,-5,-7),Array.of('a','b','c').join('')].join('|');
    """
    diff "non-callables and thrown calls restore the caller frame" """
        var marks = 0; var o = {m:[1]};
        try { o.m(++marks); } catch(e) { if(e instanceof TypeError) marks+=2; }
        function boom(v){throw {v:v};}
        try { 5 + boom(7); } catch(e) { marks+=e.v; }
        function add(a,b){return a+b;} return add(marks,3);
    """
    // Generate actual syntax: spread would only exercise the array adapter.
    let args = String.Join(",", Array.init 4097 (fun i -> string (i % 23 - 11)))
    diff "4097 syntactic arguments, both call words" ("""
        function f() { return [arguments.length,arguments[0],arguments[4095],arguments[4096]].join(':'); }
        var o={m:f}; return f(""" + args + ")+'|'+o.m(" + args + ");")
    diff "forwarded apply array above the old 4096 cutoff" """
        var a=[{n:-1}]; for (var i=1;i<4099;i++) a.push(i);
        function f(){return [this.n,arguments.length,arguments[0].n,arguments[4098]].join(':');}
        return f.apply({n:8},a);
    """
    diff "shrunk large array still has a large-layout element base" """
        var a = new Array(65535); a[0]=42; a[1]=-9; a.length=2;
        return Reflect.apply(function(x,y){return x+':'+y+':'+arguments.length;},null,a);
    """
    // Implementation limit, unlike the cases above: 65534 is the largest
    // rest array the target's small-layout prologue can materialize.
    equal "excess argc must throw without entering the target" "range:0" (Js.Program.runToString """
        (function(){var entered=0; function target(){entered++;} try {
            Reflect.apply(target,null,new Array(65535));
        } catch(e) { return (e instanceof RangeError ? 'range' : 'other')+':'+entered; }
        return 'returned:'+entered;})()
    """)

let allocation () =
    Js.Program.runToString "var dispatchProbeTarget=function(){return 1;}; var dispatchProbeReceiver={m:dispatchProbeTarget}; 0" |> ignore
    let measure n call =
        let source = sprintf "(function(f,o){var s=0;for(var i=0;i<%d;++i)s+=%s;return s;})(dispatchProbeTarget,dispatchProbeReceiver)" n call
        let entry = Compile.compileWithFunctions jit source
        let invoke () =
            equal call (int64 (Js.Value.Tagged.mkSmi n)) (Compile.runWithHeapNamedWithoutCheckpoint "stack-argv-allocation" entry)
        invoke () // compile lazy targets, warm the IC; compilation is not part of the measurement
        let position () = Context.readCtx64 (int Context.ContextOffsets.AllocPtr)
        let collections () = Builtins.gcFullCount(), Builtins.gcMinorCount()
        let beforeGc, before = collections(), position()
        invoke ()
        let bytes = position() - before
        equal "measuring a single allocation space (run alloc without GC stress)" beforeGc (collections())
        bytes
    let slope call = measure 257 call - measure 1 call
    for target in ["f";"o.m"] do
        let zero = slope (target+"()")
        let seven = slope (target+"(1,2,3,4,5,6,7)")
        printfn "%s: JS heap bytes for 256 extra calls: zero args=%d seven args=%d" target zero seven
        equal (target+": passing arguments must not allocate per call") zero seven

match Array.tryLast fsi.CommandLineArgs with
| Some "alloc" -> allocation ()
| Some "diff" -> differential ()
| _ -> failwith "specify alloc or diff"

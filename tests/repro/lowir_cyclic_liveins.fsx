// dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_cyclic_liveins.fsx
// Run through tools/heavy.sh. Isolate the actual native label solver without exposing a compiler API.
open Js.IR.LowIR
open Js.IR.Types
open System.Diagnostics
open System.Reflection
let solve = typeof<Expr>.Assembly.GetType("Js.IR.LowCodeGen").GetMethod("labelLiveInsForEdges", BindingFlags.Static ||| BindingFlags.NonPublic)
let probe n step =
    // Persistent liveness is keyed by register id (LowCodeGen.LiveRegSet, bf829bce).
    let regs = Set.ofList [ 0..n-1 ]
    let input = MultiLabel [ for i in 0..n-1 -> string i, [], CaseRawBool(Vreg(VReg.stated i ValueKind.Int), Goto(string ((i+n+step)%n)), Return(Lit 0L)) ]
    let args = [|box true; box input|]
    let start = System.GC.GetAllocatedBytesForCurrentThread()
    let sw = Stopwatch.StartNew()
    let liveness = solve.Invoke(null,args)
    sw.Stop()
    let bytes = System.GC.GetAllocatedBytesForCurrentThread()-start
    let result = liveness.GetType().GetProperty("LiveIns", BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic).GetValue(liveness) :?> Map<string,Set<int>>
    if result.Count<>n || result |> Map.exists (fun _ actual -> actual<>regs) then failwith "incorrect cycle fixed point"
    printfn "labels=%d step=%d required-memberships=%d allocated-bytes=%d time-ms=%.3f" n step (n*n) bytes sw.Elapsed.TotalMilliseconds
for step in [1;-1] do for n in [4;64;128;256] do probe n step

// Build compiler/Compiler.fsproj, then run through tools/heavy.sh in the background:
// dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_branch_facts.fsx
open Js.IR.LowIR
open Js.IR.Types
open Js.IR.LowIROptimize
open System.Diagnostics

// N live facts followed by N branches. Each arm reads a distinct fact and
// exits; the graph, the bindings, and the required result all have size O(N).
let probe n =
    let reg i = VReg.stated i ValueKind.Int
    let fact i = reg (n+i)
    let mutable body = Return(Vreg(fact n))
    for i=n-1 downto 0 do body <- CaseRawBool(Vreg(reg i), Return(Vreg(fact i)), body)
    for i=n downto 0 do body <- LetAtom(fact i, Lit(int64 i), body)
    let f = { Name="comb"; Params=List.init n reg; ThisParam=false; EnvParam=false; DirectCallAbi=false; Body=body }
    let input = { Functions=[f]; Main=Return(Lit 0L) }
    let start = System.GC.GetAllocatedBytesForCurrentThread()
    let timer = Stopwatch.StartNew()
    let output = optimizeProgram input
    timer.Stop()
    let bytes = System.GC.GetAllocatedBytesForCurrentThread() - start
    let mutable expr = (List.exactlyOne output.Functions).Body
    for i in 0..n-1 do
        match expr with
        | CaseRawBool(Vreg cond, Return(Lit value), rest) when cond=reg i && value=int64 i -> expr <- rest
        | _ -> failwithf "lost arm %d" i
    match expr with Return(Lit v) when v=int64 n -> () | _ -> failwith "lost default"
    printfn "size=%d optimized-arms=%d allocated-bytes=%d elapsed-ms=%.2f" n n bytes timer.Elapsed.TotalMilliseconds

for n in [8;128;256;512;1024] do probe n

// Unlike fresh SSA temporaries, a LowIR register may be bound repeatedly.
// Only one fact changes on each write; the remaining aliases are unrelated.
let rebind n =
    let reg i = VReg.stated i ValueKind.Int
    let mutable body = Return(Vreg(reg 1))
    for i in n .. -1 .. 1 do body <- LetAtom(reg 1, Lit(int64 i), body)
    for i in n .. -1 .. 1 do body <- LetAtom(reg i, Lit(int64 i), body)
    let input = { Functions=[]; Main=body }
    let timer = Stopwatch.StartNew()
    let output = optimizeProgram input
    timer.Stop()
    if output.Main <> Return(Lit(int64 n)) then failwith "last assignment was lost"
    printfn "rebindings=%d elapsed-ms=%.2f" n timer.Elapsed.TotalMilliseconds

for n in [8;512;1024;2048;4096] do rebind n

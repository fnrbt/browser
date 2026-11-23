// dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_optimizer_scaling.fsx
// Run through tools/heavy.sh. Each case checks the complete affected IR shape.
open System
open System.Diagnostics
open System.Reflection
open Js.IR.Types
open Js.IR.LowIR
open Js.IR.LowIROptimize

let reg i = VReg.stated i ValueKind.Int
let methodOf name =
    let result = typeof<Expr>.Assembly.GetType("Js.IR.LowIROptimize").GetMethod(name, BindingFlags.Static ||| BindingFlags.NonPublic)
    if isNull result then failwithf "missing optimizer pass %s" name
    result
let constant = methodOf "specializeConstantLabelParams"
let jumps = methodOf "simplifyJumpLabels"
let ranges = methodOf "inferMultiLabelParamRanges"
let invoke (pass: MethodInfo) expr =
    pass.Invoke(null, [|box expr|]) :?> (Expr * OptimizeStats) |> fst
let check expected actual =
    if expected <> actual then failwithf "optimizer output mismatch\nexpected: %A\nactual: %A" expected actual
let measure name n action =
    let before = GC.GetAllocatedBytesForCurrentThread()
    let clock = Stopwatch.StartNew()
    action()
    clock.Stop()
    printfn "%s size=%d allocated=%d elapsed-ms=%.3f" name n (GC.GetAllocatedBytesForCurrentThread() - before) clock.Elapsed.TotalMilliseconds

// A nested group jumps upward; its argument must be rewritten with the outer
// parameter. Run it again to catch stale edge indexes after the nested rewrite.
let p = reg 0
let upward =
    MultiLabel [
        "entry", [], MultiLabel ["inner", [], GotoArgs("target", [Lit 4L])]
        "target", [p], Return(Vreg p)
    ]
let upwardExpected =
    MultiLabel [
        "entry", [], MultiLabel ["inner", [], GotoArgs("target", [])]
        "target", [], Return(Lit 4L)
    ]
check upwardExpected (invoke constant upward)
check upwardExpected (invoke constant upwardExpected)

// Existing lexical name matching is deliberate here: a rewritten inner
// target shadows a same-named outer target. The outer literal is not enough to
// specialize its parameter when the nested (now zero-argument) jump is seen.
let q = reg 1
let shadowed =
    MultiLabel [
        "entry", [], CaseRawBool(Lit 0L,
            MultiLabel ["target", [q], GotoArgs("target", [Lit 9L])],
            GotoArgs("target", [Lit 4L]))
        "target", [p], Return(Vreg p)
    ]
let shadowedExpected =
    MultiLabel [
        "entry", [], CaseRawBool(Lit 0L,
            MultiLabel ["target", [], GotoArgs("target", [])],
            GotoArgs("target", [Lit 4L]))
        "target", [p], Return(Vreg p)
    ]
// The inner target's body is its jump, not a use of q: specialization removes
// its parameter while leaving the outer target untouched.
check shadowedExpected (invoke constant shadowed)

let nested n =
    let mutable body = Return(Lit 0L)
    for i in 1..n do
        let label = "join" + string i
        body <- MultiLabel [
            "entry" + string i, [], CaseRawBool(Vreg(reg (n+i)), body, GotoArgs(label, [Vreg(reg (3*n+i))]))
            label, [reg i], Return(Vreg(reg i))
        ]
    body
for n in [64; 128; 256; 512] do
    let input = nested n
    measure "nested-labels" n (fun () ->
        let output = invoke constant input
        check input output)

let sharedTail n =
    MultiLabel (
        ["entry", [], Goto "step0"]
        @ [for i in 0..n-1 -> "step" + string i, [], Goto(if i+1=n then "last" else "step" + string (i+1))]
        @ ["last", [], Return(Lit 7L)])
for n in [64; 128; 256; 512] do
    measure "jump-chain" n (fun () ->
        check (MultiLabel ["last", [], Return(Lit 7L)]) (invoke jumps (sharedTail n)))
let cycle = MultiLabel ["entry", [], Goto "a"; "a", [], Goto "b"; "b", [], Goto "a"]
check cycle (invoke jumps cycle)

let rangeInput n negative =
    let target = "next"
    let baseJump = GotoArgs(target, [Lit 0L])
    let prefix =
        List.foldBack (fun i body -> LetAtom(reg (1000+i), Lit(int64 i), body)) [1..n] baseJump
    let entry =
        if negative then
            CaseRawBool(Lit 0L, GotoArgs(target, [Lit -1L]), prefix)
        else prefix
    ["entry", [], entry; target, [p], Return(Vreg p)]
let inferredCount blocks =
    let result = ranges.Invoke(null, [|box blocks|])
    let count = result.GetType().GetProperty("Count").GetValue(result) :?> int
    if count = 0 then 0
    else
        let values = result.GetType().GetProperty("Item").GetValue(result, [|box "next"|])
        let range = values.GetType().GetProperty("Item").GetValue(values, [|box p|])
        let flags = BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic
        let min = range.GetType().GetProperty("Min", flags).GetValue(range) :?> int64
        let max = range.GetType().GetProperty("Max", flags).GetValue(range) :?> int64
        if min <> 0L || max <> int64 Int32.MaxValue then failwithf "incorrect range: %d..%d" min max
        values.GetType().GetProperty("Count").GetValue(values) :?> int
for n in [64; 128; 256; 512] do
    measure "range-definitions" n (fun () ->
        if inferredCount (rangeInput n false) <> 1 then failwith "lost non-negative range"
        if inferredCount (rangeInput n true) <> 0 then failwith "branch leaked definitions or range")
printfn "optimizer scaling oracle PASS"

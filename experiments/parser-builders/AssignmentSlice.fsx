#load "AssignmentGrammar.fsx"
open System
open Js.Lang
open Js.Lang.Ast
open Js.Lang.Lexer
open AssignmentGrammar
// The AST output here is syntax before destructuring is lowered. Compare the
// supported slice with the shipping grammar as well as comparing both outputs.
let quiet = summary ignore
let attempt b t = try let struct(_,pos) = parse b t in Ok pos with SliceError(p,m) -> Error(p,m)
for valid,source in [true,"x";true,"x + y * 2";true,"a = b = c";true,"[x = y, {k: z}] = src";true,"({x, k:[y]} = src)";true,"[a+b]";true,"a += b";false,"x + y = z";false,"[a + b] = c";false,"({k:[a+b]} = c)";false,"[x] += y";false,"a +";false,"a b";false,"[x,,+"] do
    let t = tokenizeArray source
    let ast,light = attempt tree t,attempt quiet t
    let shipping = try Parser.parse ("("+source+");") |> ignore; true with _ -> false
    if ast <> light || Result.isOk ast <> valid || valid <> shipping then failwithf "%s: %A / %A; shipping %b" source ast light shipping
let names = ResizeArray<string>()
let t = tokenizeArray "{key:[x=y],z} = src"
parse (summary names.Add) t |> ignore
if Seq.toList names <> ["x";"y";"z";"src"] then failwithf "references %A" names
let struct(expr,_) = parse tree (tokenizeArray "a = b + c * d")
if expr <> EAssign(EVar "a", EBinary(Add,EVar "b",EBinary(Mul,EVar "c",EVar "d"))) then failwith "precedence"
let bench b t =
    let run() = for _ in 1..2000 do parse b t |> ignore
    run()
    let before = GC.GetAllocatedBytesForCurrentThread()
    run(); (GC.GetAllocatedBytesForCurrentThread()-before)/2000L
let input = tokenizeArray ("{k:[x=seed],z}=a" + String.replicate 64 "+b*c")
let full,light = bench tree input,bench quiet input
if light >= full then failwithf "no allocation reduction: %d vs %d" light full
printfn "Parity, precedence and reference checks passed; bytes/expression (pretokenized): AST %d, summary %d" full light

// Cost model for this slice only. Charge for lexing on every pass, retaining
// eager trees vs unique-name summaries across a batch, and ordinary .NET GC.
let workload = "{k:[x=seed],z}=a" + String.replicate 64 "+b*c"
let readTree() = let struct(e,_) = parse tree (tokenizeArray workload) in e
let readSummary() =
    let refs = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    parse (summary (refs.Add >> ignore)) (tokenizeArray workload) |> ignore
    refs
let batch eager used =
    if eager then
        let stored = Array.init 128 (fun _ -> readTree())
        GC.KeepAlive stored
    else
        let stored = Array.init 128 (fun _ -> readSummary())
        for _ in 1..used do GC.KeepAlive(readTree())
        GC.KeepAlive stored
let policies = [|true,0;false,0;false,32;false,128|]
for eager,used in policies do batch eager used
let observations = ResizeArray<_>()
for pass in 0..7 do
    for j in 0..3 do
        let eager,used = policies.[(pass+j)%4]
        let g = GC.CollectionCount 0
        let before = GC.GetAllocatedBytesForCurrentThread()
        let start = Diagnostics.Stopwatch.GetTimestamp()
        batch eager used
        observations.Add((eager,used),Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                         GC.GetAllocatedBytesForCurrentThread()-before, GC.CollectionCount(0)-g)
for policy in policies do
    let rows = observations |> Seq.filter(fun (p,_,_,_) -> p=policy) |> Seq.toArray
    let times = rows |> Array.map(fun (_,t,_,_) -> t) |> Array.sort
    let bytes = rows |> Array.averageBy(fun (_,_,b,_) -> float b)
    printfn "128 expressions, eager=%b reparsed=%d: median %.2f ms, %.2f MiB, gen0 collections over 8 batches %d"
        (fst policy) (snd policy) ((times.[3]+times.[4])/2.) (bytes/1048576.) (rows |> Array.sumBy(fun (_,_,_,g)->g))

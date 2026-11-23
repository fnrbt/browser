// Run through tools/heavy.sh after building Compiler.dll. Each invocation isolates one Core→CFG shape.
// Example: tools/heavy.sh -t 120 -m 4 dotnet fsi tools/core-to-cfg-complexity.fsx capture-chain 256
// Synthetic conversion-only IR; graph probes need not be executable JS programs.
#r "../compiler/bin/Debug/net10.0/Compiler.dll"
open System
open System.Diagnostics
open Js.IR
open Js.IR.Ident
module C = Js.IR.Core
module G = Js.IR.CoreToCFG

let shape = fsi.CommandLineArgs.[1]
let n = int fsi.CommandLineArgs.[2]
let lit = C.ELit 1L
let x = Ident.gen "capture"
let names = Array.init n (fun i -> Ident.gen (sprintf "f%d" i))
let body =
    match shape with
    | "flat" -> C.TSeq([for i in 0 .. n-1 -> C.SLet(Ident.gen (sprintf "v%d" i), lit)], C.THalt lit)
    | "wide-args" -> C.THalt(C.ECall(C.EVar(Ident.gen "callee"), [for _ in 1 .. n -> lit]))
    | "branches" ->
        let mutable t = C.THalt lit
        for _ in 1 .. n do t <- C.TIfRawBool(C.EBool true, C.THalt lit, t)
        t
    | "seq-left" ->
        let mutable t = C.THalt lit
        for _ in 1 .. n do t <- C.TSeqTerm(t, C.THalt lit)
        t
    | "blocks" ->
        let mutable t = C.THalt lit
        for _ in 1 .. n do t <- C.TBlock t
        t
    | "loops" ->
        let mutable t = C.THalt lit
        for _ in 1 .. n do t <- C.TLoop t
        t
    | "try" ->
        let mutable t = C.THalt lit
        for i in 1 .. n do t <- C.TTry(t, Ident.gen (sprintf "ex%d" i), C.THalt lit)
        t
    | "try-break" ->
        let mutable t = C.TBreak(0, [lit])
        for i in 1 .. n do t <- C.TTry(t, Ident.gen (sprintf "ex%d" i), C.THalt lit)
        C.TBlock t
    | "nested-expr" ->
        let mutable e = lit
        for _ in 1 .. n do e <- C.EPrim(Types.IAdd Types.W64, [e; lit])
        C.THalt e
    | "nested-function-expr" ->
        let mutable e = C.EVar x
        for _ in 1 .. n do e <- C.EPrim(Types.IAdd Types.W64, [e; lit])
        let f: C.FunDef =
            { Name = names.[0]; Params = []; Rest = None; Conv = FunConv.plain; Body = C.THalt e }
        C.TLetRec([f], C.TSeq([C.SLet(x, lit)], C.THalt(C.ECall(C.EFuncAddr names.[0], []))))
    | "normal-function-exprs" ->
        let stmts =
            [ for i in 0 .. n-1 ->
                C.SLet(Ident.gen (sprintf "local%d" i), C.EPrim(Types.IAdd Types.W64, [C.EVar x; lit])) ]
        let f: C.FunDef =
            { Name = names.[0]; Params = []; Rest = None; Conv = FunConv.plain
              Body = C.TSeq(stmts, C.THalt(C.EVar x)) }
        C.TLetRec([f], C.TSeq([C.SLet(x, lit)], C.THalt(C.ECall(C.EFuncAddr names.[0], []))))
    | "nested-load" ->
        let mutable e = lit
        for _ in 1 .. n do e <- C.ELoad(Types.W64, Types.LoadKind Types.ValueKind.Int, e)
        C.THalt e
    | "nested-props" ->
        let mutable e = C.EVar x
        for _ in 1 .. n do e <- C.EJsPropGet(e, "value")
        C.THalt e
    | "nested-direct-calls" ->
        let callee = Ident.gen "callee"
        let mutable e = lit
        for _ in 1 .. n do e <- C.ECall(C.EFuncAddr callee, [e])
        C.THalt e
    | "blocks-many-break" ->
        let mutable t = C.THalt lit
        for _ in 1 .. n do
            t <- C.TBlock(C.TSeqTerm(C.TBreak(0, [lit]), t))
        t
    | "capture-chain" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                yield { Name = names.[i]
                        Params = []
                        Rest = None
                        Conv = FunConv.plain
                        Body = C.THalt(if i = n-1 then C.EVar x else C.ECall(C.EFuncAddr names.[i+1], [])) } ]
        C.TLetRec(defs, C.TSeq([C.SLet(x, lit)], C.THalt(C.ECall(C.EFuncAddr names.[0], []))))
    | "global-captures" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                yield { Name = names.[i]; Params = []; Rest = None; Conv = FunConv.plain
                        Body = C.THalt(C.EVar x) } ]
        let calls = [ for i in 0 .. n-1 -> C.SDo(C.ECall(C.EFuncAddr names.[i], [])) ]
        C.TLetRec(defs, C.TSeq(C.SLet(x, lit) :: calls, C.THalt lit))
    | "mutual-cycle" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                yield { Name = names.[i]; Params = []; Rest = None; Conv = FunConv.plain
                        Body = C.THalt(C.EPrim(Types.IAdd Types.W64,
                            [C.EVar x; C.ECall(C.EFuncAddr names.[(i+1) % n], [])])) } ]
        let calls = [ for i in 0 .. n-1 -> C.SDo(C.ECall(C.EFuncAddr names.[i], [])) ]
        C.TLetRec(defs, C.TSeq(C.SLet(x, lit) :: calls, C.THalt lit))
    | "call-chain-no-capture" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                yield { Name = names.[i]
                        Params = []
                        Rest = None
                        Conv = FunConv.plain
                        Body = C.THalt(if i = n-1 then lit else C.ECall(C.EFuncAddr names.[i+1], [])) } ]
        C.TLetRec(defs, C.THalt(C.ECall(C.EFuncAddr names.[0], [])))
    | "reachable-nested-no-capture" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                let inner: C.FunDef =
                    { Name = Ident.gen (sprintf "inner%d" i); Params = []; Rest = None
                      Conv = FunConv.plain; Body = C.THalt lit }
                yield { Name = names.[i]; Params = []; Rest = None; Conv = FunConv.plain
                        Body = C.TLetRec([inner],
                            C.THalt(if i = n-1 then C.ECall(C.EFuncAddr inner.Name, [])
                                    else C.ECall(C.EFuncAddr names.[i+1], []))) } ]
        C.TLetRec(defs, C.THalt(C.ECall(C.EFuncAddr names.[0], [])))
    | "closure-reach" ->
        let defs: C.FunDef list =
            [ for i in 0 .. n-1 do
                yield { Name = names.[i]
                        Params = []
                        Rest = None
                        Conv = FunConv.plain
                        Body = C.THalt(if i = n-1 then C.EVar x else C.EVar names.[i+1]) } ]
        C.TLetRec(defs, C.THalt(C.EVar names.[0]))
    | "capture-seq-left" ->
        let mutable t = C.THalt(C.EVar x)
        for _ in 1 .. n do t <- C.TSeqTerm(t, C.THalt lit)
        let f: C.FunDef = { Name = names.[0]; Params = []; Rest = None; Conv = FunConv.plain; Body = t }
        C.TLetRec([f], C.TSeq([C.SLet(x, lit)], C.THalt(C.ECall(C.EFuncAddr names.[0], []))))
    | "capture-seq-defs" ->
        let mutable t = C.TSeq([C.SLet(Ident.gen "v0", lit)], C.THalt lit)
        for i in 1 .. n-1 do
            t <- C.TSeqTerm(t, C.TSeq([C.SLet(Ident.gen (sprintf "v%d" i), lit)], C.THalt lit))
        let f: C.FunDef =
            { Name = names.[0]; Params = []; Rest = None; Conv = FunConv.plain
              Body = C.TSeqTerm(t, C.THalt(C.EVar x)) }
        C.TLetRec([f], C.TSeq([C.SLet(x, lit)], C.THalt(C.ECall(C.EFuncAddr names.[0], []))))
    | _ -> failwithf "Unknown shape: %s" shape

for trial in 1 .. 2 do
    GC.Collect()
    let before = GC.GetAllocatedBytesForCurrentThread()
    let start = Stopwatch.GetTimestamp()
    let result = G.convert { C.Module.Main = body }
    let elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds
    let bytes = GC.GetAllocatedBytesForCurrentThread() - before
    let blocks = result.MainBlocks.Length + (result.Functions |> List.sumBy (fun f -> f.Blocks.Length))
    let statements = result.MainBlocks |> List.sumBy (fun b -> b.Stmts.Length)
    let statements = statements + (result.Functions |> List.sumBy (fun f -> f.Blocks |> List.sumBy (fun b -> b.Stmts.Length)))
    printfn "shape=%s n=%d trial=%d ms=%.3f bytes=%d functions=%d blocks=%d statements=%d" shape n trial elapsed bytes result.Functions.Length blocks statements
    if trial = 2 && Environment.GetEnvironmentVariable("CFG_FINGERPRINT") = "1" then
        let text = CfgIR.prettyModule result
        let digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes text)
        printfn "fingerprint=%s" (Convert.ToHexString digest)

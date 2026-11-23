module TestCps.CpsEmitTests

open Js.IR.CfgIR
open Js.IR.CFG
open Js.IR.Dominators
open Js.IR.SSA
open Js.IR.CpsConvert
open Js.IR.CpsEmit
open Js.IR.Ident

let private coreBlock id stmts term =
    { CoreBlock.Id = id; Stmts = stmts; Term = term }

let private graph blocks exceptionEdge =
    let initial = buildCFG (src "cps_graph") [] FunConv.plain 0 blocks
    let cfg =
        (match exceptionEdge with
         | Some (source, handler) ->
             { initial with
                 Blocks =
                     initial.Blocks
                     |> Map.change source (Option.map (fun b -> { b with ExnSucc = Some handler })) }
         | None -> initial)
        |> computePreds
    let dom = computeDominators cfg
    let ssa =
        { Name = cfg.Name
          Params = cfg.Params
          Conv = cfg.Conv
          Entry = cfg.Entry
          Blocks =
            cfg.Blocks
            |> Map.map (fun _ b ->
                { SSABlock.Id = b.Id
                  Phis = []
                  Stmts = b.Stmts
                  Term = b.Term
                  Succs = b.Succs
                  ExnSucc = b.ExnSucc
                  Preds = b.Preds }) }
    ssa, dom

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private siblingNames body =
    let names = ResizeArray<string>()
    let mutable rest = body
    let mutable reading = true
    while reading do
        match rest with
        | CpsLetCont(name, _, OneShot, _, tail) ->
            names.Add(name.Name)
            rest <- tail
        | _ -> reading <- false
    Seq.toList names

let private scopeGraph exn =
    graph
        [ coreBlock 0 [] (TIfRawBool(ABool true, 1, 2))
          coreBlock 1 [] (TGoto 3)
          coreBlock 2 [] (THalt(AInt 0L))
          coreBlock 3 (if exn then [SPushCatch 2] else []) (if exn then THalt(AInt 1L) else TGoto 2) ]
        (if exn then Some(3, 2) else None)

let private testNormalAndCatchScopes () =
    let normal, normalDom = scopeGraph false
    let exceptional, exceptionalDom = scopeGraph true
    let normalBody = (emitFunction normal normalDom).Body
    let catchBody = emitMain exceptional exceptionalDom
    let order = ["K_B2"; "K_B1"]
    let normalResult = expect "normal cross-subtree jumps keep target in scope" (siblingNames normalBody = order)
    let catchResult = expect "exception handler references keep target in scope" (siblingNames catchBody = order)
    normalResult + catchResult

let private testCycleFallback () =
    let ssa, dom =
        graph
            [ coreBlock 0 [] (TIfRawBool(ABool true, 1, 2))
              coreBlock 1 [] (TGoto 2)
              coreBlock 2 [] (TGoto 1) ]
            None
    expect "cyclic sibling dependencies retain original order"
        (siblingNames (emitMain ssa dom) = ["K_B1"; "K_B2"])

// Each branch has one leaf and one deeper branch. There are no cross-subtree
// edges; a subtree scan at every branch visits 2 + 4 + ... + 2*depth blocks.
let private comb depth =
    let blocks =
        [ for i in 0 .. depth - 1 do
              yield coreBlock (2*i) [] (TIfRawBool(ABool true, 2*i+1, 2*i+2))
              yield coreBlock (2*i+1) [] (THalt(AInt 0L))
          yield coreBlock (2*depth) [] (THalt(AInt 1L)) ]
    graph blocks None

let private countContinuations expr =
    let stack = System.Collections.Generic.Stack<CpsExpr>()
    stack.Push expr
    let mutable count = 0
    while stack.Count > 0 do
        match stack.Pop() with
        | CpsLetCont(_, _, OneShot, body, tail) ->
            count <- count + 1
            stack.Push body
            stack.Push tail
        | CpsIfRawBool(_, yes, no) ->
            stack.Push yes
            stack.Push no
        | CpsHalt _ | CpsAppCont _ -> ()
        | _ -> failwith "unexpected comb CPS shape"
    count

let private testDeepComb () =
    let depth = 1024
    let ssa, dom = comb depth
    let emitted = emitMain ssa dom
    expect "deep comb emits each continuation exactly once" (countContinuations emitted = 2*depth)

let runAll () =
    printfn "\n  CPS Emission Graph Tests"
    testNormalAndCatchScopes () + testCycleFallback () + testDeepComb ()

let bench () =
    printfn "CPS emit comb (branch nodes, CFG blocks, milliseconds)"
    for depth in [256; 512; 1024; 2048] do
        let ssa, dom = comb depth
        let timer = System.Diagnostics.Stopwatch.StartNew()
        let emitted = emitMain ssa dom
        timer.Stop()
        printfn "%d %d %.3f %d" depth (2*depth+1) timer.Elapsed.TotalMilliseconds (countContinuations emitted)

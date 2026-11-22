module TestCps.SsaDeadPhiTests

open Js.IR.CfgIR
open Js.IR.Ident
open Js.IR.CFG
open Js.IR.Dominators
open Js.IR.SSA
open Js.IR.SemanticDomains

module HL = Js.IR.HighLang

let private coreBlock id stmts term =
    { CoreBlock.Id = id; Stmts = stmts; Term = term }

let private construct name params' entry blocks =
    let cfg =
        buildCFG name params' Js.IR.Ident.FunConv.plain entry blocks
        |> pruneUnreachable
        |> computePreds
    let dom = computeDominators cfg |> computeDomFrontiers cfg
    constructSSA cfg dom

let private block id (ssa: SSACFG) =
    Map.find id ssa.Blocks

let private hasPhiFor originalVar block =
    block.Phis |> List.exists (fun phi -> phi.Var = originalVar)

let private blockHasSemanticBuiltin domain name block =
    block.Stmts
    |> List.exists (function
        | SSemanticBuiltin(_, { Domain = domain'; Name = name' }, _) -> domain' = domain && name' = name
        | _ -> false)

let private blockHasLegacyBuiltin name block =
    block.Stmts
    |> List.exists (function
        | SBuiltin(_, name', _) -> name' = name
        | _ -> false)

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private testDeadLoopLocalPhi () =
    let tmp = src "tmp"
    let ssa =
        construct
            (src "dead_phi_loop")
            []
            0
            [
                coreBlock 0 [] (TGoto 1)
                coreBlock 1 [] (TIfTaggedBool(ABool true, 2, 3))
                coreBlock 2 [SLet([tmp], EAtom(AInt 1L))] (TGoto 1)
                coreBlock 3 [] (THalt(AInt 0L))
            ]

    let header = block 1 ssa
    expect "dead loop-local temp phi is pruned" (not (hasPhiFor tmp header))

let private testLiveLoopCarriedPhi () =
    let x = src "x"
    let ssa =
        construct
            (src "live_phi_loop")
            []
            0
            [
                coreBlock 0 [SLet([x], EAtom(AInt 1L))] (TGoto 1)
                coreBlock 1 [] (TIfRawBool(AVar x, 2, 3))
                coreBlock 2 [SSet(x, AInt 0L)] (TGoto 1)
                coreBlock 3 [] (THalt(AVar x))
            ]

    let header = block 1 ssa
    expect "live loop-carried mutable phi is kept" (hasPhiFor x header)

let private testLargeJoinReadBeforeWrite () =
    let x, y, cond = src "x", src "y", src "condition"
    let leaves = 10001
    let join = 2 * leaves
    // Reachable, shallow tree: both values reach the join via many preds.
    // Its write to x must not kill the incoming value used just before it.
    let blocks =
        [ for i in 1 .. join - 1 do
              let defs =
                  if i = 2 || i = 3 then [SSet(x, AInt(int64 i))]
                  else []
              yield coreBlock i defs (if i < leaves then TIfRawBool(AVar cond, 2*i, 2*i+1) else TGoto join)
          yield coreBlock join [SLet([y], EAtom(AVar x)); SSet(x, AInt 0L)] (THalt(AVar y)) ]
    let result = construct (src "large_live_join") [cond] 1 blocks |> block join
    let incoming =
        result.Phis |> List.find (fun p -> p.Var = x) |> _.Args
    let values = incoming |> Seq.map (fun pair -> pair.Value) |> Set.ofSeq
    expect "large live join retains both reaching definitions before overwrite"
        (incoming.Count = leaves && values.Count = 2 && not (values.Contains AUndefined))

let private testCfgAndSsaRejectLegacyBuiltins () =
    let result = src "result"
    let input = src "input"
    let name = "method_str_slice"
    let cfgRejectsLegacy =
        try
            construct
                (src "ssa_builtin_reject")
                [input]
                0
                [
                    coreBlock 0 [SBuiltin(result, name, [AVar input; AInt 0L; AInt 1L])] (THalt(AVar result))
                ]
            |> ignore
            false
        with _ ->
            true
    let explicit =
        construct
            (src "ssa_builtin_explicit")
            [input]
            0
            [
                coreBlock 0 [SSemanticBuiltin(result, { Domain = JavaScriptSemantics; Name = name }, [AVar input; AInt 0L; AInt 1L])] (THalt(AVar result))
            ]

    let entry = block 0 explicit
    expect
        "CFG/SSA reject legacy CFG builtins and preserve explicit semantic builtin domains"
        (cfgRejectsLegacy
         && blockHasSemanticBuiltin JavaScriptSemantics name entry
         && not (blockHasLegacyBuiltin name entry))

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  SSA Dead Phi Tests"
    printfn "=========================================="
    [ testDeadLoopLocalPhi
      testLiveLoopCarriedPhi
      testLargeJoinReadBeforeWrite
      testCfgAndSsaRejectLegacyBuiltins ]
    |> List.sumBy (fun test -> test ())

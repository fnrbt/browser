module TestCps.BlockCpsTests

open Js.IR.Ident
open Js.IR.Linearity
open Js.IR.Types

module B = Js.IR.BlockCps
module BL = Js.IR.BlockCpsToLowIR
module L = Js.IR.LowIR

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private testDupDropBecomeRepeatedReads () =
    let x = gen "x"
    let a = gen "a"
    let b = gen "b"
    let r = gen "r"
    let linear =
        LLetDup(
            a,
            b,
            LVar x,
            LLetPrim(
                r,
                LOp(IAdd W64),
                [LVar a; LVar b],
                LDrop(a, LHalt(LVar r))))

    let block = B.ofLinearExpr linear
    let uses = B.valueUseCounts block
    expect
        "BlockCps converts dup/drop to repeated ordinary reads"
        (match block with
         | B.LetPrim(var, LOp(IAdd W64), [LVar left; LVar right], B.Halt(LVar haltVar)) ->
             var = r && haltVar = r && left = x && right = x
         | _ -> false)
    + expect
        "BlockCps read-use metadata observes both duplicated reads"
        (Map.tryFind x uses = Some 2)

let private testNestedJoinWithEdgeArguments () =
    let k = gen "k_join"
    let p = gen "p"
    let r = gen "r"
    let linear =
        LLetCont(
            k,
            [p],
            OneShot,
            LLetPrim(r, LOp(IAdd W64), [LVar p; LConst 1L], LHalt(LVar r)),
            LAppCont(k, [LConst 41L]))

    let block = B.ofLinearExpr linear
    expect
        "BlockCps keeps joins tree-shaped and parameterized"
        (match block with
         | B.LetJoin(name, [param], OneShot, B.LetPrim(_, LOp(IAdd W64), [LVar arg; LConst 1L], _), B.Jump(target, [LConst 41L])) ->
             name = k && param = p && arg = p && target = k
         | _ -> false)
    + expect "BlockCps counts the nested join" (B.countJoins k block = 1)
    + expect "BlockCps counts the argument-carrying jump" (B.countJumps k block = 1)

let private testNestedJoinLowersToParameterizedLowIr () =
    let k = gen "k_join"
    let p = gen "p"
    let r = gen "r"
    let linear =
        LLetCont(
            k,
            [p],
            OneShot,
            LLetPrim(r, LOp(IAdd W64), [LVar p; LConst 1L], LHalt(LVar r)),
            LAppCont(k, [LConst 41L]))

    let low = linear |> B.ofLinearExpr |> BL.toLowCoreExpr
    expect
        "BlockCps core lowering keeps joins as parameterized LowIR labels"
        (match low with
         | L.MultiLabel [
             "__body_k_join$1", [], L.GotoArgs("join_k_join$1", [L.Lit 41L]);
             "join_k_join$1", [paramReg], L.LetPrim(resultReg, L.LowOp(IAdd W64), [L.Vreg argReg; L.Lit 1L], L.Return(L.Vreg returnReg))
           ] ->
             paramReg = argReg && resultReg = returnReg
         | _ -> false)

let private testRawPredicateBranchPayload () =
    let x = gen "x"
    let cond = gen "cond"
    let linear =
        LLetPrim(
            cond,
            LOp(ICmp(W64, Lt)),
            [LVar x; LConst 10L],
            LIfRawBool(LVar cond, LHalt(LConst 1L), LHalt(LConst 0L)))

    let block = B.ofLinearExpr linear
    let uses = B.valueUseCounts block
    expect
        "BlockCps carries raw predicate branch payloads"
        (match block with
         | B.IfRawPrim(LOp(ICmp(W64, Lt)), [LVar arg; LConst 10L], B.Halt(LConst 1L), B.Halt(LConst 0L)) ->
             arg = x
         | _ -> false)
    + expect
        "BlockCps predicate payload use metadata counts predicate args"
        (Map.tryFind x uses = Some 1 && not (Map.containsKey cond uses))

let private testRawPredicateBranchLowersToLowIrBranch () =
    let x = gen "x"
    let cond = gen "cond"
    let linear =
        LLetVal(
            x,
            LConst 5L,
            LLetPrim(
                cond,
                LOp(ICmp(W64, Lt)),
                [LVar x; LConst 10L],
                LIfRawBool(LVar cond, LHalt(LConst 1L), LHalt(LConst 0L))))

    let low = linear |> B.ofLinearExpr |> BL.toLowCoreExpr
    expect
        "BlockCps raw predicate payload lowers through one LowIR branch temp"
        (match low with
         | L.LetAtom(xReg, L.Lit 5L,
             L.LetPrim(condReg, L.LowOp(ICmp(W64, Lt)), [L.Vreg argReg; L.Lit 10L],
                 L.CaseRawBool(L.Vreg branchReg, L.Return(L.Lit 1L), L.Return(L.Lit 0L)))) ->
             xReg = argReg && condReg = branchReg
         | _ -> false)

let private testRawPredicateTempPreservedWhenReadByArm () =
    let x = gen "x"
    let cond = gen "cond"
    let linear =
        LLetPrim(
            cond,
            LOp(ICmp(W64, Lt)),
            [LVar x; LConst 10L],
            LIfRawBool(LVar cond, LHalt(LVar cond), LHalt(LConst 0L)))

    let block = B.ofLinearExpr linear
    expect
        "BlockCps preserves materialized predicate temps when branch arms read them"
        (match block with
         | B.LetPrim(var, LOp(ICmp(W64, Lt)), [LVar arg; LConst 10L], B.IfRawBool(LVar condUse, B.Halt(LVar armUse), B.Halt(LConst 0L))) ->
             var = cond && arg = x && condUse = cond && armUse = cond
         | _ -> false)

let private testLoweringRejectsBranchValueLeak () =
    let cond = gen "cond"
    let leaked = gen "leaked"
    let block =
        B.LetVal(
            cond,
            LConst 1L,
            B.IfRawBool(
                LVar cond,
                B.LetVal(leaked, LConst 7L, B.Halt(LVar leaked)),
                B.Halt(LVar leaked)))

    let rejected =
        try
            BL.toLowCoreExpr block |> ignore
            false
        with ex ->
            ex.Message.Contains("unbound value")

    expect
        "BlockCps lowering does not leak value bindings between branch arms"
        rejected

let private testLoweringRejectsJoinBodyValueLeak () =
    let join = gen "join"
    let leaked = gen "leaked"
    let block =
        B.LetJoin(
            join,
            [],
            OneShot,
            B.Halt(LVar leaked),
            B.LetVal(leaked, LConst 7L, B.Jump(join, [])))

    let rejected =
        try
            BL.toLowCoreExpr block |> ignore
            false
        with ex ->
            ex.Message.Contains("unbound value")

    expect
        "BlockCps lowering does not leak body value bindings into join bodies"
        rejected

let private testLoweringRejectsNestedJoinLeak () =
    let outerJoin = gen "outer_join"
    let innerJoin = gen "inner_join"
    let block =
        B.LetJoin(
            outerJoin,
            [],
            OneShot,
            B.Jump(innerJoin, []),
            B.LetJoin(
                innerJoin,
                [],
                OneShot,
                B.Halt(LConst 1L),
                B.Jump(outerJoin, [])))

    let rejected =
        try
            BL.toLowCoreExpr block |> ignore
            false
        with ex ->
            ex.Message.Contains("unknown join")

    expect
        "BlockCps lowering does not leak nested joins into sibling join bodies"
        rejected

let runAll () =
    printfn "  BlockCps Tests"
    testDupDropBecomeRepeatedReads ()
    + testNestedJoinWithEdgeArguments ()
    + testNestedJoinLowersToParameterizedLowIr ()
    + testRawPredicateBranchPayload ()
    + testRawPredicateBranchLowersToLowIrBranch ()
    + testRawPredicateTempPreservedWhenReadByArm ()
    + testLoweringRejectsBranchValueLeak ()
    + testLoweringRejectsJoinBodyValueLeak ()
    + testLoweringRejectsNestedJoinLeak ()

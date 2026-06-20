module TestCps.BlockCpsTests

open Js.IR.Ident
open Js.IR.Linearity
open Js.IR.Types

module B = Js.IR.BlockCps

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

let runAll () =
    printfn "  BlockCps Tests"
    testDupDropBecomeRepeatedReads ()
    + testNestedJoinWithEdgeArguments ()

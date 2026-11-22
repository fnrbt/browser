module TestCps.CpsOptimizeTests

open Js.IR.CpsConvert
open Js.IR.CpsOptimize
open Js.IR.Ident
open Js.IR.Types

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private cleanupOnlyOptions =
    { AdminContinuations = false
      ForwardContinuations = false
      InlineSingleUseContinuations = false
      InlineSmallMultiUseContinuations = false
      PruneContinuationParams = false
      Cleanup = true
      FoldConstantBranches = true
      PurePrimitiveDce = false
      RemoveUnusedContinuations = false
      MaxIterations = 1
      MaxInlineNodes = 80L
      MaxMultiInlineNodes = 1L
      MaxMultiInlineTotalNodes = 24L
      MaxMultiInlineUses = 8 }

let private optimizeMain main =
    let program = { Functions = []; Main = main }
    let optimized, stats = optimizeProgramWithOptions cleanupOnlyOptions program
    optimized.Main, stats

let private intHalt n =
    CpsHalt(CpsConst n)

let private testConstantIfFoldsOnlyJsBoolLiterals () =
    let jsFalse, jsFalseStats =
        optimizeMain (CpsIfTaggedBool(CpsConst Tag.False, intHalt 10L, intHalt 20L))
    let jsTrue, jsTrueStats =
        optimizeMain (CpsIfTaggedBool(CpsConst Tag.True, intHalt 10L, intHalt 20L))
    let rawFalse, rawFalseStats =
        optimizeMain (CpsIfTaggedBool(CpsConst 0L, intHalt 10L, intHalt 20L))
    let rawTrue, rawTrueStats =
        optimizeMain (CpsIfTaggedBool(CpsConst 1L, intHalt 10L, intHalt 20L))

    expect
        "CPS JS-bool If folding is limited to tagged JS booleans"
        (jsFalse = intHalt 20L
         && jsTrue = intHalt 10L
         && rawFalse = CpsIfTaggedBool(CpsConst 0L, intHalt 10L, intHalt 20L)
         && rawTrue = CpsIfTaggedBool(CpsConst 1L, intHalt 10L, intHalt 20L)
         && jsFalseStats.BranchesFolded = 1L
         && jsTrueStats.BranchesFolded = 1L
         && rawFalseStats.BranchesFolded = 0L
         && rawTrueStats.BranchesFolded = 0L)

let private testConstantRawBoolIfFoldsOnlyCanonicalLiterals () =
    let rawFalse, rawFalseStats =
        optimizeMain (CpsIfRawBool(CpsConst 0L, intHalt 10L, intHalt 20L))
    let rawTrue, rawTrueStats =
        optimizeMain (CpsIfRawBool(CpsConst 1L, intHalt 10L, intHalt 20L))
    let nonCanonical, nonCanonicalStats =
        optimizeMain (CpsIfRawBool(CpsConst 4L, intHalt 10L, intHalt 20L))

    expect
        "CPS raw-bool If folding is limited to canonical 0/1 booleans"
        (rawFalse = intHalt 20L
         && rawTrue = intHalt 10L
         && nonCanonical = CpsIfRawBool(CpsConst 4L, intHalt 10L, intHalt 20L)
         && rawFalseStats.BranchesFolded = 1L
         && rawTrueStats.BranchesFolded = 1L
         && nonCanonicalStats.BranchesFolded = 0L)

let private testCleanupCollapsesAliasChains () =
    let y = src "y"
    let x = src "x"
    let z = src "z"
    let optimized, stats =
        optimizeMain (
            CpsLetVal(
                x,
                CpsVar y,
                CpsLetVal(
                    z,
                    CpsVar x,
                    CpsHalt(CpsVar z))))

    expect
        "CPS cleanup collapses alias chains in one pass"
        (optimized = CpsHalt(CpsVar y)
         && stats.LetBindingsRemoved = 2L)

let private testCleanupRespectsBinderShadowing () =
    let y = src "y"
    let x = src "x"
    let optimized, stats =
        optimizeMain (
            CpsLetVal(
                x,
                CpsVar y,
                CpsLetVal(
                    x,
                    CpsConst 7L,
                    CpsHalt(CpsVar x))))

    expect
        "CPS cleanup respects binder shadowing"
        (optimized = CpsLetVal(x, CpsConst 7L, CpsHalt(CpsVar x))
         && stats.LetBindingsRemoved = 1L)

let private testDeepSelfUseAfterShadowedBranch () =
    let k, p, x = src "again", src "parameter", src "tmp"
    // Shadowing in the first arm must not hide the recursive call in its sibling.
    let mutable recur = CpsAppCont(k, [CpsVar p])
    for _ in 1..2048 do recur <- CpsLetVal(x, CpsConst 1L, recur)
    let enter = CpsLetVal(p, CpsConst 42L, CpsAppCont(k, [CpsVar p]))
    let first = CpsLetVal(k, CpsConst 0L, CpsHalt(CpsVar k))
    let expr = CpsLetCont(k, [p], OneShot, CpsIfRawBool(CpsVar p, first, recur), enter)
    let result, _ = optimizeExpr expr
    expect "Deep recursion remains bound after shadowing in another arm"
        (match result with CpsLetCont(bound, _, _, _, _) -> bound = k | _ -> false)

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  CPS Optimize Tests"
    printfn "=========================================="
    [ testConstantIfFoldsOnlyJsBoolLiterals
      testConstantRawBoolIfFoldsOnlyCanonicalLiterals
      testCleanupCollapsesAliasChains
      testCleanupRespectsBinderShadowing
      testDeepSelfUseAfterShadowedBranch ]
    |> List.sumBy (fun test -> test ())

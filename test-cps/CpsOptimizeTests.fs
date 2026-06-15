module TestCps.CpsOptimizeTests

open Js.IR.CpsConvert
open Js.IR.CpsOptimize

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

let private testConstantIfFoldsOnlyRawBoolLiterals () =
    let rawFalse, rawFalseStats =
        optimizeMain (CpsIf(CpsConst 0L, intHalt 10L, intHalt 20L))
    let rawTrue, rawTrueStats =
        optimizeMain (CpsIf(CpsConst 1L, intHalt 10L, intHalt 20L))
    let taggedJsFalse, taggedStats =
        optimizeMain (CpsIf(CpsConst 4L, intHalt 10L, intHalt 20L))

    expect
        "CPS constant If folding is limited to raw 0/1 booleans"
        (rawFalse = intHalt 20L
         && rawTrue = intHalt 10L
         && taggedJsFalse = CpsIf(CpsConst 4L, intHalt 10L, intHalt 20L)
         && rawFalseStats.BranchesFolded = 1L
         && rawTrueStats.BranchesFolded = 1L
         && taggedStats.BranchesFolded = 0L)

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

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  CPS Optimize Tests"
    printfn "=========================================="
    [ testConstantIfFoldsOnlyRawBoolLiterals
      testConstantRawBoolIfFoldsOnlyCanonicalLiterals ]
    |> List.sumBy (fun test -> test ())

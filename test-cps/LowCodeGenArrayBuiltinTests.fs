module TestCps.LowCodeGenArrayBuiltinTests

open Js.IR.LowIR
open Js.IR.Types
open Js.Runtime.Context

type private RunResult = {
    Result: int64
    GcDelta: int64
    CodeBytes: int
}

let private smi (n: int64) = (n <<< 3) ||| 1L

let private program main : Program =
    { Functions = []
      Main = main }

let private setAllocEndToCurrent body =
    LetAllocPtr(9000,
        LetPrim(9001, LowBuiltin "CtxPtr", [],
            LetPtrAdd(9002, Vreg 9001, Lit ContextOffsets.AllocEnd,
                Store(W64, Vreg 9002, Vreg 9000, body))))

let private requireEq name expected actual =
    if actual <> expected then
        failwithf "%s: expected 0x%X, got 0x%X" name expected actual

let private requireGc name run =
    if run.GcDelta <= 0L then
        failwithf "%s: expected at least one minor GC, delta=%d" name run.GcDelta

let private runLow name main =
    let jit = Js.Program.ensureJitInitialized()
    let func, codeBytes = Js.Compile.Compile.compileLowProgramForTesting jit (program main)
    let beforeGc = Js.Runtime.Builtins.gcMinorCount()
    let result = Js.Compile.Compile.runWithHeapNamed ("cps-array-builtin-" + name) func
    let afterGc = Js.Runtime.Builtins.gcMinorCount()
    { Result = result
      GcDelta = afterGc - beforeGc
      CodeBytes = codeBytes }

let private sumAtoms atoms =
    let rec go nextV atoms =
        match atoms with
        | [] -> Return(Lit 0L)
        | [last] -> Return last
        | a :: b :: rest ->
            LetPrim(nextV, LowOp(IAdd W64), [a; b],
                go (nextV + 1) (Vreg nextV :: rest))
    go 10000 atoms

let private printOk name run =
    printfn
        "  [array-builtin] %-30s ok result=0x%X gc=%d code=%d"
        name
        run.Result
        run.GcDelta
        run.CodeBytes

let private testSmallArrayLengthGetHoleAndBounds () =
    let name = "small-len-get-hole-bounds"
    let main =
        LetJsNewArray(0, [Lit (smi 11L); Lit 7L; Lit (smi 22L)],
            LetPrim(1, LowBuiltin "arr_len_smi", [Vreg 0],
                LetPrim(2, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                    LetPrim(3, LowBuiltin "arr_get_index", [Vreg 0; Lit 1L],
                        LetPrim(4, LowBuiltin "arr_get_index", [Vreg 0; Lit 3L],
                            LetPrim(5, LowBuiltin "arr_get_index", [Vreg 0; Lit -1L],
                                sumAtoms [Vreg 1; Vreg 2; Vreg 3; Vreg 4; Vreg 5]))))))
    let run = runLow name main
    let expected = smi 3L + smi 11L + 3L + 3L + 3L
    requireEq name expected run.Result
    printOk name run

let private testArrayFastPathsPreserveLiveRegs () =
    let name = "preserve-live-regs"
    let main =
        LetAtom(10, Lit 10L,
            LetAtom(11, Lit 20L,
                LetAtom(12, Lit 30L,
                    LetAtom(13, Lit 40L,
                        LetAtom(14, Lit 50L,
                            LetAtom(15, Lit 60L,
                                LetAtom(16, Lit 70L,
                                    LetJsNewArray(0, [Lit (smi 5L)],
                                        LetPrim(1, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                                            sumAtoms [Vreg 10; Vreg 11; Vreg 12; Vreg 13; Vreg 14; Vreg 15; Vreg 16; Vreg 1])))))))))
    let run = runLow name main
    let expected = 10L + 20L + 30L + 40L + 50L + 60L + 70L + smi 5L
    requireEq name expected run.Result
    printOk name run

let private testLargeArrayLengthAndGet () =
    let name = "large-len-get"
    let largeLen = 65535L
    let slot1Offset = Js.QuoteLang.TypedPtr.Offsets.LargeArrayData + 4L
    let main =
        LetPrim(0, LowBuiltin "arr_alloc", [Lit (smi largeLen)],
            HeapStore(W32, Vreg 0, slot1Offset, Lit (smi 42L),
                LetPrim(1, LowBuiltin "arr_len_smi", [Vreg 0],
                    LetPrim(2, LowBuiltin "arr_get_index", [Vreg 0; Lit 1L],
                        LetPrim(3, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                            sumAtoms [Vreg 1; Vreg 2; Vreg 3])))))
    let run = runLow name main
    let expected = smi largeLen + smi 42L + 3L
    requireEq name expected run.Result
    printOk name run

let private testLargeArrayAfterGc () =
    let name = "large-after-gc"
    let largeLen = 65535L
    let lastIndex = largeLen - 1L
    let lastSlotOffset = Js.QuoteLang.TypedPtr.Offsets.LargeArrayData + lastIndex * 4L
    let main =
        LetPrim(0, LowBuiltin "arr_alloc", [Lit (smi largeLen)],
            HeapStore(W32, Vreg 0, lastSlotOffset, Lit (smi 123L),
                setAllocEndToCurrent
                    (LetJsNewArray(1, [Lit (smi 1L)],
                        LetPrim(2, LowBuiltin "arr_len_smi", [Vreg 0],
                            LetPrim(3, LowBuiltin "arr_get_index", [Vreg 0; Lit lastIndex],
                                sumAtoms [Vreg 2; Vreg 3]))))))
    let run = runLow name main
    let expected = smi largeLen + smi 123L
    requireEq name expected run.Result
    requireGc name run
    printOk name run

let private testArrayFastPathsAfterGc () =
    let name = "after-gc"
    let main =
        LetJsNewArray(0, [Lit (smi 77L)],
            setAllocEndToCurrent
                (LetJsNewArray(1, [Lit (smi 1L)],
                    LetPrim(2, LowBuiltin "arr_len_smi", [Vreg 0],
                        LetPrim(3, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                            sumAtoms [Vreg 2; Vreg 3])))))
    let run = runLow name main
    let expected = smi 1L + smi 77L
    requireEq name expected run.Result
    requireGc name run
    printOk name run

let private testArrayPushFastPathNoGrow () =
    let name = "push-fast-nogrow"
    let main =
        LetJsNewArray(0, [],
            LetPrim(1, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 11L)],
                LetPrim(2, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 22L)],
                    LetPrim(3, LowBuiltin "arr_len_smi", [Vreg 0],
                        LetPrim(4, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                            LetPrim(5, LowBuiltin "arr_get_index", [Vreg 0; Lit 1L],
                                sumAtoms [Vreg 1; Vreg 2; Vreg 3; Vreg 4; Vreg 5]))))))
    let run = runLow name main
    let expected = smi 1L + smi 2L + smi 2L + smi 11L + smi 22L
    requireEq name expected run.Result
    printOk name run

let private testArrayPushFallbackGrowth () =
    let name = "push-fallback-growth"
    let main =
        LetJsNewArray(0, [],
            LetPrim(1, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 10L)],
                LetPrim(2, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 20L)],
                    LetPrim(3, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 30L)],
                        LetPrim(4, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 40L)],
                            // The empty inline array has capacity 4, so this fifth push
                            // exercises the runtime fallback and forwarding path.
                            LetPrim(5, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 50L)],
                                LetPrim(6, LowBuiltin "arr_len_smi", [Vreg 0],
                                    LetPrim(7, LowBuiltin "arr_get_index", [Vreg 0; Lit 4L],
                                        sumAtoms [Vreg 5; Vreg 6; Vreg 7]))))))))
    let run = runLow name main
    let expected = smi 5L + smi 5L + smi 50L
    requireEq name expected run.Result
    printOk name run

let private testArrayPushOldToYoungAfterGc () =
    let name = "push-old-young-gc"
    Js.Program.ensureJitInitialized() |> ignore
    let left = Js.IR.LowerToLowIR.allocPermanentString "old"
    let right = Js.IR.LowerToLowIR.allocPermanentString "young"
    if left = 3L || right = 3L then
        failwith "permanent string allocator was not initialized"
    let main =
        LetJsNewArray(0, [],
            setAllocEndToCurrent
                (LetJsNewArray(2, [Lit (smi 7L)],
                    LetPrim(10, LowBuiltin "str_concat", [Lit left; Lit right],
                        LetPrim(1, LowBuiltin "method_arr_push", [Vreg 0; Vreg 10],
                            LetAtom(10, Lit 3L,
                                setAllocEndToCurrent
                                    (LetJsNewArray(3, [Lit (smi 8L)],
                                        LetPrim(4, LowBuiltin "arr_get_index", [Vreg 0; Lit 0L],
                                            LetPrim(5, LowBuiltin "fsharp_string_length_value", [Vreg 4],
                                                Return(Vreg 5)))))))))))
    let run = runLow name main
    requireEq name 8L run.Result
    if run.GcDelta < 2L then
        failwithf "%s: expected at least two minor GCs, delta=%d" name run.GcDelta
    printOk name run

let private testArrayPushOldGrowthToYoungAfterGc () =
    let name = "push-old-growth-young-gc"
    Js.Program.ensureJitInitialized() |> ignore
    let left = Js.IR.LowerToLowIR.allocPermanentString "old"
    let right = Js.IR.LowerToLowIR.allocPermanentString "young"
    if left = 3L || right = 3L then
        failwith "permanent string allocator was not initialized"
    let afterSecondGc =
        LetJsNewArray(7, [Lit (smi 8L)],
            LetPrim(8, LowBuiltin "arr_get_index", [Vreg 0; Lit 4L],
                LetPrim(9, LowBuiltin "fsharp_string_length_value", [Vreg 8],
                    Return(Vreg 9))))
    let afterGrowthPush =
        LetAtom(10, Lit 3L,
            setAllocEndToCurrent afterSecondGc)
    let afterFirstGc =
        LetJsNewArray(5, [Lit (smi 7L)],
            LetPrim(10, LowBuiltin "str_concat", [Lit left; Lit right],
                LetPrim(6, LowBuiltin "method_arr_push", [Vreg 0; Vreg 10],
                    afterGrowthPush)))
    let main =
        LetJsNewArray(0, [],
            LetPrim(1, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 1L)],
                LetPrim(2, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 2L)],
                    LetPrim(3, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 3L)],
                        LetPrim(4, LowBuiltin "method_arr_push", [Vreg 0; Lit (smi 4L)],
                            setAllocEndToCurrent afterFirstGc)))))
    let run = runLow name main
    requireEq name 8L run.Result
    if run.GcDelta < 2L then
        failwithf "%s: expected at least two minor GCs, delta=%d" name run.GcDelta
    printOk name run

let runAll () =
    printfn ""
    printfn "=============================================="
    printfn "  LowCodeGen Array Builtin Fast-Path Tests"
    printfn "=============================================="
    try
        testSmallArrayLengthGetHoleAndBounds ()
        testArrayFastPathsPreserveLiveRegs ()
        testLargeArrayLengthAndGet ()
        testLargeArrayAfterGc ()
        testArrayFastPathsAfterGc ()
        testArrayPushFastPathNoGrow ()
        testArrayPushFallbackGrowth ()
        testArrayPushOldToYoungAfterGc ()
        testArrayPushOldGrowthToYoungAfterGc ()
        printfn "  ARRAY BUILTIN FAST PATHS: ALL TESTS PASSED!"
        0
    with ex ->
        printfn "  ARRAY BUILTIN FAST PATH TEST FAILED: %s" ex.Message
        printfn "  %s" (ex.StackTrace.Split('\n').[0])
        1

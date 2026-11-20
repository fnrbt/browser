module TestCps.LowCodeGenGcBitmapTests

open System.Runtime.InteropServices
open Js.Asm.Backend
open Js.Asm.BackendInterface
open Js.IR.LowIR
open Js.IR.Types
open Js.Runtime.Context
open TestRegs

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private GcTrampolineFunc = delegate of int64 * int64 -> int64

type private StackMapDiag = {
    MapsBuilt: int
    Frames: int
    RootSlots: int
    BitmapWords: int
    MaxRootSlots: int
    MaxBitmapWords: int
}

type private RunResult = {
    Result: int64
    GcDelta: int64
    CodeBytes: int
    Diag: StackMapDiag
}

let private smi (n: int64) = (n <<< 3) ||| 1L

let private readDiag () =
    let (mapsBuilt, frames, rootSlots, bitmapWords, maxRootSlots, maxBitmapWords) =
        Js.IR.LowCodeGen.getGcStackMapDiagnostics()
    { MapsBuilt = mapsBuilt
      Frames = frames
      RootSlots = rootSlots
      BitmapWords = bitmapWords
      MaxRootSlots = maxRootSlots
      MaxBitmapWords = maxBitmapWords }

let private program main : Program =
    { Functions = []
      Main = main }

let private programWithFunctions functions main : Program =
    { Functions = functions
      Main = main }

let private fsharpAgg(v, elems, body) =
    LetHeapRecord(v, heapRecord "fsharp_tuple_new", elems, body)

let private withEnv name value f =
    let old = System.Environment.GetEnvironmentVariable name
    try
        System.Environment.SetEnvironmentVariable(name, value)
        f()
    finally
        System.Environment.SetEnvironmentVariable(name, old)

let private setAllocEndToCurrent body =
    LetAllocPtr(r 9000,
        LetPrim(r 9001, LowBuiltin "CtxPtr", [],
            LetPtrAdd(r 9002, Vreg (r 9001), Lit ContextOffsets.AllocEnd,
                Store(W64, Vreg (r 9002), Vreg (r 9000), body))))

let private require condition message =
    if not condition then failwith message

let private requireEq name expected actual =
    if actual <> expected then
        failwithf "%s: expected 0x%X, got 0x%X" name expected actual

let private requireGc name run =
    require (run.GcDelta > 0L) (sprintf "%s: expected at least one minor GC, delta=%d" name run.GcDelta)

let private requireAllocRootSets name expected expr =
    let actual =
        Js.IR.LowCodeGen.computeAllocSafepointRootsForTesting expr
        |> Array.map (Set.ofArray >> ids)
        |> Array.toList
    if actual <> expected then
        failwithf "%s: expected alloc roots %A, got %A" name expected actual
    printfn "  [gc-bitmap] %-34s ok roots=%A" name actual

let private requireCallRootSets name expected expr =
    Js.Program.ensureJitInitialized() |> ignore
    let actual =
        Js.IR.LowCodeGen.computeCallSafepointRootsForTesting
            (Js.Compile.Compile.getBuiltinRegistry())
            expr
        |> Array.map (Set.ofArray >> ids)
        |> Array.toList
    if actual <> expected then
        failwithf "%s: expected call roots %A, got %A" name expected actual
    printfn "  [gc-bitmap] %-34s ok callRoots=%A" name actual

let private runLowProgram name program =
    let jit = Js.Program.ensureJitInitialized()
    Js.IR.LowCodeGen.resetGcStackMapDiagnostics()
    let func, codeBytes = Js.Compile.Compile.compileLowProgramForTesting jit program
    let diag = readDiag()
    let beforeGc = Js.Runtime.Builtins.gcMinorCount()
    let result = Js.Compile.Compile.runWithHeapNamed ("cps-gc-bitmap-" + name) func
    let afterGc = Js.Runtime.Builtins.gcMinorCount()
    let rootBase = Js.Runtime.Context.readCtx64 (int ContextOffsets.GcRootSpillBase)
    let rootCount = Js.Runtime.Context.readCtx64 (int ContextOffsets.GcRootSpillCount)
    require (rootBase = 0L && rootCount = 0L)
        (sprintf "%s: leaked GC root frame base=0x%X count=%d" name rootBase rootCount)
    { Result = result
      GcDelta = afterGc - beforeGc
      CodeBytes = codeBytes
      Diag = diag }

let private runLow name main =
    runLowProgram name (program main)

let private compileLowProgramBytes prog =
    Js.Program.ensureJitInitialized() |> ignore
    let backend = X64Backend() :> IBackend
    Js.IR.LowCodeGen.compileProgramToBytes
        backend
        (Js.Compile.Compile.getBuiltinRegistry())
        prog
        true

let private compileLowProgramWithLabels prog =
    Js.Program.ensureJitInitialized() |> ignore
    let backend = X64Backend() :> IBackend
    Js.IR.LowCodeGen.compileProgramToBytesWithLabels
        backend
        (Js.Compile.Compile.getBuiltinRegistry())
        prog
        true

let private containsBytes (needle: byte[]) (haystack: byte[]) =
    haystack
    |> Array.windowed needle.Length
    |> Array.exists ((=) needle)

let private printOk name run =
    printfn
        "  [gc-bitmap] %-34s ok result=0x%X gc=%d maps=%d frames=%d roots=%d maxRoots=%d maxWords=%d code=%d"
        name
        run.Result
        run.GcDelta
        run.Diag.MapsBuilt
        run.Diag.Frames
        run.Diag.RootSlots
        run.Diag.MaxRootSlots
        run.Diag.MaxBitmapWords
        run.CodeBytes

let private testEmptyRootFrame () =
    let name = "low-limit-empty-roots"
    let main =
        setAllocEndToCurrent
            (LetJsNewArray(r 0, [Lit (smi 1L)],
                Return(Lit (smi 99L))))
    let run = runLow name main
    requireEq name (smi 99L) run.Result
    requireGc name run
    require (run.Diag.MapsBuilt >= 1) (sprintf "%s: expected safepoint maps to be built" name)
    require (run.Diag.Frames = 0) (sprintf "%s: expected no emitted root frames, got %d" name run.Diag.Frames)
    require (run.Diag.MaxRootSlots = 0) (sprintf "%s: expected zero roots, got max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testLiveRegisterRoot () =
    let name = "live-register-root"
    let main =
        LetJsNewArray(r 0, [Lit (smi 41L)],
            setAllocEndToCurrent
                (LetJsNewArray(r 1, [Lit (smi 7L)],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))))
    let run = runLow name main
    requireEq name (smi 41L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected at least one bitmap frame" name)
    require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected exactly one live root, max=%d" name run.Diag.MaxRootSlots)
    require (run.Diag.MaxBitmapWords = 1) (sprintf "%s: expected one bitmap word, max=%d" name run.Diag.MaxBitmapWords)
    printOk name run
// A value loaded from a proxy-like object is only used after collection by
// narrowing it to a 32-bit slot, as in proxy_prepare_set_call.
let private test32CastRootAcrossCollection name rightShift =
    let readAndCompare =
        LetPrim(r 10, LowOp (ICmp(W64, Eq)), [Vreg (r 8); Vreg (r 0)],
            CaseRawBool(Vreg (r 10),
                LetHeapLoad(r 9, W32, Vreg (r 8), 8L, Return(Vreg (r 9))),
                Return(Lit (smi -1L))))
    let main =
        LetJsNewArray(r 0, [Lit (smi 41L)],
            LetJsNewArray(r 1, [Vreg (r 0)],
                LetPrim(r 2, LowBuiltin "heap_abs_from_ref", [Vreg (r 1)],
                    LetPtrAdd(r 3, Vreg (r 2), Lit 8L,
                        LetLoad(r 4, W32, Vreg (r 3),
                            setAllocEndToCurrent
                                (LetJsNewArray(r 5, [Lit 3L],
                                    LetPrim(r 6, LowOp (IShl W64), [Vreg (r 4); Lit 32L],
                                        LetPrim(r 7, LowOp (rightShift W64), [Vreg (r 6); Lit 32L],
                                            HeapStore(W32, Vreg (r 5), 8L, Vreg (r 7),
                                                LetHeapLoad(r 8, W32, Vreg (r 5), 8L,
                                                    readAndCompare)))))))))))
    let raw = Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 0) main |> ids
    require (not (Set.contains 4 raw)) (sprintf "%s: loaded reference must not be raw" name)
    require (Set.contains 6 raw) (sprintf "%s: shifted intermediate must remain raw" name)
    let run = runLow name main
    requireEq name (smi 41L) run.Result
    requireGc name run
    printOk name run

let private testSigned32CastIntegerControls () =
    let classify rightShift amount useResult =
        let body =
            LetLoad(r 0, W32, Lit 0L,
                LetPrim(r 1, LowOp (IShl W64), [Vreg (r 0); Lit 32L],
                    LetPrim(r 2, LowOp (rightShift W64), [Vreg (r 1); Lit amount],
                        useResult)))
        Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 0) body |> ids
    let integerOnly =
        classify IShr 32L (LetPrim(r 3, LowOp (ICmp(W64, Lt)), [Vreg (r 2); Lit 100L], Return(Lit 0L)))
    require (Set.contains 0 integerOnly && Set.contains 1 integerOnly && Set.contains 2 integerOnly)
        "a signed cast used only as an integer must remain raw"
    let ordinaryShift = classify IShrU 31L (Store(W32, Lit 0L, Vreg (r 2), Return(Lit 0L)))
    require (Set.contains 0 ordinaryShift && Set.contains 1 ordinaryShift)
        "an unrelated shift must not make its input or intermediate a root"
    let rebound =
        LetLoad(r 0, W32, Lit 0L,
            LetPrim(r 1, LowOp (IShl W64), [Vreg (r 0); Lit 32L],
                LetAtom(r 1, Lit 0L,
                    LetPrim(r 2, LowOp (IShr W64), [Vreg (r 1); Lit 32L],
                        Store(W32, Lit 0L, Vreg (r 2), Return(Lit 0L))))))
    let reboundRaw = Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 0) rebound |> ids
    require (Set.contains 0 reboundRaw) "a rebound shift temporary must not connect unrelated values"
    printfn "  [gc-bitmap] %-34s ok" "signed32-cast-integer-controls"


let private testDeadValueNotRooted () =
    let name = "dead-value-not-rooted"
    let main =
        LetJsNewArray(r 0, [Lit (smi 11L)],
            LetJsNewArray(r 1, [Lit (smi 22L)],
                setAllocEndToCurrent
                    (LetJsNewArray(r 2, [Lit (smi 33L)],
                        LetHeapLoad(r 3, W32, Vreg (r 1), 8L,
                            Return(Vreg (r 3)))))))
    let run = runLow name main
    requireEq name (smi 22L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected at least one bitmap frame" name)
    require (run.Diag.MaxRootSlots = 1)
        (sprintf "%s: dead array should not be rooted; max roots=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private sumArrayElements (arrVRegs: VReg list) =
    let rec go i acc args =
        match args with
        | [] -> Return acc
        | arr :: rest ->
            let loadV = r (20000 + i * 2)
            let sumV = r (20000 + i * 2 + 1)
            LetHeapLoad(loadV, W32, Vreg arr, 8L,
                LetPrim(sumV, LowOp (IAdd W64), [acc; Vreg loadV],
                    go (i + 1) (Vreg sumV) rest))
    go 0 (Lit 0L) arrVRegs

let private allocateArrays count body =
    let rec go i =
        if i = count then body
        else
            LetJsNewArray(r i, [Lit (smi (int64 i))], go (i + 1))
    go 0

let private testMultiwordStackBitmap () =
    let name = "multiword-stack-bitmap"
    let count = 70
    let arrays = [0 .. count - 1]
    let expected = arrays |> List.sumBy (int64 >> smi)
    let main =
        allocateArrays count
            (setAllocEndToCurrent
                (LetJsNewArray(r 1000, [Lit (smi 777L)],
                    sumArrayElements (rs arrays))))
    let run = runLow name main
    requireEq name expected run.Result
    requireGc name run
    require (run.Diag.MaxRootSlots >= count)
        (sprintf "%s: expected at least %d live roots, max=%d" name count run.Diag.MaxRootSlots)
    require (run.Diag.MaxBitmapWords >= 2)
        (sprintf "%s: expected a multi-word bitmap, maxWords=%d" name run.Diag.MaxBitmapWords)
    printOk name run

let private testMayGcBuiltinCall () =
    let name = "may-gc-builtin-call"
    let main =
        LetJsNewArray(r 0, [Lit (smi 55L)],
            setAllocEndToCurrent
                (LetPrim(r 1, LowBuiltin "arr_alloc", [Lit (smi 3L)],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))))
    let run = runLow name main
    requireEq name (smi 55L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected caller bitmap frame around may-GC builtin" name)
    require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected one live root, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testSiblingLabelLiveRoot () =
    let name = "sibling-label-live-root"
    let main =
        LetJsNewArray(r 0, [Lit (smi 77L)],
            MultiLabel [
                ("entry", [],
                    setAllocEndToCurrent
                        (LetPrim(r 1, LowBuiltin "arr_alloc", [Lit (smi 3L)],
                            Goto "join")))
                ("join", [],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))
            ])
    let run = runLow name main
    requireEq name (smi 77L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected at least one bitmap frame" name)
    require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected sibling-label live root, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private branchProgram takeThen =
    let gcAndRead =
        setAllocEndToCurrent
            (LetJsNewArray(r 1, [Lit (smi 5L)],
                LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                    Return(Vreg (r 2)))))
    LetJsNewArray(r 0, [Lit (smi 66L)],
        CaseTaggedBool(Lit (if takeThen then Tag.True else Tag.False),
            gcAndRead,
            gcAndRead))

let private testBranchSafepoints () =
    let runOne name takeThen =
        let run = runLow name (branchProgram takeThen)
        requireEq name (smi 66L) run.Result
        requireGc name run
        require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected one live root, max=%d" name run.Diag.MaxRootSlots)
        printOk name run
    runOne "branch-then-safepoint" true
    runOne "branch-else-safepoint" false

let private branchDistinctRootProgram takeThen =
    let forceGc dummyV body =
        setAllocEndToCurrent
            (LetJsNewArray(dummyV, [Lit (smi 5L)], body))
    let thenRead =
        forceGc (r 1)
            (forceGc (r 2)
                (LetHeapLoad(r 3, W32, Vreg (r 0), 8L,
                    Return(Vreg (r 3)))))
    let elseRead =
        forceGc (r 4)
            (forceGc (r 5)
                (LetHeapLoad(r 6, W32, Vreg (r 10), 8L,
                    Return(Vreg (r 6)))))
    LetJsNewArray(r 0, [Lit (smi 66L)],
        LetJsNewArray(r 10, [Lit (smi 77L)],
            CaseTaggedBool(Lit (if takeThen then Tag.True else Tag.False),
                thenRead,
                elseRead)))

let private testBranchSafepointOrderDistinctRoots () =
    let runOne name takeThen expected =
        let run = runLow name (branchDistinctRootProgram takeThen)
        requireEq name expected run.Result
        require (run.GcDelta >= 2L) (sprintf "%s: expected at least two minor GCs, delta=%d" name run.GcDelta)
        require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected one live branch root, max=%d" name run.Diag.MaxRootSlots)
        printOk name run
    runOne "branch-then-distinct-root-order" true (smi 66L)
    runOne "branch-else-distinct-root-order" false (smi 77L)

let private testBranchSafepointRootAnalysisOrder () =
    let name = "branch-root-analysis-order"
    let thenBranch =
        LetJsNewArray(r 1, [Lit (smi 5L)],
            LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                Return(Vreg (r 2))))
    let elseBranch =
        LetJsNewArray(r 11, [Lit (smi 6L)],
            LetHeapLoad(r 12, W32, Vreg (r 10), 8L,
                Return(Vreg (r 12))))
    let main =
        LetJsNewArray(r 0, [Lit (smi 66L)],
            LetJsNewArray(r 10, [Lit (smi 77L)],
                CaseTaggedBool(Lit Tag.True, thenBranch, elseBranch)))
    requireAllocRootSets name [Set.empty; Set.singleton 0; Set.singleton 0; Set.singleton 10] main

let private testMultiLabelSafepointRootAnalysisOrder () =
    let name = "multilabel-root-analysis-order"
    let main =
        LetJsNewArray(r 0, [Lit (smi 66L)],
            LetJsNewArray(r 10, [Lit (smi 77L)],
                MultiLabel [
                    ("entry", [],
                        LetJsNewArray(r 1, [Lit (smi 5L)],
                            LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                                Goto "second")))
                    ("second", [],
                        LetJsNewArray(r 11, [Lit (smi 6L)],
                            LetHeapLoad(r 12, W32, Vreg (r 10), 8L,
                                Return(Vreg (r 12)))))
                ]))
    requireAllocRootSets name [Set.empty; Set.singleton 0; Set.ofList [0; 10]; Set.singleton 10] main

let private testAllocPtrPrimitiveSafepointRoots () =
    let name = "alloc-ptr-primitive-safepoint-roots"
    let main =
        LetJsNewArray(r 0, [Lit (smi 111L)],
            LetPrim(r 1, LowBuiltin "AllocPtr", [],
                LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2)))))
    requireAllocRootSets name [Set.empty; Set.singleton 0] main

let private testFSharpAggregatePayloadSafepointRoots () =
    let name = "fsharp-aggregate-payload-safepoint-roots"
    let main =
        LetJsNewArray(r 0, [Lit (smi 111L)],
            LetHeapRecord(r 1, heapRecord "fsharp_union_new:test:Case:gc=2", [Lit (smi 7L); Vreg (r 0)],
                Return(Vreg (r 1))))
    requireAllocRootSets name [Set.empty; Set.singleton 0] main

let private testInlineBuiltinDoesNotShiftCallSafepointRoots () =
    let name = "inline-builtin-call-root-order"
    let main =
        LetAtom(r 0, Lit 0L,
            LetAtom(r 1, Lit 8L,
                LetPrim(r 2, LowBuiltin "arr_len_smi", [Vreg (r 0)],
                    LetPrim(r 3, LowBuiltin "runtime_length", [Vreg (r 1)],
                        Return(Vreg (r 3))))))
    requireCallRootSets name [Set.singleton 1] main

let private testAllocPtrPrimitiveUsesBitmapFrame () =
    let name = "alloc-ptr-primitive-bitmap-frame"
    let main =
        LetJsNewArray(r 0, [Lit (smi 112L)],
            setAllocEndToCurrent
                (LetPrim(r 1, LowBuiltin "AllocPtr", [],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))))
    let run = runLow name main
    requireEq name (smi 112L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected bitmap frame for AllocPtr primitive" name)
    require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected one live root, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testDirectCallRootFrame () =
    let name = "direct-call-root-frame"
    let callee =
        { Name = "callee_gc$1"
          Params = ps 0
          ThisParam = false
          EnvParam = false
          DirectCallAbi = true
          Body =
            setAllocEndToCurrent
                (LetJsNewArray(r 10, [Lit (smi 5L)],
                    Return(Lit (smi 1L)))) }
    let main =
        LetJsNewArray(r 0, [Lit (smi 88L)],
            Call(r 1, "callee_gc$1", [],
                LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                    Return(Vreg (r 2)))))
    let run =
        withEnv "JS_CODEGEN_CALL_ROOT_FRAMES" "" (fun () ->
            withEnv "JS_CODEGEN_LIVE_CALLER_SAVES" "1" (fun () ->
                runLowProgram name (programWithFunctions [callee] main)))
    requireEq name (smi 88L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected a caller bitmap frame around direct call" name)
    require (run.Diag.MaxRootSlots = 1) (sprintf "%s: expected one caller root, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testPureDirectCallSkipsRootFrame () =
    let name = "pure-direct-call-skips-root-frame"
    let callee =
        { Name = "callee_pure$1"
          Params = ps 1
          ThisParam = false
          EnvParam = false
          DirectCallAbi = true
          Body = Return(Lit (smi 7L)) }
    let main =
        LetJsNewArray(r 0, [Lit (smi 91L)],
            Call(r 1, "callee_pure$1", [Lit (smi 3L)],
                LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                    Return(Vreg (r 2)))))
    let run =
        withEnv "JS_CODEGEN_CALL_ROOT_FRAMES" "" (fun () ->
            runLowProgram name (programWithFunctions [callee] main))
    requireEq name (smi 91L) run.Result
    require (run.Diag.Frames = 0)
        (sprintf "%s: pure direct call should not emit a caller root frame, frames=%d" name run.Diag.Frames)
    printOk name run

let private testDirectCallParamRootMask () =
    let name = "direct-call-param-root-mask"
    let callee =
        { Name = "callee_param_gc$1"
          Params = ps 2
          ThisParam = false
          EnvParam = false
          DirectCallAbi = true
          Body =
            setAllocEndToCurrent
                (LetJsNewArray(r 10, [Lit (smi 5L)],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        LetPrim(r 3, LowOp (IAdd W64), [Vreg (r 2); Vreg (r 1)],
                            Return(Vreg (r 3)))))) }
    let main =
        LetJsNewArray(r 0, [Lit (smi 90L)],
            Call(r 1, "callee_param_gc$1", [Vreg (r 0); Lit 8L],
                Return(Vreg (r 1))))
    let run = runLowProgram name (programWithFunctions [callee] main)
    requireEq name ((smi 90L) + 8L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected callee bitmap frame" name)
    require (run.Diag.MaxRootSlots = 1)
        (sprintf "%s: expected only the heap param to be rooted, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testDirectCallRawLoadReturnNotRooted () =
    let name = "direct-call-raw-load-return-not-rooted"
    let rawSlot = Marshal.AllocHGlobal(8)
    try
        Marshal.WriteInt64(rawSlot, 16L)
        let callee =
            { Name = "callee_raw_load$1"
              Params = ps 0
              ThisParam = false
              EnvParam = false
              DirectCallAbi = true
              Body =
                LetLoad(r 0, W64, Lit (int64 rawSlot),
                    Return(Vreg (r 0))) }
        let main =
            Call(r 1, "callee_raw_load$1", [],
                setAllocEndToCurrent
                    (LetJsNewArray(r 2, [Lit (smi 5L)],
                        LetPrim(r 3, LowOp (IAdd W64), [Vreg (r 1); Lit 1L],
                            Return(Vreg (r 3))))))
        let run = runLowProgram name (programWithFunctions [callee] main)
        requireEq name 17L run.Result
        requireGc name run
        require (run.Diag.MaxRootSlots = 0)
            (sprintf "%s: raw W64 call result should not be rooted, max=%d" name run.Diag.MaxRootSlots)
        printOk name run
    finally
        Marshal.FreeHGlobal(rawSlot)

let private testCalleeAggregateParamRootBeforeFieldGet () =
    let name = "callee-aggregate-param-root-before-field-get"
    let callee =
        { Name = "callee_field_after_gc$1"
          Params = ps 1
          ThisParam = false
          EnvParam = false
          DirectCallAbi = true
          Body =
            setAllocEndToCurrent
                (LetJsNewArray(r 10, [Lit (smi 5L)],
                    LetPrim(r 2, LowBuiltin "fsharp_private_immutable_field_get_unchecked", [Vreg (r 0); Lit 0L],
                        Return(Vreg (r 2))))) }
    let main =
        fsharpAgg(r 0, [Lit (smi 123L)],
            Call(r 1, "callee_field_after_gc$1", [Vreg (r 0)],
                Return(Vreg (r 1))))
    let run = runLowProgram name (programWithFunctions [callee] main)
    requireEq name (smi 123L) run.Result
    requireGc name run
    require (run.Diag.MaxRootSlots = 1)
        (sprintf "%s: aggregate param must be rooted before field get, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testHeapRefFromAllocPtrRootedAcrossGc () =
    let name = "heap-ref-from-alloc-ptr-rooted"
    let arrayHeader = int64 (0x4204 ||| (1 <<< 16))
    let main =
        LetAllocPtr(r 0,
            LetPrim(r 1, LowBuiltin "heap_ref_from_abs_ptr", [Vreg (r 0)],
                LetPtrAdd(r 2, Vreg (r 0), Lit 16L,
                    SetAllocPtr(Vreg (r 2),
                        HeapStore(W32, Vreg (r 1), 0L, Lit arrayHeader,
                            HeapStore(W32, Vreg (r 1), 4L, Lit 0L,
                                HeapStore(W32, Vreg (r 1), 8L, Lit (smi 44L),
                                    setAllocEndToCurrent
                                        (LetJsNewArray(r 3, [Lit (smi 5L)],
                                            LetHeapLoad(r 4, W32, Vreg (r 1), 8L,
                                                Return(Vreg (r 4))))))))))))
    let run = runLow name main
    requireEq name (smi 44L) run.Result
    requireGc name run
    require (run.Diag.MaxRootSlots = 1)
        (sprintf "%s: converted heap ref must be rooted across GC, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

/// A JS value read out of a runtime-context heap slot into a local, held across a
/// collection, then compared by identity with the slot (which the collector
/// rewrites). This is what `JsHeap.runtimeContextGet` lowers to. The load width is
/// the only thing that tells the backend whether the local is a GC root: W32 is a
/// (compressed) heap ref and is rooted; W64 is raw bits and is not, so a W64 copy
/// keeps the pre-collection address. `runtimeContextGet` used to emit the W64 form
/// - the iteration protocol's done sentinel went stale that way - and must emit W32.
/// Returns local - slot: 0 when the local followed the object.
let private contextSlotLocalAcrossGc (localWidth: Width) =
    let slotOffset =
        Js.IR.RuntimeContextLayout.RuntimeContextHeapSlotsBase
        + Js.QuoteLang.CoroutineLayout.ContextSlot.protocolArg0 * 8L
    LetJsNewArray(r 0, [Lit (smi 5L)],
        LetPrim(r 1, LowBuiltin "CtxPtr", [],
            LetPtrAdd(r 2, Vreg (r 1), Lit slotOffset,
                Store(W64, Vreg (r 2), Vreg (r 0),
                    LetLoad(r 3, localWidth, Vreg (r 2),
                        setAllocEndToCurrent
                            (LetJsNewArray(r 4, [Lit (smi 6L)],
                                LetPrim(r 5, LowBuiltin "CtxPtr", [],
                                    LetPtrAdd(r 6, Vreg (r 5), Lit slotOffset,
                                        LetLoad(r 7, W32, Vreg (r 6),
                                            Store(W64, Vreg (r 6), Lit 0L,
                                                LetPrim(r 8, LowOp (ISub W64), [Vreg (r 3); Vreg (r 7)],
                                                    Return(Vreg (r 8))))))))))))))

let private testContextSlotValueLocalRootedAcrossGc () =
    let name = "context-slot-local-w32-rooted"
    let run = runLow name (contextSlotLocalAcrossGc W32)
    requireGc name run
    requireEq name 0L run.Result
    require (run.Diag.MaxRootSlots = 1)
        (sprintf "%s: the W32 local must be the one live root, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testContextSlotValueRawLoadGoesStale () =
    let name = "context-slot-local-w64-is-raw"
    let run = runLow name (contextSlotLocalAcrossGc W64)
    requireGc name run
    require (run.Result <> 0L)
        (sprintf "%s: a W64 load is raw by the backend's rule and should not have been relocated" name)
    require (run.Diag.MaxRootSlots = 0)
        (sprintf "%s: raw W64 load should not be rooted, max=%d" name run.Diag.MaxRootSlots)
    printOk name run

let private testFreshHeapRefStoreSkipsDestinationGuard () =
    let name = "fresh-heap-ref-store-shape"
    let arrayHeader = int64 (0x4204 ||| (1 <<< 16))
    let main =
        LetAllocPtr(r 0,
            LetPrim(r 1, LowBuiltin "heap_ref_from_abs_ptr", [Vreg (r 0)],
                LetPtrAdd(r 2, Vreg (r 0), Lit 16L,
                    SetAllocPtr(Vreg (r 2),
                        HeapStore(W32, Vreg (r 1), 0L, Lit arrayHeader,
                            HeapStore(W32, Vreg (r 1), 4L, Lit 0L,
                                HeapStore(W32, Vreg (r 1), 8L, Lit (smi 44L),
                                    Return(Vreg (r 1)))))))))
    let code = compileLowProgramBytes (program main)
    let oldHeapStoreTagGuard =
        [| 0x48uy; 0x89uy; 0xC2uy; 0x48uy; 0x83uy; 0xE2uy; 0x07uy |]
    require
        (not (containsBytes oldHeapStoreTagGuard code))
        (sprintf "%s: fresh heap-ref store still emits destination tag guard" name)
    printfn "  [gc-bitmap] %-34s ok code=%d" name code.Length

let private testSharedGcTrampolineHelperShape () =
    let name = "shared-gc-trampoline-helper"
    let main =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetJsNewArray(r 1, [Vreg (r 0)],
                LetJsNewArray(r 2, [Vreg (r 1)],
                    Return(Vreg (r 2)))))
    let code, patches, labels = compileLowProgramWithLabels (program main)
    let gcAddr = Js.IR.LowCodeGen.getGcTrampoline()
    require (gcAddr <> 0L) (sprintf "%s: GC trampoline is not initialized" name)
    require
        (Map.containsKey "__cps_gc_trampoline_call" labels)
        (sprintf "%s: missing shared helper label" name)
    let gcCallSlots =
        patches
        |> List.filter (fun patch ->
            patch.Target = gcAddr &&
            match patch.Kind with
            | Js.Asm.StructuredAsm.CallRaxSlot -> true
            | _ -> false)
        |> List.length
    require (gcCallSlots = 1)
        (sprintf "%s: expected one shared GC trampoline call slot, got %d" name gcCallSlots)
    printfn "  [gc-bitmap] %-34s ok code=%d gcCallSlots=%d" name code.Length gcCallSlots

let private testCompactBitmapFramePushShape () =
    let name = "compact-bitmap-frame-push-shape"
    let main =
        LetJsNewArray(r 0, [Lit (smi 55L)],
            setAllocEndToCurrent
                (LetJsNewArray(r 1, [Lit (smi 7L)],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))))
    let code = compileLowProgramBytes (program main)
    let oldSubFrameHeader = [| 0x48uy; 0x83uy; 0xECuy; 0x38uy |]
    let pushRbpThenBitmapSentinel = [| 0x55uy; 0x6Auy; 0xFFuy |]
    require
        (not (containsBytes oldSubFrameHeader code))
        (sprintf "%s: bitmap frame still uses sub+store header construction" name)
    require
        (containsBytes pushRbpThenBitmapSentinel code)
        (sprintf "%s: expected push-built bitmap frame header shape" name)
    printfn "  [gc-bitmap] %-34s ok code=%d" name code.Length

let private testAllocationSlowPathLiveCallerSaves () =
    let name = "alloc-slowpath-live-caller-saves"
    let main =
        LetJsNewArray(r 0, [Lit (smi 55L)],
            setAllocEndToCurrent
                (LetJsNewArray(r 1, [Lit (smi 7L)],
                    LetHeapLoad(r 2, W32, Vreg (r 0), 8L,
                        Return(Vreg (r 2))))))
    let run =
        withEnv "JS_CODEGEN_LIVE_CALLER_SAVES" "1" (fun () ->
            runLow name main)
    requireEq name (smi 55L) run.Result
    requireGc name run
    require (run.Diag.Frames >= 1) (sprintf "%s: expected bitmap frame for forced allocation GC" name)
    let defaultCode =
        withEnv "JS_CODEGEN_LIVE_CALLER_SAVES" "1" (fun () ->
            compileLowProgramBytes (program main))
    let disabledCode =
        withEnv "JS_CODEGEN_LIVE_CALLER_SAVES" "0" (fun () ->
            compileLowProgramBytes (program main))
    require
        (defaultCode.Length < disabledCode.Length)
        (sprintf "%s: expected live caller-save pruning to shrink allocation slow path, on=%d off=%d" name defaultCode.Length disabledCode.Length)
    printfn
        "  [gc-bitmap] %-34s ok on=%d off=%d saved=%d gc=%d"
        name
        defaultCode.Length
        disabledCode.Length
        (disabledCode.Length - defaultCode.Length)
        run.GcDelta

/// A block larger than the nursery: AllocBytes collects (the root homes are stored and
/// reloaded around the collection), then gets the block from gc_old_alloc, a call like any
/// other. Only the live caller-saved registers that are not roots are saved around it, so
/// the roots in registers must be reloaded from their homes after it too: the array in R8
/// came back as the block size gc_old_alloc had loaded into R8.
let private testAllocBytesOldSpaceKeepsRegisterRoots () =
    let name = "alloc-bytes-old-space-register-roots"
    let blockBytes = 40L * 1024L * 1024L
    let main =
        LetJsNewArray(r 0, [Lit (smi 41L)],
            LetJsNewArray(r 1, [Lit (smi 42L)],
                LetPrim(r 2, LowBuiltin "AllocBytes", [Lit blockBytes],
                    LetPrim(r 3, LowOp (ICmp(W64, Ne)), [Vreg (r 2); Lit 0L],
                        CaseRawBool(Vreg (r 3),
                            LetHeapLoad(r 4, W32, Vreg (r 0), 8L,
                                LetHeapLoad(r 5, W32, Vreg (r 1), 8L,
                                    LetPrim(r 6, LowOp (IAdd W64), [Vreg (r 4); Vreg (r 5)],
                                        Return(Vreg (r 6))))),
                            Return(Lit (smi -1L)))))))
    let run =
        withEnv "JS_CODEGEN_LIVE_CALLER_SAVES" "1" (fun () ->
            runLow name main)
    requireEq name (smi 41L + smi 42L) run.Result
    requireGc name run
    printOk name run

let private testLegacyCopiedRootFrame () =
    let name = "legacy-copied-root-frame"
    let allocated =
        runLow name
            (LetJsNewArray(r 0, [Lit (smi 123L)],
                Return(Vreg (r 0))))
    let originalRef = allocated.Result
    require ((originalRef &&& 7L) = 0L)
        (sprintf "%s: expected heap ref result, got 0x%X" name originalRef)

    let gcAddr = Js.IR.LowCodeGen.getGcTrampoline()
    require (gcAddr <> 0L) (sprintf "%s: GC trampoline is not initialized" name)

    let frame = Marshal.AllocHGlobal(24)
    try
        Marshal.WriteInt64(frame, 0L)              // previous frame
        Marshal.WriteInt64(frame + 8n, 1L)         // old copied-root frame count
        Marshal.WriteInt64(frame + 16n, originalRef)
        Js.Runtime.Context.writeCtx64 (int ContextOffsets.GcRootSpillBase) (int64 frame)
        Js.Runtime.Context.writeCtx64 (int ContextOffsets.GcRootSpillCount) 1L

        let beforeGc = Js.Runtime.Builtins.gcMinorCount()
        Js.Runtime.Heap.syncWithJitAllocPtr (Js.Runtime.Context.readCtx (int ContextOffsets.AllocPtr))
        let gc = Marshal.GetDelegateForFunctionPointer<GcTrampolineFunc>(nativeint gcAddr)
        gc.Invoke(0L, 0L) |> ignore
        Js.Runtime.Heap.get().SyncWithNativeYoungState(
            Js.Runtime.Context.readCtx (int ContextOffsets.YoungFromBase),
            Js.Runtime.Context.readCtx (int ContextOffsets.AllocPtr))
        let afterGc = Js.Runtime.Builtins.gcMinorCount()

        let forwardedRef = Marshal.ReadInt64(frame + 16n)
        let heapBase = Js.Runtime.Context.readCtx64 (int ContextOffsets.HeapBase)
        let elem0 = int64 (Marshal.ReadInt32(nativeint (heapBase + forwardedRef) + 8n))
        require (afterGc > beforeGc) (sprintf "%s: expected direct trampoline GC to run" name)
        require (forwardedRef <> 0L) (sprintf "%s: copied-root slot was cleared" name)
        require (forwardedRef <> originalRef)
            (sprintf "%s: copied-root slot was not forwarded, still 0x%X" name forwardedRef)
        requireEq name (smi 123L) elem0
        printfn
            "  [gc-bitmap] %-34s ok oldRoot=0x%X newRoot=0x%X gc=%d code=%d"
            name
            originalRef
            forwardedRef
            (afterGc - beforeGc)
            allocated.CodeBytes
    finally
        Js.Runtime.Context.writeCtx64 (int ContextOffsets.GcRootSpillBase) 0L
        Js.Runtime.Context.writeCtx64 (int ContextOffsets.GcRootSpillCount) 0L
        Marshal.FreeHGlobal(frame)

let runAll () =
    printfn ""
    printfn "=============================================="
    printfn "      LOWIR GC BITMAP TEST SUITE"
    printfn "=============================================="
    try
        testEmptyRootFrame ()
        testLiveRegisterRoot ()
        test32CastRootAcrossCollection "signed32-cast-root-across-gc" IShr
        test32CastRootAcrossCollection "unsigned32-cast-root-across-gc" IShrU
        testSigned32CastIntegerControls ()
        testDeadValueNotRooted ()
        testMultiwordStackBitmap ()
        testMayGcBuiltinCall ()
        testSiblingLabelLiveRoot ()
        testBranchSafepoints ()
        testBranchSafepointOrderDistinctRoots ()
        testBranchSafepointRootAnalysisOrder ()
        testMultiLabelSafepointRootAnalysisOrder ()
        testAllocPtrPrimitiveSafepointRoots ()
        testFSharpAggregatePayloadSafepointRoots ()
        testInlineBuiltinDoesNotShiftCallSafepointRoots ()
        testAllocPtrPrimitiveUsesBitmapFrame ()
        testDirectCallRootFrame ()
        testPureDirectCallSkipsRootFrame ()
        testDirectCallParamRootMask ()
        testDirectCallRawLoadReturnNotRooted ()
        testCalleeAggregateParamRootBeforeFieldGet ()
        testHeapRefFromAllocPtrRootedAcrossGc ()
        testContextSlotValueLocalRootedAcrossGc ()
        testContextSlotValueRawLoadGoesStale ()
        testFreshHeapRefStoreSkipsDestinationGuard ()
        testSharedGcTrampolineHelperShape ()
        testCompactBitmapFramePushShape ()
        testAllocationSlowPathLiveCallerSaves ()
        testAllocBytesOldSpaceKeepsRegisterRoots ()
        testLegacyCopiedRootFrame ()
        printfn "  LOWIR GC BITMAP: ALL TESTS PASSED!"
        0
    with ex ->
        printfn "  LOWIR GC BITMAP TEST FAILED: %s" ex.Message
        printfn "  %s" (ex.StackTrace.Split('\n').[0])
        1

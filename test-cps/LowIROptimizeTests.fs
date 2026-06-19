module TestCps.LowIROptimizeTests

open Js.IR.LowIR
open Js.IR.LowIROptimize
open Js.IR.Types

module L = Js.IR.Linearity
module Lower = Js.IR.LowerToLowIR

let private withEnv name value f =
    let old = System.Environment.GetEnvironmentVariable name
    try
        System.Environment.SetEnvironmentVariable(name, value)
        f()
    finally
        System.Environment.SetEnvironmentVariable(name, old)

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private countPrim prim expr =
    let rec go e =
        match e with
        | LetPrim(_, prim', _, body) ->
            (if prim' = prim then 1 else 0) + go body
        | LetAtom(_, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countCall func expr =
    let rec go e =
        match e with
        | Call(_, func', _, body) ->
            (if func' = func then 1 else 0) + go body
        | JsCall(_, func', _, _, body) ->
            (if func' = func then 1 else 0) + go body
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countGoto target expr =
    let rec go e =
        match e with
        | Goto name ->
            if name = target then 1 else 0
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countMultiLabelBlock target expr =
    let rec go e =
        match e with
        | MultiLabel blocks ->
            let here = blocks |> List.sumBy (fun (name, _, _) -> if name = target then 1 else 0)
            here + (blocks |> List.sumBy (fun (_, _, body) -> go body))
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countMultiLabels expr =
    let rec go e =
        match e with
        | MultiLabel blocks ->
            1 + (blocks |> List.sumBy (fun (_, _, body) -> go body))
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countLetAtomBinding target expr =
    let rec go e =
        match e with
        | LetAtom(v, _, body) ->
            (if v = target then 1 else 0) + go body
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countFSharpPackedAggregates expr =
    let rec go e =
        match e with
        | LetFSharpPackedAggregate(_, _, _, body) ->
            1 + go body
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countCaseOn target expr =
    let rec go e =
        match e with
        | CaseJsBool(Vreg v, thn, els)
        | CaseRawBool(Vreg v, thn, els) ->
            (if v = target then 1 else 0) + go thn + go els
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            go thn + go els
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | MultiLabel blocks ->
            blocks |> List.sumBy (fun (_, _, body) -> go body)
        | Loop(_, _, _, body, after) ->
            go body + go after
        | PushCatchFrame(_, _, body, afterBody) ->
            go body + go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private tryFindMultiLabelBlock target expr =
    let rec go e =
        match e with
        | MultiLabel blocks ->
            match blocks |> List.tryFind (fun (name, _, _) -> name = target) with
            | Some block -> Some block
            | None ->
                blocks
                |> List.tryPick (fun (_, _, body) -> go body)
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetLoad(_, _, _, body)
        | Store(_, _, _, body)
        | LetPtrAdd(_, _, _, body)
        | LetHeapLoad(_, _, _, _, body)
        | HeapStore(_, _, _, _, body)
        | LetAllocPtr(_, body)
        | SetAllocPtr(_, body)
        | LetFuncAddr(_, _, body)
        | LetJsArgCount(_, body)
        | LetJsArgsBase(_, body)
        | LetICGet(_, _, _, _, body)
        | Call(_, _, _, body)
        | CallIndirect(_, _, _, body)
        | CallDirect(_, _, _, body)
        | JsCall(_, _, _, _, body)
        | JsCallIndirect(_, _, _, _, body)
        | Label(_, body)
        | PushCatch(_, body)
        | PopCatch body
        | LetJsPropGet(_, _, _, body)
        | LetJsPropGetDyn(_, _, _, body)
        | JsPropSet(_, _, _, body)
        | JsPropSetDyn(_, _, _, body)
        | LetJsArrayGet(_, _, _, body)
        | JsArraySet(_, _, _, body)
        | LetJsNewArray(_, _, body)
        | LetFSharpPackedAggregate(_, _, _, body)
        | LetJsNewObject(_, _, body) ->
            go body
        | CaseJsBool(_, thn, els)
        | CaseRawBool(_, thn, els) ->
            match go thn with
            | Some _ as found -> found
            | None -> go els
        | Loop(_, _, _, body, after) ->
            match go body with
            | Some _ as found -> found
            | None -> go after
        | PushCatchFrame(_, _, body, afterBody) ->
            match go body with
            | Some _ as found -> found
            | None -> go afterBody
        | Return _
        | Goto _
        | Throw _
        | ThrowWithUnwind _ ->
            None
    go expr

let private optimize body =
    withEnv "JS_LOWIR_OPT_CSE" "1" (fun () ->
        let program = { Functions = []; Main = body }
        let optimized, stats = optimizeProgramWithStats program
        optimized.Main, stats)

let private wholeProgramContract pinnedFunctions pinnedRuntime =
    { ProgramOptimizationContract.openWorld with
        WholeProgram = true
        IsPinnedFunction = fun name -> Set.contains name pinnedFunctions
        IsPinnedRuntimeContract = fun name -> Set.contains name pinnedRuntime }

let private directCallProgram name =
    { Functions =
        [ { Name = name
            Params = 2
            ThisParam = false
            EnvParam = false
            DirectCallAbi = true
            Body = LetPrim(2, LowOp(IAdd W64), [Vreg 0; Vreg 1], Return(Vreg 2)) } ]
      Main = Call(10, name, [Lit 4L; Lit 5L], Return(Vreg 10)) }

let private simpleEffectDirectCallProgram name =
    { Functions =
        [ { Name = name
            Params = 1
            ThisParam = false
            EnvParam = false
            DirectCallAbi = true
            Body =
                LetPrim(
                    1,
                    LowBuiltin "fsharp_private_field_add_smi_unchecked",
                    [Vreg 0; Lit 1L; Lit 1L],
                    Return(Lit 25L)) } ]
      Main = Call(10, name, [Vreg 0], Return(Vreg 10)) }

let private allocatingDirectCallProgram name =
    { Functions =
        [ { Name = name
            Params = 0
            ThisParam = false
            EnvParam = false
            DirectCallAbi = true
            Body = LetAllocPtr(1, Return(Vreg 1)) } ]
      Main = Call(10, name, [], Return(Vreg 10)) }

let private optimizeDirectWithEnv contract program =
    withEnv "JS_LOWIR_OPT_CSE" "0" (fun () ->
        withEnv "JS_CPS_WHOLE_PROGRAM" "1" (fun () ->
            withEnv "JS_LOWIR_INLINE_DIRECT" "1" (fun () ->
                optimizeProgramWithContractAndStats contract program)))

let private optimizeOpenWorldDirectWithEnv program =
    withEnv "JS_LOWIR_OPT_CSE" "0" (fun () ->
        withEnv "JS_LOWIR_INLINE_DIRECT" "1" (fun () ->
            optimizeProgramWithContractAndStats ProgramOptimizationContract.openWorld program))

let private singleUseOneShotLinearProgram () =
    let x = ("x", 1)
    let k = ("K", 1)
    let p = ("p", 1)
    let r = ("r", 1)
    { L.Functions = []
      L.Main =
        L.LLetVal(
            x,
            L.LConst 5L,
            L.LLetCont(
                k,
                [p],
                L.OneShot,
                L.LLetPrim(r, L.LOp(IAdd W64), [L.LVar p; L.LConst 1L], L.LHalt(L.LVar r)),
                L.LAppCont(k, [L.LVar x]))) }

let private lowerSingleUseOneShotWith envValue =
    withEnv "JS_LOWIR_INLINE_ONESHOT" envValue (fun () ->
        let low = Lower.lowerProgram (singleUseOneShotLinearProgram()) false false
        low.Main)

let private testLinearCseUncheckedStringChar () =
    let text = ("text", 2)
    let index = ("index", 2)
    let first = ("first", 2)
    let isWs = ("isWs", 2)
    let second = ("second", 2)
    let program: L.LProgram =
        { L.Functions = []
          L.Main =
            L.LLetVal(
                text,
                L.LConst 100L,
                L.LLetVal(
                    index,
                    L.LConst 0L,
                    L.LLetPrim(
                        first,
                        L.LBuiltin "fsharp_string_char_code_at_unchecked",
                        [L.LVar text; L.LVar index],
                        L.LLetPrim(
                            isWs,
                            L.LBuiltin "fsharp_char_is_whitespace_ascii",
                            [L.LVar first],
                            L.LIfRawBool(
                                L.LVar isWs,
                                L.LHalt(L.LVar first),
                                L.LLetPrim(
                                    second,
                                    L.LBuiltin "fsharp_string_char_code_at_unchecked",
                                    [L.LVar text; L.LVar index],
                                    L.LHalt(L.LVar second))))))) }

    let lowered =
        withEnv "JS_LOWIR_OPT_CSE" "0" (fun () ->
            withEnv "JS_LINEAR_CPS_CSE" "1" (fun () ->
                Lower.lowerProgram program false false))

    expect
        "linear-to-LowIR CSE reuses unchecked string char reads"
        (countPrim (LowBuiltin "fsharp_string_char_code_at_unchecked") lowered.Main = 1)

let private testPurePrimitiveCse () =
    let add = LowOp(IAdd W64)
    let body =
        LetPrim(0, add, [Vreg 10; Vreg 11],
            LetPrim(1, add, [Vreg 10; Vreg 11],
                LetPrim(2, LowOp(IMul W64), [Vreg 0; Vreg 1],
                    Return(Vreg 2))))

    let optimized, stats = optimize body
    expect
        "duplicate pure LowIR primitive is value-numbered"
        (stats.PrimitiveCseReuses >= 1L && countPrim add optimized = 1)

let private testEffectBoundary () =
    let add = LowOp(IAdd W64)
    let body =
        LetPrim(0, add, [Vreg 10; Vreg 11],
            LetPrim(1, LowBuiltin "fsharp_private_field_set_smi", [Lit 3L; Lit 1L; Lit 9L],
                LetPrim(2, add, [Vreg 10; Vreg 11],
                    LetPrim(3, LowOp(IMul W64), [Vreg 0; Vreg 2],
                        Return(Vreg 3)))))

    let optimized, stats = optimize body
    expect
        "LowIR CSE clears across effectful primitives"
        (stats.PrimitiveCseReuses = 0L && countPrim add optimized = 2)

let private testLiteralLowOpFolding () =
    let folded64Body =
        LetPrim(
            0,
            LowOp(IAdd W64),
            [Lit 2L; Lit 3L],
            LetPrim(
                1,
                LowOp(IShl W64),
                [Vreg 0; Lit 4L],
                LetPrim(
                    2,
                    LowOp(ICmp(W64, Eq)),
                    [Vreg 1; Lit 80L],
                    CaseRawBool(Vreg 2, Return(Lit 7L), Return(Lit 9L)))))
    let folded64, _ =
        optimize folded64Body
    let folded32, _ =
        optimize (LetPrim(0, LowOp(IMul W32), [Lit 4L; Lit 7L], Return(Vreg 0)))
    let signedCmp32, _ =
        optimize (LetPrim(0, LowOp(ICmp(W32, Gt)), [Lit -1L; Lit 1L], Return(Vreg 0)))
    let unsignedCmp32, _ =
        optimize (LetPrim(0, LowOp(ICmpU(W32, Gt)), [Lit -1L; Lit 1L], Return(Vreg 0)))
    let divZero, _ =
        optimize (LetPrim(0, LowOp(IDiv W64), [Lit 1L; Lit 0L], Return(Vreg 0)))

    expect
        "LowIR folds safe literal LowOp chains and keeps trapping literal ops"
        (folded64 = Return(Lit 7L)
         && folded32 = Return(Lit 28L)
         && signedCmp32 = Return(Lit 0L)
         && unsignedCmp32 = Return(Lit 1L)
         && countPrim (LowOp(IDiv W64)) divZero = 1)

let private testLiteralAtomForwardingFoldsBranch () =
    let body =
        LetAtom(0, Lit Tag.True, CaseJsBool(Vreg 0, Return(Lit 7L), Return(Lit 9L)))

    let optimized, stats = optimize body
    expect
        "LowIR forwards literal LetAtom bindings and folds exposed branches"
        (stats.LiteralBindingsForwarded = 1L
         && stats.BranchesFolded = 1L
         && optimized = Return(Lit 7L))

let private testLiteralAtomForwardingKeepsTaggedJsFalseTruthiness () =
    let body =
        LetAtom(0, Lit Tag.False, CaseJsBool(Vreg 0, Return(Lit 7L), Return(Lit 9L)))

    let optimized, stats = optimize body
    expect
        "LowIR folds tagged JS false as a JS-bool branch"
        (stats.LiteralBindingsForwarded = 1L
         && stats.BranchesFolded = 1L
         && optimized = Return(Lit 9L))

let private testLiteralAtomForwardingFoldsRawBoolBranchOnlyForCanonicalLiterals () =
    let rawFalse, rawFalseStats =
        optimize (LetAtom(0, Lit 0L, CaseRawBool(Vreg 0, Return(Lit 7L), Return(Lit 9L))))
    let rawTrue, rawTrueStats =
        optimize (LetAtom(0, Lit 1L, CaseRawBool(Vreg 0, Return(Lit 7L), Return(Lit 9L))))
    let nonCanonical, nonCanonicalStats =
        optimize (LetAtom(0, Lit 4L, CaseRawBool(Vreg 0, Return(Lit 7L), Return(Lit 9L))))

    expect
        "LowIR raw-bool branch folding is limited to canonical 0/1 literals"
        (rawFalse = Return(Lit 9L)
         && rawTrue = Return(Lit 7L)
         && nonCanonical = CaseRawBool(Lit 4L, Return(Lit 7L), Return(Lit 9L))
         && rawFalseStats.BranchesFolded = 1L
         && rawTrueStats.BranchesFolded = 1L
         && nonCanonicalStats.BranchesFolded = 0L)

let private testLiteralAtomForwardingOptOut () =
    let body =
        LetAtom(0, Lit Tag.True, CaseJsBool(Vreg 0, Return(Lit 7L), Return(Lit 9L)))

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_LITERAL_ATOMS" "0" (fun () ->
            optimize body)

    expect
        "LowIR literal LetAtom forwarding has an opt-out"
        (stats.LiteralBindingsForwarded = 0L
         && countLetAtomBinding 0 optimized = 1)

let private aggregateFieldBody rest =
    LetFSharpPackedAggregate(
        0,
        "fsharp_tuple_new:gc=0",
        [Lit 11L; Lit 20L],
        rest)

let private testFSharpAggregateFieldForwarding () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let body =
        aggregateFieldBody (
            LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                LetPrim(2, LowOp(IAdd W64), [Vreg 1; Lit 1L],
                    Return(Vreg 2))))

    let optimized, stats = optimize body
    expect
        "LowIR forwards immutable field reads from fresh F# packed aggregates"
        (stats.FSharpAggregateFieldsForwarded = 1L
         && stats.DeadFSharpAggregatesRemoved = 1L
         && countPrim fieldGet optimized = 0
         && countFSharpPackedAggregates optimized = 0)

let private testFSharpArrayElementForwardingFromFreshAggregate () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=0",
            [Lit 11L; Lit 20L],
            LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                Return(Vreg 1)))

    let optimized, stats = optimize body
    expect
        "LowIR forwards F# array element reads from fresh packed aggregates"
        (stats.FSharpAggregateFieldsForwarded = 1L
         && stats.DeadFSharpAggregatesRemoved = 1L
         && countPrim fieldGet optimized = 0
         && countFSharpPackedAggregates optimized = 0)

let private testFSharpArrayLengthForwardingFromFreshAggregate () =
    let lenGet = LowBuiltin "fsharp_array_len_smi"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=0",
            [Lit 11L; Lit 20L],
            LetPrim(1, lenGet, [Vreg 0],
                Return(Vreg 1)))

    let optimized, stats = optimize body
    expect
        "LowIR forwards F# array length reads from fresh packed aggregates"
        (stats.FSharpAggregateLengthsForwarded = 1L
         && stats.DeadFSharpAggregatesRemoved = 1L
         && countPrim lenGet optimized = 0
         && countFSharpPackedAggregates optimized = 0)

let private testFSharpArrayKnownLengthReadFromFreshAggregate () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let knownLengthGet = LowBuiltin "fsharp_array_get_index_raw_known_length"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=0",
            [Lit 11L; Lit 20L],
            LetPrim(1, fieldGet, [Vreg 0; Vreg 99],
                Return(Vreg 1)))

    let optimized, stats = optimize body
    expect
        "LowIR rewrites fresh F# array reads to known-length checked reads"
        (stats.FSharpArrayReadsKnownLength = 1L
         && stats.FSharpArrayReadsUnchecked = 0L
         && countPrim fieldGet optimized = 0
         && countPrim knownLengthGet optimized = 1)

let private testFSharpArrayUncheckedReadFromRangeProof () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let uncheckedGet = LowBuiltin "fsharp_array_get_index_raw_unchecked"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=0",
            [Lit 11L; Lit 20L],
            LetAtom(2, Lit 7L,
                LetPrim(3, LowOp(IRem W32), [Vreg 2; Lit 2L],
                    LetPrim(4, fieldGet, [Vreg 0; Vreg 3],
                        Return(Vreg 4)))))

    let optimized, stats = optimize body
    expect
        "LowIR rewrites range-proven fresh F# array reads to unchecked reads"
        (stats.FSharpArrayReadsUnchecked = 1L
         && stats.FSharpArrayReadsKnownLength = 0L
         && countPrim fieldGet optimized = 0
         && countPrim uncheckedGet optimized = 1)

let private testRootBearingDeadFSharpAggregateIsKept () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_union_new:__FSharpOption:Some:gc=2",
            [Lit 9L; Vreg 20],
            LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                Return(Vreg 1)))

    let optimized, stats = optimize body
    expect
        "LowIR keeps dead root-bearing F# aggregate allocations as GC lifetime boundaries"
        (stats.FSharpAggregateFieldsForwarded = 1L
         && stats.DeadFSharpAggregatesRemoved = 0L
         && countPrim fieldGet optimized = 0
         && countFSharpPackedAggregates optimized = 1)

let private testRootBearingFSharpArrayElementForwardingKeepsAggregate () =
    let fieldGet = LowBuiltin "fsharp_array_get_index"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=1",
            [Vreg 20],
            LetPrim(1, fieldGet, [Vreg 0; Lit 0L],
                Return(Vreg 1)))

    let optimized, stats = optimize body
    expect
        "LowIR forwards root F# array element reads while keeping root-bearing aggregates"
        (stats.FSharpAggregateFieldsForwarded = 1L
         && stats.DeadFSharpAggregatesRemoved = 0L
         && countPrim fieldGet optimized = 0
         && countFSharpPackedAggregates optimized = 1)

let private testFSharpAggregateFieldForwardingClearsAcrossCall () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let body =
        aggregateFieldBody (
            Call(9, "effectful", [Lit 1L],
                LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                    Return(Vreg 1))))

    let optimized, stats = optimize body
    expect
        "LowIR does not forward fresh F# aggregate fields across effecting calls"
        (stats.FSharpAggregateFieldsForwarded = 0L
         && stats.DeadFSharpAggregatesRemoved = 0L
         && countPrim fieldGet optimized = 1
         && countFSharpPackedAggregates optimized = 1)

let private testFSharpAggregateFieldForwardingOptOut () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let body =
        aggregateFieldBody (
            LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                Return(Vreg 1)))

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_FSHARP_AGG_FIELD_FORWARD" "0" (fun () ->
            optimize body)

    expect
        "LowIR F# aggregate field forwarding has an opt-out"
        (stats.FSharpAggregateFieldsForwarded = 0L
         && stats.DeadFSharpAggregatesRemoved = 0L
         && countPrim fieldGet optimized = 1
         && countFSharpPackedAggregates optimized = 1)

let private smiFieldUpdateBody rest =
    LetPrim(0, LowBuiltin "fsharp_private_field_get_smi_unchecked", [Vreg 10; Lit 1L],
        LetPrim(1, LowOp(IShr W64), [Vreg 0; Lit 3L],
            LetPrim(2, LowOp(IAdd W64), [Vreg 1; Lit 1L],
                LetPrim(3, LowOp(IShl W64), [Vreg 2; Lit 3L],
                    LetPrim(4, LowOp(IOr W64), [Vreg 3; Lit 1L],
                        LetPrim(5, LowBuiltin "fsharp_private_field_set_smi_unchecked", [Vreg 10; Lit 1L; Vreg 4],
                            rest))))))

let private testSmiFieldUpdateFold () =
    let optimized, stats = optimize (smiFieldUpdateBody (Return(Lit 0L)))
    let foldedPrim = LowBuiltin "fsharp_private_field_add_smi_unchecked"
    expect
        "LowIR folds private SMI field increment into in-place tagged add"
        (stats.SmiFieldUpdatesFolded = 1L
         && countPrim foldedPrim optimized = 1
         && countPrim (LowBuiltin "fsharp_private_field_get_smi_unchecked") optimized = 0
         && countPrim (LowBuiltin "fsharp_private_field_set_smi_unchecked") optimized = 0)

let private testSmiFieldUpdateFoldKeepsLiveIntermediate () =
    let optimized, stats = optimize (smiFieldUpdateBody (Return(Vreg 1)))
    expect
        "LowIR does not fold SMI field update when raw intermediate is live"
        (stats.SmiFieldUpdatesFolded = 0L
         && countPrim (LowBuiltin "fsharp_private_field_get_smi_unchecked") optimized = 1
         && countPrim (LowBuiltin "fsharp_private_field_set_smi_unchecked") optimized = 1)

let private testSmiFieldUpdateFoldOptOut () =
    let optimized, stats =
        withEnv "JS_LOWIR_OPT_SMI_FIELD_UPDATE" "0" (fun () ->
            optimize (smiFieldUpdateBody (Return(Lit 0L))))
    expect
        "LowIR SMI field update folding has an opt-out"
        (stats.SmiFieldUpdatesFolded = 0L
         && countPrim (LowBuiltin "fsharp_private_field_add_smi_unchecked") optimized = 0
         && countPrim (LowBuiltin "fsharp_private_field_set_smi_unchecked") optimized = 1)

let private testSingleUseOneShotLoweringDefaultsOn () =
    let lowered = lowerSingleUseOneShotWith null
    expect
        "linear-to-LowIR inlines single-use one-shot continuations by default"
        (countMultiLabels lowered = 0)

let private testSingleUseOneShotLoweringCanBeDisabled () =
    let lowered = lowerSingleUseOneShotWith "0"
    expect
        "linear-to-LowIR one-shot continuation inlining has an opt-out"
        (countMultiLabels lowered > 0)

let private testJumpOnlyMultiLabelCleanup () =
    let body =
        MultiLabel [
            ("entry", [], Goto "skip")
            ("skip", [], Goto "done")
            ("done", [], Return(Lit 7L))
        ]

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_JUMP_LABELS" "1" (fun () ->
            optimize body)

    expect
        "LowIR removes jump-only MultiLabel blocks and retargets gotos"
        (stats.JumpLabelsRemoved = 1L
         && stats.GotosRetargeted = 1L
         && countMultiLabelBlock "entry" optimized = 1
         && countMultiLabelBlock "skip" optimized = 0
         && countGoto "skip" optimized = 0
         && countGoto "done" optimized = 1)

let private testJumpOnlyCatchLabelIsPinned () =
    let body =
        PushCatch(
            "handler",
            MultiLabel [
                ("entry", [], Goto "handler")
                ("handler", [], Goto "done")
                ("done", [], Return(Lit 9L))
            ])

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_JUMP_LABELS" "1" (fun () ->
            optimize body)

    expect
        "LowIR jump-label cleanup preserves catch handler labels"
        (stats.JumpLabelsRemoved = 0L
         && countMultiLabelBlock "handler" optimized = 1
         && countGoto "handler" optimized = 1)

let private testConstantLabelParamSpecialized () =
    let body =
        MultiLabel [
            ("entry", [], LetAtom(10, Lit Tag.True, Goto "join"))
            ("other", [], LetAtom(10, Lit Tag.True, Goto "join"))
            ("join", [10], CaseJsBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats = optimize body
    let joinHasNoParamsAndFolded =
        match tryFindMultiLabelBlock "join" optimized with
        | Some(_, pars, Return(Lit 7L)) -> pars.IsEmpty
        | _ -> false

    expect
        "LowIR specializes MultiLabel params with identical literal incoming assignments"
        (stats.LabelConstParamsSpecialized = 1L
         && stats.BranchesFolded >= 1L
         && countLetAtomBinding 10 optimized = 0
         && joinHasNoParamsAndFolded)

let private testConstantLabelParamKeepsMixedIncomingValues () =
    let body =
        MultiLabel [
            ("entry", [], LetAtom(10, Lit Tag.True, Goto "join"))
            ("other", [], LetAtom(10, Lit Tag.False, Goto "join"))
            ("join", [10], CaseJsBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_BOOL_LABEL_PARAMS" "0" (fun () -> optimize body)
    let joinStillHasParam =
        match tryFindMultiLabelBlock "join" optimized with
        | Some(_, pars, CaseJsBool(Vreg 10, _, _)) -> pars = [10]
        | _ -> false

    expect
        "LowIR does not specialize MultiLabel params with mixed incoming literals"
        (stats.LabelConstParamsSpecialized = 0L
         && countLetAtomBinding 10 optimized = 2
         && joinStillHasParam)

let private testBoolLabelParamSplitCompareSelector () =
    let cmp = LowOp(ICmp(W64, Eq))
    let body =
        MultiLabel [
            ("entry", [],
             LetPrim(1, cmp, [Vreg 20; Vreg 21],
                LetAtom(10, Vreg 1, Goto "join")))
            ("join", [10], CaseRawBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats = optimize body
    let joinRemoved = tryFindMultiLabelBlock "join" optimized |> Option.isNone
    let trueBlockExists = tryFindMultiLabelBlock "join$bool_true" optimized |> Option.isSome
    let falseBlockExists = tryFindMultiLabelBlock "join$bool_false" optimized |> Option.isSome

    expect
        "LowIR splits boolean selector label params and exposes compare branch"
        (stats.LabelBoolParamsSpecialized = 1L
         && stats.CompareBranchesExposed >= 1L
         && countLetAtomBinding 10 optimized = 0
         && countGoto "join" optimized = 0
         && joinRemoved
         && trueBlockExists
         && falseBlockExists)

let private testBoolLabelParamSplitMixedLiterals () =
    let body =
        MultiLabel [
            ("entry", [], LetAtom(10, Lit Tag.True, Goto "join"))
            ("other", [], LetAtom(10, Lit Tag.False, Goto "join"))
            ("join", [10], CaseJsBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats = optimize body
    let trueBlockExists = tryFindMultiLabelBlock "join$bool_true" optimized |> Option.isSome
    let falseBlockExists = tryFindMultiLabelBlock "join$bool_false" optimized |> Option.isSome
    expect
        "LowIR splits boolean selector label params with mixed literal callers"
        (stats.LabelBoolParamsSpecialized = 1L
         && countLetAtomBinding 10 optimized = 0
         && countGoto "join" optimized = 0
         && trueBlockExists
         && falseBlockExists)

let private testBoolLabelParamSplitKeepsTaggedJsFalseTruthiness () =
    let body =
        MultiLabel [
            ("entry", [], LetAtom(10, Lit Tag.False, Goto "join"))
            ("other", [], LetAtom(10, Lit Tag.True, Goto "join"))
            ("join", [10], CaseJsBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats = optimize body
    let taggedFalseSiteGoesFalse =
        match tryFindMultiLabelBlock "entry" optimized with
        | Some(_, [], Goto "join$bool_false") -> true
        | _ -> false
    let trueBlockExists = tryFindMultiLabelBlock "join$bool_true" optimized |> Option.isSome
    let falseBlockExists = tryFindMultiLabelBlock "join$bool_false" optimized |> Option.isSome
    expect
        "LowIR bool label-param splitting treats tagged JS false as false"
        (stats.LabelBoolParamsSpecialized = 1L
         && countLetAtomBinding 10 optimized = 0
         && countGoto "join" optimized = 0
         && taggedFalseSiteGoesFalse
         && trueBlockExists
         && falseBlockExists)

let private testBoolLabelParamPreservesProtectedCatchLabel () =
    let body =
        PushCatch(
            "handler",
            MultiLabel [
                ("entry", [], LetAtom(10, Lit Tag.True, Goto "handler"))
                ("handler", [10], CaseJsBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
            ])

    let optimized, stats = optimize body
    let handlerStillHasParam =
        match tryFindMultiLabelBlock "handler" optimized with
        | Some(_, pars, CaseJsBool(Vreg 10, _, _)) -> pars = [10]
        | _ -> false

    expect
        "LowIR bool label-param splitting preserves catch handler labels"
        (stats.LabelBoolParamsSpecialized = 0L
         && countLetAtomBinding 10 optimized = 1
         && handlerStillHasParam)

let private testConstantLabelParamPreservesProtectedCatchLabel () =
    let body =
        PushCatch(
            "handler",
            MultiLabel [
                ("entry", [], LetAtom(10, Lit 1L, Goto "handler"))
                ("handler", [10], Return(Vreg 10))
            ])

    let optimized, stats = optimize body
    let handlerStillHasParam =
        match tryFindMultiLabelBlock "handler" optimized with
        | Some(_, pars, Return(Vreg 10)) -> pars = [10]
        | _ -> false

    expect
        "LowIR constant label-param specialization preserves catch handler labels"
        (stats.LabelConstParamsSpecialized = 0L
         && countLetAtomBinding 10 optimized = 1
         && handlerStillHasParam)

let private testCompareBranchExposedThroughEntryMultiLabel () =
    let cmp = LowOp(ICmp(W64, Eq))
    let body =
        LetPrim(
            2,
            cmp,
            [Vreg 0; Lit 7L],
            MultiLabel [
                ("entry", [], CaseRawBool(Vreg 2, Return(Lit 1L), Return(Lit 0L)))
                ("done", [], Return(Lit 9L))
            ])

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH" "1" (fun () ->
            optimize body)

    let exposedShape =
        match optimized with
        | MultiLabel(("entry", [], LetPrim(2, prim, args, CaseRawBool(Vreg 2, Return(Lit 1L), Return(Lit 0L)))) :: _) ->
            prim = cmp && args = [Vreg 0; Lit 7L]
        | _ ->
            false

    expect
        "LowIR exposes entry compare branches for codegen"
        (stats.CompareBranchesExposed >= 1L && exposedShape)

let private testReferencedEntryCompareBranchNotExposed () =
    let cmp = LowOp(ICmp(W64, Eq))
    let body =
        LetPrim(
            2,
            cmp,
            [Vreg 0; Lit 7L],
            MultiLabel [
                ("entry", [], CaseRawBool(Vreg 2, Return(Lit 1L), Return(Lit 0L)))
                ("ref", [], Throw("entry", Lit 0L))
            ])

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH" "1" (fun () ->
            optimize body)

    let keptOuterCompare =
        match optimized with
        | LetPrim(2, prim, args, MultiLabel _) ->
            prim = cmp && args = [Vreg 0; Lit 7L]
        | _ ->
            false

    expect
        "LowIR keeps referenced entry compare outside MultiLabel"
        (stats.CompareBranchesExposed = 0L && keptOuterCompare)

let private testCompareBranchSubstitutesDominatedConditionUses () =
    let cmp = LowOp(ICmp(W64, Eq))
    let body =
        LetPrim(
            2,
            cmp,
            [Vreg 0; Lit 7L],
            CaseRawBool(
                Vreg 2,
                Return(Vreg 2),
                CaseRawBool(Vreg 2, Return(Lit 2L), Return(Vreg 2))))

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH" "1" (fun () ->
            optimize body)

    let simplifiedShape =
        match optimized with
        | LetPrim(2, prim, args, CaseRawBool(Vreg 2, Return(Lit 1L), Return(Lit 0L))) ->
            prim = cmp && args = [Vreg 0; Lit 7L]
        | _ ->
            false

    expect
        "LowIR substitutes dominated compare-result uses in branch arms"
        (stats.CompareBranchesExposed >= 1L
         && simplifiedShape
         && countCaseOn 2 optimized = 1)

let private testCompareBranchSubstitutionOptOut () =
    let cmp = LowOp(ICmp(W64, Eq))
    let body =
        LetPrim(
            2,
            cmp,
            [Vreg 0; Lit 7L],
            CaseRawBool(Vreg 2, Return(Lit 1L), CaseRawBool(Vreg 2, Return(Lit 2L), Return(Lit 0L))))

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH" "0" (fun () ->
            optimize body)

    expect
        "LowIR compare branch substitution has an opt-out"
        (stats.CompareBranchesExposed = 0L && countCaseOn 2 optimized = 2)

let private testDefaultOptimizerDoesNotUseEnvAsWholeProgramContract () =
    let program = directCallProgram "privateAdd"
    let optimized, stats =
        withEnv "JS_CPS_WHOLE_PROGRAM" "1" (fun () ->
            withEnv "JS_LOWIR_INLINE_DIRECT" "1" (fun () ->
                withEnv "JS_LOWIR_INLINE_SIMPLE_DIRECT" "0" (fun () ->
                    optimizeProgramWithStats program)))
    expect
        "LowIR direct-call inlining requires explicit optimization contract"
        (stats.DirectCallsInlined = 0L
         && optimized.Functions.Length = 1
         && countCall "privateAdd" optimized.Main = 1)

let private testSimpleDirectCallInlinesInOpenWorld () =
    let program = simpleEffectDirectCallProgram "advanceState"
    let optimized, stats =
        withEnv "JS_LOWIR_INLINE_SIMPLE_DIRECT" "1" (fun () ->
            optimizeOpenWorldDirectWithEnv program)
    expect
        "LowIR inlines simple direct helpers without whole-program assumptions"
        (stats.DirectCallsInlined = 1L
         && stats.DirectFunctionsRemoved = 1L
         && optimized.Functions.IsEmpty
         && countCall "advanceState" optimized.Main = 0
         && countPrim (LowBuiltin "fsharp_private_field_add_smi_unchecked") optimized.Main = 1)

let private testSimpleDirectCallInlineOptOut () =
    let program = simpleEffectDirectCallProgram "advanceState"
    let optimized, stats =
        withEnv "JS_LOWIR_INLINE_SIMPLE_DIRECT" "0" (fun () ->
            optimizeOpenWorldDirectWithEnv program)
    expect
        "LowIR simple direct inlining has an opt-out"
        (stats.DirectCallsInlined = 0L
         && optimized.Functions.Length = 1
         && countCall "advanceState" optimized.Main = 1)

let private testSimpleDirectCallDoesNotInlineAllocation () =
    let program = allocatingDirectCallProgram "allocatingHelper"
    let optimized, stats = optimizeOpenWorldDirectWithEnv program
    expect
        "LowIR simple direct inlining does not inline allocating helpers"
        (stats.DirectCallsInlined = 0L
         && optimized.Functions.Length = 1
         && countCall "allocatingHelper" optimized.Main = 1)

let private testExplicitWholeProgramContractInlinesPrivateDirectCall () =
    let program = directCallProgram "privateAdd"
    let contract = wholeProgramContract Set.empty Set.empty
    let optimized, stats = optimizeDirectWithEnv contract program
    expect
        "LowIR direct-call inlining works for private functions under explicit whole-program contract"
        (stats.DirectCallsInlined = 1L
         && stats.DirectFunctionsRemoved = 1L
         && optimized.Functions.IsEmpty
         && countCall "privateAdd" optimized.Main = 0)

let private testPinnedFunctionIsNotInlinedOrRemoved () =
    let program = directCallProgram "exportedLayoutEntry"
    let contract = wholeProgramContract (Set.singleton "exportedLayoutEntry") Set.empty
    let optimized, stats = optimizeDirectWithEnv contract program
    expect
        "LowIR direct-call inlining preserves pinned shared/exported functions"
        (stats.DirectCallsInlined = 0L
         && optimized.Functions.Length = 1
         && countCall "exportedLayoutEntry" optimized.Main = 1)

let private testPinnedRuntimeNameIsNotInlinedOrRemoved () =
    let program = directCallProgram "str_eq"
    let contract = wholeProgramContract Set.empty (Set.singleton "str_eq")
    let optimized, stats = optimizeDirectWithEnv contract program
    expect
        "LowIR direct-call inlining preserves pinned runtime builtin names"
        (stats.DirectCallsInlined = 0L
         && optimized.Functions.Length = 1
         && countCall "str_eq" optimized.Main = 1)

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  LowIR Optimize Tests"
    printfn "=========================================="
    [ testPurePrimitiveCse
      testEffectBoundary
      testLiteralLowOpFolding
      testLiteralAtomForwardingFoldsBranch
      testLiteralAtomForwardingKeepsTaggedJsFalseTruthiness
      testLiteralAtomForwardingFoldsRawBoolBranchOnlyForCanonicalLiterals
      testLiteralAtomForwardingOptOut
      testFSharpAggregateFieldForwarding
      testFSharpArrayElementForwardingFromFreshAggregate
      testFSharpArrayLengthForwardingFromFreshAggregate
      testFSharpArrayKnownLengthReadFromFreshAggregate
      testFSharpArrayUncheckedReadFromRangeProof
      testRootBearingDeadFSharpAggregateIsKept
      testRootBearingFSharpArrayElementForwardingKeepsAggregate
      testFSharpAggregateFieldForwardingClearsAcrossCall
      testFSharpAggregateFieldForwardingOptOut
      testSmiFieldUpdateFold
      testSmiFieldUpdateFoldKeepsLiveIntermediate
      testSmiFieldUpdateFoldOptOut
      testSingleUseOneShotLoweringDefaultsOn
      testSingleUseOneShotLoweringCanBeDisabled
      testLinearCseUncheckedStringChar
      testJumpOnlyMultiLabelCleanup
      testJumpOnlyCatchLabelIsPinned
      testConstantLabelParamSpecialized
      testConstantLabelParamKeepsMixedIncomingValues
      testConstantLabelParamPreservesProtectedCatchLabel
      testBoolLabelParamSplitCompareSelector
      testBoolLabelParamSplitMixedLiterals
      testBoolLabelParamSplitKeepsTaggedJsFalseTruthiness
      testBoolLabelParamPreservesProtectedCatchLabel
      testCompareBranchExposedThroughEntryMultiLabel
      testReferencedEntryCompareBranchNotExposed
      testCompareBranchSubstitutesDominatedConditionUses
      testCompareBranchSubstitutionOptOut
      testDefaultOptimizerDoesNotUseEnvAsWholeProgramContract
      testSimpleDirectCallInlinesInOpenWorld
      testSimpleDirectCallInlineOptOut
      testSimpleDirectCallDoesNotInlineAllocation
      testExplicitWholeProgramContractInlinesPrivateDirectCall
      testPinnedFunctionIsNotInlinedOrRemoved
      testPinnedRuntimeNameIsNotInlinedOrRemoved ]
    |> List.sumBy (fun test -> test ())

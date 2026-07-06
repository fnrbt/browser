module TestCps.LowIROptimizeTests

open Js.IR.LowIR
open Js.IR.LowIROptimize
open Js.IR.Types

module L = Js.IR.Linearity
module Lower = Js.IR.LowerToLowIR
module HL = Js.IR.HighLang

let private lFSharpBuiltin name =
    L.LSemanticBuiltin(HL.semanticBuiltinRef HL.FSharpSemantics name)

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

let private samePrimForTest expected actual =
    match primopBuiltinName expected, primopBuiltinName actual with
    | Some expectedName, Some actualName -> expectedName = actualName
    | _ -> expected = actual

let private countPrim prim expr =
    let rec go e =
        match e with
        | LetPrim(_, prim', _, body) ->
            (if samePrimForTest prim prim' then 1 else 0) + go body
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
        | GotoArgs _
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
        | GotoArgs _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private countGoto target expr =
    let rec go e =
        match e with
        | Goto name ->
            if name = target then 1 else 0
        | GotoArgs(name, _) ->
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
        | Goto _
        | GotoArgs _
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
        | GotoArgs _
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
        | GotoArgs _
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
        | GotoArgs _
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
        | GotoArgs _
        | Throw _
        | ThrowWithUnwind _ ->
            0
    go expr

let private returnsLiteral expected expr =
    let rec go e =
        match e with
        | LetAtom(_, _, body)
        | LetPrim(_, _, _, body)
        | LetFSharpPackedAggregate(_, _, _, body) ->
            go body
        | Return(Lit actual) -> actual = expected
        | _ -> false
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
        | GotoArgs _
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
        | GotoArgs _
        | Throw _
        | ThrowWithUnwind _ ->
            None
    go expr

let private optimize body =
    withEnv "JS_LOWIR_OPT_CSE" "1" (fun () ->
        let program = { Functions = []; Main = body }
        let optimized, stats = optimizeProgramWithStats program
        optimized.Main, stats)

let private testLowBuiltinRewriteUsesExplicitFSharpReplacementDomain () =
    let original = LowSemanticBuiltin({ Domain = Js.IR.HighLang.FSharpSemantics; Name = "fsharp_array_get_index_raw" })
    let rewritten = lowBuiltinLike original "fsharp_array_get_index_raw_unchecked"
    expect
        "LowIR F# builtin rewrites create explicit F# semantic replacements"
        (primopBuiltinName rewritten = Some "fsharp_array_get_index_raw_unchecked"
         && primopSemanticDomain rewritten = Js.IR.HighLang.FSharpSemantics)

let private testLowIRRejectsSemanticBuiltinDomainMismatchBeforeNormalization () =
    let body =
        LetPrim(
            1,
            LowSemanticBuiltin({ Domain = Js.IR.HighLang.JavaScriptSemantics; Name = "fsharp_array_len_smi" }),
            [Vreg 0],
            Return(Vreg 1))
    let valid =
        LetPrim(
            1,
            LowSemanticBuiltin({ Domain = Js.IR.HighLang.FSharpSemantics; Name = "fsharp_array_len_smi" }),
            [Vreg 0],
            Return(Vreg 1))
    let mismatchRejected =
        try
            normalizeSemanticBuiltins body |> ignore
            false
        with _ ->
            true
    let validNormalized =
        match normalizeSemanticBuiltins valid with
        | LetPrim(_, LowBuiltin "fsharp_array_len_smi", _, _) -> true
        | _ -> false
    expect
        "LowIR rejects mismatched semantic builtin domains before codegen normalization"
        (mismatchRejected && validNormalized)

let private testLinearSemanticBuiltinMismatchRejectedBeforeLowIR () =
    let mismatchRejected =
        try
            Lower.lowerPrim (L.LSemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "fsharp_array_len_smi" })) |> ignore
            false
        with _ ->
            true
    let validLowered =
        match Lower.lowerPrim (L.LSemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" })) with
        | LowSemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" }) -> true
        | _ -> false
    expect
        "LowIR lowering rejects mismatched linear semantic builtin domains"
        (mismatchRejected && validLowered)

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
                        lFSharpBuiltin "fsharp_string_char_code_at_unchecked",
                        [L.LVar text; L.LVar index],
                        L.LLetPrim(
                            isWs,
                            lFSharpBuiltin "fsharp_char_is_whitespace_ascii",
                            [L.LVar first],
                            L.LIfRawBool(
                                L.LVar isWs,
                                L.LHalt(L.LVar first),
                                L.LLetPrim(
                                    second,
                                    lFSharpBuiltin "fsharp_string_char_code_at_unchecked",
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

let private testImmutableFieldAndLengthValueNumbering () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let stringLength = LowBuiltin "fsharp_string_length_unchecked_value"
    let body =
        LetAtom(30, Vreg 10,
            LetPrim(0, fieldGet, [Vreg 10; Lit 2L],
                LetPrim(1, fieldGet, [Vreg 30; Lit 2L],
                    LetPrim(2, stringLength, [Vreg 20],
                        LetAtom(31, Vreg 20,
                            LetPrim(3, stringLength, [Vreg 31],
                                LetPrim(4, LowOp(IAdd W64), [Vreg 1; Vreg 3],
                                    Return(Vreg 4))))))))

    let optimized, stats = optimize body
    expect
        "LowIR value-numbers immutable field and string length reads inside an effect segment"
        (stats.PrimitiveCseReuses >= 2L
         && countPrim fieldGet optimized = 1
         && countPrim stringLength optimized = 1)

let private testImmutableReadValueNumberingStopsAtEffectBoundary () =
    let fieldGet = LowBuiltin "fsharp_private_immutable_field_get_unchecked"
    let stringLength = LowBuiltin "fsharp_string_length_unchecked_value"
    let body =
        LetPrim(0, fieldGet, [Vreg 10; Lit 2L],
            LetPrim(1, stringLength, [Vreg 20],
                LetPrim(2, LowBuiltin "fsharp_private_field_set_smi", [Vreg 11; Lit 1L; Lit 9L],
                    LetPrim(3, fieldGet, [Vreg 10; Lit 2L],
                        LetPrim(4, stringLength, [Vreg 20],
                            Return(Vreg 4))))))

    let optimized, stats = optimize body
    expect
        "LowIR does not value-number immutable reads across effect boundaries"
        (stats.PrimitiveCseReuses = 0L
         && countPrim fieldGet optimized = 2
         && countPrim stringLength optimized = 2)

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
         && countPrim uncheckedGet optimized <= 1)

let private testFSharpByteArrayUncheckedReadFromRangeProof () =
    let fieldGet = LowBuiltin "fsharp_byte_array_get_u8_raw"
    let knownLengthGet = LowBuiltin "fsharp_byte_array_get_u8_known_length"
    let uncheckedGet = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_byte_array_new",
            [Lit 18L; Lit 52L],
            LetAtom(2, Lit 7L,
                LetPrim(3, LowOp(IRem W32), [Vreg 2; Lit 2L],
                    LetPrim(4, fieldGet, [Vreg 0; Vreg 3],
                        Return(Vreg 4)))))

    let optimized, stats = optimize body
    expect
        "LowIR rewrites range-proven F# byte-array reads to unchecked byte reads"
        (stats.FSharpArrayReadsUnchecked = 1L
         && stats.FSharpArrayReadsKnownLength = 0L
         && countPrim fieldGet optimized = 0
         && countPrim knownLengthGet optimized = 0
         && countPrim uncheckedGet optimized <= 1)

let private testFSharpByteArrayLiteralForwardingNormalizesU8 () =
    let fieldGet = LowBuiltin "fsharp_byte_array_get_u8_raw"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_byte_array_new",
            [Lit 18L; Lit 300L; Lit -1L],
            LetPrim(1, fieldGet, [Vreg 0; Lit 1L],
                LetPrim(2, fieldGet, [Vreg 0; Lit 2L],
                    LetPrim(3, LowOp(IAdd W64), [Vreg 1; Vreg 2],
                        Return(Vreg 3)))))

    let optimized, stats = optimize body
    expect
        "LowIR normalizes literal F# byte-array forwards to u8"
        (stats.FSharpAggregateFieldsForwarded = 2L
         && stats.DeadFSharpAggregatesRemoved = 1L
         && countPrim fieldGet optimized = 0
         && countFSharpPackedAggregates optimized = 0
         && returnsLiteral (44L + 255L) optimized)

let private testFSharpByteArrayBigEndianLaneForwardingFromFreshAggregate () =
    let u16Get = LowBuiltin "fsharp_byte_array_get_u16_be_unchecked"
    let u32Get = LowBuiltin "fsharp_byte_array_get_u32_be_unchecked"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_byte_array_new",
            [Lit 0x12L; Lit 0x34L; Lit 0xFEL; Lit 0xDCL; Lit 0x6EL; Lit 0x61L; Lit 0x6DL; Lit 0x65L],
            LetPrim(1, u16Get, [Vreg 0; Lit 0L],
                LetPrim(2, u32Get, [Vreg 0; Lit 4L],
                    LetPrim(3, LowOp(IAdd W64), [Vreg 1; Vreg 2],
                        Return(Vreg 3)))))

    let optimized, stats = optimize body
    expect
        "LowIR forwards F# byte-array big-endian lane reads from fresh aggregates"
        (stats.FSharpAggregateFieldsForwarded = 2L
         && stats.DeadFSharpAggregatesRemoved = 1L
         && countPrim u16Get optimized = 0
         && countPrim u32Get optimized = 0
         && countFSharpPackedAggregates optimized = 0)

let private byteArrayU16LaneBody rest =
    LetPrim(1, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 2],
        LetPrim(3, LowOp(IAnd W64), [Vreg 1; Lit 0xFFFFL],
            LetPrim(4, LowOp(IShl W16), [Vreg 3; Lit 8L],
                LetPrim(5, LowOp(IAdd W32), [Vreg 2; Lit 1L],
                    LetPrim(6, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 5],
                        LetPrim(7, LowOp(IAnd W64), [Vreg 6; Lit 0xFFFFL],
                            LetPrim(8, LowOp(IOr W16), [Vreg 4; Vreg 7],
                                rest)))))))

let private testFSharpByteArrayU16LaneFold () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u16Get = LowBuiltin "fsharp_byte_array_get_u16_be_unchecked"
    let optimized, stats = optimize (byteArrayU16LaneBody (Return(Vreg 8)))
    expect
        "LowIR folds adjacent unchecked F# byte-array reads into a u16 BE lane read"
        (stats.ByteArrayLaneReadsFolded = 1L
         && countPrim u8Get optimized = 0
         && countPrim u16Get optimized = 1
         && countPrim (LowOp(IOr W16)) optimized = 0
         && countPrim (LowOp(IShl W16)) optimized = 0)

let private testFSharpByteArrayU16LaneFoldKeepsLiveIntermediate () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u16Get = LowBuiltin "fsharp_byte_array_get_u16_be_unchecked"
    let body =
        byteArrayU16LaneBody (
            LetPrim(9, LowOp(IAdd W64), [Vreg 8; Vreg 6],
                Return(Vreg 9)))
    let optimized, stats = optimize body
    expect
        "LowIR does not fold byte-array u16 lanes when a byte temp remains live"
        (stats.ByteArrayLaneReadsFolded = 0L
         && countPrim u8Get optimized = 2
         && countPrim u16Get optimized = 0
         && countPrim (LowOp(IOr W16)) optimized = 1)

let private testFSharpByteArrayU16LaneFoldOptOut () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u16Get = LowBuiltin "fsharp_byte_array_get_u16_be_unchecked"
    let optimized, stats =
        withEnv "JS_LOWIR_OPT_BYTE_ARRAY_LANES" "0" (fun () ->
            optimize (byteArrayU16LaneBody (Return(Vreg 8))))
    expect
        "LowIR byte-array lane folding has an opt-out"
        (stats.ByteArrayLaneReadsFolded = 0L
         && countPrim u8Get optimized = 2
         && countPrim u16Get optimized = 0
         && countPrim (LowOp(IOr W16)) optimized = 1)

let private byteArrayU32LaneBodyWithMask mask rest =
    LetPrim(1, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 2],
        LetPrim(3, LowOp(IAnd W64), [Vreg 1; Lit mask],
            LetPrim(4, LowOp(IShl W32), [Vreg 3; Lit 24L],
                LetPrim(5, LowOp(IAdd W32), [Vreg 2; Lit 1L],
                    LetPrim(6, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 5],
                        LetPrim(7, LowOp(IAnd W64), [Vreg 6; Lit mask],
                            LetPrim(8, LowOp(IShl W32), [Vreg 7; Lit 16L],
                                LetPrim(9, LowOp(IOr W32), [Vreg 4; Vreg 8],
                                    LetPrim(10, LowOp(IAdd W32), [Vreg 2; Lit 2L],
                                        LetPrim(11, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 10],
                                            LetPrim(12, LowOp(IAnd W64), [Vreg 11; Lit mask],
                                                LetPrim(13, LowOp(IShl W32), [Vreg 12; Lit 8L],
                                                    LetPrim(14, LowOp(IOr W32), [Vreg 9; Vreg 13],
                                                        LetPrim(15, LowOp(IAdd W32), [Vreg 2; Lit 3L],
                                                            LetPrim(16, LowBuiltin "fsharp_byte_array_get_u8_unchecked", [Vreg 0; Vreg 15],
                                                                LetPrim(17, LowOp(IAnd W64), [Vreg 16; Lit mask],
                                                                    LetPrim(18, LowOp(IOr W32), [Vreg 14; Vreg 17],
                                                                        rest)))))))))))))))))

let private byteArrayU32LaneBody rest =
    byteArrayU32LaneBodyWithMask 0xFFL rest

let private testFSharpByteArrayU32LaneFold () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u32Get = LowBuiltin "fsharp_byte_array_get_u32_be_unchecked"
    let optimized, stats = optimize (byteArrayU32LaneBody (Return(Vreg 18)))
    expect
        "LowIR folds adjacent unchecked F# byte-array reads into a u32 BE lane read"
        (stats.ByteArrayLaneReadsFolded = 1L
         && countPrim u8Get optimized = 0
         && countPrim u32Get optimized = 1
         && countPrim (LowOp(IOr W32)) optimized = 0
         && countPrim (LowOp(IShl W32)) optimized = 0)

let private testFSharpByteArrayU32LaneFoldFullUintMask () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u32Get = LowBuiltin "fsharp_byte_array_get_u32_be_unchecked"
    let optimized, stats = optimize (byteArrayU32LaneBodyWithMask 0xFFFFFFFFL (Return(Vreg 18)))
    expect
        "LowIR folds F# uint32 byte-array lane assembly with full unsigned-clean masks"
        (stats.ByteArrayLaneReadsFolded = 1L
         && countPrim u8Get optimized = 0
         && countPrim u32Get optimized = 1
         && countPrim (LowOp(IOr W32)) optimized = 0
         && countPrim (LowOp(IShl W32)) optimized = 0)

let private testFSharpByteArrayU32LaneFoldKeepsLiveIntermediate () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u32Get = LowBuiltin "fsharp_byte_array_get_u32_be_unchecked"
    let body =
        byteArrayU32LaneBody (
            LetPrim(19, LowOp(IAdd W64), [Vreg 18; Vreg 6],
                Return(Vreg 19)))
    let optimized, stats = optimize body
    expect
        "LowIR does not fold byte-array u32 lanes when a byte temp remains live"
        (stats.ByteArrayLaneReadsFolded = 0L
         && countPrim u8Get optimized = 4
         && countPrim u32Get optimized = 0
         && countPrim (LowOp(IOr W32)) optimized = 3)

let private testFSharpByteArrayU32LaneFoldOptOut () =
    let u8Get = LowBuiltin "fsharp_byte_array_get_u8_unchecked"
    let u32Get = LowBuiltin "fsharp_byte_array_get_u32_be_unchecked"
    let optimized, stats =
        withEnv "JS_LOWIR_OPT_BYTE_ARRAY_LANES" "0" (fun () ->
            optimize (byteArrayU32LaneBody (Return(Vreg 18))))
    expect
        "LowIR byte-array u32 lane folding respects the lane-fold opt-out"
        (stats.ByteArrayLaneReadsFolded = 0L
         && countPrim u8Get optimized = 4
         && countPrim u32Get optimized = 0
         && countPrim (LowOp(IOr W32)) optimized = 3)

let private byteArrayU16SignCleanBody rest =
    LetPrim(1, LowBuiltin "fsharp_byte_array_get_u16_be_unchecked", [Vreg 0; Vreg 2],
        LetPrim(3, LowOp(IShl W64), [Vreg 1; Lit 32L],
            LetPrim(4, LowOp(IShr W64), [Vreg 3; Lit 32L],
                rest)))

let private testSignCleanFoldUsesTypedByteRange () =
    let optimized, stats = optimize (byteArrayU16SignCleanBody (Return(Vreg 4)))
    expect
        "LowIR folds non-negative W32 sign-clean after typed byte-array u16 reads"
        (stats.SignCleansFolded = 1L
         && countPrim (LowBuiltin "fsharp_byte_array_get_u16_be_unchecked") optimized = 1
         && countPrim (LowOp(IShl W64)) optimized = 0
         && countPrim (LowOp(IShr W64)) optimized = 0)

let private testSignCleanFoldKeepsLiveShift () =
    let body =
        byteArrayU16SignCleanBody (
            LetPrim(5, LowOp(IAdd W64), [Vreg 3; Vreg 4],
                Return(Vreg 5)))
    let optimized, stats = optimize body
    expect
        "LowIR keeps sign-clean shift when the shifted temp remains live"
        (stats.SignCleansFolded = 0L
         && countPrim (LowOp(IShl W64)) optimized = 1
         && countPrim (LowOp(IShr W64)) optimized = 1)

let private testSignCleanFoldOptOut () =
    let optimized, stats =
        withEnv "JS_LOWIR_OPT_SIGN_CLEAN" "0" (fun () ->
            optimize (byteArrayU16SignCleanBody (Return(Vreg 4))))
    expect
        "LowIR sign-clean folding has an opt-out"
        (stats.SignCleansFolded = 0L
         && countPrim (LowOp(IShl W64)) optimized = 1
         && countPrim (LowOp(IShr W64)) optimized = 1)

let private testFSharpArrayKnownLengthReadTightenedFromRangeProof () =
    let knownLengthGet = LowBuiltin "fsharp_array_get_index_raw_known_length"
    let uncheckedGet = LowBuiltin "fsharp_array_get_index_raw_unchecked"
    let body =
        LetFSharpPackedAggregate(
            0,
            "fsharp_array_new:gc=0",
            [Lit 11L; Lit 20L],
            LetAtom(2, Lit 7L,
                LetPrim(3, LowOp(IRem W32), [Vreg 2; Lit 2L],
                    LetPrim(4, knownLengthGet, [Vreg 0; Vreg 3; Lit 2L],
                        Return(Vreg 4)))))

    let optimized, stats = optimize body
    expect
        "LowIR tightens range-proven known-length F# array reads to unchecked reads"
        (stats.FSharpArrayReadsUnchecked = 1L
         && countPrim knownLengthGet optimized = 0
         && countPrim uncheckedGet optimized <= 1)

let private fsharpByteArrayIndexLoopBody fieldGet =
    let init =
        LetAtom(4, Lit 0L,
            LetAtom(5, Lit 0L,
                Goto "join"))
    let backedge =
        LetAtom(4, Vreg 11,
            LetAtom(5, Vreg 12,
                Goto "join"))
    let thenBody =
        LetPrim(7, LowBuiltin "fsharp_array_len_smi", [Vreg 1],
            LetPrim(8, LowOp(IShr W64), [Vreg 7; Lit 3L],
                LetPrim(9, LowOp(IRem W32), [Vreg 5; Vreg 8],
                    LetPrim(10, fieldGet, [Vreg 1; Vreg 9],
                        LetPrim(11, LowOp(IAdd W64), [Vreg 4; Vreg 10],
                            LetPrim(12, LowOp(IAdd W32), [Vreg 5; Lit 1L],
                                backedge))))))
    let joinBody =
        LetPrim(6, LowOp(ICmp(W32, Lt)), [Vreg 5; Vreg 0],
            CaseRawBool(Vreg 6, thenBody, Return(Vreg 4)))
    LetFSharpPackedAggregate(
        1,
        "fsharp_array_new:gc=0",
        [Lit 18L; Lit 52L; Lit 254L; Lit 220L; Lit 110L; Lit 97L; Lit 109L; Lit 101L],
        MultiLabel [
            "__body", [], init
            "join", [4; 5], joinBody
        ])

let private testFSharpArrayUncheckedReadFromInductionRangeProof () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let knownLengthGet = LowBuiltin "fsharp_array_get_index_raw_known_length"
    let uncheckedGet = LowBuiltin "fsharp_array_get_index_raw_unchecked"
    let body = fsharpByteArrayIndexLoopBody fieldGet

    let optimized, stats = optimize body
    expect
        "LowIR rewrites induction-range fresh F# array reads to unchecked reads"
        (stats.FSharpArrayReadsUnchecked = 1L
         && stats.FSharpArrayReadsKnownLength = 0L
         && countPrim fieldGet optimized = 0
         && countPrim knownLengthGet optimized = 0
         && countPrim uncheckedGet optimized = 1)

let private testFSharpArrayUncheckedReadFromFunctionInductionRangeProof () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let knownLengthGet = LowBuiltin "fsharp_array_get_index_raw_known_length"
    let uncheckedGet = LowBuiltin "fsharp_array_get_index_raw_unchecked"
    let program =
        { Functions =
            [ { Name = "byteLoop"
                Params = 1
                ThisParam = false
                EnvParam = false
                DirectCallAbi = true
                Body = fsharpByteArrayIndexLoopBody fieldGet } ]
          Main = Call(10, "byteLoop", [Lit 100L], Return(Vreg 10)) }

    let optimized, stats =
        withEnv "JS_LOWIR_OPT_CSE" "1" (fun () ->
            optimizeProgramWithStats program)
    let optimizedBody =
        (optimized.Functions |> List.find (fun f -> f.Name = "byteLoop")).Body
    expect
        "LowIR tightens function-loop F# array reads after induction range proof"
        (stats.FSharpArrayReadsUnchecked >= 1L
         && countPrim fieldGet optimizedBody = 0
         && countPrim knownLengthGet optimizedBody = 0
         && countPrim uncheckedGet optimizedBody = 1)

let private testFSharpArrayUncheckedReadFromSignExtendedInductionRangeProof () =
    let fieldGet = LowBuiltin "fsharp_array_get_index_raw"
    let knownLengthGet = LowBuiltin "fsharp_array_get_index_raw_known_length"
    let uncheckedGet = LowBuiltin "fsharp_array_get_index_raw_unchecked"
    let init =
        LetAtom(4, Lit 0L,
            LetAtom(5, Lit 0L,
                Goto "join"))
    let backedge =
        LetAtom(4, Vreg 15,
            LetAtom(5, Vreg 16,
                Goto "join"))
    let thenBody =
        LetPrim(7, LowOp(IRem W32), [Vreg 5; Lit 8L],
            LetPrim(8, fieldGet, [Vreg 1; Vreg 7],
                LetPrim(9, LowOp(IAdd W64), [Vreg 4; Vreg 8],
                    LetPrim(10, LowOp(IShl W64), [Vreg 5; Lit 32L],
                        LetPrim(11, LowOp(IShr W64), [Vreg 10; Lit 32L],
                            LetPrim(12, LowOp(IShl W64), [Vreg 11; Lit 32L],
                                LetPrim(13, LowOp(IShr W64), [Vreg 12; Lit 32L],
                                    LetPrim(14, LowOp(IMul W64), [Vreg 13; Lit 3L],
                                        LetPrim(15, LowOp(IAdd W64), [Vreg 9; Vreg 14],
                                            LetPrim(16, LowOp(IAdd W32), [Vreg 5; Lit 1L],
                                                backedge))))))))))
    let joinBody =
        LetPrim(6, LowOp(ICmp(W32, Lt)), [Vreg 5; Vreg 0],
            CaseRawBool(Vreg 6, thenBody, Return(Vreg 4)))
    let body =
        LetFSharpPackedAggregate(
            1,
            "fsharp_array_new:gc=0",
            [Lit 18L; Lit 52L; Lit 254L; Lit 220L; Lit 110L; Lit 97L; Lit 109L; Lit 101L],
            MultiLabel [
                "__body", [], init
                "join", [4; 5], joinBody
            ])

    let optimized, stats = optimize body
    expect
        "LowIR keeps induction ranges through sign-extension noise"
        (stats.FSharpArrayReadsUnchecked = 1L
         && stats.FSharpArrayReadsKnownLength = 0L
         && stats.SignCleansFolded = 2L
         && countPrim fieldGet optimized = 0
         && countPrim knownLengthGet optimized = 0
         && countPrim uncheckedGet optimized = 1
         && countPrim (LowOp(IShl W64)) optimized = 0
         && countPrim (LowOp(IShr W64)) optimized = 0)

let private testSignedPowerOfTwoRemainderUsesMaskAfterInductionRangeProof () =
    let init =
        LetAtom(4, Lit 0L,
            LetAtom(5, Lit 0L,
                Goto "join"))
    let backedge =
        LetAtom(4, Vreg 8,
            LetAtom(5, Vreg 9,
                Goto "join"))
    let thenBody =
        LetPrim(7, LowOp(IRem W32), [Vreg 5; Lit 8L],
            LetPrim(8, LowOp(IAdd W64), [Vreg 4; Vreg 7],
                LetPrim(9, LowOp(IAdd W32), [Vreg 5; Lit 1L],
                    backedge)))
    let joinBody =
        LetPrim(6, LowOp(ICmp(W32, Lt)), [Vreg 5; Vreg 0],
            CaseRawBool(Vreg 6, thenBody, Return(Vreg 4)))
    let body =
        MultiLabel [
            "__body", [], init
            "join", [4; 5], joinBody
        ]

    let optimized, _ = optimize body
    expect
        "LowIR rewrites non-negative power-of-two signed remainder to mask"
        (countPrim (LowOp(IRem W32)) optimized = 0
         && countPrim (LowOp(IAnd W32)) optimized = 1)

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

let private smiRepackBody rest =
    LetPrim(0, LowBuiltin "fsharp_private_immutable_field_get_smi", [Vreg 10; Lit 3L],
        LetPrim(1, LowOp(IShr W64), [Vreg 0; Lit 3L],
            LetPrim(2, LowOp(IShl W64), [Vreg 1; Lit 32L],
                LetPrim(3, LowOp(IShr W64), [Vreg 2; Lit 32L],
                    LetPrim(4, LowOp(IShl W64), [Vreg 3; Lit 3L],
                        LetPrim(5, LowOp(IOr W64), [Vreg 4; Lit 1L],
                            rest))))))

let private testSmiRepackFold () =
    let optimized, stats = optimize (smiRepackBody (Return(Vreg 5)))
    expect
        "LowIR folds SMI untag/sign-clean/retag back to the tagged source"
        (stats.SmiRepacksFolded = 1L
         && countPrim (LowBuiltin "fsharp_private_immutable_field_get_smi") optimized = 1
         && countPrim (LowOp(IShr W64)) optimized = 0
         && countPrim (LowOp(IShl W64)) optimized = 0
         && countPrim (LowOp(IOr W64)) optimized = 0)

let private testSmiRepackFoldKeepsLiveIntermediate () =
    let optimized, stats = optimize (smiRepackBody (Return(Vreg 1)))
    expect
        "LowIR does not fold SMI repack when the raw intermediate is live"
        (stats.SmiRepacksFolded = 0L
         && countPrim (LowOp(IShr W64)) optimized >= 1)

let private testSmiRepackFoldOptOut () =
    let optimized, stats =
        withEnv "JS_LOWIR_OPT_SMI_REPACK" "0" (fun () ->
            optimize (smiRepackBody (Return(Vreg 5))))
    expect
        "LowIR SMI repack folding has an opt-out"
        (stats.SmiRepacksFolded = 0L
         && countPrim (LowOp(IShr W64)) optimized >= 1
         && countPrim (LowOp(IShl W64)) optimized >= 1)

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
        "LowIR removes jump-only MultiLabel blocks and promotes jump-only entries"
        (stats.JumpLabelsRemoved = 2L
         && stats.GotosRetargeted = 1L
         && countMultiLabelBlock "entry" optimized = 0
         && countMultiLabelBlock "skip" optimized = 0
         && countMultiLabelBlock "done" optimized = 1
         && countGoto "skip" optimized = 0
         && countGoto "done" optimized = 0)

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

let private testGotoArgsLoweringPreservesParallelCopy () =
    let body =
        MultiLabel [
            ("entry", [], GotoArgs("join", [Vreg 2; Vreg 1]))
            ("join", [1; 2], Return(Vreg 1))
        ]

    let lowered = lowerGotoArgsToAssignments body
    let preservesSwap =
        match tryFindMultiLabelBlock "entry" lowered with
        | Some(_, [], LetAtom(3, Vreg 2, LetAtom(4, Vreg 1, LetAtom(1, Vreg 3, LetAtom(2, Vreg 4, Goto "join"))))) ->
            true
        | _ ->
            false

    expect
        "LowIR GotoArgs lowering stages parallel copies before assigning join params"
        preservesSwap

let private testGotoArgsLoweringRejectsOutOfScopeNestedLabel () =
    let body =
        MultiLabel [
            ("outer", [], MultiLabel [
                ("inner", [1], Return(Vreg 1))
            ])
            ("bad", [], GotoArgs("inner", [Lit 7L]))
        ]

    let rejectsOutOfScopeJump =
        try
            lowerGotoArgsToAssignments body |> ignore
            false
        with ex ->
            ex.Message.Contains("inner")

    expect
        "LowIR GotoArgs lowering rejects jumps to nested labels outside lexical scope"
        rejectsOutOfScopeJump

let private testPrunedMultiLabelParamsDropGotoArgs () =
    let body =
        MultiLabel [
            ("entry", [], GotoArgs("join", [Vreg 20; Vreg 21]))
            ("join", [10; 11], Return(Vreg 10))
        ]

    let optimized, stats = optimize body
    let entryDropsDeadArg =
        match tryFindMultiLabelBlock "entry" optimized with
        | Some(_, [], GotoArgs("join", [Vreg 20])) -> true
        | _ -> false
    let joinDropsDeadParam =
        match tryFindMultiLabelBlock "join" optimized with
        | Some(_, [10], Return(Vreg 10)) -> true
        | _ -> false
    let desugarsAfterPrune =
        try
            lowerGotoArgsToAssignments optimized |> ignore
            true
        with _ ->
            false

    expect
        "LowIR MultiLabel param pruning drops matching GotoArgs edge arguments"
        (stats.MultiLabelParamsRemoved >= 1L
         && entryDropsDeadArg
         && joinDropsDeadParam
         && desugarsAfterPrune)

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

let private testBoolLabelParamSplitRewritesGotoArgsAfterPrim () =
    let cmp = LowOp(ICmp(W64, Ne))
    let body =
        MultiLabel [
            ("entry", [],
             LetPrim(1, cmp, [Vreg 20; Lit 0L], GotoArgs("join", [Vreg 1])))
            ("join", [10], CaseRawBool(Vreg 10, Return(Lit 7L), Return(Lit 9L)))
        ]

    let optimized, stats = optimize body
    let joinRemoved = tryFindMultiLabelBlock "join" optimized |> Option.isNone
    let trueBlockExists = tryFindMultiLabelBlock "join$bool_true" optimized |> Option.isSome
    let falseBlockExists = tryFindMultiLabelBlock "join$bool_false" optimized |> Option.isSome
    let desugars =
        try
            lowerGotoArgsToAssignments optimized |> ignore
            true
        with _ ->
            false

    expect
        "LowIR bool label-param splitting rewrites terminal GotoArgs after primitive selectors"
        (stats.LabelBoolParamsSpecialized = 1L
         && countGoto "join" optimized = 0
         && joinRemoved
         && trueBlockExists
         && falseBlockExists
         && desugars)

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
        | _ ->
            match optimized with
            | MultiLabel(("join$bool_false", [], _) :: _) -> true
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
    [ testLowBuiltinRewriteUsesExplicitFSharpReplacementDomain
      testLowIRRejectsSemanticBuiltinDomainMismatchBeforeNormalization
      testLinearSemanticBuiltinMismatchRejectedBeforeLowIR
      testPurePrimitiveCse
      testEffectBoundary
      testImmutableFieldAndLengthValueNumbering
      testImmutableReadValueNumberingStopsAtEffectBoundary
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
      testFSharpByteArrayUncheckedReadFromRangeProof
      testFSharpByteArrayLiteralForwardingNormalizesU8
      testFSharpByteArrayBigEndianLaneForwardingFromFreshAggregate
      testFSharpByteArrayU16LaneFold
      testFSharpByteArrayU16LaneFoldKeepsLiveIntermediate
      testFSharpByteArrayU16LaneFoldOptOut
      testFSharpByteArrayU32LaneFold
      testFSharpByteArrayU32LaneFoldFullUintMask
      testFSharpByteArrayU32LaneFoldKeepsLiveIntermediate
      testFSharpByteArrayU32LaneFoldOptOut
      testSignCleanFoldUsesTypedByteRange
      testSignCleanFoldKeepsLiveShift
      testSignCleanFoldOptOut
      testFSharpArrayKnownLengthReadTightenedFromRangeProof
      testFSharpArrayUncheckedReadFromInductionRangeProof
      testFSharpArrayUncheckedReadFromFunctionInductionRangeProof
      testFSharpArrayUncheckedReadFromSignExtendedInductionRangeProof
      testSignedPowerOfTwoRemainderUsesMaskAfterInductionRangeProof
      testRootBearingDeadFSharpAggregateIsKept
      testRootBearingFSharpArrayElementForwardingKeepsAggregate
      testFSharpAggregateFieldForwardingClearsAcrossCall
      testFSharpAggregateFieldForwardingOptOut
      testSmiFieldUpdateFold
      testSmiFieldUpdateFoldKeepsLiveIntermediate
      testSmiFieldUpdateFoldOptOut
      testSmiRepackFold
      testSmiRepackFoldKeepsLiveIntermediate
      testSmiRepackFoldOptOut
      testSingleUseOneShotLoweringDefaultsOn
      testSingleUseOneShotLoweringCanBeDisabled
      testLinearCseUncheckedStringChar
      testJumpOnlyMultiLabelCleanup
      testJumpOnlyCatchLabelIsPinned
      testConstantLabelParamSpecialized
      testGotoArgsLoweringPreservesParallelCopy
      testGotoArgsLoweringRejectsOutOfScopeNestedLabel
      testPrunedMultiLabelParamsDropGotoArgs
      testConstantLabelParamKeepsMixedIncomingValues
      testConstantLabelParamPreservesProtectedCatchLabel
      testBoolLabelParamSplitCompareSelector
      testBoolLabelParamSplitRewritesGotoArgsAfterPrim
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

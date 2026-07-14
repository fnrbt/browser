module TestCps.LinearCpsOptimizeTests

open Js.IR.Ident
open Js.IR.Linearity
open Js.IR.Types
open Js.IR.SemanticDomains

module CPS = Js.IR.CpsConvert
module HL = Js.IR.HighLang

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

let private cpsBuiltin domain name =
    CPS.CpsSemanticBuiltin(HL.semanticBuiltinRef domain name)

let private fsharpCpsBuiltin name =
    cpsBuiltin FSharpSemantics name

let private testCpsBuiltinRejectedBeforeLinearization () =
    let rejectsLegacy =
        try
            linearizePrim (CPS.CpsBuiltin "method_str_slice") |> ignore
            false
        with _ ->
            true
    let explicitPrim = linearizePrim (cpsBuiltin JavaScriptSemantics "method_str_slice")
    expect
        "linear CPS rejects legacy CPS builtins and accepts explicit semantic primitives"
        (rejectsLegacy
         && (match explicitPrim with
             | LSemanticBuiltin({ Domain = JavaScriptSemantics; Name = "method_str_slice" }) ->
                 true
             | _ ->
                 false))

let private testCpsSemanticBuiltinMismatchRejectedBeforeLinearization () =
    let mismatchRejected =
        try
            linearizePrim (CPS.CpsSemanticBuiltin({ Domain = JavaScriptSemantics; Name = "fsharp_array_len_smi" })) |> ignore
            false
        with _ ->
            true
    let validPreserved =
        match linearizePrim (CPS.CpsSemanticBuiltin({ Domain = FSharpSemantics; Name = "fsharp_array_len_smi" })) with
        | LSemanticBuiltin({ Domain = FSharpSemantics; Name = "fsharp_array_len_smi" }) -> true
        | _ -> false
    expect
        "linear CPS rejects mismatched semantic builtin domains before linearization"
        (mismatchRejected && validPreserved)

let rec private countContDef target expr =
    match expr with
    | LLetCont(name, _, _, contBody, body) ->
        (if name = target then 1 else 0) + countContDef target contBody + countContDef target body
    | LLetVal(_, _, body)
    | LLetPrim(_, _, _, body)
    | LLetDup(_, _, _, body)
    | LDrop(_, body)
    | LLetLoad(_, _, _, body)
    | LStore(_, _, _, body)
    | LLetAllocBox(_, _, body)
    | LLetLoadBox(_, _, body)
    | LStoreBox(_, _, body)
    | LLetMakeClosure(_, _, _, body)
    | LLetEnvGet(_, _, _, body)
    | LLetJsPropGet(_, _, _, body)
    | LJsPropSet(_, _, _, body)
    | LLetJsPropGetDyn(_, _, _, body)
    | LJsPropSetDyn(_, _, _, body)
    | LLetJsArrayGet(_, _, _, body)
    | LJsArraySet(_, _, _, body)
    | LLetJsNewArray(_, _, body)
    | LLetJsNewObject(_, _, body)
    | LLetFuncAddr(_, _, body)
    | LLetICGet(_, _, _, _, body)
    | LPushCatch(_, body)
    | LPopCatch body
    | LLetAwait(_, _, _, _, body)
    | LCall(_, _, _, body)
    | LCallIndirect(_, _, _, body)
    | LJsCall(_, _, _, body)
    | LJsCallIndirect(_, _, _, body)
    | LJsClosureCall(_, _, _, body)
    | LInternalClosureCall(_, _, _, body)
    | LFSharpClosureCall(_, _, _, body) ->
        countContDef target body
    | LIfJsBool(_, thn, els)
    | LIfRawBool(_, thn, els) ->
        countContDef target thn + countContDef target els
    | LTry(body, catches, catchAll) ->
        countContDef target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countContDef target handler))
        + (catchAll |> Option.map (countContDef target) |> Option.defaultValue 0)
    | LAppCont _
    | LThrow _
    | LRethrow _
    | LHalt _ ->
        0

let rec private countAppCont target expr =
    match expr with
    | LAppCont(name, _) ->
        if name = target then 1 else 0
    | LLetCont(_, _, _, contBody, body) ->
        countAppCont target contBody + countAppCont target body
    | LLetVal(_, _, body)
    | LLetPrim(_, _, _, body)
    | LLetDup(_, _, _, body)
    | LDrop(_, body)
    | LLetLoad(_, _, _, body)
    | LStore(_, _, _, body)
    | LLetAllocBox(_, _, body)
    | LLetLoadBox(_, _, body)
    | LStoreBox(_, _, body)
    | LLetMakeClosure(_, _, _, body)
    | LLetEnvGet(_, _, _, body)
    | LLetJsPropGet(_, _, _, body)
    | LJsPropSet(_, _, _, body)
    | LLetJsPropGetDyn(_, _, _, body)
    | LJsPropSetDyn(_, _, _, body)
    | LLetJsArrayGet(_, _, _, body)
    | LJsArraySet(_, _, _, body)
    | LLetJsNewArray(_, _, body)
    | LLetJsNewObject(_, _, body)
    | LLetFuncAddr(_, _, body)
    | LLetICGet(_, _, _, _, body)
    | LPushCatch(_, body)
    | LPopCatch body
    | LLetAwait(_, _, _, _, body)
    | LCall(_, _, _, body)
    | LCallIndirect(_, _, _, body)
    | LJsCall(_, _, _, body)
    | LJsCallIndirect(_, _, _, body)
    | LJsClosureCall(_, _, _, body)
    | LInternalClosureCall(_, _, _, body)
    | LFSharpClosureCall(_, _, _, body) ->
        countAppCont target body
    | LIfJsBool(_, thn, els)
    | LIfRawBool(_, thn, els) ->
        countAppCont target thn + countAppCont target els
    | LTry(body, catches, catchAll) ->
        countAppCont target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countAppCont target handler))
        + (catchAll |> Option.map (countAppCont target) |> Option.defaultValue 0)
    | LThrow _
    | LRethrow _
    | LHalt _ ->
        0

let rec private countDrop target expr =
    match expr with
    | LDrop(name, body) ->
        (if name = target then 1 else 0) + countDrop target body
    | LLetCont(_, _, _, contBody, body) ->
        countDrop target contBody + countDrop target body
    | LLetVal(_, _, body)
    | LLetPrim(_, _, _, body)
    | LLetDup(_, _, _, body)
    | LLetLoad(_, _, _, body)
    | LStore(_, _, _, body)
    | LLetAllocBox(_, _, body)
    | LLetLoadBox(_, _, body)
    | LStoreBox(_, _, body)
    | LLetMakeClosure(_, _, _, body)
    | LLetEnvGet(_, _, _, body)
    | LLetJsPropGet(_, _, _, body)
    | LJsPropSet(_, _, _, body)
    | LLetJsPropGetDyn(_, _, _, body)
    | LJsPropSetDyn(_, _, _, body)
    | LLetJsArrayGet(_, _, _, body)
    | LJsArraySet(_, _, _, body)
    | LLetJsNewArray(_, _, body)
    | LLetJsNewObject(_, _, body)
    | LLetFuncAddr(_, _, body)
    | LLetICGet(_, _, _, _, body)
    | LPushCatch(_, body)
    | LPopCatch body
    | LLetAwait(_, _, _, _, body)
    | LCall(_, _, _, body)
    | LCallIndirect(_, _, _, body)
    | LJsCall(_, _, _, body)
    | LJsCallIndirect(_, _, _, body)
    | LJsClosureCall(_, _, _, body)
    | LInternalClosureCall(_, _, _, body)
    | LFSharpClosureCall(_, _, _, body) ->
        countDrop target body
    | LIfJsBool(_, thn, els)
    | LIfRawBool(_, thn, els) ->
        countDrop target thn + countDrop target els
    | LTry(body, catches, catchAll) ->
        countDrop target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countDrop target handler))
        + (catchAll |> Option.map (countDrop target) |> Option.defaultValue 0)
    | LAppCont _
    | LThrow _
    | LRethrow _
    | LHalt _ ->
        0

let private samePrimForTest target prim =
    match lprimBuiltinName target, lprimBuiltinName prim with
    | Some targetName, Some primName -> targetName = primName
    | _ -> prim = target

let rec private countPrim target expr =
    match expr with
    | LLetPrim(_, prim, _, body) ->
        (if samePrimForTest target prim then 1 else 0) + countPrim target body
    | LLetCont(_, _, _, contBody, body) ->
        countPrim target contBody + countPrim target body
    | LLetVal(_, _, body)
    | LLetDup(_, _, _, body)
    | LDrop(_, body)
    | LLetLoad(_, _, _, body)
    | LStore(_, _, _, body)
    | LLetAllocBox(_, _, body)
    | LLetLoadBox(_, _, body)
    | LStoreBox(_, _, body)
    | LLetMakeClosure(_, _, _, body)
    | LLetEnvGet(_, _, _, body)
    | LLetJsPropGet(_, _, _, body)
    | LJsPropSet(_, _, _, body)
    | LLetJsPropGetDyn(_, _, _, body)
    | LJsPropSetDyn(_, _, _, body)
    | LLetJsArrayGet(_, _, _, body)
    | LJsArraySet(_, _, _, body)
    | LLetJsNewArray(_, _, body)
    | LLetJsNewObject(_, _, body)
    | LLetFuncAddr(_, _, body)
    | LLetICGet(_, _, _, _, body)
    | LPushCatch(_, body)
    | LPopCatch body
    | LLetAwait(_, _, _, _, body)
    | LCall(_, _, _, body)
    | LCallIndirect(_, _, _, body)
    | LJsCall(_, _, _, body)
    | LJsCallIndirect(_, _, _, body)
    | LJsClosureCall(_, _, _, body)
    | LInternalClosureCall(_, _, _, body)
    | LFSharpClosureCall(_, _, _, body) ->
        countPrim target body
    | LIfJsBool(_, thn, els)
    | LIfRawBool(_, thn, els) ->
        countPrim target thn + countPrim target els
    | LTry(body, catches, catchAll) ->
        countPrim target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countPrim target handler))
        + (catchAll |> Option.map (countPrim target) |> Option.defaultValue 0)
    | LAppCont _
    | LThrow _
    | LRethrow _
    | LHalt _ ->
        0

let private bindsConstThenHalts expected expr =
    match expr with
    | LLetVal(v, LConst n, LHalt(LVar h)) ->
        v = h && n = expected
    | LHalt(LConst n) ->
        n = expected
    | _ ->
        false

let rec private tryFindContParams target expr =
    match expr with
    | LLetCont(name, pars, _, contBody, body) ->
        if name = target then
            Some pars
        else
            tryFindContParams target contBody
            |> Option.orElseWith (fun () -> tryFindContParams target body)
    | LLetVal(_, _, body)
    | LLetPrim(_, _, _, body)
    | LLetDup(_, _, _, body)
    | LDrop(_, body)
    | LLetLoad(_, _, _, body)
    | LStore(_, _, _, body)
    | LLetAllocBox(_, _, body)
    | LLetLoadBox(_, _, body)
    | LStoreBox(_, _, body)
    | LLetMakeClosure(_, _, _, body)
    | LLetEnvGet(_, _, _, body)
    | LLetJsPropGet(_, _, _, body)
    | LJsPropSet(_, _, _, body)
    | LLetJsPropGetDyn(_, _, _, body)
    | LJsPropSetDyn(_, _, _, body)
    | LLetJsArrayGet(_, _, _, body)
    | LJsArraySet(_, _, _, body)
    | LLetJsNewArray(_, _, body)
    | LLetJsNewObject(_, _, body)
    | LLetFuncAddr(_, _, body)
    | LLetICGet(_, _, _, _, body)
    | LPushCatch(_, body)
    | LPopCatch body
    | LLetAwait(_, _, _, _, body)
    | LCall(_, _, _, body)
    | LCallIndirect(_, _, _, body)
    | LJsCall(_, _, _, body)
    | LJsCallIndirect(_, _, _, body)
    | LJsClosureCall(_, _, _, body)
    | LInternalClosureCall(_, _, _, body)
    | LFSharpClosureCall(_, _, _, body) ->
        tryFindContParams target body
    | LIfJsBool(_, thn, els)
    | LIfRawBool(_, thn, els) ->
        tryFindContParams target thn
        |> Option.orElseWith (fun () -> tryFindContParams target els)
    | LTry(body, catches, catchAll) ->
        tryFindContParams target body
        |> Option.orElseWith (fun () -> catches |> List.tryPick (fun (_, _, handler) -> tryFindContParams target handler))
        |> Option.orElseWith (fun () -> catchAll |> Option.bind (tryFindContParams target))
    | LAppCont _
    | LThrow _
    | LRethrow _
    | LHalt _ ->
        None

let private forwardedProgram aliasThrough =
    let j = ("J", 1)
    let k = ("K", 1)
    let p = ("p", 1)
    let q = ("q", 1)
    let tmp = ("tmp", 1)
    let kBody =
        if aliasThrough then
            LLetVal(tmp, LVar p, LAppCont(j, [LVar tmp]))
        else
            LAppCont(j, [LVar p])
    k,
    { Functions = []
      Main =
        LLetCont(
            j,
            [q],
            OneShot,
            LHalt(LVar q),
            LLetCont(k, [p], OneShot, kBody, LAppCont(k, [LConst 42L]))) }

let private testContinuationEtaForwarding () =
    let k, program = forwardedProgram false
    let j = ("J", 1)
    let optimized, stats = optimizeLinearContinuationsWithStats program
    expect
        "linear CPS forwards one-shot eta continuations"
        (stats.ContinuationsForwarded = 1L
         && stats.ContinuationAppsRetargeted = 1L
         && countContDef k optimized.Main = 0
         && countAppCont k optimized.Main = 0
         && countAppCont j optimized.Main = 1)

let private testContinuationEtaForwardingThroughAlias () =
    let k, program = forwardedProgram true
    let j = ("J", 1)
    let optimized, stats = optimizeLinearContinuationsWithStats program
    expect
        "linear CPS forwards eta continuations through let aliases"
        (stats.ContinuationsForwarded = 1L
         && countContDef k optimized.Main = 0
         && countAppCont j optimized.Main = 1)

let private testCatchHandlerContinuationsArePreserved () =
    let j = ("J", 2)
    let k = ("K", 2)
    let p = ("p", 2)
    let q = ("q", 2)
    let program =
        { Functions = []
          Main =
            LLetCont(
                j,
                [q],
                OneShot,
                LHalt(LVar q),
                LPushCatch(
                    k,
                    LLetCont(k, [p], OneShot, LAppCont(j, [LVar p]), LAppCont(k, [LConst 7L])))) }
    let optimized, stats = optimizeLinearContinuationsWithStats program
    expect
        "linear CPS preserves push_catch handler continuations"
        (stats.ContinuationsForwarded = 0L && countContDef k optimized.Main = 1 && countAppCont k optimized.Main = 1)

let private testAddressTakenContinuationIsPreserved () =
    let k = ("K", 23)
    let p = ("p", 23)
    let addr = ("addr", 23)
    let program =
        { Functions = []
          Main =
            LLetCont(
                k,
                [p],
                OneShot,
                LHalt(LVar p),
                LLetFuncAddr(addr, k, LHalt(LVar addr))) }
    let optimized, stats = optimizeLinearContinuationsWithStats program
    expect
        "linear CPS preserves address-taken continuations"
        (stats.ContinuationsRemoved = 0L && countContDef k optimized.Main = 1)

let private testContinuationShrinkOptOut () =
    let k, program = forwardedProgram false
    let optimized, stats =
        withEnv "JS_LINEAR_CONT_SHRINK" "0" (fun () -> optimizeLinearContinuationsWithStats program)
    expect
        "linear CPS continuation shrinking has an opt-out"
        (stats.ContinuationsForwarded = 0L && countContDef k optimized.Main = 1)

let private testContinuationParamPruning () =
    let j = ("J", 20)
    let k = ("K", 20)
    let used = ("used", 20)
    let dead = ("dead", 20)
    let x = ("x", 20)
    let y = ("y", 20)
    let sum = ("sum", 20)
    let program =
        { Functions = []
          Main =
            LLetCont(
                j,
                [sum],
                OneShot,
                LHalt(LVar sum),
                LLetCont(
                    k,
                    [used; dead],
                    OneShot,
                    LDrop(dead, LLetPrim(sum, LOp(IAdd W64), [LVar used; LConst 1L], LAppCont(j, [LVar sum]))),
                    LAppCont(k, [LVar x; LVar y]))) }
    let optimized, stats =
        withEnv "JS_LINEAR_CONT_PRUNE_PARAMS" "1" (fun () -> optimizeLinearContinuationsWithStats program)
    let kParams = tryFindContParams k optimized.Main |> Option.defaultValue []
    expect
        "linear CPS prunes dead continuation parameters"
        (stats.ContinuationParamsRemoved = 1L
         && stats.ContinuationArgsRemoved = 1L
         && stats.ContinuationParamDropsRemoved = 1L
         && stats.ContinuationArgDropsInserted = 1L
         && kParams = [used]
         && countDrop dead optimized.Main = 0
         && countDrop y optimized.Main = 1)

let private testContinuationParamPruningOptOut () =
    let k = ("K", 21)
    let used = ("used", 21)
    let dead = ("dead", 21)
    let x = ("x", 21)
    let y = ("y", 21)
    let program =
        { Functions = []
          Main =
            LLetCont(
                k,
                [used; dead],
                OneShot,
                LDrop(dead, LHalt(LVar used)),
                LAppCont(k, [LVar x; LVar y])) }
    let optimized, stats =
        withEnv "JS_LINEAR_CONT_PRUNE_PARAMS" "0" (fun () -> optimizeLinearContinuationsWithStats program)
    let kParams = tryFindContParams k optimized.Main |> Option.defaultValue []
    expect
        "linear CPS continuation parameter pruning has an opt-out"
        (stats.ContinuationParamsRemoved = 0L && kParams = [used; dead])

let private testCatchHandlerParamsArePreservedByPruning () =
    let k = ("K", 22)
    let dead = ("dead", 22)
    let program =
        { Functions = []
          Main =
            LPushCatch(
                k,
                LLetCont(k, [dead], OneShot, LDrop(dead, LHalt(LConst 0L)), LHalt(LConst 1L))) }
    let optimized, stats =
        withEnv "JS_LINEAR_CONT_PRUNE_PARAMS" "1" (fun () -> optimizeLinearContinuationsWithStats program)
    let kParams = tryFindContParams k optimized.Main |> Option.defaultValue []
    expect
        "linear CPS preserves catch handler parameters during pruning"
        (stats.ContinuationParamsRemoved = 0L && kParams = [dead] && countDrop dead optimized.Main = 1)

let private testPredicateCompareSinksAcrossLetContDefinition () =
    let x = ("x", 3)
    let c = ("cmp", 3)
    let k = ("K", 3)
    let cmp = LOp(ICmp(W64, Eq))
    let program =
        { Functions = []
          Main =
            LLetVal(
                x,
                LConst 9L,
                LLetPrim(
                    c,
                    cmp,
                    [LVar x; LConst 9L],
                    LLetCont(
                        k,
                        [],
                        OneShot,
                        LHalt(LConst 3L),
                        LIfRawBool(LVar c, LHalt(LConst 1L), LHalt(LConst 0L))))) }

    let optimized, stats =
        withEnv "JS_LINEAR_PRED_BRANCH" "1" (fun () -> optimizeLinearPredicateBranchesWithStats program)
    let sunkShape =
        match optimized.Main with
        | LLetVal(
            _,
            _,
            LLetCont(
                cont,
                [],
                OneShot,
                LHalt(LConst 3L),
                LLetPrim(cond, prim, [LVar arg; LConst 9L], LIfRawBool(LVar condUse, _, _)))) ->
            cont = k && cond = c && condUse = c && prim = cmp && arg = x
        | _ ->
            false

    expect
        "linear CPS sinks compare predicates across letcont definitions"
        (stats.CompareBranchesSunk = 1L && sunkShape)

let private testPredicateCompareDoesNotCrossEffectfulPrim () =
    let c = ("cmp", 4)
    let effect = ("effect", 4)
    let cmp = LOp(ICmp(W64, Eq))
    let program =
        { Functions = []
          Main =
            LLetPrim(
                c,
                cmp,
                [LConst 4L; LConst 4L],
                LLetPrim(
                    effect,
                    LBuiltin "store_exn_value",
                    [LConst 4L],
                    LIfRawBool(LVar c, LHalt(LConst 1L), LHalt(LConst 0L)))) }

    let optimized, stats =
        withEnv "JS_LINEAR_PRED_BRANCH" "1" (fun () -> optimizeLinearPredicateBranchesWithStats program)
    let keptShape =
        match optimized.Main with
        | LLetPrim(cond, prim, _, LLetPrim(effectVar, effectPrim, _, LIfRawBool(LVar condUse, _, _))) ->
            cond = c
            && condUse = c
            && prim = cmp
            && effectVar = effect
            && lprimBuiltinName effectPrim = Some "store_exn_value"
        | _ ->
            false

    expect
        "linear CPS predicate sinking does not cross effectful primitives"
        (stats.CompareBranchesSunk = 0L && keptShape)

let private testFieldForwardingPreservesFactsAcrossUncheckedStringRead () =
    let obj = ("obj", 5)
    let text = ("text", 5)
    let first = ("first", 5)
    let len = ("len", 5)
    let second = ("second", 5)
    let sum = ("sum", 5)
    let getPrim = LBuiltin "fsharp_private_field_get_smi_unchecked"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetVal(
                obj,
                CPS.CpsConst 100L,
                CPS.CpsLetVal(
                    text,
                    CPS.CpsConst 200L,
                    CPS.CpsLetPrim(
                        first,
                        fsharpCpsBuiltin "fsharp_private_field_get_smi_unchecked",
                        [CPS.CpsVar obj; CPS.CpsConst 1L],
                        CPS.CpsLetPrim(
                            len,
                            fsharpCpsBuiltin "fsharp_string_length_unchecked_value",
                            [CPS.CpsVar text],
                            CPS.CpsLetPrim(
                                second,
                                fsharpCpsBuiltin "fsharp_private_field_get_smi_unchecked",
                                [CPS.CpsVar obj; CPS.CpsConst 1L],
                                CPS.CpsLetPrim(
                                    sum,
                                    CPS.CpsOp(IAdd W64),
                                    [CPS.CpsVar first; CPS.CpsVar second],
                                    CPS.CpsHalt(CPS.CpsVar sum))))))) }
    let optimized =
        withEnv "JS_LINEAR_FIELD_FORWARD" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS field forwarding preserves facts across unchecked string reads"
        (countPrim getPrim optimized.Main = 1)

let private testFreshFSharpArrayProjectionForwards () =
    let arr = ("arr", 7)
    let value = ("value", 7)
    let getPrim = LBuiltin "fsharp_array_get_index"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                arr,
                fsharpCpsBuiltin "fsharp_array_new:gc=0",
                [CPS.CpsConst 11L; CPS.CpsConst 22L],
                CPS.CpsLetPrim(
                    value,
                    fsharpCpsBuiltin "fsharp_array_get_index",
                    [CPS.CpsVar arr; CPS.CpsConst 1L],
                    CPS.CpsHalt(CPS.CpsVar value))) }
    let optimized =
        withEnv "JS_LINEAR_FSHARP_AGG" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS forwards fresh F# array element reads"
        (countPrim (LBuiltin "fsharp_array_new:gc=0") optimized.Main = 0
         && countPrim getPrim optimized.Main = 0
         && bindsConstThenHalts 22L optimized.Main)

let private testFreshFSharpArrayKnownLengthProjectionForwards () =
    let arr = ("arr", 11)
    let value = ("value", 11)
    let getPrim = LBuiltin "fsharp_array_get_index_raw_known_length"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                arr,
                fsharpCpsBuiltin "fsharp_array_new:gc=0",
                [CPS.CpsConst 11L; CPS.CpsConst 22L],
                CPS.CpsLetPrim(
                    value,
                    fsharpCpsBuiltin "fsharp_array_get_index_raw_known_length",
                    [CPS.CpsVar arr; CPS.CpsConst 1L; CPS.CpsConst 2L],
                    CPS.CpsHalt(CPS.CpsVar value))) }
    let optimized =
        withEnv "JS_LINEAR_FSHARP_AGG" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS forwards fresh F# known-length array element reads"
        (countPrim (LBuiltin "fsharp_array_new:gc=0") optimized.Main = 0
         && countPrim getPrim optimized.Main = 0
         && bindsConstThenHalts 22L optimized.Main)

let private testFreshFSharpArrayLengthForwards () =
    let arr = ("arr", 8)
    let len = ("len", 8)
    let lenPrim = LBuiltin "fsharp_array_len_smi"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                arr,
                fsharpCpsBuiltin "fsharp_array_new:gc=0",
                [CPS.CpsConst 11L; CPS.CpsConst 22L],
                CPS.CpsLetPrim(
                    len,
                    fsharpCpsBuiltin "fsharp_array_len_smi",
                    [CPS.CpsVar arr],
                    CPS.CpsHalt(CPS.CpsVar len))) }
    let optimized =
        withEnv "JS_LINEAR_FSHARP_AGG" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS forwards fresh F# array length reads"
        (countPrim (LBuiltin "fsharp_array_new:gc=0") optimized.Main = 0
         && countPrim lenPrim optimized.Main = 0
         && bindsConstThenHalts 17L optimized.Main)

let private testFreshFSharpPrivateUncheckedFieldGetForwards () =
    let tuple = ("tuple", 9)
    let value = ("value", 9)
    let ctorPrim = LBuiltin "fsharp_tuple_new:gc=0"
    let getPrim = LBuiltin "fsharp_private_immutable_field_get_unchecked"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                tuple,
                fsharpCpsBuiltin "fsharp_tuple_new:gc=0",
                [CPS.CpsConst 11L; CPS.CpsConst 22L],
                CPS.CpsLetPrim(
                    value,
                    fsharpCpsBuiltin "fsharp_private_immutable_field_get_unchecked",
                    [CPS.CpsVar tuple; CPS.CpsConst 1L],
                    CPS.CpsHalt(CPS.CpsVar value))) }
    let optimized =
        withEnv "JS_LINEAR_FSHARP_AGG" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS forwards fresh F# unchecked private field reads"
        (countPrim ctorPrim optimized.Main = 0
         && countPrim getPrim optimized.Main = 0
         && bindsConstThenHalts 22L optimized.Main)

let private testFreshFSharpPrivateUnionTagForwards () =
    let union = ("union", 10)
    let tag = ("tag", 10)
    let ctorPrim = LBuiltin "fsharp_union_new:Test.Union:Case:gc=0"
    let tagPrim = LBuiltin "fsharp_private_union_tag"
    let program: CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                union,
                fsharpCpsBuiltin "fsharp_union_new:Test.Union:Case:gc=0",
                [CPS.CpsConst 33L; CPS.CpsConst 44L],
                CPS.CpsLetPrim(
                    tag,
                    fsharpCpsBuiltin "fsharp_private_union_tag",
                    [CPS.CpsVar union],
                    CPS.CpsHalt(CPS.CpsVar tag))) }
    let optimized =
        withEnv "JS_LINEAR_FSHARP_AGG" "1" (fun () -> linearizeProgram program)

    expect
        "linear CPS forwards fresh F# private union tag reads"
        (countPrim ctorPrim optimized.Main = 0
         && countPrim tagPrim optimized.Main = 0
         && bindsConstThenHalts 33L optimized.Main)

let private testLoopInvariantStringLengthHoist () =
    let k = ("K", 5)
    let text = ("text", 5)
    let i = ("i", 5)
    let len = ("len", 5)
    let cmp = ("cmp", 5)
    let next = ("next", 5)
    let program =
        { Functions = []
          Main =
            LLetCont(
                k,
                [i],
                OneShot,
                LLetPrim(
                    len,
                    LBuiltin "fsharp_string_length_unchecked_value",
                    [LVar text],
                    LLetPrim(
                        cmp,
                        LOp(ICmp(W64, Lt)),
                        [LVar i; LVar len],
                        LIfRawBool(
                            LVar cmp,
                            LLetPrim(next, LOp(IAdd W64), [LVar i; LConst 1L], LAppCont(k, [LVar next])),
                            LHalt(LVar i)))),
                LAppCont(k, [LConst 0L])) }

    let optimized, stats =
        withEnv "JS_LINEAR_LOOP_INVARIANT_HOIST" "1" (fun () ->
            optimizeLinearLoopInvariantHoistsWithStats program)

    let hoisted =
        match optimized.Main with
        | LLetPrim(len', lenPrim, [LVar text'],
            LLetCont(k', [i'], OneShot, contBody, LAppCont(kCall, [LConst 0L]))) ->
            len' = len
            && lprimBuiltinName lenPrim = Some "fsharp_string_length_unchecked_value"
            && k' = k
            && i' = i
            && kCall = k
            && countPrim (LBuiltin "fsharp_string_length_unchecked_value") contBody = 0
        | _ ->
            false

    expect
        "linear CPS hoists invariant string length out of self loop"
        (stats.StringLengthsHoisted = 1L && hoisted)

let private testLoopVariantStringLengthNotHoisted () =
    let k = ("K", 6)
    let text = ("text", 6)
    let len = ("len", 6)
    let program =
        { Functions = []
          Main =
            LLetCont(
                k,
                [text],
                OneShot,
                LLetPrim(
                    len,
                    LBuiltin "fsharp_string_length_unchecked_value",
                    [LVar text],
                    LHalt(LVar len)),
                LAppCont(k, [LConst 0L])) }

    let optimized, stats =
        withEnv "JS_LINEAR_LOOP_INVARIANT_HOIST" "1" (fun () ->
            optimizeLinearLoopInvariantHoistsWithStats program)

    let keptInCont =
        match optimized.Main with
        | LLetCont(k', [text'], OneShot, contBody, LAppCont(kCall, [LConst 0L])) ->
            k' = k
            && text' = text
            && kCall = k
            && countPrim (LBuiltin "fsharp_string_length_unchecked_value") contBody = 1
        | _ ->
            false

    expect
        "linear CPS does not hoist loop-variant string length"
        (stats.StringLengthsHoisted = 0L && keptInCont)

let runAll () =
    printfn "  Linear CPS Optimize Tests"
    [ testCpsBuiltinRejectedBeforeLinearization
      testCpsSemanticBuiltinMismatchRejectedBeforeLinearization
      testContinuationEtaForwarding
      testContinuationEtaForwardingThroughAlias
      testCatchHandlerContinuationsArePreserved
      testAddressTakenContinuationIsPreserved
      testContinuationShrinkOptOut
      testContinuationParamPruning
      testContinuationParamPruningOptOut
      testCatchHandlerParamsArePreservedByPruning
      testPredicateCompareSinksAcrossLetContDefinition
      testPredicateCompareDoesNotCrossEffectfulPrim
      testLoopInvariantStringLengthHoist
      testLoopVariantStringLengthNotHoisted
      testFreshFSharpArrayProjectionForwards
      testFreshFSharpArrayKnownLengthProjectionForwards
      testFreshFSharpArrayLengthForwards
      testFreshFSharpPrivateUncheckedFieldGetForwards
      testFreshFSharpPrivateUnionTagForwards
      testFieldForwardingPreservesFactsAcrossUncheckedStringRead ]
    |> List.sumBy (fun test -> test())

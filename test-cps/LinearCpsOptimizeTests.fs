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

let runAll () =
    printfn "  Linear CPS Optimize Tests"
    [ testCpsBuiltinRejectedBeforeLinearization
      testCpsSemanticBuiltinMismatchRejectedBeforeLinearization
      testContinuationEtaForwarding
      testContinuationEtaForwardingThroughAlias
      testCatchHandlerContinuationsArePreserved
      testAddressTakenContinuationIsPreserved
      testContinuationShrinkOptOut
      testFreshFSharpArrayProjectionForwards
      testFreshFSharpArrayKnownLengthProjectionForwards
      testFreshFSharpArrayLengthForwards
      testFreshFSharpPrivateUncheckedFieldGetForwards
      testFreshFSharpPrivateUnionTagForwards ]
    |> List.sumBy (fun test -> test())

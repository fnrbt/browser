module TestCps.HighLangOptimizeTests

open System
open Js.IR
open Js.IR.Types
open Js.IR.Ident

module HL = Js.IR.HighLang
module C = Js.IR.Core
module Cfg = Js.IR.CfgIR
module CPS = Js.IR.CpsConvert
module L = Js.IR.Linearity
module Low = Js.IR.LowIR

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private strLit s = HL.Lit(HL.LString s)
let private intLit n = HL.Lit(HL.LInt n)

let private withEnv name value f =
    let oldValue = Environment.GetEnvironmentVariable name
    try
        Environment.SetEnvironmentVariable(name, value)
        f()
    finally
        Environment.SetEnvironmentVariable(name, oldValue)

let private literalStringArgs value literal =
    value
    :: intLit (int64 (String.length literal))
    :: (literal |> Seq.map (fun ch -> intLit (int64 (int ch))) |> Seq.toList)

let rec private containsBuiltin name expr =
    let many xs = xs |> List.exists (containsBuiltin name)
    match expr with
    | HL.SemanticBuiltin(builtin, args) -> builtin.Name = name || many args
    | HL.Lit _ | HL.Var _ | HL.Continue _ | HL.Rethrow _ -> false
    | HL.Let(_, value, body) -> containsBuiltin name value || containsBuiltin name body
    | HL.Set(_, value) -> containsBuiltin name value
    | HL.LetRec(bindings, body) ->
        containsBuiltin name body || (bindings |> List.exists (fun (_, _, _, body) -> containsBuiltin name body))
    | HL.Lambda(_, _, body) -> containsBuiltin name body
    | HL.Seq(a, b) -> containsBuiltin name a || containsBuiltin name b
    | HL.IfJsBool(c, t, e)
    | HL.IfFSharpBool(c, t, e)
    | HL.IfRawBool(c, t, e)
    | HL.IfJsTruthy(c, t, e) -> containsBuiltin name c || containsBuiltin name t || containsBuiltin name e
    | HL.Block body | HL.Loop body -> containsBuiltin name body
    | HL.Break(_, values) | HL.Return values -> many values
    | HL.Op(_, args)
    | HL.FSharpOp(_, args)
    | HL.JsOp(_, args)
    | HL.Intrinsic(_, args) -> many args
    | HL.FSharpFieldGet(_, receiver, slot) -> containsBuiltin name receiver || containsBuiltin name slot
    | HL.FSharpFieldSet(_, receiver, slot, value) ->
        containsBuiltin name receiver || containsBuiltin name slot || containsBuiltin name value
    | HL.RuntimeCall(func, args)
    | HL.JsCall(func, args)
    | HL.FSharpCall(func, args)
    | HL.WasmCall(func, args) -> containsBuiltin name func || many args
    | HL.Load(_, ptr) -> containsBuiltin name ptr
    | HL.Store(_, ptr, value) -> containsBuiltin name ptr || containsBuiltin name value
    | HL.JsPropGet(obj, _) -> containsBuiltin name obj
    | HL.JsPropSet(obj, _, value) -> containsBuiltin name obj || containsBuiltin name value
    | HL.JsPropGetDyn(obj, key)
    | HL.JsArrayGet(obj, key) -> containsBuiltin name obj || containsBuiltin name key
    | HL.JsPropSetDyn(obj, key, value)
    | HL.JsArraySet(obj, key, value) -> containsBuiltin name obj || containsBuiltin name key || containsBuiltin name value
    | HL.JsNewArray elems -> many elems
    | HL.JsNewObject props -> props |> List.exists (snd >> containsBuiltin name)
    | HL.Throw(_, payload) -> many payload
    | HL.Try(body, catches, catchAll) ->
        containsBuiltin name body
        || (catches |> List.exists (fun (_, _, handler) -> containsBuiltin name handler))
        || (catchAll |> Option.exists (containsBuiltin name))
    | HL.ICGet(obj, _, _) -> containsBuiltin name obj
    | HL.Await(promise, _) -> containsBuiltin name promise
    | HL.Yield(value, _) -> containsBuiltin name value

let private testShortCircuitAndWhileCondition () =
    let a = src "a"
    let b = src "b"
    let x = src "x"
    let loopStep = HL.Set(x, HL.Op(IAdd W64, [HL.Var x; HL.lit 1L]))
    let loop =
        HL.Loop(
            HL.IfRawBool(
                HL.IfRawBool(HL.Var a, HL.Var b, HL.lit 0L),
                HL.Seq(loopStep, HL.Continue 0),
                HL.Break(0, [])))

    match HighLangOptimize.optimizeExpr loop with
    | HL.Loop(
        HL.IfRawBool(
            HL.Var a',
            HL.IfRawBool(
                HL.Var b',
                HL.Seq(HL.Set(x', _), HL.Continue 0),
                HL.Break(0, [])),
            HL.Break(0, []))) ->
        expect
            "while (a && b) lowers to nested branch control"
            (a' = a && b' = b && x' = x)
    | other ->
        printfn "  FAIL: while (a && b) lowers to nested branch control"
        printfn "    got: %A" other
        1

let private testShortCircuitAndPreservesFSharpConditionSemantics () =
    let a = src "a"
    let b = src "b"
    let x = src "x"
    let loopStep = HL.Set(x, HL.Op(IAdd W64, [HL.Var x; HL.lit 1L]))
    let loop =
        HL.Loop(
            HL.IfRawBool(
                HL.IfFSharpBool(HL.Var a, HL.Var b, HL.lit 0L),
                HL.Seq(loopStep, HL.Continue 0),
                HL.Break(0, [])))

    match HighLangOptimize.optimizeExpr loop with
    | HL.Loop(
        HL.IfFSharpBool(
            HL.Var a',
            HL.IfFSharpBool(
                HL.Var b',
                HL.Seq(HL.Set(x', _), HL.Continue 0),
                HL.Break(0, [])),
            HL.Break(0, []))) ->
        expect
            "short-circuit loop compaction preserves F# bool branch semantics"
            (a' = a && b' = b && x' = x)
    | other ->
        printfn "  FAIL: short-circuit loop compaction preserves F# bool branch semantics"
        printfn "    got: %A" other
        1

let private testLowercaseLiteralTestRewrite () =
    let input = src "input"
    let lower = src "lower"
    let semantic domain name args =
        HL.SemanticBuiltin({ Domain = domain; Name = name }, args)
    let makeExpr domain lowerBuiltin trimBuiltin =
        HL.Let(
            [lower],
            semantic domain lowerBuiltin [semantic domain trimBuiltin [HL.Var input]],
            HL.IfRawBool(
                semantic HL.FSharpSemantics "fsharp_string_starts_with_lit" (literalStringArgs (HL.Var lower) "rgb("),
                intLit 1L,
                intLit 0L))

    let oldGate = System.Environment.GetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS")
    System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", "1")
    let optimizedJs =
        try
            HighLangOptimize.optimizeExpr (makeExpr HL.JavaScriptSemantics "method_str_toLowerCase" "method_str_trim")
        finally
            System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", oldGate)
    System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", "1")
    let optimizedFSharp =
        try
            HighLangOptimize.optimizeExpr (makeExpr HL.FSharpSemantics "fsharp_string_to_lower" "fsharp_string_trim")
        finally
            System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", oldGate)
    expect
        "lowercase temp feeding literal prefix test avoids ToLower only within F# string semantics"
        (not (containsBuiltin "fsharp_string_starts_with_lower_lit" optimizedJs)
         && containsBuiltin "method_str_trim" optimizedJs
         && containsBuiltin "method_str_toLowerCase" optimizedJs
         && containsBuiltin "fsharp_string_starts_with_lower_lit" optimizedFSharp
         && containsBuiltin "fsharp_string_trim" optimizedFSharp
         && not (containsBuiltin "fsharp_string_to_lower" optimizedFSharp))

let private testIntegerIfFoldKeepsSemanticsBounded () =
    let taggedFalse =
        HighLangOptimize.optimizeExpr (HL.IfJsBool(intLit Tag.False, intLit 10L, intLit 20L))
    let taggedTrue =
        HighLangOptimize.optimizeExpr (HL.IfJsBool(intLit Tag.True, intLit 10L, intLit 20L))
    let rawFalse =
        HighLangOptimize.optimizeExpr (HL.IfJsBool(intLit 0L, intLit 10L, intLit 20L))
    let rawTrue =
        HighLangOptimize.optimizeExpr (HL.IfJsBool(intLit 1L, intLit 10L, intLit 20L))

    let ok =
        taggedFalse = intLit 20L
        && taggedTrue = intLit 10L
        && rawFalse = HL.IfJsBool(intLit 0L, intLit 10L, intLit 20L)
        && rawTrue = HL.IfJsBool(intLit 1L, intLit 10L, intLit 20L)

    expect
        "JS-bool If folding is limited to tagged JS booleans"
        ok

let private testExplicitConditionFormsFoldOnlyCanonicalRawBoolLiterals () =
    let rawFalse =
        HighLangOptimize.optimizeExpr (HL.IfRawBool(intLit 0L, intLit 10L, intLit 20L))
    let rawTrue =
        HighLangOptimize.optimizeExpr (HL.IfRawBool(intLit 1L, intLit 10L, intLit 20L))
    let rawTaggedJsFalse =
        HighLangOptimize.optimizeExpr (HL.IfRawBool(intLit 4L, intLit 10L, intLit 20L))
    let jsTruthyTaggedFalse =
        HighLangOptimize.optimizeExpr (HL.IfJsTruthy(intLit 4L, intLit 10L, intLit 20L))

    expect
        "explicit HighLang condition forms fold only their canonical literals"
        (rawFalse = intLit 20L
         && rawTrue = intLit 10L
         && rawTaggedJsFalse = HL.IfRawBool(intLit 4L, intLit 10L, intLit 20L)
         && jsTruthyTaggedFalse = intLit 20L)

let private testWhileHelpersRequireExplicitConditionSemantics () =
    let idx = src "idx"
    let len = src "len"
    let body = HL.Set(idx, HL.Op(IAdd W64, [HL.Var idx; intLit 8L]))
    let jsBoolCond = HL.JsOp(JsLt, [HL.Var idx; HL.Var len])
    let rawCond = HL.Op(ICmp(W64, Lt), [HL.Var idx; HL.Var len])
    let fsharpCond = HL.FSharpOp(HL.FSharpIntCompare(W32, false, Lt), [HL.Var idx; HL.Var len])
    let jsBoolLoop = HL.jsBoolValueWhileLoop jsBoolCond body
    let jsTruthyLoop = HL.jsTruthyWhileLoop (HL.Var idx) body
    let rawLoop = HL.rawBoolWhileLoop rawCond body
    let fsharpLoop = HL.fsharpBoolWhileLoop fsharpCond body
    let coreJsBool =
        Js.IR.HLToCore.convert { HL.Module.Main = jsBoolLoop }
    let coreJsTruthy =
        Js.IR.HLToCore.convert { HL.Module.Main = jsTruthyLoop }
    let coreRaw =
        Js.IR.HLToCore.convert { HL.Module.Main = rawLoop }
    let rec coreTermContainsSemanticBuiltin domain name term =
        let rec exprContains expr =
            match expr with
            | C.ESemanticBuiltin({ Domain = domain'; Name = name' }, args) ->
                (domain' = domain && name' = name) || List.exists exprContains args
            | C.EPrim(_, args)
            | C.EJsPrim(_, args)
            | C.EBuiltin(_, args)
            | C.EIntrinsic(_, args)
            | C.ECall(_, args)
            | C.ERuntimeCall(_, args)
            | C.EJsCall(_, args)
            | C.EJsClosureCall(_, args)
            | C.EInternalClosureCall(_, args)
            | C.EFSharpClosureCall(_, args) ->
                List.exists exprContains args
            | C.ESemanticBuiltin(_, args)
            | C.EJsNewArray args ->
                List.exists exprContains args
            | C.ELoad(_, ptr)
            | C.EAllocBox ptr
            | C.ELoadBox ptr ->
                exprContains ptr
            | C.EJsPropGet(obj, _)
            | C.EICGet(obj, _, _) ->
                exprContains obj
            | C.EJsPropGetDyn(obj, key)
            | C.EJsArrayGet(obj, key) ->
                exprContains obj || exprContains key
            | C.EJsNewObject props ->
                props |> List.exists (snd >> exprContains)
            | C.EMakeClosure(_, captures) ->
                captures |> List.exists exprContains
            | C.EVar _
            | C.EFuncAddr _
            | C.ELit _
            | C.EFloat _
            | C.EString _
            | C.EBool _
            | C.ENull
            | C.EUndefined
            | C.EEnvGet _ ->
                false
        match term with
        | C.THalt expr -> exprContains expr
        | C.TSeq(stmts, rest) ->
            (stmts
             |> List.exists (function
                 | C.SLet(_, value)
                 | C.SSet(_, value)
                 | C.SDo value -> exprContains value
                 | C.SStore(_, ptr, value)
                 | C.SStoreBox(ptr, value) -> exprContains ptr || exprContains value
                 | C.SJsPropSet(obj, _, value) -> exprContains obj || exprContains value
                 | C.SJsPropSetDyn(obj, key, value)
                 | C.SJsArraySet(obj, key, value) ->
                    exprContains obj || exprContains key || exprContains value))
            || coreTermContainsSemanticBuiltin domain name rest
        | C.TSeqTerm(a, b) ->
            coreTermContainsSemanticBuiltin domain name a || coreTermContainsSemanticBuiltin domain name b
        | C.TIfJsBool(cond, thn, els)
        | C.TIfRawBool(cond, thn, els) ->
            exprContains cond
            || coreTermContainsSemanticBuiltin domain name thn
            || coreTermContainsSemanticBuiltin domain name els
        | C.TLetRec(functions, body) ->
            coreTermContainsSemanticBuiltin domain name body
            || (functions
                |> List.exists (fun functionDef ->
                    coreTermContainsSemanticBuiltin domain name functionDef.Body))
        | C.TBlock body
        | C.TLoop body ->
            coreTermContainsSemanticBuiltin domain name body
        | C.TBreak(_, values)
        | C.TContinue(_, values)
        | C.TReturn values ->
            values |> List.exists exprContains
        | C.TThrow(_, values) ->
            values |> List.exists exprContains
        | C.TTry(body, _, handler) ->
            coreTermContainsSemanticBuiltin domain name body
            || coreTermContainsSemanticBuiltin domain name handler
        | C.TAwait(value, _, _, cont)
        | C.TYield(value, _, _, cont) ->
            exprContains value || coreTermContainsSemanticBuiltin domain name cont
    let jsBoolBranch =
        match coreJsBool.Main with
        | C.TLoop(C.TIfJsBool(C.EJsPrim(JsLt, _), _, _)) -> true
        | _ -> false
    let jsTruthyBranch =
        match coreJsTruthy.Main with
        | C.TLoop(C.TSeq(_, C.TIfJsBool(_, _, _))) ->
            coreTermContainsSemanticBuiltin HL.JavaScriptSemantics "js_not" coreJsTruthy.Main
        | C.TLoop(C.TIfJsBool(_, _, _)) ->
            coreTermContainsSemanticBuiltin HL.JavaScriptSemantics "js_not" coreJsTruthy.Main
        | _ -> false
    let rawBranch =
        match coreRaw.Main with
        | C.TLoop(C.TIfRawBool(C.EPrim(ICmp(W64, Lt), _), _, _)) -> true
        | _ -> false
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions fsharpLoop
    let jsRejectsFSharpLoop =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions fsharpLoop
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node = "IfFSharpBool")
    expect
        "while helpers require explicit condition semantics"
        (HL.conditionSemantics (match jsBoolLoop with HL.Loop inner -> inner | other -> other) = Some HL.JsBoolValueCondition
         && HL.conditionSemantics (match jsTruthyLoop with HL.Loop inner -> inner | other -> other) = Some HL.JsTruthyCondition
         && HL.conditionSemantics (match rawLoop with HL.Loop inner -> inner | other -> other) = Some HL.RawBoolCondition
         && HL.conditionSemantics (match fsharpLoop with HL.Loop inner -> inner | other -> other) = Some HL.FSharpBoolCondition
         && jsBoolBranch
         && jsTruthyBranch
         && rawBranch
         && List.isEmpty fsharpWarnings
         && jsRejectsFSharpLoop)

let private testSemanticDomainClassifierKeepsLanguageBoundariesVisible () =
    let obj = src "obj"
    let value = src "value"
    let expr =
        HL.Seq(
            HL.JsPropGet(HL.Var obj, "slice"),
            HL.Seq(
                HL.fsharpBuiltin "fsharp_private_immutable_field_get_unchecked" [HL.Var value; intLit 0L],
                HL.Seq(
                    HL.sharedAbiBuiltin "hidden_slot_get" [HL.Var obj; intLit 1L],
                    HL.Seq(
                        HL.JsCall(HL.Var (src "jsHelper"), [HL.Var obj]),
                            HL.Seq(
                                HL.FSharpCall(HL.Var (src "sourceHelper"), [HL.Var value]),
                                HL.Seq(
                                    HL.FSharpOp(HL.FSharpIntBinary(W32, false, HL.IntAdd), [intLit 1L; intLit 2L]),
                                    HL.Seq(
                                        HL.FSharpOp(HL.FSharpIntUnary(W32, false, HL.IntNeg), [intLit 1L]),
                                        HL.Seq(
                                            HL.FSharpOp(HL.FSharpBoolUnary HL.BoolNot, [intLit 1L]),
                                            HL.Seq(
                                                HL.FSharpOp(HL.FSharpIntToFloat64(W32, false), [intLit 1L]),
                                                HL.Seq(
                                                    HL.FSharpOp(HL.FSharpFloatUnary HL.FloatNeg, [intLit 1L]),
                                                    HL.Seq(
                                                        HL.FSharpOp(HL.FSharpFloatBinary HL.FloatAdd, [intLit 1L; intLit 2L]),
                                                        HL.Seq(
                                                            HL.FSharpOp(HL.FSharpFloatCompare Eq, [intLit 1L; intLit 2L]),
                                                            HL.Seq(
                                                                HL.FSharpOp(HL.FSharpFloatPredicate HL.FloatIsNaN, [intLit 1L]),
                                                                HL.Seq(
                                                                    HL.FSharpOp(HL.FSharpFloatToInt64, [intLit 1L]),
                                                                    HL.Seq(
                                                                        HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathFloor, [intLit 1L]),
                                                                        HL.Seq(
                                                                            HL.FSharpOp(HL.FSharpFloatBinaryMath HL.FloatMathPow, [intLit 1L; intLit 2L]),
                                                                            HL.Op(IAdd W64, [intLit 1L; intLit 2L])))))))))))))))))
    let domains = HL.collectSemanticDomains expr
    let throws f =
        try
            f() |> ignore
            false
        with _ ->
            true
    expect
        "HighLang semantic classifier distinguishes JS, F#, shared ABI, and machine ops"
        (HL.exprNodeSemanticDomain (HL.JsArrayGet(HL.Var obj, intLit 0L)) = HL.JavaScriptSemantics
         && HL.exprNodeSemanticDomain (HL.JsCall(HL.Var (src "helper"), [])) = HL.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "method_str_slice" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "method_str_notARealHelper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "arr_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "method_arr_notARealHelper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "array_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "math_floor" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "math_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_floor" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_trunc" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "number_to_int_raw" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "number_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fn_apply" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fn_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "promise_resolve_any" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "promise_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "regex_compile" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "regexVmRun" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "regex_linear_exec" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "allocNumber" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "toNumber" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "objDictInsert" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "objSetNamedObjectPropFront" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "shape_transition_lookup" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "json_buffer_byte" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "regex_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "obj_get_by_val" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "obj_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "objDefineNotARealHelper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "objDeleteNotARealHelper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "js_not" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "js_object_define_property" = Js.IR.SemanticDomains.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "js_not_a_real_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_to_int_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_unbox_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_box_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_from_value_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_parse_ok_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_float_to_string" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_int64_parse_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_int64_parse_radix_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_int64_parse_ok_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_int64_parse_radix_ok_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_uint64_parse_ok_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_uint64_parse_radix_ok_raw" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_array_new:gc=1" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_array_backed_pop" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_resize_array_push" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_resize_array_get_index" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_resize_array_index_of" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_resize_array_index_of_from" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_resize_array_splice" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_future_helper" = Js.IR.SemanticDomains.FSharpSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_not_registered_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_dom_get_text_content" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "hidden_slot_get" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "dom_thin_query_selector" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "dom_weak_get" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_dom_query_selector" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_host_now_ms" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_buffer_u8" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_fetch_complete_get" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_ws_send_chain" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_rtc_create_offer" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_event_u8" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_timer_run_for_get" = Js.IR.SemanticDomains.SharedAbiSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "microtask_checkpoint" = Js.IR.SemanticDomains.RuntimeSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "hidden_slot_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "dom_thin_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_dom_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_host_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_buffer_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_fetch_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_ws_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_rtc_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_event_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "browser_timer_not_real" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "unknown_scalar_helper" = Js.IR.SemanticDomains.UnknownSemantics
         && Js.IR.BuiltinMetadata.isFSharpStaticStringLookupName "fsharp_static_string_string_map_tryfind:entities"
         && Js.IR.BuiltinMetadata.isFSharpCharPredicateName "fsharp_char_is_html_attr_name_ascii"
         && Js.IR.BuiltinMetadata.tryFSharpStringCaseConversionBuiltinName "fsharp_string_to_lower" = Some Js.IR.BuiltinMetadata.StringToLower
         && Js.IR.BuiltinMetadata.tryJavaScriptStringCaseConversionBuiltinName "method_str_toLowerCase" = Some Js.IR.BuiltinMetadata.StringToLower
         && Js.IR.BuiltinMetadata.tryFSharpStringCaseConversionBuiltinName "method_str_toLowerCase" = None
         && Js.IR.BuiltinMetadata.isLinearCseBuiltinName "fsharp_string_length_unchecked_value"
         && not (Js.IR.BuiltinMetadata.isLinearCseBuiltinName "arr_get_index")
         && Js.IR.BuiltinMetadata.isLowIrCseBuiltinName "arr_get_index"
         && Js.IR.BuiltinMetadata.isLowIrCseBuiltinName "fsharp_resize_array_get_index"
         && Js.IR.BuiltinMetadata.isLowIrCseBuiltinName "fsharp_resize_array_len_smi"
         && Js.IR.BuiltinMetadata.hasOnlyDummyResult "fsharp_array_set"
         && Js.IR.BuiltinMetadata.hasOnlyDummyResult "fsharp_resize_array_push"
         && Js.IR.BuiltinMetadata.hasOnlyDummyResult "fsharp_resize_array_set"
         && Js.IR.BuiltinMetadata.hasOnlyDummyResult "fsharp_resize_array_splice"
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "str_concat" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "method_str_indexOf" 3 |> Array.toList) = [true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "method_str_padStart" 3 |> Array.toList) = [true; false; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "array_spread_append" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "arr_set" 3 |> Array.toList) = [true; false; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fn_apply" 3 |> Array.toList) = [true; true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "promise_create" 1 |> Array.toList) = [false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "promise_resolve_any" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "regex_get_source" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "regexVmRun" 8 |> Array.toList) = [false; false; false; false; false; false; false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "regex_exec_from" 3 |> Array.toList) = [true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "regex_linear_exec" 3 |> Array.toList) = [true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "allocNumber" 1 |> Array.toList) = [false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "stringEqual" 4 |> Array.toList) = [false; false; false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "json_buffer_retain_slice" 3 |> Array.toList) = [false; false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "obj_create_default" 1 |> Array.toList) = [false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "obj_get_by_val" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "obj_set_by_val" 3 |> Array.toList) = [true; true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "obj_set_prop_flags" 3 |> Array.toList) = [true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "objDefineOwnPropertyByNameFlags" 5 |> Array.toList) = [true; true; true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "js_string_not_real" 2 |> Array.toList) = [false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_string_not_real" 2 |> Array.toList) = [false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_not_real" 2 |> Array.toList) = [false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_arith" 3 |> Array.toList) = [false; true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_string_char_code_at_unchecked" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "math_floor" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "math_pow" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_pow" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_to_int_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_box_raw" 1 |> Array.toList) = [false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_from_value_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_parse_ok_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_float_to_string" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_int64_parse_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_int64_parse_radix_raw" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_int64_parse_ok_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_int64_parse_radix_ok_raw" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_uint64_parse_ok_raw" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_uint64_parse_radix_ok_raw" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_array_set" 3 |> Array.toList) = [true; false; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_array_backed_pop" 1 |> Array.toList) = [true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_resize_array_push" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_resize_array_get_index" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_resize_array_index_of" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_resize_array_index_of_from" 3 |> Array.toList) = [true; true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_resize_array_splice" 3 |> Array.toList) = [true; false; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "unknown_scalar_helper" 2 |> Array.toList) = [false; false]
         && Js.IR.BuiltinMetadata.resultRootKind "heap_ref_from_abs_ptr" = Js.IR.BuiltinMetadata.ResultIsRoot
         && Js.IR.BuiltinMetadata.resultRootKind "arr_len_smi" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_resize_array_len_smi" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_resize_array_index_of" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_resize_array_index_of_from" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_resize_array_get_index" = Js.IR.BuiltinMetadata.ResultRootUnknown
         && Js.IR.BuiltinMetadata.resultRootKind "dom_thin_query_selector" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "dom_weak_get" = Js.IR.BuiltinMetadata.ResultIsRoot
         && Js.IR.BuiltinMetadata.resultRootKind "dom_node_id" = Js.IR.BuiltinMetadata.ResultRootUnknown
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_static_string_pair_set_contains:html" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_static_string_string_map_tryfind:entities" = Js.IR.BuiltinMetadata.ResultRootUnknown
         && HL.builtinSemanticDomain "method_str_slice" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "math_floor" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "fsharp_float_floor" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "number_to_int_raw" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "fsharp_float_to_int_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_float_box_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_float_from_value_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_float_parse_ok_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_float_to_string" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_int64_parse_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_int64_parse_radix_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_int64_parse_ok_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_int64_parse_radix_ok_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_uint64_parse_ok_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_uint64_parse_radix_ok_raw" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_array_new:gc=1" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_array_backed_pop" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_resize_array_push" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_resize_array_index_of" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_resize_array_index_of_from" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_resize_array_splice" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_future_helper" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "fsharp_not_registered_helper" = HL.UnknownSemantics
         && HL.builtinSemanticDomain "NewRecord" = HL.SourceNeutralSemantics
         && HL.exprNodeSemanticDomain (HL.sourceNeutralBuiltin "NewRecord" []) = HL.SourceNeutralSemantics
         && HL.builtinSemanticDomain "fsharp_dom_get_text_content" = HL.SharedAbiSemantics
         && HL.builtinSemanticDomain "unknown_scalar_helper" = HL.UnknownSemantics
         && HL.builtinSemanticDomain "hidden_slot_get" = HL.SharedAbiSemantics
         && HL.builtinSemanticDomain "regex_compile" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "regex_match_all" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "symbol_alloc" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "invoke_accessor_getter" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "objDefineOwnPropertyByNameFlags" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "AllocPtr" = HL.RuntimeSemantics
         && HL.builtinSemanticDomain "runtime_scratch_root0" = HL.RuntimeSemantics
         && throws (fun () -> HL.fsharpBuiltin "not_name_classified" [])
         && throws (fun () -> HL.javaScriptBuiltin "fsharp_not_registered_helper" [])
         && throws (fun () -> HL.fsharpBuiltin "NewRecord" [])
         && throws (fun () -> HL.javaScriptBuiltin "NewRecord" [])
         && throws (fun () -> HL.sharedAbiBuiltin "unknown_bridge_helper" [])
         && throws (fun () -> HL.runtimeBuiltin "unknown_runtime_helper" [])
         && throws (fun () -> HL.sharedAbiBuiltin "AllocPtr" [])
         && throws (fun () -> HL.runtimeBuiltin "hidden_slot_get" [])
         && HL.exprNodeSemanticDomain (HL.sharedAbiBuiltin "hidden_slot_get" [intLit 0L; intLit 0L]) = HL.SharedAbiSemantics
             && HL.exprNodeSemanticDomain (HL.runtimeBuiltin "runtime_scratch_root0" []) = HL.RuntimeSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpCall(HL.Var (src "helper"), [])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpIntCompare(W32, false, Eq), [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpIntUnary(W32, false, HL.IntNeg), [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpIntUnary(W32, false, HL.IntAbs), [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpIntMinMax(W32, false, HL.IntMin), [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpBoolUnary HL.BoolNot, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpIntToFloat64(W32, false), [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatUnary HL.FloatNeg, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatBinary HL.FloatAdd, [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatCompare Eq, [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatPredicate HL.FloatIsInfinity, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatToInt64, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathAcos, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathRound, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathAbs, [intLit 0L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatBinaryMath HL.FloatMathAtan2, [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && HL.exprNodeSemanticDomain (HL.FSharpOp(HL.FSharpFloatBinaryMath HL.FloatMathPow, [intLit 0L; intLit 1L])) = HL.FSharpSemantics
             && Set.contains HL.JavaScriptSemantics domains
         && Set.contains HL.FSharpSemantics domains
         && Set.contains HL.SharedAbiSemantics domains
             && Set.contains HL.MachineSemantics domains)

let private testJavaScriptFrontendBuiltinRejectsWrongOrUnknownDomains () =
    let throws f =
        try
            f() |> ignore
            false
        with _ ->
            true
    let jsHelper = HL.javaScriptFrontendBuiltin "regex_compile" [strLit "x"; strLit ""]
    let sharedHelper = HL.javaScriptFrontendBuiltin "hidden_slot_get" [intLit 1L; intLit 2L]
    let sourceHelperRejected =
        throws (fun () -> HL.javaScriptFrontendBuiltin "fsharp_array_len_smi" [HL.Var(src "arr")])
    let unknownHelperRejected =
        throws (fun () -> HL.javaScriptFrontendBuiltin "unknown_scalar_helper" [])
    expect
        "JS frontend builtin constructor preserves explicit domains and rejects source/unknown helpers"
        (HL.exprNodeSemanticDomain jsHelper = HL.JavaScriptSemantics
         && HL.exprNodeSemanticDomain sharedHelper = HL.SharedAbiSemantics
         && sourceHelperRejected
         && unknownHelperRejected)

let private testFSharpFrontendBuiltinRejectsWrongOrUnknownDomains () =
    let throws f =
        try
            f() |> ignore
            false
        with _ ->
            true
    let sourceHelper = HL.fsharpFrontendBuiltin "fsharp_array_len_smi" [HL.Var(src "arr")]
    let sharedHelper = HL.fsharpFrontendBuiltin "hidden_slot_get" [intLit 1L; intLit 2L]
    let runtimeHelper = HL.fsharpFrontendBuiltin "heap_abs_from_ref" [HL.Var(src "value")]
    let javaScriptHelperRejected =
        throws (fun () -> HL.fsharpFrontendBuiltin "regex_compile" [strLit "x"; strLit ""])
    let unknownHelperRejected =
        throws (fun () -> HL.fsharpFrontendBuiltin "unknown_scalar_helper" [])
    expect
        "F# frontend builtin constructor preserves explicit domains and rejects JS/unknown helpers"
        (HL.exprNodeSemanticDomain sourceHelper = HL.FSharpSemantics
         && HL.exprNodeSemanticDomain sharedHelper = HL.SharedAbiSemantics
         && HL.exprNodeSemanticDomain runtimeHelper = HL.RuntimeSemantics
         && javaScriptHelperRejected
         && unknownHelperRejected)

let private testFSharpSemanticOpsSurviveHighLangOptimization () =
    let helper = src "helper"
    let arg = src "arg"
    let expr =
        HL.Seq(
            HL.FSharpCall(
                HL.Var helper,
                [HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" }, [HL.Var arg])]),
            HL.FSharpOp(HL.FSharpIntCompare(W32, false, Lt), [intLit 1L; intLit 2L]))
    let optimized = HighLangOptimize.optimizeExpr expr
    match optimized with
    | HL.Seq(HL.FSharpCall(HL.Var helper', [HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" }, [HL.Var arg'])]), HL.FSharpOp(HL.FSharpIntCompare(W32, false, Lt), [HL.Lit(HL.LInt 1L); HL.Lit(HL.LInt 2L)])) ->
        expect
            "F# semantic call/op nodes survive HighLang optimization with explicit semantic builtin children"
            (helper' = helper && arg' = arg)
    | other ->
        printfn "  FAIL: F# semantic call/op nodes survive HighLang optimization with explicit semantic builtin children"
        printfn "    got: %A" other
        1

let private testSemanticValidationRejectsBuiltinDomainMismatch () =
    let arr = src "arr"
    let mismatched =
        HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "fsharp_array_len_smi" }, [HL.Var arr])
    let correct =
        HL.fsharpBuiltin "fsharp_array_len_smi" [HL.Var arr]
    let mismatchWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions mismatched
    let correctWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions correct
    let hasMismatchWarning =
        mismatchWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.BuiltinSemanticDomainMismatch
            && warning.Domain = Some HL.JavaScriptSemantics)
    let requireFails =
        try
            HL.requireSemantics HL.strictFSharpSemanticValidationOptions "builtin-domain-mismatch-test" mismatched |> ignore
            false
        with _ ->
            true
    expect
        "semantic validation rejects explicit builtin domains that disagree with classification"
        (hasMismatchWarning && requireFails && List.isEmpty correctWarnings)

let private testHighLangOptimizationRejectsSemanticBuiltinDomainMismatch () =
    let input = src "input"
    let lower = src "lower"
    let oldGate = System.Environment.GetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS")
    System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", "1")
    let mismatchRejected =
        try
            HighLangOptimize.optimizeExpr
                (HL.Let(
                    [lower],
                    HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "method_str_toLowerCase" }, [HL.Var input]),
                    HL.IfRawBool(
                        HL.SemanticBuiltin(
                            { Domain = HL.JavaScriptSemantics; Name = "fsharp_string_starts_with_lit" },
                            literalStringArgs (HL.Var lower) "rgb("),
                        intLit 1L,
                        intLit 0L)))
            |> ignore
            false
        with _ ->
            true
    let optimized =
        try
            HighLangOptimize.optimizeExpr
                (HL.Let(
                    [lower],
                    HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "method_str_toLowerCase" }, [HL.Var input]),
                    HL.IfRawBool(
                        HL.SemanticBuiltin(
                            { Domain = HL.FSharpSemantics; Name = "fsharp_string_starts_with_lit" },
                            literalStringArgs (HL.Var lower) "rgb("),
                        intLit 1L,
                        intLit 0L)))
        finally
            System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", oldGate)
    match optimized with
    | HL.Let(
        [lower'],
        HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "method_str_toLowerCase" }, [HL.Var input']),
        HL.IfRawBool(
            HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_string_starts_with_lit" }, HL.Var lower'' :: _),
            _,
            _)) ->
        expect
            "HighLang optimization rejects mismatched semantic builtin domains"
            (mismatchRejected && lower' = lower && lower'' = lower && input' = input)
    | other ->
        printfn "  FAIL: HighLang optimization rejects mismatched semantic builtin domains"
        printfn "    got: %A" other
        1

let private testOptimizerCreatedBuiltinsCarryExplicitSemanticDomains () =
    let input = src "input"
    let lower = src "lower"
    let oldGate = System.Environment.GetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS")
    System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", "1")
    let optimized =
        try
            HighLangOptimize.optimizeExpr
                (HL.Let(
                    [lower],
                    HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "method_str_toLowerCase" }, [HL.Var input]),
                    HL.IfRawBool(
                        HL.SemanticBuiltin(
                            { Domain = HL.FSharpSemantics; Name = "fsharp_string_starts_with_lit" },
                            literalStringArgs (HL.Var lower) "rgb("),
                        intLit 1L,
                        intLit 0L)))
        finally
            System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", oldGate)
    match optimized with
    | HL.Let(
        [lower'],
        HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "method_str_toLowerCase" }, [HL.Var input']),
        HL.IfRawBool(
            HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_string_starts_with_lit" }, HL.Var lower'' :: _),
            _,
            _)) ->
        expect
            "optimizer does not convert JS string lower into F# lowercase literal semantics"
            (lower' = lower && input' = input && lower'' = lower)
    | other ->
        printfn "  FAIL: optimizer-created builtin replacements carry explicit semantic domains"
        printfn "    got: %A" other
        1

let private testRuntimeBuiltinRewritePreservesSemanticDomains () =
    let arg = src "arg"
    let runtimeName = "registered_runtime_helper"
    let sourceName = "fsharp_array_len_smi"
    let expr =
        HL.Seq(
            HL.SemanticBuiltin({ Domain = HL.RuntimeSemantics; Name = runtimeName }, [HL.Var arg]),
            HL.Seq(
                HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = runtimeName }, [HL.Var arg]),
                HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = sourceName }, [HL.Var arg])))
    let rewritten =
        Js.Runtime.BuiltinRegistry.rewriteBuiltinCallsPublic (Set.singleton runtimeName) expr
    match rewritten with
    | HL.Seq(
        HL.RuntimeCall(HL.Var callee, [HL.Var runtimeArg]),
        HL.Seq(
            HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = sameName' }, [HL.Var sameNameArg]),
            HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = sourceName' }, [HL.Var explicitArg]))) ->
        expect
            "runtime builtin rewrite preserves non-runtime semantic domains"
            (callee = gen runtimeName
             && runtimeArg = arg
             && sameName' = runtimeName
             && sameNameArg = arg
             && sourceName' = sourceName
             && explicitArg = arg)
    | other ->
        printfn "  FAIL: runtime builtin rewrite preserves non-runtime semantic domains"
        printfn "    got: %A" other
        1

let private testBatchBuiltinRewriteUsesExplicitRuntimeLinkBoundary () =
    let arg = src "arg"
    let helperName = "registered_runtime_helper"
    let jsHelperName = "num_to_str"
    let sourceName = "fsharp_array_len_smi"
    let expr =
        HL.Seq(
            HL.SemanticBuiltin({ Domain = HL.RuntimeSemantics; Name = helperName }, [HL.Var arg]),
            HL.Seq(
                HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = jsHelperName }, [HL.Var arg]),
                HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = sourceName }, [HL.Var arg])))
    let rewritten =
        Js.Runtime.BuiltinRegistry.rewriteBatchBuiltinReferencesPublic (Set.ofList [helperName; jsHelperName]) expr
    match rewritten with
    | HL.Seq(
        HL.RuntimeCall(HL.Var runtimeCallee, [HL.Var runtimeArg]),
        HL.Seq(
            HL.RuntimeCall(HL.Var jsCallee, [HL.Var jsArg]),
            HL.SemanticBuiltin({ Domain = HL.FSharpSemantics; Name = sourceName' }, [HL.Var sourceArg]))) ->
        expect
            "batch builtin rewrite links sibling definitions without becoming general semantic lowering"
            (runtimeCallee = gen helperName
             && runtimeArg = arg
             && jsCallee = gen jsHelperName
             && jsArg = arg
             && sourceName' = sourceName
             && sourceArg = arg)
    | other ->
        printfn "  FAIL: batch builtin rewrite links sibling definitions without becoming general semantic lowering"
        printfn "    got: %A" other
        1

let private testHighLangDoesNotInferFSharpListWrapperSemantics () =
    let wrapper = src "arrayToList"
    let arr = src "arr"
    let source = src "source"
    let len = src "len"
    let index = src "i"
    let result = src "result"
    let listValue = src "listValue"
    let cur = src "cur"
    let listLen = src "listLen"
    let inputArray = src "inputArray"
    let arrValue = HL.Var inputArray
    let arrayGet =
        HL.javaScriptBuiltin "arr_get_index" [HL.Var source; HL.Var index]
    let wrapperBody =
        HL.Let(
            [source],
            HL.Var arr,
            HL.Let(
                [len],
                HL.Op(IShr W64, [HL.javaScriptBuiltin "arr_len_smi" [HL.Var source]; intLit 3L]),
                HL.Let(
                    [index],
                    intLit 0L,
                    HL.Let(
                        [result],
                        intLit 0L,
                        HL.Seq(
                            HL.Loop(
                                HL.IfRawBool(
                                    intLit 0L,
                                    HL.Seq(
                                        HL.Set(result, HL.fsharpBuiltin "fsharp_list_cons" [arrayGet; HL.Var result]),
                                        HL.Continue 0),
                                    HL.Break(0, []))),
                            HL.Var result)))))
    let listLengthBody =
        HL.Let(
            [cur],
            HL.Var listValue,
            HL.Let(
                [listLen],
                intLit 0L,
                HL.Seq(
                    HL.Loop(
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Ne), [HL.Var cur; intLit 0L]),
                            HL.Seq(
                                HL.Seq(
                                    HL.Set(listLen, HL.Op(IAdd W64, [HL.Var listLen; intLit 1L])),
                                    HL.Set(cur, HL.javaScriptBuiltin "arr_get_index" [HL.Var cur; intLit 1L])),
                                HL.Continue 0),
                            HL.Break(0, []))),
                    HL.Var listLen)))
    let program callExpr =
        HL.LetRec(
            [wrapper, [arr], None, wrapperBody],
            HL.Let([listValue], callExpr, listLengthBody))
    let optimize expr =
        withEnv "JS_HL_INLINE_MAX_NODES" "1" (fun () ->
            HighLangOptimize.optimizeExpr expr)
    let fsharpOptimized =
        optimize (program (HL.FSharpCall(HL.Var wrapper, [arrValue])))
    let fsharpKept =
        match fsharpOptimized with
        | HL.LetRec(_, HL.Let([listValue'], HL.FSharpCall(HL.Var wrapper', [HL.Var input']), _)) ->
            listValue' = listValue && wrapper' = wrapper && input' = inputArray
        | _ ->
            false
    expect
        "HighLang requires explicit F# call semantics and does not infer list semantics from wrapper loop shape"
        fsharpKept

let rec private coreTermHasSemanticBuiltin domain name term =
    let rec exprHas e =
        match e with
        | C.ESemanticBuiltin({ Domain = domain'; Name = name' }, args) ->
            (domain' = domain && name' = name) || List.exists exprHas args
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(func, args)
        | C.ERuntimeCall(func, args)
        | C.EJsCall(func, args)
        | C.EJsClosureCall(func, args)
        | C.EInternalClosureCall(func, args)
        | C.EFSharpClosureCall(func, args) ->
            exprHas func || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasSemanticBuiltin domain name body
    | C.TSeqTerm(a, b) -> coreTermHasSemanticBuiltin domain name a || coreTermHasSemanticBuiltin domain name b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasSemanticBuiltin domain name thn || coreTermHasSemanticBuiltin domain name els
    | C.TBlock body | C.TLoop body -> coreTermHasSemanticBuiltin domain name body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasSemanticBuiltin domain name f.Body) funs
        || coreTermHasSemanticBuiltin domain name body
    | C.TTry(body, _, handler) -> coreTermHasSemanticBuiltin domain name body || coreTermHasSemanticBuiltin domain name handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasSemanticBuiltin domain name body

let rec private coreTermHasIntrinsic intrinsic term =
    let rec exprHas e =
        match e with
        | C.EIntrinsic(intrinsic', args) ->
            intrinsic' = intrinsic || List.exists exprHas args
        | C.ESemanticBuiltin(_, args)
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(func, args)
        | C.ERuntimeCall(func, args)
        | C.EJsCall(func, args)
        | C.EJsClosureCall(func, args)
        | C.EInternalClosureCall(func, args)
        | C.EFSharpClosureCall(func, args) ->
            exprHas func || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EICGet(ptr, _, _)
        | C.EAllocBox ptr
        | C.ELoadBox ptr ->
            exprHas ptr
        | C.EJsPropGet(record, _) ->
            exprHas record
        | C.EJsPropGetDyn(record, key)
        | C.EJsArrayGet(record, key) ->
            exprHas record || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.EEnvGet _
        | C.EString _ | C.EFloat _ | C.ELit _ | C.EBool _ | C.EVar _ | C.EFuncAddr _ | C.ENull | C.EUndefined ->
            false
    match term with
    | C.THalt expr -> exprHas expr
    | C.TSeq(stmts, body) ->
        let stmtHas =
            stmts
            |> List.exists (function
                | C.SLet(_, e) | C.SSet(_, e) | C.SDo e -> exprHas e
                | C.SStore(_, ptr, value) -> exprHas ptr || exprHas value
                | C.SJsPropSet(obj, _, value) -> exprHas obj || exprHas value
                | C.SJsPropSetDyn(obj, key, value)
                | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value
                | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value)
        stmtHas || coreTermHasIntrinsic intrinsic body
    | C.TSeqTerm(a, b) -> coreTermHasIntrinsic intrinsic a || coreTermHasIntrinsic intrinsic b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasIntrinsic intrinsic thn || coreTermHasIntrinsic intrinsic els
    | C.TBlock body | C.TLoop body -> coreTermHasIntrinsic intrinsic body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasIntrinsic intrinsic f.Body) funs
        || coreTermHasIntrinsic intrinsic body
    | C.TTry(body, _, handler) -> coreTermHasIntrinsic intrinsic body || coreTermHasIntrinsic intrinsic handler
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasIntrinsic intrinsic body

let rec private coreTermHasPrim prim term =
    let rec exprHas e =
        match e with
        | C.EPrim(prim', args) ->
            prim' = prim || List.exists exprHas args
        | C.EIntrinsic(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(func, args)
        | C.ERuntimeCall(func, args)
        | C.EJsCall(func, args)
        | C.EJsClosureCall(func, args)
        | C.EInternalClosureCall(func, args)
        | C.EFSharpClosureCall(func, args) ->
            exprHas func || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EICGet(ptr, _, _)
        | C.EAllocBox ptr
        | C.ELoadBox ptr ->
            exprHas ptr
        | C.EJsPropGet(record, _) ->
            exprHas record
        | C.EJsPropGetDyn(record, key)
        | C.EJsArrayGet(record, key) ->
            exprHas record || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.EEnvGet _
        | C.EString _ | C.EFloat _ | C.ELit _ | C.EBool _ | C.EVar _ | C.EFuncAddr _ | C.ENull | C.EUndefined ->
            false
    match term with
    | C.THalt expr -> exprHas expr
    | C.TSeq(stmts, body) ->
        let stmtHas =
            stmts
            |> List.exists (function
                | C.SLet(_, e) | C.SSet(_, e) | C.SDo e -> exprHas e
                | C.SStore(_, ptr, value) -> exprHas ptr || exprHas value
                | C.SJsPropSet(obj, _, value) -> exprHas obj || exprHas value
                | C.SJsPropSetDyn(obj, key, value)
                | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value
                | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value)
        stmtHas || coreTermHasPrim prim body
    | C.TSeqTerm(a, b) -> coreTermHasPrim prim a || coreTermHasPrim prim b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasPrim prim thn || coreTermHasPrim prim els
    | C.TBlock body | C.TLoop body -> coreTermHasPrim prim body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasPrim prim f.Body) funs
        || coreTermHasPrim prim body
    | C.TTry(body, _, handler) -> coreTermHasPrim prim body || coreTermHasPrim prim handler
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasPrim prim body

let rec private coreTermHasLegacyBuiltin name term =
    let rec exprHas e =
        match e with
        | C.EBuiltin(name', args) ->
            name' = name || List.exists exprHas args
        | C.ESemanticBuiltin(_, args)
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(func, args)
        | C.ERuntimeCall(func, args)
        | C.EJsCall(func, args)
        | C.EJsClosureCall(func, args)
        | C.EInternalClosureCall(func, args)
        | C.EFSharpClosureCall(func, args) ->
            exprHas func || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasLegacyBuiltin name body
    | C.TSeqTerm(a, b) -> coreTermHasLegacyBuiltin name a || coreTermHasLegacyBuiltin name b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasLegacyBuiltin name thn || coreTermHasLegacyBuiltin name els
    | C.TBlock body | C.TLoop body -> coreTermHasLegacyBuiltin name body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasLegacyBuiltin name f.Body) funs
        || coreTermHasLegacyBuiltin name body
    | C.TTry(body, _, handler) -> coreTermHasLegacyBuiltin name body || coreTermHasLegacyBuiltin name handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasLegacyBuiltin name body

let private cfgHasSemanticBuiltin domain name (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SSemanticBuiltin(_, { Domain = domain'; Name = name' }, _) -> domain' = domain && name' = name
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let private cfgHasLegacyBuiltin name (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SBuiltin(_, name', _) -> name' = name
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let rec private cpsHasSemanticBuiltin domain name expr =
    match expr with
    | CPS.CpsLetPrim(_, CPS.CpsSemanticBuiltin({ Domain = domain'; Name = name' }), _, body) ->
        (domain' = domain && name' = name) || cpsHasSemanticBuiltin domain name body
    | CPS.CpsLetVal(_, _, body)
    | CPS.CpsLetPrim(_, _, _, body)
    | CPS.CpsLetLoad(_, _, _, body)
    | CPS.CpsStore(_, _, _, body)
    | CPS.CpsLetAllocBox(_, _, body)
    | CPS.CpsLetLoadBox(_, _, body)
    | CPS.CpsStoreBox(_, _, body)
    | CPS.CpsLetMakeClosure(_, _, _, body)
    | CPS.CpsLetEnvGet(_, _, body)
    | CPS.CpsLetJsPropGet(_, _, _, body)
    | CPS.CpsJsPropSet(_, _, _, body)
    | CPS.CpsLetJsPropGetDyn(_, _, _, body)
    | CPS.CpsJsPropSetDyn(_, _, _, body)
    | CPS.CpsLetJsArrayGet(_, _, _, body)
    | CPS.CpsJsArraySet(_, _, _, body)
    | CPS.CpsLetJsNewArray(_, _, body)
    | CPS.CpsLetJsNewObject(_, _, body)
    | CPS.CpsLetFuncAddr(_, _, body)
    | CPS.CpsLetICGet(_, _, _, _, body)
    | CPS.CpsPushCatch(_, body)
    | CPS.CpsPopCatch body
    | CPS.CpsTry(body, _, None) -> cpsHasSemanticBuiltin domain name body
    | CPS.CpsLetCont(_, _, _, contBody, body) ->
        cpsHasSemanticBuiltin domain name contBody || cpsHasSemanticBuiltin domain name body
    | CPS.CpsIfJsBool(_, thn, els)
    | CPS.CpsIfRawBool(_, thn, els) -> cpsHasSemanticBuiltin domain name thn || cpsHasSemanticBuiltin domain name els
    | CPS.CpsTry(body, catches, catchAll) ->
        cpsHasSemanticBuiltin domain name body
        || (catches |> List.exists (fun (_, _, handler) -> cpsHasSemanticBuiltin domain name handler))
        || (catchAll |> Option.exists (cpsHasSemanticBuiltin domain name))
    | CPS.CpsLetRec(funs, body) ->
        List.exists (fun (f: CPS.CpsFunDef) -> cpsHasSemanticBuiltin domain name f.Body) funs
        || cpsHasSemanticBuiltin domain name body
    | CPS.CpsAppCont _
    | CPS.CpsAppFun _
    | CPS.CpsAppFunIndirect _
    | CPS.CpsAppJsFun _
    | CPS.CpsAppJsFunIndirect _
    | CPS.CpsAppJsClosure _
    | CPS.CpsAppInternalClosure _
    | CPS.CpsAppFSharpClosure _
    | CPS.CpsThrow _
    | CPS.CpsRethrow _
    | CPS.CpsHalt _ -> false

let rec private cpsHasLegacyBuiltin name expr =
    match expr with
    | CPS.CpsLetPrim(_, CPS.CpsBuiltin name', _, body) ->
        name' = name || cpsHasLegacyBuiltin name body
    | CPS.CpsLetVal(_, _, body)
    | CPS.CpsLetPrim(_, _, _, body)
    | CPS.CpsLetLoad(_, _, _, body)
    | CPS.CpsStore(_, _, _, body)
    | CPS.CpsLetAllocBox(_, _, body)
    | CPS.CpsLetLoadBox(_, _, body)
    | CPS.CpsStoreBox(_, _, body)
    | CPS.CpsLetMakeClosure(_, _, _, body)
    | CPS.CpsLetEnvGet(_, _, body)
    | CPS.CpsLetJsPropGet(_, _, _, body)
    | CPS.CpsJsPropSet(_, _, _, body)
    | CPS.CpsLetJsPropGetDyn(_, _, _, body)
    | CPS.CpsJsPropSetDyn(_, _, _, body)
    | CPS.CpsLetJsArrayGet(_, _, _, body)
    | CPS.CpsJsArraySet(_, _, _, body)
    | CPS.CpsLetJsNewArray(_, _, body)
    | CPS.CpsLetJsNewObject(_, _, body)
    | CPS.CpsLetFuncAddr(_, _, body)
    | CPS.CpsLetICGet(_, _, _, _, body)
    | CPS.CpsPushCatch(_, body)
    | CPS.CpsPopCatch body
    | CPS.CpsTry(body, _, None) -> cpsHasLegacyBuiltin name body
    | CPS.CpsLetCont(_, _, _, contBody, body) ->
        cpsHasLegacyBuiltin name contBody || cpsHasLegacyBuiltin name body
    | CPS.CpsIfJsBool(_, thn, els)
    | CPS.CpsIfRawBool(_, thn, els) -> cpsHasLegacyBuiltin name thn || cpsHasLegacyBuiltin name els
    | CPS.CpsTry(body, catches, catchAll) ->
        cpsHasLegacyBuiltin name body
        || (catches |> List.exists (fun (_, _, handler) -> cpsHasLegacyBuiltin name handler))
        || (catchAll |> Option.exists (cpsHasLegacyBuiltin name))
    | CPS.CpsLetRec(funs, body) ->
        List.exists (fun (f: CPS.CpsFunDef) -> cpsHasLegacyBuiltin name f.Body) funs
        || cpsHasLegacyBuiltin name body
    | CPS.CpsAppCont _
    | CPS.CpsAppFun _
    | CPS.CpsAppFunIndirect _
    | CPS.CpsAppJsFun _
    | CPS.CpsAppJsFunIndirect _
    | CPS.CpsAppJsClosure _
    | CPS.CpsAppInternalClosure _
    | CPS.CpsAppFSharpClosure _
    | CPS.CpsThrow _
    | CPS.CpsRethrow _
    | CPS.CpsHalt _ -> false

let rec private linearHasSemanticBuiltin domain name expr =
    match expr with
    | L.LLetPrim(_, L.LSemanticBuiltin({ Domain = domain'; Name = name' }), _, body) ->
        (domain' = domain && name' = name) || linearHasSemanticBuiltin domain name body
    | L.LLetVal(_, _, body)
    | L.LLetPrim(_, _, _, body)
    | L.LLetDup(_, _, _, body)
    | L.LDrop(_, body)
    | L.LLetLoad(_, _, _, body)
    | L.LStore(_, _, _, body)
    | L.LLetAllocBox(_, _, body)
    | L.LLetLoadBox(_, _, body)
    | L.LStoreBox(_, _, body)
    | L.LLetMakeClosure(_, _, _, body)
    | L.LLetEnvGet(_, _, _, body)
    | L.LLetJsPropGet(_, _, _, body)
    | L.LJsPropSet(_, _, _, body)
    | L.LLetJsPropGetDyn(_, _, _, body)
    | L.LJsPropSetDyn(_, _, _, body)
    | L.LLetJsArrayGet(_, _, _, body)
    | L.LJsArraySet(_, _, _, body)
    | L.LLetJsNewArray(_, _, body)
    | L.LLetJsNewObject(_, _, body)
    | L.LLetFuncAddr(_, _, body)
    | L.LLetICGet(_, _, _, _, body)
    | L.LLetAwait(_, _, _, _, body)
    | L.LPushCatch(_, body)
    | L.LPopCatch body
    | L.LTry(body, _, None)
    | L.LCall(_, _, _, body)
    | L.LCallIndirect(_, _, _, body)
    | L.LJsCall(_, _, _, body)
    | L.LJsCallIndirect(_, _, _, body)
    | L.LJsClosureCall(_, _, _, body)
    | L.LInternalClosureCall(_, _, _, body)
    | L.LFSharpClosureCall(_, _, _, body) -> linearHasSemanticBuiltin domain name body
    | L.LLetCont(_, _, _, contBody, body) ->
        linearHasSemanticBuiltin domain name contBody || linearHasSemanticBuiltin domain name body
    | L.LIfJsBool(_, thn, els)
    | L.LIfRawBool(_, thn, els) -> linearHasSemanticBuiltin domain name thn || linearHasSemanticBuiltin domain name els
    | L.LTry(body, catches, catchAll) ->
        linearHasSemanticBuiltin domain name body
        || (catches |> List.exists (fun (_, _, handler) -> linearHasSemanticBuiltin domain name handler))
        || (catchAll |> Option.exists (linearHasSemanticBuiltin domain name))
    | L.LAppCont _
    | L.LThrow _
    | L.LRethrow _
    | L.LHalt _ -> false

let rec private lowExprHasSemanticBuiltin domain name expr =
    match expr with
    | Low.LetPrim(_, Low.LowSemanticBuiltin({ Domain = domain'; Name = name' }), _, body) ->
        (domain' = domain && name' = name) || lowExprHasSemanticBuiltin domain name body
    | Low.LetAtom(_, _, body)
    | Low.LetPrim(_, _, _, body)
    | Low.LetLoad(_, _, _, body)
    | Low.Store(_, _, _, body)
    | Low.LetPtrAdd(_, _, _, body)
    | Low.LetHeapLoad(_, _, _, _, body)
    | Low.HeapStore(_, _, _, _, body)
    | Low.LetAllocPtr(_, body)
    | Low.SetAllocPtr(_, body)
    | Low.LetICGet(_, _, _, _, body)
    | Low.LetFuncAddr(_, _, body)
    | Low.LetJsArgCount(_, body)
    | Low.LetJsArgsBase(_, body)
    | Low.PushCatch(_, body)
    | Low.PopCatch body
    | Low.Label(_, body)
    | Low.Call(_, _, _, body)
    | Low.CallIndirect(_, _, _, body)
    | Low.CallDirect(_, _, _, body)
    | Low.JsCall(_, _, _, _, body)
    | Low.JsCallIndirect(_, _, _, _, body)
    | Low.LetJsPropGet(_, _, _, body)
    | Low.LetJsPropGetDyn(_, _, _, body)
    | Low.JsPropSet(_, _, _, body)
    | Low.JsPropSetDyn(_, _, _, body)
    | Low.LetJsArrayGet(_, _, _, body)
    | Low.JsArraySet(_, _, _, body)
    | Low.LetJsNewArray(_, _, body)
    | Low.LetFSharpPackedAggregate(_, _, _, body)
    | Low.LetJsNewObject(_, _, body) -> lowExprHasSemanticBuiltin domain name body
    | Low.CaseJsBool(_, thn, els)
    | Low.CaseRawBool(_, thn, els) ->
        lowExprHasSemanticBuiltin domain name thn || lowExprHasSemanticBuiltin domain name els
    | Low.MultiLabel blocks ->
        blocks |> List.exists (fun (_, _, body) -> lowExprHasSemanticBuiltin domain name body)
    | Low.Loop(_, _, _, body, after) ->
        lowExprHasSemanticBuiltin domain name body || lowExprHasSemanticBuiltin domain name after
    | Low.PushCatchFrame(_, _, body, afterBody) ->
        lowExprHasSemanticBuiltin domain name body || lowExprHasSemanticBuiltin domain name afterBody
    | Low.Return _
    | Low.Goto _
    | Low.GotoArgs _
    | Low.Throw _
    | Low.ThrowWithUnwind _ -> false

let private lowProgramHasSemanticBuiltin domain name (program: Low.Program) =
    lowExprHasSemanticBuiltin domain name program.Main
    || (program.Functions |> List.exists (fun f -> lowExprHasSemanticBuiltin domain name f.Body))

let rec private coreTermHasDirectJsCall func term =
    let rec exprHas e =
        match e with
        | C.EJsCall(C.EFuncAddr func', args) ->
            func' = func || List.exists exprHas args
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EInternalClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasDirectJsCall func body
    | C.TSeqTerm(a, b) -> coreTermHasDirectJsCall func a || coreTermHasDirectJsCall func b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasDirectJsCall func thn || coreTermHasDirectJsCall func els
    | C.TBlock body | C.TLoop body -> coreTermHasDirectJsCall func body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasDirectJsCall func f.Body) funs
        || coreTermHasDirectJsCall func body
    | C.TTry(body, _, handler) -> coreTermHasDirectJsCall func body || coreTermHasDirectJsCall func handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasDirectJsCall func body

let rec private coreTermHasDirectCoreCall func term =
    let rec exprHas e =
        match e with
        | C.ECall(C.EFuncAddr func', args) ->
            func' = func || List.exists exprHas args
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EInternalClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasDirectCoreCall func body
    | C.TSeqTerm(a, b) -> coreTermHasDirectCoreCall func a || coreTermHasDirectCoreCall func b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasDirectCoreCall func thn || coreTermHasDirectCoreCall func els
    | C.TBlock body | C.TLoop body -> coreTermHasDirectCoreCall func body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasDirectCoreCall func f.Body) funs
        || coreTermHasDirectCoreCall func body
    | C.TTry(body, _, handler) -> coreTermHasDirectCoreCall func body || coreTermHasDirectCoreCall func handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasDirectCoreCall func body

let rec private coreTermHasAnyJsCall term =
    let rec exprHas e =
        match e with
        | C.EJsCall _ -> true
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EInternalClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasAnyJsCall body
    | C.TSeqTerm(a, b) -> coreTermHasAnyJsCall a || coreTermHasAnyJsCall b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasAnyJsCall thn || coreTermHasAnyJsCall els
    | C.TBlock body | C.TLoop body -> coreTermHasAnyJsCall body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasAnyJsCall f.Body) funs
        || coreTermHasAnyJsCall body
    | C.TTry(body, _, handler) -> coreTermHasAnyJsCall body || coreTermHasAnyJsCall handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasAnyJsCall body

let rec private coreTermHasClosureCall term =
    let rec exprHas e =
        match e with
        | C.EInternalClosureCall _ -> true
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasClosureCall body
    | C.TSeqTerm(a, b) -> coreTermHasClosureCall a || coreTermHasClosureCall b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasClosureCall thn || coreTermHasClosureCall els
    | C.TBlock body | C.TLoop body -> coreTermHasClosureCall body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasClosureCall f.Body) funs
        || coreTermHasClosureCall body
    | C.TTry(body, _, handler) -> coreTermHasClosureCall body || coreTermHasClosureCall handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasClosureCall body

let rec private coreTermHasRuntimeCall term =
    let rec exprHas e =
        match e with
        | C.ERuntimeCall _ -> true
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.EJsCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EInternalClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasRuntimeCall body
    | C.TSeqTerm(a, b) -> coreTermHasRuntimeCall a || coreTermHasRuntimeCall b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasRuntimeCall thn || coreTermHasRuntimeCall els
    | C.TBlock body | C.TLoop body -> coreTermHasRuntimeCall body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasRuntimeCall f.Body) funs
        || coreTermHasRuntimeCall body
    | C.TTry(body, _, handler) -> coreTermHasRuntimeCall body || coreTermHasRuntimeCall handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasRuntimeCall body

let rec private coreTermHasJsClosureCall term =
    let rec exprHas e =
        match e with
        | C.EJsClosureCall _ -> true
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsCall(f, args)
        | C.EInternalClosureCall(f, args)
        | C.EFSharpClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasJsClosureCall body
    | C.TSeqTerm(a, b) -> coreTermHasJsClosureCall a || coreTermHasJsClosureCall b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasJsClosureCall thn || coreTermHasJsClosureCall els
    | C.TBlock body | C.TLoop body -> coreTermHasJsClosureCall body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasJsClosureCall f.Body) funs
        || coreTermHasJsClosureCall body
    | C.TTry(body, _, handler) -> coreTermHasJsClosureCall body || coreTermHasJsClosureCall handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasJsClosureCall body

let rec private coreTermHasFSharpClosureCall term =
    let rec exprHas e =
        match e with
        | C.EFSharpClosureCall _ -> true
        | C.EPrim(_, args)
        | C.EJsPrim(_, args)
        | C.EBuiltin(_, args)
        | C.ESemanticBuiltin(_, args)
        | C.EIntrinsic(_, args)
        | C.EJsNewArray args
        | C.EMakeClosure(_, args) ->
            List.exists exprHas args
        | C.ECall(f, args)
        | C.ERuntimeCall(f, args)
        | C.EJsCall(f, args)
        | C.EJsClosureCall(f, args)
        | C.EInternalClosureCall(f, args) ->
            exprHas f || List.exists exprHas args
        | C.ELoad(_, ptr)
        | C.EAllocBox ptr
        | C.ELoadBox ptr
        | C.EJsPropGet(ptr, _)
        | C.EICGet(ptr, _, _) ->
            exprHas ptr
        | C.EJsPropGetDyn(obj, key)
        | C.EJsArrayGet(obj, key) ->
            exprHas obj || exprHas key
        | C.EJsNewObject props ->
            props |> List.exists (snd >> exprHas)
        | C.ELit _ | C.EFloat _ | C.EString _ | C.EBool _ | C.ENull | C.EUndefined | C.EVar _ | C.EFuncAddr _ | C.EEnvGet _ ->
            false
    match term with
    | C.TSeq(stmts, body) ->
        (stmts |> List.exists (function
            | C.SLet(_, expr) | C.SSet(_, expr) | C.SDo expr -> exprHas expr
            | C.SStore(_, ptr, value)
            | C.SJsPropSet(ptr, _, value)
            | C.SStoreBox(ptr, value) -> exprHas ptr || exprHas value
            | C.SJsPropSetDyn(obj, key, value)
            | C.SJsArraySet(obj, key, value) -> exprHas obj || exprHas key || exprHas value))
        || coreTermHasFSharpClosureCall body
    | C.TSeqTerm(a, b) -> coreTermHasFSharpClosureCall a || coreTermHasFSharpClosureCall b
    | C.TIfJsBool(cond, thn, els)
    | C.TIfRawBool(cond, thn, els) -> exprHas cond || coreTermHasFSharpClosureCall thn || coreTermHasFSharpClosureCall els
    | C.TBlock body | C.TLoop body -> coreTermHasFSharpClosureCall body
    | C.TBreak(_, values)
    | C.TContinue(_, values)
    | C.TReturn values
    | C.TThrow(_, values) -> List.exists exprHas values
    | C.TLetRec(funs, body) ->
        List.exists (fun (f: C.FunDef) -> coreTermHasFSharpClosureCall f.Body) funs
        || coreTermHasFSharpClosureCall body
    | C.TTry(body, _, handler) -> coreTermHasFSharpClosureCall body || coreTermHasFSharpClosureCall handler
    | C.THalt expr -> exprHas expr
    | C.TAwait(expr, _, _, body)
    | C.TYield(expr, _, _, body) -> exprHas expr || coreTermHasFSharpClosureCall body

let private cfgHasDirectJsCall func (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SJsCall(_, func', _) -> func' = func
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let private cfgHasGenericDirectCall func (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SCall(_, func', _) -> func' = func
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let private cfgHasJsClosureCall (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SJsClosureCall _ -> true
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let private cfgHasRawIndirectCall (cfg: Cfg.CoreModule) =
    let blockHas (block: Cfg.CoreBlock) =
        block.Stmts
        |> List.exists (function
            | Cfg.SCallIndirect _ -> true
            | _ -> false)
    List.exists blockHas cfg.MainBlocks
    || (cfg.Functions |> List.exists (fun f -> List.exists blockHas f.Blocks))

let rec private cpsHasDirectJsCall func expr =
    match expr with
    | CPS.CpsAppJsFun(func', _, _) -> func' = func
    | CPS.CpsLetVal(_, _, body)
    | CPS.CpsLetPrim(_, _, _, body)
    | CPS.CpsLetLoad(_, _, _, body)
    | CPS.CpsStore(_, _, _, body)
    | CPS.CpsLetAllocBox(_, _, body)
    | CPS.CpsLetLoadBox(_, _, body)
    | CPS.CpsStoreBox(_, _, body)
    | CPS.CpsLetMakeClosure(_, _, _, body)
    | CPS.CpsLetEnvGet(_, _, body)
    | CPS.CpsLetJsPropGet(_, _, _, body)
    | CPS.CpsJsPropSet(_, _, _, body)
    | CPS.CpsLetJsPropGetDyn(_, _, _, body)
    | CPS.CpsJsPropSetDyn(_, _, _, body)
    | CPS.CpsLetJsArrayGet(_, _, _, body)
    | CPS.CpsJsArraySet(_, _, _, body)
    | CPS.CpsLetJsNewArray(_, _, body)
    | CPS.CpsLetJsNewObject(_, _, body)
    | CPS.CpsLetFuncAddr(_, _, body)
    | CPS.CpsLetICGet(_, _, _, _, body)
    | CPS.CpsPushCatch(_, body)
    | CPS.CpsPopCatch body
    | CPS.CpsTry(body, _, None) -> cpsHasDirectJsCall func body
    | CPS.CpsLetCont(_, _, _, contBody, body) ->
        cpsHasDirectJsCall func contBody || cpsHasDirectJsCall func body
    | CPS.CpsIfJsBool(_, thn, els)
    | CPS.CpsIfRawBool(_, thn, els) -> cpsHasDirectJsCall func thn || cpsHasDirectJsCall func els
    | CPS.CpsTry(body, catches, catchAll) ->
        cpsHasDirectJsCall func body
        || (catches |> List.exists (fun (_, _, handler) -> cpsHasDirectJsCall func handler))
        || (catchAll |> Option.exists (cpsHasDirectJsCall func))
    | CPS.CpsLetRec(funs, body) ->
        List.exists (fun (f: CPS.CpsFunDef) -> cpsHasDirectJsCall func f.Body) funs
        || cpsHasDirectJsCall func body
    | CPS.CpsAppCont _
    | CPS.CpsAppFun _
    | CPS.CpsAppFunIndirect _
    | CPS.CpsAppJsFunIndirect _
    | CPS.CpsAppJsClosure _
    | CPS.CpsAppInternalClosure _
    | CPS.CpsAppFSharpClosure _
    | CPS.CpsThrow _
    | CPS.CpsRethrow _
    | CPS.CpsHalt _ -> false

let rec private cpsHasJsClosureCall expr =
    match expr with
    | CPS.CpsAppJsClosure _ -> true
    | CPS.CpsLetVal(_, _, body)
    | CPS.CpsLetPrim(_, _, _, body)
    | CPS.CpsLetLoad(_, _, _, body)
    | CPS.CpsStore(_, _, _, body)
    | CPS.CpsLetAllocBox(_, _, body)
    | CPS.CpsLetLoadBox(_, _, body)
    | CPS.CpsStoreBox(_, _, body)
    | CPS.CpsLetMakeClosure(_, _, _, body)
    | CPS.CpsLetEnvGet(_, _, body)
    | CPS.CpsLetJsPropGet(_, _, _, body)
    | CPS.CpsJsPropSet(_, _, _, body)
    | CPS.CpsLetJsPropGetDyn(_, _, _, body)
    | CPS.CpsJsPropSetDyn(_, _, _, body)
    | CPS.CpsLetJsArrayGet(_, _, _, body)
    | CPS.CpsJsArraySet(_, _, _, body)
    | CPS.CpsLetJsNewArray(_, _, body)
    | CPS.CpsLetJsNewObject(_, _, body)
    | CPS.CpsLetFuncAddr(_, _, body)
    | CPS.CpsLetICGet(_, _, _, _, body)
    | CPS.CpsPushCatch(_, body)
    | CPS.CpsPopCatch body
    | CPS.CpsTry(body, _, None) -> cpsHasJsClosureCall body
    | CPS.CpsLetCont(_, _, _, contBody, body) ->
        cpsHasJsClosureCall contBody || cpsHasJsClosureCall body
    | CPS.CpsIfJsBool(_, thn, els)
    | CPS.CpsIfRawBool(_, thn, els) -> cpsHasJsClosureCall thn || cpsHasJsClosureCall els
    | CPS.CpsTry(body, catches, catchAll) ->
        cpsHasJsClosureCall body
        || (catches |> List.exists (fun (_, _, handler) -> cpsHasJsClosureCall handler))
        || (catchAll |> Option.exists cpsHasJsClosureCall)
    | CPS.CpsLetRec(funs, body) ->
        List.exists (fun (f: CPS.CpsFunDef) -> cpsHasJsClosureCall f.Body) funs
        || cpsHasJsClosureCall body
    | CPS.CpsAppCont _
    | CPS.CpsAppFun _
    | CPS.CpsAppFunIndirect _
    | CPS.CpsAppJsFun _
    | CPS.CpsAppJsFunIndirect _
    | CPS.CpsAppInternalClosure _
    | CPS.CpsAppFSharpClosure _
    | CPS.CpsThrow _
    | CPS.CpsRethrow _
    | CPS.CpsHalt _ -> false

let rec private linearHasDirectJsCall func expr =
    match expr with
    | L.LJsCall(_, func', _, body) ->
        func' = func || linearHasDirectJsCall func body
    | L.LLetVal(_, _, body)
    | L.LLetPrim(_, _, _, body)
    | L.LLetDup(_, _, _, body)
    | L.LDrop(_, body)
    | L.LLetLoad(_, _, _, body)
    | L.LStore(_, _, _, body)
    | L.LLetAllocBox(_, _, body)
    | L.LLetLoadBox(_, _, body)
    | L.LStoreBox(_, _, body)
    | L.LLetMakeClosure(_, _, _, body)
    | L.LLetEnvGet(_, _, _, body)
    | L.LLetJsPropGet(_, _, _, body)
    | L.LJsPropSet(_, _, _, body)
    | L.LLetJsPropGetDyn(_, _, _, body)
    | L.LJsPropSetDyn(_, _, _, body)
    | L.LLetJsArrayGet(_, _, _, body)
    | L.LJsArraySet(_, _, _, body)
    | L.LLetJsNewArray(_, _, body)
    | L.LLetJsNewObject(_, _, body)
    | L.LLetFuncAddr(_, _, body)
    | L.LLetICGet(_, _, _, _, body)
    | L.LLetAwait(_, _, _, _, body)
    | L.LPushCatch(_, body)
    | L.LPopCatch body
    | L.LTry(body, _, None)
    | L.LCall(_, _, _, body)
    | L.LCallIndirect(_, _, _, body)
    | L.LJsCallIndirect(_, _, _, body)
    | L.LJsClosureCall(_, _, _, body)
    | L.LInternalClosureCall(_, _, _, body)
    | L.LFSharpClosureCall(_, _, _, body) -> linearHasDirectJsCall func body
    | L.LLetCont(_, _, _, contBody, body) ->
        linearHasDirectJsCall func contBody || linearHasDirectJsCall func body
    | L.LIfJsBool(_, thn, els)
    | L.LIfRawBool(_, thn, els) -> linearHasDirectJsCall func thn || linearHasDirectJsCall func els
    | L.LTry(body, catches, catchAll) ->
        linearHasDirectJsCall func body
        || (catches |> List.exists (fun (_, _, handler) -> linearHasDirectJsCall func handler))
        || (catchAll |> Option.exists (linearHasDirectJsCall func))
    | L.LAppCont _
    | L.LThrow _
    | L.LRethrow _
    | L.LHalt _ -> false

let rec private linearHasJsClosureCall expr =
    match expr with
    | L.LJsClosureCall _ -> true
    | L.LLetVal(_, _, body)
    | L.LLetPrim(_, _, _, body)
    | L.LLetDup(_, _, _, body)
    | L.LDrop(_, body)
    | L.LLetLoad(_, _, _, body)
    | L.LStore(_, _, _, body)
    | L.LLetAllocBox(_, _, body)
    | L.LLetLoadBox(_, _, body)
    | L.LStoreBox(_, _, body)
    | L.LLetMakeClosure(_, _, _, body)
    | L.LLetEnvGet(_, _, _, body)
    | L.LLetJsPropGet(_, _, _, body)
    | L.LJsPropSet(_, _, _, body)
    | L.LLetJsPropGetDyn(_, _, _, body)
    | L.LJsPropSetDyn(_, _, _, body)
    | L.LLetJsArrayGet(_, _, _, body)
    | L.LJsArraySet(_, _, _, body)
    | L.LLetJsNewArray(_, _, body)
    | L.LLetJsNewObject(_, _, body)
    | L.LLetFuncAddr(_, _, body)
    | L.LLetICGet(_, _, _, _, body)
    | L.LLetAwait(_, _, _, _, body)
    | L.LPushCatch(_, body)
    | L.LPopCatch body
    | L.LTry(body, _, None)
    | L.LCall(_, _, _, body)
    | L.LCallIndirect(_, _, _, body)
    | L.LJsCall(_, _, _, body)
    | L.LJsCallIndirect(_, _, _, body)
    | L.LInternalClosureCall(_, _, _, body)
    | L.LFSharpClosureCall(_, _, _, body) -> linearHasJsClosureCall body
    | L.LLetCont(_, _, _, contBody, body) ->
        linearHasJsClosureCall contBody || linearHasJsClosureCall body
    | L.LIfJsBool(_, thn, els)
    | L.LIfRawBool(_, thn, els) -> linearHasJsClosureCall thn || linearHasJsClosureCall els
    | L.LTry(body, catches, catchAll) ->
        linearHasJsClosureCall body
        || (catches |> List.exists (fun (_, _, handler) -> linearHasJsClosureCall handler))
        || (catchAll |> Option.exists linearHasJsClosureCall)
    | L.LAppCont _
    | L.LThrow _
    | L.LRethrow _
    | L.LHalt _ -> false

let rec private lowExprHasDirectJsCall funcLabel expr =
    match expr with
    | Low.JsCall(_, funcLabel', _, _, body) ->
        funcLabel' = funcLabel || lowExprHasDirectJsCall funcLabel body
    | Low.LetAtom(_, _, body)
    | Low.LetPrim(_, _, _, body)
    | Low.LetLoad(_, _, _, body)
    | Low.Store(_, _, _, body)
    | Low.LetPtrAdd(_, _, _, body)
    | Low.LetHeapLoad(_, _, _, _, body)
    | Low.HeapStore(_, _, _, _, body)
    | Low.LetAllocPtr(_, body)
    | Low.SetAllocPtr(_, body)
    | Low.LetICGet(_, _, _, _, body)
    | Low.LetFuncAddr(_, _, body)
    | Low.LetJsArgCount(_, body)
    | Low.LetJsArgsBase(_, body)
    | Low.PushCatch(_, body)
    | Low.PopCatch body
    | Low.Label(_, body)
    | Low.Call(_, _, _, body)
    | Low.CallIndirect(_, _, _, body)
    | Low.CallDirect(_, _, _, body)
    | Low.JsCallIndirect(_, _, _, _, body)
    | Low.LetJsPropGet(_, _, _, body)
    | Low.LetJsPropGetDyn(_, _, _, body)
    | Low.JsPropSet(_, _, _, body)
    | Low.JsPropSetDyn(_, _, _, body)
    | Low.LetJsArrayGet(_, _, _, body)
    | Low.JsArraySet(_, _, _, body)
    | Low.LetJsNewArray(_, _, body)
    | Low.LetFSharpPackedAggregate(_, _, _, body)
    | Low.LetJsNewObject(_, _, body) -> lowExprHasDirectJsCall funcLabel body
    | Low.CaseJsBool(_, thn, els)
    | Low.CaseRawBool(_, thn, els) ->
        lowExprHasDirectJsCall funcLabel thn || lowExprHasDirectJsCall funcLabel els
    | Low.MultiLabel blocks ->
        blocks |> List.exists (fun (_, _, body) -> lowExprHasDirectJsCall funcLabel body)
    | Low.Loop(_, _, _, body, after) ->
        lowExprHasDirectJsCall funcLabel body || lowExprHasDirectJsCall funcLabel after
    | Low.PushCatchFrame(_, _, body, afterBody) ->
        lowExprHasDirectJsCall funcLabel body || lowExprHasDirectJsCall funcLabel afterBody
    | Low.Return _
    | Low.Goto _
    | Low.GotoArgs _
    | Low.Throw _
    | Low.ThrowWithUnwind _ -> false

let private lowProgramHasDirectJsCall funcLabel (program: Low.Program) =
    lowExprHasDirectJsCall funcLabel program.Main
    || (program.Functions |> List.exists (fun f -> lowExprHasDirectJsCall funcLabel f.Body))

let rec private lowExprHasJsCallIndirect expr =
    match expr with
    | Low.JsCallIndirect _ -> true
    | Low.LetAtom(_, _, body)
    | Low.LetPrim(_, _, _, body)
    | Low.LetLoad(_, _, _, body)
    | Low.Store(_, _, _, body)
    | Low.LetPtrAdd(_, _, _, body)
    | Low.LetHeapLoad(_, _, _, _, body)
    | Low.HeapStore(_, _, _, _, body)
    | Low.LetAllocPtr(_, body)
    | Low.SetAllocPtr(_, body)
    | Low.LetICGet(_, _, _, _, body)
    | Low.LetFuncAddr(_, _, body)
    | Low.LetJsArgCount(_, body)
    | Low.LetJsArgsBase(_, body)
    | Low.PushCatch(_, body)
    | Low.PopCatch body
    | Low.Label(_, body)
    | Low.Call(_, _, _, body)
    | Low.CallIndirect(_, _, _, body)
    | Low.CallDirect(_, _, _, body)
    | Low.JsCall(_, _, _, _, body)
    | Low.LetJsPropGet(_, _, _, body)
    | Low.LetJsPropGetDyn(_, _, _, body)
    | Low.JsPropSet(_, _, _, body)
    | Low.JsPropSetDyn(_, _, _, body)
    | Low.LetJsArrayGet(_, _, _, body)
    | Low.JsArraySet(_, _, _, body)
    | Low.LetJsNewArray(_, _, body)
    | Low.LetFSharpPackedAggregate(_, _, _, body)
    | Low.LetJsNewObject(_, _, body) -> lowExprHasJsCallIndirect body
    | Low.CaseJsBool(_, thn, els)
    | Low.CaseRawBool(_, thn, els) ->
        lowExprHasJsCallIndirect thn || lowExprHasJsCallIndirect els
    | Low.MultiLabel blocks ->
        blocks |> List.exists (fun (_, _, body) -> lowExprHasJsCallIndirect body)
    | Low.Loop(_, _, _, body, after) ->
        lowExprHasJsCallIndirect body || lowExprHasJsCallIndirect after
    | Low.PushCatchFrame(_, _, body, afterBody) ->
        lowExprHasJsCallIndirect body || lowExprHasJsCallIndirect afterBody
    | Low.Return _
    | Low.Goto _
    | Low.GotoArgs _
    | Low.Throw _
    | Low.ThrowWithUnwind _ -> false

let rec private lowExprHasCallIndirectWithArgCount expected expr =
    match expr with
    | Low.CallIndirect(_, _, args, body) ->
        args.Length = expected || lowExprHasCallIndirectWithArgCount expected body
    | Low.LetAtom(_, _, body)
    | Low.LetPrim(_, _, _, body)
    | Low.LetLoad(_, _, _, body)
    | Low.Store(_, _, _, body)
    | Low.LetPtrAdd(_, _, _, body)
    | Low.LetHeapLoad(_, _, _, _, body)
    | Low.HeapStore(_, _, _, _, body)
    | Low.LetAllocPtr(_, body)
    | Low.SetAllocPtr(_, body)
    | Low.LetICGet(_, _, _, _, body)
    | Low.LetFuncAddr(_, _, body)
    | Low.LetJsArgCount(_, body)
    | Low.LetJsArgsBase(_, body)
    | Low.PushCatch(_, body)
    | Low.PopCatch body
    | Low.Label(_, body)
    | Low.Call(_, _, _, body)
    | Low.CallDirect(_, _, _, body)
    | Low.JsCall(_, _, _, _, body)
    | Low.JsCallIndirect(_, _, _, _, body)
    | Low.LetJsPropGet(_, _, _, body)
    | Low.LetJsPropGetDyn(_, _, _, body)
    | Low.JsPropSet(_, _, _, body)
    | Low.JsPropSetDyn(_, _, _, body)
    | Low.LetJsArrayGet(_, _, _, body)
    | Low.JsArraySet(_, _, _, body)
    | Low.LetJsNewArray(_, _, body)
    | Low.LetFSharpPackedAggregate(_, _, _, body)
    | Low.LetJsNewObject(_, _, body) -> lowExprHasCallIndirectWithArgCount expected body
    | Low.CaseJsBool(_, thn, els)
    | Low.CaseRawBool(_, thn, els) ->
        lowExprHasCallIndirectWithArgCount expected thn || lowExprHasCallIndirectWithArgCount expected els
    | Low.MultiLabel blocks ->
        blocks |> List.exists (fun (_, _, body) -> lowExprHasCallIndirectWithArgCount expected body)
    | Low.Loop(_, _, _, body, after) ->
        lowExprHasCallIndirectWithArgCount expected body || lowExprHasCallIndirectWithArgCount expected after
    | Low.PushCatchFrame(_, _, body, afterBody) ->
        lowExprHasCallIndirectWithArgCount expected body || lowExprHasCallIndirectWithArgCount expected afterBody
    | Low.Return _
    | Low.Goto _
    | Low.GotoArgs _
    | Low.Throw _
    | Low.ThrowWithUnwind _ -> false

let private testHighLangToCoreRejectsUnknownSemanticBuiltinAtBoundary () =
    let name = "method_str_slice"
    let input = src "input"
    let explicit =
        { HL.Module.Main =
            HL.SemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = name }, [HL.Var input; intLit 0L; intLit 1L]) }
    let rejectsUnknownSemanticBuiltin =
        try
            Js.IR.HLToCore.convert
                { HL.Module.Main =
                    HL.SemanticBuiltin({ Domain = HL.UnknownSemantics; Name = "unknown_helper" }, [HL.Var input]) }
            |> ignore
            false
        with _ ->
            true
    let core = Js.IR.HLToCore.convert explicit
    expect
        "HighLang-to-Core rejects unknown semantic builtins and accepts explicit semantic builtins"
        (rejectsUnknownSemanticBuiltin
         && coreTermHasSemanticBuiltin HL.JavaScriptSemantics name core.Main
         && not (coreTermHasLegacyBuiltin name core.Main))

let private testCoreUniquifyRejectsLegacyBuiltinsAtBoundary () =
    let name = "method_str_slice"
    let input = src "input"
    let result = src "result"
    let legacy =
        { C.Module.Main =
            C.TSeq(
                [ C.SLet(result, C.EBuiltin(name, [C.EVar input; C.ELit 0L; C.ELit 1L])) ],
                C.THalt(C.EVar result)) }
    let rejectsLegacy =
        try
            Js.IR.CoreUniquify.convert legacy |> ignore
            false
        with _ ->
            true
    let explicit =
        { C.Module.Main =
            C.TSeq(
                [ C.SLet(
                    result,
                    C.ESemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = name }, [C.EVar input; C.ELit 0L; C.ELit 1L])) ],
                C.THalt(C.EVar result)) }
    let uniquified = Js.IR.CoreUniquify.convert explicit
    expect
        "Core uniquify rejects legacy builtins and preserves explicit semantic builtin domains"
        (rejectsLegacy
         && coreTermHasSemanticBuiltin HL.JavaScriptSemantics name uniquified.Main
         && not (coreTermHasLegacyBuiltin name uniquified.Main))

let private testClosureConvertRejectsLegacyCoreBuiltinsAtBoundary () =
    let name = "method_str_slice"
    let input = src "input"
    let result = src "result"
    let legacy =
        { C.Module.Main =
            C.TSeq(
                [ C.SLet(result, C.EBuiltin(name, [C.EVar input; C.ELit 0L; C.ELit 1L])) ],
                C.THalt(C.EVar result)) }
    let rejectsLegacy =
        try
            Js.IR.ClosureConvert.convert legacy |> ignore
            false
        with _ ->
            true
    let explicit =
        { C.Module.Main =
            C.TSeq(
                [ C.SLet(
                    result,
                    C.ESemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = name }, [C.EVar input; C.ELit 0L; C.ELit 1L])) ],
                C.THalt(C.EVar result)) }
    let converted = Js.IR.ClosureConvert.convert explicit
    expect
        "closure conversion rejects legacy Core builtins and preserves explicit semantic builtin domains"
        (rejectsLegacy
         && coreTermHasSemanticBuiltin HL.JavaScriptSemantics name converted.Main
         && not (coreTermHasLegacyBuiltin name converted.Main))

let private testCoreToCfgRejectsLegacyBuiltinsAtBoundary () =
    let name = "method_str_slice"
    let legacy =
        { C.Module.Main =
            C.THalt(C.EBuiltin(name, [C.EString "abcdef"; C.ELit 1L; C.ELit 3L])) }
    let rejectsLegacy =
        try
            Js.IR.CoreToCFG.convert legacy |> ignore
            false
        with _ ->
            true
    let explicit =
        { C.Module.Main =
            C.THalt(C.ESemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = name }, [C.EString "abcdef"; C.ELit 1L; C.ELit 3L])) }
    let cfg = Js.IR.CoreToCFG.convert explicit
    expect
        "Core-to-CFG rejects legacy builtins and accepts explicit semantic builtins"
        (rejectsLegacy
         && cfgHasSemanticBuiltin HL.JavaScriptSemantics name cfg
         && not (cfgHasLegacyBuiltin name cfg))

let private testCoreToCfgRejectsSemanticBuiltinDomainMismatch () =
    let core =
        { C.Module.Main =
            C.THalt(C.ESemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = "fsharp_array_len_smi" }, [C.EVar(src "arr")])) }
    let mismatchRejected =
        try
            Js.IR.CoreToCFG.convert core |> ignore
            false
        with _ ->
            true
    let valid =
        { C.Module.Main =
            C.THalt(C.ESemanticBuiltin({ Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" }, [C.EVar(src "arr")])) }
    let validAccepted =
        try
            Js.IR.CoreToCFG.convert valid |> ignore
            true
        with _ ->
            false
    expect
        "Core-to-CFG rejects mismatched explicit semantic builtin domains"
        (mismatchRejected && validAccepted)

let private testCfgToCpsRejectsLegacyBuiltinsAtBoundary () =
    let name = "method_str_slice"
    let result = src "result"
    let legacyBlock : Cfg.CoreBlock =
        { Id = 0
          Stmts = [Cfg.SBuiltin(result, name, [Cfg.AString "abcdef"; Cfg.AInt 1L; Cfg.AInt 3L])]
          Term = Cfg.THalt(Cfg.AVar result) }
    let legacyCfg : Cfg.CoreModule =
        { Functions = []
          MainBlocks = [legacyBlock]
          MainEntry = 0 }
    let legacyCps =
        try
            Js.IR.Pipeline.compileCfg legacyCfg |> ignore
            false
        with _ ->
            true
    let explicitBlock : Cfg.CoreBlock =
        { Id = 0
          Stmts = [Cfg.SSemanticBuiltin(result, { Domain = HL.JavaScriptSemantics; Name = name }, [Cfg.AString "abcdef"; Cfg.AInt 1L; Cfg.AInt 3L])]
          Term = Cfg.THalt(Cfg.AVar result) }
    let explicitCfg : Cfg.CoreModule =
        { Functions = []
          MainBlocks = [explicitBlock]
          MainEntry = 0 }
    let cps = Js.IR.Pipeline.compileCfg explicitCfg
    expect
        "CFG-to-CPS rejects legacy builtins and accepts explicit semantic builtins"
        (legacyCps
         && cpsHasSemanticBuiltin HL.JavaScriptSemantics name cps.Main
         && not (cpsHasLegacyBuiltin name cps.Main))

let private testCfgToCpsRejectsSemanticBuiltinDomainMismatch () =
    let result = src "result"
    let cfgWith stmt =
        let block : Cfg.CoreBlock =
            { Id = 0
              Stmts = [stmt]
              Term = Cfg.THalt(Cfg.AVar result) }
        { Cfg.Functions = []
          Cfg.MainBlocks = [block]
          Cfg.MainEntry = 0 }
    let mismatch =
        Cfg.SSemanticBuiltin(result, { Domain = HL.JavaScriptSemantics; Name = "fsharp_array_len_smi" }, [Cfg.AVar(src "arr")])
    let valid =
        Cfg.SSemanticBuiltin(result, { Domain = HL.FSharpSemantics; Name = "fsharp_array_len_smi" }, [Cfg.AVar(src "arr")])
    let mismatchRejected =
        try
            Js.IR.Pipeline.compileCfg (cfgWith mismatch) |> ignore
            false
        with _ ->
            true
    let validAccepted =
        try
            Js.IR.Pipeline.compileCfg (cfgWith valid) |> ignore
            true
        with _ ->
            false
    expect
        "CFG-to-CPS rejects mismatched explicit semantic builtin domains"
        (mismatchRejected && validAccepted)

let private testCpsToLinearRejectsLegacyBuiltinsAtBoundary () =
    let name = "method_str_slice"
    let result = src "result"
    let legacyCps : CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                result,
                CPS.CpsBuiltin name,
                [CPS.CpsConst 1L],
                CPS.CpsHalt(CPS.CpsVar result)) }
    let rejectsLegacy =
        try
            Js.IR.Linearity.linearizeProgram legacyCps |> ignore
            false
        with _ ->
            true
    let explicitCps : CPS.CpsProgram =
        { Functions = []
          Main =
            CPS.CpsLetPrim(
                result,
                CPS.CpsSemanticBuiltin({ Domain = HL.JavaScriptSemantics; Name = name }),
                [CPS.CpsConst 1L],
                CPS.CpsHalt(CPS.CpsVar result)) }
    let linear = Js.IR.Linearity.linearizeProgram explicitCps
    expect
        "CPS-to-Linear rejects legacy builtins and accepts explicit semantic builtins"
        (rejectsLegacy
         && match linear.Main with
            | L.LLetPrim(_, L.LSemanticBuiltin({ Domain = domain; Name = name' }), _, _) ->
                domain = HL.JavaScriptSemantics && name' = name
            | _ -> false)

let private testLinearToLowRejectsLegacyBuiltinsAtBoundary () =
    let name = "fsharp_array_len_smi"
    let result = src "result"
    let legacyLinear : L.LProgram =
        { Functions = []
          Main =
            L.LLetPrim(
                result,
                L.LBuiltin name,
                [L.LConst 1L],
                L.LHalt(L.LVar result)) }
    let rejectsLegacy =
        try
            Js.IR.LowerToLowIR.lowerProgram legacyLinear false false |> ignore
            false
        with _ ->
            true
    let explicitLinear : L.LProgram =
        { Functions = []
          Main =
            L.LLetPrim(
                result,
                L.LSemanticBuiltin(HL.semanticBuiltinRef HL.FSharpSemantics name),
                [L.LConst 1L],
                L.LHalt(L.LVar result)) }
    let low = Js.IR.LowerToLowIR.lowerProgram explicitLinear false false
    expect
        "Linear-to-Low rejects legacy builtins and accepts explicit semantic builtins"
        (rejectsLegacy
         && lowProgramHasSemanticBuiltin HL.FSharpSemantics name low)

let private testSemanticBuiltinDomainSurvivesToLinearCps () =
    let name = "fsharp_array_len_smi"
    let domain = HL.FSharpSemantics
    let expr =
        HL.SemanticBuiltin({ Domain = domain; Name = name }, [intLit 1L])
    let m = { HL.Module.Main = expr }
    let core = Js.IR.HLToCore.convert m
    let cfg = Js.IR.CoreToCFG.convert core
    let cps = Js.IR.Pipeline.compile m
    let linear = Js.IR.Linearity.linearizeProgram cps
    let low = Js.IR.LowerToLowIR.lowerProgram linear false false
    expect
        "semantic builtin domain survives through Core, CFG, CPS, Linear CPS, and LowIR"
        (coreTermHasSemanticBuiltin domain name core.Main
         && cfgHasSemanticBuiltin domain name cfg
         && cpsHasSemanticBuiltin domain name cps.Main
         && linearHasSemanticBuiltin domain name linear.Main
         && CPS.cpsPrimSemanticDomain (CPS.CpsSemanticBuiltin({ Domain = domain; Name = name })) = domain
         && L.lprimSemanticDomain (L.LSemanticBuiltin({ Domain = domain; Name = name })) = domain
         && L.lprimBuiltinName (L.LSemanticBuiltin({ Domain = domain; Name = name })) = Some name
         && lowProgramHasSemanticBuiltin domain name low
         && Low.primopSemanticDomain (Low.LowSemanticBuiltin({ Domain = domain; Name = name })) = domain
         && Low.primopBuiltinName (Low.LowSemanticBuiltin({ Domain = domain; Name = name })) = Some name)

let private testDirectJsCallStaysExplicitThroughPipeline () =
    let helper = src "externalJsHelper"
    let core =
        { C.Module.Main =
            C.THalt(C.EJsCall(C.EFuncAddr helper, [C.EUndefined; C.ELit 42L])) }
    let cfg = Js.IR.CoreToCFG.convert core
    let cps = Js.IR.Pipeline.compileCfg cfg
    let linear = Js.IR.Linearity.linearizeProgram cps
    let low = Js.IR.LowerToLowIR.lowerProgram linear false false
    expect
        "direct JS call stays explicit through Core, CFG, CPS, Linear CPS, and LowIR"
        (coreTermHasDirectJsCall helper core.Main
         && cfgHasDirectJsCall helper cfg
         && not (cfgHasGenericDirectCall helper cfg)
         && cpsHasDirectJsCall helper cps.Main
         && linearHasDirectJsCall helper linear.Main
         && lowProgramHasDirectJsCall (Ident.toLabel helper) low)

let private testWasmCallHasExplicitSemanticsAndLowersToCoreCall () =
    let helper = src "wasmHelper"
    let arg = src "arg"
    let expr =
        HL.LetRec(
            [helper, [arg], None, HL.Return [HL.Var arg]],
            HL.WasmCall(HL.Var helper, [intLit 42L]))
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpRejects =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.WasmSemantics)
    let jsRejects =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.WasmSemantics)
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "WASM call stays explicit in HighLang and lowers to a plain Core call"
        (HL.collectSemanticDomains optimized |> Set.contains HL.WasmSemantics
         && fsharpRejects
         && jsRejects
         && coreTermHasDirectCoreCall helper core.Main
         && not (coreTermHasAnyJsCall core.Main)
         && not (coreTermHasFSharpClosureCall core.Main))

let private testWasmSemanticValidationRejectsForeignFrontendNodes () =
    let helper = src "wasmHelper"
    let arg = src "arg"
    let valid =
        HL.LetRec(
            [helper, [arg], None, HL.Return [HL.Var arg]],
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [intLit 1L; intLit 1L]),
                HL.WasmCall(HL.Var helper, [intLit 42L]),
                HL.Load(W64, intLit 0L)))
    let jsNode =
        HL.JsPropGet(HL.Var(src "obj"), "slice")
    let fsharpNode =
        HL.FSharpCall(HL.Var helper, [intLit 42L])
    let runtimeNode =
        HL.RuntimeCall(HL.Var helper, [intLit 42L])
    let validWarnings =
        HL.validateSemantics HL.wasmSemanticValidationOptions valid
    let rejects kind domain expr =
        HL.validateSemantics HL.wasmSemanticValidationOptions expr
        |> List.exists (fun warning ->
            warning.Kind = kind
            && warning.Domain = Some domain)
    expect
        "WASM semantic validation accepts only WASM/raw machine frontend nodes"
        (List.isEmpty validWarnings
         && rejects HL.DisallowedSemanticDomain HL.JavaScriptSemantics jsNode
         && rejects HL.DisallowedSemanticDomain HL.FSharpSemantics fsharpNode
         && rejects HL.DisallowedSemanticDomain HL.RuntimeSemantics runtimeNode)

let private testComputedJsCallDoesNotBecomeRawDirectCall () =
    let obj = src "obj"
    let m =
        { HL.Module.Main =
            HL.JsCall(HL.JsPropGet(HL.Var obj, "slice"), [HL.Var obj; intLit 1L]) }
    let core = Js.IR.HLToCore.convert m
    let cfg = Js.IR.CoreToCFG.convert core
    let cps = Js.IR.Pipeline.compileCfg cfg
    let linear = Js.IR.Linearity.linearizeProgram cps
    expect
        "computed JS call remains an explicit JS closure-value call, not a raw direct JS call or internal closure call"
        (coreTermHasJsClosureCall core.Main
         && cfgHasJsClosureCall cfg
         && cpsHasJsClosureCall cps.Main
         && linearHasJsClosureCall linear.Main
         && not (coreTermHasClosureCall core.Main)
         && not (coreTermHasAnyJsCall core.Main))

let private testKnownJsClosureVarCallStaysJsSpecific () =
    let helper = src "capturedJsHelper"
    let captured = src "captured"
    let core =
        { C.Module.Main =
            C.TLetRec(
                [{ Name = helper
                   Params = [src "thisArg"; src "value"]
                   Rest = None
                   Body = C.THalt C.EUndefined }],
                C.TSeq(
                    [C.SLet(captured, C.EFuncAddr helper)],
                    C.THalt(C.EJsCall(C.EFuncAddr helper, [C.EUndefined; C.ELit 7L])))) }
    let converted = Js.IR.ClosureConvert.convert core
    let cfg = Js.IR.CoreToCFG.convert converted
    let cps = Js.IR.Pipeline.compileCfg cfg
    let linear = Js.IR.Linearity.linearizeProgram cps
    expect
        "known JS function call through a closure variable stays JS-specific after closure conversion"
        (coreTermHasJsClosureCall converted.Main
         && cfgHasJsClosureCall cfg
         && cpsHasJsClosureCall cps.Main
         && linearHasJsClosureCall linear.Main
         && not (coreTermHasClosureCall converted.Main))

let private testInternalClosureCallUsesDirectAbiUnderJsConvention () =
    let helper = src "internalClosureTarget"
    let env = src "env"
    let arg = src "arg"
    let closure = src "internalClosure"
    let result = src "internalClosureResult"
    let linear : L.LProgram =
        { Functions =
            [{ Name = helper
               Params = [env; arg]
               HasThisParam = false
               HasEnvParam = true
               Body = L.LHalt(L.LVar arg) }]
          Main =
            L.LLetMakeClosure(
                closure,
                helper,
                [],
                L.LInternalClosureCall(result, L.LVar closure, [L.LConst 42L], L.LHalt(L.LVar result))) }
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    let helperFun =
        low.Functions |> List.tryFind (fun f -> f.Name = Ident.toLabel helper)
    expect
        "internal closure call uses direct closure ABI even under JS call convention"
        (lowExprHasCallIndirectWithArgCount 2 low.Main
         && not (lowExprHasJsCallIndirect low.Main)
         && (helperFun |> Option.exists (fun f -> f.DirectCallAbi && f.EnvParam && not f.ThisParam)))

let private testRuntimeCallKeepsRawIndirectAbiThroughClosureConversion () =
    let funcPtr = src "funcPtr"
    let m =
        { HL.Module.Main =
            HL.RuntimeCall(HL.Var funcPtr, [intLit 11L]) }
    let core = Js.IR.HLToCore.convert m
    let converted = Js.IR.ClosureConvert.convert core
    let cfg = Js.IR.CoreToCFG.convert converted
    expect
        "RuntimeCall stays explicit in Core and lowers to raw indirect call, not closure call"
        (coreTermHasRuntimeCall core.Main
         && coreTermHasRuntimeCall converted.Main
         && not (coreTermHasClosureCall converted.Main)
         && cfgHasRawIndirectCall cfg
         && not (cfgHasJsClosureCall cfg))

let private testFSharpCallKeepsFSharpSemanticsUntilClosureConversion () =
    let helper = src "fsharpHelper"
    let arg = src "arg"
    let m =
        { HL.Module.Main =
            HL.LetRec(
                [helper, [arg], None, HL.Return [HL.Var arg]],
                HL.FSharpCall(HL.Var helper, [intLit 7L])) }
    let core = Js.IR.HLToCore.convert m
    let converted = Js.IR.ClosureConvert.convert core
    let cfg = Js.IR.CoreToCFG.convert converted
    expect
        "FSharpCall stays F#-specific until closure conversion, then lowers to internal direct call"
        (coreTermHasFSharpClosureCall core.Main
         && not (coreTermHasClosureCall core.Main)
         && not (coreTermHasAnyJsCall core.Main)
         && not (coreTermHasFSharpClosureCall converted.Main)
         && not (coreTermHasAnyJsCall converted.Main)
         && cfgHasGenericDirectCall helper cfg
         && not (cfgHasDirectJsCall helper cfg)
         && not (cfgHasJsClosureCall cfg))

let private testFSharpSemanticValidationFlagsJsStructuralAndJsBoolIf () =
    let obj = src "obj"
    let expr =
        HL.IfJsBool(
            HL.JsPropGet(HL.Var obj, "slice"),
            HL.Seq(
                HL.JsCall(HL.Var (src "jsHelper"), [HL.Var obj]),
                HL.fsharpBuiltin "fsharp_array_len_smi" [HL.Var obj]),
            intLit 0L)
    let warnings = HL.validateSemantics HL.fsharpSemanticValidationOptions expr
    let hasJsWarning =
        warnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.JavaScriptSemantics)
    let hasJsBoolIfWarning =
        warnings
        |> List.exists (fun warning ->
            warning.Kind = HL.JsBoolValueConditionWarning
            && warning.Message.Contains("IfFSharpBool", StringComparison.Ordinal)
            && warning.Message.Contains("IfRawBool", StringComparison.Ordinal)
            && warning.Message.Contains("IfJsTruthy", StringComparison.Ordinal))
    expect
        "F# semantic validation flags JS structural nodes and JS-bool If"
        (hasJsWarning && hasJsBoolIfWarning)

let private testStrictFSharpSemanticValidationFlagsForeignCalls () =
    let helper = src "helper"
    let runtimeCall =
        HL.RuntimeCall(HL.Var helper, [intLit 1L])
    let jsCall =
        HL.JsCall(HL.Var helper, [intLit 1L])
    let fsharpCall =
        HL.FSharpCall(HL.Var helper, [intLit 1L])
    let runtimeWarnings =
        HL.validateSemantics HL.fsharpSemanticValidationOptions runtimeCall
    let strictJsCallWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions jsCall
    let strictFSharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions fsharpCall
    let hasRuntimeCallWarning =
        runtimeWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.RuntimeCallSemanticWarning
            && warning.Node = "RuntimeCall")
    let jsCallRequireFails =
        try
            HL.requireSemantics HL.strictFSharpSemanticValidationOptions "strict-fsharp-js-call-test" jsCall |> ignore
            false
        with _ ->
            true
    let runtimeCallRequireFails =
        try
            HL.requireSemantics HL.fsharpSemanticValidationOptions "fsharp-runtime-call-test" runtimeCall |> ignore
            false
        with _ ->
            true
    let publicRequireAcceptsFSharpCall =
        try
            HL.requireFSharpSemantics "public-fsharp-boundary-fsharp-call-test" fsharpCall |> ignore
            true
        with _ ->
            false
    expect
        "F# semantic validation flags JS and runtime calls without rejecting FSharpCall"
        (hasRuntimeCallWarning
         && not (List.isEmpty strictJsCallWarnings)
         && jsCallRequireFails
         && runtimeCallRequireFails
         && publicRequireAcceptsFSharpCall
         && List.isEmpty strictFSharpWarnings)

let private testFSharpBoolConditionSemanticsAreExplicit () =
    let cond = src "cond"
    let expr =
        HL.IfFSharpBool(
            HL.Var cond,
            HL.fsharpBuiltin "fsharp_array_len_smi" [intLit 0L],
            intLit 0L)
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node = "IfFSharpBool")
    expect
        "F# bool condition is explicit F# semantics and survives HighLang optimization"
        (HL.conditionSemantics optimized = Some HL.FSharpBoolCondition
         && HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects)

let private testFSharpBoolConditionLowersToRawCoreBoundary () =
    let cond = src "cond"
    let expr =
        HL.IfFSharpBool(
            HL.Var cond,
            intLit 10L,
            intLit 20L)
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    let lowersToRawCoreBranch =
        match core.Main with
        | C.TIfRawBool(C.EVar cond', C.THalt(C.ELit 10L), C.THalt(C.ELit 20L)) ->
            cond' = cond
        | _ ->
            false
    let doesNotBecomeJsBoolBranch =
        match core.Main with
        | C.TIfJsBool _ -> false
        | _ -> true
    expect
        "F# bool condition lowers to raw Core branch only at HighLang-to-Core boundary"
        (HL.conditionSemantics optimized = Some HL.FSharpBoolCondition
         && HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && lowersToRawCoreBranch
         && doesNotBecomeJsBoolBranch)

let private testJsTruthyConditionNormalizesBeforeCoreJsBoolBranch () =
    let expr =
        HL.IfJsTruthy(
            intLit 0L,
            intLit 10L,
            intLit 20L)
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = expr }
    let hasJsBoolBranchWithExplicitToBoolean =
        match core.Main with
        | C.TIfJsBool(C.ESemanticBuiltin({ Domain = domain; Name = "js_not" }, [C.ESemanticBuiltin({ Domain = innerDomain; Name = "js_not" }, _)]), _, _) ->
            domain = HL.JavaScriptSemantics && innerDomain = HL.JavaScriptSemantics
        | _ ->
            false
    expect
        "JS truthy condition normalizes to explicit JS bool before Core branch"
        (hasJsBoolBranchWithExplicitToBoolean
         && coreTermHasSemanticBuiltin HL.JavaScriptSemantics "js_not" core.Main)

let private testFSharpBoolUnarySemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpBoolUnary HL.BoolNot,
            [HL.Var(src "value")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# bool unary op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasPrim (ICmp(W64, Eq)) core.Main)

let private testFSharpIntUnarySemanticsLowerAtCoreBoundary () =
    let negExpr =
        HL.FSharpOp(
            HL.FSharpIntUnary(W32, false, HL.IntNeg),
            [HL.Var(src "value")])
    let absExpr =
        HL.FSharpOp(
            HL.FSharpIntUnary(W32, false, HL.IntAbs),
            [HL.Var(src "value")])
    let negOptimized = Js.IR.HighLangOptimize.optimizeExpr negExpr
    let absOptimized = Js.IR.HighLangOptimize.optimizeExpr absExpr
    let fsharpWarnings expr =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions expr
    let jsWarnings expr =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions expr
    let jsRejects =
        jsWarnings negOptimized @ jsWarnings absOptimized
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let negCore =
        Js.IR.HLToCore.convert { HL.Module.Main = negOptimized }
    let absCore =
        Js.IR.HLToCore.convert { HL.Module.Main = absOptimized }
    expect
        "F# int unary op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain negOptimized = HL.FSharpSemantics
         && HL.exprNodeSemanticDomain absOptimized = HL.FSharpSemantics
         && List.isEmpty (fsharpWarnings negOptimized)
         && List.isEmpty (fsharpWarnings absOptimized)
         && jsRejects
         && coreTermHasPrim (ISub W32) negCore.Main
         && coreTermHasPrim (IShr W32) absCore.Main
         && coreTermHasPrim (IXor W32) absCore.Main
         && coreTermHasPrim (ISub W32) absCore.Main)

let private testFSharpIntMinMaxSemanticsLowerAtCoreBoundary () =
    let signedMin =
        HL.FSharpOp(
            HL.FSharpIntMinMax(W32, false, HL.IntMin),
            [HL.Var(src "left"); HL.Var(src "right")])
    let unsignedMax =
        HL.FSharpOp(
            HL.FSharpIntMinMax(W32, true, HL.IntMax),
            [HL.Var(src "left"); HL.Var(src "right")])
    let signedMinOptimized = Js.IR.HighLangOptimize.optimizeExpr signedMin
    let unsignedMaxOptimized = Js.IR.HighLangOptimize.optimizeExpr unsignedMax
    let fsharpWarnings expr =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions expr
    let jsWarnings expr =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions expr
    let jsRejects =
        jsWarnings signedMinOptimized @ jsWarnings unsignedMaxOptimized
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let signedCore =
        Js.IR.HLToCore.convert { HL.Module.Main = signedMinOptimized }
    let unsignedCore =
        Js.IR.HLToCore.convert { HL.Module.Main = unsignedMaxOptimized }
    expect
        "F# int min/max op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain signedMinOptimized = HL.FSharpSemantics
         && HL.exprNodeSemanticDomain unsignedMaxOptimized = HL.FSharpSemantics
         && List.isEmpty (fsharpWarnings signedMinOptimized)
         && List.isEmpty (fsharpWarnings unsignedMaxOptimized)
         && jsRejects
         && coreTermHasPrim (ICmp(W32, Lt)) signedCore.Main
         && coreTermHasPrim (ICmpU(W32, Gt)) unsignedCore.Main
         && coreTermHasPrim (IAnd W32) signedCore.Main
         && coreTermHasPrim (IOr W32) signedCore.Main
         && coreTermHasPrim (IXor W32) signedCore.Main)

let private testFSharpFieldAccessSemanticsAreExplicit () =
    let receiver = src "record"
    let expr =
        HL.FSharpFieldGet(
            HL.FSharpPrivateImmutableFieldGetUnchecked,
            HL.Var receiver,
            intLit 1L)
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpFieldGet", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# field access is explicit F# semantics and lowers to an F# semantic builtin"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasSemanticBuiltin
                HL.FSharpSemantics
                "fsharp_private_immutable_field_get_unchecked"
                core.Main)

let private testFSharpFloatUnarySemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpFloatUnary HL.FloatNeg,
            [HL.Var(src "value")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float unary op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasPrim (IXor W64) core.Main)

let private testFSharpFloatBinarySemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpFloatBinary HL.FloatMul,
            [HL.Var(src "left"); HL.Var(src "right")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float binary op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasIntrinsic FloatMul core.Main)

let private testFSharpIntToFloatSemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpIntToFloat64(W32, false),
            [HL.Var(src "value")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# int-to-float conversion remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasIntrinsic FloatFromInt core.Main)

let private testFSharpFloatCompareSemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpFloatCompare Eq,
            [HL.Var(src "left"); HL.Var(src "right")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float compare op remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasIntrinsic FloatCmp core.Main)

let private testFSharpFloatPredicateSemanticsLowerAtCoreBoundary () =
    let isNaN =
        HL.FSharpOp(
            HL.FSharpFloatPredicate HL.FloatIsNaN,
            [HL.Var(src "value")])
    let isInfinity =
        HL.FSharpOp(
            HL.FSharpFloatPredicate HL.FloatIsInfinity,
            [HL.Var(src "value")])
    let expr = HL.Seq(isNaN, isInfinity)
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float predicates remain F# semantics until HighLang-to-Core lowering"
        (HL.collectSemanticDomains optimized |> Set.contains HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasPrim (IAnd W64) core.Main
         && coreTermHasPrim (IShrU W64) core.Main
         && coreTermHasPrim (ICmp(W64, Eq)) core.Main
         && coreTermHasPrim (ICmp(W64, Ne)) core.Main)

let private testFSharpFloatToIntSemanticsLowerAtCoreBoundary () =
    let expr =
        HL.FSharpOp(
            HL.FSharpFloatToInt64,
            [HL.Var(src "value")])
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float-to-int conversion remains F# semantics until HighLang-to-Core lowering"
        (HL.exprNodeSemanticDomain optimized = HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasIntrinsic FloatToInt core.Main)

let private testFSharpFloatMathSemanticsLowerAtCoreBoundary () =
    let unaryAcos =
        HL.FSharpOp(
            HL.FSharpFloatUnaryMath HL.FloatMathAcos,
            [HL.Var(src "value")])
    let unaryFloor =
        HL.FSharpOp(
            HL.FSharpFloatUnaryMath HL.FloatMathFloor,
            [HL.Var(src "value")])
    let unaryRound =
        HL.FSharpOp(
            HL.FSharpFloatUnaryMath HL.FloatMathRound,
            [HL.Var(src "value")])
    let unaryTrunc =
        HL.FSharpOp(
            HL.FSharpFloatUnaryMath HL.FloatMathTrunc,
            [HL.Var(src "value")])
    let unaryAbs =
        HL.FSharpOp(
            HL.FSharpFloatUnaryMath HL.FloatMathAbs,
            [HL.Var(src "value")])
    let binaryAtan2 =
        HL.FSharpOp(
            HL.FSharpFloatBinaryMath HL.FloatMathAtan2,
            [HL.Var(src "left"); HL.Var(src "right")])
    let binaryPow =
        HL.FSharpOp(
            HL.FSharpFloatBinaryMath HL.FloatMathPow,
            [HL.Var(src "left"); HL.Var(src "right")])
    let expr =
        HL.Seq(
            unaryAcos,
            HL.Seq(
                unaryFloor,
                HL.Seq(
                    unaryRound,
                    HL.Seq(
                        unaryTrunc,
                        HL.Seq(unaryAbs, HL.Seq(binaryAtan2, binaryPow))))))
    let optimized = Js.IR.HighLangOptimize.optimizeExpr expr
    let fsharpWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions optimized
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions optimized
    let jsRejects =
        jsWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics
            && warning.Node.StartsWith("FSharpOp", StringComparison.Ordinal))
    let core =
        Js.IR.HLToCore.convert { HL.Module.Main = optimized }
    expect
        "F# float math ops remain F# semantics until HighLang-to-Core lowering"
        (HL.collectSemanticDomains optimized |> Set.contains HL.FSharpSemantics
         && List.isEmpty fsharpWarnings
         && jsRejects
         && coreTermHasIntrinsic FloatAcos core.Main
         && coreTermHasIntrinsic FloatFloor core.Main
         && coreTermHasIntrinsic FloatNearest core.Main
         && coreTermHasIntrinsic FloatTrunc core.Main
         && coreTermHasPrim (IAnd W64) core.Main
         && coreTermHasIntrinsic FloatAtan2 core.Main
         && coreTermHasIntrinsic FloatPow core.Main)

let private testJavaScriptSemanticValidationFlagsFSharpNodes () =
    let obj = src "obj"
    let helper = src "helper"
    let expr =
        HL.IfJsBool(
            HL.JsPropGet(HL.Var obj, "slice"),
            HL.Seq(
                HL.JsCall(HL.Var (src "jsHelper"), [HL.Var obj]),
                HL.Seq(
                    HL.FSharpCall(
                        HL.Var helper,
                        [HL.fsharpBuiltin "fsharp_array_len_smi" [HL.Var obj]]),
                    HL.FSharpOp(HL.FSharpIntBinary(W32, false, HL.IntAdd), [intLit 1L; intLit 2L]))),
            intLit 0L)
    let warnings = HL.validateSemantics HL.javaScriptSemanticValidationOptions expr
    let hasFSharpWarning =
        warnings
        |> List.exists (fun warning ->
            warning.Kind = HL.DisallowedSemanticDomain
            && warning.Domain = Some HL.FSharpSemantics)
    let hasJsBoolIfWarning =
        warnings
        |> List.exists (fun warning ->
            warning.Kind = HL.JsBoolValueConditionWarning)
    let requireFails =
        try
            HL.requireSemantics HL.javaScriptSemanticValidationOptions "js-boundary-test" expr |> ignore
            false
        with _ ->
            true
    expect
        "JS semantic validation flags F# nodes without warning on JS-bool If"
        (hasFSharpWarning && not hasJsBoolIfWarning && requireFails)

let private testJavaScriptSemanticValidationFlagsRuntimeCall () =
    let helper = src "helper"
    let runtimeCall =
        HL.RuntimeCall(HL.Var helper, [intLit 1L])
    let jsCall =
        HL.JsCall(HL.Var helper, [intLit 1L])
    let runtimeWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions runtimeCall
    let jsWarnings =
        HL.validateSemantics HL.javaScriptSemanticValidationOptions jsCall
    let hasRuntimeCallWarning =
        runtimeWarnings
        |> List.exists (fun warning ->
            warning.Kind = HL.RuntimeCallSemanticWarning
            && warning.Node = "RuntimeCall")
    let runtimeRequireFails =
        try
            HL.requireSemantics HL.javaScriptSemanticValidationOptions "js-runtime-call-test" runtimeCall |> ignore
            false
        with _ ->
            true
    expect
        "JS semantic validation flags runtime calls without rejecting JsCall"
        (hasRuntimeCallWarning && runtimeRequireFails && List.isEmpty jsWarnings)

let private testSemanticDomainClassifierCarriesThroughLowerPrimops () =
    expect
        "semantic classifier is available on CPS, linear CPS, and LowIR primops"
        (CpsConvert.cpsPrimSemanticDomain (CpsConvert.CpsSemanticBuiltin(HL.semanticBuiltinRef HL.JavaScriptSemantics "method_str_slice")) = HL.JavaScriptSemantics
         && CpsConvert.cpsPrimSemanticDomain (CpsConvert.CpsJsOp JsAdd) = HL.JavaScriptSemantics
         && Linearity.lprimSemanticDomain (Linearity.LSemanticBuiltin(HL.semanticBuiltinRef HL.FSharpSemantics "fsharp_array_len_smi")) = HL.FSharpSemantics
         && Linearity.lprimSemanticDomain (Linearity.LOp(IAdd W64)) = HL.MachineSemantics
         && LowIR.primopSemanticDomain (LowIR.LowSemanticBuiltin(HL.semanticBuiltinRef HL.SharedAbiSemantics "hidden_slot_get")) = HL.SharedAbiSemantics
         && LowIR.primopSemanticDomain (LowIR.LowBuiltin "hidden_slot_get") = HL.UnknownSemantics
         && LowIR.primopSemanticDomain (LowIR.LowJsOp JsStrictEq) = HL.JavaScriptSemantics)

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  HighLang Optimize Tests"
    printfn "=========================================="
    [ testShortCircuitAndWhileCondition
      testShortCircuitAndPreservesFSharpConditionSemantics
      testLowercaseLiteralTestRewrite
      testIntegerIfFoldKeepsSemanticsBounded
      testExplicitConditionFormsFoldOnlyCanonicalRawBoolLiterals
      testWhileHelpersRequireExplicitConditionSemantics
      testSemanticDomainClassifierKeepsLanguageBoundariesVisible
      testJavaScriptFrontendBuiltinRejectsWrongOrUnknownDomains
      testFSharpFrontendBuiltinRejectsWrongOrUnknownDomains
      testFSharpSemanticOpsSurviveHighLangOptimization
      testSemanticValidationRejectsBuiltinDomainMismatch
      testHighLangOptimizationRejectsSemanticBuiltinDomainMismatch
      testOptimizerCreatedBuiltinsCarryExplicitSemanticDomains
      testRuntimeBuiltinRewritePreservesSemanticDomains
      testBatchBuiltinRewriteUsesExplicitRuntimeLinkBoundary
      testHighLangDoesNotInferFSharpListWrapperSemantics
      testHighLangToCoreRejectsUnknownSemanticBuiltinAtBoundary
      testCoreUniquifyRejectsLegacyBuiltinsAtBoundary
      testClosureConvertRejectsLegacyCoreBuiltinsAtBoundary
      testCoreToCfgRejectsLegacyBuiltinsAtBoundary
      testCoreToCfgRejectsSemanticBuiltinDomainMismatch
      testCfgToCpsRejectsLegacyBuiltinsAtBoundary
      testCfgToCpsRejectsSemanticBuiltinDomainMismatch
      testCpsToLinearRejectsLegacyBuiltinsAtBoundary
      testLinearToLowRejectsLegacyBuiltinsAtBoundary
      testSemanticBuiltinDomainSurvivesToLinearCps
      testDirectJsCallStaysExplicitThroughPipeline
      testWasmCallHasExplicitSemanticsAndLowersToCoreCall
      testWasmSemanticValidationRejectsForeignFrontendNodes
      testComputedJsCallDoesNotBecomeRawDirectCall
      testKnownJsClosureVarCallStaysJsSpecific
      testInternalClosureCallUsesDirectAbiUnderJsConvention
      testRuntimeCallKeepsRawIndirectAbiThroughClosureConversion
      testFSharpCallKeepsFSharpSemanticsUntilClosureConversion
      testFSharpSemanticValidationFlagsJsStructuralAndJsBoolIf
      testStrictFSharpSemanticValidationFlagsForeignCalls
      testFSharpBoolConditionSemanticsAreExplicit
      testFSharpBoolConditionLowersToRawCoreBoundary
      testJsTruthyConditionNormalizesBeforeCoreJsBoolBranch
      testFSharpBoolUnarySemanticsLowerAtCoreBoundary
      testFSharpIntUnarySemanticsLowerAtCoreBoundary
      testFSharpIntMinMaxSemanticsLowerAtCoreBoundary
      testFSharpFieldAccessSemanticsAreExplicit
      testFSharpFloatUnarySemanticsLowerAtCoreBoundary
      testFSharpFloatBinarySemanticsLowerAtCoreBoundary
      testFSharpIntToFloatSemanticsLowerAtCoreBoundary
      testFSharpFloatCompareSemanticsLowerAtCoreBoundary
      testFSharpFloatPredicateSemanticsLowerAtCoreBoundary
      testFSharpFloatToIntSemanticsLowerAtCoreBoundary
      testFSharpFloatMathSemanticsLowerAtCoreBoundary
      testJavaScriptSemanticValidationFlagsFSharpNodes
      testJavaScriptSemanticValidationFlagsRuntimeCall
      testSemanticDomainClassifierCarriesThroughLowerPrimops ]
    |> List.sumBy (fun test -> test ())

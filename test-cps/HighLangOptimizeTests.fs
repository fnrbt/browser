module TestCps.HighLangOptimizeTests

open Js.IR
open Js.IR.Types
open Js.IR.Ident

module HL = Js.IR.HighLang

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let private strLit s = HL.Lit(HL.LString s)
let private intLit n = HL.Lit(HL.LInt n)

let private literalStringArgs value literal =
    value
    :: intLit (int64 (String.length literal))
    :: (literal |> Seq.map (fun ch -> intLit (int64 (int ch))) |> Seq.toList)

let rec private containsBuiltin name expr =
    let many xs = xs |> List.exists (containsBuiltin name)
    match expr with
    | HL.Builtin(name', args) -> name' = name || many args
    | HL.Lit _ | HL.Var _ | HL.Continue _ | HL.Rethrow _ -> false
    | HL.Let(_, value, body) -> containsBuiltin name value || containsBuiltin name body
    | HL.Set(_, value) -> containsBuiltin name value
    | HL.LetRec(bindings, body) ->
        containsBuiltin name body || (bindings |> List.exists (fun (_, _, _, body) -> containsBuiltin name body))
    | HL.Lambda(_, _, body) -> containsBuiltin name body
    | HL.Seq(a, b) -> containsBuiltin name a || containsBuiltin name b
    | HL.IfJsBool(c, t, e)
    | HL.IfRawBool(c, t, e)
    | HL.IfJsTruthy(c, t, e) -> containsBuiltin name c || containsBuiltin name t || containsBuiltin name e
    | HL.Block body | HL.Loop body -> containsBuiltin name body
    | HL.Break(_, values) | HL.Return values -> many values
    | HL.Op(_, args)
    | HL.JsOp(_, args)
    | HL.Intrinsic(_, args) -> many args
    | HL.Call(func, args) -> containsBuiltin name func || many args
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

let private testLowercaseLiteralTestRewrite () =
    let input = src "input"
    let lower = src "lower"
    let expr =
        HL.Let(
            [lower],
            HL.Builtin("method_str_toLowerCase", [HL.Builtin("method_str_trim", [HL.Var input])]),
            HL.IfRawBool(
                HL.Builtin("fsharp_string_starts_with_lit", literalStringArgs (HL.Var lower) "rgb("),
                intLit 1L,
                intLit 0L))

    let oldGate = System.Environment.GetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS")
    System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", "1")
    let optimized =
        try
            HighLangOptimize.optimizeExpr expr
        finally
            System.Environment.SetEnvironmentVariable("JS_HL_LOWERCASE_LITERAL_TESTS", oldGate)
    expect
        "lowercase temp feeding literal prefix test avoids ToLower"
        (containsBuiltin "fsharp_string_starts_with_lower_lit" optimized
         && containsBuiltin "method_str_trim" optimized
         && not (containsBuiltin "method_str_toLowerCase" optimized))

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

let private testSemanticDomainClassifierKeepsLanguageBoundariesVisible () =
    let obj = src "obj"
    let value = src "value"
    let expr =
        HL.Seq(
            HL.JsPropGet(HL.Var obj, "slice"),
            HL.Seq(
                HL.Builtin("fsharp_private_immutable_field_get_unchecked", [HL.Var value; intLit 0L]),
                HL.Seq(
                    HL.Builtin("hidden_slot_get", [HL.Var obj; intLit 1L]),
                    HL.Op(IAdd W64, [intLit 1L; intLit 2L]))))
    let domains = HL.collectSemanticDomains expr
    expect
        "HighLang semantic classifier distinguishes JS, F#, shared ABI, and machine ops"
        (HL.exprNodeSemanticDomain (HL.JsArrayGet(HL.Var obj, intLit 0L)) = HL.JavaScriptSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "method_str_slice" = Js.IR.BuiltinMetadata.JavaScriptBuiltinSemantics
         && Js.IR.BuiltinMetadata.semanticDomain "fsharp_array_new:gc=1" = Js.IR.BuiltinMetadata.FSharpBuiltinSemantics
         && Js.IR.BuiltinMetadata.isFSharpStaticStringLookupName "fsharp_static_string_string_map_tryfind:entities"
         && Js.IR.BuiltinMetadata.isFSharpCharPredicateName "fsharp_char_is_html_attr_name_ascii"
         && Js.IR.BuiltinMetadata.isLinearCseBuiltinName "fsharp_string_length_unchecked_value"
         && not (Js.IR.BuiltinMetadata.isLinearCseBuiltinName "arr_get_index")
         && Js.IR.BuiltinMetadata.isLowIrCseBuiltinName "arr_get_index"
         && Js.IR.BuiltinMetadata.hasOnlyDummyResult "fsharp_array_set"
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "str_concat" 2 |> Array.toList) = [true; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_string_char_code_at_unchecked" 2 |> Array.toList) = [true; false]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "fsharp_array_set" 3 |> Array.toList) = [true; false; true]
         && (Js.IR.BuiltinMetadata.builtinRootArgMask "unknown_scalar_helper" 2 |> Array.toList) = [false; false]
         && Js.IR.BuiltinMetadata.resultRootKind "heap_ref_from_abs_ptr" = Js.IR.BuiltinMetadata.ResultIsRoot
         && Js.IR.BuiltinMetadata.resultRootKind "arr_len_smi" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "dom_node_id" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "dom_weak_get" = Js.IR.BuiltinMetadata.ResultIsRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_static_string_rgba_map_tryfind:colors" = Js.IR.BuiltinMetadata.ResultIsNonRoot
         && Js.IR.BuiltinMetadata.resultRootKind "fsharp_static_string_string_map_tryfind:entities" = Js.IR.BuiltinMetadata.ResultRootUnknown
         && HL.builtinSemanticDomain "method_str_slice" = HL.JavaScriptSemantics
         && HL.builtinSemanticDomain "fsharp_array_new:gc=1" = HL.FSharpSemantics
         && HL.builtinSemanticDomain "hidden_slot_get" = HL.SharedAbiSemantics
         && HL.builtinSemanticDomain "AllocPtr" = HL.RuntimeSemantics
         && Set.contains HL.JavaScriptSemantics domains
         && Set.contains HL.FSharpSemantics domains
         && Set.contains HL.SharedAbiSemantics domains
         && Set.contains HL.MachineSemantics domains)

let private testFSharpSemanticValidationFlagsJsStructuralAndJsBoolIf () =
    let obj = src "obj"
    let expr =
        HL.IfJsBool(
            HL.JsPropGet(HL.Var obj, "slice"),
            HL.Builtin("fsharp_array_len_smi", [HL.Var obj]),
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
            warning.Kind = HL.JsBoolValueConditionWarning)
    expect
        "F# semantic validation flags JS structural nodes and JS-bool If"
        (hasJsWarning && hasJsBoolIfWarning)

let private testSemanticDomainClassifierCarriesThroughLowerPrimops () =
    expect
        "semantic classifier is available on CPS, linear CPS, and LowIR primops"
        (CpsConvert.cpsPrimSemanticDomain (CpsConvert.CpsBuiltin "method_str_slice") = HL.JavaScriptSemantics
         && CpsConvert.cpsPrimSemanticDomain (CpsConvert.CpsJsOp JsAdd) = HL.JavaScriptSemantics
         && Linearity.lprimSemanticDomain (Linearity.LBuiltin "fsharp_array_len_smi") = HL.FSharpSemantics
         && Linearity.lprimSemanticDomain (Linearity.LOp(IAdd W64)) = HL.MachineSemantics
         && LowIR.primopSemanticDomain (LowIR.LowBuiltin "hidden_slot_get") = HL.SharedAbiSemantics
         && LowIR.primopSemanticDomain (LowIR.LowJsOp JsStrictEq) = HL.JavaScriptSemantics)

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  HighLang Optimize Tests"
    printfn "=========================================="
    [ testShortCircuitAndWhileCondition
      testLowercaseLiteralTestRewrite
      testIntegerIfFoldKeepsSemanticsBounded
      testExplicitConditionFormsFoldOnlyCanonicalRawBoolLiterals
      testSemanticDomainClassifierKeepsLanguageBoundariesVisible
      testFSharpSemanticValidationFlagsJsStructuralAndJsBoolIf
      testSemanticDomainClassifierCarriesThroughLowerPrimops ]
    |> List.sumBy (fun test -> test ())

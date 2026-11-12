/// A function's calling convention - does it take a receiver, does it take a
/// closure environment - is DATA on the function definition, set by whoever
/// creates the function. These tests pin that no stage reads it off a name:
/// every one of them uses parameter names chosen to mislead a name test.
module TestCps.FunConvTests

open Microsoft.FSharp.Quotations
open Js.IR.Types
open Js.IR.Ident

module Ident = Js.IR.Ident
module HL = Js.IR.HighLang
module L = Js.IR.Linearity
module Low = Js.IR.LowIR
module JsHeap = Js.QuoteLang.JsHeap

let mutable private failures = 0

let private expect name condition =
    if condition then
        printfn "  PASS: %s" name
    else
        printfn "  FAIL: %s" name
        failures <- failures + 1

let private gen = Ident.gen
let private intLit (n: int64) = HL.Lit(HL.LInt n)

let private linearize (main: HL.Expr) : L.LProgram =
    { HL.Module.Main = main } |> Js.IR.Pipeline.compile |> L.linearizeProgram

let private linearFun (name: Ident) (prog: L.LProgram) : L.LFunDef =
    match prog.Functions |> List.tryFind (fun f -> f.Name = name) with
    | Some f -> f
    | None ->
        failwithf "function %s not in linear program (have: %s)" (Ident.toLabel name)
            (prog.Functions |> List.map (fun f -> Ident.toLabel f.Name) |> String.concat ", ")

let private lowFun (name: Ident) (prog: Low.Program) : Low.FunDef =
    prog.Functions |> List.find (fun f -> f.Name = Ident.toLabel name)

let private bodyText (f: L.LFunDef) = L.prettyExpr "" f.Body

// ---------------------------------------------------------------------------
// The convention is what the producer declared, whatever the names say
// ---------------------------------------------------------------------------

/// Parameters named exactly like the old receiver / env conventions, on a
/// function its producer declared plain.
let private testMisleadingNamesOnPlainFunction () =
    let f = gen "plainHelper"
    let p0, p1 = gen "thisArg", gen "env"
    let main =
        HL.LetRec(
            [f, HL.Params.plain [p0; p1], None, HL.Return [HL.Op(IAdd W64, [HL.Var p0; HL.Var p1])]],
            HL.PlainClosureCall(HL.Var f, [intLit 1L; intLit 2L]))
    let linear = linearize main
    let lf = linearFun f linear
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    let lowF = lowFun f low
    expect
        "a plain function with parameters named `thisArg` and `env` takes neither a receiver nor an env"
        (lf.Conv = FunConv.plain
         && lf.Params.Length = 2
         && not lowF.ThisParam
         && not lowF.EnvParam)

/// The same function with its first parameter named `env` only.
let private testEnvNamedFirstParameter () =
    let f = gen "plainHelper"
    let p0 = gen "env_cache"
    let main =
        HL.LetRec(
            [f, HL.Params.plain [p0], None, HL.Return [HL.Var p0]],
            HL.PlainClosureCall(HL.Var f, [intLit 1L]))
    let linear = linearize main
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    expect
        "a first parameter named `env_cache` is an ordinary parameter"
        ((linearFun f linear).Conv = FunConv.plain && not (lowFun f low).EnvParam)

/// A receiver is whatever the producer says it is.
let private testDeclaredReceiverWithUnrelatedName () =
    let f = gen "method"
    let receiver, x = gen "banana", gen "x"
    let main =
        HL.LetRec(
            [f, HL.Params.withThis receiver [x], None, HL.Return [HL.Var x]],
            HL.JsCall(HL.Var f, [HL.Lit HL.LUndefined; intLit 7L]))
    let linear = linearize main
    let lf = linearFun f linear
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    expect
        "a declared receiver named `banana` is the receiver"
        (lf.Conv = FunConv.withThis
         && FunConv.thisParam lf.Conv lf.Params = Some receiver
         && (lowFun f low).ThisParam
         && not (lowFun f low).EnvParam)

// ---------------------------------------------------------------------------
// Passes that introduce a parameter record that they did
// ---------------------------------------------------------------------------

/// Closure conversion gives an escaping function its env parameter - after the
/// receiver when there is one - and says so in the function's convention.
let private testClosureConversionRecordsEnv () =
    let m, p = gen "escapingMethod", gen "escapingPlain"
    let self, a, b, captured = gen "self", gen "a", gen "b", gen "captured"
    let main =
        HL.Let(
            [captured],
            intLit 5L,
            HL.LetRec(
                [ m, HL.Params.withThis self [a], None, HL.Return [HL.Op(IAdd W64, [HL.Var a; HL.Var captured])]
                  p, HL.Params.plain [b], None, HL.Return [HL.Op(IAdd W64, [HL.Var b; HL.Var captured])] ],
                HL.JsNewArray [HL.Var m; HL.Var p]))
    let linear = linearize main
    let lm, lp = linearFun m linear, linearFun p linear
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    expect
        "closure conversion records the env parameter it introduces, after the receiver"
        (lm.Conv = { HasThis = true; HasEnv = true }
         && FunConv.thisParam lm.Conv lm.Params = Some self
         && List.tryItem 1 lm.Params = FunConv.envParam lm.Conv lm.Params
         && lm.Params.Length = 3
         && lp.Conv = { HasThis = false; HasEnv = true }
         && List.tryHead lp.Params = FunConv.envParam lp.Conv lp.Params
         && lp.Params.Length = 2)
    expect
        "lowering takes the frame shape from the recorded convention"
        ((lowFun m low).ThisParam && (lowFun m low).EnvParam && not (lowFun m low).DirectCallAbi
         && not (lowFun p low).ThisParam && (lowFun p low).EnvParam && (lowFun p low).DirectCallAbi)

let private testAddEnvIsExplicit () =
    let env = gen "whatever"
    let conv, pars = FunConv.addEnv env FunConv.withThis [gen "r"; gen "x"]
    let conv2, pars2 = FunConv.addEnv env FunConv.plain [gen "x"]
    let twice =
        try
            FunConv.addEnv env conv pars |> ignore
            false
        with _ -> true
    expect
        "FunConv.addEnv places the env after the receiver, records it, and refuses to add a second one"
        (conv = { HasThis = true; HasEnv = true }
         && pars = [gen "r"; env; gen "x"]
         && conv2 = { HasThis = false; HasEnv = true }
         && pars2 = [env; gen "x"]
         && FunConv.addEnvArg 0 FunConv.withThis [1; 2] = [1; 0; 2]
         && FunConv.addEnvArg 0 FunConv.plain [1; 2] = [0; 1; 2]
         && twice)

// ---------------------------------------------------------------------------
// A call through a closure states the callee's convention
// ---------------------------------------------------------------------------

/// `caller` reaches its sibling `callee` only through a captured closure
/// variable. The callee is named at the call, so closure conversion writes the
/// callee's convention into the call node; lowering recovers nothing.
let private closureCallProgram (calleeParams: Ident list -> HL.Params) =
    let callee, caller = gen "calleeFn", gen "callerFn"
    let r, x, y, captured = gen "r", gen "x", gen "y", gen "captured"
    let main =
        HL.Let(
            [captured],
            intLit 5L,
            HL.LetRec(
                [callee, calleeParams [r; x], None, HL.Return [HL.Op(IAdd W64, [HL.Var x; HL.Var captured])]],
                HL.LetRec(
                    [caller, HL.Params.plain [y], None, HL.Return [HL.PlainClosureCall(HL.Var callee, [HL.Var y; HL.Var y])]],
                    HL.JsNewArray [HL.Var callee; HL.Var caller])))
    let linear = linearize main
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    linearFun callee linear, linearFun caller linear, lowFun caller low

let private testNamedCallThroughCapturedClosureOfReceiverFunction () =
    let withReceiver (ps: Ident list) = HL.Params.withThis ps.Head ps.Tail
    let callee, caller, lowCaller = closureCallProgram withReceiver
    let text = bodyText caller
    let lowText = sprintf "%A" lowCaller.Body
    expect
        "a named call to a receiver-taking function through a captured closure uses the JS closure protocol"
        (callee.Conv = { HasThis = true; HasEnv = true }
         && text.Contains "js_closure_call"
         && not (text.Contains "internal_closure_call")
         && lowText.Contains "JsCallIndirect")

let private testNamedCallThroughCapturedClosureOfPlainFunction () =
    let callee, caller, lowCaller = closureCallProgram HL.Params.plain
    let text = bodyText caller
    let lowText = sprintf "%A" lowCaller.Body
    expect
        "a named call to a plain function through a captured closure uses the plain closure protocol"
        (callee.Conv = { HasThis = false; HasEnv = true }
         && text.Contains "internal_closure_call"
         && not (text.Contains "js_closure_call")
         && lowText.Contains "CallIndirect"
         && not (lowText.Contains "JsCallIndirect"))

/// A callee that cannot be named: a function-typed parameter. It gets the one
/// plain closure protocol (closure first, then the arguments) - there is no
/// callee-dependent choice left to get wrong.
let private testUnknownCalleeUsesThePlainClosureProtocol () =
    let apply, fn, x = gen "applyFn", gen "fn", gen "x"
    let main =
        HL.LetRec(
            [apply, HL.Params.plain [fn; x], None, HL.Return [HL.PlainClosureCall(HL.Var fn, [HL.Var x])]],
            HL.PlainClosureCall(HL.Var apply, [intLit 0L; intLit 1L]))
    let linear = linearize main
    let low = Js.IR.LowerToLowIR.lowerProgram linear true false
    let text = bodyText (linearFun apply linear)
    let lowText = sprintf "%A" (lowFun apply low).Body
    let rec closureCallArgs (e: L.LExpr) =
        match e with
        | L.LLetCont(_, _, _, contBody, body) ->
            match closureCallArgs contBody with
            | Some n -> Some n
            | None -> closureCallArgs body
        | L.LInternalClosureCall(_, _, args, _) -> Some args.Length
        | L.LLetVal(_, _, body) | L.LLetPrim(_, _, _, body) -> closureCallArgs body
        | _ -> None
    expect
        "a call through a function-typed variable uses the one plain closure protocol"
        (text.Contains "internal_closure_call"
         && closureCallArgs (linearFun apply linear).Body = Some 1
         && lowText.Contains "CallIndirect"
         && not (lowText.Contains "JsCallIndirect"))

// ---------------------------------------------------------------------------
// QuoteLang: the receiver comes from how a function is registered
// ---------------------------------------------------------------------------

let private compileQuotation (q: Expr<JsHeap.Value>) : HL.Expr =
    Js.QuoteLang.Compile.compileGcQuotation q.Raw

/// All LetRec bindings of an HL expression, by function label.
let private hlBindings (expr: HL.Expr) : Map<string, HL.Params> =
    let found = System.Collections.Generic.Dictionary<string, HL.Params>()
    let rec walk (e: HL.Expr) =
        match e with
        | HL.LetRec(bindings, body) ->
            for (name, ps, _, b) in bindings do
                found.[Ident.name name] <- ps
                walk b
            walk body
        | HL.Let(_, value, body) ->
            walk value
            walk body
        | HL.Seq(a, b) ->
            walk a
            walk b
        | _ -> ()
    walk expr
    found |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq

let private compileFailure (q: Expr<JsHeap.Value>) : string option =
    try
        compileQuotation q |> ignore
        None
    with ex -> Some ex.Message

let private testQuoteLangReceiverComesFromRegistration () =
    let hl =
        compileQuotation
            <@
                // Registered with JavaScript: its first parameter is the receiver,
                // though nothing in its name says so.
                let registered (_this: JsHeap.Value) (value: JsHeap.Value) : JsHeap.Value = value
                // NOT registered: an ordinary helper, though its first parameter is
                // called `thisArg`.
                let helper (thisArg: JsHeap.Value) (value: JsHeap.Value) : JsHeap.Value =
                    JsHeap.concat (JsHeap.toString thisArg) (JsHeap.toString value)
                JsHeap.setGlobal
                    (JsHeap.nameLiteral "__registered")
                    (JsHeap.functionValue registered (JsHeap.nameLiteral "registered"))
                |> ignore
                helper (JsHeap.undefined ()) (JsHeap.undefined ())
            @>
    let bindings = hlBindings hl
    let registered = Map.tryFind "registered" bindings
    let helper = Map.tryFind "helper" bindings
    expect
        "QuoteLang: a function registered with JavaScript takes a receiver, whatever its first parameter is called"
        (match registered with
         | Some ps -> ps.This.IsSome && ps.Args.Length = 1
         | None -> false)
    expect
        "QuoteLang: an unregistered helper takes no receiver, even with a first parameter called `thisArg`"
        (match helper with
         | Some ps -> ps.This.IsNone && ps.Args.Length = 2
         | None -> false)

let private testQuoteLangRejectsUndeclaredReceiver () =
    let failure =
        compileFailure
            <@
                // JavaScript would pass `this` where this function expects a count.
                let countOnly (count: int64) : JsHeap.Value = JsHeap.int count
                JsHeap.setGlobal
                    (JsHeap.nameLiteral "__countOnly")
                    (JsHeap.functionValue countOnly (JsHeap.nameLiteral "countOnly"))
            @>
    expect
        "QuoteLang: registering a function whose first parameter is not a JS value is a compile-time error"
        (match failure with
         | Some message -> message.Contains "does not declare its receiver"
         | None -> false)

let private testQuoteLangRejectsMethodAsFunctionValue () =
    let failure =
        compileFailure
            <@
                let method_ (self: JsHeap.Value) (value: JsHeap.Value) : JsHeap.Value = value
                let applyTwice (f: JsHeap.Value -> JsHeap.Value -> JsHeap.Value) (v: JsHeap.Value) : JsHeap.Value =
                    f (f v v) v
                JsHeap.setGlobal
                    (JsHeap.nameLiteral "__method")
                    (JsHeap.functionValue method_ (JsHeap.nameLiteral "method"))
                |> ignore
                // A JS-callable function handed on as an F# function value: the
                // call inside `applyTwice` could not know its convention.
                applyTwice method_ (JsHeap.undefined ())
            @>
    expect
        "QuoteLang: using a JS-callable function as an F# function value is a compile-time error"
        (match failure with
         | Some message -> message.Contains "cannot also be used as an F# function value"
         | None -> false)

/// An unused direct helper is still emitted by the CFG pipeline. Its free
/// variables need capture parameters even though there is no call site.
let private testUnusedCapturingHelper () =
    let helper, captured, arg = gen "unusedCapture", gen "unusedValue", gen "unusedArg"
    let main =
        HL.Let([captured], intLit 37L,
            HL.LetRec(
                [helper, HL.Params.plain [arg], None, HL.Return [HL.Op(IAdd W64, [HL.Var captured; HL.Var arg])]],
                intLit 19L))
    let linear = linearize main
    let helperDef = linearFun helper linear
    Js.IR.LowerToLowIR.lowerProgram linear true false |> ignore
    expect "an unreferenced capturing helper has a capture parameter" (List.contains captured helperDef.Params)

/// Exercise the generated callbacks, including the identity of the captured
/// receiver and its payload after a chain of direct helper calls.
let private testQuoteLangTransitiveHelperCaptures () =
    let main =
        compileQuotation
            <@
                let operations = JsHeap.newObject ()
                let operation (receiver: JsHeap.Value) : JsHeap.Value = receiver
                JsHeap.set operations (JsHeap.nameLiteral "op") (JsHeap.functionValue operation (JsHeap.nameLiteral "op")) |> ignore
                JsHeap.set operations (JsHeap.nameLiteral "payload") (JsHeap.int 73L) |> ignore
                let lookup (name: JsHeap.Name) = JsHeap.get operations name
                let invoke (name: JsHeap.Name) = JsHeap.call0 (lookup name) operations
                let forward (name: JsHeap.Name) = invoke name
                let unused (name: JsHeap.Name) = invoke name
                let callback (_this: JsHeap.Value) : JsHeap.Value =
                    let nested (_receiver: JsHeap.Value) : JsHeap.Value =
                        forward (JsHeap.nameLiteral "op")
                    JsHeap.functionValue nested (JsHeap.nameLiteral "nested")
                let outer = JsHeap.functionValue callback (JsHeap.nameLiteral "callback")
                let inner = JsHeap.call0 outer (JsHeap.undefined ())
                let result = JsHeap.call0 inner (JsHeap.undefined ())
                if JsHeap.hasException () then JsHeap.int 10L
                elif JsHeap.strictEquals result operations <> JsHeap.bool true then JsHeap.int 11L
                elif JsHeap.kind (JsHeap.get result (JsHeap.nameLiteral "payload")) <> JsHeap.ValueKind.number then JsHeap.int 12L
                else JsHeap.get result (JsHeap.nameLiteral "payload")
            @>
    let jit = Js.Program.ensureJitInitialized ()
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    // The full compiler configures and patches function-table entries used by
    // closure calls; the LowIR-only test compiler does neither.
    let code = Js.Compile.Compile.compileProgramToMachineCode backend jit { HL.Module.Main = main }
    let fn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(code)
    let result = Js.Compile.Compile.runWithHeapNamed "cps-transitive-helper-captures" fn
    expect (sprintf "QuoteLang: nested callbacks retain helper captures and receiver identity (expected tagged 73, got 0x%X)" result) (result = ((73L <<< 3) ||| 1L))

let private testNestedLateBoxCapture () =
    for updateAfterCapture, expected in [false, 73L; true, 83L] do
        let outer, inner = gen "lateBoxOuter", gen "lateBoxInner"
        let arg, value, callback = gen "lateBoxArg", gen "lateBoxValue", gen "lateBoxCallback"
        let tagged n = intLit ((n <<< 3) ||| 1L)
        let finish =
            if updateAfterCapture then HL.Seq(HL.Set(value, tagged 83L), HL.Return [HL.Var inner])
            else HL.Return [HL.Var inner]
        let main =
            HL.LetRec(
                [outer, HL.Params.plain [arg], None,
                    HL.Let([value], tagged 0L,
                        HL.Seq(HL.Set(value, HL.Var arg),
                            HL.LetRec(
                                [inner, HL.Params.plain [], None, HL.Return [HL.Var value]],
                                finish)))],
                HL.Let([callback], HL.PlainClosureCall(HL.Var outer, [tagged 73L]),
                    HL.PlainClosureCall(HL.Var callback, [])))
        let jit = Js.Program.ensureJitInitialized ()
        let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
        let code = Js.Compile.Compile.compileProgramToMachineCode backend jit { HL.Module.Main = main }
        let fn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(code)
        let result = Js.Compile.Compile.runWithHeapNamed "cps-nested-late-box-capture" fn
        expect (sprintf "a returned closure retains nested initialization/update (update=%b)" updateAfterCapture)
            (result = ((expected <<< 3) ||| 1L))

let runAll () =
    printfn "FunConv tests"
    failures <- 0
    testMisleadingNamesOnPlainFunction ()
    testEnvNamedFirstParameter ()
    testDeclaredReceiverWithUnrelatedName ()
    testClosureConversionRecordsEnv ()
    testAddEnvIsExplicit ()
    testNamedCallThroughCapturedClosureOfReceiverFunction ()
    testNamedCallThroughCapturedClosureOfPlainFunction ()
    testUnknownCalleeUsesThePlainClosureProtocol ()
    testQuoteLangReceiverComesFromRegistration ()
    testUnusedCapturingHelper ()
    testQuoteLangTransitiveHelperCaptures ()
    testNestedLateBoxCapture ()
    testQuoteLangRejectsUndeclaredReceiver ()
    testQuoteLangRejectsMethodAsFunctionValue ()
    failures

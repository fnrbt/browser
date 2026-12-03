#load "FunctionBodies.fsx"

open System
open System.Diagnostics
open Js.Lang.Ast
open FunctionBodies

let equal label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

// Compare against the eager parse of the *original* program, not an eager reparse
// of the lazy slice: a span that points at the wrong declaration must not pass.
let inspect (source: string) =
    let roots = preparse source
    let index = eagerIndex source
    let rec walk (node: Summary) = seq {
        equal (sprintf "body %s@%d" node.Name node.Start) index.[node.Start] (materialize source node)
        yield node.Start
        for child in node.Children do yield! walk child
    }
    equal "all eager bodies visited exactly once" (index |> Map.toArray |> Array.map fst)
        (roots |> Seq.collect walk |> Seq.sort |> Seq.toArray)
    equal "top-level body order" (eager source) (roots |> Array.map (materialize source))
    roots

let facts (node: Summary) name free captured children =
    let names label expected actual = equal (name + " " + label) (List.sort expected) (Array.sort actual |> Array.toList)
    equal "declaration name" name node.Name
    names "free" free node.Free
    names "captured" captured node.Captured
    equal (name + " children") children (node.Children |> Array.map (fun n -> n.Name) |> Array.toList)

// Absolute UTF-16 spans, exclusive of trivia on either side. Two declarations
// with the same name in separate blocks force the check to use position, not name.
let prefix = "/* 😀 */\r\n"
let header = "function outer(x) {\r\n  { /* 🧭 */ "
let first = "function same() { return x; }"
let between = " }\r\n  { "
let second = "function same(y) { return y * 2; }"
let ending = " } return x; }"
let outer = header + first + between + second + ending
let gap = " // 🐈\r\n\t"
let last = "function last() { return 42; }"
let source = prefix + outer + gap + last + "\n"
let roots = inspect source
let checkSpan (node: Summary) start (text: string) =
    equal (node.Name + " offsets") (start, start + text.Length) (node.Start, node.Finish)
    equal (node.Name + " text") text (source.Substring(node.Start, node.Finish - node.Start))
equal "span roots" [|"outer"; "last"|] (roots |> Array.map (fun s -> s.Name))
facts roots.[0] "outer" [] ["x"] ["same"; "same"]
checkSpan roots.[0] prefix.Length outer
checkSpan roots.[0].Children.[0] (prefix.Length + header.Length) first
checkSpan roots.[0].Children.[1] (prefix.Length + header.Length + first.Length + between.Length) second
checkSpan roots.[1] (prefix.Length + outer.Length + gap.Length) last
equal "block boundaries in the AST" [Block [Nested "same"]; Block [Nested "same"]; Return (EVar "x")]
    (materialize source roots.[0]).Statements

let only source = inspect source |> Array.exactlyOne
let child (s: Summary) = Array.exactlyOne s.Children
let scoped = only """function scopes() {
    { let x = before; function a() { return x; } }
    { function b() { return x + ahead; } let ahead = 1; }
    return x;
}"""
// x is *both* captured in the first block and unbound outside it. The later
// declaration in the second block resolves ahead but must not resolve x.
facts scoped "scopes" ["before"; "x"] ["x"; "ahead"] ["a"; "b"]
facts scoped.Children.[0] "a" ["x"] [] []
facts scoped.Children.[1] "b" ["ahead"; "x"] [] []

let shadow = only "function grand(t) { function mid(t) { function deep() { return t + g; } return deep; } return mid; }"
facts shadow "grand" ["g"] [] ["mid"]
facts (child shadow) "mid" ["g"] ["t"] ["deep"]
facts (child (child shadow)) "deep" ["g"; "t"] [] []

let argumentsScope = only "function outer() { function inner() { { return arguments; } } return inner; }"
facts argumentsScope "outer" [] [] ["inner"]
facts (child argumentsScope) "inner" [] [] []

let siblings = only "function pair() { function one() { return two; } function two() { return one; } return one; }"
facts siblings "pair" [] ["one"; "two"] ["one"; "two"]
facts siblings.Children.[0] "one" ["two"] [] []
facts siblings.Children.[1] "two" ["one"] [] []

let props = "function props(src) { ({key:[target=fallback], short} = src); return {label:target, short}; }"
let propertySummary = only props
facts propertySummary "props" ["target"; "fallback"; "short"] [] []
equal "default, literal keys, shorthand and assignment target" [
    Expression (EAssign (EObject [PropName "key", EArray [EAssign (EVar "target", EVar "fallback")]; PropName "short", EVar "short"], EVar "src"))
    Return (EObject [PropName "label", EVar "target"; PropName "short", EVar "short"])
] (materialize props propertySummary).Statements

// The invalid declaration is nested and never invoked. Merely requesting the
// summary must reject it, with the eager diagnostic at the original offset.
let reject text marker =
    let src = prefix + "function unused(p) { " + text
    let diagnostic parse =
        try parse src; failwithf "accepted early error: %s" src
        with AssignmentGrammar.SliceError (p, message) -> p, message
    let expected = diagnostic (eager >> ignore)
    let position, message = diagnostic (preparse >> ignore)
    equal "early diagnostic" expected (position, message)
    if position < 0 || position > src.Length || String.IsNullOrWhiteSpace message then
        failwithf "invalid diagnostic %A for %s" (position, message) src
    match marker with
    | Some (token: string) -> equal "offending UTF-16 offset" (src.LastIndexOf(token, StringComparison.Ordinal)) position
    | None -> ()
reject "function cold() { [x] += y; } }" (Some "+=")
reject "function cold() { x + y = z; } }" (Some "=")
reject "function cold() { return 1 + ; } }" (Some ";")
let asi = only "function cold() { return 1 }"
equal "implicit terminator before closing brace" [Return(ENumber 1.0)] (materialize "function cold() { return 1 }" asi).Statements
reject "function cold() { return 1; }" None
reject "function cold(q) { let q = 3; } }" None
reject "function cold() { { let v = 1; let v = 2; } } }" None
reject "function cold() { function collision() {} let collision = 0; } }" None

// Invoke genuinely escaped closures. Node runs the same source text. The
// small evaluator below runs the materialized AST and is deliberately limited
// to the execution fixture; JS calls from the driver need not be in the grammar.
let factorySource = """function make(seed) {
    let value = seed;
    let bias = 1000;
    {
        function bridge(scale) {
            function step(delta) {
                value += delta * scale;
                return value + bias;
            }
            return step;
        }
        let bias = seed + 1;
        value += 2;
        return bridge;
    }
}"""
let factory = only factorySource
facts factory "make" [] ["value"; "bias"] ["bridge"]
facts (child factory) "bridge" ["value"; "bias"] ["scale"] ["step"]
facts (child (child factory)) "step" ["value"; "scale"; "bias"] [] []
equal "capture the inner bias, not the shadowed outer declaration"
    [factorySource.IndexOf("value = seed"),"value"; factorySource.IndexOf("bias = seed"),"bias"]
    (factory.CapturedBindings |> Array.sort |> Array.toList)

type Value = Num of float | Fn of (Value list -> Value) | Uninitialized
type Slot = { Current: Value ref; CanEscape: bool }
type Env = Map<string, Slot>
let number = function Num n -> n | _ -> failwith "expected number"
let invoke args = function Fn f -> f args | _ -> failwith "expected closure"
let rec eval (env: Env) = function
    | ENumber n -> Num n
    | EVar n ->
        match env.[n].Current.Value with Uninitialized -> failwith ("uninitialized " + n) | v -> v
    | EBinary (Add, a, b) -> Num (number (eval env a) + number (eval env b))
    | EBinary (Mul, a, b) -> Num (number (eval env a) * number (eval env b))
    | ECompoundAssign (AddAssign, EVar n, b) ->
        let value = Num (number (eval env (EVar n)) + number (eval env b))
        env.[n].Current.Value <- value
        value
    | e -> failwithf "outside execution fixture: %A" e

let rec close (parent: Env) (node: Summary) =
    // No parent pointer fallback: a missing transitive free name cannot be
    // recovered on invocation. Escaping siblings must share the same slot.
    let retained =
        node.Free |> Array.map (fun n ->
            let slot = parent.[n]
            if not slot.CanEscape then failwithf "%s needs uncaptured slot %s" node.Name n
            n, slot)
        |> Map.ofArray
    Fn (fun args ->
        let body = materialize factorySource node
        let bind env n v = Map.add n { Current = ref v; CanEscape = Array.contains n node.Captured } env
        let parameters = List.fold2 bind retained body.Parameters args
        let rec block env statements =
            // Predeclare *this* block, including later lets. Install functions
            // before executing initializers. Child names in this fixture are unique.
            let frame =
                (env, statements) ||> List.fold (fun scope stmt ->
                    match stmt with Let (n, _) | Nested n -> bind scope n Uninitialized | _ -> scope)
            for stmt in statements do
                match stmt with
                | Nested n -> frame.[n].Current.Value <- close frame (node.Children |> Array.find (fun s -> s.Name = n))
                | _ -> ()
            statements |> List.tryPick (function
                | Let (n, e) -> frame.[n].Current.Value <- eval frame e; None
                | Expression e -> eval frame e |> ignore; None
                | Nested _ -> None
                | Block stmts -> block frame stmts
                | Return e -> Some (eval frame e))
        block parameters body.Statements |> Option.defaultWith (fun () -> failwith "expected explicit return"))

let runNode (program: string) =
    let info = ProcessStartInfo("node", "-")
    info.UseShellExecute <- false
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    use proc = Process.Start(info)
    let output, errors = proc.StandardOutput.ReadToEndAsync(), proc.StandardError.ReadToEndAsync()
    proc.StandardInput.Write(program)
    proc.StandardInput.Close()
    if not (proc.WaitForExit(10000)) then
        proc.Kill(true)
        failwith "Node oracle timed out"
    if proc.ExitCode <> 0 then failwithf "Node oracle: %s" errors.Result
    output.Result

let oracle = runNode (factorySource + """
const bridge = make(3), a = bridge(2), b = bridge(5), c = make(20)(3);
process.stdout.write([a(1), b(2), a(3), c(2), c(1), b(1)].join(','));
""")
let call n f = invoke [Num n] f
let make = close Map.empty factory
let bridge = call 3.0 make
let a, b, c = call 2.0 bridge, call 5.0 bridge, make |> call 20.0 |> call 3.0
let observed = [call 1.0 a; call 2.0 b; call 3.0 a; call 2.0 c; call 1.0 c; call 1.0 b] |> List.map number
let expected = oracle.Split(',') |> Array.map (fun s -> Double.Parse(s, Globalization.CultureInfo.InvariantCulture)) |> Array.toList
equal "Node: shared slots, block shadowing and independent factories" [11.0;21.0;27.0;49.0;52.0;32.0] expected
equal "materialized escaping closures vs Node" expected observed
printfn "Function spans, eager/lazy trees, scope facts, early diagnostics and Node closure oracle passed."

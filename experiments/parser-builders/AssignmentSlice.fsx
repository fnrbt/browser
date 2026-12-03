// Run after a Release build: dotnet fsi experiments/parser-builders/AssignmentSlice.fsx
// Isolated grammar experiment, not a second entry point for parsing page JS.
#r "../../app/bin/Release/net10.0/Js.dll"
open System
open Js.Lang
open Js.Lang.Ast
open Js.Lang.Lexer

// Pattern eligibility is a grammar fact, independent of the output format.
// A default is legal as a pattern element but not as the lhs of a new assignment.
type Target = Value | Reference | Pattern | Default
[<Struct>]
type Parsed<'e> = { Node: 'e; Target: Target }
let result target node = { Node = node; Target = target }

type Builder<'e,'items,'props> = {
    Name: string -> 'e
    Number: float -> 'e
    Binary: BinOp -> 'e -> 'e -> 'e
    Assign: 'e -> 'e -> 'e
    AddAssign: 'e -> 'e -> 'e
    Items: 'items; Item: 'items -> 'e -> 'items; Array: 'items -> 'e
    Props: 'props; Prop: 'props -> string -> 'e -> 'props; Object: 'props -> 'e
}
let tree = {
    Name = EVar; Number = ENumber; Binary = fun op a b -> EBinary(op,a,b)
    Assign = (fun a b -> EAssign(a,b)); AddAssign = (fun a b -> ECompoundAssign(AddAssign,a,b))
    Items = []; Item = (fun xs x -> x::xs); Array = List.rev >> EArray
    Props = []; Prop = (fun xs k v -> (PropName k,v)::xs); Object = List.rev >> EObject
}
// Each use of a name is reported immediately. No exprs, pattern lists, or
// per-occurrence name copies need to survive the lightweight parse.
let summary useName = {
    Name = useName; Number = ignore; Binary = fun _ () () -> ()
    Assign = (fun () () -> ()); AddAssign = (fun () () -> ())
    Items = (); Item = (fun () () -> ()); Array = id
    Props = (); Prop = (fun () _ () -> ()); Object = id
}
exception SliceError of int * string

let parse build (tokens:TokenInfo array) =
    let mutable pos = 0
    let peek() = tokens.[pos].Token
    let take() = let t = peek() in pos <- pos+1; t
    let eat t = if peek() = t then pos <- pos+1; true else false
    let error msg = raise(SliceError(tokens.[pos].Offset,msg))
    let expect t = if not(eat t) then error (sprintf "Expected %A" t)
    let name() = match peek() with TIdent n -> take() |> ignore; n | _ -> error "Expected name"
    let rec assignment() =
        let lhs = binary 0
        match peek() with
        | TAssign | TPlusAssign as op ->
            if lhs.Target <> Reference && not(op = TAssign && lhs.Target = Pattern) then error "Invalid assignment target"
            take() |> ignore
            let rhs = assignment()
            if op = TAssign then result Default (build.Assign lhs.Node rhs.Node)
            else result Value (build.AddAssign lhs.Node rhs.Node)
        | _ -> lhs
    and binary minPrec =
        let mutable lhs = primary()
        let mutable more = true
        while more do
            let prec,op = match peek() with TPlus -> 1,Add | TStar -> 2,Mul | _ -> -1,Add
            if prec < minPrec then more <- false
            else
                take() |> ignore
                let rhs = binary (prec+1)
                lhs <- result Value (build.Binary op lhs.Node rhs.Node)
        lhs
    and primary() =
        match peek() with
        | TIdent _ -> result Reference (build.Name(name()))
        | TNumber n -> take() |> ignore; result Value (build.Number n)
        | TLParen -> take() |> ignore; let x = assignment() in expect TRParen; x
        | TLBracket ->
            take() |> ignore
            let mutable items = build.Items
            let mutable valid = true
            let mutable more = peek() <> TRBracket
            while more do
                let x = assignment()
                valid <- valid && x.Target <> Value
                items <- build.Item items x.Node
                more <- eat TComma && peek() <> TRBracket
            expect TRBracket
            result (if valid then Pattern else Value) (build.Array items)
        | TLBrace ->
            take() |> ignore
            let mutable props = build.Props
            let mutable valid = true
            let mutable more = peek() <> TRBrace
            while more do
                let key = name()
                let x = if eat TColon then assignment() else result Reference (build.Name key)
                valid <- valid && x.Target <> Value
                props <- build.Prop props key x.Node
                more <- eat TComma && peek() <> TRBrace
            expect TRBrace
            result (if valid then Pattern else Value) (build.Object props)
        | _ -> error "Expected expression"
    let expr = assignment()
    if peek() <> TEof then error "Expected end of expression"
    struct(expr.Node,pos)

// The AST output here is syntax before destructuring is lowered. Compare the
// supported slice with the shipping grammar as well as comparing both outputs.
let quiet = summary ignore
let attempt b t = try let struct(_,pos) = parse b t in Ok pos with SliceError(p,m) -> Error(p,m)
for valid,source in [true,"x";true,"x + y * 2";true,"a = b = c";true,"[x = y, {k: z}] = src";true,"({x, k:[y]} = src)";true,"[a+b]";true,"a += b";false,"x + y = z";false,"[a + b] = c";false,"({k:[a+b]} = c)";false,"[x] += y";false,"a +";false,"a b";false,"[x,,+"] do
    let t = tokenizeArray source
    let ast,light = attempt tree t,attempt quiet t
    let shipping = try Parser.parse ("("+source+");") |> ignore; true with _ -> false
    if ast <> light || Result.isOk ast <> valid || valid <> shipping then failwithf "%s: %A / %A; shipping %b" source ast light shipping
let names = ResizeArray<string>()
let t = tokenizeArray "{key:[x=y],z} = src"
parse (summary names.Add) t |> ignore
if Seq.toList names <> ["x";"y";"z";"src"] then failwithf "references %A" names
let struct(expr,_) = parse tree (tokenizeArray "a = b + c * d")
if expr <> EAssign(EVar "a", EBinary(Add,EVar "b",EBinary(Mul,EVar "c",EVar "d"))) then failwith "precedence"
let bench b t =
    let run() = for _ in 1..2000 do parse b t |> ignore
    run()
    let before = GC.GetAllocatedBytesForCurrentThread()
    run(); (GC.GetAllocatedBytesForCurrentThread()-before)/2000L
let input = tokenizeArray ("{k:[x=seed],z}=a" + String.replicate 64 "+b*c")
let full,light = bench tree input,bench quiet input
if light >= full then failwithf "no allocation reduction: %d vs %d" light full
printfn "Parity, precedence and reference checks passed; bytes/expression (pretokenized): AST %d, summary %d" full light

// Cost model for this slice only. Charge for lexing on every pass, retaining
// eager trees vs unique-name summaries across a batch, and ordinary .NET GC.
let workload = "{k:[x=seed],z}=a" + String.replicate 64 "+b*c"
let readTree() = let struct(e,_) = parse tree (tokenizeArray workload) in e
let readSummary() =
    let refs = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    parse (summary (refs.Add >> ignore)) (tokenizeArray workload) |> ignore
    refs
let batch eager used =
    if eager then
        let stored = Array.init 128 (fun _ -> readTree())
        GC.KeepAlive stored
    else
        let stored = Array.init 128 (fun _ -> readSummary())
        for _ in 1..used do GC.KeepAlive(readTree())
        GC.KeepAlive stored
let policies = [|true,0;false,0;false,32;false,128|]
for eager,used in policies do batch eager used
let observations = ResizeArray<_>()
for pass in 0..7 do
    for j in 0..3 do
        let eager,used = policies.[(pass+j)%4]
        let g = GC.CollectionCount 0
        let before = GC.GetAllocatedBytesForCurrentThread()
        let start = Diagnostics.Stopwatch.GetTimestamp()
        batch eager used
        observations.Add((eager,used),Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                         GC.GetAllocatedBytesForCurrentThread()-before, GC.CollectionCount(0)-g)
for policy in policies do
    let rows = observations |> Seq.filter(fun (p,_,_,_) -> p=policy) |> Seq.toArray
    let times = rows |> Array.map(fun (_,t,_,_) -> t) |> Array.sort
    let bytes = rows |> Array.averageBy(fun (_,_,b,_) -> float b)
    printfn "128 expressions, eager=%b reparsed=%d: median %.2f ms, %.2f MiB, gen0 collections over 8 batches %d"
        (fst policy) (snd policy) ((times.[3]+times.[4])/2.) (bytes/1048576.) (rows |> Array.sumBy(fun (_,_,_,g)->g))

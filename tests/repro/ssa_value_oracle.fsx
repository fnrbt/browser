// Run: tools/heavy.sh dotnet fsi tests/repro/ssa_value_oracle.fsx
// Load the current sources rather than relying on the compiler DLL's SSA pass.
#r "../../compiler/bin/Debug/net10.0/Compiler.dll"
#load "../../compiler/IR/Dominators.fs"
#load "../../compiler/IR/SSA.fs"

open System
open Js.IR.CfgIR
open Js.IR.CFG
open Js.IR.Dominators
open Js.IR.SSA
open Js.IR.Ident

// This intentionally interprets only the generated integer/copy/store subset.
// A store is an observable ordered (address, value) event, not a heap model.
type Outcome = Returned of int64 * (int64 * int64) list | Bounded of (int64 * int64) list

let run entry parameters inputs fetch =
    let mutable env = List.zip parameters inputs |> Map.ofList
    let mutable effects = []
    let value = function
        | AInt n -> n
        | AVar v -> Map.find v env
        | a -> failwithf "unsupported atom %A" a
    let mutable block = entry
    let mutable pred = None
    let mutable result = None
    let mutable steps = 0
    while result.IsNone && steps < 100 do
        steps <- steps + 1
        let phis, stmts, term = fetch block
        // All incoming values are read from the predecessor environment before
        // any phi result is assigned, including loop-carried swaps.
        let incoming =
            phis |> List.map (fun (dst, args) ->
                let p = pred |> Option.defaultWith (fun () -> failwith "entry phi")
                dst, value (Map.find p args))
        for dst, v in incoming do env <- Map.add dst v env
        for stmt in stmts do
            match stmt with
            | SLet([dst], EAtom a) | SSet(dst, a) -> env <- Map.add dst (value a) env
            | SStore(_, address, v) -> effects <- (value address, value v) :: effects
            | s -> failwithf "unsupported statement %A" s
        let next =
            match term with
            | TGoto target -> Some target
            | TIfRawBool(a, yes, no) -> Some(if value a <> 0L then yes else no)
            | TReturn a | THalt a ->
                result <- Some(Returned(value a, List.rev effects))
                None
            | t -> failwithf "unsupported terminator %A" t
        match next with
        | Some target -> pred <- Some block; block <- target
        | None -> ()
    result |> Option.defaultWith (fun () -> Bounded(List.rev effects))

let makeGraph seed =
    let rng = Random seed
    let var name = Js.IR.Ident.gen name
    let input = var "input"
    let loop = var "loop"
    let x, y, tmp, dead = var "x", var "y", var "tmp", var "dead"
    let n () = AInt(int64 (rng.Next(1, 100)))
    let copy v a = SSet(v, a)
    let store slot a = SStore(Js.IR.Types.Width.W64, AInt slot, a)
    let choose a b = if rng.Next(2) = 0 then a, b else b, a
    let left, right = choose 1 2
    let sibling1, sibling2 = choose 6 7
    let blocks : CoreBlock list = [
        { Id = 0; Stmts = [copy x (n()); copy y (n()); copy tmp (n()); copy dead (n())]; Term = TIfRawBool(AVar input, left, right) }
        { Id = 1; Stmts = [copy x (n()); copy dead (n())]; Term = TGoto 3 }
        { Id = 2; Stmts = [copy x (n()); copy y (n()); copy dead (n())]; Term = TGoto 3 }
        // Observe the incoming x before killing it; the dead value is killed first.
        { Id = 3; Stmts = [store 0L (AVar x); copy dead (n()); copy x (AVar y)]; Term = TGoto 4 }
        { Id = 4; Stmts = [store 1L (AVar x); store 2L (AVar y)]; Term = TIfRawBool(AVar loop, 5, 8) }
        { Id = 5; Stmts = [copy tmp (AVar x); copy x (AVar y); copy y (AVar tmp); copy loop (AInt 0L)]; Term = TIfRawBool(AVar input, sibling1, sibling2) }
        { Id = 6; Stmts = [copy x (n()); store 3L (AVar y)]; Term = TGoto 4 }
        { Id = 7; Stmts = [copy y (n()); store 4L (AVar x)]; Term = TGoto 4 }
        { Id = 8; Stmts = [store 5L (AVar y); store 6L (AVar dead)]; Term = TReturn(AVar x) } ]
    let cfg =
        buildCFG (var "oracle") [input; loop] FunConv.plain 0 blocks
        |> computePreds
    blocks, cfg

let mutable cases = 0
for seed in [1; 7; 42; 12345; 72531; 99991] do
    let original, cfg = makeGraph seed
    let original = original |> List.map (fun b -> b.Id, b) |> Map.ofList
    let dom = computeDominators cfg |> computeDomFrontiers cfg
    let ssa = constructSSA cfg dom
    for branch in [0L; 1L] do
        for loop in [0L; 1L] do
            let inputs = [branch; loop]
            let expected = run cfg.Entry cfg.Params inputs (fun id -> let b = original.[id] in [], b.Stmts, b.Term)
            let actual = run ssa.Entry ssa.Params inputs (fun id -> let b = ssa.Blocks.[id] in (b.Phis |> List.map (fun p -> p.Result, p.Args)), b.Stmts, b.Term)
            if actual <> expected then failwithf "seed=%d branch=%d loop=%d original=%A SSA=%A" seed branch loop expected actual
            cases <- cases + 1
printfn "SSA differential oracle: %d cases passed" cases

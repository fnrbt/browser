// Run from an isolated tree after its Release build:
// tools/heavy.sh dotnet fsi tests/repro/ssa_value_oracle.fsx
// Load the current sources rather than relying on the compiler DLL's SSA pass.
#r "../../compiler/bin/Release/net10.0/Compiler.dll"
#load "../../compiler/IR/Dominators.fs"
#load "../../compiler/IR/SSA.fs"

open System
open Js.IR.CfgIR
open Js.IR.CFG
open Js.IR.Dominators
open Js.IR.SSA
open Js.IR.Ident
open Js.IR.Types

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

// Fixed expected observations complement the random differential graphs: these
// snapshots must retain the value read at the copy, not a later local value.
let check name parameters inputs blocks expected =
    let cfg = buildCFG (gen name) parameters FunConv.plain 0 blocks |> computePreds
    let dom = computeDominators cfg |> computeDomFrontiers cfg
    let ssa = constructSSA cfg dom
    let actual = run ssa.Entry ssa.Params inputs (fun id ->
        let b = ssa.Blocks.[id]
        (b.Phis |> List.map (fun p -> p.Result, p.Args)), b.Stmts, b.Term)
    if actual <> expected then failwithf "%s: expected %A, got %A" name expected actual
    ssa

let store slot value = SStore(Width.W64, AInt slot, value)
let local, snapshot, branch, other, tmp, again =
    gen "local", gen "snapshot", gen "branch", gen "other", gen "tmp", gen "again"

check "overwrite" [local] [11L] [
    { Id = 0; Stmts = [SLet([snapshot], EAtom(AVar local)); SSet(local, AInt 22L);
                       store 0L (AVar snapshot); store 1L (AVar local)]
      Term = TReturn(AVar snapshot) }
] (Returned(11L, [0L, 11L; 1L, 22L])) |> ignore

let fork = [
    { Id = 0; Stmts = [SSet(local, AInt 10L); SLet([snapshot], EAtom(AVar local))]
      Term = TIfRawBool(AVar branch, 1, 2) }
    { Id = 1; Stmts = [SSet(local, AInt 20L); SSet(other, AVar snapshot)]; Term = TGoto 3 }
    { Id = 2; Stmts = [SSet(local, AInt 30L); SSet(other, AVar local)]; Term = TGoto 3 }
    { Id = 3; Stmts = [store 0L (AVar snapshot); store 1L (AVar other); store 2L (AVar local)]
      Term = TReturn(AVar other) } ]
check "fork-left" [branch] [1L] fork (Returned(10L, [0L, 10L; 1L, 10L; 2L, 20L])) |> ignore
check "fork-right" [branch] [0L] fork (Returned(30L, [0L, 10L; 1L, 30L; 2L, 30L])) |> ignore

// The back edge swaps the two locals through a snapshot. Phi inputs have to
// be read simultaneously, and the snapshot must precede the overwrite.
let loopBlocks = [
    { Id = 0; Stmts = [SSet(local, AInt 1L); SSet(other, AInt 2L)]; Term = TGoto 1 }
    { Id = 1; Stmts = [store 0L (AVar local); store 1L (AVar other)]
      Term = TIfRawBool(AVar again, 2, 3) }
    { Id = 2; Stmts = [SSet(tmp, AVar local); SSet(local, AVar other);
                       SSet(other, AVar tmp); SSet(again, AInt 0L)]
      Term = TGoto 1 }
    { Id = 3; Stmts = []; Term = TReturn(AVar other) } ]
check "loop-no-backedge" [again] [0L] loopBlocks
    (Returned(2L, [0L, 1L; 1L, 2L])) |> ignore
check "loop-swap" [again] [1L] loopBlocks
    (Returned(1L, [0L, 1L; 1L, 2L; 0L, 2L; 1L, 1L])) |> ignore

// A copy whose destination states a different kind cannot simply be replaced
// with its source: downstream GC/root classification uses the binder kind.
let raw = genStated "raw" ValueKind.Int
let tagged = genStated "tagged" ValueKind.Value
let kindChange = [
    { Id = 0; Stmts = [SLet([tagged], EAtom(AVar raw)); store 0L (AVar tagged)]
      Term = TReturn(AVar tagged) } ]
let typed = check "kind-changing-copy" [raw] [17L] kindChange (Returned(17L, [0L, 17L]))
match typed.Blocks.[0].Term with
| TReturn(AVar result) when result.Kind = ValueSome ValueKind.Value -> ()
| term -> failwithf "kind-changing-copy lost destination kind: %A" term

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

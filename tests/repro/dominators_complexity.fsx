// Run with tools/heavy.sh dotnet fsi tests/repro/dominators_complexity.fsx.
// Load the source so this also runs while unrelated compiler files are changing.
#r "../../compiler/bin/Debug/net10.0/Compiler.dll"
#load "../../compiler/IR/Dominators.fs"
#load "../../compiler/IR/SSA.fs"

open System
open System.Diagnostics
open Js.IR.CfgIR
open Js.IR.CFG
open Js.IR.Dominators

let graph (successors: (int * int list * int option) list) =
    let blocks =
        successors
        |> List.map (fun (id, succs, exn) ->
            id, { Id = id; Stmts = []; Term = THalt AUndefined
                  Succs = succs; ExnSucc = exn; Preds = [] })
        |> Map.ofList
    { Name = Js.IR.Ident.gen "dominators-complexity"
      Params = []; Conv = Js.IR.Ident.FunConv.plain
      Entry = (let id, _, _ = successors.Head in id); Blocks = blocks }
    |> computePreds

// Separate, deliberately simple sets-of-paths fixed point; no idom or tree walks.
let oracle (cfg: FunCFG) =
    let nodes = cfg.Blocks |> Map.toList |> List.map fst |> Set.ofList
    let mutable ds = nodes |> Seq.map (fun n -> n, if n = cfg.Entry then Set.singleton n else nodes) |> Map.ofSeq
    let mutable change = true
    while change do
        change <- false
        for KeyValue(n, block) in cfg.Blocks do
            if n <> cfg.Entry then
                let next =
                    block.Preds
                    |> List.map (fun p -> ds.[p])
                    |> List.reduce Set.intersect
                    |> Set.add n
                if next <> ds.[n] then
                    ds <- Map.add n next ds
                    change <- true
    let idoms =
        nodes |> Seq.filter ((<>) cfg.Entry) |> Seq.map (fun n ->
            let strict = ds.[n].Remove n
            let parent = strict |> Seq.find (fun d ->
                strict |> Seq.forall (fun other -> other = d || ds.[d].Contains other))
            n, parent) |> Map.ofSeq
    // Production CoreToCFG entries have no incoming edges. Preserve the
    // compiler's previous behavior for artificial entry backedges: no entry
    // phi without a synthetic preheader, and no single-predecessor join.
    let frontier =
        nodes |> Seq.map (fun d ->
            let members =
                nodes |> Seq.filter (fun n ->
                    let block = cfg.Blocks.[n]
                    block.Preds.Length >= 2 && not (n = cfg.Entry && d = cfg.Entry)
                    && (block.Preds |> List.exists (fun p ->
                        ds.[p].Contains d && (n = d || not (ds.[n].Contains d)))))
                |> Set.ofSeq
            d, members) |> Map.ofSeq
    ds, idoms, frontier

let validate name cfg =
    let expectedDs, expectedIdoms, expectedDf = oracle cfg
    let actual = cfg |> computeDominators |> computeDomFrontiers cfg
    let actualIdoms = actual.IDom |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq
    let actualDf = actual.DomFrontier |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq
    if actualIdoms <> expectedIdoms then failwithf "%s idom: %A <> %A" name actualIdoms expectedIdoms
    if actualDf <> expectedDf then failwithf "%s frontier: %A <> %A" name actualDf expectedDf
    let rpo = reversePostorder cfg
    if rpo.Head <> cfg.Entry || Set.ofList rpo <> (cfg.Blocks |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
       || rpo.Length <> cfg.Blocks.Count then failwithf "%s RPO: %A" name rpo
    if actual.DomPreorder.Head <> cfg.Entry || Set.ofList actual.DomPreorder <> Set.ofList rpo then
        failwithf "%s preorder: %A" name actual.DomPreorder
    for KeyValue(n, _) in cfg.Blocks do
        for KeyValue(d, _) in cfg.Blocks do
            let want = expectedDs.[n].Contains d
            if dominates actual cfg.Entry d n <> want then failwithf "%s dominates %d %d" name d n
    for KeyValue(n, parent) in actual.IDom do
        if not (actual.DomChildren.[parent] |> List.contains n) then failwithf "%s tree %d" name n

validate "entry self-loop" (graph [(0, [0], None)])
validate "diamond loop" (graph [0, [1; 2], None; 1, [3], None; 2, [3], None; 3, [0; 4], None; 4, [], None])
validate "irreducible" (graph [0, [1; 2], None; 1, [3], None; 2, [4], None; 3, [2; 4], None; 4, [1; 5], None; 5, [], None])
validate "exception" (graph [0, [1], Some 3; 1, [2], Some 3; 2, [3], None; 3, [1; 4], None; 4, [], None])
validate "sparse IDs" (graph [0, [1_000_000_000], None; 1_000_000_000, [1_000_000_001], None; 1_000_000_001, [], None])
// A function's unique predecessor-free entry needs no phi. A loop header
// below it can have a self-frontier and therefore receive a normal SSA phi.
let loop = graph [0, [1], None; 1, [1; 2], None; 2, [], None]
validate "unique-entry loop header" loop
let loopDom = computeDominators loop |> computeDomFrontiers loop
if not loopDom.DomFrontier.[0].IsEmpty || not (loopDom.DomFrontier.[1].Contains 1) then
    failwith "loop-header SSA frontier contract"
let v = Js.IR.Ident.gen "loop-variable"
let loopWithValue =
    { loop with
        Params = [v]
        Blocks =
            loop.Blocks
            |> Map.add 0 { loop.Blocks.[0] with Term = TGoto 1 }
            |> Map.add 1 { loop.Blocks.[1] with Stmts = [SSet(v, AVar v)]; Term = TIfRawBool(AVar v, 1, 2) }
            |> Map.add 2 { loop.Blocks.[2] with Term = THalt(AVar v) } }
let phis = Js.IR.SSA.placePhis loopWithValue loopDom
if phis.[0] <> [] || (phis.[1] |> List.filter (fun phi -> phi.Var = v) |> List.length) <> 1 then
    failwith "SSA must place a loop-header phi, never an entry phi"
// A synthetic backedge directly to entry does not create a phi lacking an
// initial incoming edge. Production CoreToCFG has no such entry predecessor.
let syntheticRoot = graph [0, [0; 1], None; 1, [], None]
let rootDom = computeDominators syntheticRoot |> computeDomFrontiers syntheticRoot
if not rootDom.DomFrontier.[0].IsEmpty then failwith "unexpected entry phi frontier"

let rng = Random 72531
for n = 2 to 9 do
    for case = 1 to 100 do
        let cfg =
            [ for i = 0 to n - 1 do
                let edges = [if i + 1 < n then i + 1; for _ = 1 to 3 do if rng.Next(2) = 0 then rng.Next(n)]
                let exn = if rng.Next(3) = 0 then Some(rng.Next(n)) else None
                yield i, edges, exn ]
            |> graph
        validate (sprintf "cyclic n=%d case=%d" n case) cfg
printfn "Oracle: 805 structured, exception, sparse and random cyclic CFGs passed"

// Bounded out-degree, n predecessors of one join. Frontier output is n pairs;
// a fresh walk per edge performs n(n+1)/2 ancestor visits unnecessarily.
let fanin n =
    [ for i = 0 to n do
        yield i, (if i < n then [i + 1; n + 1] else [n + 1]), None
      yield n + 1, [], None ] |> graph

let frontierVisits stopAtDuplicate (cfg: FunCFG) (dom: DomInfo) =
    let seen = System.Collections.Generic.HashSet<int * int>()
    let mutable visits = 0
    for KeyValue(bid, block) in cfg.Blocks do
        if block.Preds.Length >= 2 then
            for pred in block.Preds do
                let mutable runner = Some pred
                while runner.IsSome && runner <> (match dom.IDom.TryGetValue bid with | true, d -> Some d | _ -> None) do
                    let b = runner.Value
                    visits <- visits + 1
                    if stopAtDuplicate && not (seen.Add(b, bid)) then runner <- None
                    else
                        seen.Add(b, bid) |> ignore
                        runner <- (match dom.IDom.TryGetValue b with | true, d -> Some d | _ -> None)
    visits

for n in [256; 512; 1024] do
    let cfg = fanin n
    let dom = computeDominators cfg
    let oldVisits = frontierVisits false cfg dom
    let newVisits = frontierVisits true cfg dom
    let sw = Stopwatch.StartNew()
    let result = computeDomFrontiers cfg dom
    sw.Stop()
    let pairs = result.DomFrontier |> Seq.sumBy (fun kv -> kv.Value.Count)
    if oldVisits < n * n / 3 || newVisits > 3 * n || pairs <> n then
        failwithf "unexpected fan-in growth n=%d old=%d pruned=%d pairs=%d" n oldVisits newVisits pairs
    printfn "Fan-in n=%d edges=%d frontier-pairs=%d old-visits=%d pruned-visits=%d frontier-ms=%.3f"
        n (2 * n + 1) pairs oldVisits newVisits sw.Elapsed.TotalMilliseconds

// CHK's old intersect visits every ancestor for each predecessor when the
// predecessor list runs shallow-to-deep. IDs descend down the spine so
// computePreds creates precisely this legal predecessor order.
let shallowFirstFanin n =
    [ for depth = 0 to n do
        let id = n - depth
        yield id, (if depth < n then [id - 1; n + 1] else [n + 1]), None
      yield n + 1, [], None ] |> graph

let chkIntersectHops (cfg: FunCFG) =
    let rpo = reversePostorder cfg |> List.toArray
    let idx = rpo |> Array.mapi (fun i b -> b, i) |> Map.ofArray
    let idom = Array.create rpo.Length -1
    idom.[0] <- 0
    let mutable hops = 0
    let intersect a b =
        let mutable x = a
        let mutable y = b
        while x <> y do
            while x > y do
                hops <- hops + 1
                x <- idom.[x]
            while y > x do
                hops <- hops + 1
                y <- idom.[y]
        x
    let mutable changed = true
    while changed do
        changed <- false
        for i = 1 to rpo.Length - 1 do
            let mutable next = -1
            for pred in cfg.Blocks.[rpo.[i]].Preds do
                let p = idx.[pred]
                if idom.[p] >= 0 then
                    next <- if next < 0 then p else intersect p next
            if next >= 0 && idom.[i] <> next then
                idom.[i] <- next
                changed <- true
    hops

for n in [256; 512; 1024] do
    let cfg = shallowFirstFanin n
    let hops = chkIntersectHops cfg
    let sw = Stopwatch.StartNew()
    let dom = computeDominators cfg |> computeDomFrontiers cfg
    sw.Stop()
    let pairs = dom.DomFrontier |> Seq.sumBy (fun kv -> kv.Value.Count)
    if hops < n * n / 3 || pairs <> n || dom.IDom.[n + 1] <> n then
        failwithf "unexpected intersect growth n=%d hops=%d frontier-pairs=%d" n hops pairs
    printfn "CHK fan-in n=%d edges=%d frontier-pairs=%d old-intersect-hops=%d LT+DF-ms=%.3f"
        n (2 * n + 1) pairs hops sw.Elapsed.TotalMilliseconds

// No frontier pairs: DFS, tree, numbering and maps must grow with the chain,
// not with path length squared or the largest integer block ID.
for n in [2048; 4096; 8192] do
    let cfg = graph [for i = 0 to n - 1 do yield i, (if i + 1 < n then [i + 1] else []), None]
    let allocated = GC.GetAllocatedBytesForCurrentThread()
    let sw = Stopwatch.StartNew()
    let rpo = reversePostorder cfg
    let dom = computeDominators cfg |> computeDomFrontiers cfg
    sw.Stop()
    let bytes = GC.GetAllocatedBytesForCurrentThread() - allocated
    if rpo.Length <> n || dom.IDom.Count <> n - 1 || dom.DomPreorder.Length <> n
       || dom.DomIn.Count <> n || dom.DomOut.Count <> n
       || (dom.DomFrontier |> Seq.exists (fun kv -> not kv.Value.IsEmpty)) then
        failwithf "chain growth n=%d" n
    printfn "Chain n=%d edges=%d frontier-pairs=0 allocated=%d bytes elapsed=%.3fms"
        n (n - 1) bytes sw.Elapsed.TotalMilliseconds

// Recursive DFS, tree traversal and numbering used to overflow on deep CFGs.
let depth = 20_000
let cfg = graph [for i = 0 to depth do yield i, (if i < depth then [i + 1] else []), None]
let dom = computeDominators cfg |> computeDomFrontiers cfg
if dom.IDom.Count <> depth || dom.DomPreorder.Length <> depth + 1 || (dom.DomFrontier |> Seq.exists (fun kv -> not kv.Value.IsEmpty)) then
    failwith "deep-chain dominator results"
printfn "Deep chain: %d blocks passed" (depth + 1)

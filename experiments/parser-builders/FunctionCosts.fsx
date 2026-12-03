// Run via function-costs.sh (one fresh FSI worker per policy/use level).
#load "FunctionBodies.fsx"
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open FunctionBodies

// The generator also supplies the call trace; neither parser gets to choose
// which functions count as used. Offsets are UTF-16 and relative to the bundle.
[<Struct>]
type Call = { Root: int; Child: int; Start: int; Units: int }

let bundle groups workload =
    let text = StringBuilder()
    let put (s: string) = text.Append(s) |> ignore
    let calls = ResizeArray<Call>()
    let mutable count = 0
    let mutable exclusiveUnits = 0
    for i in 0 .. groups-1 do
        // Permute group numbers so the sparse trace doesn't just take a prefix.
        let bucket = (i * 37 + i / 8) % 8
        let active = workload = "all" || (workload = "sparse" && bucket = 0)
        let root = text.Length
        put (sprintf "function route%d(input,scale){\nlet acc=input*scale+seed;\n" i)
        for j in 0 .. (i*7)%19 do
            put (sprintf "acc+=input*%d+scale;\n" (j+1))
        let mutable childUnits = 0
        let children = ResizeArray<Call>()
        let childCount = 1 + (i*3)%4
        for k in 0 .. childCount-1 do
            put "{let bias=acc+offset;\n"
            let start = text.Length
            put (sprintf "function step%d_%d(delta){\nlet value=delta+bias*scale;\n" i k)
            // A minority of functions are much larger than the median.
            let lines = if (i*11+k)%17=0 then 95 else (i+k*5)%11
            for j in 0 .. lines do
                put (sprintf "value+=delta*%d+bias;\n" (j+1))
            put "return {result:value,inputs:[delta,bias]};\n}"
            let units = text.Length-start
            childUnits <- childUnits+units
            if active && (workload="all" || (i+k)%2=0) then
                children.Add { Root=i; Child=k; Start=start; Units=units }
            put "\nacc+=bias;}\n"
        put "return acc;\n}"
        let units = text.Length-root
        count <- count + 1 + childCount
        exclusiveUnits <- exclusiveUnits + units
        if active then
            calls.Add { Root=i; Child= -1; Start=root; Units=units-childUnits }
            calls.AddRange children
        put "\n"
    text.ToString(), count, exclusiveUnits, calls.ToArray()

type Loaded =
    | Eager of Map<int,Body>
    | Lazy of Summary array * Dictionary<int,Body>
    | TokensDiscarded

let load policy source =
    match policy with
    | "eager" -> Eager(eagerIndex source)
    | "lazy" -> Lazy(preparse source, Dictionary())
    | "lex" -> Js.Lang.Lexer.tokenizeArray source |> ignore; TokensDiscarded
    | _ -> invalidArg "policy" "expected eager, lazy, or lex"

let invoke source loaded c =
    match loaded with
    | TokensDiscarded -> invalidOp "lexer-only control has no bodies"
    | Eager index -> index.[c.Start]
    | Lazy (roots, cache) ->
        match cache.TryGetValue c.Start with
        | true, body -> body
        | _ ->
            let root = roots.[c.Root]
            let summary = if c.Child < 0 then root else root.Children.[c.Child]
            if summary.Start <> c.Start then failwithf "trace/parser offset mismatch: %d vs %d" c.Start summary.Start
            let body = materialize source summary
            cache.Add(c.Start,body)
            body

// Counters enclose only the operation on this synchronous thread. Timings
// include any natural GC pauses (no forced collections between load and use).
let measure f =
    let g0,g1,g2 = GC.CollectionCount 0, GC.CollectionCount 1, GC.CollectionCount 2
    let pause = GC.GetTotalPauseDuration()
    let bytes = GC.GetAllocatedBytesForCurrentThread()
    let t = Stopwatch.GetTimestamp()
    let result = f()
    let ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds
    let alloc = GC.GetAllocatedBytesForCurrentThread() - bytes
    result, (ms, alloc, GC.CollectionCount(0)-g0, GC.CollectionCount(1)-g1,
             GC.CollectionCount(2)-g2, (GC.GetTotalPauseDuration()-pause).TotalMilliseconds)

let printPhase label (ms, (alloc: int64), g0, g1, g2, pause) =
    printfn "%s wall_ms=%.3f thread_alloc_B=%d GC_0_1_2=%d/%d/%d GC_pause_ms=%.3f" label ms alloc g0 g1 g2 pause

let retained () =
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true)
    GC.WaitForPendingFinalizers()
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true)
    GC.GetTotalMemory(false)

let rssKiB field =
    File.ReadLines("/proc/self/status")
    |> Seq.pick (fun line ->
        if line.StartsWith(field + ":", StringComparison.Ordinal) then
            Some (Int64.Parse(line.Split([|' ';'\t'|], StringSplitOptions.RemoveEmptyEntries).[1]))
        else None)

let useTrace source loaded (calls: Call array) (ticks: int64 array) =
    let mutable signature = 0L
    for i = 0 to calls.Length-1 do
        let c = calls.[i]
        let start = Stopwatch.GetTimestamp()
        let body = invoke source loaded c
        ticks.[i] <- Stopwatch.GetTimestamp() - start
        // Consume the selected result identically. No JS execution or lowering.
        signature <- signature * 31L + int64 c.Start + int64 body.Name.Length
    signature

let warm () =
    let s,_,_,trace = bundle 3 "all"
    let ticks = Array.zeroCreate trace.Length
    for p in ["eager";"lazy"] do
        let (loaded,_)=measure (fun () -> load p s)
        measure (fun () -> useTrace s loaded trace ticks) |> ignore
    rssKiB "VmHWM" |> ignore

let run policy workload n =
    if n < 1 || n > 8192 then invalidArg "groups" "expected 1..8192"
    if workload <> "none" && workload <> "sparse" && workload <> "all" then invalidArg "workload" "expected none, sparse or all"
    warm()
    let source,count,units,calls = bundle n workload
    let used = calls |> Array.sumBy (fun c -> c.Units)
    let ticks = Array.zeroCreate calls.Length
    // FSI compilation, warm-up, input generation and the call trace have
    // already happened. Both policies keep this exact source alive throughout.
    let liveBefore = retained()
    // Linux 4.0+: reset *this process's* VmHWM to current RSS, not zero.
    // Lifetime PeakWorkingSet would frequently measure the F# compiler instead.
    File.WriteAllText("/proc/self/clear_refs", "5\n")
    let baseline = rssKiB "VmHWM"
    let loaded,loadStats = measure (fun () -> load policy source)
    let loadPeak = rssKiB "VmHWM"
    let signature,useStats = measure (fun () -> useTrace source loaded calls ticks)
    let peak = rssKiB "VmHWM"
    let liveAfter = retained()
    GC.KeepAlive(source); GC.KeepAlive(loaded); GC.KeepAlive(calls); GC.KeepAlive(ticks)
    printfn "policy=%s use=%s source_u16=%d bodies=%d/%d exclusive_used_u16=%d/%d trace_signature=%d" policy workload source.Length calls.Length count used units signature
    printPhase "load" loadStats
    printPhase "first_use_batch" useStats
    if ticks.Length > 0 then
        Array.sortInPlace ticks
        let us (x:int64) = float x * 1e6 / float Stopwatch.Frequency
        printfn "per_first_use_us p95=%.2f max=%.2f" (us ticks.[(95*ticks.Length-1)/100]) (us (Array.last ticks))
    printfn "post_GC_managed_delta_B=%d rss_baseline_KiB=%d load_RSS_peak_growth_KiB=%d through_use_RSS_peak_growth_KiB=%d" (liveAfter-liveBefore) baseline (loadPeak-baseline) (peak-baseline)

// Whole real files, not an invented React-shaped snippet. Rejection isn't a
// performance result: don't compare fail-fast wall times with shipping parsing.
let probe path =
    let source = File.ReadAllText path
    let attempt f =
        try f (); None
        with AssignmentGrammar.SliceError(pos,msg) -> Some(pos,msg)
    let a = attempt (fun () -> eagerIndex source |> ignore)
    let b = attempt (fun () -> preparse source |> ignore)
    if a <> b then failwithf "%s: eager/preparse disagree: %A vs %A" path a b
    match a with
    | None -> printfn "coverage file=%s u16=%d accepted (no browser timing)" path source.Length
    | Some(pos,msg) -> printfn "coverage file=%s u16=%d outside_slice_at=%d reason=%s (no browser timing)" path source.Length pos msg

match fsi.CommandLineArgs |> Array.tail with
| [|policy; workload; n|] when policy <> "coverage" -> run policy workload (int n)
| args when args.Length >= 2 && args.[0]="coverage" -> args.[1..] |> Array.iter probe
| _ -> failwith "use: FunctionCosts.fsx eager|lazy none|sparse|all <groups>, or coverage <chunk files...>"

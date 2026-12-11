/// Process-local diagnostics installed where page JavaScript actually executes.
module App.EngineProfiling

open System
open System.Threading

[<Runtime.InteropServices.DllImport("libc", EntryPoint = "prctl", SetLastError = true)>]
extern int private prctl(int option, unativeint arg2, unativeint arg3, unativeint arg4, unativeint arg5)

let mutable private installed = 0
let mutable private flushed = 0

let private collectReportLines () : string list =
    let lines = ResizeArray<string>()
    if Environment.GetEnvironmentVariable("JS_BUILTIN_COUNTERS") = "1" then
        try
            let c = Js.Runtime.Builtins.readBuiltinPerfCounters()
            lines.Add(sprintf "[builtin-counters] icSlowGet=%d objGetByName=%d objGetPropFlags=%d objSetProp=%d getReflect=%d shapeAllocBuiltin=%d shapeCatchup=%d shapeNamedNew=%d shapeNamedOverflow=%d shapeCompanionNew=%d shapeCompanionOverflow=%d shapeFuncProto=%d shapePropFlags=%d shapeDefineFlags=%d shapePreventExt=%d gcMinor=%d gcFull=%d"
                c.IcSlowGet c.ObjGetByName c.ObjGetPropFlags c.ObjSetProp c.GetReflect
                c.ShapeAllocBuiltin c.ShapeAllocCatchup c.ShapeAllocNamedNew c.ShapeAllocNamedOverflow
                c.ShapeAllocCompanionNew c.ShapeAllocCompanionOverflow c.ShapeAllocFunctionPrototype
                c.ShapeAllocPropFlags c.ShapeAllocDefinePropertyFlags c.ShapeAllocPreventExtensions
                (Js.Runtime.Builtins.gcMinorCount()) (Js.Runtime.Builtins.gcFullCount()))
            lines.Add(sprintf "[ic-counters] ownShapeHit=%d ownDynHit=%d protoShapeHit=%d protoDynHit=%d accessorHit=%d missing=%d nonOrdinary=%d setNamedExisting=%d setComputed=%d compDynCall=%d compDynHit=%d compDynShapeHit=%d compDynFallback=%d propFlagsMisses=%d readOwnInsert=%d readOwnEvict=%d"
                c.IcSlowOwnShapeHit c.IcSlowOwnDynHit c.IcSlowProtoShapeHit c.IcSlowProtoDynHit
                c.IcSlowAccessorHit c.IcSlowMissing c.IcSlowNonOrdinary
                c.ObjSetNamedExistingCalls c.ObjSetPropComputed
                c.ComputedDynMapGetCall c.ComputedDynMapGetCacheHit
                c.ComputedDynMapGetOwnShapeHit c.ComputedDynMapGetGenericFallback
                c.ObjGetPropFlagsShapeMisses c.ICReadOwnDataInsert c.ICReadOwnDataEvict)
        with _ -> ()
    if not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("JS_SHAPE_STATS")))
       && Environment.GetEnvironmentVariable("JS_SHAPE_STATS") <> "0" then
        try
            let cnt = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
            let trans = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTransitionCount)
            lines.Add(sprintf "[shape-stats] currentCount=%d shapeTransitions=%d" cnt trans)
        with _ -> ()
    if not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("JS_GC_PAUSE_LOG"))) then
        try
            let records = Js.Runtime.Builtins.gcPauseLogRecords()
            let mutable full = 0
            let mutable rootsNs = 0L
            let mutable cardsNs = 0L
            let mutable copyNs = 0L
            let mutable weakNs = 0L
            let mutable icNs = 0L
            let mutable tailNs = 0L
            let mutable totNs = 0L
            let mutable cpuNs = 0L
            let mutable maxNs = 0L
            let mutable promoted = 0L
            for r in records do
                if r.[13] <> 0L then full <- full + 1
                rootsNs <- rootsNs + (r.[1] - r.[0])
                cardsNs <- cardsNs + (r.[14] - r.[1])
                copyNs <- copyNs + (r.[2] - r.[14])
                weakNs <- weakNs + (r.[3] - r.[2])
                icNs <- icNs + (r.[4] - r.[3])
                tailNs <- tailNs + (r.[6] - r.[5])
                let d = r.[6] - r.[0]
                totNs <- totNs + d
                if d > maxNs then maxNs <- d
                cpuNs <- cpuNs + (r.[8] - r.[7])
                promoted <- promoted + r.[10]
            let toMs ns = float ns / 1_000_000.0
            lines.Add(sprintf "[gc-pause-summary] count=%d full=%d totalMs=%.2f maxMs=%.2f cpuMs=%.2f rootsMs=%.2f cardsMs=%.2f copyMs=%.2f weakMs=%.2f icMs=%.2f tailMs=%.2f promotedMB=%.2f minorCount=%d fullCount=%d"
                records.Length full (toMs totNs) (toMs maxNs) (toMs cpuNs)
                (toMs rootsNs) (toMs cardsNs) (toMs copyNs) (toMs weakNs) (toMs icNs) (toMs tailNs)
                (float promoted / 1048576.0)
                (Js.Runtime.Builtins.gcMinorCount()) (Js.Runtime.Builtins.gcFullCount()))
        with _ -> ()
    List.ofSeq lines

let reportLines () : string list =
    collectReportLines ()

let flush () =
    if Interlocked.CompareExchange(&flushed, 1, 0) = 0 then
        for line in collectReportLines () do
            eprintfn "%s" line
        try Js.Compile.Compile.dumpShapeTableSnapshot "worker" with _ -> ()
        try Console.Out.Flush(); Console.Error.Flush() with _ -> ()

let install () =
    if Interlocked.CompareExchange(&installed, 1, 0) = 0 then
        if Environment.GetEnvironmentVariable("JS_ALLOW_PTRACE") = "1" then
            try prctl(0x59616d61, unativeint UInt64.MaxValue, 0un, 0un, 0un) |> ignore
            with _ -> ()
        if Environment.GetEnvironmentVariable("JS_PERFMAP") = "1" then
            Js.Runtime.BuiltinRegistry.extraPerfMapSymbols <- Js.Compile.Compile.perfMapSymbols
            Js.Compile.BaselineV4.recordCodeBlockForPerfMap <- Some Js.Compile.Compile.recordExternalCodeBlock
            let stop = new CancellationTokenSource()
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
                stop.Cancel()
                try Js.Runtime.BuiltinRegistry.dumpPerfMap() with _ -> ())
            match Int32.TryParse(Environment.GetEnvironmentVariable("JS_PERFMAP_INTERVAL_MS")) with
            | true, ms when ms > 0 ->
                let dumper = Thread(ThreadStart(fun () ->
                    while not (stop.Token.WaitHandle.WaitOne ms) do
                        try Js.Runtime.BuiltinRegistry.dumpPerfMap() with _ -> ()
                        try eprintfn "[gc-minor-count] %d" (Js.Runtime.Builtins.gcMinorCount()) with _ -> ()))
                dumper.IsBackground <- true
                dumper.Name <- "js-perfmap-dumper"
                dumper.Start()
            | _ -> ()
        if Environment.GetEnvironmentVariable("JS_BUILTIN_COUNTERS") = "1" then
            Js.Runtime.Builtins.resetBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> flush ())

/// Cost attribution for the interactive measurement (`--engine-interactive-measure`).
/// Intervals are Stopwatch timestamp pairs accumulated into named buckets; the measurement
/// driver takes the parent accumulator once per measured phase. Always on: a timestamp pair
/// and a dictionary update per interval, no behaviour change. Stopwatch timestamps are
/// CLOCK_MONOTONIC on Linux, so parent and document-worker timestamps compare directly.
///
/// Bucket name prefixes (the report groups by them):
///   worker.*    execution inside the document worker, excluding native round trips
///   native.*    child-measured native-service round trips to the parent, by operation
///   transport.* request/response framing and pipe time between parent and worker
///   parent.* coord.* ui.* harness.*   parent/UI-side work and handoffs
///   dotnet.*    the managed engine's in-process work (the .NET leg)
///   detail.*    nested in another bucket; reported, never summed
module App.EngineAttribution

open System
open System.Collections.Generic
open System.Diagnostics

let inline now () = Stopwatch.GetTimestamp()
let ms (start: int64) (finish: int64) = float (finish - start) * 1000.0 / float Stopwatch.Frequency

type Bucket = { Name: string; Ms: float; Count: int64; Bytes: int64 }

type Accumulator() =
    let gate = obj()
    let buckets = Dictionary<string, Bucket>(StringComparer.Ordinal)
    let order = ResizeArray<string>()
    member _.Add(name: string, elapsedMs: float, count: int64, bytes: int64) =
        lock gate (fun () ->
            match buckets.TryGetValue name with
            | true, b -> buckets.[name] <- { b with Ms = b.Ms + elapsedMs; Count = b.Count + count; Bytes = b.Bytes + bytes }
            | _ ->
                buckets.[name] <- { Name = name; Ms = elapsedMs; Count = count; Bytes = bytes }
                order.Add name)
    member this.Interval(name: string, start: int64, finish: int64) = this.Add(name, ms start finish, 1L, 0L)
    member this.Interval(name: string, start: int64, finish: int64, bytes: int64) = this.Add(name, ms start finish, 1L, bytes)
    member _.Take() =
        lock gate (fun () ->
            let result = [| for name in order -> buckets.[name] |]
            buckets.Clear()
            order.Clear()
            result)

/// The browser (parent) process accumulator.
let parent = Accumulator()

let time (name: string) (work: unit -> 'T) : 'T =
    let start = now ()
    try work ()
    finally parent.Interval(name, start, now ())

/// Start-up marks of the browser and its document workers: ENGINE_START_LOG=<file> appends one
/// line per mark (`<timestamp> <pid> <process> <mark> jit=<methods>/<ms>`, Stopwatch timestamps,
/// comparable across processes; the .NET JIT's method count and compile time so far). Off when
/// the variable is unset: one test of a static field per mark.
module StartLog =
    let private path = Environment.GetEnvironmentVariable "ENGINE_START_LOG"
    let enabled = not (String.IsNullOrEmpty path)
    let private gate = obj()
    let mark (proc: string) (name: string) =
        if enabled then
            let line =
                sprintf "%d %d %s %s jit=%d/%.1f\n" (now ()) Environment.ProcessId proc name
                    (System.Runtime.JitInfo.GetCompiledMethodCount false)
                    (System.Runtime.JitInfo.GetCompilationTime(false).TotalMilliseconds)
            lock gate (fun () -> IO.File.AppendAllText(path, line))

let private queryNames =
    dict [ 1, "resolve-url"; 2, "fetch-resource"; 7, "poll-image"; 9, "load-font-face"; 10, "media-create"
           11, "media-load"; 12, "media-play"; 13, "media-pause"; 14, "media-attach"; 15, "script-ready"; 16, "media-events"
           17, "location"; 18, "match-media"; 19, "font-match"; 20, "font-face-bytes"; 21, "font-catalog"
           24, "media-state"; 25, "media-loop"; 26, "media-unload"; 30, "poll-images-batch"; 31, "load-font-faces-batch" ]
let private nativeNames =
    dict [ 2, "read-resource"; 3, "fetch"; 4, "poll"; 5, "socket-connect"; 6, "socket-send"; 7, "socket-close"
           8, "rtc"; 9, "media"; 10, "socket-reset"; 11, "reset-world" ]

/// Document-worker side. Marks are taken on the worker's request thread; the VM emits its
/// own marks through a host query that the worker answers locally (EngineVmHost).
module Child =
    [<Literal>]
    let MarkQueryTag = 200uy
    [<Literal>]
    let RequestStart = 3000
    [<Literal>]
    let RequestParsed = 3001
    [<Literal>]
    let RequestExecuted = 3002
    [<Literal>]
    let RequestCollected = 3003
    [<Literal>]
    let RequestEncoded = 3004
    /// VM entry: 1000 + the VM document request tag.
    [<Literal>]
    let VmEntry = 1000
    [<Literal>]
    let VmReturned = 2000
    [<Literal>]
    let VmChainRead = 2001
    /// On the JIT thread (Compile.jitThreadProbe): started, compiled function returned.
    [<Literal>]
    let JitThreadStarted = 2002
    [<Literal>]
    let JitBodyReturned = 2003

    [<Struct>]
    type private Mark =
        { Id: int; At: int64; Native: float; NativeCount: int64; HostLocal: float; Allocated: int64
          /// Process-wide (all threads) CPU time in µs and minor page faults, from getrusage.
          CpuUs: int64; MinorFaults: int64; NurseryBytes: int64 }

    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = false)>]
    extern int private getrusage(int who, nativeint usage)
    /// struct rusage is 144 bytes on x86-64 Linux: utime, stime (timeval), then longs (ru_minflt at 64).
    let private usage = System.Runtime.InteropServices.Marshal.AllocHGlobal 144
    let private readUsage () =
        if getrusage (0, usage) <> 0 then 0L, 0L
        else
            let word (offset: int) = System.Runtime.InteropServices.Marshal.ReadInt64(usage, offset)
            word 0 * 1000000L + word 8 + word 16 * 1000000L + word 24, word 64

    let private gate = obj()
    let private marks = ResizeArray<Mark>()
    let private native = Accumulator()
    let mutable private nativeMs = 0.0
    let mutable private nativeCount = 0L
    let mutable private hostLocalMs = 0.0
    /// Set by the document worker only; elsewhere (in-process VM documents) marks are dropped.
    let mutable enabled = false
    /// The host-query tag being forwarded to the parent, for naming the round trip.
    let mutable pendingQueryTag = 0

    let reset () =
        lock gate (fun () ->
            marks.Clear()
            native.Take() |> ignore
            nativeMs <- 0.0
            nativeCount <- 0L
            hostLocalMs <- 0.0)

    /// Profiling window (tools/gcsample): GCSAMPLE_WINDOW="<open mark id>:<close mark id>" with the
    /// sampler preloaded records samples only between those marks, e.g. "2002:7" for thunk init.
    [<System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)>]
    type WindowFn = delegate of int -> unit
    let private sampleWindow : (int * int * WindowFn) option =
        match Environment.GetEnvironmentVariable "GCSAMPLE_WINDOW" with
        | null | "" -> None
        | spec ->
            match spec.Split(':'), System.Runtime.InteropServices.NativeLibrary.TryGetExport(
                                       System.Runtime.InteropServices.NativeLibrary.GetMainProgramHandle(), "gcsample_window") with
            | [| a; b |], (true, address) ->
                Some (int a, int b, System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<WindowFn>(address))
            | _ -> None
    let private traceNursery = not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable "JS_GC_PAUSE_LOG"))
    let mark (id: int) =
      match sampleWindow with
      | Some (openId, closeId, window) when enabled ->
          if id = openId then window.Invoke 1 elif id = closeId then window.Invoke 0
      | _ -> ()
      if enabled then
        let at = now ()
        let allocated = GC.GetAllocatedBytesForCurrentThread()
        lock gate (fun () ->
            let cpu, faults = readUsage ()
            marks.Add { Id = id; At = at; Native = nativeMs; NativeCount = nativeCount; HostLocal = hostLocalMs; Allocated = allocated
                        CpuUs = cpu; MinorFaults = faults
                        NurseryBytes =
                            if traceNursery && (id = 8 || id = 2 || id = 3) then Js.Runtime.Builtins.nurseryAllocatedBytes ()
                            else 0L })

    let nativeMsSoFar () = lock gate (fun () -> nativeMs)

    /// One native round trip as the child saw it (send, parent handling, response).
    let recordNative (payload: byte[]) (start: int64) (finish: int64) (responseBytes: int) =
        let operation = if payload.Length > 1 then int payload.[1] else 0
        let name =
            if operation = 1 then
                let tag = pendingQueryTag
                match queryNames.TryGetValue tag with
                | true, n -> "native.query." + n
                | _ -> sprintf "native.query.tag%d" tag
            else
                match nativeNames.TryGetValue operation with
                | true, n -> "native." + n
                | _ -> sprintf "native.op%d" operation
        let elapsed = ms start finish
        lock gate (fun () ->
            nativeMs <- nativeMs + elapsed
            nativeCount <- nativeCount + 1L)
        native.Add(name, elapsed, 1L, int64 (payload.Length + responseBytes))

    /// Host-query time spent locally in the child (chain marshalling), excluding native round trips.
    let recordHostLocal (elapsedMs: float) =
        if enabled then lock gate (fun () -> hostLocalMs <- hostLocalMs + elapsedMs)

    [<Literal>]
    let VmEntered = 7

    let private vmOperation tag =
        match tag with
        | 1 -> "worker.vm.open"
        | 2 -> "worker.vm.frame"
        | 3 -> "worker.vm.dispose"
        | 4 -> "worker.vm.input"
        | 5 -> "worker.vm.drive"
        | 6 -> "worker.vm.turn"
        | 7 -> "worker.vm.checkpoint"
        | 8 -> "worker.vm.url"
        | tag -> sprintf "worker.vm.op%d" tag

    /// `entry` is the VM request tag of the VM call the segment belongs to (0 outside one).
    let private segmentName (entry: int) (previous: int) (current: int) =
        match previous, current with
        | id, JitThreadStarted when id > VmEntry && id < VmReturned -> "worker.vm.thread-start"
        | JitThreadStarted, VmEntered -> "worker.vm.thunk-init"
        | JitBodyReturned, VmReturned -> "worker.vm.thread-exit"
        // JIT calls that are not document entries (no VM entry mark): page-JS turns, microtask drains.
        | _, JitThreadStarted -> "worker.pre-jit-other"
        | JitThreadStarted, JitBodyReturned -> "worker.jit-call-other"
        | JitBodyReturned, id when id > VmEntry && id < VmReturned -> "worker.between-vm-calls"
        | JitBodyReturned, _ -> "worker.after-jit-call-other"
        | id, VmEntered when id > VmEntry && id < VmReturned -> "worker.vm.entry"
        | VmEntered, 1 -> "worker.vm.frame.resources"
        | 1, 8 -> "worker.vm.frame.resources"
        | 1, 10 -> "worker.vm.frame.resources"
        | 10, 2 -> "worker.vm.frame.layout-reuse"
        | 8, 2 -> "worker.vm.frame.style-layout"
        | 3, 9 -> "worker.vm.frame.readiness"
        | _, 11 -> "worker.vm.frame.settle-selective-image-layout"
        | _, 12 -> "worker.vm.frame.settle-full-resource-layout"
        | (11 | 12), 1 -> "worker.vm.frame.resources"
        | (11 | 12), 13 -> "worker.vm.checkpoint.resources"
        | VmEntered, 13 when entry = 6 -> "worker.vm.turn.tasks"
        | VmEntered, 13 -> "worker.vm.checkpoint.resources"
        | 13, 14 -> "worker.vm.checkpoint.events"
        | 13, (JitBodyReturned | VmReturned) -> "worker.vm.checkpoint.events"
        | 14, (JitBodyReturned | VmReturned) -> "worker.vm.turn.drive"
        | (11 | 12), (JitBodyReturned | VmReturned) -> "worker.vm.checkpoint.events"
        | 9, 4 -> "worker.vm.frame.serialize"
        | 4, JitBodyReturned -> "worker.vm.frame.commit"
        | 6, JitBodyReturned -> "worker.vm.input.microtasks"
        | VmEntered, 5 -> "worker.vm.input.layout"
        | VmEntered, JitBodyReturned -> vmOperation entry
        | VmEntered, VmReturned -> vmOperation entry
        | RequestStart, RequestParsed -> "worker.parse-request"
        | RequestParsed, RequestExecuted -> "worker.op-managed"
        | RequestParsed, id when id > VmEntry && id < VmReturned -> "worker.pre-vm"
        | VmChainRead, id when id > VmEntry && id < VmReturned -> "worker.between-vm-calls"
        | VmChainRead, RequestExecuted -> "worker.post-vm"
        | RequestExecuted, RequestCollected -> "worker.collect-effects"
        | RequestCollected, RequestEncoded -> "worker.encode-response"
        | VmReturned, VmChainRead -> "worker.vm-response-read"
        | 1002, 1 -> "worker.vm.frame.resources"
        | 1, 2 -> "worker.vm.frame.style-layout"
        | 2, 3 -> "worker.vm.frame.paint"
        | 3, 4 -> "worker.vm.frame.serialize"
        | 4, VmReturned -> "worker.vm.frame.commit"
        | 1004, 5 -> "worker.vm.input.layout"
        | 5, 6 -> "worker.vm.input.dispatch"
        | 6, VmReturned -> "worker.vm.input.microtasks"
        | id, VmReturned when id > VmEntry && id < VmReturned -> vmOperation (id - VmEntry)
        | a, b -> sprintf "worker.segment-%d-%d" a b

    /// The request's buckets: every segment between consecutive marks, split into its own
    /// execution, native round trips and local host-query marshalling. They sum exactly to
    /// the last mark minus the first.
    let take () : Bucket array =
        lock gate (fun () ->
            let result = Accumulator()
            let mutable entry = 0
            for i in 1 .. marks.Count - 1 do
                let a, b = marks.[i - 1], marks.[i]
                if a.Id > VmEntry && a.Id < VmReturned then entry <- a.Id - VmEntry
                let name = segmentName entry a.Id b.Id
                let total = ms a.At b.At
                let dNative = b.Native - a.Native
                let dHost = b.HostLocal - a.HostLocal
                // VM marks are taken on the VM call's own JIT thread (Compile.runWithHeapNamedCore
                // starts one per call), so per-segment thread allocation is meaningless; the
                // request total below uses the worker thread's marks only.
                // Only compare marks inside the same frame's JIT call, never across a world reset.
                let nurseryBytes =
                    match a.Id, b.Id with
                    | 8, 2 | 2, 3 -> b.NurseryBytes - a.NurseryBytes
                    | _ -> 0L
                result.Add(name, total - dNative - dHost, 1L, nurseryBytes)
                // Process CPU (ms, all threads) and minor page faults (Count) during the segment.
                result.Add("detail.cpu." + name.Substring("worker.".Length), float (b.CpuUs - a.CpuUs) / 1000.0,
                           b.MinorFaults - a.MinorFaults, 0L)
                if b.NativeCount > a.NativeCount then
                    result.Add("detail.native-during." + name.Substring("worker.".Length), dNative, b.NativeCount - a.NativeCount, 0L)
            if hostLocalMs > 0.0 then result.Add("worker.hostquery-marshal", hostLocalMs, 0L, 0L)
            if marks.Count > 1 then
                // Worker-thread allocation only; the JIT threads' managed allocation is not included.
                result.Add("detail.worker.request-thread-alloc", 0.0, 1L, marks.[marks.Count - 1].Allocated - marks.[0].Allocated)
            Array.append (result.Take()) (native.Take()))

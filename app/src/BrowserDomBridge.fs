module App.BrowserDomBridge

open System
open System.Collections.Generic
open System.Runtime.InteropServices

// =============================================================================
// Console output collection (for DevTools)
// =============================================================================
let mutable private collectedConsoleOutput = ResizeArray<string>()

let private envFlag name =
    match Environment.GetEnvironmentVariable(name) with
    | null
    | ""
    | "0"
    | "false"
    | "False"
    | "FALSE" -> false
    | _ -> true

/// Receive console output flushed at a managed/JIT call boundary.
let collectConsoleOutput (output: string) =
    for line in output.Split('\n') do
        if line.Length > 0 then collectedConsoleOutput.Add(line)

/// Flush the JIT console output buffer and collect the lines.
let flushAndCollectConsole () : string list =
    try
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output ->
            let start = collectedConsoleOutput.Count
            collectConsoleOutput output
            [ for index in start .. collectedConsoleOutput.Count - 1 -> collectedConsoleOutput.[index] ]
        | None -> []
    with _ -> []

/// Take all collected console output and clear the buffer.
let takeConsoleOutput () : string list =
    let result = collectedConsoleOutput |> Seq.toList
    collectedConsoleOutput.Clear()
    result

// =============================================================================
// Network tracking (for DevTools)
// =============================================================================

type NetworkRecord = {
    Id: int
    Url: string
    Method: string
    StartTime: float
    mutable Status: int
    mutable BodySize: int
    mutable EndTime: float option
}

let mutable private networkLog = ResizeArray<NetworkRecord>()
let private networkUpdates = System.Collections.Generic.Queue<NetworkRecord>()
let private networkLogLock = obj()
let mutable private nextNetworkId = 1
let private maxNetworkActive = 64
let private maxNetworkHistory = 256
let private maxNetworkUpdates = 256

let private snapshotNetworkRecord (entry: NetworkRecord) = {
    Id = entry.Id; Url = entry.Url; Method = entry.Method
    StartTime = entry.StartTime; Status = entry.Status
    BodySize = entry.BodySize; EndTime = entry.EndTime
}

let private addNetworkUpdate entry =
    if networkUpdates.Count = maxNetworkUpdates then networkUpdates.Dequeue() |> ignore
    networkUpdates.Enqueue(snapshotNetworkRecord entry)

let recordNetworkStart (url: string) (meth: string) : int =
    lock networkLogLock (fun () ->
        let active = networkLog |> Seq.sumBy (fun entry -> if entry.EndTime.IsNone then 1 else 0)
        if active >= maxNetworkActive then 0
        else
            if nextNetworkId = System.Int32.MaxValue then failwith "Network diagnostic IDs exhausted"
            let id = nextNetworkId
            nextNetworkId <- nextNetworkId + 1
            let sw = System.Diagnostics.Stopwatch.GetTimestamp()
            let ms = float sw / float System.Diagnostics.Stopwatch.Frequency * 1000.0
            let limited value size =
                if System.String.IsNullOrEmpty value then ""
                elif value.Length > size then value.Substring(0, size)
                else value
            let entry = { Id = id; Url = limited url 1024; Method = limited meth 32; StartTime = ms; Status = 0; BodySize = 0; EndTime = None }
            networkLog.Add entry
            addNetworkUpdate entry
            id)

let recordNetworkComplete (id: int) (status: int) (bodySize: int) =
    lock networkLogLock (fun () ->
        let sw = System.Diagnostics.Stopwatch.GetTimestamp()
        let ms = float sw / float System.Diagnostics.Stopwatch.Frequency * 1000.0
        for entry in networkLog do
            if entry.Id = id && entry.EndTime.IsNone then
                entry.Status <- status
                entry.BodySize <- bodySize
                entry.EndTime <- Some ms
                addNetworkUpdate entry
        while networkLog.Count > maxNetworkActive + maxNetworkHistory do
            let oldestCompleted = networkLog |> Seq.tryFindIndex (fun entry -> entry.EndTime.IsSome)
            match oldestCompleted with
            | Some index -> networkLog.RemoveAt index
            | None -> failwith "Network diagnostic active limit exceeded")

let takeNetworkLog () : NetworkRecord list =
    lock networkLogLock (fun () -> networkLog |> Seq.map snapshotNetworkRecord |> Seq.toList)

/// Drain only diagnostic updates, not the active request records. At most 64
/// entries per response; an idle document does not accumulate unbounded history.
let takeNetworkLogUpdates () : NetworkRecord list =
    lock networkLogLock (fun () ->
        [ for _ in 1 .. min 64 networkUpdates.Count -> networkUpdates.Dequeue() ])

let clearNetworkLog () =
    lock networkLogLock (fun () ->
        networkLog.Clear()
        networkUpdates.Clear()
        nextNetworkId <- 1)

type FetchResult = { Id: int; Status: int; BodyChainId: int; ContentType: string option; Error: string }
type BrowserTestReport = { Passed: bool; Text: string }
type private PendingUtf8Buffer = {
    Bytes: ResizeArray<byte>
    mutable Overflowed: bool
    mutable PendingHighSurrogate: int
}

// Timer records and selection live in the JIT heap. The host retains only a
// count and earliest-deadline hints to wake the pump; it never selects timer IDs.
let private hostTimerLock = obj()
let mutable private hostTimerCount = 0
let mutable private hostTimerMinDeadline = -1L
let mutable private hostBrowserTaskMinDeadline = -1L
let mutable private browserTestReports = System.Collections.Generic.Dictionary<int, BrowserTestReport>()
let mutable private pendingBrowserTestReports = System.Collections.Generic.Dictionary<int, System.Text.StringBuilder>()
let mutable private testReportRuntimeBuiltinsRegistered = false
let timerEntryCount () = lock hostTimerLock (fun () -> hostTimerCount)
let timerRootCount () = 0
let mutable private fetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
let mutable private replayFetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse> * int>()
let mutable private readyFetchIds = System.Collections.Concurrent.ConcurrentQueue<int>()
let mutable private completedFetches = System.Collections.Generic.Queue<FetchResult>()
let mutable private announcedFetchResponses = System.Collections.Generic.HashSet<int>()
let mutable private liveFetchBodyChainRefs = System.Collections.Generic.Dictionary<int, int>()
let mutable private fetchBaseUrl = ""
let mutable private pendingHostBufferBuilders = System.Collections.Generic.Dictionary<int, PendingUtf8Buffer>()
let mutable private nextHostBufferBuilderId = 0
let mutable private totalFetchesStarted = 0
let mutable private totalFetchesCompleted = 0
let private fetchConcurrency = new System.Threading.SemaphoreSlim(8)
let private maxPendingHostBufferBytes = 64 * 1024 * 1024
let private hostWaitWake = new System.Threading.AutoResetEvent(false)
let mutable private hostTimerBaseTimestamp = System.Diagnostics.Stopwatch.GetTimestamp()
let mutable private pageClockMs = 0L
let mutable private pageClockLastTimestamp = hostTimerBaseTimestamp
let mutable private pageClockExecutionDepth = 0
let mutable private pageClockTurnBaseMs = 0L
let mutable private pageClockTurnStartTimestamp = hostTimerBaseTimestamp
let mutable private pageClockTurnCapMs = 0L
let mutable private replayInputs: App.EngineVmInputs.ReplayInputs option = None
let mutable private nativeServices: App.EngineNativeProtocol.Services option = None
let mutable private replayClockEpoch = 0L
type TimerCallbackTraceStats = {
    Enters: int
    Leaves: int
    ActiveId: int
    ActiveKind: int
    LastEnterId: int
    LastLeaveId: int
    LastElapsedMs: int64
    LongCallbacks: int
}
let mutable private activeTimerCallbackId = 0
let mutable private activeTimerCallbackKind = 0
let mutable private activeTimerCallbackStartMs = 0L
let mutable private timerCallbackEnterCount = 0
let mutable private timerCallbackLeaveCount = 0
let mutable private timerCallbackLastEnterId = 0
let mutable private timerCallbackLastLeaveId = 0
let mutable private timerCallbackLastElapsedMs = 0L
let mutable private timerCallbackLongCount = 0
let mutable private timerCallbackFetchYieldDeadlineMs = 0L
let private timerCallbackNames = System.Collections.Generic.Dictionary<int, string>()
let mutable private timerCallbackRegisterCount = 0L

let private ticksToMs (ticks: int64) : int64 =
    if ticks <= 0L then 0L
    else ticks * 1000L / System.Diagnostics.Stopwatch.Frequency

let private rawTimerTraceNowMs () : int64 =
    match replayInputs with
    | Some inputs -> inputs.NowMs - replayClockEpoch
    | None -> ticksToMs (System.Diagnostics.Stopwatch.GetTimestamp() - hostTimerBaseTimestamp)

let private hostNowMsLocked () : int64 =
    match replayInputs with
    | Some inputs -> inputs.NowMs - replayClockEpoch
    | None ->
        let nowTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        if pageClockExecutionDepth > 0 then
            let elapsedMs = ticksToMs (nowTicks - pageClockTurnStartTimestamp)
            pageClockTurnBaseMs + min pageClockTurnCapMs elapsedMs
        else
            let idleMs = ticksToMs (nowTicks - pageClockLastTimestamp)
            pageClockMs + idleMs

let private hostNowMs () : int64 =
    lock hostTimerLock hostNowMsLocked

let private fetchDocumentString (url: string) =
    match nativeServices, replayInputs with
    | Some services, _ -> System.Text.Encoding.UTF8.GetString(services.ReadResource url)
    | None, Some inputs ->
        let response = inputs.ReadResource url
        if response.Status < 200 || response.Status >= 300 then failwithf "HTTP %d for %s" response.Status url
        System.Text.Encoding.UTF8.GetString response.Bytes
    | None, None ->
        let bytes, _, _ = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url System.Threading.CancellationToken.None
        System.Text.Encoding.UTF8.GetString bytes

let private wakeHostWait () : unit =
    try hostWaitWake.Set() |> ignore
    with _ -> ()

let private waitHostOrTimeout (milliseconds: int64) : unit =
    if replayInputs.IsNone then
        let timeout =
            if milliseconds < 0L then System.Threading.Timeout.Infinite
            elif milliseconds > int64 System.Int32.MaxValue then System.Int32.MaxValue
            else int milliseconds
        let waitStartTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        try hostWaitWake.WaitOne(timeout) |> ignore
        with _ ->
            if timeout = System.Threading.Timeout.Infinite then ()
            elif timeout > 0 then System.Threading.Thread.Sleep(timeout)
        let waitEndTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        if waitEndTicks > waitStartTicks then
            lock hostTimerLock (fun () ->
                if replayInputs.IsNone && pageClockExecutionDepth > 0 then
                    let preWaitElapsed = ticksToMs (waitStartTicks - pageClockTurnStartTimestamp)
                    let preWaitBounded = min pageClockTurnCapMs preWaitElapsed
                    let waitedMs = ticksToMs (waitEndTicks - waitStartTicks)
                    pageClockTurnBaseMs <- pageClockTurnBaseMs + preWaitBounded + waitedMs
                    pageClockTurnStartTimestamp <- waitEndTicks
                    pageClockTurnCapMs <- max 0L (pageClockTurnCapMs - preWaitBounded))

let private managedTimerWake =
    new System.Threading.Timer(
        System.Threading.TimerCallback(fun _ -> wakeHostWait()),
        null,
        System.Threading.Timeout.Infinite,
        System.Threading.Timeout.Infinite)

let private armManagedTimerWake () : unit =
    let due =
        lock hostTimerLock (fun () ->
            if replayInputs.IsSome || hostTimerMinDeadline < 0L then
                System.Threading.Timeout.Infinite
            else
                let remaining = max 0L (hostTimerMinDeadline - hostNowMsLocked())
                int (min (int64 System.Int32.MaxValue) remaining))
    try managedTimerWake.Change(due, System.Threading.Timeout.Infinite) |> ignore
    with _ -> ()

let beginExecutionClockScope (capMs: int64) : unit =
    let capMs = max 0L capMs
    lock hostTimerLock (fun () ->
        if replayInputs.IsNone then
            let nowTicks = System.Diagnostics.Stopwatch.GetTimestamp()
            if pageClockExecutionDepth = 0 then
                let idleMs = ticksToMs (nowTicks - pageClockLastTimestamp)
                pageClockMs <- pageClockMs + idleMs
                pageClockLastTimestamp <- nowTicks
                pageClockTurnBaseMs <- pageClockMs
                pageClockTurnStartTimestamp <- nowTicks
                pageClockTurnCapMs <- capMs
            pageClockExecutionDepth <- pageClockExecutionDepth + 1)

let endExecutionClockScope () : unit =
    let shouldRearmWake =
        lock hostTimerLock (fun () ->
            if replayInputs.IsNone && pageClockExecutionDepth > 0 then
                pageClockExecutionDepth <- pageClockExecutionDepth - 1
                if pageClockExecutionDepth = 0 then
                    let nowTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                    let elapsedMs = ticksToMs (nowTicks - pageClockTurnStartTimestamp)
                    let boundedMs = min pageClockTurnCapMs elapsedMs
                    pageClockMs <- pageClockTurnBaseMs + boundedMs
                    pageClockLastTimestamp <- nowTicks
                    pageClockTurnBaseMs <- pageClockMs
                    pageClockTurnStartTimestamp <- nowTicks
                    pageClockTurnCapMs <- 0L
                    hostTimerMinDeadline >= 0L
                else false
            else false)
    if shouldRearmWake then
        armManagedTimerWake()

let withExecutionClockCap (capMs: int64) (f: unit -> 'T) : 'T =
    beginExecutionClockScope capMs
    try f ()
    finally endExecutionClockScope ()

let resetTimerCallbackTraceStats () =
    activeTimerCallbackId <- 0
    activeTimerCallbackKind <- 0
    activeTimerCallbackStartMs <- 0L
    timerCallbackEnterCount <- 0
    timerCallbackLeaveCount <- 0
    timerCallbackLastEnterId <- 0
    timerCallbackLastLeaveId <- 0
    timerCallbackLastElapsedMs <- 0L
    timerCallbackLongCount <- 0
    timerCallbackFetchYieldDeadlineMs <- 0L
    timerCallbackNames.Clear()
    timerCallbackRegisterCount <- 0L

let getTimerCallbackTraceStats () =
    {
        Enters = timerCallbackEnterCount
        Leaves = timerCallbackLeaveCount
        ActiveId = activeTimerCallbackId
        ActiveKind = activeTimerCallbackKind
        LastEnterId = timerCallbackLastEnterId
        LastLeaveId = timerCallbackLastLeaveId
        LastElapsedMs = timerCallbackLastElapsedMs
        LongCallbacks = timerCallbackLongCount
    }

let private timerCallbackTraceEnabled () =
    envFlag "JS_TRACE_BRIDGE_TIMER_CALLBACK" || envFlag "JS_TRACE_BRIDGE_TIMER"

let private timerCallbackName id =
    match timerCallbackNames.TryGetValue(id) with
    | true, name when not (String.IsNullOrWhiteSpace name) -> name
    | _ -> "<anonymous>"

let private timerCallbackLongThresholdMs () =
    match System.Environment.GetEnvironmentVariable("JS_BRIDGE_TIMER_CALLBACK_HOT_MS") with
    | null
    | "" -> 100L
    | raw ->
        match Int64.TryParse raw with
        | true, value -> value
        | _ -> 100L

let private timerCallbackFetchYieldWindowMs () =
    let configured =
        match System.Environment.GetEnvironmentVariable("JS_BRIDGE_ASYNC_YIELD_PENDING_MS") with
        | null
        | "" -> 3000L
        | raw ->
            match Int64.TryParse raw with
            | true, value -> value
            | _ -> 3000L
    max 0L (min 10000L configured)

/// VM scheduling asks only about scalar host work; deferred roots stay in JIT.
let private vmTimerFetchYieldActive () =
    if timerCallbackFetchYieldDeadlineMs <= 0L then false
    elif rawTimerTraceNowMs() >= timerCallbackFetchYieldDeadlineMs then
        timerCallbackFetchYieldDeadlineMs <- 0L
        false
    elif fetchTasks.Count > 0 || replayFetchTasks.Count > 0 || completedFetches.Count > 0 then true
    else
        timerCallbackFetchYieldDeadlineMs <- 0L
        false

let private timerCallbackEnterFromJit (timerId: int64) (kind: int64) : int64 =
    let id = int timerId
    let timerKind = int kind
    activeTimerCallbackId <- id
    activeTimerCallbackKind <- timerKind
    activeTimerCallbackStartMs <- rawTimerTraceNowMs()
    timerCallbackEnterCount <- timerCallbackEnterCount + 1
    timerCallbackLastEnterId <- id
    if timerCallbackTraceEnabled() then
        eprintfn "[bridge-timer-callback] enter id=%d kind=%d name=%s timers=%d fetch=%d/%d" id timerKind (timerCallbackName id) (timerEntryCount()) fetchTasks.Count completedFetches.Count
    1L

let private timerCallbackLeaveFromJit (timerId: int64) : int64 =
    let id = int timerId
    let nowTraceMs = rawTimerTraceNowMs()
    let elapsed = nowTraceMs - activeTimerCallbackStartMs
    timerCallbackLeaveCount <- timerCallbackLeaveCount + 1
    timerCallbackLastLeaveId <- id
    timerCallbackLastElapsedMs <- elapsed
    if elapsed >= timerCallbackLongThresholdMs() then
        timerCallbackLongCount <- timerCallbackLongCount + 1
        if fetchTasks.Count > 0 || replayFetchTasks.Count > 0 || completedFetches.Count > 0 then
            let yieldWindowMs = timerCallbackFetchYieldWindowMs()
            if yieldWindowMs > 0L then
                timerCallbackFetchYieldDeadlineMs <- nowTraceMs + yieldWindowMs
    if timerCallbackTraceEnabled() || elapsed >= timerCallbackLongThresholdMs() then
        eprintfn "[bridge-timer-callback] leave id=%d elapsed=%dms name=%s timers=%d fetch=%d/%d" id elapsed (timerCallbackName id) (timerEntryCount()) fetchTasks.Count completedFetches.Count
    if activeTimerCallbackId = id then
        activeTimerCallbackId <- 0
        activeTimerCallbackKind <- 0
        activeTimerCallbackStartMs <- 0L
    1L

let private publishTimerHintsFromJit (count: int64) (minDeadline: int64) (minBrowserTask: int64) : int64 =
    let deadlineChanged =
        lock hostTimerLock (fun () ->
            let changed = hostTimerMinDeadline <> minDeadline
            hostTimerCount <- int count
            hostTimerMinDeadline <- minDeadline
            hostBrowserTaskMinDeadline <- minBrowserTask
            changed)
    if deadlineChanged then
        armManagedTimerWake()
        wakeHostWait()
    1L

let private releaseFetchResultBuffer (result: FetchResult) : unit =
    if result.BodyChainId > 0 then
        Browser.SharedMemory.releaseImmutableBufferChain result.BodyChainId |> ignore

let private incrementLiveFetchBodyChainRef (chainId: int) : unit =
    match liveFetchBodyChainRefs.TryGetValue(chainId) with
    | true, count -> liveFetchBodyChainRefs.[chainId] <- count + 1
    | false, _ -> liveFetchBodyChainRefs.[chainId] <- 1

let private retainFetchBodyChainForJs (chainId: int) : bool =
    if chainId <= 0 then false
    elif Browser.SharedMemory.addImmutableBufferChainRef chainId then
        incrementLiveFetchBodyChainRef chainId
        if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
            let len = Browser.SharedMemory.immutableBufferChainLength chainId |> Option.defaultValue -1
            eprintfn "[fetch-primitive] retain-js chain=%d len=%d" chainId len
        true
    else
        if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
            eprintfn "[fetch-primitive] retain-js-miss chain=%d" chainId
        false

let private releaseFetchBodyChainFromJs (chainId: int) : bool =
    if chainId <= 0 then false
    else
        if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
            let len = Browser.SharedMemory.immutableBufferChainLength chainId |> Option.defaultValue -1
            eprintfn "[fetch-primitive] release-js chain=%d len=%d" chainId len
        match liveFetchBodyChainRefs.TryGetValue(chainId) with
        | true, count when count > 1 ->
            liveFetchBodyChainRefs.[chainId] <- count - 1
            Browser.SharedMemory.releaseImmutableBufferChain chainId
        | true, _ ->
            liveFetchBodyChainRefs.Remove(chainId) |> ignore
            Browser.SharedMemory.releaseImmutableBufferChain chainId
        | false, _ ->
            Browser.SharedMemory.releaseImmutableBufferChain chainId

let private releaseTrackedFetchBodyChainRefs (refs: System.Collections.Generic.Dictionary<int, int>) : unit =
    for kv in refs |> Seq.toArray do
        for _i = 1 to kv.Value do
            Browser.SharedMemory.releaseImmutableBufferChain kv.Key |> ignore
    refs.Clear()

let private releaseLiveFetchBodyChains () : unit =
    releaseTrackedFetchBodyChainRefs liveFetchBodyChainRefs

let private createFetchBodyChain (segments: System.ArraySegment<byte> list) : int =
    if List.isEmpty segments then 0
    else
        let segmentIds = ResizeArray<int>()
        try
            for segment in segments do
                if not (isNull segment.Array) && segment.Count > 0 then
                    segmentIds.Add(Browser.SharedMemory.createOwnedImmutableBufferSlice segment.Array segment.Offset segment.Count)
            if segmentIds.Count = 0 then 0
            else Browser.SharedMemory.createImmutableBufferChain segmentIds
        with _ ->
            for segmentId in segmentIds do
                Browser.SharedMemory.releaseImmutableBuffer segmentId |> ignore
            reraise()

let private traceFetchResponseSummary (id: int) (status: int) (message: string) (segments: System.ArraySegment<byte> list) (contentType: string option) : unit =
    if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_RESPONSE_SUMMARY") = "1" then
        let total = segments |> List.sumBy (fun segment -> segment.Count)
        let maxBytes = min total (512 * 1024)
        let bytes = Array.zeroCreate<byte> maxBytes
        let mutable offset = 0
        for segment in segments do
            if offset < maxBytes && not (isNull segment.Array) && segment.Count > 0 then
                let count = min segment.Count (maxBytes - offset)
                System.Buffer.BlockCopy(segment.Array, segment.Offset, bytes, offset, count)
                offset <- offset + count
        let text = System.Text.Encoding.UTF8.GetString(bytes, 0, offset)
        let countKey key =
            System.Text.RegularExpressions.Regex.Matches(text, "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"").Count
        let stringField key =
            let m =
                System.Text.RegularExpressions.Regex.Match(
                    text,
                    "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]{0,240})\"")
            if m.Success then m.Groups.[1].Value else ""
        let requestTarget =
            let m = System.Text.RegularExpressions.Regex.Match(message, "BRHTTP2\\n\\d+\\n[A-Z]+(\\d+)\\n([^\\n]+)")
            if m.Success then m.Groups.[2].Value else ""
        eprintfn
            "[fetch-response] id=%d status=%d bytes=%d sampled=%d target=%s ct=%A playability=%s reason=%s streamingData=%d formats=%d adaptiveFormats=%d hls=%d dash=%d mediaUrls=%d title=%s"
            id
            status
            total
            offset
            requestTarget
            contentType
            (stringField "status")
            (stringField "reason")
            (countKey "streamingData")
            (countKey "formats")
            (countKey "adaptiveFormats")
            (countKey "hlsManifestUrl")
            (countKey "dashManifestUrl")
            (countKey "url")
            (stringField "title")

let private watchFetchCompletion (id: int) (task: System.Threading.Tasks.Task) =
    // Capture the owning world's queue; completion may happen after a tab switch.
    let ready = readyFetchIds
    task.ContinueWith(
        System.Action<System.Threading.Tasks.Task>(fun _ ->
            ready.Enqueue id
            wakeHostWait()),
        System.Threading.CancellationToken.None,
        System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
        System.Threading.Tasks.TaskScheduler.Default) |> ignore

let private materializeFetchRequest message =
    let abstractRequest =
        match Browser.HttpFetch.tryParseAbstractHttpRequestMessage message with
        | Some request when not (System.String.IsNullOrWhiteSpace request.Url) -> request
        | _ -> invalidArg "message" "Invalid abstract HTTP request message"
    let body, chain =
        match abstractRequest.Body with
        | None -> None, 0
        | Some (Browser.HttpFetch.AbstractTextBody text) -> Some (Browser.HttpFetch.TextRequestBody text), 0
        | Some (Browser.HttpFetch.AbstractBufferChainBody chainId) ->
            match Browser.SharedMemory.immutableBufferChainSegments chainId with
            | Some segments -> Some (Browser.HttpFetch.SegmentedRequestBody segments), chainId
            | None -> invalidArg "message" "Invalid abstract HTTP request body buffer"
    let request: Browser.HttpFetch.HttpRequest =
        { Url = abstractRequest.Url; Method = abstractRequest.Method
          Headers = abstractRequest.Headers; Body = body }
    request, chain

let private startFetchRequestFromMessage (id: int) (message: string) : unit =
    let requestBaseUrl = fetchBaseUrl
    match nativeServices, replayInputs with
    | Some services, _ ->
        let request, chain = materializeFetchRequest message
        let pending =
            try services.Fetch id requestBaseUrl request
            finally if chain > 0 then Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore
        let local =
            pending.ContinueWith(
                System.Func<System.Threading.Tasks.Task<App.EngineNativeProtocol.FetchResponse>, FetchResult>(fun finished ->
                    let result = finished.GetAwaiter().GetResult()
                    let bodyChain = createFetchBodyChain result.Segments
                    { Id = id; Status = result.Status; BodyChainId = bodyChain; ContentType = result.ContentType; Error = result.Error }),
                System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously)
        fetchTasks.[id] <- local
        watchFetchCompletion id local
    | None, Some inputs ->
        let request, bodyChain = materializeFetchRequest message
        try
            let ready = readyFetchIds
            let task = inputs.Request(App.EngineVmInputs.Fetch(requestBaseUrl, request), onComplete = (fun () -> ready.Enqueue id))
            replayFetchTasks.[id] <- (task, bodyChain)
        with _ ->
            if bodyChain > 0 then Browser.SharedMemory.releaseImmutableBufferChain bodyChain |> ignore
            reraise()
    | None, None ->
        let fetchWork = System.Func<System.Threading.Tasks.Task<FetchResult>>(fun () ->
            task {
                do! fetchConcurrency.WaitAsync()
                try
                    try
                        let (status, segments, contentType) =
                            Browser.NetworkService.fetchByteSegmentsWithAbstractMessageResolved requestBaseUrl message
                        traceFetchResponseSummary id status message segments contentType
                        let bodyChainId = createFetchBodyChain segments
                        if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                            eprintfn "[fetch-primitive] complete id=%d status=%d chain=%d contentType=%A" id status bodyChainId contentType
                        return { Id = id; Status = status; BodyChainId = bodyChainId; ContentType = contentType; Error = "" }
                    with ex ->
                        if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                            eprintfn "[fetch-primitive] error id=%d message=%s" id ex.Message
                        return { Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = ex.Message }
                finally
                    fetchConcurrency.Release() |> ignore
            })
        let task = System.Threading.Tasks.Task.Run<FetchResult>(fetchWork)
        fetchTasks.[id] <- task
        watchFetchCompletion id task
    totalFetchesStarted <- totalFetchesStarted + 1

let private fetchMessageChainFromPrimitives (id: int) (chainId: int) : int =
    if id <= 0 then
        if chainId > 0 then Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
        0
    elif chainId <= 0 then 0
    else
        match Browser.SharedMemory.readImmutableBufferChain chainId with
        | None ->
            Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
            0
        | Some bytes ->
            Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
            let message = System.Text.Encoding.UTF8.GetString(bytes)
            if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                eprintfn "[fetch-primitive] commit id=%d bytes=%d message=%s" id bytes.Length (message.Replace("\n", "\\n"))
            try
                startFetchRequestFromMessage id message
            with ex ->
                completedFetches.Enqueue({ Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = ex.Message })
                totalFetchesStarted <- totalFetchesStarted + 1
                totalFetchesCompleted <- totalFetchesCompleted + 1
                wakeHostWait()
            1

let private appendUtf8Scalar (pending: PendingUtf8Buffer) (scalar: int) : unit =
    let needed =
        if scalar <= 0x7F then 1
        elif scalar <= 0x7FF then 2
        elif scalar <= 0xFFFF then 3
        else 4
    if pending.Bytes.Count + needed > maxPendingHostBufferBytes then
        pending.Overflowed <- true
    elif scalar <= 0x7F then
        pending.Bytes.Add(byte scalar)
    elif scalar <= 0x7FF then
        pending.Bytes.Add(byte (0xC0 ||| (scalar >>> 6)))
        pending.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))
    elif scalar <= 0xFFFF then
        pending.Bytes.Add(byte (0xE0 ||| (scalar >>> 12)))
        pending.Bytes.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
        pending.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))
    else
        pending.Bytes.Add(byte (0xF0 ||| (scalar >>> 18)))
        pending.Bytes.Add(byte (0x80 ||| ((scalar >>> 12) &&& 0x3F)))
        pending.Bytes.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
        pending.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))

let private appendUtf8Replacement (pending: PendingUtf8Buffer) : unit =
    appendUtf8Scalar pending 0xFFFD

let private appendUtf8CodeUnit (pending: PendingUtf8Buffer) (codeUnit: int) : int =
    if codeUnit < 0 || codeUnit > 0xFFFF then
        pending.Overflowed <- true
        0
    else
        let appendCurrent () =
            if codeUnit >= 0xD800 && codeUnit <= 0xDBFF then
                pending.PendingHighSurrogate <- codeUnit
            elif codeUnit >= 0xDC00 && codeUnit <= 0xDFFF then
                appendUtf8Replacement pending
            else
                appendUtf8Scalar pending codeUnit

        if pending.PendingHighSurrogate <> 0 then
            let high = pending.PendingHighSurrogate
            pending.PendingHighSurrogate <- 0
            if codeUnit >= 0xDC00 && codeUnit <= 0xDFFF then
                let scalar = 0x10000 + ((high - 0xD800) <<< 10) + (codeUnit - 0xDC00)
                appendUtf8Scalar pending scalar
            else
                appendUtf8Replacement pending
                appendCurrent()
        else
            appendCurrent()

        if pending.Overflowed then 0 else 1

let private commitUtf8Buffer (pending: PendingUtf8Buffer) : int =
    if pending.PendingHighSurrogate <> 0 then
        pending.PendingHighSurrogate <- 0
        appendUtf8Replacement pending
    if pending.Overflowed then 0
    else
        let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer(pending.Bytes.ToArray())
        Browser.SharedMemory.createImmutableBufferChain [ segmentId ]

let private bufferBuilderBeginFromPrimitives () : int =
    let id = System.Threading.Interlocked.Increment(&nextHostBufferBuilderId)
    if id <= 0 then 0
    else
        pendingHostBufferBuilders.[id] <- {
            Bytes = ResizeArray<byte>()
            Overflowed = false
            PendingHighSurrogate = 0
        }
        id

let private bufferBuilderAppendCodeUnitFromPrimitives (id: int) (codeUnit: int) : int =
    match pendingHostBufferBuilders.TryGetValue(id) with
    | true, pending -> appendUtf8CodeUnit pending codeUnit
    | false, _ -> 0

let private bufferBuilderAppendByteFromPrimitives (id: int) (value: int) : int =
    match pendingHostBufferBuilders.TryGetValue(id) with
    | true, pending ->
        if pending.Bytes.Count + 1 > maxPendingHostBufferBytes then
            pending.Overflowed <- true
            0
        else
            pending.Bytes.Add(byte (value &&& 0xFF))
            1
    | false, _ -> 0

/// `count` bytes from `source` (native memory: a VM bytes block's data) appended at once.
let private bufferBuilderAppendBytesFromPrimitives (id: int) (source: nativeint) (count: int) : int =
    match pendingHostBufferBuilders.TryGetValue(id) with
    | true, pending ->
        if count < 0 || pending.Bytes.Count + count > maxPendingHostBufferBytes then
            pending.Overflowed <- true
            0
        else
            let bytes = Array.zeroCreate<byte> count
            System.Runtime.InteropServices.Marshal.Copy(source, bytes, 0, count)
            pending.Bytes.AddRange(bytes)
            1
    | false, _ -> 0

let private bufferBuilderCommitFromPrimitives (id: int) : int =
    match pendingHostBufferBuilders.TryGetValue(id) with
    | true, pending ->
        pendingHostBufferBuilders.Remove(id) |> ignore
        commitUtf8Buffer pending
    | false, _ -> 0

let private bufferBuilderAbortFromPrimitives (id: int) : int =
    if pendingHostBufferBuilders.Remove(id) then 1 else 0

let resetTestReports () : unit =
    browserTestReports.Clear()
    pendingBrowserTestReports.Clear()

let tryGetTestReport (id: int) : BrowserTestReport option =
    match browserTestReports.TryGetValue(id) with
    | true, report -> Some report
    | false, _ -> None

/// A bytes block (1-byte elements) behind a native address, 0 meaning "no reference".
let private isByteBlock (block: nativeint) : bool =
    block <> 0n
    && int64 (System.Runtime.InteropServices.Marshal.ReadByte block) = Js.QuoteLang.TypedPtr.Offsets.BytesBlockTag
    && System.Runtime.InteropServices.Marshal.ReadByte(block, 1) = 1uy

let private byteBlockLength (block: nativeint) : int =
    System.Runtime.InteropServices.Marshal.ReadInt32(block, int Js.QuoteLang.TypedPtr.Offsets.BlockLength)

/// The Ref stub resolves the VM offset for the duration of this callback. No VM allocation,
/// collection, re-entry or pointer retention; only the newly owned managed bytes escape.
let private chainFromVmString (block: nativeint) =
    if block = 0n || Marshal.ReadByte block <> Js.Value.Tagged.HeapTag.String then -1
    else
        let units = int (uint32 (Marshal.ReadInt32 block) >>> 8)
        if units = 0 then 0
        else
            let data = block + nativeint Js.QuoteLang.TypedPtr.Sizes.StringHeader
            let chars = ReadOnlySpan<char>(data.ToPointer(), units)
            let encoding = System.Text.Encoding.UTF8
            let count = encoding.GetByteCount chars
            if count > maxPendingHostBufferBytes then -1
            else
                let bytes = GC.AllocateUninitializedArray<byte> count
                encoding.GetBytes(chars, bytes.AsSpan()) |> ignore
                let segment = Browser.SharedMemory.createOwnedImmutableBuffer bytes
                Browser.SharedMemory.createImmutableBufferChain [ segment ]

let private strictScriptUtf8 = System.Text.UTF8Encoding(false, true)

let private decodeScriptBytes (segment: ArraySegment<byte>) =
    try strictScriptUtf8.GetString(segment.Array, segment.Offset, segment.Count)
    with :? System.Text.DecoderFallbackException ->
        Browser.VmWire.decodeUtf8 segment.Count (fun i -> int segment.Array.[segment.Offset + i])

/// Valid, contiguous source decodes directly to the compiler's string without a VM string or
/// an intermediate byte array. For views spanning segments, decode across segment boundaries.
let private takeScriptSource chainId =
    if chainId < 0 then None
    elif chainId = 0 then Some ""
    else
        try
            match Browser.SharedMemory.immutableBufferChainLength chainId with
            | Some n when n <= maxPendingHostBufferBytes ->
                match Browser.SharedMemory.immutableBufferChainSegments chainId with
                | Some [segment] -> Some (decodeScriptBytes segment)
                | Some _ ->
                    Browser.SharedMemory.readImmutableBufferChain chainId
                    |> Option.map (fun bytes -> decodeScriptBytes (ArraySegment<byte>(bytes)))
                | None -> None
            | _ -> None
        finally Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore

/// HTML "resolve a module specifier" for the JS engine's module loader; a failure throws the
/// TypeError's message.
let resolveModuleSpecifier (importMap: Browser.ImportMap.ImportMap) (record: Browser.ImportMap.ResolvedRecord -> unit) (baseUrl: string) (specifier: string) =
    match Browser.ImportMap.resolveSpecifierRecording importMap record baseUrl specifier with
    | Ok url -> url
    | Error message -> failwith message

type ModuleLoadState = private {
    PreparedGraphs: Dictionary<int, string option * Js.Compile.ModuleLoader.ResolvedModule list>
    PreparedEntries: Dictionary<int, nativeint>
    CompiledEntries: Dictionary<string, nativeint>
    Sources: Dictionary<string, string>
    ResolvedModules: ResizeArray<Browser.ImportMap.ResolvedRecord>
}

let private freshModuleLoadState () =
    { PreparedGraphs = Dictionary()
      PreparedEntries = Dictionary()
      CompiledEntries = Dictionary(StringComparer.Ordinal)
      Sources = Dictionary(StringComparer.Ordinal)
      ResolvedModules = ResizeArray() }

let mutable private moduleLoadState = freshModuleLoadState ()

let mutable private activeCanvasShm : (nativeint * int) option = None
let mutable private activeCanvasShmCursor = 0

let setCanvasShm (basePtr: nativeint) (capacity: int) =
    activeCanvasShm <- if basePtr <> 0n && capacity > 0 then Some (basePtr, capacity) else None
    activeCanvasShmCursor <- 0

let resetCanvasShmCursor () =
    activeCanvasShmCursor <- 0

let private stageViewToCanvasShm (viewBits: int32) (expectedBytes: int) : int =
    match activeCanvasShm with
    | Some (basePtr, cap) when expectedBytes > 0 && activeCanvasShmCursor <= cap - expectedBytes ->
        let offset = activeCanvasShmCursor
        let copied = App.BrowserWasm.copyTypedArrayToNative viewBits (basePtr + nativeint offset) expectedBytes
        if copied = expectedBytes then
            activeCanvasShmCursor <- (offset + expectedBytes + 63) &&& (~~~63)
            offset
        else -1
    | _ -> -1

let registerSharedBufferPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_buffer_from_string"
        [ Js.Compile.Compile.HostArg.Ref ] Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomUnaryDelegate(fun block -> int64 (chainFromVmString (nativeint block))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_length"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            let id = int chainId
            let len = Browser.SharedMemory.immutableBufferChainLength id |> Option.defaultValue 0
            if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                eprintfn "[fetch-primitive] buffer-length chain=%d len=%d" id len
            int64 len))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_u8"
        (Js.Compile.Compile.DomBinaryDelegate(fun chainId offset ->
            int64 (Browser.SharedMemory.immutableBufferChainByteAt (int chainId) (int offset) |> Option.defaultValue 0)))
    // The VM's bulk read (engine/vm/VmEntry.fs Native.hostBufferBytes): (chain, byte array,
    // offset) -> bytes copied. The chain and offset are Smis; the array is the reference of an F#
    // byte[] (a bytes block of 1-byte elements) the VM has just allocated, filled from `offset`
    // to its length. Raw bytes in a block the collector never scans: no barrier, and nothing
    // here allocates or collects. The result is returned as a Smi.
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_buffer_copy_bytes"
        [ Js.Compile.Compile.HostArg.Smi; Js.Compile.Compile.HostArg.Ref; Js.Compile.Compile.HostArg.Smi ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomTernaryDelegate(fun chain block offset ->
            let block = nativeint block
            if not (isByteBlock block) then 0L
            else
                int64 (Browser.SharedMemory.copyImmutableBufferChainTo
                        (int chain) (int offset)
                        (block + nativeint Js.QuoteLang.TypedPtr.Offsets.BlockData) (byteBlockLength block))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_retain"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if Browser.SharedMemory.addImmutableBufferChainRef (int chainId) then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_buffer_slice"
        (Js.Compile.Compile.DomTernaryDelegate(fun chainId offset length ->
            int64 (Browser.SharedMemory.createImmutableBufferChainSlice (int chainId) (int offset) (int length))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_append"
        (Js.Compile.Compile.DomBinaryDelegate(fun leftChainId rightChainId ->
            int64 (Browser.SharedMemory.appendImmutableBufferChains (int leftChainId) (int rightChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_release"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if Browser.SharedMemory.releaseImmutableBufferChain (int chainId) then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_buffer_builder_begin"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            int64 (bufferBuilderBeginFromPrimitives())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_builder_code_unit"
        (Js.Compile.Compile.DomBinaryDelegate(fun builderId codeUnit ->
            int64 (bufferBuilderAppendCodeUnitFromPrimitives (int builderId) (int codeUnit))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_builder_byte"
        (Js.Compile.Compile.DomBinaryDelegate(fun builderId value ->
            int64 (bufferBuilderAppendByteFromPrimitives (int builderId) (int value))))
    // The VM's bulk append (engine/vm/VmEntry.fs Native.hostBuilderBytes): (builder, byte array,
    // count) -> 1, or 0 when refused. The builder and count are Smis; the array is the reference
    // of an F# byte[] (a bytes block of 1-byte elements) holding at least `count` bytes. Nothing
    // here allocates in the VM heap or collects. The result is returned as a Smi.
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_buffer_builder_bytes"
        [ Js.Compile.Compile.HostArg.Smi; Js.Compile.Compile.HostArg.Ref; Js.Compile.Compile.HostArg.Smi ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomTernaryDelegate(fun builder block count ->
            let block = nativeint block
            if not (isByteBlock block) || int count > byteBlockLength block then 0L
            else
                int64 (bufferBuilderAppendBytesFromPrimitives
                        (int builder) (block + nativeint Js.QuoteLang.TypedPtr.Offsets.BlockData) (int count))))
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_view_copy_to_bytes"
        [ Js.Compile.Compile.HostArg.Raw; Js.Compile.Compile.HostArg.Ref ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomBinaryDelegate(fun viewBits block ->
            let block = nativeint block
            if not (isByteBlock block) then -1L
            else
                int64 (App.BrowserWasm.copyTypedArrayToNative
                        (int32 viewBits)
                        (block + nativeint Js.QuoteLang.TypedPtr.Offsets.BlockData)
                        (byteBlockLength block))))
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_view_stage_canvas_shm"
        [ Js.Compile.Compile.HostArg.Raw; Js.Compile.Compile.HostArg.Smi ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomBinaryDelegate(fun viewBits expectedBytes ->
            int64 (stageViewToCanvasShm (int32 viewBits) (int expectedBytes))))
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_view_copy_from_bytes"
        [ Js.Compile.Compile.HostArg.Raw; Js.Compile.Compile.HostArg.Ref ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomBinaryDelegate(fun viewBits block ->
            let block = nativeint block
            if not (isByteBlock block) then -1L
            else
                int64 (App.BrowserWasm.copyNativeToTypedArray
                        (int32 viewBits)
                        (block + nativeint Js.QuoteLang.TypedPtr.Offsets.BlockData)
                        (byteBlockLength block))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_commit"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderCommitFromPrimitives (int builderId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_abort"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderAbortFromPrimitives (int builderId))))
    Js.Compile.Compile.registerClassicScriptSourceProvider jit takeScriptSource
        (Js.Program.compilePageScriptForNativeExecution jit)
        (fun () -> Js.Program.beginBaselineExecutionTimeout "native-classic-script")
        Js.Program.endBaselineExecutionTimeout
    // The resolved-module-set entries of the graphs resolved since the VM document last took
    // them (HostDom.takeResolvedModules): it keeps the set and merges later import maps with it.
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_take_resolved_modules"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if moduleLoadState.ResolvedModules.Count = 0 then 0L
            else
                let text = Browser.ImportMap.serializeRecords (List.ofSeq moduleLoadState.ResolvedModules)
                moduleLoadState.ResolvedModules.Clear()
                let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer (System.Text.Encoding.UTF8.GetBytes text)
                int64 (Browser.SharedMemory.createImmutableBufferChain [ segmentId ])))
    let readRequest chainId parse =
        match takeScriptSource chainId with
        | None -> None
        | Some text ->
            let first = text.IndexOf('\n')
            let second = if first < 0 then -1 else text.IndexOf('\n', first + 1)
            let third = if second < 0 then -1 else text.IndexOf('\n', second + 1)
            if third < 0 then None
            else
                parse
                    (text.Substring(0, first))
                    (text.Substring(first + 1, second - first - 1))
                    (text.Substring(second + 1, third - second - 1))
                    (text.Substring(third + 1))
    let resolver mapText =
        match Browser.ImportMap.parse mapText "" with
        | Ok map -> resolveModuleSpecifier map moduleLoadState.ResolvedModules.Add
        | Error error -> failwith error
    let fetchModule url =
        match moduleLoadState.Sources.TryGetValue url with
        | true, source -> source
        | false, _ ->
            let source = fetchDocumentString url
            moduleLoadState.Sources.Add(url, source)
            source
    let prepare token key resolve url baseUrl getSource =
        match key with
        | Some url when moduleLoadState.CompiledEntries.ContainsKey url ->
            moduleLoadState.PreparedEntries.Add(token, moduleLoadState.CompiledEntries.[url])
        | _ ->
            let graph = Js.Compile.ModuleLoader.resolveModulesFromUrl resolve url baseUrl (getSource ()) fetchModule
            moduleLoadState.PreparedGraphs.Add(token, (key, graph))
        Some token
    let compile token =
        match moduleLoadState.PreparedEntries.TryGetValue token with
        | true, entry ->
            moduleLoadState.PreparedEntries.Remove token |> ignore
            entry
        | false, _ ->
            let key, graph = moduleLoadState.PreparedGraphs.[token]
            moduleLoadState.PreparedGraphs.Remove token |> ignore
            let entry = Js.Program.compileModuleGraphEntryForNativeExecution jit key.IsSome graph
            key |> Option.iter (fun url -> moduleLoadState.CompiledEntries.Add(url, entry))
            entry
    // Static request: URL, base URL, import map, then a one-character entry identity
    // marker ('1' for a URL entry, '0' for an anonymous inline entry) and source text.
    Js.Compile.Compile.registerModuleGraphProvider jit
        (fun token ->
            readRequest token (fun url baseUrl mapText payload ->
                let key = if payload.[0] = '1' then Some url else None
                prepare token key (resolver mapText) url baseUrl (fun () ->
                    let source = payload.Substring 1
                    key |> Option.iter (fun url -> moduleLoadState.Sources.TryAdd(url, source) |> ignore)
                    source)))
        compile
        (fun () -> Js.Program.beginBaselineExecutionTimeout "native-module-script")
        Js.Program.endBaselineExecutionTimeout
    // Dynamic request: current document base URL, import map, lexical source id, specifier.
    Js.Compile.Compile.registerDynamicModuleGraphProvider jit
        (fun token ->
            readRequest token (fun pageBase mapText sourceId specifier ->
                let resolve = resolver mapText
                let sourceBase = Js.Runtime.FuncTable.sourceImportBase (Int32.Parse sourceId)
                let url = resolve (if sourceBase = "" then pageBase else sourceBase) specifier
                prepare token (Some url) resolve url url (fun () -> fetchModule url)))
        compile
        (fun () -> Js.Program.beginBaselineExecutionTimeout "native-dynamic-module")
        Js.Program.endBaselineExecutionTimeout

let private compileQuoteLangThunk
    (jit: Js.Asm.Jit.JitCompiler)
    (label: string)
    (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl = Js.QuoteLang.Compile.compileGcQuotation quotation.Raw
    let tQl = sw.ElapsedMilliseconds
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit hl
    let tTotal = sw.ElapsedMilliseconds
    if tTotal > 200L || System.Environment.GetEnvironmentVariable("JS_QUOTELANG_THUNK_PROFILE") = "1" then
        eprintfn "[quotelang-thunk] label=%s qlang=%dms ir=%dms total=%dms addr=0x%X" label tQl (tTotal - tQl) tTotal (int64 addr)
    let thunk =
        System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
    int64 addr, thunk

let private quoteLangThunkCache =
    System.Collections.Generic.Dictionary<string, Js.Asm.Jit.JitCompiler * int64 * Js.Compile.Compile.CompiledFuncWithHeap>()

let mutable private quoteLangThunkCacheJit: Js.Asm.Jit.JitCompiler option = None
let mutable private quoteLangThunkCacheHydrated = false

let private shouldPersistQuoteLangThunk (label: string) =
    label <> "quotelang-test-report-install"

let private ensureQuoteLangThunkCacheForJit (jit: Js.Asm.Jit.JitCompiler) =
    match quoteLangThunkCacheJit with
    | Some cachedJit when System.Object.ReferenceEquals(cachedJit, jit) -> ()
    | _ ->
        quoteLangThunkCache.Clear()
        quoteLangThunkCacheJit <- Some jit
        quoteLangThunkCacheHydrated <- false

let private hydrateQuoteLangThunkCacheFromSnapshot (jit: Js.Asm.Jit.JitCompiler) =
    ensureQuoteLangThunkCacheForJit jit
    if not quoteLangThunkCacheHydrated then
        quoteLangThunkCacheHydrated <- true
        match Js.Program.tryGetLoadedRuntimeThunkAddresses() with
        | Some entries ->
            for (label, addr) in entries do
                if addr <> 0L && shouldPersistQuoteLangThunk label then
                    let thunk =
                        System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
                    quoteLangThunkCache.[label] <- (jit, addr, thunk)
        | None -> ()

/// `quotation` is asked for only when the thunk is compiled: a quotation's module deserializes
/// all of its quotations the first time one is read (reflection over the whole runtime), which a
/// process that has every thunk from the snapshot (a document worker) must not pay at start-up.
let private getQuoteLangThunk
    (jit: Js.Asm.Jit.JitCompiler)
    (label: string)
    (quotation: unit -> Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    hydrateQuoteLangThunkCacheFromSnapshot jit
    if not (shouldPersistQuoteLangThunk label) then
        let addr, thunk = compileQuoteLangThunk jit label (quotation ())
        thunk, true
    else
        match quoteLangThunkCache.TryGetValue(label) with
        | true, (cachedJit, _addr, thunk) when System.Object.ReferenceEquals(cachedJit, jit) ->
            thunk, false
        | _ ->
            let addr, thunk = compileQuoteLangThunk jit label (quotation ())
            quoteLangThunkCache.[label] <- (jit, addr, thunk)
            thunk, true

let private allBrowserQuoteLangRuntimeThunks =
    [| "quotelang-fetch-xhr-install", (fun () -> Js.QuoteLang.BrowserNetworkRuntime.fetchXhrGlobalsQuotation)
       "quotelang-fetch-transport-install", (fun () -> Js.QuoteLang.BrowserNetworkRuntime.fetchTransportGlobalsQuotation)
       "quotelang-websocket-install", (fun () -> Js.QuoteLang.BrowserNetworkRuntime.webSocketGlobalsQuotation)
       "quotelang-timer-install", (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerGlobalsQuotation)
       "quotelang-promise-install", (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseGlobalsQuotation)
       "quotelang-webrtc-install", (fun () -> Js.QuoteLang.BrowserWebRtcRuntime.webRtcGlobalsQuotation)
       "quotelang-vm-dom-install", (fun () -> Js.QuoteLang.ThinDomRuntime.vmDomGlobalsQuotation)
       "quotelang-vm-turn-install", (fun () -> Js.QuoteLang.BrowserVmTurnRuntime.globalsQuotation)
       "quotelang-element-interfaces-install", (fun () -> Js.QuoteLang.ThinDomRuntime.elementInterfacesQuotation) |]

/// Every browser thunk that a complete build-time snapshot must contain.
let browserRuntimeThunkLabels = allBrowserQuoteLangRuntimeThunks |> Array.map fst

let private cachedQuoteLangThunkAddresses (jit: Js.Asm.Jit.JitCompiler) =
    let activeLabels =
        HashSet<string>(allBrowserQuoteLangRuntimeThunks |> Array.map fst)
    quoteLangThunkCache
    |> Seq.choose (fun kv ->
        let label = kv.Key
        let (cachedJit, addr, _) = kv.Value
        if System.Object.ReferenceEquals(cachedJit, jit)
           && activeLabels.Contains label
           && shouldPersistQuoteLangThunk label then Some (label, addr) else None)
    |> Seq.toArray

let private prepareAllBrowserQuoteLangRuntimeThunks (jit: Js.Asm.Jit.JitCompiler) : unit =
    let mutable compiledAny = false
    for (label, quotation) in allBrowserQuoteLangRuntimeThunks do
        hydrateQuoteLangThunkCacheFromSnapshot jit
        if not compiledAny && shouldPersistQuoteLangThunk label && not (quoteLangThunkCache.ContainsKey label) then
            eprintfn "[snapshot] WARNING: the runtime snapshot has no browser runtime (%s and the other QuoteLang installers): compiling them now, before the first page." label
        let _, compiledNow = getQuoteLangThunk jit label quotation
        if compiledNow then
            compiledAny <- true
    if compiledAny then
        Js.Program.recaptureRuntimeImageForCurrentWorld()
        Js.Program.saveRuntimeSnapshotWithQuoteLangExtension jit (cachedQuoteLangThunkAddresses jit)

let private runQuoteLangInstaller
    (jit: Js.Asm.Jit.JitCompiler)
    (label: string)
    (quotation: unit -> Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    let thunk, _ = getQuoteLangThunk jit label quotation
    Js.Compile.Compile.runWithHeapNamed label thunk |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

let private installFetchQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let compileAndRun name (quotation: unit -> Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>) =
        runQuoteLangInstaller jit name quotation
    compileAndRun "quotelang-fetch-xhr-install" (fun () -> Js.QuoteLang.BrowserNetworkRuntime.fetchXhrGlobalsQuotation)
    compileAndRun "quotelang-fetch-transport-install" (fun () -> Js.QuoteLang.BrowserNetworkRuntime.fetchTransportGlobalsQuotation)
    Js.Compile.BridgeClass.syncAllocPtr()

let private installWebSocketQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-websocket-install" (fun () -> Js.QuoteLang.BrowserNetworkRuntime.webSocketGlobalsQuotation)

let private installWebRtcQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-webrtc-install" (fun () -> Js.QuoteLang.BrowserWebRtcRuntime.webRtcGlobalsQuotation)

let private installTimerQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-timer-install" (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerGlobalsQuotation)

let private installPromiseQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-promise-install" (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseGlobalsQuotation)

let private installTestReportQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-test-report-install" (fun () -> Js.QuoteLang.BrowserTestRuntime.testReportGlobalsQuotation)

let private testReportBeginFromPrimitives (id: int) : int =
    if id <= 0 then 0
    else
        pendingBrowserTestReports.[id] <- System.Text.StringBuilder()
        browserTestReports.Remove(id) |> ignore
        1

let private appendTestReportCodeUnit (id: int) (codeUnit: int) : unit =
    match pendingBrowserTestReports.TryGetValue(id) with
    | true, builder when codeUnit >= 0 && codeUnit <= 0xFFFF ->
        builder.Append(char codeUnit) |> ignore
    | _ -> ()

let private testReportCommitFromPrimitives (id: int) (passed: int) : int =
    if id <= 0 then 0
    else
        let text =
            match pendingBrowserTestReports.TryGetValue(id) with
            | true, builder ->
                pendingBrowserTestReports.Remove(id) |> ignore
                builder.ToString()
            | false, _ -> ""
        browserTestReports.[id] <- { Passed = passed <> 0; Text = text }
        1

// WebSocket state
type WsEventKind =
    | WsOpen of protocolChainId: int
    | WsMessage of opcode: int * payloadChainId: int
    | WsClose of code: int * reasonChainId: int
    | WsError of messageChainId: int

let mutable private wsConnections = new App.DocumentSocketServices.Session(onReady = wakeHostWait)
let mutable private wsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
let mutable private nextWsId = 1
// WebRTC state — events come from Platform.WebRtcManager, consumed by JS builtins
let mutable private rtcEvents = System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>()
let mutable private rtcJsonEvents = System.Collections.Concurrent.ConcurrentQueue<string>()
let mutable private rtcSession = Platform.WebRtcManager.Session(onReady = wakeHostWait)

let private createWsChainFromBytes (bytes: byte[]) : int =
    let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer bytes
    Browser.SharedMemory.createImmutableBufferChain [ segmentId ]

let private createWsChainFromString (value: string) : int =
    createWsChainFromBytes (System.Text.Encoding.UTF8.GetBytes(if isNull value then "" else value))

let private releaseWsEventBuffers (kind: WsEventKind) : unit =
    let release id =
        if id > 0 then Browser.SharedMemory.releaseImmutableBufferChain id |> ignore
    match kind with
    | WsOpen protocolChainId -> release protocolChainId
    | WsMessage (_, payloadChainId) -> release payloadChainId
    | WsClose (_, reasonChainId) -> release reasonChainId
    | WsError messageChainId -> release messageChainId

let private releaseWsEventBufferFromPayload (payload: byte[]) : unit =
    if payload.Length >= 20 then
        let chainId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 16, 4))
        if chainId > 0 then Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore

let private tryReadUtf8Chain (chainId: int) : string option =
    if chainId <= 0 then Some ""
    else
        Browser.SharedMemory.readImmutableBufferChain chainId
        |> Option.map System.Text.Encoding.UTF8.GetString

let private releaseChainIfPresent (chainId: int) : unit =
    if chainId > 0 then Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore

let private takeUtf8ChainString (chainId: int) : string =
    let text = tryReadUtf8Chain chainId |> Option.defaultValue ""
    releaseChainIfPresent chainId
    text

let private timerCallbackRegisterNameFromJit (timerId: int64) (nameChainId: int64) : int64 =
    if timerId > 0L then
        let name =
            if nameChainId > 0L then takeUtf8ChainString (int nameChainId)
            else ""
        timerCallbackNames.[int timerId] <- name
        if timerCallbackTraceEnabled() then
            eprintfn "[bridge-timer-callback] register-name id=%d name=%s" timerId name
        1L
    else
        releaseChainIfPresent (int nameChainId)
        0L

let private timerCallbackRegisterValueFromJit (timerId: int) (callbackBits: int64) : unit =
    if timerId > 0 then
        timerCallbackRegisterCount <- timerCallbackRegisterCount + 1L
        let fingerprint = sprintf "fn@0x%X#%d" (uint64 callbackBits) timerCallbackRegisterCount
        let label =
            match timerCallbackNames.TryGetValue(timerId) with
            | true, name when not (String.IsNullOrWhiteSpace name) -> sprintf "%s %s" name fingerprint
            | _ -> fingerprint
        timerCallbackNames.[timerId] <- label
        if timerCallbackTraceEnabled() then
            eprintfn
                "[bridge-timer-callback] register-value id=%d callback=0x%X label=%s"
                timerId
                (uint64 callbackBits)
                label


let private importSocketEvent (id: int) (kind: App.DocumentSocketServices.Event) =
    let event =
        match kind with
        | App.DocumentSocketServices.Open protocol -> WsOpen(createWsChainFromString protocol)
        | App.DocumentSocketServices.Message(opcode, bytes) -> WsMessage(opcode, createWsChainFromBytes bytes)
        | App.DocumentSocketServices.Close(code, reason) -> WsClose(code, createWsChainFromString reason)
        | App.DocumentSocketServices.Error message -> WsError(createWsChainFromString message)
    wsEvents.Enqueue(id, event)
    wakeHostWait()

let private startWebSocketConnectionFromChains (id: int) (urlChainId: int) (protocolsChainId: int) : int =
    let url = tryReadUtf8Chain urlChainId
    let protocols = tryReadUtf8Chain protocolsChainId
    releaseChainIfPresent urlChainId
    releaseChainIfPresent protocolsChainId
    match url, protocols with
    | Some url, Some protocols when id > 0 && urlChainId > 0 && not (System.String.IsNullOrWhiteSpace url) ->
        if id >= nextWsId then nextWsId <- id + 1
        let names =
            protocols.Split(',')
            |> Array.map (fun p -> p.Trim())
            |> Array.filter (fun p -> p <> "")
            |> Array.toList
        let accepted =
            match nativeServices with
            | Some services -> services.SocketConnect id url names
            | None -> wsConnections.Connect(id, url, names)
        if accepted then 1 else 0
    | _ -> 0

let private sendWsChainFromPrimitives (id: int) (opcode: int) (chainId: int) : int =
    try
        match Browser.SharedMemory.readImmutableBufferChain chainId with
        | Some bytes when chainId > 0 ->
            let accepted =
                match nativeServices with
                | Some services -> services.SocketSend id opcode bytes
                | None -> wsConnections.Send(id, opcode, bytes)
            if accepted then 1 else 0
        | _ -> 0
    finally releaseChainIfPresent chainId

let private wsCloseFromPrimitives (id: int) (code: int) : int =
    let accepted =
        match nativeServices with
        | Some services -> services.SocketClose id code
        | None -> wsConnections.Close(id, code)
    if accepted then 1 else 0

// ============================================================================
// WebRTC primitive trampolines — JS side reaches these through HostWebRtc.*
// quotations lowered to `browser_rtc_*` builtins. The Platform pipeline
// (Platform.WebRtcManager) is independent; events flow back via sweepRtc-
// EventsToRing into Browser.NativeBridge.sendRtcEvent (defined above).
// ============================================================================

let private parseIceServers (chainId: int) : string list =
    let json = takeUtf8ChainString chainId
    if System.String.IsNullOrWhiteSpace(json) then []
    else
        try
            let doc = System.Text.Json.JsonDocument.Parse(json)
            [for el in doc.RootElement.EnumerateArray() do
                if el.ValueKind = System.Text.Json.JsonValueKind.String then
                    yield el.GetString()
                elif el.ValueKind = System.Text.Json.JsonValueKind.Object then
                    let mutable urls = Unchecked.defaultof<System.Text.Json.JsonElement>
                    if el.TryGetProperty("urls", &urls) then
                        if urls.ValueKind = System.Text.Json.JsonValueKind.String then
                            yield urls.GetString()
                        elif urls.ValueKind = System.Text.Json.JsonValueKind.Array then
                            for u in urls.EnumerateArray() do
                                yield u.GetString() ]
        with _ -> []

let private rtcCreatePeerConnection (iceServersChainId: int) : int =
    let servers = parseIceServers iceServersChainId
    match nativeServices with
    | Some services -> services.RtcCreatePeer servers
    | None -> rtcSession.CreatePeerConnection servers

let private rtcCreateOffer (pcId: int) : int =
    let sdp = match nativeServices with Some services -> services.RtcCreateOffer pcId | None -> rtcSession.CreateOffer pcId
    createWsChainFromString sdp

let private rtcCreateAnswer (pcId: int) : int =
    let sdp = match nativeServices with Some services -> services.RtcCreateAnswer pcId | None -> rtcSession.CreateAnswer pcId
    createWsChainFromString sdp

let private rtcSetLocalDescription (pcId: int) (typeChainId: int) (sdpChainId: int) : int =
    let sdpType = takeUtf8ChainString typeChainId
    let sdp = takeUtf8ChainString sdpChainId
    let kind = if sdpType = "" then "offer" else sdpType
    match nativeServices with
    | Some services -> services.RtcSetLocal pcId kind sdp
    | None -> rtcSession.SetLocalDescription(pcId, kind, sdp)
    1

let private rtcSetRemoteDescription (pcId: int) (typeChainId: int) (sdpChainId: int) : int =
    let sdpType = takeUtf8ChainString typeChainId
    let sdp = takeUtf8ChainString sdpChainId
    let kind = if sdpType = "" then "answer" else sdpType
    match nativeServices with
    | Some services -> services.RtcSetRemote pcId kind sdp
    | None -> rtcSession.SetRemoteDescription(pcId, kind, sdp)
    1

let private rtcAddIceCandidate (pcId: int) (candidateChainId: int) (sdpMidChainId: int) : int =
    let candidate = takeUtf8ChainString candidateChainId
    let sdpMid = takeUtf8ChainString sdpMidChainId
    let mid = if sdpMid = "" then "0" else sdpMid
    match nativeServices with
    | Some services -> services.RtcAddIce pcId candidate mid
    | None -> rtcSession.AddIceCandidate(pcId, candidate, mid)
    1

let private rtcClosePeerConnection (pcId: int) : int =
    match nativeServices with Some services -> services.RtcClose pcId | None -> rtcSession.ClosePeerConnection pcId
    1

let private rtcEnableMedia (pcId: int) : int =
    match nativeServices with Some services -> services.RtcEnableMedia pcId | None -> rtcSession.EnableMedia pcId
    1

let private rtcCreateDataChannel (pcId: int) (labelChainId: int) : int =
    let label = takeUtf8ChainString labelChainId
    match nativeServices with Some services -> services.RtcCreateDataChannel pcId label | None -> rtcSession.CreateDataChannel(pcId, label)

let private rtcSendDataChannel (pcId: int) (dcId: int) (dataChainId: int) : int =
    let data = takeUtf8ChainString dataChainId
    match nativeServices with
    | Some services -> services.RtcSendDataChannel pcId dcId data
    | None -> rtcSession.SendDataChannelMessage(pcId, dcId, data)
    1

let private rtcRpc (pcId: int) (opChainId: int) (argChainId: int) : int =
    let op = takeUtf8ChainString opChainId
    let argJson = takeUtf8ChainString argChainId
    let result =
        match nativeServices with
        | Some services -> services.RtcRpc pcId op argJson
        | None -> rtcSession.HandleRpc(pcId, op, argJson)
    createWsChainFromString result

let private rtcTakeEvent () : int =
    match rtcJsonEvents.TryDequeue() with
    | true, json -> createWsChainFromString json
    | false, _ -> 0

// Ring buffer event polling state
let mutable private currentRegion : Browser.SharedMemory.SharedRegion option = None
let mutable private currentPayload : byte[] = [||]
let mutable private currentEventTypeForJs = 0
let mutable private ringBuiltinsRegistered = false
let mutable private hostAsyncReadyProbe : (unit -> bool) = fun () -> false

let mutable private mediaSession = new App.DocumentMediaServices.Session()

type VmWindowCommand =
    | VmNavigate of int * string
    | VmHistory of int * int * string
    | VmScroll of bool * float * float
    /// A form submitted with POST: the URL, the request's content type and body.
    | VmSubmit of string * string * string

type VmWindowState =
    { Commands: System.Collections.Generic.Queue<VmWindowCommand> }

let mutable private vmWindowState: VmWindowState option = None

let vmWindowHasNavigation () =
    match vmWindowState with
    | Some state ->
        state.Commands |> Seq.exists (function VmNavigate _ | VmSubmit _ | VmHistory (3, _, _) -> true | _ -> false)
    | None -> false

/// Per-tab bridge state snapshot
type BridgeTabState = {
    HostTimerCount: int
    HostTimerMinDeadline: int64
    HostBrowserTaskMinDeadline: int64
    HostTimerBaseTimestamp: int64
    PageClockMs: int64
    PageClockLastTimestamp: int64
    PageClockExecutionDepth: int
    PageClockTurnBaseMs: int64
    PageClockTurnStartTimestamp: int64
    PageClockTurnCapMs: int64
    ReplayInputs: App.EngineVmInputs.ReplayInputs option
    NativeServices: App.EngineNativeProtocol.Services option
    ReplayClockEpoch: int64
    ReplayFetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse> * int>
    ReadyFetchIds: System.Collections.Concurrent.ConcurrentQueue<int>
    TimerFetchYieldDeadline: int64
    FetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>
    CompletedFetches: System.Collections.Generic.Queue<FetchResult>
    AnnouncedFetchResponses: System.Collections.Generic.HashSet<int>
    LiveFetchBodyChainRefs: System.Collections.Generic.Dictionary<int, int>
    FetchBaseUrl: string
    ModuleLoads: ModuleLoadState
    TotalFetchesStarted: int
    TotalFetchesCompleted: int
    WsConnections: App.DocumentSocketServices.Session
    WsEvents: System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>
    NextWsId: int
    MediaSession: App.DocumentMediaServices.Session
    VmWindow: VmWindowState option
    WasmRealm: App.BrowserWasm.Realm option
    RtcSession: Platform.WebRtcManager.Session
    RtcEvents: System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>
    RtcJsonEvents: System.Collections.Concurrent.ConcurrentQueue<string>
}

/// Save current module-level bridge state into a snapshot
let saveBridgeState () : BridgeTabState =
    let timerCount, minDeadline, minBrowserTask, clockMs, clockLastTs, clockDepth, turnBaseMs, turnStartTs, turnCapMs =
        lock hostTimerLock (fun () ->
            hostTimerCount, hostTimerMinDeadline, hostBrowserTaskMinDeadline,
            pageClockMs, pageClockLastTimestamp, pageClockExecutionDepth,
            pageClockTurnBaseMs, pageClockTurnStartTimestamp, pageClockTurnCapMs)
    {
        HostTimerCount = timerCount
        HostTimerMinDeadline = minDeadline
        HostBrowserTaskMinDeadline = minBrowserTask
        HostTimerBaseTimestamp = hostTimerBaseTimestamp
        PageClockMs = clockMs
        PageClockLastTimestamp = clockLastTs
        PageClockExecutionDepth = clockDepth
        PageClockTurnBaseMs = turnBaseMs
        PageClockTurnStartTimestamp = turnStartTs
        PageClockTurnCapMs = turnCapMs
        ReplayInputs = replayInputs
        NativeServices = nativeServices
        ReplayClockEpoch = replayClockEpoch
        ReplayFetchTasks = replayFetchTasks
        ReadyFetchIds = readyFetchIds
        TimerFetchYieldDeadline = timerCallbackFetchYieldDeadlineMs
        FetchTasks = fetchTasks
        CompletedFetches = completedFetches
        AnnouncedFetchResponses = announcedFetchResponses
        LiveFetchBodyChainRefs = liveFetchBodyChainRefs
        FetchBaseUrl = fetchBaseUrl
        ModuleLoads = moduleLoadState
        TotalFetchesStarted = totalFetchesStarted
        TotalFetchesCompleted = totalFetchesCompleted
        WsConnections = wsConnections
        MediaSession = mediaSession
        WsEvents = wsEvents
        NextWsId = nextWsId
        VmWindow = vmWindowState
        WasmRealm = App.BrowserWasm.capture()
        RtcSession = rtcSession
        RtcEvents = rtcEvents
        RtcJsonEvents = rtcJsonEvents
    }

/// Restore module-level bridge state from a snapshot
let restoreBridgeState (s: BridgeTabState) =
    hostTimerBaseTimestamp <- s.HostTimerBaseTimestamp
    replayInputs <- s.ReplayInputs
    nativeServices <- s.NativeServices
    replayClockEpoch <- s.ReplayClockEpoch
    replayFetchTasks <- s.ReplayFetchTasks
    readyFetchIds <- s.ReadyFetchIds
    timerCallbackFetchYieldDeadlineMs <- s.TimerFetchYieldDeadline
    lock hostTimerLock (fun () ->
        hostTimerCount <- s.HostTimerCount
        hostTimerMinDeadline <- s.HostTimerMinDeadline
        hostBrowserTaskMinDeadline <- s.HostBrowserTaskMinDeadline
        pageClockMs <- s.PageClockMs
        pageClockLastTimestamp <- s.PageClockLastTimestamp
        pageClockExecutionDepth <- s.PageClockExecutionDepth
        pageClockTurnBaseMs <- s.PageClockTurnBaseMs
        pageClockTurnStartTimestamp <- s.PageClockTurnStartTimestamp
        pageClockTurnCapMs <- s.PageClockTurnCapMs)
    armManagedTimerWake()
    fetchTasks <- s.FetchTasks
    completedFetches <- s.CompletedFetches
    announcedFetchResponses <- s.AnnouncedFetchResponses
    liveFetchBodyChainRefs <- s.LiveFetchBodyChainRefs
    fetchBaseUrl <- s.FetchBaseUrl
    moduleLoadState <- s.ModuleLoads
    pendingHostBufferBuilders <- System.Collections.Generic.Dictionary<int, PendingUtf8Buffer>()
    nextHostBufferBuilderId <- 0
    totalFetchesStarted <- s.TotalFetchesStarted
    totalFetchesCompleted <- s.TotalFetchesCompleted
    wsConnections <- s.WsConnections
    wsEvents <- s.WsEvents
    mediaSession <- s.MediaSession
    vmWindowState <- s.VmWindow
    App.BrowserWasm.restore s.WasmRealm
    nextWsId <- s.NextWsId
    rtcSession <- s.RtcSession
    rtcEvents <- s.RtcEvents
    rtcJsonEvents <- s.RtcJsonEvents

/// Create a fresh (empty) bridge state for a new tab
let freshBridgeState () : BridgeTabState =
    let nowTicks = System.Diagnostics.Stopwatch.GetTimestamp()
    {
        HostTimerCount = 0
        HostTimerMinDeadline = -1L
        HostBrowserTaskMinDeadline = -1L
        HostTimerBaseTimestamp = nowTicks
        PageClockMs = 0L
        PageClockLastTimestamp = nowTicks
        PageClockExecutionDepth = 0
        PageClockTurnBaseMs = 0L
        PageClockTurnStartTimestamp = nowTicks
        PageClockTurnCapMs = 0L
        ReplayInputs = None
        NativeServices = None
        ReplayClockEpoch = 0L
        ReplayFetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse> * int>()
        ReadyFetchIds = System.Collections.Concurrent.ConcurrentQueue<int>()
        TimerFetchYieldDeadline = 0L
        FetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
        CompletedFetches = System.Collections.Generic.Queue<FetchResult>()
        AnnouncedFetchResponses = System.Collections.Generic.HashSet<int>()
        LiveFetchBodyChainRefs = System.Collections.Generic.Dictionary<int, int>()
        FetchBaseUrl = ""
        ModuleLoads = freshModuleLoadState()
        TotalFetchesStarted = 0
        TotalFetchesCompleted = 0
        WsConnections = new App.DocumentSocketServices.Session(onReady = wakeHostWait)
        WsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
        MediaSession = new App.DocumentMediaServices.Session()
        NextWsId = 1
        VmWindow = None
        WasmRealm = None
        RtcSession = Platform.WebRtcManager.Session(onReady = wakeHostWait)
        RtcEvents = System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>()
        RtcJsonEvents = System.Collections.Concurrent.ConcurrentQueue<string>()
    }

let freshBridgeStateWithReplay (inputs: App.EngineVmInputs.ReplayInputs) : BridgeTabState =
    { freshBridgeState() with ReplayInputs = Some inputs; ReplayClockEpoch = inputs.NowMs }

let private releasePendingFetchTasks
    (tasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>)
    (recorded: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse> * int>) =
    for task in tasks.Values do
        task.ContinueWith(System.Action<System.Threading.Tasks.Task<FetchResult>>(fun finished ->
            if finished.Status = System.Threading.Tasks.TaskStatus.RanToCompletion then
                releaseFetchResultBuffer finished.Result)) |> ignore
    tasks.Clear()
    for _, chainId in recorded.Values do
        if chainId > 0 then Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
    recorded.Clear()

let disposeBridgeState (s: BridgeTabState) : unit =
    App.BrowserWasm.dispose s.WasmRealm
    releasePendingFetchTasks s.FetchTasks s.ReplayFetchTasks
    s.ReadyFetchIds.Clear()
    (s.WsConnections :> System.IDisposable).Dispose()
    lock s.WsEvents (fun () ->
        for _, kind in s.WsEvents.ToArray() do releaseWsEventBuffers kind
        s.WsEvents.Clear())
    for result in s.CompletedFetches do
        releaseFetchResultBuffer result
    s.CompletedFetches.Clear()
    s.AnnouncedFetchResponses.Clear()
    releaseTrackedFetchBodyChainRefs s.LiveFetchBodyChainRefs
    s.RtcSession.Dispose()
    s.RtcEvents.Clear()
    s.RtcJsonEvents.Clear()
    (s.MediaSession :> System.IDisposable).Dispose()

// ============================================================================
// Browser runtime surfaces
// ============================================================================

let private registerFetchAndXhrPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_fetch_message_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun fetchId chainId ->
            int64 (fetchMessageChainFromPrimitives (int fetchId) (int chainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_fetch_body_retain"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if retainFetchBodyChainForJs (int chainId) then chainId else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_fetch_body_release"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if releaseFetchBodyChainFromJs (int chainId) then 1L else 0L))

let private registerEventLoopPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.initEventLoopBoundary jit
    lock hostTimerLock (fun () ->
        let nowTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        hostTimerBaseTimestamp <- nowTicks
        pageClockMs <- 0L
        pageClockLastTimestamp <- nowTicks
        pageClockTurnBaseMs <- 0L
        pageClockTurnStartTimestamp <- nowTicks)
    Js.Compile.Compile.registerManagedPrimitiveI64ResultBuiltin0 jit "browser_host_now_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostNowMs()))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgUnitBuiltin1 jit "browser_host_wait_ms"
        (Js.Compile.Compile.DomUnaryDelegate(fun ms ->
            waitHostOrTimeout ms
            0L))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin3 jit "browser_host_timer_publish_hints"
        (Js.Compile.Compile.DomTernaryDelegate(fun count minDeadline minBrowserTask ->
            publishTimerHintsFromJit count minDeadline minBrowserTask))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_async_ready"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if hostAsyncReadyProbe() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_timer_callback_debug_enabled"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if timerCallbackTraceEnabled() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_host_timer_callback_register_name"
        (Js.Compile.Compile.DomBinaryDelegate(fun timerId nameChainId ->
            timerCallbackRegisterNameFromJit timerId nameChainId))
    // (timer id: Smi, callback: the JS value's bits, unchanged) -> undefined
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_host_timer_callback_register_value"
        [ Js.Compile.Compile.HostArg.Smi; Js.Compile.Compile.HostArg.Raw ]
        Js.Compile.Compile.HostResult.Unit
        (Js.Compile.Compile.DomBinaryDelegate(fun timerId callbackBits ->
            timerCallbackRegisterValueFromJit (int timerId) callbackBits
            0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_host_timer_callback_enter"
        (Js.Compile.Compile.DomBinaryDelegate(fun timerId kind ->
            timerCallbackEnterFromJit timerId kind))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_host_timer_callback_leave"
        (Js.Compile.Compile.DomUnaryDelegate(fun timerId ->
            timerCallbackLeaveFromJit timerId))

let private installEventLoopQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    installTimerQuoteLangRuntimeGlobals jit
    installPromiseQuoteLangRuntimeGlobals jit
    Js.Compile.BaselineV4.invalidateAllICSlots()

let private registerWebSocketPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_ws_connect_chains"
        (Js.Compile.Compile.DomTernaryDelegate(fun wsId urlChainId protocolsChainId ->
            int64 (startWebSocketConnectionFromChains (int wsId) (int urlChainId) (int protocolsChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_ws_send_chain"
        (Js.Compile.Compile.DomTernaryDelegate(fun wsId opcode chainId ->
            int64 (sendWsChainFromPrimitives (int wsId) (int opcode) (int chainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_ws_close"
        (Js.Compile.Compile.DomBinaryDelegate(fun wsId code ->
            int64 (wsCloseFromPrimitives (int wsId) (int code))))

let private registerWebRtcPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_rtc_create_peer_connection"
        (Js.Compile.Compile.DomUnaryDelegate(fun iceChainId ->
            int64 (rtcCreatePeerConnection (int iceChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_rtc_create_offer"
        (Js.Compile.Compile.DomUnaryDelegate(fun pcId ->
            int64 (rtcCreateOffer (int pcId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_rtc_create_answer"
        (Js.Compile.Compile.DomUnaryDelegate(fun pcId ->
            int64 (rtcCreateAnswer (int pcId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_rtc_set_local_desc"
        (Js.Compile.Compile.DomTernaryDelegate(fun pcId typeChainId sdpChainId ->
            int64 (rtcSetLocalDescription (int pcId) (int typeChainId) (int sdpChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_rtc_set_remote_desc"
        (Js.Compile.Compile.DomTernaryDelegate(fun pcId typeChainId sdpChainId ->
            int64 (rtcSetRemoteDescription (int pcId) (int typeChainId) (int sdpChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_rtc_add_ice_candidate"
        (Js.Compile.Compile.DomTernaryDelegate(fun pcId candChainId midChainId ->
            int64 (rtcAddIceCandidate (int pcId) (int candChainId) (int midChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_rtc_close"
        (Js.Compile.Compile.DomUnaryDelegate(fun pcId ->
            int64 (rtcClosePeerConnection (int pcId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_rtc_enable_media"
        (Js.Compile.Compile.DomUnaryDelegate(fun pcId ->
            int64 (rtcEnableMedia (int pcId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_rtc_create_dc"
        (Js.Compile.Compile.DomBinaryDelegate(fun pcId labelChainId ->
            int64 (rtcCreateDataChannel (int pcId) (int labelChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_rtc_dc_send"
        (Js.Compile.Compile.DomTernaryDelegate(fun pcId dcId dataChainId ->
            int64 (rtcSendDataChannel (int pcId) (int dcId) (int dataChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_rtc_rpc"
        (Js.Compile.Compile.DomTernaryDelegate(fun pcId opChainId argChainId ->
            int64 (rtcRpc (int pcId) (int opChainId) (int argChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_rtc_take_event"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            int64 (rtcTakeEvent ())))

// ============================================================================
// Fetch async (fetch() with background HTTP)
// ============================================================================

let private registerTestReportPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    if not testReportRuntimeBuiltinsRegistered then
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_test_report_begin"
            (Js.Compile.Compile.DomUnaryDelegate(fun id ->
                int64 (testReportBeginFromPrimitives (int id))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_test_report_code_unit"
            (Js.Compile.Compile.DomBinaryDelegate(fun id codeUnit ->
                appendTestReportCodeUnit (int id) (int codeUnit)
                1L))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_test_report_commit"
            (Js.Compile.Compile.DomBinaryDelegate(fun id passed ->
                int64 (testReportCommitFromPrimitives (int id) (int passed))))
        testReportRuntimeBuiltinsRegistered <- true

let private installTestReportRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerTestReportPrimitiveBuiltins jit
    installTestReportQuoteLangRuntimeGlobals jit

/// Move completed tasks to the completed queue. Returns true if any completed.
let checkCompletedFetches () : bool =
    let mutable id = 0
    let mutable changed = false
    while readyFetchIds.TryDequeue(&id) do
        match fetchTasks.TryGetValue id with
        | true, task ->
            fetchTasks.Remove(id) |> ignore
            if task.IsFaulted then
                let message = if isNull task.Exception.InnerException then task.Exception.Message else task.Exception.InnerException.Message
                completedFetches.Enqueue({ Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = message })
            elif task.IsCanceled then
                completedFetches.Enqueue({ Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = "Request cancelled" })
            else
                completedFetches.Enqueue(task.Result)
            totalFetchesCompleted <- totalFetchesCompleted + 1
            changed <- true
        | _ ->
            match replayFetchTasks.TryGetValue id with
            | true, (task, bodyChain) ->
                replayFetchTasks.Remove(id) |> ignore
                if bodyChain > 0 then Browser.SharedMemory.releaseImmutableBufferChain bodyChain |> ignore
                let result =
                    try
                        let response = task.GetAwaiter().GetResult()
                        let segments = if response.Bytes.Length = 0 then [] else [System.ArraySegment<byte>(response.Bytes)]
                        let chainId = createFetchBodyChain segments
                        { Id = id; Status = response.Status; BodyChainId = chainId; ContentType = response.ContentType; Error = "" }
                    with ex ->
                        { Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = ex.Message }
                completedFetches.Enqueue(result)
                totalFetchesCompleted <- totalFetchesCompleted + 1
                changed <- true
            | _ -> ()
    changed

let resetTimers () =
    lock hostTimerLock (fun () ->
        hostTimerCount <- 0
        hostTimerMinDeadline <- -1L
        hostBrowserTaskMinDeadline <- -1L
        timerCallbackNames.Clear()
        timerCallbackRegisterCount <- 0L)
    armManagedTimerWake()
    wakeHostWait()

/// Sweep completed fetches into ring. Moves from tasks→completedFetches, then writes IDs to ring.
let sweepFetchesToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    // First move completed tasks to the completed queue
    checkCompletedFetches () |> ignore
    if completedFetches.Count = 0 then false
    else
        // Write one FetchResponse ring event per completed fetch. The completed
        // queue keeps its original chain ref until event dispatch drains it; JS
        // receives a separately retained body ref tracked for explicit consume,
        // clone/transfer, and realm cleanup.
        let mutable wrote = false
        for result in completedFetches |> Seq.toList do
            if not (announcedFetchResponses.Contains(result.Id)) then
                let bodyChainForJs =
                    if result.BodyChainId > 0 && retainFetchBodyChainForJs result.BodyChainId then
                        result.BodyChainId
                    else
                        0
                let sent =
                    Browser.NativeBridge.sendFetchResponse
                        region
                        result.Id
                        result.Status
                        bodyChainForJs
                        (result.ContentType |> Option.defaultValue "")
                        result.Error
                if sent then
                    if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                        let len =
                            if bodyChainForJs > 0 then Browser.SharedMemory.immutableBufferChainLength bodyChainForJs |> Option.defaultValue -1
                            else -1
                        eprintfn "[fetch-primitive] announce id=%d status=%d chain=%d len=%d" result.Id result.Status bodyChainForJs len
                    announcedFetchResponses.Add(result.Id) |> ignore
                    wrote <- true
                elif bodyChainForJs > 0 then
                    releaseFetchBodyChainFromJs bodyChainForJs |> ignore
        wrote

/// Sweep pending WS events into ring. Returns true if any written.
/// Each ring message owns the event metadata; payload buffers are released after JS dispatch.
let sweepWsEventsToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
        if wsEvents.IsEmpty then false
        else
            let mutable wrote = false
            let mutable keepWriting = true
            while keepWriting do
                match wsEvents.TryPeek() with
                | false, _ -> keepWriting <- false
                | true, (handle, kind) ->
                    let subType =
                        match kind with
                        | WsOpen _ -> 1uy
                        | WsMessage _ -> 2uy
                        | WsClose _ -> 3uy
                        | WsError _ -> 4uy
                    let opcode, code, chainId =
                        match kind with
                        | WsOpen protocolChainId -> 0, 0, protocolChainId
                        | WsMessage (opcode, payloadChainId) -> opcode, 0, payloadChainId
                        | WsClose (code, reasonChainId) -> 0, code, reasonChainId
                        | WsError messageChainId -> 0, 0, messageChainId
                    if Browser.NativeBridge.sendWsEvent region handle subType opcode code chainId then
                        let mutable dequeued = Unchecked.defaultof<int * WsEventKind>
                        wsEvents.TryDequeue(&dequeued) |> ignore
                        wrote <- true
                    else
                        keepWriting <- false
            wrote

let hasPendingWebSocketEvents () = not wsEvents.IsEmpty || (nativeServices.IsNone && wsConnections.TryPeekEvent().IsSome)

let private hasOverdueHostTimer () =
    lock hostTimerLock (fun () ->
        hostTimerMinDeadline >= 0L && hostTimerMinDeadline <= hostNowMsLocked())

let private hostAsyncReadyForRuntimeLoop () : bool =
    checkCompletedFetches() |> ignore
    if completedFetches.Count = 0
       && nativeServices.IsNone
       && replayInputs.IsNone
       && fetchTasks.Count > 0
       && (timerCallbackLastElapsedMs >= 50L || hasOverdueHostTimer()) then
        let rawWait = System.Environment.GetEnvironmentVariable("JS_BRIDGE_ASYNC_READY_WAIT_MS")
        let configuredWait =
            match System.Int64.TryParse(rawWait) with
            | true, value -> value
            | _ -> 100L
        let waitMs = int (max 0L (min 250L configuredWait))
        if waitMs > 0 then
            let pending =
                fetchTasks.Values
                |> Seq.map (fun task -> task :> System.Threading.Tasks.Task)
                |> Seq.toArray
            if pending.Length > 0 then
                try System.Threading.Tasks.Task.WaitAny(pending, waitMs) |> ignore
                with _ -> ()
            checkCompletedFetches() |> ignore
    completedFetches.Count > 0
    || vmTimerFetchYieldActive()
    || hasPendingWebSocketEvents()
    || (nativeServices.IsNone && rtcSession.HasPendingEvents)
    || not rtcEvents.IsEmpty

do hostAsyncReadyProbe <- hostAsyncReadyForRuntimeLoop

/// Sweep pending RTC events from WebRtcManager into ring. Returns true if any written.
let sweepRtcEventsToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    // The bridge owns the local event queue. A remote document imports events
    // only via its injected service, never via the process-global RTC manager.
    if nativeServices.IsNone then
        let mutable keep = true
        while keep && rtcEvents.Count < 64 do
            match rtcSession.TakeEvent() with
            | Some event -> rtcEvents.Enqueue(event)
            | None -> keep <- false

    if rtcEvents.IsEmpty then false
    else
        let mutable wrote = false
        let mutable keepWriting = true
        while keepWriting do
            match rtcEvents.TryPeek() with
            | false, _ -> keepWriting <- false
            | true, (pcHandle, kind) ->
                let subType =
                    match kind with
                    | Platform.WebRtcManager.RtcIceCandidate _ -> 1
                    | Platform.WebRtcManager.RtcConnectionStateChange _ -> 2
                    | Platform.WebRtcManager.RtcIceConnectionStateChange _ -> 3
                    | Platform.WebRtcManager.RtcDataChannelOpen _ -> 4
                    | Platform.WebRtcManager.RtcDataChannelMessage _ -> 5
                    | Platform.WebRtcManager.RtcDataChannelClose _ -> 6
                    | Platform.WebRtcManager.RtcError _ -> 7
                    | Platform.WebRtcManager.RtcTrack _ -> 8
                    | Platform.WebRtcManager.RtcJsonEvent _ -> 9
                if Browser.NativeBridge.sendRtcEvent region pcHandle subType then
                    let mutable dequeued = Unchecked.defaultof<int * Platform.WebRtcManager.RtcEventKind>
                    if rtcEvents.TryDequeue(&dequeued) then
                        match Platform.WebRtcManager.serializeEventToJson (fst dequeued) (snd dequeued) with
                        | Some json -> rtcJsonEvents.Enqueue(json)
                        | None -> ()
                    wrote <- true
                else keepWriting <- false
        wrote

// ============================================================================
// Host event ring and async work queries
// ============================================================================

/// Sweep all async completions into the Browser→JS ring buffer.
let private sweepAsyncToRing () : bool =
    match nativeServices with
    | Some services ->
        let drain() =
            let mutable keep = true
            while keep && wsEvents.Count < 64 do
                match services.TakeSocketEvent() with
                | Some (id, kind) -> importSocketEvent id kind
                | None -> keep <- false
            keep <- true
            while keep && rtcEvents.Count < 64 do
                match services.TakeRtcEvent() with
                | Some event -> rtcEvents.Enqueue(event)
                | None -> keep <- false
        drain()
        if wsEvents.Count < 64 && rtcEvents.Count < 64 then
            services.Poll()
            drain()
    | None ->
        let mutable keep = true
        while keep && wsEvents.Count < 64 do
            match wsConnections.TakeEvent() with
            | Some (id, kind) -> importSocketEvent id kind
            | None -> keep <- false
    // Sweep each source even when an earlier one wrote an event.
    let fetch = sweepFetchesToRing ()
    let sockets = sweepWsEventsToRing ()
    let rtc = sweepRtcEventsToRing ()
    fetch || sockets || rtc

/// Ready work, not merely a request which might still be in flight.
let hasReadyWork () : bool =
    hasOverdueHostTimer()
    || not readyFetchIds.IsEmpty
    || completedFetches.Count > 0
    || hasPendingWebSocketEvents()
    || not rtcEvents.IsEmpty
    || (nativeServices.IsNone && rtcSession.HasPendingEvents)

let hasDueTimers () : bool =
    hasOverdueHostTimer()

let nextTimerDueInMs () : int64 option =
    lock hostTimerLock (fun () ->
        if hostTimerMinDeadline < 0L then None
        else Some (hostTimerMinDeadline - hostNowMsLocked()))

let hasTimerDueWithin (windowMs: int) : bool =
    let windowMs = int64 (max 0 windowMs)
    match nextTimerDueInMs() with
    | Some dueMs -> dueMs <= windowMs
    | None -> false

let pendingWorkSummary () : string =
    let timerDetails =
        lock hostTimerLock (fun () ->
            if hostTimerCount = 0 then ""
            else sprintf " next=%+dms" (hostTimerMinDeadline - hostNowMsLocked()))
    sprintf "timers=%d%s fetch=%d/%d/%d/%d wsEvents=%b rtcEvents=%b"
        (timerEntryCount())
        timerDetails
        (fetchTasks.Count + replayFetchTasks.Count)
        completedFetches.Count
        totalFetchesStarted
        totalFetchesCompleted
        (not wsEvents.IsEmpty)
        (not rtcEvents.IsEmpty)

/// Set the current shared region (called during bridge setup).
let setCurrentRegion (region: Browser.SharedMemory.SharedRegion) =
    currentRegion <- Some region

let clearCurrentRegion () =
    currentRegion <- None

let private readCurrentPayloadI32 (offset: int) =
    if offset >= 0 && offset + 4 <= currentPayload.Length then
        System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(currentPayload, offset, 4))
    else 0

let private readCurrentPayloadU16 (offset: int) =
    if offset >= 0 && offset + 2 <= currentPayload.Length then
        int (System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2)))
    else 0

let private readCurrentPayloadU8 (offset: int) =
    if offset >= 0 && offset < currentPayload.Length then int currentPayload.[offset] else 0

let private registerRingEventPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    if not ringBuiltinsRegistered then
        ringBuiltinsRegistered <- true
        Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_event_current_type"
            (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 currentEventTypeForJs))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_i32"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset ->
                int64 (readCurrentPayloadI32 (int offset))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_u16"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset -> int64 (readCurrentPayloadU16 (int offset))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_u8"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset -> int64 (readCurrentPayloadU8 (int offset))))

let private discardCompletedFetchForEvent fetchId =
    announcedFetchResponses.Remove(fetchId) |> ignore
    let mutable released = false
    for _ in 1 .. completedFetches.Count do
        let result = completedFetches.Dequeue()
        if result.Id = fetchId && not released then
            releaseFetchResultBuffer result
            released <- true
        else
            completedFetches.Enqueue(result)
    timerCallbackFetchYieldDeadlineMs <- 0L

let private clearCurrentEvent () =
    currentPayload <- [||]
    currentEventTypeForJs <- 0

let private vmNextEvent () =
    match currentRegion |> Option.bind Browser.NativeBridge.readNextBrowserToJsEvent with
    | Some (eventType, payload) ->
        currentPayload <- payload
        currentEventTypeForJs <- int eventType
        int64 currentEventTypeForJs
    | None ->
        clearCurrentEvent()
        0L

let private vmFinishEvent () =
    match currentEventTypeForJs with
    | 96 -> discardCompletedFetchForEvent (readCurrentPayloadI32 0)
    | 98 -> releaseWsEventBufferFromPayload currentPayload
    | _ -> ()
    clearCurrentEvent()
    1L

let private registerVmTurnPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_sweep_async"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> if sweepAsyncToRing() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_next_event"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmNextEvent()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_finish_event"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmFinishEvent()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_yield_active"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> if vmTimerFetchYieldActive() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_has_navigation"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> if vmWindowHasNavigation() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_shared_dup_handle"
        (Js.Compile.Compile.DomUnaryDelegate(fun handleId -> int64 (App.DedicatedWorker.SharedFdStaging.dupHandleToOutgoingFd (int handleId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_shared_adopt_incoming"
        (Js.Compile.Compile.DomUnaryDelegate(fun fdIndex -> int64 (App.DedicatedWorker.SharedFdStaging.adoptIncomingFd (int fdIndex))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_shared_ipc_mode"
        (Js.Compile.Compile.DomUnaryDelegate(fun mode -> App.DedicatedWorker.SharedFdStaging.setIpcMode (int mode); 1L))

type MediaBridgeTestStats = {
    Creates: int
    Appends: int
    AppendBytes: int64
    Ends: int
    LastMseId: int
}

let mutable private mediaBridgeCreates = 0
let mutable private mediaBridgeAppends = 0
let mutable private mediaBridgeAppendBytes = 0L
let mutable private mediaBridgeEnds = 0
let mutable private mediaBridgeLastMseId = 0

let resetMediaBridgeTestStats () =
    mediaBridgeCreates <- 0
    mediaBridgeAppends <- 0
    mediaBridgeAppendBytes <- 0L
    mediaBridgeEnds <- 0
    mediaBridgeLastMseId <- 0

let getMediaBridgeTestStats () = {
    Creates = mediaBridgeCreates
    Appends = mediaBridgeAppends
    AppendBytes = mediaBridgeAppendBytes
    Ends = mediaBridgeEnds
    LastMseId = mediaBridgeLastMseId
}

let private traceMedia (message: string) =
    if envFlag "JS_TRACE_MEDIA" then
        eprintfn "[media] %s" message

let private mediaMseCreateFromPrimitive () : int =
    let id = match nativeServices with Some services -> services.MediaCreate() | None -> mediaSession.Create()
    mediaBridgeCreates <- mediaBridgeCreates + 1
    mediaBridgeLastMseId <- id
    traceMedia (sprintf "mse-create mse=%d" id)
    id

let private mediaMseAppendFromPrimitive (mseId: int) (chainId: int) : int =
    try
        try
            match Browser.SharedMemory.immutableBufferChainSegments chainId with
            | Some segments ->
                let result =
                    match nativeServices with
                    | Some services -> services.MediaAppend mseId segments
                    | None -> mediaSession.Append(mseId, segments)
                if result > 0 then
                    if mseId > 0 then
                        let bytesWritten = segments |> List.sumBy (fun segment -> int64 segment.Count)
                        mediaBridgeAppends <- mediaBridgeAppends + 1
                        mediaBridgeAppendBytes <- mediaBridgeAppendBytes + bytesWritten
                        mediaBridgeLastMseId <- mseId
                        traceMedia (sprintf "mse-append mse=%d chain=%d bytes=%d res=%d" mseId chainId bytesWritten result)
                    else
                        traceMedia (sprintf "mse-append-audio mse=%d chain=%d res=%d" (-mseId) chainId result)
                    result
                else
                    traceMedia (sprintf "mse-append miss mse=%d chain=%d" mseId chainId)
                    0
            | _ ->
                traceMedia (sprintf "mse-append miss mse=%d chain=%d" mseId chainId)
                0
        with ex ->
            traceMedia (sprintf "mse-append failed mse=%d chain=%d: %s" mseId chainId ex.Message)
            0
    finally
        if chainId > 0 then Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore

let private mediaMseEndFromPrimitive (mseId: int) : int =
    let ended = match nativeServices with Some services -> services.MediaEnd mseId | None -> mediaSession.End mseId
    if ended then
        mediaBridgeEnds <- mediaBridgeEnds + 1
        mediaBridgeLastMseId <- mseId
        traceMedia (sprintf "mse-end mse=%d" mseId)
        1
    else
        traceMedia (sprintf "mse-end miss mse=%d" mseId)
        0

let private windowStringChain (value: string) =
    let bytes = System.Text.Encoding.UTF8.GetBytes(value)
    let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer bytes
    Browser.SharedMemory.createImmutableBufferChain [ segmentId ]

let private finiteOrZero value =
    if Double.IsFinite value then value else 0.0

let private enqueueVmWindowCommand command =
    vmWindowState |> Option.iter (fun state -> state.Commands.Enqueue command)

let private vmScroll relative (xBits: int64) (yBits: int64) =
    let x = BitConverter.Int64BitsToDouble xBits |> finiteOrZero
    let y = BitConverter.Int64BitsToDouble yBits |> finiteOrZero
    enqueueVmWindowCommand (VmScroll(relative, x, y))
    1

/// QuoteLang's URL constructor uses the same URL Standard parser as the VM document.
let private parseWindowUrl (mode: int) (inputChainId: int) (baseChainId: int) =
    let input = takeUtf8ChainString inputChainId
    let baseText = takeUtf8ChainString baseChainId
    let parsedBase =
        match mode with
        | 1 -> Some (Browser.WhatwgUrl.parse baseText None)
        | 0 -> None
        | _ -> invalidArg "mode" "Document-relative URL parsing belongs to the VM document."
    let result =
        match parsedBase with
        | Some None -> None
        | Some (Some b) -> Browser.WhatwgUrl.parse input (Some b)
        | None -> Browser.WhatwgUrl.parse input None
    let text =
        match result with
        | None -> ""
        | Some r ->
            [ Browser.WhatwgUrl.href r; Browser.WhatwgUrl.getProtocol r; r.Username; r.Password
              Browser.WhatwgUrl.getHost r; Browser.WhatwgUrl.getHostname r; Browser.WhatwgUrl.getPort r
              Browser.WhatwgUrl.getPathname r; Browser.WhatwgUrl.getSearch r; Browser.WhatwgUrl.getHash r
              Browser.WhatwgUrl.origin r ]
            |> List.map (fun part -> part + "\n")
            |> String.concat ""
    windowStringChain text

let private vmNavigate mode urlChainId =
    enqueueVmWindowCommand (VmNavigate(mode, takeUtf8ChainString urlChainId))
    1

let private vmHistory mode delta urlChainId =
    enqueueVmWindowCommand (VmHistory(mode, delta, takeUtf8ChainString urlChainId))
    1

let private registerWindowPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_dom_scroll_to"
        (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits -> int64 (vmScroll false xBits yBits)))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_dom_scroll_by"
        (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits -> int64 (vmScroll true xBits yBits)))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_url_parse"
        (Js.Compile.Compile.DomTernaryDelegate(fun mode input baseUrl -> int64 (parseWindowUrl (int mode) (int input) (int baseUrl))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_navigate"
        (Js.Compile.Compile.DomBinaryDelegate(fun mode urlChain -> int64 (vmNavigate (int mode) (int urlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_history"
        (Js.Compile.Compile.DomTernaryDelegate(fun mode delta urlChain -> int64 (vmHistory (int mode) (int delta) (int urlChain))))

let private registerMediaPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_media_mse_create"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (mediaMseCreateFromPrimitive())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_media_mse_append"
        (Js.Compile.Compile.DomBinaryDelegate(fun id chain -> int64 (mediaMseAppendFromPrimitive (int id) (int chain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_media_mse_end"
        (Js.Compile.Compile.DomUnaryDelegate(fun id -> int64 (mediaMseEndFromPrimitive (int id))))

/// The primitive builtins the browser's QuoteLang runtime calls, registered before its
/// installers are compiled or run.
let private registerBrowserPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    registerSharedBufferPrimitiveBuiltins jit
    registerWindowPrimitiveBuiltins jit
    registerMediaPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    registerWebRtcPrimitiveBuiltins jit
    registerRingEventPrimitiveBuiltins jit
    registerVmTurnPrimitiveBuiltins jit

/// Build-time step (App --build-runtime-snapshot): the JS runtime and every browser
/// QuoteLang installer compiled into the runtime snapshot next to the binaries, as the
/// first page load would, so a user's first launch compiles nothing. Returns the
/// snapshot's path and how many installer thunks the loaded or written snapshot holds.
let prepareRuntimeSnapshot () : string * int =
    let jit = Js.Program.ensureJitInitialized()
    Js.Program.newWorldFromRuntimeImage()
    registerBrowserPrimitiveBuiltins jit
    prepareAllBrowserQuoteLangRuntimeThunks jit
    let thunks =
        match Js.Program.tryGetLoadedRuntimeThunkAddresses() with
        | Some entries -> entries.Length
        | None -> 0
    Js.Program.runtimeSnapshotPath (), thunks


let hasVmWindowCommands () =
    match vmWindowState with
    | None -> false
    | Some state -> state.Commands.Count > 0

let takeVmWindowCommands () =
    match vmWindowState with
    | None -> []
    | Some state ->
        let commands = state.Commands |> Seq.toList
        state.Commands.Clear()
        commands


/// A form submission of the VM document (HTML "submit"): GET navigates to the URL with its
/// query, POST to the URL with the body.
let enqueueVmFormSubmission (httpMethod: string) (url: string) (contentType: string) (body: string) =
    if httpMethod = "post" then enqueueVmWindowCommand (VmSubmit(url, contentType, body))
    else enqueueVmWindowCommand (VmNavigate(1, url))

/// TextEncoder and TextDecoder for the VM window.
let private textCodingScript = lazy (
    use stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Browser.TextCoding.js")
    use reader = new IO.StreamReader(stream)
    reader.ReadToEnd())

/// Full W3C WebRTC + MediaDevices runtime for the VM window.
let private webRtcScript = lazy (
    use stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Browser.WebRtc.js")
    use reader = new IO.StreamReader(stream)
    reader.ReadToEnd())

/// Test documents additionally expose `__browserTestReport`.
let mutable vmTestReportRuntime = false

let private sharedCloneBridgeScript = """(function () {
    var wasmShared = globalThis.__browserWasmShared;
    if (wasmShared !== undefined) delete globalThis.__browserWasmShared;
    var sabProto = typeof SharedArrayBuffer === 'function' ? SharedArrayBuffer.prototype : undefined;
    globalThis.__browserSharedClone = {
        tryDup: function (v) {
            if (wasmShared) {
                var wm = wasmShared.tryExport(v);
                if (wm) {
                    var fdi = $browser_shared_dup_handle(wm[0]);
                    if (fdi === -1) return [0, 0, 0, 0, 0];
                    return [20, fdi, wm[1], wm[2], 0];
                }
            }
            var hid = $js_sab_handle(v);
            if (hid >= 0) {
                var fdIdx = $browser_shared_dup_handle(hid);
                if (fdIdx === -1) return [0, 0, 0, 0, 0];
                return [19, fdIdx, v.byteLength, v.maxByteLength, v.growable ? 1 : 0];
            }
            return null;
        },
        adoptSab: function (fdIdx) {
            var hid = $browser_shared_adopt_incoming(fdIdx);
            if (hid < 0 || !sabProto) return null;
            var sab = Object.create(sabProto);
            if (!$js_sab_attach(sab, hid)) return null;
            return sab;
        },
        adoptWasmMem: function (fdIdx, initPages, maxPages) {
            var hid = $browser_shared_adopt_incoming(fdIdx);
            if (hid < 0 || !wasmShared) return null;
            return wasmShared.adopt(hid, initPages, maxPages);
        },
        ipcMode: function (mode) {
            return $browser_shared_ipc_mode(mode);
        }
    };
})();"""

/// Install the browser runtime in the current VM document world. The document URL is the
/// base for relative requests and their Origin, Referer and Sec-Fetch-* headers.
let installVmBrowserRuntime (region: Browser.SharedMemory.SharedRegion) (documentUrl: string) =
    let jit = Js.Program.ensureJitInitialized()
    setCurrentRegion region
    fetchBaseUrl <- documentUrl
    vmWindowState <- Some { Commands = System.Collections.Generic.Queue() }
    registerBrowserPrimitiveBuiltins jit
    installEventLoopQuoteLangRuntimeGlobals jit
    runQuoteLangInstaller jit "quotelang-vm-dom-install" (fun () -> Js.QuoteLang.ThinDomRuntime.vmDomGlobalsQuotation)
    runQuoteLangInstaller jit "quotelang-vm-turn-install" (fun () -> Js.QuoteLang.BrowserVmTurnRuntime.globalsQuotation)
    runQuoteLangInstaller jit "quotelang-element-interfaces-install" (fun () -> Js.QuoteLang.ThinDomRuntime.elementInterfacesQuotation)
    installFetchQuoteLangRuntimeGlobals jit
    installWebSocketQuoteLangRuntimeGlobals jit
    installWebRtcQuoteLangRuntimeGlobals jit
    if vmTestReportRuntime then installTestReportRuntimeSurface jit
    App.BrowserWasm.install jit
    let cloneEntry = Js.Compile.Compile.compileWithBuiltinAccess true jit sharedCloneBridgeScript
    Js.Compile.Compile.runWithHeapNamed "browser-shared-clone-install" cloneEntry |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()
    Js.Program.runPageScriptForEffects textCodingScript.Value
    Js.Program.runPageScriptForEffects webRtcScript.Value
    Js.Compile.BaselineV4.invalidateAllICSlots()


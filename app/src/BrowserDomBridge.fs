module App.BrowserDomBridge

open System
open System.Globalization
open System.IO
open System.Collections.Generic

// Live JS bridge state for the current page.
type PageContext = {
    Id: int
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
    WrappedNodeCache: Dictionary<int, int64>
    ParserExternalScriptUrls: HashSet<string>
}

type PageJsBridge = {
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
    Context: PageContext
}

// =============================================================================
// Form submit callback (set by BrowserApp to wire form.submit() from JS)
// =============================================================================
/// Called when JS invokes form.submit(). Takes the DOM form node.
let mutable formSubmitCallback : (Browser.MutableDom.DomNode -> unit) option = None
/// Called when JS invokes form.reset(). Takes the DOM form node.
let mutable formResetCallback : (Browser.MutableDom.DomNode -> unit) option = None

// =============================================================================
// Scroll callbacks (set by BrowserApp)
// =============================================================================
let mutable scrollToCallback : (float -> float -> unit) option = None
let mutable scrollByCallback : (float -> float -> unit) option = None
let mutable scrollIntoViewCallback : (int -> unit) option = None

// =============================================================================
// History callbacks (set by BrowserApp)
// =============================================================================
let mutable pushStateCallback : (string -> unit) option = None
let mutable replaceStateCallback : (string -> unit) option = None

// =============================================================================
// Navigation callbacks (set by BrowserApp)
// =============================================================================
let mutable navigateCallback : (string -> unit) option = None
let mutable reloadCallback : (unit -> unit) option = None
let mutable goBackCallback : (unit -> unit) option = None
let mutable goForwardCallback : (unit -> unit) option = None

// =============================================================================
// Viewport size callbacks (set by BrowserApp)
// =============================================================================
let mutable getViewportWidthCallback : (unit -> int) option = None
let mutable getViewportHeightCallback : (unit -> int) option = None

// =============================================================================
// Console output collection (for DevTools)
// =============================================================================
let mutable private collectedConsoleOutput = ResizeArray<string>()
let mutable private nextPageContextId = 1

/// Flush the JIT console output buffer and collect the lines.
let flushAndCollectConsole () : string list =
    try
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output ->
            let lines = output.Split('\n')
            for line in lines do
                if line.Length > 0 then
                    collectedConsoleOutput.Add(line)
                    if System.Environment.GetEnvironmentVariable("JS_BROWSER_PRINT_PROBES") = "1"
                       && line.StartsWith("probe:", StringComparison.Ordinal) then
                        eprintfn "%s" line
            lines |> Array.toList |> List.filter (fun s -> s.Length > 0)
        | None -> []
    with _ -> []

let private jsStringLiteral (value: string) =
    let b = System.Text.StringBuilder(value.Length + 2)
    b.Append('"') |> ignore
    for ch in value do
        match ch with
        | '"' -> b.Append("\\\"") |> ignore
        | '\\' -> b.Append("\\\\") |> ignore
        | '\n' -> b.Append("\\n") |> ignore
        | '\r' -> b.Append("\\r") |> ignore
        | '\t' -> b.Append("\\t") |> ignore
        | _ when int ch < 0x20 || int ch > 0x7E ->
            b.Append("\\u").Append((int ch).ToString("X4", CultureInfo.InvariantCulture)) |> ignore
        | _ -> b.Append(ch) |> ignore
    b.Append('"') |> ignore
    b.ToString()

let private emitJsWindowProbe (label: string) (names: string list) =
    if names.Length > 0 then
        let namesLiteral = names |> List.map jsStringLiteral |> String.concat ","
        let script =
            "(function(){"
            + "function d(v){try{if(v===void 0)return'undefined';if(v===null)return'null';var t=typeof v;"
            + "if(t==='string')return'str('+v.length+'):'+v.slice(0,160);"
            + "if(t==='number'||t==='boolean'||t==='bigint')return t+':'+String(v);"
            + "if(t==='function'){var fk=[];try{fk=Object.keys(v).slice(0,8)}catch(e){}return'fn:'+((v&&v.name)||'')+' keys='+fk.join(',')}"
            + "if(t==='object'){var k=[];try{k=Object.keys(v).slice(0,8)}catch(e){}return'obj:'+((v&&v.constructor&&v.constructor.name)||'')+' keys='+k.join(',')}"
            + "return t+':'+String(v).slice(0,160)}catch(e){return'desc-error:'+((e&&e.message)||e)}}"
            + "function prop(n){try{var v=window[n];var own=Object.prototype.hasOwnProperty.call(window,n)?'own':'inherited';"
            + "var pd=Object.getOwnPropertyDescriptor(window,n);var ds=pd?(pd.get?'get':(pd.set?'set':'data')):'no-desc';"
            + "return n+'='+d(v)+'/'+own+'/'+ds}catch(e){return n+'=<throw:'+((e&&e.message)||e)+'>'}}"
            + "var ns=[" + namesLiteral + "], out=[];for(var i=0;i<ns.length;i++)out.push(prop(ns[i]));"
            + "console.log('probe:host:" + label.Replace("'", "") + " '+out.join(' | '));"
            + "})()"
        try
            Js.Program.runPageScriptForEffectsNoManagedRepair script
            flushAndCollectConsole() |> ignore
        with ex ->
            eprintfn "[probe:host:%s] js probe failed: %s" label ex.Message

let private describeProbeContextValue (offset: int64) =
    try
        let bits = Js.Runtime.Context.readCtx64 (int offset)
        if bits = 0L then "<none>" else sprintf "0x%X" (uint64 bits)
    with ex ->
        sprintf "<read-failed:%s>" ex.Message

/// Take all collected console output and clear the buffer.
let takeConsoleOutput () : string list =
    let result = collectedConsoleOutput |> Seq.toList
    collectedConsoleOutput.Clear()
    result

let private browserDebugEnabled () =
    match Environment.GetEnvironmentVariable("JS_BROWSER_DEBUG") with
    | null
    | ""
    | "0"
    | "false"
    | "False"
    | "FALSE" -> false
    | _ -> true

let private quoteLangFullBrowserDomEnabled (_baselineJit: bool) =
    true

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
let mutable private nextNetworkId = 1

let recordNetworkStart (url: string) (meth: string) : int =
    let id = nextNetworkId
    nextNetworkId <- nextNetworkId + 1
    let sw = System.Diagnostics.Stopwatch.GetTimestamp()
    let ms = float sw / float System.Diagnostics.Stopwatch.Frequency * 1000.0
    networkLog.Add({ Id = id; Url = url; Method = meth; StartTime = ms; Status = 0; BodySize = 0; EndTime = None })
    id

let recordNetworkComplete (id: int) (status: int) (bodySize: int) =
    let sw = System.Diagnostics.Stopwatch.GetTimestamp()
    let ms = float sw / float System.Diagnostics.Stopwatch.Frequency * 1000.0
    for entry in networkLog do
        if entry.Id = id then
            entry.Status <- status
            entry.BodySize <- bodySize
            entry.EndTime <- Some ms

let takeNetworkLog () : NetworkRecord list =
    let result = networkLog |> Seq.toList
    result

let clearNetworkLog () =
    networkLog.Clear()
    nextNetworkId <- 1

type ScriptEntry =
    | InlineScript of string * string
    | ExternalScript of string * string
    | InlineModule of string * string
    | ExternalModule of string * string

let private getScriptType (attrs: string) =
    let typeRe = System.Text.RegularExpressions.Regex(
        @"type\s*=\s*[""']([^""']+)[""']",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    let m = typeRe.Match(attrs)
    if not m.Success then Some false  // no type = classic JS
    else
        let t = m.Groups.[1].Value.Trim().ToLowerInvariant()
        if t = "module" then Some true
        elif t = "" || t = "text/javascript" || t = "application/javascript" then Some false
        else None  // non-JS type

let extractScripts (html: string) : ScriptEntry list =
    let re = System.Text.RegularExpressions.Regex(
        @"<script\b([^>]*)>([\s\S]*?)</script>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    let srcRe = System.Text.RegularExpressions.Regex(
        @"src\s*=\s*[""']([^""']+)[""']",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    re.Matches(html)
    |> Seq.cast<System.Text.RegularExpressions.Match>
    |> Seq.choose (fun m ->
        let attrs = m.Groups.[1].Value
        match getScriptType attrs with
        | None -> None  // skip non-JS scripts
        | Some isModule ->
        let code = m.Groups.[2].Value
        let srcMatch = srcRe.Match(attrs)
        if srcMatch.Success then
            Some (if isModule then ExternalModule (srcMatch.Groups.[1].Value, attrs)
                  else ExternalScript (srcMatch.Groups.[1].Value, attrs))
        elif String.IsNullOrWhiteSpace(code) then None
        else Some (if isModule then InlineModule (code, attrs) else InlineScript (code, attrs)))
    |> Seq.toList

let extractInlineScripts (html: string) : string list =
    extractScripts html
    |> List.choose (function InlineScript (s, _) -> Some s | _ -> None)

let clearDomBridgeHandlers () =
    Js.Runtime.HostInteropRegistry.clearDomHooks()
    scrollToCallback <- None
    scrollByCallback <- None
    scrollIntoViewCallback <- None
    pushStateCallback <- None
    replaceStateCallback <- None
    navigateCallback <- None
    reloadCallback <- None
    goBackCallback <- None
    goForwardCallback <- None
    getViewportWidthCallback <- None
    getViewportHeightCallback <- None

// ============================================================================
// Cookie builtins for document.cookie
// ============================================================================

// ============================================================================
// Canvas 2D API via BridgeClass
// ============================================================================

module R = Renderer.Types

type CanvasSavedState = {
    FillColor: R.Color
    StrokeColor: R.Color
    LineWidth: float
    GlobalAlpha: float
    Transform: System.Numerics.Matrix3x2
    Font: string
    FontSize: float
}

type CanvasState = {
    mutable Framebuffer: R.Framebuffer
    mutable Width: int
    mutable Height: int
    mutable FillColor: R.Color
    mutable StrokeColor: R.Color
    mutable LineWidth: float
    mutable GlobalAlpha: float
    mutable Transform: System.Numerics.Matrix3x2
    mutable CurrentPath: R.PathSeg list
    mutable Font: string
    mutable FontSize: float
    mutable SaveStack: CanvasSavedState list
    mutable PendingArgs: int64[]
    NodeId: int
}

/// Context object bits → CanvasState
let mutable private canvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
/// NodeId → Framebuffer (for paint phase)
let mutable private canvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
/// Get canvas framebuffers for paint phase
let getCanvasFramebuffers () : System.Collections.Generic.Dictionary<int, R.Framebuffer> = canvasFBsByNodeId

let private resetCanvasHandles () =
    canvasByCtxBits.Clear()
    canvasFBsByNodeId.Clear()

// ============================================================================
// Per-tab bridge state save/restore (for tab switching)
// ============================================================================

type FetchResult = { Id: int; Status: int; BodyChainId: int; ContentType: string option; Error: string }
type BrowserTestReport = { Passed: bool; Text: string }
type private PendingUtf8Buffer = {
    Bytes: ResizeArray<byte>
    mutable Overflowed: bool
    mutable PendingHighSurrogate: int
}

// Timer callbacks and arguments live in the JIT heap. Managed only mirrors
// primitive timer deadlines so the host pump can wake/redraw without knowing
// anything about JS values.
let private hostTimerLock = obj()
let mutable private hostTimerDeadlines = System.Collections.Generic.Dictionary<int, int64>()
let mutable private browserTestReports = System.Collections.Generic.Dictionary<int, BrowserTestReport>()
let mutable private pendingBrowserTestReports = System.Collections.Generic.Dictionary<int, System.Text.StringBuilder>()
let mutable private testReportRuntimeBuiltinsRegistered = false
let timerEntryCount () = lock hostTimerLock (fun () -> hostTimerDeadlines.Count)
let timerRootCount () = 0
let mutable private fetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
let mutable private completedFetches = System.Collections.Generic.Queue<FetchResult>()
let mutable private announcedFetchResponses = System.Collections.Generic.HashSet<int>()
let mutable private pendingHostBufferBuilders = System.Collections.Generic.Dictionary<int, PendingUtf8Buffer>()
let mutable private nextHostBufferBuilderId = 0
let mutable private totalFetchesStarted = 0
let mutable private totalFetchesCompleted = 0
let private fetchConcurrency = new System.Threading.SemaphoreSlim(8)
let private maxPendingHostBufferBytes = 64 * 1024 * 1024
let private hostWaitWake = new System.Threading.AutoResetEvent(false)
let mutable private hostTimerBaseTimestamp = System.Diagnostics.Stopwatch.GetTimestamp()

let private hostNowMs () : int64 =
    (System.Diagnostics.Stopwatch.GetTimestamp() - hostTimerBaseTimestamp) * 1000L
    / System.Diagnostics.Stopwatch.Frequency

let private wakeHostWait () : unit =
    try hostWaitWake.Set() |> ignore
    with _ -> ()

let private waitHostOrTimeout (milliseconds: int64) : unit =
    let timeout =
        if milliseconds < 0L then System.Threading.Timeout.Infinite
        elif milliseconds > int64 System.Int32.MaxValue then System.Int32.MaxValue
        else int milliseconds
    try hostWaitWake.WaitOne(timeout) |> ignore
    with _ ->
        if timeout = System.Threading.Timeout.Infinite then ()
        elif timeout > 0 then System.Threading.Thread.Sleep(timeout)

let private managedTimerWake =
    new System.Threading.Timer(
        System.Threading.TimerCallback(fun _ -> wakeHostWait()),
        null,
        System.Threading.Timeout.Infinite,
        System.Threading.Timeout.Infinite)

let private armManagedTimerWake () : unit =
    let due =
        lock hostTimerLock (fun () ->
            if hostTimerDeadlines.Count = 0 then
                System.Threading.Timeout.Infinite
            else
                let now = hostNowMs()
                hostTimerDeadlines.Values
                |> Seq.map (fun deadline -> max 0L (deadline - now))
                |> Seq.fold min System.Int64.MaxValue
                |> fun ms ->
                    if ms = System.Int64.MaxValue then System.Threading.Timeout.Infinite
                    else min System.Int32.MaxValue (int ms))
    try managedTimerWake.Change(due, System.Threading.Timeout.Infinite) |> ignore
    with _ -> ()

let private armHostTimerFromJit (timerId: int64) (deadlineMs: int64) : int64 =
    if timerId > 0L then
        lock hostTimerLock (fun () ->
            hostTimerDeadlines.[int timerId] <- deadlineMs)
        armManagedTimerWake()
        wakeHostWait()
        1L
    else
        0L

let private clearHostTimerFromJit (timerId: int64) : int64 =
    if timerId > 0L then
        lock hostTimerLock (fun () ->
            hostTimerDeadlines.Remove(int timerId) |> ignore)
        armManagedTimerWake()
        wakeHostWait()
        1L
    else
        0L

let private releaseFetchResultBuffer (result: FetchResult) : unit =
    if result.BodyChainId > 0 then
        Browser.SharedMemory.releaseImmutableBufferChain result.BodyChainId |> ignore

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

let private startFetchRequestFromMessage (id: int) (message: string) : unit =
    let fetchWork = System.Func<System.Threading.Tasks.Task<FetchResult>>(fun () ->
        task {
            do! fetchConcurrency.WaitAsync()
            try
                try
                    let (status, segments, contentType) =
                        Browser.NetworkService.fetchByteSegmentsWithAbstractMessage message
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
    task.ContinueWith(System.Action<System.Threading.Tasks.Task<FetchResult>>(fun _ -> wakeHostWait())) |> ignore
    totalFetchesStarted <- totalFetchesStarted + 1

let private fetchMessageChainFromPrimitives (id: int) (chainId: int) : int =
    if id <= 0 || chainId <= 0 then 0
    else
        match Browser.SharedMemory.readImmutableBufferChain chainId with
        | None -> 0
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

let private registerSharedBufferPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_length"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            int64 (Browser.SharedMemory.immutableBufferChainLength (int chainId) |> Option.defaultValue 0)))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_u8"
        (Js.Compile.Compile.DomBinaryDelegate(fun chainId offset ->
            int64 (Browser.SharedMemory.immutableBufferChainByteAt (int chainId) (int offset) |> Option.defaultValue 0)))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_retain"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if Browser.SharedMemory.addImmutableBufferChainRef (int chainId) then 1L else 0L))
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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_commit"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderCommitFromPrimitives (int builderId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_abort"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderAbortFromPrimitives (int builderId))))

let private compileQuoteLangThunk
    (jit: Js.Asm.Jit.JitCompiler)
    (_label: string)
    (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    let hl = Js.QuoteLang.Compile.compileGcQuotation quotation.Raw
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit hl
    let thunk =
        System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
    int64 addr, thunk

let private quoteLangThunkCache =
    System.Collections.Generic.Dictionary<string, Js.Asm.Jit.JitCompiler * int64 * Js.Compile.Compile.CompiledFuncWithHeap>()

let mutable private quoteLangThunkCacheJit: Js.Asm.Jit.JitCompiler option = None
let mutable private quoteLangThunkCacheHydrated = false

let private shouldPersistQuoteLangThunk label =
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

let private getQuoteLangThunk
    (jit: Js.Asm.Jit.JitCompiler)
    (label: string)
    (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    hydrateQuoteLangThunkCacheFromSnapshot jit
    if not (shouldPersistQuoteLangThunk label) then
        let addr, thunk = compileQuoteLangThunk jit label quotation
        thunk, true
    else
        match quoteLangThunkCache.TryGetValue(label) with
        | true, (cachedJit, _addr, thunk) when System.Object.ReferenceEquals(cachedJit, jit) ->
            thunk, false
        | _ ->
            let addr, thunk = compileQuoteLangThunk jit label quotation
            quoteLangThunkCache.[label] <- (jit, addr, thunk)
            thunk, true

let private cachedQuoteLangThunkAddresses (jit: Js.Asm.Jit.JitCompiler) =
    quoteLangThunkCache
    |> Seq.choose (fun kv ->
        let label = kv.Key
        let (cachedJit, addr, _) = kv.Value
        if System.Object.ReferenceEquals(cachedJit, jit) && shouldPersistQuoteLangThunk label then Some (label, addr) else None)
    |> Seq.toArray

let private allBrowserQuoteLangRuntimeThunks =
    [| "quotelang-core-install", Js.QuoteLang.BrowserCoreRuntime.coreGlobalsQuotation
       "quotelang-fetch-xhr-install", Js.QuoteLang.BrowserNetworkRuntime.fetchXhrGlobalsQuotation
       "quotelang-fetch-transport-install", Js.QuoteLang.BrowserNetworkRuntime.fetchTransportGlobalsQuotation
       "quotelang-websocket-install", Js.QuoteLang.BrowserNetworkRuntime.webSocketGlobalsQuotation
       "quotelang-timer-install", Js.QuoteLang.BrowserTimerRuntime.timerGlobalsQuotation
       "quotelang-promise-install", Js.QuoteLang.BrowserPromiseRuntime.promiseGlobalsQuotation
       "quotelang-dom-install", Js.QuoteLang.BrowserDomRuntime.domGlobalsQuotation
       "quotelang-timer-tick", Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation
       "browser-ring-event", Js.QuoteLang.BrowserNetworkRuntime.ringEventDispatchQuotation |]

let private prepareDomQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let _, compiledNow =
        getQuoteLangThunk jit "quotelang-dom-install" Js.QuoteLang.BrowserDomRuntime.domGlobalsQuotation
    if compiledNow then
        Js.Program.recaptureRuntimeImageForCurrentWorld()

let private prepareAllBrowserQuoteLangRuntimeThunks (jit: Js.Asm.Jit.JitCompiler) : unit =
    let mutable compiledAny = false
    for (label, quotation) in allBrowserQuoteLangRuntimeThunks do
        let _, compiledNow = getQuoteLangThunk jit label quotation
        compiledAny <- compiledAny || compiledNow
    if compiledAny then
        Js.Program.recaptureRuntimeImageForCurrentWorld()
        Js.Program.saveRuntimeSnapshotWithQuoteLangExtension jit (cachedQuoteLangThunkAddresses jit)

let private runQuoteLangInstaller
    (jit: Js.Asm.Jit.JitCompiler)
    (label: string)
    (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>)
    =
    let thunk, _ = getQuoteLangThunk jit label quotation
    Js.Compile.Compile.runWithHeapNamed label thunk |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

let private installCoreQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-core-install" Js.QuoteLang.BrowserCoreRuntime.coreGlobalsQuotation

let private installFetchQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let compileAndRun name (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>) =
        runQuoteLangInstaller jit name quotation
    compileAndRun "quotelang-fetch-xhr-install" Js.QuoteLang.BrowserNetworkRuntime.fetchXhrGlobalsQuotation
    compileAndRun "quotelang-fetch-transport-install" Js.QuoteLang.BrowserNetworkRuntime.fetchTransportGlobalsQuotation
    Js.Compile.BridgeClass.syncAllocPtr()

let private installWebSocketQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-websocket-install" Js.QuoteLang.BrowserNetworkRuntime.webSocketGlobalsQuotation

let private installTimerQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-timer-install" Js.QuoteLang.BrowserTimerRuntime.timerGlobalsQuotation

let private installPromiseQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-promise-install" Js.QuoteLang.BrowserPromiseRuntime.promiseGlobalsQuotation

let private installDomQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let thunk, _ = getQuoteLangThunk jit "quotelang-dom-install" Js.QuoteLang.BrowserDomRuntime.domGlobalsQuotation
    Js.Compile.Compile.runWithHeapNamed "quotelang-dom-install" thunk |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

let private installTestReportQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-test-report-install" Js.QuoteLang.BrowserTestRuntime.testReportGlobalsQuotation

let private compileTimerQuoteLangTick (jit: Js.Asm.Jit.JitCompiler) =
    let thunk, _ = getQuoteLangThunk jit "quotelang-timer-tick" Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation
    thunk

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

type WsConnection = {
    Socket: System.Net.WebSockets.ClientWebSocket
    Url: string
    CancelSource: System.Threading.CancellationTokenSource
}

let mutable private wsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
let mutable private wsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
let mutable private nextWsId = 1

let private enqueueWsEvent id kind =
    wsEvents.Enqueue((id, kind))
    wakeHostWait()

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

let private startWebSocketConnectionFromChains (id: int) (urlChainId: int) (protocolsChainId: int) : int =
    match tryReadUtf8Chain urlChainId, tryReadUtf8Chain protocolsChainId with
    | Some url, Some protocols when id > 0 && urlChainId > 0 && not (System.String.IsNullOrWhiteSpace(url)) ->
        releaseChainIfPresent urlChainId
        releaseChainIfPresent protocolsChainId
        if id >= nextWsId then
            nextWsId <- id + 1
        if System.Environment.GetEnvironmentVariable("JS_TRACE_WS_PRIMITIVES") = "1" then
            eprintfn "[ws-primitive] connect id=%d urlLen=%d protocols=%s url=%s" id url.Length protocols url
        let cts = new System.Threading.CancellationTokenSource()
        let ws = new System.Net.WebSockets.ClientWebSocket()
        if protocols <> "" then
            for p in protocols.Split(',') do
                let p = p.Trim()
                if p <> "" then ws.Options.AddSubProtocol(p)
        let conn = { Socket = ws; Url = url; CancelSource = cts }
        wsConnections.[id] <- conn
        let receiveWork =
            System.Func<System.Threading.Tasks.Task<unit>>(fun () ->
                task {
                    let enqueueErrorClose (message: string) =
                        enqueueWsEvent id (WsError(createWsChainFromString message))
                        enqueueWsEvent id (WsClose(1006, createWsChainFromString ""))
                    try
                        let uri = System.Uri(url)
                        do! ws.ConnectAsync(uri, cts.Token)
                        let protocol = if ws.SubProtocol <> null then ws.SubProtocol else ""
                        enqueueWsEvent id (WsOpen(createWsChainFromString protocol))
                        let segments = ResizeArray<int>()
                        let mutable opcode = 1
                        let mutable running = true
                        while running && not cts.Token.IsCancellationRequested do
                            let buffer = Array.zeroCreate<byte> 65536
                            let segment = System.ArraySegment<byte>(buffer)
                            try
                                let! result = ws.ReceiveAsync(segment, cts.Token)
                                if result.MessageType = System.Net.WebSockets.WebSocketMessageType.Close then
                                    for segmentId in segments do Browser.SharedMemory.releaseImmutableBuffer segmentId |> ignore
                                    segments.Clear()
                                    let code = if ws.CloseStatus.HasValue then int ws.CloseStatus.Value else 1000
                                    let reason = if ws.CloseStatusDescription <> null then ws.CloseStatusDescription else ""
                                    enqueueWsEvent id (WsClose(code, createWsChainFromString reason))
                                    running <- false
                                else
                                    opcode <- if result.MessageType = System.Net.WebSockets.WebSocketMessageType.Binary then 2 else 1
                                    if result.Count > 0 then
                                        segments.Add(Browser.SharedMemory.createOwnedImmutableBufferSlice buffer 0 result.Count)
                                    if result.EndOfMessage then
                                        let chainId = Browser.SharedMemory.createImmutableBufferChain segments
                                        segments.Clear()
                                        enqueueWsEvent id (WsMessage(opcode, chainId))
                            with
                            | :? System.Threading.Tasks.TaskCanceledException -> running <- false
                            | :? System.OperationCanceledException -> running <- false
                            | ex ->
                                for segmentId in segments do Browser.SharedMemory.releaseImmutableBuffer segmentId |> ignore
                                segments.Clear()
                                enqueueErrorClose ex.Message
                                running <- false
                    with
                    | :? System.Threading.Tasks.TaskCanceledException ->
                        wsConnections.Remove(id) |> ignore
                        try ws.Dispose() with _ -> ()
                    | :? System.OperationCanceledException ->
                        wsConnections.Remove(id) |> ignore
                        try ws.Dispose() with _ -> ()
                    | ex ->
                        enqueueErrorClose ex.Message
                        wsConnections.Remove(id) |> ignore
                        try ws.Dispose() with _ -> ()
                    wsConnections.Remove(id) |> ignore
                    try ws.Dispose() with _ -> ()
                })
        let _ = System.Threading.Tasks.Task.Run<unit>(receiveWork)
        1
    | _ -> 0

let private sendWsChainFromPrimitives (id: int) (opcode: int) (chainId: int) : int =
    match wsConnections.TryGetValue(id), Browser.SharedMemory.immutableBufferChainSegments chainId with
    | (true, conn), Some segments when chainId > 0 ->
        let messageType =
            if opcode = 2 then System.Net.WebSockets.WebSocketMessageType.Binary
            else System.Net.WebSockets.WebSocketMessageType.Text
        let nonEmpty =
            segments
            |> List.filter (fun segment -> not (isNull segment.Array) && segment.Count > 0)
        System.Threading.Tasks.Task.Run(fun () ->
            task {
                try
                    try
                        match nonEmpty with
                        | [] ->
                            do! conn.Socket.SendAsync(System.ArraySegment<byte>(Array.empty<byte>), messageType, true, conn.CancelSource.Token)
                        | _ ->
                            let last = nonEmpty.Length - 1
                            for i in 0 .. last do
                                let endOfMessage = (i = last)
                                do! conn.Socket.SendAsync(nonEmpty.[i], messageType, endOfMessage, conn.CancelSource.Token)
                    with _ -> ()
                finally
                    Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
            } |> ignore) |> ignore
        1
    | _ -> 0

let private wsCloseFromPrimitives (id: int) (code: int) : int =
    match wsConnections.TryGetValue(id) with
    | true, conn ->
        System.Threading.Tasks.Task.Run(fun () ->
            task {
                try
                    let statusCode = enum<System.Net.WebSockets.WebSocketCloseStatus>(if code > 0 then code else 1000)
                    do! conn.Socket.CloseAsync(statusCode, "", conn.CancelSource.Token)
                with _ -> ()
            } |> ignore) |> ignore
        1
    | false, _ -> 0

// Ring buffer event polling state
let mutable private currentRegion : Browser.SharedMemory.SharedRegion option = None
let mutable private currentPayload : byte[] = [||]
let mutable private currentEventTypeForJs = 0
let mutable private ringBuiltinsRegistered = false
let mutable private drainBrowserEventsImpl : (unit -> unit) = fun () -> ()
let mutable private dispatchPrimitiveRingEventImpl : (unit -> unit) = fun () -> ()
let mutable private runRuntimeEventLoopImpl : (int -> unit) = fun _ -> ()
/// Set to true by JS when an event's default is prevented (reset before each dispatch)
let mutable private lastEventDefaultPrevented = false

/// Per-tab bridge state snapshot
type BridgeTabState = {
    CanvasByCtxBits: System.Collections.Generic.Dictionary<int64, CanvasState>
    CanvasFBsByNodeId: System.Collections.Generic.Dictionary<int, R.Framebuffer>
    HostTimerDeadlines: System.Collections.Generic.Dictionary<int, int64>
    FetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>
    CompletedFetches: System.Collections.Generic.Queue<FetchResult>
    AnnouncedFetchResponses: System.Collections.Generic.HashSet<int>
    TotalFetchesStarted: int
    TotalFetchesCompleted: int
    WsConnections: System.Collections.Generic.Dictionary<int, WsConnection>
    WsEvents: System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>
    NextWsId: int
}

/// Save current module-level bridge state into a snapshot
let saveBridgeState () : BridgeTabState = {
    CanvasByCtxBits = canvasByCtxBits
    CanvasFBsByNodeId = canvasFBsByNodeId
    HostTimerDeadlines = lock hostTimerLock (fun () -> System.Collections.Generic.Dictionary<int, int64>(hostTimerDeadlines))
    FetchTasks = fetchTasks
    CompletedFetches = completedFetches
    AnnouncedFetchResponses = announcedFetchResponses
    TotalFetchesStarted = totalFetchesStarted
    TotalFetchesCompleted = totalFetchesCompleted
    WsConnections = wsConnections
    WsEvents = wsEvents
    NextWsId = nextWsId
}

/// Restore module-level bridge state from a snapshot
let restoreBridgeState (s: BridgeTabState) =
    canvasByCtxBits <- s.CanvasByCtxBits
    canvasFBsByNodeId <- s.CanvasFBsByNodeId
    lock hostTimerLock (fun () -> hostTimerDeadlines <- s.HostTimerDeadlines)
    armManagedTimerWake()
    fetchTasks <- s.FetchTasks
    completedFetches <- s.CompletedFetches
    announcedFetchResponses <- s.AnnouncedFetchResponses
    pendingHostBufferBuilders <- System.Collections.Generic.Dictionary<int, PendingUtf8Buffer>()
    nextHostBufferBuilderId <- 0
    totalFetchesStarted <- s.TotalFetchesStarted
    totalFetchesCompleted <- s.TotalFetchesCompleted
    wsConnections <- s.WsConnections
    wsEvents <- s.WsEvents
    nextWsId <- s.NextWsId

/// Create a fresh (empty) bridge state for a new tab
let freshBridgeState () : BridgeTabState = {
    CanvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
    CanvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
    HostTimerDeadlines = System.Collections.Generic.Dictionary<int, int64>()
    FetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
    CompletedFetches = System.Collections.Generic.Queue<FetchResult>()
    AnnouncedFetchResponses = System.Collections.Generic.HashSet<int>()
    TotalFetchesStarted = 0
    TotalFetchesCompleted = 0
    WsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
    WsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    NextWsId = 1
}

let disposeBridgeState (s: BridgeTabState) : unit =
    for result in s.CompletedFetches do
        releaseFetchResultBuffer result
    s.CompletedFetches.Clear()
    s.AnnouncedFetchResponses.Clear()

let releaseCurrentManagedResponseBuffers () : unit =
    for result in completedFetches do
        releaseFetchResultBuffer result
    completedFetches.Clear()
    announcedFetchResponses.Clear()
    pendingHostBufferBuilders.Clear()
    nextHostBufferBuilderId <- 0

let private parseCanvasColor (s: string) : R.Color =
    match Browser.StyleService.parseColorValue s with
    | Some (r, g, b, a) -> R.Color.rgba r g b a
    | None -> R.Color.black

let private renderCmd (state: CanvasState) (cmd: Renderer.Cmd) =
    let xf = state.Transform
    let alpha = state.GlobalAlpha
    let wrapped =
        if xf = System.Numerics.Matrix3x2.Identity && alpha >= 1.0 then cmd
        else
            let m : R.Matrix3x2 = {
                M11 = float xf.M11
                M12 = float xf.M12
                M21 = float xf.M21
                M22 = float xf.M22
                DX = float xf.M31
                DY = float xf.M32
            }
            Renderer.Cmd.Group(m, alpha, [cmd])
    Renderer.Raster.dispatch state.Framebuffer wrapped

let private arcToPathSegs (cx: float) (cy: float) (r: float) (startAngle: float) (endAngle: float) (anticlockwise: bool) : R.PathSeg list =
    let twoPi = 2.0 * System.Math.PI
    let mutable sweep = endAngle - startAngle
    if anticlockwise then
        while sweep > 0.0 do sweep <- sweep - twoPi
        if sweep = 0.0 && endAngle <> startAngle then sweep <- -twoPi
    else
        while sweep < 0.0 do sweep <- sweep + twoPi
        if sweep = 0.0 && endAngle <> startAngle then sweep <- twoPi
    if abs sweep < 1e-10 then []
    else
        let sx = cx + r * cos startAngle
        let sy = cy + r * sin startAngle
        let ex = cx + r * cos (startAngle + sweep)
        let ey = cy + r * sin (startAngle + sweep)
        let rpx = r * 1.0<R.px>
        if abs sweep >= twoPi - 1e-10 then
            let mx = cx + r * cos (startAngle + sweep / 2.0)
            let my = cy + r * sin (startAngle + sweep / 2.0)
            [ R.MoveTo (R.vec2 sx sy)
              R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 mx my)
              R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 ex ey) ]
        elif abs sweep > System.Math.PI then
            [ R.MoveTo (R.vec2 sx sy)
              R.ArcTo(rpx, rpx, 0.0, true, (sweep > 0.0), R.vec2 ex ey) ]
        else
            [ R.MoveTo (R.vec2 sx sy)
              R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 ex ey) ]

// ============================================================================
// Layout rect lookup (getBoundingClientRect / offset dimensions)
// ============================================================================

let mutable private currentLayoutRoot : Browser.IncrementalLayout.MLayoutBox option = None
let mutable private currentHandleTable : Browser.NativeBridge.HandleTable option = None

let setLayoutContext (lr: Browser.IncrementalLayout.MLayoutBox option) (ht: Browser.NativeBridge.HandleTable option) =
    currentLayoutRoot <- lr
    currentHandleTable <- ht

// Stylesheet context for getComputedStyle
let mutable private currentStylesheet : Browser.CssParser.StyleSheet = []
let mutable private currentDomRoot : Browser.MutableDom.DomNode option = None

let setStyleContext (ss: Browser.CssParser.StyleSheet) (root: Browser.MutableDom.DomNode option) =
    currentStylesheet <- ss
    currentDomRoot <- root

let private evaluateMediaQueryCurrent (query: string) : bool =
    let vw =
        match getViewportWidthCallback with
        | Some cb -> float (cb())
        | None -> 1280.0
    let vh =
        match getViewportHeightCallback with
        | Some cb -> float (cb())
        | None -> 800.0
    Browser.StyleService.evaluateMediaQuery query vw vh

let private parseHtmlToWrappedRoot (html: string) : int64 =
    match currentHandleTable with
    | Some handles ->
        try
            let parsed = Browser.DomService.parseHtml html
            let root = Browser.MutableDomService.fromDomNode handles.Factory parsed
            handles.AllocateTree(root)
            match handles.TryGetHandle(root) with
            | Some handle -> int64 (Js.Value.Tagged.mkSmi handle)
            | None -> int64 Js.Value.Tagged.jsNull
        with _ -> int64 Js.Value.Tagged.jsNull
    | None -> int64 Js.Value.Tagged.jsNull

// Convert MutableDom node to Dom.Node for cascade matching
let private toShallowElement (node: Browser.MutableDom.DomNode) : Browser.Dom.Node =
    match node.kind with
    | Browser.MutableDom.TextNode text -> Browser.Dom.Text text
    | Browser.MutableDom.CommentNode text -> Browser.Dom.Comment text
    | Browser.MutableDom.ElementNode (tag, attrs, _, _) ->
        Browser.Dom.Element (tag, Browser.Dom.HTML, Map.toList attrs, [])

// Compute full cascaded style for a node by walking ancestors
let mutable private lastComputedHandle = -1
let mutable private lastComputedMap : Map<string, Browser.CssParser.Value> = Map.empty

let private computeNodeStyle (node: Browser.MutableDom.DomNode) : Map<string, Browser.CssParser.Value> =
    // Build ancestor chain (root first)
    let rec ancestors acc (n: Browser.MutableDom.DomNode) =
        match n.parent with
        | Some p -> ancestors (n :: acc) p
        | None -> n :: acc
    let chain = ancestors [] node  // [root; ...; parent; node]
    let ctx = Browser.StyleService.defaultsContext
    let mutable parentComputed = Map.empty
    let mutable result = Map.empty
    for n in chain do
        match n.kind with
        | Browser.MutableDom.ElementNode _ ->
            let elem = toShallowElement n
            let computed = Browser.StyleService.computeElementStyle ctx currentStylesheet elem parentComputed (Some n.interactiveState)
            if n.id = node.id then
                result <- computed
            parentComputed <- computed
        | _ ->
            if n.id = node.id then
                result <- parentComputed  // text/comment inherits parent
    result

// ============================================================================
// Browser runtime surfaces
// ============================================================================

let private registerFetchAndXhrPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerSharedBufferPrimitiveBuiltins jit
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_fetch_message_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun fetchId chainId ->
            int64 (fetchMessageChainFromPrimitives (int fetchId) (int chainId))))

let private installFetchAndXhrRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        registerFetchAndXhrPrimitiveBuiltins jit
        installFetchQuoteLangRuntimeGlobals jit
    with ex ->
        if System.Environment.GetEnvironmentVariable("JS_TRACE_BOOTSTRAP_API") = "1" then
            eprintfn "[fetch-xhr-surface] install failed: %s" ex.Message

let private registerEventLoopPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.initEventLoopBoundary jit
    hostTimerBaseTimestamp <- System.Diagnostics.Stopwatch.GetTimestamp()
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_now_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostNowMs()))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgUnitBuiltin1 jit "browser_host_wait_ms"
        (Js.Compile.Compile.DomUnaryDelegate(fun ms ->
            waitHostOrTimeout ms
            0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_host_timer_arm"
        (Js.Compile.Compile.DomBinaryDelegate(fun timerId deadlineMs ->
            armHostTimerFromJit timerId deadlineMs))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_host_timer_clear"
        (Js.Compile.Compile.DomUnaryDelegate(fun timerId ->
            clearHostTimerFromJit timerId))

let private installEventLoopQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    installTimerQuoteLangRuntimeGlobals jit
    installPromiseQuoteLangRuntimeGlobals jit
    Js.Compile.BaselineV4.invalidateAllICSlots()
    let eventLoopDriver = compileTimerQuoteLangTick jit
    runRuntimeEventLoopImpl <-
        fun _maxMs ->
            ignore (Js.Compile.Compile.runWithHeapNamed "browser-event-loop" eventLoopDriver)

let private installEventLoopQuoteLangRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerEventLoopPrimitiveBuiltins jit
    installEventLoopQuoteLangRuntimeGlobals jit

let private registerWebSocketPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerSharedBufferPrimitiveBuiltins jit
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_ws_connect_chains"
        (Js.Compile.Compile.DomTernaryDelegate(fun wsId urlChainId protocolsChainId ->
            int64 (startWebSocketConnectionFromChains (int wsId) (int urlChainId) (int protocolsChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_ws_send_chain"
        (Js.Compile.Compile.DomTernaryDelegate(fun wsId opcode chainId ->
            int64 (sendWsChainFromPrimitives (int wsId) (int opcode) (int chainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_ws_close"
        (Js.Compile.Compile.DomBinaryDelegate(fun wsId code ->
            int64 (wsCloseFromPrimitives (int wsId) (int code))))

let private installWebSocketRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        registerWebSocketPrimitiveBuiltins jit
        installWebSocketQuoteLangRuntimeGlobals jit
    with ex ->
        if System.Environment.GetEnvironmentVariable("JS_TRACE_BOOTSTRAP_API") = "1" then
            eprintfn "[websocket-surface] install failed: %s" ex.Message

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
    try
        registerTestReportPrimitiveBuiltins jit
        installTestReportQuoteLangRuntimeGlobals jit
    with ex ->
        if System.Environment.GetEnvironmentVariable("JS_TRACE_TEST_REPORT_SURFACE") = "1" then
            eprintfn "[test-report-surface] install failed: %s" ex.Message


let resetFetches () =
    for result in completedFetches do
        releaseFetchResultBuffer result
    fetchTasks.Clear()
    completedFetches.Clear()
    announcedFetchResponses.Clear()
    pendingHostBufferBuilders.Clear()
    nextHostBufferBuilderId <- 0
    totalFetchesStarted <- 0
    totalFetchesCompleted <- 0

/// Move completed tasks to the completed queue. Returns true if any completed.
let checkCompletedFetches () : bool =
    if fetchTasks.Count = 0 then false
    else
    let completed = System.Collections.Generic.List<int>()
    for kv in fetchTasks |> Seq.toList do
        if kv.Value.IsCompleted then
            completed.Add(kv.Key)
    for id in completed do
        let task = fetchTasks.[id]
        fetchTasks.Remove(id) |> ignore
        if task.IsFaulted then
            let message = if isNull task.Exception.InnerException then task.Exception.Message else task.Exception.InnerException.Message
            completedFetches.Enqueue({ Id = id; Status = 0; BodyChainId = 0; ContentType = None; Error = message })
        else
            completedFetches.Enqueue(task.Result)
        totalFetchesCompleted <- totalFetchesCompleted + 1
    completed.Count > 0

let hasPendingFetches () = fetchTasks.Count > 0 || completedFetches.Count > 0

let resetTimers () =
    lock hostTimerLock (fun () -> hostTimerDeadlines.Clear())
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
        // Write one FetchResponse ring event per completed fetch. Response body
        // ownership is transferred as an immutable buffer-chain handle when the
        // event is dispatched into the JIT runtime.
        let mutable wrote = false
        for result in completedFetches |> Seq.toList do
            if not (announcedFetchResponses.Contains(result.Id)) then
                let sent =
                    Browser.NativeBridge.sendFetchResponse
                        region
                        result.Id
                        result.Status
                        result.BodyChainId
                        (result.ContentType |> Option.defaultValue "")
                        result.Error
                if sent then
                    announcedFetchResponses.Add(result.Id) |> ignore
                    wrote <- true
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

let resetWebSockets () =
    for kv in wsConnections do
        try kv.Value.CancelSource.Cancel() with _ -> ()
        try kv.Value.Socket.Dispose() with _ -> ()
    for _, kind in wsEvents.ToArray() do
        releaseWsEventBuffers kind
    wsConnections.Clear()
    wsEvents <- System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    nextWsId <- 1

let hasPendingWebSocketEvents () = not wsEvents.IsEmpty

// ============================================================================
// Ring buffer event polling builtins + sweep/tick infrastructure
// ============================================================================

/// Sweep all async completions into the Browser→JS ring buffer.
let sweepAsyncToRing () : bool =
    // Timers are owned by the JS runtime loop. The host only waits; it does not
    // send timer-fired messages or invoke timer callbacks.
    let t = false
    let f = sweepFetchesToRing ()
    let w = sweepWsEventsToRing ()
    t || f || w

/// Check if there is any pending async work that might produce events.
let hasPendingWork () : bool =
    timerEntryCount() > 0
    || fetchTasks.Count > 0
    || completedFetches.Count > 0
    || not wsEvents.IsEmpty

let pendingWorkSummary () : string =
    let timerDetails =
        lock hostTimerLock (fun () ->
            if hostTimerDeadlines.Count = 0 then
                ""
            else
                let now = hostNowMs()
                let pending =
                    hostTimerDeadlines
                    |> Seq.map (fun kv -> kv.Key, kv.Value - now)
                    |> Seq.sortBy snd
                    |> Seq.truncate 5
                    |> Seq.map (fun (id, dueMs) -> sprintf "%d:%+dms" id dueMs)
                    |> String.concat ","
                let overdue =
                    hostTimerDeadlines.Values
                    |> Seq.filter (fun deadline -> deadline <= now)
                    |> Seq.length
                sprintf " overdue=%d next=[%s]" overdue pending)
    sprintf "timers=%d%s fetch=%d/%d/%d/%d wsEvents=%b"
        (timerEntryCount())
        timerDetails
        fetchTasks.Count
        completedFetches.Count
        totalFetchesStarted
        totalFetchesCompleted
        (not wsEvents.IsEmpty)

/// Set the current shared region (called during bridge setup).
let setCurrentRegion (region: Browser.SharedMemory.SharedRegion) =
    currentRegion <- Some region

let mutable private bridgeMicrotaskCheckpointActive = false
let mutable private bridgeMicrotaskCheckpointRequested = false

let private performBridgeMicrotaskCheckpoint maxIterations =
    if bridgeMicrotaskCheckpointActive then
        bridgeMicrotaskCheckpointRequested <- true
    else
        bridgeMicrotaskCheckpointActive <- true
        try
            let mutable total = 0
            let mutable keepGoing = true
            let maxIterations = max 0 maxIterations
            while keepGoing && total < maxIterations do
                bridgeMicrotaskCheckpointRequested <- false
                let drained = Js.Compile.Compile.performMicrotaskCheckpointBounded (maxIterations - total)
                total <- total + drained
                keepGoing <- drained > 0 || bridgeMicrotaskCheckpointRequested
        finally
            bridgeMicrotaskCheckpointActive <- false
            bridgeMicrotaskCheckpointRequested <- false

/// Drain queued async/browser events through the runtime-owned event edge.
let runTick () =
    try
        drainBrowserEventsImpl()
        runRuntimeEventLoopImpl 5
        performBridgeMicrotaskCheckpoint 1000
    with ex ->
        if System.Environment.GetEnvironmentVariable("JS_BRIDGE_TRACE_TICK_ERRORS") = "1" then
            eprintfn "[js-bridge] runTick error: %s" ex.Message

let private readCurrentPayloadI32 (offset: int) =
    if offset >= 0 && offset + 4 <= currentPayload.Length then
        System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(currentPayload, offset, 4))
    else 0

let private readCurrentPayloadU16 (offset: int) =
    if offset >= 0 && offset + 2 <= currentPayload.Length then
        int (System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2)))
    else 0

let private readCurrentPayloadF32 (offset: int) =
    if offset >= 0 && offset + 4 <= currentPayload.Length then
        float (System.Runtime.InteropServices.MemoryMarshal.Read<float32>(System.ReadOnlySpan(currentPayload, offset, 4)))
    else 0.0

let private readCurrentPayloadU8 (offset: int) =
    if offset >= 0 && offset < currentPayload.Length then int currentPayload.[offset] else 0

let private registerRingEventPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    if not ringBuiltinsRegistered then
        ringBuiltinsRegistered <- true
        registerSharedBufferPrimitiveBuiltins jit
        Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_event_current_type"
            (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 currentEventTypeForJs))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_i32"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset ->
                int64 (readCurrentPayloadI32 (int offset))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_u16"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset -> int64 (readCurrentPayloadU16 (int offset))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_u8"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset -> int64 (readCurrentPayloadU8 (int offset))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_event_f32_i32"
            (Js.Compile.Compile.DomUnaryDelegate(fun offset -> int64 (int (System.Math.Round(readCurrentPayloadF32 (int offset))))))
        Js.Compile.Compile.registerManagedPrimitiveI32ArgUnitBuiltin1 jit "browser_event_default_prevented"
            (Js.Compile.Compile.DomUnaryDelegate(fun value ->
                lastEventDefaultPrevented <- value <> 0L
                0L))

let private registerRingEventBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerRingEventPrimitiveBuiltins jit
    let browserNetworkEventDriver, _ =
        getQuoteLangThunk jit "browser-ring-event" Js.QuoteLang.BrowserNetworkRuntime.ringEventDispatchQuotation
    let dispatchCurrentEventWithPrimitiveDriver () =
        ignore (Js.Compile.Compile.runWithHeapNamed "browser-ring-event" browserNetworkEventDriver)
    dispatchPrimitiveRingEventImpl <- dispatchCurrentEventWithPrimitiveDriver
    let discardCompletedFetchForEvent fetchId =
        let remaining = System.Collections.Generic.Queue<FetchResult>()
        let mutable released = false
        while completedFetches.Count > 0 do
            let result = completedFetches.Dequeue()
            if result.Id = fetchId && not released then
                announcedFetchResponses.Remove(fetchId) |> ignore
                released <- true
            else
                remaining.Enqueue(result)
        completedFetches <- remaining
        if not released then
            announcedFetchResponses.Remove(fetchId) |> ignore
    let dispatchCurrentEventType (eventType: int) =
        lastEventDefaultPrevented <- false
        match eventType with
        | 16 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 17 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 18 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 19 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 20 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 21 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 22 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 23 ->
            ()
        | 24 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 25 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
        | 96 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
            discardCompletedFetchForEvent (readCurrentPayloadI32 0)
        | 98 ->
            currentEventTypeForJs <- eventType
            try
                dispatchCurrentEventWithPrimitiveDriver ()
            finally
                releaseWsEventBufferFromPayload currentPayload
        | _ -> ()
    drainBrowserEventsImpl <-
        (fun () ->
            let nextEventType () =
                match currentRegion with
                | None ->
                    currentPayload <- [||]
                    0
                | Some region ->
                    match Browser.NativeBridge.readNextBrowserToJsEvent region with
                    | Some (eventType, payload) ->
                        currentPayload <- payload
                        int eventType
                    | None ->
                        currentPayload <- [||]
                        0
            let mutable evType = nextEventType ()
            let mutable rounds = 0
            while evType > 0 && rounds < 500 do
                rounds <- rounds + 1
                match evType with
                | 16 | 17 | 18 | 19 | 20 | 21 | 22 | 23 | 24 | 25 | 96 | 98 -> dispatchCurrentEventType evType
                | _ -> ()
                evType <- nextEventType ()
        )

let private dispatchLifecycleEventPrimitive (targetKind: int) (eventCode: int) (bubbles: bool) (cancelable: bool) : unit =
    lastEventDefaultPrevented <- false
    currentEventTypeForJs <- 25
    let previousPayload = currentPayload
    try
        let payload = Array.zeroCreate<byte> 6
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(System.Span<byte>(payload, 0, 2), uint16 targetKind)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(System.Span<byte>(payload, 2, 2), uint16 eventCode)
        let flags = (if bubbles then 1us else 0us) ||| (if cancelable then 2us else 0us)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(System.Span<byte>(payload, 4, 2), flags)
        currentPayload <- payload
        dispatchPrimitiveRingEventImpl()
    finally
        currentPayload <- previousPayload

// ============================================================================
// performance/crypto runtime state
// ============================================================================

let private perfStopwatch = System.Diagnostics.Stopwatch()

type private ModernDomContext = {
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
    Root: Browser.MutableDom.DomNode
    Location: ModernDomLocation
}

and ModernDomLocation = {
    Href: string
    Protocol: string
    Host: string
    Hostname: string
    Port: string
    Pathname: string
    Search: string
    Hash: string
    Origin: string
}

let mutable private modernDomContext : ModernDomContext option = None
let mutable private modernDomCurrentScriptHandle = 0
let mutable private modernDomReadyState = 0
let mutable private modernDomMutatedSinceLastPump = false
let private modernDomPendingDynamicScripts = ResizeArray<int>()

let private defaultModernDomLocation = {
    Href = ""
    Protocol = ""
    Host = ""
    Hostname = ""
    Port = ""
    Pathname = "/"
    Search = ""
    Hash = ""
    Origin = ""
}

let private traceModernDom (message: string) =
    if System.Environment.GetEnvironmentVariable("JS_TRACE_MODERN_DOM") = "1" then
        eprintfn "[modern-dom] %s" message

let private traceScriptDomEnabled () =
    match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_SCRIPT_DOM") with
    | null | "" | "0" | "false" | "False" | "FALSE" -> false
    | _ -> true

let private setModernDomContext (region: Browser.SharedMemory.SharedRegion) (handles: Browser.NativeBridge.HandleTable) (root: Browser.MutableDom.DomNode) (location: ModernDomLocation) =
    modernDomContext <- Some { Region = region; Handles = handles; Root = root; Location = location }
    modernDomCurrentScriptHandle <- 0
    modernDomReadyState <- 0
    modernDomMutatedSinceLastPump <- false
    modernDomPendingDynamicScripts.Clear()
    setCurrentRegion region

let consumeDomMutationDirty () =
    let dirty = modernDomMutatedSinceLastPump
    modernDomMutatedSinceLastPump <- false
    dirty

let private findFirstElementByTag (tagName: string) (root: Browser.MutableDom.DomNode) =
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals(tagName, StringComparison.OrdinalIgnoreCase) ->
            Some node
        | _ ->
            node.children |> List.tryPick walk
    walk root

let private isDomElementTag (tagName: string) (node: Browser.MutableDom.DomNode) =
    match node.kind with
    | Browser.MutableDom.ElementNode (tag, _, _, _) -> tag.Equals(tagName, StringComparison.OrdinalIgnoreCase)
    | _ -> false

let private ensureDomHead (ctx: ModernDomContext) =
    match findFirstElementByTag "head" ctx.Root with
    | Some node -> node
    | None ->
        let head = Browser.MutableDomService.createElement ctx.Handles.Factory "head" []
        let parent =
            match findFirstElementByTag "html" ctx.Root with
            | Some html -> html
            | None -> ctx.Root
        match findFirstElementByTag "body" parent with
        | Some body when body.parent |> Option.exists (fun p -> p.id = parent.id) ->
            Browser.MutableDomService.insertBefore parent head body
        | _ ->
            Browser.MutableDomService.appendChild parent head
        ctx.Handles.AllocateTree head
        head

let private modernDomStringChain (value: string) =
    let bytes = System.Text.Encoding.UTF8.GetBytes(value)
    let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer bytes
    Browser.SharedMemory.createImmutableBufferChain [ segmentId ]

let private emitModernDomMutation (ctx: ModernDomContext) (msgType: uint16) (payload: byte[]) =
    let msg = Array.zeroCreate<byte> (Browser.SharedMemory.MSG_HEADER_SIZE + payload.Length)
    let mutable mutableMsgType = msgType
    let mutable zero = 0us
    let mutable plen = uint32 payload.Length
    System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 0, 2), &mutableMsgType)
    System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 2, 2), &zero)
    System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 4, 4), &plen)
    Array.Copy(payload, 0, msg, Browser.SharedMemory.MSG_HEADER_SIZE, payload.Length)
    let wrote =
        Browser.SharedMemory.ringWrite
            ctx.Region ctx.Region.JsToBrowserHeaderOffset ctx.Region.JsToBrowserDataOffset msg
    traceModernDom (sprintf "emit type=0x%X payload=%d wrote=%b" msgType payload.Length wrote)
    if wrote then
        let processed = Browser.NativeBridge.processMessages ctx.Region ctx.Handles
        if processed > 0 then
            modernDomMutatedSinceLastPump <- true
            lastComputedHandle <- -1
        traceModernDom (sprintf "processed=%d" processed)
        1
    else
        0

let private releaseModernDomMutationChains (chainIds: int list) =
    chainIds
    |> Seq.filter (fun id -> id > 0)
    |> Seq.distinct
    |> Seq.iter releaseChainIfPresent

let private emitModernDomMutationWithOwnedChains (ctx: ModernDomContext) (msgType: uint16) (payload: byte[]) (chainIds: int list) =
    let result = emitModernDomMutation ctx msgType payload
    if result = 0 then
        releaseModernDomMutationChains chainIds
    result

let private withModernDomContext fallback f =
    match modernDomContext with
    | Some ctx -> f ctx
    | None -> fallback

let private withModernDomContextAndOwnedChains fallback chainIds f =
    match modernDomContext with
    | Some ctx -> f ctx
    | None ->
        releaseModernDomMutationChains chainIds
        fallback

let private modernDomBodyHandle () =
    withModernDomContext 0 (fun ctx ->
        match findFirstElementByTag "body" ctx.Root with
        | Some node ->
            let handle = ctx.Handles.GetOrAllocate node
            traceModernDom (sprintf "body handle=%d" handle)
            handle
        | None ->
            let handle = ctx.Handles.GetOrAllocate ctx.Root
            traceModernDom (sprintf "body fallback handle=%d" handle)
            handle)

let private modernDomHeadHandle () =
    withModernDomContext 0 (fun ctx ->
        let node = ensureDomHead ctx
        let handle = ctx.Handles.GetOrAllocate node
        traceModernDom (sprintf "head handle=%d" handle)
        handle)

let private modernDomDocumentElementHandle () =
    withModernDomContext 0 (fun ctx ->
        match findFirstElementByTag "html" ctx.Root with
        | Some node ->
            let handle = ctx.Handles.GetOrAllocate node
            traceModernDom (sprintf "documentElement handle=%d" handle)
            handle
        | None ->
            let handle = ctx.Handles.GetOrAllocate ctx.Root
            traceModernDom (sprintf "documentElement fallback handle=%d" handle)
            handle)

let private modernDomLocationComponentChain (part: int) =
    withModernDomContext 0 (fun ctx ->
        let value =
            match part with
            | 1 -> ctx.Location.Href
            | 2 -> ctx.Location.Protocol
            | 3 -> ctx.Location.Host
            | 4 -> ctx.Location.Hostname
            | 5 -> ctx.Location.Port
            | 6 -> ctx.Location.Pathname
            | 7 -> ctx.Location.Search
            | 8 -> ctx.Location.Hash
            | 9 -> ctx.Location.Origin
            | _ -> ""
        traceModernDom (sprintf "location part=%d value=%s" part value)
        modernDomStringChain value)

let private finiteOrZero value =
    if Double.IsFinite value then value else 0.0

let private modernDomViewportWidth () =
    match getViewportWidthCallback with
    | Some cb -> cb()
    | None -> 1280

let private modernDomViewportHeight () =
    match getViewportHeightCallback with
    | Some cb -> cb()
    | None -> 800

let private modernDomScrollTo (xBits: int64) (yBits: int64) =
    let x = System.BitConverter.Int64BitsToDouble xBits |> finiteOrZero
    let y = System.BitConverter.Int64BitsToDouble yBits |> finiteOrZero
    match scrollToCallback with
    | Some cb -> cb x y
    | None -> ()
    1

let private modernDomScrollBy (xBits: int64) (yBits: int64) =
    let x = System.BitConverter.Int64BitsToDouble xBits |> finiteOrZero
    let y = System.BitConverter.Int64BitsToDouble yBits |> finiteOrZero
    match scrollByCallback with
    | Some cb -> cb x y
    | None -> ()
    1

let private modernDomMatchMedia (queryChainId: int) =
    let query = takeUtf8ChainString queryChainId
    let vw = float (modernDomViewportWidth())
    let vh = float (modernDomViewportHeight())
    if Browser.StyleService.evaluateMediaQuery query vw vh then 1 else 0

let private modernDomNavigate (mode: int) (urlChainId: int) =
    let url = takeUtf8ChainString urlChainId
    match mode with
    | 1 ->
        match navigateCallback with
        | Some cb -> cb url
        | None -> ()
    | 2 ->
        match navigateCallback with
        | Some cb -> cb url
        | None -> ()
    | 3 ->
        match reloadCallback with
        | Some cb -> cb()
        | None -> ()
    | _ -> ()
    1

let private modernDomHistory (mode: int) (delta: int) (urlChainId: int) =
    let url = takeUtf8ChainString urlChainId
    match mode with
    | 1 ->
        match pushStateCallback with
        | Some cb when not (String.IsNullOrEmpty url) -> cb url
        | _ -> ()
    | 2 ->
        match replaceStateCallback with
        | Some cb when not (String.IsNullOrEmpty url) -> cb url
        | _ -> ()
    | 3 ->
        match delta with
        | -1 ->
            match goBackCallback with
            | Some cb -> cb()
            | None -> ()
        | 1 ->
            match goForwardCallback with
            | Some cb -> cb()
            | None -> ()
        | 0 ->
            match reloadCallback with
            | Some cb -> cb()
            | None -> ()
        | _ -> ()
    | _ -> ()
    1

let private modernDomCreateElement (tagChainId: int) =
    let tag = takeUtf8ChainString tagChainId
    withModernDomContext 0 (fun ctx ->
        if String.IsNullOrWhiteSpace tag then 0
        else
            let node = Browser.MutableDomService.createElement ctx.Handles.Factory tag []
            let handle = ctx.Handles.Allocate node
            traceModernDom (sprintf "createElement tag=%s handle=%d" tag handle)
            handle)

let private modernDomCreateTextNode (textChainId: int) =
    let text = takeUtf8ChainString textChainId
    withModernDomContext 0 (fun ctx ->
        let node = Browser.MutableDomService.createText ctx.Handles.Factory text
        let handle = ctx.Handles.Allocate node
        traceModernDom (sprintf "createText handle=%d text=%s" handle text)
        handle)

let private modernDomCreateComment (textChainId: int) =
    let text = takeUtf8ChainString textChainId
    withModernDomContext 0 (fun ctx ->
        let node = Browser.MutableDomService.createComment ctx.Handles.Factory text
        let handle = ctx.Handles.Allocate node
        traceModernDom (sprintf "createComment handle=%d text=%s" handle text)
        handle)

let private modernDomCreateDocumentFragment () =
    withModernDomContext 0 (fun ctx ->
        let node = Browser.MutableDomService.createElement ctx.Handles.Factory "#fragment" []
        let handle = ctx.Handles.Allocate node
        traceModernDom (sprintf "createDocumentFragment handle=%d" handle)
        handle)

let private modernDomGetElementById (idChainId: int) =
    let id = takeUtf8ChainString idChainId
    withModernDomContext 0 (fun ctx ->
        match Browser.MutableDomService.getElementById ctx.Root id with
        | Some node ->
            let handle = ctx.Handles.GetOrAllocate node
            traceModernDom (sprintf "getElementById id=%s handle=%d" id handle)
            handle
        | None ->
            traceModernDom (sprintf "getElementById id=%s miss" id)
            0)

let private modernDomQuerySelector (rootHandle: int) (selectorChainId: int) =
    let selector = takeUtf8ChainString selectorChainId
    withModernDomContext 0 (fun ctx ->
        let rootNode =
            if rootHandle > 0 then ctx.Handles.TryGetNode rootHandle
            else Some ctx.Root
        match rootNode |> Option.bind (fun root -> Browser.QueryService.querySelector root selector) with
        | Some node ->
            let handle = ctx.Handles.GetOrAllocate node
            traceModernDom (sprintf "querySelector root=%d selector=%s handle=%d" rootHandle selector handle)
            handle
        | None ->
            traceModernDom (sprintf "querySelector root=%d selector=%s miss" rootHandle selector)
            0)

let private modernDomRootNode (ctx: ModernDomContext) (rootHandle: int) =
    if rootHandle > 0 then ctx.Handles.TryGetNode rootHandle
    else Some ctx.Root

let private modernDomQueryNodes (rootHandle: int) (selector: string) =
    withModernDomContext [] (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.querySelectorAll root selector
        | None -> [])

let private modernDomClassNodes (rootHandle: int) (className: string) =
    withModernDomContext [] (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.getElementsByClassName root className
        | None -> [])

let private modernDomTagNodes (rootHandle: int) (tagName: string) =
    withModernDomContext [] (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.getElementsByTagName root tagName
        | None -> [])

let private modernDomNodeListCount (nodes: Browser.MutableDom.DomNode list) = nodes.Length

let private modernDomNodeListNth (nodes: Browser.MutableDom.DomNode list) (index: int) =
    withModernDomContext 0 (fun ctx ->
        if index < 0 || index >= nodes.Length then 0
        else ctx.Handles.GetOrAllocate nodes.[index])

let private modernDomQuerySelectorAllCount (rootHandle: int) (selectorChainId: int) =
    let selector = takeUtf8ChainString selectorChainId
    modernDomQueryNodes rootHandle selector |> modernDomNodeListCount

let private modernDomQuerySelectorAllNth (rootHandle: int) (selectorChainId: int) (index: int) =
    let selector = takeUtf8ChainString selectorChainId
    modernDomNodeListNth (modernDomQueryNodes rootHandle selector) index

let private modernDomGetElementsByClassNameCount (rootHandle: int) (classChainId: int) =
    let className = takeUtf8ChainString classChainId
    modernDomClassNodes rootHandle className |> modernDomNodeListCount

let private modernDomGetElementsByClassNameNth (rootHandle: int) (classChainId: int) (index: int) =
    let className = takeUtf8ChainString classChainId
    modernDomNodeListNth (modernDomClassNodes rootHandle className) index

let private modernDomGetElementsByTagNameCount (rootHandle: int) (tagChainId: int) =
    let tagName = takeUtf8ChainString tagChainId
    modernDomTagNodes rootHandle tagName |> modernDomNodeListCount

let private modernDomGetElementsByTagNameNth (rootHandle: int) (tagChainId: int) (index: int) =
    let tagName = takeUtf8ChainString tagChainId
    modernDomNodeListNth (modernDomTagNodes rootHandle tagName) index

let private modernDomChildNodes (nodeHandle: int) =
    withModernDomContext [] (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node -> node.children
        | None -> [])

let private modernDomElementChildren (nodeHandle: int) =
    modernDomChildNodes nodeHandle
    |> List.filter (fun node ->
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, _, _, _) -> tag <> "#fragment"
        | _ -> false)

let private modernDomChildNodesCount (nodeHandle: int) =
    modernDomChildNodes nodeHandle |> List.length

let private modernDomChildNodesNth (nodeHandle: int) (index: int) =
    modernDomNodeListNth (modernDomChildNodes nodeHandle) index

let private modernDomChildrenCount (nodeHandle: int) =
    modernDomElementChildren nodeHandle |> List.length

let private modernDomChildrenNth (nodeHandle: int) (index: int) =
    modernDomNodeListNth (modernDomElementChildren nodeHandle) index

let private modernDomTagNameChain (nodeHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } when tag <> "#fragment" ->
            modernDomStringChain (tag.ToUpperInvariant())
        | _ -> 0)

let private modernDomNodeNameChain (nodeHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } when tag = "#fragment" ->
            modernDomStringChain "#document-fragment"
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } ->
            modernDomStringChain (tag.ToUpperInvariant())
        | Some { kind = Browser.MutableDom.TextNode _ } ->
            modernDomStringChain "#text"
        | Some { kind = Browser.MutableDom.CommentNode _ } ->
            modernDomStringChain "#comment"
        | None -> 0)

let private modernDomTextContentChain (nodeHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node -> modernDomStringChain (Browser.MutableDomService.getTextContent node)
        | None -> 0)

let private modernDomGetAttributeChain (nodeHandle: int) (nameChainId: int) =
    let name = takeUtf8ChainString nameChainId
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node ->
            match Browser.MutableDomService.getAttribute node name with
            | Some value -> modernDomStringChain value
            | None -> 0
        | None -> 0)

let private modernDomHasAttribute (nodeHandle: int) (nameChainId: int) =
    let name = takeUtf8ChainString nameChainId
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node ->
            if Browser.MutableDomService.getAttribute node name |> Option.isSome then 1 else 0
        | None -> 0)

let private modernDomAttributeNames (nodeHandle: int) =
    withModernDomContext [] (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some { kind = Browser.MutableDom.ElementNode (_, attrs, _, _) } ->
            attrs |> Map.toList |> List.map fst
        | _ -> [])

let private modernDomAttributeCount (nodeHandle: int) =
    modernDomAttributeNames nodeHandle |> List.length

let private modernDomAttributeNameChain (nodeHandle: int) (index: int) =
    let names = modernDomAttributeNames nodeHandle
    if index < 0 || index >= names.Length then 0
    else modernDomStringChain names.[index]

let private modernDomInnerHtmlChain (nodeHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node -> modernDomStringChain (Browser.MutableDom.serializeInnerHTML node)
        | None -> 0)

let private modernDomOuterHtmlChain (nodeHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node -> modernDomStringChain (Browser.MutableDom.serializeOuterHTML node)
        | None -> 0)

let private normalizeCssPropertyName (name: string) =
    let text = name.Trim()
    let sb = System.Text.StringBuilder(text.Length + 4)
    for c in text do
        if System.Char.IsUpper c then
            if sb.Length > 0 && sb.[sb.Length - 1] <> '-' then
                sb.Append('-') |> ignore
            sb.Append(System.Char.ToLowerInvariant c) |> ignore
        else
            sb.Append(System.Char.ToLowerInvariant c) |> ignore
    sb.ToString()

let private modernDomInlineStyle (node: Browser.MutableDom.DomNode) =
    Browser.MutableDomService.getAttribute node "style"
    |> Option.defaultValue ""
    |> fun text -> text.Split([| ';' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun decl ->
        let idx = decl.IndexOf(':')
        if idx <= 0 then None
        else
            let name = decl.Substring(0, idx).Trim() |> normalizeCssPropertyName
            let value = decl.Substring(idx + 1).Trim()
            if name = "" then None else Some(name, value))
    |> Map.ofArray

let private modernDomGetStylePropertyChain (nodeHandle: int) (nameChainId: int) =
    let name = takeUtf8ChainString nameChainId |> normalizeCssPropertyName
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node ->
            match Browser.MutableDom.getStyle node name with
            | Some value -> modernDomStringChain value
            | None ->
                modernDomInlineStyle node
                |> Map.tryFind name
                |> Option.map modernDomStringChain
                |> Option.defaultValue 0
        | None -> 0)

let private modernDomGetComputedStylePropertyChain (nodeHandle: int) (nameChainId: int) =
    let name = takeUtf8ChainString nameChainId |> normalizeCssPropertyName
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node ->
            let computed =
                if nodeHandle = lastComputedHandle then
                    lastComputedMap
                else
                    let style = computeNodeStyle node
                    lastComputedHandle <- nodeHandle
                    lastComputedMap <- style
                    style
            computed
            |> Map.tryFind name
            |> Option.map (Browser.StyleService.valueToString >> modernDomStringChain)
            |> Option.defaultValue 0
        | None -> 0)

let private modernDomHasClass (nodeHandle: int) (classChainId: int) =
    let className = takeUtf8ChainString classChainId
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node when Browser.MutableDomService.hasClass node className -> 1
        | _ -> 0)

let private modernDomHasClassName (nodeHandle: int) (className: string) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node when Browser.MutableDomService.hasClass node className -> 1
        | _ -> 0)

let private modernDomClassMutation (nodeHandle: int) (classChainId: int) (msgType: uint16) =
    withModernDomContextAndOwnedChains 0 [ classChainId ] (fun ctx ->
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(classChainId).CopyTo(payload, 4)
        emitModernDomMutationWithOwnedChains ctx msgType payload [ classChainId ])

let private modernDomAddClass (nodeHandle: int) (classChainId: int) =
    modernDomClassMutation nodeHandle classChainId Browser.NativeBridge.MsgType.AddClass

let private modernDomRemoveClass (nodeHandle: int) (classChainId: int) =
    modernDomClassMutation nodeHandle classChainId Browser.NativeBridge.MsgType.RemoveClass

let private modernDomToggleClass (nodeHandle: int) (classChainId: int) =
    let className = tryReadUtf8Chain classChainId |> Option.defaultValue ""
    let willHaveClass = if modernDomHasClassName nodeHandle className = 0 then 1 else 0
    modernDomClassMutation nodeHandle classChainId Browser.NativeBridge.MsgType.ToggleClass |> ignore
    willHaveClass

let private queueDynamicScript (ctx: ModernDomContext) (scriptHandle: int) =
    match ctx.Handles.TryGetNode scriptHandle with
    | Some node when isDomElementTag "script" node ->
        let alreadyLoaded =
            Browser.MutableDomService.getAttribute node "data-loaded"
            |> Option.exists (fun value -> value.Equals("true", StringComparison.OrdinalIgnoreCase))
        if not alreadyLoaded && not (modernDomPendingDynamicScripts.Contains scriptHandle) then
            if traceScriptDomEnabled() then
                let src = Browser.MutableDomService.getAttribute node "src" |> Option.defaultValue ""
                let nonce = Browser.MutableDomService.getAttribute node "nonce" |> Option.defaultValue ""
                let id = Browser.MutableDomService.getAttribute node "id" |> Option.defaultValue ""
                eprintfn
                    "[modern-dom-script] queue handle=%d src=%s nonce=%s id=%s currentScript=%d"
                    scriptHandle
                    src
                    nonce
                    id
                    modernDomCurrentScriptHandle
            modernDomPendingDynamicScripts.Add scriptHandle
    | _ -> ()

let private resolveDynamicScriptSrc (pageUrl: string option) (src: string) =
    if String.IsNullOrWhiteSpace src then
        src
    elif Browser.UrlService.isAbsoluteUrl src then
        src
    else
        match pageUrl with
        | Some baseUrl when not (String.IsNullOrWhiteSpace baseUrl) -> Browser.UrlService.resolve baseUrl src
        | _ -> src

let private runQueuedDynamicScript (region: Browser.SharedMemory.SharedRegion) (handles: Browser.NativeBridge.HandleTable) (pageUrl: string option) (scriptHandle: int) =
    match handles.TryGetNode scriptHandle with
    | Some node when isDomElementTag "script" node ->
        let alreadyLoaded =
            Browser.MutableDomService.getAttribute node "data-loaded"
            |> Option.exists (fun value -> value.Equals("true", StringComparison.OrdinalIgnoreCase))
        if not alreadyLoaded then
            let src = Browser.MutableDomService.getAttribute node "src" |> Option.defaultValue ""
            let fetchSrc = resolveDynamicScriptSrc pageUrl src
            let scriptText =
                if String.IsNullOrWhiteSpace src then
                    Browser.MutableDomService.getTextContent node
                else
                    Browser.NetworkService.fetchString fetchSrc
            let previousCurrentScript = modernDomCurrentScriptHandle
            modernDomCurrentScriptHandle <- scriptHandle
            try
                try
                    if not (String.IsNullOrWhiteSpace scriptText) then
                        traceModernDom (sprintf "dynamic script run handle=%d src=%s fetch=%s len=%d" scriptHandle (if src = "" then "<inline>" else src) (if fetchSrc = "" then "<inline>" else fetchSrc) scriptText.Length)
                        Js.Program.runPageScriptForEffectsNoManagedRepair scriptText
                        Browser.NativeBridge.processMessages region handles |> ignore
                    Js.Program.runPageScriptForEffectsNoManagedRepair (sprintf "__qlDomScriptDidLoad(%d);" scriptHandle)
                    Browser.NativeBridge.processMessages region handles |> ignore
                with ex ->
                    eprintfn "[js-bridge] dynamic script error (url=%s fetch=%s): %s" (if src = "" then "<inline>" else src) (if fetchSrc = "" then "<inline>" else fetchSrc) ex.Message
                    let attrs =
                        match node.kind with
                        | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
                            attrs
                            |> Map.toList
                            |> List.map (fun (name, value) -> sprintf "%s=%s" name value)
                            |> String.concat ";"
                        | _ -> ""
                    let preview =
                        scriptText
                        |> Seq.truncate 240
                        |> Seq.map (fun ch ->
                            let code = int ch
                            match ch with
                            | '\r' -> "\\r"
                            | '\n' -> "\\n"
                            | '\t' -> "\\t"
                            | _ when code >= 0x20 && code < 0x7F -> string ch
                            | _ when code <= 0xFF -> sprintf "\\x%02X" code
                            | _ -> sprintf "\\u%04X" code)
                        |> String.concat ""
                    let codes =
                        scriptText
                        |> Seq.truncate 16
                        |> Seq.map (fun ch -> sprintf "%02X" (int ch))
                        |> String.concat " "
                    eprintfn "[js-bridge] dynamic script detail handle=%d attrs=%s fetch=%s textLen=%d textCodes=%s textPreview=%s" scriptHandle attrs fetchSrc scriptText.Length codes preview
                    emitJsWindowProbe
                        "dynamic-script-error"
                        [ "__ytatt"; "__ytatt_b0p"; "__ytatt_i3l"; "__ytatt_base"; "__ytatt_byx"
                          "__ytsrc"; "__ytsetattr"; "__ytsrcprop"; "__ytdgh"; "__ytx9"; "__yts6"
                          "__ytvl"; "__ytwl"; "__ytbz" ]
            finally
                modernDomCurrentScriptHandle <- previousCurrentScript
    | _ -> ()

let private drainQueuedDynamicScripts (region: Browser.SharedMemory.SharedRegion) (handles: Browser.NativeBridge.HandleTable) (pageUrl: string option) =
    let mutable ran = 0
    let mutable rounds = 0
    while modernDomPendingDynamicScripts.Count > 0 && rounds < 100 do
        rounds <- rounds + 1
        let queued = modernDomPendingDynamicScripts.ToArray()
        modernDomPendingDynamicScripts.Clear()
        for scriptHandle in queued do
            runQueuedDynamicScript region handles pageUrl scriptHandle
            ran <- ran + 1
    ran

let private modernDomAppendChild (parentHandle: int) (childHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "append parent=%d child=%d" parentHandle childHandle)
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.AppendChild payload
        if result <> 0 then
            queueDynamicScript ctx childHandle
        result)

let private modernDomRemoveChild (parentHandle: int) (childHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "remove parent=%d child=%d" parentHandle childHandle)
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
        emitModernDomMutation ctx Browser.NativeBridge.MsgType.RemoveChild payload)

let private modernDomInsertBefore (parentHandle: int) (newChildHandle: int) (refChildHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "insertBefore parent=%d new=%d ref=%d" parentHandle newChildHandle refChildHandle)
        let payload = Array.zeroCreate<byte> 12
        System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
        System.BitConverter.GetBytes(refChildHandle).CopyTo(payload, 8)
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.InsertBefore payload
        if result <> 0 then
            queueDynamicScript ctx newChildHandle
        result)

let private modernDomReplaceChild (parentHandle: int) (newChildHandle: int) (oldChildHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "replaceChild parent=%d new=%d old=%d" parentHandle newChildHandle oldChildHandle)
        let payload = Array.zeroCreate<byte> 12
        System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
        System.BitConverter.GetBytes(oldChildHandle).CopyTo(payload, 8)
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.ReplaceChild payload
        if result <> 0 then
            queueDynamicScript ctx newChildHandle
        result)

let private modernDomCloneNode (nodeHandle: int) (deep: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode nodeHandle with
        | Some node ->
            let clone = Browser.MutableDomService.cloneNode ctx.Handles.Factory node (deep <> 0)
            ctx.Handles.AllocateTree clone
            ctx.Handles.TryGetHandle clone |> Option.defaultValue 0
        | None -> 0)

let private modernDomContains (parentHandle: int) (childHandle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode(parentHandle), ctx.Handles.TryGetNode(childHandle) with
        | Some parent, Some child ->
            if parent.id = child.id || Browser.MutableDomService.contains parent child then 1 else 0
        | _ -> 0)

let private modernDomRelatedHandle (handle: int) (related: Browser.MutableDom.DomNode -> Browser.MutableDom.DomNode option) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode handle |> Option.bind related with
        | Some node -> ctx.Handles.GetOrAllocate node
        | None -> 0)

let private modernDomParentNode (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.parent)

let private modernDomFirstChild (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.children |> List.tryHead)

let private modernDomLastChild (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.children |> List.tryLast)

let private modernDomNextSibling (handle: int) =
    modernDomRelatedHandle handle Browser.MutableDomService.getNextSibling

let private modernDomPreviousSibling (handle: int) =
    modernDomRelatedHandle handle Browser.MutableDomService.getPreviousSibling

let private modernDomNodeType (handle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode handle with
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } when tag = "#fragment" ->
            traceModernDom (sprintf "nodeType handle=%d type=11" handle)
            11
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } ->
            traceModernDom (sprintf "nodeType handle=%d tag=%s type=1" handle tag)
            1
        | Some { kind = Browser.MutableDom.TextNode _ } ->
            traceModernDom (sprintf "nodeType handle=%d type=3" handle)
            3
        | Some { kind = Browser.MutableDom.CommentNode _ } ->
            traceModernDom (sprintf "nodeType handle=%d type=8" handle)
            8
        | None ->
            traceModernDom (sprintf "nodeType handle=%d miss" handle)
            0)

let private modernDomMatches (handle: int) (selectorChainId: int) =
    let selector = takeUtf8ChainString selectorChainId
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode handle with
        | Some node when Browser.QueryService.matches node selector -> 1
        | _ -> 0)

let private modernDomSetAttribute (nodeHandle: int) (nameChainId: int) (valueChainId: int) =
    withModernDomContextAndOwnedChains 0 [ nameChainId; valueChainId ] (fun ctx ->
        traceModernDom (sprintf "setAttribute node=%d nameChain=%d valueChain=%d" nodeHandle nameChainId valueChainId)
        if traceScriptDomEnabled() then
            match ctx.Handles.TryGetNode nodeHandle with
            | Some node when isDomElementTag "script" node ->
                let name = tryReadUtf8Chain nameChainId |> Option.defaultValue ""
                let value = tryReadUtf8Chain valueChainId |> Option.defaultValue ""
                let oldSrc = Browser.MutableDomService.getAttribute node "src" |> Option.defaultValue ""
                let oldId = Browser.MutableDomService.getAttribute node "id" |> Option.defaultValue ""
                let activeScopeId, activeStmtIdx, activeStmtKind =
                    Js.Runtime.ExecutionDiagnostics.getActiveBaselineExecPosition ()
                let activeFtIdx =
                    try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                    with _ -> -1L
                eprintfn
                    "[modern-dom-script] setAttribute handle=%d name=%s value=%s oldSrc=%s oldId=%s currentScript=%d activeFt=%d activeScope=%d activeStmt=%d activeKind=%s"
                    nodeHandle
                    name
                    value
                    oldSrc
                    oldId
                    modernDomCurrentScriptHandle
                    activeFtIdx
                    activeScopeId
                    activeStmtIdx
                    activeStmtKind
            | _ -> ()
        let payload = Array.zeroCreate<byte> 12
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(nameChainId).CopyTo(payload, 4)
        System.BitConverter.GetBytes(valueChainId).CopyTo(payload, 8)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetAttribute payload [ nameChainId; valueChainId ])

let private modernDomRemoveAttribute (nodeHandle: int) (nameChainId: int) =
    withModernDomContextAndOwnedChains 0 [ nameChainId ] (fun ctx ->
        traceModernDom (sprintf "removeAttribute node=%d nameChain=%d" nodeHandle nameChainId)
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(nameChainId).CopyTo(payload, 4)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.RemoveAttribute payload [ nameChainId ])

let private modernDomSetTextContent (nodeHandle: int) (textChainId: int) =
    withModernDomContextAndOwnedChains 0 [ textChainId ] (fun ctx ->
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(textChainId).CopyTo(payload, 4)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetTextContent payload [ textChainId ])

let private modernDomSetInnerHtml (nodeHandle: int) (htmlChainId: int) =
    withModernDomContextAndOwnedChains 0 [ htmlChainId ] (fun ctx ->
        let payload = Array.zeroCreate<byte> 8
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(htmlChainId).CopyTo(payload, 4)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetInnerHTML payload [ htmlChainId ])

let private modernDomInsertAdjacentHtml (nodeHandle: int) (positionChainId: int) (htmlChainId: int) =
    withModernDomContextAndOwnedChains 0 [ positionChainId; htmlChainId ] (fun ctx ->
        let payload = Array.zeroCreate<byte> 12
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(positionChainId).CopyTo(payload, 4)
        System.BitConverter.GetBytes(htmlChainId).CopyTo(payload, 8)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.InsertAdjacentHTML payload [ positionChainId; htmlChainId ])

let private modernDomParseHtml (htmlChainId: int) =
    let html = takeUtf8ChainString htmlChainId
    withModernDomContext 0 (fun ctx ->
        try
            let parsed = Browser.DomService.parseHtml html
            let root = Browser.MutableDomService.fromDomNode ctx.Handles.Factory parsed
            ctx.Handles.AllocateTree root
            ctx.Handles.TryGetHandle root |> Option.defaultValue 0
        with _ ->
            0)

let private modernDomSetStyle (nodeHandle: int) (nameChainId: int) (valueChainId: int) =
    withModernDomContextAndOwnedChains 0 [ nameChainId; valueChainId ] (fun ctx ->
        traceModernDom (sprintf "setStyle node=%d nameChain=%d valueChain=%d" nodeHandle nameChainId valueChainId)
        let payload = Array.zeroCreate<byte> 12
        System.BitConverter.GetBytes(nodeHandle).CopyTo(payload, 0)
        System.BitConverter.GetBytes(nameChainId).CopyTo(payload, 4)
        System.BitConverter.GetBytes(valueChainId).CopyTo(payload, 8)
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetStyle payload [ nameChainId; valueChainId ])

let private canvasDimensionAttr (node: Browser.MutableDom.DomNode) (name: string) (fallback: int) =
    match Browser.MutableDomService.getAttribute node name with
    | Some text ->
        match System.Int32.TryParse(text) with
        | true, value when value > 0 -> value
        | _ -> fallback
    | None -> fallback

let private createModernCanvasContextForNode (node: Browser.MutableDom.DomNode) =
    let ctxId = int64 node.id
    match canvasByCtxBits.TryGetValue(ctxId) with
    | true, _ -> ctxId
    | false, _ ->
        let w = canvasDimensionAttr node "width" 300
        let h = canvasDimensionAttr node "height" 150
        let fb = R.Framebuffer.create w h R.Color.white
        let state = {
            Framebuffer = fb
            Width = w
            Height = h
            FillColor = R.Color.black
            StrokeColor = R.Color.black
            LineWidth = 1.0
            GlobalAlpha = 1.0
            Transform = System.Numerics.Matrix3x2.Identity
            CurrentPath = []
            Font = "10px sans-serif"
            FontSize = 10.0
            SaveStack = []
            PendingArgs = Array.zeroCreate<int64> 8
            NodeId = node.id
        }
        canvasByCtxBits.[ctxId] <- state
        canvasFBsByNodeId.[node.id] <- fb
        ctxId

let private modernCanvasGetContext2d (nodeHandle: int64) =
    withModernDomContext 0L (fun ctx ->
        match ctx.Handles.TryGetNode(int nodeHandle) with
        | Some ({ kind = Browser.MutableDom.ElementNode (tag, _, _, _) } as node)
            when tag.Equals("canvas", StringComparison.OrdinalIgnoreCase) ->
            createModernCanvasContextForNode node
        | _ -> 0L)

let private modernCanvasSetArgF64 (ctxId: int64) (index: int64) (bits: int64) =
    match canvasByCtxBits.TryGetValue(ctxId) with
    | true, state when index >= 0L && index < int64 state.PendingArgs.Length ->
        state.PendingArgs.[int index] <- bits
        1L
    | _ -> 0L

let private pendingCanvasDouble (state: CanvasState) (index: int) =
    if index >= 0 && index < state.PendingArgs.Length then
        System.BitConverter.Int64BitsToDouble(state.PendingArgs.[index])
    else
        0.0

let private modernCanvasCommand (ctxId: int64) (op: int64) =
    match canvasByCtxBits.TryGetValue(ctxId) with
    | true, state ->
        let d i = pendingCanvasDouble state i
        match op with
        | 1L ->
            let c = R.Color.toPremul state.FillColor
            renderCmd state (Renderer.Cmd.FillRect(R.rect (d 0) (d 1) (d 2) (d 3), c))
        | 2L ->
            let c = R.Color.toPremul state.StrokeColor
            renderCmd state (Renderer.Cmd.StrokeRect(R.rect (d 0) (d 1) (d 2) (d 3), c, state.LineWidth * 1.0<R.px>))
        | 3L ->
            let fb = state.Framebuffer
            let x = d 0
            let y = d 1
            let w = d 2
            let h = d 3
            let x0 = max 0 (int x)
            let y0 = max 0 (int y)
            let x1 = min fb.W (int (x + w))
            let y1 = min fb.H (int (y + h))
            let span = fb.Px.Span
            for row in y0 .. y1 - 1 do
                for col in x0 .. x1 - 1 do
                    span.[row * fb.W + col] <- 0u
        | 4L ->
            state.CurrentPath <- []
        | 5L ->
            state.CurrentPath <- state.CurrentPath @ [R.MoveTo(R.vec2 (d 0) (d 1))]
        | 6L ->
            state.CurrentPath <- state.CurrentPath @ [R.LineTo(R.vec2 (d 0) (d 1))]
        | 7L ->
            state.CurrentPath <- state.CurrentPath @ [R.Close]
        | 8L ->
            if not state.CurrentPath.IsEmpty then
                let paint = R.Solid (R.Color.toPremul state.FillColor)
                renderCmd state (Renderer.Cmd.FillPath(state.CurrentPath, paint, R.NonZero))
        | 9L ->
            if not state.CurrentPath.IsEmpty then
                let style : R.StrokeStyle = {
                    Width = state.LineWidth * 1.0<R.px>
                    Cap = R.Butt
                    Join = R.Miter
                    Paint = R.Solid (R.Color.toPremul state.StrokeColor)
                    DashArray = []
                    DashOffset = 0.0<R.px>
                    MiterLimit = 10.0
                }
                renderCmd state (Renderer.Cmd.StrokePath(state.CurrentPath, style))
        | 10L ->
            let segs = arcToPathSegs (d 0) (d 1) (d 2) (d 3) (d 4) (d 5 <> 0.0)
            state.CurrentPath <- state.CurrentPath @ segs
        | 11L ->
            let x = d 0
            let y = d 1
            let w = d 2
            let h = d 3
            state.CurrentPath <- state.CurrentPath @
                [ R.MoveTo(R.vec2 x y); R.LineTo(R.vec2 (x + w) y); R.LineTo(R.vec2 (x + w) (y + h)); R.LineTo(R.vec2 x (y + h)); R.Close ]
        | 12L ->
            state.CurrentPath <- state.CurrentPath @ [R.QuadTo(R.vec2 (d 0) (d 1), R.vec2 (d 2) (d 3))]
        | 13L ->
            state.CurrentPath <- state.CurrentPath @ [R.CubicTo(R.vec2 (d 0) (d 1), R.vec2 (d 2) (d 3), R.vec2 (d 4) (d 5))]
        | 14L ->
            let saved = {
                FillColor = state.FillColor
                StrokeColor = state.StrokeColor
                LineWidth = state.LineWidth
                GlobalAlpha = state.GlobalAlpha
                Transform = state.Transform
                Font = state.Font
                FontSize = state.FontSize
            }
            state.SaveStack <- saved :: state.SaveStack
        | 15L ->
            match state.SaveStack with
            | saved :: rest ->
                state.FillColor <- saved.FillColor
                state.StrokeColor <- saved.StrokeColor
                state.LineWidth <- saved.LineWidth
                state.GlobalAlpha <- saved.GlobalAlpha
                state.Transform <- saved.Transform
                state.Font <- saved.Font
                state.FontSize <- saved.FontSize
                state.SaveStack <- rest
            | [] -> ()
        | 16L ->
            state.Transform <-
                System.Numerics.Matrix3x2.Multiply(
                    System.Numerics.Matrix3x2.CreateTranslation(float32 (d 0), float32 (d 1)),
                    state.Transform)
        | 17L ->
            state.Transform <-
                System.Numerics.Matrix3x2.Multiply(
                    System.Numerics.Matrix3x2.CreateRotation(float32 (d 0)),
                    state.Transform)
        | 18L ->
            state.Transform <-
                System.Numerics.Matrix3x2.Multiply(
                    System.Numerics.Matrix3x2.CreateScale(float32 (d 0), float32 (d 1)),
                    state.Transform)
        | 19L ->
            state.Transform <- System.Numerics.Matrix3x2(float32 (d 0), float32 (d 1), float32 (d 2), float32 (d 3), float32 (d 4), float32 (d 5))
        | 20L ->
            state.Transform <- System.Numerics.Matrix3x2.Identity
        | _ -> ()
        1L
    | _ -> 0L

let private modernCanvasSetStyleText (ctxId: int64) (style: int64) (textChainId: int64) =
    let text = takeUtf8ChainString (int textChainId)
    match canvasByCtxBits.TryGetValue(ctxId) with
    | true, state ->
        match style with
        | 1L -> state.FillColor <- parseCanvasColor text
        | 2L -> state.StrokeColor <- parseCanvasColor text
        | 5L ->
            state.Font <- text
            let parts = text.Split(' ')
            if parts.Length > 0 then
                let sizePart = parts.[0].TrimEnd('p', 'x')
                match System.Double.TryParse(sizePart) with
                | true, size when System.Double.IsFinite(size) && size > 0.0 -> state.FontSize <- size
                | _ -> ()
        | _ -> ()
        1L
    | _ -> 0L

let private modernCanvasSetStyleF64 (ctxId: int64) (style: int64) (bits: int64) =
    match canvasByCtxBits.TryGetValue(ctxId) with
    | true, state ->
        let value = System.BitConverter.Int64BitsToDouble(bits)
        match style with
        | 3L when System.Double.IsFinite(value) && value > 0.0 ->
            state.LineWidth <- value
        | 4L when System.Double.IsFinite(value) ->
            state.GlobalAlpha <- max 0.0 (min 1.0 value)
        | _ -> ()
        1L
    | _ -> 0L

let private registerModernCanvasPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "browser_canvas_get_context_2d"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> modernCanvasGetContext2d node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin3 jit "browser_canvas_set_arg_f64"
        (Js.Compile.Compile.DomTernaryDelegate(fun ctx index bits -> modernCanvasSetArgF64 ctx index bits))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_canvas_command"
        (Js.Compile.Compile.DomBinaryDelegate(fun ctx op -> modernCanvasCommand ctx op))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin3 jit "browser_canvas_set_style_text"
        (Js.Compile.Compile.DomTernaryDelegate(fun ctx style textChain -> modernCanvasSetStyleText ctx style textChain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin3 jit "browser_canvas_set_style_f64"
        (Js.Compile.Compile.DomTernaryDelegate(fun ctx style bits -> modernCanvasSetStyleF64 ctx style bits))

let private registerModernDomPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_body_handle"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomBodyHandle())))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_head_handle"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomHeadHandle())))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_document_element_handle"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomDocumentElementHandle())))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_current_script_handle"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 modernDomCurrentScriptHandle))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_ready_state"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 modernDomReadyState))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_location_component_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun part -> int64 (modernDomLocationComponentChain (int part))))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_viewport_width"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomViewportWidth())))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_viewport_height"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomViewportHeight())))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_dom_scroll_to"
        (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits -> int64 (modernDomScrollTo xBits yBits)))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_dom_scroll_by"
        (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits -> int64 (modernDomScrollBy xBits yBits)))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_match_media"
        (Js.Compile.Compile.DomUnaryDelegate(fun queryChain -> int64 (modernDomMatchMedia (int queryChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_navigate"
        (Js.Compile.Compile.DomBinaryDelegate(fun mode urlChain -> int64 (modernDomNavigate (int mode) (int urlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_history"
        (Js.Compile.Compile.DomTernaryDelegate(fun mode delta urlChain -> int64 (modernDomHistory (int mode) (int delta) (int urlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_element"
        (Js.Compile.Compile.DomUnaryDelegate(fun tagChain -> int64 (modernDomCreateElement (int tagChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_text_node"
        (Js.Compile.Compile.DomUnaryDelegate(fun textChain -> int64 (modernDomCreateTextNode (int textChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_comment"
        (Js.Compile.Compile.DomUnaryDelegate(fun textChain -> int64 (modernDomCreateComment (int textChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_create_document_fragment"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomCreateDocumentFragment())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_get_element_by_id"
        (Js.Compile.Compile.DomUnaryDelegate(fun idChain -> int64 (modernDomGetElementById (int idChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_query_selector"
        (Js.Compile.Compile.DomBinaryDelegate(fun root selectorChain -> int64 (modernDomQuerySelector (int root) (int selectorChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_query_selector_all_count"
        (Js.Compile.Compile.DomBinaryDelegate(fun root selectorChain -> int64 (modernDomQuerySelectorAllCount (int root) (int selectorChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_query_selector_all_nth"
        (Js.Compile.Compile.DomTernaryDelegate(fun root selectorChain index -> int64 (modernDomQuerySelectorAllNth (int root) (int selectorChain) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_get_elements_by_class_name_count"
        (Js.Compile.Compile.DomBinaryDelegate(fun root classChain -> int64 (modernDomGetElementsByClassNameCount (int root) (int classChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_get_elements_by_class_name_nth"
        (Js.Compile.Compile.DomTernaryDelegate(fun root classChain index -> int64 (modernDomGetElementsByClassNameNth (int root) (int classChain) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_get_elements_by_tag_name_count"
        (Js.Compile.Compile.DomBinaryDelegate(fun root tagChain -> int64 (modernDomGetElementsByTagNameCount (int root) (int tagChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_get_elements_by_tag_name_nth"
        (Js.Compile.Compile.DomTernaryDelegate(fun root tagChain index -> int64 (modernDomGetElementsByTagNameNth (int root) (int tagChain) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_child_nodes_count"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomChildNodesCount (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_child_nodes_nth"
        (Js.Compile.Compile.DomBinaryDelegate(fun node index -> int64 (modernDomChildNodesNth (int node) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_children_count"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomChildrenCount (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_children_nth"
        (Js.Compile.Compile.DomBinaryDelegate(fun node index -> int64 (modernDomChildrenNth (int node) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_tag_name_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomTagNameChain (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_node_name_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomNodeNameChain (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_text_content_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomTextContentChain (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_get_attribute_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun node nameChain -> int64 (modernDomGetAttributeChain (int node) (int nameChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_has_attribute"
        (Js.Compile.Compile.DomBinaryDelegate(fun node nameChain -> int64 (modernDomHasAttribute (int node) (int nameChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_attribute_count"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomAttributeCount (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_attribute_name_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun node index -> int64 (modernDomAttributeNameChain (int node) (int index))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_inner_html_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomInnerHtmlChain (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_outer_html_chain"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomOuterHtmlChain (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_get_style_property_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun node nameChain -> int64 (modernDomGetStylePropertyChain (int node) (int nameChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_get_computed_style_property_chain"
        (Js.Compile.Compile.DomBinaryDelegate(fun node nameChain -> int64 (modernDomGetComputedStylePropertyChain (int node) (int nameChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_has_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node classChain -> int64 (modernDomHasClass (int node) (int classChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_add_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node classChain -> int64 (modernDomAddClass (int node) (int classChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_remove_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node classChain -> int64 (modernDomRemoveClass (int node) (int classChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_toggle_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node classChain -> int64 (modernDomToggleClass (int node) (int classChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_append_child"
        (Js.Compile.Compile.DomBinaryDelegate(fun parent child -> int64 (modernDomAppendChild (int parent) (int child))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_remove_child"
        (Js.Compile.Compile.DomBinaryDelegate(fun parent child -> int64 (modernDomRemoveChild (int parent) (int child))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_insert_before"
        (Js.Compile.Compile.DomTernaryDelegate(fun parent newChild refChild -> int64 (modernDomInsertBefore (int parent) (int newChild) (int refChild))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_replace_child"
        (Js.Compile.Compile.DomTernaryDelegate(fun parent newChild oldChild -> int64 (modernDomReplaceChild (int parent) (int newChild) (int oldChild))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_clone_node"
        (Js.Compile.Compile.DomBinaryDelegate(fun node deep -> int64 (modernDomCloneNode (int node) (int deep))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_contains"
        (Js.Compile.Compile.DomBinaryDelegate(fun parent child -> int64 (modernDomContains (int parent) (int child))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_parent_node"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomParentNode (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_first_child"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomFirstChild (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_last_child"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomLastChild (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_next_sibling"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomNextSibling (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_previous_sibling"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomPreviousSibling (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_node_type"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (modernDomNodeType (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_matches"
        (Js.Compile.Compile.DomBinaryDelegate(fun node selectorChain -> int64 (modernDomMatches (int node) (int selectorChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_set_attribute"
        (Js.Compile.Compile.DomTernaryDelegate(fun node nameChain valueChain -> int64 (modernDomSetAttribute (int node) (int nameChain) (int valueChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_remove_attribute"
        (Js.Compile.Compile.DomBinaryDelegate(fun node nameChain -> int64 (modernDomRemoveAttribute (int node) (int nameChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_set_text_content"
        (Js.Compile.Compile.DomBinaryDelegate(fun node textChain -> int64 (modernDomSetTextContent (int node) (int textChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_set_inner_html"
        (Js.Compile.Compile.DomBinaryDelegate(fun node htmlChain -> int64 (modernDomSetInnerHtml (int node) (int htmlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_insert_adjacent_html"
        (Js.Compile.Compile.DomTernaryDelegate(fun node positionChain htmlChain -> int64 (modernDomInsertAdjacentHtml (int node) (int positionChain) (int htmlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_parse_html"
        (Js.Compile.Compile.DomUnaryDelegate(fun htmlChain -> int64 (modernDomParseHtml (int htmlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_set_style"
        (Js.Compile.Compile.DomTernaryDelegate(fun node nameChain valueChain -> int64 (modernDomSetStyle (int node) (int nameChain) (int valueChain))))

let installModernDomCore
    (region: Browser.SharedMemory.SharedRegion)
    (handles: Browser.NativeBridge.HandleTable)
    (root: Browser.MutableDom.DomNode)
    (location: ModernDomLocation)
    (enableTestReportRuntime: bool)
    =
    setModernDomContext region handles root location
    let jit = Js.Program.ensureJitInitialized()
    registerSharedBufferPrimitiveBuiltins jit
    registerModernDomPrimitiveBuiltins jit
    registerModernCanvasPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    if enableTestReportRuntime then
        registerTestReportPrimitiveBuiltins jit
    registerRingEventPrimitiveBuiltins jit
    prepareAllBrowserQuoteLangRuntimeThunks jit
    installEventLoopQuoteLangRuntimeGlobals jit
    installDomQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    installCoreQuoteLangRuntimeGlobals jit
    Js.Compile.BaselineV4.invalidateAllICSlots()

let installModernDomCoreForTest (root: Browser.MutableDom.DomNode) : PageJsBridge =
    let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
    let handles = Browser.NativeBridge.HandleTable()
    handles.AllocateTree root
    let rec maxNodeId (node: Browser.MutableDom.DomNode) =
        node.children |> List.fold (fun acc child -> max acc (maxNodeId child)) node.id
    let maxExistingId = maxNodeId root
    if handles.Factory.nextId <= maxExistingId then
        handles.Factory.nextId <- maxExistingId + 1
    let parserExternalScriptUrls = HashSet<string>(StringComparer.Ordinal)
    let id = nextPageContextId
    nextPageContextId <- nextPageContextId + 1
    let context = {
        Id = id
        Region = region
        Handles = handles
        WrappedNodeCache = Dictionary<int, int64>()
        ParserExternalScriptUrls = parserExternalScriptUrls
    }
    let jit = Js.Program.ensureJitInitialized()
    Js.Program.newWorldFromRuntimeImageNoManagedMirrors()
    setModernDomContext region handles root defaultModernDomLocation
    registerSharedBufferPrimitiveBuiltins jit
    registerModernDomPrimitiveBuiltins jit
    registerModernCanvasPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    registerTestReportPrimitiveBuiltins jit
    registerRingEventPrimitiveBuiltins jit
    prepareAllBrowserQuoteLangRuntimeThunks jit
    installEventLoopQuoteLangRuntimeGlobals jit
    installDomQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    installCoreQuoteLangRuntimeGlobals jit
    Js.Compile.BaselineV4.invalidateAllICSlots()
    { Region = region; Handles = handles; Context = context }

/// Materialize canvas prototype (called during getContext).
/// Returns empty string since style properties are handled via direct JS property sync.
let private materializeCanvasPrototype () : string = ""

/// Execute inline page scripts through JS JIT, bridging DOM writes via
/// SharedMemory (async mutations) + host-side id lookup (sync query).
/// A fetcher for module resolution in browser context
let private moduleFetcher (url: string) : string =
    Browser.NetworkService.fetchString url

let private envInt64 (name: string) (defaultValue: int64) =
    match System.Environment.GetEnvironmentVariable(name) with
    | null
    | "" -> defaultValue
    | raw ->
        match Int64.TryParse raw with
        | true, value -> value
        | _ -> defaultValue

let private formatHotName bits count =
    if bits = 0L || count = 0L then "<empty>"
    else
        match Js.Runtime.Builtins.tryDecodeTaggedString bits with
        | Some name ->
            let shown =
                if name.Length <= 48 then name
                else name.Substring(0, 45) + "..."
            sprintf "%s(0x%X):%d" shown bits count
        | None -> sprintf "0x%X:%d" bits count

let private logHotScriptRuntimeSummary
    (scriptIndex: int)
    (sourceKind: string)
    (sourceSummary: string)
    (scriptLength: int)
    (elapsedMs: int64)
    (perfStart: Js.Runtime.Builtins.BuiltinPerfSnapshot)
    (perfEnd: Js.Runtime.Builtins.BuiltinPerfSnapshot)
    (throwStart: int64)
    (throwEnd: int64)
    (typeErrorStart: int64)
    (typeErrorEnd: int64)
    (typeErrorAbortStart: int64)
    (typeErrorAbortEnd: int64)
    =
    let source =
        if sourceSummary.Length <= 160 then sourceSummary
        else sourceSummary.Substring(0, 160) + "..."
    eprintfn
        "[browse-hot-script] script#%d kind=%s elapsed=%dms len=%d url=%s ops: get=%d set=%d flags=%d icSlow=%d throws=%d typeErrors=%d typeErrorAborts=%d"
        scriptIndex sourceKind elapsedMs scriptLength source
        (perfEnd.ObjGetByName - perfStart.ObjGetByName)
        (perfEnd.ObjSetProp - perfStart.ObjSetProp)
        (perfEnd.ObjGetPropFlags - perfStart.ObjGetPropFlags)
        (perfEnd.IcSlowGet - perfStart.IcSlowGet)
        (throwEnd - throwStart)
        (typeErrorEnd - typeErrorStart)
        (typeErrorAbortEnd - typeErrorAbortStart)
    eprintfn
        "[browse-hot-script] script#%d named: length g/s=%d/%d numeric g/s=%d/%d yt g/s=%d/%d scheduler g/s=%d/%d instance g/s=%d/%d initialized g/s=%d/%d"
        scriptIndex
        (perfEnd.GetLength - perfStart.GetLength)
        (perfEnd.SetLength - perfStart.SetLength)
        (perfEnd.GetNumeric - perfStart.GetNumeric)
        (perfEnd.SetNumeric - perfStart.SetNumeric)
        (perfEnd.GetYt - perfStart.GetYt)
        (perfEnd.SetYt - perfStart.SetYt)
        (perfEnd.GetScheduler - perfStart.GetScheduler)
        (perfEnd.SetScheduler - perfStart.SetScheduler)
        (perfEnd.GetInstance - perfStart.GetInstance)
        (perfEnd.SetInstance - perfStart.SetInstance)
        (perfEnd.GetInitialized - perfStart.GetInitialized)
        (perfEnd.SetInitialized - perfStart.SetInitialized)
    eprintfn
        "[browse-hot-script] script#%d keys: Reflect=%d construct=%d prototype=%d call=%d apply=%d setPrototypeOf=%d create=%d defineProperty=%d defineProperties=%d assign=%d next=%d value=%d hot=[%s | %s | %s | %s]"
        scriptIndex
        (perfEnd.GetReflect - perfStart.GetReflect)
        (perfEnd.GetConstruct - perfStart.GetConstruct)
        (perfEnd.GetPrototype - perfStart.GetPrototype)
        (perfEnd.GetCall - perfStart.GetCall)
        (perfEnd.GetApply - perfStart.GetApply)
        (perfEnd.GetSetPrototypeOf - perfStart.GetSetPrototypeOf)
        (perfEnd.GetCreate - perfStart.GetCreate)
        (perfEnd.GetDefineProperty - perfStart.GetDefineProperty)
        (perfEnd.GetDefineProperties - perfStart.GetDefineProperties)
        (perfEnd.GetAssign - perfStart.GetAssign)
        (perfEnd.GetNext - perfStart.GetNext)
        (perfEnd.GetValue - perfStart.GetValue)
        (formatHotName perfEnd.HotName0Bits perfEnd.HotName0Count)
        (formatHotName perfEnd.HotName1Bits perfEnd.HotName1Count)
        (formatHotName perfEnd.HotName2Bits perfEnd.HotName2Count)
        (formatHotName perfEnd.HotName3Bits perfEnd.HotName3Count)

let applyInlineScripts
    (mutableRoot: Browser.MutableDom.DomNode)
    (scripts: (string * bool * string * string) list)
    (storage: Storage.StorageEngine.StorageEngine option)
    (origin: string option)
    (pageUrl: string option)
    (enableTestReportRuntime: bool)
    : PageJsBridge option =
    ignore storage
    ignore origin
    if scripts.IsEmpty then None
    else
        let envEnabled name =
            match System.Environment.GetEnvironmentVariable(name) with
            | null
            | ""
            | "0"
            | "false"
            | "False"
            | "FALSE" -> false
            | _ -> true
        let traceBrowseTiming = envEnabled "BROWSER_TRACE_BROWSE_TIMING"
        let traceJsMetrics = traceBrowseTiming || envEnabled "BROWSER_TRACE_JS_METRICS"
        let traceBuiltinPerf = traceBrowseTiming && envEnabled "BROWSER_TRACE_BUILTIN_PERF"
        let traceGlobalNames =
            match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_GLOBALS") with
            | null | "" -> [||]
            | names ->
                names.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        let traceGlobalSlots = traceGlobalNames.Length > 0 && envEnabled "JS_BROWSER_TRACE_GLOBAL_SLOTS"
        let labelKevlarDumpExceptionCatches (script: string) =
            let mutable catchIndex = 0
            System.Text.RegularExpressions.Regex.Replace(
                script,
                @"\}catch\(e\)\{_\._DumpException\(e\)\}",
                System.Text.RegularExpressions.MatchEvaluator(fun m ->
                    let label = sprintf "catch#%03d@%d" catchIndex m.Index
                    catchIndex <- catchIndex + 1
                    sprintf "}catch(e){_._DumpException(e,\"%s\")}" label)
            )
        let markKevlarMainAssignments (script: string) =
            let startMarker = "_.oZ(\"kevlar_main_module\");"
            let startIdx = script.IndexOf(startMarker, StringComparison.Ordinal)
            if startIdx < 0 then
                script
            else
                let bodyStart = startIdx + startMarker.Length
                let catchIdx = script.IndexOf("\n}catch(e){_._DumpException(e,", bodyStart, StringComparison.Ordinal)
                if catchIdx < 0 then
                    script
                else
                    let prefix = script.Substring(0, bodyStart)
                    let body = script.Substring(bodyStart, catchIdx - bodyStart)
                    let suffix = script.Substring(catchIdx)
                    let markedBody =
                        System.Text.RegularExpressions.Regex.Replace(
                            body,
                            @"(?m)(;\r?\n)([A-Za-z_$][A-Za-z0-9_$]*)=function",
                            System.Text.RegularExpressions.MatchEvaluator(fun m ->
                                let name = m.Groups.[2].Value
                                m.Groups.[1].Value
                                + "try{window.__ytmmstage=\"main:" + name + "\";window.__ytmmmain=\"" + name + "\"}catch(__ytmmMainProbeError){}\n"
                                + name + "=function")
                        )
                    prefix + markedBody + suffix
        let markKevlarMainStatements (script: string) =
            let startMarker = "_.oZ(\"kevlar_main_module\");"
            let startIdx = script.IndexOf(startMarker, StringComparison.Ordinal)
            if startIdx < 0 then
                script
            else
                let bodyStart = startIdx + startMarker.Length
                let catchIdx = script.IndexOf("\n}catch(e){_._DumpException(e,", bodyStart, StringComparison.Ordinal)
                if catchIdx < 0 then
                    script
                else
                    let prefix = script.Substring(0, bodyStart)
                    let body = script.Substring(bodyStart, catchIdx - bodyStart)
                    let suffix = script.Substring(catchIdx)
                    let markPattern kind pattern token (body: string) =
                        let mutable count = 0
                        System.Text.RegularExpressions.Regex.Replace(
                            body,
                            pattern,
                            System.Text.RegularExpressions.MatchEvaluator(fun m ->
                                let label = sprintf "%s#%04d@%d" kind count m.Index
                                count <- count + 1
                                m.Groups.[1].Value
                                + "try{window.__ytmmstage=\"main:"
                                + label
                                + "\";window.__ytmmstmt=\""
                                + label
                                + "\"}catch(__ytmmStmtProbeError){}"
                                + token)
                        )
                    let markedBody =
                        body
                        |> markPattern "decor" @"(;[\r\n]*)_\.k\(\[" "_.k(["
                        |> markPattern "template" @"(;[\r\n]*)_\.Uk\(" "_.Uk("
                        |> markPattern "renderer" @"(;[\r\n]*)_\.bU\(" "_.bU("
                        |> markPattern "legacy-def" @"(;[\r\n]*)_\.s4\(" "_.s4("
                        |> markPattern "inherits" @"(;[\r\n]*)_\.K\(" "_.K("
                        |> markPattern "inherits6" @"(;[\r\n]*)_\.k6\(" "_.k6("
                        |> markPattern "custom-define" @"(;[\r\n]*)customElements\.define\(" "customElements.define("
                    prefix + markedBody + suffix
        let instrumentKevlarSinkRegistration (script: string) =
            script
                .Replace(
                    """_.Uk=function(R,U,b,Q){var l,O,a=(O=(l=Q)==null?void 0:l.mode)!=null?O:0;Q!=null||(Q={});var f;(f=Q).reactivityMode!=null||(f.reactivityMode=0);return a===1?Uvw(R,U,b,Object.assign({},Q,{useSink:!0}),aaP):Uvw(R,U,b,Object.assign({},Q,{useSink:a===2}))};""",
                    """_.Uk=function(R,U,b,Q){try{window.__ytmmuk="enter tag="+U+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" q="+(Q?Object.keys(Q).join(","):"<none>")}catch(__ytmmUkProbeError){}try{var l,O,a=(O=(l=Q)==null?void 0:l.mode)!=null?O:0;Q!=null||(Q={});var f;(f=Q).reactivityMode!=null||(f.reactivityMode=0);var q=a===1?Object.assign({},Q,{useSink:!0}):Object.assign({},Q,{useSink:a===2});try{window.__ytmmuk="before-Uvw tag="+U+" mode="+a+" useSink="+q.useSink+" reactivity="+q.reactivityMode+" proto="+(R&&typeof R.prototype)}catch(__ytmmUkBeforeProbeError){}var I=Uvw(R,U,b,q,a===1?aaP:void 0);try{window.__ytmmuk="after-Uvw tag="+U+" ret="+(typeof I)+" ctor="+(I&&I.name)}catch(__ytmmUkAfterProbeError){}return I}catch(d){try{window.__ytmmuk="throw tag="+U+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" err="+((d&&d.name)||typeof d)+":"+((d&&d.message)||String(d));window.__ytmmukStack=(d&&d.stack)||""}catch(__ytmmUkThrowProbeError){}throw d}};"""
                )
                .Replace(
                    """NUN=function(R,U){if(R.componentType===_.L3)throw Error("sh");vuW.add(U);var b=function(){""",
                    """NUN=function(R,U){try{window.__ytmmnun="enter tag="+U+" componentType="+(R&&R.componentType)+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" ceGet="+(typeof customElements.get==="function"&&customElements.get(U)?"yes":"no")}catch(__ytmmNunProbeError){}if(R.componentType===_.L3)throw Error("sh");vuW.add(U);try{window.__ytmmnun="after-add tag="+U+" ctor="+(R&&R.name)+" vuW="+(vuW&&vuW.size)}catch(__ytmmNunAddProbeError){}var b=function(){"""
                )
                .Replace(
                    """customElements.define(U,b)};
Uvw=function""",
                    """try{window.__ytmmnun="before-define tag="+U+" wrapper="+(b&&b.name)+" protoCtor="+(b&&b.prototype&&b.prototype.constructor&&b.prototype.constructor.name)+" ceGet="+(typeof customElements.get==="function"&&customElements.get(U)?"yes":"no")}catch(__ytmmNunBeforeDefineProbeError){}try{customElements.define(U,b);try{window.__ytmmnun="after-define tag="+U+" getEq="+(typeof customElements.get==="function"&&customElements.get(U)===b)}catch(__ytmmNunAfterDefineProbeError){}}catch(a){try{window.__ytmmnun="throw-define tag="+U+" err="+((a&&a.name)||typeof a)+":"+((a&&a.message)||String(a));window.__ytmmnunStack=(a&&a.stack)||""}catch(__ytmmNunThrowProbeError){}throw a}};
Uvw=function"""
                )
                .Replace(
                    """Uvw=function(R,U,b,Q,l){R.prototype.is=U;(Q==null?0:Q.useSink)?RJH(R,U,b,Q,l):(b=Iy1(R,U,b,Q),wfw(b,U));return R};""",
                    """Uvw=function(R,U,b,Q,l){try{window.__ytmmuvw="enter tag="+U+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" q="+(Q?Object.keys(Q).join(","):"<none>")+" useSink="+(Q&&Q.useSink)+" l="+(typeof l)}catch(__ytmmUvwProbeError){}try{R.prototype.is=U;var O=Q==null?0:Q.useSink;if(O){try{window.__ytmmuvw="before-RJH tag="+U+" protoIs="+(R.prototype&&R.prototype.is)}catch(__ytmmUvwBeforeRjhProbeError){}var a=RJH(R,U,b,Q,l);try{window.__ytmmuvw="after-RJH tag="+U+" ret="+(typeof a)+" ctor="+(a&&a.name)}catch(__ytmmUvwAfterRjhProbeError){}return a}try{window.__ytmmuvw="before-Iy1 tag="+U}catch(__ytmmUvwBeforeIy1ProbeError){}b=Iy1(R,U,b,Q);try{window.__ytmmuvw="before-wfw tag="+U+" meta="+(typeof b)}catch(__ytmmUvwBeforeWfwProbeError){}wfw(b,U);try{window.__ytmmuvw="after-wfw tag="+U}catch(__ytmmUvwAfterWfwProbeError){}return R}catch(f){try{window.__ytmmuvw="throw tag="+U+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" err="+((f&&f.name)||typeof f)+":"+((f&&f.message)||String(f));window.__ytmmuvwStack=(f&&f.stack)||""}catch(__ytmmUvwThrowProbeError){}throw f}};"""
                )
                .Replace(
                    """RJH=function(R,U,b,Q,l){D6P();var O=_.W(function(a){a=pfH(R,U,a,Object.assign({},Q,{getTemplate:b}),l);a.__owner=_.n3;return a},"n");
O.debugName=U;NUN(O,U);return O};""",
                    """RJH=function(R,U,b,Q,l){try{window.__ytmmrjh="enter tag="+U+" ctor="+(R&&R.name)+" proto="+(R&&typeof R.prototype)+" q="+(Q?Object.keys(Q).join(","):"<none>")+" l="+(typeof l)}catch(__ytmmRjhProbeError){}try{try{window.__ytmmrjh="before-D6P tag="+U}catch(__ytmmRjhBeforeD6PProbeError){}D6P();try{window.__ytmmrjh="after-D6P tag="+U}catch(__ytmmRjhAfterD6PProbeError){}var O=_.W(function(a){try{window.__ytmmrjh="wrapper-enter tag="+U+" arg="+(a===void 0?"undef":a===null?"null":typeof a)}catch(__ytmmRjhWrapperProbeError){}a=pfH(R,U,a,Object.assign({},Q,{getTemplate:b}),l);try{window.__ytmmrjh="wrapper-after-pfH tag="+U+" node="+(a&&a.localName)+" owner="+(typeof(a&&a.__owner))}catch(__ytmmRjhWrapperAfterProbeError){}a.__owner=_.n3;return a},"n");
try{window.__ytmmrjh="after-W tag="+U+" O="+(typeof O)+" name="+(O&&O.name)}catch(__ytmmRjhAfterWProbeError){}O.debugName=U;try{window.__ytmmrjh="before-NUN tag="+U+" debug="+(O&&O.debugName)}catch(__ytmmRjhBeforeNunProbeError){}NUN(O,U);try{window.__ytmmrjh="after-NUN tag="+U}catch(__ytmmRjhAfterNunProbeError){}return O}catch(f){try{window.__ytmmrjh="throw tag="+U+" err="+((f&&f.name)||typeof f)+":"+((f&&f.message)||String(f));window.__ytmmrjhStack=(f&&f.stack)||""}catch(__ytmmRjhThrowProbeError){}throw f}};"""
                )
        let applyTiming = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
        let logTiming stage =
            match applyTiming with
            | Some sw -> eprintfn "[browse-timing] applyInlineScripts.%s=%dms" stage sw.ElapsedMilliseconds
            | None -> ()
        let timestamp () = System.Diagnostics.Stopwatch.GetTimestamp()
        let elapsedMs start = (timestamp() - start) * 1000L / System.Diagnostics.Stopwatch.Frequency
        let jsApplyStart = timestamp()
        let baselineJit = Js.Compile.Compile.useBaselineJIT || (System.Environment.GetEnvironmentVariable("JS_BASELINE_V4") = "1")
        let quoteLangFullBrowserDom = quoteLangFullBrowserDomEnabled baselineJit
        if not quoteLangFullBrowserDom then
            invalidOp "QuoteLang browser DOM is required; managed DOM bootstrap has been removed"
        try
            if browserDebugEnabled() then
                eprintfn "[apply-inline-scripts] enter scripts=%d" scripts.Length
                eprintfn "[apply-inline-scripts] baselineJit=%b baselineV4=%A" baselineJit (System.Environment.GetEnvironmentVariable("JS_BASELINE_V4"))
            Js.Compile.Compile.dynamicImportFetcher <- Some moduleFetcher
            let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
            let handles = Browser.NativeBridge.HandleTable()
            handles.AllocateTree mutableRoot
            let rec maxNodeId (node: Browser.MutableDom.DomNode) =
                node.children |> List.fold (fun acc child -> max acc (maxNodeId child)) node.id
            let maxExistingId = maxNodeId mutableRoot
            if handles.Factory.nextId <= maxExistingId then
                handles.Factory.nextId <- maxExistingId + 1
            logTiming "allocate"
            let isPageScriptUrl (sourceUrl: string) =
                match pageUrl with
                | Some url -> String.Equals(sourceUrl, url, StringComparison.Ordinal)
                | None -> false
            let isParserExternalScriptUrl (sourceUrl: string) =
                not (String.IsNullOrWhiteSpace sourceUrl) && not (isPageScriptUrl sourceUrl)
            let parserExternalScriptUrls =
                let set = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
                for _, _, sourceUrl, _ in scripts do
                    if isParserExternalScriptUrl sourceUrl then
                        set.Add(sourceUrl) |> ignore
                set
            let pageContext =
                let id = nextPageContextId
                nextPageContextId <- nextPageContextId + 1
                {
                    Id = id
                    Region = region
                    Handles = handles
                    WrappedNodeCache = Dictionary<int, int64>()
                    ParserExternalScriptUrls = parserExternalScriptUrls
                }
            let effectivePageUrl =
                match pageUrl with
                | Some url when url.Length > 0 -> Some url
                | _ ->
                    scripts
                    |> List.tryPick (fun (_, _, sourceUrl, _) ->
                        if String.IsNullOrWhiteSpace sourceUrl then None else Some sourceUrl)
            let locHref, locProtocol, locHost, locHostname, locPort, locPathname, locSearch, locHash, locOrigin =
                match effectivePageUrl with
                | Some url when url.Length > 0 ->
                    try
                        let uri = System.Uri(url)
                        let proto = uri.Scheme + ":"
                        let host = if uri.IsDefaultPort then uri.Host else sprintf "%s:%d" uri.Host uri.Port
                        let port = if uri.IsDefaultPort then "" else string uri.Port
                        let origin = sprintf "%s://%s" uri.Scheme host
                        (url, proto, host, uri.Host, port, uri.AbsolutePath, uri.Query, uri.Fragment, origin)
                    with _ -> (url, "", "", "", "", "/", "", "", "")
                | _ -> ("", "", "", "", "", "/", "", "", "")
            let jit = Js.Program.ensureJitInitialized()
            resetCanvasHandles()
            setCurrentRegion region
            currentHandleTable <- Some handles
            resetTimers()
            resetFetches()
            resetWebSockets()
            lastComputedHandle <- -1
            lastComputedMap <- Map.empty
            Js.Program.newWorldFromRuntimeImageNoManagedMirrors()
            Browser.SharedMemory.drainBrowserToJs region
            logTiming "newWorld"
            let modernLocation = {
                Href = locHref
                Protocol = locProtocol
                Host = locHost
                Hostname = locHostname
                Port = locPort
                Pathname = locPathname
                Search = locSearch
                Hash = locHash
                Origin = locOrigin
            }
            installModernDomCore region handles mutableRoot modernLocation enableTestReportRuntime
            logTiming "installModernDomCore"
            installFetchAndXhrRuntimeSurface jit
            logTiming "installFetchXhr"
            installWebSocketRuntimeSurface jit
            logTiming "installWebSocket"
            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_SCRIPT_SETATTR_PROBE") = "1" then
                Js.Program.runPageScriptForEffectsNoManagedRepair
                    """
(function(){
  if (window.__ytSetAttrProbeInstalled) return;
  window.__ytSetAttrProbeInstalled = true;
  function __ytVal(v) {
    if (v === void 0) return "undef";
    if (v === null) return "null";
    var t = typeof v;
    return t + ":" + String(v).slice(0, 220);
  }
  function __ytStack() {
    try { return ((new Error).stack || "").slice(0, 700); } catch (e) { return ""; }
  }
  try {
    var ep = typeof Element !== "undefined" && Element.prototype;
    if (ep && ep.setAttribute && !ep.setAttribute.__ytWrapped) {
      var origSetAttribute = ep.setAttribute;
      var wrappedSetAttribute = function(n, v) {
        try {
          var tag = String((this && (this.tagName || this.localName)) || "").toLowerCase();
          if (tag === "script")
            window.__ytsetattr = "setAttribute name=" + __ytVal(n) + " value=" + __ytVal(v) + " stack=" + __ytStack();
        } catch (e) {}
        return origSetAttribute.call(this, n, v);
      };
      wrappedSetAttribute.__ytWrapped = true;
      ep.setAttribute = wrappedSetAttribute;
    }
  } catch (e) { window.__ytsetattr = "install-setAttribute-error:" + ((e && e.message) || e); }
  function wrapSrc(proto, label) {
    try {
      if (!proto) return;
      var d = Object.getOwnPropertyDescriptor(proto, "src");
      if (!d || !d.set || d.set.__ytWrapped) return;
      var get = d.get, set = d.set;
      var wrappedSet = function(v) {
        try {
          var tag = String((this && (this.tagName || this.localName)) || "").toLowerCase();
          if (tag === "script")
            window.__ytsrcprop = label + ".src value=" + __ytVal(v) + " stack=" + __ytStack();
        } catch (e) {}
        return set.call(this, v);
      };
      wrappedSet.__ytWrapped = true;
      Object.defineProperty(proto, "src", { get: get, set: wrappedSet, configurable: true, enumerable: !!d.enumerable });
    } catch (e) { window.__ytsrcprop = "install-src-error:" + label + ":" + ((e && e.message) || e); }
  }
  wrapSrc(typeof Element !== "undefined" && Element.prototype, "Element");
  wrapSrc(typeof HTMLScriptElement !== "undefined" && HTMLScriptElement.prototype, "HTMLScriptElement");
})();
"""
                Browser.NativeBridge.processMessages region handles |> ignore
                logTiming "installScriptSetAttrProbe"
            if enableTestReportRuntime then
                installTestReportRuntimeSurface jit
                Js.Compile.BaselineV4.invalidateAllICSlots()
                logTiming "installTestReport"
            let parserScriptHandles =
                let acc = ResizeArray<int>()
                let rec walk (node: Browser.MutableDom.DomNode) =
                    match node.kind with
                    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("script", StringComparison.OrdinalIgnoreCase) ->
                        match handles.TryGetHandle(node) with
                        | Some handle -> acc.Add(handle)
                        | None -> ()
                    | _ -> ()
                    for child in node.children do walk child
                walk mutableRoot
                acc.ToArray()
            logTiming "scriptHandles"
            let nodeTextContent handle =
                match handles.TryGetNode(handle) with
                | Some node -> Browser.MutableDomService.getTextContent node
                | None -> ""
            let markScriptLoaded handle =
                match handles.TryGetNode(handle) with
                | Some node when isDomElementTag "script" node ->
                    Browser.MutableDomService.setAttribute node "data-loaded" "true"
                | _ -> ()
            let setBridgeCurrentScript (scriptRefOpt: (int * string * string) option) =
                modernDomCurrentScriptHandle <-
                    match scriptRefOpt with
                    | Some (scriptIndex, scriptText, _scriptAttrs) when scriptIndex >= 0 && scriptIndex < parserScriptHandles.Length ->
                        parserScriptHandles
                        |> Array.tryFind (fun handle -> nodeTextContent handle = scriptText)
                        |> Option.defaultValue parserScriptHandles[scriptIndex]
                    | _ -> 0
            let setBridgeDocumentReadyState (state: string) =
                modernDomReadyState <-
                    match state with
                    | "loading" -> 0
                    | "interactive" -> 1
                    | "complete" -> 2
                    | _ -> 0
            setBridgeDocumentReadyState "loading"
            Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
            let drainAsyncAfterEachScript =
                System.Environment.GetEnvironmentVariable("JS_BRIDGE_DRAIN_AFTER_EACH_SCRIPT") = "1"
            let scriptDumpDir =
                match System.Environment.GetEnvironmentVariable("JS_BROWSER_DUMP_SCRIPTS") with
                | null | "" -> None
                | dir ->
                    Directory.CreateDirectory(dir) |> ignore
                    Some dir
            let hotScriptThresholdMs = envInt64 "BROWSER_HOT_SCRIPT_MS" 250L
            let traceTypeErrorDiag =
                match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_TYPEERROR_DIAG") with
                | null | "" | "0" | "false" | "False" | "FALSE" -> false
                | _ -> true
            let tryReadCurrentNameDiagnostic () =
                try
                    let symbol = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentNameSymbol)
                    if symbol <= 0L || symbol > int64 Int32.MaxValue then
                        None
                    else
                        let symbol32 = int32 symbol
                        let stringBits = Js.Runtime.NameSymbols.stringBits symbol32
                        if stringBits = 0 || stringBits = int32 Js.Value.Tagged.jsUndefined then
                            None
                        else
                            let text =
                                Js.Runtime.Heap.readString
                                    (Js.Runtime.Heap.get().HeapBase + nativeint stringBits)
                            Some(symbol, Js.Runtime.NameSymbols.hash symbol32, text)
                with _ -> None
            let describeTypeErrorProp propHash =
                if propHash = 0L then "<none>"
                else
                    match Js.Runtime.StructuredClone.tryGetPropertyName propHash with
                    | Some name -> name
                    | None ->
                        match tryReadCurrentNameDiagnostic() with
                        | Some(_, currentHash, text) when currentHash = propHash -> text
                        | Some(symbol, currentHash, text) ->
                            sprintf "hash=0x%X current='%s' currentHash=0x%X currentSymbol=%d" (uint64 propHash) text (uint64 currentHash) symbol
                        | None -> sprintf "hash=0x%X" (uint64 propHash)
            let logTypeErrorDiag (scriptIndex: int) (sourceKind: string) (sourceSummary: string) =
                if traceTypeErrorDiag then
                    let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                    let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
                    let propName = describeTypeErrorProp propHash
                    let exceptionValue =
                        try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ExceptionValue)
                        with _ -> 0L
                    let activeScopeId, activeStmtIdx, activeStmtKind =
                        Js.Runtime.ExecutionDiagnostics.getActiveBaselineExecPosition ()
                    let activeFtIdx =
                        try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                        with _ -> -1L
                    let throwFtIdx =
                        try Js.IR.LowCodeGen.getTypeErrorFtIdx()
                        with _ -> -1L
                    eprintfn
                        "[js-typeerror-diag] script#%d kind=%s url=%s count=%d retAddr=0x%X prop='%s' propHash=0x%X reason=%d aux=0x%X exception=0x%X throwCount=%d throwAbort=%d throwFt=%d activeFt=%d activeScope=%d activeStmt=%d activeKind=%s"
                        scriptIndex
                        sourceKind
                        sourceSummary
                        (Js.IR.LowCodeGen.getTypeErrorDiagCountRaw())
                        (uint64 retAddr)
                        propName
                        (uint64 propHash)
                        (Js.IR.LowCodeGen.getTypeErrorReason())
                        (uint64 (Js.IR.LowCodeGen.getTypeErrorAux()))
                        (uint64 exceptionValue)
                        (Js.IR.LowCodeGen.getThrowWithUnwindCount())
                        (Js.IR.LowCodeGen.getThrowWithUnwindTookAbort())
                        throwFtIdx
                        activeFtIdx
                        activeScopeId
                        activeStmtIdx
                        activeStmtKind
            let scriptsStartMs =
                match applyTiming with
                | Some sw -> sw.ElapsedMilliseconds
                | None -> elapsedMs jsApplyStart
            let mutable jsScriptCount = 0
            let mutable jsModuleCount = 0
            let mutable jsChars = 0L
            let mutable jsCompileMs = 0L
            let mutable jsExecMs = 0L
            let mutable jsLazyCompileMs = 0L
            let mutable jsLazyCompileCount = 0L
            let mutable jsModuleTotalMs = 0L
            let mutable jsScriptTotalMs = 0L
            let mutable jsProcessMessagesMs = 0L
            let mutable jsLifecycleMs = 0L
            let runtimeShapeCount () =
                try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
                with _ -> 0L
            let runtimeShapeTransitionCount () =
                try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTransitionCount)
                with _ -> 0L
            let mutable jsShapeDelta = 0L
            let mutable jsShapeCompileDelta = 0L
            let mutable jsShapeExecDelta = 0L
            let mutable jsShapeTransitionDelta = 0L
            for i, (script, isModule, sourceUrl, scriptAttrs) in scripts |> List.indexed do
                let mutable restoreBuiltinPerfEnabled : bool option = None
                let restoreBuiltinPerf () =
                    match restoreBuiltinPerfEnabled with
                    | Some previous ->
                        Js.Runtime.Builtins.setBuiltinPerfCountersEnabled previous
                        restoreBuiltinPerfEnabled <- None
                    | None -> ()
                try
                    setBridgeCurrentScript (Some (i, script, scriptAttrs))
                    Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
                    let sourceKind = if isModule then "module" else "script"
                    let sourceSummary = if String.IsNullOrEmpty sourceUrl then "<inline>" else sourceUrl
                    if traceGlobalNames.Length > 0 then
                        emitJsWindowProbe (sprintf "browse-global-trace script#%d.before" i) (Array.toList traceGlobalNames)
                        if traceGlobalSlots then
                            eprintfn "[browse-global-slot] script#%d.before raw slot inspection disabled; JS-side descriptor probe emitted" i
                    let script =
                        let isKevlarScript = sourceSummary.Contains("ytmainappweb.kevlar", StringComparison.Ordinal)
                        let isPlayerBaseScript =
                            sourceSummary.Contains("/s/player/", StringComparison.Ordinal)
                            || sourceSummary.Contains("player_ias", StringComparison.Ordinal)
                            || sourceSummary.EndsWith("/base.js", StringComparison.Ordinal)
                        let isCustomElementsEs5Adapter =
                            sourceSummary.Contains("custom-elements-es5-adapter", StringComparison.Ordinal)
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_YT_LIFECYCLE_PROBE") = "1"
                               && isKevlarScript then
                                script
                                    .Replace(
                                        "Ib.prototype.processSignal=function(R){if(!_.cH(this,R)){",
                                        "Ib.prototype.processSignal=function(R){try{window.__ytsig=(window.__ytsig||\"\")+\"|\"+R+\":\"+_.cH(this,R)}catch(__ytSigProbeError){}if(!_.cH(this,R)){"
                                    )
                                    .Replace(
                                        "b=_.d$();b.parkOrScheduleJob(function(){U.transition(\"rendering\")},10,\"ci\");",
                                        "b=_.d$();try{window.__ytlife=(window.__ytlife||\"\")+\"|park-render ci=\"+(_.cH?_.cH(b,\"ci\"):\"?\")+\" state=\"+U.state}catch(__ytLifeProbeError){}b.parkOrScheduleJob(function(){try{window.__ytlife=(window.__ytlife||\"\")+\"|run-render state=\"+U.state}catch(__ytLifeProbeError){}U.transition(\"rendering\");try{window.__ytlife=(window.__ytlife||\"\")+\"|ran-render state=\"+U.state}catch(__ytLifeProbeError){}},10,\"ci\");"
                                    )
                                    .Replace(
                                        "b=_.d$();b.parkOrScheduleJob(function(){U.transition(\"rendered\")},10,\"cr\");",
                                        "b=_.d$();try{window.__ytlife=(window.__ytlife||\"\")+\"|park-rendered cr=\"+(_.cH?_.cH(b,\"cr\"):\"?\")+\" state=\"+U.state}catch(__ytLifeProbeError){}b.parkOrScheduleJob(function(){try{window.__ytlife=(window.__ytlife||\"\")+\"|run-rendered state=\"+U.state}catch(__ytLifeProbeError){}U.transition(\"rendered\");try{window.__ytlife=(window.__ytlife||\"\")+\"|ran-rendered state=\"+U.state}catch(__ytLifeProbeError){}},10,\"cr\");"
                                    )
                                    .Replace(
                                        "b=_.d$();b.parkOrScheduleJob(function(){U.transition(\"after-render-deferred\")},10,\"carml\");",
                                        "b=_.d$();try{window.__ytlife=(window.__ytlife||\"\")+\"|park-deferred carml=\"+(_.cH?_.cH(b,\"carml\"):\"?\")+\" state=\"+U.state}catch(__ytLifeProbeError){}b.parkOrScheduleJob(function(){try{window.__ytlife=(window.__ytlife||\"\")+\"|run-deferred state=\"+U.state}catch(__ytLifeProbeError){}U.transition(\"after-render-deferred\");try{window.__ytlife=(window.__ytlife||\"\")+\"|ran-deferred state=\"+U.state}catch(__ytLifeProbeError){}},10,\"carml\");"
                                    )
                                    .Replace(
                                        "(function(){var R=document.querySelector(\"ytd-app\");if(!R)throw Error(\"wk\");mK9();R=new zf({root:R,injector:_.cT()});",
                                        "(function(){try{window.__ytmmstage=\"enter-app-init\"}catch(__ytmmAppProbeError){}var R=document.querySelector(\"ytd-app\");try{window.__ytmmapp=\"query type=\"+(R===void 0?\"undef\":R===null?\"null\":typeof R)+\" ctor=\"+(R&&R.constructor&&R.constructor.name)+\" local=\"+(R&&R.localName)+\" kids=\"+(R&&R.children&&R.children.length)+\" hasTransition=\"+(typeof(R&&R.transition));window.__ytmmstage=\"after-ytd-query\"}catch(__ytmmAppProbeError){}if(!R)throw Error(\"wk\");try{window.__ytmmstage=\"before-app-mK9\"}catch(__ytmmAppProbeError){}mK9();try{window.__ytmmstage=\"after-app-mK9\"}catch(__ytmmAppProbeError){}R=new zf({root:R,injector:_.cT()});try{window.__ytmmapp=(window.__ytmmapp||\"\")+\"|after-new-zf type=\"+(typeof R)+\" hasInstall=\"+(typeof(R&&R.install))+\" hasTransition=\"+(typeof(R&&R.transition));var __ytmmInstall=R.install,__ytmmInstallCount=0;R.install=function(){__ytmmInstallCount++;try{window.__ytmmapp=(window.__ytmmapp||\"\")+\"|install#\"+__ytmmInstallCount+\" argc=\"+arguments.length+\" argType=\"+(arguments[0]===void 0?\"undef\":arguments[0]===null?\"null\":typeof arguments[0])}catch(__ytmmAppInstallProbeError){}return __ytmmInstall.apply(this,arguments)}}catch(__ytmmAppProbeError){}"
                                    )
                                    .Replace(
                                        "R.transition(\"initialized\")})();var Gn$=new _.Yp;",
                                        "try{window.__ytmmstage=\"before-app-transition\"}catch(__ytmmAppProbeError){}R.transition(\"initialized\");try{window.__ytmmstage=\"after-app-transition\"}catch(__ytmmAppProbeError){}})();try{window.__ytmmstage=\"before-Gn\"}catch(__ytmmAppProbeError){}var Gn$=new _.Yp;"
                                    )
                                    .Replace(
                                        "var Gn$=new _.Yp;(function(R){_.iL(\"mm_is\");var U=new WPQ;_.qL1(U);",
                                        "var Gn$=new _.Yp;try{window.__ytmmstage=\"before-mm-iife\"}catch(__ytmmMmProbeError){}(function(R){try{window.__ytmmstage=\"enter-mm-iife\"}catch(__ytmmMmProbeError){}_.iL(\"mm_is\");try{window.__ytmmstage=\"after-mm-iL\"}catch(__ytmmMmProbeError){}var U=new WPQ;try{window.__ytmmstage=\"after-new-WPQ\"}catch(__ytmmMmProbeError){}_.qL1(U);try{window.__ytmmstage=\"after-mm-qL1\"}catch(__ytmmMmProbeError){}"
                                    )
                                    .Replace(
                                        "U.registerInitializationCallback(function(){IhL();_.iL(\"mm_ie\");R==null||R()});",
                                        "U.registerInitializationCallback(function(){try{window.__ytmmstage=\"mm-init-callback-enter\"}catch(__ytmmMmProbeError){}IhL();try{window.__ytmmstage=\"mm-init-after-IhL\"}catch(__ytmmMmProbeError){}_.iL(\"mm_ie\");try{window.__ytmmstage=\"mm-init-after-iL\"}catch(__ytmmMmProbeError){}R==null||R();try{window.__ytmmstage=\"mm-init-after-resolve\"}catch(__ytmmMmProbeError){}});try{window.__ytmminitcb=\"registered\"}catch(__ytmmMmProbeError){}"
                                    )
                                    .Replace(
                                        "_._ModuleManager_initialize=function(R,U){if(!_.Mx){if(!_.rUP)return;_.qL1(_.rUP())}_.Mx.setAllModuleInfoString(R,U)};",
                                        "_._ModuleManager_initialize=function(R,U){try{window.__ytmmstage=\"init-enter\"}catch(__ytmmInitProbeError){}try{if(!_.Mx){if(!_.rUP){try{window.__ytmmstage=\"init-no-rUP\"}catch(__ytmmInitProbeError){}return}try{window.__ytmmstage=\"before-rUP\"}catch(__ytmmInitProbeError){}_.qL1(_.rUP());try{window.__ytmmstage=\"after-qL1\"}catch(__ytmmInitProbeError){}}try{window.__ytmmstage=\"before-setAll\"}catch(__ytmmInitProbeError){}_.Mx.setAllModuleInfoString(R,U);try{window.__ytmmstage=\"after-setAll\"}catch(__ytmmInitProbeError){}}catch(e){try{window.__ytmmstage=\"init-throw\";window.__ytmminitError=(e&&e.message)||String(e)}catch(__ytmmInitProbeError){}throw e}};"
                                    )
                                    .Replace(
                                        "_.h.attached=function(){var R=this;_.d$().processSignal(\"ci\");",
                                        "_.h.attached=function(){var R=this;try{window.__ytattached=(window.__ytattached||\"\")+\"|enter kids=\"+(this.hostElement&&this.hostElement.children&&this.hostElement.children.length);document.body&&document.body.setAttribute(\"data-yt-lifecycle-probe\",\"attached-enter\")}catch(__ytAttachedProbeError){}_.d$().processSignal(\"ci\");try{window.__ytattached=(window.__ytattached||\"\")+\"|after-ci\";document.body&&document.body.setAttribute(\"data-yt-lifecycle-probe\",\"attached-after-ci\")}catch(__ytAttachedProbeError){}"
                                    )
                                    .Replace(
                                        "_.d$().processSignal(\"eor\");_.e(\"kevlar_delay_component_registration\")||_.VB({is:\"ytd-app\"})(rQ);",
                                        "try{window.__ytce=(window.__ytce||\"\")+\"|before-eor\"}catch(__ytCeProbeError){}_.d$().processSignal(\"eor\");try{window.__ytce=(window.__ytce||\"\")+\"|after-eor delay=\"+_.e(\"kevlar_delay_component_registration\")}catch(__ytCeProbeError){}if(!_.e(\"kevlar_delay_component_registration\")){try{_.VB({is:\"ytd-app\"})(rQ);try{var __ytApp=document.querySelector(\"ytd-app\");window.__ytce=(window.__ytce||\"\")+\"|after-define app=\"+!!__ytApp+\" ctor=\"+(typeof customElements.get(\"ytd-app\"))+\" kids=\"+(__ytApp&&__ytApp.children&&__ytApp.children.length)+\" class=\"+(__ytApp&&__ytApp.getAttribute&&__ytApp.getAttribute(\"class\"))}catch(__ytCeProbeError){}}catch(__ytDefineProbeError){try{window.__ytce=(window.__ytce||\"\")+\"|define-throw:\"+((__ytDefineProbeError&&__ytDefineProbeError.message)||__ytDefineProbeError)}catch(__ytCeProbeError){}throw __ytDefineProbeError}};"
                                    )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_YT_MATCH_PROBE") = "1"
                               && isKevlarScript then
                                script
                                    .Replace(
                                        "Wwl.prototype.handleResponse=function(R,U){if(U.input.match(_.iS($vZ))){",
                                        "Wwl.prototype.handleResponse=function(R,U){try{var __ytKeys=U&&Object.keys?Object.keys(U).slice(0,8).join(\",\"):\"\";var __ytMatchPrev=window.__ytmatch||\"\";if(__ytMatchPrev.length<4000)window.__ytmatch=__ytMatchPrev+\"|Wwl ctx=\"+(U===void 0?\"undef\":U===null?\"null\":typeof U)+\" hasInput=\"+!!(U&&Object.prototype.hasOwnProperty.call(U,\"input\"))+\" input=\"+(U&&U.input===void 0?\"undef\":U&&U.input===null?\"null\":typeof(U&&U.input))+\" ctor=\"+(U&&U.constructor&&U.constructor.name)+\" keys=\"+__ytKeys}catch(__ytMatchProbeError){}if(U.input.match(_.iS($vZ))){"
                                    )
                                    .Replace(
                                        "RGL.prototype.processContext=function(R){var U=this;if(R.input.match(_.iS(hJR)))",
                                        "RGL.prototype.processContext=function(R){try{var __ytKeys=R&&Object.keys?Object.keys(R).slice(0,8).join(\",\"):\"\";var __ytMatchPrev=window.__ytmatch||\"\";if(__ytMatchPrev.length<4000)window.__ytmatch=__ytMatchPrev+\"|RGL ctx=\"+(R===void 0?\"undef\":R===null?\"null\":typeof R)+\" hasInput=\"+!!(R&&Object.prototype.hasOwnProperty.call(R,\"input\"))+\" input=\"+(R&&R.input===void 0?\"undef\":R&&R.input===null?\"null\":typeof(R&&R.input))+\" inner=\"+(R&&R.innerTubeRequest===void 0?\"undef\":R&&R.innerTubeRequest===null?\"null\":typeof(R&&R.innerTubeRequest))+\" ctor=\"+(R&&R.constructor&&R.constructor.name)+\" keys=\"+__ytKeys}catch(__ytMatchProbeError){}var U=this;if(R.input.match(_.iS(hJR)))"
                                    )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_YT_ATT_PROBE") = "1"
                               && isKevlarScript then
                                let valueProbe =
                                    """function __ytattVal(v){function s(x){if(x===void 0)return"undef";if(x===null)return"null";var tx=typeof x;if(tx==="string")return"str("+x.length+"):"+x.slice(0,80);if(tx==="number"||tx==="boolean"||tx==="bigint")return tx+":"+String(x);if(tx==="object"){var xk=[];try{xk=Object.keys(x).slice(0,3)}catch(e){}var xp="";try{xp=x.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue||x.privateDoNotAccessOrElseWrappedResourceUrl||""}catch(e){}return"obj:"+(x.constructor&&x.constructor.name)+" keys="+xk.join(",")+" priv="+String(xp).slice(0,80)}return tx+":"+String(x).slice(0,80)}if(v===void 0)return"undef";if(v===null)return"null";var t=typeof v;if(t==="string")return"str("+v.length+"):"+v.slice(0,160);if(t==="number"||t==="boolean"||t==="bigint")return t+":"+String(v);if(t==="function"){var fk=[];try{fk=Object.keys(v).slice(0,8)}catch(e){}return"fn:"+((v&&v.name)||"")+" keys="+fk.join(",")}var keys=[];try{keys=Object.keys(v).slice(0,8)}catch(e){}var priv="";try{priv=v.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue||v.privateDoNotAccessOrElseWrappedResourceUrl||""}catch(e){}var internal="";try{var a=v.internalArrayDoNotAccessOrElseMightBeUndefinedWhoKnows;internal=a?(" arrLen="+a.length+" arr0="+s(a[0])+" arr1="+s(a[1])+" arr2="+s(a[2])+" arr3="+s(a[3])+" arr4="+s(a[4])):""}catch(e){}return t+":ctor="+(v.constructor&&v.constructor.name)+" keys="+keys.join(",")+" priv="+String(priv).slice(0,160)+internal;}"""
                                script
                                    .Replace(
                                        """b0P=function(R){var U=new Eo;if(R.interpreterJavascript){var b=_.lmN(R.interpreterJavascript);b=qZB(b).toString();var Q=new UM1;_.WL(Q,6,b);_.cl(U,UM1,1,Q,e7)}else R.interpreterUrl&&(b=_.S6(R.interpreterUrl),b=_.Vl(b).toString(),Q=new _.tM,_.WL(Q,4,b),_.cl(U,_.tM,2,Q,e7));R.interpreterHash&&_.AM(U,3,R.interpreterHash,e7);R.program&&_.AM(U,4,R.program,e7);R.globalName&&_.AM(U,5,R.globalName,e7);R.clientExperimentsStateBlob&&_.AM(U,7,R.clientExperimentsStateBlob,e7);return U};""",
                                        """b0P=function(R){var U=new Eo;try{""" + valueProbe + """window.__ytatt_b0p="raw iu="+__ytattVal(R&&R.interpreterUrl)+" safeUrl="+__ytattVal(R&&R.interpreterSafeUrl)+" prog="+__ytattVal(R&&R.program)}catch(__ytAttB0pProbeError){try{window.__ytatt_b0p="raw-probe-error:"+((__ytAttB0pProbeError&&__ytAttB0pProbeError.message)||__ytAttB0pProbeError)}catch(e){}}if(R.interpreterJavascript){var b=_.lmN(R.interpreterJavascript);b=qZB(b).toString();var Q=new UM1;_.WL(Q,6,b);_.cl(U,UM1,1,Q,e7)}else R.interpreterUrl&&(b=_.S6(R.interpreterUrl),b=_.Vl(b).toString(),Q=new _.tM,_.WL(Q,4,b),_.cl(U,_.tM,2,Q,e7));R.interpreterHash&&_.AM(U,3,R.interpreterHash,e7);R.program&&_.AM(U,4,R.program,e7);R.globalName&&_.AM(U,5,R.globalName,e7);R.clientExperimentsStateBlob&&_.AM(U,7,R.clientExperimentsStateBlob,e7);try{""" + valueProbe + """window.__ytatt_b0p=(window.__ytatt_b0p||"")+" | out U="+__ytattVal(U)+" outProgram="+__ytattVal(U&&U.program)+" outUrl="+__ytattVal(U&&U.interpreterUrl)+" outSafeUrl="+__ytattVal(U&&U.interpreterSafeUrl)}catch(__ytAttB0pOutProbeError){try{window.__ytatt_b0p=(window.__ytatt_b0p||"")+" | out-probe-error:"+((__ytAttB0pOutProbeError&&__ytAttB0pOutProbeError.message)||__ytAttB0pOutProbeError)}catch(e){}}return U};"""
                                    )
                                    .Replace(
                                        """_.x9=function(R){var U=NII();R=U?U.createScriptURL(R):R;return new _.sS(R)};""",
                                        """_.x9=function(R){var __ytIn=R,U=NII();R=U?U.createScriptURL(R):R;var __ytOut=new _.sS(R);try{""" + valueProbe + """window.__ytx9="in="+__ytattVal(__ytIn)+" policy="+__ytattVal(U)+" outArg="+__ytattVal(R)+" out="+__ytattVal(__ytOut)}catch(__ytX9ProbeError){try{window.__ytx9="probe-error:"+((__ytX9ProbeError&&__ytX9ProbeError.message)||__ytX9ProbeError)}catch(e){}}return __ytOut};"""
                                    )
                                    .Replace(
                                        """_.S6=function(R){return R?(R=R.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue)?_.x9(R):null:null};""",
                                        """_.S6=function(R){var __ytIn=R,__ytRaw=R?R.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue:null,__ytOut=R?(__ytRaw?_.x9(__ytRaw):null):null;try{""" + valueProbe + """window.__yts6="in="+__ytattVal(__ytIn)+" raw="+__ytattVal(__ytRaw)+" out="+__ytattVal(__ytOut)}catch(__ytS6ProbeError){try{window.__yts6="probe-error:"+((__ytS6ProbeError&&__ytS6ProbeError.message)||__ytS6ProbeError)}catch(e){}}return __ytOut};"""
                                    )
                                    .Replace(
                                        """_.Vl=function(R){if(R instanceof _.sS)return R.privateDoNotAccessOrElseWrappedResourceUrl;throw Error("da");};""",
                                        """_.Vl=function(R){if(R instanceof _.sS){var __ytVl=R.privateDoNotAccessOrElseWrappedResourceUrl;try{""" + valueProbe + """window.__ytvl="in="+__ytattVal(R)+" out="+__ytattVal(__ytVl)}catch(__ytVlProbeError){try{window.__ytvl="probe-error:"+((__ytVlProbeError&&__ytVlProbeError.message)||__ytVlProbeError)}catch(e){}}return __ytVl}throw Error("da");};"""
                                    )
                                    .Replace(
                                        """_.DgH=function(R){if(!R)return null;R=_.Ev(R,4);return R===null||R===void 0?null:_.x9(R)};""",
                                        """_.DgH=function(R){try{""" + valueProbe + """window.__ytdgh="in="+__ytattVal(R)+" ev4-before="+__ytattVal(R?_.Ev(R,4):null)}catch(__ytDghProbeError){try{window.__ytdgh="pre-probe-error:"+((__ytDghProbeError&&__ytDghProbeError.message)||__ytDghProbeError)}catch(e){}}if(!R)return null;R=_.Ev(R,4);var __ytDghOut=R===null||R===void 0?null:_.x9(R);try{""" + valueProbe + """window.__ytdgh=(window.__ytdgh||"")+" outField="+__ytattVal(R)+" out="+__ytattVal(__ytDghOut)}catch(__ytDghOutProbeError){try{window.__ytdgh=(window.__ytdgh||"")+" out-probe-error:"+((__ytDghOutProbeError&&__ytDghOutProbeError.message)||__ytDghOutProbeError)}catch(e){}}return __ytDghOut};"""
                                    )
                                    .Replace(
                                        """_.bZ=function(R,U){R.src=_.Vl(U);ICa(R)};""",
                                        """_.bZ=function(R,U){var __ytVl=_.Vl(U);try{""" + valueProbe + """window.__ytbz="el="+__ytattVal(R)+" U="+__ytattVal(U)+" vl="+__ytattVal(__ytVl)}catch(__ytBzProbeError){try{window.__ytbz="probe-error:"+((__ytBzProbeError&&__ytBzProbeError.message)||__ytBzProbeError)}catch(e){}}R.src=__ytVl;ICa(R)};"""
                                    )
                                    .Replace(
                                        """_.WL=function(R,U,b){return _.T2(R,U,QO(b))};""",
                                        """_.WL=function(R,U,b){var __ytRet=_.T2(R,U,QO(b));try{if(U===4){""" + valueProbe + """window.__ytwl="R="+__ytattVal(R)+" U="+__ytattVal(U)+" b="+__ytattVal(b)+" ret="+__ytattVal(__ytRet)}}catch(__ytWlProbeError){try{window.__ytwl="probe-error:"+((__ytWlProbeError&&__ytWlProbeError.message)||__ytWlProbeError)}catch(e){}}return __ytRet};"""
                                    )
                                    .Replace(
                                        """i3l=function(R,U,b,Q,l,O){var a=a===void 0?"trayride":a;b?(R.setState(2),_.HP(_.jl(b),function(){if(window[a])DxI(R,Q,a,l);else{R.setState(3);var f=_.dQ3(b),q=document.getElementById(f);q&&(_.mka(f),q.parentNode.removeChild(q));_.JW(new _.Ax("BL:ULB",b))}},O)):U?(O=_.tK("SCRIPT"),U instanceof _.Nw?_.UV(O,U):O.textContent=U,O.nonce=_.mI(document),document.head.appendChild(O),document.head.removeChild(O),window[a]?DxI(R,Q,a,l):(R.setState(4),_.JW(new _.Ax("BL:ULBJ")))):_.JW(new _.Ax("BL:ULV"))};""",
                                        """i3l=function(R,U,b,Q,l,O){var a=a===void 0?"trayride":a;try{""" + valueProbe + """window.__ytatt_i3l="U="+__ytattVal(U)+" b="+__ytattVal(b)+" Q="+__ytattVal(Q)+" l="+__ytattVal(l)+" O="+__ytattVal(O)}catch(__ytAttI3lProbeError){try{window.__ytatt_i3l="probe-error:"+((__ytAttI3lProbeError&&__ytAttI3lProbeError.message)||__ytAttI3lProbeError)}catch(e){}}b?(R.setState(2),_.HP(_.jl(b),function(){if(window[a])DxI(R,Q,a,l);else{R.setState(3);var f=_.dQ3(b),q=document.getElementById(f);q&&(_.mka(f),q.parentNode.removeChild(q));_.JW(new _.Ax("BL:ULB",b))}},O)):U?(O=_.tK("SCRIPT"),U instanceof _.Nw?_.UV(O,U):O.textContent=U,O.nonce=_.mI(document),document.head.appendChild(O),document.head.removeChild(O),window[a]?DxI(R,Q,a,l):(R.setState(4),_.JW(new _.Ax("BL:ULBJ")))):_.JW(new _.Ax("BL:ULV"))};"""
                                    )
                                    .Replace(
                                        """_.h=JzM.prototype;_.h.initialize=function(R,U,b,Q){this.qSf=Q;if(R.program){var l;Q=(l=R.interpreterUrl)!=null?l:null;if(R.interpreterSafeScript)l=_.lmN(R.interpreterSafeScript);else{var O;l=(O=R.interpreterScript)!=null?O:null}R.interpreterSafeUrl&&(Q=_.S6(R.interpreterSafeUrl).toString());i3l(this,l,Q,R.program,U,b)}else _.JW(Error("Rf"))};""",
                                        """_.h=JzM.prototype;_.h.initialize=function(R,U,b,Q){this.qSf=Q;if(R.program){var l;Q=(l=R.interpreterUrl)!=null?l:null;if(R.interpreterSafeScript)l=_.lmN(R.interpreterSafeScript);else{var O;l=(O=R.interpreterScript)!=null?O:null}R.interpreterSafeUrl&&(Q=_.S6(R.interpreterSafeUrl).toString());try{""" + valueProbe + """window.__ytatt="JzM R="+__ytattVal(R)+" prog="+__ytattVal(R&&R.program)+" iu="+__ytattVal(R&&R.interpreterUrl)+" isafe="+__ytattVal(R&&R.interpreterSafeUrl)+" l="+__ytattVal(l)+" Q="+__ytattVal(Q)+" U="+__ytattVal(U)+" b="+__ytattVal(b)}catch(__ytAttProbeError){try{window.__ytatt="probe-error:"+((__ytAttProbeError&&__ytAttProbeError.message)||__ytAttProbeError)}catch(e){}}i3l(this,l,Q,R.program,U,b)}else _.JW(Error("Rf"))};"""
                                    )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_YT_SRC_PROBE") = "1"
                               && isKevlarScript then
                                script
                                    .Replace(
                                        """kd7=function(R){var U=Pn.createElement(pFF);""",
                                        """kd7=function(R){try{window.__ytsrc="kd7 R="+(R===void 0?"undef":R===null?"null":typeof R+":"+String(R).slice(0,220))+" ready="+Pn.readyState+" pFF="+pFF}catch(__ytSrcProbeError){try{window.__ytsrc="kd7-probe-error:"+((__ytSrcProbeError&&__ytSrcProbeError.message)||__ytSrcProbeError)}catch(e){}}var U=Pn.createElement(pFF);"""
                                    )
                                    .Replace(
                                        """HJ3=function(R,U){var b=U||{};""",
                                        """HJ3=function(R,U){try{window.__ytsrc="HJ3 R="+(R===void 0?"undef":R===null?"null":typeof R+":"+String(R).slice(0,160))+" U="+(U===void 0?"undef":U===null?"null":typeof U+":"+String(U).slice(0,80))}catch(__ytSrcHjProbeError){}var b=U||{};"""
                                    )
                                    .Replace(
                                        """RZh=function(R,U,b){R=dOC(R)||[];""",
                                        """RZh=function(R,U,b){try{window.__ytsrc=(window.__ytsrc||"")+"|RZh R="+(R===void 0?"undef":R===null?"null":typeof R+":"+String(R).slice(0,160))+" h="+(b===void 0?"undef":b===null?"null":typeof b+":"+String(b).slice(0,120))}catch(__ytSrcRzhProbeError){}R=dOC(R)||[];"""
                                    )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_REFLECT_PROBE") = "1"
                               && isKevlarScript then
                                script.Replace(
                                    """function c(n){var A=Object.getPrototypeOf(n);if(typeof n!=="function"||n===x||A!==x)return A;var z=Object.getPrototypeOf(n.prototype);if(z==null||z===Object.prototype)return A;z=z.constructor;return typeof z!=="function"||z===n?A:z}""",
                                    """function c(n){function __ytmmd(v){try{if(v===void 0)return"undef";if(v===null)return"null";var t=typeof v;if(t==="function")return"fn:"+(v.name||"<anon>")+":ownProto="+Object.prototype.hasOwnProperty.call(v,"prototype")+":protoType="+typeof v.prototype;if(t==="object")return"obj:"+(v.constructor&&v.constructor.name||"<noctor>")+":keys="+(Object.keys?Object.keys(v).slice(0,4).join(","):"");return t+":"+String(v)}catch(e){return"desc-error:"+((e&&e.message)||e)}}try{window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | enter "+__ytmmd(n)).slice(-1200);window.__ytmmreflect="enter "+__ytmmd(n)}catch(__ytReflectEntryProbeError){}var A;try{A=Object.getPrototypeOf(n)}catch(__ytReflectGetProtoError){try{window.__ytmmreflect="getProto-throw target="+__ytmmd(n)+" err="+((__ytReflectGetProtoError&&__ytReflectGetProtoError.message)||__ytReflectGetProtoError);window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | "+window.__ytmmreflect).slice(-1200)}catch(e){}throw __ytReflectGetProtoError}try{window.__ytmmreflect="after-getProto target="+__ytmmd(n)+" A="+__ytmmd(A)+" guard="+(typeof n!=="function")+":"+(n===x)+":"+(A!==x);window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | "+window.__ytmmreflect).slice(-1200)}catch(__ytReflectAfterProbeError){}if(typeof n!=="function"||n===x||A!==x)return A;var __ytmmProto;try{__ytmmProto=n.prototype;window.__ytmmreflect="pre-proto target="+__ytmmd(n)+" proto="+__ytmmd(__ytmmProto);window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | "+window.__ytmmreflect).slice(-1200)}catch(__ytReflectProtoReadError){try{window.__ytmmreflect="proto-read-throw target="+__ytmmd(n)+" err="+((__ytReflectProtoReadError&&__ytReflectProtoReadError.message)||__ytReflectProtoReadError);window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | "+window.__ytmmreflect).slice(-1200)}catch(e){}throw __ytReflectProtoReadError}var z;try{z=Object.getPrototypeOf(__ytmmProto)}catch(__ytReflectProtoGetError){try{window.__ytmmreflect="proto-get-throw target="+__ytmmd(n)+" proto="+__ytmmd(__ytmmProto)+" err="+((__ytReflectProtoGetError&&__ytReflectProtoGetError.message)||__ytReflectProtoGetError);window.__ytmmreflectLog=((window.__ytmmreflectLog||"")+" | "+window.__ytmmreflect).slice(-1200)}catch(e){}throw __ytReflectProtoGetError}if(z==null||z===Object.prototype)return A;z=z.constructor;return typeof z!=="function"||z===n?A:z}"""
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_REFLECT_NESTED_GUARD") = "1"
                               && isKevlarScript then
                                script.Replace(
                                    """function c(n){var A=Object.getPrototypeOf(n);if(typeof n!=="function"||n===x||A!==x)return A;var z=Object.getPrototypeOf(n.prototype);if(z==null||z===Object.prototype)return A;z=z.constructor;return typeof z!=="function"||z===n?A:z}""",
                                    """function c(n){var A=Object.getPrototypeOf(n);if(typeof n!=="function")return A;if(n===x)return A;if(A!==x)return A;var z=Object.getPrototypeOf(n.prototype);if(z==null||z===Object.prototype)return A;z=z.constructor;return typeof z!=="function"||z===n?A:z}"""
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_Z41_PROBE") = "1"
                               && isKevlarScript then
                                script.Replace(
                                    """z41=function(R){return function(U,b){U.behaviors=U.behaviors||[];U.behaviors.push(R||(window.Reflect!==void 0&&window.Reflect.getMetadata!==void 0?Reflect.getMetadata("design:type",U,b).prototype:void 0));Object.defineProperty(U,b,{get:function(){return this},
enumerable:!0,configurable:!0})}};""",
                                    """z41=function(R){return function(U,b){U.behaviors=U.behaviors||[];try{var __ytz41Meta=void 0;if(!R&&window.Reflect!==void 0&&window.Reflect.getMetadata!==void 0)__ytz41Meta=Reflect.getMetadata("design:type",U,b);window.__ytz41="R="+(R===void 0?"undef":R===null?"null":typeof R)+" meta="+(__ytz41Meta===void 0?"undef":__ytz41Meta===null?"null":typeof __ytz41Meta)+" b="+String(b)+" Uis="+(U&&U.is)+" Uctor="+(U&&U.constructor&&U.constructor.name)+" Ukeys="+(U&&Object.keys?Object.keys(U).slice(0,8).join(","):"")+" behLen="+(U.behaviors&&U.behaviors.length)}catch(__ytz41ProbeError){try{window.__ytz41="probe-error:"+((__ytz41ProbeError&&__ytz41ProbeError.message)||__ytz41ProbeError)}catch(e){}}U.behaviors.push(R||(window.Reflect!==void 0&&window.Reflect.getMetadata!==void 0?Reflect.getMetadata("design:type",U,b).prototype:void 0));Object.defineProperty(U,b,{get:function(){return this},
enumerable:!0,configurable:!0})}};"""
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_DECORATOR_TRACE") = "1"
                               && isKevlarScript then
                                script.Replace(
                                    """_.k=function(R,U,b,Q){var l=arguments.length,O=l<3?U:Q===null?Q=Object.getOwnPropertyDescriptor(U,b):Q,a;if(Reflect&&typeof Reflect==="object"&&typeof Reflect.decorate==="function")O=Reflect.decorate(R,U,b,Q);else for(var f=R.length-1;f>=0;f--)if(a=R[f])O=(l<3?a(O):l>3?a(U,b,O):a(U,b))||O;l>3&&O&&Object.defineProperty(U,b,O)};""",
                                    """_.k=function(R,U,b,Q){try{if(String(b)==="ytScrollableChipCloudBehavior"){function __ytdm(v){return v===void 0?"undef":v===null?"null":typeof v+":"+(v&&v.name||v&&v.constructor&&v.constructor.name||"")}var __ytBefore=window.Reflect&&Reflect.getMetadata?Reflect.getMetadata("design:type",U,b):void 0;window.__ytdecortrace="k-start len="+(R&&R.length)+" d0="+typeof R[0]+" d1="+typeof R[1]+" before="+__ytdm(__ytBefore);R=Array.prototype.slice.call(R);for(var __ytDecorI=0;__ytDecorI<R.length;__ytDecorI++)(function(__orig,__idx){R[__idx]=function(){try{var __m0=window.Reflect&&Reflect.getMetadata?Reflect.getMetadata("design:type",U,b):void 0;window.__ytdecortrace=(window.__ytdecortrace||"")+"|call"+__idx+" argc="+arguments.length+" same="+(arguments[0]===U)+" key="+String(arguments[1])+" metaBefore="+__ytdm(__m0)}catch(__ytDecorCallProbeError){}var __ret=__orig.apply(this,arguments);try{var __m1=window.Reflect&&Reflect.getMetadata?Reflect.getMetadata("design:type",U,b):void 0;window.__ytdecortrace=(window.__ytdecortrace||"")+"|ret"+__idx+" ret="+typeof __ret+" metaAfter="+__ytdm(__m1)}catch(__ytDecorRetProbeError){}return __ret}})(R[__ytDecorI],__ytDecorI)}}catch(__ytDecorProbeError){try{window.__ytdecortrace="probe-error:"+((__ytDecorProbeError&&__ytDecorProbeError.message)||__ytDecorProbeError)}catch(e){}}var l=arguments.length,O=l<3?U:Q===null?Q=Object.getOwnPropertyDescriptor(U,b):Q,a;if(Reflect&&typeof Reflect==="object"&&typeof Reflect.decorate==="function")O=Reflect.decorate(R,U,b,Q);else for(var f=R.length-1;f>=0;f--)if(a=R[f])O=(l<3?a(O):l>3?a(U,b,O):a(U,b))||O;l>3&&O&&Object.defineProperty(U,b,O)};"""
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_METADATA_TRACE") = "1"
                               && isKevlarScript then
                                script.Replace(
                                    """R.metadata=function(n,A){return function(z,t){if(q(t)){if(!d(z))throw new TypeError;U(z,void 0,!0).set(n,A)}else{if(!I(z))throw new TypeError;t=B(t);U(z,t,!0).set(n,A)}}};""",
                                    """R.metadata=function(n,A){function __ytmd(v){return v===void 0?"undef":v===null?"null":typeof v+":"+(v&&v.name||v&&v.constructor&&v.constructor.name||"")}try{if(n==="design:type"&&(A===void 0||(A&&A.name==="KJ")))window.__ytmetatrace=((window.__ytmetatrace||"")+"|factory A="+__ytmd(A)).slice(-2000)}catch(__ytMetaFactoryProbeError){}return function(z,t){var __ytMetaKey;try{__ytMetaKey=q(t)?"<class>":String(t);if(n==="design:type"&&(__ytMetaKey==="ytScrollableChipCloudBehavior"||A===void 0||(A&&A.name==="KJ")))window.__ytmetatrace=((window.__ytmetatrace||"")+"|call key="+__ytMetaKey+" A="+__ytmd(A)+" targetSame="+(z&&z.constructor&&z.constructor.name)).slice(-2000)}catch(__ytMetaCallProbeError){}if(q(t)){if(!d(z))throw new TypeError;U(z,void 0,!0).set(n,A)}else{if(!I(z))throw new TypeError;t=B(t);U(z,t,!0).set(n,A)}try{if(n==="design:type"&&(__ytMetaKey==="ytScrollableChipCloudBehavior"||A===void 0||(A&&A.name==="KJ"))){var __ytHas=q(t)?Q(n,z,void 0):Q(n,z,t),__ytVal=q(t)?O(n,z,void 0):O(n,z,t);window.__ytmetatrace=((window.__ytmetatrace||"")+"|after key="+__ytMetaKey+" has="+__ytHas+" val="+__ytmd(__ytVal)).slice(-2000)}}catch(__ytMetaAfterProbeError){try{window.__ytmetatrace=((window.__ytmetatrace||"")+"|after-error "+((__ytMetaAfterProbeError&&__ytMetaAfterProbeError.message)||__ytMetaAfterProbeError)).slice(-2000)}catch(e){}}}};"""
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_YT_ATT_PROBE") = "1"
                               && isPlayerBaseScript then
                                let valueProbe =
                                    """function __ytattVal(v){function s(x){if(x===void 0)return"undef";if(x===null)return"null";var tx=typeof x;if(tx==="string")return"str("+x.length+"):"+x.slice(0,80);if(tx==="number"||tx==="boolean"||tx==="bigint")return tx+":"+String(x);if(tx==="object"){var xk=[];try{xk=Object.keys(x).slice(0,3)}catch(e){}var xp="";try{xp=x.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue||x.privateDoNotAccessOrElseWrappedResourceUrl||""}catch(e){}return"obj:"+(x.constructor&&x.constructor.name)+" keys="+xk.join(",")+" priv="+String(xp).slice(0,80)}return tx+":"+String(x).slice(0,80)}if(v===void 0)return"undef";if(v===null)return"null";var t=typeof v;if(t==="string")return"str("+v.length+"):"+v.slice(0,160);if(t==="number"||t==="boolean"||t==="bigint")return t+":"+String(v);if(t==="function"){var fk=[];try{fk=Object.keys(v).slice(0,8)}catch(e){}return"fn:"+((v&&v.name)||"")+" keys="+fk.join(",")}var keys=[];try{keys=Object.keys(v).slice(0,8)}catch(e){}var priv="";try{priv=v.privateDoNotAccessOrElseTrustedResourceUrlWrappedValue||v.privateDoNotAccessOrElseWrappedResourceUrl||""}catch(e){}var internal="";try{var a=v.internalArrayDoNotAccessOrElseMightBeUndefinedWhoKnows;internal=a?(" arrLen="+a.length+" arr0="+s(a[0])+" arr1="+s(a[1])+" arr2="+s(a[2])+" arr3="+s(a[3])+" arr4="+s(a[4])):""}catch(e){}return t+":ctor="+(v.constructor&&v.constructor.name)+" keys="+keys.join(",")+" priv="+String(priv).slice(0,160)+internal;}"""
                                script
                                    .Replace(
                                        """BYX=function(z,D,E,Q,T,k){var G=G===void 0?"trayride":G;""",
                                        """BYX=function(z,D,E,Q,T,k){var G=G===void 0?"trayride":G;try{""" + valueProbe + """window.__ytatt_byx="D="+__ytattVal(D)+" E="+__ytattVal(E)+" Q="+__ytattVal(Q)+" T="+__ytattVal(T)+" k="+__ytattVal(k)}catch(__ytAttByxProbeError){try{window.__ytatt_byx="probe-error:"+((__ytAttByxProbeError&&__ytAttByxProbeError.message)||__ytAttByxProbeError)}catch(e){}}"""
                                    )
                                    .Replace(
                                        """g.u.initialize=function(z,D,E,Q){this.zz=Q;if(z.program){var T;Q=(T=z.interpreterUrl)!=null?T:null;if(z.interpreterSafeScript)T=TKa(z.interpreterSafeScript);else{var k;T=(k=z.interpreterScript)!=null?k:null}z.interpreterSafeUrl&&(Q=gi(z.interpreterSafeUrl).toString());BYX(this,T,Q,z.program,D,E)}else g.cm(Error("BL:CIP"))};""",
                                        """g.u.initialize=function(z,D,E,Q){this.zz=Q;if(z.program){var T;Q=(T=z.interpreterUrl)!=null?T:null;if(z.interpreterSafeScript)T=TKa(z.interpreterSafeScript);else{var k;T=(k=z.interpreterScript)!=null?k:null}z.interpreterSafeUrl&&(Q=gi(z.interpreterSafeUrl).toString());try{""" + valueProbe + """window.__ytatt_base="wG z="+__ytattVal(z)+" prog="+__ytattVal(z&&z.program)+" iu="+__ytattVal(z&&z.interpreterUrl)+" isafe="+__ytattVal(z&&z.interpreterSafeUrl)+" T="+__ytattVal(T)+" Q="+__ytattVal(Q)+" D="+__ytattVal(D)+" E="+__ytattVal(E)}catch(__ytAttBaseProbeError){try{window.__ytatt_base="probe-error:"+((__ytAttBaseProbeError&&__ytAttBaseProbeError.message)||__ytAttBaseProbeError)}catch(e){}}BYX(this,T,Q,z.program,D,E)}else g.cm(Error("BL:CIP"))};"""
                                    )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_DUMP1") = "1"
                               && isCustomElementsEs5Adapter then
                                script.Replace(
                                    "catch(p){throw Error(\"Constructing \".concat(a,\": \").concat(p));}",
                                    "catch(p){try{var __ytThis=this,__ytCtor=__ytThis&&__ytThis.constructor,__ytProto=__ytThis&&Object.getPrototypeOf(__ytThis),__ytOrigProto=b&&Object.getPrototypeOf(b),__ytCtorProto=__ytCtor&&Object.getPrototypeOf(__ytCtor);window.__ytceAdapterErr=\"tag=\"+a+\" raw=\"+(p===void 0?\"undef\":p===null?\"null\":typeof p)+\" ctor=\"+(p&&p.constructor&&p.constructor.name)+\" name=\"+(p&&p.name)+\" msg=\"+(p&&p.message)+\" keys=\"+(p&&Object.keys?Object.keys(p).slice(0,8).join(\",\"):\"\")+\" str=\"+String(p)+\" thisLocal=\"+(__ytThis&&__ytThis.localName)+\" thisCtor=\"+(__ytCtor&&__ytCtor.name)+\" ctorEqOrig=\"+(__ytCtor===b)+\" ctorEqWrap=\"+(__ytCtor===g)+\" ctorFinalize=\"+(typeof(__ytCtor&&__ytCtor.finalize))+\" ctorProtoFinalize=\"+(typeof(__ytCtorProto&&__ytCtorProto.finalize))+\" ctorProtoIs=\"+(__ytCtorProto&&__ytCtorProto.is)+\" init=\"+(typeof(__ytThis&&__ytThis._initializeProperties))+\" protoCtor=\"+(__ytProto&&__ytProto.constructor&&__ytProto.constructor.name)+\" protoCtorEqOrig=\"+(__ytProto&&__ytProto.constructor===b)+\" orig=\"+(b&&b.name)+\" origIs=\"+(b&&b.is)+\" origFinalize=\"+(typeof(b&&b.finalize))+\" origProtoFinalize=\"+(typeof(__ytOrigProto&&__ytOrigProto.finalize))+\" origProtoIs=\"+(__ytOrigProto&&__ytOrigProto.is)+\" origGetProtoEqCtorProto=\"+(__ytOrigProto===__ytCtorProto)+\" origProtoCtor=\"+(b&&b.prototype&&b.prototype.constructor&&b.prototype.constructor.name);window.__ytceAdapterStack=(p&&p.stack)||\"\"}catch(__ytceAdapterProbeError){}throw Error(\"Constructing \".concat(a,\": \").concat(p));}"
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_DUMP1") = "1"
                               && isKevlarScript then
                                script
                                    .Replace(
                                    "_._DumpException=window._DumpException||function(R){throw R;};",
                                    "_._DumpException=window._DumpException||function(R,U){try{window.__ytmmprevstage=window.__ytmmstage;window.__ytmmstage=\"dump-exception\";window.__ytmmdump=(U||\"<no-label>\")+\":\"+((R&&R.name)||typeof R)+\":\"+((R&&R.message)||String(R));window.__ytmmdumpStack=(R&&R.stack)||\"\"}catch(__ytmmDumpProbeError){}throw R;};"
                                )
                                    .Replace(
                                    "try{\n_._F_toggles_initialize",
                                    "try{\nwindow.__ytmmstage=\"dump1-enter\";\n_._F_toggles_initialize"
                                )
                                    .Replace(
                                    "Polymer.GestureEventListeners=h_D;",
                                    "window.__ytmmstage=\"pre-polymer-gestures\";Polymer.GestureEventListeners=h_D;"
                                )
                                    .Replace(
                                    "customElements.define(xQ.is,xQ);Polymer.DomRepeat=xQ;",
                                    "window.__ytmmstage=\"before-dom-repeat-define\";customElements.define(xQ.is,xQ);Polymer.DomRepeat=xQ;window.__ytmmstage=\"after-dom-repeat-define\";"
                                )
                                    .Replace(
                                    "var Z$F=function(R){for(;R;){var U=Object.getOwnPropertyDescriptor(R,\"observedAttributes\");",
                                    "window.__ytmmstage=\"before-ZF-define\";var Z$F=function(R){window.__ytmmstage=\"enter-ZF\";window.__ytmmzf=\"\";for(;R;){window.__ytmmstage=\"ZF-loop\";window.__ytmmzf=window.__ytmmzf+\"|loop=\"+(R&&R.name||\"<anon>\")+\"/self=\"+(R.prototype&&R.prototype.constructor&&R.prototype.constructor.name||\"<none>\");var U=Object.getOwnPropertyDescriptor(R,\"observedAttributes\");"
                                )
                                    .Replace(
                                    "R=Object.getPrototypeOf(R.prototype).constructor}return function(){return[]}};",
                                    "window.__ytmmstage=\"ZF-before-proto\";var __ytproto=Object.getPrototypeOf(R.prototype);window.__ytmmzf=window.__ytmmzf+\"|proto=\"+(R&&R.name||\"<anon>\")+\"/super=\"+(__ytproto===null?\"null\":typeof __ytproto+\":\"+((__ytproto.constructor&&__ytproto.constructor.name)||\"<none>\"));R=__ytproto.constructor;window.__ytmmstage=\"ZF-after-proto\"}window.__ytmmstage=\"ZF-default\";return function(){return[]}};window.__ytmmstage=\"after-ZF-define\";"
                                )
                                    .Replace(
                                    "window.ShadyCSS.ApplyShim=z_R;var pHH;pHH=window.ShadyCSS;_.Bu=Om(function(R){R=h_D(AEI(R));var U=tw9?R:nBQ(R),b=Z$F(U),Q={x:\"pan-x\",y:\"pan-y\",none:\"none\",all:\"auto\"};",
                                    "window.ShadyCSS.ApplyShim=z_R;window.__ytmmstage=\"before-Bu-define\";var pHH;pHH=window.ShadyCSS;_.Bu=Om(function(R){window.__ytmmstage=\"enter-Bu\";R=h_D(AEI(R));window.__ytmmstage=\"Bu-before-ZF\";var U=tw9?R:nBQ(R),b=Z$F(U),Q={x:\"pan-x\",y:\"pan-y\",none:\"none\",all:\"auto\"};window.__ytmmstage=\"Bu-after-ZF\";"
                                )
                                    .Replace(
                                    "R.prototype.is=\"\";return R});Polymer.FlattenedNodesObserver=dTD;",
                                    "R.prototype.is=\"\";window.__ytmmstage=\"Bu-before-return\";return R});window.__ytmmstage=\"after-Bu-define\";Polymer.FlattenedNodesObserver=dTD;"
                                )
                                    .Replace(
                                    "R.prototype.create=function(l,O){l=document.createElement(l);if(O)if(l.setProperties)l.setProperties(O);else for(var a in O)l[a]=O[a];return l};",
                                    "R.prototype.create=function(l,O){var __ytTag=l,__ytOpts=O;try{window.__ytmmcreate=\"enter tag=\"+__ytTag+\" opts=\"+(__ytOpts?Object.keys(__ytOpts).join(\",\"):\"<none>\")+\" ceGet=\"+(typeof customElements.get===\"function\"&&customElements.get(__ytTag)?\"yes\":\"no\")}catch(__ytmmCreateProbeError){}try{window.__ytmmcreate=\"before-create tag=\"+__ytTag;l=document.createElement(l);try{window.__ytmmcreate=\"after-create tag=\"+__ytTag+\" obj=\"+(l===void 0?\"undef\":l===null?\"null\":typeof l)+\" ctor=\"+(l&&l.constructor&&l.constructor.name)+\" local=\"+(l&&l.localName)+\" setProps=\"+(typeof(l&&l.setProperties))}catch(__ytmmCreateAfterProbeError){}if(__ytOpts)if(l.setProperties){try{window.__ytmmcreate=\"before-setProperties tag=\"+__ytTag}catch(__ytmmCreateSetProbeError){}l.setProperties(__ytOpts);try{window.__ytmmcreate=\"after-setProperties tag=\"+__ytTag+\" type=\"+(l&&l.type)+\" key=\"+(l&&l.key)+\" valueType=\"+(typeof(l&&l.value))}catch(__ytmmCreateSetAfterProbeError){}}else for(var a in __ytOpts){try{window.__ytmmcreate=\"assign tag=\"+__ytTag+\" prop=\"+a}catch(__ytmmCreateAssignProbeError){}l[a]=__ytOpts[a]}return l}catch(e){try{window.__ytmmcreate=\"throw tag=\"+__ytTag+\" err=\"+((e&&e.name)||typeof e)+\":\"+((e&&e.message)||String(e));window.__ytmmcreateStack=(e&&e.stack)||\"\"}catch(__ytmmCreateThrowProbeError){}throw e}};"
                                )
                                    .Replace(
                                    "Polymer.GenerateClassFromInfo=VwW;_.s4=function(R){var U=typeof R===\"function\"?R:_.s4.Class(R);R._legacyForceObservedAttributes&&(U.prototype._legacyForceObservedAttributes=R._legacyForceObservedAttributes);customElements.define(U.is,U);return U};",
                                    "Polymer.GenerateClassFromInfo=VwW;_.s4=function(R){try{window.__ytmmdefine=\"enter info=\"+(R&&R.is)+\" fn=\"+(typeof R)}catch(__ytmmDefineEnterProbeError){}var U=typeof R===\"function\"?R:_.s4.Class(R);R._legacyForceObservedAttributes&&(U.prototype._legacyForceObservedAttributes=R._legacyForceObservedAttributes);try{var __ytDefProto=U&&Object.getPrototypeOf(U),__ytDefProto2=__ytDefProto&&Object.getPrototypeOf(__ytDefProto);window.__ytmmdefine=\"before name=\"+(U&&U.is)+\" ctor=\"+(U&&U.name)+\" proto=\"+(U&&U.prototype&&U.prototype.constructor&&U.prototype.constructor.name)+\" setProps=\"+(typeof(U&&U.prototype&&U.prototype.setProperties))+\" finalize=\"+(typeof(U&&U.finalize))+\" ownFinalize=\"+(!!(U&&Object.prototype.hasOwnProperty.call(U,\"finalize\")))+\" ctorProtoFinalize=\"+(typeof(__ytDefProto&&__ytDefProto.finalize))+\" ctorProtoIs=\"+(__ytDefProto&&__ytDefProto.is)+\" ctorProto2Finalize=\"+(typeof(__ytDefProto2&&__ytDefProto2.finalize));if(U&&U.is===\"iron-meta\")window.__ytmmdefineIron=window.__ytmmdefine}catch(__ytmmDefineBeforeProbeError){}customElements.define(U.is,U);try{window.__ytmmdefine=\"after name=\"+(U&&U.is)+\" getEq=\"+(typeof customElements.get===\"function\"&&customElements.get(U.is)===U)+\" finalize=\"+(typeof(U&&U.finalize));if(U&&U.is===\"iron-meta\")window.__ytmmdefineIron=window.__ytmmdefineIron+\" | \"+window.__ytmmdefine}catch(__ytmmDefineAfterProbeError){}return U};"
                                )
                                    .Replace(
                                    "Polymer.RenderStatus={beforeNextRender:_.LP3,afterNextRender:_.em,flush:function(){for(;WPH.length||GlB.length;)zF$(WPH),zF$(GlB);AJ$=!1}};Polymer.LegacyElementMixin=_.Bu;",
                                    "Polymer.RenderStatus={beforeNextRender:_.LP3,afterNextRender:_.em,flush:function(){for(;WPH.length||GlB.length;)zF$(WPH),zF$(GlB);AJ$=!1}};window.__ytmmstage=\"before-legacy-mixin\";Polymer.LegacyElementMixin=_.Bu;window.__ytmmstage=\"after-legacy-mixin\";"
                                )
                                    .Replace(
                                    "var XHd=XHd||{id:\"third_party/javascript/node_modules/reflect_decorators/Reflect.closure.js\"},H$h;(function(R){function U(n,A,z){",
                                    "window.__ytmmstage=\"before-reflect\";var XHd=XHd||{id:\"third_party/javascript/node_modules/reflect_decorators/Reflect.closure.js\"},H$h;(function(R){window.__ytmmstage=\"enter-reflect\";function U(n,A,z){"
                                )
                                    .Replace(
                                    "function c(n){var A=Object.getPrototypeOf(n);if(typeof n!==\"function\"||n===x||A!==x)return A;var z=Object.getPrototypeOf(n.prototype);if(z==null||z===Object.prototype)return A;z=z.constructor;return typeof z!==\"function\"||z===n?A:z}",
                                    "function c(n){window.__ytmmstage=\"enter-reflect-c\";try{window.__ytmmreflect=\"enter type=\"+(typeof n)+\" null=\"+(n===null)+\" undef=\"+(n===void 0)+\" name=\"+(n&&n.name)+\" ctor=\"+(n&&n.constructor&&n.constructor.name)+\" hasOwnProto=\"+(!!(n&&Object.prototype.hasOwnProperty.call(n,\"prototype\")))+\" protoType=\"+(typeof(n&&n.prototype))}catch(__ytmmReflectProbeError){}var A=Object.getPrototypeOf(n);try{window.__ytmmreflect=window.__ytmmreflect+\" A=\"+(A===null?\"null\":typeof A+\":\"+((A&&A.name)||(A&&A.constructor&&A.constructor.name)||\"<anon>\"))}catch(__ytmmReflectProbeError){}if(typeof n!==\"function\"||n===x||A!==x)return A;window.__ytmmstage=\"reflect-c-before-proto\";var z=Object.getPrototypeOf(n.prototype);if(z==null||z===Object.prototype)return A;window.__ytmmstage=\"reflect-c-before-constructor\";z=z.constructor;window.__ytmmstage=\"reflect-c-after-constructor\";return typeof z!==\"function\"||z===n?A:z}"
                                )
                                    .Replace(
                                    "for(t=n.length-1;t>=0;--t)(0,n[t])(A,z)}else{",
                                    "for(t=n.length-1;t>=0;--t){try{if(z===\"ytScrollableChipCloudBehavior\")window.__ytmmdecorate=\"before idx=\"+t+\" dtype=\"+(typeof n[t])+\" meta=\"+(typeof R.getMetadata===\"function\"?(R.getMetadata(\"design:type\",A,z)===void 0?\"undef\":\"set\"):\"no-get\")}catch(__ytmmDecorateProbeError){}(0,n[t])(A,z);try{if(z===\"ytScrollableChipCloudBehavior\"){var __ytmmDecorMeta=typeof R.getMetadata===\"function\"?R.getMetadata(\"design:type\",A,z):void 0;window.__ytmmdecorate=\"after idx=\"+t+\" meta=\"+(__ytmmDecorMeta===void 0?\"undef\":typeof __ytmmDecorMeta+\":\"+((__ytmmDecorMeta&&__ytmmDecorMeta.name)||(__ytmmDecorMeta&&__ytmmDecorMeta.constructor&&__ytmmDecorMeta.constructor.name)||\"<anon>\"))}}catch(__ytmmDecorateAfterProbeError){}}}else{"
                                )
                                    .Replace(
                                    "R.metadata=function(n,A){return function(z,t){if(q(t)){if(!d(z))throw new TypeError;U(z,void 0,!0).set(n,A)}else{if(!I(z))throw new TypeError;t=B(t);U(z,t,!0).set(n,A)}}};",
                                    "R.metadata=function(n,A){return function(z,t){try{if(t===\"ytScrollableChipCloudBehavior\")window.__ytmmmeta=\"enter name=\"+n+\" val=\"+(A===void 0?\"undef\":typeof A+\":\"+((A&&A.name)||(A&&A.constructor&&A.constructor.name)||\"<anon>\"))+\" target=\"+(z&&z.constructor&&z.constructor.name)}catch(__ytmmMetaProbeError){}if(q(t)){if(!d(z))throw new TypeError;U(z,void 0,!0).set(n,A)}else{if(!I(z))throw new TypeError;t=B(t);U(z,t,!0).set(n,A);try{if(t===\"ytScrollableChipCloudBehavior\"){var __ytmmOwn=Q(n,z,t),__ytmmGot=O(n,z,t)===A,__ytmmPropMap=U(z,t,!1);window.__ytmmmeta=\"set name=\"+n+\" val=\"+(A===void 0?\"undef\":typeof A+\":\"+((A&&A.name)||(A&&A.constructor&&A.constructor.name)||\"<anon>\"))+\" own=\"+__ytmmOwn+\" got=\"+__ytmmGot+\" mapOwn0=\"+(!!(__ytmmPropMap&&Object.prototype.hasOwnProperty.call(__ytmmPropMap,\"0\")))+\" mapCtor=\"+(__ytmmPropMap&&__ytmmPropMap.constructor&&__ytmmPropMap.constructor.name)+\" hasEq=\"+!!(__ytmmPropMap&&__ytmmPropMap.has===Map.prototype.has)+\" getEq=\"+!!(__ytmmPropMap&&__ytmmPropMap.get===Map.prototype.get)+\" size=\"+(__ytmmPropMap&&__ytmmPropMap.size)}}catch(__ytmmMetaSetProbeError){}}}};"
                                )
                                    .Replace(
                                    "})(H$h||(H$h={}));var MIP=self;",
                                    "})(H$h||(H$h={}));window.__ytmmstage=\"after-reflect\";var MIP=self;"
                                )
                                    .Replace(
                                    "U.behaviors.push(R||(window.Reflect!==void 0&&window.Reflect.getMetadata!==void 0?Reflect.getMetadata(\"design:type\",U,b).prototype:void 0));Object.defineProperty(U,b,{get:function(){return this},",
                                    "var __ytmmdesign=R;if(!__ytmmdesign&&window.Reflect!==void 0&&window.Reflect.getMetadata!==void 0){__ytmmdesign=Reflect.getMetadata(\"design:type\",U,b);try{window.__ytmmdecor=\"ANH key=\"+b+\" target=\"+(U&&U.constructor&&U.constructor.name)+\" meta=\"+(__ytmmdesign===void 0?\"undef\":typeof __ytmmdesign+\":\"+((__ytmmdesign&&__ytmmdesign.name)||(__ytmmdesign&&__ytmmdesign.constructor&&__ytmmdesign.constructor.name)||\"<anon>\"))+\" own=\"+(!!(U&&Object.prototype.hasOwnProperty.call(U,b)))}catch(__ytmmDecorProbeError){}}U.behaviors.push(R||__ytmmdesign.prototype);Object.defineProperty(U,b,{get:function(){return this},"
                                )
                                    .Replace(
                                    "_.YD],I$d=[0,_.H0,function(){return dr9},\n_.Nk,14,_.Rm];_.k6(_.ny,_.MJ);",
                                    "_.YD],I$d=[0,_.H0,function(){return dr9},\n_.Nk,14,_.Rm];window.__ytmmstage=\"before-ny-inherits\";_.k6(_.ny,_.MJ);"
                                )
                                    .Replace(
                                    "var XTx={};_.k1=null;",
                                    "window.__ytmmstage=\"pre-d3-block\";var XTx={};_.k1=null;"
                                )
                                    .Replace(
                                    "function aZ(L){for(var G=L.length/6|0,",
                                    "function aZ(L){try{window.__ytmmazCount=(window.__ytmmazCount||0)+1;if(L===void 0)window.__ytmmaz=\"undef#\"+window.__ytmmazCount+\"@\"+(window.__ytmmstage||\"\");else if(typeof L!==\"string\")window.__ytmmaz=(typeof L)+\"#\"+window.__ytmmazCount+\"@\"+(window.__ytmmstage||\"\")+\":\"+String(L)}catch(__ytmmazProbeError){}for(var G=L.length/6|0,"
                                )
                                    .Replace(
                                    "function T(k,r){if(!K.isRegExp(k))throw new TypeError(\"Type RegExp expected\");",
                                    "function T(k,r){try{var __ytxreTag=(typeof Ma===\"undefined\"?\"<no-Ma>\":Ma.call(k));window.__ytmmxre=\"T tag=\"+__ytxreTag+\" type=\"+(typeof k)+\" ctor=\"+(k&&k.constructor&&k.constructor.name)+\" source=\"+(k&&k.source)+\" str=\"+String(k)+\" stage=\"+(window.__ytmmstage||\"\")}catch(__ytxreProbeError){window.__ytmmxre=\"probe-error:\"+(__ytxreProbeError&&__ytxreProbeError.message)}if(!K.isRegExp(k)){try{window.__ytmmxreReject=window.__ytmmxre}catch(__ytxreRejectProbeError){}}if(!K.isRegExp(k))throw new TypeError(\"Type RegExp expected\");"
                                )
                                    .Replace(
                                    "function Pw(L){return jFc(L[L.length-1])}",
                                    "function Pw(L){try{var __ytpwLen=L&&L.length,__ytpwLast=__ytpwLen?L[__ytpwLen-1]:void 0;window.__ytmmpw=\"len=\"+__ytpwLen+\" last=\"+(typeof __ytpwLast)+\" lastLen=\"+(__ytpwLast&&__ytpwLast.length)}catch(__ytmmpwProbeError){}return jFc(L[L.length-1])}"
                                )
                                    .Replace(
                                    "function Ql(L){return function(G){var m=G.length,",
                                    "function Ql(L){return function(G){try{window.__ytmmql=\"type=\"+(typeof G)+\" len=\"+(G&&G.length)}catch(__ytmmqlProbeError){}var m=G.length,"
                                )
                                    .Replace(
                                    "for(QC=0;QC<m;++QC){var dH=Cu(G[QC]);",
                                    "for(QC=0;QC<m;++QC){try{window.__ytmmql=\"idx=\"+QC+\" len=\"+m+\" val=\"+G[QC]}catch(__ytmmqlLoopProbeError){}var dH=Cu(G[QC]);try{window.__ytmmql=\"idx=\"+QC+\" color=\"+(typeof dH)+\" val=\"+G[QC]}catch(__ytmmqlColorProbeError){}"
                                )
                                    .Replace(
                                    "var P3=Wz(G);T_.gamma=m;return T_}(1),jFc=Ql(function(G){var m=G.length-1;",
                                    "var P3=Wz(G);T_.gamma=m;return T_}(1);window.__ytmmstage=\"d3-after-aFS\";var jFc=Ql(function(G){var m=G.length-1;"
                                )
                                    .Replace(
                                    "var jFc=Ql(function(G){var m=G.length-1;",
                                    "var jFc=Ql(function(G){try{window.__ytmmjfc=\"type=\"+(typeof G)+\" len=\"+(G&&G.length)}catch(__ytmmjfcProbeError){}var m=G.length-1;"
                                )
                                    .Replace(
                                    "function VO(L){var G;L=(L+\"\").trim().toLowerCase();return(G=z2c.exec(L))?",
                                    "function VO(L){try{window.__ytmmvo=\"enter \"+(typeof L)+\":\"+L}catch(__ytmmvoEnterProbeError){}var G;L=(L+\"\").trim().toLowerCase();try{window.__ytmmvo=\"trim \"+L}catch(__ytmmvoTrimProbeError){}return(G=z2c.exec(L))?"
                                )
                                    .Replace(
                                    "function aB(L){L instanceof af||(L=VO(L));if(!L)return new ZC;L=L.rgb();return new ZC(L.r,L.g,L.b,L.opacity)}",
                                    "function aB(L){try{window.__ytmmab=\"enter \"+(typeof L)+\":\"+L}catch(__ytmmabEnterProbeError){}L instanceof af||(L=VO(L));try{window.__ytmmab=\"afterVO \"+(typeof L)+\" rgb=\"+(L&&typeof L.rgb)}catch(__ytmmabVoProbeError){}if(!L)return new ZC;L=L.rgb();try{window.__ytmmab=\"afterRgb \"+(typeof L)}catch(__ytmmabRgbProbeError){}return new ZC(L.r,L.g,L.b,L.opacity)}"
                                )
                                    .Replace(
                                    "function Cu(L,G,m,T_){return arguments.length===1?aB(L):new ZC(L,G,m,T_==null?1:T_)}",
                                    "function Cu(L,G,m,T_){try{window.__ytmmcu=\"argc=\"+arguments.length+\" first=\"+(typeof L)+\":\"+L}catch(__ytmmcuProbeError){}return arguments.length===1?aB(L):new ZC(L,G,m,T_==null?1:T_)}"
                                )
                                    .Replace(
                                    "G[(P3+1)%m],G[(P3+2)%m])}});\nvar jNI=",
                                    "G[(P3+1)%m],G[(P3+2)%m])}});window.__ytmmstage=\"d3-after-ql\";\nvar jNI="
                                )
                                    .Replace(
                                    "Rv(N$);Rv(gN);xm(N$);xm(gN);jZ(N$);var y9B=jZ(gN),",
                                    "window.__ytmmstage=\"d3-before-rv\";Rv(N$);Rv(gN);xm(N$);xm(gN);jZ(N$);window.__ytmmstage=\"d3-after-rv\";var y9B=jZ(gN),"
                                )
                                    .Replace(
                                    "var CsM=Array(3).concat(",
                                    "window.__ytmmstage=\"d3-before-color-arrays\";window.__ytmmstage=\"d3-color-CsM\";var CsM=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(CsM);var wud=Array(3).concat(",
                                    "Pw(CsM);window.__ytmmstage=\"d3-color-wud\";var wud=Array(3).concat("
                                )
                                    .Replace(
                                    ").map(aZ);Pw(CsM);",
                                    ").map(aZ);window.__ytmmstage=\"d3-Pw-CsM\";Pw(CsM);"
                                )
                                    .Replace(
                                    "Pw(wud);var sFc=Array(3).concat(",
                                    "Pw(wud);window.__ytmmstage=\"d3-color-sFc\";var sFc=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(sFc);var xcG=Array(3).concat(",
                                    "Pw(sFc);window.__ytmmstage=\"d3-color-xcG\";var xcG=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(xcG);var ynt=Array(3).concat(",
                                    "Pw(xcG);window.__ytmmstage=\"d3-color-ynt\";var ynt=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(ynt);var eGd=Array(3).concat(",
                                    "Pw(ynt);window.__ytmmstage=\"d3-color-eGd\";var eGd=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(eGd);var VvN=Array(3).concat(",
                                    "Pw(eGd);window.__ytmmstage=\"d3-color-VvN\";var VvN=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(VvN);var K1y=Array(3).concat(",
                                    "Pw(VvN);window.__ytmmstage=\"d3-color-K1y\";var K1y=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(K1y);var n1l=Array(3).concat(",
                                    "Pw(K1y);window.__ytmmstage=\"d3-color-n1l\";var n1l=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(n1l);var Ztl=Array(3).concat(",
                                    "Pw(n1l);window.__ytmmstage=\"d3-color-Ztl\";var Ztl=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(Ztl);var DcR=Array(3).concat(",
                                    "Pw(Ztl);window.__ytmmstage=\"d3-color-DcR\";var DcR=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(DcR);var itd=Array(3).concat(",
                                    "Pw(DcR);window.__ytmmstage=\"d3-color-itd\";var itd=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(itd);var JnI=Array(3).concat(",
                                    "Pw(itd);window.__ytmmstage=\"d3-color-JnI\";var JnI=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(JnI);var Psc=Array(3).concat(",
                                    "Pw(JnI);window.__ytmmstage=\"d3-color-Psc\";var Psc=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(Psc);var E1l=Array(3).concat(",
                                    "Pw(Psc);window.__ytmmstage=\"d3-color-E1l\";var E1l=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(E1l);var tv6=Array(3).concat(",
                                    "Pw(E1l);window.__ytmmstage=\"d3-color-tv6\";var tv6=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(tv6);var Anl=Array(3).concat(",
                                    "Pw(tv6);window.__ytmmstage=\"d3-color-Anl\";var Anl=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(Anl);var zGl=Array(3).concat(",
                                    "Pw(Anl);window.__ytmmstage=\"d3-color-zGl\";var zGl=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(zGl);var W16=Array(3).concat(",
                                    "Pw(zGl);window.__ytmmstage=\"d3-color-W16\";var W16=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(W16);var G0l=Array(3).concat(",
                                    "Pw(W16);window.__ytmmstage=\"d3-color-G0l\";var G0l=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(G0l);var g1R=Array(3).concat(",
                                    "Pw(G0l);window.__ytmmstage=\"d3-color-g1R\";var g1R=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(g1R);var pul=Array(3).concat(",
                                    "Pw(g1R);window.__ytmmstage=\"d3-color-pul\";var pul=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(pul);var L1G=Array(3).concat(",
                                    "Pw(pul);window.__ytmmstage=\"d3-color-L1G\";var L1G=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(L1G);var YmM=Array(3).concat(",
                                    "Pw(L1G);window.__ytmmstage=\"d3-color-YmM\";var YmM=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(YmM);var v1I=Array(3).concat(",
                                    "Pw(YmM);window.__ytmmstage=\"d3-color-v1I\";var v1I=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(v1I);var k0l=Array(3).concat(",
                                    "Pw(v1I);window.__ytmmstage=\"d3-color-k0l\";var k0l=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(k0l);var Xul=Array(3).concat(",
                                    "Pw(k0l);window.__ytmmstage=\"d3-color-Xul\";var Xul=Array(3).concat("
                                )
                                    .Replace(
                                    "Pw(Xul);y9B(",
                                    "Pw(Xul);window.__ytmmstage=\"d3-after-Xul\";y9B("
                                )
                                    .Replace(
                                    "CaN.prototype={point:function(G,m){",
                                    "window.__ytmmstage=\"d3-after-color-arrays\";CaN.prototype={point:function(G,m){"
                                )
                                    .Replace(
                                    "var hA=[],$n=window.Proxy",
                                    "window.__ytmmstage=\"pre-rrweb-serializers\";var hA=[],$n=window.Proxy"
                                )
                                    .Replace(
                                    "var Xba;var N83=/\\bclass\\b/.test(function(){}.toString())",
                                    "window.__ytmmstage=\"pre-polymer-registry\";var Xba;var N83=/\\bclass\\b/.test(function(){}.toString())"
                                )
                                    .Replace(
                                    "Us[T8]=[aZD,_.BT(hZN)];",
                                    "window.__ytmmstage=\"pre-late-tokens\";Us[T8]=[aZD,_.BT(hZN)];"
                                )
                                    .Replace(
                                    "(function(){var R=document.querySelector(\"ytd-app\");",
                                    "window.__ytmmstage=\"before-app-init\";(function(){window.__ytmmstage=\"enter-app-init\";var R=document.querySelector(\"ytd-app\");try{window.__ytmmapp=\"query type=\"+(R===void 0?\"undef\":R===null?\"null\":typeof R)+\" ctor=\"+(R&&R.constructor&&R.constructor.name)+\" local=\"+(R&&R.localName)+\" hasTransition=\"+(typeof(R&&R.transition))}catch(__ytmmAppProbeError){}window.__ytmmstage=\"after-ytd-query\";"
                                )
                                    .Replace(
                                    "if(!R)throw Error(\"wk\");n9d();R=new mv({root:R,injector:_.yv()});R.install(wHE);var U={};",
                                    "if(!R)throw Error(\"wk\");window.__ytmmstage=\"before-app-n9d\";n9d();window.__ytmmstage=\"after-app-n9d\";R=new mv({root:R,injector:_.yv()});try{window.__ytmmapp=(window.__ytmmapp||\"\")+\"|after-new-mv type=\"+(typeof R)+\" hasInstall=\"+(typeof(R&&R.install))+\" hasTransition=\"+(typeof(R&&R.transition));var __ytmmInstall=R.install,__ytmmInstallCount=0;R.install=function(){__ytmmInstallCount++;try{window.__ytmmapp=(window.__ytmmapp||\"\")+\"|install#\"+__ytmmInstallCount+\" argc=\"+arguments.length+\" argType=\"+(arguments[0]===void 0?\"undef\":arguments[0]===null?\"null\":typeof arguments[0])}catch(__ytmmAppInstallProbeError){}return __ytmmInstall.apply(this,arguments)}}catch(__ytmmAppProbeError){}window.__ytmmstage=\"after-app-new-mv\";R.install(wHE);window.__ytmmstage=\"after-app-install-wHE\";var U={};"
                                )
                                    .Replace(
                                    "R.transition(\"initialized\")})();var Gn$=new _.Yp;",
                                    "window.__ytmmstage=\"before-app-transition\";R.transition(\"initialized\");window.__ytmmstage=\"after-app-transition\";})();window.__ytmmstage=\"before-Gn\";var Gn$=new _.Yp;"
                                )
                                    .Replace(
                                    "var Gn$=new _.Yp;(function(R){_.iL(\"mm_is\");var U=new WPQ;_.qL1(U);",
                                    "var Gn$=new _.Yp;window.__ytmmstage=\"before-mm-iife\";(function(R){window.__ytmmstage=\"enter-mm-iife\";_.iL(\"mm_is\");window.__ytmmstage=\"after-mm-iL\";var U=new WPQ;window.__ytmmstage=\"after-new-WPQ\";_.qL1(U);window.__ytmmstage=\"after-mm-qL1\";"
                                )
                                    .Replace(
                                    "_.rUP=function(){return new RF};var zFF=[5E3,2E4],WPQ=function(){this.JSC$10987_loader_=null;this.JSC$12014_moduleInfoMap_=nmh?new Map:Object.create(null);this.loadingModules_=Object.create(null);this.activeLoads_=0;this.JSC$12014_queue_=[];this.JSC$12014_extraEdges_=Object.create(null);this.JSC$12014_currentlyLoadingModule_=this.getModuleInfo(\"{base}\")};",
                                    "_.rUP=function(){return new RF};var zFF=[5E3,2E4],WPQ=function(){try{window.__ytmmwpq=\"ctor-enter this=\"+(typeof this)+\" protoHas=\"+(!!(WPQ&&WPQ.prototype&&WPQ.prototype.getModuleInfo))+\" ownGet=\"+Object.prototype.hasOwnProperty.call(this,\"getModuleInfo\")}catch(__ytmmwpqProbeError){window.__ytmmwpq=\"ctor-probe-error:\"+(__ytmmwpqProbeError&&__ytmmwpqProbeError.message)}this.JSC$10987_loader_=null;try{window.__ytmmwpq=\"after-loader hasLoader=\"+Object.prototype.hasOwnProperty.call(this,\"JSC$10987_loader_\")}catch(__ytmmwpqProbeError){}this.JSC$12014_moduleInfoMap_=nmh?new Map:Object.create(null);try{window.__ytmmwpq=\"after-map nmh=\"+nmh+\" map=\"+(this.JSC$12014_moduleInfoMap_===void 0?\"undef\":(this.JSC$12014_moduleInfoMap_===null?\"null\":(this.JSC$12014_moduleInfoMap_ instanceof Map?\"Map\":typeof this.JSC$12014_moduleInfoMap_)))}catch(__ytmmwpqProbeError){}this.loadingModules_=Object.create(null);this.activeLoads_=0;this.JSC$12014_queue_=[];this.JSC$12014_extraEdges_=Object.create(null);try{window.__ytmmwpq=\"before-get type=\"+(typeof this.getModuleInfo)+\" hasMapOwn=\"+Object.prototype.hasOwnProperty.call(this,\"JSC$12014_moduleInfoMap_\")+\" mapVal=\"+(this.JSC$12014_moduleInfoMap_===void 0?\"undef\":typeof this.JSC$12014_moduleInfoMap_)}catch(__ytmmwpqProbeError){}this.JSC$12014_currentlyLoadingModule_=this.getModuleInfo(\"{base}\");try{window.__ytmmwpq=\"after-get cur=\"+(typeof this.JSC$12014_currentlyLoadingModule_)}catch(__ytmmwpqProbeError){}};"
                                )
                                    .Replace(
                                    "_.h.getModuleInfo=function(R){if(this.JSC$12014_moduleInfoMap_ instanceof Map){var U=this.JSC$12014_moduleInfoMap_.get(R);U||(U=new Y6.ModuleInfo([],R),this.JSC$12014_moduleInfoMap_.set(R,U));return U}U=this.JSC$12014_moduleInfoMap_[R];U||(U=new Y6.ModuleInfo([],R),this.JSC$12014_moduleInfoMap_[R]=U);return U};",
                                    "_.h.getModuleInfo=function(R){try{window.__ytmmwpqget=\"enter this=\"+(typeof this)+\" key=\"+R+\" hasMapOwn=\"+(this&&Object.prototype.hasOwnProperty.call(this,\"JSC$12014_moduleInfoMap_\"))+\" mapType=\"+(this&&this.JSC$12014_moduleInfoMap_===void 0?\"undef\":(this&&this.JSC$12014_moduleInfoMap_===null?\"null\":typeof(this&&this.JSC$12014_moduleInfoMap_)))+\" isMap=\"+(!!(this&&this.JSC$12014_moduleInfoMap_ instanceof Map))+\" protoGet=\"+(WPQ&&WPQ.prototype&&typeof WPQ.prototype.getModuleInfo)}catch(__ytmmwpqGetProbeError){try{window.__ytmmwpqget=\"probe-error:\"+(__ytmmwpqGetProbeError&&__ytmmwpqGetProbeError.message)}catch(__ytmmwpqGetProbeError2){}}if(this.JSC$12014_moduleInfoMap_ instanceof Map){try{var __ytmmMap=this.JSC$12014_moduleInfoMap_,__ytmmMapProto=Object.getPrototypeOf(__ytmmMap);window.__ytmmwpqget=\"map-before-get key=\"+R+\" getType=\"+(typeof __ytmmMap.get)+\" globalGet=\"+(typeof Map.prototype.get)+\" protoGet=\"+(__ytmmMapProto&&typeof __ytmmMapProto.get)+\" protoEq=\"+(__ytmmMapProto===Map.prototype)+\" ctorEq=\"+(__ytmmMap.constructor===Map)+\" ctorName=\"+(__ytmmMap.constructor&&__ytmmMap.constructor.name)}catch(__ytmmwpqGetProbeError){}var U=this.JSC$12014_moduleInfoMap_.get(R);U||(U=new Y6.ModuleInfo([],R),this.JSC$12014_moduleInfoMap_.set(R,U));try{window.__ytmmwpqget=\"map-return val=\"+(typeof U)}catch(__ytmmwpqGetProbeError){}return U}try{window.__ytmmwpqget=\"obj-before-index key=\"+R+\" mapType=\"+(typeof this.JSC$12014_moduleInfoMap_)}catch(__ytmmwpqGetProbeError){}U=this.JSC$12014_moduleInfoMap_[R];U||(U=new Y6.ModuleInfo([],R),this.JSC$12014_moduleInfoMap_[R]=U);try{window.__ytmmwpqget=\"obj-return val=\"+(typeof U)+\" stored=\"+(typeof this.JSC$12014_moduleInfoMap_[R])}catch(__ytmmwpqGetProbeError){}return U};"
                                )
                                    .Replace(
                                    "qx.prototype.onLoad=function(R){var U=new this.moduleConstructor_;U.initialize(R());this.module_=U;U=(U=fIR(this.earlyOnloadCallbacks_,R()))||fIR(this.onloadCallbacks_,R());U||(this.onErrorCallbacks_.length=0);return U};",
                                    "qx.prototype.onLoad=function(R){window.__ytmmstage=\"onload-enter\";var U=new this.moduleConstructor_;window.__ytmmstage=\"onload-after-new\";var b=R();window.__ytmmstage=\"onload-before-initialize\";U.initialize(b);this.module_=U;window.__ytmmstage=\"onload-before-callbacks\";var Q=R();U=(U=fIR(this.earlyOnloadCallbacks_,Q))||fIR(this.onloadCallbacks_,Q);try{window.__ytmmonload=\"this=\"+(this===void 0?\"undef\":this===null?\"null\":typeof this)+\" ctor=\"+(this&&this.constructor&&this.constructor.name)+\" id=\"+(this&&this.JSC$11013_id_)+\" early=\"+(this&&this.earlyOnloadCallbacks_&&this.earlyOnloadCallbacks_.length)+\" load=\"+(this&&this.onloadCallbacks_&&this.onloadCallbacks_.length)+\" err=\"+(this&&this.onErrorCallbacks_===void 0?\"undef\":this&&this.onErrorCallbacks_===null?\"null\":typeof(this&&this.onErrorCallbacks_)+\":\"+(this&&this.onErrorCallbacks_&&this.onErrorCallbacks_.length))+\" result=\"+(U===void 0?\"undef\":U===null?\"null\":typeof U+\":\"+(U&&U.length))}catch(__ytmmOnloadProbeError){}window.__ytmmstage=\"onload-after-callbacks\";window.__ytmmstage=\"onload-before-clear\";U||(this.onErrorCallbacks_.length=0);window.__ytmmstage=\"onload-before-return\";return U};"
                                )
                                    .Replace(
                                    "Object.freeze(this.moduleIds_);this.JSC$12005_currentlyLoadingModule_==this.baseModuleInfo_&&(this.JSC$12005_currentlyLoadingModule_=null,(U=this.baseModuleInfo_.onLoad((0,_.Kx)(this.getModuleContext,this)))&&U.length&&KPd(this,new Y6.ModuleLoadFailure(Y6.ModuleLoadFailure.Type.INIT_ERROR,",
                                    "window.__ytmmstage=\"before-freeze\";Object.freeze(this.moduleIds_);window.__ytmmstage=\"after-freeze\";this.JSC$12005_currentlyLoadingModule_==this.baseModuleInfo_&&(this.JSC$12005_currentlyLoadingModule_=null,window.__ytmmstage=\"before-base-onload\",U=this.baseModuleInfo_.onLoad((0,_.Kx)(this.getModuleContext,this)),function(){try{window.__ytmmbase=\"ret=\"+(U===void 0?\"undef\":U===null?\"null\":typeof U+\":\"+(U&&U.length))+\" cur=\"+(this.JSC$12005_currentlyLoadingModule_===void 0?\"undef\":this.JSC$12005_currentlyLoadingModule_===null?\"null\":typeof this.JSC$12005_currentlyLoadingModule_)}catch(__ytmmBaseProbeError){}}.call(this),window.__ytmmstage=\"after-base-onload\",U&&U.length&&KPd(this,new Y6.ModuleLoadFailure(Y6.ModuleLoadFailure.Type.INIT_ERROR,"
                                )
                                    .Replace(
                                    "_._ModuleManager_initialize=function(R,U){if(!_.Mx){if(!_.rUP)return;_.qL1(_.rUP())}_.Mx.setAllModuleInfoString(R,U)};",
                                    "_._ModuleManager_initialize=function(R,U){window.__ytmmstage=\"init-enter\";try{if(!_.Mx){if(!_.rUP)return;window.__ytmmstage=\"before-rUP\";_.qL1(_.rUP());window.__ytmmstage=\"after-qL1\"}window.__ytmmstage=\"before-setAll\";_.Mx.setAllModuleInfoString(R,U);window.__ytmmstage=\"after-setAll\"}catch(e){window.__ytmmstage=\"init-throw\";throw e}};"
                                )
                                    .Replace(
                                    "throw e}};\n_._ModuleManager_initialize(",
                                    "throw e}};window.__ytmmstage=\"after-mm-define\";\n_._ModuleManager_initialize("
                                )
                            else
                                script
                        let script =
                            if System.Environment.GetEnvironmentVariable("JS_BROWSER_PATCH_KEVLAR_DUMP1") = "1"
                               && isKevlarScript then
                                labelKevlarDumpExceptionCatches script
                                |> instrumentKevlarSinkRegistration
                                |> markKevlarMainAssignments
                                |> markKevlarMainStatements
                            else
                                script
                        script
                    eprintfn "[run-script#%d] start kind=%s url=%s len=%d" i sourceKind sourceSummary script.Length
                    match scriptDumpDir with
                    | Some dir ->
                        let ext = if isModule then ".mjs" else ".js"
                        let path = Path.Combine(dir, sprintf "script-%02d%s" i ext)
                        File.WriteAllText(path, script)
                        File.WriteAllText(Path.Combine(dir, sprintf "script-%02d.url" i), sourceSummary)
                    | None -> ()
                    let traceHotScript = traceBuiltinPerf && hotScriptThresholdMs >= 0L
                    if traceHotScript then
                        restoreBuiltinPerfEnabled <- Some (Js.Runtime.Builtins.builtinPerfCountersEnabled())
                        Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
                    let perfStart =
                        if traceHotScript then Js.Runtime.Builtins.readBuiltinPerfCounters()
                        else Unchecked.defaultof<Js.Runtime.Builtins.BuiltinPerfSnapshot>
                    let throwStart = if traceHotScript then Js.IR.LowCodeGen.getThrowWithUnwindCount() else 0L
                    let typeErrorStart = if traceHotScript then Js.IR.LowCodeGen.getTypeErrorDiagCountRaw() else 0L
                    let typeErrorAbortStart = if traceHotScript then Js.IR.LowCodeGen.getTypeErrorAbortCountRaw() else 0L
                    let scriptRunStart = timestamp()
                    let shapeBefore = if traceJsMetrics then runtimeShapeCount() else 0L
                    let transitionBefore = if traceJsMetrics then runtimeShapeTransitionCount() else 0L
                    if isModule then
                        jsModuleCount <- jsModuleCount + 1
                        jsChars <- jsChars + int64 script.Length
                        let modules = Js.Compile.ModuleLoader.resolveModulesFromUrl sourceUrl script moduleFetcher
                        Js.Program.runModuleGraphForEffectsNoManagedRepair modules
                        let totalMs = elapsedMs scriptRunStart
                        jsModuleTotalMs <- jsModuleTotalMs + totalMs
                        jsScriptTotalMs <- jsScriptTotalMs + totalMs
                        if traceJsMetrics then
                            let shapeAfter = runtimeShapeCount()
                            let shapeDelta = shapeAfter - shapeBefore
                            let transitionAfter = runtimeShapeTransitionCount()
                            let transitionDelta = transitionAfter - transitionBefore
                            jsShapeDelta <- jsShapeDelta + shapeDelta
                            jsShapeExecDelta <- jsShapeExecDelta + shapeDelta
                            jsShapeTransitionDelta <- jsShapeTransitionDelta + transitionDelta
                            eprintfn "[js-metrics] script#%d kind=%s len=%d compile=n/a exec=n/a total=%dms shapes=+%d shapesCompile=+0 shapesExec=+%d shapeCount=%d transitions=+%d transitionCount=%d url=%s" i sourceKind script.Length totalMs shapeDelta shapeDelta shapeAfter transitionDelta transitionAfter sourceSummary
                    else
                        jsScriptCount <- jsScriptCount + 1
                        jsChars <- jsChars + int64 script.Length
                        let timing = Js.Program.runPageScriptForEffectsNoManagedRepairTimed script
                        jsCompileMs <- jsCompileMs + timing.CompileMs
                        jsExecMs <- jsExecMs + timing.ExecMs
                        jsLazyCompileMs <- jsLazyCompileMs + timing.LazyCompileMs
                        jsLazyCompileCount <- jsLazyCompileCount + timing.LazyCompileCount
                        jsScriptTotalMs <- jsScriptTotalMs + timing.TotalMs
                        if traceJsMetrics then
                            let shapeCompileDelta = timing.ShapeAfterCompile - timing.ShapeBefore
                            let shapeExecDelta = timing.ShapeAfterExec - timing.ShapeAfterCompile
                            let shapeDelta = timing.ShapeAfterExec - timing.ShapeBefore
                            let transitionCompileDelta = timing.ShapeTransitionsAfterCompile - timing.ShapeTransitionsBefore
                            let transitionExecDelta = timing.ShapeTransitionsAfterExec - timing.ShapeTransitionsAfterCompile
                            let transitionDelta = timing.ShapeTransitionsAfterExec - timing.ShapeTransitionsBefore
                            jsShapeDelta <- jsShapeDelta + shapeDelta
                            jsShapeCompileDelta <- jsShapeCompileDelta + shapeCompileDelta
                            jsShapeExecDelta <- jsShapeExecDelta + shapeExecDelta
                            jsShapeTransitionDelta <- jsShapeTransitionDelta + transitionDelta
                            eprintfn "[js-metrics] script#%d kind=%s len=%d compile=%dms exec=%dms total=%dms lazyCompiles=%d lazyCompile=%dms shapes=+%d shapesCompile=+%d shapesExec=+%d shapeCount=%d transitions=+%d transitionsCompile=+%d transitionsExec=+%d transitionCount=%d url=%s" i sourceKind script.Length timing.CompileMs timing.ExecMs timing.TotalMs timing.LazyCompileCount timing.LazyCompileMs shapeDelta shapeCompileDelta shapeExecDelta timing.ShapeAfterExec transitionDelta transitionCompileDelta transitionExecDelta timing.ShapeTransitionsAfterExec sourceSummary
                    if traceGlobalNames.Length > 0 then
                        emitJsWindowProbe (sprintf "browse-global-trace script#%d.after" i) (Array.toList traceGlobalNames)
                        if traceGlobalSlots then
                            eprintfn "[browse-global-slot] script#%d.after raw slot inspection disabled; JS-side descriptor probe emitted" i
                    if traceBrowseTiming then
                        let runElapsedMs = elapsedMs scriptRunStart
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.run kind=%s elapsed=%dms" i sourceKind runElapsedMs
                        if traceHotScript && runElapsedMs >= hotScriptThresholdMs then
                            logHotScriptRuntimeSummary
                                i
                                sourceKind
                                sourceSummary
                                script.Length
                                runElapsedMs
                                perfStart
                                (Js.Runtime.Builtins.readBuiltinPerfCounters())
                                throwStart
                                (Js.IR.LowCodeGen.getThrowWithUnwindCount())
                                typeErrorStart
                                (Js.IR.LowCodeGen.getTypeErrorDiagCountRaw())
                                typeErrorAbortStart
                                (Js.IR.LowCodeGen.getTypeErrorAbortCountRaw())
                    logTypeErrorDiag i sourceKind sourceSummary
                    if System.Environment.GetEnvironmentVariable("JS_BROWSER_PRINT_PROBES") = "1"
                        && sourceSummary.Contains("ytmainappweb.kevlar", StringComparison.Ordinal) then
                        eprintfn "[probe:mm:host] missingGlobalRaw=%s" (describeProbeContextValue Js.Runtime.Context.ContextOffsets.RuntimeScratchRoot3)
                        emitJsWindowProbe
                            "mm-host"
                            [ "__ytmmstage"; "__ytmmprevstage"; "__ytmmstmt"; "__ytmmzf"; "__ytmmaz"
                              "__ytmmxre"; "__ytmmxreReject"; "__ytmmpw"; "__ytmmql"; "__ytmmjfc"
                              "__ytmmcu"; "__ytmmab"; "__ytmmvo"; "__ytmmreflect"; "__ytmmreflectLog"
                              "__ytz41"; "__ytdecortrace"; "__ytmetatrace"; "__ytmmdecorate"; "__ytmmmeta"
                              "__ytmmdecor"; "__ytmmuk"; "__ytmmukStack"; "__ytmmuvw"; "__ytmmuvwStack"
                              "__ytmmrjh"; "__ytmmrjhStack"; "__ytmmnun"; "__ytmmnunStack"; "__ytmmdefine"
                              "__ytmmdefineIron"; "__ytmmcreate"; "__ytmmcreateStack"; "__ytceAdapterErr"
                              "__ytceAdapterStack"; "__ytmmwpq"; "__ytmmwpqget"; "__ytmmapp"; "__ytmmonload"
                              "__ytmmbase"; "__ytlife"; "__ytsig"; "__ytce"; "__ytattached"; "__ytmatch"
                              "__ytmmdump"; "__ytmmdumpStack" ]
                    restoreBuiltinPerf()
                    eprintfn "[run-script#%d] done" i
                    flushAndCollectConsole() |> ignore
                    let processStart = timestamp()
                    let processed = Browser.NativeBridge.processMessages region handles
                    let processElapsed = elapsedMs processStart
                    jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.processMessages1 count=%d elapsed=%dms" i processed processElapsed
                    let dynamicScriptCount = drainQueuedDynamicScripts region handles effectivePageUrl
                    if traceBrowseTiming && dynamicScriptCount > 0 then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.dynamicScripts count=%d" i dynamicScriptCount
                    if drainAsyncAfterEachScript then
                        let mutable rounds = 0
                        let mutable keepFiring = true
                        while keepFiring && rounds < 20 do
                            rounds <- rounds + 1
                            sweepAsyncToRing() |> ignore
                            runTick()
                            let drainProcessStart = timestamp()
                            Browser.NativeBridge.processMessages region handles |> ignore
                            jsProcessMessagesMs <- jsProcessMessagesMs + elapsedMs drainProcessStart
                            if not (hasPendingFetches()) && not (hasPendingWebSocketEvents()) then
                                keepFiring <- false
                    flushAndCollectConsole() |> ignore
                    let processStart = timestamp()
                    let processed = Browser.NativeBridge.processMessages region handles
                    let processElapsed = elapsedMs processStart
                    jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.processMessages2 count=%d elapsed=%dms" i processed processElapsed
                    if isParserExternalScriptUrl sourceUrl then
                        markScriptLoaded modernDomCurrentScriptHandle
                    setBridgeCurrentScript None
                with ex ->
                    restoreBuiltinPerf()
                    setBridgeCurrentScript None
                    let preview =
                        let oneLine = script.Replace("\r", " ").Replace("\n", " ")
                        if oneLine.Length <= 240 then oneLine else oneLine.Substring(0, 240)
                    eprintfn "[js-bridge] script#%d error (module=%b url=%s): %s" i isModule sourceUrl ex.Message
                    eprintfn "[js-bridge] script#%d preview: %s" i preview
                    let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                    let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
                    if retAddr <> 0L || propHash <> 0L then
                        let propName = describeTypeErrorProp propHash
                        eprintfn "[js-bridge] TypeError diag: retAddr=0x%X prop='%s' propHash=0x%X" retAddr propName (uint64 propHash)
            try
                let dispatchLifecycle = System.Environment.GetEnvironmentVariable("JS_BRIDGE_DISPATCH_LIFECYCLE") <> "0"
                let traceLifecycle = System.Environment.GetEnvironmentVariable("JS_TRACE_BRIDGE_LIFECYCLE") = "1"
                let lifecycleStart = timestamp()
                if dispatchLifecycle then
                    let dispatchLifecyclePrimitive targetKind eventCode bubbles cancelable =
                        dispatchLifecycleEventPrimitive targetKind eventCode bubbles cancelable
                        performBridgeMicrotaskCheckpoint 1000
                    let runLifecycleStep (label: string) (dispatch: unit -> unit) =
                        if traceLifecycle || baselineJit then eprintfn "[bridge-lifecycle] step %s start" label
                        dispatch()
                        if traceLifecycle || baselineJit then eprintfn "[bridge-lifecycle] step %s done" label
                    if traceLifecycle then eprintfn "[bridge-lifecycle] dispatch start"
                    runLifecycleStep "script-load-dpj" (fun () -> dispatchLifecyclePrimitive 2 1 false false)
                    setBridgeDocumentReadyState "interactive"
                    runLifecycleStep "interactive-ready" (fun () -> dispatchLifecyclePrimitive 1 2 false false)
                    runLifecycleStep "domcontentloaded" (fun () -> dispatchLifecyclePrimitive 1 3 true false)
                    setBridgeDocumentReadyState "complete"
                    runLifecycleStep "complete-ready" (fun () -> dispatchLifecyclePrimitive 1 2 false false)
                    runLifecycleStep "window-load" (fun () -> dispatchLifecyclePrimitive 2 4 false false)
                    if traceLifecycle then eprintfn "[bridge-lifecycle] dispatch done"
                else
                    setBridgeDocumentReadyState "interactive"
                    setBridgeDocumentReadyState "complete"
                flushAndCollectConsole() |> ignore
                let processStart = timestamp()
                let processed = Browser.NativeBridge.processMessages region handles
                let processElapsed = elapsedMs processStart
                jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                if traceBrowseTiming then
                    eprintfn "[browse-timing] applyInlineScripts.lifecycle.processMessages count=%d elapsed=%dms" processed processElapsed
                let mutable rounds = 0
                let mutable keepFiring = true
                while keepFiring && rounds < 20 do
                    rounds <- rounds + 1
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d start" rounds
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d sweep start pending=%s" rounds (pendingWorkSummary())
                    sweepAsyncToRing() |> ignore
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d sweep done pending=%s" rounds (pendingWorkSummary())
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick start pending=%s" rounds (pendingWorkSummary())
                    runTick()
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick done pending=%s" rounds (pendingWorkSummary())
                    let processStart = timestamp()
                    let processed = Browser.NativeBridge.processMessages region handles
                    let processElapsed = elapsedMs processStart
                    jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.lifecycle.round%d.processMessages count=%d elapsed=%dms" rounds processed processElapsed
                    if not (hasPendingFetches()) && not (hasPendingWebSocketEvents()) then
                        keepFiring <- false
                flushAndCollectConsole() |> ignore
                let processStart = timestamp()
                let processed = Browser.NativeBridge.processMessages region handles
                let processElapsed = elapsedMs processStart
                jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                jsLifecycleMs <- elapsedMs lifecycleStart
                if traceBrowseTiming then
                    eprintfn "[browse-timing] applyInlineScripts.final.processMessages count=%d elapsed=%dms" processed processElapsed
            with ex ->
                eprintfn "[js-bridge] lifecycle dispatch error: %s" ex.Message
            if traceJsMetrics then
                let totalMs =
                    match applyTiming with
                    | Some sw -> sw.ElapsedMilliseconds
                    | None -> elapsedMs jsApplyStart
                eprintfn
                    "[js-metrics] summary classicScripts=%d modules=%d chars=%d setup=%dms compile=%dms exec=%dms lazyCompiles=%d lazyCompile=%dms moduleTotal=%dms scriptTotal=%dms processMessages=%dms lifecycle=%dms shapeDelta=%d shapesCompile=%d shapesExec=%d shapeCount=%d transitions=%d transitionCount=%d totalApply=%dms"
                    jsScriptCount
                    jsModuleCount
                    jsChars
                    scriptsStartMs
                    jsCompileMs
                    jsExecMs
                    jsLazyCompileCount
                    jsLazyCompileMs
                    jsModuleTotalMs
                    jsScriptTotalMs
                    jsProcessMessagesMs
                    jsLifecycleMs
                    jsShapeDelta
                    jsShapeCompileDelta
                    jsShapeExecDelta
                    (runtimeShapeCount())
                    jsShapeTransitionDelta
                    (runtimeShapeTransitionCount())
                    totalMs
            logTiming "done"
            Some { Region = region; Handles = handles; Context = pageContext }
        with ex ->
            clearDomBridgeHandlers ()
            eprintfn "[js-bridge] setup error: %s" ex.Message
            None

let private clickEventTargetNode (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode =
    let rec walk (current: Browser.MutableDom.DomNode) =
        match current.kind with
        | Browser.MutableDom.ElementNode _ -> current
        | _ ->
            match current.parent with
            | Some parent -> walk parent
            | None -> current
    walk node

let dispatchClickToJs
    (bridge: PageJsBridge)
    (targetNode: Browser.MutableDom.DomNode)
    (x: float)
    (y: float)
    (onMutated: unit -> unit)
    : bool option =
    let eventTarget = clickEventTargetNode targetNode
    let handle = bridge.Handles.GetOrAllocate(eventTarget)
    try
        lastEventDefaultPrevented <- false
        Browser.NativeBridge.sendMouseEvent bridge.Region
            Browser.NativeBridge.MouseSubType.Click 0 handle handle
            (float32 x) (float32 y) 0us 0us |> ignore
        runTick()
        Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        onMutated ()
        Some (not lastEventDefaultPrevented)
    with ex ->
        eprintfn "[js-bridge] host click dispatch error: %s" ex.Message
        Some true

let dispatchKeyToJs (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) (onMutated: unit -> unit) : bool option =
    match currentRegion with
    | None -> None
    | Some region ->
    try
        lastEventDefaultPrevented <- false
        let subType =
            match eventType with
            | "keydown" -> Browser.NativeBridge.KeySubType.KeyDown
            | "keyup" -> Browser.NativeBridge.KeySubType.KeyUp
            | "keypress" -> Browser.NativeBridge.KeySubType.KeyPress
            | _ -> Browser.NativeBridge.KeySubType.KeyDown
        let mods =
            (if ctrlDown then Browser.NativeBridge.ModifierFlags.Ctrl else 0us)
            ||| (if shiftDown then Browser.NativeBridge.ModifierFlags.Shift else 0us)
        Browser.NativeBridge.sendKeyboardEvent region subType 0 0 0 0us mods key |> ignore
        runTick()
        onMutated ()
        Some (not lastEventDefaultPrevented)
    with ex ->
        eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
        Some true

let dispatchFocusChangeToJs (bridge: PageJsBridge) (prevHandle: int option) (nextFocus: Browser.MutableDom.DomNode option) (onMutated: unit -> unit) : int option =
    let nextHandle = nextFocus |> Option.map bridge.Handles.GetOrAllocate
    if prevHandle <> nextHandle then
        match prevHandle with
        | Some handle ->
            try
                Browser.NativeBridge.sendFocusEvent bridge.Region Browser.NativeBridge.FocusSubType.Blur 0 handle handle |> ignore
            with ex ->
                eprintfn "[js-bridge] host blur dispatch error: %s" ex.Message
        | None -> ()
        match nextHandle with
        | Some handle ->
            try
                Browser.NativeBridge.sendFocusEvent bridge.Region Browser.NativeBridge.FocusSubType.Focus 0 handle handle |> ignore
            with ex ->
                eprintfn "[js-bridge] host focus dispatch error: %s" ex.Message
        | None -> ()
        runTick()
        onMutated ()
    nextHandle

let dispatchHostEventToJs
    (bridge: PageJsBridge)
    (targetNode: Browser.MutableDom.DomNode)
    (eventType: string)
    (bubbles: bool)
    (cancelable: bool)
    (onMutated: unit -> unit)
    : bool option =
    let handle = bridge.Handles.GetOrAllocate(targetNode)
    try
        lastEventDefaultPrevented <- false
        Browser.NativeBridge.sendCustomEvent bridge.Region 0 handle handle bubbles cancelable eventType "" |> ignore
        runTick()
        Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        onMutated ()
        Some (not lastEventDefaultPrevented)
    with ex ->
        eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
        Some true

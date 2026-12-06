module App.BrowserDomBridge

open System
open System.Globalization
open System.IO
open System.Collections.Generic
open System.Runtime.InteropServices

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

let private envFlag name =
    match Environment.GetEnvironmentVariable(name) with
    | null
    | ""
    | "0"
    | "false"
    | "False"
    | "FALSE" -> false
    | _ -> true

let private modernDomTraceCounts = Dictionary<string, int64>(StringComparer.Ordinal)

let private modernDomTraceStatsEnabled () =
    envFlag "JS_TRACE_MODERN_DOM_STATS"

let private recordModernDomTrace (message: string) =
    if modernDomTraceStatsEnabled() then
        let split = message.IndexOf(' ')
        let key = if split > 0 then message.Substring(0, split) else message
        let mutable count = 0L
        modernDomTraceCounts.TryGetValue(key, &count) |> ignore
        modernDomTraceCounts.[key] <- count + 1L

let private timestamp () = System.Diagnostics.Stopwatch.GetTimestamp()

let private elapsedMs start =
    (timestamp() - start) * 1000L / System.Diagnostics.Stopwatch.Frequency

let private shapeTransitionProfileEnabled () =
    envFlag "JS_BROWSER_TRACE_SHAPE_TRANSITIONS"

let private logShapeTransitionProfile
    (scriptIndex: int)
    (sourceKind: string)
    (sourceSummary: string)
    (shapeBefore: int64)
    (shapeAfter: int64)
    (transitionBefore: int64)
    (transitionAfter: int64)
    =
    if shapeTransitionProfileEnabled() && transitionAfter > transitionBefore then
        try
            let shapeTableBase =
                Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTableBase)
            let entriesBase =
                Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTransitionEntriesBase)
            if shapeTableBase <> 0L && entriesBase <> 0L then
                let shapeDescSize = int64 Js.Runtime.Context.ShapeDescriptorSize
                let shapeHeaderSize = int64 (Marshal.SizeOf<Js.Runtime.Context.ShapeHeader>())
                let propDescSize = int64 (Marshal.SizeOf<Js.Runtime.Context.PropDescriptor>())
                let maxPropsPerBlock = int64 Js.Runtime.Context.MaxPropsPerBlock
                let transitionEntrySize = int64 Js.Runtime.Context.NativeShapeTransitionEntrySize
                let descNameStrOffset =
                    int64 (Marshal.OffsetOf<Js.Runtime.Context.PropDescriptor>("NameStr"))
                let readI64 addr = Marshal.ReadInt64(nativeint addr)
                let readI32 addr = Marshal.ReadInt32(nativeint addr)
                let incr (dict: Dictionary<'K, int64>) key =
                    let mutable current = 0L
                    if dict.TryGetValue(key, &current) then
                        dict.[key] <- current + 1L
                    else
                        dict.[key] <- 1L
                let bucketFor propCount =
                    if propCount = 0L then "0"
                    elif propCount = 1L then "1"
                    elif propCount <= 3L then "2-3"
                    elif propCount <= 7L then "4-7"
                    elif propCount <= 15L then "8-15"
                    elif propCount <= 31L then "16-31"
                    elif propCount <= 63L then "32-63"
                    elif propCount <= 127L then "64-127"
                    else "128+"
                let cleanText (text: string) =
                    let oneLine =
                        text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")
                    if oneLine.Length > 48 then oneLine.Substring(0, 48) + "..." else oneLine
                let decodeNameBits (bits: int32) =
                    try
                        let mutable live = int64 bits
                        if live = 0L || (live &&& 7L) <> 0L then
                            sprintf "<bits:0x%X>" (uint32 bits)
                        else
                            let heap = Js.Runtime.Heap.get()
                            let mutable abs = heap.HeapBase + nativeint live
                            let mutable tag = Marshal.ReadInt32(abs) &&& 0xFF
                            let mutable guard = 0
                            while tag = 7 && guard < 8 do
                                live <- int64 (Marshal.ReadInt32(abs + 4n))
                                abs <- heap.HeapBase + nativeint live
                                tag <- Marshal.ReadInt32(abs) &&& 0xFF
                                guard <- guard + 1
                            if tag = 1 then
                                cleanText (Js.Runtime.Heap.readString abs)
                            else
                                sprintf "<tag:%d bits:0x%X>" tag (uint32 bits)
                    with _ ->
                        sprintf "<bits:0x%X>" (uint32 bits)
                let descriptorAddr shapeAddr propIndex =
                    let mutable block = shapeAddr
                    let mutable index = propIndex
                    while block <> 0L && index >= maxPropsPerBlock do
                        block <- readI64 (block + shapeHeaderSize + maxPropsPerBlock * propDescSize)
                        index <- index - maxPropsPerBlock
                    if block = 0L then 0L else block + shapeHeaderSize + index * propDescSize
                let propCountForShape shapeIdx =
                    if shapeIdx < 0L then 0L
                    else int64 (readI32 (shapeTableBase + shapeIdx * shapeDescSize))
                let shapeNameSummary shapeIdx =
                    try
                        let propCount = propCountForShape shapeIdx
                        if propCount <= 0L then
                            ""
                        else
                            let shapeAddr = shapeTableBase + shapeIdx * shapeDescSize
                            let limit = min propCount 4L
                            let names = ResizeArray<string>()
                            let mutable i = 0L
                            while i < limit do
                                let descAddr = descriptorAddr shapeAddr i
                                if descAddr <> 0L then
                                    names.Add(decodeNameBits (readI32 (descAddr + descNameStrOffset)))
                                i <- i + 1L
                            let suffix = if propCount > limit then ",..." else ""
                            sprintf "[%s%s]" (String.concat "," names) suffix
                    with _ ->
                        ""
                let parentBuckets = Dictionary<string, int64>(StringComparer.Ordinal)
                let nameCounts = Dictionary<string, int64>(StringComparer.Ordinal)
                let parentCounts = Dictionary<int64, int64>()
                let mutable parentPropSum = 0L
                let mutable maxParentProps = 0L
                let mutable childDeltaNotOne = 0L
                let mutable expectedShapeBlocks = 0L
                let mutable idx = transitionBefore
                while idx < transitionAfter do
                    let entryAddr = entriesBase + idx * transitionEntrySize
                    let parentShapeIdx = readI64 entryAddr
                    let nameHash = readI64 (entryAddr + 8L)
                    let childShapeIdx = readI64 (entryAddr + 16L)
                    let parentPropCount = propCountForShape parentShapeIdx
                    let childPropCount = propCountForShape childShapeIdx
                    let childDelta = childPropCount - parentPropCount
                    let childBlocks =
                        if childPropCount <= 0L then
                            1L
                        else
                            1L + ((childPropCount - 1L) / maxPropsPerBlock)
                    expectedShapeBlocks <- expectedShapeBlocks + childBlocks
                    if childDelta <> 1L then
                        childDeltaNotOne <- childDeltaNotOne + 1L
                    parentPropSum <- parentPropSum + parentPropCount
                    if parentPropCount > maxParentProps then
                        maxParentProps <- parentPropCount
                    incr parentBuckets (bucketFor parentPropCount)
                    incr parentCounts parentShapeIdx
                    let propIndex =
                        if parentPropCount >= 0L && parentPropCount < childPropCount then
                            parentPropCount
                        else
                            childPropCount - 1L
                    let name =
                        if propIndex >= 0L then
                            let childShapeAddr = shapeTableBase + childShapeIdx * shapeDescSize
                            let descAddr = descriptorAddr childShapeAddr propIndex
                            if descAddr <> 0L then
                                decodeNameBits (readI32 (descAddr + descNameStrOffset))
                            else
                                sprintf "<hash:0x%X>" (uint64 nameHash)
                        else
                            sprintf "<hash:0x%X>" (uint64 nameHash)
                    incr nameCounts name
                    idx <- idx + 1L
                let newTransitions = transitionAfter - transitionBefore
                let bucketText =
                    [ "0"; "1"; "2-3"; "4-7"; "8-15"; "16-31"; "32-63"; "64-127"; "128+" ]
                    |> List.choose (fun key ->
                        let mutable count = 0L
                        if parentBuckets.TryGetValue(key, &count) then
                            Some(sprintf "%s=%d" key count)
                        else
                            None)
                    |> String.concat " "
                let topNames =
                    nameCounts
                    |> Seq.sortByDescending (fun pair -> pair.Value)
                    |> Seq.truncate 12
                    |> Seq.map (fun pair -> sprintf "%s=%d" pair.Key pair.Value)
                    |> String.concat " "
                let topParents =
                    parentCounts
                    |> Seq.sortByDescending (fun pair -> pair.Value)
                    |> Seq.truncate 8
                    |> Seq.map (fun pair ->
                        sprintf
                            "%d:%d(p%d%s)"
                            pair.Key
                            pair.Value
                            (propCountForShape pair.Key)
                            (shapeNameSummary pair.Key))
                    |> String.concat " "
                let avgParentProps =
                    if newTransitions > 0L then parentPropSum / newTransitions else 0L
                eprintfn
                    "[shape-transition-profile] script#%d kind=%s new=%d shapeDelta=%d expectedShapeBlocks=%d hiddenShapeAllocs=%d uniqueNames=%d uniqueParents=%d avgParentProps=%d maxParentProps=%d childDeltaNotOne=%d buckets=%s topNames=%s topParents=%s url=%s"
                    scriptIndex
                    sourceKind
                    newTransitions
                    (shapeAfter - shapeBefore)
                    expectedShapeBlocks
                    ((shapeAfter - shapeBefore) - expectedShapeBlocks)
                    nameCounts.Count
                    parentCounts.Count
                    avgParentProps
                    maxParentProps
                    childDeltaNotOne
                    bucketText
                    topNames
                    topParents
                    sourceSummary
        with ex ->
            eprintfn
                "[shape-transition-profile] script#%d failed: %s"
                scriptIndex
                ex.Message

let mutable private lastLoggedTypeErrorDiagCount = 0L

let private typeErrorDiagTraceEnabled () =
    envFlag "JS_BROWSER_TRACE_TYPEERROR_DIAG"

let private resetLoggedTypeErrorDiagCount () =
    lastLoggedTypeErrorDiagCount <- Js.IR.LowCodeGen.getTypeErrorDiagCountRaw()

let private tryReadCurrentTypeErrorNameDiagnostic () =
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
    with _ ->
        None

let private describeTypeErrorPropHash propHash =
    if propHash = 0L then "<none>"
    else
        match Js.Runtime.StructuredClone.tryGetPropertyName propHash with
        | Some name -> name
        | None ->
            match tryReadCurrentTypeErrorNameDiagnostic() with
            | Some(_, currentHash, text) when currentHash = propHash -> text
            | Some(symbol, currentHash, text) ->
                sprintf "hash=0x%X current='%s' currentHash=0x%X currentSymbol=%d" (uint64 propHash) text (uint64 currentHash) symbol
            | None -> sprintf "hash=0x%X" (uint64 propHash)

let private logAsyncTypeErrorDiagIfChanged (label: string) =
    if typeErrorDiagTraceEnabled() then
        let count = Js.IR.LowCodeGen.getTypeErrorDiagCountRaw()
        if count <> lastLoggedTypeErrorDiagCount then
            lastLoggedTypeErrorDiagCount <- count
            let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
            let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
            let propName = describeTypeErrorPropHash propHash
            let exceptionValue =
                try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ExceptionValue)
                with _ -> 0L
            let activeFtIdx =
                try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                with _ -> -1L
            let throwFtIdx =
                try Js.IR.LowCodeGen.getTypeErrorFtIdx()
                with _ -> -1L
            eprintfn
                "[js-typeerror-diag] async=%s count=%d retAddr=0x%X prop='%s' propHash=0x%X reason=%d aux=0x%X exception=0x%X throwCount=%d throwAbort=%d throwFt=%d activeFt=%d"
                label
                count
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
            Js.Program.runPageScriptForEffects script
            flushAndCollectConsole() |> ignore
        with ex ->
            eprintfn "[probe:host:%s] js probe failed: %s" label ex.Message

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

type ScriptEntry =
    | InlineScript of string * string
    | ExternalScript of string * string
    | InlineModule of string * string
    | ExternalModule of string * string

let extractScripts (html: string) : ScriptEntry list =
    // A comment is matched as a unit and skipped, so a <script> inside <!-- --> does not run
    // (whichever of the two starts first wins: a "<!--" inside a script's text stays script text).
    let re = System.Text.RegularExpressions.Regex(
        @"<!--[\s\S]*?-->|<script\b((?:[^>""']|""[^""]*""|'[^']*')*)>([\s\S]*?)</script>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    re.Matches(html)
    |> Seq.cast<System.Text.RegularExpressions.Match>
    |> Seq.choose (fun m ->
        let attrs = m.Groups.[1].Value
        if m.Value.StartsWith("<!--", StringComparison.Ordinal) then None else
        let attributes = Browser.HtmlParser.parseTagAttributes attrs
        let attr key = attributes |> List.tryPick (fun (k,v) -> if k = key then Some v else None)
        match Browser.HtmlParser.scriptKind (attr "type") ((attr "nomodule").IsSome) with
        | Browser.HtmlParser.NoModuleClassic | Browser.HtmlParser.DataBlock -> None
        | kind ->
            let isModule = kind = Browser.HtmlParser.Module
            match attr "src" with
            | Some src when String.IsNullOrWhiteSpace src -> None
            | Some src -> Some (if isModule then ExternalModule (src, attrs) else ExternalScript (src, attrs))
            | None ->
                let code = m.Groups.[2].Value
                if String.IsNullOrWhiteSpace code then None
                else Some (if isModule then InlineModule (code, attrs) else InlineScript (code, attrs)))
    |> Seq.toList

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

module R = Rbt.Renderer.Types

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
let mutable private replayInputs: App.EngineVmInputs.ReplayInputs option = None
let mutable private nativeServices: App.EngineNativeProtocol.Services option = None
let mutable private replayClockEpoch = 0L
let mutable private hostEventLoopBudgetMs = 0L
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
let mutable private vmTimerDeferralOwned = false
let mutable private activeTimerCallbackMicrotaskHeadAtEnter = 0L
let mutable private activeTimerCallbackMicrotaskTailAtEnter = 0L
let private timerCallbackNames = System.Collections.Generic.Dictionary<int, string>()
let mutable private timerCallbackRegisterCount = 0L
let mutable private deferPromiseReactionsForTimerYieldImpl : (unit -> unit) = fun () -> ()
let mutable private restorePromiseReactionsForTimerYieldImpl : (unit -> unit) = fun () -> ()
let mutable private vmSweepAsyncImpl : unit -> int64 = fun () -> 0L
let mutable private vmNextEventImpl : unit -> int64 = fun () -> 0L
let mutable private vmFinishEventImpl : unit -> int64 = fun () -> 0L
let mutable private vmHasNavigationImpl : unit -> int64 = fun () -> 0L

let private hostNowMs () : int64 =
    match replayInputs with
    | Some inputs -> inputs.NowMs - replayClockEpoch
    | None ->
        (System.Diagnostics.Stopwatch.GetTimestamp() - hostTimerBaseTimestamp) * 1000L
        / System.Diagnostics.Stopwatch.Frequency

let private fetchDocumentString (url: string) =
    match nativeServices, replayInputs with
    | Some services, _ -> System.Text.Encoding.UTF8.GetString(services.ReadResource url)
    | None, Some inputs -> System.Text.Encoding.UTF8.GetString((inputs.ReadResource url).Bytes)
    | None, None -> Browser.NetworkService.fetchString url

let private microtaskQueueHeadOffset = int Js.Runtime.Context.ContextOffsets.MicrotaskQueueHead
let private microtaskQueueTailOffset = int Js.Runtime.Context.ContextOffsets.MicrotaskQueueTail
let private runtimeContextHeapSlotsBaseOffset = Js.IR.RuntimeContextLayout.RuntimeContextHeapSlotsBase
let private deferredTimerMicrotaskHeadOffset =
    int (runtimeContextHeapSlotsBaseOffset + Js.QuoteLang.JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredHead * 8L)
let private deferredTimerMicrotaskTailOffset =
    int (runtimeContextHeapSlotsBaseOffset + Js.QuoteLang.JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredTail * 8L)
let private microtaskNodeNextElementOffset =
    Js.QuoteLang.TypedPtr.Offsets.ArrayData + Js.Runtime.Microtask.NodeSlots.Next * 4L

let private readMicrotaskHead () =
    Js.Runtime.Context.readCtx64 microtaskQueueHeadOffset

let private readMicrotaskTail () =
    Js.Runtime.Context.readCtx64 microtaskQueueTailOffset

let private writeMicrotaskHead value =
    Js.Runtime.Context.writeCtx64 microtaskQueueHeadOffset value

let private writeMicrotaskTail value =
    Js.Runtime.Context.writeCtx64 microtaskQueueTailOffset value

let private readDeferredTimerMicrotaskHead () =
    Js.Runtime.Context.readCtx64 deferredTimerMicrotaskHeadOffset

let private readDeferredTimerMicrotaskTail () =
    Js.Runtime.Context.readCtx64 deferredTimerMicrotaskTailOffset

let private writeDeferredTimerMicrotaskHead value =
    Js.Runtime.Context.writeCtx64 deferredTimerMicrotaskHeadOffset value

let private writeDeferredTimerMicrotaskTail value =
    Js.Runtime.Context.writeCtx64 deferredTimerMicrotaskTailOffset value

let private microtaskNodeAbsolute (node: int64) =
    if node = 0L || (node &&& 7L) <> 0L then 0L
    else
        let heapBase = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.HeapBase)
        let mutable live = node
        let mutable abs = heapBase + live
        let mutable guard = 0
        let mutable doneFollowing = false
        while guard < 16 && not doneFollowing do
            let tag = System.Runtime.InteropServices.Marshal.ReadByte(nativeint abs)
            if tag = 7uy then
                live <- int64 (System.Runtime.InteropServices.Marshal.ReadInt32(nativeint (abs + 4L)))
                abs <- heapBase + live
                guard <- guard + 1
            else
                doneFollowing <- true
        if guard >= 16 then 0L else abs

let private readMicrotaskNext (node: int64) =
    let nodeAbs = microtaskNodeAbsolute node
    if nodeAbs = 0L then 0L
    else int64 (System.Runtime.InteropServices.Marshal.ReadInt32(nativeint (nodeAbs + microtaskNodeNextElementOffset)))

let private writeMicrotaskNext (node: int64) (nextNode: int64) =
    let nodeAbs = microtaskNodeAbsolute node
    if nodeAbs <> 0L then
        System.Runtime.InteropServices.Marshal.WriteInt32(
            nativeint (nodeAbs + microtaskNodeNextElementOffset),
            int32 nextNode)

let private appendDeferredTimerMicrotasks (head: int64) (tail: int64) =
    if head <> 0L && tail <> 0L then
        let deferredHead = readDeferredTimerMicrotaskHead()
        let deferredTail = readDeferredTimerMicrotaskTail()
        if deferredHead = 0L then
            writeDeferredTimerMicrotaskHead head
            writeDeferredTimerMicrotaskTail tail
        else
            writeMicrotaskNext deferredTail head
            writeDeferredTimerMicrotaskTail tail

let private restoreDeferredTimerMicrotasks () =
    let deferredHead = readDeferredTimerMicrotaskHead()
    let deferredTail = readDeferredTimerMicrotaskTail()
    if deferredHead <> 0L && deferredTail <> 0L then
        restorePromiseReactionsForTimerYieldImpl()
        let currentHead = readMicrotaskHead()
        let currentTail = readMicrotaskTail()
        if currentHead = 0L || currentTail = 0L then
            writeMicrotaskHead deferredHead
            writeMicrotaskTail deferredTail
        else
            writeMicrotaskNext currentTail deferredHead
            writeMicrotaskTail deferredTail
        writeDeferredTimerMicrotaskHead 0L
        writeDeferredTimerMicrotaskTail 0L

let private clearDeferredTimerMicrotasks () =
    writeDeferredTimerMicrotaskHead 0L
    writeDeferredTimerMicrotaskTail 0L

let private deferMicrotasksQueuedDuringActiveTimer () =
    let currentHead = readMicrotaskHead()
    let currentTail = readMicrotaskTail()
    if currentHead <> 0L && currentTail <> 0L then
        if activeTimerCallbackMicrotaskHeadAtEnter = 0L then
            writeMicrotaskHead 0L
            writeMicrotaskTail 0L
            appendDeferredTimerMicrotasks currentHead currentTail
        elif currentHead = activeTimerCallbackMicrotaskHeadAtEnter && activeTimerCallbackMicrotaskTailAtEnter <> 0L then
            let appendedHead = readMicrotaskNext activeTimerCallbackMicrotaskTailAtEnter
            if appendedHead <> 0L then
                writeMicrotaskNext activeTimerCallbackMicrotaskTailAtEnter 0L
                writeMicrotaskHead activeTimerCallbackMicrotaskHeadAtEnter
                writeMicrotaskTail activeTimerCallbackMicrotaskTailAtEnter
                appendDeferredTimerMicrotasks appendedHead currentTail

let private wakeHostWait () : unit =
    try hostWaitWake.Set() |> ignore
    with _ -> ()

let private waitHostOrTimeout (milliseconds: int64) : unit =
    if replayInputs.IsNone then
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
            if replayInputs.IsSome || hostTimerMinDeadline < 0L then
                System.Threading.Timeout.Infinite
            else
                let remaining = max 0L (hostTimerMinDeadline - hostNowMs())
                int (min (int64 System.Int32.MaxValue) remaining))
    try managedTimerWake.Change(due, System.Threading.Timeout.Infinite) |> ignore
    with _ -> ()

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
    activeTimerCallbackMicrotaskHeadAtEnter <- 0L
    activeTimerCallbackMicrotaskTailAtEnter <- 0L
    timerCallbackNames.Clear()
    timerCallbackRegisterCount <- 0L
    clearDeferredTimerMicrotasks()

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

let private timerCallbackFetchYieldActiveNoRestore () =
    if timerCallbackFetchYieldDeadlineMs <= 0L then false
    elif hostNowMs() >= timerCallbackFetchYieldDeadlineMs then
        timerCallbackFetchYieldDeadlineMs <- 0L
        false
    elif fetchTasks.Count > 0 || replayFetchTasks.Count > 0 || completedFetches.Count > 0 then true
    elif readDeferredTimerMicrotaskHead() <> 0L then true
    else
        timerCallbackFetchYieldDeadlineMs <- 0L
        false

let private timerCallbackFetchYieldActive () =
    let expired = timerCallbackFetchYieldDeadlineMs > 0L && hostNowMs() >= timerCallbackFetchYieldDeadlineMs
    let active = timerCallbackFetchYieldActiveNoRestore()
    if expired then restoreDeferredTimerMicrotasks()
    active

/// VM scheduling asks only about scalar host work; deferred roots stay in JIT.
let private vmTimerFetchYieldActive () =
    if timerCallbackFetchYieldDeadlineMs <= 0L then false
    elif hostNowMs() >= timerCallbackFetchYieldDeadlineMs then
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
    activeTimerCallbackStartMs <- hostNowMs()
    if not vmTimerDeferralOwned then
        activeTimerCallbackMicrotaskHeadAtEnter <- readMicrotaskHead()
        activeTimerCallbackMicrotaskTailAtEnter <- readMicrotaskTail()
    timerCallbackEnterCount <- timerCallbackEnterCount + 1
    timerCallbackLastEnterId <- id
    if timerCallbackTraceEnabled() then
        eprintfn "[bridge-timer-callback] enter id=%d kind=%d name=%s timers=%d fetch=%d/%d" id timerKind (timerCallbackName id) (timerEntryCount()) fetchTasks.Count completedFetches.Count
    1L

let private timerCallbackLeaveFromJit (timerId: int64) : int64 =
    let id = int timerId
    let elapsed = hostNowMs() - activeTimerCallbackStartMs
    timerCallbackLeaveCount <- timerCallbackLeaveCount + 1
    timerCallbackLastLeaveId <- id
    timerCallbackLastElapsedMs <- elapsed
    if elapsed >= timerCallbackLongThresholdMs() then
        timerCallbackLongCount <- timerCallbackLongCount + 1
        if fetchTasks.Count > 0 || replayFetchTasks.Count > 0 || completedFetches.Count > 0 then
            let yieldWindowMs = timerCallbackFetchYieldWindowMs()
            if yieldWindowMs > 0L then
                timerCallbackFetchYieldDeadlineMs <- hostNowMs() + yieldWindowMs
                if not vmTimerDeferralOwned then deferMicrotasksQueuedDuringActiveTimer()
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
    let preparedGraphs = Dictionary<int, Js.Compile.ModuleLoader.ResolvedModule list>()
    // The resolved-module-set entries of the graphs resolved since the VM document last took
    // them (HostDom.takeResolvedModules): it keeps the set and merges later import maps with it.
    let resolvedModules = ResizeArray<Browser.ImportMap.ResolvedRecord>()
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_take_resolved_modules"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            let text = Browser.ImportMap.serializeRecords (List.ofSeq resolvedModules)
            resolvedModules.Clear()
            let segmentId = Browser.SharedMemory.createOwnedImmutableBuffer (System.Text.Encoding.UTF8.GetBytes text)
            int64 (Browser.SharedMemory.createImmutableBufferChain [ segmentId ])))
    Js.Compile.Compile.registerModuleGraphProvider jit
        (fun chainId ->
            if chainId <= 0 then None
            else
                match takeScriptSource chainId with
                | None -> None
                | Some text ->
                    // Three header lines (ThinDomRuntime executeModuleScript): the module's URL,
                    // the base URL of its imports and the page's import map.
                    let first = text.IndexOf('\n')
                    let second = if first < 0 then -1 else text.IndexOf('\n', first + 1)
                    let third = if second < 0 then -1 else text.IndexOf('\n', second + 1)
                    if third < 0 then None
                    else
                        let url = text.Substring(0, first)
                        let baseUrl = text.Substring(first + 1, second - first - 1)
                        let importMap =
                            match Browser.ImportMap.parse (text.Substring(second + 1, third - second - 1)) "" with
                            | Ok map -> map
                            | Error _ -> Browser.ImportMap.empty
                        let source = text.Substring(third + 1)
                        let graph =
                            Js.Compile.ModuleLoader.resolveModulesFromUrl
                                (resolveModuleSpecifier importMap resolvedModules.Add)
                                url baseUrl source fetchDocumentString
                        preparedGraphs.Add(chainId, graph)
                        Some chainId)
        (fun token ->
            let graph = preparedGraphs.[token]
            preparedGraphs.Remove token |> ignore
            Js.Program.compileModuleGraphForNativeExecution jit graph)
        (fun () -> Js.Program.beginBaselineExecutionTimeout "native-module-script")
        Js.Program.endBaselineExecutionTimeout
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_sweep_async"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmSweepAsyncImpl()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_next_event"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmNextEventImpl()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_finish_event"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmFinishEventImpl()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_yield_active"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> if vmTimerFetchYieldActive() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_vm_has_navigation"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> vmHasNavigationImpl()))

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
       "quotelang-promise-defer-timer-reactions", (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseDeferTimerReactionsQuotation)
       "quotelang-promise-restore-timer-reactions", (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseRestoreTimerReactionsQuotation)
       "quotelang-webrtc-install", (fun () -> Js.QuoteLang.BrowserWebRtcRuntime.webRtcGlobalsQuotation)
       "quotelang-thin-dom-install", (fun () -> Js.QuoteLang.ThinDomRuntime.thinDomGlobalsQuotation)
       "quotelang-vm-dom-install", (fun () -> Js.QuoteLang.ThinDomRuntime.vmDomGlobalsQuotation)
       "quotelang-vm-turn-install", (fun () -> Js.QuoteLang.BrowserVmTurnRuntime.globalsQuotation)
       "quotelang-element-interfaces-install", (fun () -> Js.QuoteLang.ThinDomRuntime.elementInterfacesQuotation)
       "quotelang-timer-tick", (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation)
       "quotelang-timer-browser-task-tick", (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerBrowserTaskTickQuotation)
       "browser-ring-event", (fun () -> Js.QuoteLang.BrowserNetworkRuntime.ringEventDispatchQuotation) |]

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

let private installPromiseTimerYieldQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let deferThunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-promise-defer-timer-reactions"
            (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseDeferTimerReactionsQuotation)
    let restoreThunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-promise-restore-timer-reactions"
            (fun () -> Js.QuoteLang.BrowserPromiseRuntime.promiseRestoreTimerReactionsQuotation)
    deferPromiseReactionsForTimerYieldImpl <-
        fun () ->
            Js.Compile.Compile.runWithHeapNamed "quotelang-promise-defer-timer-reactions" deferThunk |> ignore
            Js.Compile.BridgeClass.syncAllocPtr()
    restorePromiseReactionsForTimerYieldImpl <-
        fun () ->
            Js.Compile.Compile.runWithHeapNamed "quotelang-promise-restore-timer-reactions" restoreThunk |> ignore
            Js.Compile.BridgeClass.syncAllocPtr()

/// Thin-DOM probe: install the native-enqueue globals (ThinDomRuntime), reset
/// the command ring, seed the body root id, and bind the applier factory. This is
/// a direct smoke entry for the ring -> applier pipe. The browser runtime uses
/// the same ThinDomRuntime surface by default.
let installThinDomProbe (root: Browser.MutableDom.DomNode) (factory: Browser.MutableDom.NodeFactory) : unit =
    let jit = Js.Program.ensureJitInitialized()
    let thunk, _ = getQuoteLangThunk jit "quotelang-thin-dom-probe" (fun () -> Js.QuoteLang.ThinDomRuntime.thinDomProbeQuotation)
    Js.Compile.Compile.runWithHeapNamed "quotelang-thin-dom-probe" thunk |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()
    Browser.DomCommandRing.reset ()
    Browser.DomCommandRing.seedBody root |> ignore
    Browser.DomCommandRing.setFactory factory

let private installTestReportQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-test-report-install" (fun () -> Js.QuoteLang.BrowserTestRuntime.testReportGlobalsQuotation)

let private compileTimerQuoteLangTick (jit: Js.Asm.Jit.JitCompiler) =
    let thunk, _ = getQuoteLangThunk jit "quotelang-timer-tick" (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation)
    thunk

let private compileTimerBrowserTaskQuoteLangTick (jit: Js.Asm.Jit.JitCompiler) =
    let thunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-timer-browser-task-tick"
            (fun () -> Js.QuoteLang.BrowserTimerRuntime.timerBrowserTaskTickQuotation)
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

type MediaEventKind = {
    Handle: int
    Generation: int
    EventCode: int
    ReadyState: int
    NetworkState: int
    ErrorCode: int
    Message: string
}

let mutable private wsConnections = new App.DocumentSocketServices.Session(onReady = wakeHostWait)
let mutable private wsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
let mutable private nextWsId = 1
let mutable private mediaEvents = System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()
// Media element handle -> load generation. A new src load or MediaSource attach starts a new
// generation; queued events of an earlier one are dropped (the browser aborts that load).
let private mediaLoadGenerations = System.Collections.Concurrent.ConcurrentDictionary<int, int>()

let private mediaLoadGeneration handle =
    match mediaLoadGenerations.TryGetValue(handle) with
    | true, generation -> generation
    | _ -> 0

let private startMediaLoadGeneration handle =
    mediaLoadGenerations.AddOrUpdate(handle, 1, fun _ generation -> generation + 1) |> ignore

// WebRTC state — events come from Platform.WebRtcManager, consumed by JS builtins
let mutable private rtcEvents = System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>()
let mutable private rtcSession = Platform.WebRtcManager.Session()


let private enqueueMediaEvent handle eventCode readyState networkState errorCode message =
    mediaEvents.Enqueue({
        Handle = handle
        Generation = mediaLoadGeneration handle
        EventCode = eventCode
        ReadyState = readyState
        NetworkState = networkState
        ErrorCode = errorCode
        Message = if isNull message then "" else message
    })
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
    // This RTC implementation has no answer generation; preserve the empty result.
    let sdp = match nativeServices with Some services -> services.RtcCreateAnswer pcId | None -> ""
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

// Ring buffer event polling state
let mutable private currentRegion : Browser.SharedMemory.SharedRegion option = None
let mutable private currentPayload : byte[] = [||]
let mutable private currentEventTypeForJs = 0
let mutable private ringBuiltinsRegistered = false
let mutable private drainBrowserEventsImpl : (unit -> unit) = fun () -> ()
let mutable private dispatchPrimitiveRingEventImpl : (unit -> unit) = fun () -> ()
let mutable private runRuntimeEventLoopImpl : (int -> unit) = fun _ -> ()
let mutable private runBrowserTaskEventLoopImpl : (int -> unit) = fun _ -> ()
let mutable private hostAsyncReadyProbe : (unit -> bool) = fun () -> false
/// Set to true by JS when an event's default is prevented (reset before each dispatch)
let mutable private lastEventDefaultPrevented = false

let private mediaStateLock = obj()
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

/// Per-tab bridge state snapshot
type BridgeTabState = {
    CanvasByCtxBits: System.Collections.Generic.Dictionary<int64, CanvasState>
    CanvasFBsByNodeId: System.Collections.Generic.Dictionary<int, R.Framebuffer>
    HostTimerCount: int
    HostTimerMinDeadline: int64
    HostBrowserTaskMinDeadline: int64
    HostTimerBaseTimestamp: int64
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
    TotalFetchesStarted: int
    TotalFetchesCompleted: int
    WsConnections: App.DocumentSocketServices.Session
    WsEvents: System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>
    NextWsId: int
    MediaSession: App.DocumentMediaServices.Session
    MediaEvents: System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>
    VmWindow: VmWindowState option
    WasmRealm: App.BrowserWasm.Realm option
    RtcSession: Platform.WebRtcManager.Session
    RtcEvents: System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>
}

/// Save current module-level bridge state into a snapshot
let saveBridgeState () : BridgeTabState = {
    CanvasByCtxBits = canvasByCtxBits
    CanvasFBsByNodeId = canvasFBsByNodeId
    HostTimerCount = lock hostTimerLock (fun () -> hostTimerCount)
    HostTimerMinDeadline = lock hostTimerLock (fun () -> hostTimerMinDeadline)
    HostBrowserTaskMinDeadline = lock hostTimerLock (fun () -> hostBrowserTaskMinDeadline)
    HostTimerBaseTimestamp = hostTimerBaseTimestamp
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
    TotalFetchesStarted = totalFetchesStarted
    TotalFetchesCompleted = totalFetchesCompleted
    WsConnections = wsConnections
    MediaSession = mediaSession
    WsEvents = wsEvents
    NextWsId = nextWsId
    VmWindow = vmWindowState
    WasmRealm = App.BrowserWasm.capture()
    MediaEvents = mediaEvents
    RtcSession = rtcSession
    RtcEvents = rtcEvents
}

/// Restore module-level bridge state from a snapshot
let restoreBridgeState (s: BridgeTabState) =
    canvasByCtxBits <- s.CanvasByCtxBits
    canvasFBsByNodeId <- s.CanvasFBsByNodeId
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
        hostBrowserTaskMinDeadline <- s.HostBrowserTaskMinDeadline)
    armManagedTimerWake()
    fetchTasks <- s.FetchTasks
    completedFetches <- s.CompletedFetches
    announcedFetchResponses <- s.AnnouncedFetchResponses
    liveFetchBodyChainRefs <- s.LiveFetchBodyChainRefs
    fetchBaseUrl <- s.FetchBaseUrl
    pendingHostBufferBuilders <- System.Collections.Generic.Dictionary<int, PendingUtf8Buffer>()
    nextHostBufferBuilderId <- 0
    totalFetchesStarted <- s.TotalFetchesStarted
    totalFetchesCompleted <- s.TotalFetchesCompleted
    wsConnections <- s.WsConnections
    wsEvents <- s.WsEvents
    mediaSession <- s.MediaSession
    vmWindowState <- s.VmWindow
    App.BrowserWasm.restore s.WasmRealm
    vmTimerDeferralOwned <- s.VmWindow.IsSome
    nextWsId <- s.NextWsId
    mediaEvents <- s.MediaEvents
    rtcSession <- s.RtcSession
    rtcEvents <- s.RtcEvents

/// Create a fresh (empty) bridge state for a new tab
let freshBridgeState () : BridgeTabState = {
    CanvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
    CanvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
    HostTimerCount = 0
    HostTimerMinDeadline = -1L
    HostBrowserTaskMinDeadline = -1L
    HostTimerBaseTimestamp = System.Diagnostics.Stopwatch.GetTimestamp()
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
    TotalFetchesStarted = 0
    TotalFetchesCompleted = 0
    WsConnections = new App.DocumentSocketServices.Session(onReady = wakeHostWait)
    WsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    MediaSession = new App.DocumentMediaServices.Session()
    NextWsId = 1
    VmWindow = None
    WasmRealm = None
    MediaEvents = System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()
    RtcSession = Platform.WebRtcManager.Session()
    RtcEvents = System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>()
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
    (s.MediaSession :> System.IDisposable).Dispose()

let releaseCurrentManagedResponseBuffers () : unit =
    App.BrowserWasm.disposeActive()
    for result in completedFetches do
        releaseFetchResultBuffer result
    completedFetches.Clear()
    announcedFetchResponses.Clear()
    timerCallbackFetchYieldDeadlineMs <- 0L
    clearDeferredTimerMicrotasks()
    releaseLiveFetchBodyChains()
    pendingHostBufferBuilders.Clear()
    nextHostBufferBuilderId <- 0

let private parseCanvasColor (s: string) : R.Color =
    match Browser.StyleService.parseColorValue s with
    | Some (r, g, b, a) -> R.Color.rgba r g b a
    | None -> R.Color.black

let private renderCmd (state: CanvasState) (cmd: Rbt.Renderer.Cmd) =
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
            Rbt.Renderer.Cmd.Group(m, alpha, [cmd])
    Rbt.Renderer.Raster.dispatch state.Framebuffer wrapped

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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_fetch_body_retain"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if retainFetchBodyChainForJs (int chainId) then chainId else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_fetch_body_release"
        (Js.Compile.Compile.DomUnaryDelegate(fun chainId ->
            if releaseFetchBodyChainFromJs (int chainId) then 1L else 0L))

let private installFetchAndXhrRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        registerFetchAndXhrPrimitiveBuiltins jit
        installFetchQuoteLangRuntimeGlobals jit
    with ex ->
        eprintfn "[fetch-xhr-surface] install failed: %s" ex.Message

let private registerEventLoopPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerSharedBufferPrimitiveBuiltins jit
    Js.Compile.Compile.initEventLoopBoundary jit
    hostTimerBaseTimestamp <- System.Diagnostics.Stopwatch.GetTimestamp()
    Js.Compile.Compile.registerManagedPrimitiveI64ResultBuiltin0 jit "browser_host_now_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostNowMs()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_event_loop_budget_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostEventLoopBudgetMs))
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
    installPromiseTimerYieldQuoteLangRuntimeGlobals jit
    Js.Compile.BaselineV4.invalidateAllICSlots()
    let eventLoopDriver = compileTimerQuoteLangTick jit
    let browserTaskDriver = compileTimerBrowserTaskQuoteLangTick jit
    runRuntimeEventLoopImpl <-
        fun maxMs ->
            hostEventLoopBudgetMs <- max 0L (int64 maxMs)
            try
                ignore (Js.Compile.Compile.runWithHeapNamed "browser-event-loop" eventLoopDriver)
            finally
                hostEventLoopBudgetMs <- 0L
    runBrowserTaskEventLoopImpl <-
        fun maxMs ->
            hostEventLoopBudgetMs <- max 0L (int64 maxMs)
            try
                ignore (Js.Compile.Compile.runWithHeapNamed "browser-event-loop.browser-task" browserTaskDriver)
            finally
                hostEventLoopBudgetMs <- 0L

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
        eprintfn "[websocket-surface] install failed: %s" ex.Message

let private registerWebRtcPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerSharedBufferPrimitiveBuiltins jit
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

let private installWebRtcRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        registerWebRtcPrimitiveBuiltins jit
        installWebRtcQuoteLangRuntimeGlobals jit
    with ex ->
        eprintfn "[webrtc-surface] install failed: %s" ex.Message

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
        eprintfn "[test-report-surface] install failed: %s" ex.Message


let resetFetches () =
    for result in completedFetches do
        releaseFetchResultBuffer result
    releasePendingFetchTasks fetchTasks replayFetchTasks
    // Old producers retain the abandoned queue, never the replacement world's queue.
    readyFetchIds <- System.Collections.Concurrent.ConcurrentQueue<int>()
    completedFetches.Clear()
    announcedFetchResponses.Clear()
    timerCallbackFetchYieldDeadlineMs <- 0L
    clearDeferredTimerMicrotasks()
    releaseLiveFetchBodyChains()
    pendingHostBufferBuilders.Clear()
    nextHostBufferBuilderId <- 0
    totalFetchesStarted <- 0
    totalFetchesCompleted <- 0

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

let hasPendingFetches () = fetchTasks.Count > 0 || replayFetchTasks.Count > 0 || completedFetches.Count > 0
let hasPendingMediaEvents () = not mediaEvents.IsEmpty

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

// ============================================================================
// <img> load / error events
// ============================================================================
// An <img> starts its load when it gets a src: the parsed tree when the page's
// DOM is installed, and the ring's src set / remove, innerHTML and cloneNode
// after that (DomCommandRing.setImageSourceHook). The fetch and decode run on
// background threads (ImageLoader / Platform.ImageDecode); when the URL's result
// is final, every element waiting on it gets its state (loaded or broken, natural
// size) and a queued event, which sweepImageEventsToRing hands to JS on the event
// loop thread as a media-channel event (code 8 = load, 9 = error). A new src starts
// a new generation; events of an earlier one are dropped, so each src value fires
// load or error at most once.

type private ImageElementState() =
    member val Url = "" with get, set
    member val Generation = 0 with get, set
    /// 0 = no src, 1 = loading, 2 = loaded, 3 = broken.
    member val Status = 0 with get, set
    member val Width = 0 with get, set
    member val Height = 0 with get, set

type private ImageElementEvent = {
    Node: Browser.MutableDom.DomNode
    Generation: int
    Loaded: bool
    Width: int
    Height: int
}

let private imageLock = obj()
let private imageStates = System.Runtime.CompilerServices.ConditionalWeakTable<Browser.MutableDom.DomNode, ImageElementState>()
let private imageWaiters = Dictionary<string, ResizeArray<Browser.MutableDom.DomNode * int>>(StringComparer.Ordinal)
let private imageEvents = System.Collections.Concurrent.ConcurrentQueue<ImageElementEvent>()
let mutable private nextImageGeneration = 0
let mutable private imageEventHandles : Browser.NativeBridge.HandleTable option = None
let mutable private imageListenersInstalled = false

let private imageUrlHasScheme (url: string) =
    url.Length > 1
    && Char.IsLetter url.[0]
    && (let colon = url.IndexOf(':')
        colon > 0
        && Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '+' || c = '-' || c = '.') (url.Substring(0, colon)))

/// The URL an <img> src loads: an absolute src as written (the key layout and
/// paint load it under), a relative one against the page URL.
let private resolveImageElementUrl (raw: string) =
    let text = raw.Trim()
    if text = "" || imageUrlHasScheme text then text
    else
        match Uri.TryCreate(fetchBaseUrl, UriKind.Absolute) with
        | true, baseUri ->
            match Uri.TryCreate(baseUri, text) with
            | true, resolved -> resolved.AbsoluteUri
            | _ -> text
        | _ -> text

/// The final outcome of a URL's load, or None while it is still loading:
/// (status, width, height), status 2 = loaded, 3 = broken, 4 = blocked (broken, no event).
let private imageUrlOutcome (url: string) : (int * int * int) option =
    if Browser.ImageLoader.isSvgUrl url then
        match Browser.ImageLoader.loadSvgContent url with
        | Ok _ ->
            let w, h = Browser.ImageLoader.getImageSizeForLayout url |> Option.defaultValue (0, 0)
            Some (2, w, h)
        | Error _ -> Some (3, 0, 0)
    else
        match Browser.ImageLoader.loadImage url with
        | Ok fb -> Some (2, fb.W, fb.H)
        | Error "loading" -> None
        | Error "blocked" -> Some (4, 0, 0)
        | Error _ -> Some (3, 0, 0)

let private settleImageUrl (url: string) (status: int, width: int, height: int) =
    let waiting =
        lock imageLock (fun () ->
            match imageWaiters.TryGetValue url with
            | true, list ->
                imageWaiters.Remove url |> ignore
                list.ToArray()
            | _ -> [||])
    let mutable queued = false
    // The element's state changes in the task that fires its load / error event
    // (sweepImageEventsToRing), as the spec's "update the image data" does: script
    // never sees `complete` / naturalWidth / a decode() outcome before that event.
    // A decode() called while the load is still pending waits for the event, so its
    // promise settles after the event's listeners have run. A blocked load fires
    // no event and is final at once.
    let deferred = status <> 4 && currentRegion.IsSome && imageEventHandles.IsSome
    for node, generation in waiting do
        let fire =
            lock imageLock (fun () ->
                match imageStates.TryGetValue node with
                | true, state when state.Generation = generation && state.Status = 1 ->
                    if not deferred then
                        state.Status <- (if status = 2 then 2 else 3)
                        state.Width <- (if status = 2 then width else 0)
                        state.Height <- (if status = 2 then height else 0)
                    status <> 4
                | _ -> false)
        if fire then
            imageEvents.Enqueue
                { Node = node; Generation = generation; Loaded = (status = 2)
                  Width = (if status = 2 then width else 0); Height = (if status = 2 then height else 0) }
            queued <- true
    if queued then wakeHostWait ()

/// A background load of `url` ended (decode done, download failed): settle the
/// elements waiting on it. Called on decode / download threads.
let private onImageUrlFinished (url: string) =
    let waited = lock imageLock (fun () -> imageWaiters.ContainsKey url)
    if waited then
        try
            match imageUrlOutcome url with
            | Some outcome -> settleImageUrl url outcome
            | None -> ()
        with _ -> settleImageUrl url (3, 0, 0)

/// Ask for a URL's outcome off the JS thread. A few dedicated threads, not the thread
/// pool: in synchronous (headless) mode loadImage blocks on the download.
let private imageLoadQueue = new System.Collections.Concurrent.BlockingCollection<string>()

let private imageLoadWorker () =
    for url in imageLoadQueue.GetConsumingEnumerable() do
        try
            match imageUrlOutcome url with
            | Some outcome -> settleImageUrl url outcome
            | None ->
                // A load that cannot finish asynchronously (decoder not started) is
                // final on the second ask; otherwise the decode / download listener settles it.
                match imageUrlOutcome url with
                | Some outcome -> settleImageUrl url outcome
                | None -> ()
        with _ -> settleImageUrl url (3, 0, 0)

do
    for i in 1 .. 4 do
        let thread = System.Threading.Thread(imageLoadWorker)
        thread.IsBackground <- true
        thread.Name <- sprintf "img-element-load-%d" i
        thread.Start()

/// Start (or re-arm) the load of an <img>'s current src. JS / event loop thread.
let private startImageElementLoad (node: Browser.MutableDom.DomNode) =
    let src = Browser.ImageSource.selectForNode node
    let started =
        lock imageLock (fun () ->
            let state = imageStates.GetValue(node, fun _ -> ImageElementState())
            match src with
            | None ->
                // No src: nothing to load; a pending load of an earlier src is abandoned.
                nextImageGeneration <- nextImageGeneration + 1
                state.Url <- ""
                state.Generation <- nextImageGeneration
                state.Status <- 0
                state.Width <- 0
                state.Height <- 0
                None
            | Some raw ->
                let url = resolveImageElementUrl raw
                if state.Generation > 0 && state.Status <> 0 && state.Url = url then
                    None
                else
                    nextImageGeneration <- nextImageGeneration + 1
                    state.Url <- url
                    state.Generation <- nextImageGeneration
                    state.Status <- 1
                    state.Width <- 0
                    state.Height <- 0
                    match imageWaiters.TryGetValue url with
                    | true, list -> list.Add((node, state.Generation))
                    | _ ->
                        let list = ResizeArray<Browser.MutableDom.DomNode * int>()
                        list.Add((node, state.Generation))
                        imageWaiters.[url] <- list
                    Some url)
    match started with
    | Some "" ->
        // An empty src fails at once, as in a browser.
        settleImageUrl "" (3, 0, 0)
    | Some url -> imageLoadQueue.Add url
    | None -> ()

/// complete / naturalWidth / naturalHeight of an <img>, packed as
/// (status <<< 40) ||| (width <<< 20) ||| height (DomCommandRing.imageStateFlush).
let private imageElementState (node: Browser.MutableDom.DomNode) : int64 =
    let read () =
        lock imageLock (fun () ->
            match imageStates.TryGetValue node with
            | true, state when state.Generation > 0 -> Some (state.Status, state.Width, state.Height)
            | _ -> None)
    let current =
        match read () with
        | Some s -> Some s
        | None ->
            // An <img> no hook has seen (inserted by a path without one): start it now.
            match node.kind with
            | Browser.MutableDom.ElementNode("img", _, _, _) when (Browser.ImageSource.selectForNode node).IsSome ->
                startImageElementLoad node
                read ()
            | _ -> None
    match current with
    | Some (status, width, height) ->
        (int64 status <<< 40) ||| (int64 (min width 0xFFFFF) <<< 20) ||| int64 (min height 0xFFFFF)
    | None -> 0L

/// Bind image loads to a newly installed page: drop the previous page's state and
/// queued events, and start the load of every parsed <img> that has a src.
let private resetImageElementLoads (handles: Browser.NativeBridge.HandleTable) (root: Browser.MutableDom.DomNode) =
    if not imageListenersInstalled then
        imageListenersInstalled <- true
        Platform.ImageDecode.setDecodedListener onImageUrlFinished
        Browser.ImageLoader.onLoadSettled <- onImageUrlFinished
    lock imageLock (fun () ->
        imageWaiters.Clear()
        imageStates.Clear())
    imageEvents.Clear()
    imageEventHandles <- Some handles
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode("img", _, _, _) when (Browser.ImageSource.selectForNode node).IsSome ->
            startImageElementLoad node
        | _ -> ()
        for child in node.children do walk child
    walk root

let sweepImageEventsToRing () : bool =
    match currentRegion, imageEventHandles with
    | Some region, Some handles when not imageEvents.IsEmpty ->
        let mutable wrote = false
        let mutable keepWriting = true
        while keepWriting do
            match imageEvents.TryPeek() with
            | false, _ -> keepWriting <- false
            | true, ev ->
                let current =
                    lock imageLock (fun () ->
                        match imageStates.TryGetValue ev.Node with
                        | true, state -> state.Generation = ev.Generation
                        | _ -> false)
                if not current then
                    let mutable dropped = Unchecked.defaultof<ImageElementEvent>
                    imageEvents.TryDequeue(&dropped) |> ignore
                else
                    let handle = handles.GetOrAllocate ev.Node
                    if Browser.NativeBridge.sendMediaEvent region handle (if ev.Loaded then 8us else 9us) 0 0 0 "" then
                        // The outcome becomes visible with its event (settleImageUrl).
                        lock imageLock (fun () ->
                            match imageStates.TryGetValue ev.Node with
                            | true, state when state.Generation = ev.Generation && state.Status = 1 ->
                                state.Status <- (if ev.Loaded then 2 else 3)
                                state.Width <- ev.Width
                                state.Height <- ev.Height
                            | _ -> ())
                        let mutable dequeued = Unchecked.defaultof<ImageElementEvent>
                        imageEvents.TryDequeue(&dequeued) |> ignore
                        wrote <- true
                    else
                        keepWriting <- false
        wrote
    | _ -> false

let sweepMediaEventsToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
        if mediaEvents.IsEmpty then false
        else
            let mutable wrote = false
            let mutable keepWriting = true
            while keepWriting do
                match mediaEvents.TryPeek() with
                | false, _ -> keepWriting <- false
                | true, ev when ev.Generation <> mediaLoadGeneration ev.Handle ->
                    let mutable dropped = Unchecked.defaultof<MediaEventKind>
                    mediaEvents.TryDequeue(&dropped) |> ignore
                | true, ev ->
                    if Browser.NativeBridge.sendMediaEvent region ev.Handle (uint16 ev.EventCode) ev.ReadyState ev.NetworkState ev.ErrorCode ev.Message then
                        let mutable dequeued = Unchecked.defaultof<MediaEventKind>
                        mediaEvents.TryDequeue(&dequeued) |> ignore
                        wrote <- true
                    else
                        keepWriting <- false
            wrote

let resetWebSockets () =
    nativeServices |> Option.iter (fun services -> services.SocketReset())
    (wsConnections :> System.IDisposable).Dispose()
    wsConnections <- new App.DocumentSocketServices.Session(onReady = wakeHostWait)
    for _, kind in wsEvents.ToArray() do releaseWsEventBuffers kind
    wsEvents.Clear()
    wsEvents <- System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    nextWsId <- 1

let hasPendingWebSocketEvents () = not wsEvents.IsEmpty || (nativeServices.IsNone && wsConnections.TryPeekEvent().IsSome)

let private hasOverdueHostTimer () =
    lock hostTimerLock (fun () ->
        hostTimerMinDeadline >= 0L && hostTimerMinDeadline <= hostNowMs())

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
    || (if vmTimerDeferralOwned then vmTimerFetchYieldActive() else timerCallbackFetchYieldActive())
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
                if Browser.NativeBridge.sendRtcEvent region pcHandle subType then
                    let mutable dequeued = Unchecked.defaultof<int * Platform.WebRtcManager.RtcEventKind>
                    rtcEvents.TryDequeue(&dequeued) |> ignore
                    wrote <- true
                else keepWriting <- false
        wrote

// ============================================================================
// Ring buffer event polling builtins + sweep/tick infrastructure
// ============================================================================

let mutable private vmEventLoop = false

/// Sweep all async completions into the Browser→JS ring buffer.
let sweepAsyncToRing () : bool =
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
    // Timers are owned by the JS runtime loop. The host only waits; it does not
    // send timer-fired messages or invoke timer callbacks.
    let t = false
    let f = sweepFetchesToRing ()
    let w = sweepWsEventsToRing ()
    let m = if vmEventLoop then false else sweepMediaEventsToRing ()
    let i = if vmEventLoop then false else sweepImageEventsToRing ()
    let r = sweepRtcEventsToRing ()
    t || f || w || m || i || r

/// Check if there is any pending async work that might produce events.
let hasPendingWork () : bool =
    timerEntryCount() > 0
    || fetchTasks.Count > 0
    || replayFetchTasks.Count > 0
    || completedFetches.Count > 0
    || hasPendingWebSocketEvents()
    || not mediaEvents.IsEmpty
    || not imageEvents.IsEmpty
    || (nativeServices.IsNone && rtcSession.HasPendingEvents)
    || not rtcEvents.IsEmpty

/// Ready work, not merely a request which might still be in flight.
let hasReadyWork () : bool =
    hasOverdueHostTimer()
    || not readyFetchIds.IsEmpty
    || completedFetches.Count > 0
    || hasPendingWebSocketEvents()
    || not rtcEvents.IsEmpty
    || (nativeServices.IsNone && rtcSession.HasPendingEvents)
    || not mediaEvents.IsEmpty
    || not imageEvents.IsEmpty

let hasDueTimers () : bool =
    hasOverdueHostTimer()

let private hasDueBrowserTaskTimers () : bool =
    lock hostTimerLock (fun () ->
        hostBrowserTaskMinDeadline >= 0L && hostBrowserTaskMinDeadline <= hostNowMs())

let nextTimerDueInMs () : int64 option =
    lock hostTimerLock (fun () ->
        if hostTimerMinDeadline < 0L then None
        else Some (hostTimerMinDeadline - hostNowMs()))

let hasTimerDueWithin (windowMs: int) : bool =
    let windowMs = int64 (max 0 windowMs)
    match nextTimerDueInMs() with
    | Some dueMs -> dueMs <= windowMs
    | None -> false

let pendingWorkSummary () : string =
    let timerDetails =
        lock hostTimerLock (fun () ->
            if hostTimerCount = 0 then ""
            else sprintf " next=%+dms" (hostTimerMinDeadline - hostNowMs()))
    sprintf "timers=%d%s fetch=%d/%d/%d/%d wsEvents=%b mediaEvents=%b"
        (timerEntryCount())
        timerDetails
        (fetchTasks.Count + replayFetchTasks.Count)
        completedFetches.Count
        totalFetchesStarted
        totalFetchesCompleted
        (not wsEvents.IsEmpty)
        (not mediaEvents.IsEmpty)

/// Set the current shared region (called during bridge setup).
let setCurrentRegion (region: Browser.SharedMemory.SharedRegion) =
    currentRegion <- Some region

let currentBridgeRegion () = currentRegion
let restoreBridgeRegion region = currentRegion <- region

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

let runMicrotaskCheckpointIfSafe maxIterations =
    if not (timerCallbackFetchYieldActive()) then
        restoreDeferredTimerMicrotasks()
        performBridgeMicrotaskCheckpoint maxIterations

let private runTickStage trace label action =
    if trace then
        let start = timestamp()
        eprintfn "[bridge-tick] %s start pending=%s" label (pendingWorkSummary())
        try
            action()
            eprintfn "[bridge-tick] %s done elapsed=%dms pending=%s" label (elapsedMs start) (pendingWorkSummary())
        with ex ->
            eprintfn "[bridge-tick] %s failed elapsed=%dms error=%s pending=%s" label (elapsedMs start) ex.Message (pendingWorkSummary())
            reraise()
    else
        action()

let private eventLoopPerfThresholdMs () =
    match System.Environment.GetEnvironmentVariable("BROWSER_EVENT_LOOP_HOT_MS") with
    | null
    | "" -> 250L
    | raw ->
        match Int64.TryParse raw with
        | true, value -> value
        | _ -> 250L

/// Runs one labelled step of the post-script / lifecycle drain (the label names
/// the step for the reader; the per-step perf summary was removed).
let private runWithEventLoopLabel (_label: string) (action: unit -> 'T) : 'T = action ()

let private runRuntimeEventLoopLabelled (_label: string) maxMs =
    runRuntimeEventLoopImpl maxMs

let private drainBrowserTaskTimersWithoutPageTimers (label: string) : bool =
    if hasDueBrowserTaskTimers() then
        let traceTick = envFlag "JS_TRACE_BRIDGE_TICK"
        runTickStage traceTick label (fun () -> runBrowserTaskEventLoopImpl 5)
        true
    else
        false

let private drainReadyAsyncEventsWithoutTimers (label: string) : bool =
    let traceTick = envFlag "JS_TRACE_BRIDGE_TICK"
    let mutable swept = false
    runTickStage traceTick (label + ".sweep-async") (fun () ->
        swept <- sweepAsyncToRing())
    if swept then
        if readDeferredTimerMicrotaskHead() <> 0L then
            deferPromiseReactionsForTimerYieldImpl()
        runTickStage traceTick (label + ".drain-browser-events") drainBrowserEventsImpl
        runTickStage traceTick (label + ".microtask-checkpoint") (fun () -> performBridgeMicrotaskCheckpoint 1000)
        restoreDeferredTimerMicrotasks()
        true
    else
        false

let private runMicrotasksAfterBrowserEvents traceTick label sweptAsync =
    if timerCallbackFetchYieldActive() then
        if sweptAsync then
            if readDeferredTimerMicrotaskHead() <> 0L then
                deferPromiseReactionsForTimerYieldImpl()
            runTickStage traceTick label (fun () -> performBridgeMicrotaskCheckpoint 1000)
            restoreDeferredTimerMicrotasks()
        elif traceTick then
            eprintfn "[bridge-tick] skip %s for timer fetch yield pending=%s" label (pendingWorkSummary())
    else
        restoreDeferredTimerMicrotasks()
        runTickStage traceTick label (fun () -> performBridgeMicrotaskCheckpoint 1000)

/// Drain queued async/browser events through the runtime-owned event edge.
let runTickWithBudget (runtimeEventLoopBudgetMs: int) =
    let traceTick = envFlag "JS_TRACE_BRIDGE_TICK"
    let tickStart = timestamp()
    try
        if traceTick then
            eprintfn "[bridge-tick] run start pending=%s" (pendingWorkSummary())
        let mutable sweptAsync = false
        runTickStage traceTick "sweep-async" (fun () -> sweptAsync <- sweepAsyncToRing())
        runTickStage traceTick "drain-browser-events" drainBrowserEventsImpl
        runMicrotasksAfterBrowserEvents traceTick "microtask-checkpoint-after-events" sweptAsync
        drainReadyAsyncEventsWithoutTimers "pre-runtime-ready-async" |> ignore
        runTickStage traceTick "runtime-event-loop" (fun () -> runRuntimeEventLoopLabelled "runtime-event-loop" (max 0 runtimeEventLoopBudgetMs))
        drainReadyAsyncEventsWithoutTimers "post-runtime-ready-async" |> ignore
        if not (timerCallbackFetchYieldActive()) then
            restoreDeferredTimerMicrotasks()
            runTickStage traceTick "microtask-checkpoint" (fun () -> performBridgeMicrotaskCheckpoint 1000)
        elif traceTick then
            eprintfn "[bridge-tick] skip microtask-checkpoint for timer fetch yield pending=%s" (pendingWorkSummary())
        logAsyncTypeErrorDiagIfChanged "runTick"
        // Thin-DOM: turn boundary — apply pending command-ring mutations + drops.
        if not vmEventLoop then Browser.DomCommandRing.flushIfPending ()
        if traceTick then
            eprintfn "[bridge-tick] run done elapsed=%dms pending=%s" (elapsedMs tickStart) (pendingWorkSummary())
    with ex ->
        if envFlag "JS_BRIDGE_TRACE_TICK_ERRORS" || traceTick then
            eprintfn "[js-bridge] runTick error after %dms: %s" (elapsedMs tickStart) ex.Message

/// Default short pump used by interactive/event-dispatch paths.
let runTick () =
    runTickWithBudget 5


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

let private browserToJsEventName eventType =
    match eventType with
    | 16 -> "MouseEvent"
    | 17 -> "KeyboardEvent"
    | 18 -> "FocusEvent"
    | 19 -> "InputEvent"
    | 20 -> "WheelEvent"
    | 21 -> "ResizeEvent"
    | 22 -> "ScrollEvent"
    | 23 -> "TimerFired"
    | 24 -> "CustomEvent"
    | 25 -> "LifecycleEvent"
    | 96 -> "FetchResponse"
    | 98 -> "WsEvent"
    | 100 -> "MediaEvent"
    | _ -> "Unknown"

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
        getQuoteLangThunk jit "browser-ring-event" (fun () -> Js.QuoteLang.BrowserNetworkRuntime.ringEventDispatchQuotation)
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
                releaseFetchResultBuffer result
                released <- true
            else
                remaining.Enqueue(result)
        completedFetches <- remaining
        if not released then
            announcedFetchResponses.Remove(fetchId) |> ignore
        timerCallbackFetchYieldDeadlineMs <- 0L
    vmSweepAsyncImpl <- fun () ->
        vmEventLoop <- true
        try if sweepAsyncToRing() then 1L else 0L
        finally vmEventLoop <- false
    vmNextEventImpl <- fun () ->
        match currentRegion with
        | Some region ->
            match Browser.NativeBridge.readNextBrowserToJsEvent region with
            | Some (eventType, payload) ->
                currentPayload <- payload
                currentEventTypeForJs <- int eventType
                lastEventDefaultPrevented <- false
                int64 currentEventTypeForJs
            | None ->
                currentPayload <- [||]
                currentEventTypeForJs <- 0
                0L
        | None ->
            currentPayload <- [||]
            currentEventTypeForJs <- 0
            0L
    vmFinishEventImpl <- fun () ->
        match currentEventTypeForJs with
        | 96 -> discardCompletedFetchForEvent (readCurrentPayloadI32 0)
        | 98 -> releaseWsEventBufferFromPayload currentPayload
        | _ -> ()
        currentPayload <- [||]
        currentEventTypeForJs <- 0
        1L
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
        | 100 ->
            currentEventTypeForJs <- eventType
            dispatchCurrentEventWithPrimitiveDriver ()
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
            let traceEvents = envFlag "JS_TRACE_BRIDGE_EVENT_PERF" || envFlag "JS_TRACE_BRIDGE_TICK"
            let eventHotMs = eventLoopPerfThresholdMs()
            while evType > 0 && rounds < 500 do
                rounds <- rounds + 1
                match evType with
                | 16 | 17 | 18 | 19 | 20 | 21 | 22 | 23 | 24 | 25 | 96 | 98 | 100 ->
                    if traceEvents then
                        let payloadLen = currentPayload.Length
                        let fetchId = if evType = 96 && payloadLen >= 4 then readCurrentPayloadI32 0 else 0
                        let pendingBefore = pendingWorkSummary()
                        let eventStart = timestamp()
                        try
                            dispatchCurrentEventType evType
                            let eventElapsed = elapsedMs eventStart
                            if evType = 96 || eventElapsed >= eventHotMs then
                                eprintfn
                                    "[bridge-event] round=%d type=%d/%s fetchId=%d payload=%d elapsed=%dms pendingBefore=%s pendingAfter=%s"
                                    rounds
                                    evType
                                    (browserToJsEventName evType)
                                    fetchId
                                    payloadLen
                                    eventElapsed
                                    pendingBefore
                                    (pendingWorkSummary())
                        with ex ->
                            eprintfn
                                "[bridge-event] round=%d type=%d/%s failed elapsed=%dms error=%s pendingBefore=%s pendingAfter=%s"
                                rounds
                                evType
                                (browserToJsEventName evType)
                                (elapsedMs eventStart)
                                ex.Message
                                pendingBefore
                                (pendingWorkSummary())
                            reraise()
                    else
                        dispatchCurrentEventType evType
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


type MediaBridgeTestStats = {
    Creates: int
    Attaches: int
    Appends: int
    AppendBytes: int64
    Ends: int
    Plays: int
    Pauses: int
    LastNodeHandle: int
    LastMseId: int
}

let mutable private mediaBridgeCreates = 0
let mutable private mediaBridgeAttaches = 0
let mutable private mediaBridgeAppends = 0
let mutable private mediaBridgeAppendBytes = 0L
let mutable private mediaBridgeEnds = 0
let mutable private mediaBridgePlays = 0
let mutable private mediaBridgePauses = 0
let mutable private mediaBridgeLastNodeHandle = 0
let mutable private mediaBridgeLastMseId = 0

let resetMediaBridgeTestStats () =
    mediaBridgeCreates <- 0
    mediaBridgeAttaches <- 0
    mediaBridgeAppends <- 0
    mediaBridgeAppendBytes <- 0L
    mediaBridgeEnds <- 0
    mediaBridgePlays <- 0
    mediaBridgePauses <- 0
    mediaBridgeLastNodeHandle <- 0
    mediaBridgeLastMseId <- 0

let getMediaBridgeTestStats () = {
    Creates = mediaBridgeCreates
    Attaches = mediaBridgeAttaches
    Appends = mediaBridgeAppends
    AppendBytes = mediaBridgeAppendBytes
    Ends = mediaBridgeEnds
    Plays = mediaBridgePlays
    Pauses = mediaBridgePauses
    LastNodeHandle = mediaBridgeLastNodeHandle
    LastMseId = mediaBridgeLastMseId
}

let private traceMedia (message: string) =
    if envFlag "JS_TRACE_MEDIA" then
        eprintfn "[media] %s" message

let private resetVideoState () =
    lock mediaStateLock (fun () ->
        (mediaSession :> System.IDisposable).Dispose()
        mediaSession <- new App.DocumentMediaServices.Session())
    mediaLoadGenerations.Clear()
    mediaEvents <- System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()


let private mediaNodeIdForHandle (nodeHandle: int) =
    match currentHandleTable with
    | Some handles ->
        match handles.TryGetNode nodeHandle with
        | Some node -> node.id
        | None -> nodeHandle
    | None -> nodeHandle

let private mediaTagForHandle (nodeHandle: int) =
    match currentHandleTable with
    | Some handles ->
        match handles.TryGetNode nodeHandle with
        | Some node ->
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, _, _, _) -> Some tag
            | _ -> None
        | None -> None
    | None -> None


let private mediaMseCreateFromPrimitive () : int =
    let id = match nativeServices with Some services -> services.MediaCreate() | None -> mediaSession.Create()
    mediaBridgeCreates <- mediaBridgeCreates + 1
    mediaBridgeLastMseId <- id
    traceMedia (sprintf "mse-create mse=%d" id)
    id

let private mediaMseAttachFromPrimitive (nodeHandle: int) (mseId: int) : int =
    if nodeHandle > 0 && mediaSession.Contains mseId then
        let nodeId = mediaNodeIdForHandle nodeHandle
        startMediaLoadGeneration nodeHandle
        let bytes = mediaSession.Bytes mseId
        let sessionId =
            lock mediaStateLock (fun () ->
                let decoder = mediaSession.Attach(mseId, nodeId)
                mediaSession.VideoSessions.[nodeHandle] <- decoder
                decoder)
        mediaBridgeAttaches <- mediaBridgeAttaches + 1
        mediaBridgeLastNodeHandle <- nodeId
        mediaBridgeLastMseId <- mseId
        traceMedia (sprintf "mse-attach handle=%d node=%d mse=%d session=%d bytes=%d" nodeHandle nodeId mseId sessionId bytes)
        1
    else
        traceMedia (sprintf "mse-attach miss node=%d mse=%d" nodeHandle mseId)
        0

let private mediaMseAppendFromPrimitive (mseId: int) (chainId: int) : int =
    try
        try
            match Browser.SharedMemory.immutableBufferChainSegments chainId with
            | Some segments when
                (match nativeServices with
                 | Some services -> services.MediaAppend mseId segments
                 | None -> mediaSession.Append(mseId, segments)) ->
                let bytesWritten = segments |> List.sumBy (fun segment -> int64 segment.Count)
                mediaBridgeAppends <- mediaBridgeAppends + 1
                mediaBridgeAppendBytes <- mediaBridgeAppendBytes + bytesWritten
                mediaBridgeLastMseId <- mseId
                traceMedia (sprintf "mse-append mse=%d chain=%d bytes=%d" mseId chainId bytesWritten)
                1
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

let private mediaDirectSrcShouldSkip (url: string) =
    System.String.IsNullOrWhiteSpace(url)
    || url.StartsWith("blob:", System.StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("javascript:", System.StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("about:", System.StringComparison.OrdinalIgnoreCase)

/// A src load on a media element. There is no decoder, so the resource is not
/// fetched: the load ends as in a browser without the codec, with loadstart, then
/// error (MEDIA_ERR_SRC_NOT_SUPPORTED, NETWORK_NO_SOURCE, HAVE_NOTHING).
let private mediaLoadSrcFromPrimitive (nodeHandle: int) (urlChainId: int) : int =
    let url = takeUtf8ChainString urlChainId
    if nodeHandle <= 0 || mediaDirectSrcShouldSkip url then
        traceMedia (sprintf "direct-src skip node=%d url=%s" nodeHandle (if url.Length > 160 then url.Substring(0, 160) else url))
        0
    else
        let oldSession =
            lock mediaStateLock (fun () ->
                match mediaSession.VideoSessions.TryGetValue(nodeHandle) with
                | true, sessionId ->
                    mediaSession.VideoSessions.Remove(nodeHandle) |> ignore
                    Some sessionId
                | false, _ -> None)
        // A session shared with a MediaSource stays open for that MediaSource.
        match oldSession with
        | Some sessionId when not (mediaSession.IsSharedDecoder sessionId) -> Platform.VideoDecode.closeSession sessionId
        | _ -> ()
        startMediaLoadGeneration nodeHandle
        traceMedia (sprintf "direct-src unsupported handle=%d url=%s" nodeHandle (if url.Length > 220 then url.Substring(0, 220) else url))
        enqueueMediaEvent nodeHandle 2 0 2 0 ""
        enqueueMediaEvent nodeHandle 1 0 3 4 "MEDIA_ELEMENT_ERROR: Format error"
        1

let private mediaPlayFromPrimitive (nodeHandle: int) : int =
    let session =
        lock mediaStateLock (fun () ->
            match mediaSession.VideoSessions.TryGetValue(nodeHandle) with
            | true, sessionId -> Some sessionId
            | false, _ -> None)
    match session with
    | Some sessionId ->
        mediaBridgePlays <- mediaBridgePlays + 1
        mediaBridgeLastNodeHandle <- nodeHandle
        traceMedia (sprintf "play node=%d session=%d" nodeHandle sessionId)
        Platform.VideoDecode.play sessionId
        1
    | None ->
        traceMedia (sprintf "play miss node=%d" nodeHandle)
        0

let private mediaPauseFromPrimitive (nodeHandle: int) : int =
    let session =
        lock mediaStateLock (fun () ->
            match mediaSession.VideoSessions.TryGetValue(nodeHandle) with
            | true, sessionId -> Some sessionId
            | false, _ -> None)
    match session with
    | Some sessionId ->
        mediaBridgePauses <- mediaBridgePauses + 1
        mediaBridgeLastNodeHandle <- nodeHandle
        traceMedia (sprintf "pause node=%d session=%d" nodeHandle sessionId)
        Platform.VideoDecode.pause sessionId
        1
    | None ->
        traceMedia (sprintf "pause miss node=%d" nodeHandle)
        0


type private ModernDomContext = {
    ContextId: int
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
let mutable private nextModernDomContextId = 1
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

/// The page URL as the URL Standard serializes it (engine/WhatwgUrl.fs, the parser the VM's
/// URL binding uses): `https://example.com` has location.href `https://example.com/`. A URL that
/// does not parse is kept as it is.
let serializedPageUrl (url: string) =
    match Browser.WhatwgUrl.parse url None with
    | Some record -> Browser.WhatwgUrl.href record
    | None -> url

/// The page's location for an absolute URL (a relative or invalid one keeps only Href).
let private locationOfUrl (url: string) : ModernDomLocation =
    match Browser.WhatwgUrl.parse url None with
    | Some r ->
        { Href = Browser.WhatwgUrl.href r; Protocol = Browser.WhatwgUrl.getProtocol r
          Host = Browser.WhatwgUrl.getHost r; Hostname = Browser.WhatwgUrl.getHostname r
          Port = Browser.WhatwgUrl.getPort r; Pathname = Browser.WhatwgUrl.getPathname r
          Search = Browser.WhatwgUrl.getSearch r; Hash = Browser.WhatwgUrl.getHash r
          Origin = Browser.WhatwgUrl.origin r }
    | None -> { defaultModernDomLocation with Href = url }

/// The document's URL changed without a load (pushState, replaceState, a fragment
/// navigation): location.* reads it from here, so it must follow.
let private setModernDomUrl (url: string) =
    match modernDomContext with
    | Some ctx when not (System.String.IsNullOrEmpty url) ->
        let resolved = Browser.WhatwgUrl.resolve url (Some ctx.Location.Href) |> Option.defaultValue url
        modernDomContext <- Some { ctx with Location = locationOfUrl resolved }
    | _ -> ()

let private traceModernDom (message: string) =
    recordModernDomTrace message
    if envFlag "JS_TRACE_MODERN_DOM" then
        eprintfn "[modern-dom] %s" message

let private traceScriptDomEnabled () =
    match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_SCRIPT_DOM") with
    | null | "" | "0" | "false" | "False" | "FALSE" -> false
    | _ -> true

let private setModernDomContext (region: Browser.SharedMemory.SharedRegion) (handles: Browser.NativeBridge.HandleTable) (root: Browser.MutableDom.DomNode) (location: ModernDomLocation) =
    let contextId = nextModernDomContextId
    nextModernDomContextId <- nextModernDomContextId + 1
    modernDomContext <- Some { ContextId = contextId; Region = region; Handles = handles; Root = root; Location = location }
    fetchBaseUrl <- location.Href
    modernDomCurrentScriptHandle <- 0
    modernDomReadyState <- 0
    modernDomMutatedSinceLastPump <- false
    modernDomPendingDynamicScripts.Clear()
    modernDomTraceCounts.Clear()
    resetVideoState()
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
    match vmWindowState, scrollToCallback with
    | Some state, _ -> state.Commands.Enqueue(VmScroll(false, x, y))
    | None, Some cb -> cb x y
    | None, None -> ()
    1

let private modernDomScrollBy (xBits: int64) (yBits: int64) =
    let x = System.BitConverter.Int64BitsToDouble xBits |> finiteOrZero
    let y = System.BitConverter.Int64BitsToDouble yBits |> finiteOrZero
    match vmWindowState, scrollByCallback with
    | Some state, _ -> state.Commands.Enqueue(VmScroll(true, x, y))
    | None, Some cb -> cb x y
    | None, None -> ()
    1

/// HTML "document base URL": the first <base href> (outside templates) resolved against the page
/// URL, else the page URL.
let private modernDomDocumentBaseUrl () =
    match modernDomContext with
    | None -> ""
    | Some ctx ->
        let page = ctx.Location.Href
        let rec first (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode ("template", _, _, _) -> None
            | Browser.MutableDom.ElementNode ("base", attrs, _, _) when Map.containsKey "href" attrs -> Map.tryFind "href" attrs
            | Browser.MutableDom.ElementNode _ -> node.children |> List.tryPick first
            | _ -> None
        match first ctx.Root with
        | Some href -> Browser.WhatwgUrl.resolveOrKeep page href
        | None -> page

/// QuoteLang's URL on this engine (HostDom.urlParse): the URL Standard parser the VM's URL
/// binding uses. Mode 0 parses alone, 1 against the given base, 2 against the document's base
/// URL (the first <base href> resolved against the page URL, else the page URL).
let private modernDomUrlParse (mode: int) (inputChainId: int) (baseChainId: int) =
    let input = takeUtf8ChainString inputChainId
    let baseText = takeUtf8ChainString baseChainId
    let parsedBase =
        match mode with
        | 1 -> Some (Browser.WhatwgUrl.parse baseText None)
        | 2 -> Some (Browser.WhatwgUrl.parse (modernDomDocumentBaseUrl ()) None)
        | _ -> None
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
    modernDomStringChain text

let private modernDomMatchMedia (queryChainId: int) =
    let query = takeUtf8ChainString queryChainId
    let vw = float (modernDomViewportWidth())
    let vh = float (modernDomViewportHeight())
    if Browser.StyleService.evaluateMediaQuery query vw vh then 1 else 0

let private modernDomNavigate (mode: int) (urlChainId: int) =
    let url = takeUtf8ChainString urlChainId
    match vmWindowState with
    | Some state -> state.Commands.Enqueue(VmNavigate(mode, url))
    | None ->
        match mode with
        | 1 | 2 ->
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
    match vmWindowState with
    | Some state -> state.Commands.Enqueue(VmHistory(mode, delta, url))
    | None ->
        match mode with
        | 1 ->
            setModernDomUrl url
            match pushStateCallback with
            | Some cb when not (String.IsNullOrEmpty url) -> cb url
            | _ -> ()
        | 2 ->
            setModernDomUrl url
            match replaceStateCallback with
            | Some cb when not (String.IsNullOrEmpty url) -> cb url
            | _ -> ()
        | 3 ->
            match delta with
            | -1 -> goBackCallback |> Option.iter (fun cb -> cb())
            | 1 -> goForwardCallback |> Option.iter (fun cb -> cb())
            | 0 -> reloadCallback |> Option.iter (fun cb -> cb())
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

let private modernDomCreateShadowRoot (modeChainId: int) =
    let mode = takeUtf8ChainString modeChainId
    withModernDomContext 0 (fun ctx ->
        let node = Browser.MutableDomService.createElement ctx.Handles.Factory "#shadow-root" [ ("mode", mode) ]
        let handle = ctx.Handles.Allocate node
        traceModernDom (sprintf "createShadowRoot mode=%s handle=%d" mode handle)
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

let private modernDomNodeListSnapshotCache =
    Dictionary<int * int * int * string, Browser.MutableDom.DomNode list>()

let mutable private domQueryTimingExitRegistered = false
let mutable private domQuerySelectorAllCountCalls = 0L
let mutable private domQuerySelectorAllCountTicks = 0L
let mutable private domQuerySelectorAllCountRows = 0L
let mutable private domQuerySelectorAllNthCalls = 0L
let mutable private domQuerySelectorAllNthTicks = 0L
let private domQuerySelectorAllBySelector = Dictionary<string, int64 * int64 * int64>(StringComparer.Ordinal)

let private domQueryTimingEnabled () =
    envFlag "JS_TRACE_DOM_QUERY_TIMING"

let private printDomQueryTiming (label: string) =
    if domQueryTimingEnabled() then
        let countMs = domQuerySelectorAllCountTicks * 1000L / System.Diagnostics.Stopwatch.Frequency
        let nthMs = domQuerySelectorAllNthTicks * 1000L / System.Diagnostics.Stopwatch.Frequency
        eprintfn
            "[dom-query-timing] %s qsaCount calls=%d ms=%d rows=%d qsaNth calls=%d ms=%d selectors=%d"
            label
            domQuerySelectorAllCountCalls
            countMs
            domQuerySelectorAllCountRows
            domQuerySelectorAllNthCalls
            nthMs
            domQuerySelectorAllBySelector.Count
        domQuerySelectorAllBySelector
        |> Seq.map (fun pair ->
            let calls, ticks, rows = pair.Value
            pair.Key, calls, ticks * 1000L / System.Diagnostics.Stopwatch.Frequency, rows)
        |> Seq.sortByDescending (fun (_, _, ms, _) -> ms)
        |> Seq.truncate 12
        |> Seq.iter (fun (selector, calls, ms, rows) ->
            eprintfn "[dom-query-timing] selector calls=%d ms=%d rows=%d selector=%s" calls ms rows selector)

let private ensureDomQueryTimingExit () =
    if domQueryTimingEnabled() && not domQueryTimingExitRegistered then
        domQueryTimingExitRegistered <- true
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> printDomQueryTiming "exit")

let private recordDomQuerySelectorAllCount selector elapsedTicks rows =
    ensureDomQueryTimingExit()
    domQuerySelectorAllCountCalls <- domQuerySelectorAllCountCalls + 1L
    domQuerySelectorAllCountTicks <- domQuerySelectorAllCountTicks + elapsedTicks
    domQuerySelectorAllCountRows <- domQuerySelectorAllCountRows + int64 rows
    let oldCalls, oldTicks, oldRows =
        match domQuerySelectorAllBySelector.TryGetValue selector with
        | true, value -> value
        | false, _ -> 0L, 0L, 0L
    domQuerySelectorAllBySelector.[selector] <- oldCalls + 1L, oldTicks + elapsedTicks, oldRows + int64 rows

let private recordDomQuerySelectorAllNth elapsedTicks =
    ensureDomQueryTimingExit()
    domQuerySelectorAllNthCalls <- domQuerySelectorAllNthCalls + 1L
    domQuerySelectorAllNthTicks <- domQuerySelectorAllNthTicks + elapsedTicks

let private modernDomCachedNodeList kind rootHandle key forceRefresh compute =
    withModernDomContext [] (fun ctx ->
        let cacheKey = (ctx.ContextId, kind, rootHandle, key)
        if not forceRefresh then
            match modernDomNodeListSnapshotCache.TryGetValue cacheKey with
            | true, nodes -> nodes
            | false, _ ->
                let nodes = compute ctx
                if modernDomNodeListSnapshotCache.Count > 256 then
                    modernDomNodeListSnapshotCache.Clear()
                modernDomNodeListSnapshotCache.[cacheKey] <- nodes
                nodes
        else
            let nodes = compute ctx
            if modernDomNodeListSnapshotCache.Count > 256 then
                modernDomNodeListSnapshotCache.Clear()
            modernDomNodeListSnapshotCache.[cacheKey] <- nodes
            nodes)

let private modernDomQueryNodes (rootHandle: int) (selector: string) forceRefresh =
    modernDomCachedNodeList 1 rootHandle selector forceRefresh (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.querySelectorAll root selector
        | None -> [])

let private modernDomClassNodes (rootHandle: int) (className: string) forceRefresh =
    modernDomCachedNodeList 2 rootHandle className forceRefresh (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.getElementsByClassName root className
        | None -> [])

let private modernDomTagNodes (rootHandle: int) (tagName: string) forceRefresh =
    modernDomCachedNodeList 3 rootHandle tagName forceRefresh (fun ctx ->
        match modernDomRootNode ctx rootHandle with
        | Some root -> Browser.QueryService.getElementsByTagName root tagName
        | None -> [])

let private modernDomNodeListCount (nodes: Browser.MutableDom.DomNode list) = nodes.Length

let private modernDomNodeListNth (nodes: Browser.MutableDom.DomNode list) (index: int) =
    withModernDomContext 0 (fun ctx ->
        if index < 0 || index >= nodes.Length then 0
        else ctx.Handles.GetOrAllocate nodes.[index])

let private modernDomQuerySelectorAllCount (rootHandle: int) (selectorChainId: int) =
    if domQueryTimingEnabled() then
        let start = timestamp()
        let selector = takeUtf8ChainString selectorChainId
        let nodes = modernDomQueryNodes rootHandle selector true
        let count = modernDomNodeListCount nodes
        recordDomQuerySelectorAllCount selector (timestamp() - start) count
        count
    else
        let selector = takeUtf8ChainString selectorChainId
        modernDomQueryNodes rootHandle selector true |> modernDomNodeListCount

let private modernDomQuerySelectorAllNth (rootHandle: int) (selectorChainId: int) (index: int) =
    if domQueryTimingEnabled() then
        let start = timestamp()
        let selector = takeUtf8ChainString selectorChainId
        let handle = modernDomNodeListNth (modernDomQueryNodes rootHandle selector false) index
        recordDomQuerySelectorAllNth (timestamp() - start)
        handle
    else
        let selector = takeUtf8ChainString selectorChainId
        modernDomNodeListNth (modernDomQueryNodes rootHandle selector false) index

let private modernDomGetElementsByClassNameCount (rootHandle: int) (classChainId: int) =
    let className = takeUtf8ChainString classChainId
    modernDomClassNodes rootHandle className true |> modernDomNodeListCount

let private modernDomGetElementsByClassNameNth (rootHandle: int) (classChainId: int) (index: int) =
    let className = takeUtf8ChainString classChainId
    modernDomNodeListNth (modernDomClassNodes rootHandle className false) index

let private modernDomGetElementsByTagNameCount (rootHandle: int) (tagChainId: int) =
    let tagName = takeUtf8ChainString tagChainId
    modernDomTagNodes rootHandle tagName true |> modernDomNodeListCount

let private modernDomGetElementsByTagNameNth (rootHandle: int) (tagChainId: int) (index: int) =
    let tagName = takeUtf8ChainString tagChainId
    modernDomNodeListNth (modernDomTagNodes rootHandle tagName false) index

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
            // currentcolor resolves to the element's color (the initial border colours are it).
            |> Option.map (fun v ->
                match v with
                | Browser.CssParser.CurrentColor -> computed |> Map.tryFind "color" |> Option.defaultValue v
                | _ -> v)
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
        let payload = Browser.NativeBridge.buildInt32PairPayload nodeHandle classChainId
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

let private prepareScriptNode (node: Browser.MutableDom.DomNode) =
    if node.inertScript then false
    else
        let attr = Browser.MutableDomService.getAttribute node
        match Browser.HtmlParser.scriptKind (attr "type") ((attr "nomodule").IsSome) with
        | Browser.HtmlParser.Classic | Browser.HtmlParser.Module -> true
        | Browser.HtmlParser.NoModuleClassic ->
            if (attr "src").IsSome || Browser.MutableDomService.getTextContent node <> "" then
                node.inertScript <- true
            false
        | Browser.HtmlParser.DataBlock -> false

let private queueDynamicScript (ctx: ModernDomContext) (scriptHandle: int) =
    match ctx.Handles.TryGetNode scriptHandle with
    | Some node when isDomElementTag "script" node && prepareScriptNode node ->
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
            let previousCurrentScript = modernDomCurrentScriptHandle
            modernDomCurrentScriptHandle <- scriptHandle
            try
                try
                    let scriptText =
                        if String.IsNullOrWhiteSpace src then
                            Browser.MutableDomService.getTextContent node
                        else
                            fetchDocumentString fetchSrc
                    try
                        if not (String.IsNullOrWhiteSpace scriptText) then
                            traceModernDom (sprintf "dynamic script run handle=%d src=%s fetch=%s len=%d" scriptHandle (if src = "" then "<inline>" else src) (if fetchSrc = "" then "<inline>" else fetchSrc) scriptText.Length)
                            Js.Program.runPageScriptForEffects scriptText
                            Browser.NativeBridge.processMessages region handles |> ignore
                        Js.Program.runDomScriptDidLoadForEffects scriptHandle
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
                with ex ->
                    if not (String.IsNullOrWhiteSpace src) then
                        Browser.MutableDomService.setAttribute node "data-error" "true"
                        try
                            Js.Program.runDomScriptDidLoadForEffects scriptHandle
                            Browser.NativeBridge.processMessages region handles |> ignore
                        with dispatchEx ->
                            eprintfn "[js-bridge] dynamic script fetch error dispatch failed (url=%s fetch=%s): %s" src fetchSrc dispatchEx.Message
                        eprintfn "[js-bridge] dynamic script fetch error (url=%s fetch=%s): %s" src fetchSrc ex.Message
                    else
                        eprintfn "[js-bridge] dynamic inline script error handle=%d: %s" scriptHandle ex.Message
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
        let payload = Browser.NativeBridge.buildInt32PairPayload parentHandle childHandle
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.AppendChild payload
        if result <> 0 then
            queueDynamicScript ctx childHandle
        result)

let private modernDomRemoveChild (parentHandle: int) (childHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "remove parent=%d child=%d" parentHandle childHandle)
        let payload = Browser.NativeBridge.buildInt32PairPayload parentHandle childHandle
        emitModernDomMutation ctx Browser.NativeBridge.MsgType.RemoveChild payload)

let private modernDomInsertBefore (parentHandle: int) (newChildHandle: int) (refChildHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "insertBefore parent=%d new=%d ref=%d" parentHandle newChildHandle refChildHandle)
        let payload = Browser.NativeBridge.buildInt32TriplePayload parentHandle newChildHandle refChildHandle
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.InsertBefore payload
        if result <> 0 then
            queueDynamicScript ctx newChildHandle
        result)

let private modernDomReplaceChild (parentHandle: int) (newChildHandle: int) (oldChildHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "replaceChild parent=%d new=%d old=%d" parentHandle newChildHandle oldChildHandle)
        let payload = Browser.NativeBridge.buildInt32TriplePayload parentHandle newChildHandle oldChildHandle
        let result = emitModernDomMutation ctx Browser.NativeBridge.MsgType.ReplaceChild payload
        if result <> 0 then
            queueDynamicScript ctx newChildHandle
        result)

let private modernDomAttachShadowRoot (hostHandle: int) (shadowRootHandle: int) =
    withModernDomContext 0 (fun ctx ->
        traceModernDom (sprintf "attachShadowRoot host=%d shadowRoot=%d" hostHandle shadowRootHandle)
        let payload = Browser.NativeBridge.buildInt32PairPayload hostHandle shadowRootHandle
        emitModernDomMutation ctx Browser.NativeBridge.MsgType.AttachShadowRoot payload)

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
            if Browser.MutableDomService.contains parent child then 1 else 0
        | _ -> 0)

let private modernDomRelatedHandle (handle: int) (related: Browser.MutableDom.DomNode -> Browser.MutableDom.DomNode option) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode handle |> Option.bind related with
        | Some node -> ctx.Handles.GetOrAllocate node
        | None -> 0)

let private modernDomParentNode (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.parent)

let private modernDomFirstChild (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.firstChild)

let private modernDomLastChild (handle: int) =
    modernDomRelatedHandle handle (fun node -> node.lastChild)

let private modernDomNextSibling (handle: int) =
    modernDomRelatedHandle handle Browser.MutableDomService.getNextSibling

let private modernDomPreviousSibling (handle: int) =
    modernDomRelatedHandle handle Browser.MutableDomService.getPreviousSibling

let private modernDomNodeType (handle: int) =
    withModernDomContext 0 (fun ctx ->
        match ctx.Handles.TryGetNode handle with
        | Some { kind = Browser.MutableDom.ElementNode (tag, _, _, _) } when tag = "#fragment" || tag = "#shadow-root" ->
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
                let activeFtIdx =
                    try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                    with _ -> -1L
                eprintfn
                    "[modern-dom-script] setAttribute handle=%d name=%s value=%s oldSrc=%s oldId=%s currentScript=%d activeFt=%d"
                    nodeHandle
                    name
                    value
                    oldSrc
                    oldId
                    modernDomCurrentScriptHandle
                    activeFtIdx
            | _ -> ()
        let payload = Browser.NativeBridge.buildInt32TriplePayload nodeHandle nameChainId valueChainId
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetAttribute payload [ nameChainId; valueChainId ])

let private modernDomRemoveAttribute (nodeHandle: int) (nameChainId: int) =
    withModernDomContextAndOwnedChains 0 [ nameChainId ] (fun ctx ->
        traceModernDom (sprintf "removeAttribute node=%d nameChain=%d" nodeHandle nameChainId)
        let payload = Browser.NativeBridge.buildInt32PairPayload nodeHandle nameChainId
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.RemoveAttribute payload [ nameChainId ])

let private modernDomSetTextContent (nodeHandle: int) (textChainId: int) =
    withModernDomContextAndOwnedChains 0 [ textChainId ] (fun ctx ->
        let payload = Browser.NativeBridge.buildInt32PairPayload nodeHandle textChainId
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetTextContent payload [ textChainId ])

let private modernDomSetInnerHtml (nodeHandle: int) (htmlChainId: int) =
    withModernDomContextAndOwnedChains 0 [ htmlChainId ] (fun ctx ->
        let payload = Browser.NativeBridge.buildInt32PairPayload nodeHandle htmlChainId
        emitModernDomMutationWithOwnedChains ctx Browser.NativeBridge.MsgType.SetInnerHTML payload [ htmlChainId ])

let private modernDomInsertAdjacentHtml (nodeHandle: int) (positionChainId: int) (htmlChainId: int) =
    withModernDomContextAndOwnedChains 0 [ positionChainId; htmlChainId ] (fun ctx ->
        let payload = Browser.NativeBridge.buildInt32TriplePayload nodeHandle positionChainId htmlChainId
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
        let payload = Browser.NativeBridge.buildInt32TriplePayload nodeHandle nameChainId valueChainId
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
            renderCmd state (Rbt.Renderer.Cmd.FillRect(R.rect (d 0) (d 1) (d 2) (d 3), c))
        | 2L ->
            let c = R.Color.toPremul state.StrokeColor
            renderCmd state (Rbt.Renderer.Cmd.StrokeRect(R.rect (d 0) (d 1) (d 2) (d 3), c, state.LineWidth * 1.0<R.px>))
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
                renderCmd state (Rbt.Renderer.Cmd.FillPath(state.CurrentPath, paint, R.NonZero))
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
                renderCmd state (Rbt.Renderer.Cmd.StrokePath(state.CurrentPath, style))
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

let private registerWindowPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_url_parse"
        (Js.Compile.Compile.DomTernaryDelegate(fun mode input baseUrl -> int64 (modernDomUrlParse (int mode) (int input) (int baseUrl))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_match_media"
        (Js.Compile.Compile.DomUnaryDelegate(fun queryChain -> int64 (modernDomMatchMedia (int queryChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_navigate"
        (Js.Compile.Compile.DomBinaryDelegate(fun mode urlChain -> int64 (modernDomNavigate (int mode) (int urlChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_dom_history"
        (Js.Compile.Compile.DomTernaryDelegate(fun mode delta urlChain -> int64 (modernDomHistory (int mode) (int delta) (int urlChain))))
let private registerModernDomPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) =
    registerWindowPrimitiveBuiltins jit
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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_element"
        (Js.Compile.Compile.DomUnaryDelegate(fun tagChain -> int64 (modernDomCreateElement (int tagChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_text_node"
        (Js.Compile.Compile.DomUnaryDelegate(fun textChain -> int64 (modernDomCreateTextNode (int textChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_comment"
        (Js.Compile.Compile.DomUnaryDelegate(fun textChain -> int64 (modernDomCreateComment (int textChain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_dom_create_document_fragment"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (modernDomCreateDocumentFragment())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_dom_create_shadow_root"
        (Js.Compile.Compile.DomUnaryDelegate(fun modeChain -> int64 (modernDomCreateShadowRoot (int modeChain))))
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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_dom_attach_shadow_root"
        (Js.Compile.Compile.DomBinaryDelegate(fun host shadowRoot -> int64 (modernDomAttachShadowRoot (int host) (int shadowRoot))))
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
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_media_mse_create"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (mediaMseCreateFromPrimitive())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_media_mse_attach"
        (Js.Compile.Compile.DomBinaryDelegate(fun node mseId -> int64 (mediaMseAttachFromPrimitive (int node) (int mseId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_media_mse_append"
        (Js.Compile.Compile.DomBinaryDelegate(fun mseId chainId -> int64 (mediaMseAppendFromPrimitive (int mseId) (int chainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_media_mse_end"
        (Js.Compile.Compile.DomUnaryDelegate(fun mseId -> int64 (mediaMseEndFromPrimitive (int mseId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_media_load_src"
        (Js.Compile.Compile.DomBinaryDelegate(fun node urlChainId -> int64 (mediaLoadSrcFromPrimitive (int node) (int urlChainId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_media_play"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (mediaPlayFromPrimitive (int node))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_media_pause"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> int64 (mediaPauseFromPrimitive (int node))))

/// Thin-DOM sync-read primitives: managed crossings whose handlers flush the
/// pending mutation ring before querying (Browser.DomCommandRing). Raw int64.
let private registerThinDomPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_get_element_by_id"
        (Js.Compile.Compile.DomUnaryDelegate(fun chain -> Browser.DomCommandRing.getElementByIdFlush chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_query_selector"
        (Js.Compile.Compile.DomUnaryDelegate(fun chain -> Browser.DomCommandRing.querySelectorFlush chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_get_attribute"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.getAttributeFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_text_content"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.textContentFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_parent"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.parentFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_child_count"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.childCountFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_child_at"
        (Js.Compile.Compile.DomBinaryDelegate(fun node idx -> Browser.DomCommandRing.childAtFlush node idx))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_query_scoped"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.queryScopedFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_matches"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.matchesFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin3 jit "dom_thin_query_all_count"
        (Js.Compile.Compile.DomTernaryDelegate(fun node mode chain -> Browser.DomCommandRing.queryAllCountFlush node mode chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_query_all_nth"
        (Js.Compile.Compile.DomUnaryDelegate(fun idx -> Browser.DomCommandRing.queryAllNthFlush idx))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_form_value_get"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.formValueGetFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_form_value_set"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.formValueSetFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_inner_html_get"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.innerHtmlGetFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_inner_html_set"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.innerHtmlSetFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_has_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.hasClassFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_toggle_class"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.toggleClassFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_style_get"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.styleGetFlush node chain))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_node_kind"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.nodeKindFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_tag_name"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.tagNameFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_next_sibling"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.nextSiblingFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_prev_sibling"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.prevSiblingFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_clone_node"
        (Js.Compile.Compile.DomBinaryDelegate(fun node deep -> Browser.DomCommandRing.cloneNodeFlush node deep))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_template_content"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.templateContentFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_contains"
        (Js.Compile.Compile.DomBinaryDelegate(fun node other -> Browser.DomCommandRing.containsFlush node other))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_is_connected"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.isConnectedFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_image_state"
        (Js.Compile.Compile.DomUnaryDelegate(fun node -> Browser.DomCommandRing.imageStateFlush node))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "dom_thin_has_attribute"
        (Js.Compile.Compile.DomBinaryDelegate(fun node chain -> Browser.DomCommandRing.hasAttributeFlush node chain))
    // Reverse of handleToId: registry id -> HandleTable handle, so LEGACY
    // handle-based machinery (computed style, CE upgrade, observers, rects)
    // can operate on thin wrappers via the thin-aware handleOf.
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_id_to_handle"
        (Js.Compile.Compile.DomUnaryDelegate(fun id ->
            match Browser.DomCommandRing.tryGet id with
            | Some node -> withModernDomContext 0L (fun ctx -> int64 (ctx.Handles.GetOrAllocate node))
            | None -> 0L))
    // Ring-event target resolution: HandleTable handle (as carried in event
    // payloads) -> registry id, so the thin nodeForHandle callback can wrap it.
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin1 jit "dom_thin_handle_to_id"
        (Js.Compile.Compile.DomUnaryDelegate(fun handle ->
            let id =
                withModernDomContext 0L (fun ctx ->
                    match ctx.Handles.TryGetNode (int handle) with
                    | Some node -> Browser.DomCommandRing.idForNode node
                    | None -> 0L)
            if System.Environment.GetEnvironmentVariable("JS_DOM_RING_TRACE") = "1" then
                eprintfn "[dom-ring] handle_to_id handle=%d -> id=%x" handle id
            id))

/// Install the thin DOM surface (ThinDomRuntime): replaces the `document` global
/// with the command-ring-backed one, resets the ring, binds the applier to this
/// page's root/factory, and seeds document/body/head registry ids. In thin mode
/// this is the DOM install; the legacy DOM thunk is not prepared or run.
/// See docs/DOM-BATCHED-BOUNDARY-DESIGN.md.
let private installThinDomSurfaceWithRegisteredBuiltins
    (root: Browser.MutableDom.DomNode)
    (factory: Browser.MutableDom.NodeFactory)
    : unit =
    let jit = Js.Program.ensureJitInitialized()
    let thunk, _ = getQuoteLangThunk jit "quotelang-thin-dom-install" (fun () -> Js.QuoteLang.ThinDomRuntime.thinDomGlobalsQuotation)
    Js.Compile.Compile.runWithHeapNamed "quotelang-thin-dom-install" thunk |> ignore
    let interfaces, _ = getQuoteLangThunk jit "quotelang-element-interfaces-install" (fun () -> Js.QuoteLang.ThinDomRuntime.elementInterfacesQuotation)
    Js.Compile.Compile.runWithHeapNamed "quotelang-element-interfaces-install" interfaces |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()
    Browser.DomCommandRing.reset ()
    Browser.DomCommandRing.setRoot root
    Browser.DomCommandRing.setFactory factory
    match findFirstElementByTag "body" root with
    | Some body -> Browser.DomCommandRing.seedBody body |> ignore
    | None -> Browser.DomCommandRing.seedBody root |> ignore
    match findFirstElementByTag "html" root with
    | Some html -> Browser.DomCommandRing.seedDocumentElement html |> ignore
    | None -> Browser.DomCommandRing.seedDocumentElement root |> ignore
    match findFirstElementByTag "head" root with
    | Some head -> Browser.DomCommandRing.seedHead head |> ignore
    | None -> ()
    // Ring-attached <script> elements must still reach dynamic-script execution
    // (the applier bypasses modernDomAppendChild, which normally queues them).
    Browser.DomCommandRing.setScriptAttachedHook (fun node ->
        withModernDomContext () (fun ctx ->
            queueDynamicScript ctx (ctx.Handles.GetOrAllocate node)))
    // <img> loads: parsed images start now, later ones when they get a src.
    Browser.DomCommandRing.setImageSourceHook startImageElementLoad
    Browser.DomCommandRing.setImageStateQuery imageElementState
    withModernDomContext () (fun ctx -> resetImageElementLoads ctx.Handles root)
    // Enable the collector's weak-table cleaner pass for this page.
    Browser.DomCommandRing.activate ()

let installThinDomSurface (root: Browser.MutableDom.DomNode) (factory: Browser.MutableDom.NodeFactory) : unit =
    let jit = Js.Program.ensureJitInitialized()
    registerThinDomPrimitiveBuiltins jit
    installThinDomSurfaceWithRegisteredBuiltins root factory

/// The primitive builtins the browser's QuoteLang runtime calls, registered before its
/// installers are compiled or run.
let private registerBrowserPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) (enableTestReportRuntime: bool) =
    registerSharedBufferPrimitiveBuiltins jit
    registerModernDomPrimitiveBuiltins jit
    registerModernCanvasPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    registerWebRtcPrimitiveBuiltins jit
    if enableTestReportRuntime then
        registerTestReportPrimitiveBuiltins jit
    registerRingEventPrimitiveBuiltins jit
    registerThinDomPrimitiveBuiltins jit

/// Build-time step (App --build-runtime-snapshot): the JS runtime and every browser
/// QuoteLang installer compiled into the runtime snapshot next to the binaries, as the
/// first page load would, so a user's first launch compiles nothing. Returns the
/// snapshot's path and how many installer thunks the loaded or written snapshot holds.
let prepareRuntimeSnapshot () : string * int =
    let parsed = Browser.DomService.parseHtml "<html><head></head><body></body></html>"
    let factory = Browser.MutableDomService.createFactory()
    let root = Browser.MutableDomService.fromDomNode factory parsed
    let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
    let handles = Browser.NativeBridge.HandleTable()
    handles.AllocateTree root
    let jit = Js.Program.ensureJitInitialized()
    Js.Program.newWorldFromRuntimeImage()
    setModernDomContext region handles root defaultModernDomLocation
    registerBrowserPrimitiveBuiltins jit false
    prepareAllBrowserQuoteLangRuntimeThunks jit
    let thunks =
        match Js.Program.tryGetLoadedRuntimeThunkAddresses() with
        | Some entries -> entries.Length
        | None -> 0
    Js.Program.runtimeSnapshotPath (), thunks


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
    match vmWindowState with
    | Some state ->
        if httpMethod = "post" then state.Commands.Enqueue(VmSubmit(url, contentType, body))
        else state.Commands.Enqueue(VmNavigate(1, url))
    | None -> ()

let vmWindowHasNavigation () =
    match vmWindowState with
    | Some state ->
        state.Commands |> Seq.exists (function VmNavigate _ | VmSubmit _ | VmHistory (3, _, _) -> true | _ -> false)
    | None -> false

/// Install shared browser surfaces in the active VM document world.
/// Runtime scripts for surface neither DOM implements natively (IntersectionObserver is
/// native in the VM document); each installs a global only when the name is free.
let private surfaceScripts = lazy (
    [ "Browser.IntersectionObserver.js"; "Browser.TextCoding.js" ]
    |> List.map (fun name ->
        use stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
        use reader = new IO.StreamReader(stream)
        reader.ReadToEnd()))

/// Test runs on the VM path: a VM document's world also gets `__browserTestReport` (the
/// ring path's switch is BrowserState.EnableBrowserTestRuntime).
let mutable vmTestReportRuntime = false

/// `documentUrl`: the base of the page's requests (relative URLs, Origin, Referer and the
/// Sec-Fetch-* headers), as the ring path's location.href is.
let installVmBrowserRuntime (region: Browser.SharedMemory.SharedRegion) (documentUrl: string) =
    let jit = Js.Program.ensureJitInitialized()
    setCurrentRegion region
    fetchBaseUrl <- documentUrl
    vmHasNavigationImpl <- fun () -> if vmWindowHasNavigation() then 1L else 0L
    vmWindowState <- Some { Commands = System.Collections.Generic.Queue() }
    vmTimerDeferralOwned <- true
    registerSharedBufferPrimitiveBuiltins jit
    registerWindowPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    registerWebRtcPrimitiveBuiltins jit
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_media_mse_create"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> int64 (mediaMseCreateFromPrimitive())))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_media_mse_append"
        (Js.Compile.Compile.DomBinaryDelegate(fun id chain -> int64 (mediaMseAppendFromPrimitive (int id) (int chain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_media_mse_end"
        (Js.Compile.Compile.DomUnaryDelegate(fun id -> int64 (mediaMseEndFromPrimitive (int id))))
    installEventLoopQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    runQuoteLangInstaller jit "quotelang-vm-dom-install" (fun () -> Js.QuoteLang.ThinDomRuntime.vmDomGlobalsQuotation)
    runQuoteLangInstaller jit "quotelang-vm-turn-install" (fun () -> Js.QuoteLang.BrowserVmTurnRuntime.globalsQuotation)
    runQuoteLangInstaller jit "quotelang-element-interfaces-install" (fun () -> Js.QuoteLang.ThinDomRuntime.elementInterfacesQuotation)
    installFetchQuoteLangRuntimeGlobals jit
    installWebSocketQuoteLangRuntimeGlobals jit
    installWebRtcQuoteLangRuntimeGlobals jit
    if vmTestReportRuntime then installTestReportRuntimeSurface jit
    App.BrowserWasm.install jit
    for source in surfaceScripts.Value do
        Js.Program.runPageScriptForEffects source
    Js.Compile.Compile.dynamicImportFetcher <- Some fetchDocumentString
    Js.Compile.BaselineV4.invalidateAllICSlots()

let installModernDomCore
    (region: Browser.SharedMemory.SharedRegion)
    (handles: Browser.NativeBridge.HandleTable)
    (root: Browser.MutableDom.DomNode)
    (location: ModernDomLocation)
    (enableTestReportRuntime: bool)
    =
    setModernDomContext region handles root location
    let jit = Js.Program.ensureJitInitialized()
    registerBrowserPrimitiveBuiltins jit enableTestReportRuntime
    prepareAllBrowserQuoteLangRuntimeThunks jit
    installEventLoopQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    installThinDomSurfaceWithRegisteredBuiltins root handles.Factory
    App.BrowserWasm.install jit
    // The ring surface has no IntersectionObserver (the VM document's samples layout):
    // Next.js needs one (react.dev failed with "IntersectionObserver is not defined");
    // TextEncoder / TextDecoder (play2048.co's bundle encodes at start-up).
    for source in surfaceScripts.Value do
        Js.Program.runPageScriptForEffects source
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
    Js.Program.newWorldFromRuntimeImage()
    setModernDomContext region handles root defaultModernDomLocation
    registerBrowserPrimitiveBuiltins jit true
    prepareAllBrowserQuoteLangRuntimeThunks jit
    installEventLoopQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    installThinDomSurfaceWithRegisteredBuiltins root handles.Factory
    installTestReportRuntimeSurface jit
    Js.Compile.BaselineV4.invalidateAllICSlots()
    { Region = region; Handles = handles; Context = context }

/// Execute inline page scripts through JS JIT, bridging DOM writes via
/// SharedMemory (async mutations) + host-side id lookup (sync query).
/// A fetcher for module resolution in browser context
let private moduleFetcher (url: string) : string =
    fetchDocumentString url

let private envInt64 (name: string) (defaultValue: int64) =
    match System.Environment.GetEnvironmentVariable(name) with
    | null
    | "" -> defaultValue
    | raw ->
        match Int64.TryParse raw with
        | true, value -> value
        | _ -> defaultValue

// Event handler content attributes (`<img onerror="...">`, `onclick`, ...) of the parsed
// document. There is no runtime compilation of source text (the Function constructor is
// inert), so each one is compiled as a small page script that sets the element's handler
// property to function (event) { <attribute text> } before the page's own scripts run. The
// element is found by the attribute selector and its index in document order; its wrapper is
// kept in a global array so the property stays on it. Attributes set later (setAttribute,
// innerHTML) are not compiled.
let private inlineHandlerAttributeScripts (root: Browser.MutableDom.DomNode) : string list =
    let counts = Dictionary<string, int>(StringComparer.Ordinal)
    let scripts = ResizeArray<string>()
    let isHandlerName (name: string) =
        name.Length > 2 && name.StartsWith("on", StringComparison.Ordinal)
        && name |> Seq.forall (fun c -> c >= 'a' && c <= 'z')
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
            for KeyValue(name, value) in attrs do
                if isHandlerName name then
                    let index = match counts.TryGetValue name with | true, n -> n | _ -> 0
                    counts.[name] <- index + 1
                    if scripts.Count < 256 && not (String.IsNullOrWhiteSpace value) then
                        scripts.Add(
                            sprintf "(function(){var e=document.querySelectorAll('[%s]')[%d];if(e){e.%s=function(event){\n%s\n};(window.__browserInlineHandlerTargets||(window.__browserInlineHandlerTargets=[])).push(e);}})();"
                                name index name value)
        | _ -> ()
        for child in node.children do walk child
    walk root
    List.ofSeq scripts

/// HTML "document base URL" of a parsed document: its first <base href> (outside templates)
/// resolved against the page URL, else the page URL.
let private documentBaseUrlOf (root: Browser.MutableDom.DomNode) (pageUrl: string) =
    let rec first (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode ("template", _, _, _) -> None
        | Browser.MutableDom.ElementNode ("base", attrs, _, _) when Map.containsKey "href" attrs -> Map.tryFind "href" attrs
        | _ -> node.children |> List.tryPick first
    match first root with
    | Some href -> Browser.WhatwgUrl.resolveOrKeep pageUrl href
    | None -> pageUrl

/// The page's import map on this engine: every inline <script type="importmap"> of the parsed
/// document (outside templates), merged in document order before any module runs. One that does
/// not parse is reported and skipped.
let private pageImportMapOf (root: Browser.MutableDom.DomNode) (pageUrl: string) =
    let baseUrl = documentBaseUrlOf root pageUrl
    let mutable map = Browser.ImportMap.empty
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode ("template", _, _, _) -> ()
        | Browser.MutableDom.ElementNode ("script", attrs, _, _)
            when Browser.HtmlParser.isImportMapType (Map.tryFind "type" attrs) && not (Map.containsKey "src" attrs) ->
            let text =
                node.children
                |> List.choose (fun child -> match child.kind with Browser.MutableDom.TextNode t -> Some t | _ -> None)
                |> String.concat ""
            if text <> "" then
                match Browser.ImportMap.parse text baseUrl with
                | Ok parsed -> map <- Browser.ImportMap.merge map [] parsed
                | Error message -> eprintfn "[importmap] %s" message
        | _ -> for child in node.children do walk child
    walk root
    map

let applyInlineScripts
    (mutableRoot: Browser.MutableDom.DomNode)
    (scripts: (string * bool * string * string) list)
    (storage: Storage.StorageEngine.StorageEngine option)
    (origin: string option)
    (pageUrl: string option)
    (enableTestReportRuntime: bool)
    (dispatchLifecycleEvents: bool)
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
        let traceShapeTransitions = envEnabled "JS_BROWSER_TRACE_SHAPE_TRANSITIONS"
        let traceJsMetrics = traceBrowseTiming || traceShapeTransitions || envEnabled "BROWSER_TRACE_JS_METRICS"
        let traceGlobalNames =
            match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_GLOBALS") with
            | null | "" -> [||]
            | names ->
                names.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        let applyTiming = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
        let logTiming stage =
            match applyTiming with
            | Some sw -> eprintfn "[browse-timing] applyInlineScripts.%s=%dms" stage sw.ElapsedMilliseconds
            | None -> ()
        let timestamp () = System.Diagnostics.Stopwatch.GetTimestamp()
        let elapsedMs start = (timestamp() - start) * 1000L / System.Diagnostics.Stopwatch.Frequency
        let jsApplyStart = timestamp()
        let baselineJit = Js.Compile.Compile.useBaselineJIT || (System.Environment.GetEnvironmentVariable("JS_BASELINE_V4") = "1")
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
                | Some url when url.Length > 0 -> Some (serializedPageUrl url)
                | _ ->
                    scripts
                    |> List.tryPick (fun (_, _, sourceUrl, _) ->
                        if String.IsNullOrWhiteSpace sourceUrl then None else Some sourceUrl)
            let locHref, locProtocol, locHost, locHostname, locPort, locPathname, locSearch, locHash, locOrigin =
                match effectivePageUrl with
                | Some url when url.Length > 0 ->
                    match Browser.WhatwgUrl.parse url None with
                    | Some r ->
                        (Browser.WhatwgUrl.href r, Browser.WhatwgUrl.getProtocol r, Browser.WhatwgUrl.getHost r,
                         Browser.WhatwgUrl.getHostname r, Browser.WhatwgUrl.getPort r, Browser.WhatwgUrl.getPathname r,
                         Browser.WhatwgUrl.getSearch r, Browser.WhatwgUrl.getHash r, Browser.WhatwgUrl.origin r)
                    | None -> (url, "", "", "", "", "/", "", "", "")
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
            Js.Program.newWorldFromRuntimeImage()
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
            match System.Environment.GetEnvironmentVariable("BROWSER_NAVIGATION_REFERER") with
            | null | "" -> ()
            | referrer ->
                let encoded = System.Text.Json.JsonSerializer.Serialize(referrer)
                Js.Program.runPageScriptForEffects (
                    "try{Object.defineProperty(document,'referrer',{value:" + encoded + ",configurable:true});}" +
                    "catch(_){try{document.referrer=" + encoded + ";}catch(__){}}")
            installFetchAndXhrRuntimeSurface jit
            logTiming "installFetchXhr"
            installWebSocketRuntimeSurface jit
            logTiming "installWebSocket"
            installWebRtcRuntimeSurface jit
            logTiming "installWebRtc"
            if enableTestReportRuntime then
                installTestReportRuntimeSurface jit
                Js.Compile.BaselineV4.invalidateAllICSlots()
                logTiming "installTestReport"
            let parserScriptHandles =
                let acc = ResizeArray<int>()
                let rec walk (node: Browser.MutableDom.DomNode) =
                    match node.kind with
                    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("script", StringComparison.OrdinalIgnoreCase) && prepareScriptNode node ->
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
            resetLoggedTypeErrorDiagCount()
            let drainAsyncAfterEachScript =
                System.Environment.GetEnvironmentVariable("JS_BRIDGE_DRAIN_AFTER_EACH_SCRIPT") = "1"
            let scriptDumpDir =
                match System.Environment.GetEnvironmentVariable("JS_BROWSER_DUMP_SCRIPTS") with
                | null | "" -> None
                | dir ->
                    Directory.CreateDirectory(dir) |> ignore
                    Some dir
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
            let tryReadRuntimeStringDiagnostic (offset: int64) =
                try
                    let bits64 = Js.Runtime.Context.readCtx64 (int offset)
                    if bits64 <= 0L || bits64 > int64 Int32.MaxValue then
                        None
                    else
                        let bits = int32 bits64
                        if (bits &&& 7) <> 0 then
                            None
                        else
                            let text =
                                Js.Runtime.Heap.readString
                                    (Js.Runtime.Heap.get().HeapBase + nativeint bits)
                            Some text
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
                    let activeFtIdx =
                        try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                        with _ -> -1L
                    let throwFtIdx =
                        try Js.IR.LowCodeGen.getTypeErrorFtIdx()
                        with _ -> -1L
                    let referenceMissingName =
                        tryReadRuntimeStringDiagnostic Js.Runtime.Context.ContextOffsets.RuntimeScratchRoot3
                        |> Option.defaultValue "<none>"
                    eprintfn
                        "[js-typeerror-diag] script#%d kind=%s url=%s count=%d retAddr=0x%X prop='%s' propHash=0x%X reason=%d aux=0x%X exception=0x%X referenceMissing='%s' throwCount=%d throwAbort=%d throwFt=%d activeFt=%d"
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
                        referenceMissingName
                        (Js.IR.LowCodeGen.getThrowWithUnwindCount())
                        (Js.IR.LowCodeGen.getThrowWithUnwindTookAbort())
                        throwFtIdx
                        activeFtIdx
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
            let mutable jsAllocCompileBytes = 0L
            let mutable jsAllocExecBytes = 0L
            let mutable jsAllocTotalBytes = 0L
            let mutable jsGC0CompileCount = 0
            let mutable jsGC1CompileCount = 0
            let mutable jsGC2CompileCount = 0
            let mutable jsGC0ExecCount = 0
            let mutable jsGC1ExecCount = 0
            let mutable jsGC2ExecCount = 0
            let mutable jsLazyShapeDelta = 0L
            let mutable jsLazyShapeTransitionDelta = 0L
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
            let pageImportMap = pageImportMapOf mutableRoot (defaultArg pageUrl "")
            for handlerScript in inlineHandlerAttributeScripts mutableRoot do
                try Js.Program.runPageScriptForEffectsTimed handlerScript |> ignore
                with ex -> eprintfn "[inline-handler] compile/run failed: %s" ex.Message
            for i, (script, isModule, sourceUrl, scriptAttrs) in scripts |> List.indexed do
                let mutable restoreBuiltinPerfEnabled : bool option = None
                let restoreBuiltinPerf () =
                    match restoreBuiltinPerfEnabled with
                    | Some previous ->
                        Js.Runtime.Builtins.setBuiltinPerfCountersEnabled previous
                        restoreBuiltinPerfEnabled <- None
                    | None -> ()
                let sourceKind = if isModule then "module" else "script"
                let sourceSummary = if String.IsNullOrEmpty sourceUrl then "<inline>" else sourceUrl
                try
                    setBridgeCurrentScript (Some (i, script, scriptAttrs))
                    Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
                    if traceGlobalNames.Length > 0 then
                        emitJsWindowProbe (sprintf "browse-global-trace script#%d.before" i) (Array.toList traceGlobalNames)
                    eprintfn "[run-script#%d] start kind=%s url=%s len=%d" i sourceKind sourceSummary script.Length
                    match scriptDumpDir with
                    | Some dir ->
                        let ext = if isModule then ".mjs" else ".js"
                        let path = Path.Combine(dir, sprintf "script-%02d%s" i ext)
                        File.WriteAllText(path, script)
                        File.WriteAllText(Path.Combine(dir, sprintf "script-%02d.url" i), sourceSummary)
                    | None -> ()
                    let scriptRunStart = timestamp()
                    let shapeBefore = if traceJsMetrics then runtimeShapeCount() else 0L
                    let transitionBefore = if traceJsMetrics then runtimeShapeTransitionCount() else 0L
                    if isModule then
                        jsModuleCount <- jsModuleCount + 1
                        jsChars <- jsChars + int64 script.Length
                        // An inline module's imports resolve against the document base URL.
                        let entryBase =
                            if pageUrl = Some sourceUrl then documentBaseUrlOf mutableRoot sourceUrl else sourceUrl
                        let modules =
                            Js.Compile.ModuleLoader.resolveModulesFromUrl (resolveModuleSpecifier pageImportMap ignore)
                                sourceUrl entryBase script moduleFetcher
                        Js.Program.runModuleGraphForEffects modules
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
                            if traceShapeTransitions then
                                logShapeTransitionProfile i sourceKind sourceSummary shapeBefore shapeAfter transitionBefore transitionAfter
                    else
                        jsScriptCount <- jsScriptCount + 1
                        jsChars <- jsChars + int64 script.Length
                        let timing = Js.Program.runPageScriptForEffectsTimed script
                        jsCompileMs <- jsCompileMs + timing.CompileMs
                        jsExecMs <- jsExecMs + timing.ExecMs
                        jsLazyCompileMs <- jsLazyCompileMs + timing.LazyCompileMs
                        jsLazyCompileCount <- jsLazyCompileCount + timing.LazyCompileCount
                        jsAllocCompileBytes <- jsAllocCompileBytes + timing.ManagedAllocCompileBytes
                        jsAllocExecBytes <- jsAllocExecBytes + timing.ManagedAllocExecBytes
                        jsAllocTotalBytes <- jsAllocTotalBytes + timing.ManagedAllocTotalBytes
                        jsGC0CompileCount <- jsGC0CompileCount + timing.GC0CompileCount
                        jsGC1CompileCount <- jsGC1CompileCount + timing.GC1CompileCount
                        jsGC2CompileCount <- jsGC2CompileCount + timing.GC2CompileCount
                        jsGC0ExecCount <- jsGC0ExecCount + timing.GC0ExecCount
                        jsGC1ExecCount <- jsGC1ExecCount + timing.GC1ExecCount
                        jsGC2ExecCount <- jsGC2ExecCount + timing.GC2ExecCount
                        jsLazyShapeDelta <- jsLazyShapeDelta + timing.LazyShapeCountDelta
                        jsLazyShapeTransitionDelta <- jsLazyShapeTransitionDelta + timing.LazyShapeTransitionDelta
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
                            eprintfn "[js-metrics] script#%d kind=%s len=%d compile=%dms exec=%dms total=%dms lazyCompiles=%d lazyCompile=%dms allocCompile=%d allocExec=%d allocTotal=%d gcCompile=%d/%d/%d gcExec=%d/%d/%d lazyShapes=+%d lazyTransitions=+%d shapes=+%d shapesCompile=+%d shapesExec=+%d shapeCount=%d transitions=+%d transitionsCompile=+%d transitionsExec=+%d transitionCount=%d url=%s" i sourceKind script.Length timing.CompileMs timing.ExecMs timing.TotalMs timing.LazyCompileCount timing.LazyCompileMs timing.ManagedAllocCompileBytes timing.ManagedAllocExecBytes timing.ManagedAllocTotalBytes timing.GC0CompileCount timing.GC1CompileCount timing.GC2CompileCount timing.GC0ExecCount timing.GC1ExecCount timing.GC2ExecCount timing.LazyShapeCountDelta timing.LazyShapeTransitionDelta shapeDelta shapeCompileDelta shapeExecDelta timing.ShapeAfterExec transitionDelta transitionCompileDelta transitionExecDelta timing.ShapeTransitionsAfterExec sourceSummary
                            if traceShapeTransitions then
                                logShapeTransitionProfile i sourceKind sourceSummary timing.ShapeBefore timing.ShapeAfterExec timing.ShapeTransitionsBefore timing.ShapeTransitionsAfterExec
                    if traceGlobalNames.Length > 0 then
                        emitJsWindowProbe (sprintf "browse-global-trace script#%d.after" i) (Array.toList traceGlobalNames)
                    if traceBrowseTiming then
                        let runElapsedMs = elapsedMs scriptRunStart
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.run kind=%s elapsed=%dms" i sourceKind runElapsedMs
                    logTypeErrorDiag i sourceKind sourceSummary
                    restoreBuiltinPerf()
                    eprintfn "[run-script#%d] done" i
                    runWithEventLoopLabel (sprintf "post-script#%d.console1" i) (fun () ->
                        flushAndCollectConsole() |> ignore)
                    let microtaskStart = timestamp()
                    runWithEventLoopLabel (sprintf "post-script#%d.microtasks" i) (fun () ->
                        performBridgeMicrotaskCheckpoint 1000)
                    let microtaskElapsed = elapsedMs microtaskStart
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.microtasks elapsed=%dms" i microtaskElapsed
                    let browserTaskStart = timestamp()
                    let browserTasksDrained =
                        runWithEventLoopLabel (sprintf "post-script#%d.browserTasks" i) (fun () ->
                            drainBrowserTaskTimersWithoutPageTimers (sprintf "post-script#%d-browser-tasks" i))
                    if traceBrowseTiming && browserTasksDrained then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.browserTasks elapsed=%dms" i (elapsedMs browserTaskStart)
                    let readyAsyncStart = timestamp()
                    let readyAsyncDrained =
                        runWithEventLoopLabel (sprintf "post-script#%d.readyAsync" i) (fun () ->
                            drainReadyAsyncEventsWithoutTimers (sprintf "post-script#%d-ready-async" i))
                    let readyAsyncElapsed = elapsedMs readyAsyncStart
                    if traceBrowseTiming && readyAsyncDrained then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.readyAsync elapsed=%dms" i readyAsyncElapsed
                    let processStart = timestamp()
                    let processed =
                        runWithEventLoopLabel (sprintf "post-script#%d.processMessages1" i) (fun () ->
                            Browser.NativeBridge.processMessages region handles)
                    let processElapsed = elapsedMs processStart
                    jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.processMessages1 count=%d elapsed=%dms" i processed processElapsed
                    // Thin-DOM: per-script turn end — materialize ring mutations
                    // before dynamic-script discovery and downstream consumers.
                    Browser.DomCommandRing.flushIfPending ()
                    let dynamicScriptCount =
                        runWithEventLoopLabel (sprintf "post-script#%d.dynamicScripts" i) (fun () ->
                            drainQueuedDynamicScripts region handles effectivePageUrl)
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
                            runWithEventLoopLabel (sprintf "post-script#%d.drainAsync.round%d.processMessages" i rounds) (fun () ->
                                Browser.NativeBridge.processMessages region handles |> ignore)
                            jsProcessMessagesMs <- jsProcessMessagesMs + elapsedMs drainProcessStart
                            if not (hasPendingFetches()) && not (hasPendingWebSocketEvents()) then
                                keepFiring <- false
                    runWithEventLoopLabel (sprintf "post-script#%d.console2" i) (fun () ->
                        flushAndCollectConsole() |> ignore)
                    let processStart = timestamp()
                    let processed =
                        runWithEventLoopLabel (sprintf "post-script#%d.processMessages2" i) (fun () ->
                            Browser.NativeBridge.processMessages region handles)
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
                    logTypeErrorDiag i sourceKind sourceSummary
                    let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                    let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
                    if retAddr <> 0L || propHash <> 0L then
                        let propName = describeTypeErrorProp propHash
                        eprintfn "[js-bridge] TypeError diag: retAddr=0x%X prop='%s' propHash=0x%X" retAddr propName (uint64 propHash)
            try
                let dispatchLifecycle =
                    match System.Environment.GetEnvironmentVariable("JS_BRIDGE_DISPATCH_LIFECYCLE") with
                    | "0"
                    | "false"
                    | "False"
                    | "FALSE" -> false
                    | "1"
                    | "true"
                    | "True"
                    | "TRUE" -> true
                    | _ -> dispatchLifecycleEvents
                let traceLifecycle = System.Environment.GetEnvironmentVariable("JS_TRACE_BRIDGE_LIFECYCLE") = "1"
                let lifecycleStart = timestamp()
                if dispatchLifecycle then
                    let dispatchLifecyclePrimitive targetKind eventCode bubbles cancelable =
                        dispatchLifecycleEventPrimitive targetKind eventCode bubbles cancelable
                        runWithEventLoopLabel (sprintf "lifecycle.event%d.microtasks" eventCode) (fun () ->
                            performBridgeMicrotaskCheckpoint 1000)
                    let runLifecycleStep (label: string) (dispatch: unit -> unit) =
                        runWithEventLoopLabel (sprintf "lifecycle.%s.readyAsync" label) (fun () ->
                            drainReadyAsyncEventsWithoutTimers (sprintf "lifecycle.%s.ready-async" label) |> ignore)
                        if traceLifecycle || baselineJit then eprintfn "[bridge-lifecycle] step %s start" label
                        runWithEventLoopLabel (sprintf "lifecycle.%s.dispatch" label) dispatch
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
                runWithEventLoopLabel "lifecycle.console1" (fun () ->
                    flushAndCollectConsole() |> ignore)
                let processStart = timestamp()
                let processed =
                    runWithEventLoopLabel "lifecycle.processMessages" (fun () ->
                        Browser.NativeBridge.processMessages region handles)
                let processElapsed = elapsedMs processStart
                jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                if traceBrowseTiming then
                    eprintfn "[browse-timing] applyInlineScripts.lifecycle.processMessages count=%d elapsed=%dms" processed processElapsed
                let lifecycleDrainRoundLimit =
                    max 0 (int (envInt64 "JS_BRIDGE_LIFECYCLE_DRAIN_ROUNDS" 3L))
                let lifecycleDrainBudgetMs =
                    max 0L (envInt64 "JS_BRIDGE_LIFECYCLE_DRAIN_BUDGET_MS" 25L)
                let lifecycleDrainStart = timestamp()
                let mutable rounds = 0
                let mutable keepFiring = true
                while keepFiring && rounds < lifecycleDrainRoundLimit do
                    if rounds > 0 && lifecycleDrainBudgetMs > 0L && elapsedMs lifecycleDrainStart >= lifecycleDrainBudgetMs then
                        if traceLifecycle then
                            eprintfn
                                "[bridge-lifecycle] drain stop budget rounds=%d elapsed=%dms pending=%s"
                                rounds
                                (elapsedMs lifecycleDrainStart)
                                (pendingWorkSummary())
                        keepFiring <- false
                    else
                        rounds <- rounds + 1
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d start" rounds
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d sweep start pending=%s" rounds (pendingWorkSummary())
                        sweepAsyncToRing() |> ignore
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d sweep done pending=%s" rounds (pendingWorkSummary())
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick start pending=%s" rounds (pendingWorkSummary())
                        runWithEventLoopLabel (sprintf "lifecycle.round%d.tick" rounds) (fun () ->
                            runTick())
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick done pending=%s" rounds (pendingWorkSummary())
                        let processStart = timestamp()
                        let processed =
                            runWithEventLoopLabel (sprintf "lifecycle.round%d.processMessages" rounds) (fun () ->
                                Browser.NativeBridge.processMessages region handles)
                        let processElapsed = elapsedMs processStart
                        jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                        if traceBrowseTiming then
                            eprintfn "[browse-timing] applyInlineScripts.lifecycle.round%d.processMessages count=%d elapsed=%dms" rounds processed processElapsed
                        if not (hasPendingFetches()) && not (hasPendingWebSocketEvents()) && not (hasDueTimers()) then
                            keepFiring <- false
                runWithEventLoopLabel "lifecycle.console2" (fun () ->
                    flushAndCollectConsole() |> ignore)
                let processStart = timestamp()
                let processed =
                    runWithEventLoopLabel "lifecycle.final.processMessages" (fun () ->
                        Browser.NativeBridge.processMessages region handles)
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
                    "[js-metrics] summary classicScripts=%d modules=%d chars=%d setup=%dms compile=%dms exec=%dms lazyCompiles=%d lazyCompile=%dms allocCompile=%d allocExec=%d allocTotal=%d gcCompile=%d/%d/%d gcExec=%d/%d/%d lazyShapes=%d lazyTransitions=%d moduleTotal=%dms scriptTotal=%dms processMessages=%dms lifecycle=%dms shapeDelta=%d shapesCompile=%d shapesExec=%d shapeCount=%d transitions=%d transitionCount=%d totalApply=%dms"
                    jsScriptCount
                    jsModuleCount
                    jsChars
                    scriptsStartMs
                    jsCompileMs
                    jsExecMs
                    jsLazyCompileCount
                    jsLazyCompileMs
                    jsAllocCompileBytes
                    jsAllocExecBytes
                    jsAllocTotalBytes
                    jsGC0CompileCount
                    jsGC1CompileCount
                    jsGC2CompileCount
                    jsGC0ExecCount
                    jsGC1ExecCount
                    jsGC2ExecCount
                    jsLazyShapeDelta
                    jsLazyShapeTransitionDelta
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
            // Mid-run profiling dump: the browse process is usually killed by an
            // outer timeout during the post-navigation wait, so the exit-time
            // dump never fires. Emit here, after all page scripts have compiled
            // and executed (allCodeBlocks fully populated), so perf can symbolize.
            if System.Environment.GetEnvironmentVariable("JS_PERFMAP") = "1" then
                try Js.Runtime.BuiltinRegistry.dumpPerfMap() with _ -> ()
            if System.Environment.GetEnvironmentVariable("JS_BUILTIN_COUNTERS") = "1" then
                try
                    let c = Js.Runtime.Builtins.readBuiltinPerfCounters()
                    eprintfn "[builtin-counters] icSlowGet=%d objGetByName=%d objSetProp=%d"
                        c.IcSlowGet c.ObjGetByName c.ObjSetProp
                with _ -> ()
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

/// A key event targets the focused element (`focused`, its handle), or the document (0) when
/// nothing is focused: listeners on an input saw no keydown at all (React's onKeyDown).
let dispatchKeyToJs (focused: int option) (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) (onMutated: unit -> unit) : bool option =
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
        let target = defaultArg focused 0
        Browser.NativeBridge.sendKeyboardEvent region subType 0 target target 0us mods key |> ignore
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

/// Same-document navigation to `url` (only the fragment differs): location follows, then
/// popstate and hashchange fire at the window (HTML "navigate to a fragment"), so hash routers
/// (TodoMVC's filters) update instead of the page being loaded again.
let navigateFragmentInJs (bridge: PageJsBridge) (url: string) (onMutated: unit -> unit) =
    setModernDomUrl url
    try
        for eventType in [ "popstate"; "hashchange" ] do
            Browser.NativeBridge.sendCustomEvent bridge.Region 0 0 0 false false eventType "" |> ignore
            runTick()
            Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        onMutated ()
    with ex ->
        eprintfn "[js-bridge] fragment navigation dispatch error: %s" ex.Message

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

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

let private printModernDomTraceStats (label: string) =
    if modernDomTraceStatsEnabled() && modernDomTraceCounts.Count > 0 then
        let parts =
            modernDomTraceCounts
            |> Seq.map (fun pair -> pair.Key, pair.Value)
            |> Seq.sortByDescending snd
            |> Seq.map (fun (name, count) -> sprintf "%s=%d" name count)
            |> String.concat " "
        eprintfn "[modern-dom-stats] %s %s" label parts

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
            let activeScopeId, activeStmtIdx, activeStmtKind =
                Js.Runtime.ExecutionDiagnostics.getActiveBaselineExecPosition ()
            let activeFtIdx =
                try Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
                with _ -> -1L
            let throwFtIdx =
                try Js.IR.LowCodeGen.getTypeErrorFtIdx()
                with _ -> -1L
            eprintfn
                "[js-typeerror-diag] async=%s count=%d retAddr=0x%X prop='%s' propHash=0x%X reason=%d aux=0x%X callSite=%d exception=0x%X throwCount=%d throwAbort=%d throwFt=%d activeFt=%d activeScope=%d activeStmt=%d activeKind=%s"
                label
                count
                (uint64 retAddr)
                propName
                (uint64 propHash)
                (Js.IR.LowCodeGen.getTypeErrorReason())
                (uint64 (Js.IR.LowCodeGen.getTypeErrorAux()))
                (Js.IR.LowCodeGen.getTypeErrorCallSite())
                (uint64 exceptionValue)
                (Js.IR.LowCodeGen.getThrowWithUnwindCount())
                (Js.IR.LowCodeGen.getThrowWithUnwindTookAbort())
                throwFtIdx
                activeFtIdx
                activeScopeId
                activeStmtIdx
                activeStmtKind

/// Flush the JIT console output buffer and collect the lines.
let flushAndCollectConsole () : string list =
    try
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output ->
            let lines = output.Split('\n')
            for line in lines do
                if line.Length > 0 then
                    collectedConsoleOutput.Add(line)
                    if envFlag "JS_BROWSER_PRINT_PROBES" && line.StartsWith("probe:", StringComparison.Ordinal) then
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
            Js.Program.runPageScriptForEffects script
            flushAndCollectConsole() |> ignore
        with ex ->
            eprintfn "[probe:host:%s] js probe failed: %s" label ex.Message

let private emitJsDomStateProbe (label: string) =
    let safeLabel = label.Replace("'", "").Replace("\n", " ").Replace("\r", " ")
    let prefix = jsStringLiteral ("probe:dom:" + safeLabel + " ")
    let forceDefaultBaseSd =
        match System.Environment.GetEnvironmentVariable("JS_BROWSER_PROBE_FORCE_DEFAULT_BASE_SD") with
        | "1" | "true" | "True" | "TRUE" -> true
        | _ -> false
    let forceDefaultBaseSdJs = if forceDefaultBaseSd then "true" else "false"
    let callWriteEmbed =
        match System.Environment.GetEnvironmentVariable("JS_BROWSER_PROBE_CALL_WRITEEMBED") with
        | "1" | "true" | "True" | "TRUE" -> true
        | _ -> false
    let callWriteEmbedJs = if callWriteEmbed then "true" else "false"
    let script =
        "(function(){try{"
        + "function yn(v){return v?'1':'0'};"
        + "function kind(v){if(v===void 0)return'undefined';if(v===null)return'null';return typeof v;}"
        + "function one(s,n){s=String(s==null?'':s).replace(/\\s+/g,' ');return s.length>n?s.slice(0,n)+'...':s}"
        + "function desc(v){try{if(v===void 0)return'undefined';if(v===null)return'null';var t=typeof v;if(t==='string')return'str('+v.length+'):'+one(v,80);if(t==='number'||t==='boolean'||t==='bigint')return t+':'+String(v);if(t==='function')return'fn:'+((v&&v.name)||'');if(t==='object'){var ks=[];try{ks=Object.keys(v).slice(0,12)}catch(e){}return'obj:'+((v&&v.constructor&&v.constructor.name)||'')+' keys='+ks.join(',')}return t}catch(e){return'<desc:'+((e&&e.message)||e)+'>'}}"
        + "function attr(el,n){try{return el&&el.getAttribute?String(el.getAttribute(n)):''}catch(e){return'<throw>'}}"
        + "function has(el,n){try{return el&&el.hasAttribute&&el.hasAttribute(n)?'1':'0'}catch(e){return'<throw>'}}"
        + "function elem(e){try{if(!e)return'null';var tag=String(e.localName||e.tagName||'?').toLowerCase();var id=e.id?('#'+one(e.id,32)):'';var cn=String(e.className||'');var cls=cn?('.'+one(cn,48).replace(/ /g,'.')):'';var src=e.getAttribute&&e.getAttribute('src');var load=e.getAttribute&&e.getAttribute('data-loaded');var err=e.getAttribute&&e.getAttribute('data-error');var bits=[tag+id+cls,'kids='+(e.children?e.children.length:0),'txt='+(e.textContent?e.textContent.length:0)];if(src)bits.push('src='+one(src,96));if(load)bits.push('loaded='+load);if(err)bits.push('err='+err);return bits.join('/')}catch(x){return'<el:'+((x&&x.message)||x)+'>'}}"
        + "function kids(el,n){var r=[];try{var a=el&&el.children||[];for(var i=0;i<a.length&&i<n;i++)r.push(i+':'+elem(a[i]));}catch(e){r.push('<kids:'+((e&&e.message)||e)+'>')}return r.join('|')}"
        + "function scripts(n){var r=[];try{var a=document.scripts||[];for(var i=0;i<a.length&&i<n;i++)r.push(i+':'+elem(a[i]));}catch(e){r.push('<scripts:'+((e&&e.message)||e)+'>')}return r.join('|')}"
        + "function mapKeys(m){var r=[];if(!m)return'';try{if(m.keys){var it=m.keys(),n,g=0;while((n=it.next())&&!n.done&&g++<24)r.push(String(n.value));}}catch(e){r.push('<keys:'+((e&&e.message)||e)+'>')}try{if(!r.length&&m.forEach)m.forEach(function(v,k){if(r.length<24)r.push(String(k));});}catch(e){r.push('<forEach:'+((e&&e.message)||e)+'>')}return r.join(',')}"
        + "function field(o,p){try{var ks=Object.keys(o||{});for(var i=0;i<ks.length;i++)if(ks[i].indexOf(p)>=0)return o[ks[i]];}catch(e){}return void 0}"
        + "function cfg(n){try{return window.ytcfg&&window.ytcfg.get?String(window.ytcfg.get(n)):''}catch(e){return'<throw>'}}"
        + "function cfgd(n){try{return n+'='+desc(window.ytcfg&&window.ytcfg.get?window.ytcfg.get(n):void 0)}catch(e){return n+'=<throw:'+((e&&e.message)||e)+'>'}}"
        + "function ytcx(){try{var c=window.ytcfg&&window.ytcfg.get&&window.ytcfg.get('WEB_PLAYER_CONTEXT_CONFIGS');var e=c&&c.WEB_PLAYER_CONTEXT_CONFIG_ID_EMBEDDED_PLAYER;return'ctx='+desc(e)+';root='+desc(e&&e.rootElementId)+';js='+desc(e&&e.jsUrl)+';trustedJs='+desc(e&&e.trustedJsUrl)+';css='+desc(e&&e.cssUrl)+';trustedCss='+desc(e&&e.trustedCssUrl)}catch(x){return'ctx=<throw:'+((x&&x.message)||x)+'>'}}"
        + "function dbs(){try{var forceSd=" + forceDefaultBaseSdJs + ";var d=window.default_base;var p=d&&d.Us;var l=d&&d.Ld;var baseModule=l&&l.v&&l.v.get&&l.v.get('{base}');var ticks=(window.ytcsi&&window.ytcsi.gt&&window.ytcsi.gt('').tick)||{};var before=window.__probeDefaultBaseUsThen||'unset';if(forceSd&&d&&typeof d.Sd==='function'&&window.__probeDefaultBaseSdForced!==1){window.__probeDefaultBaseSdForced=1;try{d.Sd();window.__probeDefaultBaseSdResult='called'}catch(sdEx){window.__probeDefaultBaseSdResult='throw:'+((sdEx&&sdEx.name)||typeof sdEx)+':'+((sdEx&&sdEx.message)||String(sdEx))}}if(p&&typeof p.then==='function'&&window.__probeDefaultBaseUsArmed!==1){window.__probeDefaultBaseUsArmed=1;window.__probeDefaultBaseUsThen='pending';p.then(function(v){window.__probeDefaultBaseUsThen='fulfilled:'+desc(v);console.log(" + prefix + "+'defaultBaseUsThen='+window.__probeDefaultBaseUsThen)},function(e){window.__probeDefaultBaseUsThen='rejected:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e));console.log(" + prefix + "+'defaultBaseUsThen='+window.__probeDefaultBaseUsThen)})}return'default_base='+desc(d)+';Ld='+desc(l)+';LdJ='+desc(l&&l.j)+';LdY='+desc(l&&l.Y)+';LdMap='+mapKeys(l&&l.v)+';baseModule='+desc(baseModule)+';baseLoaded='+(baseModule&&baseModule.isLoaded?String(baseModule.isLoaded()):'')+';baseO='+desc(baseModule&&baseModule.o)+';baseOLen='+(baseModule&&baseModule.o&&baseModule.o.length)+';Us='+desc(p)+';UsThen='+desc(p&&p.then)+';Sd='+desc(d&&d.Sd)+';forcedSd='+String(window.__probeDefaultBaseSdResult||'no')+';cssRow='+desc(window._F_cssRowKey)+';cssSig='+desc(window._F_combinedSignature)+';installCss='+desc(window._F_installCss)+';mm_is='+yn(Object.prototype.hasOwnProperty.call(ticks,'mm_is'))+';mm_ie='+yn(Object.prototype.hasOwnProperty.call(ticks,'mm_ie'))+';ModuleManagerInit='+desc(window._ModuleManager_initialize)+';dbMMInit='+desc(d&&d._ModuleManager_initialize)+';na='+desc(d&&d.na)+';ra='+desc(d&&d.ra)+';probeUsThen='+String(window.__probeDefaultBaseUsThen||before)}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "function callwe(){try{if(!(" + callWriteEmbedJs + "))return'skip';if(typeof window.writeEmbed!=='function')return'not-fn:'+desc(window.writeEmbed);if(window.__probeWriteEmbedCalled===1)return'already';window.__probeWriteEmbedCalled=1;var r=window.writeEmbed();return'called:'+desc(r)}catch(e){return'throw:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))+':stack='+one(e&&e.stack,600)}}"
        + "function ytgs(){try{var base=document.getElementById('base-js');var app=window.yt&&window.yt.player&&window.yt.player.Application;return'yt='+desc(window.yt)+';ytplayer='+desc(window.ytplayer)+';yt.player='+desc(window.yt&&window.yt.player)+';Application='+desc(app)+';create='+desc(app&&app.create)+';createAlt='+desc(app&&app.createAlternate)+';writeEmbed='+desc(window.writeEmbed)+';_yt_player='+desc(window._yt_player)+';baseSrc='+desc(base&&base.src)+';ytcfg='+desc(window.ytcfg)+';'+cfgd('PLAYER_CONFIG')+';'+cfgd('PLAYER_VARS')+';'+cfgd('WEB_PLAYER_CONTEXT_CONFIGS')+';'+cfgd('PLAYER_JS_URL')+';'+ytcx()}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "function ytapi(){try{var api=window.__ytLastInternalApi;var result=window.__ytLastAppCreateResult;var mp=document.getElementById('movie_player');function invoke(n){try{var f=api&&api[n];if(typeof f!=='function')return n+'='+desc(f);return n+'='+desc(f.call(api))}catch(e){return n+'=<throw:'+((e&&e.name)||typeof e)+':'+one((e&&e.message)||String(e),80)+'>'}}function invoke1(n,a){try{var f=api&&api[n];if(typeof f!=='function')return n+'('+a+')='+desc(f);return n+'('+a+')='+desc(f.call(api,a))}catch(e){return n+'('+a+')=<throw:'+((e&&e.name)||typeof e)+':'+one((e&&e.message)||String(e),80)+'>'}}function vd(v){try{if(!v)return desc(v);function alen(x){try{return x&&x.length!==void 0?String(x.length):desc(x)}catch(e){return'<len:'+((e&&e.message)||e)+'>'}}function call(o,n){try{var f=o&&o[n];return typeof f==='function'?desc(f.call(o)):desc(f)}catch(e){return'<throw:'+((e&&e.name)||typeof e)+':'+one((e&&e.message)||String(e),60)+'>'}}function sd(o,p){try{var s=o&&o.streamingData;return p+'='+desc(s)+';'+p+'.formats='+alen(s&&s.formats)+';'+p+'.adaptiveFormats='+alen(s&&s.adaptiveFormats)+';'+p+'.hls='+desc(s&&s.hlsManifestUrl)+';'+p+'.dash='+desc(s&&s.dashManifestUrl)+';'+p+'.sabr='+desc(s&&s.serverAbrStreamingUrl)}catch(e){return p+'=<sd:'+((e&&e.message)||e)+'>'}}var names=['video_id','isPlayable','errorCode','errorReason','reason','status','playabilityStatus','title','isLive','isLivePlayback','isManifestless','allowLiveDvr','cpn','author','qn','adaptiveFormats','i9','hlsvp','bM','loading','wc','lengthSeconds','cotn','Yt','Zm','isPremiere'];var out=[];for(var i=0;i<names.length;i++)out.push(names[i]+'='+desc(v[names[i]]));out.push('jI='+call(v,'jI'));out.push('bI='+call(v,'bI'));out.push('isLoaded='+call(v,'isLoaded'));out.push('isOtf='+call(v,'isOtf'));out.push('mp='+call(v,'mp'));out.push('n3='+call(v,'n3'));out.push(sd(v.playerResponse,'playerResponse'));out.push(sd(v.raw_player_response,'raw'));var m=v.A;out.push('manifest='+desc(m));out.push('manifestSource='+desc(m&&m.sourceUrl));out.push('manifestLive='+desc(m&&m.isLive));out.push('manifestless='+desc(m&&m.isManifestless));out.push('manifestDuration='+desc(m&&m.duration));return out.join(',')}catch(e){return'<vd:'+((e&&e.message)||e)+'>'}}var videoDataValue;try{videoDataValue=api&&typeof api.getVideoData==='function'?api.getVideoData():undefined}catch(vde){videoDataValue='throw:'+((vde&&vde.message)||vde)}return'result='+desc(result)+';api='+desc(api)+';apiErr='+String(window.__ytLastInternalApiError||'')+';movie='+desc(mp)+';movieKids='+(mp&&mp.children?mp.children.length:0)+';movieText='+(mp&&mp.textContent?mp.textContent.length:0)+';videoData='+desc(videoDataValue)+';videoDataFields='+vd(videoDataValue)+';playerState='+invoke('getPlayerState')+';appState='+invoke('getAppState')+';adState='+invoke('getAdState')+';presenting='+invoke('getPresentingPlayerType')+';canPlayMp4='+invoke1('canPlayType','video/mp4; codecs=\"avc1.42E01E\"')+';canPlayWebm='+invoke1('canPlayType','video/webm; codecs=\"vp9\"')}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "function sigs(){try{var api=window.ytsignals;var inst=api&&api.getInstance&&api.getInstance();if(!inst)return'none';var sig=inst.signals&&inst.signals.join?inst.signals.join(','):'';var parked=field(inst,'parkedJobs');var compound=inst.compoundSignals;var processors=inst.parkedProcessors;return'signals='+sig+';parked='+mapKeys(parked)+';processors='+mapKeys(processors)+';compound='+mapKeys(compound)+';cold=H'+cfg('IS_HOMEPAGE_COLD')+',R'+cfg('IS_RESULTS_PAGE_COLD')+',W'+cfg('IS_WATCH_PAGE_COLD')}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "function sched(){try{var api=window.yt&&window.yt.scheduler&&window.yt.scheduler.instance;var s=window.ytglobal&&window.ytglobal.schedulerInstanceInstance_;if(!s)return'api='+kind(api);var q=[],h=0;if(s.i)for(var i=0;i<s.i.length;i++)if(s.i[i]&&s.i[i].length)q.push(i+':'+s.i[i].length);try{for(var k in s.h)Object.prototype.hasOwnProperty.call(s.h,k)&&h++;}catch(e){}function qd(p){var a=s.i&&s.i[p]||[],r=[];for(var n=0;n<a.length&&n<4;n++){var id=a[n],fn=s.h&&s.h[id],txt='';try{txt=String(fn).slice(0,72).replace(/\\s+/g,' ')}catch(e){}r.push(String(id)+':'+kind(fn)+':'+((fn&&fn.name)||'')+':'+txt)}return r.join('~')}return'api='+kind(api)+';j='+String(s.j)+';budget='+String(s.o)+';slice='+String(s.O)+';paused='+yn(s.D)+';active='+yn(s.l)+';timer='+String(s.g)+';mode='+String(s.m)+';jobs='+h+';q='+q.join(',')+';q5='+qd(5)+';q4='+qd(4)+';q3='+qd(3)+';q2='+qd(2)+';q1='+qd(1)+';q0='+qd(0)}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "function csi(){try{var g=window.ytcsi&&window.ytcsi.gt&&window.ytcsi.gt('');var t=g&&g.tick||{};return'apa_b='+yn(Object.prototype.hasOwnProperty.call(t,'apa_b'))+',apa_a='+yn(Object.prototype.hasOwnProperty.call(t,'apa_a'))+',apr='+yn(Object.prototype.hasOwnProperty.call(t,'apr'))}catch(e){return'error:'+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e))}}"
        + "var app=document.querySelector('ytd-app');"
        + "var pm=document.querySelector('ytd-page-manager');"
        + "var watch=document.querySelector('ytd-watch-flexy');"
        + "var video=document.querySelector('video');"
        + "var body=document.body;"
        + "var out=[];"
        + "out.push('ready='+document.readyState);"
        + "out.push('app='+yn(app));"
        + "out.push('appCtor='+(app&&app.constructor&&app.constructor.name||''));"
        + "out.push('disable='+has(app,'disable-upgrade'));"
        + "out.push('state='+attr(app,'state'));"
        + "out.push('root='+kind(app&&app.root));"
        + "out.push('shadow='+kind(app&&app.shadowRoot));"
        + "out.push('ce='+kind(window.customElements&&window.customElements.get&&window.customElements.get('ytd-app')));"
        + "out.push('pm='+yn(pm));"
        + "out.push('watch='+yn(watch));"
        + "out.push('video='+yn(video));"
        + "out.push('bodyKids='+(body&&body.children?body.children.length:0));"
        + "out.push('ytcfg='+kind(window.ytcfg));"
        + "out.push('initialData='+kind(window.ytInitialData));"
        + "out.push('ytSignals='+sigs());"
        + "out.push('ytScheduler='+sched());"
        + "out.push('ytcsi='+csi());"
        + "console.log(" + prefix + "+out.join(' '));"
        + "console.log(" + prefix + "+'body='+kids(body,16));"
        + "console.log(" + prefix + "+'scripts='+scripts(32));"
        + "console.log(" + prefix + "+'ytGlobals='+ytgs());"
        + "console.log(" + prefix + "+'ytApp='+ytapi());"
        + "console.log(" + prefix + "+'defaultBase='+dbs());"
        + "console.log(" + prefix + "+'writeEmbedCall='+callwe());"
        + "}catch(e){console.log(" + prefix + "+'error='+((e&&e.name)||typeof e)+':'+((e&&e.message)||String(e)));}})()"
    try
        Js.Program.runPageScriptForEffects script
        flushAndCollectConsole() |> ignore
        let drained = Js.Compile.Compile.performMicrotaskCheckpointBounded 1000
        if drained > 0 then
            flushAndCollectConsole() |> ignore
        printModernDomTraceStats safeLabel
    with ex ->
        eprintfn "[probe:dom:%s] js probe failed: %s" safeLabel ex.Message

let printDomStateProbe (label: string) =
    emitJsDomStateProbe label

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

// Timer callbacks and arguments live in the JIT heap. The host tracks only
// primitive timer deadlines so the pump can wake/redraw without knowing
// anything about JS values.
let private hostTimerLock = obj()
let mutable private hostTimerDeadlines = System.Collections.Generic.Dictionary<int, int64>()
let mutable private hostTimerKinds = System.Collections.Generic.Dictionary<int, int>()
let mutable private hostTimerCursor = 0
let mutable private browserTestReports = System.Collections.Generic.Dictionary<int, BrowserTestReport>()
let mutable private pendingBrowserTestReports = System.Collections.Generic.Dictionary<int, System.Text.StringBuilder>()
let mutable private testReportRuntimeBuiltinsRegistered = false
let timerEntryCount () = lock hostTimerLock (fun () -> hostTimerDeadlines.Count)
let timerRootCount () = 0
let mutable private fetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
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
let mutable private activeTimerCallbackMicrotaskHeadAtEnter = 0L
let mutable private activeTimerCallbackMicrotaskTailAtEnter = 0L
let private timerCallbackNames = System.Collections.Generic.Dictionary<int, string>()
let mutable private timerCallbackRegisterCount = 0L
let mutable private deferPromiseReactionsForTimerYieldImpl : (unit -> unit) = fun () -> ()
let mutable private restorePromiseReactionsForTimerYieldImpl : (unit -> unit) = fun () -> ()

let private hostNowMs () : int64 =
    (System.Diagnostics.Stopwatch.GetTimestamp() - hostTimerBaseTimestamp) * 1000L
    / System.Diagnostics.Stopwatch.Frequency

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

let private timerCallbackFetchYieldActive () =
    if timerCallbackFetchYieldDeadlineMs <= 0L then false
    elif hostNowMs() >= timerCallbackFetchYieldDeadlineMs then
        timerCallbackFetchYieldDeadlineMs <- 0L
        restoreDeferredTimerMicrotasks()
        false
    elif fetchTasks.Count > 0 || completedFetches.Count > 0 then true
    elif readDeferredTimerMicrotaskHead() <> 0L then true
    else
        timerCallbackFetchYieldDeadlineMs <- 0L
        false

let private timerCallbackEnterFromJit (timerId: int64) (kind: int64) : int64 =
    let id = int timerId
    let timerKind = int kind
    activeTimerCallbackId <- id
    activeTimerCallbackKind <- timerKind
    activeTimerCallbackStartMs <- hostNowMs()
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
        if fetchTasks.Count > 0 || completedFetches.Count > 0 then
            let yieldWindowMs = timerCallbackFetchYieldWindowMs()
            if yieldWindowMs > 0L then
                timerCallbackFetchYieldDeadlineMs <- hostNowMs() + yieldWindowMs
                deferMicrotasksQueuedDuringActiveTimer()
    if timerCallbackTraceEnabled() || elapsed >= timerCallbackLongThresholdMs() then
        eprintfn "[bridge-timer-callback] leave id=%d elapsed=%dms name=%s timers=%d fetch=%d/%d" id elapsed (timerCallbackName id) (timerEntryCount()) fetchTasks.Count completedFetches.Count
    if activeTimerCallbackId = id then
        activeTimerCallbackId <- 0
        activeTimerCallbackKind <- 0
        activeTimerCallbackStartMs <- 0L
    1L

let private armHostTimerFromJit (timerId: int64) (deadlineMs: int64) (kind: int64) : int64 =
    if timerId > 0L then
        lock hostTimerLock (fun () ->
            let id = int timerId
            hostTimerDeadlines.[id] <- deadlineMs
            hostTimerKinds.[id] <- int kind)
        if envFlag "JS_TRACE_BRIDGE_TIMER" then
            eprintfn "[bridge-timer] arm id=%d deadline=%d kind=%d" timerId deadlineMs kind
        armManagedTimerWake()
        wakeHostWait()
        1L
    else
        0L

let private clearHostTimerFromJit (timerId: int64) : int64 =
    if timerId > 0L then
        lock hostTimerLock (fun () ->
            let id = int timerId
            hostTimerDeadlines.Remove(id) |> ignore
            hostTimerKinds.Remove(id) |> ignore)
        if envFlag "JS_TRACE_BRIDGE_TIMER" then
            eprintfn "[bridge-timer] clear id=%d" timerId
        armManagedTimerWake()
        wakeHostWait()
        1L
    else
        0L

let private takeDueHostTimerFromJit (preferredKind: int64) : int64 =
    lock hostTimerLock (fun () ->
        if hostTimerDeadlines.Count = 0 then
            if envFlag "JS_TRACE_BRIDGE_TIMER" then
                eprintfn "[bridge-timer] take preferred=%d selected=0 empty" preferredKind
            0L
        else
            let now = hostNowMs()
            let preferred = int preferredKind
            let due =
                hostTimerDeadlines
                |> Seq.choose (fun kv ->
                    let id = kv.Key
                    let deadline = kv.Value
                    if deadline > now then
                        None
                    elif preferred >= 0 &&
                         (match hostTimerKinds.TryGetValue(id) with | true, kind -> kind | false, _ -> 0) <> preferred then
                        None
                    else
                        Some (id, deadline))
                |> Seq.toArray
            if due.Length = 0 then
                if envFlag "JS_TRACE_BRIDGE_TIMER" then
                    eprintfn "[bridge-timer] take preferred=%d selected=0 due=0 timers=%d" preferredKind hostTimerDeadlines.Count
                0L
            else
                let earliestDeadline =
                    due
                    |> Array.map snd
                    |> Array.min
                let earliestDue =
                    due
                    |> Array.choose (fun (id, deadline) ->
                        if deadline = earliestDeadline then Some id else None)
                let afterCursor =
                    earliestDue
                    |> Array.filter (fun id -> id > hostTimerCursor)
                let selected =
                    if afterCursor.Length > 0 then
                        afterCursor |> Array.min
                    else
                        earliestDue |> Array.min
                hostTimerCursor <- selected
                if envFlag "JS_TRACE_BRIDGE_TIMER" then
                    eprintfn "[bridge-timer] take preferred=%d selected=%d due=%d cursor=%d" preferredKind selected due.Length hostTimerCursor
                int64 selected)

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

let private startFetchRequestFromMessage (id: int) (message: string) : unit =
    let requestBaseUrl = fetchBaseUrl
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
            let id = int chainId
            let len = Browser.SharedMemory.immutableBufferChainLength id |> Option.defaultValue 0
            if System.Environment.GetEnvironmentVariable("JS_TRACE_FETCH_PRIMITIVES") = "1" then
                eprintfn "[fetch-primitive] buffer-length chain=%d len=%d" id len
            int64 len))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_buffer_u8"
        (Js.Compile.Compile.DomBinaryDelegate(fun chainId offset ->
            int64 (Browser.SharedMemory.immutableBufferChainByteAt (int chainId) (int offset) |> Option.defaultValue 0)))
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
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_commit"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderCommitFromPrimitives (int builderId))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_buffer_builder_abort"
        (Js.Compile.Compile.DomUnaryDelegate(fun builderId ->
            int64 (bufferBuilderAbortFromPrimitives (int builderId))))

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
       "quotelang-promise-defer-timer-reactions", Js.QuoteLang.BrowserPromiseRuntime.promiseDeferTimerReactionsQuotation
       "quotelang-promise-restore-timer-reactions", Js.QuoteLang.BrowserPromiseRuntime.promiseRestoreTimerReactionsQuotation
       "quotelang-webrtc-install", Js.QuoteLang.BrowserWebRtcRuntime.webRtcGlobalsQuotation
       "quotelang-dom-install", Js.QuoteLang.BrowserDomRuntime.domGlobalsQuotation
       "quotelang-timer-tick", Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation
       "quotelang-timer-browser-task-tick", Js.QuoteLang.BrowserTimerRuntime.timerBrowserTaskTickQuotation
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
        if compiledNow then
            compiledAny <- true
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

let private installWebRtcQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-webrtc-install" Js.QuoteLang.BrowserWebRtcRuntime.webRtcGlobalsQuotation

let private installTimerQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-timer-install" Js.QuoteLang.BrowserTimerRuntime.timerGlobalsQuotation

let private installPromiseQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-promise-install" Js.QuoteLang.BrowserPromiseRuntime.promiseGlobalsQuotation

let private installPromiseTimerYieldQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let deferThunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-promise-defer-timer-reactions"
            Js.QuoteLang.BrowserPromiseRuntime.promiseDeferTimerReactionsQuotation
    let restoreThunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-promise-restore-timer-reactions"
            Js.QuoteLang.BrowserPromiseRuntime.promiseRestoreTimerReactionsQuotation
    deferPromiseReactionsForTimerYieldImpl <-
        fun () ->
            Js.Compile.Compile.runWithHeapNamed "quotelang-promise-defer-timer-reactions" deferThunk |> ignore
            Js.Compile.BridgeClass.syncAllocPtr()
    restorePromiseReactionsForTimerYieldImpl <-
        fun () ->
            Js.Compile.Compile.runWithHeapNamed "quotelang-promise-restore-timer-reactions" restoreThunk |> ignore
            Js.Compile.BridgeClass.syncAllocPtr()

let private installDomQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    let thunk, _ = getQuoteLangThunk jit "quotelang-dom-install" Js.QuoteLang.BrowserDomRuntime.domGlobalsQuotation
    Js.Compile.Compile.runWithHeapNamed "quotelang-dom-install" thunk |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

let private installTestReportQuoteLangRuntimeGlobals (jit: Js.Asm.Jit.JitCompiler) : unit =
    runQuoteLangInstaller jit "quotelang-test-report-install" Js.QuoteLang.BrowserTestRuntime.testReportGlobalsQuotation

let private compileTimerQuoteLangTick (jit: Js.Asm.Jit.JitCompiler) =
    let thunk, _ = getQuoteLangThunk jit "quotelang-timer-tick" Js.QuoteLang.BrowserTimerRuntime.timerTickQuotation
    thunk

let private compileTimerBrowserTaskQuoteLangTick (jit: Js.Asm.Jit.JitCompiler) =
    let thunk, _ =
        getQuoteLangThunk
            jit
            "quotelang-timer-browser-task-tick"
            Js.QuoteLang.BrowserTimerRuntime.timerBrowserTaskTickQuotation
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
    EventCode: int
    ReadyState: int
    NetworkState: int
    ErrorCode: int
    Message: string
}

type WsConnection = {
    Socket: System.Net.WebSockets.ClientWebSocket
    Url: string
    CancelSource: System.Threading.CancellationTokenSource
}

let mutable private wsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
let mutable private wsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
let mutable private nextWsId = 1
let mutable private mediaEvents = System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()

// WebRTC state — events come from Platform.WebRtcManager, consumed by JS builtins
let mutable private rtcEvents = System.Collections.Concurrent.ConcurrentQueue<int * Platform.WebRtcManager.RtcEventKind>()

let private enqueueWsEvent id kind =
    wsEvents.Enqueue((id, kind))
    wakeHostWait()

let private enqueueMediaEvent handle eventCode readyState networkState errorCode message =
    mediaEvents.Enqueue({
        Handle = handle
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

let private timerCallbackRegisterValueFromJit (timerIdBits: int64) (callbackBits: int64) : int64 =
    let timerId =
        if (timerIdBits &&& 7L) = int64 Js.Value.Tagged.Tag.Smi then int (timerIdBits >>> 3)
        else int timerIdBits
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
                "[bridge-timer-callback] register-value id=%d timerBits=0x%X callback=0x%X label=%s"
                timerId
                (uint64 timerIdBits)
                (uint64 callbackBits)
                label
        int64 Js.Value.Tagged.jsUndefined
    else
        int64 Js.Value.Tagged.jsUndefined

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
    Platform.WebRtcManager.createPeerConnection servers

let private rtcCreateOffer (pcId: int) : int =
    let sdp = Platform.WebRtcManager.createOffer pcId
    createWsChainFromString sdp

let private rtcCreateAnswer (_pcId: int) : int =
    // Platform.WebRtcManager has no createAnswer yet (LiveKit flow uses
    // createOffer + setRemoteDescription(answer)). Return an empty chain so JS
    // promise resolves with "" rather than crashing.
    createWsChainFromString ""

let private rtcSetLocalDescription (pcId: int) (typeChainId: int) (sdpChainId: int) : int =
    let sdpType = takeUtf8ChainString typeChainId
    let sdp = takeUtf8ChainString sdpChainId
    Platform.WebRtcManager.setLocalDescription pcId
        (if sdpType = "" then "offer" else sdpType) sdp
    1

let private rtcSetRemoteDescription (pcId: int) (typeChainId: int) (sdpChainId: int) : int =
    let sdpType = takeUtf8ChainString typeChainId
    let sdp = takeUtf8ChainString sdpChainId
    Platform.WebRtcManager.setRemoteDescription pcId
        (if sdpType = "" then "answer" else sdpType) sdp
    1

let private rtcAddIceCandidate (pcId: int) (candidateChainId: int) (sdpMidChainId: int) : int =
    let candidate = takeUtf8ChainString candidateChainId
    let sdpMid = takeUtf8ChainString sdpMidChainId
    Platform.WebRtcManager.addIceCandidate pcId candidate
        (if sdpMid = "" then "0" else sdpMid)
    1

let private rtcClosePeerConnection (pcId: int) : int =
    Platform.WebRtcManager.closePeerConnection pcId
    1

let private rtcEnableMedia (pcId: int) : int =
    Platform.WebRtcManager.enableMedia pcId
    1

let private rtcCreateDataChannel (pcId: int) (labelChainId: int) : int =
    let label = takeUtf8ChainString labelChainId
    Platform.WebRtcManager.createDataChannel pcId label

let private rtcSendDataChannel (pcId: int) (dcId: int) (dataChainId: int) : int =
    let data = takeUtf8ChainString dataChainId
    Platform.WebRtcManager.sendDataChannelMessage pcId dcId data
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

/// Per-tab bridge state snapshot
type BridgeTabState = {
    CanvasByCtxBits: System.Collections.Generic.Dictionary<int64, CanvasState>
    CanvasFBsByNodeId: System.Collections.Generic.Dictionary<int, R.Framebuffer>
    HostTimerDeadlines: System.Collections.Generic.Dictionary<int, int64>
    HostTimerKinds: System.Collections.Generic.Dictionary<int, int>
    HostTimerCursor: int
    FetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>
    CompletedFetches: System.Collections.Generic.Queue<FetchResult>
    AnnouncedFetchResponses: System.Collections.Generic.HashSet<int>
    LiveFetchBodyChainRefs: System.Collections.Generic.Dictionary<int, int>
    FetchBaseUrl: string
    TotalFetchesStarted: int
    TotalFetchesCompleted: int
    WsConnections: System.Collections.Generic.Dictionary<int, WsConnection>
    WsEvents: System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>
    NextWsId: int
    MediaEvents: System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>
    RtcState: Platform.WebRtcManager.RtcTabState
}

/// Save current module-level bridge state into a snapshot
let saveBridgeState () : BridgeTabState = {
    CanvasByCtxBits = canvasByCtxBits
    CanvasFBsByNodeId = canvasFBsByNodeId
    HostTimerDeadlines = lock hostTimerLock (fun () -> System.Collections.Generic.Dictionary<int, int64>(hostTimerDeadlines))
    HostTimerKinds = lock hostTimerLock (fun () -> System.Collections.Generic.Dictionary<int, int>(hostTimerKinds))
    HostTimerCursor = lock hostTimerLock (fun () -> hostTimerCursor)
    FetchTasks = fetchTasks
    CompletedFetches = completedFetches
    AnnouncedFetchResponses = announcedFetchResponses
    LiveFetchBodyChainRefs = liveFetchBodyChainRefs
    FetchBaseUrl = fetchBaseUrl
    TotalFetchesStarted = totalFetchesStarted
    TotalFetchesCompleted = totalFetchesCompleted
    WsConnections = wsConnections
    WsEvents = wsEvents
    NextWsId = nextWsId
    MediaEvents = mediaEvents
    RtcState = Platform.WebRtcManager.saveState()
}

/// Restore module-level bridge state from a snapshot
let restoreBridgeState (s: BridgeTabState) =
    canvasByCtxBits <- s.CanvasByCtxBits
    canvasFBsByNodeId <- s.CanvasFBsByNodeId
    lock hostTimerLock (fun () ->
        hostTimerDeadlines <- s.HostTimerDeadlines
        hostTimerKinds <- s.HostTimerKinds
        hostTimerCursor <- s.HostTimerCursor)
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
    nextWsId <- s.NextWsId
    mediaEvents <- s.MediaEvents
    Platform.WebRtcManager.restoreState s.RtcState

/// Create a fresh (empty) bridge state for a new tab
let freshBridgeState () : BridgeTabState = {
    CanvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
    CanvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
    HostTimerDeadlines = System.Collections.Generic.Dictionary<int, int64>()
    HostTimerKinds = System.Collections.Generic.Dictionary<int, int>()
    HostTimerCursor = 0
    FetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<FetchResult>>()
    CompletedFetches = System.Collections.Generic.Queue<FetchResult>()
    AnnouncedFetchResponses = System.Collections.Generic.HashSet<int>()
    LiveFetchBodyChainRefs = System.Collections.Generic.Dictionary<int, int>()
    FetchBaseUrl = ""
    TotalFetchesStarted = 0
    TotalFetchesCompleted = 0
    WsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
    WsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    NextWsId = 1
    MediaEvents = System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()
    RtcState = Platform.WebRtcManager.freshState()
}

let disposeBridgeState (s: BridgeTabState) : unit =
    for result in s.CompletedFetches do
        releaseFetchResultBuffer result
    s.CompletedFetches.Clear()
    s.AnnouncedFetchResponses.Clear()
    releaseTrackedFetchBodyChainRefs s.LiveFetchBodyChainRefs

let releaseCurrentManagedResponseBuffers () : unit =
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
        if System.Environment.GetEnvironmentVariable("JS_TRACE_BOOTSTRAP_API") = "1" then
            eprintfn "[fetch-xhr-surface] install failed: %s" ex.Message

let private registerEventLoopPrimitiveBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    registerSharedBufferPrimitiveBuiltins jit
    Js.Compile.Compile.initEventLoopBoundary jit
    hostTimerBaseTimestamp <- System.Diagnostics.Stopwatch.GetTimestamp()
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_now_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostNowMs()))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_event_loop_budget_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () -> hostEventLoopBudgetMs))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgUnitBuiltin1 jit "browser_host_wait_ms"
        (Js.Compile.Compile.DomUnaryDelegate(fun ms ->
            waitHostOrTimeout ms
            0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin3 jit "browser_host_timer_arm"
        (Js.Compile.Compile.DomTernaryDelegate(fun timerId deadlineMs kind ->
            armHostTimerFromJit timerId deadlineMs kind))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_host_timer_clear"
        (Js.Compile.Compile.DomUnaryDelegate(fun timerId ->
            clearHostTimerFromJit timerId))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_host_timer_take_due"
        (Js.Compile.Compile.DomUnaryDelegate(fun preferredKind ->
            takeDueHostTimerFromJit preferredKind))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_async_ready"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if hostAsyncReadyProbe() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ResultBuiltin0 jit "browser_host_timer_callback_debug_enabled"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if timerCallbackTraceEnabled() then 1L else 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin2 jit "browser_host_timer_callback_register_name"
        (Js.Compile.Compile.DomBinaryDelegate(fun timerId nameChainId ->
            timerCallbackRegisterNameFromJit timerId nameChainId))
    Js.Compile.Compile.registerManagedPrimitiveI64ArgI64ResultBuiltin2 jit "browser_host_timer_callback_register_value"
        (Js.Compile.Compile.DomBinaryDelegate(fun timerIdBits callbackBits ->
            timerCallbackRegisterValueFromJit timerIdBits callbackBits))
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
        if System.Environment.GetEnvironmentVariable("JS_TRACE_BOOTSTRAP_API") = "1" then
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
        if System.Environment.GetEnvironmentVariable("JS_TRACE_TEST_REPORT_SURFACE") = "1" then
            eprintfn "[test-report-surface] install failed: %s" ex.Message


let resetFetches () =
    for result in completedFetches do
        releaseFetchResultBuffer result
    fetchTasks.Clear()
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
let hasPendingMediaEvents () = not mediaEvents.IsEmpty

let resetTimers () =
    lock hostTimerLock (fun () ->
        hostTimerDeadlines.Clear()
        hostTimerKinds.Clear()
        hostTimerCursor <- 0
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
                | true, ev ->
                    if Browser.NativeBridge.sendMediaEvent region ev.Handle (uint16 ev.EventCode) ev.ReadyState ev.NetworkState ev.ErrorCode ev.Message then
                        let mutable dequeued = Unchecked.defaultof<MediaEventKind>
                        mediaEvents.TryDequeue(&dequeued) |> ignore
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

let private hasOverdueHostTimer () =
    lock hostTimerLock (fun () ->
        if hostTimerDeadlines.Count = 0 then
            false
        else
            let now = hostNowMs()
            hostTimerDeadlines.Values |> Seq.exists (fun deadline -> deadline <= now))

let private hostAsyncReadyForRuntimeLoop () : bool =
    checkCompletedFetches() |> ignore
    if completedFetches.Count = 0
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
    || timerCallbackFetchYieldActive()
    || not wsEvents.IsEmpty
    || Platform.WebRtcManager.hasPendingEvents()
    || not rtcEvents.IsEmpty

do hostAsyncReadyProbe <- hostAsyncReadyForRuntimeLoop

/// Sweep pending RTC events from WebRtcManager into ring. Returns true if any written.
let sweepRtcEventsToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    // Move events from WebRtcManager's queue to our local queue for consumption by JS builtins
    let mgrEvents = Platform.WebRtcManager.getEvents()
    let mutable ev = Unchecked.defaultof<int * Platform.WebRtcManager.RtcEventKind>
    while mgrEvents.TryDequeue(&ev) do
        rtcEvents.Enqueue(ev)

    if rtcEvents.IsEmpty then false
    else
        let mutable count = 0
        for (pcHandle, kind) in rtcEvents.ToArray() do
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
            Browser.NativeBridge.sendRtcEvent region pcHandle subType |> ignore
            count <- count + 1
        count > 0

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
    let m = sweepMediaEventsToRing ()
    let r = sweepRtcEventsToRing ()
    t || f || w || m || r

/// Check if there is any pending async work that might produce events.
let hasPendingWork () : bool =
    timerEntryCount() > 0
    || fetchTasks.Count > 0
    || completedFetches.Count > 0
    || not wsEvents.IsEmpty
    || not mediaEvents.IsEmpty
    || Platform.WebRtcManager.hasPendingEvents()
    || not rtcEvents.IsEmpty

let hasDueTimers () : bool =
    lock hostTimerLock (fun () ->
        if hostTimerDeadlines.Count = 0 then
            false
        else
            let now = hostNowMs()
            hostTimerDeadlines.Values |> Seq.exists (fun deadline -> deadline <= now))

let private hasDueTimerKind (kind: int) : bool =
    lock hostTimerLock (fun () ->
        if hostTimerDeadlines.Count = 0 then
            false
        else
            let now = hostNowMs()
            hostTimerDeadlines
            |> Seq.exists (fun kv ->
                kv.Value <= now
                && (match hostTimerKinds.TryGetValue(kv.Key) with | true, timerKind -> timerKind | false, _ -> 0) = kind))

let nextTimerDueInMs () : int64 option =
    lock hostTimerLock (fun () ->
        if hostTimerDeadlines.Count = 0 then
            None
        else
            let now = hostNowMs()
            hostTimerDeadlines.Values
            |> Seq.map (fun deadline -> deadline - now)
            |> Seq.min
            |> Some)

let hasTimerDueWithin (windowMs: int) : bool =
    let windowMs = int64 (max 0 windowMs)
    match nextTimerDueInMs() with
    | Some dueMs -> dueMs <= windowMs
    | None -> false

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
    sprintf "timers=%d%s fetch=%d/%d/%d/%d wsEvents=%b mediaEvents=%b"
        (timerEntryCount())
        timerDetails
        fetchTasks.Count
        completedFetches.Count
        totalFetchesStarted
        totalFetchesCompleted
        (not wsEvents.IsEmpty)
        (not mediaEvents.IsEmpty)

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

let private formatEventLoopHotName bits count =
    if bits = 0L || count = 0L then "<empty>"
    else
        match Js.Runtime.Builtins.tryDecodeTaggedString bits with
        | Some name ->
            let shown =
                if name.Length <= 48 then name
                else name.Substring(0, 45) + "..."
            sprintf "%s(0x%X):%d" shown bits count
        | None -> sprintf "0x%X:%d" bits count

let private logHotEventLoopRuntimeSummary
    (label: string)
    (elapsedMs: int64)
    (perfStart: Js.Runtime.Builtins.BuiltinPerfSnapshot)
    (perfEnd: Js.Runtime.Builtins.BuiltinPerfSnapshot)
    =
    eprintfn
        "[hot-event-loop] %s elapsed=%dms ops: get=%d set=%d flags=%d icSlow=%d"
        label
        elapsedMs
        (perfEnd.ObjGetByName - perfStart.ObjGetByName)
        (perfEnd.ObjSetProp - perfStart.ObjSetProp)
        (perfEnd.ObjGetPropFlags - perfStart.ObjGetPropFlags)
        (perfEnd.IcSlowGet - perfStart.IcSlowGet)
    eprintfn
        "[hot-event-loop] %s named: length g/s=%d/%d numeric g/s=%d/%d yt g/s=%d/%d scheduler g/s=%d/%d instance g/s=%d/%d initialized g/s=%d/%d"
        label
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
        "[hot-event-loop] %s keys: Reflect=%d construct=%d prototype=%d call=%d apply=%d setPrototypeOf=%d create=%d defineProperty=%d defineProperties=%d assign=%d next=%d value=%d hot=[%s | %s | %s | %s]"
        label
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
        (formatEventLoopHotName perfEnd.HotName0Bits perfEnd.HotName0Count)
        (formatEventLoopHotName perfEnd.HotName1Bits perfEnd.HotName1Count)
        (formatEventLoopHotName perfEnd.HotName2Bits perfEnd.HotName2Count)
        (formatEventLoopHotName perfEnd.HotName3Bits perfEnd.HotName3Count)

let private runRuntimeEventLoopWithPerfSummary label maxMs =
    if envFlag "BROWSER_TRACE_EVENT_LOOP_PERF" || envFlag "BROWSER_TRACE_BUILTIN_PERF" then
        let previous = Js.Runtime.Builtins.builtinPerfCountersEnabled()
        Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
        let perfStart = Js.Runtime.Builtins.readBuiltinPerfCounters()
        let start = timestamp()
        try
            runRuntimeEventLoopImpl maxMs
        finally
            let elapsed = elapsedMs start
            let perfEnd = Js.Runtime.Builtins.readBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled previous
            if elapsed >= eventLoopPerfThresholdMs() then
                logHotEventLoopRuntimeSummary label elapsed perfStart perfEnd
    else
        runRuntimeEventLoopImpl maxMs

let private drainBrowserTaskTimersWithoutPageTimers (label: string) : bool =
    if hasDueTimerKind 3 then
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
        runTickStage traceTick "runtime-event-loop" (fun () -> runRuntimeEventLoopWithPerfSummary "runtime-event-loop" (max 0 runtimeEventLoopBudgetMs))
        drainReadyAsyncEventsWithoutTimers "post-runtime-ready-async" |> ignore
        if not (timerCallbackFetchYieldActive()) then
            restoreDeferredTimerMicrotasks()
            runTickStage traceTick "microtask-checkpoint" (fun () -> performBridgeMicrotaskCheckpoint 1000)
        elif traceTick then
            eprintfn "[bridge-tick] skip microtask-checkpoint for timer fetch yield pending=%s" (pendingWorkSummary())
        logAsyncTypeErrorDiagIfChanged "runTick"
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
                releaseFetchResultBuffer result
                released <- true
            else
                remaining.Enqueue(result)
        completedFetches <- remaining
        if not released then
            announcedFetchResponses.Remove(fetchId) |> ignore
        timerCallbackFetchYieldDeadlineMs <- 0L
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
            while evType > 0 && rounds < 500 do
                rounds <- rounds + 1
                match evType with
                | 16 | 17 | 18 | 19 | 20 | 21 | 22 | 23 | 24 | 25 | 96 | 98 | 100 -> dispatchCurrentEventType evType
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

let mutable private videoBuiltinsRegistered = false
let private mediaStateLock = obj()
let mutable private videoSessionByHandle = System.Collections.Generic.Dictionary<int, int>()
let mutable private directSourceByHandle = System.Collections.Generic.Dictionary<int, int * Platform.VideoDecode.DataBuffer>()
let mutable private nextVideoSessionId = 0
let mutable private mseBuffers = System.Collections.Generic.Dictionary<int, Platform.VideoDecode.DataBuffer>()
let mutable private mseSessionById = System.Collections.Generic.Dictionary<int, int>()
let mutable private mseNodeHandleById = System.Collections.Generic.Dictionary<int, int>()
let mutable private mseOpenStarted = System.Collections.Generic.HashSet<int>()
let mutable private mseMetadataNotified = System.Collections.Generic.HashSet<int>()
let mutable private mseDataNotified = System.Collections.Generic.HashSet<int>()
let mutable private mediaPlayRequestedHandles = System.Collections.Generic.HashSet<int>()
let mutable private nextMseId = 1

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
        videoSessionByHandle.Clear()
        directSourceByHandle.Clear()
        nextVideoSessionId <- 0
        mseBuffers.Clear()
        mseSessionById.Clear()
        mseNodeHandleById.Clear()
        mseOpenStarted.Clear()
        mseMetadataNotified.Clear()
        mseDataNotified.Clear()
        mediaPlayRequestedHandles.Clear()
        nextMseId <- 1)
    mediaEvents <- System.Collections.Concurrent.ConcurrentQueue<MediaEventKind>()

let private nextVideoSession () =
    lock mediaStateLock (fun () ->
        nextVideoSessionId <- nextVideoSessionId + 1
        nextVideoSessionId)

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

let private triggerMseOpenIfNeeded (mseId: int) (sessionId: int) =
    if mseOpenStarted.Add(mseId) then
        traceMedia (sprintf "mse-open mse=%d session=%d" mseId sessionId)
        Platform.VideoDecode.triggerDeferredOpen sessionId

let private mseBufferedCanPlayBytes = 64L * 1024L

let private notifyMseBufferedProgress (mseId: int) (dataBuf: Platform.VideoDecode.DataBuffer) =
    match mseNodeHandleById.TryGetValue(mseId) with
    | true, nodeHandle ->
        if mseMetadataNotified.Add(mseId) then
            traceMedia (sprintf "mse-loadedmetadata mse=%d handle=%d bytes=%d" mseId nodeHandle dataBuf.WriteOffset)
            enqueueMediaEvent nodeHandle 3 1 2 0 ""
        if dataBuf.WriteOffset >= mseBufferedCanPlayBytes && mseDataNotified.Add(mseId) then
            traceMedia (sprintf "mse-canplay mse=%d handle=%d bytes=%d" mseId nodeHandle dataBuf.WriteOffset)
            enqueueMediaEvent nodeHandle 4 2 2 0 ""
            enqueueMediaEvent nodeHandle 5 4 2 0 ""
            if mediaPlayRequestedHandles.Contains(nodeHandle) then
                enqueueMediaEvent nodeHandle 6 4 2 0 ""
    | false, _ -> ()

let private mediaMseCreateFromPrimitive () : int =
    try
        let id = nextMseId
        nextMseId <- nextMseId + 1
        let dataBuf = Platform.VideoDecode.createDataBuffer (128 * 1024 * 1024)
        mseBuffers.[id] <- dataBuf
        mediaBridgeCreates <- mediaBridgeCreates + 1
        mediaBridgeLastMseId <- id
        traceMedia (sprintf "mse-create mse=%d" id)
        id
    with ex ->
        traceMedia (sprintf "mse-create failed: %s" ex.Message)
        0

let private mediaMseAttachFromPrimitive (nodeHandle: int) (mseId: int) : int =
    match mseBuffers.TryGetValue(mseId) with
    | true, dataBuf when nodeHandle > 0 ->
        let nodeId = mediaNodeIdForHandle nodeHandle
        let sessionId =
            lock mediaStateLock (fun () ->
                match mseSessionById.TryGetValue(mseId) with
                | true, existing ->
                    videoSessionByHandle.[nodeHandle] <- existing
                    existing
                | false, _ ->
                    let created = nextVideoSession()
                    mseSessionById.[mseId] <- created
                    videoSessionByHandle.[nodeHandle] <- created
                    Platform.VideoDecode.openVideoDeferred created nodeId dataBuf
                    created)
        mediaBridgeAttaches <- mediaBridgeAttaches + 1
        mediaBridgeLastNodeHandle <- nodeId
        mediaBridgeLastMseId <- mseId
        mseNodeHandleById.[mseId] <- nodeHandle
        traceMedia (sprintf "mse-attach handle=%d node=%d mse=%d session=%d bytes=%d" nodeHandle nodeId mseId sessionId dataBuf.WriteOffset)
        if dataBuf.WriteOffset > 0L then
            triggerMseOpenIfNeeded mseId sessionId
        1
    | _ ->
        traceMedia (sprintf "mse-attach miss node=%d mse=%d" nodeHandle mseId)
        0

let private mediaMseAppendFromPrimitive (mseId: int) (chainId: int) : int =
    let release () =
        if chainId > 0 then
            Browser.SharedMemory.releaseImmutableBufferChain chainId |> ignore
    try
        match mseBuffers.TryGetValue(mseId), Browser.SharedMemory.immutableBufferChainSegments chainId with
        | (true, dataBuf), Some segments ->
            let mutable bytesWritten = 0
            for segment in segments do
                match segment.Array with
                | null when segment.Count <> 0 -> invalidOp "immutable buffer chain segment has no backing array"
                | null -> ()
                | bytes ->
                    if segment.Count > 0 then
                        Platform.VideoDecode.writeDataBuffer dataBuf bytes segment.Offset segment.Count
                    bytesWritten <- bytesWritten + segment.Count
            release()
            mediaBridgeAppends <- mediaBridgeAppends + 1
            mediaBridgeAppendBytes <- mediaBridgeAppendBytes + int64 bytesWritten
            mediaBridgeLastMseId <- mseId
            traceMedia (sprintf "mse-append mse=%d chain=%d bytes=%d total=%d" mseId chainId bytesWritten dataBuf.WriteOffset)
            if bytesWritten > 0 then
                notifyMseBufferedProgress mseId dataBuf
            match mseSessionById.TryGetValue(mseId) with
            | true, sessionId -> triggerMseOpenIfNeeded mseId sessionId
            | false, _ -> ()
            1
        | _ ->
            release()
            traceMedia (sprintf "mse-append miss mse=%d chain=%d" mseId chainId)
            0
    with ex ->
        release()
        traceMedia (sprintf "mse-append failed mse=%d chain=%d: %s" mseId chainId ex.Message)
        0

let private mediaMseEndFromPrimitive (mseId: int) : int =
    match mseBuffers.TryGetValue(mseId) with
    | true, dataBuf ->
        Platform.VideoDecode.finishDataBuffer dataBuf
        mediaBridgeEnds <- mediaBridgeEnds + 1
        mediaBridgeLastMseId <- mseId
        traceMedia (sprintf "mse-end mse=%d bytes=%d" mseId dataBuf.WriteOffset)
        match mseSessionById.TryGetValue(mseId) with
        | true, sessionId -> triggerMseOpenIfNeeded mseId sessionId
        | false, _ -> ()
        1
    | _ ->
        traceMedia (sprintf "mse-end miss mse=%d" mseId)
        0

let private mediaDirectSrcShouldSkip (url: string) =
    System.String.IsNullOrWhiteSpace(url)
    || url.StartsWith("blob:", System.StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("javascript:", System.StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("about:", System.StringComparison.OrdinalIgnoreCase)

let private mediaDirectContentTypeSupported (contentType: string option) =
    match contentType with
    | None -> true
    | Some value ->
        let mediaType = value.Split(';').[0].Trim().ToLowerInvariant()
        mediaType.StartsWith("video/", StringComparison.Ordinal)
        || mediaType = "image/gif"
        || mediaType = "application/octet-stream"
        || mediaType = "binary/octet-stream"
        || mediaType = "application/mp4"
        || mediaType = "application/webm"

let private removeDirectSourceSession nodeHandle sessionId =
    lock mediaStateLock (fun () ->
        match directSourceByHandle.TryGetValue(nodeHandle) with
        | true, (currentSessionId, _) when currentSessionId = sessionId ->
            directSourceByHandle.Remove(nodeHandle) |> ignore
            match videoSessionByHandle.TryGetValue(nodeHandle) with
            | true, currentVideoSessionId when currentVideoSessionId = sessionId ->
                videoSessionByHandle.Remove(nodeHandle) |> ignore
            | _ -> ()
        | _ -> ())

let private failDirectSource nodeHandle sessionId (dataBuf: Platform.VideoDecode.DataBuffer) readyState networkState errorCode message =
    try Platform.VideoDecode.errorDataBuffer dataBuf with _ -> ()
    try Platform.VideoDecode.triggerDeferredOpen sessionId with _ -> ()
    removeDirectSourceSession nodeHandle sessionId
    enqueueMediaEvent nodeHandle 1 readyState networkState errorCode message

let private mediaLoadSrcFromPrimitive (nodeHandle: int) (urlChainId: int) : int =
    let url = takeUtf8ChainString urlChainId
    if nodeHandle <= 0 || mediaDirectSrcShouldSkip url then
        traceMedia (sprintf "direct-src skip node=%d url=%s" nodeHandle (if url.Length > 160 then url.Substring(0, 160) else url))
        0
    elif
        match mediaTagForHandle nodeHandle with
        | Some tag -> not (tag.Equals("video", StringComparison.OrdinalIgnoreCase))
        | None -> false
    then
        let tag = mediaTagForHandle nodeHandle |> Option.defaultValue "unknown"
        traceMedia (sprintf "direct-src skip-non-video handle=%d tag=%s url=%s" nodeHandle tag (if url.Length > 160 then url.Substring(0, 160) else url))
        0
    else
        try
            let oldSession =
                lock mediaStateLock (fun () ->
                    match directSourceByHandle.TryGetValue(nodeHandle) with
                    | true, (oldSessionId, _) ->
                        directSourceByHandle.Remove(nodeHandle) |> ignore
                        videoSessionByHandle.Remove(nodeHandle) |> ignore
                        Some oldSessionId
                    | false, _ -> None)
            match oldSession with
            | Some oldSessionId -> Platform.VideoDecode.closeSession oldSessionId
            | None -> ()

            let nodeId = mediaNodeIdForHandle nodeHandle
            let sessionId = nextVideoSession()
            let dataBuf = Platform.VideoDecode.createDataBuffer (128 * 1024 * 1024)
            lock mediaStateLock (fun () ->
                directSourceByHandle.[nodeHandle] <- (sessionId, dataBuf)
                videoSessionByHandle.[nodeHandle] <- sessionId)
            Platform.VideoDecode.openVideoDeferred sessionId nodeId dataBuf
            traceMedia (sprintf "direct-src attach handle=%d node=%d session=%d url=%s" nodeHandle nodeId sessionId (if url.Length > 220 then url.Substring(0, 220) else url))

            System.Threading.Tasks.Task.Run(fun () ->
                try
                    traceMedia (sprintf "direct-src fetch session=%d" sessionId)
                    let status, segments, contentType = Browser.HttpFetch.fetchByteSegmentsWithOptions url "GET" [] None
                    if status < 200 || status >= 300 then
                        failDirectSource nodeHandle sessionId dataBuf 0 3 4 (sprintf "media fetch failed with HTTP %d" status)
                        traceMedia (sprintf "direct-src status session=%d status=%d" sessionId status)
                    elif not (mediaDirectContentTypeSupported contentType) then
                        let message = sprintf "unsupported media content type %s" (contentType |> Option.defaultValue "")
                        failDirectSource nodeHandle sessionId dataBuf 0 3 4 message
                        traceMedia (sprintf "direct-src unsupported session=%d status=%d ct=%A" sessionId status contentType)
                    else
                        let mutable total = 0L
                        for segment in segments do
                            if not (isNull segment.Array) && segment.Count > 0 then
                                Platform.VideoDecode.writeDataBuffer dataBuf segment.Array segment.Offset segment.Count
                                total <- total + int64 segment.Count
                        Platform.VideoDecode.finishDataBuffer dataBuf
                        Platform.VideoDecode.triggerDeferredOpen sessionId
                        traceMedia (sprintf "direct-src-loadedmetadata handle=%d bytes=%d" nodeHandle total)
                        enqueueMediaEvent nodeHandle 3 1 2 0 ""
                        traceMedia (sprintf "direct-src-canplay handle=%d bytes=%d" nodeHandle total)
                        enqueueMediaEvent nodeHandle 4 2 2 0 ""
                        enqueueMediaEvent nodeHandle 5 4 2 0 ""
                        if mediaPlayRequestedHandles.Contains(nodeHandle) then
                            enqueueMediaEvent nodeHandle 6 4 2 0 ""
                        traceMedia (sprintf "direct-src ready session=%d status=%d bytes=%d ct=%A" sessionId status total contentType)
                with ex ->
                    failDirectSource nodeHandle sessionId dataBuf 0 3 4 ex.Message
                    traceMedia (sprintf "direct-src failed session=%d: %s" sessionId ex.Message)
            ) |> ignore
            1
        with ex ->
            traceMedia (sprintf "direct-src attach failed node=%d: %s" nodeHandle ex.Message)
            0

let private mediaPlayFromPrimitive (nodeHandle: int) : int =
    let session =
        lock mediaStateLock (fun () ->
            match videoSessionByHandle.TryGetValue(nodeHandle) with
            | true, sessionId -> Some sessionId
            | false, _ -> None)
    match session with
    | Some sessionId ->
        mediaPlayRequestedHandles.Add(nodeHandle) |> ignore
        mediaBridgePlays <- mediaBridgePlays + 1
        mediaBridgeLastNodeHandle <- nodeHandle
        traceMedia (sprintf "play node=%d session=%d" nodeHandle sessionId)
        Platform.VideoDecode.play sessionId
        for kv in mseNodeHandleById do
            if kv.Value = nodeHandle && mseDataNotified.Contains(kv.Key) then
                enqueueMediaEvent nodeHandle 6 4 2 0 ""
        1
    | None ->
        traceMedia (sprintf "play miss node=%d" nodeHandle)
        0

let private mediaPauseFromPrimitive (nodeHandle: int) : int =
    let session =
        lock mediaStateLock (fun () ->
            match videoSessionByHandle.TryGetValue(nodeHandle) with
            | true, sessionId -> Some sessionId
            | false, _ -> None)
    match session with
    | Some sessionId ->
        mediaPlayRequestedHandles.Remove(nodeHandle) |> ignore
        mediaBridgePauses <- mediaBridgePauses + 1
        mediaBridgeLastNodeHandle <- nodeHandle
        traceMedia (sprintf "pause node=%d session=%d" nodeHandle sessionId)
        Platform.VideoDecode.pause sessionId
        1
    | None ->
        traceMedia (sprintf "pause miss node=%d" nodeHandle)
        0

/// Parse an M3U8 playlist and return segment URLs (resolved against base URL).
let private parseM3u8 (playlistText: string) (baseUrl: string) : string list * bool =
    let baseUri = try System.Uri(baseUrl) with _ -> System.Uri("http://localhost/")
    let lines = playlistText.Split([|'\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
    let mutable segments = []
    let mutable isMaster = false
    let mutable hasEndList = false
    for line in lines do
        if line.StartsWith("#EXT-X-STREAM-INF") then isMaster <- true
        elif line = "#EXT-X-ENDLIST" then hasEndList <- true
        elif not (line.StartsWith("#")) && line.Trim().Length > 0 then
            let url =
                try (System.Uri(baseUri, line.Trim())).AbsoluteUri
                with _ -> line.Trim()
            segments <- url :: segments
    (List.rev segments, isMaster)

/// Download HLS segments into a DataBuffer.
let private hlsDownload (playlistUrl: string) (dataBuf: Platform.VideoDecode.DataBuffer) =
    let playlistText = Browser.HttpFetch.fetchString playlistUrl
    let (urls, isMaster) = parseM3u8 playlistText playlistUrl
    let segmentUrls =
        if isMaster && urls.Length > 0 then
            // Master playlist — fetch first variant
            let variantText = Browser.HttpFetch.fetchString urls.[0]
            let (segs, _) = parseM3u8 variantText urls.[0]
            segs
        else urls
    for segUrl in segmentUrls do
        let (bytes, _ct) = Browser.HttpFetch.fetchBytesWithContentType segUrl
        Platform.VideoDecode.writeDataBuffer dataBuf bytes 0 bytes.Length
    Platform.VideoDecode.finishDataBuffer dataBuf

let mutable private perfBuiltinsRegistered = false
let private perfStopwatch = System.Diagnostics.Stopwatch()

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
    let selector = takeUtf8ChainString selectorChainId
    modernDomQueryNodes rootHandle selector true |> modernDomNodeListCount

let private modernDomQuerySelectorAllNth (rootHandle: int) (selectorChainId: int) (index: int) =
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
            let previousCurrentScript = modernDomCurrentScriptHandle
            modernDomCurrentScriptHandle <- scriptHandle
            try
                try
                    let scriptText =
                        if String.IsNullOrWhiteSpace src then
                            Browser.MutableDomService.getTextContent node
                        else
                            Browser.NetworkService.fetchString fetchSrc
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
                        emitJsDomStateProbe "dynamic-script-error"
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
    registerWebRtcPrimitiveBuiltins jit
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
    Js.Program.newWorldFromRuntimeImage()
    setModernDomContext region handles root defaultModernDomLocation
    registerSharedBufferPrimitiveBuiltins jit
    registerModernDomPrimitiveBuiltins jit
    registerModernCanvasPrimitiveBuiltins jit
    registerEventLoopPrimitiveBuiltins jit
    registerFetchAndXhrPrimitiveBuiltins jit
    registerWebSocketPrimitiveBuiltins jit
    registerWebRtcPrimitiveBuiltins jit
    registerTestReportPrimitiveBuiltins jit
    registerRingEventPrimitiveBuiltins jit
    prepareAllBrowserQuoteLangRuntimeThunks jit
    installEventLoopQuoteLangRuntimeGlobals jit
    installDomQuoteLangRuntimeGlobals jit
    registerRingEventBuiltins jit
    installCoreQuoteLangRuntimeGlobals jit
    installTestReportRuntimeSurface jit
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

let private formatHotNameWithFt bits count ftIdx =
    match formatHotName bits count with
    | "<empty>" -> "<empty>"
    | text -> sprintf "%s@ft=%d" text ftIdx

let private shapeOriginDelta (perfStart: Js.Runtime.Builtins.BuiltinPerfSnapshot) (perfEnd: Js.Runtime.Builtins.BuiltinPerfSnapshot) =
    sprintf
        "builtin=%d catchup=%d named=%d namedOverflow=%d companion=%d companionOverflow=%d fnPrototype=%d propFlags=%d defineFlags=%d preventExt=%d"
        (perfEnd.ShapeAllocBuiltin - perfStart.ShapeAllocBuiltin)
        (perfEnd.ShapeAllocCatchup - perfStart.ShapeAllocCatchup)
        (perfEnd.ShapeAllocNamedNew - perfStart.ShapeAllocNamedNew)
        (perfEnd.ShapeAllocNamedOverflow - perfStart.ShapeAllocNamedOverflow)
        (perfEnd.ShapeAllocCompanionNew - perfStart.ShapeAllocCompanionNew)
        (perfEnd.ShapeAllocCompanionOverflow - perfStart.ShapeAllocCompanionOverflow)
        (perfEnd.ShapeAllocFunctionPrototype - perfStart.ShapeAllocFunctionPrototype)
        (perfEnd.ShapeAllocPropFlags - perfStart.ShapeAllocPropFlags)
        (perfEnd.ShapeAllocDefinePropertyFlags - perfStart.ShapeAllocDefinePropertyFlags)
        (perfEnd.ShapeAllocPreventExtensions - perfStart.ShapeAllocPreventExtensions)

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
    eprintfn
        "[browse-hot-script] script#%d shapeOrigins: %s"
        scriptIndex
        (shapeOriginDelta perfStart perfEnd)
    eprintfn
        "[browse-hot-script] script#%d lookupBreakdown: ic ownShape=%d ownDyn=%d protoShape=%d protoDyn=%d accessor=%d missing=%d nonOrd=%d dynGet calls=%d withMap=%d noMap=%d hits=%d probes=%d dynSet calls=%d created=%d update=%d insert=%d grow=%d probes=%d"
        scriptIndex
        (perfEnd.IcSlowOwnShapeHit - perfStart.IcSlowOwnShapeHit)
        (perfEnd.IcSlowOwnDynHit - perfStart.IcSlowOwnDynHit)
        (perfEnd.IcSlowProtoShapeHit - perfStart.IcSlowProtoShapeHit)
        (perfEnd.IcSlowProtoDynHit - perfStart.IcSlowProtoDynHit)
        (perfEnd.IcSlowAccessorHit - perfStart.IcSlowAccessorHit)
        (perfEnd.IcSlowMissing - perfStart.IcSlowMissing)
        (perfEnd.IcSlowNonOrdinary - perfStart.IcSlowNonOrdinary)
        (perfEnd.DynMapGet - perfStart.DynMapGet)
        (perfEnd.DynMapGetWithMap - perfStart.DynMapGetWithMap)
        (perfEnd.DynMapGetNoMap - perfStart.DynMapGetNoMap)
        (perfEnd.DynMapGetHit - perfStart.DynMapGetHit)
        (perfEnd.DynMapGetProbes - perfStart.DynMapGetProbes)
        (perfEnd.DynMapSet - perfStart.DynMapSet)
        (perfEnd.DynMapSetCreated - perfStart.DynMapSetCreated)
        (perfEnd.DynMapSetUpdate - perfStart.DynMapSetUpdate)
        (perfEnd.DynMapSetInsert - perfStart.DynMapSetInsert)
        (perfEnd.DynMapSetGrow - perfStart.DynMapSetGrow)
        (perfEnd.DynMapSetProbes - perfStart.DynMapSetProbes)
    eprintfn
        "[browse-hot-script] script#%d flagCloneKeys: hot=[%s | %s | %s | %s]"
        scriptIndex
        (formatHotNameWithFt perfEnd.FlagHotName0Bits perfEnd.FlagHotName0Count perfEnd.FlagHotName0FtIdx)
        (formatHotNameWithFt perfEnd.FlagHotName1Bits perfEnd.FlagHotName1Count perfEnd.FlagHotName1FtIdx)
        (formatHotNameWithFt perfEnd.FlagHotName2Bits perfEnd.FlagHotName2Count perfEnd.FlagHotName2FtIdx)
        (formatHotNameWithFt perfEnd.FlagHotName3Bits perfEnd.FlagHotName3Count perfEnd.FlagHotName3FtIdx)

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
        let traceBuiltinPerf = traceBrowseTiming && envEnabled "BROWSER_TRACE_BUILTIN_PERF"
        let traceGlobalNames =
            match System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_GLOBALS") with
            | null | "" -> [||]
            | names ->
                names.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        let traceGlobalSlots = traceGlobalNames.Length > 0 && envEnabled "JS_BROWSER_TRACE_GLOBAL_SLOTS"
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
            resetLoggedTypeErrorDiagCount()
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
                    let activeScopeId, activeStmtIdx, activeStmtKind =
                        Js.Runtime.ExecutionDiagnostics.getActiveBaselineExecPosition ()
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
                        "[js-typeerror-diag] script#%d kind=%s url=%s count=%d retAddr=0x%X prop='%s' propHash=0x%X reason=%d aux=0x%X callSite=%d exception=0x%X referenceMissing='%s' throwCount=%d throwAbort=%d throwFt=%d activeFt=%d activeScope=%d activeStmt=%d activeKind=%s"
                        scriptIndex
                        sourceKind
                        sourceSummary
                        (Js.IR.LowCodeGen.getTypeErrorDiagCountRaw())
                        (uint64 retAddr)
                        propName
                        (uint64 propHash)
                        (Js.IR.LowCodeGen.getTypeErrorReason())
                        (uint64 (Js.IR.LowCodeGen.getTypeErrorAux()))
                        (Js.IR.LowCodeGen.getTypeErrorCallSite())
                        (uint64 exceptionValue)
                        referenceMissingName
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
            let mutable sawKevlarScript = false
            if System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_ASYNC_THROW") = "1" then
                Js.Program.runPageScriptForEffects """
                    (function() {
                        if (window.__browserAsyncThrowHookInstalled) return;
                        window.__browserAsyncThrowHookInstalled = true;
                        var oldSetTimeout = window.setTimeout;
                        var asyncSeq = 0;
                        function cleanStack(s) {
                            try {
                                s = String(s == null ? '' : s).replace(/\s+/g, ' ');
                                return s.length > 900 ? s.slice(0, 900) + '...' : s;
                            } catch (_) {
                                return '';
                            }
                        }
                        window.setTimeout = function(fn, delay) {
                            var args = Array.prototype.slice.call(arguments, 2);
                            if (typeof fn === 'function') {
                                var id = ++asyncSeq;
                                var registered = cleanStack((new Error('registered')).stack);
                                var fnName = '';
                                var fnSrc = '';
                                try { fnName = fn.name || ''; } catch (_) {}
                                try { fnSrc = cleanStack(String(fn).slice(0, 900)); } catch (_) {}
                                return oldSetTimeout(function() {
                                    try {
                                        return fn.apply(this, args);
                                    } catch (e) {
                                        console.log('[async-throw] timer=' + id + ' delay=' + String(delay) + ' fn=' + fnName + ' err=' + ((e && e.name) || typeof e) + ':' + ((e && e.message) || String(e)) + ' fnsrc=' + fnSrc + ' stack=' + cleanStack(e && e.stack) + ' registered=' + registered);
                                        throw e;
                                    }
                                }, delay);
                            }
                            return oldSetTimeout.apply(this, arguments);
                        };
                    })();
                """
                flushAndCollectConsole() |> ignore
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
                        if traceGlobalSlots then
                            eprintfn "[browse-global-slot] script#%d.before raw slot inspection disabled; JS-side descriptor probe emitted" i
                    let isKevlarScript = sourceSummary.Contains("ytmainappweb.kevlar", StringComparison.Ordinal)
                    if isKevlarScript then
                        sawKevlarScript <- true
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
                        let traceYtAppCreate =
                            System.Environment.GetEnvironmentVariable("JS_BROWSER_TRACE_YT_APP_CREATE") = "1"
                        let forceYtMediaCapabilities =
                            System.Environment.GetEnvironmentVariable("JS_BROWSER_FORCE_YT_MEDIA_CAPABILITIES") = "1"
                        let trimmedScript = script.Trim()
                        let shouldTraceYtAppCreate =
                            traceYtAppCreate
                            && (trimmedScript = "writeEmbed();"
                                || script.Contains("window.ytInitialPlayerResponse =")
                                || script.Contains("ytInitialPlayerResponse =")
                                || script.Contains("bootstrapPlayerContainer")
                                || script.Contains("bootstrapWebPlayerContextConfig")
                                || script.Contains("bootstrapPlayerResponse"))
                        let script =
                            if shouldTraceYtAppCreate then
                                (if forceYtMediaCapabilities then "window.__ytForceMediaCapabilities=true;\n" else "") + """
(function(){
  function desc(v) {
    if (v === null) return "null";
    if (v === undefined) return "undefined";
    var t = typeof v;
    if (t !== "object" && t !== "function") return t + ":" + String(v);
    var id = v.id ? ("#" + v.id) : "";
    var tag = v.tagName ? String(v.tagName).toLowerCase() : "";
    var name = "";
    try {
      name = v.constructor && v.constructor.name ? v.constructor.name : "";
    } catch (e) {}
    return t + ":" + (tag || name || "[object]") + id;
  }
  function err(e) {
    try {
      var missing = "";
      try {
        if (e && e.missingGlobalName !== undefined) missing = " missingGlobalName=" + String(e.missingGlobalName);
      } catch (_) {}
      return desc(e) + " name=" + String(e && e.name) + " message=" + String(e && e.message) + missing + " stack=" + String(e && e.stack);
    } catch (_) {
      return String(e);
    }
  }
  function keys(v) {
    try {
      if (!v || (typeof v !== "object" && typeof v !== "function")) return "";
      return Object.keys(v).slice(0, 24).join(",");
    } catch (_) {
      return "";
    }
  }
  function short(v) {
    try {
      var s = String(v);
      return s.length > 240 ? s.slice(0, 240) + "..." : s;
    } catch (e) {
      return "<throw:" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e)) + ">";
    }
  }
  function longText(v, n) {
    try {
      var s = String(v);
      return s.length > n ? s.slice(0, n) + "..." : s;
    } catch (e) {
      return "<throw:" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e)) + ">";
    }
  }
  function valueDetail(v) {
    var out = [];
    try { out.push("value=" + desc(v)); } catch (_) {}
    try { out.push("str=" + short(v)); } catch (_) {}
    try { out.push("keys=" + keys(v)); } catch (_) {}
    try { out.push("ownToString=" + String(!!v && Object.prototype.hasOwnProperty.call(v, "toString"))); } catch (_) {}
    try {
      var toStringFn = v && v.toString;
      out.push("toString=" + desc(toStringFn));
      if (typeof toStringFn === "function") out.push("toStringCall=" + short(toStringFn.call(v)));
    } catch (e) { out.push("toStringErr=" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e))); }
    try {
      var valueOfFn = v && v.valueOf;
      out.push("valueOf=" + desc(valueOfFn));
      if (typeof valueOfFn === "function") {
        var valueOfResult = valueOfFn.call(v);
        out.push("valueOfCall=" + desc(valueOfResult) + ":" + short(valueOfResult));
      }
    } catch (e) { out.push("valueOfErr=" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e))); }
    try {
      var sym = window.Symbol && Symbol.toPrimitive;
      var symFn = sym && v && v[sym];
      out.push("symToPrim=" + desc(symFn));
      if (typeof symFn === "function") out.push("symToPrimCall=" + short(symFn.call(v, "string")));
    } catch (e) { out.push("symToPrimErr=" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e))); }
    try {
      var p = v && Object.getPrototypeOf(v);
      out.push("proto=" + desc(p));
      out.push("protoKeys=" + keys(p));
    } catch (_) {}
    var names = ["A", "privateDoNotAccessOrElseTrustedResourceUrlWrappedValue", "privateDoNotAccessOrElseSafeScriptWrappedValue", "privateDoNotAccessOrElseSafeHtmlWrappedValue"];
    for (var i = 0; i < names.length; i++) {
      try {
        var pv = v && v[names[i]];
        out.push(names[i] + "=" + desc(pv) + ":" + short(pv));
      } catch (e) {
        out.push(names[i] + "=<throw:" + ((e && e.name) || typeof e) + ":" + ((e && e.message) || String(e)) + ">");
      }
    }
    return out.join(";");
  }
  function wrapSrcTrace() {
    try {
      if (window.__ytSrcTraceWrapped) return;
      var proto = window.Element && Element.prototype;
      var d = proto && Object.getOwnPropertyDescriptor(proto, "src");
      if (!d || typeof d.set !== "function") {
        console.log("[yt-src-set] no descriptor " + desc(d));
        return;
      }
      Object.defineProperty(proto, "src", {
        get: d.get,
        set: function(v) {
          try {
            var raw = longText(v, 1200);
            var tag = "";
            try { tag = this && this.tagName ? String(this.tagName).toLowerCase() : ""; } catch (_) {}
            if (tag === "video" || tag === "audio" || tag === "source" || raw === "[object Object]" || raw.indexOf("cpn=") >= 0 || raw.indexOf("googlevideo") >= 0 || raw.indexOf("videoplayback") >= 0) {
              var stack = "";
              try { stack = longText((new Error("src-set")).stack, 900); } catch (_) {}
              console.log("[yt-src-set] el=" + desc(this) + " raw=" + raw + " " + valueDetail(v) + " stack=" + stack);
            }
          } catch (e) {
            console.log("[yt-src-set] detailErr=" + err(e));
          }
          return d.set.call(this, v);
        },
        enumerable: d.enumerable,
        configurable: true
      });
      window.__ytSrcTraceWrapped = 1;
      console.log("[yt-src-set] installed");
    } catch (e) {
      console.log("[yt-src-set] installErr=" + err(e));
    }
  }
  function mediaState(el) {
    var out = [];
    try { out.push("el=" + desc(el)); } catch (_) {}
    try { out.push("src=" + longText(el && el.src, 900)); } catch (_) {}
    try { out.push("currentSrc=" + longText(el && el.currentSrc, 900)); } catch (_) {}
    try { out.push("paused=" + String(el && el.paused)); } catch (_) {}
    try { out.push("readyState=" + String(el && el.readyState)); } catch (_) {}
    try { out.push("networkState=" + String(el && el.networkState)); } catch (_) {}
    try { out.push("children=" + String(el && el.children && el.children.length)); } catch (_) {}
    return out.join(" ");
  }
  function bufferDetail(data) {
    var out = [];
    try { out.push("data=" + desc(data)); } catch (_) {}
    try { out.push("byteLength=" + String(data && data.byteLength)); } catch (_) {}
    try { out.push("length=" + String(data && data.length)); } catch (_) {}
    try { out.push("byteOffset=" + String(data && data.byteOffset)); } catch (_) {}
    try { out.push("buffer=" + desc(data && data.buffer)); } catch (_) {}
    try { out.push("hostChain=" + String(data && data.__arrayBufferHostChainId)); } catch (_) {}
    try { out.push("bufferHostChain=" + String(data && data.buffer && data.buffer.__arrayBufferHostChainId)); } catch (_) {}
    return out.join(" ");
  }
  function wrapMediaFlowTrace() {
    try {
      if (window.MediaSource && typeof MediaSource === "function" && typeof Proxy === "function" && typeof Reflect === "object" && !window.__ytMediaSourceCtorWrapped) {
        var OriginalMediaSource = MediaSource;
        window.__ytMediaSourceCtorWrapped = 1;
        window.MediaSource = new Proxy(OriginalMediaSource, {
          construct: function(target, args, newTarget) {
            console.log("[yt-media-flow] new MediaSource args=" + String(args && args.length));
            var result = Reflect.construct(target, args, newTarget);
            try { console.log("[yt-media-flow] new MediaSource result=" + desc(result) + " readyState=" + String(result && result.readyState) + " keys=" + keys(result)); } catch (_) {}
            return result;
          }
        });
      }
    } catch (e) {
      console.log("[yt-media-flow] MediaSource ctor wrap failed " + err(e));
    }
    try {
      var urlObj = window.URL;
      if (urlObj && typeof urlObj.createObjectURL === "function" && !urlObj.__ytTraceCreateObjectURL) {
        var oldCreateObjectURL = urlObj.createObjectURL;
        urlObj.__ytTraceCreateObjectURL = true;
        urlObj.createObjectURL = function(obj) {
          console.log("[yt-media-flow] createObjectURL arg=" + desc(obj) + " readyState=" + short(obj && obj.readyState) + " keys=" + keys(obj));
          var result = oldCreateObjectURL.apply(this, arguments);
          console.log("[yt-media-flow] createObjectURL result=" + short(result));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-flow] createObjectURL wrap failed " + err(e));
    }
    try {
      var msProto = window.MediaSource && MediaSource.prototype;
      if (msProto && typeof msProto.addSourceBuffer === "function" && !msProto.__ytTraceAddSourceBuffer) {
        var oldAddSourceBuffer = msProto.addSourceBuffer;
        msProto.__ytTraceAddSourceBuffer = true;
        msProto.addSourceBuffer = function(mime) {
          console.log("[yt-media-flow] addSourceBuffer mime=" + short(mime) + " ms=" + desc(this) + " readyState=" + short(this && this.readyState));
          var result = oldAddSourceBuffer.apply(this, arguments);
          console.log("[yt-media-flow] addSourceBuffer result=" + desc(result) + " updating=" + short(result && result.updating) + " buffers=" + short(this && this.sourceBuffers && this.sourceBuffers.length));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-flow] addSourceBuffer wrap failed " + err(e));
    }
    try {
      var sbProto = window.SourceBuffer && SourceBuffer.prototype;
      if (sbProto && typeof sbProto.appendBuffer === "function" && !sbProto.__ytTraceAppendBuffer) {
        var oldAppendBuffer = sbProto.appendBuffer;
        sbProto.__ytTraceAppendBuffer = true;
        sbProto.appendBuffer = function(data) {
          console.log("[yt-media-flow] appendBuffer this=" + desc(this) + " " + bufferDetail(data));
          var result = oldAppendBuffer.apply(this, arguments);
          console.log("[yt-media-flow] appendBuffer return updating=" + short(this && this.updating));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-flow] appendBuffer wrap failed " + err(e));
    }
    try {
      var mediaProto = window.HTMLMediaElement && HTMLMediaElement.prototype;
      if (mediaProto && typeof mediaProto.play === "function" && !mediaProto.__ytTracePlay) {
        var oldPlay = mediaProto.play;
        mediaProto.__ytTracePlay = true;
        mediaProto.play = function() {
          console.log("[yt-media-flow] play before " + mediaState(this));
          var result = oldPlay.apply(this, arguments);
          console.log("[yt-media-flow] play after " + mediaState(this) + " result=" + desc(result));
          return result;
        };
      }
      if (mediaProto && typeof mediaProto.pause === "function" && !mediaProto.__ytTracePause) {
        var oldPause = mediaProto.pause;
        mediaProto.__ytTracePause = true;
        mediaProto.pause = function() {
          console.log("[yt-media-flow] pause before " + mediaState(this));
          var result = oldPause.apply(this, arguments);
          console.log("[yt-media-flow] pause after " + mediaState(this) + " result=" + desc(result));
          return result;
        };
      }
      if (mediaProto && typeof mediaProto.load === "function" && !mediaProto.__ytTraceLoad) {
        var oldLoad = mediaProto.load;
        mediaProto.__ytTraceLoad = true;
        mediaProto.load = function() {
          console.log("[yt-media-flow] load before " + mediaState(this));
          var result = oldLoad.apply(this, arguments);
          console.log("[yt-media-flow] load after " + mediaState(this) + " result=" + desc(result));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-flow] media element wrap failed " + err(e));
    }
  }
  function wrapFdTrace() {
    try {
      var player = window._yt_player;
      var Fd = player && player.fd;
      if (typeof Fd !== "function" || Fd.__ytTraceFdWrapped) return;
      var nextId = 1;
      function fdRelevantText(s) {
        try {
          s = String(s);
          return s.indexOf("googlevideo") >= 0 ||
            s.indexOf("videoplayback") >= 0 ||
            s.indexOf("signatureCipher") >= 0 ||
            s.indexOf("cpn=") >= 0 ||
            s.indexOf("://?") >= 0 ||
            s.indexOf("//?") === 0;
        } catch (_) {
          return false;
        }
      }
      function fdRelevant(obj, result) {
        try {
          return !!(obj && obj.__ytTraceFdId) ||
            fdRelevantText(result) ||
            fdRelevantText(obj && obj.X) ||
            fdRelevantText(obj && obj.url) ||
            fdRelevantText(obj && obj.path) ||
            fdRelevantText(obj && obj.C);
        } catch (_) {
          return false;
        }
      }
      function fdFields(obj) {
        var out = [];
        try { out.push("id=" + String(obj && obj.__ytTraceFdId)); } catch (_) {}
        try { out.push("rawX=" + longText(obj && obj.X, 500)); } catch (_) {}
        try { out.push("scheme=" + longText(obj && obj.scheme, 120)); } catch (_) {}
        try { out.push("C=" + longText(obj && obj.C, 300)); } catch (_) {}
        try { out.push("path=" + longText(obj && obj.path, 300)); } catch (_) {}
        try { out.push("url=" + longText(obj && obj.url, 500)); } catch (_) {}
        try { out.push("G=" + String(obj && obj.G)); } catch (_) {}
        try { out.push("Akeys=" + keys(obj && obj.A)); } catch (_) {}
        try {
          var a = obj && obj.A;
          if (a) {
            var picks = ["url", "sp", "s", "sig", "n", "alr", "cpn", "expire", "ei", "id", "itag", "mime"];
            for (var i = 0; i < picks.length; i++) {
              if (Object.prototype.hasOwnProperty.call(a, picks[i])) out.push(picks[i] + "=" + longText(a[picks[i]], 260));
            }
          }
        } catch (_) {}
        return out.join(" ");
      }
      var WrappedFd = new Proxy(Fd, {
        construct: function(target, args, newTarget) {
          var raw = args && args.length ? args[0] : undefined;
          var trace = fdRelevantText(raw);
          var result = Reflect.construct(target, args, newTarget);
          if (trace) {
            try { result.__ytTraceFdId = nextId++; } catch (_) {}
            console.log("[yt-fd] construct raw=" + longText(raw, 900) + " trust=" + String(args && args[1]) + " " + fdFields(result));
          }
          return result;
        }
      });
      try { Object.setPrototypeOf(WrappedFd, Fd); } catch (_) {}
      try { WrappedFd.prototype = Fd.prototype; } catch (_) {}
      WrappedFd.__ytTraceFdWrapped = true;
      player.fd = WrappedFd;
      var proto = Fd.prototype;
      if (proto && !proto.__ytTraceFdProtoWrapped) {
        proto.__ytTraceFdProtoWrapped = true;
        var oldSet = proto.set;
        if (typeof oldSet === "function") {
          proto.set = function(name, value) {
            var before = fdRelevant(this, "") || fdRelevantText(name) || fdRelevantText(value);
            var result = oldSet.apply(this, arguments);
            if (before || fdRelevant(this, "")) console.log("[yt-fd] set name=" + short(name) + " value=" + longText(value, 500) + " " + fdFields(this));
            return result;
          };
        }
        var oldGet = proto.get;
        if (typeof oldGet === "function") {
          proto.get = function(name) {
            var result = oldGet.apply(this, arguments);
            if (fdRelevant(this, result) || fdRelevantText(name)) console.log("[yt-fd] get name=" + short(name) + " result=" + longText(result, 500) + " " + fdFields(this));
            return result;
          };
        }
        var oldER = proto.ER;
        if (typeof oldER === "function") {
          proto.ER = function() {
            try {
              var rawBefore = this && this.X;
              if (fdRelevantText(rawBefore)) {
                var parser = player && player.KP;
                var matcher = player && player.Vc;
                console.log("[yt-fd] ER-before " + fdFields(this) + " KP=" + desc(parser) + " Vc=" + desc(matcher));
                if (typeof matcher === "function") {
                  var match = matcher(rawBefore);
                  var parts = [];
                  try {
                    if (match) for (var mi = 0; mi < match.length; mi++) parts.push(String(mi) + ":" + longText(match[mi], 220));
                  } catch (_) {}
                  console.log("[yt-fd] Vc raw match=" + desc(match) + " parts=" + parts.join("|"));
                }
                try {
                  var rawText = String(rawBefore);
                  var odd = "";
                  for (var oi = 0; oi < rawText.length; oi++) {
                    var cc = rawText.charCodeAt(oi);
                    if (cc < 32 || cc > 126) {
                      odd = String(oi) + ":" + String(cc);
                      break;
                    }
                  }
                  var localRe = RegExp("^(?:([^:/?#.]+):)?(?://(?:([^\\/?#]*)@)?([^\\/?#]*?)(?::([0-9]+))?(?=[\\/?#]|$))?([^?#]+)?(?:\\?([^#]*))?(?:#([\\s\\S]*))?$");
                  var localMatch = rawText.match(localRe);
                  var localParts = [];
                  if (localMatch) for (var li = 0; li < localMatch.length; li++) localParts.push(String(li) + ":" + longText(localMatch[li], 180));
                  console.log("[yt-fd] local raw len=" + String(rawText.length) + " odd=" + odd + " basic=" + String(/^https?:\/\//.test(rawText)) + " gv=" + String(/googlevideo\.com/.test(rawText)) + " vp=" + String(/\/videoplayback/.test(rawText)) + " match=" + desc(localMatch) + " parts=" + localParts.join("|"));
                } catch (le) {
                  console.log("[yt-fd] local raw testErr=" + err(le));
                }
                if (typeof parser === "function") {
                  var parsed = parser(rawBefore);
                  var q = "";
                  try { q = parsed && parsed.G && typeof parsed.G.toString === "function" ? parsed.G.toString() : short(parsed && parsed.G); } catch (qe) { q = "<qerr:" + ((qe && qe.message) || qe) + ">"; }
                  console.log("[yt-fd] KP raw parsed=" + desc(parsed) + " J=" + longText(parsed && parsed.J, 220) + " A=" + longText(parsed && parsed.A, 300) + " C=" + longText(parsed && parsed.C, 120) + " X=" + longText(parsed && parsed.X, 300) + " G=" + longText(q, 700) + " j=" + longText(parsed && parsed.j, 220));
                }
              }
            } catch (pe) {
              console.log("[yt-fd] ER-before parseErr=" + err(pe));
            }
            var result = oldER.apply(this, arguments);
            if (fdRelevant(this, result)) console.log("[yt-fd] ER result=" + longText(result, 1200) + " " + fdFields(this));
            return result;
          };
        }
        var oldClone = proto.clone;
        if (typeof oldClone === "function") {
          proto.clone = function() {
            var result = oldClone.apply(this, arguments);
            if (fdRelevant(this, "") || fdRelevant(result, "")) {
              try { result.__ytTraceFdId = nextId++; } catch (_) {}
              console.log("[yt-fd] clone from=" + fdFields(this) + " to=" + fdFields(result));
            }
            return result;
          };
        }
      }
      console.log("[yt-fd] installed");
    } catch (e) {
      console.log("[yt-fd] installErr=" + err(e));
    }
  }
  function errorDetail(v) {
    try {
      var detail = v && v.uK ? v.uK : v;
      return desc(v) +
        " keys=" + keys(v) +
        " state=" + desc(v && v.state) +
        " uK=" + desc(v && v.uK) +
        " uKKeys=" + keys(v && v.uK) +
        " errorCode=" + desc(detail && detail.errorCode) +
        " errorDetail=" + desc(detail && detail.errorDetail) +
        " errorMessage=" + desc(detail && detail.errorMessage) +
        " Hh=" + desc(detail && detail.Hh) +
        " D6=" + desc(detail && detail.D6) +
        " severity=" + desc(v && v.severity);
    } catch (e) {
      return "detail-error:" + err(e);
    }
  }
  function wrap(path) {
    var parts = path.split(".");
    var obj = window;
    for (var i = 0; i < parts.length - 1; i++) obj = obj && obj[parts[i]];
    var key = parts[parts.length - 1];
    var fn = obj && obj[key];
    if (typeof fn !== "function") {
      console.log("[yt-app-create] missing " + path + " value=" + desc(fn));
      return;
    }
    if (fn.__ytTraceAppCreateWrapped) return;
    var wrapped = function() {
      var args = [];
      for (var i = 0; i < arguments.length; i++) args.push(desc(arguments[i]));
      console.log("[yt-app-create] call " + path + " this=" + desc(this) + " args=" + args.join(","));
      try {
        var result = fn.apply(this, arguments);
        if (path === "yt.player.Application.create" || path === "yt.player.Application.createAlternate") {
          window.__ytLastAppCreateResult = result;
          try {
            window.__ytLastInternalApi = result && typeof result.getInternalApi === "function" ? result.getInternalApi() : undefined;
          } catch (apiErr) {
            window.__ytLastInternalApiError = err(apiErr);
          }
        }
        console.log("[yt-app-create] return " + path + " result=" + desc(result) + " getInternalApi=" + desc(result && result.getInternalApi));
        if (path === "yt.player.Application.create" || path === "yt.player.Application.createAlternate") {
          var apiKeys = "";
          try { apiKeys = window.__ytLastInternalApi ? Object.keys(window.__ytLastInternalApi).slice(0, 32).join(",") : ""; } catch (_) {}
          console.log("[yt-app-create] stored result=" + desc(window.__ytLastAppCreateResult) + " api=" + desc(window.__ytLastInternalApi) + " apiKeys=" + apiKeys + " apiError=" + String(window.__ytLastInternalApiError || ""));
        }
        return result;
      } catch (e) {
        console.log("[yt-app-create] throw " + path + " " + err(e));
        throw e;
      }
    };
    wrapped.__ytTraceAppCreateWrapped = true;
    obj[key] = wrapped;
  }
  function wrapCtor(path) {
    if (typeof Proxy !== "function" || typeof Reflect !== "object" || typeof Reflect.construct !== "function") return;
    var parts = path.split(".");
    var obj = window;
    for (var i = 0; i < parts.length - 1; i++) obj = obj && obj[parts[i]];
    var key = parts[parts.length - 1];
    var Ctor = obj && obj[key];
    if (typeof Ctor !== "function") {
      console.log("[yt-app-create] ctor missing " + path + " value=" + desc(Ctor));
      return;
    }
    obj[key] = new Proxy(Ctor, {
      construct: function(target, args, newTarget) {
        var argDesc = [];
        for (var i = 0; i < args.length; i++) argDesc.push(errorDetail(args[i]));
        console.log("[yt-app-create] construct " + path + " args=" + argDesc.join(","));
        var result = Reflect.construct(target, args, newTarget);
        console.log("[yt-app-create] constructed " + path + " result=" + errorDetail(result) + " stateA=" + desc(result && result.state && result.state.A) + " stateK=" + desc(result && result.state && result.state.K));
        return result;
      }
    });
  }
  function wrapMethod(path, name) {
    var parts = path.split(".");
    var obj = window;
    for (var i = 0; i < parts.length; i++) obj = obj && obj[parts[i]];
    var proto = obj && obj.prototype;
    var fn = proto && proto[name];
    if (typeof fn !== "function") {
      console.log("[yt-app-create] method missing " + path + "." + name + " value=" + desc(fn));
      return;
    }
    proto[name] = function() {
      var args = [];
      for (var i = 0; i < arguments.length; i++) args.push(desc(arguments[i]));
      console.log("[yt-app-create] method " + path + "." + name + " this=" + desc(this) + " state=" + desc(this && this.state) + " stateA=" + desc(this && this.state && this.state.A) + " stateK=" + desc(this && this.state && this.state.K) + " args=" + args.join(","));
      return fn.apply(this, arguments);
    };
  }
  function wrapErrorMethod(path, name) {
    var parts = path.split(".");
    var obj = window;
    for (var i = 0; i < parts.length; i++) obj = obj && obj[parts[i]];
    var proto = obj && obj.prototype;
    var fn = proto && proto[name];
    if (typeof fn !== "function") {
      console.log("[yt-app-create] error-method missing " + path + "." + name + " value=" + desc(fn));
      return;
    }
    proto[name] = function() {
      var args = [];
      for (var i = 0; i < arguments.length; i++) args.push(errorDetail(arguments[i]));
      console.log("[yt-app-create] error-method " + path + "." + name + " this=" + errorDetail(this) + " args=" + args.join(" || "));
      try {
        var result = fn.apply(this, arguments);
        console.log("[yt-app-create] error-method-return " + path + "." + name + " result=" + errorDetail(result) + " thisAfter=" + errorDetail(this));
        return result;
      } catch (e) {
        console.log("[yt-app-create] error-method-throw " + path + "." + name + " " + err(e));
        throw e;
      }
    };
  }
  function wrapErrorReporter(path) {
    var parts = path.split(".");
    var obj = window;
    for (var i = 0; i < parts.length - 1; i++) obj = obj && obj[parts[i]];
    var key = parts[parts.length - 1];
    var fn = obj && obj[key];
    if (typeof fn !== "function") {
      console.log("[yt-app-create] reporter missing " + path + " value=" + desc(fn));
      return;
    }
    obj[key] = function() {
      if (arguments.length > 0) {
        console.log("[yt-app-create] reporter " + path + " arg0=" + err(arguments[0]));
      } else {
        console.log("[yt-app-create] reporter " + path + " no-args");
      }
      return fn.apply(this, arguments);
    };
  }
  function wrapCapabilityProbes() {
    try {
      if (window.MediaSource && typeof MediaSource.isTypeSupported === "function" && !MediaSource.__ytTraceIsTypeSupported) {
        var oldIsTypeSupported = MediaSource.isTypeSupported;
        MediaSource.__ytTraceIsTypeSupported = true;
        MediaSource.isTypeSupported = function(mime) {
          var result = oldIsTypeSupported.apply(this, arguments);
          console.log("[yt-media-cap] MediaSource.isTypeSupported " + String(mime) + " => " + String(result));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-cap] MediaSource wrap failed " + err(e));
    }
    try {
      var mediaProto = window.HTMLMediaElement && HTMLMediaElement.prototype;
      if (mediaProto && typeof mediaProto.canPlayType === "function" && !mediaProto.__ytTraceCanPlayType) {
        var oldCanPlayType = mediaProto.canPlayType;
        mediaProto.__ytTraceCanPlayType = true;
        mediaProto.canPlayType = function(mime) {
          var result = oldCanPlayType.apply(this, arguments);
          console.log("[yt-media-cap] HTMLMediaElement.canPlayType " + String(mime) + " => " + String(result));
          return result;
        };
      }
    } catch (e) {
      console.log("[yt-media-cap] HTMLMediaElement wrap failed " + err(e));
    }
    try {
      var caps = window.navigator && navigator.mediaCapabilities;
      if (caps && typeof caps.decodingInfo === "function" && !caps.__ytTraceDecodingInfo) {
        var oldDecodingInfo = caps.decodingInfo;
        caps.__ytTraceDecodingInfo = true;
        try {
          console.log("[yt-media-cap] mediaCapabilities.decodingInfo captured name=" + String(oldDecodingInfo && oldDecodingInfo.name) + " source=" + String(oldDecodingInfo).slice(0, 160).replace(/\s+/g, " "));
        } catch (_) {}
        caps.decodingInfo = function(config) {
          var videoType = "";
          var audioType = "";
          try { videoType = config && config.video && config.video.contentType ? String(config.video.contentType) : ""; } catch (_) {}
          try { audioType = config && config.audio && config.audio.contentType ? String(config.audio.contentType) : ""; } catch (_) {}
          if (window.__ytForceMediaCapabilities) {
            console.log("[yt-media-cap] mediaCapabilities.decodingInfo forced supported video=" + videoType + " audio=" + audioType);
            return Promise.resolve({ supported: true, smooth: true, powerEfficient: true, keySystemAccess: null });
          }
          var promise = oldDecodingInfo.apply(this, arguments);
          console.log("[yt-media-cap] mediaCapabilities.decodingInfo request type=" + String(config && config.type) + " video=" + videoType + " audio=" + audioType);
          if (promise && typeof promise.then === "function") {
            return promise.then(function(info) {
              console.log("[yt-media-cap] mediaCapabilities.decodingInfo result supported=" + String(info && info.supported) + " smooth=" + String(info && info.smooth) + " powerEfficient=" + String(info && info.powerEfficient) + " video=" + videoType + " audio=" + audioType);
              return info;
            }, function(e) {
              console.log("[yt-media-cap] mediaCapabilities.decodingInfo reject " + err(e) + " video=" + videoType + " audio=" + audioType);
              throw e;
            });
          }
          console.log("[yt-media-cap] mediaCapabilities.decodingInfo nonpromise " + desc(promise));
          return promise;
        };
      }
    } catch (e) {
      console.log("[yt-media-cap] mediaCapabilities wrap failed " + err(e));
    }
  }
  wrapCapabilityProbes();
  wrapMediaFlowTrace();
  wrapFdTrace();
  wrapCtor("_yt_player.A9");
  wrapCtor("_yt_player.sp");
  wrapErrorMethod("_yt_player.sT", "Vk");
  wrapErrorMethod("_yt_player.sT", "handleError");
  wrapErrorMethod("_yt_player.sT", "v2");
  wrapCtor("_yt_player.f3");
  wrapCtor("_yt_player.GY");
  wrapMethod("_yt_player.GY", "Iq");
  wrapErrorReporter("_yt_player.y");
  wrapSrcTrace();
  wrap("yt.player.Application.create");
  wrap("yt.player.Application.createAlternate");
  wrap("writeEmbed");
  console.log("[yt-app-create] installed player=" + desc(window.yt && window.yt.player) + " writeEmbed=" + desc(window.writeEmbed));
})();
                                """ + "\n" + script
                            else
                                script
                        let timing = Js.Program.runPageScriptForEffectsTimed script
                        jsCompileMs <- jsCompileMs + timing.CompileMs
                        jsExecMs <- jsExecMs + timing.ExecMs
                        jsLazyCompileMs <- jsLazyCompileMs + timing.LazyCompileMs
                        jsLazyCompileCount <- jsLazyCompileCount + timing.LazyCompileCount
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
                            eprintfn "[js-metrics] script#%d kind=%s len=%d compile=%dms exec=%dms total=%dms lazyCompiles=%d lazyCompile=%dms lazyShapes=+%d lazyTransitions=+%d shapes=+%d shapesCompile=+%d shapesExec=+%d shapeCount=%d transitions=+%d transitionsCompile=+%d transitionsExec=+%d transitionCount=%d url=%s" i sourceKind script.Length timing.CompileMs timing.ExecMs timing.TotalMs timing.LazyCompileCount timing.LazyCompileMs timing.LazyShapeCountDelta timing.LazyShapeTransitionDelta shapeDelta shapeCompileDelta shapeExecDelta timing.ShapeAfterExec transitionDelta transitionCompileDelta transitionExecDelta timing.ShapeTransitionsAfterExec sourceSummary
                            if traceShapeTransitions then
                                logShapeTransitionProfile i sourceKind sourceSummary timing.ShapeBefore timing.ShapeAfterExec timing.ShapeTransitionsBefore timing.ShapeTransitionsAfterExec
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
                        emitJsDomStateProbe (sprintf "after-script#%d" i)
                    restoreBuiltinPerf()
                    eprintfn "[run-script#%d] done" i
                    flushAndCollectConsole() |> ignore
                    let microtaskStart = timestamp()
                    performBridgeMicrotaskCheckpoint 1000
                    let microtaskElapsed = elapsedMs microtaskStart
                    if traceBrowseTiming then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.microtasks elapsed=%dms" i microtaskElapsed
                    let browserTaskStart = timestamp()
                    let browserTasksDrained =
                        drainBrowserTaskTimersWithoutPageTimers (sprintf "post-script#%d-browser-tasks" i)
                    if traceBrowseTiming && browserTasksDrained then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.browserTasks elapsed=%dms" i (elapsedMs browserTaskStart)
                    let readyAsyncStart = timestamp()
                    let readyAsyncDrained = drainReadyAsyncEventsWithoutTimers (sprintf "post-script#%d-ready-async" i)
                    if traceBrowseTiming && readyAsyncDrained then
                        eprintfn "[browse-timing] applyInlineScripts.script#%d.readyAsync elapsed=%dms" i (elapsedMs readyAsyncStart)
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
                        performBridgeMicrotaskCheckpoint 1000
                    let runLifecycleStep (label: string) (dispatch: unit -> unit) =
                        drainReadyAsyncEventsWithoutTimers (sprintf "lifecycle.%s.ready-async" label) |> ignore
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
                        runTick()
                        if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick done pending=%s" rounds (pendingWorkSummary())
                        let processStart = timestamp()
                        let processed = Browser.NativeBridge.processMessages region handles
                        let processElapsed = elapsedMs processStart
                        jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                        if traceBrowseTiming then
                            eprintfn "[browse-timing] applyInlineScripts.lifecycle.round%d.processMessages count=%d elapsed=%dms" rounds processed processElapsed
                        if not (hasPendingFetches()) && not (hasPendingWebSocketEvents()) && not (hasDueTimers()) then
                            keepFiring <- false
                flushAndCollectConsole() |> ignore
                let processStart = timestamp()
                let processed = Browser.NativeBridge.processMessages region handles
                let processElapsed = elapsedMs processStart
                jsProcessMessagesMs <- jsProcessMessagesMs + processElapsed
                jsLifecycleMs <- elapsedMs lifecycleStart
                if traceBrowseTiming then
                    eprintfn "[browse-timing] applyInlineScripts.final.processMessages count=%d elapsed=%dms" processed processElapsed
                if sawKevlarScript && System.Environment.GetEnvironmentVariable("JS_BROWSER_PRINT_PROBES") = "1" then
                    emitJsDomStateProbe "after-lifecycle"
            with ex ->
                eprintfn "[js-bridge] lifecycle dispatch error: %s" ex.Message
            if traceJsMetrics then
                let totalMs =
                    match applyTiming with
                    | Some sw -> sw.ElapsedMilliseconds
                    | None -> elapsedMs jsApplyStart
                eprintfn
                    "[js-metrics] summary classicScripts=%d modules=%d chars=%d setup=%dms compile=%dms exec=%dms lazyCompiles=%d lazyCompile=%dms lazyShapes=%d lazyTransitions=%d moduleTotal=%dms scriptTotal=%dms processMessages=%dms lifecycle=%dms shapeDelta=%d shapesCompile=%d shapesExec=%d shapeCount=%d transitions=%d transitionCount=%d totalApply=%dms"
                    jsScriptCount
                    jsModuleCount
                    jsChars
                    scriptsStartMs
                    jsCompileMs
                    jsExecMs
                    jsLazyCompileCount
                    jsLazyCompileMs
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
                    let dec b = if b = 0L then "<none>" else try Js.Program.valueBitsToStringPublic b with _ -> sprintf "0x%X" b
                    eprintfn "[yt builtin-counters] icSlowGet=%d objGetByName=%d objSetProp=%d getLength=%d hot=[%s=%d %s=%d %s=%d %s=%d]"
                        c.IcSlowGet c.ObjGetByName c.ObjSetProp c.GetLength
                        (dec c.HotName0Bits) c.HotName0Count (dec c.HotName1Bits) c.HotName1Count
                        (dec c.HotName2Bits) c.HotName2Count (dec c.HotName3Bits) c.HotName3Count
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

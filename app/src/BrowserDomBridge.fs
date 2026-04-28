module App.BrowserDomBridge

open System
open System.Globalization
open System.IO
open System.Collections.Generic

// Live JS bridge state for the current page.
type PageJsBridge = {
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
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

// Custom-element registry backing for the browser bridge.
// This keeps the observable customElements surface clean while avoiding
// user-visible sentinel properties for constructor storage.
let mutable private ceRegistry = Dictionary<string, int64>(StringComparer.OrdinalIgnoreCase)
let mutable private ceHistory = ResizeArray<string>()
let mutable private ceNativeDefineBits = 0L
let mutable private ceNativeBuiltinDefineBits = 0L

let private resetCustomElementState () =
    ceRegistry.Clear()
    ceHistory.Clear()
    ceNativeDefineBits <- 0L
    ceNativeBuiltinDefineBits <- 0L

let private customElementTraceEnabled () =
    match Environment.GetEnvironmentVariable("JS_TRACE_CE") with
    | null
    | ""
    | "0"
    | "false"
    | "False"
    | "FALSE" -> false
    | _ -> true

/// Flush the JIT console output buffer and collect the lines.
let flushAndCollectConsole () : string list =
    try
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output ->
            let lines = output.Split('\n')
            for line in lines do
                if line.Length > 0 then
                    collectedConsoleOutput.Add(line)
            lines |> Array.toList |> List.filter (fun s -> s.Length > 0)
        | None -> []
    with _ -> []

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
    | InlineScript of string
    | ExternalScript of string
    | InlineModule of string
    | ExternalModule of string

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
            Some (if isModule then ExternalModule srcMatch.Groups.[1].Value
                  else ExternalScript srcMatch.Groups.[1].Value)
        elif String.IsNullOrWhiteSpace(code) then None
        else Some (if isModule then InlineModule code else InlineScript code))
    |> Seq.toList

let extractInlineScripts (html: string) : string list =
    extractScripts html
    |> List.choose (function InlineScript s -> Some s | _ -> None)

let clearDomBridgeHandlers () =
    Js.Compile.Compile.setDomSetAttrByIdHandler None
    Js.Compile.Compile.setDomGetElementByIdHandler None
    Js.Compile.Compile.setDomGetBodyHandler None
    Js.Compile.Compile.setDomCreateElementHandler None
    Js.Compile.Compile.setDomCreateTextNodeHandler None
    Js.Compile.Compile.setDomCreateCommentHandler None
    Js.Compile.Compile.setDomCreateDocumentFragmentHandler None
    Js.Compile.Compile.setDomCreateShadowRootHandler None
    Js.Compile.Compile.setDomAppendChildHandler None
    Js.Compile.Compile.setDomRemoveChildHandler None
    Js.Compile.Compile.setDomInsertBeforeHandler None
    Js.Compile.Compile.setDomReplaceChildHandler None
    Js.Compile.Compile.setDomContainsHandler None
    Js.Compile.Compile.setDomGetNextSiblingHandler None
    Js.Compile.Compile.setDomGetPreviousSiblingHandler None
    Js.Compile.Compile.setDomGetParentNodeHandler None
    Js.Compile.Compile.setDomGetFirstChildHandler None
    Js.Compile.Compile.setDomGetLastChildHandler None
    Js.Compile.Compile.setDomIsElementHandler None
    Js.Compile.Compile.setDomGetNodeTypeHandler None
    Js.Compile.Compile.setDomGetTagNameHandler None
    Js.Compile.Compile.setDomSetAttributeHandler None
    Js.Compile.Compile.setDomGetAttributeHandler None
    Js.Compile.Compile.setDomHasAttributeHandler None
    Js.Compile.Compile.setDomRemoveAttributeHandler None
    Js.Compile.Compile.setDomAddClassHandler None
    Js.Compile.Compile.setDomHasClassHandler None
    Js.Compile.Compile.setDomRemoveClassHandler None
    Js.Compile.Compile.setDomToggleClassHandler None
    Js.Compile.Compile.setDomSetClassNameHandler None
    Js.Compile.Compile.setDomGetClassNameHandler None
    Js.Compile.Compile.setDomGetTextContentHandler None
    Js.Compile.Compile.setDomSetStyleHandler None
    Js.Compile.Compile.setDomSetTextContentHandler None
    Js.Compile.Compile.setDomSetInnerHtmlHandler None
    Js.Compile.Compile.setDomQuerySelectorHandler None
    Js.Compile.Compile.setDomQuerySelectorAllCountHandler None
    Js.Compile.Compile.setDomMatchesHandler None
    Js.Compile.Compile.setDomQuerySelectorAllNthHandler None
    Js.Compile.Compile.setDomInsertAdjacentHtmlHandler None
    Js.Compile.Compile.setDomGetAttributeNamesHandler None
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
// Storage Bridge: IndexedDB + localStorage via BridgeClass system
// ============================================================================

/// Mutable handle tables for IDB objects (per-page, reset on navigation)
let mutable private idbDatabases = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Database>()
let mutable private idbTransactions = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Transaction>()
let mutable private idbCursors = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Cursor>()
let mutable private idbObjectStores = System.Collections.Generic.Dictionary<int, int * string>()  // handle → (txHandle, storeName)
let mutable private idbStorageContext : Storage.StorageEngine.StorageEngine option = None
let mutable private idbOriginContext : string = ""
let mutable private nextIdbHandle = 1
/// Per-page session storage (in-memory only, cleared on navigation)
let mutable private sessionStore = System.Collections.Generic.Dictionary<string, string>()

let private resetStorageHandles () =
    idbDatabases.Clear()
    idbTransactions.Clear()
    idbCursors.Clear()
    idbObjectStores.Clear()

    nextIdbHandle <- 1
    sessionStore.Clear()

let private allocIdbHandle () =
    let h = nextIdbHandle
    nextIdbHandle <- h + 1
    h

/// Convert a JIT compressed int32 value to a Storage.StorageKey.DbKey
let private jitToDbKey (bits: int32) : Storage.StorageKey.DbKey option =
    if Js.Value.Tagged.isSmi bits then
        Some (Storage.StorageKey.NumberKey (float (Js.Value.Tagged.smiValue bits)))
    elif bits = Js.Value.Tagged.jsNull || bits = Js.Value.Tagged.jsUndefined then
        None
    elif Js.Value.Tagged.isHeap bits then
        let ptr = nativeint (Js.Value.Tagged.heapAbsolute bits)
        let tag = System.Runtime.InteropServices.Marshal.ReadByte(ptr)
        match int tag with
        | 0 ->  // HeapNumber
            let d = System.BitConverter.Int64BitsToDouble(System.Runtime.InteropServices.Marshal.ReadInt64(ptr + 4n))
            Some (Storage.StorageKey.NumberKey d)
        | 1 ->  // String
            let heap = Js.Runtime.Heap.get()
            Some (Storage.StorageKey.StringKey (heap.ReadString(ptr)))
        | _ -> None
    else None

/// Convert a Storage.StorageKey.DbKey back to a JIT int64 value
let private dbKeyToJit (key: Storage.StorageKey.DbKey) : int64 =
    match key with
    | Storage.StorageKey.NumberKey n ->
        if n = System.Math.Floor(n) && n >= -1073741824.0 && n <= 1073741823.0 then
            Js.Compile.Compile.domInt (int n)
        else
            Js.Compile.Compile.domFloat n
    | Storage.StorageKey.StringKey s -> Js.Compile.Compile.domString s
    | Storage.StorageKey.DateKey d -> Js.Compile.Compile.domInt (int d)
    | Storage.StorageKey.BinaryKey _ -> Js.Compile.Compile.domNull()
    | Storage.StorageKey.ArrayKey _ -> Js.Compile.Compile.domNull()

/// Extract a DbKey from a JS object using a dot-separated keyPath.
/// E.g., keyPath="id" reads obj.id; keyPath="user.name" reads obj.user.name.
let private extractKeyFromJsObject (objBits: int64) (keyPath: string) : Storage.StorageKey.DbKey option =
    let parts = keyPath.Split('.')
    let rec walk (bits: int64) (partIdx: int) =
        if partIdx >= parts.Length then
            jitToDbKey (int32 bits)
        else
            let compressed = int32 bits
            if Js.Value.Tagged.isHeap compressed then
                let ptr = nativeint (Js.Value.Tagged.heapAbsolute compressed)
                let tag = System.Runtime.InteropServices.Marshal.ReadByte(ptr)
                if int tag = 2 then  // Object
                    let shapeId = int64 (System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 4n))
                    let props = Js.Runtime.StructuredClone.enumerateNativeProperties shapeId
                    match props |> List.tryFind (fun (name, _) -> name = parts.[partIdx]) with
                    | Some (_, slotIdx) ->
                        let slotVal = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + nativeint (8 + slotIdx * 4))
                        walk (int64 slotVal) (partIdx + 1)
                    | None -> None
                else None
            else None
    walk objBits 0

/// Read a named property's raw int32 bits from a JIT heap object.
/// Returns the slot value as int32, or jsUndefined if not found.
let private readJsPropRaw (objBits: int64) (propName: string) : int32 =
    try
        let compressed = int32 objBits
        if Js.Value.Tagged.isHeap compressed then
            let ptr = nativeint (Js.Value.Tagged.heapAbsolute compressed)
            let shapeId = int64 (System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 4n))
            let props = Js.Runtime.StructuredClone.enumerateNativeProperties shapeId
            match props |> List.tryFind (fun (name, _) -> name = propName) with
            | Some (_, slotIdx) ->
                System.Runtime.InteropServices.Marshal.ReadInt32(ptr + nativeint (8 + slotIdx * 4))
            | None -> Js.Value.Tagged.jsUndefined
        else Js.Value.Tagged.jsUndefined
    with _ -> Js.Value.Tagged.jsUndefined

/// Read an integer property from a JIT heap object by name.
/// Returns the int value, or 0 if not found.
let private readJsIntProp (objBits: int64) (propName: string) : int =
    let raw = readJsPropRaw objBits propName
    if Js.Value.Tagged.isSmi raw then Js.Value.Tagged.smiValue raw
    else 0

/// Read a string property from a JIT heap object by name.
/// Returns the string value, or "" if not found.
let private readJsStringProp (objBits: int64) (propName: string) : string option =
    let raw = readJsPropRaw objBits propName
    if raw = Js.Value.Tagged.jsUndefined || raw = Js.Value.Tagged.jsNull then None
    elif Js.Value.Tagged.isHeap raw then
        try
            let ptr = nativeint (Js.Value.Tagged.heapAbsolute raw)
            let tag = System.Runtime.InteropServices.Marshal.ReadByte(ptr)
            if int tag = 1 then  // String
                let heap = Js.Runtime.Heap.get()
                Some (heap.ReadString(ptr))
            else None
        with _ -> None
    else None

/// Read a bool property from a JIT heap object by name.
let private readJsBoolProp (objBits: int64) (propName: string) : bool =
    let raw = readJsPropRaw objBits propName
    raw = Js.Value.Tagged.jsTrue

/// Convert a JIT value to a Storage.StorageKey.KeyRange.
/// Handles normal IDBKeyRange objects (`lower`, `upper`, `lowerOpen`, `upperOpen`)
/// and also tolerates the older bridge-internal fallback fields.
let private jitToKeyRange (bits: int64) : Storage.StorageKey.KeyRange =
    let compressed = int32 bits
    if compressed = Js.Value.Tagged.jsNull || compressed = Js.Value.Tagged.jsUndefined then
        Storage.StorageKey.All
    else
        let rawLower = readJsPropRaw bits "lower"
        let rawUpper = readJsPropRaw bits "upper"
        let rawLowerOpen = readJsPropRaw bits "lowerOpen"
        let rawUpperOpen = readJsPropRaw bits "upperOpen"
        let hasStdLower = rawLower <> Js.Value.Tagged.jsUndefined && rawLower <> Js.Value.Tagged.jsNull
        let hasStdUpper = rawUpper <> Js.Value.Tagged.jsUndefined && rawUpper <> Js.Value.Tagged.jsNull
        if hasStdLower || hasStdUpper then
            let lowerOpen = rawLowerOpen = Js.Value.Tagged.jsTrue
            let upperOpen = rawUpperOpen = Js.Value.Tagged.jsTrue
            match hasStdLower, hasStdUpper with
            | true, true ->
                match jitToDbKey rawLower, jitToDbKey rawUpper with
                | Some l, Some u when rawLower = rawUpper && not lowerOpen && not upperOpen ->
                    Storage.StorageKey.Only l
                | Some l, Some u ->
                    Storage.StorageKey.Bound(l, u, lowerOpen, upperOpen)
                | _ -> Storage.StorageKey.All
            | true, false ->
                match jitToDbKey rawLower with
                | Some l -> Storage.StorageKey.LowerBound(l, lowerOpen)
                | None -> Storage.StorageKey.All
            | false, true ->
                match jitToDbKey rawUpper with
                | Some u -> Storage.StorageKey.UpperBound(u, upperOpen)
                | None -> Storage.StorageKey.All
            | false, false ->
                Storage.StorageKey.All
        else
            let only = readJsIntProp bits "isOnly"
            if only = 1 then
                let valProp = readJsPropRaw bits "onlyValue"
                match jitToDbKey valProp with
                | Some k -> Storage.StorageKey.Only k
                | None ->
                    match jitToDbKey compressed with
                    | Some k -> Storage.StorageKey.Only k
                    | None -> Storage.StorageKey.All
            else
                let hasLower = readJsIntProp bits "hasLower"
                let hasUpper = readJsIntProp bits "hasUpper"
                if hasLower = 1 && hasUpper = 1 then
                    let lower = readJsPropRaw bits "lowerValue"
                    let upper = readJsPropRaw bits "upperValue"
                    let lopen = readJsIntProp bits "lowerOpenFlag" <> 0
                    let uopen = readJsIntProp bits "upperOpenFlag" <> 0
                    match jitToDbKey lower, jitToDbKey upper with
                    | Some l, Some u -> Storage.StorageKey.Bound(l, u, lopen, uopen)
                    | _ -> Storage.StorageKey.All
                elif hasLower = 1 then
                    let lower = readJsPropRaw bits "lowerValue"
                    let lopen = readJsIntProp bits "lowerOpenFlag" <> 0
                    match jitToDbKey lower with
                    | Some l -> Storage.StorageKey.LowerBound(l, lopen)
                    | None -> Storage.StorageKey.All
                elif hasUpper = 1 then
                    let upper = readJsPropRaw bits "upperValue"
                    let uopen = readJsIntProp bits "upperOpenFlag" <> 0
                    match jitToDbKey upper with
                    | Some u -> Storage.StorageKey.UpperBound(u, uopen)
                    | None -> Storage.StorageKey.All
                else
                    match jitToDbKey compressed with
                    | Some k -> Storage.StorageKey.Only k
                    | None -> Storage.StorageKey.All


/// Deserialize a StoredValue (byte[]) back to a JIT int32 compressed value.
let private storedValueToJit (sv: Storage.ObjectStore.StoredValue) : int32 =
    // Sync heap from JIT context before deserializing, since StructuredClone.deserialize
    // allocates directly on the heap and the F# heap's nextFree may be behind the JIT's R12.
    Js.Compile.BridgeClass.syncHeapFromContext()
    let result = Js.Runtime.StructuredClone.deserialize sv
    // Sync context[0] from heap so JIT's R12 picks up the new position
    Js.Compile.BridgeClass.syncAllocPtr()
    result

/// Serialize a JIT int32 compressed value to a StoredValue (byte[]).
let private jitToStoredValue (bits: int32) : Storage.ObjectStore.StoredValue =
    Js.Runtime.StructuredClone.serialize bits

let mutable private storageBuiltinsRegistered = false

/// Register storage builtins as named JIT builtins (like DOM bridge builtins).
/// Builtins survive resetForNavigation.
let private registerStorageTrampolines (jit: Js.Asm.Jit.JitCompiler) (storage: Storage.StorageEngine.StorageEngine) (origin: string) : unit =
    resetStorageHandles()
    if storageBuiltinsRegistered then ()
    else
    storageBuiltinsRegistered <- true
    let domInt = Js.Compile.Compile.domInt
    let domBool = Js.Compile.Compile.domBool
    let domString = Js.Compile.Compile.domString
    let domNull = Js.Compile.Compile.domNull
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString
    let domValueToInt32 = Js.Compile.Compile.domValueToInt32
    let reg1 = Js.Compile.Compile.registerDomBuiltin1
    let reg2 = Js.Compile.Compile.registerDomBuiltin2
    let reg3 = Js.Compile.Compile.registerDomBuiltin3
    let reg0 = Js.Compile.Compile.registerDomBuiltin0

    // ---- localStorage builtins ----
    reg1 jit "bc_ls_getItem" (Js.Compile.Compile.DomUnaryDelegate(fun key ->
        try
            let k = domValueToString key
            let store = Storage.StorageEngine.getLocalStorage storage origin
            match Storage.WebStorage.localGet store k with
            | Some v -> domString v
            | None -> int64 Js.Value.Tagged.jsNull
        with _ -> int64 Js.Value.Tagged.jsNull))
    reg2 jit "bc_ls_setItem" (Js.Compile.Compile.DomBinaryDelegate(fun key value ->
        try
            let k = domValueToString key
            let v = domValueToString value
            let store = Storage.StorageEngine.getLocalStorage storage origin
            let updated = Storage.WebStorage.localSet store k v
            Storage.StorageEngine.setLocalStorage storage origin updated
            domUndefined()
        with _ -> domUndefined()))
    reg1 jit "bc_ls_removeItem" (Js.Compile.Compile.DomUnaryDelegate(fun key ->
        try
            let k = domValueToString key
            let store = Storage.StorageEngine.getLocalStorage storage origin
            let updated = Storage.WebStorage.localRemove store k
            Storage.StorageEngine.setLocalStorage storage origin updated
            domUndefined()
        with _ -> domUndefined()))
    reg0 jit "bc_ls_clear" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        try
            let store = Storage.StorageEngine.getLocalStorage storage origin
            let updated = Storage.WebStorage.localClear store
            Storage.StorageEngine.setLocalStorage storage origin updated
            domUndefined()
        with _ -> domUndefined()))
    reg1 jit "bc_ls_key" (Js.Compile.Compile.DomUnaryDelegate(fun index ->
        try
            let i = domValueToInt32 index |> Option.defaultValue 0
            let store = Storage.StorageEngine.getLocalStorage storage origin
            let keys = Storage.WebStorage.localKeys store
            if i >= 0 && i < keys.Length then domString keys.[i]
            else int64 Js.Value.Tagged.jsNull
        with _ -> int64 Js.Value.Tagged.jsNull))
    reg0 jit "bc_ls_length" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        try
            let store = Storage.StorageEngine.getLocalStorage storage origin
            domInt (Storage.WebStorage.localLength store)
        with _ -> domInt 0))

    // ---- sessionStorage builtins ----
    reg1 jit "bc_ss_getItem" (Js.Compile.Compile.DomUnaryDelegate(fun key ->
        try
            let k = domValueToString key
            match sessionStore.TryGetValue(k) with
            | true, v -> domString v
            | _ -> int64 Js.Value.Tagged.jsNull
        with _ -> int64 Js.Value.Tagged.jsNull))
    reg2 jit "bc_ss_setItem" (Js.Compile.Compile.DomBinaryDelegate(fun key value ->
        try
            let k = domValueToString key
            let v = domValueToString value
            sessionStore.[k] <- v
            domUndefined()
        with _ -> domUndefined()))
    reg1 jit "bc_ss_removeItem" (Js.Compile.Compile.DomUnaryDelegate(fun key ->
        try
            let k = domValueToString key
            sessionStore.Remove(k) |> ignore
            domUndefined()
        with _ -> domUndefined()))
    reg0 jit "bc_ss_clear" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        sessionStore.Clear()
        domUndefined()))
    reg1 jit "bc_ss_key" (Js.Compile.Compile.DomUnaryDelegate(fun index ->
        try
            let i = domValueToInt32 index |> Option.defaultValue 0
            let keys = sessionStore.Keys |> Seq.toArray
            if i >= 0 && i < keys.Length then domString keys.[i]
            else int64 Js.Value.Tagged.jsNull
        with _ -> int64 Js.Value.Tagged.jsNull))
    reg0 jit "bc_ss_length" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        domInt sessionStore.Count))

    ()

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
    NodeId: int
}

/// Context object bits → CanvasState
let mutable private canvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
/// NodeId → Framebuffer (for paint phase)
let mutable private canvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
/// Track whether canvas trampolines have been registered (survives navigation)
let mutable private canvasBuiltinsRegistered = false
/// Cached RegisteredClass for ctx2d (survives navigation)
let mutable private cachedCtx2dRegistered : Js.Compile.BridgeClass.RegisteredClass option = None
/// Cached ctx2d class definition (for accessor glue generation)
let mutable private cachedCtx2dClassDef : Js.Compile.BridgeClass.ClassDef option = None
/// Cached materialized prototype bits (reset per navigation since heap objects don't survive)
let mutable private cachedCtx2dProtoBits : int32 option = None

/// Get canvas framebuffers for paint phase
let getCanvasFramebuffers () : System.Collections.Generic.Dictionary<int, R.Framebuffer> = canvasFBsByNodeId

let private resetCanvasHandles () =
    canvasByCtxBits.Clear()
    canvasFBsByNodeId.Clear()
    cachedCtx2dProtoBits <- None  // heap objects don't survive navigation reset

let private createCanvasContextForHandle (jit: Js.Asm.Jit.JitCompiler) (handles: Browser.NativeBridge.HandleTable) (handle: int) : int64 =
    try
        let protoBits =
            match cachedCtx2dProtoBits with
            | Some bits -> bits
            | None ->
                let bits =
                    match cachedCtx2dRegistered with
                    | Some reg -> let (proto, _) = Js.Compile.BridgeClass.materializeClass reg in proto
                    | None -> Js.Compile.BridgeClass.createObject 4
                cachedCtx2dProtoBits <- Some bits
                bits
        let ctxBits = Js.Compile.BridgeClass.createObject 20
        Js.Compile.BridgeClass.setProto ctxBits protoBits
        let (w, h) =
            match handles.TryGetNode(handle) with
            | Some node ->
                let getAttr name def =
                    match node.kind with
                    | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                        match Map.tryFind name attrs with
                        | Some v ->
                            match System.Int32.TryParse(v) with
                            | true, n -> n
                            | _ -> def
                        | None -> def
                    | _ -> def
                (getAttr "width" 300, getAttr "height" 150)
            | None -> (300, 150)
        let fb = R.Framebuffer.create w h R.Color.white
        let nodeId =
            match handles.TryGetNode(handle) with
            | Some node -> node.id
            | None -> 0
        let state = {
            Framebuffer = fb
            Width = w; Height = h
            FillColor = R.Color.black
            StrokeColor = R.Color.black
            LineWidth = 1.0
            GlobalAlpha = 1.0
            Transform = System.Numerics.Matrix3x2.Identity
            CurrentPath = []
            Font = "10px sans-serif"
            FontSize = 10.0
            SaveStack = []
            NodeId = nodeId
        }
        canvasByCtxBits.[int64 ctxBits] <- state
        canvasFBsByNodeId.[nodeId] <- fb
        Js.Compile.BridgeClass.syncAllocPtr()
        int64 ctxBits
    with ex ->
        eprintfn "[canvas] getContext error: %A" ex.Message
        int64 Js.Value.Tagged.jsNull

// ============================================================================
// Per-tab bridge state save/restore (for tab switching)
// ============================================================================

type TimerEntry = { Expiry: DateTime; IsInterval: bool; DelayMs: int }

// Mutable state for timers and fetches (referenced by BridgeTabState save/restore and later code)
let mutable private timerEntries = System.Collections.Generic.Dictionary<int, TimerEntry>()
let mutable private timerCallbacks = System.Collections.Generic.Dictionary<int, int64>()
let mutable private timerRafIds = System.Collections.Generic.HashSet<int>()
let mutable private timerIdleIds = System.Collections.Generic.HashSet<int>()
let timerEntryCount () = timerEntries.Count
let mutable private fetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>()
let mutable private completedFetches = System.Collections.Generic.Queue<int * int * string>()
let mutable private announcedFetchResponses = System.Collections.Generic.HashSet<int>()
let mutable private totalTimersScheduled = 0
let mutable private totalTimersFired = 0
let mutable private totalFetchesStarted = 0
let mutable private totalFetchesCompleted = 0
let private fetchConcurrency = System.Threading.SemaphoreSlim(8)

// WASM instance state
type WasmInstanceInfo = {
    CompiledFunc: WasmEngine.Compile.CompiledFunc
    Exports: (string * int) list  // (name, funcIdx) pairs
    Runtime: WasmEngine.Compile.WasmRuntime option
    FuncTypes: Map<int, WasmEngine.Ast.FuncType>  // funcIdx → type info
}

/// Pinned buffer for passing args to WASM functions at call time
/// Slot 0 = function index, slots 1..N = arguments
let private wasmCallArgs = Array.zeroCreate<int64> 16
let private wasmCallArgsHandle = System.Runtime.InteropServices.GCHandle.Alloc(wasmCallArgs, System.Runtime.InteropServices.GCHandleType.Pinned)
let wasmCallArgsPtr = int64 (wasmCallArgsHandle.AddrOfPinnedObject())

let mutable private wasmInstances = System.Collections.Generic.Dictionary<int, WasmInstanceInfo>()
let mutable private nextWasmInstanceId = 1
let mutable private wasmByteBuffer = ResizeArray<byte>()

let private startFetchRequest (id: int) (url: string) (optsJson: string) : unit =
    let parseSimpleField (json: string) (field: string) =
        let key = sprintf "\"%s\":" field
        let altKey = sprintf "\"%s\" :" field
        let idx = json.IndexOf(key)
        let idx = if idx < 0 then json.IndexOf(altKey) else idx
        if idx < 0 then None
        else
            let afterColon = json.Substring(idx + key.Length).TrimStart()
            if afterColon.Length = 0 then None
            elif afterColon.[0] = '"' then
                let endQ = afterColon.IndexOf('"', 1)
                if endQ > 0 then Some (afterColon.Substring(1, endQ - 1))
                else None
            elif afterColon.StartsWith("null") then None
            else None
    let httpMethod = parseSimpleField optsJson "method" |> Option.defaultValue "GET"
    let body = parseSimpleField optsJson "body"
    let headers =
        let hIdx = optsJson.IndexOf("\"headers\":")
        if hIdx < 0 then []
        else
            let afterH = optsJson.Substring(hIdx + 10).TrimStart()
            if afterH.Length = 0 || afterH.[0] <> '{' then []
            else
                let endBrace = afterH.IndexOf('}')
                if endBrace < 0 then []
                else
                    let hBlock = afterH.Substring(1, endBrace - 1)
                    let re = System.Text.RegularExpressions.Regex("\"([^\"]+)\"\\s*:\\s*\"([^\"]+)\"")
                    [ for m in re.Matches(hBlock) -> (m.Groups.[1].Value, m.Groups.[2].Value) ]
    let fetchWork = System.Func<System.Threading.Tasks.Task<int * string>>(fun () ->
        task {
            do! fetchConcurrency.WaitAsync()
            try
                try
                    if httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && List.isEmpty headers && body.IsNone then
                        let content = Browser.NetworkService.fetchString url
                        return (200, content)
                    else
                        return Browser.NetworkService.fetchWithOptions url httpMethod headers body
                with ex ->
                    return (0, ex.Message)
            finally
                fetchConcurrency.Release() |> ignore
        })
    fetchTasks.[id] <- System.Threading.Tasks.Task.Run<int * string>(fetchWork)
    totalFetchesStarted <- totalFetchesStarted + 1

let private compileWasmFromBuffer (jit: Js.Asm.Jit.JitCompiler) : int =
    let wasmBytes = wasmByteBuffer.ToArray()
    wasmByteBuffer.Clear()
    if wasmBytes.Length = 0 then 0
    else
    try
        let memPages = WasmEngine.Compile.getMemoryPages wasmBytes
        let rt =
            if memPages > 0 then Some (WasmEngine.Compile.createRuntime memPages)
            else None
        let memPtr =
            match rt with
            | Some r -> int64 r.MemoryPtr
            | None -> 0L
        let compiled = WasmEngine.Compile.compileWasmCallable jit wasmBytes memPtr wasmCallArgsPtr
        let exports = WasmEngine.Compile.getExports wasmBytes
        let funcTypes = WasmEngine.Compile.getFuncTypes wasmBytes
        let id = nextWasmInstanceId
        nextWasmInstanceId <- id + 1
        wasmInstances.[id] <- { CompiledFunc = compiled; Exports = exports; Runtime = rt; FuncTypes = funcTypes }
        id
    with ex ->
        eprintfn "[WASM] compile failed: %s" ex.Message
        0

let private wasmInstantiateFromUrl (jit: Js.Asm.Jit.JitCompiler) (url: string) : int =
    try
        let (wasmBytes, _) = Browser.NetworkService.fetchBytesWithContentType url
        wasmByteBuffer.Clear()
        wasmByteBuffer.AddRange(wasmBytes)
        compileWasmFromBuffer jit
    with ex ->
        eprintfn "[WASM] instantiate failed: %s" ex.Message
        0

let private wasmPushByte (byteValue: int) : unit =
    wasmByteBuffer.Add(byte (byteValue &&& 0xFF))

let private wasmSetArg (index: int) (valueBits: int64) : unit =
    if index >= 0 && index < wasmCallArgs.Length then
        wasmCallArgs.[index] <- valueBits

let private wasmCallInstance (instanceId: int) : int64 =
    match wasmInstances.TryGetValue(instanceId) with
    | true, inst ->
        try
            let slot0Jv = Js.Value.Tagged.JsValue.FromBits(int32 wasmCallArgs.[0])
            let funcIdx = if slot0Jv.IsSmi then slot0Jv.ToSmi() else 0
            wasmCallArgs.[0] <- int64 funcIdx
            let funcType = Map.tryFind funcIdx inst.FuncTypes
            match funcType with
            | Some ft ->
                for i in 0..ft.Params.Length-1 do
                    let rawBits = wasmCallArgs.[i+1]
                    match ft.Params.[i] with
                    | WasmEngine.Ast.F64 | WasmEngine.Ast.F32 ->
                        let d = Js.Compile.Compile.domValueToFloat64 rawBits
                        wasmCallArgs.[i+1] <- System.BitConverter.DoubleToInt64Bits(d)
                    | WasmEngine.Ast.I32 | WasmEngine.Ast.I64 ->
                        let jv = Js.Value.Tagged.JsValue.FromBits(int32 rawBits)
                        wasmCallArgs.[i+1] <- if jv.IsSmi then int64 (jv.ToSmi()) else 0L
            | None -> ()
            let result = WasmEngine.Compile.run inst.CompiledFunc Js.Runtime.Context.contextPtr
            let returnsFloat =
                match funcType with
                | Some ft ->
                    match ft.Results with
                    | [WasmEngine.Ast.F64] | [WasmEngine.Ast.F32] -> true
                    | _ -> false
                | None -> false
            if returnsFloat then
                let d = System.BitConverter.Int64BitsToDouble(result)
                Js.Compile.Compile.domFloat d
            else
                Js.Compile.Compile.domInt (int result)
        with ex ->
            eprintfn "[WASM] call failed: %s" ex.Message
            Js.Compile.Compile.domInt 0
    | false, _ -> Js.Compile.Compile.domInt 0

// WebSocket state
type WsEventKind = WsOpen | WsMessage of string | WsClose of int * string | WsError of string

type WsConnection = {
    Socket: System.Net.WebSockets.ClientWebSocket
    Url: string
    mutable Protocols: string
    CancelSource: System.Threading.CancellationTokenSource
}

let mutable private wsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
let mutable private wsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
let mutable private nextWsId = 1

// Ring buffer event polling state
let mutable private currentRegion : Browser.SharedMemory.SharedRegion option = None
let mutable private currentPayload : byte[] = [||]
let mutable private ringBuiltinsRegistered = false
let mutable private drainBrowserEventsImpl : (unit -> unit) = fun () -> ()
/// Set to true by JS when an event's default is prevented (reset before each dispatch)
let mutable private lastEventDefaultPrevented = false

/// Per-tab bridge state snapshot
type BridgeTabState = {
    IdbDatabases: System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Database>
    IdbTransactions: System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Transaction>
    IdbCursors: System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Cursor>
    IdbObjectStores: System.Collections.Generic.Dictionary<int, int * string>
    NextIdbHandle: int
    SessionStore: System.Collections.Generic.Dictionary<string, string>
    CanvasByCtxBits: System.Collections.Generic.Dictionary<int64, CanvasState>
    CanvasFBsByNodeId: System.Collections.Generic.Dictionary<int, R.Framebuffer>
    CachedCtx2dProtoBits: int32 option
    TimerEntries: System.Collections.Generic.Dictionary<int, TimerEntry>
    TimerCallbacks: System.Collections.Generic.Dictionary<int, int64>
    TimerRafIds: System.Collections.Generic.HashSet<int>
    TimerIdleIds: System.Collections.Generic.HashSet<int>
    FetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>
    CompletedFetches: System.Collections.Generic.Queue<int * int * string>
    AnnouncedFetchResponses: System.Collections.Generic.HashSet<int>
    TotalTimersScheduled: int
    TotalTimersFired: int
    TotalFetchesStarted: int
    TotalFetchesCompleted: int
    WasmInstances: System.Collections.Generic.Dictionary<int, WasmInstanceInfo>
    NextWasmInstanceId: int
    WsConnections: System.Collections.Generic.Dictionary<int, WsConnection>
    WsEvents: System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>
    NextWsId: int
}

/// Save current module-level bridge state into a snapshot
let saveBridgeState () : BridgeTabState = {
    IdbDatabases = idbDatabases
    IdbTransactions = idbTransactions
    IdbCursors = idbCursors
    IdbObjectStores = idbObjectStores
    NextIdbHandle = nextIdbHandle
    SessionStore = sessionStore
    CanvasByCtxBits = canvasByCtxBits
    CanvasFBsByNodeId = canvasFBsByNodeId
    CachedCtx2dProtoBits = cachedCtx2dProtoBits
    TimerEntries = timerEntries
    TimerCallbacks = timerCallbacks
    TimerRafIds = timerRafIds
    TimerIdleIds = timerIdleIds
    FetchTasks = fetchTasks
    CompletedFetches = completedFetches
    AnnouncedFetchResponses = announcedFetchResponses
    TotalTimersScheduled = totalTimersScheduled
    TotalTimersFired = totalTimersFired
    TotalFetchesStarted = totalFetchesStarted
    TotalFetchesCompleted = totalFetchesCompleted
    WasmInstances = wasmInstances
    NextWasmInstanceId = nextWasmInstanceId
    WsConnections = wsConnections
    WsEvents = wsEvents
    NextWsId = nextWsId
}

/// Restore module-level bridge state from a snapshot
let restoreBridgeState (s: BridgeTabState) =
    idbDatabases <- s.IdbDatabases
    idbTransactions <- s.IdbTransactions
    idbCursors <- s.IdbCursors
    idbObjectStores <- s.IdbObjectStores
    nextIdbHandle <- s.NextIdbHandle
    sessionStore <- s.SessionStore
    canvasByCtxBits <- s.CanvasByCtxBits
    canvasFBsByNodeId <- s.CanvasFBsByNodeId
    cachedCtx2dProtoBits <- s.CachedCtx2dProtoBits
    timerEntries <- s.TimerEntries
    timerCallbacks <- s.TimerCallbacks
    timerRafIds <- s.TimerRafIds
    timerIdleIds <- s.TimerIdleIds
    fetchTasks <- s.FetchTasks
    completedFetches <- s.CompletedFetches
    announcedFetchResponses <- s.AnnouncedFetchResponses
    totalTimersScheduled <- s.TotalTimersScheduled
    totalTimersFired <- s.TotalTimersFired
    totalFetchesStarted <- s.TotalFetchesStarted
    totalFetchesCompleted <- s.TotalFetchesCompleted
    wasmInstances <- s.WasmInstances
    nextWasmInstanceId <- s.NextWasmInstanceId
    wsConnections <- s.WsConnections
    wsEvents <- s.WsEvents
    nextWsId <- s.NextWsId

/// Create a fresh (empty) bridge state for a new tab
let freshBridgeState () : BridgeTabState = {
    IdbDatabases = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Database>()
    IdbTransactions = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Transaction>()
    IdbCursors = System.Collections.Generic.Dictionary<int, Storage.IndexedDb.Cursor>()
    IdbObjectStores = System.Collections.Generic.Dictionary<int, int * string>()
    NextIdbHandle = 1
    SessionStore = System.Collections.Generic.Dictionary<string, string>()
    CanvasByCtxBits = System.Collections.Generic.Dictionary<int64, CanvasState>()
    CanvasFBsByNodeId = System.Collections.Generic.Dictionary<int, R.Framebuffer>()
    CachedCtx2dProtoBits = None
    TimerEntries = System.Collections.Generic.Dictionary<int, TimerEntry>()
    TimerCallbacks = System.Collections.Generic.Dictionary<int, int64>()
    TimerRafIds = System.Collections.Generic.HashSet<int>()
    TimerIdleIds = System.Collections.Generic.HashSet<int>()
    FetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>()
    CompletedFetches = System.Collections.Generic.Queue<int * int * string>()
    AnnouncedFetchResponses = System.Collections.Generic.HashSet<int>()
    TotalTimersScheduled = 0
    TotalTimersFired = 0
    TotalFetchesStarted = 0
    TotalFetchesCompleted = 0
    WasmInstances = System.Collections.Generic.Dictionary<int, WasmInstanceInfo>()
    NextWasmInstanceId = 1
    WsConnections = System.Collections.Generic.Dictionary<int, WsConnection>()
    WsEvents = System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    NextWsId = 1
}

let private parseCanvasColor (s: string) : R.Color =
    match Browser.StyleService.parseColorValue s with
    | Some (r, g, b, a) -> R.Color.rgba r g b a
    | None -> R.Color.black

let private lookupCtx (thisBits: int64) : CanvasState option =
    match canvasByCtxBits.TryGetValue(thisBits) with
    | true, state -> Some state
    | _ -> None

/// Read a string property from a canvas JS heap object. Returns None if not found or not a string.
let private readCanvasStringProp (ctxBits: int64) (propName: string) : string option =
    let objPtr = nativeint (ctxBits + int64 Js.Value.Tagged.heapBase)
    let v = Js.Object.JsObject.getProperty objPtr propName
    if v.IsUndefined then None
    else
        try Some (Js.Runtime.NetRuntime.valueToString v) with _ -> None

/// Read a float property from a canvas JS heap object. Returns None if not found.
let private readCanvasFloatProp (ctxBits: int64) (propName: string) : float option =
    let objPtr = nativeint (ctxBits + int64 Js.Value.Tagged.heapBase)
    let v = Js.Object.JsObject.getProperty objPtr propName
    if v.IsUndefined then None
    else
        try Some (v.AsDouble) with _ -> None

/// Sync mutable style properties from the JS ctx object into the CanvasState.
/// Called before each draw operation so that `ctx.fillStyle = "red"` takes effect.
let private syncStyleFromJsObject (ctxBits: int64) (state: CanvasState) =
    match readCanvasStringProp ctxBits "fillStyle" with
    | Some s -> state.FillColor <- parseCanvasColor s
    | None -> ()
    match readCanvasStringProp ctxBits "strokeStyle" with
    | Some s -> state.StrokeColor <- parseCanvasColor s
    | None -> ()
    match readCanvasFloatProp ctxBits "lineWidth" with
    | Some v -> state.LineWidth <- v
    | None -> ()
    match readCanvasFloatProp ctxBits "globalAlpha" with
    | Some v -> state.GlobalAlpha <- v
    | None -> ()
    match readCanvasStringProp ctxBits "font" with
    | Some s ->
        state.Font <- s
        // Parse font size from "Npx family"
        let parts = s.Split(' ')
        if parts.Length > 0 then
            let sizePart = parts.[0].TrimEnd('p', 'x')
            match System.Double.TryParse(sizePart) with
            | true, sz -> state.FontSize <- sz
            | _ -> ()
    | None -> ()

let private renderCmd (state: CanvasState) (cmd: Renderer.Cmd) =
    let xf = state.Transform
    let alpha = state.GlobalAlpha
    let wrapped =
        if xf = System.Numerics.Matrix3x2.Identity && alpha >= 1.0 then cmd
        else
            let m : R.Matrix3x2 = { M11 = float xf.M11; M12 = float xf.M12; M21 = float xf.M21; M22 = float xf.M22; DX = float xf.M31; DY = float xf.M32 }
            Renderer.Cmd.Group(m, alpha, [cmd])
    Renderer.Raster.dispatch state.Framebuffer wrapped

/// Arc(cx, cy, r, startAngle, endAngle) → PathSeg list
/// Canvas arc angles are clockwise (Y-down), matching SVG ArcTo convention.
let private arcToPathSegs (cx: float) (cy: float) (r: float) (startAngle: float) (endAngle: float) (anticlockwise: bool) : R.PathSeg list =
    let twoPi = 2.0 * System.Math.PI
    // Normalize sweep
    let mutable sweep = endAngle - startAngle
    if anticlockwise then
        while sweep > 0.0 do sweep <- sweep - twoPi
        if sweep = 0.0 && endAngle <> startAngle then sweep <- -twoPi
    else
        while sweep < 0.0 do sweep <- sweep + twoPi
        if sweep = 0.0 && endAngle <> startAngle then sweep <- twoPi
    if abs sweep < 1e-10 then [] // degenerate
    else
    let sx = cx + r * cos startAngle
    let sy = cy + r * sin startAngle
    let ex = cx + r * cos (startAngle + sweep)
    let ey = cy + r * sin (startAngle + sweep)
    let rpx = r * 1.0<R.px>
    if abs sweep >= twoPi - 1e-10 then
        // Full circle: two half-arcs
        let mx = cx + r * cos (startAngle + sweep / 2.0)
        let my = cy + r * sin (startAngle + sweep / 2.0)
        [ R.MoveTo (R.vec2 sx sy)
          R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 mx my)
          R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 ex ey) ]
    elif abs sweep > System.Math.PI then
        // Large arc
        [ R.MoveTo (R.vec2 sx sy)
          R.ArcTo(rpx, rpx, 0.0, true, (sweep > 0.0), R.vec2 ex ey) ]
    else
        // Small arc
        [ R.MoveTo (R.vec2 sx sy)
          R.ArcTo(rpx, rpx, 0.0, false, (sweep > 0.0), R.vec2 ex ey) ]

let private ctx2dClassDef () : Js.Compile.BridgeClass.ClassDef =
    let mfThis (frame: nativeint) = Js.Compile.Compile.MethodFrame.thisArg frame
    let mfArg (frame: nativeint) (i: int) = Js.Compile.Compile.MethodFrame.arg frame i
    let valToFloat = Js.Compile.Compile.domValueToFloat64
    let domUndefined () = int64 Js.Value.Tagged.jsUndefined
    {
        Name = "CanvasRenderingContext2D"
        Methods = [
            // --- Rects ---
            { Name = "fillRect"; Arity = 4; Handler = fun (frame: nativeint) ->
                let thisBits = mfThis frame
                match lookupCtx thisBits with
                | Some state ->
                    syncStyleFromJsObject thisBits state
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    let w = valToFloat (mfArg frame 2)
                    let h = valToFloat (mfArg frame 3)
                    let c = R.Color.toPremul state.FillColor
                    renderCmd state (Renderer.Cmd.FillRect(R.rect x y w h, c))
                | None -> ()
                domUndefined() }
            { Name = "strokeRect"; Arity = 4; Handler = fun (frame: nativeint) ->
                let thisBits = mfThis frame
                match lookupCtx thisBits with
                | Some state ->
                    syncStyleFromJsObject thisBits state
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    let w = valToFloat (mfArg frame 2)
                    let h = valToFloat (mfArg frame 3)
                    let c = R.Color.toPremul state.StrokeColor
                    renderCmd state (Renderer.Cmd.StrokeRect(R.rect x y w h, c, state.LineWidth * 1.0<R.px>))
                | None -> ()
                domUndefined() }
            { Name = "clearRect"; Arity = 4; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    let w = valToFloat (mfArg frame 2)
                    let h = valToFloat (mfArg frame 3)
                    // Write transparent pixels directly
                    let fb = state.Framebuffer
                    let x0 = max 0 (int x)
                    let y0 = max 0 (int y)
                    let x1 = min fb.W (int (x + w))
                    let y1 = min fb.H (int (y + h))
                    let span = fb.Px.Span
                    for row in y0 .. y1 - 1 do
                        for col in x0 .. x1 - 1 do
                            span.[row * fb.W + col] <- 0u
                | None -> ()
                domUndefined() }
            // --- Path ---
            { Name = "beginPath"; Arity = 0; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state -> state.CurrentPath <- []
                | None -> ()
                domUndefined() }
            { Name = "moveTo"; Arity = 2; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    state.CurrentPath <- state.CurrentPath @ [R.MoveTo(R.vec2 x y)]
                | None -> ()
                domUndefined() }
            { Name = "lineTo"; Arity = 2; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    state.CurrentPath <- state.CurrentPath @ [R.LineTo(R.vec2 x y)]
                | None -> ()
                domUndefined() }
            { Name = "closePath"; Arity = 0; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    state.CurrentPath <- state.CurrentPath @ [R.Close]
                | None -> ()
                domUndefined() }
            { Name = "fill"; Arity = 0; Handler = fun (frame: nativeint) ->
                let thisBits = mfThis frame
                match lookupCtx thisBits with
                | Some state when not state.CurrentPath.IsEmpty ->
                    syncStyleFromJsObject thisBits state
                    let paint = R.Solid (R.Color.toPremul state.FillColor)
                    renderCmd state (Renderer.Cmd.FillPath(state.CurrentPath, paint, R.NonZero))
                | _ -> ()
                domUndefined() }
            { Name = "stroke"; Arity = 0; Handler = fun (frame: nativeint) ->
                let thisBits = mfThis frame
                match lookupCtx thisBits with
                | Some state when not state.CurrentPath.IsEmpty ->
                    syncStyleFromJsObject thisBits state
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
                | _ -> ()
                domUndefined() }
            { Name = "arc"; Arity = 5; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let cx = valToFloat (mfArg frame 0)
                    let cy = valToFloat (mfArg frame 1)
                    let r = valToFloat (mfArg frame 2)
                    let startAngle = valToFloat (mfArg frame 3)
                    let endAngle = valToFloat (mfArg frame 4)
                    // 6th arg (anticlockwise) is optional, defaults to false
                    let acw =
                        if Js.Compile.Compile.MethodFrame.argCount frame > 5L then
                            let raw = mfArg frame 5
                            raw = int64 Js.Value.Tagged.jsTrue
                        else false
                    let segs = arcToPathSegs cx cy r startAngle endAngle acw
                    state.CurrentPath <- state.CurrentPath @ segs
                | None -> ()
                domUndefined() }
            { Name = "rect"; Arity = 4; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let x = valToFloat (mfArg frame 0)
                    let y = valToFloat (mfArg frame 1)
                    let w = valToFloat (mfArg frame 2)
                    let h = valToFloat (mfArg frame 3)
                    state.CurrentPath <- state.CurrentPath @
                        [ R.MoveTo(R.vec2 x y); R.LineTo(R.vec2 (x+w) y); R.LineTo(R.vec2 (x+w) (y+h)); R.LineTo(R.vec2 x (y+h)); R.Close ]
                | None -> ()
                domUndefined() }
            { Name = "quadraticCurveTo"; Arity = 4; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let cpx = valToFloat (mfArg frame 0)
                    let cpy = valToFloat (mfArg frame 1)
                    let x = valToFloat (mfArg frame 2)
                    let y = valToFloat (mfArg frame 3)
                    state.CurrentPath <- state.CurrentPath @ [R.QuadTo(R.vec2 cpx cpy, R.vec2 x y)]
                | None -> ()
                domUndefined() }
            { Name = "bezierCurveTo"; Arity = 6; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let cp1x = valToFloat (mfArg frame 0)
                    let cp1y = valToFloat (mfArg frame 1)
                    let cp2x = valToFloat (mfArg frame 2)
                    let cp2y = valToFloat (mfArg frame 3)
                    let x = valToFloat (mfArg frame 4)
                    let y = valToFloat (mfArg frame 5)
                    state.CurrentPath <- state.CurrentPath @ [R.CubicTo(R.vec2 cp1x cp1y, R.vec2 cp2x cp2y, R.vec2 x y)]
                | None -> ()
                domUndefined() }
            // --- Transform ---
            { Name = "save"; Arity = 0; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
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
                | None -> ()
                domUndefined() }
            { Name = "restore"; Arity = 0; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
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
                | None -> ()
                domUndefined() }
            { Name = "translate"; Arity = 2; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let tx = valToFloat (mfArg frame 0)
                    let ty = valToFloat (mfArg frame 1)
                    state.Transform <- System.Numerics.Matrix3x2.Multiply(
                        System.Numerics.Matrix3x2.CreateTranslation(float32 tx, float32 ty),
                        state.Transform)
                | None -> ()
                domUndefined() }
            { Name = "rotate"; Arity = 1; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let angle = valToFloat (mfArg frame 0)
                    state.Transform <- System.Numerics.Matrix3x2.Multiply(
                        System.Numerics.Matrix3x2.CreateRotation(float32 angle),
                        state.Transform)
                | None -> ()
                domUndefined() }
            { Name = "scale"; Arity = 2; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let sx = valToFloat (mfArg frame 0)
                    let sy = valToFloat (mfArg frame 1)
                    state.Transform <- System.Numerics.Matrix3x2.Multiply(
                        System.Numerics.Matrix3x2.CreateScale(float32 sx, float32 sy),
                        state.Transform)
                | None -> ()
                domUndefined() }
            { Name = "setTransform"; Arity = 6; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state ->
                    let a = valToFloat (mfArg frame 0)
                    let b = valToFloat (mfArg frame 1)
                    let c = valToFloat (mfArg frame 2)
                    let d = valToFloat (mfArg frame 3)
                    let e = valToFloat (mfArg frame 4)
                    let f = valToFloat (mfArg frame 5)
                    state.Transform <- System.Numerics.Matrix3x2(
                        float32 a, float32 b, float32 c, float32 d, float32 e, float32 f)
                | None -> ()
                domUndefined() }
            { Name = "resetTransform"; Arity = 0; Handler = fun (frame: nativeint) ->
                match lookupCtx (mfThis frame) with
                | Some state -> state.Transform <- System.Numerics.Matrix3x2.Identity
                | None -> ()
                domUndefined() }
            // --- Text ---
            { Name = "fillText"; Arity = 3; Handler = fun (_frame: nativeint) ->
                // Stub: text rendering requires font support
                domUndefined() }
            { Name = "measureText"; Arity = 1; Handler = fun (_frame: nativeint) ->
                // Return a minimal object with width property
                let objBits = Js.Compile.BridgeClass.createObject 4
                Js.Compile.BridgeClass.setProperty objBits "width" (int32 (Js.Compile.Compile.domInt 0))
                Js.Compile.BridgeClass.syncAllocPtr()
                int64 objBits }
        ]
        // Style properties (fillStyle, strokeStyle, etc.) are handled by direct property
        // assignment on the ctx JS object. Draw handlers sync them via syncStyleFromJsObject.
        Properties = []
        ParentProto = None
        StaticMethods = []
    }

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

// Cache to avoid repeated tree walks for consecutive x/y/w/h reads on the same handle
let mutable private lastRectHandle = -1
let mutable private lastRectBox : Browser.IncrementalLayout.MLayoutBox option = None

let private tryFindLayoutBoxByNodeId (layoutRoot: Browser.IncrementalLayout.MLayoutBox) (nodeId: Browser.MutableDom.NodeId) =
    let rec walk (box: Browser.IncrementalLayout.MLayoutBox) =
        if box.nodeId = nodeId then Some box
        else box.children |> List.tryPick walk
    walk layoutRoot

let private computeRect (handleBits: int64) =
    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
    let handle = if jv.IsSmi then jv.ToSmi() else 0
    if handle <> lastRectHandle then
        lastRectHandle <- handle
        lastRectBox <-
            match currentHandleTable, currentLayoutRoot with
            | Some ht, Some lr ->
                match ht.TryGetNode(handle) with
                | Some node -> tryFindLayoutBoxByNodeId lr node.id
                | None -> None
            | _ -> None

let mutable private rectBuiltinsRegistered = false

let private registerRectTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if rectBuiltinsRegistered then ()
    else
    rectBuiltinsRegistered <- true
    let domFloat = Js.Compile.Compile.domFloat
    let domUndefined = Js.Compile.Compile.domUndefined
    let reg1 = Js.Compile.Compile.registerDomBuiltin1

    reg1 jit "bridge_rect_x" (Js.Compile.Compile.DomUnaryDelegate(fun h ->
        computeRect h
        match lastRectBox with Some b -> domFloat b.x | None -> domFloat 0.0))

    reg1 jit "bridge_rect_y" (Js.Compile.Compile.DomUnaryDelegate(fun h ->
        computeRect h
        match lastRectBox with Some b -> domFloat b.y | None -> domFloat 0.0))

    reg1 jit "bridge_rect_w" (Js.Compile.Compile.DomUnaryDelegate(fun h ->
        computeRect h
        match lastRectBox with Some b -> domFloat b.width | None -> domFloat 0.0))

    reg1 jit "bridge_rect_h" (Js.Compile.Compile.DomUnaryDelegate(fun h ->
        computeRect h
        match lastRectBox with Some b -> domFloat b.height | None -> domFloat 0.0))

// ============================================================================
// Computed style builtin ($bc_computed_style)
// ============================================================================

let mutable private computedStyleBuiltinRegistered = false

let private registerComputedStyleTrampoline (jit: Js.Asm.Jit.JitCompiler) : unit =
    if computedStyleBuiltinRegistered then ()
    else
    computedStyleBuiltinRegistered <- true
    let domString = Js.Compile.Compile.domString
    let reg2 = Js.Compile.Compile.registerDomBuiltin2
    reg2 jit "bc_computed_style" (Js.Compile.Compile.DomBinaryDelegate(fun handleBits propBits ->
        let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
        let handle = if jv.IsSmi then jv.ToSmi() else 0
        let propName = Js.Compile.Compile.domValueToString propBits
        match currentHandleTable with
        | Some ht ->
            match ht.TryGetNode(handle) with
            | Some node ->
                // Use cache if same handle
                if handle <> lastComputedHandle then
                    lastComputedHandle <- handle
                    lastComputedMap <- computeNodeStyle node
                match Map.tryFind propName lastComputedMap with
                | Some v -> domString (Browser.StyleService.valueToString v)
                | None -> domString ""
            | None -> domString ""
        | None -> domString ""))

// ============================================================================
// Timer queue (setTimeout / setInterval / requestAnimationFrame)
// ============================================================================

let private installCustomElementNativeMethods (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let isUsableBits bits =
            let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let getHiddenObjectBitsLocal bits =
            Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        let ensureHiddenObjectBitsLocal bits =
            let existing = getHiddenObjectBitsLocal bits
            if isUsableBits existing then existing
            else
                let hiddenBits = int64 (Js.Compile.BridgeClass.createObject 8)
                Js.Runtime.NetRuntime.setHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject hiddenBits
                hiddenBits
        let arrayLength bits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty bits "length" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            if isUsableBits lenBits then
                let jv = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                if jv.IsInt32 then max 0 (jv.ToInt32()) else 0
            else 0
        let getArrayItem bits idx =
            Js.Runtime.Builtins.obj_get_by_val bits (int64 (Js.Value.Tagged.mkSmi idx))
            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        let invokeIfCallable thisBits fnBits args =
            if isUsableBits fnBits then
                try ignore (Js.Runtime.ObjectDef.invokeMethod jit fnBits thisBits args) with _ -> ()
        let isCeUp bits =
            let hiddenBits = getHiddenObjectBitsLocal bits
            if isUsableBits hiddenBits then
                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "ceUp"
                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue = int64 Js.Value.Tagged.jsTrue
            else false
        let setCeUp bits value =
            let hiddenBits = ensureHiddenObjectBitsLocal bits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "ceUp" (if value then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse))
        let tryConnectedCallback elBits =
            let cbBits = Js.Runtime.NetRuntime.getNamedProperty elBits "connectedCallback" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            invokeIfCallable elBits cbBits [||]
        let tryCtorCall ctorBits elBits =
            invokeIfCallable elBits ctorBits [||]
        let trySetCtorPrototype ctorBits elBits =
            let protoBits = Js.Runtime.NetRuntime.getNamedProperty ctorBits "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            if isUsableBits protoBits then
                try ignore (Js.Compile.BridgeClass.setProto (int32 elBits) (int32 protoBits)) with _ -> ()
        let firstUsable bitsList =
            bitsList |> Array.tryFind isUsableBits |> Option.defaultValue (int64 Js.Value.Tagged.jsUndefined)
        let upgradeElementsByName rootBits name ctorBits =
            if not (isUsableBits rootBits) then ()
            else
                let upgradeOne elBits =
                    if isUsableBits elBits && not (isCeUp elBits) then
                        setCeUp elBits true
                        trySetCtorPrototype ctorBits elBits
                        tryCtorCall ctorBits elBits
                        tryConnectedCallback elBits
                if Js.Runtime.NetRuntime.getNamedProperty rootBits "nodeType" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue = int64 (Js.Value.Tagged.mkSmi 1) then
                    let localNameBits =
                        firstUsable [|
                            Js.Runtime.NetRuntime.getNamedProperty rootBits "localName" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            Js.Runtime.NetRuntime.getNamedProperty rootBits "tagName" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        |]
                    if isUsableBits localNameBits then
                        let localName = (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 localNameBits))).ToLowerInvariant()
                        if localName = name then upgradeOne rootBits
                let querySelectorAllBits = Js.Runtime.NetRuntime.getNamedProperty rootBits "querySelectorAll" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                if isUsableBits querySelectorAllBits then
                    try
                        let listBits =
                            Js.Runtime.ObjectDef.invokeMethod jit querySelectorAllBits rootBits [| int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits) |]
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        if isUsableBits listBits then
                            let len = arrayLength listBits
                            for i = 0 to len - 1 do
                                upgradeOne (getArrayItem listBits i)
                    with _ -> ()
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        let fromWindow =
            if isUsableBits winBits then
                try Js.Runtime.NetRuntime.getNamedProperty winBits "customElements" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                with _ -> int64 Js.Value.Tagged.jsUndefined
            else
                int64 Js.Value.Tagged.jsUndefined
        let ceObj0 = Js.Runtime.NetRuntime.getGlobalProperty "customElements" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        let ensureRegistryCtorAndObject () =
            let ctorBits0 = Js.Runtime.NetRuntime.getGlobalProperty "CustomElementRegistry" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let ctorBits, protoBits =
                if isUsableBits ctorBits0 then
                    let protoBits = Js.Runtime.NetRuntime.getNamedProperty ctorBits0 "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if isUsableBits protoBits then
                        ctorBits0, protoBits
                    else
                        let newProtoBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits0 "prototype" newProtoBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newProtoBits "constructor" ctorBits0)
                        ctorBits0, newProtoBits
                else
                    let ctorBits = Js.Runtime.ObjectDef.defineMethodValue jit "CustomElementRegistry" (fun _this _args -> int64 Js.Value.Tagged.jsUndefined)
                    let protoBits = int64 (Js.Compile.BridgeClass.createObject 8)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
                    Js.Runtime.NetRuntime.setGlobal "CustomElementRegistry" ctorBits
                    Js.Runtime.NetRuntime.setGlobalProperty "CustomElementRegistry" ctorBits
                    if isUsableBits winBits then
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "CustomElementRegistry" ctorBits)
                    ctorBits, protoBits
            let ceObj =
                if isUsableBits fromWindow then
                    fromWindow
                elif isUsableBits ceObj0 then
                    ceObj0
                else
                    let objBits = int64 (Js.Compile.BridgeClass.createObject 8)
                    Js.Runtime.NetRuntime.setGlobal "customElements" objBits
                    Js.Runtime.NetRuntime.setGlobalProperty "customElements" objBits
                    if isUsableBits winBits then
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "customElements" objBits)
                    objBits
            Js.Compile.BridgeClass.setProto (int32 ceObj) (int32 protoBits)
            ctorBits, protoBits, ceObj
        let _ctorBits, ceProtoBits, ceObj = ensureRegistryCtorAndObject()
        Js.Runtime.NetRuntime.setGlobal "customElements" ceObj
        Js.Runtime.NetRuntime.setGlobalProperty "customElements" ceObj
        if isUsableBits winBits then
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "customElements" ceObj)
        if customElementTraceEnabled() && ceNativeDefineBits <> 0L then
            let existingDefine = Js.Runtime.NetRuntime.getNamedProperty ceObj "define"
            if existingDefine <> ceNativeDefineBits then
                eprintfn "[ce-native-install] replacing define old=%d native=%d count=%d" existingDefine ceNativeDefineBits ceRegistry.Count
        let defineFn =
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "define" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
                let ctorBits = if args.Length > 1 then args[1] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue else int64 Js.Value.Tagged.jsUndefined
                if not (isUsableBits ctorBits) || not (Js.Value.Tagged.JsValue.FromBits(int32 ctorBits).IsFunction) then
                    raise (Exception("Custom element constructor must be a function"))
                let name =
                    if args.Length > 0 then
                        let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue args[0]
                        if bits = int64 Js.Value.Tagged.jsUndefined || bits = int64 Js.Value.Tagged.jsNull then ""
                        else (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 bits))).ToLowerInvariant()
                    else ""
                if not (name.Contains("-")) then
                    raise (Exception("Invalid custom element name"))
                let defineBits = Js.Runtime.NetRuntime.getNamedProperty ceObj "define" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                ignore (invokeIfCallable ceObj ceNativeBuiltinDefineBits [| int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits); ctorBits; if args.Length > 2 then args[2] else int64 Js.Value.Tagged.jsUndefined |])
                let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let rootBits =
                    if isUsableBits documentBits then
                        firstUsable [|
                            Js.Runtime.NetRuntime.getNamedProperty documentBits "body" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            Js.Runtime.NetRuntime.getNamedProperty documentBits "documentElement" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            documentBits
                        |]
                    else int64 Js.Value.Tagged.jsUndefined
                let runBits =
                    Js.Runtime.ObjectDef.defineMethodValue jit "CustomElementRegistry.define$run" (fun _ _ ->
                        upgradeElementsByName rootBits name ctorBits
                        int64 Js.Value.Tagged.jsUndefined)
                let hiddenBits = getHiddenObjectBitsLocal thisBits
                let wrapBits =
                    if isUsableBits hiddenBits then
                        Js.Runtime.NetRuntime.getNamedProperty hiddenBits "ceFlushWrap" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                if isUsableBits wrapBits && Js.Value.Tagged.JsValue.FromBits(int32 wrapBits).IsFunction then
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit wrapBits thisBits [| runBits |])
                else
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit runBits thisBits [||])
                int64 Js.Value.Tagged.jsUndefined))
            Js.Runtime.NetRuntime.getNamedProperty ceProtoBits "define" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "get" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let name =
                if args.Length > 0 then
                    let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue args[0]
                    if bits = int64 Js.Value.Tagged.jsUndefined || bits = int64 Js.Value.Tagged.jsNull then ""
                    else (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 bits))).ToLowerInvariant()
                else ""
            match ceRegistry.TryGetValue(name) with
            | true, ctorBits when isUsableBits ctorBits && Js.Value.Tagged.JsValue.FromBits(int32 ctorBits).IsFunction -> ctorBits
            | _ -> int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "upgrade" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let targetBits =
                if args.Length > 0 then
                    let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue args[0]
                    if isUsableBits bits then bits else int64 Js.Value.Tagged.jsUndefined
                else int64 Js.Value.Tagged.jsUndefined
            let rootBits =
                if isUsableBits targetBits then targetBits
                elif isUsableBits documentBits then
                    firstUsable [|
                        Js.Runtime.NetRuntime.getNamedProperty documentBits "body" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        Js.Runtime.NetRuntime.getNamedProperty documentBits "documentElement" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        documentBits
                    |]
                else int64 Js.Value.Tagged.jsUndefined
            for name in ceHistory do
                match ceRegistry.TryGetValue(name) with
                | true, ctorBits when isUsableBits ctorBits && Js.Value.Tagged.JsValue.FromBits(int32 ctorBits).IsFunction ->
                    upgradeElementsByName rootBits name ctorBits
                | _ -> ()
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "flush" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
            let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let rootBits =
                if isUsableBits documentBits then
                    firstUsable [|
                        Js.Runtime.NetRuntime.getNamedProperty documentBits "body" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        Js.Runtime.NetRuntime.getNamedProperty documentBits "documentElement" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        documentBits
                    |]
                else int64 Js.Value.Tagged.jsUndefined
            let upgradeBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "upgrade" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            if isUsableBits upgradeBits && Js.Value.Tagged.JsValue.FromBits(int32 upgradeBits).IsFunction then
                Js.Runtime.ObjectDef.invokeMethod jit upgradeBits thisBits [| rootBits |] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            else
                int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "polyfillWrapFlushCallback" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let hiddenBits = ensureHiddenObjectBitsLocal thisBits
            let cbBits = if args.Length > 0 then args[0] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue else int64 Js.Value.Tagged.jsUndefined
            let nextBits =
                if isUsableBits cbBits && Js.Value.Tagged.JsValue.FromBits(int32 cbBits).IsFunction then cbBits
                else int64 Js.Value.Tagged.jsNull
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "ceFlushWrap" nextBits)
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit ceProtoBits "whenDefined" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let getBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "get" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let ctorBits =
                if isUsableBits getBits && Js.Value.Tagged.JsValue.FromBits(int32 getBits).IsFunction then
                    Js.Runtime.ObjectDef.invokeMethod jit getBits thisBits [| if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined |]
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else int64 Js.Value.Tagged.jsUndefined
            let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let resolveBits =
                if isUsableBits promiseBits then
                    Js.Runtime.NetRuntime.getNamedProperty promiseBits "resolve" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else int64 Js.Value.Tagged.jsUndefined
            if isUsableBits resolveBits && Js.Value.Tagged.JsValue.FromBits(int32 resolveBits).IsFunction then
                Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| ctorBits |] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            else int64 Js.Value.Tagged.jsUndefined))
        ceNativeDefineBits <- defineFn
        if ceNativeBuiltinDefineBits <> 0L then
            Js.Runtime.NetRuntime.setHiddenSlot ceObj Js.Runtime.NetRuntime.HiddenSlot.CustomElementsDefine ceNativeBuiltinDefineBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installFetchAndXhrRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let ensureHiddenObjectBitsLocal targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if existing <> int64 Js.Value.Tagged.jsUndefined
               && existing <> int64 Js.Value.Tagged.jsNull
               && existing <> 0L then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if hiddenBits <> int64 Js.Value.Tagged.jsUndefined
               && hiddenBits <> int64 Js.Value.Tagged.jsNull
               && hiddenBits <> 0L then
                Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let valueToStringBitsLocal bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let isFunctionBitsLocal bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
            && (try Js.Value.Tagged.JsValue.FromBits(int32 bits).IsFunction with _ -> false)
        let invokeMethodIfPresentLocal targetBits name (args: int64 array) =
            let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalize
            if isFunctionBitsLocal fnBits then
                Some (Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> normalize)
            else
                None
        let getOwnKeysLocal targetBits =
            let objectBits = Js.Runtime.NetRuntime.getGlobalProperty "Object" |> normalize
            match invokeMethodIfPresentLocal objectBits "keys" [| targetBits |] with
            | Some keysArrayBits ->
                let lenBits = Js.Runtime.NetRuntime.getNamedProperty keysArrayBits "length" |> normalize
                let len =
                    try
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                        if v.IsInt32 then max 0 (v.ToInt32()) else 0
                    with _ -> 0
                [ for i in 0 .. len - 1 do
                    let keyBits = Js.Runtime.NetRuntime.getNamedProperty keysArrayBits (string i) |> normalize
                    if keyBits <> int64 Js.Value.Tagged.jsUndefined && keyBits <> int64 Js.Value.Tagged.jsNull && keyBits <> 0L then
                        yield valueToStringBitsLocal keyBits ]
            | None -> []
        let promiseResolveLocal valueBits =
            let promiseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            match invokeMethodIfPresentLocal promiseCtorBits "resolve" [| valueBits |] with
            | Some promiseBits -> promiseBits
            | None -> valueBits
        let headersCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "Headers" (fun thisBits args ->
                let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                let mapBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "headersMap" mapBits)
                let initBits =
                    if args.Length > 0 then normalize args.[0]
                    else int64 Js.Value.Tagged.jsUndefined
                if initBits <> int64 Js.Value.Tagged.jsUndefined
                   && initBits <> int64 Js.Value.Tagged.jsNull
                   && initBits <> 0L then
                    let sourceBits =
                        let sourceHiddenBits =
                            Js.Runtime.NetRuntime.tryGetHiddenSlot initBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                            |> normalize
                        let sourceMapBits =
                            if sourceHiddenBits <> int64 Js.Value.Tagged.jsUndefined
                               && sourceHiddenBits <> int64 Js.Value.Tagged.jsNull
                               && sourceHiddenBits <> 0L then
                                Js.Runtime.NetRuntime.getNamedProperty sourceHiddenBits "headersMap" |> normalize
                            else int64 Js.Value.Tagged.jsUndefined
                        if sourceMapBits <> int64 Js.Value.Tagged.jsUndefined
                           && sourceMapBits <> int64 Js.Value.Tagged.jsNull
                           && sourceMapBits <> 0L then sourceMapBits
                        else initBits
                    for key in getOwnKeysLocal sourceBits do
                        let valueBits = Js.Runtime.NetRuntime.getNamedProperty sourceBits key |> normalize
                        if valueBits <> int64 Js.Value.Tagged.jsUndefined && valueBits <> int64 Js.Value.Tagged.jsNull then
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mapBits (key.ToLowerInvariant()) (permanentStringBitsLocal (valueToStringBitsLocal valueBits)))
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let headersProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype headersCtorBits headersProtoBits
        publishGlobal "Headers" headersCtorBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "get" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let key =
                if args.Length > 0 then valueToStringBitsLocal args.[0] |> fun s -> s.ToLowerInvariant()
                else ""
            let mapBits = getHiddenNamedPropertyLocal thisBits "headersMap"
            let valueBits =
                if mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty mapBits key |> normalize
                else int64 Js.Value.Tagged.jsUndefined
            if valueBits <> int64 Js.Value.Tagged.jsUndefined && valueBits <> int64 Js.Value.Tagged.jsNull && valueBits <> 0L then valueBits
            else int64 Js.Value.Tagged.jsNull))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "has" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let key =
                if args.Length > 0 then valueToStringBitsLocal args.[0] |> fun s -> s.ToLowerInvariant()
                else ""
            let mapBits = getHiddenNamedPropertyLocal thisBits "headersMap"
            let valueBits =
                if mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty mapBits key |> normalize
                else int64 Js.Value.Tagged.jsUndefined
            if valueBits <> int64 Js.Value.Tagged.jsUndefined && valueBits <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue
            else int64 Js.Value.Tagged.jsFalse))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "set" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let key =
                if args.Length > 0 then valueToStringBitsLocal args.[0] |> fun s -> s.ToLowerInvariant()
                else ""
            let value =
                if args.Length > 1 then valueToStringBitsLocal args.[1]
                else ""
            let mapBits =
                let bits = getHiddenNamedPropertyLocal thisBits "headersMap"
                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                else
                    let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    setHiddenNamedPropertyLocal thisBits "headersMap" createdBits
                    createdBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mapBits key (permanentStringBitsLocal value))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "append" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let key =
                if args.Length > 0 then valueToStringBitsLocal args.[0] |> fun s -> s.ToLowerInvariant()
                else ""
            let value =
                if args.Length > 1 then valueToStringBitsLocal args.[1]
                else ""
            let mapBits =
                let bits = getHiddenNamedPropertyLocal thisBits "headersMap"
                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                else
                    let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    setHiddenNamedPropertyLocal thisBits "headersMap" createdBits
                    createdBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mapBits key (permanentStringBitsLocal value))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "delete" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let key =
                if args.Length > 0 then valueToStringBitsLocal args.[0] |> fun s -> s.ToLowerInvariant()
                else ""
            let mapBits = getHiddenNamedPropertyLocal thisBits "headersMap"
            if mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mapBits key (int64 Js.Value.Tagged.jsUndefined))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit headersProtoBits "forEach" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let cbBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let thisArgBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
            let mapBits = getHiddenNamedPropertyLocal thisBits "headersMap"
            if isFunctionBitsLocal cbBits && mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then
                for key in getOwnKeysLocal mapBits do
                    let valueBits = Js.Runtime.NetRuntime.getNamedProperty mapBits key |> normalize
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit cbBits thisArgBits [| valueBits; permanentStringBitsLocal key; thisBits |])
            int64 Js.Value.Tagged.jsUndefined))

        let _requestCtorBits, requestProtoBits =
            defineCtorFromSource "Request" "(function(input, init) { var source = input && typeof input === 'object' ? input : null; this.url = typeof input === 'string' ? input : (source && source.url ? source.url : '' + input); this.method = init && init.method ? '' + init.method : (source && source.method ? source.method : 'GET'); this.headers = new Headers(init && init.headers ? init.headers : (source && source.headers ? source.headers : undefined)); this.body = init && init.body !== undefined ? init.body : (source && source.body !== undefined ? source.body : null); this.credentials = init && init.credentials ? init.credentials : 'same-origin'; })"
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit requestProtoBits "clone" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return new Request(this); })")

        let responseCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "Response" (fun thisBits args ->
                let bodyBits =
                    if args.Length > 0 then normalize args.[0]
                    else int64 Js.Value.Tagged.jsUndefined
                let initBits =
                    if args.Length > 1 then normalize args.[1]
                    else int64 Js.Value.Tagged.jsUndefined
                let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                let bodyString =
                    if bodyBits <> int64 Js.Value.Tagged.jsUndefined && bodyBits <> int64 Js.Value.Tagged.jsNull then valueToStringBitsLocal bodyBits
                    else ""
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "responseBody" (permanentStringBitsLocal bodyString))
                let statusBits =
                    if initBits <> int64 Js.Value.Tagged.jsUndefined && initBits <> int64 Js.Value.Tagged.jsNull && initBits <> 0L then
                        let bits = Js.Runtime.NetRuntime.getNamedProperty initBits "status" |> normalize
                        if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else int64 (Js.Value.Tagged.mkSmi 200)
                    else int64 (Js.Value.Tagged.mkSmi 200)
                let statusValue =
                    try
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 statusBits)
                        if v.IsInt32 then v.ToInt32() else 200
                    with _ -> 200
                let statusTextBits =
                    if initBits <> int64 Js.Value.Tagged.jsUndefined && initBits <> int64 Js.Value.Tagged.jsNull && initBits <> 0L then
                        let bits = Js.Runtime.NetRuntime.getNamedProperty initBits "statusText" |> normalize
                        if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits
                        else permanentStringBitsLocal (if statusValue >= 200 && statusValue < 300 then "OK" else "Error")
                    else permanentStringBitsLocal (if statusValue >= 200 && statusValue < 300 then "OK" else "Error")
                let urlBits =
                    if initBits <> int64 Js.Value.Tagged.jsUndefined && initBits <> int64 Js.Value.Tagged.jsNull && initBits <> 0L then
                        let bits = Js.Runtime.NetRuntime.getNamedProperty initBits "url" |> normalize
                        if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else permanentStringBitsLocal ""
                    else permanentStringBitsLocal ""
                let initHeadersBits =
                    if initBits <> int64 Js.Value.Tagged.jsUndefined && initBits <> int64 Js.Value.Tagged.jsNull && initBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty initBits "headers" |> normalize
                    else int64 Js.Value.Tagged.jsUndefined
                let headersBits =
                    Js.Runtime.ObjectDef.invokeMethod jit headersCtorBits (int64 Js.Value.Tagged.jsUndefined)
                        [| if initHeadersBits <> int64 Js.Value.Tagged.jsUndefined && initHeadersBits <> int64 Js.Value.Tagged.jsNull then initHeadersBits else int64 Js.Value.Tagged.jsUndefined |]
                    |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "status" statusBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "statusText" statusTextBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "url" urlBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "ok" (if statusValue >= 200 && statusValue < 300 then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "headers" headersBits)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let responseProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype responseCtorBits responseProtoBits
        publishGlobal "Response" responseCtorBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit responseProtoBits "text" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let bodyBits = getHiddenNamedPropertyLocal thisBits "responseBody"
            let textBits =
                if bodyBits <> int64 Js.Value.Tagged.jsUndefined && bodyBits <> int64 Js.Value.Tagged.jsNull && bodyBits <> 0L then bodyBits
                else permanentStringBitsLocal ""
            promiseResolveLocal textBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit responseProtoBits "json" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let bodyBits = getHiddenNamedPropertyLocal thisBits "responseBody"
            let textBits =
                if bodyBits <> int64 Js.Value.Tagged.jsUndefined && bodyBits <> int64 Js.Value.Tagged.jsNull && bodyBits <> 0L then bodyBits
                else permanentStringBitsLocal ""
            let jsonBits = Js.Runtime.NetRuntime.getGlobalProperty "JSON" |> normalize
            let parsedBits =
                match invokeMethodIfPresentLocal jsonBits "parse" [| textBits |] with
                | Some bits -> bits
                | None -> int64 Js.Value.Tagged.jsNull
            promiseResolveLocal parsedBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit responseProtoBits "arrayBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let bodyBits = getHiddenNamedPropertyLocal thisBits "responseBody"
            let text = if isUsable bodyBits then valueToStringBitsLocal bodyBits else ""
            let uint8CtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Uint8Array" |> normalize
            let arrBits = Js.Runtime.ObjectDef.invokeMethod jit uint8CtorBits (int64 Js.Value.Tagged.jsUndefined) [| int64 (Js.Value.Tagged.mkSmi text.Length) |] |> normalize
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "buffer" |> normalize
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                for idx = 0 to text.Length - 1 do
                    let b = int text[idx] &&& 255
                    Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi b)) |> ignore
                    Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi b)) |> ignore
            promiseResolveLocal bufferBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit responseProtoBits "blob" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let bodyBits = getHiddenNamedPropertyLocal thisBits "responseBody"
            let contentTypeBits =
                let headersBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "headers" |> normalize
                match invokeMethodIfPresentLocal headersBits "get" [| permanentStringBitsLocal "content-type" |] with
                | Some bits when isUsable bits -> bits
                | _ -> permanentStringBitsLocal "text/plain"
            let optsBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optsBits "type" contentTypeBits)
            let partsBits = Js.Runtime.ObjectDef.arrayValue [| if isUsable bodyBits then bodyBits else permanentStringBitsLocal "" |] |> normalize
            let blobCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Blob" |> normalize
            let blobBits = Js.Runtime.ObjectDef.invokeMethod jit blobCtorBits (int64 Js.Value.Tagged.jsUndefined) [| partsBits; optsBits |] |> normalize
            promiseResolveLocal blobBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit responseProtoBits "clone" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let bodyBits = getHiddenNamedPropertyLocal thisBits "responseBody"
            let initBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "status" (Js.Runtime.NetRuntime.getNamedProperty thisBits "status" |> normalize))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "statusText" (Js.Runtime.NetRuntime.getNamedProperty thisBits "statusText" |> normalize))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "url" (Js.Runtime.NetRuntime.getNamedProperty thisBits "url" |> normalize))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "headers" (Js.Runtime.NetRuntime.getNamedProperty thisBits "headers" |> normalize))
            Js.Runtime.ObjectDef.invokeMethod jit responseCtorBits (int64 Js.Value.Tagged.jsUndefined)
                [| if isUsable bodyBits then bodyBits else permanentStringBitsLocal ""; initBits |]
            |> normalize))

        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isFunctionBits bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
            && (try Js.Value.Tagged.JsValue.FromBits(int32 bits).IsFunction with _ -> false)
        let ensureHiddenObjectBits targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if existing <> int64 Js.Value.Tagged.jsUndefined
               && existing <> int64 Js.Value.Tagged.jsNull
               && existing <> 0L then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedProperty targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if hiddenBits <> int64 Js.Value.Tagged.jsUndefined
               && hiddenBits <> int64 Js.Value.Tagged.jsNull
               && hiddenBits <> 0L then
                Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedProperty targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBits targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let setPublicNamedProperty targetBits name valueBits =
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe targetBits name valueBits)
        let invokeBitsIfFunction fnBits thisBits (args: int64 array) =
            if isFunctionBits fnBits then
                Js.Runtime.ObjectDef.invokeMethod jit fnBits thisBits args |> ignore
        let getArrayLength arrayBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrayBits "length" |> normalize
            try
                let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                if v.IsInt32 then max 0 (v.ToInt32()) else 0
            with _ -> 0
        let invokeXhrListeners selfBits eventName =
            let listenersMapBits = getHiddenNamedProperty selfBits "xhrListeners"
            if listenersMapBits <> int64 Js.Value.Tagged.jsUndefined
               && listenersMapBits <> int64 Js.Value.Tagged.jsNull
               && listenersMapBits <> 0L then
                let arrBits = Js.Runtime.NetRuntime.getNamedProperty listenersMapBits eventName |> normalize
                if arrBits <> int64 Js.Value.Tagged.jsUndefined
                   && arrBits <> int64 Js.Value.Tagged.jsNull
                   && arrBits <> 0L then
                    let len = getArrayLength arrBits
                    for i = 0 to len - 1 do
                        let fnBits = Js.Runtime.NetRuntime.getNamedProperty arrBits (string i) |> normalize
                        invokeBitsIfFunction fnBits selfBits [||]
        let fireXhrReadyStateChange selfBits =
            invokeBitsIfFunction (getHiddenNamedProperty selfBits "xhrOnReadyStateChange") selfBits [||]
            invokeXhrListeners selfBits "readystatechange"
        let fireXhrEvent selfBits eventName hiddenCallbackName =
            invokeBitsIfFunction (getHiddenNamedProperty selfBits hiddenCallbackName) selfBits [||]
            invokeXhrListeners selfBits eventName
        let getRequestSeq selfBits =
            let seqBits = getHiddenNamedProperty selfBits "xhrRequestSeq"
            try
                let v = Js.Value.Tagged.JsValue.FromBits(int32 seqBits)
                if v.IsInt32 then v.ToInt32() else 0
            with _ -> 0
        let isCurrentRequest selfBits expectedSeq =
            let abortedBits = getHiddenNamedProperty selfBits "xhrAborted"
            (abortedBits <> int64 Js.Value.Tagged.jsTrue) && getRequestSeq selfBits = expectedSeq
        let invokeMethodIfPresent targetBits name (args: int64 array) =
            let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalize
            if isFunctionBits fnBits then
                Some (Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> normalize)
            else
                None
        let valueToStringBits bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let getOwnKeys targetBits =
            let objectBits = Js.Runtime.NetRuntime.getGlobalProperty "Object" |> normalize
            match invokeMethodIfPresent objectBits "keys" [| targetBits |] with
            | Some keysArrayBits ->
                let len = getArrayLength keysArrayBits
                [ for i in 0 .. len - 1 do
                    let keyBits = Js.Runtime.NetRuntime.getNamedProperty keysArrayBits (string i) |> normalize
                    if keyBits <> int64 Js.Value.Tagged.jsUndefined && keyBits <> int64 Js.Value.Tagged.jsNull && keyBits <> 0L then
                        yield valueToStringBits keyBits ]
            | None -> []
        let createResponseBits bodyBits statusBits urlBits contentType =
            let responseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Response" |> normalize
            if isFunctionBits responseCtorBits then
                let initBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "status" statusBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "url" urlBits)
                match contentType with
                | Some ct ->
                    let headersBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe headersBits "content-type" (permanentStringBits ct))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "headers" headersBits)
                | None -> ()
                Js.Runtime.ObjectDef.invokeMethod jit responseCtorBits (int64 Js.Value.Tagged.jsUndefined) [| bodyBits; initBits |]
                |> normalize
            else
                bodyBits
        let promiseResolve valueBits =
            let promiseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            match invokeMethodIfPresent promiseCtorBits "resolve" [| valueBits |] with
            | Some promiseBits -> promiseBits
            | None -> valueBits
        let promiseReject reasonBits =
            let promiseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            match invokeMethodIfPresent promiseCtorBits "reject" [| reasonBits |] with
            | Some promiseBits -> promiseBits
            | None -> reasonBits
        let createTypeErrorBits messageBits =
            let typeErrorCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "TypeError" |> normalize
            if isFunctionBits typeErrorCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit typeErrorCtorBits (int64 Js.Value.Tagged.jsUndefined) [| messageBits |]
                |> normalize
            else
                messageBits
        let fetchFnBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "fetch" (fun _ args ->
                let urlArgBits =
                    if args.Length > 0 then normalize args.[0]
                    else permanentStringBits ""
                let optionsBits =
                    if args.Length > 1 then normalize args.[1]
                    else int64 Js.Value.Tagged.jsUndefined
                let urlBits =
                    let hrefBits =
                        if urlArgBits <> int64 Js.Value.Tagged.jsUndefined && urlArgBits <> int64 Js.Value.Tagged.jsNull && urlArgBits <> 0L then
                            Js.Runtime.NetRuntime.getNamedProperty urlArgBits "href" |> normalize
                        else int64 Js.Value.Tagged.jsUndefined
                    let fallbackUrlBits =
                        if hrefBits <> int64 Js.Value.Tagged.jsUndefined && hrefBits <> int64 Js.Value.Tagged.jsNull && hrefBits <> 0L then hrefBits
                        else
                            let urlPropBits =
                                if urlArgBits <> int64 Js.Value.Tagged.jsUndefined && urlArgBits <> int64 Js.Value.Tagged.jsNull && urlArgBits <> 0L then
                                    Js.Runtime.NetRuntime.getNamedProperty urlArgBits "url" |> normalize
                                else int64 Js.Value.Tagged.jsUndefined
                            if urlPropBits <> int64 Js.Value.Tagged.jsUndefined && urlPropBits <> int64 Js.Value.Tagged.jsNull && urlPropBits <> 0L then urlPropBits
                            else urlArgBits
                    if fallbackUrlBits <> int64 Js.Value.Tagged.jsUndefined && fallbackUrlBits <> int64 Js.Value.Tagged.jsNull then fallbackUrlBits
                    else permanentStringBits ""
                let urlStr = valueToStringBits urlBits
                if urlStr.StartsWith("blob:") then
                    let urlObjBits = Js.Runtime.NetRuntime.getGlobalProperty "URL" |> normalize
                    let urlHiddenBits = ensureHiddenObjectBits urlObjBits
                    let blobUrlsBits = Js.Runtime.NetRuntime.getNamedProperty urlHiddenBits "blobUrls" |> normalize
                    let blobObjBits =
                        if blobUrlsBits <> int64 Js.Value.Tagged.jsUndefined && blobUrlsBits <> int64 Js.Value.Tagged.jsNull && blobUrlsBits <> 0L then
                            Js.Runtime.NetRuntime.getNamedProperty blobUrlsBits urlStr |> normalize
                        else int64 Js.Value.Tagged.jsUndefined
                    if blobObjBits = int64 Js.Value.Tagged.jsUndefined || blobObjBits = int64 Js.Value.Tagged.jsNull || blobObjBits = 0L then
                        promiseReject (createTypeErrorBits (permanentStringBits "Failed to fetch blob URL"))
                    else
                        let blobHiddenBits = ensureHiddenObjectBits blobObjBits
                        let bodyBits =
                            let bits = Js.Runtime.NetRuntime.getNamedProperty blobHiddenBits "blobData" |> normalize
                            if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else permanentStringBits ""
                        let ct =
                            let typeBits = Js.Runtime.NetRuntime.getNamedProperty blobObjBits "type" |> normalize
                            if typeBits <> int64 Js.Value.Tagged.jsUndefined && typeBits <> int64 Js.Value.Tagged.jsNull && typeBits <> 0L then valueToStringBits typeBits
                            else "text/plain"
                        promiseResolve (createResponseBits bodyBits (int64 (Js.Value.Tagged.mkSmi 200)) urlBits (Some ct))
                else
                    let methodBits =
                        let bits =
                            if optionsBits <> int64 Js.Value.Tagged.jsUndefined && optionsBits <> int64 Js.Value.Tagged.jsNull && optionsBits <> 0L then
                                Js.Runtime.NetRuntime.getNamedProperty optionsBits "method" |> normalize
                            else int64 Js.Value.Tagged.jsUndefined
                        if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits else permanentStringBits "GET"
                    let bodyString =
                        let bodyBits =
                            if optionsBits <> int64 Js.Value.Tagged.jsUndefined && optionsBits <> int64 Js.Value.Tagged.jsNull && optionsBits <> 0L then
                                Js.Runtime.NetRuntime.getNamedProperty optionsBits "body" |> normalize
                            else int64 Js.Value.Tagged.jsUndefined
                        if bodyBits <> int64 Js.Value.Tagged.jsUndefined && bodyBits <> int64 Js.Value.Tagged.jsNull && bodyBits <> 0L then
                            let bodyHiddenBits =
                                Js.Runtime.NetRuntime.tryGetHiddenSlot bodyBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                                |> normalize
                            let hasFormData =
                                bodyHiddenBits <> int64 Js.Value.Tagged.jsUndefined
                                && bodyHiddenBits <> int64 Js.Value.Tagged.jsNull
                                && bodyHiddenBits <> 0L
                                && (Js.Runtime.NetRuntime.getNamedProperty bodyHiddenBits "formDataEntries" |> normalize) <> int64 Js.Value.Tagged.jsUndefined
                            if hasFormData then
                                match invokeMethodIfPresent bodyBits "toString" [||] with
                                | Some textBits -> valueToStringBits textBits
                                | None -> valueToStringBits bodyBits
                            else
                                valueToStringBits bodyBits
                        else ""
                    let headersDict = System.Collections.Generic.Dictionary<string, string>()
                    let headerSourceBits =
                        if optionsBits <> int64 Js.Value.Tagged.jsUndefined && optionsBits <> int64 Js.Value.Tagged.jsNull && optionsBits <> 0L then
                            Js.Runtime.NetRuntime.getNamedProperty optionsBits "headers" |> normalize
                        else int64 Js.Value.Tagged.jsUndefined
                    if headerSourceBits <> int64 Js.Value.Tagged.jsUndefined && headerSourceBits <> int64 Js.Value.Tagged.jsNull && headerSourceBits <> 0L then
                        let hiddenBits =
                            Js.Runtime.NetRuntime.tryGetHiddenSlot headerSourceBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                            |> normalize
                        let mapBits =
                            if hiddenBits <> int64 Js.Value.Tagged.jsUndefined && hiddenBits <> int64 Js.Value.Tagged.jsNull && hiddenBits <> 0L then
                                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "headersMap" |> normalize
                            else int64 Js.Value.Tagged.jsUndefined
                        let sourceBits =
                            if mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then mapBits
                            else headerSourceBits
                        for key in getOwnKeys sourceBits do
                            let valueBits = Js.Runtime.NetRuntime.getNamedProperty sourceBits key |> normalize
                            if valueBits <> int64 Js.Value.Tagged.jsUndefined && valueBits <> int64 Js.Value.Tagged.jsNull then
                                headersDict.[key] <- valueToStringBits valueBits
                    let windowHiddenBits = ensureHiddenObjectBits winBits
                    let waitingBits =
                        let bits = Js.Runtime.NetRuntime.getNamedProperty windowHiddenBits "fetchWaiting" |> normalize
                        if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                        else
                            let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe windowHiddenBits "fetchWaiting" createdBits)
                            createdBits
                    let nextId =
                        let bits = Js.Runtime.NetRuntime.getNamedProperty windowHiddenBits "fetchNextId" |> normalize
                        try
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                            if v.IsSmi then max 1 (v.ToSmi()) else 1
                        with _ -> 1
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe windowHiddenBits "fetchNextId" (int64 (Js.Value.Tagged.mkSmi (nextId + 1))))
                    let entryBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "url" urlBits)
                    let executorBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "fetch$executor" (fun _ executorArgs ->
                            if executorArgs.Length > 0 then ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "resolve" (normalize executorArgs.[0]))
                            if executorArgs.Length > 1 then ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "reject" (normalize executorArgs.[1]))
                            int64 Js.Value.Tagged.jsUndefined)
                    let promiseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
                    let promiseBits =
                        if isFunctionBits promiseCtorBits then
                            Js.Runtime.ObjectDef.invokeMethod jit promiseCtorBits (int64 Js.Value.Tagged.jsUndefined) [| executorBits |]
                            |> normalize
                        else
                            int64 Js.Value.Tagged.jsUndefined
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe waitingBits (string nextId) entryBits)
                    let optsJson =
                        System.Text.Json.JsonSerializer.Serialize(
                            {| method = valueToStringBits methodBits
                               headers = headersDict
                               body = bodyString |})
                    startFetchRequest nextId (valueToStringBits urlBits) optsJson
                    promiseBits)
            |> normalize
        publishGlobal "fetch" fetchFnBits

        let xhrCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "XMLHttpRequest" (fun thisBits _args ->
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 0)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "status" (int64 (Js.Value.Tagged.mkSmi 0)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "statusText" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "responseText" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "response" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "responseType" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "responseURL" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "timeout" (int64 (Js.Value.Tagged.mkSmi 0)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "withCredentials" (int64 Js.Value.Tagged.jsFalse))
                let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrMethod" (permanentStringBitsLocal "GET"))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrUrl" (permanentStringBitsLocal ""))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrAsync" (int64 Js.Value.Tagged.jsTrue))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrHeaders" (int64 (Js.Compile.BridgeClass.createObject 8) |> normalize))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnReadyStateChange" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnLoad" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnError" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnLoadEnd" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnProgress" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrOnTimeout" (int64 Js.Value.Tagged.jsNull))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrRequestSeq" (int64 (Js.Value.Tagged.mkSmi 0)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrAborted" (int64 Js.Value.Tagged.jsFalse))
                let uploadBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let noopBits = Js.Runtime.ObjectDef.defineMethodValue jit "XMLHttpRequest.upload.addEventListener" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe uploadBits "addEventListener" noopBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "upload" uploadBits)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let xhrProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype xhrCtorBits xhrProtoBits
        publishGlobal "XMLHttpRequest" xhrCtorBits
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe xhrCtorBits "UNSENT" (int64 (Js.Value.Tagged.mkSmi 0)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe xhrCtorBits "OPENED" (int64 (Js.Value.Tagged.mkSmi 1)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe xhrCtorBits "HEADERS_RECEIVED" (int64 (Js.Value.Tagged.mkSmi 2)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe xhrCtorBits "LOADING" (int64 (Js.Value.Tagged.mkSmi 3)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe xhrCtorBits "DONE" (int64 (Js.Value.Tagged.mkSmi 4)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "open" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let methodBits =
                if args.Length > 0 then
                    let bits = normalize args.[0]
                    if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else permanentStringBits "GET"
                else permanentStringBits "GET"
            let urlBits =
                if args.Length > 1 then
                    let bits = normalize args.[1]
                    if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else permanentStringBits ""
                else permanentStringBits ""
            let asyncBits =
                if args.Length > 2 && normalize args.[2] = int64 Js.Value.Tagged.jsFalse then int64 Js.Value.Tagged.jsFalse
                else int64 Js.Value.Tagged.jsTrue
            setHiddenNamedProperty thisBits "xhrMethod" methodBits
            setHiddenNamedProperty thisBits "xhrUrl" urlBits
            setHiddenNamedProperty thisBits "xhrAsync" asyncBits
            setHiddenNamedProperty thisBits "xhrAborted" (int64 Js.Value.Tagged.jsFalse)
            setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 1))
            fireXhrReadyStateChange thisBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "setRequestHeader" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let value = if args.Length > 1 then valueToStringBitsLocal args.[1] else ""
            let headersBits =
                let bits = getHiddenNamedPropertyLocal thisBits "xhrHeaders"
                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                else
                    let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    setHiddenNamedPropertyLocal thisBits "xhrHeaders" createdBits
                    createdBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe headersBits name (permanentStringBitsLocal value))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit xhrProtoBits "getResponseHeader" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(name) { if (name && ('' + name).toLowerCase() === 'content-type') return 'text/html'; return null; })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit xhrProtoBits "getAllResponseHeaders" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return 'content-type: text/html\\r\\n'; })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit xhrProtoBits "overrideMimeType" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(_mime) {})")
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let nextSeq = getRequestSeq thisBits + 1
            setHiddenNamedProperty thisBits "xhrRequestSeq" (int64 (Js.Value.Tagged.mkSmi nextSeq))
            setHiddenNamedProperty thisBits "xhrAborted" (int64 Js.Value.Tagged.jsTrue)
            setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 0))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "addEventListener" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let eventType = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let fnBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
            if eventType <> "" && fnBits <> int64 Js.Value.Tagged.jsUndefined && fnBits <> int64 Js.Value.Tagged.jsNull && fnBits <> 0L then
                let listenersBits =
                    let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                    let mapBits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits "xhrListeners" |> normalize
                    if mapBits <> int64 Js.Value.Tagged.jsUndefined && mapBits <> int64 Js.Value.Tagged.jsNull && mapBits <> 0L then mapBits
                    else
                        let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "xhrListeners" createdBits)
                        createdBits
                let arrBits =
                    let existing = Js.Runtime.NetRuntime.getNamedProperty listenersBits eventType |> normalize
                    if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> int64 Js.Value.Tagged.jsNull && existing <> 0L then existing
                    else
                        let createdBits = Js.Runtime.ObjectDef.arrayValue [||] |> normalize
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe listenersBits eventType createdBits)
                        createdBits
                let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
                let len =
                    try
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                        if v.IsInt32 then max 0 (v.ToInt32()) else 0
                    with _ -> 0
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits (string len) fnBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "removeEventListener" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let eventType = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let fnBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
            let listenersMapBits = getHiddenNamedPropertyLocal thisBits "xhrListeners"
            if listenersMapBits <> int64 Js.Value.Tagged.jsUndefined && listenersMapBits <> int64 Js.Value.Tagged.jsNull && listenersMapBits <> 0L then
                let arrBits = Js.Runtime.NetRuntime.getNamedProperty listenersMapBits eventType |> normalize
                if arrBits <> int64 Js.Value.Tagged.jsUndefined && arrBits <> int64 Js.Value.Tagged.jsNull && arrBits <> 0L then
                    let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
                    let len =
                        try
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                            if v.IsInt32 then max 0 (v.ToInt32()) else 0
                        with _ -> 0
                    let mutable found = -1
                    for i in 0 .. len - 1 do
                        if found < 0 then
                            let curBits = Js.Runtime.NetRuntime.getNamedProperty arrBits (string i) |> normalize
                            if curBits = fnBits then found <- i
                    if found >= 0 then
                        for i in found .. len - 2 do
                            let nextBits = Js.Runtime.NetRuntime.getNamedProperty arrBits (string (i + 1)) |> normalize
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits (string i) nextBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits (string (len - 1)) (int64 Js.Value.Tagged.jsUndefined))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len - 1))))
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xhrProtoBits "send" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let urlBits = getHiddenNamedProperty thisBits "xhrUrl"
            let methodBits =
                let bits = getHiddenNamedProperty thisBits "xhrMethod"
                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits else permanentStringBits "GET"
            let headersBits =
                let bits = getHiddenNamedProperty thisBits "xhrHeaders"
                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                else
                    let emptyBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                    setHiddenNamedProperty thisBits "xhrHeaders" emptyBits
                    emptyBits
            let bodyBits =
                if args.Length > 0 then normalize args.[0]
                else int64 Js.Value.Tagged.jsUndefined
            let nextSeq = getRequestSeq thisBits + 1
            setHiddenNamedProperty thisBits "xhrRequestSeq" (int64 (Js.Value.Tagged.mkSmi nextSeq))
            setHiddenNamedProperty thisBits "xhrAborted" (int64 Js.Value.Tagged.jsFalse)
            let optionsBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optionsBits "method" methodBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optionsBits "headers" headersBits)
            if bodyBits <> int64 Js.Value.Tagged.jsUndefined && bodyBits <> int64 Js.Value.Tagged.jsNull then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optionsBits "body" bodyBits)
            let onRejectedBits =
                Js.Runtime.ObjectDef.defineMethodValue jit "XMLHttpRequest.send$reject" (fun _ _ ->
                    if isCurrentRequest thisBits nextSeq then
                        setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 4))
                        setPublicNamedProperty thisBits "status" (int64 (Js.Value.Tagged.mkSmi 0))
                        fireXhrReadyStateChange thisBits
                        fireXhrEvent thisBits "error" "xhrOnError"
                        fireXhrEvent thisBits "loadend" "xhrOnLoadEnd"
                    int64 Js.Value.Tagged.jsUndefined)
            let onTextResolvedBits =
                Js.Runtime.ObjectDef.defineMethodValue jit "XMLHttpRequest.send$text" (fun _ callbackArgs ->
                    if isCurrentRequest thisBits nextSeq then
                        let textBits =
                            if callbackArgs.Length > 0 then
                                let bits = normalize callbackArgs.[0]
                                if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull then bits else permanentStringBits ""
                            else permanentStringBits ""
                        setPublicNamedProperty thisBits "responseText" textBits
                        setPublicNamedProperty thisBits "response" textBits
                        setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 4))
                        fireXhrReadyStateChange thisBits
                        fireXhrEvent thisBits "load" "xhrOnLoad"
                        fireXhrEvent thisBits "loadend" "xhrOnLoadEnd"
                    int64 Js.Value.Tagged.jsUndefined)
            let onResolvedBits =
                Js.Runtime.ObjectDef.defineMethodValue jit "XMLHttpRequest.send$resolve" (fun _ callbackArgs ->
                    if isCurrentRequest thisBits nextSeq then
                        let respBits =
                            if callbackArgs.Length > 0 then normalize callbackArgs.[0]
                            else int64 Js.Value.Tagged.jsUndefined
                        if respBits <> int64 Js.Value.Tagged.jsUndefined && respBits <> int64 Js.Value.Tagged.jsNull && respBits <> 0L then
                            let statusBits = Js.Runtime.NetRuntime.getNamedProperty respBits "status" |> normalize
                            let statusTextBits = Js.Runtime.NetRuntime.getNamedProperty respBits "statusText" |> normalize
                            setPublicNamedProperty thisBits "status" statusBits
                            setPublicNamedProperty thisBits "statusText" statusTextBits
                            setPublicNamedProperty thisBits "responseURL" urlBits
                            setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 2))
                            fireXhrReadyStateChange thisBits
                            match invokeMethodIfPresent respBits "text" [||] with
                            | Some textPromiseBits ->
                                match invokeMethodIfPresent textPromiseBits "then" [| onTextResolvedBits; onRejectedBits |] with
                                | Some _ -> ()
                                | None -> ignore (invokeMethodIfPresent textPromiseBits "catch" [| onRejectedBits |])
                            | None -> ()
                    int64 Js.Value.Tagged.jsUndefined)
            let fetchResultBits =
                Js.Runtime.ObjectDef.invokeMethod jit fetchFnBits (int64 Js.Value.Tagged.jsUndefined) [| urlBits; optionsBits |]
                |> normalize
            match invokeMethodIfPresent fetchResultBits "then" [| onResolvedBits; onRejectedBits |] with
            | Some _ -> ()
            | None -> ignore (invokeMethodIfPresent fetchResultBits "catch" [| onRejectedBits |])
            int64 Js.Value.Tagged.jsUndefined))
        let defineXhrAccessor name field =
            let getterBits =
                Js.Runtime.ObjectDef.defineMethodValue jit ("XMLHttpRequest." + name + "$get") (fun thisBits _ ->
                    let valueBits = getHiddenNamedPropertyLocal thisBits field
                    if valueBits <> int64 Js.Value.Tagged.jsUndefined then valueBits else int64 Js.Value.Tagged.jsNull)
            let setterBits =
                Js.Runtime.ObjectDef.defineMethodValue jit ("XMLHttpRequest." + name + "$set") (fun thisBits args ->
                    let valueBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                    setHiddenNamedPropertyLocal thisBits field valueBits
                    valueBits)
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "set"; Value = setterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect xhrProtoBits (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits)) descBits)
        defineXhrAccessor "onreadystatechange" "xhrOnReadyStateChange"
        defineXhrAccessor "onload" "xhrOnLoad"
        defineXhrAccessor "onerror" "xhrOnError"
        defineXhrAccessor "onloadend" "xhrOnLoadEnd"
        defineXhrAccessor "onprogress" "xhrOnProgress"
        defineXhrAccessor "ontimeout" "xhrOnTimeout"
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installIndexedDbRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let undefBits = int64 Js.Value.Tagged.jsUndefined
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let defineAccessor targetBits name getterBits =
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits)) descBits)
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let valueToString bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let hostHandleOf targetBits =
            let handleBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                |> normalize
            let value = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            if value.IsSmi then value.ToSmi() else 0
        let dbNameForHandle handle =
            match idbDatabases.TryGetValue(handle) with
            | true, db -> db.Meta.Name
            | _ -> ""
        let parseStoreNamesLocal (storeNamesVal: int64) : string list =
            let compressed = int32 storeNamesVal
            if Js.Value.Tagged.isHeap compressed then
                let ptr = nativeint (Js.Value.Tagged.heapAbsolute compressed)
                let tag = System.Runtime.InteropServices.Marshal.ReadByte(ptr)
                if int tag = 4 then
                    let len = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 4n)
                    [ for i in 0 .. len - 1 do
                        let elemBits = System.Runtime.InteropServices.Marshal.ReadInt64(ptr + 8n + nativeint (i * 8))
                        yield valueToString elemBits ]
                else
                    [ valueToString storeNamesVal ]
            else
                [ valueToString storeNamesVal ]
        let createEmptyArrayBits () =
            let arrayCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Array" |> normalize
            if isUsable arrayCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit arrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [||]
                |> normalize
            else
                int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
        let createStringArrayBits (items: string list) =
            items
            |> List.map (fun s -> permanentStringBits s)
            |> List.toArray
            |> Js.Runtime.ObjectDef.arrayValue
        let buildJsArrayLocal (elements: int64 list) =
            elements
            |> List.toArray
            |> Js.Runtime.ObjectDef.arrayValue
        let keyRangeCtorBits, keyRangeProtoBits =
            defineCtorFromSource "IDBKeyRange" "(function(lower, upper, lowerOpen, upperOpen) { this.lower = lower !== undefined ? lower : null; this.upper = upper !== undefined ? upper : null; this.lowerOpen = !!lowerOpen; this.upperOpen = !!upperOpen; })"
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit keyRangeCtorBits "only" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(value) { return new IDBKeyRange(value, value, false, false); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit keyRangeCtorBits "lowerBound" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(lower, open) { return new IDBKeyRange(lower, null, !!open, false); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit keyRangeCtorBits "upperBound" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(upper, open) { return new IDBKeyRange(null, upper, false, !!open); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit keyRangeCtorBits "bound" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(lower, upper, lowerOpen, upperOpen) { return new IDBKeyRange(lower, upper, !!lowerOpen, !!upperOpen); })")

        let _storeCtorBits, storeProtoBits =
            defineCtorFromSource "IDBObjectStore" "(function IDBObjectStore() { throw new TypeError('Illegal constructor'); })"
        let _txCtorBits, txProtoBits =
            defineCtorFromSource "IDBTransaction" "(function IDBTransaction() { throw new TypeError('Illegal constructor'); })"
        let _dbCtorBits, dbProtoBits =
            defineCtorFromSource "IDBDatabase" "(function IDBDatabase() { throw new TypeError('Illegal constructor'); })"
        let wrapWithProto protoBits handle =
            let objBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            if isUsable protoBits then
                Js.Compile.BridgeClass.setProto (int32 objBits) (int32 protoBits)
            Js.Runtime.NetRuntime.setHiddenSlot objBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle (int64 (Js.Value.Tagged.mkSmi handle))
            objBits
        let wrapStore handle name keyPathOpt autoIncrement =
            let objBits = wrapWithProto storeProtoBits handle
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objBits "name" (permanentStringBits name))
            match keyPathOpt with
            | Some keyPath -> ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objBits "keyPath" keyPath)
            | None -> ()
            if autoIncrement then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objBits "autoIncrement" (int64 Js.Value.Tagged.jsTrue))
            objBits
        let wrapTx handle mode =
            let objBits = wrapWithProto txProtoBits handle
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objBits "mode" (permanentStringBits mode))
            objBits
        let wrapDb handle =
            wrapWithProto dbProtoBits handle
        let createRequest resultBits isError =
            let reqBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "readyState" (permanentStringBits "done"))
            if isError then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "result" undefBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "error" resultBits)
            else
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "result" resultBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "error" undefBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "onsuccess" (int64 Js.Value.Tagged.jsNull))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "onerror" (int64 Js.Value.Tagged.jsNull))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe reqBits "onupgradeneeded" (int64 Js.Value.Tagged.jsNull))
            reqBits
        let enqueuePending entryBits =
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot winBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            let effectiveHiddenBits =
                if isUsable hiddenBits then hiddenBits
                else
                    let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    Js.Runtime.NetRuntime.setHiddenSlot winBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                    created
            let pendingBits =
                let bits = Js.Runtime.NetRuntime.getNamedProperty effectiveHiddenBits "idbPending" |> normalize
                if isUsable bits then bits else createEmptyArrayBits ()
            if not (isUsable (Js.Runtime.NetRuntime.getNamedProperty effectiveHiddenBits "idbPending" |> normalize)) then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe effectiveHiddenBits "idbPending" pendingBits)
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty pendingBits "length" |> normalize
            let lenValue = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
            let len = if lenValue.IsSmi then max 0 (lenValue.ToSmi()) else 0
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe pendingBits (string len) entryBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe pendingBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let lookupStoreAndTxLocal storeHandle =
            match idbObjectStores.TryGetValue(storeHandle) with
            | true, (txHandle, storeName) ->
                match idbTransactions.TryGetValue(txHandle) with
                | true, tx -> Some (txHandle, tx, storeName)
                | _ -> None
            | _ -> None
        let parseOptionalRangeLocal queryBits =
            let compressed = int32 queryBits
            if compressed = Js.Value.Tagged.jsUndefined || compressed = Js.Value.Tagged.jsNull then None
            else Some (jitToKeyRange queryBits)
        let parseOptionalCountLocal countBits =
            let cb = int32 countBits
            if cb = Js.Value.Tagged.jsUndefined || cb = Js.Value.Tagged.jsNull then None
            elif Js.Value.Tagged.isSmi cb then Some (Js.Value.Tagged.smiValue cb)
            else None
        let enqueueOkRequest resultBits =
            let reqBits = createRequest resultBits false
            let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ok" (int64 Js.Value.Tagged.jsTrue))
            enqueuePending entryBits
            reqBits
        let enqueueErrorRequest errorBits =
            let reqBits = createRequest errorBits true
            let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ok" (int64 Js.Value.Tagged.jsFalse))
            enqueuePending entryBits
            reqBits
        let createCursorBits cursorHandle keyBits valueBits =
            let cursorBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            Js.Runtime.NetRuntime.setHiddenSlot cursorBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle (int64 (Js.Value.Tagged.mkSmi cursorHandle))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe cursorBits "key" keyBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe cursorBits "primaryKey" keyBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe cursorBits "value" valueBits)
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit cursorBits "continue" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
                let handle = hostHandleOf thisBits
                match idbCursors.TryGetValue(handle) with
                | true, cursor ->
                    match Storage.IndexedDb.cursorContinue cursor with
                    | Ok (Some (key, sv)) ->
                        let keyBits = dbKeyToJit key
                        let valueBits = int64 (storedValueToJit sv)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "key" keyBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "primaryKey" keyBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "value" valueBits)
                    | Ok None ->
                        idbCursors.Remove(handle) |> ignore
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "key" (int64 Js.Value.Tagged.jsNull))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "primaryKey" (int64 Js.Value.Tagged.jsNull))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "value" (int64 Js.Value.Tagged.jsNull))
                    | Error _ -> ()
                | _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
            cursorBits

        let idbMakeRequestBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "idbMakeRequest" (fun _ args ->
                let resultBits = if args.Length > 0 then normalize args.[0] else undefBits
                let isError =
                    if args.Length > 1 then
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1]))
                        v.IsTruthy
                    else false
                let reqBits = createRequest resultBits isError
                let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ok" (if isError then int64 Js.Value.Tagged.jsFalse else int64 Js.Value.Tagged.jsTrue))
                enqueuePending entryBits
                reqBits)
            |> normalize

        let idbDrainBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "idbDrain" (fun _ _ ->
                try
                    let hiddenBits =
                        Js.Runtime.NetRuntime.tryGetHiddenSlot winBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                        |> normalize
                    let pendingBits =
                        if isUsable hiddenBits then
                            Js.Runtime.NetRuntime.getNamedProperty hiddenBits "idbPending" |> normalize
                        else undefBits
                    if isUsable pendingBits then
                        let lenBits = Js.Runtime.NetRuntime.getNamedProperty pendingBits "length" |> normalize
                        let lenValue = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                        let pendingLen = if lenValue.IsSmi then max 0 (lenValue.ToSmi()) else 0
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "idbPending" (createEmptyArrayBits ()))
                        for i = 0 to pendingLen - 1 do
                            let entryBits = Js.Runtime.NetRuntime.getNamedProperty pendingBits (string i) |> normalize
                            if isUsable entryBits then
                                let reqBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "req" |> normalize
                                let entryTypeBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "type" |> normalize
                                let entryType =
                                    let v = Js.Value.Tagged.JsValue.FromBits(int32 entryTypeBits)
                                    if v.IsSmi then v.ToSmi() else 0
                                if entryType = 99 then
                                    let onUpgradeBits = Js.Runtime.NetRuntime.getNamedProperty reqBits "onupgradeneeded" |> normalize
                                    if isUsable onUpgradeBits && Js.Value.Tagged.JsValue.FromBits(int32 onUpgradeBits).IsFunction then
                                        let eventBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "type" (permanentStringBits "upgradeneeded"))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "target" reqBits)
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "oldVersion" (Js.Runtime.NetRuntime.getNamedProperty entryBits "ov" |> normalize))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "newVersion" (Js.Runtime.NetRuntime.getNamedProperty entryBits "nv" |> normalize))
                                        ignore (Js.Runtime.ObjectDef.invokeMethod jit onUpgradeBits reqBits [| eventBits |])
                                    let txHandle =
                                        let bits = Js.Runtime.NetRuntime.getNamedProperty entryBits "txh" |> normalize
                                        let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                                        if v.IsSmi then v.ToSmi() else 0
                                    if txHandle > 0 then
                                        match idbTransactions.TryGetValue(txHandle) with
                                        | true, tx -> Storage.IndexedDb.commit tx |> ignore
                                        | _ -> ()
                                    let onSuccessBits = Js.Runtime.NetRuntime.getNamedProperty reqBits "onsuccess" |> normalize
                                    if isUsable onSuccessBits && Js.Value.Tagged.JsValue.FromBits(int32 onSuccessBits).IsFunction then
                                        let eventBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "type" (permanentStringBits "success"))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "target" reqBits)
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                                        ignore (Js.Runtime.ObjectDef.invokeMethod jit onSuccessBits reqBits [| eventBits |])
                                else
                                    let okBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "ok" |> normalize
                                    if okBits <> int64 Js.Value.Tagged.jsFalse then
                                        let onSuccessBits = Js.Runtime.NetRuntime.getNamedProperty reqBits "onsuccess" |> normalize
                                        if isUsable onSuccessBits && Js.Value.Tagged.JsValue.FromBits(int32 onSuccessBits).IsFunction then
                                            let eventBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "type" (permanentStringBits "success"))
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "target" reqBits)
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                                            ignore (Js.Runtime.ObjectDef.invokeMethod jit onSuccessBits reqBits [| eventBits |])
                                    else
                                        let onErrorBits = Js.Runtime.NetRuntime.getNamedProperty reqBits "onerror" |> normalize
                                        if isUsable onErrorBits && Js.Value.Tagged.JsValue.FromBits(int32 onErrorBits).IsFunction then
                                            let eventBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "type" (permanentStringBits "error"))
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "target" reqBits)
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "bubbles" (int64 Js.Value.Tagged.jsTrue))
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "cancelable" (int64 Js.Value.Tagged.jsTrue))
                                            ignore (Js.Runtime.ObjectDef.invokeMethod jit onErrorBits reqBits [| eventBits |])
                    int64 Js.Value.Tagged.jsUndefined
                with _ ->
                    int64 Js.Value.Tagged.jsUndefined)
            |> normalize

        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "put" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let value =
                    if args.Length > 0 then jitToStoredValue (int32 (normalize args.[0]))
                    else jitToStoredValue Js.Value.Tagged.jsUndefined
                let keyOpt =
                    if args.Length > 1 then
                        let kb = normalize args.[1]
                        if kb = int64 Js.Value.Tagged.jsUndefined || kb = int64 Js.Value.Tagged.jsNull then None else jitToDbKey (int32 kb)
                    else None
                match Storage.IndexedDb.put tx storeName keyOpt value with
                | Ok resultKey -> enqueueOkRequest (dbKeyToJit resultKey)
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "add" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let value =
                    if args.Length > 0 then jitToStoredValue (int32 (normalize args.[0]))
                    else jitToStoredValue Js.Value.Tagged.jsUndefined
                let keyOpt =
                    if args.Length > 1 then
                        let kb = normalize args.[1]
                        if kb = int64 Js.Value.Tagged.jsUndefined || kb = int64 Js.Value.Tagged.jsNull then None else jitToDbKey (int32 kb)
                    else None
                let duplicate =
                    match keyOpt with
                    | Some key ->
                        match Storage.IndexedDb.get tx storeName key with
                        | Ok (Some _) -> true
                        | _ -> false
                    | None -> false
                if duplicate then enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
                else
                    match Storage.IndexedDb.put tx storeName keyOpt value with
                    | Ok resultKey -> enqueueOkRequest (dbKeyToJit resultKey)
                    | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "get" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let keyOpt =
                    if args.Length > 0 then jitToDbKey (int32 (normalize args.[0])) else None
                match keyOpt with
                | Some key ->
                    match Storage.IndexedDb.get tx storeName key with
                    | Ok (Some sv) -> enqueueOkRequest (int64 (storedValueToJit sv))
                    | Ok None -> enqueueOkRequest undefBits
                    | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
                | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "delete" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let keyOpt =
                    if args.Length > 0 then jitToDbKey (int32 (normalize args.[0])) else None
                match keyOpt with
                | Some key ->
                    match Storage.IndexedDb.delete tx storeName key with
                    | Ok () -> enqueueOkRequest undefBits
                    | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
                | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "clear" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                match Storage.IndexedDb.clear tx storeName with
                | Ok () -> enqueueOkRequest undefBits
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "count" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let range = if args.Length > 0 then parseOptionalRangeLocal (normalize args.[0]) else None
                match Storage.IndexedDb.count tx storeName range with
                | Ok n -> enqueueOkRequest (int64 (Js.Value.Tagged.mkSmi n))
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "getAll" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let range = if args.Length > 0 then parseOptionalRangeLocal (normalize args.[0]) else None
                let count = if args.Length > 1 then parseOptionalCountLocal (normalize args.[1]) else None
                match Storage.IndexedDb.getAll tx storeName range count with
                | Ok results ->
                    let elems = results |> List.map (fun (_key, sv) -> int64 (storedValueToJit sv))
                    enqueueOkRequest (buildJsArrayLocal elems)
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "getAllKeys" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let range = if args.Length > 0 then parseOptionalRangeLocal (normalize args.[0]) else None
                let count = if args.Length > 1 then parseOptionalCountLocal (normalize args.[1]) else None
                match Storage.IndexedDb.getAllKeys tx storeName range count with
                | Ok keys ->
                    let elems = keys |> List.map dbKeyToJit
                    enqueueOkRequest (buildJsArrayLocal elems)
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "openCursor" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let range =
                    if args.Length > 0 then
                        let qb = normalize args.[0]
                        if int32 qb = Js.Value.Tagged.jsUndefined || int32 qb = Js.Value.Tagged.jsNull then Storage.StorageKey.All
                        else jitToKeyRange qb
                    else Storage.StorageKey.All
                let direction =
                    if args.Length > 1 then
                        match valueToString args.[1] with
                        | "prev" | "prevunique" -> Storage.ObjectStore.Reverse
                        | _ -> Storage.ObjectStore.Forward
                    else Storage.ObjectStore.Forward
                match Storage.IndexedDb.openCursor tx storeName range direction with
                | Ok cursor ->
                    match cursor.Current with
                    | Some (key, sv) ->
                        let cursorHandle = allocIdbHandle()
                        idbCursors.[cursorHandle] <- cursor
                        enqueueOkRequest (createCursorBits cursorHandle (dbKeyToJit key) (int64 (storedValueToJit sv)))
                    | None -> enqueueOkRequest (int64 Js.Value.Tagged.jsNull)
                | Error _ -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)
            | None -> enqueueErrorRequest (int64 Js.Value.Tagged.jsNull)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit storeProtoBits "createIndex" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let storeHandle = hostHandleOf thisBits
            match lookupStoreAndTxLocal storeHandle with
            | Some (_txHandle, tx, storeName) ->
                let indexName = if args.Length > 0 then valueToString args.[0] else ""
                let keyPath = if args.Length > 1 then valueToString args.[1] else ""
                Storage.IndexedDb.createIndex tx storeName indexName keyPath false false |> ignore
            | None -> ()
            int64 Js.Value.Tagged.jsUndefined))

        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit txProtoBits "objectStore" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let txHandle = hostHandleOf thisBits
            let storeName = if args.Length > 0 then valueToString args.[0] else ""
            match idbTransactions.TryGetValue(txHandle) with
            | true, _tx ->
                let storeHandle = allocIdbHandle()
                idbObjectStores.[storeHandle] <- (txHandle, storeName)
                wrapStore storeHandle storeName None false
            | _ -> int64 Js.Value.Tagged.jsNull))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit txProtoBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
            let txHandle = hostHandleOf thisBits
            match idbTransactions.TryGetValue(txHandle) with
            | true, tx -> Storage.IndexedDb.abort tx
            | _ -> ()
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit txProtoBits "commit" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
            let txHandle = hostHandleOf thisBits
            match idbTransactions.TryGetValue(txHandle) with
            | true, tx -> Storage.IndexedDb.commit tx |> ignore
            | _ -> ()
            int64 Js.Value.Tagged.jsUndefined))

        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dbProtoBits "transaction" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let dbHandle = hostHandleOf thisBits
            match idbDatabases.TryGetValue(dbHandle) with
            | true, db ->
                let storeNames =
                    if args.Length > 0 then parseStoreNamesLocal args.[0] else []
                let mode =
                    if args.Length > 1 then
                        match valueToString args.[1] with
                        | "readwrite" -> Storage.IndexedDb.ReadWrite
                        | "versionchange" -> Storage.IndexedDb.VersionChange
                        | _ -> Storage.IndexedDb.ReadOnly
                    else Storage.IndexedDb.ReadOnly
                let tx = Storage.IndexedDb.startTransaction db storeNames mode
                let txHandle = allocIdbHandle()
                idbTransactions.[txHandle] <- tx
                let modeName =
                    match mode with
                    | Storage.IndexedDb.ReadWrite -> "readwrite"
                    | Storage.IndexedDb.VersionChange -> "versionchange"
                    | _ -> "readonly"
                wrapTx txHandle modeName
            | _ -> int64 Js.Value.Tagged.jsNull))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dbProtoBits "createObjectStore" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let dbHandle = hostHandleOf thisBits
            let storeName = if args.Length > 0 then valueToString args.[0] else ""
            let optsBits = if args.Length > 1 then normalize args.[1] else undefBits
            let keyPathBits =
                if optsBits <> undefBits && optsBits <> int64 Js.Value.Tagged.jsNull && optsBits <> 0L then
                    let bits = Js.Runtime.NetRuntime.getNamedProperty optsBits "keyPath" |> normalize
                    if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then Some bits else None
                else None
            let autoIncrement =
                if optsBits <> undefBits && optsBits <> int64 Js.Value.Tagged.jsNull && optsBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty optsBits "autoIncrement" |> normalize = int64 Js.Value.Tagged.jsTrue
                else false
            let txOpt =
                idbTransactions
                |> Seq.tryFind (fun kv -> kv.Value.Db.Meta.Name = dbNameForHandle dbHandle && kv.Value.Mode = Storage.IndexedDb.VersionChange)
            match txOpt with
            | Some kv ->
                let keyPath = keyPathBits |> Option.map valueToString
                match Storage.IndexedDb.createObjectStore kv.Value storeName keyPath autoIncrement with
                | Ok () ->
                    let storeHandle = allocIdbHandle()
                    idbObjectStores.[storeHandle] <- (kv.Key, storeName)
                    wrapStore storeHandle storeName keyPathBits autoIncrement
                | Error _ -> int64 Js.Value.Tagged.jsNull
            | None -> int64 Js.Value.Tagged.jsNull))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dbProtoBits "deleteObjectStore" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let dbHandle = hostHandleOf thisBits
            let storeName = if args.Length > 0 then valueToString args.[0] else ""
            let txOpt =
                idbTransactions
                |> Seq.tryFind (fun kv -> kv.Value.Db.Meta.Name = dbNameForHandle dbHandle && kv.Value.Mode = Storage.IndexedDb.VersionChange)
            match txOpt with
            | Some kv -> Storage.IndexedDb.deleteObjectStore kv.Value storeName |> ignore
            | None -> ()
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dbProtoBits "close" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
            let dbHandle = hostHandleOf thisBits
            idbDatabases.Remove(dbHandle) |> ignore
            int64 Js.Value.Tagged.jsUndefined))
        let dbNameGetterBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "IDBDatabase.name$get" (fun thisBits _ ->
                let dbHandle = hostHandleOf thisBits
                match idbDatabases.TryGetValue(dbHandle) with
                | true, db -> permanentStringBits db.Meta.Name
                | _ -> int64 Js.Value.Tagged.jsNull)
            |> normalize
        let dbVersionGetterBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "IDBDatabase.version$get" (fun thisBits _ ->
                let dbHandle = hostHandleOf thisBits
                match idbDatabases.TryGetValue(dbHandle) with
                | true, db -> int64 (Js.Value.Tagged.mkSmi db.Meta.Version)
                | _ -> int64 Js.Value.Tagged.jsNull)
            |> normalize
        let dbStoreNamesGetterBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "IDBDatabase.objectStoreNames$get" (fun thisBits _ ->
                let dbHandle = hostHandleOf thisBits
                match idbDatabases.TryGetValue(dbHandle) with
                | true, db -> createStringArrayBits (db.Meta.ObjectStores |> Map.toList |> List.map fst)
                | _ -> int64 Js.Value.Tagged.jsNull)
            |> normalize
        defineAccessor dbProtoBits "name" dbNameGetterBits
        defineAccessor dbProtoBits "version" dbVersionGetterBits
        defineAccessor dbProtoBits "objectStoreNames" dbStoreNamesGetterBits

        let indexedDbBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let indexedDbHiddenBits =
            let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot indexedDbBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable existing then existing
            else
                let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot indexedDbBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                created
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe indexedDbHiddenBits "idbMakeRequest" idbMakeRequestBits)

        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit indexedDbBits "open" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let dbName = if args.Length > 0 then valueToString args.[0] else ""
            let version =
                if args.Length > 1 then
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1]))
                    if v.IsSmi then max 1 (v.ToSmi()) else 1
                else 1
            let storageOpt = idbStorageContext
            let db, isNew, oldVersion =
                match storageOpt with
                | Some storage ->
                    let baseDir = storage.BaseDir
                    match Storage.IndexedDb.loadDatabase baseDir idbOriginContext dbName with
                    | Some existing ->
                        if existing.Meta.Version < version then existing, true, existing.Meta.Version
                        else existing, false, existing.Meta.Version
                    | None ->
                        let newDb = Storage.IndexedDb.createDatabase baseDir idbOriginContext dbName version
                        newDb, true, 0
                | None ->
                    let fallbackDb = Storage.IndexedDb.createDatabase "" idbOriginContext dbName version
                    fallbackDb, true, 0
            let dbHandle = allocIdbHandle()
            idbDatabases.[dbHandle] <- db
            let dbBits = wrapDb dbHandle
            let reqBits = createRequest dbBits false
            if isNew then
                db.Meta <- { db.Meta with Version = version }
                let storeNames = db.Meta.ObjectStores |> Map.toList |> List.map fst
                let tx = Storage.IndexedDb.startTransaction db storeNames Storage.IndexedDb.VersionChange
                let txHandle = allocIdbHandle()
                idbTransactions.[txHandle] <- tx
                let entryBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "type" (int64 (Js.Value.Tagged.mkSmi 99)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ov" (int64 (Js.Value.Tagged.mkSmi oldVersion)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "nv" (int64 (Js.Value.Tagged.mkSmi version)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "txh" (int64 (Js.Value.Tagged.mkSmi txHandle)))
                enqueuePending entryBits
            else
                let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ok" (int64 Js.Value.Tagged.jsTrue))
                enqueuePending entryBits
            reqBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit indexedDbBits "deleteDatabase" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
            let reqBits = createRequest undefBits false
            let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "req" reqBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "ok" (int64 Js.Value.Tagged.jsTrue))
            enqueuePending entryBits
            reqBits))
        publishGlobal "indexedDB" indexedDbBits

        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installUrlAndBinaryRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let ensureHiddenObjectBitsLocal targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable existing then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable hiddenBits then Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let getArrayLength arrayBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrayBits "length" |> normalize
            try
                let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                if v.IsInt32 then max 0 (v.ToInt32()) else 0
            with _ -> 0
        let arrayCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Array" |> normalize
        let createArrayBits () =
            if isUsable arrayCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit arrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [||] |> normalize
            else
                int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let arrayGet arrBits idx =
            Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
        let arrayPush arrBits valueBits =
            let len = getArrayLength arrBits
            Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits |> ignore
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let arrayClone arrBits =
            let clonedBits = createArrayBits ()
            let len = getArrayLength arrBits
            for idx = 0 to len - 1 do
                arrayPush clonedBits (arrayGet arrBits idx)
            clonedBits
        let valueToStringBitsLocal bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let decodeQueryComponent (value: string) =
            try Uri.UnescapeDataString(value.Replace("+", " "))
            with _ -> value.Replace("+", " ")
        let encodeQueryComponent (value: string) =
            try Uri.EscapeDataString(value)
            with _ -> value
        let urlSearchParamsCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "URLSearchParams" (fun thisBits args ->
                let entriesBits = createArrayBits ()
                setHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries" entriesBits
                let addEntry name value =
                    let pairBits = createArrayBits ()
                    arrayPush pairBits (permanentStringBitsLocal name)
                    arrayPush pairBits (permanentStringBitsLocal value)
                    arrayPush entriesBits pairBits
                if args.Length > 0 then
                    let initBits = normalize args.[0]
                    if initBits <> int64 Js.Value.Tagged.jsUndefined && initBits <> int64 Js.Value.Tagged.jsNull then
                        let raw = valueToStringBitsLocal initBits
                        let query = if raw.StartsWith("?") then raw.Substring(1) else raw
                        for pair in query.Split('&') do
                            if pair <> "" then
                                let eq = pair.IndexOf('=')
                                let k = if eq >= 0 then pair.Substring(0, eq) else pair
                                let v = if eq >= 0 then pair.Substring(eq + 1) else ""
                                addEntry (decodeQueryComponent k) (decodeQueryComponent v)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "size" (int64 (Js.Value.Tagged.mkSmi (getArrayLength entriesBits))))
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let urlSearchParamsProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype urlSearchParamsCtorBits urlSearchParamsProtoBits
        publishGlobal "URLSearchParams" urlSearchParamsCtorBits
        let setUrlSearchParamsSize thisBits =
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            let size = if isUsable entriesBits then getArrayLength entriesBits else 0
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "size" (int64 (Js.Value.Tagged.mkSmi size)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "get" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                let mutable found = int64 Js.Value.Tagged.jsNull
                let mutable idx = 0
                while idx < len && found = int64 Js.Value.Tagged.jsNull do
                    let pairBits = arrayGet entriesBits idx
                    let keyBits = arrayGet pairBits 0
                    if valueToStringBitsLocal keyBits = name then
                        found <- arrayGet pairBits 1
                    idx <- idx + 1
                found
            else int64 Js.Value.Tagged.jsNull))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "getAll" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    if valueToStringBitsLocal (arrayGet pairBits 0) = name then
                        arrayPush resultBits (arrayGet pairBits 1)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "has" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                let mutable found = false
                let mutable idx = 0
                while idx < len && not found do
                    let pairBits = arrayGet entriesBits idx
                    found <- valueToStringBitsLocal (arrayGet pairBits 0) = name
                    idx <- idx + 1
                if found then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
            else int64 Js.Value.Tagged.jsFalse))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "set" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let value = if args.Length > 1 then valueToStringBitsLocal (normalize args.[1]) else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            let nextBits = createArrayBits ()
            let mutable found = false
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    let key = valueToStringBitsLocal (arrayGet pairBits 0)
                    if key = name then
                        if not found then
                            let replacementBits = createArrayBits ()
                            arrayPush replacementBits (permanentStringBitsLocal name)
                            arrayPush replacementBits (permanentStringBitsLocal value)
                            arrayPush nextBits replacementBits
                            found <- true
                    else
                        arrayPush nextBits pairBits
            if not found then
                let pairBits = createArrayBits ()
                arrayPush pairBits (permanentStringBitsLocal name)
                arrayPush pairBits (permanentStringBitsLocal value)
                arrayPush nextBits pairBits
            setHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries" nextBits
            setUrlSearchParamsSize thisBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "append" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let value = if args.Length > 1 then valueToStringBitsLocal (normalize args.[1]) else ""
            let entriesBits =
                let bits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
                if isUsable bits then bits
                else let arrBits = createArrayBits () in setHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries" arrBits; arrBits
            let pairBits = createArrayBits ()
            arrayPush pairBits (permanentStringBitsLocal name)
            arrayPush pairBits (permanentStringBitsLocal value)
            arrayPush entriesBits pairBits
            setUrlSearchParamsSize thisBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "delete" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            let nextBits = createArrayBits ()
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    if valueToStringBitsLocal (arrayGet pairBits 0) <> name then
                        arrayPush nextBits pairBits
            setHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries" nextBits
            setUrlSearchParamsSize thisBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "forEach" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let cbBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let thisArgBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits && cbBits <> int64 Js.Value.Tagged.jsUndefined && cbBits <> int64 Js.Value.Tagged.jsNull then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit cbBits thisArgBits [| arrayGet pairBits 1; arrayGet pairBits 0; thisBits |])
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "entries" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then arrayClone entriesBits else createArrayBits ()))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "keys" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    arrayPush resultBits (arrayGet pairBits 0)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "values" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pairBits = arrayGet entriesBits idx
                    arrayPush resultBits (arrayGet pairBits 1)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "toString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            let parts =
                if isUsable entriesBits then
                    let len = getArrayLength entriesBits
                    [ for idx in 0 .. len - 1 do
                        let pairBits = arrayGet entriesBits idx
                        let k = valueToStringBitsLocal (arrayGet pairBits 0)
                        let v = valueToStringBitsLocal (arrayGet pairBits 1)
                        yield encodeQueryComponent k + "=" + encodeQueryComponent v ]
                else []
            permanentStringBitsLocal (String.concat "&" parts)))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlSearchParamsProtoBits "sort" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let entriesBits = getHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries"
            if isUsable entriesBits then
                let len = getArrayLength entriesBits
                let sorted =
                    [ for idx in 0 .. len - 1 ->
                        let pairBits = arrayGet entriesBits idx
                        (valueToStringBitsLocal (arrayGet pairBits 0), valueToStringBitsLocal (arrayGet pairBits 1)) ]
                    |> List.sortBy fst
                let nextBits = createArrayBits ()
                for (k, v) in sorted do
                    let pairBits = createArrayBits ()
                    arrayPush pairBits (permanentStringBitsLocal k)
                    arrayPush pairBits (permanentStringBitsLocal v)
                    arrayPush nextBits pairBits
                setHiddenNamedPropertyLocal thisBits "urlSearchParamsEntries" nextBits
            setUrlSearchParamsSize thisBits
            int64 Js.Value.Tagged.jsUndefined))

        let _urlCtorBits, _urlProtoBits =
            defineCtorFromSource "URL" "(function URL(urlStr, base) { var full = '' + urlStr; if (base !== undefined) { try { var b = '' + base; if (full.indexOf('://') < 0) { if (full[0] === '/') { var proto = b.indexOf('://'); if (proto > 0) { var slashAfter = b.indexOf('/', proto + 3); full = (slashAfter > 0 ? b.slice(0, slashAfter) : b) + full; } } else { var lastSlash = b.lastIndexOf('/'); full = (lastSlash > 0 ? b.slice(0, lastSlash + 1) : b + '/') + full; } } } catch (_url_base_err) {} } this.href = full; var protoEnd = full.indexOf('://'); this.protocol = protoEnd > 0 ? full.slice(0, protoEnd + 1) : ''; var afterProto = protoEnd > 0 ? full.slice(protoEnd + 3) : full; var pathStart = afterProto.indexOf('/'); this.host = pathStart > 0 ? afterProto.slice(0, pathStart) : afterProto; var colonIdx = this.host.indexOf(':'); this.hostname = colonIdx > 0 ? this.host.slice(0, colonIdx) : this.host; this.port = colonIdx > 0 ? this.host.slice(colonIdx + 1) : ''; this.origin = this.protocol + '//' + this.host; var rest = pathStart > 0 ? afterProto.slice(pathStart) : '/'; var hashIdx = rest.indexOf('#'); this.hash = hashIdx >= 0 ? rest.slice(hashIdx) : ''; if (hashIdx >= 0) rest = rest.slice(0, hashIdx); var qIdx = rest.indexOf('?'); this.search = qIdx >= 0 ? rest.slice(qIdx) : ''; this.pathname = qIdx >= 0 ? rest.slice(0, qIdx) : rest; this.searchParams = new URLSearchParams(this.search); this.toString = function() { return this.href; }; this.toJSON = function() { return this.href; }; })"

        let typedArrayCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "Uint8Array" (fun thisBits args ->
                let sourceBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                let byteOffset =
                    if args.Length > 1 then
                        try
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1]))
                            if v.IsInt32 then max 0 (v.ToInt32()) else 0
                        with _ -> 0
                    else 0
                let requestedLength =
                    if args.Length > 2 then
                        try
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[2]))
                            if v.IsInt32 then Some (max 0 (v.ToInt32())) else None
                        with _ -> None
                    else None
                let sourceHiddenBits = if isUsable sourceBits then getHiddenNamedPropertyLocal sourceBits "arrayBufferBytes" else int64 Js.Value.Tagged.jsUndefined
                let isBuffer = isUsable sourceHiddenBits
                let lengthValue =
                    if isBuffer then
                        let total =
                            let byteLengthBits = Js.Runtime.NetRuntime.getNamedProperty sourceBits "byteLength" |> normalize
                            try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteLengthBits) in if v.IsInt32 then max 0 (v.ToInt32() - byteOffset) else 0 with _ -> 0
                        defaultArg requestedLength total
                    else
                        match requestedLength with
                        | Some _ -> defaultArg requestedLength 0
                        | None ->
                            try
                                let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize sourceBits))
                                if v.IsInt32 then max 0 (v.ToInt32())
                                else
                                    let lenBits = if isUsable sourceBits then Js.Runtime.NetRuntime.getNamedProperty sourceBits "length" |> normalize else int64 Js.Value.Tagged.jsUndefined
                                    let lv = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                                    if lv.IsInt32 then max 0 (lv.ToInt32()) else 0
                            with _ ->
                                let lenBits = if isUsable sourceBits then Js.Runtime.NetRuntime.getNamedProperty sourceBits "length" |> normalize else int64 Js.Value.Tagged.jsUndefined
                                try let lv = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if lv.IsInt32 then max 0 (lv.ToInt32()) else 0 with _ -> 0
                let arrayBufferCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "ArrayBuffer" |> normalize
                let bufferBits =
                    if isBuffer then sourceBits
                    else Js.Runtime.ObjectDef.invokeMethod jit arrayBufferCtorBits (int64 Js.Value.Tagged.jsUndefined) [| int64 (Js.Value.Tagged.mkSmi lengthValue) |] |> normalize
                let writeAt idx value =
                    let v =
                        try
                            let vv = Js.Value.Tagged.JsValue.FromBits(int32 value)
                            if vv.IsInt32 then vv.ToInt32() &&& 255 else 0
                        with _ ->
                            let s = valueToStringBitsLocal (normalize value)
                            match Int32.TryParse s with | true, n -> n &&& 255 | _ -> 0
                    let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
                    if isUsable bytesBits then
                        Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi (byteOffset + idx))) (int64 (Js.Value.Tagged.mkSmi v)) |> ignore
                    Js.Runtime.Builtins.obj_set_by_val thisBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi v)) |> ignore
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "byteOffset" (int64 (Js.Value.Tagged.mkSmi byteOffset)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "buffer" bufferBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "length" (int64 (Js.Value.Tagged.mkSmi lengthValue)))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "byteLength" (int64 (Js.Value.Tagged.mkSmi lengthValue)))
                if not isBuffer && isUsable sourceBits then
                    let lenBits = Js.Runtime.NetRuntime.getNamedProperty sourceBits "length" |> normalize
                    let sourceLen =
                        try let lv = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if lv.IsInt32 then max 0 (lv.ToInt32()) else 0 with _ -> 0
                    for idx = 0 to min (sourceLen - 1) (lengthValue - 1) do
                        writeAt idx (Js.Runtime.Builtins.obj_get_by_val sourceBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize)
                elif not isBuffer then
                    for idx = 0 to lengthValue - 1 do
                        writeAt idx (int64 (Js.Value.Tagged.mkSmi 0))
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let typedArrayProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype typedArrayCtorBits typedArrayProtoBits
        publishGlobal "Uint8Array" typedArrayCtorBits
        let readTypedArrayByte targetBits idx =
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty targetBits "buffer" |> normalize
            let byteOffsetBits = Js.Runtime.NetRuntime.getNamedProperty targetBits "byteOffset" |> normalize
            let byteOffset =
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteOffsetBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                let valueBits = Js.Runtime.Builtins.obj_get_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi (byteOffset + idx))) |> normalize
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 valueBits) in if v.IsInt32 then v.ToInt32() &&& 255 else 0 with _ -> 0
            else 0
        let writeTypedArrayByte targetBits idx value =
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty targetBits "buffer" |> normalize
            let byteOffsetBits = Js.Runtime.NetRuntime.getNamedProperty targetBits "byteOffset" |> normalize
            let byteOffset =
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteOffsetBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            let byteValue = value &&& 255
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi (byteOffset + idx))) (int64 (Js.Value.Tagged.mkSmi byteValue)) |> ignore
            Js.Runtime.Builtins.obj_set_by_val targetBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi byteValue)) |> ignore
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit typedArrayProtoBits "set" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let arrBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let off =
                if args.Length > 1 then
                    try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1])) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                else 0
            if isUsable arrBits then
                let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
                let len = try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                for idx = 0 to len - 1 do
                    let valueBits = Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    let valueInt = try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize valueBits)) in if v.IsInt32 then v.ToInt32() else 0 with _ -> 0
                    writeTypedArrayByte thisBits (off + idx) valueInt
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit typedArrayProtoBits "slice" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "length" |> normalize
            let len = try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            let parseIndex bits defaultValue =
                if bits = int64 Js.Value.Tagged.jsUndefined || bits = int64 Js.Value.Tagged.jsNull then defaultValue
                else
                    try let v = Js.Value.Tagged.JsValue.FromBits(int32 bits) in if v.IsInt32 then v.ToInt32() else defaultValue with _ -> defaultValue
            let mutable start = parseIndex (if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined) 0
            let mutable finish = parseIndex (if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined) len
            if start < 0 then start <- len + start
            if finish < 0 then finish <- len + finish
            start <- max 0 start
            finish <- min len finish
            let outBits = Js.Runtime.ObjectDef.invokeMethod jit typedArrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [| int64 (Js.Value.Tagged.mkSmi (max 0 (finish - start))) |] |> normalize
            for idx = start to finish - 1 do
                writeTypedArrayByte outBits (idx - start) (readTypedArrayByte thisBits idx)
            outBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit typedArrayProtoBits "subarray" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getNamedProperty typedArrayProtoBits "slice" |> normalize) thisBits args |> normalize))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit typedArrayCtorBits "from" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(arr) { var len = 0; if (arr !== null && arr !== undefined) { var rawLen = arr.length; if (typeof rawLen === 'number') len = rawLen >>> 0; } var out = new Uint8Array(len); for (var i = 0; i < len; i = i + 1) out[i] = arr === null || arr === undefined ? 0 : ((arr[i] || 0) & 255); return out; })")
        publishGlobal "Int8Array" typedArrayCtorBits
        publishGlobal "Uint16Array" typedArrayCtorBits
        publishGlobal "Int16Array" typedArrayCtorBits
        publishGlobal "Uint32Array" typedArrayCtorBits
        publishGlobal "Int32Array" typedArrayCtorBits
        publishGlobal "Float32Array" typedArrayCtorBits
        publishGlobal "Float64Array" typedArrayCtorBits
        publishGlobal "Uint8ClampedArray" typedArrayCtorBits

        let arrayBufferCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "ArrayBuffer" (fun thisBits args ->
                let len =
                    if args.Length > 0 then
                        try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0])) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                    else 0
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "byteLength" (int64 (Js.Value.Tagged.mkSmi len)))
                let bytesBits = createArrayBits ()
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe bytesBits "length" (int64 (Js.Value.Tagged.mkSmi len)))
                for idx = 0 to len - 1 do
                    Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi 0)) |> ignore
                setHiddenNamedPropertyLocal thisBits "arrayBufferBytes" bytesBits
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let arrayBufferProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype arrayBufferCtorBits arrayBufferProtoBits
        publishGlobal "ArrayBuffer" arrayBufferCtorBits
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit arrayBufferCtorBits "isView" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(value) { return !!value && typeof value === 'object' && value.buffer !== undefined && typeof value.byteLength === 'number'; })")

        let dataViewCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "DataView" (fun thisBits args ->
                let bufferBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "buffer" bufferBits)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let dataViewProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype dataViewCtorBits dataViewProtoBits
        publishGlobal "DataView" dataViewCtorBits
        let readDataViewByte thisBits offset =
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "buffer" |> normalize
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                let valueBits = Js.Runtime.Builtins.obj_get_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi offset)) |> normalize
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 valueBits) in if v.IsInt32 then v.ToInt32() &&& 255 else 0 with _ -> 0
            else 0
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dataViewProtoBits "getUint8" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let offset = if args.Length > 0 then try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0])) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0 else 0
            int64 (Js.Value.Tagged.mkSmi (readDataViewByte thisBits offset))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dataViewProtoBits "setUint8" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let offset = if args.Length > 0 then try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0])) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0 else 0
            let value = if args.Length > 1 then try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1])) in if v.IsInt32 then v.ToInt32() else 0 with _ -> 0 else 0
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "buffer" |> normalize
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi offset)) (int64 (Js.Value.Tagged.mkSmi (value &&& 255))) |> ignore
            int64 Js.Value.Tagged.jsUndefined))
        for name in [ "getUint16"; "getUint32"; "getFloat32"; "getFloat64" ] do
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dataViewProtoBits name Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
                Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getNamedProperty dataViewProtoBits "getUint8" |> normalize) thisBits args |> normalize))

        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installBlobAndFileRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let ensureHiddenObjectBitsLocal targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable existing then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable hiddenBits then Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let valueToStringBitsLocal bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let promiseResolveLocal valueBits =
            let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            let resolveBits =
                if isUsable promiseBits then Js.Runtime.NetRuntime.getNamedProperty promiseBits "resolve" |> normalize
                else int64 Js.Value.Tagged.jsUndefined
            if isUsable resolveBits then
                Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| valueBits |] |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let blobCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "Blob" (fun thisBits args ->
                let partsBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                let optionsBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
                let mutable blobData = ""
                if isUsable partsBits then
                    let lenBits = Js.Runtime.NetRuntime.getNamedProperty partsBits "length" |> normalize
                    let len = try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                    for idx = 0 to len - 1 do
                        let partBits = Js.Runtime.Builtins.obj_get_by_val partsBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                        let partBlobBits = getHiddenNamedPropertyLocal partBits "blobData"
                        if isUsable partBlobBits then blobData <- blobData + valueToStringBitsLocal partBlobBits
                        else blobData <- blobData + valueToStringBitsLocal partBits
                setHiddenNamedPropertyLocal thisBits "blobData" (permanentStringBitsLocal blobData)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "size" (int64 (Js.Value.Tagged.mkSmi blobData.Length)))
                let typeBits =
                    if isUsable optionsBits then
                        let bits = Js.Runtime.NetRuntime.getNamedProperty optionsBits "type" |> normalize
                        if isUsable bits then bits else permanentStringBitsLocal ""
                    else permanentStringBitsLocal ""
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "type" typeBits)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let blobProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype blobCtorBits blobProtoBits
        publishGlobal "Blob" blobCtorBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit blobProtoBits "text" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let dataBits = getHiddenNamedPropertyLocal thisBits "blobData"
            let resultBits = if isUsable dataBits then dataBits else permanentStringBitsLocal ""
            promiseResolveLocal resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit blobProtoBits "arrayBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let dataBits = getHiddenNamedPropertyLocal thisBits "blobData"
            let text = if isUsable dataBits then valueToStringBitsLocal dataBits else ""
            let uint8CtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Uint8Array" |> normalize
            let arrBits = Js.Runtime.ObjectDef.invokeMethod jit uint8CtorBits (int64 Js.Value.Tagged.jsUndefined) [| int64 (Js.Value.Tagged.mkSmi text.Length) |] |> normalize
            let bufferBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "buffer" |> normalize
            let bytesBits = getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
            if isUsable bytesBits then
                for idx = 0 to text.Length - 1 do
                    let b = int text[idx] &&& 255
                    Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi b)) |> ignore
                    Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) (int64 (Js.Value.Tagged.mkSmi b)) |> ignore
            promiseResolveLocal bufferBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit blobProtoBits "slice" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let dataBits = getHiddenNamedPropertyLocal thisBits "blobData"
            let text = if isUsable dataBits then valueToStringBitsLocal dataBits else ""
            let start =
                if args.Length > 0 then try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0])) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                else 0
            let finish =
                if args.Length > 1 then try let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[1])) in if v.IsInt32 then max 0 (v.ToInt32()) else text.Length with _ -> text.Length
                else text.Length
            let sliceText = text.Substring(min start text.Length, max 0 (min finish text.Length - min start text.Length))
            let typeBits =
                if args.Length > 2 then normalize args.[2]
                else Js.Runtime.NetRuntime.getNamedProperty thisBits "type" |> normalize
            Js.Runtime.ObjectDef.invokeMethod jit blobCtorBits (int64 Js.Value.Tagged.jsUndefined)
                [| let arrBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                   ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi 1)))
                   Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi 0)) (permanentStringBitsLocal sliceText) |> ignore
                   arrBits
                   let optsBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                   ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optsBits "type" typeBits)
                   optsBits |]
            |> normalize))

        let fileCtorBits, fileProtoBits =
            defineCtorFromSource "File" "(function(parts, name, options) { Blob.call(this, parts, options); this.name = name || ''; this.lastModified = Date.now(); })"
        Js.Compile.BridgeClass.setProto (int32 fileProtoBits) (int32 blobProtoBits)
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fileProtoBits "constructor" fileCtorBits)

        let fileReaderCtorBits, fileReaderProtoBits =
            defineCtorFromSource "FileReader" "(function() { this.readyState = 0; this.result = null; this.error = null; this.onload = null; this.onerror = null; this.onloadend = null; })"
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fileReaderCtorBits "EMPTY" (int64 (Js.Value.Tagged.mkSmi 0)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fileReaderCtorBits "LOADING" (int64 (Js.Value.Tagged.mkSmi 1)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fileReaderCtorBits "DONE" (int64 (Js.Value.Tagged.mkSmi 2)))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit fileReaderProtoBits "readAsText" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(blob) { var self = this; self.readyState = 1; Promise.resolve(blob && typeof blob.text === 'function' ? blob.text() : '').then(function(text) { self.result = text || ''; self.readyState = 2; if (self.onload) self.onload({ target: self }); if (self.onloadend) self.onloadend({ target: self }); }); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit fileReaderProtoBits "readAsDataURL" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(blob) { var self = this; self.readyState = 1; Promise.resolve(blob && typeof blob.text === 'function' ? blob.text() : '').then(function(text) { self.result = 'data:' + ((blob && blob.type) || 'application/octet-stream') + ';base64,' + btoa(text || ''); self.readyState = 2; if (self.onload) self.onload({ target: self }); if (self.onloadend) self.onloadend({ target: self }); }); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit fileReaderProtoBits "readAsArrayBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(blob) { var self = this; self.readyState = 1; Promise.resolve(blob && typeof blob.arrayBuffer === 'function' ? blob.arrayBuffer() : new Uint8Array(0).buffer).then(function(buf) { self.result = buf; self.readyState = 2; if (self.onload) self.onload({ target: self }); if (self.onloadend) self.onloadend({ target: self }); }); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit fileReaderProtoBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { this.readyState = 2; })")

        let urlBits0 = Js.Runtime.NetRuntime.getGlobalProperty "URL" |> normalize
        let urlBits =
            if isUsable urlBits0 then urlBits0
            else
                let objBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                publishGlobal "URL" objBits
                objBits
        let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot urlBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
        if not (isUsable hiddenBits) then
            let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            Js.Runtime.NetRuntime.setHiddenSlot urlBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlBits "createObjectURL" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _thisBits args ->
            let blobBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let hiddenBits = ensureHiddenObjectBitsLocal urlBits
            let blobUrlsBits =
                let bits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits "blobUrls" |> normalize
                if isUsable bits then bits
                else
                    let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "blobUrls" createdBits)
                    createdBits
            let nextId =
                let bits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits "nextBlobId" |> normalize
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 bits) in if v.IsInt32 then max 1 (v.ToInt32()) else 1 with _ -> 1
            let url = sprintf "blob:null/%d" nextId
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "nextBlobId" (int64 (Js.Value.Tagged.mkSmi (nextId + 1))))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe blobUrlsBits url blobBits)
            permanentStringBitsLocal url))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit urlBits "revokeObjectURL" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _thisBits args ->
            let url = if args.Length > 0 then valueToStringBitsLocal (normalize args.[0]) else ""
            let blobUrlsBits =
                let hiddenBits = getHiddenNamedPropertyLocal urlBits "blobUrls"
                if isUsable hiddenBits then hiddenBits else int64 Js.Value.Tagged.jsUndefined
            if isUsable blobUrlsBits then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe blobUrlsBits url (int64 Js.Value.Tagged.jsUndefined))
            int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installMediaSourceRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let eventTargetProtoBits =
            let ctorBits = Js.Runtime.NetRuntime.getGlobalProperty "EventTarget" |> normalize
            if isUsable ctorBits then
                Js.Runtime.NetRuntime.getNamedProperty ctorBits "prototype" |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            if isUsable eventTargetProtoBits then
                Js.Compile.BridgeClass.setProto (int32 protoBits) (int32 eventTargetProtoBits)
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let ensureHiddenObjectBitsLocal targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable existing then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable hiddenBits then Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let arrayCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Array" |> normalize
        let createArrayBits () =
            if isUsable arrayCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit arrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [||] |> normalize
            else int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let invokeMediaHostMethod name args =
            let hostBits = Js.Runtime.NetRuntime.getGlobalProperty "bridgeMediaHost" |> normalize
            if isUsable hostBits then
                let fnBits = Js.Runtime.NetRuntime.getNamedProperty hostBits name |> normalize
                if isUsable fnBits then
                    Js.Runtime.ObjectDef.invokeMethod jit fnBits hostBits args |> normalize
                else int64 Js.Value.Tagged.jsUndefined
            else int64 Js.Value.Tagged.jsUndefined
        let getArrayLength arrayBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrayBits "length" |> normalize
            try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
        let arrayPush arrBits valueBits =
            let len = getArrayLength arrBits
            Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits |> ignore
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let removeFromArray arrBits itemBits =
            let nextBits = createArrayBits ()
            let len = getArrayLength arrBits
            for idx = 0 to len - 1 do
                let entryBits = Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                if entryBits <> itemBits then arrayPush nextBits entryBits
            nextBits
        let mediaSourceCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "MediaSource" (fun thisBits _args ->
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "readyState" (permanentStringBitsLocal "closed"))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "duration" (Js.Compile.Compile.domFloat Double.NaN))
                setHiddenNamedPropertyLocal thisBits "mediaSourceBuffers" (createArrayBits ())
                setHiddenNamedPropertyLocal thisBits "mediaActiveSourceBuffers" (createArrayBits ())
                setHiddenNamedPropertyLocal thisBits "mseId" (int64 (Js.Value.Tagged.mkSmi 0))
                setHiddenNamedPropertyLocal thisBits "isMSE" (int64 Js.Value.Tagged.jsTrue)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let mediaSourceProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        if isUsable eventTargetProtoBits then
            Js.Compile.BridgeClass.setProto (int32 mediaSourceProtoBits) (int32 eventTargetProtoBits)
        setCtorPrototype mediaSourceCtorBits mediaSourceProtoBits
        publishGlobal "MediaSource" mediaSourceCtorBits
        let _sourceBufferCtorBits, sourceBufferProtoBits =
            defineCtorFromSource "SourceBuffer" "(function SourceBuffer() { throw new TypeError('Illegal constructor'); })"
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit mediaSourceCtorBits "isTypeSupported" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(mimeType) { if (!mimeType) return false; var m = ('' + mimeType).toLowerCase(); return m.indexOf('video/mp4') >= 0 || m.indexOf('video/webm') >= 0 || m.indexOf('video/mp2t') >= 0 || m.indexOf('audio/') >= 0; })")
        let defineAccessor targetBits name getterSource =
            let getterBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit getterSource
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            let keyBits = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits)
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits keyBits descBits)
        let defineAccessorBits targetBits name getter =
            let getterBits = Js.Runtime.ObjectDef.defineMethodValue jit (name + "_getter") getter
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            let keyBits = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(name).Bits)
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits keyBits descBits)
        defineAccessorBits mediaSourceProtoBits "sourceBuffers" (fun thisBits _args ->
            let bits = getHiddenNamedPropertyLocal thisBits "mediaSourceBuffers"
            if isUsable bits then bits else createArrayBits ())
        defineAccessorBits mediaSourceProtoBits "activeSourceBuffers" (fun thisBits _args ->
            let bits = getHiddenNamedPropertyLocal thisBits "mediaActiveSourceBuffers"
            if isUsable bits then bits else createArrayBits ())
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mediaSourceProtoBits "addSourceBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let sbBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            Js.Compile.BridgeClass.setProto (int32 sbBits) (int32 sourceBufferProtoBits)
            setHiddenNamedPropertyLocal sbBits "mediaSource" thisBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "updating" (int64 Js.Value.Tagged.jsFalse))
            let bufferedBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe bufferedBits "length" (int64 (Js.Value.Tagged.mkSmi 0)))
            ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit bufferedBits "start" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return 0; })")
            ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit bufferedBits "end" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return 0; })")
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "buffered" bufferedBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "timestampOffset" (int64 (Js.Value.Tagged.mkSmi 0)))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "appendWindowStart" (int64 (Js.Value.Tagged.mkSmi 0)))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "appendWindowEnd" (Js.Compile.Compile.domFloat Double.PositiveInfinity))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe sbBits "mode" (permanentStringBitsLocal "segments"))
            let buffersBits = getHiddenNamedPropertyLocal thisBits "mediaSourceBuffers"
            let activeBits = getHiddenNamedPropertyLocal thisBits "mediaActiveSourceBuffers"
            if isUsable buffersBits then arrayPush buffersBits sbBits
            if isUsable activeBits then arrayPush activeBits sbBits
            sbBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mediaSourceProtoBits "removeSourceBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let sbBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let buffersBits = getHiddenNamedPropertyLocal thisBits "mediaSourceBuffers"
            let activeBits = getHiddenNamedPropertyLocal thisBits "mediaActiveSourceBuffers"
            if isUsable buffersBits then setHiddenNamedPropertyLocal thisBits "mediaSourceBuffers" (removeFromArray buffersBits sbBits)
            if isUsable activeBits then setHiddenNamedPropertyLocal thisBits "mediaActiveSourceBuffers" (removeFromArray activeBits sbBits)
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mediaSourceProtoBits "loadUrl" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let urlBits = if args.Length > 0 then normalize args.[0] else permanentStringBitsLocal ""
            let mseIdBits = getHiddenNamedPropertyLocal thisBits "mseId"
            let mseId = try let v = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            ignore (invokeMediaHostMethod "mseLoadUrl" [| int64 (Js.Value.Tagged.mkSmi mseId); urlBits |])
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mediaSourceProtoBits "endOfStream" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let mseIdBits = getHiddenNamedPropertyLocal thisBits "mseId"
            let mseId = try let v = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            if mseId > 0 then ignore (invokeMediaHostMethod "mseEnd" [| int64 (Js.Value.Tagged.mkSmi mseId) |])
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "readyState" (permanentStringBitsLocal "ended"))
            let eventCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Event" |> normalize
            let evBits = Js.Runtime.ObjectDef.invokeMethod jit eventCtorBits (int64 Js.Value.Tagged.jsUndefined) [| permanentStringBitsLocal "sourceended" |] |> normalize
            let dispatchBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "dispatchEvent" |> normalize
            if isUsable dispatchBits then ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits thisBits [| evBits |])
            int64 Js.Value.Tagged.jsUndefined))

        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit sourceBufferProtoBits "appendBuffer" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let dataBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let updatingBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "updating" |> normalize
            if updatingBits = int64 Js.Value.Tagged.jsTrue then int64 Js.Value.Tagged.jsUndefined
            else
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "updating" (int64 Js.Value.Tagged.jsTrue))
                let sbHiddenMediaSource = getHiddenNamedPropertyLocal thisBits "mediaSource"
                let msHiddenBits = if isUsable sbHiddenMediaSource then getHiddenNamedPropertyLocal sbHiddenMediaSource "mseId" else int64 (Js.Value.Tagged.mkSmi 0)
                let mseId = try let v = Js.Value.Tagged.JsValue.FromBits(int32 msHiddenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                ignore (invokeMediaHostMethod "mseBegin" [| int64 (Js.Value.Tagged.mkSmi mseId) |])
                let pushByte b = ignore (invokeMediaHostMethod "msePush" [| int64 (Js.Value.Tagged.mkSmi (b &&& 255)) |])
                let blobDataBits = getHiddenNamedPropertyLocal dataBits "blobData"
                if isUsable blobDataBits then
                    let text = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 blobDataBits))
                    for idx = 0 to text.Length - 1 do pushByte (int text[idx])
                else
                    let bufferBits = Js.Runtime.NetRuntime.getNamedProperty dataBits "buffer" |> normalize
                    let byteLengthBits = Js.Runtime.NetRuntime.getNamedProperty dataBits "byteLength" |> normalize
                    let byteLength =
                        try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteLengthBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                    let byteOffsetBits = Js.Runtime.NetRuntime.getNamedProperty dataBits "byteOffset" |> normalize
                    let byteOffset =
                        try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteOffsetBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                    let bytesBits =
                        if isUsable bufferBits then getHiddenNamedPropertyLocal bufferBits "arrayBufferBytes"
                        else getHiddenNamedPropertyLocal dataBits "arrayBufferBytes"
                    if isUsable bytesBits then
                        let maxLen = if byteLength > 0 then byteLength else getArrayLength bytesBits
                        for idx = 0 to maxLen - 1 do
                            let valueBits = Js.Runtime.Builtins.obj_get_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi (byteOffset + idx))) |> normalize
                            let value = try let v = Js.Value.Tagged.JsValue.FromBits(int32 valueBits) in if v.IsInt32 then v.ToInt32() else 0 with _ -> 0
                            pushByte value
                ignore (invokeMediaHostMethod "mseFlush" [||])
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "updating" (int64 Js.Value.Tagged.jsFalse))
                let eventCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Event" |> normalize
                let evBits = Js.Runtime.ObjectDef.invokeMethod jit eventCtorBits (int64 Js.Value.Tagged.jsUndefined) [| permanentStringBitsLocal "updateend" |] |> normalize
                let dispatchBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "dispatchEvent" |> normalize
                if isUsable dispatchBits then ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits thisBits [| evBits |])
                int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit sourceBufferProtoBits "remove" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(_start, _end) {})")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit sourceBufferProtoBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { this.updating = false; })")
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installFormDataRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let ensureHiddenObjectBitsLocal targetBits =
            let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable existing then existing
            else
                let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                created
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable hiddenBits then Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let valueToStringBitsLocal bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let arrayCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Array" |> normalize
        let createArrayBits () =
            if isUsable arrayCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit arrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [||] |> normalize
            else int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let arrayLength arrBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
            try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
        let arrayPush arrBits valueBits =
            let len = arrayLength arrBits
            Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits |> ignore
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let arrayClone arrBits =
            let clonedBits = createArrayBits ()
            let len = arrayLength arrBits
            for idx = 0 to len - 1 do
                let valueBits = Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                arrayPush clonedBits valueBits
            clonedBits
        let pairBits name value =
            let bits = createArrayBits ()
            arrayPush bits (permanentStringBitsLocal name)
            arrayPush bits (permanentStringBitsLocal value)
            bits
        let formDataCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "FormData" (fun thisBits args ->
                let entriesBits = createArrayBits ()
                setHiddenNamedPropertyLocal thisBits "formDataEntries" entriesBits
                if args.Length > 0 then
                    let formBits = normalize args.[0]
                    if isUsable formBits then
                        let elementsBits = Js.Runtime.NetRuntime.getNamedProperty formBits "elements" |> normalize
                        if isUsable elementsBits then
                            let len = arrayLength elementsBits
                            for idx = 0 to len - 1 do
                                let elBits = Js.Runtime.Builtins.obj_get_by_val elementsBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                                if isUsable elBits then
                                    let nameBits = Js.Runtime.NetRuntime.getNamedProperty elBits "name" |> normalize
                                    let name = if isUsable nameBits then valueToStringBitsLocal nameBits else ""
                                    if name <> "" then
                                        let tagBits = Js.Runtime.NetRuntime.getNamedProperty elBits "tagName" |> normalize
                                        let tag = if isUsable tagBits then valueToStringBitsLocal tagBits |> fun s -> s.ToLowerInvariant() else ""
                                        let typeBits = Js.Runtime.NetRuntime.getNamedProperty elBits "type" |> normalize
                                        let inputType = if isUsable typeBits then valueToStringBitsLocal typeBits |> fun s -> s.ToLowerInvariant() else ""
                                        if tag = "input" && (inputType = "checkbox" || inputType = "radio") then
                                            if Js.Runtime.NetRuntime.getNamedProperty elBits "checked" |> normalize = int64 Js.Value.Tagged.jsTrue then
                                                let valueBits = Js.Runtime.NetRuntime.getNamedProperty elBits "value" |> normalize
                                                let value = if isUsable valueBits then valueToStringBitsLocal valueBits else "on"
                                                arrayPush entriesBits (pairBits name value)
                                        else
                                            let valueBits = Js.Runtime.NetRuntime.getNamedProperty elBits "value" |> normalize
                                            let value = if isUsable valueBits then valueToStringBitsLocal valueBits else ""
                                            arrayPush entriesBits (pairBits name value)
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let formDataProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype formDataCtorBits formDataProtoBits
        publishGlobal "FormData" formDataCtorBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "append" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let value = if args.Length > 1 then valueToStringBitsLocal args.[1] else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable entriesBits then arrayPush entriesBits (pairBits name value)
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "delete" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            let nextBits = createArrayBits ()
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    if valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize) <> name then
                        arrayPush nextBits pair
            setHiddenNamedPropertyLocal thisBits "formDataEntries" nextBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "get" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            let mutable result = int64 Js.Value.Tagged.jsNull
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                let mutable idx = 0
                while idx < len && result = int64 Js.Value.Tagged.jsNull do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    if valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize) = name then
                        result <- Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 1)) |> normalize
                    idx <- idx + 1
            result))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "getAll" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    if valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize) = name then
                        arrayPush resultBits (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 1)) |> normalize)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "has" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let name = if args.Length > 0 then valueToStringBitsLocal args.[0] else ""
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            let mutable found = false
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                let mutable idx = 0
                while idx < len && not found do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    found <- valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize) = name
                    idx <- idx + 1
            if found then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "set" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            ignore (Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getNamedProperty formDataProtoBits "delete" |> normalize) thisBits [| if args.Length > 0 then normalize args.[0] else permanentStringBitsLocal "" |])
            ignore (Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getNamedProperty formDataProtoBits "append" |> normalize) thisBits args)
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "entries" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable entriesBits then arrayClone entriesBits else createArrayBits ()))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "keys" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    arrayPush resultBits (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "values" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let resultBits = createArrayBits ()
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable entriesBits then
                let len = arrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    arrayPush resultBits (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 1)) |> normalize)
            resultBits))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "forEach" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let cbBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            if isUsable cbBits && isUsable entriesBits then
                let len = arrayLength entriesBits
                for idx = 0 to len - 1 do
                    let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    let valueBits = Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 1)) |> normalize
                    let nameBits = Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit cbBits (int64 Js.Value.Tagged.jsUndefined) [| valueBits; nameBits; thisBits |])
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit formDataProtoBits "toString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let entriesBits = getHiddenNamedPropertyLocal thisBits "formDataEntries"
            let parts =
                if isUsable entriesBits then
                    let len = arrayLength entriesBits
                    [ for idx in 0 .. len - 1 do
                        let pair = Js.Runtime.Builtins.obj_get_by_val entriesBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                        let k = valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 0)) |> normalize)
                        let v = valueToStringBitsLocal (Js.Runtime.Builtins.obj_get_by_val pair (int64 (Js.Value.Tagged.mkSmi 1)) |> normalize)
                        yield Uri.EscapeDataString(k) + "=" + Uri.EscapeDataString(v) ]
                else []
            permanentStringBitsLocal (String.concat "&" parts)))
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installDateAndPerformanceRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let domFloat = Js.Compile.Compile.domFloat
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let ensureHiddenObjectBits targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable existing then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedProperty targetBits name =
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable hiddenBits then
                Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedProperty targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBits targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let getDateValue thisBits =
            let bits = getHiddenNamedProperty thisBits "dateMs"
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 bits)
            if jv.IsSmi then int64 (jv.ToSmi())
            elif jv.IsInt32 then int64 (jv.ToInt32())
            else 0L
        let setDateValue thisBits (value: int64) =
            let bits = domFloat (float value)
            setHiddenNamedProperty thisBits "dateMs" bits
            bits
        let localParts (ms: int64) : int[] =
            let dto = System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime()
            [| dto.Year; dto.Month - 1; dto.Day; dto.Hour; dto.Minute; dto.Second; dto.Millisecond; int dto.DayOfWeek; int (-dto.Offset.TotalMinutes) |]
        let utcParts (ms: int64) : int[] =
            let dto = System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToUniversalTime()
            [| dto.Year; dto.Month - 1; dto.Day; dto.Hour; dto.Minute; dto.Second; dto.Millisecond; int dto.DayOfWeek |]
        let partAt (getter: int64 -> int[]) idx thisBits _ =
            int64 (Js.Value.Tagged.mkSmi ((getter (getDateValue thisBits)).[idx]))
        let dateString ms =
            System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("ddd MMM dd yyyy HH:mm:ss 'GMT'zzz", System.Globalization.CultureInfo.InvariantCulture)
        let dateUtcString ms =
            System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToUniversalTime().ToString("r", System.Globalization.CultureInfo.InvariantCulture)
        let dateIsoString ms =
            System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)
        let makeLocalDate (parts: int[]) =
            let y = parts.[0]
            let m = parts.[1]
            let d = parts.[2]
            let h = parts.[3]
            let mi = parts.[4]
            let s = parts.[5]
            let ms = parts.[6]
            let dt = System.DateTime(y, m + 1, d, h, mi, s, ms, System.DateTimeKind.Local)
            System.DateTimeOffset(dt).ToUnixTimeMilliseconds()
        let stringValue bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let floatValue bits =
            let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits))
            if v.IsSmi then float (v.ToSmi())
            elif v.IsInt32 then float (v.ToInt32())
            else System.Double.NaN
        let intArgOr defaultValue (args: int64 array) idx =
            if idx < args.Length then int (floatValue args.[idx]) else defaultValue
        let parseMillis (text: string) =
            match System.DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind) with
            | true, dto -> dto.ToUnixTimeMilliseconds()
            | _ ->
                match System.DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.AssumeLocal) with
                | true, dto -> dto.ToUnixTimeMilliseconds()
                | _ -> 0L
        let dateCtorBits, dateProtoBits =
            defineCtorFromSource "Date" "(function Date() { return this; })"
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getTime" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> domFloat (float (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "valueOf" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> domFloat (float (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getFullYear" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 0))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getMonth" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 1))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getDate" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 2))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getHours" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 3))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getMinutes" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 4))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getSeconds" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 5))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getMilliseconds" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 6))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getDay" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 7))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getTimezoneOffset" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt localParts 8))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCFullYear" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 0))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCMonth" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 1))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCDate" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 2))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCHours" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 3))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCMinutes" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 4))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCSeconds" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 5))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCMilliseconds" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 6))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "getUTCDay" Js.Runtime.ObjectDef.PropertyFlags.method_ (partAt utcParts 7))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "toISOString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> permanentStringBits (dateIsoString (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "toUTCString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> permanentStringBits (dateUtcString (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "toGMTString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> permanentStringBits (dateUtcString (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "toString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ -> permanentStringBits (dateString (getDateValue thisBits))))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toDateString" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { var s = this.toString(); return s.slice(0, 15); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toTimeString" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { var s = this.toString(); return s.slice(16); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toJSON" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return this.toISOString(); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toLocaleDateString" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return this.getFullYear() + '/' + (this.getMonth() + 1) + '/' + this.getDate(); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toLocaleTimeString" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return this.getHours() + ':' + (this.getMinutes() < 10 ? '0' : '') + this.getMinutes() + ':' + (this.getSeconds() < 10 ? '0' : '') + this.getSeconds(); })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit dateProtoBits "toLocaleString" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function() { return this.toLocaleDateString() + ' ' + this.toLocaleTimeString(); })")
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits "setTime" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let value = if args.Length > 0 then int64 (floatValue args.[0]) else 0L
            setDateValue thisBits value))
        let installSetter name index =
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateProtoBits name Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
                let parts: int[] = localParts (getDateValue thisBits)
                parts.[index] <- intArgOr parts.[index] args 0
                setDateValue thisBits (makeLocalDate parts)))
        installSetter "setFullYear" 0
        installSetter "setMonth" 1
        installSetter "setDate" 2
        installSetter "setHours" 3
        installSetter "setMinutes" 4
        installSetter "setSeconds" 5
        installSetter "setMilliseconds" 6
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateCtorBits "now" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
            domFloat (float (System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateCtorBits "parse" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let text = if args.Length > 0 then stringValue args.[0] else ""
            domFloat (float (parseMillis text))))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit dateCtorBits "UTC" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let y = intArgOr 0 args 0
            let m = intArgOr 0 args 1
            let d = intArgOr 1 args 2
            let h = intArgOr 0 args 3
            let mi = intArgOr 0 args 4
            let s = intArgOr 0 args 5
            let ms = intArgOr 0 args 6
            let dt = System.DateTime(y, m + 1, d, h, mi, s, ms, System.DateTimeKind.Utc)
            domFloat (float (System.DateTimeOffset(dt).ToUnixTimeMilliseconds()))))
        let navStart = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        let performanceBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let timingBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit performanceBits "now" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
            domFloat (float (System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - navStart))))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe timingBits "navigationStart" (domFloat (float navStart)))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe performanceBits "timing" timingBits)
        publishGlobal "performance" performanceBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installWindowPlatformRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let getGlobalBits name = Js.Runtime.NetRuntime.getGlobalProperty name |> normalize
        let getNamedProperty targetBits name = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalize
        let setNamedProperty targetBits name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe targetBits name valueBits)
        let toIntOr defaultValue bits =
            let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits))
            if v.IsSmi then v.ToSmi()
            elif v.IsInt32 then v.ToInt32()
            else defaultValue
        let toFloatOr defaultValue bits =
            let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits))
            if v.IsSmi then float (v.ToSmi())
            elif v.IsInt32 then float (v.ToInt32())
            else defaultValue
        let isFunctionBits bits =
            try Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)).IsFunction
            with _ -> false
        let defineAccessor targetBits name getterBits =
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits (permanentStringBits name) descBits)
        let scheduleTimer callbackBits delay isInterval isRaf isIdle =
            if not (isFunctionBits callbackBits) then
                int64 (Js.Value.Tagged.mkSmi 0)
            else
                let nextId =
                    if timerEntries.Count = 0 && timerCallbacks.Count = 0 then 1
                    else
                        seq {
                            for kv in timerEntries do yield kv.Key
                            for kv in timerCallbacks do yield kv.Key
                        }
                        |> Seq.fold max 0
                        |> fun v -> v + 1
                timerCallbacks.[nextId] <- callbackBits
                if isRaf then timerRafIds.Add(nextId) |> ignore else timerRafIds.Remove(nextId) |> ignore
                if isIdle then timerIdleIds.Add(nextId) |> ignore else timerIdleIds.Remove(nextId) |> ignore
                timerEntries.[nextId] <- { Expiry = System.DateTime.UtcNow.AddMilliseconds(delay); IsInterval = isInterval; DelayMs = int delay }
                int64 (Js.Value.Tagged.mkSmi nextId)
        let clearTimer id =
            timerEntries.Remove(id) |> ignore
            timerCallbacks.Remove(id) |> ignore
            timerRafIds.Remove(id) |> ignore
            timerIdleIds.Remove(id) |> ignore
        if isUsable winBits then
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "setTimeout" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let callbackBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                let delay = if args.Length > 1 then max 0.0 (toFloatOr 0.0 args.[1]) else 0.0
                scheduleTimer callbackBits delay false false false))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "clearTimeout" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let id = if args.Length > 0 then toIntOr 0 args.[0] else 0
                clearTimer id
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "setInterval" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let callbackBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                let delay = if args.Length > 1 then max 0.0 (toFloatOr 0.0 args.[1]) else 0.0
                scheduleTimer callbackBits delay true false false))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "clearInterval" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let id = if args.Length > 0 then toIntOr 0 args.[0] else 0
                clearTimer id
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "requestAnimationFrame" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let callbackBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                scheduleTimer callbackBits 0.0 false true false))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "cancelAnimationFrame" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let id = if args.Length > 0 then toIntOr 0 args.[0] else 0
                clearTimer id
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "requestIdleCallback" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let callbackBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                scheduleTimer callbackBits 0.0 false false true))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "cancelIdleCallback" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let id = if args.Length > 0 then toIntOr 0 args.[0] else 0
                clearTimer id
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "scrollTo" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let x, y =
                    if args.Length > 0 then
                        let firstBits = normalize args.[0]
                        let leftBits = getNamedProperty firstBits "left"
                        let topBits = getNamedProperty firstBits "top"
                        if leftBits <> int64 Js.Value.Tagged.jsUndefined || topBits <> int64 Js.Value.Tagged.jsUndefined then
                            toFloatOr 0.0 leftBits, toFloatOr 0.0 topBits
                        else
                            let x = toFloatOr 0.0 firstBits
                            let y = if args.Length > 1 then toFloatOr 0.0 args.[1] else 0.0
                            x, y
                    else 0.0, 0.0
                match scrollToCallback with
                | Some cb -> cb x y
                | None -> ()
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit winBits "scrollBy" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                let x, y =
                    if args.Length > 0 then
                        let firstBits = normalize args.[0]
                        let leftBits = getNamedProperty firstBits "left"
                        let topBits = getNamedProperty firstBits "top"
                        if leftBits <> int64 Js.Value.Tagged.jsUndefined || topBits <> int64 Js.Value.Tagged.jsUndefined then
                            toFloatOr 0.0 leftBits, toFloatOr 0.0 topBits
                        else
                            let x = toFloatOr 0.0 firstBits
                            let y = if args.Length > 1 then toFloatOr 0.0 args.[1] else 0.0
                            x, y
                    else 0.0, 0.0
                match scrollByCallback with
                | Some cb -> cb x y
                | None -> ()
                int64 Js.Value.Tagged.jsUndefined))
            setNamedProperty winBits "scroll" (getNamedProperty winBits "scrollTo")
            let viewportGetter width =
                Js.Runtime.ObjectDef.defineMethodValue jit (if width then "window.innerWidth" else "window.innerHeight") (fun _ _ ->
                    let value =
                        if width then
                            match getViewportWidthCallback with Some cb -> cb() | None -> 1280
                        else
                            match getViewportHeightCallback with Some cb -> cb() | None -> 800
                    int64 (Js.Value.Tagged.mkSmi value))
            defineAccessor winBits "innerWidth" (viewportGetter true)
            defineAccessor winBits "innerHeight" (viewportGetter false)
            defineAccessor winBits "outerWidth" (viewportGetter true)
            defineAccessor winBits "outerHeight" (viewportGetter false)
            let locationBits = getNamedProperty winBits "location"
            if isUsable locationBits then
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit locationBits "toString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _ ->
                    getNamedProperty thisBits "href"))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit locationBits "assign" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                    if args.Length > 0 then
                        match navigateCallback with
                        | Some cb -> cb (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0]))))
                        | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit locationBits "replace" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                    if args.Length > 0 then
                        match navigateCallback with
                        | Some cb -> cb (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0]))))
                        | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit locationBits "reload" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
                    match reloadCallback with
                    | Some cb -> cb ()
                    | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
            let historyBits = getNamedProperty winBits "history"
            if isUsable historyBits then
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit historyBits "pushState" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                    if args.Length > 2 then
                        match pushStateCallback with
                        | Some cb -> cb (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[2]))))
                        | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit historyBits "replaceState" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                    if args.Length > 2 then
                        match replaceStateCallback with
                        | Some cb -> cb (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[2]))))
                        | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit historyBits "back" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
                    match goBackCallback with Some cb -> cb () | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit historyBits "forward" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ _ ->
                    match goForwardCallback with Some cb -> cb () | None -> ()
                    int64 Js.Value.Tagged.jsUndefined))
                ignore (Js.Runtime.ObjectDef.defineMethodProperty jit historyBits "go" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
                    let delta = if args.Length > 0 then toIntOr 0 args.[0] else 0
                    match delta with
                    | -1 -> match goBackCallback with Some cb -> cb () | None -> ()
                    | 1 -> match goForwardCallback with Some cb -> cb () | None -> ()
                    | 0 -> match reloadCallback with Some cb -> cb () | None -> ()
                    | _ -> ()
                    int64 Js.Value.Tagged.jsUndefined))
            Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installStorageRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) (storage: Storage.StorageEngine.StorageEngine) (origin: string) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalize
        let setNamed target name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe target name valueBits)
        let getNamed target name = Js.Runtime.NetRuntime.getNamedProperty target name |> normalize
        let publishWindowAndGlobal name bits =
            Js.Runtime.NetRuntime.setGlobal name bits
            Js.Runtime.NetRuntime.setGlobalProperty name bits
            if isUsable winBits then setNamed winBits name bits
        let makeMethod name f = Js.Runtime.ObjectDef.defineMethodValue jit name f
        let defineAccessor targetBits name getterBits =
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits (permanentStringBits name) descBits)
        let argString (args: int64 array) index =
            if index < args.Length then
                Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[index])))
            else ""
        let argIndex (args: int64 array) index =
            if index < args.Length then
                let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[index]))
                if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0
            else 0
        let makeStorageObject
            (prefix: string)
            (getItem: string -> string option)
            (setItem: string -> string -> unit)
            (removeItem: string -> unit)
            (clearAll: unit -> unit)
            (getKeys: unit -> string array)
            (getLength: unit -> int) =
            let objBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            let getItemBits =
                makeMethod (prefix + ".getItem") (fun _ args ->
                    match getItem (argString args 0) with
                    | Some value -> permanentStringBits value
                    | None -> int64 Js.Value.Tagged.jsNull)
            let setItemBits =
                makeMethod (prefix + ".setItem") (fun _ args ->
                    setItem (argString args 0) (argString args 1)
                    int64 Js.Value.Tagged.jsUndefined)
            let removeItemBits =
                makeMethod (prefix + ".removeItem") (fun _ args ->
                    removeItem (argString args 0)
                    int64 Js.Value.Tagged.jsUndefined)
            let clearBits =
                makeMethod (prefix + ".clear") (fun _ _ ->
                    clearAll ()
                    int64 Js.Value.Tagged.jsUndefined)
            let keyBits =
                makeMethod (prefix + ".key") (fun _ args ->
                    let keys = getKeys ()
                    let idx = argIndex args 0
                    if idx >= 0 && idx < keys.Length then permanentStringBits keys[idx]
                    else int64 Js.Value.Tagged.jsNull)
            let lengthGetterBits =
                makeMethod (prefix + ".length$get") (fun _ _ ->
                    int64 (Js.Value.Tagged.mkSmi (getLength ())))
            setNamed objBits "getItem" getItemBits
            setNamed objBits "setItem" setItemBits
            setNamed objBits "removeItem" removeItemBits
            setNamed objBits "clear" clearBits
            setNamed objBits "key" keyBits
            defineAccessor objBits "length" lengthGetterBits
            objBits
        let localStorageBits =
            makeStorageObject
                "localStorage"
                (fun key -> Storage.WebStorage.localGet (Storage.StorageEngine.getLocalStorage storage origin) key)
                (fun key value ->
                    let store = Storage.StorageEngine.getLocalStorage storage origin
                    let updated = Storage.WebStorage.localSet store key value
                    Storage.StorageEngine.setLocalStorage storage origin updated)
                (fun key ->
                    let store = Storage.StorageEngine.getLocalStorage storage origin
                    let updated = Storage.WebStorage.localRemove store key
                    Storage.StorageEngine.setLocalStorage storage origin updated)
                (fun () ->
                    let store = Storage.StorageEngine.getLocalStorage storage origin
                    let updated = Storage.WebStorage.localClear store
                    Storage.StorageEngine.setLocalStorage storage origin updated)
                (fun () -> Storage.WebStorage.localKeys (Storage.StorageEngine.getLocalStorage storage origin) |> List.toArray)
                (fun () -> Storage.WebStorage.localLength (Storage.StorageEngine.getLocalStorage storage origin))
        let sessionStorageBits =
            makeStorageObject
                "sessionStorage"
                (fun key -> match sessionStore.TryGetValue(key) with | true, value -> Some value | _ -> None)
                (fun key value -> sessionStore[key] <- value)
                (fun key -> sessionStore.Remove(key) |> ignore)
                (fun () -> sessionStore.Clear())
                (fun () -> sessionStore.Keys |> Seq.toArray)
                (fun () -> sessionStore.Count)
        publishWindowAndGlobal "localStorage" localStorageBits
        publishWindowAndGlobal "sessionStorage" sessionStorageBits
        if isUsable docBits then
            let cookieGetterBits =
                makeMethod "document.cookie$get" (fun _ _ ->
                    try
                        let jar = Storage.StorageEngine.getCookieJar storage
                        let secure = origin.StartsWith("https://")
                        let cookies = Storage.WebStorage.getCookies jar origin secure false
                        permanentStringBits (Storage.WebStorage.formatCookieHeader cookies)
                    with _ -> permanentStringBits "")
            let cookieSetterBits =
                makeMethod "document.cookie$set" (fun _ args ->
                    try
                        let s = argString args 0
                        let uri = try Some (System.Uri(origin)) with _ -> None
                        match uri with
                        | Some uri ->
                            let domain = uri.Host
                            let path = uri.AbsolutePath
                            match Storage.WebStorage.parseSetCookie s domain path with
                            | Some cookie when not cookie.HttpOnly ->
                                let jar = Storage.StorageEngine.getCookieJar storage
                                let updated = Storage.WebStorage.setCookie jar cookie
                                Storage.StorageEngine.setCookieJar storage updated
                                Browser.NetworkService.setCookieJar updated
                            | _ -> ()
                        | None -> ()
                    with _ -> ()
                    int64 Js.Value.Tagged.jsUndefined)
            let descBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = cookieGetterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "set"; Value = cookieSetterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect docBits (permanentStringBits "cookie") descBits)
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installUtilityRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalize
        let getNamed target name = Js.Runtime.NetRuntime.getNamedProperty target name |> normalize
        let setNamed target name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe target name valueBits)
        let isFunctionBits bits =
            try Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)).IsFunction
            with _ -> false
        let invokeGlobal name args =
            let fnBits = Js.Runtime.NetRuntime.getGlobalProperty name |> normalize
            if isFunctionBits fnBits then
                Js.Runtime.ObjectDef.invokeMethod jit fnBits (int64 Js.Value.Tagged.jsUndefined) args |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let directBuiltin1 builtinName =
            int64
                (Js.Compile.BridgeClass.createFunction
                    (Js.Compile.Compile.compileJsBuiltinAdapter1
                        jit
                        (Js.Runtime.BuiltinRegistry.getAddress builtinName)))
        let publishWindowAndGlobal name bits =
            Js.Runtime.NetRuntime.setGlobal name bits
            Js.Runtime.NetRuntime.setGlobalProperty name bits
            if isUsable winBits then setNamed winBits name bits
        let createArrayBits () = Js.Runtime.ObjectDef.arrayValue [||] |> normalize
        let arrayPush arrBits valueBits =
            let lenBits = getNamed arrBits "length"
            let len =
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0
                with _ -> 0
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits (string len) valueBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let makeNoArgMethod name f =
            Js.Runtime.ObjectDef.defineMethodValue jit name (fun _ _ -> f())
        let makeMethod name f =
            Js.Runtime.ObjectDef.defineMethodValue jit name f
        let bridgeMediaHostBits =
            let objBits = int64 (Js.Compile.BridgeClass.createObject 16) |> normalize
            let wrap0 g = makeMethod ("bridgeMediaHost." + g) (fun _ _ -> invokeGlobal ("$" + g) [||])
            let wrap1 g = makeMethod ("bridgeMediaHost." + g) (fun _ args -> invokeGlobal ("$" + g) [| if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined |])
            let wrap2 g = makeMethod ("bridgeMediaHost." + g) (fun _ args -> invokeGlobal ("$" + g) [| if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined; if args.Length > 1 then normalize args[1] else int64 Js.Value.Tagged.jsUndefined |])
            setNamed objBits "open" (wrap2 "bc_vid_open")
            setNamed objBits "play" (wrap1 "bc_vid_play")
            setNamed objBits "pause" (wrap1 "bc_vid_pause")
            setNamed objBits "getCurrentTime" (wrap1 "bc_vid_getCurrentTime")
            setNamed objBits "getDuration" (wrap1 "bc_vid_getDuration")
            setNamed objBits "getReadyState" (wrap1 "bc_vid_getReadyState")
            setNamed objBits "getPaused" (wrap1 "bc_vid_getPaused")
            setNamed objBits "getVideoWidth" (wrap1 "bc_vid_getVideoWidth")
            setNamed objBits "getVideoHeight" (wrap1 "bc_vid_getVideoHeight")
            setNamed objBits "mseOpen" (wrap1 "bc_mse_open")
            setNamed objBits "mseLoadUrl" (wrap2 "bc_mse_load_url")
            setNamed objBits "mseEnd" (wrap1 "bc_mse_end")
            setNamed objBits "mseBegin" (wrap1 "bc_mse_begin")
            setNamed objBits "msePush" (wrap1 "bc_mse_push")
            setNamed objBits "mseFlush" (wrap0 "bc_mse_flush")
            objBits
        publishWindowAndGlobal "bridgeMediaHost" bridgeMediaHostBits
        let alertBits = makeMethod "window.alert" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        let confirmBits = makeMethod "window.confirm" (fun _ _ -> int64 Js.Value.Tagged.jsTrue)
        let promptBits = makeMethod "window.prompt" (fun _ _ -> int64 Js.Value.Tagged.jsNull)
        setNamed winBits "alert" alertBits
        setNamed winBits "confirm" confirmBits
        setNamed winBits "prompt" promptBits
        let getSelectionBits =
            makeMethod "window.getSelection" (fun _ _ ->
                if isUsable docBits then
                    let fnBits = getNamed docBits "getSelection"
                    if isFunctionBits fnBits then
                        Js.Runtime.ObjectDef.invokeMethod jit fnBits docBits [||] |> normalize
                    else int64 Js.Value.Tagged.jsNull
                else int64 Js.Value.Tagged.jsNull)
        let openBits = makeMethod "window.open" (fun _ _ -> int64 Js.Value.Tagged.jsNull)
        let closeBits = makeMethod "window.close" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        let printBits = makeMethod "window.print" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        let focusBits = makeMethod "window.focus" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        let blurBits = makeMethod "window.blur" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        let stopBits = makeMethod "window.stop" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)
        setNamed winBits "getSelection" getSelectionBits
        setNamed winBits "open" openBits
        setNamed winBits "close" closeBits
        setNamed winBits "print" printBits
        setNamed winBits "focus" focusBits
        setNamed winBits "blur" blurBits
        setNamed winBits "stop" stopBits
        let atobBits =
            makeMethod "window.atob" (fun _ args ->
                let input =
                    if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[0])))
                    else ""
                try
                    let bytes = System.Convert.FromBase64String(input)
                    permanentStringBits (System.Text.Encoding.Latin1.GetString(bytes))
                with _ -> permanentStringBits "")
        let btoaBits =
            makeMethod "window.btoa" (fun _ args ->
                let input =
                    if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[0])))
                    else ""
                try
                    permanentStringBits (System.Convert.ToBase64String(System.Text.Encoding.Latin1.GetBytes(input)))
                with _ -> permanentStringBits "")
        setNamed winBits "atob" atobBits
        setNamed winBits "btoa" btoaBits
        publishWindowAndGlobal "atob" atobBits
        publishWindowAndGlobal "btoa" btoaBits
        let structuredCloneBits =
            makeMethod "window.structuredClone" (fun _ args ->
                if args.Length = 0 then int64 Js.Value.Tagged.jsUndefined
                else
                    let bits = normalize args[0]
                    int64 (storedValueToJit (jitToStoredValue (int32 bits))))
        setNamed winBits "structuredClone" structuredCloneBits
        publishWindowAndGlobal "structuredClone" structuredCloneBits
        let microtaskEnqueueBits = directBuiltin1 "microtask_enqueue"
        let queueMicrotaskBits =
            makeMethod "window.queueMicrotask" (fun _ args ->
                let cbBits = if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined
                if not (isFunctionBits cbBits) then int64 Js.Value.Tagged.jsUndefined
                else
                    if isFunctionBits microtaskEnqueueBits then
                        ignore (Js.Runtime.ObjectDef.invokeMethod jit microtaskEnqueueBits (int64 Js.Value.Tagged.jsUndefined) [| cbBits |])
                    else
                        ignore (Js.Runtime.ObjectDef.invokeMethod jit cbBits (int64 Js.Value.Tagged.jsUndefined) [||])
                    int64 Js.Value.Tagged.jsUndefined)
        setNamed winBits "queueMicrotask" queueMicrotaskBits
        publishWindowAndGlobal "queueMicrotask" queueMicrotaskBits
        let cssPropertyPairs =
            [|
                "color", "color"
                "backgroundColor", "background-color"
                "fontSize", "font-size"
                "fontFamily", "font-family"
                "fontWeight", "font-weight"
                "fontStyle", "font-style"
                "display", "display"
                "width", "width"
                "height", "height"
                "position", "position"
                "overflowX", "overflow-x"
                "overflowY", "overflow-y"
                "opacity", "opacity"
                "marginTop", "margin-top"
                "marginRight", "margin-right"
                "marginBottom", "margin-bottom"
                "marginLeft", "margin-left"
                "paddingTop", "padding-top"
                "paddingRight", "padding-right"
                "paddingBottom", "padding-bottom"
                "paddingLeft", "padding-left"
                "zIndex", "z-index"
                "visibility", "visibility"
                "lineHeight", "line-height"
                "textAlign", "text-align"
            |]
        let getComputedStyleBits =
            makeMethod "window.getComputedStyle" (fun _ args ->
                let elBits = if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined
                let emptyResultBits () =
                    let objBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    let getPropertyValueBits =
                        makeMethod "CSSStyleDeclaration.getPropertyValue" (fun _ _ -> permanentStringBits "")
                    let itemBits =
                        makeMethod "CSSStyleDeclaration.item" (fun _ _ -> permanentStringBits "")
                    setNamed objBits "getPropertyValue" getPropertyValueBits
                    setNamed objBits "item" itemBits
                    setNamed objBits "length" (int64 (Js.Value.Tagged.mkSmi 0))
                    objBits
                let handle =
                    if isUsable elBits then
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot elBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle |> normalize
                        try
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 hidden)
                            if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0
                        with _ -> 0
                    else 0
                match currentHandleTable with
                | Some ht ->
                    match ht.TryGetNode(handle) with
                    | Some node ->
                        if handle <> lastComputedHandle then
                            lastComputedHandle <- handle
                            lastComputedMap <- computeNodeStyle node
                        let propMap =
                            cssPropertyPairs
                            |> Array.map (fun (_, css) ->
                                let value =
                                    match Map.tryFind css lastComputedMap with
                                    | Some v -> Browser.StyleService.valueToString v
                                    | None -> ""
                                css, value)
                            |> Map.ofArray
                        let resultBits = int64 (Js.Compile.BridgeClass.createObject 16) |> normalize
                        let getPropertyValueBits =
                            makeMethod "CSSStyleDeclaration.getPropertyValue" (fun _ getterArgs ->
                                let name =
                                    if getterArgs.Length > 0 then
                                        Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize getterArgs[0])))
                                    else ""
                                permanentStringBits (propMap |> Map.tryFind name |> Option.defaultValue ""))
                        let itemBits =
                            makeMethod "CSSStyleDeclaration.item" (fun _ itemArgs ->
                                let idx =
                                    if itemArgs.Length > 0 then
                                        let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize itemArgs[0]))
                                        if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else -1
                                    else -1
                                if idx >= 0 && idx < cssPropertyPairs.Length then permanentStringBits (snd cssPropertyPairs[idx])
                                else permanentStringBits "")
                        setNamed resultBits "getPropertyValue" getPropertyValueBits
                        setNamed resultBits "item" itemBits
                        setNamed resultBits "length" (int64 (Js.Value.Tagged.mkSmi cssPropertyPairs.Length))
                        for camel, css in cssPropertyPairs do
                            let valueBits = permanentStringBits (propMap |> Map.tryFind css |> Option.defaultValue "")
                            setNamed resultBits css valueBits
                            setNamed resultBits camel valueBits
                        resultBits
                    | None -> emptyResultBits ()
                | None -> emptyResultBits ())
        setNamed winBits "getComputedStyle" getComputedStyleBits
        let cryptoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let getRandomValuesBits =
            makeMethod "crypto.getRandomValues" (fun _ args ->
                let arrBits = if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined
                if not (isUsable arrBits) then arrBits else
                let lenBits = getNamed arrBits "length"
                let len =
                    try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else 0
                    with _ -> 0
                let buf = Array.zeroCreate<byte> len
                System.Security.Cryptography.RandomNumberGenerator.Fill(buf)
                let bufferBits = getNamed arrBits "buffer"
                let byteOffsetBits = getNamed arrBits "byteOffset"
                let byteOffset =
                    try let v = Js.Value.Tagged.JsValue.FromBits(int32 byteOffsetBits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else 0
                    with _ -> 0
                let hiddenBits = if isUsable bufferBits then Js.Runtime.NetRuntime.tryGetHiddenSlot bufferBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject else int64 Js.Value.Tagged.jsUndefined
                let bytesBits = if isUsable hiddenBits then getNamed hiddenBits "arrayBufferBytes" else int64 Js.Value.Tagged.jsUndefined
                for i = 0 to len - 1 do
                    let v = int buf[i]
                    if isUsable bytesBits then
                        Js.Runtime.Builtins.obj_set_by_val bytesBits (int64 (Js.Value.Tagged.mkSmi (byteOffset + i))) (int64 (Js.Value.Tagged.mkSmi v)) |> ignore
                    Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi i)) (int64 (Js.Value.Tagged.mkSmi v)) |> ignore
                arrBits)
        let randomUuidBits =
            makeMethod "crypto.randomUUID" (fun _ _ -> permanentStringBits (System.Guid.NewGuid().ToString()))
        setNamed cryptoBits "getRandomValues" getRandomValuesBits
        setNamed cryptoBits "randomUUID" randomUuidBits
        setNamed winBits "crypto" cryptoBits
        publishWindowAndGlobal "crypto" cryptoBits
        let matchMediaBits =
            makeMethod "window.matchMedia" (fun _ args ->
                let q =
                    if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[0])))
                    else ""
                let mqlBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                let listenerBits = createArrayBits ()
                setNamed mqlBits "matches" (if evaluateMediaQueryCurrent q then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse)
                setNamed mqlBits "media" (permanentStringBits q)
                setNamed mqlBits "onchange" (int64 Js.Value.Tagged.jsNull)
                let addBits =
                    makeMethod "MediaQueryList.addListener" (fun _ a ->
                        if a.Length > 0 then
                            arrayPush listenerBits (normalize a[0])
                        int64 Js.Value.Tagged.jsUndefined)
                let removeBits =
                    makeMethod "MediaQueryList.removeListener" (fun _ a ->
                        let target = if a.Length > 0 then normalize a[0] else int64 Js.Value.Tagged.jsUndefined
                        let lenBits = getNamed listenerBits "length"
                        let len = try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0 with _ -> 0
                        let mutable found = false
                        let nextBits = createArrayBits ()
                        for i = 0 to len - 1 do
                            let cur = Js.Runtime.Builtins.obj_get_by_val listenerBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                            if not found && cur = target then found <- true else arrayPush nextBits cur
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mqlBits "listeners" nextBits)
                        int64 Js.Value.Tagged.jsUndefined)
                setNamed mqlBits "listeners" listenerBits
                setNamed mqlBits "addListener" addBits
                setNamed mqlBits "removeListener" removeBits
                setNamed mqlBits "addEventListener"
                    (makeMethod "MediaQueryList.addEventListener" (fun _ a ->
                        if a.Length > 1 then
                            ignore (Js.Runtime.ObjectDef.invokeMethod jit addBits 0L [| normalize a[1] |])
                        int64 Js.Value.Tagged.jsUndefined))
                setNamed mqlBits "removeEventListener"
                    (makeMethod "MediaQueryList.removeEventListener" (fun _ a ->
                        if a.Length > 1 then
                            ignore (Js.Runtime.ObjectDef.invokeMethod jit removeBits 0L [| normalize a[1] |])
                        int64 Js.Value.Tagged.jsUndefined))
                mqlBits)
        setNamed winBits "matchMedia" matchMediaBits
        let fontsBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
        let readyBits =
            if isUsable promiseBits then
                let resolveBits = getNamed promiseBits "resolve"
                if isFunctionBits resolveBits then Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| createArrayBits () |] |> normalize
                else int64 Js.Value.Tagged.jsUndefined
            else int64 Js.Value.Tagged.jsUndefined
        setNamed fontsBits "ready" readyBits
        setNamed fontsBits "status" (permanentStringBits "loaded")
        let fontsNoop = makeNoArgMethod "document.fonts.noop" (fun () -> int64 Js.Value.Tagged.jsUndefined)
        setNamed fontsBits "addEventListener" fontsNoop
        setNamed fontsBits "removeEventListener" fontsNoop
        setNamed fontsBits "dispatchEvent" (makeNoArgMethod "document.fonts.dispatchEvent" (fun () -> int64 Js.Value.Tagged.jsFalse))
        setNamed fontsBits "check" (makeNoArgMethod "document.fonts.check" (fun () -> int64 Js.Value.Tagged.jsTrue))
        setNamed fontsBits "load" (makeNoArgMethod "document.fonts.load" (fun () -> readyBits))
        if isUsable docBits then setNamed docBits "fonts" fontsBits
        let ytcsiBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let ensureYtcsiNs name =
            let key = (if System.String.IsNullOrEmpty name then "" else name) + "data_"
            let existing = getNamed ytcsiBits key
            if isUsable existing then existing
            else
                let nsBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                let tickBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                let infoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                let gelBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                setNamed gelBits "preLoggedGelInfos" (createArrayBits ())
                setNamed nsBits "tick" tickBits
                setNamed nsBits "info" infoBits
                setNamed nsBits "gel" gelBits
                setNamed ytcsiBits key nsBits
                nsBits
        let ytcsiNowBits =
            makeMethod "ytcsi.now" (fun _ _ ->
                let perfBits = getNamed winBits "performance"
                let timingBits = getNamed perfBits "timing"
                let navStart = getNamed timingBits "navigationStart"
                let nowBits = getNamed perfBits "now"
                if isFunctionBits nowBits then
                    let rel = Js.Runtime.ObjectDef.invokeMethod jit nowBits perfBits [||] |> normalize
                    let relV = Js.Value.Tagged.JsValue.FromBits(int32 rel)
                    let navV = Js.Value.Tagged.JsValue.FromBits(int32 navStart)
                    let total =
                        (if navV.IsSmi then float (navV.ToSmi()) elif navV.IsInt32 then float (navV.ToInt32()) else 0.0)
                        + (if relV.IsDouble then relV.AsDouble elif relV.IsInt32 then float (relV.ToInt32()) elif relV.IsSmi then float (relV.ToSmi()) else 0.0)
                    int64 (Js.Value.Tagged.ofDouble total).Bits
                else int64 (Js.Value.Tagged.mkSmi 0))
        setNamed ytcsiBits "gt" (makeMethod "ytcsi.gt" (fun _ a -> let ns = if a.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[0]))) else "" in ensureYtcsiNs ns))
        setNamed ytcsiBits "now" ytcsiNowBits
        setNamed ytcsiBits "tick" (makeMethod "ytcsi.tick" (fun _ a ->
            let label = if a.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[0]))) else ""
            let timeBits = if a.Length > 1 then normalize a[1] else Js.Runtime.ObjectDef.invokeMethod jit ytcsiNowBits ytcsiBits [||] |> normalize
            let ns = if a.Length > 2 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[2]))) else ""
            let tickBits = getNamed (ensureYtcsiNs ns) "tick"
            setNamed tickBits label timeBits
            int64 Js.Value.Tagged.jsUndefined))
        setNamed ytcsiBits "mark" (makeNoArgMethod "ytcsi.mark" (fun () -> int64 Js.Value.Tagged.jsUndefined))
        setNamed ytcsiBits "setStartTime" (getNamed ytcsiBits "tick")
        setNamed ytcsiBits "setStart" (getNamed ytcsiBits "tick")
        setNamed ytcsiBits "getReportedTime" (makeNoArgMethod "ytcsi.getReportedTime" (fun () -> int64 (Js.Value.Tagged.mkSmi 0)))
        setNamed ytcsiBits "info" (makeMethod "ytcsi.info" (fun _ a ->
            let key = if a.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[0]))) else ""
            let ns = if a.Length > 2 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[2]))) else ""
            let infoBits = getNamed (ensureYtcsiNs ns) "info"
            if a.Length > 1 then
                setNamed infoBits key (normalize a[1])
                infoBits
            else
                getNamed infoBits key))
        setNamed ytcsiBits "infoGel" (makeMethod "ytcsi.infoGel" (fun _ a ->
            let payload = if a.Length > 0 then normalize a[0] else int64 Js.Value.Tagged.jsUndefined
            let ns = if a.Length > 1 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[1]))) else ""
            let gelBits = getNamed (ensureYtcsiNs ns) "gel"
            let arrBits = getNamed gelBits "preLoggedGelInfos"
            arrayPush arrBits payload
            int64 Js.Value.Tagged.jsUndefined))
        setNamed winBits "ytcsi" ytcsiBits
        let formatConsoleArgs (args: int64 array) =
            let parts =
                args
                |> Array.map (fun bits ->
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits))
                    if v.IsNull then "null"
                    elif v.IsUndefined then "undefined"
                    else
                        try Js.Runtime.NetRuntime.valueToString v
                        with _ -> string v.Bits)
            String.concat " " parts
        let consoleCall _builtinName args =
            eprintfn "%s" (formatConsoleArgs args)
            int64 Js.Value.Tagged.jsUndefined
        let consoleBits = int64 (Js.Compile.BridgeClass.createObject 16) |> normalize
        let consoleNoop = makeNoArgMethod "console.noop" (fun () -> int64 Js.Value.Tagged.jsUndefined)
        setNamed consoleBits "log" (makeMethod "console.log" (fun _ args -> consoleCall "bc_console_log" args))
        setNamed consoleBits "warn" (makeMethod "console.warn" (fun _ args -> consoleCall "bc_console_warn" args))
        setNamed consoleBits "error" (makeMethod "console.error" (fun _ args -> consoleCall "bc_console_error" args))
        setNamed consoleBits "info" (makeMethod "console.info" (fun _ args -> consoleCall "bc_console_log" args))
        setNamed consoleBits "debug" (makeMethod "console.debug" (fun _ args -> consoleCall "bc_console_log" args))
        setNamed consoleBits "dir" (makeMethod "console.dir" (fun _ args -> consoleCall "bc_console_log" args))
        setNamed consoleBits "table" (makeMethod "console.table" (fun _ args -> consoleCall "bc_console_log" args))
        setNamed consoleBits "time" consoleNoop
        setNamed consoleBits "timeEnd" consoleNoop
        setNamed consoleBits "timeLog" consoleNoop
        setNamed consoleBits "assert" consoleNoop
        setNamed consoleBits "count" consoleNoop
        setNamed consoleBits "countReset" consoleNoop
        setNamed consoleBits "group" consoleNoop
        setNamed consoleBits "groupCollapsed" consoleNoop
        setNamed consoleBits "groupEnd" consoleNoop
        setNamed consoleBits "clear" consoleNoop
        setNamed consoleBits "trace" consoleNoop
        setNamed winBits "console" consoleBits
        publishWindowAndGlobal "console" consoleBits
        let dynamicImportNativeBits = directBuiltin1 "dynamic_import"
        let dynamicImportBits =
            makeMethod "dynamicImportImpl" (fun _ args ->
                let specifierBits = if args.Length > 0 then normalize args[0] else permanentStringBits ""
                if isFunctionBits dynamicImportNativeBits then
                    Js.Runtime.ObjectDef.invokeMethod jit dynamicImportNativeBits (int64 Js.Value.Tagged.jsUndefined) [| specifierBits |] |> normalize
                else
                    int64 Js.Value.Tagged.jsUndefined)
        publishWindowAndGlobal "dynamicImportImpl" dynamicImportBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installParserRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalize
        let getNamed target name = Js.Runtime.NetRuntime.getNamedProperty target name |> normalize
        let setNamed target name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe target name valueBits)
        let isFunctionBits bits =
            try Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)).IsFunction
            with _ -> false
        let createArrayBits () = Js.Runtime.ObjectDef.arrayValue [||] |> normalize
        let arrayPush arrBits valueBits =
            let lenBits = getNamed arrBits "length"
            let len =
                try
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                    if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0
                with _ -> 0
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits (string len) valueBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let wrapNodeBits handle =
            let wrapBits = Js.Runtime.NetRuntime.getGlobalProperty "bridgeWrapNode" |> normalize
            if isFunctionBits wrapBits then
                Js.Runtime.ObjectDef.invokeMethod jit wrapBits 0L [| int64 (Js.Value.Tagged.mkSmi handle) |] |> normalize
            else
                int64 Js.Value.Tagged.jsNull
        let invokeMethodIfPresent target name args =
            let fnBits = getNamed target name
            if isFunctionBits fnBits then Js.Runtime.ObjectDef.invokeMethod jit fnBits target args |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setCtorPrototype ctorBits protoBits =
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishWindow name bits =
            Js.Runtime.NetRuntime.setGlobal name bits
            Js.Runtime.NetRuntime.setGlobalProperty name bits
            if isUsable winBits then setNamed winBits name bits
        let domParserProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let domParserCtorBits = Js.Runtime.ObjectDef.defineMethodValue jit "DOMParser" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined) |> normalize
        setCtorPrototype domParserCtorBits domParserProtoBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit domParserProtoBits "parseFromString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let html =
                if args.Length > 0 then
                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[0])))
                else ""
            let rootHBits = parseHtmlToWrappedRoot html |> normalize
            let rootHandle =
                try
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 rootHBits)
                    if v.IsSmi then v.ToSmi() else 0
                with _ -> 0
            if rootHandle <= 0 then docBits
            else
                let rootNodeBits = wrapNodeBits rootHandle
                let parsedDocBits = int64 (Js.Compile.BridgeClass.createObject 16) |> normalize
                let docProtoBits =
                    let ctorBits = Js.Runtime.NetRuntime.getGlobalProperty "Document" |> normalize
                    if isUsable ctorBits then getNamed ctorBits "prototype" else int64 Js.Value.Tagged.jsUndefined
                if isUsable docProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 parsedDocBits) (int32 docProtoBits)
                let headBits = invokeMethodIfPresent rootNodeBits "querySelector" [| permanentStringBits "head" |]
                let bodyBits = invokeMethodIfPresent rootNodeBits "querySelector" [| permanentStringBits "body" |]
                let oneChildBits = createArrayBits ()
                if isUsable rootNodeBits then
                    arrayPush oneChildBits rootNodeBits
                setNamed parsedDocBits "nodeType" (int64 (Js.Value.Tagged.mkSmi 9))
                setNamed parsedDocBits "nodeName" (permanentStringBits "#document")
                setNamed parsedDocBits "documentElement" rootNodeBits
                setNamed parsedDocBits "head" (if isUsable headBits then headBits else int64 Js.Value.Tagged.jsNull)
                setNamed parsedDocBits "body" (if isUsable bodyBits then bodyBits else int64 Js.Value.Tagged.jsNull)
                setNamed parsedDocBits "childNodes" oneChildBits
                setNamed parsedDocBits "children" oneChildBits
                setNamed parsedDocBits "firstChild" rootNodeBits
                let forward1 name =
                    Js.Runtime.ObjectDef.defineMethodValue jit ("DOMParser.parsedDoc." + name) (fun _ a ->
                        if isUsable rootNodeBits then invokeMethodIfPresent rootNodeBits name a
                        else if name.EndsWith("All") || name.StartsWith("getElementsBy") then createArrayBits ()
                        else int64 Js.Value.Tagged.jsNull)
                let forwardDoc name =
                    Js.Runtime.ObjectDef.defineMethodValue jit ("DOMParser.parsedDoc." + name) (fun _ a ->
                        if isUsable docBits then invokeMethodIfPresent docBits name a
                        else int64 Js.Value.Tagged.jsUndefined)
                setNamed parsedDocBits "querySelector" (forward1 "querySelector")
                setNamed parsedDocBits "querySelectorAll" (forward1 "querySelectorAll")
                setNamed parsedDocBits "getElementById"
                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMParser.parsedDoc.getElementById" (fun _ a ->
                        if isUsable rootNodeBits then
                            let id = if a.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize a[0]))) else ""
                            invokeMethodIfPresent rootNodeBits "querySelector" [| permanentStringBits ("#" + id) |]
                        else int64 Js.Value.Tagged.jsNull))
                setNamed parsedDocBits "getElementsByTagName" (forward1 "getElementsByTagName")
                setNamed parsedDocBits "getElementsByClassName" (forward1 "getElementsByClassName")
                setNamed parsedDocBits "createDocumentFragment" (forwardDoc "createDocumentFragment")
                setNamed parsedDocBits "createElement" (forwardDoc "createElement")
                setNamed parsedDocBits "createTextNode" (forwardDoc "createTextNode")
                parsedDocBits))
        publishWindow "DOMParser" domParserCtorBits

        let xmlSerializerProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let xmlSerializerCtorBits = Js.Runtime.ObjectDef.defineMethodValue jit "XMLSerializer" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined) |> normalize
        setCtorPrototype xmlSerializerCtorBits xmlSerializerProtoBits
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit xmlSerializerProtoBits "serializeToString" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _ args ->
            let nodeBits = if args.Length > 0 then normalize args[0] else int64 Js.Value.Tagged.jsUndefined
            if isUsable nodeBits then
                let outerBits = getNamed nodeBits "outerHTML"
                if outerBits <> int64 Js.Value.Tagged.jsUndefined && outerBits <> int64 Js.Value.Tagged.jsNull then outerBits
                else permanentStringBits ""
            else
                permanentStringBits ""))
        publishWindow "XMLSerializer" xmlSerializerCtorBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installWasmRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let getNamed target name = Js.Runtime.NetRuntime.getNamedProperty target name |> normalize
        let setNamed target name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe target name valueBits)
        let isFunctionBits bits =
            try Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)).IsFunction
            with _ -> false
        let invokeGlobal name args =
            let fnBits = Js.Runtime.NetRuntime.getGlobalProperty name |> normalize
            if isFunctionBits fnBits then
                Js.Runtime.ObjectDef.invokeMethod jit fnBits 0L args |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamed target name valueBits =
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot target Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
            let actualHidden =
                if isUsable hiddenBits then hiddenBits
                else
                    let created = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                    Js.Runtime.NetRuntime.setHiddenSlot target Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                    created
            setNamed actualHidden name valueBits
        let getHiddenNamed target name =
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot target Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
            if isUsable hiddenBits then getNamed hiddenBits name else int64 Js.Value.Tagged.jsUndefined
        let createArrayBits () = Js.Runtime.ObjectDef.arrayValue [||] |> normalize
        let arrayPush arrBits valueBits =
            let lenBits = getNamed arrBits "length"
            let len =
                try
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                    if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0
                with _ -> 0
            setNamed arrBits (string len) valueBits
            setNamed arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1)))
        let promiseResolveBits valueBits =
            let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            let resolveBits = if isUsable promiseBits then getNamed promiseBits "resolve" else int64 Js.Value.Tagged.jsUndefined
            if isFunctionBits resolveBits then
                Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| valueBits |] |> normalize
            else
                valueBits
        let promiseRejectBits valueBits =
            let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalize
            let rejectBits = if isUsable promiseBits then getNamed promiseBits "reject" else int64 Js.Value.Tagged.jsUndefined
            if isFunctionBits rejectBits then
                Js.Runtime.ObjectDef.invokeMethod jit rejectBits promiseBits [| valueBits |] |> normalize
            else
                valueBits
        let makeError name msg =
            let objBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
            setNamed objBits "name" (permanentStringBits name)
            setNamed objBits "message" (permanentStringBits msg)
            objBits
        let rec extractBytesBits sourceBits =
            let sourceBits = normalize sourceBits
            if not (isUsable sourceBits) then [||]
            else
                let hiddenBytes = getHiddenNamed sourceBits "wasmBytes"
                if isUsable hiddenBytes then
                    extractBytesBits hiddenBytes
                else
                    let arrayBufferBytes = getHiddenNamed sourceBits "arrayBufferBytes"
                    if isUsable arrayBufferBytes then
                        let lenBits = getNamed arrayBufferBytes "length"
                        let len =
                            try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else 0
                            with _ -> 0
                        Array.init len (fun i ->
                            let valueBits = Js.Runtime.Builtins.obj_get_by_val arrayBufferBytes (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                            try let v = Js.Value.Tagged.JsValue.FromBits(int32 valueBits) in byte (if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0)
                            with _ -> 0uy)
                    else
                        let bufferBits = getNamed sourceBits "buffer"
                        if isUsable bufferBits then
                            let allBytes = extractBytesBits bufferBits
                            let byteOffset =
                                let bits = getNamed sourceBits "byteOffset"
                                try let v = Js.Value.Tagged.JsValue.FromBits(int32 bits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
                            let byteLength =
                                let bits = getNamed sourceBits "byteLength"
                                try let v = Js.Value.Tagged.JsValue.FromBits(int32 bits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else max 0 (allBytes.Length - byteOffset) with _ -> max 0 (allBytes.Length - byteOffset)
                            allBytes |> Array.skip byteOffset |> Array.truncate byteLength
                        else
                            let lenBits = getNamed sourceBits "length"
                            let len =
                                try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsSmi then max 0 (v.ToSmi()) elif v.IsInt32 then max 0 (v.ToInt32()) else 0
                                with _ -> 0
                            Array.init len (fun i ->
                                let valueBits = Js.Runtime.Builtins.obj_get_by_val sourceBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                                try let v = Js.Value.Tagged.JsValue.FromBits(int32 valueBits) in byte (if v.IsSmi then v.ToSmi() elif v.IsInt32 then v.ToInt32() else 0)
                                with _ -> 0uy)
        let compileBytes bytes =
            wasmByteBuffer.Clear()
            for b in bytes do
                wasmPushByte (int b)
            compileWasmFromBuffer jit
        let buildExportsObject instanceId =
            let exportsBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            match wasmInstances.TryGetValue instanceId with
            | true, inst ->
                for (name, funcIdx) in inst.Exports do
                    let fnBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit ("WebAssembly.export." + name) (fun _ args ->
                            wasmSetArg 0 (int64 (Js.Value.Tagged.mkSmi funcIdx))
                            for i = 0 to args.Length - 1 do
                                wasmSetArg (i + 1) (normalize args[i])
                            wasmCallInstance instanceId)
                    setNamed exportsBits name fnBits
            | _ -> ()
            exportsBits
        let setCtorPrototype ctorBits protoBits =
            setNamed ctorBits "prototype" protoBits
            setNamed protoBits "constructor" ctorBits
        let publishWindow name bits =
            Js.Runtime.NetRuntime.setGlobal name bits
            Js.Runtime.NetRuntime.setGlobalProperty name bits
            if isUsable winBits then setNamed winBits name bits

        let webAssemblyBits = int64 (Js.Compile.BridgeClass.createObject 16) |> normalize
        let compileErrorCtor =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.CompileError" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let msg =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        permanentStringBits ""
                setNamed target "message" msg
                setNamed target "name" (permanentStringBits "CompileError")
                target
            )
            |> normalize
        let linkErrorCtor =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.LinkError" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let msg =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        permanentStringBits ""
                setNamed target "message" msg
                setNamed target "name" (permanentStringBits "LinkError")
                target
            )
            |> normalize
        let runtimeErrorCtor =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.RuntimeError" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let msg =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        permanentStringBits ""
                setNamed target "message" msg
                setNamed target "name" (permanentStringBits "RuntimeError")
                target
            )
            |> normalize

        let moduleProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let moduleCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Module" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let sourceBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let bytes = extractBytesBits sourceBits
                let arrBits = createArrayBits ()
                for b in bytes do
                    arrayPush arrBits (int64 (Js.Value.Tagged.mkSmi (int b)))
                setHiddenNamed target "wasmBytes" arrBits
                target
            )
            |> normalize
        setCtorPrototype moduleCtorBits moduleProtoBits

        let instanceProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let instanceCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Instance" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let moduleBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let bytes = extractBytesBits moduleBits
                let instanceId = compileBytes bytes
                let exportsBits =
                    if instanceId > 0 then
                        buildExportsObject instanceId
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                setNamed target "exports" exportsBits
                target
            )
            |> normalize
        setCtorPrototype instanceCtorBits instanceProtoBits

        let memoryProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let memoryCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Memory" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let descriptorBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let initial =
                    let bits =
                        if isUsable descriptorBits then
                            getNamed descriptorBits "initial"
                        else
                            int64 Js.Value.Tagged.jsUndefined
                    try
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                        if v.IsSmi then max 1 (v.ToSmi())
                        elif v.IsInt32 then max 1 (v.ToInt32())
                        else 1
                    with _ ->
                        1
                let arrayBufferCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "ArrayBuffer" |> normalize
                let bufferBits =
                    if isFunctionBits arrayBufferCtorBits then
                        Js.Runtime.ObjectDef.invokeMethod jit arrayBufferCtorBits 0L [| int64 (Js.Value.Tagged.mkSmi (initial * 65536)) |]
                        |> normalize
                    else
                        int64 Js.Value.Tagged.jsUndefined
                setNamed target "buffer" bufferBits
                setNamed target "grow" (Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Memory.grow" (fun _ _ -> int64 (Js.Value.Tagged.mkSmi 0)))
                target
            )
            |> normalize
        setCtorPrototype memoryCtorBits memoryProtoBits

        let tableProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let tableCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Table" (fun thisBits args ->
                let target =
                    if isUsable thisBits then
                        thisBits
                    else
                        int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                let descriptorBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let initial =
                    let bits =
                        if isUsable descriptorBits then
                            getNamed descriptorBits "initial"
                        else
                            int64 Js.Value.Tagged.jsUndefined
                    try
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                        if v.IsSmi then max 0 (v.ToSmi())
                        elif v.IsInt32 then max 0 (v.ToInt32())
                        else 0
                    with _ ->
                        0
                setNamed target "length" (int64 (Js.Value.Tagged.mkSmi initial))
                setNamed target "get" (Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Table.get" (fun _ _ -> int64 Js.Value.Tagged.jsNull))
                setNamed target "set" (Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Table.set" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined))
                setNamed target "grow" (Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.Table.grow" (fun this2 _ -> getNamed this2 "length"))
                target
            )
            |> normalize
        setCtorPrototype tableCtorBits tableProtoBits

        let instantiateBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.instantiate" (fun _ args ->
                let sourceBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let bytes = extractBytesBits sourceBits
                let instanceId = compileBytes bytes
                if instanceId > 0 then
                    let exportsBits = buildExportsObject instanceId
                    let instanceBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                    setNamed instanceBits "exports" exportsBits
                    let resultBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                    setNamed resultBits "module" (int64 (Js.Compile.BridgeClass.createObject 4) |> normalize)
                    setNamed resultBits "instance" instanceBits
                    promiseResolveBits resultBits
                else
                    promiseRejectBits (makeError "CompileError" "WASM compilation failed")
            )
            |> normalize
        setNamed webAssemblyBits "instantiate" instantiateBits

        let instantiateStreamingBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.instantiateStreaming" (fun _ args ->
                let fetchPromiseBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let urlBits = invokeGlobal "fetchUrlGet" [| fetchPromiseBits |]
                let url =
                    if isUsable urlBits then
                        Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 urlBits))
                    else
                        ""
                if System.String.IsNullOrEmpty url then
                    promiseRejectBits (makeError "CompileError" "No URL")
                else
                    let instanceId = wasmInstantiateFromUrl jit url
                    if instanceId > 0 then
                        let exportsBits = buildExportsObject instanceId
                        let instanceBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                        setNamed instanceBits "exports" exportsBits
                        let resultBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                        setNamed resultBits "module" (int64 (Js.Compile.BridgeClass.createObject 4) |> normalize)
                        setNamed resultBits "instance" instanceBits
                        promiseResolveBits resultBits
                    else
                        promiseRejectBits (makeError "CompileError" "WASM streaming compilation failed")
            )
            |> normalize
        setNamed webAssemblyBits "instantiateStreaming" instantiateStreamingBits

        let compileBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.compile" (fun _ args ->
                let sourceBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let moduleBits = Js.Runtime.ObjectDef.invokeMethod jit moduleCtorBits 0L [| sourceBits |] |> normalize
                promiseResolveBits moduleBits
            )
            |> normalize
        setNamed webAssemblyBits "compile" compileBits

        let compileStreamingBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.compileStreaming" (fun _ args ->
                let fetchPromiseBits =
                    if args.Length > 0 then
                        normalize args[0]
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let urlBits = invokeGlobal "fetchUrlGet" [| fetchPromiseBits |]
                let url =
                    if isUsable urlBits then
                        Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 urlBits))
                    else
                        ""
                if System.String.IsNullOrEmpty url then
                    promiseResolveBits (Js.Runtime.ObjectDef.invokeMethod jit moduleCtorBits 0L [| int64 Js.Value.Tagged.jsUndefined |] |> normalize)
                else
                    let instanceId = wasmInstantiateFromUrl jit url
                    if instanceId > 0 then
                        let dummyModuleBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                        promiseResolveBits dummyModuleBits
                    else
                        promiseResolveBits (Js.Runtime.ObjectDef.invokeMethod jit moduleCtorBits 0L [| int64 Js.Value.Tagged.jsUndefined |] |> normalize)
            )
            |> normalize
        setNamed webAssemblyBits "compileStreaming" compileStreamingBits

        let validateBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "WebAssembly.validate" (fun _ _ -> int64 Js.Value.Tagged.jsTrue)
            |> normalize
        setNamed webAssemblyBits "validate" validateBits
        setNamed webAssemblyBits "Module" moduleCtorBits
        setNamed webAssemblyBits "Instance" instanceCtorBits
        setNamed webAssemblyBits "Memory" memoryCtorBits
        setNamed webAssemblyBits "Table" tableCtorBits
        setNamed webAssemblyBits "CompileError" compileErrorCtor
        setNamed webAssemblyBits "LinkError" linkErrorCtor
        setNamed webAssemblyBits "RuntimeError" runtimeErrorCtor
        publishWindow "WebAssembly" webAssemblyBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installEncodingAndAbortRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let domString = Js.Compile.Compile.domString
        let domInt = Js.Compile.Compile.domInt
        let domValueToString = Js.Compile.Compile.domValueToString
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let invokeMethodIfPresent targetBits name (args: int64 array) =
            let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalize
            if isUsable fnBits then
                Some (Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> normalize)
            else
                None
        let jsArrayFromBytes (bytes: byte array) =
            Js.Compile.BridgeClass.syncHeapFromContext()
            let arrBits =
                bytes
                |> Array.map (fun b -> int64 (Js.Value.Tagged.mkSmi (int b)))
                |> Js.Runtime.ObjectDef.arrayValue
            Js.Compile.BridgeClass.syncAllocPtr()
            arrBits
        let toUint8ArrayBits (bytes: byte array) =
            let uint8CtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Uint8Array" |> normalize
            let sourceBits = jsArrayFromBytes bytes
            match invokeMethodIfPresent uint8CtorBits "from" [| sourceBits |] with
            | Some bits -> bits
            | None -> sourceBits
        let arrayBytesFromInputBits inputBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty inputBits "length" |> normalize
            let lenJv = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
            let len = if lenJv.IsSmi then max 0 (lenJv.ToSmi()) else 0
            Array.init len (fun i ->
                let itemBits = Js.Runtime.NetRuntime.getNamedProperty inputBits (string i) |> normalize
                let itemJv = Js.Value.Tagged.JsValue.FromBits(int32 itemBits)
                byte (if itemJv.IsSmi then itemJv.ToSmi() &&& 255 else 0))
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let _textEncoderCtorBits, _textEncoderProtoBits =
            defineCtorFromSource "TextEncoder" "(function TextEncoder() { this.encoding = 'utf-8'; })"
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit (Js.Runtime.NetRuntime.getNamedProperty (Js.Runtime.NetRuntime.getGlobalProperty "TextEncoder" |> normalize) "prototype" |> normalize) "encode" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _thisBits args ->
            let s =
                if args.Length > 0 then domValueToString args[0]
                else ""
            let bytes = System.Text.Encoding.UTF8.GetBytes(s)
            toUint8ArrayBits bytes))
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit (Js.Runtime.NetRuntime.getNamedProperty (Js.Runtime.NetRuntime.getGlobalProperty "TextEncoder" |> normalize) "prototype" |> normalize) "encodeInto" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(str, dest) { var enc = this.encode(str); dest.set(enc); return { read: ('' + str).length, written: enc.length }; })")

        let _textDecoderCtorBits, textDecoderProtoBits =
            defineCtorFromSource "TextDecoder" "(function TextDecoder(_label, _options) { this.encoding = 'utf-8'; this.fatal = false; this.ignoreBOM = false; })"
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit textDecoderProtoBits "decode" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun _thisBits args ->
            if args.Length = 0 || not (isUsable args[0]) then
                domString ""
            else
                let bytes = arrayBytesFromInputBits args[0]
                domString (System.Text.Encoding.UTF8.GetString(bytes))))

        let encodeURIComponentBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "encodeURIComponent" (fun _ args ->
                let s = if args.Length > 0 then domValueToString args[0] else ""
                domString (Uri.EscapeDataString(s)))
        publishGlobal "encodeURIComponent" encodeURIComponentBits

        let decodeURIComponentBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "decodeURIComponent" (fun _ args ->
                let s = if args.Length > 0 then domValueToString args[0] else ""
                try domString (Uri.UnescapeDataString(s))
                with _ -> domString "")
        publishGlobal "decodeURIComponent" decodeURIComponentBits

        let encodeURIBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "encodeURI" (fun _ args ->
                let s = if args.Length > 0 then domValueToString args[0] else ""
                try
                    let encoded = Uri.EscapeDataString(s)
                    encoded
                        .Replace("%3A", ":").Replace("%2F", "/").Replace("%3F", "?")
                        .Replace("%23", "#").Replace("%5B", "[").Replace("%5D", "]")
                        .Replace("%40", "@").Replace("%21", "!").Replace("%24", "$")
                        .Replace("%26", "&").Replace("%27", "'").Replace("%28", "(")
                        .Replace("%29", ")").Replace("%2A", "*").Replace("%2B", "+")
                        .Replace("%2C", ",").Replace("%3B", ";").Replace("%3D", "=")
                    |> domString
                with _ -> domString "")
        publishGlobal "encodeURI" encodeURIBits

        let decodeURIBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "decodeURI" (fun _ args ->
                let s = if args.Length > 0 then domValueToString args[0] else ""
                try domString (Uri.UnescapeDataString(s))
                with _ -> domString "")
        publishGlobal "decodeURI" decodeURIBits

        let _abortControllerCtorBits, abortControllerProtoBits =
            defineCtorFromSource "AbortController" "(function AbortController() { this.signal = { aborted: false, reason: undefined, addEventListener: function() {}, removeEventListener: function() {}, throwIfAborted: function() {} }; })"
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit abortControllerProtoBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(reason) { this.signal.aborted = true; this.signal.reason = reason || 'AbortError'; })")

        let abortSignalBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit abortSignalBits "abort" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(reason) { return { aborted: true, reason: reason || 'AbortError' }; })")
        ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit abortSignalBits "timeout" Js.Runtime.ObjectDef.PropertyFlags.method_ "(function(_ms) { return { aborted: false }; })")
        publishGlobal "AbortSignal" abortSignalBits
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installObserverRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let ensureHiddenObjectBitsLocal targetBits =
            let existing =
                Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> normalize
            if isUsable existing then existing
            else
                let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                created
        let getHiddenNamedPropertyLocal targetBits name =
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable hiddenBits then Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedPropertyLocal targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBitsLocal targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let arrayCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Array" |> normalize
        let createArrayBits () =
            if isUsable arrayCtorBits then
                Js.Runtime.ObjectDef.invokeMethod jit arrayCtorBits (int64 Js.Value.Tagged.jsUndefined) [||] |> normalize
            else int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        let arrayLength arrBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
            try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
        let arrayPush arrBits valueBits =
            let len = arrayLength arrBits
            Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits |> ignore
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let arrayClone arrBits =
            let clonedBits = createArrayBits ()
            let len = arrayLength arrBits
            for idx = 0 to len - 1 do
                let valueBits = Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                arrayPush clonedBits valueBits
            clonedBits
        let boolProperty targetBits name =
            let bits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalize
            bits = int64 Js.Value.Tagged.jsTrue
        let makeMutationRecord typeName targetBits optsBits =
            let recordBits = int64 (Js.Compile.BridgeClass.createObject 10) |> normalize
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "type" (permanentStringBitsLocal typeName))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "target" targetBits)
            let getOpt name fallback =
                let bits = Js.Runtime.NetRuntime.getNamedProperty optsBits name |> normalize
                if isUsable bits then bits else fallback
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "addedNodes" (getOpt "added" (createArrayBits ())))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "removedNodes" (getOpt "removed" (createArrayBits ())))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "previousSibling" (getOpt "prevSib" (int64 Js.Value.Tagged.jsNull)))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "nextSibling" (getOpt "nextSib" (int64 Js.Value.Tagged.jsNull)))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "attributeName" (getOpt "attrName" (int64 Js.Value.Tagged.jsNull)))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "attributeNamespace" (int64 Js.Value.Tagged.jsNull))
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe recordBits "oldValue" (getOpt "oldVal" (int64 Js.Value.Tagged.jsNull)))
            recordBits

        let mutationObserverCtorBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "MutationObserver" (fun thisBits args ->
                let callbackBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                setHiddenNamedPropertyLocal thisBits "mutationObserverCallback" callbackBits
                setHiddenNamedPropertyLocal thisBits "mutationObserverObserved" (createArrayBits ())
                setHiddenNamedPropertyLocal thisBits "mutationObserverRecords" (createArrayBits ())
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        let mutationObserverProtoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
        setCtorPrototype mutationObserverCtorBits mutationObserverProtoBits
        publishGlobal "MutationObserver" mutationObserverCtorBits
        let mutationObserverHiddenBits =
            let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot mutationObserverCtorBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable existing then existing
            else
                let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot mutationObserverCtorBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                created
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mutationObserverHiddenBits "observers" (Js.Runtime.ObjectDef.arrayValue [||]))
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mutationObserverHiddenBits "pending" (int64 Js.Value.Tagged.jsFalse))
        let mutationNotifyBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "mutationObserverNotify" (fun _thisBits args ->
                let typeName = if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize args.[0]))) else ""
                let targetBits = if args.Length > 1 then normalize args.[1] else int64 Js.Value.Tagged.jsUndefined
                let optsBits = if args.Length > 2 then normalize args.[2] else int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                let observersBits = Js.Runtime.NetRuntime.getNamedProperty mutationObserverHiddenBits "observers" |> normalize
                let observerCount = if isUsable observersBits then arrayLength observersBits else 0
                if observerCount > 0 then
                    for i = 0 to observerCount - 1 do
                        let obsBits = Js.Runtime.Builtins.obj_get_by_val observersBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                        if isUsable obsBits then
                            let observedBits = getHiddenNamedPropertyLocal obsBits "mutationObserverObserved"
                            let recordsBits = getHiddenNamedPropertyLocal obsBits "mutationObserverRecords"
                            let observedCount = if isUsable observedBits then arrayLength observedBits else 0
                            for j = 0 to observedCount - 1 do
                                let entryBits = Js.Runtime.Builtins.obj_get_by_val observedBits (int64 (Js.Value.Tagged.mkSmi j)) |> normalize
                                let entryTargetBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "target" |> normalize
                                let optionsBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "options" |> normalize
                                let mutable matches = entryTargetBits = targetBits
                                if not matches && boolProperty optionsBits "subtree" then
                                    let mutable p = Js.Runtime.NetRuntime.getNamedProperty targetBits "parentNode" |> normalize
                                    while not matches && isUsable p do
                                        if p = entryTargetBits then matches <- true
                                        else p <- Js.Runtime.NetRuntime.getNamedProperty p "parentNode" |> normalize
                                if matches && isUsable recordsBits then
                                    let shouldAdd =
                                        if typeName = "childList" then boolProperty optionsBits "childList"
                                        elif typeName = "attributes" then
                                            if boolProperty optionsBits "attributes" then
                                                let filterBits = Js.Runtime.NetRuntime.getNamedProperty optionsBits "attributeFilter" |> normalize
                                                if isUsable filterBits then
                                                    let attrName = Js.Runtime.NetRuntime.getNamedProperty optsBits "attrName" |> normalize
                                                    let filterLen = arrayLength filterBits
                                                    let attrText = if isUsable attrName then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 attrName)) else ""
                                                    let mutable found = false
                                                    let mutable idx = 0
                                                    while idx < filterLen && not found do
                                                        let fBits = Js.Runtime.Builtins.obj_get_by_val filterBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                                                        let name = if isUsable fBits then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 fBits)) else ""
                                                        if name = attrText then found <- true
                                                        idx <- idx + 1
                                                    found
                                                else true
                                            else false
                                        elif typeName = "characterData" then boolProperty optionsBits "characterData"
                                        else false
                                    if shouldAdd then arrayPush recordsBits (makeMutationRecord typeName targetBits optsBits)
                    let mutable pendingAny = false
                    for i = 0 to observerCount - 1 do
                        let obsBits = Js.Runtime.Builtins.obj_get_by_val observersBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                        let recordsBits = getHiddenNamedPropertyLocal obsBits "mutationObserverRecords"
                        if isUsable recordsBits && arrayLength recordsBits > 0 then pendingAny <- true
                    if pendingAny then
                        for i = 0 to observerCount - 1 do
                            let obsBits = Js.Runtime.Builtins.obj_get_by_val observersBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                            let recordsBits = getHiddenNamedPropertyLocal obsBits "mutationObserverRecords"
                            if isUsable recordsBits && arrayLength recordsBits > 0 then
                                let callbackBits = getHiddenNamedPropertyLocal obsBits "mutationObserverCallback"
                                let deliveredBits = arrayClone recordsBits
                                setHiddenNamedPropertyLocal obsBits "mutationObserverRecords" (createArrayBits ())
                                if isUsable callbackBits then
                                    try ignore (Js.Runtime.ObjectDef.invokeMethod jit callbackBits (int64 Js.Value.Tagged.jsUndefined) [| deliveredBits; obsBits |])
                                    with _ -> ()
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mutationObserverHiddenBits "notify" mutationNotifyBits)
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mutationObserverProtoBits "observe" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
            let targetBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
            let optionsBits = if args.Length > 1 then normalize args.[1] else int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            if isUsable targetBits then
                let observedBits = getHiddenNamedPropertyLocal thisBits "mutationObserverObserved"
                let nextBits = createArrayBits ()
                if isUsable observedBits then
                    let len = arrayLength observedBits
                    for idx = 0 to len - 1 do
                        let entryBits = Js.Runtime.Builtins.obj_get_by_val observedBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                        let entryTargetBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "target" |> normalize
                        if entryTargetBits <> targetBits then arrayPush nextBits entryBits
                let entryBits = int64 (Js.Compile.BridgeClass.createObject 4) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "target" targetBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe entryBits "options" optionsBits)
                arrayPush nextBits entryBits
                setHiddenNamedPropertyLocal thisBits "mutationObserverObserved" nextBits
                let observersBits = Js.Runtime.NetRuntime.getNamedProperty mutationObserverHiddenBits "observers" |> normalize
                let len = if isUsable observersBits then arrayLength observersBits else 0
                let mutable present = false
                let mutable idx = 0
                while idx < len && not present do
                    present <- (Js.Runtime.Builtins.obj_get_by_val observersBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize) = thisBits
                    idx <- idx + 1
                if isUsable observersBits && not present then arrayPush observersBits thisBits
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mutationObserverProtoBits "disconnect" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            setHiddenNamedPropertyLocal thisBits "mutationObserverObserved" (createArrayBits ())
            setHiddenNamedPropertyLocal thisBits "mutationObserverRecords" (createArrayBits ())
            let observersBits = Js.Runtime.NetRuntime.getNamedProperty mutationObserverHiddenBits "observers" |> normalize
            if isUsable observersBits then
                let nextBits = createArrayBits ()
                let len = arrayLength observersBits
                for idx = 0 to len - 1 do
                    let obsBits = Js.Runtime.Builtins.obj_get_by_val observersBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                    if obsBits <> thisBits then arrayPush nextBits obsBits
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe mutationObserverHiddenBits "observers" nextBits)
            int64 Js.Value.Tagged.jsUndefined))
        ignore (Js.Runtime.ObjectDef.defineMethodProperty jit mutationObserverProtoBits "takeRecords" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits _args ->
            let recordsBits = getHiddenNamedPropertyLocal thisBits "mutationObserverRecords"
            let deliveredBits = if isUsable recordsBits then arrayClone recordsBits else createArrayBits ()
            setHiddenNamedPropertyLocal thisBits "mutationObserverRecords" (createArrayBits ())
            deliveredBits))

        let _resizeObserverCtorBits, _resizeObserverProtoBits =
            defineCtorFromSource "ResizeObserver" "(function ResizeObserver(_callback) { var cb = _callback; var targets = []; this.observe = function(target) { if (!target) return; targets[targets.length] = target; var rect = target.getBoundingClientRect ? target.getBoundingClientRect() : { width: 0, height: 0 }; var entry = { target: target, contentRect: { x: 0, y: 0, width: rect.width, height: rect.height, top: 0, left: 0, bottom: rect.height, right: rect.width }, borderBoxSize: [{ inlineSize: rect.width, blockSize: rect.height }], contentBoxSize: [{ inlineSize: rect.width, blockSize: rect.height }] }; if (cb) { try { window.setTimeout(function() { cb([entry], this); }, 0); } catch (_ro_cb_err) {} } }; this.unobserve = function(target) { var i = 0; while (i < targets.length) { if (targets[i] === target) { targets.splice(i, 1); return; } i = i + 1; } }; this.disconnect = function() { targets = []; cb = null; }; })"

        let _intersectionObserverCtorBits, _intersectionObserverProtoBits =
            defineCtorFromSource "IntersectionObserver" "(function IntersectionObserver(_callback, _options) { var cb = _callback; var targets = []; var opts = _options || {}; var threshold = opts.threshold; if (threshold === undefined || threshold === null) threshold = [0]; else if (typeof threshold === 'number') threshold = [threshold]; var rootMargin = opts.rootMargin || '0px'; var root = opts.root || null; var self = this; this.root = root; this.rootMargin = rootMargin; this.thresholds = threshold; this.observe = function(target) { if (!target) return; for (var k = 0; k < targets.length; k = k + 1) { if (targets[k] === target) return; } targets[targets.length] = target; if (cb) { var t = target; window.setTimeout(function() { if (!cb) return; var rect = t.getBoundingClientRect ? t.getBoundingClientRect() : { top: 0, left: 0, bottom: 0, right: 0, width: 0, height: 0 }; var entry = { target: t, isIntersecting: true, intersectionRatio: 1.0, boundingClientRect: rect, intersectionRect: rect, rootBounds: null, time: (window.performance && typeof window.performance.now === 'function') ? window.performance.now() : 0 }; cb([entry], self); }, 0); } }; this.unobserve = function(target) { for (var i = 0; i < targets.length; i = i + 1) { if (targets[i] === target) { targets.splice(i, 1); return; } } }; this.disconnect = function() { targets = []; cb = null; }; this.takeRecords = function() { return []; }; })"

        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installMessagingRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let defineCtorFromSource name source =
            let ctorBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit source |> normalize
            let protoBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
            setCtorPrototype ctorBits protoBits
            publishGlobal name ctorBits
            ctorBits, protoBits
        let ensureHiddenObjectBitsLocal targetBits =
            let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if isUsable existing then existing
            else
                let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                created
        let arrayLength arrBits =
            let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
            try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
        let arrayPush arrBits valueBits =
            let len = arrayLength arrBits
            Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits |> ignore
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
        let createArrayBits () = Js.Runtime.ObjectDef.arrayValue [||] |> normalize

        let _messageEventCtorBits, _messageEventProtoBits =
            defineCtorFromSource "MessageEvent" "(function MessageEvent(type, init) { this.type = type; this.data = init && init.data !== undefined ? init.data : null; this.origin = init && init.origin !== undefined ? init.origin : ''; this.source = init && init.source !== undefined ? init.source : null; this.lastEventId = ''; this.ports = []; this.bubbles = false; this.cancelable = false; this.defaultPrevented = false; this.timeStamp = 0; this.preventDefault = function() { this.defaultPrevented = true; }; this.stopPropagation = function() {}; this.stopImmediatePropagation = function() {}; })"

        let postMessageBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "postMessage" (fun _thisBits args ->
                let messageBits = if args.Length > 0 then normalize args.[0] else int64 Js.Value.Tagged.jsUndefined
                let messageEventCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "MessageEvent" |> normalize
                let initBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "data" messageBits)
                let originBits =
                    let locationBits = Js.Runtime.NetRuntime.getNamedProperty winBits "location" |> normalize
                    if isUsable locationBits then
                        let bits = Js.Runtime.NetRuntime.getNamedProperty locationBits "origin" |> normalize
                        if isUsable bits then bits else permanentStringBitsLocal ""
                    else permanentStringBitsLocal ""
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "origin" originBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "source" winBits)
                let evBits = Js.Runtime.ObjectDef.invokeMethod jit messageEventCtorBits (int64 Js.Value.Tagged.jsUndefined) [| permanentStringBitsLocal "message"; initBits |] |> normalize
                let winHiddenBits = ensureHiddenObjectBitsLocal winBits
                let pendingBits =
                    let bits = Js.Runtime.NetRuntime.getNamedProperty winHiddenBits "pmPending" |> normalize
                    if isUsable bits then bits
                    else let arrBits = createArrayBits () in ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winHiddenBits "pmPending" arrBits); arrBits
                arrayPush pendingBits evBits
                int64 Js.Value.Tagged.jsUndefined)
            |> normalize
        if isUsable winBits then
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "postMessage" postMessageBits)
        publishGlobal "postMessage" postMessageBits

        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

let private installWebSocketRuntimeSurface (jit: Js.Asm.Jit.JitCompiler) : unit =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsable bits =
            let bits = normalize bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        let functionProtoBits =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.FunctionProtoAddr)
            |> normalize
        let setCtorPrototype ctorBits protoBits =
            if isUsable ctorBits && isUsable protoBits then
                if isUsable functionProtoBits then
                    Js.Compile.BridgeClass.setProto (int32 ctorBits) (int32 functionProtoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" protoBits)
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe protoBits "constructor" ctorBits)
        let publishGlobal name bits =
            if isUsable bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsable winBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits name bits)
        let toSmiOrZero bits =
            let value = Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits))
            if value.IsSmi then value.ToSmi() else 0
        let getHiddenObjectBits targetBits =
            Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
            |> normalize
        let ensureHiddenObjectBits targetBits =
            let existing = getHiddenObjectBits targetBits
            if isUsable existing then existing
            else
                let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                Js.Compile.BridgeClass.syncAllocPtr()
                createdBits
        let getHiddenNamedProperty targetBits name =
            let hiddenBits = getHiddenObjectBits targetBits
            if isUsable hiddenBits then
                Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let setHiddenNamedProperty targetBits name valueBits =
            let hiddenBits = ensureHiddenObjectBits targetBits
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
        let setPublicNamedProperty targetBits name valueBits =
            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe targetBits name valueBits)
        let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let valueToStringBits bits =
            Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 (normalize bits)))
        let openWebSocketConnection (url: string) (protocols: string) =
            let id = nextWsId
            nextWsId <- nextWsId + 1
            let cts = new System.Threading.CancellationTokenSource()
            let ws = new System.Net.WebSockets.ClientWebSocket()
            if protocols <> "" then
                for p in protocols.Split(',') do
                    let p = p.Trim()
                    if p <> "" then
                        ws.Options.AddSubProtocol(p)
            let conn = { Socket = ws; Url = url; Protocols = ""; CancelSource = cts }
            wsConnections.[id] <- conn
            let wsId = id
            System.Threading.Tasks.Task.Run(fun () ->
                task {
                    try
                        let uri = System.Uri(url)
                        do! ws.ConnectAsync(uri, cts.Token)
                        conn.Protocols <- if ws.SubProtocol <> null then ws.SubProtocol else ""
                        wsEvents.Enqueue((wsId, WsOpen))
                        let buf = Array.zeroCreate<byte> 65536
                        let seg = System.ArraySegment<byte>(buf)
                        let sb = System.Text.StringBuilder()
                        let mutable running = true
                        while running && not cts.Token.IsCancellationRequested do
                            try
                                let! result = ws.ReceiveAsync(seg, cts.Token)
                                if result.MessageType = System.Net.WebSockets.WebSocketMessageType.Close then
                                    let code = if ws.CloseStatus.HasValue then int ws.CloseStatus.Value else 1000
                                    let reason = if ws.CloseStatusDescription <> null then ws.CloseStatusDescription else ""
                                    wsEvents.Enqueue((wsId, WsClose(code, reason)))
                                    running <- false
                                elif result.MessageType = System.Net.WebSockets.WebSocketMessageType.Text then
                                    let chunk = System.Text.Encoding.UTF8.GetString(buf, 0, result.Count)
                                    if result.EndOfMessage then
                                        if sb.Length > 0 then
                                            sb.Append(chunk) |> ignore
                                            wsEvents.Enqueue((wsId, WsMessage(sb.ToString())))
                                            sb.Clear() |> ignore
                                        else
                                            wsEvents.Enqueue((wsId, WsMessage(chunk)))
                                    else
                                        sb.Append(chunk) |> ignore
                                elif result.MessageType = System.Net.WebSockets.WebSocketMessageType.Binary then
                                    ()
                            with
                            | :? System.Threading.Tasks.TaskCanceledException -> running <- false
                            | :? System.OperationCanceledException -> running <- false
                            | ex ->
                                wsEvents.Enqueue((wsId, WsError(ex.Message)))
                                wsEvents.Enqueue((wsId, WsClose(1006, "")))
                                running <- false
                    with
                    | :? System.Threading.Tasks.TaskCanceledException -> ()
                    | :? System.OperationCanceledException -> ()
                    | ex ->
                        wsEvents.Enqueue((wsId, WsError(ex.Message)))
                        wsEvents.Enqueue((wsId, WsClose(1006, "")))
                } |> ignore) |> ignore
            id
        let priorWebSocketCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "WebSocket" |> normalize
        let webSocketProtoBits =
            if isUsable priorWebSocketCtorBits then
                Js.Runtime.NetRuntime.getNamedProperty priorWebSocketCtorBits "prototype" |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        let eventTargetCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "EventTarget" |> normalize
        let eventTargetProtoBits =
            if isUsable eventTargetCtorBits then
                Js.Runtime.NetRuntime.getNamedProperty eventTargetCtorBits "prototype" |> normalize
            else
                int64 Js.Value.Tagged.jsUndefined
        if isUsable webSocketProtoBits then
            if isUsable eventTargetProtoBits then
                Js.Compile.BridgeClass.setProto (int32 webSocketProtoBits) (int32 eventTargetProtoBits)
            let webSocketCtorBits =
                Js.Runtime.ObjectDef.defineMethodValue jit "WebSocket" (fun thisBits args ->
                    let urlBits =
                        if args.Length > 0 then normalize args.[0]
                        else permanentStringBits ""
                    let urlStr = valueToStringBits urlBits
                    let protocolStr =
                        if args.Length > 1 then
                            let protocolsBits = normalize args.[1]
                            if protocolsBits = int64 Js.Value.Tagged.jsUndefined
                               || protocolsBits = int64 Js.Value.Tagged.jsNull
                               || protocolsBits = 0L then
                                ""
                            else
                                let lengthBits = Js.Runtime.NetRuntime.getNamedProperty protocolsBits "length" |> normalize
                                let lengthValue = Js.Value.Tagged.JsValue.FromBits(int32 lengthBits)
                                if lengthValue.IsSmi then
                                    let count = max 0 (lengthValue.ToSmi())
                                    let parts =
                                        [ for i in 0 .. count - 1 do
                                            let partBits = Js.Runtime.NetRuntime.getNamedProperty protocolsBits (string i) |> normalize
                                            if partBits <> int64 Js.Value.Tagged.jsUndefined
                                               && partBits <> int64 Js.Value.Tagged.jsNull
                                               && partBits <> 0L then
                                                yield valueToStringBits partBits ]
                                    System.String.Join(",", parts)
                                else
                                    valueToStringBits protocolsBits
                        else
                            ""
                    let handle = openWebSocketConnection urlStr protocolStr
                    setHiddenNamedProperty thisBits "wsHandle" (int64 (Js.Value.Tagged.mkSmi handle))
                    setPublicNamedProperty thisBits "url" urlBits
                    setPublicNamedProperty thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 0))
                    setPublicNamedProperty thisBits "protocol" (permanentStringBits "")
                    setPublicNamedProperty thisBits "extensions" (permanentStringBits "")
                    setPublicNamedProperty thisBits "bufferedAmount" (int64 (Js.Value.Tagged.mkSmi 0))
                    setPublicNamedProperty thisBits "binaryType" (permanentStringBits "blob")
                    setPublicNamedProperty thisBits "onopen" (int64 Js.Value.Tagged.jsNull)
                    setPublicNamedProperty thisBits "onmessage" (int64 Js.Value.Tagged.jsNull)
                    setPublicNamedProperty thisBits "onclose" (int64 Js.Value.Tagged.jsNull)
                    setPublicNamedProperty thisBits "onerror" (int64 Js.Value.Tagged.jsNull)
                    let currentCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "WebSocket" |> normalize
                    let ctorHiddenBits = ensureHiddenObjectBits currentCtorBits
                    let registryBits =
                        let bits = Js.Runtime.NetRuntime.getNamedProperty ctorHiddenBits "wsRegistry" |> normalize
                        if isUsable bits then bits
                        else
                            let createdBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorHiddenBits "wsRegistry" createdBits)
                            createdBits
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe registryBits (string handle) thisBits)
                    int64 Js.Value.Tagged.jsUndefined)
                |> normalize
            setCtorPrototype webSocketCtorBits webSocketProtoBits
            publishGlobal "WebSocket" webSocketCtorBits
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit webSocketProtoBits "send" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
                let readyState = toSmiOrZero (Js.Runtime.NetRuntime.getNamedProperty thisBits "readyState")
                if readyState = 1 then
                    let handle = toSmiOrZero (getHiddenNamedProperty thisBits "wsHandle")
                    if handle > 0 then
                        match wsConnections.TryGetValue(handle) with
                        | true, conn ->
                            try
                                let data =
                                    if args.Length > 0 then
                                        Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                    else ""
                                let bytes = System.Text.Encoding.UTF8.GetBytes(data)
                                let seg = System.ArraySegment<byte>(bytes)
                                conn.Socket.SendAsync(seg, System.Net.WebSockets.WebSocketMessageType.Text, true, conn.CancelSource.Token)
                                    .GetAwaiter().GetResult()
                            with _ -> ()
                        | _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit webSocketProtoBits "close" Js.Runtime.ObjectDef.PropertyFlags.method_ (fun thisBits args ->
                let readyState = toSmiOrZero (Js.Runtime.NetRuntime.getNamedProperty thisBits "readyState")
                if readyState <> 2 && readyState <> 3 then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe thisBits "readyState" (int64 (Js.Value.Tagged.mkSmi 2)))
                    let handle = toSmiOrZero (getHiddenNamedProperty thisBits "wsHandle")
                    if handle > 0 then
                        match wsConnections.TryGetValue(handle) with
                        | true, conn ->
                            let code =
                                if args.Length > 0 then
                                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (normalize args[0]))
                                    if v.IsSmi then v.ToSmi() else 1000
                                else 1000
                            System.Threading.Tasks.Task.Run(fun () ->
                                task {
                                    try
                                        let statusCode = enum<System.Net.WebSockets.WebSocketCloseStatus>(code)
                                        do! conn.Socket.CloseAsync(statusCode, "", conn.CancelSource.Token)
                                    with _ -> ()
                                } |> ignore) |> ignore
                        | _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
            Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        ()

// ============================================================================
// Fetch async (fetch() with background HTTP)
// ============================================================================


let resetFetches () =
    fetchTasks.Clear()
    completedFetches.Clear()
    announcedFetchResponses.Clear()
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
            completedFetches.Enqueue((id, 0, task.Exception.InnerException.Message))
        else
            let (status, body) = task.Result
            completedFetches.Enqueue((id, status, body))
        totalFetchesCompleted <- totalFetchesCompleted + 1
    completed.Count > 0

let hasPendingFetches () = fetchTasks.Count > 0 || completedFetches.Count > 0

let resetTimers () =
    timerEntries.Clear()
    timerCallbacks.Clear()
    timerRafIds.Clear()
    timerIdleIds.Clear()
    totalTimersScheduled <- 0
    totalTimersFired <- 0

/// Sweep ready timers into ring.
let sweepTimersToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
        if timerEntries.Count = 0 then false
        else
            let now = System.DateTime.UtcNow
            let ready =
                timerEntries
                |> Seq.choose (fun kv -> if kv.Value.Expiry <= now then Some (kv.Key, kv.Value) else None)
                |> Seq.sortBy fst
                |> Seq.toList
            if List.isEmpty ready then false
            else
                let mutable wrote = false
                for (timerId, entry) in ready do
                    if Browser.NativeBridge.sendTimerFired region timerId (float (System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) then
                        wrote <- true
                        totalTimersFired <- totalTimersFired + 1
                        if entry.IsInterval then
                            timerEntries.[timerId] <- { entry with Expiry = now.AddMilliseconds(float entry.DelayMs) }
                        else
                            timerEntries.Remove(timerId) |> ignore
                wrote

/// Sweep completed fetches into ring. Moves from tasks→completedFetches, then writes IDs to ring.
let sweepFetchesToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    // First move completed tasks to the completed queue
    checkCompletedFetches () |> ignore
    if completedFetches.Count = 0 then false
    else
        // Write one FetchResponse ring event per completed fetch.
        // The body stays in completedFetches for $bc_fetch_status/$bc_fetch_body builtins.
        let mutable wrote = false
        for (id, _, _) in completedFetches |> Seq.toList do
            if announcedFetchResponses.Add(id) then
                Browser.NativeBridge.sendFetchResponse region id |> ignore
                wrote <- true
        wrote

/// Sweep pending WS events into ring. Returns true if any written.
/// Each ring message corresponds to one wsEvents queue entry, consumed in order by JS builtins.
let sweepWsEventsToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    if wsEvents.IsEmpty then false
    else
        let mutable count = 0
        // Write one ring event per queue entry. The data stays in wsEvents queue,
        // consumed by $bc_ws_event_data() during runtime event draining.
        for (handle, kind) in wsEvents.ToArray() do
            let subType =
                match kind with
                | WsOpen -> 1uy
                | WsMessage _ -> 2uy
                | WsClose _ -> 3uy
                | WsError _ -> 4uy
            Browser.NativeBridge.sendWsEvent region handle subType |> ignore
            count <- count + 1
        count > 0

// ============================================================================
// WebAssembly runtime state
// ============================================================================


let resetWasmInstances () =
    // Free pinned memory for each instance
    for kv in wasmInstances do
        match kv.Value.Runtime with
        | Some rt -> WasmEngine.Compile.freeRuntime rt
        | None -> ()
    wasmInstances.Clear()
    nextWasmInstanceId <- 1

let resetWebSockets () =
    for kv in wsConnections do
        try kv.Value.CancelSource.Cancel() with _ -> ()
        try kv.Value.Socket.Dispose() with _ -> ()
    wsConnections.Clear()
    wsEvents <- System.Collections.Concurrent.ConcurrentQueue<int * WsEventKind>()
    nextWsId <- 1

let hasPendingWebSocketEvents () = not wsEvents.IsEmpty

// ============================================================================
// Ring buffer event polling builtins + sweep/tick infrastructure
// ============================================================================

/// Sweep all async completions into the Browser→JS ring buffer.
let sweepAsyncToRing () : bool =
    let t = sweepTimersToRing ()
    let f = sweepFetchesToRing ()
    let w = sweepWsEventsToRing ()
    t || f || w

/// Check if there is any pending async work that might produce events.
let hasPendingWork () : bool =
    timerEntries.Count > 0
    || fetchTasks.Count > 0
    || completedFetches.Count > 0
    || not wsEvents.IsEmpty

let pendingWorkSummary () : string =
    sprintf "timers=%d/%d/%d fetch=%d/%d/%d/%d wsEvents=%b"
        timerEntries.Count
        totalTimersScheduled
        totalTimersFired
        fetchTasks.Count
        completedFetches.Count
        totalFetchesStarted
        totalFetchesCompleted
        (not wsEvents.IsEmpty)

/// Set the current shared region (called during bridge setup).
let setCurrentRegion (region: Browser.SharedMemory.SharedRegion) =
    currentRegion <- Some region

/// Drain queued async/browser events through the runtime-owned event edge.
let runTick () =
    try
        drainBrowserEventsImpl()
    with _ -> ()

let private hiddenArrayPendingCount (name: string) =
    try
        let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let windowBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
        if windowBits = int64 Js.Value.Tagged.jsUndefined || windowBits = int64 Js.Value.Tagged.jsNull || windowBits = 0L then
            0
        else
            let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
            if hiddenBits = int64 Js.Value.Tagged.jsUndefined || hiddenBits = int64 Js.Value.Tagged.jsNull || hiddenBits = 0L then
                0
            else
                let pendingBits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalize
                if pendingBits = int64 Js.Value.Tagged.jsUndefined || pendingBits = int64 Js.Value.Tagged.jsNull || pendingBits = 0L then
                    0
                else
                    let lenBits = Js.Runtime.NetRuntime.getNamedProperty pendingBits "length" |> normalize
                    let lenValue = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
                    if lenValue.IsSmi then lenValue.ToSmi() else 0
    with _ -> 0

let private registerRingEventBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    if ringBuiltinsRegistered then ()
    else
    ringBuiltinsRegistered <- true
    let undefBits = int64 Js.Value.Tagged.jsUndefined
    let permanentStringBits (s: string) =
        int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(s).Bits)
    let boolToCancelled (resultBits: int64) =
        let resultBits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue resultBits
        let value = Js.Value.Tagged.JsValue.FromBits(int32 resultBits)
        value.Bits = Js.Value.Tagged.jsFalse
    let readI32 (offset: int) =
        if offset >= 0 && offset + 4 <= currentPayload.Length then
            System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(currentPayload, offset, 4))
        else 0
    let readU16 (offset: int) =
        if offset >= 0 && offset + 2 <= currentPayload.Length then
            int (System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2)))
        else 0
    let readF32 (offset: int) =
        if offset >= 0 && offset + 4 <= currentPayload.Length then
            float (System.Runtime.InteropServices.MemoryMarshal.Read<float32>(System.ReadOnlySpan(currentPayload, offset, 4)))
        else 0.0
    let readEvString (offset: int) =
        if offset >= 0 && offset + 2 <= currentPayload.Length then
            let len = int (System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2)))
            if offset + 2 + len <= currentPayload.Length then
                System.Text.Encoding.UTF8.GetString(currentPayload, offset + 2, len)
            else ""
        else ""
    let invokeRuntimeDispatch (fnBits: int64) (args: int64 array) =
        let argsBits = Js.Runtime.ObjectDef.arrayValue args
        Js.Compile.Compile.invokeFnApplyManaged jit fnBits undefBits argsBits
        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
    let isFunctionBits bits =
        let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        bits <> 0L
        && bits <> int64 Js.Value.Tagged.jsUndefined
        && bits <> int64 Js.Value.Tagged.jsNull
        && (try Js.Value.Tagged.JsValue.FromBits(int32 bits).IsFunction with _ -> false)
    let invokeMethodIfPresent targetBits name (args: int64 array) =
        let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        if isFunctionBits fnBits then
            Some (Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
        else
            None
    let getArrayLength arrayBits =
        let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrayBits "length" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
        try
            let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits)
            if v.IsSmi then max 0 (v.ToSmi()) else 0
        with _ -> 0
    let mouseDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(subType, targetH, x, y, btn, mods) { var types = ['', 'mousedown', 'mouseup', 'mousemove', 'click', 'dblclick']; var type = types[subType | 0] || 'click'; var target = bridgeWrapNode(targetH | 0); if (!target) return true; var ev = new MouseEvent(type, { bubbles: true, cancelable: true, isTrusted: true, clientX: +x, clientY: +y, button: btn | 0, buttons: (type === 'mouseup') ? 0 : 1, ctrlKey: !!((mods | 0) & 1), shiftKey: !!((mods | 0) & 2), altKey: !!((mods | 0) & 4), metaKey: !!((mods | 0) & 8) }); return bridgeDispatchEvent(target, ev); })"
    let keyDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(subType, mods, keyStr) { var types = ['', 'keydown', 'keyup', 'keypress']; var type = types[subType | 0] || 'keydown'; var ev = new KeyboardEvent(type, { bubbles: true, cancelable: true, isTrusted: true, key: '' + keyStr, code: '' + keyStr, ctrlKey: !!((mods | 0) & 1), shiftKey: !!((mods | 0) & 2), altKey: !!((mods | 0) & 4), metaKey: !!((mods | 0) & 8) }); return bridgeDispatchEvent(document, ev); })"
    let focusDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "focusDispatch" (fun _ args ->
            let subType =
                if args.Length > 0 then
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (Js.Runtime.NetRuntime.normalizeForwardedHeapValue args[0]))
                    if v.IsInt32 then v.ToInt32() else 0
                else 0
            let targetH =
                if args.Length > 1 then
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (Js.Runtime.NetRuntime.normalizeForwardedHeapValue args[1]))
                    if v.IsInt32 then v.ToInt32() else 0
                else 0
            let target = Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getGlobalProperty "bridgeWrapNode" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue) 0L [| int64 (Js.Value.Tagged.mkSmi targetH) |] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            if target <> int64 Js.Value.Tagged.jsUndefined && target <> int64 Js.Value.Tagged.jsNull && target <> 0L then
                let mkEvent eventType bubbles =
                    let eventCtor = Js.Runtime.NetRuntime.getGlobalProperty "Event" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    let initBits = int64 (Js.Compile.BridgeClass.createObject 8)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (if bubbles then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "isTrusted" (int64 Js.Value.Tagged.jsTrue))
                    Js.Runtime.ObjectDef.invokeMethod jit eventCtor 0L [| int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(eventType).Bits); initBits |] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let dispatchBits = Js.Runtime.NetRuntime.getGlobalProperty "bridgeDispatchEvent" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                if subType = 1 then
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getGlobalProperty "documentActiveElementSet" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue) 0L [| target |])
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits 0L [| target; mkEvent "focusin" true |])
                else
                    let activeElement = Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getGlobalProperty "documentActiveElementGet" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue) 0L [||] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    let hostHandleFn = Js.Runtime.NetRuntime.getGlobalProperty "hostHandleOf" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    let activeHandle =
                        if activeElement <> int64 Js.Value.Tagged.jsUndefined && activeElement <> int64 Js.Value.Tagged.jsNull && activeElement <> 0L then
                            Js.Runtime.ObjectDef.invokeMethod jit hostHandleFn 0L [| activeElement |] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        else 0L
                    if activeHandle = int64 (Js.Value.Tagged.mkSmi targetH) then
                        ignore (Js.Runtime.ObjectDef.invokeMethod jit (Js.Runtime.NetRuntime.getGlobalProperty "documentActiveElementSet" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue) 0L [| int64 Js.Value.Tagged.jsNull |])
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits 0L [| target; mkEvent "focusout" true |])
                ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits 0L [| target; mkEvent (if subType = 1 then "focus" else "blur") false |])
            int64 Js.Value.Tagged.jsUndefined)
    let timerDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "timerDispatch" (fun _ args ->
            let timerId =
                if args.Length > 0 then
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (Js.Runtime.NetRuntime.normalizeForwardedHeapValue args.[0]))
                    if v.IsSmi then v.ToSmi() else 0
                else 0
            match timerCallbacks.TryGetValue timerId with
            | false, _ -> int64 Js.Value.Tagged.jsUndefined
            | true, callbackBits ->
                let callbackBits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue callbackBits
                let isRaf = timerRafIds.Contains timerId
                let isIdle = timerIdleIds.Contains timerId
                if not (timerEntries.ContainsKey timerId) then
                    timerCallbacks.Remove(timerId) |> ignore
                    timerRafIds.Remove(timerId) |> ignore
                    timerIdleIds.Remove(timerId) |> ignore
                let thisBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let argArray =
                    if isRaf then
                        let perfBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "performance" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        let nowBits =
                            let nowFn = Js.Runtime.NetRuntime.getNamedProperty perfBits "now" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if nowFn <> int64 Js.Value.Tagged.jsUndefined && (try Js.Value.Tagged.JsValue.FromBits(int32 nowFn).IsFunction with _ -> false) then
                                [| Js.Runtime.ObjectDef.invokeMethod jit nowFn perfBits [||] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue |]
                            else
                                [| int64 (Js.Value.Tagged.mkSmi 0) |]
                        nowBits
                    elif isIdle then
                        let idleBits = int64 (Js.Compile.BridgeClass.createObject 4) |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe idleBits "didTimeout" (int64 Js.Value.Tagged.jsFalse))
                        let timeRemainingBits =
                            Js.Runtime.ObjectDef.defineMethodValue jit "IdleDeadline.timeRemaining" (fun _ _ -> int64 (Js.Value.Tagged.mkSmi 50))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe idleBits "timeRemaining" timeRemainingBits)
                        [| idleBits |]
                    else
                        [||]
                try
                    ignore (Js.Runtime.ObjectDef.invokeMethod jit callbackBits thisBits argArray)
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined)
    let fetchDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "fetchReadyDispatch" (fun _ args ->
            let fetchId =
                if args.Length > 0 then
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 (Js.Runtime.NetRuntime.normalizeForwardedHeapValue args.[0]))
                    if v.IsSmi then v.ToSmi() else 0
                else 0
            let windowBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let hiddenBits =
                Js.Runtime.NetRuntime.tryGetHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let waitingBits =
                if hiddenBits <> int64 Js.Value.Tagged.jsUndefined && hiddenBits <> int64 Js.Value.Tagged.jsNull && hiddenBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty hiddenBits "fetchWaiting" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else int64 Js.Value.Tagged.jsUndefined
            let entryBits =
                if waitingBits <> int64 Js.Value.Tagged.jsUndefined && waitingBits <> int64 Js.Value.Tagged.jsNull && waitingBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty waitingBits (string fetchId) |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else int64 Js.Value.Tagged.jsUndefined
            if entryBits <> int64 Js.Value.Tagged.jsUndefined && entryBits <> int64 Js.Value.Tagged.jsNull && entryBits <> 0L then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe waitingBits (string fetchId) (int64 Js.Value.Tagged.jsUndefined))
                let (statusBits, bodyBits) =
                    if completedFetches.Count > 0 then
                        let (completedId, status, body) = completedFetches.Dequeue()
                        announcedFetchResponses.Remove(completedId) |> ignore
                        (int64 (Js.Value.Tagged.mkSmi status), permanentStringBits body)
                    else
                        (int64 (Js.Value.Tagged.mkSmi 0), permanentStringBits "")
                let urlBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "url" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let callbackArgBits =
                    if statusBits > int64 (Js.Value.Tagged.mkSmi 0) then
                        let responseCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Response" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        if isFunctionBits responseCtorBits then
                            let initBits = int64 (Js.Compile.BridgeClass.createObject 4) |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "status" statusBits)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "url" urlBits)
                            Js.Runtime.ObjectDef.invokeMethod jit responseCtorBits undefBits [| bodyBits; initBits |]
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        else bodyBits
                    else
                        let typeErrorCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "TypeError" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        if isFunctionBits typeErrorCtorBits then
                            Js.Runtime.ObjectDef.invokeMethod jit typeErrorCtorBits undefBits [| bodyBits |]
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        else bodyBits
                let callbackBits =
                    if statusBits > int64 (Js.Value.Tagged.mkSmi 0) then
                        Js.Runtime.NetRuntime.getNamedProperty entryBits "resolve" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else
                        Js.Runtime.NetRuntime.getNamedProperty entryBits "reject" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                if isFunctionBits callbackBits then
                    try
                        Js.Runtime.ObjectDef.invokeMethod jit callbackBits undefBits [| callbackArgBits |] |> ignore
                    with _ -> ()
            undefBits)
    let customDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(targetH, custName) { var custTarget = bridgeWrapNode(targetH | 0); if (!custTarget) return true; var custEv = Event('' + custName, { bubbles: true, cancelable: true, isTrusted: true }); return bridgeDispatchEvent(custTarget, custEv); })"
    let wsDispatchBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "wsDispatch" (fun _ args ->
            let toSmiOrZero bits =
                let v = Js.Value.Tagged.JsValue.FromBits(int32 (Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits))
                if v.IsSmi then v.ToSmi() else 0
            let handle = if args.Length > 0 then toSmiOrZero args[0] else 0
            let ctorBits = Js.Runtime.NetRuntime.getGlobalProperty "WebSocket" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let ctorHiddenBits =
                if ctorBits <> undefBits && ctorBits <> 0L then
                    Js.Runtime.NetRuntime.tryGetHiddenSlot ctorBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else undefBits
            let registryBits =
                if ctorHiddenBits <> undefBits && ctorHiddenBits <> int64 Js.Value.Tagged.jsNull && ctorHiddenBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty ctorHiddenBits "wsRegistry"
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else undefBits
            let wsBits =
                if registryBits <> undefBits && registryBits <> int64 Js.Value.Tagged.jsNull && registryBits <> 0L then
                    Js.Runtime.NetRuntime.getNamedProperty registryBits (string handle)
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else undefBits
            let wsHiddenBits =
                if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                    Js.Runtime.NetRuntime.tryGetHiddenSlot wsBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else undefBits
            let dispatchBits = Js.Runtime.NetRuntime.getGlobalProperty "bridgeDispatchEvent" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let invokeDispatch targetBits evBits =
                if isFunctionBits dispatchBits && targetBits <> undefBits && targetBits <> int64 Js.Value.Tagged.jsNull && targetBits <> 0L then
                    Js.Runtime.ObjectDef.invokeMethod jit dispatchBits undefBits [| targetBits; evBits |] |> ignore
            let makeInitBits () =
                let initBits = int64 (Js.Compile.BridgeClass.createObject 4) |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                initBits
            let makeEventBits ctorName evType extra =
                let ctorBits = Js.Runtime.NetRuntime.getGlobalProperty ctorName |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                if isFunctionBits ctorBits then
                    let initBits = makeInitBits ()
                    extra initBits
                    Js.Runtime.ObjectDef.invokeMethod jit ctorBits undefBits [| permanentStringBits evType; initBits |]
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                else undefBits
            match wsEvents.TryDequeue() with
            | true, (queuedHandle, kind) ->
                let effectiveHandle = if handle > 0 then handle else queuedHandle
                let wsBits =
                    if effectiveHandle = handle then wsBits
                    elif registryBits <> undefBits && registryBits <> int64 Js.Value.Tagged.jsNull && registryBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty registryBits (string effectiveHandle)
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else undefBits
                let wsHiddenBits =
                    if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                        Js.Runtime.NetRuntime.tryGetHiddenSlot wsBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else undefBits
                match kind with
                | WsOpen ->
                    if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe wsBits "readyState" (int64 (Js.Value.Tagged.mkSmi 1)))
                        match wsConnections.TryGetValue(effectiveHandle) with
                        | true, conn -> ignore (Js.Runtime.NetRuntime.setNamedPropertySafe wsBits "protocol" (permanentStringBits conn.Protocols))
                        | _ -> ()
                        let evBits = makeEventBits "Event" "open" ignore
                        invokeDispatch wsBits evBits
                | WsMessage msg ->
                    if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                        let evBits =
                            makeEventBits "MessageEvent" "message" (fun initBits ->
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "data" (permanentStringBits msg))
                                let originBits = Js.Runtime.NetRuntime.getNamedProperty wsBits "url" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "origin" originBits))
                        invokeDispatch wsBits evBits
                | WsClose (code, reason) ->
                    if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe wsBits "readyState" (int64 (Js.Value.Tagged.mkSmi 3)))
                        let evBits =
                            makeEventBits "CloseEvent" "close" (fun initBits ->
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "code" (int64 (Js.Value.Tagged.mkSmi code)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "reason" (permanentStringBits reason))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "wasClean" (if code = 1000 then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse)))
                        invokeDispatch wsBits evBits
                        if registryBits <> undefBits && registryBits <> int64 Js.Value.Tagged.jsNull && registryBits <> 0L then
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe registryBits (string effectiveHandle) undefBits)
                        if wsHiddenBits <> undefBits && wsHiddenBits <> int64 Js.Value.Tagged.jsNull && wsHiddenBits <> 0L then
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe wsHiddenBits "wsHandle" (int64 (Js.Value.Tagged.mkSmi 0)))
                | WsError msg ->
                    if wsBits <> undefBits && wsBits <> int64 Js.Value.Tagged.jsNull && wsBits <> 0L then
                        let evBits =
                            makeEventBits "Event" "error" (fun initBits ->
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "message" (permanentStringBits msg)))
                        invokeDispatch wsBits evBits
            | _ -> ()
            undefBits)
    let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
    let idbDrainBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "idbDrain" (fun _thisBits _args ->
            let windowBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
            let hiddenBits =
                let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
                if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> int64 Js.Value.Tagged.jsNull && existing <> 0L then existing
                else
                    let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    Js.Runtime.NetRuntime.setHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                    created
            let pendingBits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits "idbPending" |> normalize
            let getLen arrBits =
                let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            if pendingBits <> int64 Js.Value.Tagged.jsUndefined && pendingBits <> int64 Js.Value.Tagged.jsNull && pendingBits <> 0L then
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "idbPending" (Js.Runtime.ObjectDef.arrayValue [||] |> normalize))
                let pendingLen = getLen pendingBits
                for i = 0 to pendingLen - 1 do
                    let entryBits = Js.Runtime.Builtins.obj_get_by_val pendingBits (int64 (Js.Value.Tagged.mkSmi i)) |> normalize
                    let reqBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "req" |> normalize
                    let entryTypeBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "type" |> normalize
                    let entryType = try let v = Js.Value.Tagged.JsValue.FromBits(int32 entryTypeBits) in if v.IsInt32 then v.ToInt32() else 0 with _ -> 0
                    let fire name initBits =
                        let fnBits = Js.Runtime.NetRuntime.getNamedProperty reqBits name |> normalize
                        if fnBits <> int64 Js.Value.Tagged.jsUndefined && fnBits <> int64 Js.Value.Tagged.jsNull then
                            try ignore (Js.Runtime.ObjectDef.invokeMethod jit fnBits reqBits [| initBits |]) with _ -> ()
                    if entryType = 99 then
                        let upgradeBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "type" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("upgradeneeded").Bits)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "target" reqBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "oldVersion" (Js.Runtime.NetRuntime.getNamedProperty entryBits "ov" |> normalize))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe upgradeBits "newVersion" (Js.Runtime.NetRuntime.getNamedProperty entryBits "nv" |> normalize))
                        fire "onupgradeneeded" upgradeBits
                        let txhBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "txh" |> normalize
                        if txhBits <> int64 Js.Value.Tagged.jsUndefined && txhBits <> int64 Js.Value.Tagged.jsNull then
                            try
                                let txh = let v = Js.Value.Tagged.JsValue.FromBits(int32 txhBits) in if v.IsInt32 then v.ToInt32() else 0
                                match idbTransactions.TryGetValue(txh) with
                                | true, tx -> Storage.IndexedDb.commit tx |> ignore
                                | _ -> ()
                            with _ -> ()
                        let successBits = int64 (Js.Compile.BridgeClass.createObject 6) |> normalize
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe successBits "type" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("success").Bits)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe successBits "target" reqBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe successBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe successBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                        fire "onsuccess" successBits
                    else
                        let okBits = Js.Runtime.NetRuntime.getNamedProperty entryBits "ok" |> normalize
                        let eventBits = int64 (Js.Compile.BridgeClass.createObject 6) |> normalize
                        let isOk = okBits = int64 Js.Value.Tagged.jsTrue
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "type" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(if isOk then "success" else "error").Bits)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "target" reqBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "bubbles" (if isOk then int64 Js.Value.Tagged.jsFalse else int64 Js.Value.Tagged.jsTrue))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe eventBits "cancelable" (if isOk then int64 Js.Value.Tagged.jsFalse else int64 Js.Value.Tagged.jsTrue))
                        fire (if isOk then "onsuccess" else "onerror") eventBits
            int64 Js.Value.Tagged.jsUndefined)
    let postMessageDrainBits =
        Js.Runtime.ObjectDef.defineMethodValue jit "postMessageDrain" (fun _thisBits _args ->
            let windowBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
            let hiddenBits =
                let existing = Js.Runtime.NetRuntime.tryGetHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalize
                if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> int64 Js.Value.Tagged.jsNull && existing <> 0L then existing
                else
                    let created = int64 (Js.Compile.BridgeClass.createObject 8) |> normalize
                    Js.Runtime.NetRuntime.setHiddenSlot windowBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject created
                    created
            let getLen arrBits =
                let lenBits = Js.Runtime.NetRuntime.getNamedProperty arrBits "length" |> normalize
                try let v = Js.Value.Tagged.JsValue.FromBits(int32 lenBits) in if v.IsInt32 then max 0 (v.ToInt32()) else 0 with _ -> 0
            let mutable pendingBits = Js.Runtime.NetRuntime.getNamedProperty hiddenBits "pmPending" |> normalize
            if pendingBits = int64 Js.Value.Tagged.jsUndefined || pendingBits = int64 Js.Value.Tagged.jsNull || pendingBits = 0L then
                pendingBits <- Js.Runtime.ObjectDef.arrayValue [||] |> normalize
                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "pmPending" pendingBits)
            let mutable keepDraining = true
            while keepDraining do
                let batchBits = pendingBits
                let batchLen = getLen batchBits
                if batchLen <= 0 then
                    keepDraining <- false
                else
                    pendingBits <- Js.Runtime.ObjectDef.arrayValue [||] |> normalize
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "pmPending" pendingBits)
                    for idx = 0 to batchLen - 1 do
                        let evBits = Js.Runtime.Builtins.obj_get_by_val batchBits (int64 (Js.Value.Tagged.mkSmi idx)) |> normalize
                        try
                            let dispatchBits = Js.Runtime.NetRuntime.getGlobalProperty "bridgeDispatchEvent" |> normalize
                            if dispatchBits <> int64 Js.Value.Tagged.jsUndefined && dispatchBits <> int64 Js.Value.Tagged.jsNull then
                                ignore (Js.Runtime.ObjectDef.invokeMethod jit dispatchBits (int64 Js.Value.Tagged.jsUndefined) [| windowBits; evBits |])
                        with _ -> ()
            int64 Js.Value.Tagged.jsUndefined)

    let dispatchCurrentEventType (eventType: int) =
        lastEventDefaultPrevented <- false
        match eventType with
        | 16 ->
            let resultBits =
                invokeRuntimeDispatch mouseDispatchBits
                    [|
                        int64 (Js.Value.Tagged.mkSmi (readU16 0))
                        int64 (Js.Value.Tagged.mkSmi (readI32 6))
                        int64 ((Js.Value.Tagged.ofDouble (readF32 14)).Bits)
                        int64 ((Js.Value.Tagged.ofDouble (readF32 18)).Bits)
                        int64 (Js.Value.Tagged.mkSmi (readU16 22))
                        int64 (Js.Value.Tagged.mkSmi (readU16 24))
                    |]
            if boolToCancelled resultBits then
                lastEventDefaultPrevented <- true
        | 17 ->
            let resultBits =
                invokeRuntimeDispatch keyDispatchBits
                    [|
                        int64 (Js.Value.Tagged.mkSmi (readU16 0))
                        int64 (Js.Value.Tagged.mkSmi (readU16 16))
                        permanentStringBits (readEvString 18)
                    |]
            if boolToCancelled resultBits then
                lastEventDefaultPrevented <- true
        | 18 ->
            invokeRuntimeDispatch focusDispatchBits
                [|
                    int64 (Js.Value.Tagged.mkSmi (readU16 0))
                    int64 (Js.Value.Tagged.mkSmi (readI32 6))
                |]
            |> ignore
        | 23 ->
            invokeRuntimeDispatch timerDispatchBits [| int64 (Js.Value.Tagged.mkSmi (readI32 0)) |] |> ignore
        | 24 ->
            let resultBits =
                invokeRuntimeDispatch customDispatchBits
                    [|
                        int64 (Js.Value.Tagged.mkSmi (readI32 4))
                        permanentStringBits (readEvString 12)
                    |]
            if boolToCancelled resultBits then
                lastEventDefaultPrevented <- true
        | 96 ->
            invokeRuntimeDispatch fetchDispatchBits [| int64 (Js.Value.Tagged.mkSmi (readI32 0)) |] |> ignore
        | 98 ->
            invokeRuntimeDispatch wsDispatchBits
                [|
                    int64 (Js.Value.Tagged.mkSmi (readI32 0))
                    int64 (Js.Value.Tagged.mkSmi (readI32 4))
                |]
            |> ignore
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
                | 16 | 17 | 18 | 23 | 24 | 96 | 98 -> dispatchCurrentEventType evType
                | _ -> ()
                evType <- nextEventType ()
            invokeRuntimeDispatch idbDrainBits [||] |> ignore
            invokeRuntimeDispatch postMessageDrainBits [||] |> ignore)

// ============================================================================
// Video builtins ($bc_vid_*)
// ============================================================================

let mutable private videoBuiltinsRegistered = false
let mutable private videoSessionByHandle = System.Collections.Generic.Dictionary<int, int>()
let mutable private nextVideoSessionId = 0
let mutable private mseBuffers = System.Collections.Generic.Dictionary<int, Platform.VideoDecode.DataBuffer>()
let mutable private nextMseId = 1

let private resetVideoState () =
    videoSessionByHandle.Clear()
    nextVideoSessionId <- 0
    mseBuffers.Clear()
    nextMseId <- 1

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
    let playlistText = Browser.NetworkService.fetchString playlistUrl
    let (urls, isMaster) = parseM3u8 playlistText playlistUrl
    let segmentUrls =
        if isMaster && urls.Length > 0 then
            // Master playlist — fetch first variant
            let variantText = Browser.NetworkService.fetchString urls.[0]
            let (segs, _) = parseM3u8 variantText urls.[0]
            segs
        else urls
    for segUrl in segmentUrls do
        let (bytes, _ct) = Browser.NetworkService.fetchBytesWithContentType segUrl
        Platform.VideoDecode.writeDataBuffer dataBuf bytes 0 bytes.Length
    Platform.VideoDecode.finishDataBuffer dataBuf

let private registerVideoTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if videoBuiltinsRegistered then ()
    else
    videoBuiltinsRegistered <- true
    let domFloat = Js.Compile.Compile.domFloat
    let domInt = Js.Compile.Compile.domInt
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString
    let reg0 = Js.Compile.Compile.registerDomBuiltin0
    let reg1 = Js.Compile.Compile.registerDomBuiltin1
    let reg2 = Js.Compile.Compile.registerDomBuiltin2
    let traceMse = System.Environment.GetEnvironmentVariable("JS_TRACE_MSE") = "1"
    let inline mseLog fmt =
        Printf.kprintf (fun s ->
            if traceMse then
                eprintfn "%s" s) fmt
    let mutable mseOpenCalls = 0
    let mutable mseBeginCalls = 0
    let mutable mseFlushCalls = 0
    let mutable vidPlayCalls = 0

    // $bc_vid_open(handle, path) — open video source, create session (idempotent per handle)
    reg2 jit "bc_vid_open" (Js.Compile.Compile.DomBinaryDelegate(fun handleBits pathBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            let path = domValueToString pathBits
            if videoSessionByHandle.ContainsKey(handle) then
                domUndefined()
            else
            let sessionId = nextVideoSessionId
            nextVideoSessionId <- nextVideoSessionId + 1
            videoSessionByHandle.[handle] <- sessionId

            let isHls =
                let lower = path.ToLowerInvariant()
                let idx = lower.IndexOf(".m3u8")
                idx >= 0 && (idx + 5 >= lower.Length || lower.[idx + 5] = '?' || lower.[idx + 5] = '#')

            if isHls then
                // HLS: parse playlist, download segments into data buffer
                try
                    let dataBuf = Platform.VideoDecode.createDataBuffer (256 * 1024 * 1024)
                    Platform.VideoDecode.openVideoStream sessionId handle dataBuf
                    let buf = dataBuf
                    System.Threading.Tasks.Task.Run(fun () ->
                        try hlsDownload path buf
                        with ex ->
                            eprintfn "[hls] download error: %s" ex.Message
                            Platform.VideoDecode.errorDataBuffer buf
                    ) |> ignore
                with ex ->
                    eprintfn "[hls] setup failed: %s" ex.Message
            elif path.StartsWith("http://") || path.StartsWith("https://") then
                // HTTP progressive streaming
                try
                    let dataBuf = Platform.VideoDecode.createDataBuffer (64 * 1024 * 1024)
                    Platform.VideoDecode.openVideoStream sessionId handle dataBuf
                    let buf = dataBuf
                    System.Threading.Tasks.Task.Run(fun () ->
                        try
                            use client = new System.Net.Http.HttpClient()
                            client.Timeout <- System.TimeSpan.FromSeconds(60.0)
                            use response = client.Send(new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, path))
                            use stream = response.Content.ReadAsStream()
                            let chunk = Array.zeroCreate<byte> 65536
                            let mutable n = 1
                            while n > 0 do
                                n <- stream.Read(chunk, 0, chunk.Length)
                                if n > 0 then
                                    Platform.VideoDecode.writeDataBuffer buf chunk 0 n
                            Platform.VideoDecode.finishDataBuffer buf
                        with ex ->
                            eprintfn "[vid] stream download error: %s" ex.Message
                            Platform.VideoDecode.errorDataBuffer buf
                    ) |> ignore
                with ex ->
                    eprintfn "[vid] stream setup failed: %s" ex.Message
            else
                // Local file
                let filePath =
                    if path.StartsWith("file://") then
                        try System.Uri(path).LocalPath with _ -> path
                    else path
                if filePath <> "" then
                    Platform.VideoDecode.openVideo sessionId handle filePath
            domUndefined()
        with _ -> domUndefined()))

    // $bc_vid_play(handle) — start playback
    reg1 jit "bc_vid_play" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            vidPlayCalls <- vidPlayCalls + 1
            mseLog "[mse] bc_vid_play call=%d handle=%d" vidPlayCalls handle
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> Platform.VideoDecode.play sid
            | _ -> ()
            domUndefined()
        with _ -> domUndefined()))

    // $bc_vid_pause(handle) — pause
    reg1 jit "bc_vid_pause" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> Platform.VideoDecode.pause sid
            | _ -> ()
            domUndefined()
        with _ -> domUndefined()))

    // $bc_vid_getCurrentTime(handle) → float seconds
    reg1 jit "bc_vid_getCurrentTime" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> domFloat (Platform.VideoDecode.getCurrentTime sid)
            | _ -> domFloat 0.0
        with _ -> domFloat 0.0))

    // $bc_vid_getDuration(handle) → float seconds
    reg1 jit "bc_vid_getDuration" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> domFloat (Platform.VideoDecode.getDuration sid)
            | _ -> domFloat 0.0
        with _ -> domFloat 0.0))

    // $bc_vid_getReadyState(handle) → int 0-4
    reg1 jit "bc_vid_getReadyState" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> domInt (Platform.VideoDecode.getReadyState sid)
            | _ -> domInt 0
        with _ -> domInt 0))

    // $bc_vid_getPaused(handle) → bool
    reg1 jit "bc_vid_getPaused" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid ->
                if Platform.VideoDecode.isPaused sid then
                    int64 Js.Value.Tagged.jsTrue
                else
                    int64 Js.Value.Tagged.jsFalse
            | _ -> int64 Js.Value.Tagged.jsTrue
        with _ -> int64 Js.Value.Tagged.jsTrue))

    // $bc_vid_getVideoWidth(handle) → int
    reg1 jit "bc_vid_getVideoWidth" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> domInt (Platform.VideoDecode.getVideoWidth sid)
            | _ -> domInt 0
        with _ -> domInt 0))

    // $bc_vid_getVideoHeight(handle) → int
    reg1 jit "bc_vid_getVideoHeight" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            match videoSessionByHandle.TryGetValue(handle) with
            | true, sid -> domInt (Platform.VideoDecode.getVideoHeight sid)
            | _ -> domInt 0
        with _ -> domInt 0))

    // ---- MSE builtins ----

    // $bc_mse_open(handle) → MSE ID (creates data buffer, defers stream open to first append)
    reg1 jit "bc_mse_open" (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if jv.IsSmi then jv.ToSmi() else 0
            let mseId = nextMseId
            nextMseId <- nextMseId + 1
            mseOpenCalls <- mseOpenCalls + 1
            let dataBuf = Platform.VideoDecode.createDataBuffer (256 * 1024 * 1024)
            mseBuffers.[mseId] <- dataBuf
            // Store handle for deferred open (done on first append when data is available)
            if not (videoSessionByHandle.ContainsKey(handle)) then
                let sessionId = nextVideoSessionId
                nextVideoSessionId <- nextVideoSessionId + 1
                videoSessionByHandle.[handle] <- sessionId
                // Don't open yet — openVideoStream blocks until ffmpeg can probe format.
                // Store session with Loading state; first append triggers open on background thread.
                Platform.VideoDecode.openVideoDeferred sessionId handle dataBuf
            mseLog "[mse] open call=%d handle=%d mseId=%d hasSession=%b"
                mseOpenCalls handle mseId (videoSessionByHandle.ContainsKey(handle))
            domInt mseId
        with _ -> domInt 0))

    // $bc_mse_append(mseId, dataStr) → append bytes from string (fallback path)
    reg2 jit "bc_mse_append" (Js.Compile.Compile.DomBinaryDelegate(fun mseIdBits dataBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits)
            let mseId = if jv.IsSmi then jv.ToSmi() else 0
            let s = domValueToString dataBits
            match mseBuffers.TryGetValue(mseId) with
            | true, buf ->
                let bytes = Array.init s.Length (fun i -> byte (int s.[i] &&& 0xFF))
                Platform.VideoDecode.writeDataBuffer buf bytes 0 bytes.Length
                if buf.WriteOffset > 0L then
                    for kvp in videoSessionByHandle do
                        let sid = kvp.Value
                        match Platform.VideoDecode.getSessionState sid with
                        | Some (Platform.VideoDecode.Loading, 0) ->
                            Platform.VideoDecode.triggerDeferredOpen sid
                        | _ -> ()
            | _ -> ()
            domUndefined()
        with _ -> domUndefined()))

    // MSE byte buffer: accumulates bytes from $bc_mse_push_byte, flushed by $bc_mse_flush
    let mseByteBuf = ResizeArray<byte>(65536)
    let mutable mseByteBufId = 0

    // $bc_mse_begin(mseId) → start accumulating bytes for this session
    reg1 jit "bc_mse_begin" (Js.Compile.Compile.DomUnaryDelegate(fun mseIdBits ->
        let jv = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits)
        mseByteBufId <- if jv.IsSmi then jv.ToSmi() else 0
        mseByteBuf.Clear()
        mseBeginCalls <- mseBeginCalls + 1
        if traceMse && (mseBeginCalls <= 12 || mseBeginCalls % 100 = 0) then
            eprintfn "[mse] begin call=%d mseId=%d" mseBeginCalls mseByteBufId
        domUndefined()))

    // $bc_mse_push(byteValue) → push one byte to buffer
    reg1 jit "bc_mse_push" (Js.Compile.Compile.DomUnaryDelegate(fun byteBits ->
        let jv = Js.Value.Tagged.JsValue.FromBits(int32 byteBits)
        let b = if jv.IsSmi then byte (jv.ToSmi() &&& 0xFF) else 0uy
        mseByteBuf.Add(b)
        domUndefined()))

    // $bc_mse_flush() → write accumulated bytes to DataBuffer
    reg0 jit "bc_mse_flush" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        try
            let flushedBytes = mseByteBuf.Count
            match mseBuffers.TryGetValue(mseByteBufId) with
            | true, buf ->
                let bytes = mseByteBuf.ToArray()
                Platform.VideoDecode.writeDataBuffer buf bytes 0 bytes.Length
                if buf.WriteOffset > 0L then
                    for kvp in videoSessionByHandle do
                        let sid = kvp.Value
                        match Platform.VideoDecode.getSessionState sid with
                        | Some (Platform.VideoDecode.Loading, 0) ->
                            Platform.VideoDecode.triggerDeferredOpen sid
                        | _ -> ()
            | _ -> ()
            mseByteBuf.Clear()
            mseFlushCalls <- mseFlushCalls + 1
            if traceMse && (mseFlushCalls <= 20 || mseFlushCalls % 200 = 0) then
                eprintfn "[mse] flush call=%d mseId=%d bytes=%d" mseFlushCalls mseByteBufId flushedBytes
            domUndefined()
        with _ -> domUndefined()))

    // $bc_mse_load_url(mseId, url) → download URL directly into data buffer (binary-safe)
    // Writes all data + finishes buffer + opens stream synchronously
    reg2 jit "bc_mse_load_url" (Js.Compile.Compile.DomBinaryDelegate(fun mseIdBits urlBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits)
            let mseId = if jv.IsSmi then jv.ToSmi() else 0
            let url = domValueToString urlBits
            match mseBuffers.TryGetValue(mseId) with
            | true, buf ->
                let (bytes, _ct) = Browser.NetworkService.fetchBytesWithContentType url
                Platform.VideoDecode.writeDataBuffer buf bytes 0 bytes.Length
                Platform.VideoDecode.finishDataBuffer buf
                for kvp in videoSessionByHandle do
                    let sid = kvp.Value
                    match Platform.VideoDecode.getSessionState sid with
                    | Some (Platform.VideoDecode.Loading, 0) ->
                        Platform.VideoDecode.triggerDeferredOpen sid
                    | _ -> ()
            | _ -> ()
            domUndefined()
        with ex ->
            eprintfn "[mse-load] error: %s" ex.Message
            domUndefined()))

    // $bc_mse_end(mseId) → signal end of stream
    reg1 jit "bc_mse_end" (Js.Compile.Compile.DomUnaryDelegate(fun mseIdBits ->
        try
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 mseIdBits)
            let mseId = if jv.IsSmi then jv.ToSmi() else 0
            match mseBuffers.TryGetValue(mseId) with
            | true, buf -> Platform.VideoDecode.finishDataBuffer buf
            | _ -> ()
            domUndefined()
        with _ -> domUndefined()))

// ============================================================================
// performance/crypto runtime state
// ============================================================================

let private perfStopwatch = System.Diagnostics.Stopwatch()

// ============================================================================
// IndexedDB runtime helpers
// ============================================================================


/// Helper: look up store+tx from a store handle
let private lookupStoreAndTx (storeHandle: int) =
    match idbObjectStores.TryGetValue(storeHandle) with
    | true, (txHandle, storeName) ->
        match idbTransactions.TryGetValue(txHandle) with
        | true, tx -> Some (tx, storeName)
        | _ -> None
    | _ -> None

/// Helper: parse store names from a JIT value (string or array)
let private parseStoreNames (storeNamesVal: int64) : string list =
    let compressed = int32 storeNamesVal
    if Js.Value.Tagged.isHeap compressed then
        let ptr = nativeint (Js.Value.Tagged.heapAbsolute compressed)
        let tag = System.Runtime.InteropServices.Marshal.ReadByte(ptr)
        if int tag = 4 then  // Array
            let len = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 4n)
            [ for i in 0..len-1 do
                let elemBits = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + nativeint (8 + i * 4))
                yield Js.Compile.Compile.domValueToString (int64 elemBits) ]
        elif int tag = 1 then  // String
            let heap = Js.Runtime.Heap.get()
            [heap.ReadString(ptr)]
        else []
    else
        let s = Js.Compile.Compile.domValueToString storeNamesVal
        [s]

/// Helper: build a JS array on the heap from a list of int32 element bits
let private buildJsArray (elements: int32 list) : int64 =
    Js.Compile.BridgeClass.syncHeapFromContext()
    let arrBits =
        elements
        |> List.map int64
        |> List.toArray
        |> Js.Runtime.ObjectDef.arrayValue
    Js.Compile.BridgeClass.syncAllocPtr()
    arrBits

/// Helper: parse optional key range argument
let private parseOptionalRange (queryBits: int64) : Storage.StorageKey.KeyRange option =
    let compressed = int32 queryBits
    if compressed = Js.Value.Tagged.jsUndefined || compressed = Js.Value.Tagged.jsNull then None
    else Some (jitToKeyRange queryBits)

/// Helper: parse optional count argument
let private parseOptionalCount (countBits: int64) : int option =
    let cb = int32 countBits
    if cb = Js.Value.Tagged.jsUndefined || cb = Js.Value.Tagged.jsNull then None
    elif Js.Value.Tagged.isSmi cb then Some (Js.Value.Tagged.smiValue cb)
    else None

// ============================================================================
// Bulk DOM query builtins ($bridge_queryByClass, $bridge_queryByTag, $bridge_queryAll)
// ============================================================================

let mutable private bulkQueryBuiltinsRegistered = false
let mutable private bulkQueryHandles : Browser.NativeBridge.HandleTable option = None
let mutable private bulkQueryRoot : Browser.MutableDom.DomNode option = None

let setBulkQueryContext (ht: Browser.NativeBridge.HandleTable) (root: Browser.MutableDom.DomNode) =
    bulkQueryHandles <- Some ht
    bulkQueryRoot <- Some root

let private bulkQueryCollect (rootHandle: int) (nodes: Browser.MutableDom.DomNode list) : int64 =
    match bulkQueryHandles with
    | Some ht ->
        let handleIds = nodes |> List.map (fun node -> Js.Value.Tagged.mkSmi (ht.GetOrAllocate(node)))
        Js.Compile.BridgeClass.syncHeapFromContext()
        buildJsArray handleIds
    | None ->
        Js.Compile.BridgeClass.syncHeapFromContext()
        buildJsArray []

let private registerBulkQueryTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if bulkQueryBuiltinsRegistered then ()
    else
    bulkQueryBuiltinsRegistered <- true
    let domValueToString = Js.Compile.Compile.domValueToString
    let domValueToInt32 = Js.Compile.Compile.domValueToInt32
    let reg2 = Js.Compile.Compile.registerDomBuiltin2

    // $bridge_queryByClass(rootHandle, className) → JS array of SMI handles
    reg2 jit "bridge_queryByClass" (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleVal classNameVal ->
        try
            let className = domValueToString classNameVal
            let rootNode =
                match domValueToInt32 rootHandleVal with
                | Some h when h > 0 ->
                    match bulkQueryHandles with
                    | Some ht -> ht.TryGetNode(h)
                    | None -> None
                | _ -> bulkQueryRoot
            match rootNode with
            | Some root ->
                let results = Browser.QueryService.getElementsByClassName root className
                bulkQueryCollect 0 results
            | None ->
                Js.Compile.BridgeClass.syncHeapFromContext()
                buildJsArray []
        with _ ->
            Js.Compile.BridgeClass.syncHeapFromContext()
            buildJsArray []))

    // $bridge_queryByTag(rootHandle, tagName) → JS array of SMI handles
    reg2 jit "bridge_queryByTag" (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleVal tagNameVal ->
        try
            let tagName = domValueToString tagNameVal
            let rootNode =
                match domValueToInt32 rootHandleVal with
                | Some h when h > 0 ->
                    match bulkQueryHandles with
                    | Some ht -> ht.TryGetNode(h)
                    | None -> None
                | _ -> bulkQueryRoot
            match rootNode with
            | Some root ->
                let results = Browser.QueryService.getElementsByTagName root tagName
                bulkQueryCollect 0 results
            | None ->
                Js.Compile.BridgeClass.syncHeapFromContext()
                buildJsArray []
        with _ ->
            Js.Compile.BridgeClass.syncHeapFromContext()
            buildJsArray []))

    // $bridge_queryAll(rootHandle, selector) → JS array of SMI handles
    reg2 jit "bridge_queryAll" (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleVal selectorVal ->
        try
            let selector = domValueToString selectorVal
            let rootNode =
                match domValueToInt32 rootHandleVal with
                | Some h when h > 0 ->
                    match bulkQueryHandles with
                    | Some ht -> ht.TryGetNode(h)
                    | None -> None
                | _ -> bulkQueryRoot
            match rootNode with
            | Some root ->
                let results = Browser.QueryService.querySelectorAll root selector
                bulkQueryCollect 0 results
            | None ->
                Js.Compile.BridgeClass.syncHeapFromContext()
                buildJsArray []
        with _ ->
            Js.Compile.BridgeClass.syncHeapFromContext()
            buildJsArray []))

/// Register canvas trampolines (JIT code, survives heap reset).
/// Also registers the EBuiltinCall-convention getContext builtin.
let private registerCanvasTrampolines (jit: Js.Asm.Jit.JitCompiler) (handles: Browser.NativeBridge.HandleTable) : unit =
    if canvasBuiltinsRegistered then ()
    else
    canvasBuiltinsRegistered <- true
    let classDef = ctx2dClassDef ()
    cachedCtx2dClassDef <- Some classDef
    let registered = Js.Compile.BridgeClass.registerClass jit classDef
    cachedCtx2dRegistered <- Some registered

    // Register getContext builtin (EBuiltinCall convention — called from JS wrapper)
    // Arg: nodeHandle (int)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_cvs_getContext"
        (Js.Compile.Compile.DomUnaryDelegate(fun handleVal ->
            try
                let handle = int (Js.Compile.Compile.domValueToFloat64 handleVal)
                createCanvasContextForHandle jit handles handle
            with _ ->
                int64 Js.Value.Tagged.jsNull))

/// Materialize canvas prototype (called during getContext).
/// Returns empty string since style properties are handled via direct JS property sync.
let private materializeCanvasPrototype () : string = ""

/// Execute inline page scripts through JS JIT, bridging DOM writes via
/// SharedMemory (async mutations) + host-side id lookup (sync query).
/// A fetcher for module resolution in browser context
let private moduleFetcher (url: string) : string =
    Browser.NetworkService.fetchString url

let applyInlineScripts (mutableRoot: Browser.MutableDom.DomNode) (scripts: (string * bool * string) list) (storage: Storage.StorageEngine.StorageEngine option) (origin: string option) (pageUrl: string option) : PageJsBridge option =
    if scripts.IsEmpty then None
    else
        let baselineV3 = (System.Environment.GetEnvironmentVariable("JS_BASELINE_V3") = "1")
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] enter scripts=%d" scripts.Length
            eprintfn "[apply-inline-scripts] baselineV3=%b raw=%A" baselineV3 (System.Environment.GetEnvironmentVariable("JS_BASELINE_V3"))
        // Wire up dynamic import fetcher so import() expressions can fetch modules
        Js.Compile.Compile.dynamicImportFetcher <- Some moduleFetcher
        let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
        let handles = Browser.NativeBridge.HandleTable()
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] region+handles"
        handles.AllocateTree mutableRoot
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] tree-allocated"
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] before-max-node-id"
        let rec maxNodeId (node: Browser.MutableDom.DomNode) =
            node.children |> List.fold (fun acc child -> max acc (maxNodeId child)) node.id
        let maxExistingId = maxNodeId mutableRoot
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] after-max-node-id max=%d next=%d" maxExistingId handles.Factory.nextId
        if handles.Factory.nextId <= maxExistingId then
            handles.Factory.nextId <- maxExistingId + 1
        if browserDebugEnabled() then
            eprintfn "[apply-inline-scripts] after-next-id-fix next=%d" handles.Factory.nextId

        let writeString (value: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(value)
            let payload = Array.zeroCreate<byte> (2 + bytes.Length)
            let mutable len = uint16 bytes.Length
            System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 0, 2), &len)
            Array.Copy(bytes, 0, payload, 2, bytes.Length)
            payload

        let sendMutationMessageRaw (msgType: uint16) (payload: byte[]) =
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
                    region region.JsToBrowserHeaderOffset region.JsToBrowserDataOffset msg
            if wrote then
                Browser.NativeBridge.processMessages region handles |> ignore
            wrote

        let sendBlobMutationMessage (innerMsgType: uint16) (inlinePayload: byte[]) (blobPayload: byte[]) =
            match Browser.SharedMemory.writeBlobFromJs region blobPayload with
            | Some blobOffset ->
                let payload = Array.zeroCreate<byte> (16 + inlinePayload.Length)
                let mutable msgTypeField = innerMsgType
                let mutable zero = 0us
                let mutable inlineLen = uint32 inlinePayload.Length
                let mutable blobOffsetField = uint32 blobOffset
                let mutable blobLen = uint32 blobPayload.Length
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 0, 2), &msgTypeField)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 2, 2), &zero)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 4, 4), &inlineLen)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 8, 4), &blobOffsetField)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 12, 4), &blobLen)
                Array.Copy(inlinePayload, 0, payload, 16, inlinePayload.Length)
                sendMutationMessageRaw Browser.NativeBridge.MsgType.BlobRef payload
            | None -> false

        let sendMutationMessage (msgType: uint16) (payload: byte[]) =
            sendMutationMessageRaw msgType payload

        let tryFindBodyNode (root: Browser.MutableDom.DomNode) =
            let rec walk (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("body", StringComparison.OrdinalIgnoreCase) -> Some n
                | _ -> n.children |> List.tryPick walk
            walk root

        let getHandleById (idValue: string) : int =
            match Browser.MutableDomService.getElementById mutableRoot idValue with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let getBodyHandle () : int =
            match tryFindBodyNode mutableRoot with
            | Some node -> handles.GetOrAllocate(node)
            | None -> handles.GetOrAllocate(mutableRoot)

        let createElementHandle (tagName: string) : int =
            let node = Browser.MutableDomService.createElement handles.Factory tagName []
            handles.Allocate(node)

        let createTextNodeHandle (text: string) : int =
            let node = Browser.MutableDomService.createText handles.Factory text
            handles.Allocate(node)

        let createCommentHandle (text: string) : int =
            let node = Browser.MutableDomService.createComment handles.Factory text
            handles.Allocate(node)

        let createDocumentFragmentHandle () : int =
            let node = Browser.MutableDomService.createElement handles.Factory "#fragment" []
            handles.Allocate(node)

        let createShadowRootHandle (hostHandle: int) (mode: string) : int =
            match handles.TryGetNode(hostHandle) with
            | Some host ->
                let sr = Browser.MutableDomService.createShadowRoot handles.Factory host mode
                handles.Allocate(sr)
            | None -> 0

        let appendChildByHandle (parentHandle: int) (childHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 8
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
            sendMutationMessage Browser.NativeBridge.MsgType.AppendChild payload

        let removeChildByHandle (parentHandle: int) (childHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 8
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveChild payload

        let insertBeforeByHandle (parentHandle: int) (newChildHandle: int) (refChildHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 12
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
            System.BitConverter.GetBytes(refChildHandle).CopyTo(payload, 8)
            sendMutationMessage Browser.NativeBridge.MsgType.InsertBefore payload

        let replaceChildByHandle (parentHandle: int) (newChildHandle: int) (oldChildHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 12
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
            System.BitConverter.GetBytes(oldChildHandle).CopyTo(payload, 8)
            sendMutationMessage Browser.NativeBridge.MsgType.ReplaceChild payload

        let containsByHandle (parentHandle: int) (childHandle: int) : bool =
            match handles.TryGetNode(parentHandle), handles.TryGetNode(childHandle) with
            | Some parent, Some child ->
                parent.id = child.id || Browser.MutableDomService.contains parent child
            | _ -> false

        let nextSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDomService.getNextSibling node with
                | Some sib -> handles.GetOrAllocate(sib)
                | None -> 0
            | None -> 0

        let previousSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDomService.getPreviousSibling node with
                | Some sib -> handles.GetOrAllocate(sib)
                | None -> 0
            | None -> 0

        let parentNodeHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.parent with
                | Some parent -> handles.GetOrAllocate(parent)
                | None -> 0
            | None -> 0

        let firstChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.children with
                | first :: _ -> handles.GetOrAllocate(first)
                | [] -> 0
            | None -> 0

        let lastChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match List.tryLast node.children with
                | Some last -> handles.GetOrAllocate(last)
                | None -> 0
            | None -> 0

        let isElementHandle (handle: int) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode _ -> true
                | _ -> false
            | None -> false

        let nodeTypeHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _) when tag = "#fragment" -> 11
                | Browser.MutableDom.ElementNode _ -> 1
                | Browser.MutableDom.TextNode _ -> 3
                | Browser.MutableDom.CommentNode _ -> 8
            | None -> 0

        let tagNameHandle (handle: int) : string option =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _) -> Some (tag.ToUpperInvariant())
                | _ -> None
            | None -> None

        let wrappedNodeCache = Dictionary<int, int64>()
        let livePrototypeRedirects = Dictionary<int64, int64>()

        let tryGetPrototypeBits (ctorName: string) : int64 =
            let ctorBits =
                Js.Runtime.NetRuntime.getGlobalProperty ctorName
                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            if ctorBits <> int64 Js.Value.Tagged.jsUndefined
               && ctorBits <> int64 Js.Value.Tagged.jsNull
               && ctorBits <> 0L then
                Js.Runtime.NetRuntime.getNamedProperty ctorBits "prototype"
                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            else
                int64 Js.Value.Tagged.jsUndefined

        let tryGetElementPrototypeBits (tag: string) : int64 =
            let ctorName =
                match tag.ToLowerInvariant() with
                | "div" -> "HTMLDivElement"
                | "span" -> "HTMLSpanElement"
                | "a" -> "HTMLAnchorElement"
                | "body" -> "HTMLBodyElement"
                | "input" -> "HTMLInputElement"
                | "canvas" -> "HTMLCanvasElement"
                | "img" -> "HTMLImageElement"
                | "button" -> "HTMLButtonElement"
                | "form" -> "HTMLFormElement"
                | "select" -> "HTMLSelectElement"
                | "option" -> "HTMLOptionElement"
                | "textarea" -> "HTMLTextAreaElement"
                | "table" -> "HTMLTableElement"
                | "tr" -> "HTMLTableRowElement"
                | "td"
                | "th" -> "HTMLTableCellElement"
                | "label" -> "HTMLLabelElement"
                | "p" -> "HTMLParagraphElement"
                | "h1"
                | "h2"
                | "h3"
                | "h4"
                | "h5"
                | "h6" -> "HTMLHeadingElement"
                | "ul" -> "HTMLUListElement"
                | "ol" -> "HTMLOListElement"
                | "li" -> "HTMLLIElement"
                | "pre" -> "HTMLPreElement"
                | "hr" -> "HTMLHRElement"
                | "br" -> "HTMLBRElement"
                | "blockquote"
                | "q" -> "HTMLQuoteElement"
                | "video" -> "HTMLVideoElement"
                | "audio" -> "HTMLAudioElement"
                | "source" -> "HTMLSourceElement"
                | "iframe" -> "HTMLIFrameElement"
                | "style" -> "HTMLStyleElement"
                | "script" -> "HTMLScriptElement"
                | "link" -> "HTMLLinkElement"
                | "meta" -> "HTMLMetaElement"
                | "template" -> "HTMLTemplateElement"
                | _ -> "HTMLElement"
            let bits = tryGetPrototypeBits ctorName
            if bits <> int64 Js.Value.Tagged.jsUndefined
               && bits <> int64 Js.Value.Tagged.jsNull
               && bits <> 0L then bits
            else tryGetPrototypeBits "Element"

        let tryGetWrapperPrototypeBits (handle: int) : int64 =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.TextNode _ -> tryGetPrototypeBits "Text"
                | Browser.MutableDom.CommentNode _ -> tryGetPrototypeBits "Comment"
                | Browser.MutableDom.ElementNode (tag, _, _, _) when tag = "#fragment" ->
                    tryGetPrototypeBits "DocumentFragment"
                | Browser.MutableDom.ElementNode (tag, _, _, _) ->
                    tryGetElementPrototypeBits tag
            | None -> int64 Js.Value.Tagged.jsUndefined

        let redirectPrototypeBits (bits: int64) : int64 =
            let normalized = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
            match livePrototypeRedirects.TryGetValue(normalized) with
            | true, redirectedBits when redirectedBits <> 0L -> redirectedBits
            | _ -> normalized

        let tryWrapHostNodeBitsWithPreferredProto (handle: int) (preferredProtoBits: int64 option) : int64 =
            if handle <= 0 then
                int64 Js.Value.Tagged.jsNull
            else
                match wrappedNodeCache.TryGetValue(handle) with
                | true, cachedBits ->
                    let liveBits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue cachedBits
                    if liveBits <> int64 Js.Value.Tagged.jsUndefined
                       && liveBits <> int64 Js.Value.Tagged.jsNull
                       && liveBits <> 0L then
                        match preferredProtoBits with
                        | Some protoBits when protoBits <> int64 Js.Value.Tagged.jsUndefined
                                              && protoBits <> int64 Js.Value.Tagged.jsNull
                                              && protoBits <> 0L ->
                            let resolvedProtoBits = redirectPrototypeBits protoBits
                            if resolvedProtoBits <> int64 Js.Value.Tagged.jsUndefined
                               && resolvedProtoBits <> int64 Js.Value.Tagged.jsNull
                               && resolvedProtoBits <> 0L then
                                Js.Compile.BridgeClass.setProto (int32 liveBits) (int32 resolvedProtoBits)
                        | _ -> ()
                        wrappedNodeCache.[handle] <- liveBits
                        liveBits
                    else
                        wrappedNodeCache.Remove(handle) |> ignore
                        int64 Js.Value.Tagged.jsNull
                | _ ->
                    let protoBits =
                        match preferredProtoBits with
                        | Some bits when bits <> int64 Js.Value.Tagged.jsUndefined
                                          && bits <> int64 Js.Value.Tagged.jsNull
                                          && bits <> 0L -> redirectPrototypeBits bits
                        | _ -> tryGetWrapperPrototypeBits handle
                    if protoBits = int64 Js.Value.Tagged.jsUndefined
                       || protoBits = int64 Js.Value.Tagged.jsNull
                       || protoBits = 0L then
                        int64 Js.Value.Tagged.jsNull
                    else
                        let objBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        Js.Compile.BridgeClass.setProto (int32 objBits) (int32 protoBits)
                        Js.Runtime.NetRuntime.setHiddenSlot objBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle (int64 (Js.Value.Tagged.mkSmi handle))
                        wrappedNodeCache.[handle] <- objBits
                        objBits

        let tryWrapHostNodeBits (handle: int) : int64 =
            tryWrapHostNodeBitsWithPreferredProto handle None

        let setAttributeByHandle (handle: int) (attrName: string) (attrValue: string) : bool =
            let updated =
                match handles.TryGetNode(handle) with
                | Some node ->
                    Browser.MutableDomService.setAttribute node attrName attrValue
                    true
                | None -> false
            let namePayload = writeString attrName
            let valuePayload = writeString attrValue
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length + valuePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            Array.Copy(valuePayload, 0, payload, 4 + namePayload.Length, valuePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.SetAttribute payload |> ignore
            updated

        let getAttributeByHandle (handle: int) (attrName: string) : string option =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDomService.getAttribute node attrName
            | None -> None

        let hasAttributeByHandle (handle: int) (attrName: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDomService.getAttribute node attrName |> Option.isSome
            | None -> false

        let removeAttributeByHandle (handle: int) (attrName: string) : bool =
            let namePayload = writeString attrName
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveAttribute payload

        let addClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.AddClass payload

        let hasClassByHandle (handle: int) (className: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDomService.hasClass node className
            | None -> false

        let removeClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveClass payload

        let toggleClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            if sendMutationMessage Browser.NativeBridge.MsgType.ToggleClass payload then
                match handles.TryGetNode(handle) with
                | Some node -> Browser.MutableDomService.hasClass node className
                | None -> false
            else false

        let setClassNameByHandle (handle: int) (className: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                Browser.MutableDomService.setAttribute node "class" className
                true
            | None -> false

        let getClassNameByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> defaultArg (Browser.MutableDomService.getAttribute node "class") ""
            | None -> ""

        let getTextContentByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDomService.getTextContent node
            | None -> ""

        let setStyleByHandle (handle: int) (styleName: string) (styleValue: string) : bool =
            let namePayload = writeString styleName
            let valuePayload = writeString styleValue
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length + valuePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            Array.Copy(valuePayload, 0, payload, 4 + namePayload.Length, valuePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.SetStyle payload

        let setTextContentByHandle (handle: int) (text: string) : bool =
            let textPayload = writeString text
            if textPayload.Length > 4096 then
                let inlinePayload = Array.zeroCreate<byte> 4
                System.BitConverter.GetBytes(handle).CopyTo(inlinePayload, 0)
                sendBlobMutationMessage Browser.NativeBridge.MsgType.SetTextContent inlinePayload textPayload
            else
                let payload = Array.zeroCreate<byte> (4 + textPayload.Length)
                System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
                Array.Copy(textPayload, 0, payload, 4, textPayload.Length)
                sendMutationMessage Browser.NativeBridge.MsgType.SetTextContent payload

        let setInnerHtmlByHandle (handle: int) (html: string) : bool =
            let htmlPayload = writeString html
            if htmlPayload.Length > 4096 then
                let inlinePayload = Array.zeroCreate<byte> 4
                System.BitConverter.GetBytes(handle).CopyTo(inlinePayload, 0)
                sendBlobMutationMessage Browser.NativeBridge.MsgType.SetInnerHTML inlinePayload htmlPayload
            else
                let payload = Array.zeroCreate<byte> (4 + htmlPayload.Length)
                System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
                Array.Copy(htmlPayload, 0, payload, 4, htmlPayload.Length)
                sendMutationMessage Browser.NativeBridge.MsgType.SetInnerHTML payload

        let insertAdjacentHtmlByHandle (handle: int) (position: string) (html: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                let parsed = Browser.DomService.parseHtml html
                let rec pickBodyChildren (n: Browser.Dom.Node) : Browser.Dom.Node list option =
                    match n with
                    | Browser.Dom.Element (tag, _, _, children) when tag.Equals("body", StringComparison.OrdinalIgnoreCase) ->
                        Some children
                    | Browser.Dom.Element (_, _, _, children) ->
                        children |> List.tryPick pickBodyChildren
                    | _ -> None
                let parsedChildren =
                    match parsed with
                    | Browser.Dom.Element (tag, _, _, children) when tag.Equals("html", StringComparison.OrdinalIgnoreCase) ->
                        match pickBodyChildren parsed with
                        | Some bodyChildren -> bodyChildren
                        | None -> children
                    | Browser.Dom.Element (tag, _, _, children) when tag.Equals("body", StringComparison.OrdinalIgnoreCase) ->
                        children
                    | single ->
                        [ single ]
                let newNodes =
                    parsedChildren
                    |> List.map (fun c -> Browser.MutableDomService.fromDomNode handles.Factory c)
                let pos = position.ToLowerInvariant()
                match pos with
                | "beforeend" ->
                    for child in newNodes do
                        Browser.MutableDomService.appendChild node child
                        handles.AllocateTree(child)
                        Browser.InteractiveService.registerNode child
                | "afterbegin" ->
                    let firstChild = node.children |> List.tryHead
                    for child in List.rev newNodes do
                        match firstChild with
                        | Some ref -> Browser.MutableDomService.insertBefore node child ref
                        | None -> Browser.MutableDomService.appendChild node child
                        handles.AllocateTree(child)
                        Browser.InteractiveService.registerNode child
                | "beforebegin" ->
                    match node.parent with
                    | Some parent ->
                        for child in List.rev newNodes do
                            Browser.MutableDomService.insertBefore parent child node
                            handles.AllocateTree(child)
                            Browser.InteractiveService.registerNode child
                    | None -> ()
                | "afterend" ->
                    match node.parent with
                    | Some parent ->
                        let nextSib =
                            let siblings = parent.children
                            let idx = siblings |> List.tryFindIndex (fun c -> c.id = node.id)
                            match idx with
                            | Some i when i + 1 < siblings.Length -> Some siblings.[i + 1]
                            | _ -> None
                        for child in List.rev newNodes do
                            match nextSib with
                            | Some ref -> Browser.MutableDomService.insertBefore parent child ref
                            | None -> Browser.MutableDomService.appendChild parent child
                            handles.AllocateTree(child)
                            Browser.InteractiveService.registerNode child
                    | None -> ()
                | _ -> ()
                true
            | None -> false

        let getAttributeNamesByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
                    attrs |> Map.toList |> List.map fst |> String.concat ","
                | _ -> ""
            | None -> ""

        let querySelectorHandle (selector: string) : int =
            match Browser.QueryService.querySelector mutableRoot selector with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let querySelectorAllNthHandle (rootHandle: int) (selector: string) (index: int) : int =
            let rootNodeOpt =
                if rootHandle <= 0 then Some mutableRoot
                else handles.TryGetNode(rootHandle)
            match rootNodeOpt with
            | Some rootNode ->
                let results = Browser.QueryService.querySelectorAll rootNode selector
                if index >= 0 && index < results.Length then
                    handles.GetOrAllocate(results.[index])
                else 0
            | None -> 0

        let querySelectorAllCountHandle (rootHandle: int) (selector: string) : int =
            let rootNodeOpt =
                if rootHandle <= 0 then Some mutableRoot
                else handles.TryGetNode(rootHandle)
            match rootNodeOpt with
            | Some rootNode -> Browser.QueryService.querySelectorAll rootNode selector |> List.length
            | None -> 0
        let rootNodeFromHandle (rootHandle: int) =
            if rootHandle <= 0 then Some mutableRoot
            else handles.TryGetNode(rootHandle)

        let wrappedArrayFromNodes (nodes: Browser.MutableDom.DomNode list) : int64 =
            let resultBits = Js.Runtime.ObjectDef.arrayValue [||]
            for node in nodes do
                let handle = handles.GetOrAllocate(node)
                if handle > 0 then
                    let wrappedBits =
                        tryWrapHostNodeBits handle
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if wrappedBits <> int64 Js.Value.Tagged.jsUndefined
                       && wrappedBits <> int64 Js.Value.Tagged.jsNull
                       && wrappedBits <> 0L then
                        Js.Runtime.ObjectDef.arrayPushValue resultBits wrappedBits |> ignore
            resultBits

        let wrappedNodeOption (nodeOpt: Browser.MutableDom.DomNode option) : int64 =
            match nodeOpt with
            | Some node ->
                let handle = handles.GetOrAllocate(node)
                if handle > 0 then tryWrapHostNodeBits handle
                else int64 Js.Value.Tagged.jsNull
            | None -> int64 Js.Value.Tagged.jsNull

        let wrappedQuerySelector (rootHandle: int) (selector: string) : int64 =
            match rootNodeFromHandle rootHandle with
            | Some rootNode -> Browser.QueryService.querySelector rootNode selector |> wrappedNodeOption
            | None -> int64 Js.Value.Tagged.jsNull

        let wrappedQueryAllArray (rootHandle: int) (selector: string) : int64 =
            match rootNodeFromHandle rootHandle with
            | Some rootNode -> Browser.QueryService.querySelectorAll rootNode selector |> wrappedArrayFromNodes
            | None -> Js.Runtime.ObjectDef.arrayValue [||]

        let wrappedQueryByClassArray (rootHandle: int) (className: string) : int64 =
            match rootNodeFromHandle rootHandle with
            | Some rootNode -> Browser.QueryService.getElementsByClassName rootNode className |> wrappedArrayFromNodes
            | None -> Js.Runtime.ObjectDef.arrayValue [||]

        let wrappedQueryByTagArray (rootHandle: int) (tagName: string) : int64 =
            match rootNodeFromHandle rootHandle with
            | Some rootNode -> Browser.QueryService.getElementsByTagName rootNode tagName |> wrappedArrayFromNodes
            | None -> Js.Runtime.ObjectDef.arrayValue [||]

        let wrappedGetElementById (id: string) : int64 =
            Browser.MutableDomService.getElementById mutableRoot id |> wrappedNodeOption

        let wrappedCreateElement (tagName: string) : int64 =
            let handle = createElementHandle tagName
            tryWrapHostNodeBits handle

        let wrappedCreateTextNode (text: string) : int64 =
            let handle = createTextNodeHandle text
            tryWrapHostNodeBits handle

        let wrappedCreateComment (text: string) : int64 =
            let handle = createCommentHandle text
            tryWrapHostNodeBits handle

        let wrappedCreateDocumentFragment () : int64 =
            let handle = createDocumentFragmentHandle ()
            tryWrapHostNodeBits handle

        let wrappedRelatedNode (handle: int) (nextHandle: int) : int64 =
            if nextHandle > 0 then tryWrapHostNodeBits nextHandle
            else int64 Js.Value.Tagged.jsNull

        let wrappedCloneNode (handle: int) (deep: bool) : int64 =
            match handles.TryGetNode(handle) with
            | Some node ->
                let clone = Browser.MutableDomService.cloneNode handles.Factory node deep
                let cloneHandle =
                    if deep then
                        handles.AllocateTree(clone)
                        handles.TryGetHandle(clone) |> Option.defaultValue 0
                    else
                        handles.Allocate(clone)
                if cloneHandle > 0 then tryWrapHostNodeBits cloneHandle
                else int64 Js.Value.Tagged.jsNull
            | None -> int64 Js.Value.Tagged.jsNull

        let wrappedChildNodesArray (handle: int) : int64 =
            match handles.TryGetNode(handle) with
            | Some node -> node.children |> wrappedArrayFromNodes
            | None -> Js.Runtime.ObjectDef.arrayValue [||]

        let wrappedElementChildrenArray (handle: int) : int64 =
            match handles.TryGetNode(handle) with
            | Some node ->
                node.children
                |> List.filter (fun child ->
                    match child.kind with
                    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" -> true
                    | Browser.MutableDom.ElementNode _ -> false
                    | _ -> false)
                |> wrappedArrayFromNodes
            | None -> Js.Runtime.ObjectDef.arrayValue [||]

        let tryGetFirstElementChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                node.children
                |> List.tryFind (fun child ->
                    match child.kind with
                    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" -> true
                    | Browser.MutableDom.ElementNode _ -> false
                    | _ -> false)
                |> Option.map handles.GetOrAllocate
                |> Option.defaultValue 0
            | None -> 0

        let tryGetLastElementChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                node.children
                |> List.rev
                |> List.tryFind (fun child ->
                    match child.kind with
                    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" -> true
                    | Browser.MutableDom.ElementNode _ -> false
                    | _ -> false)
                |> Option.map handles.GetOrAllocate
                |> Option.defaultValue 0
            | None -> 0

        let tryGetNextElementSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                let rec loop current =
                    match Browser.MutableDomService.getNextSibling current with
                    | Some sibling ->
                        match sibling.kind with
                        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" ->
                            handles.GetOrAllocate(sibling)
                        | Browser.MutableDom.ElementNode _ ->
                            loop sibling
                        | _ -> loop sibling
                    | None -> 0
                loop node
            | None -> 0

        let tryGetPreviousElementSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                let rec loop current =
                    match Browser.MutableDomService.getPreviousSibling current with
                    | Some sibling ->
                        match sibling.kind with
                        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" ->
                            handles.GetOrAllocate(sibling)
                        | Browser.MutableDom.ElementNode _ ->
                            loop sibling
                        | _ -> loop sibling
                    | None -> 0
                loop node
            | None -> 0

        let matchesHandle (handle: int) (selector: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.QueryService.matches node selector
            | None -> false

        let tryGetBoxShorthand (computed: Map<string, Browser.CssParser.Value>) (prefix: string) =
            let read side =
                Map.tryFind (prefix + "-" + side) computed
                |> Option.map Browser.StyleService.valueToString
                |> Option.defaultValue "0px"
            let top = read "top"
            let right = read "right"
            let bottom = read "bottom"
            let left = read "left"
            if top = right && top = bottom && top = left then top
            elif top = bottom && right = left then sprintf "%s %s" top right
            elif right = left then sprintf "%s %s %s" top right bottom
            else sprintf "%s %s %s %s" top right bottom left

        let computedStyleHandle (handle: int) (property: string) : string option =
            match handles.TryGetNode(handle) with
            | Some node ->
                if handle <> lastComputedHandle then
                    lastComputedHandle <- handle
                    lastComputedMap <- computeNodeStyle node
                match property with
                | "padding" -> Some (tryGetBoxShorthand lastComputedMap "padding")
                | "margin" -> Some (tryGetBoxShorthand lastComputedMap "margin")
                | _ -> Map.tryFind property lastComputedMap |> Option.map Browser.StyleService.valueToString
            | None -> None

        let setAttrByIdViaBridge (idValue: string) (attrName: string) (attrValue: string) : bool =
            let handle = getHandleById idValue
            if handle <= 0 then false
            else setAttributeByHandle handle attrName attrValue

        eprintfn "[apply-inline-scripts] before-dom-handlers"
        if not baselineV3 then
            Js.Compile.Compile.setDomSetAttrByIdHandler (Some setAttrByIdViaBridge)
            Js.Compile.Compile.setDomGetElementByIdHandler (Some getHandleById)
            Js.Compile.Compile.setDomGetBodyHandler (Some getBodyHandle)
            Js.Compile.Compile.setDomCreateElementHandler (Some createElementHandle)
            Js.Compile.Compile.setDomCreateTextNodeHandler (Some createTextNodeHandle)
            Js.Compile.Compile.setDomCreateCommentHandler (Some createCommentHandle)
            Js.Compile.Compile.setDomCreateDocumentFragmentHandler (Some createDocumentFragmentHandle)
            Js.Compile.Compile.setDomCreateShadowRootHandler (Some createShadowRootHandle)
            Js.Compile.Compile.setDomAppendChildHandler (Some appendChildByHandle)
            Js.Compile.Compile.setDomRemoveChildHandler (Some removeChildByHandle)
            Js.Compile.Compile.setDomInsertBeforeHandler (Some insertBeforeByHandle)
            Js.Compile.Compile.setDomReplaceChildHandler (Some replaceChildByHandle)
            Js.Compile.Compile.setDomContainsHandler (Some containsByHandle)
            Js.Compile.Compile.setDomGetNextSiblingHandler (Some nextSiblingHandle)
            Js.Compile.Compile.setDomGetPreviousSiblingHandler (Some previousSiblingHandle)
            Js.Compile.Compile.setDomGetParentNodeHandler (Some parentNodeHandle)
            Js.Compile.Compile.setDomGetFirstChildHandler (Some firstChildHandle)
            Js.Compile.Compile.setDomGetLastChildHandler (Some lastChildHandle)
            Js.Compile.Compile.setDomIsElementHandler (Some isElementHandle)
            Js.Compile.Compile.setDomGetNodeTypeHandler (Some nodeTypeHandle)
            Js.Compile.Compile.setDomGetTagNameHandler (Some tagNameHandle)
            Js.Compile.Compile.setDomSetAttributeHandler (Some setAttributeByHandle)
            Js.Compile.Compile.setDomGetAttributeHandler (Some getAttributeByHandle)
            Js.Compile.Compile.setDomHasAttributeHandler (Some hasAttributeByHandle)
            Js.Compile.Compile.setDomRemoveAttributeHandler (Some removeAttributeByHandle)
            Js.Compile.Compile.setDomAddClassHandler (Some addClassByHandle)
            Js.Compile.Compile.setDomHasClassHandler (Some hasClassByHandle)
            Js.Compile.Compile.setDomRemoveClassHandler (Some removeClassByHandle)
            Js.Compile.Compile.setDomToggleClassHandler (Some toggleClassByHandle)
            Js.Compile.Compile.setDomSetClassNameHandler (Some setClassNameByHandle)
            Js.Compile.Compile.setDomGetClassNameHandler (Some getClassNameByHandle)
            Js.Compile.Compile.setDomGetTextContentHandler (Some getTextContentByHandle)
            Js.Compile.Compile.setDomSetStyleHandler (Some setStyleByHandle)
            Js.Compile.Compile.setDomSetTextContentHandler (Some setTextContentByHandle)
            Js.Compile.Compile.setDomSetInnerHtmlHandler (Some setInnerHtmlByHandle)
            Js.Compile.Compile.setDomQuerySelectorHandler (Some querySelectorHandle)
            Js.Compile.Compile.setDomQuerySelectorAllCountHandler (Some querySelectorAllCountHandle)
            Js.Compile.Compile.setDomMatchesHandler (Some matchesHandle)
            Js.Compile.Compile.setDomComputedStyleHandler (Some computedStyleHandle)
            Js.Compile.Compile.setDomQuerySelectorAllNthHandler (Some querySelectorAllNthHandle)
            Js.Compile.Compile.setDomInsertAdjacentHtmlHandler (Some insertAdjacentHtmlByHandle)
            Js.Compile.Compile.setDomGetAttributeNamesHandler (Some getAttributeNamesByHandle)
        eprintfn "[apply-inline-scripts] after-dom-handlers"
        eprintfn "[apply-inline-scripts] before-storage-cookie"
        match baselineV3, storage, origin with
        | true, _, _ -> ()
        | false, Some st, Some orig ->
            let jit = Js.Program.ensureJitInitialized()
            registerStorageTrampolines jit st orig
        | _ -> ()
        eprintfn "[apply-inline-scripts] after-storage-cookie"
        // Register canvas trampolines (JIT code, survives heap reset)
        eprintfn "[apply-inline-scripts] before-jit-core"
        let jit = Js.Program.ensureJitInitialized()
        eprintfn "[apply-inline-scripts] after-ensure-jit"
        eprintfn "[apply-inline-scripts] before-canvas"
        registerCanvasTrampolines jit handles
        eprintfn "[apply-inline-scripts] after-canvas-register"
        resetCanvasHandles()
        eprintfn "[apply-inline-scripts] after-canvas"
        // Register IDB trampolines (JIT code, survives heap reset)
        eprintfn "[apply-inline-scripts] before-idb"
        eprintfn "[apply-inline-scripts] after-idb"
        // Register rect, timer, fetch, and computed style trampolines
        eprintfn "[apply-inline-scripts] before-trampolines-a"
        registerRectTrampolines jit
        eprintfn "[apply-inline-scripts] after-trampolines-a"
        eprintfn "[apply-inline-scripts] before-trampolines-b"
        registerComputedStyleTrampoline jit
        registerBulkQueryTrampolines jit
        registerRingEventBuiltins jit
        registerVideoTrampolines jit
        eprintfn "[apply-inline-scripts] after-trampolines-b"
        eprintfn "[apply-inline-scripts] before-reset-block"
        resetVideoState()
        setBulkQueryContext handles mutableRoot
        setCurrentRegion region
        resetTimers()
        resetFetches()
        resetWasmInstances()
        resetWebSockets()
        resetCustomElementState()
        lastRectHandle <- -1
        lastRectBox <- None
        lastComputedHandle <- -1
        lastComputedMap <- Map.empty
        eprintfn "[apply-inline-scripts] after-reset-block"
        // Debug: register $debug_log builtin for inspecting JS values
        eprintfn "[apply-inline-scripts] before-dom-builtins-a"
        Js.Compile.Compile.registerDomBuiltin1 jit "debug_log"
            (Js.Compile.Compile.DomUnaryDelegate(fun value ->
                try
                    let str = Js.Compile.Compile.domValueToString value
                    eprintfn "[debug_log] %s" str
                with _ ->
                    eprintfn "[debug_log] value=%d (0x%X)" value value
                int64 Js.Value.Tagged.jsUndefined))
        let normalizeBits bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
        let isUsableBits bits =
            let bits = normalizeBits bits
            bits <> 0L
            && bits <> int64 Js.Value.Tagged.jsUndefined
            && bits <> int64 Js.Value.Tagged.jsNull
        let bridgeWindowBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalizeBits
        let publishBridgeGlobal name bits =
            let bits = normalizeBits bits
            if isUsableBits bits then
                Js.Runtime.NetRuntime.setGlobal name bits
                Js.Runtime.NetRuntime.setGlobalProperty name bits
                if isUsableBits bridgeWindowBits then
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe bridgeWindowBits name bits)
        let permanentStringBitsLocal (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
        let camelCaseCssName (name: string) =
            let parts = name.Split('-')
            if parts.Length = 0 then name
            else
                let tail =
                    parts
                    |> Array.skip 1
                    |> Array.map (fun part ->
                        if String.IsNullOrEmpty(part) then part
                        else
                            let head = Char.ToUpperInvariant(part[0])
                            if part.Length = 1 then string head
                            else string head + part.Substring(1))
                String.Concat(Array.append [| parts[0] |] tail)
        let cssPropsBits =
            [|
                "color"
                "background-color"
                "font-size"
                "font-family"
                "font-weight"
                "font-style"
                "display"
                "width"
                "height"
                "position"
                "overflow-x"
                "overflow-y"
                "opacity"
                "margin-top"
                "margin-right"
                "margin-bottom"
                "margin-left"
                "padding-top"
                "padding-right"
                "padding-bottom"
                "padding-left"
                "z-index"
                "visibility"
                "line-height"
                "text-align"
            |]
            |> Array.map (fun cssName ->
                Js.Runtime.ObjectDef.arrayValue
                    [|
                        permanentStringBitsLocal (camelCaseCssName cssName)
                        permanentStringBitsLocal cssName
                    |]
                |> normalizeBits)
            |> Js.Runtime.ObjectDef.arrayValue
            |> normalizeBits
        publishBridgeGlobal "cssPropsData" cssPropsBits
        let argBits (args: int64 array) index =
            if index < args.Length then normalizeBits args[index] else int64 Js.Value.Tagged.jsUndefined
        let hostHandleBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeHostHandle" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then 0L
                    else
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HostHandle |> normalizeBits
                        if hidden <> int64 Js.Value.Tagged.jsUndefined && hidden <> 0L then hidden else 0L
                with _ -> 0L)
        publishBridgeGlobal "bridgeHostHandle" hostHandleBits
        publishBridgeGlobal "hostHandleOf" hostHandleBits
        let setHostHandleBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeSetHostHandle" (fun _ args ->
                try
                    let bits = argBits args 0
                    let handle = argBits args 1
                    if isUsableBits bits then
                        Js.Runtime.NetRuntime.setHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HostHandle handle
                    bits
                with _ -> int64 Js.Value.Tagged.jsUndefined)
        publishBridgeGlobal "bridgeSetHostHandle" setHostHandleBits
        let hasHostHandleBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeHasHostHandle" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsFalse
                    else
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HostHandle |> normalizeBits
                        if hidden <> int64 Js.Value.Tagged.jsUndefined && hidden <> 0L then int64 Js.Value.Tagged.jsTrue
                        else int64 Js.Value.Tagged.jsFalse
                with _ -> int64 Js.Value.Tagged.jsFalse)
        publishBridgeGlobal "bridgeHasHostHandle" hasHostHandleBits
        let getHiddenObjectBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeGetHiddenObject" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalizeBits
                        if hidden <> int64 Js.Value.Tagged.jsUndefined then hidden else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "bridgeGetHiddenObject" getHiddenObjectBits
        let ensureHiddenObjectBitsGlobal =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeEnsureHiddenObject" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject |> normalizeBits
                        if hidden <> int64 Js.Value.Tagged.jsUndefined then hidden
                        else
                            let hiddenObj = int64 (Js.Compile.BridgeClass.createObject 8) |> normalizeBits
                            Js.Runtime.NetRuntime.setHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject hiddenObj
                            Js.Compile.BridgeClass.syncAllocPtr()
                            hiddenObj
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "bridgeEnsureHiddenObject" ensureHiddenObjectBitsGlobal
        let getProtoShadowBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeGetProtoShadow" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.ProtoShadow |> normalizeBits
                        if hidden <> int64 Js.Value.Tagged.jsUndefined then hidden else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "bridgeGetProtoShadow" getProtoShadowBits
        let setProtoShadowBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeSetProtoShadow" (fun _ args ->
                try
                    let bits = argBits args 0
                    let proto = argBits args 1
                    if isUsableBits bits then
                        Js.Runtime.NetRuntime.setHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.ProtoShadow proto
                    bits
                with _ -> int64 Js.Value.Tagged.jsUndefined)
        publishBridgeGlobal "bridgeSetProtoShadow" setProtoShadowBits
        let wrapNodeBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "bridgeWrapNode" (fun _ args ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 (argBits args 0))
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    tryWrapHostNodeBits handle
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "bridgeWrapNode" wrapNodeBits
        let createArrayBits () =
            Js.Runtime.ObjectDef.arrayValue [||] |> normalizeBits
        let evGetInternalBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "evGetInternal" (fun _ args ->
                try
                    let bits = argBits args 0
                    let create = argBits args 1 = int64 Js.Value.Tagged.jsTrue
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden =
                            if create then ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                            else getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let meta = Js.Runtime.NetRuntime.getNamedProperty hidden "eventInternal" |> normalizeBits
                            if isUsableBits meta then meta
                            elif create then
                                let metaBits = int64 (Js.Compile.BridgeClass.createObject 8) |> normalizeBits
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe metaBits "stopped" (int64 Js.Value.Tagged.jsFalse))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe metaBits "stopImmediate" (int64 Js.Value.Tagged.jsFalse))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe metaBits "inPassive" (int64 Js.Value.Tagged.jsFalse))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe metaBits "path" (int64 Js.Value.Tagged.jsNull))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "eventInternal" metaBits)
                                metaBits
                            else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "evGetInternal" evGetInternalBits
        let evGetListenerListBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "evGetListenerList" (fun _ args ->
                try
                    let bits = argBits args 0
                    let create = argBits args 1 = int64 Js.Value.Tagged.jsTrue
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden =
                            if create then ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                            else getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let listBits = Js.Runtime.NetRuntime.getNamedProperty hidden "eventListeners" |> normalizeBits
                            if isUsableBits listBits then listBits
                            elif create then
                                let arrBits = createArrayBits ()
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "eventListeners" arrBits)
                                arrBits
                            else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "evGetListenerList" evGetListenerListBits
        let ceIsUpBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "ceIsUp" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsFalse
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if isUsableBits hidden && (Js.Runtime.NetRuntime.getNamedProperty hidden "ceUp" |> normalizeBits) = int64 Js.Value.Tagged.jsTrue
                        then int64 Js.Value.Tagged.jsTrue
                        else int64 Js.Value.Tagged.jsFalse
                with _ -> int64 Js.Value.Tagged.jsFalse)
        publishBridgeGlobal "ceIsUp" ceIsUpBits
        let ceSetUpBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "ceSetUp" (fun _ args ->
                try
                    let bits = argBits args 0
                    let value = argBits args 1 = int64 Js.Value.Tagged.jsTrue
                    if isUsableBits bits then
                        let hidden = ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if isUsableBits hidden then
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "ceUp" (if value then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse))
                    int64 Js.Value.Tagged.jsUndefined
                with _ -> int64 Js.Value.Tagged.jsUndefined)
        publishBridgeGlobal "ceSetUp" ceSetUpBits
        let documentActiveElementGetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "documentActiveElementGet" (fun _ _ ->
                try
                    let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalizeBits
                    if not (isUsableBits docBits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| docBits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let activeBits = Js.Runtime.NetRuntime.getNamedProperty hidden "documentActiveElement" |> normalizeBits
                            if activeBits = int64 Js.Value.Tagged.jsUndefined then int64 Js.Value.Tagged.jsNull else activeBits
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "documentActiveElementGet" documentActiveElementGetBits
        let documentActiveElementSetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "documentActiveElementSet" (fun _ args ->
                try
                    let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalizeBits
                    let nodeBits = argBits args 0
                    if isUsableBits docBits then
                        let hidden = ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| docBits |] |> normalizeBits
                        if isUsableBits hidden then
                            let valueBits = if nodeBits = int64 Js.Value.Tagged.jsUndefined then int64 Js.Value.Tagged.jsNull else nodeBits
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "documentActiveElement" valueBits)
                    int64 Js.Value.Tagged.jsUndefined
                with _ -> int64 Js.Value.Tagged.jsUndefined)
        publishBridgeGlobal "documentActiveElementSet" documentActiveElementSetBits
        let arrayBufferBytesGetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "arrayBufferBytesGet" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let bytes = Js.Runtime.NetRuntime.getNamedProperty hidden "arrayBufferBytes" |> normalizeBits
                            if isUsableBits bytes then bytes else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "arrayBufferBytesGet" arrayBufferBytesGetBits
        let fetchUrlGetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "fetchUrlGet" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let urlBits = Js.Runtime.NetRuntime.getNamedProperty hidden "fetchUrl" |> normalizeBits
                            if isUsableBits urlBits then urlBits else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "fetchUrlGet" fetchUrlGetBits
        let wasmBytesGetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "wasmBytesGet" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then int64 Js.Value.Tagged.jsNull
                        else
                            let bytes = Js.Runtime.NetRuntime.getNamedProperty hidden "wasmBytes" |> normalizeBits
                            if isUsableBits bytes then bytes else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "wasmBytesGet" wasmBytesGetBits
        let wasmBytesSetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "wasmBytesSet" (fun _ args ->
                try
                    let bits = argBits args 0
                    let valueBits = argBits args 1
                    if isUsableBits bits then
                        let hidden = ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if isUsableBits hidden then ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "wasmBytes" valueBits)
                    int64 Js.Value.Tagged.jsUndefined
                with _ -> int64 Js.Value.Tagged.jsUndefined)
        publishBridgeGlobal "wasmBytesSet" wasmBytesSetBits
        let dateValueGetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "dateValueGet" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then Js.Compile.Compile.domFloat 0.0
                    else
                        let hidden = getHiddenObjectBits |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if not (isUsableBits hidden) then Js.Compile.Compile.domFloat 0.0
                        else
                            let msBits = Js.Runtime.NetRuntime.getNamedProperty hidden "dateMs" |> normalizeBits
                            if msBits = int64 Js.Value.Tagged.jsUndefined then Js.Compile.Compile.domFloat 0.0 else msBits
                with _ -> Js.Compile.Compile.domFloat 0.0)
        publishBridgeGlobal "dateValueGet" dateValueGetBits
        let dateValueSetBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "dateValueSet" (fun _ args ->
                try
                    let bits = argBits args 0
                    let valueBits = argBits args 1
                    let value =
                        if valueBits = int64 Js.Value.Tagged.jsUndefined || valueBits = int64 Js.Value.Tagged.jsNull then 0.0
                        else
                            let s = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 valueBits))
                            match Double.TryParse(s, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                            | true, v -> v
                            | _ -> 0.0
                    let valueBitsNorm = Js.Compile.Compile.domFloat value
                    if isUsableBits bits then
                        let hidden = ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if isUsableBits hidden then ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hidden "dateMs" valueBitsNorm)
                    valueBitsNorm
                with _ -> Js.Compile.Compile.domFloat 0.0)
        publishBridgeGlobal "dateValueSet" dateValueSetBits
        let elementDatasetStateBits =
            Js.Runtime.ObjectDef.defineMethodValue jit "elementDatasetState" (fun _ args ->
                try
                    let bits = argBits args 0
                    if not (isUsableBits bits) then int64 Js.Value.Tagged.jsNull
                    else
                        let hidden = ensureHiddenObjectBitsGlobal |> fun fn -> Js.Runtime.ObjectDef.invokeMethod jit fn (int64 Js.Value.Tagged.jsUndefined) [| bits |] |> normalizeBits
                        if isUsableBits hidden then hidden else int64 Js.Value.Tagged.jsNull
                with _ -> int64 Js.Value.Tagged.jsNull)
        publishBridgeGlobal "elementDatasetState" elementDatasetStateBits
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_get_element_by_id_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun idBits ->
                try
                    let id = Js.Compile.Compile.domValueToString idBits
                    wrappedGetElementById id
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_bridge_query_selector_wrapped"
            (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleBits selectorBits ->
                try
                    let rootHandleValue = Js.Value.Tagged.JsValue.FromBits(int32 rootHandleBits)
                    let rootHandle = if rootHandleValue.IsSmi then rootHandleValue.ToSmi() else 0
                    let selector = Js.Compile.Compile.domValueToString selectorBits
                    wrappedQuerySelector rootHandle selector
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_bridge_query_all_wrapped"
            (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleBits selectorBits ->
                try
                    let rootHandleValue = Js.Value.Tagged.JsValue.FromBits(int32 rootHandleBits)
                    let rootHandle = if rootHandleValue.IsSmi then rootHandleValue.ToSmi() else 0
                    let selector = Js.Compile.Compile.domValueToString selectorBits
                    wrappedQueryAllArray rootHandle selector
                with _ -> Js.Runtime.ObjectDef.arrayValue [||]))
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_bridge_query_by_class_wrapped"
            (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleBits classBits ->
                try
                    let rootHandleValue = Js.Value.Tagged.JsValue.FromBits(int32 rootHandleBits)
                    let rootHandle = if rootHandleValue.IsSmi then rootHandleValue.ToSmi() else 0
                    let className = Js.Compile.Compile.domValueToString classBits
                    wrappedQueryByClassArray rootHandle className
                with _ -> Js.Runtime.ObjectDef.arrayValue [||]))
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_bridge_query_by_tag_wrapped"
            (Js.Compile.Compile.DomBinaryDelegate(fun rootHandleBits tagBits ->
                try
                    let rootHandleValue = Js.Value.Tagged.JsValue.FromBits(int32 rootHandleBits)
                    let rootHandle = if rootHandleValue.IsSmi then rootHandleValue.ToSmi() else 0
                    let tagName = Js.Compile.Compile.domValueToString tagBits
                    wrappedQueryByTagArray rootHandle tagName
                with _ -> Js.Runtime.ObjectDef.arrayValue [||]))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_create_element_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun tagBits ->
                try
                    let tagName = Js.Compile.Compile.domValueToString tagBits
                    wrappedCreateElement tagName
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_create_text_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun textBits ->
                try
                    let text = Js.Compile.Compile.domValueToString textBits
                    wrappedCreateTextNode text
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_create_comment_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun textBits ->
                try
                    let text = Js.Compile.Compile.domValueToString textBits
                    wrappedCreateComment text
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_bridge_create_document_fragment_wrapped"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                try
                    wrappedCreateDocumentFragment ()
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_parent_node_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (parentNodeHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_first_child_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (firstChildHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_last_child_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (lastChildHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_next_sibling_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (nextSiblingHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_previous_sibling_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (previousSiblingHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_child_nodes_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedChildNodesArray handle
                with _ -> Js.Runtime.ObjectDef.arrayValue [||]))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_children_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedElementChildrenArray handle
                with _ -> Js.Runtime.ObjectDef.arrayValue [||]))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_first_element_child_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (tryGetFirstElementChildHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_last_element_child_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (tryGetLastElementChildHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_next_element_sibling_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (tryGetNextElementSiblingHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_bridge_previous_element_sibling_wrapped"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let handleValue = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if handleValue.IsSmi then handleValue.ToSmi() else 0
                    wrappedRelatedNode handle (tryGetPreviousElementSiblingHandle handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        eprintfn "[apply-inline-scripts] after-dom-builtins-a"
        eprintfn "[apply-inline-scripts] before-dom-builtins-b"
        // Register history builtins
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_push_state"
            (Js.Compile.Compile.DomUnaryDelegate(fun urlBits ->
                try
                    let url = Js.Compile.Compile.domValueToString urlBits
                    match pushStateCallback with
                    | Some cb -> cb url
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_replace_state"
            (Js.Compile.Compile.DomUnaryDelegate(fun urlBits ->
                try
                    let url = Js.Compile.Compile.domValueToString urlBits
                    match replaceStateCallback with
                    | Some cb -> cb url
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        // Register navigation builtins
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_navigate"
            (Js.Compile.Compile.DomUnaryDelegate(fun urlBits ->
                try
                    let url = Js.Compile.Compile.domValueToString urlBits
                    match navigateCallback with
                    | Some cb -> cb url
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_reload"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                match reloadCallback with
                | Some cb -> cb ()
                | None -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_go_back"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                match goBackCallback with
                | Some cb -> cb ()
                | None -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_go_forward"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                match goForwardCallback with
                | Some cb -> cb ()
                | None -> ()
                int64 Js.Value.Tagged.jsUndefined))
        eprintfn "[apply-inline-scripts] after-dom-builtins-b"
        // Register viewport size builtins
        eprintfn "[apply-inline-scripts] before-dom-builtins-c"
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_viewport_width"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                match getViewportWidthCallback with
                | Some cb -> int64 (Js.Value.Tagged.mkSmi (cb()))
                | None -> int64 (Js.Value.Tagged.mkSmi 1280)))
        Js.Compile.Compile.registerDomBuiltin0 jit "bc_viewport_height"
            (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                match getViewportHeightCallback with
                | Some cb -> int64 (Js.Value.Tagged.mkSmi (cb()))
                | None -> int64 (Js.Value.Tagged.mkSmi 800)))
        // DOMParser: parse HTML string and return handle to root element
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_dom_parse_html"
            (Js.Compile.Compile.DomUnaryDelegate(fun htmlBits ->
                try
                    let html = Js.Compile.Compile.domValueToString htmlBits
                    let parsed = Browser.DomService.parseHtml html
                    let root = Browser.MutableDomService.fromDomNode handles.Factory parsed
                    handles.AllocateTree(root)
                    let handle = handles.TryGetHandle(root) |> Option.defaultValue 0
                    int64 (Js.Value.Tagged.mkSmi handle)
                with _ -> int64 Js.Value.Tagged.jsNull))
        // matchMedia: evaluate media query string against viewport
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_match_media"
            (Js.Compile.Compile.DomUnaryDelegate(fun queryBits ->
                try
                    let query = Js.Compile.Compile.domValueToString queryBits
                    let vw =
                        match getViewportWidthCallback with
                        | Some cb -> float (cb())
                        | None -> 1280.0
                    let vh =
                        match getViewportHeightCallback with
                        | Some cb -> float (cb())
                        | None -> 800.0
                    let matches = Browser.StyleService.evaluateMediaQuery query vw vh
                    if matches then int64 Js.Value.Tagged.jsTrue
                    else int64 Js.Value.Tagged.jsFalse
                with _ -> int64 Js.Value.Tagged.jsFalse))
        // console.log/warn/error: output to stdout
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_console_log"
            (Js.Compile.Compile.DomUnaryDelegate(fun msgBits ->
                try
                    let msg = Js.Compile.Compile.domValueToString msgBits
                    printfn "[console.log] %s" msg
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_console_warn"
            (Js.Compile.Compile.DomUnaryDelegate(fun msgBits ->
                try
                    let msg = Js.Compile.Compile.domValueToString msgBits
                    eprintfn "[console.warn] %s" msg
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_console_error"
            (Js.Compile.Compile.DomUnaryDelegate(fun msgBits ->
                try
                    let msg = Js.Compile.Compile.domValueToString msgBits
                    eprintfn "[console.error] %s" msg
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        eprintfn "[apply-inline-scripts] after-dom-builtins-c"
        // Parse page URL for window.location fields
        let locHref, locProtocol, locHost, locHostname, locPort, locPathname, locSearch, locHash, locOrigin =
            match pageUrl with
            | Some url when url.Length > 0 ->
                try
                    let uri = System.Uri(url)
                    let proto = uri.Scheme + ":"
                    let host = if uri.IsDefaultPort then uri.Host else sprintf "%s:%d" uri.Host uri.Port
                    let port = if uri.IsDefaultPort then "" else string uri.Port
                    let origin = sprintf "%s://%s" uri.Scheme (if uri.IsDefaultPort then uri.Host else sprintf "%s:%d" uri.Host uri.Port)
                    (url, proto, host, uri.Host, port, uri.AbsolutePath, uri.Query, uri.Fragment, origin)
                with _ -> (url, "", "", "", "", "/", "", "", "")
            | _ -> ("", "", "", "", "", "/", "", "", "")
        try
            if browserDebugEnabled() then
                eprintfn "[apply-inline-scripts] before-bridge-prelude-string"
            let bridgePrelude = $"""
// KEEP SMALL: thin JS around runtime-owned prototypes can be fine.
// MOVE: large substrate ownership should leave the prelude.
//@@SECTION@@
function Event(type, options) {{
  var self = (this && typeof this === "object" && this !== window) ? this : Object.create(bridgeCtorProto("Event", null));
  self.type = type || "";
  self.bubbles = !!(options && options.bubbles);
  self.cancelable = !!(options && options.cancelable);
  self.isTrusted = !!(options && options.isTrusted);
  self.timeStamp = 0;
  self.defaultPrevented = false;
  self.target = null;
  self.currentTarget = null;
  self.eventPhase = 0;
  evResetInternal(self);
  return self;
}}
function bridgeCtorProto(name, fallback) {{
  try {{
    var ctor = (typeof globalThis !== "undefined" && globalThis) ? globalThis[name] : undefined;
    if (typeof ctor === "function" && ctor.prototype) return ctor.prototype;
  }} catch (_bridge_ctor_proto_err) {{}}
  return fallback;
}}
Event.prototype = bridgeCtorProto("Event", null);
Event.NONE = 0;
Event.CAPTURING_PHASE = 1;
Event.AT_TARGET = 2;
Event.BUBBLING_PHASE = 3;
//@@SECTION@@
function CustomEvent(type, options) {{
  Event.call(this, type, options);
  this.detail = (options && options.detail !== undefined) ? options.detail : null;
}}
CustomEvent.prototype = {{}};
bridgeSetPrototype(CustomEvent.prototype, bridgeCtorProto("Event", null));
function KeyboardEvent(type, options) {{
  Event.call(this, type, options);
  this.key = (options && options.key !== undefined) ? ("" + options.key) : "";
  this.code = (options && options.code !== undefined) ? ("" + options.code) : "";
  this.ctrlKey = !!(options && options.ctrlKey);
  this.shiftKey = !!(options && options.shiftKey);
  this.altKey = !!(options && options.altKey);
  this.metaKey = !!(options && options.metaKey);
  this.repeat = !!(options && options.repeat);
  this.location = (options && options.location !== undefined) ? (options.location | 0) : 0;
  this.isComposing = !!(options && options.isComposing);
  this.charCode = (options && options.charCode !== undefined) ? (options.charCode | 0) : 0;
  this.keyCode = (options && options.keyCode !== undefined) ? (options.keyCode | 0) : 0;
  this.which = (options && options.which !== undefined) ? (options.which | 0) : this.keyCode;
}}
KeyboardEvent.prototype = {{}};
bridgeSetPrototype(KeyboardEvent.prototype, bridgeCtorProto("Event", null));
KeyboardEvent.DOM_KEY_LOCATION_STANDARD = 0;
KeyboardEvent.DOM_KEY_LOCATION_LEFT = 1;
KeyboardEvent.DOM_KEY_LOCATION_RIGHT = 2;
KeyboardEvent.DOM_KEY_LOCATION_NUMPAD = 3;
//@@SECTION@@
function MouseEvent(type, options) {{
  Event.call(this, type, options);
  this.clientX = (options && options.clientX !== undefined) ? (+options.clientX) : 0;
  this.clientY = (options && options.clientY !== undefined) ? (+options.clientY) : 0;
  this.pageX = (options && options.pageX !== undefined) ? (+options.pageX) : this.clientX;
  this.pageY = (options && options.pageY !== undefined) ? (+options.pageY) : this.clientY;
  this.screenX = (options && options.screenX !== undefined) ? (+options.screenX) : this.clientX;
  this.screenY = (options && options.screenY !== undefined) ? (+options.screenY) : this.clientY;
  this.offsetX = (options && options.offsetX !== undefined) ? (+options.offsetX) : 0;
  this.offsetY = (options && options.offsetY !== undefined) ? (+options.offsetY) : 0;
  this.movementX = (options && options.movementX !== undefined) ? (+options.movementX) : 0;
  this.movementY = (options && options.movementY !== undefined) ? (+options.movementY) : 0;
  this.button = (options && options.button !== undefined) ? (options.button | 0) : 0;
  this.buttons = (options && options.buttons !== undefined) ? (options.buttons | 0) : ((this.type === "mouseup") ? 0 : 1);
  this.ctrlKey = !!(options && options.ctrlKey);
  this.shiftKey = !!(options && options.shiftKey);
  this.altKey = !!(options && options.altKey);
  this.metaKey = !!(options && options.metaKey);
  this.relatedTarget = (options && options.relatedTarget) ? options.relatedTarget : null;
}}
MouseEvent.prototype = {{}};
bridgeSetPrototype(MouseEvent.prototype, bridgeCtorProto("Event", null));
function evNormalizeListenerOptions(opts) {{
  var capture = false;
  var once = false;
  var passive = false;
  if (opts === true || opts === false) {{
    capture = !!opts;
  }} else if (opts) {{
    capture = !!opts.capture;
    once = !!opts.once;
    passive = !!opts.passive;
  }}
  return {{ capture: capture, once: once, passive: passive }};
}}
function bridgeArrayPush(arr, value) {{
  arr[arr.length] = value;
}}
function evInternal(ev, create) {{
  if (!ev) return null;
  return evGetInternal(ev, create);
}}
function evResetInternal(ev) {{
  var meta = evInternal(ev, true);
  if (!meta) return;
  meta.stopped = false;
  meta.stopImmediate = false;
  meta.inPassive = false;
  meta.path = null;
}}
function evStopped(ev) {{
  var meta = evInternal(ev, false);
  return !!(meta && meta.stopped);
}}
function evStopImmediate(ev) {{
  var meta = evInternal(ev, false);
  return !!(meta && meta.stopImmediate);
}}
function evSetStopped(ev) {{
  var meta = evInternal(ev, true);
  if (meta) meta.stopped = true;
}}
function evSetStopImmediate(ev) {{
  var meta = evInternal(ev, true);
  if (meta) {{
    meta.stopped = true;
    meta.stopImmediate = true;
  }}
}}
function evInPassive(ev) {{
  var meta = evInternal(ev, false);
  return !!(meta && meta.inPassive);
}}
function evSetPassive(ev, value) {{
  var meta = evInternal(ev, true);
  if (meta) meta.inPassive = !!value;
}}
// MOVE TO RUNTIME: listener registry/dispatch is foundational substrate and
// should not remain a large authored prelude system.
function evListenerList(target, create) {{
  if (!target) return null;
  return evGetListenerList(target, create);
}}
function evListenerEqualsAt(list, index, type, listener, capture) {{
  return !!list &&
         list[index] === type &&
         list[index + 1] === listener &&
         !!list[index + 2] === !!capture;
}}
function evInvokeListener(currentTarget, listener, ev) {{
  if (!listener) return;
  if (typeof listener === "function") {{
    // Temporary baseline bring-up repair: invoke listeners directly instead of
    // round-tripping the callback through a target property slot.
    listener.call(currentTarget, ev);
    return;
  }}
  if (listener.handleEvent) listener.handleEvent.call(listener, ev);
}}
function evListenerPresent(list, type, listener, capture) {{
  if (!list) return false;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, listener, capture)) return true;
    i = i + 5;
  }}
  return false;
}}
function evRemoveListenerRecord(target, type, listener, capture) {{
  var list = evListenerList(target, false);
  if (!list) return;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, listener, capture)) {{
      list[i] = null;
      list[i + 1] = null;
      list[i + 2] = false;
      list[i + 3] = false;
      list[i + 4] = false;
      return;
    }}
    i = i + 5;
  }}
}}
function evDispatchListenersForTarget(currentTarget, ev, capturePhase) {{
  var list = evListenerList(currentTarget, false);
  if (!list) {{
    if (!capturePhase) {{
      if (typeof currentTarget["on" + ev.type] === "function" && !evStopImmediate(ev)) currentTarget["on" + ev.type](ev);
    }}
    return;
  }}
  var snapshot = [];
  var i = 0;
  while (i + 4 < list.length) {{
    if (list[i] === ev.type && !!list[i + 2] === !!capturePhase) {{
      bridgeArrayPush(snapshot, list[i]);
      bridgeArrayPush(snapshot, list[i + 1]);
      bridgeArrayPush(snapshot, list[i + 2]);
      bridgeArrayPush(snapshot, list[i + 3]);
      bridgeArrayPush(snapshot, list[i + 4]);
    }}
    i = i + 5;
  }}
  i = 0;
  while (i + 4 < snapshot.length) {{
    if (evStopImmediate(ev)) return;
    var snapType = snapshot[i];
    var snapListener = snapshot[i + 1];
    var snapCapture = !!snapshot[i + 2];
    var snapOnce = !!snapshot[i + 3];
    var snapPassive = !!snapshot[i + 4];
    if (evListenerPresent(list, snapType, snapListener, snapCapture)) {{
      if (!snapListener) {{
        i = i + 5;
        continue;
      }}
      evSetPassive(ev, snapPassive);
      if (snapOnce) evRemoveListenerRecord(currentTarget, snapType, snapListener, snapCapture);
      evInvokeListener(currentTarget, snapListener, ev);
      evSetPassive(ev, false);
    }}
    i = i + 5;
  }}
  if (!capturePhase) {{
    if (typeof currentTarget["on" + ev.type] === "function" && !evStopImmediate(ev)) currentTarget["on" + ev.type](ev);
  }}
}}
function evParentNode(node) {{
  if (!node) return null;
  if (node === window) return null;
  if (node === document) return window;
  if (!hostHandleOf(node)) return null;
  var parent = node.parentNode;
  if (parent) return parent;
  var root = (document && document.documentElement) || (document && document.body) || null;
  if (!root || typeof root.contains !== "function") return null;
  if (node === root || root.contains(node)) return document;
  return null;
}}
function evDispatchCapture(node, target, ev) {{
  if (!node) return;
  var parent = evParentNode(node);
  if (parent) evDispatchCapture(parent, target, ev);
  if (node !== target && !evStopped(ev)) {{
    ev.eventPhase = Event.CAPTURING_PHASE;
    ev.currentTarget = node;
    var meta = evInternal(ev, true);
    if (meta) meta.stopImmediate = false;
    evDispatchListenersForTarget(node, ev, true);
  }}
}}
function bridgeAddEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, true);
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, listener, opts.capture)) return;
    i = i + 5;
  }}
  bridgeArrayPush(list, normalizedType);
  bridgeArrayPush(list, listener);
  bridgeArrayPush(list, !!opts.capture);
  bridgeArrayPush(list, !!opts.once);
  bridgeArrayPush(list, !!opts.passive);
}}
function bridgeRemoveEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, false);
  if (!list) return;
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, listener, opts.capture)) {{
      list[i] = null;
      list[i + 1] = null;
      list[i + 2] = false;
      list[i + 3] = false;
      list[i + 4] = false;
      return;
    }}
    i = i + 5;
  }}
}}
function bridgeDispatchEvent(target, ev) {{
  if (!ev || !ev.type) return true;
  ev.target = target;
  ev.currentTarget = null;
  ev.defaultPrevented = false;
  evResetInternal(ev);
  evDispatchCapture(target, target, ev);

  if (!evStopped(ev)) {{
    ev.eventPhase = Event.AT_TARGET;
    ev.currentTarget = target;
    var metaAt = evInternal(ev, true);
    if (metaAt) metaAt.stopImmediate = false;
    evDispatchListenersForTarget(target, ev, true);
    if (!evStopImmediate(ev)) {{
      var metaAt2 = evInternal(ev, true);
      if (metaAt2) metaAt2.stopImmediate = false;
      evDispatchListenersForTarget(target, ev, false);
    }}
  }}

  if (ev.bubbles && !evStopped(ev)) {{
    var bubbleTarget = evParentNode(target);
    while (bubbleTarget) {{
      if (evStopped(ev)) break;
      ev.eventPhase = Event.BUBBLING_PHASE;
      ev.currentTarget = bubbleTarget;
      var metaBubble = evInternal(ev, true);
      if (metaBubble) metaBubble.stopImmediate = false;
      evDispatchListenersForTarget(bubbleTarget, ev, false);
      bubbleTarget = evParentNode(bubbleTarget);
    }}
  }}

  ev.eventPhase = Event.NONE;
  ev.currentTarget = null;
  return !ev.defaultPrevented;
}}
//@@SECTION@@
function bridgeIsCeUp(node) {{
  try {{
    return !!ceIsUp(node);
  }} catch (_bridge_is_ce_up_err) {{}}
  return false;
}}
function bridgeSetCeUp(node, value) {{
  try {{
    ceSetUp(node, value);
  }} catch (_bridge_set_ce_up_err) {{}}
}}
//@@SECTION@@
//@@SECTION@@
//@@SECTION@@
//@@SECTION@@
function bridgeSetPrototype(obj, proto) {{
  if (!obj || !proto) return obj;
  bridgeSetProtoShadow(obj, proto);
  if (typeof Object.setPrototypeOf === "function") {{
    Object.setPrototypeOf(obj, proto);
  }}
  return obj;
}}

//@@SECTION@@
var document = {{}};
try {{
  bridgeSetPrototype(document, bridgeCtorProto("Document", null));
}} catch (_bridge_doc_shadow_err) {{}}
try {{
  bridgeSetProtoShadow(document, bridgeCtorProto("Document", null));
}} catch (_bridge_doc_proto_shadow_err) {{}}
try {{
}} catch (_bridge_doc_surface_err) {{}}
document.addEventListener = bridgeCtorProto("EventTarget", null).addEventListener;
document.removeEventListener = bridgeCtorProto("EventTarget", null).removeEventListener;
document.dispatchEvent = bridgeCtorProto("EventTarget", null).dispatchEvent;
var window = this;
window.addEventListener = bridgeCtorProto("EventTarget", null).addEventListener;
window.removeEventListener = bridgeCtorProto("EventTarget", null).removeEventListener;
window.dispatchEvent = bridgeCtorProto("EventTarget", null).dispatchEvent;
bridgeSetPrototype(window, bridgeCtorProto("EventTarget", null));
window.window = window;
window.self = window;
window.document = document;
try {{ document.defaultView = window; }} catch (_bridge_doc_default_view_err) {{}}
try {{ window.window = window; }} catch (_e_ww) {{}}
try {{ window.self = window; }} catch (_e_ws) {{}}
try {{ window.document = document; }} catch (_e_wd) {{}}
try {{ Object.defineProperty(window, "innerWidth", {{ get: function() {{ return 1920; }} }}); }} catch (_bridge_inner_width_err) {{ window.innerWidth = 1920; }}
try {{ Object.defineProperty(window, "innerHeight", {{ get: function() {{ return 1080; }} }}); }} catch (_bridge_inner_height_err) {{ window.innerHeight = 1080; }}
//@@SECTION@@
window.scroll = window.scrollTo;
Object.defineProperty(window, "outerWidth", {{ get: function() {{ return 1920; }} }});
Object.defineProperty(window, "outerHeight", {{ get: function() {{ return 1080; }} }});
//@@SECTION@@
//@@SECTION@@
var self = window;
var globalThis = window;
var MutationObserver = window.MutationObserver;
var ResizeObserver = window.ResizeObserver;
var IntersectionObserver = window.IntersectionObserver;
var customElements = window.customElements;
var HTMLElement = (typeof HTMLElement === "function") ? HTMLElement : window.HTMLElement;
//@@SECTION@@
var queueMicrotask = window.queueMicrotask;
var fetch = window.fetch;
var URL = window.URL;
var URLSearchParams = window.URLSearchParams;
var TextEncoder = window.TextEncoder;
var TextDecoder = window.TextDecoder;
var AbortController = window.AbortController;
var AbortSignal = window.AbortSignal;
var DOMParser = window.DOMParser;
var XMLSerializer = window.XMLSerializer;
//@@SECTION@@
var ytcfgData = {{}};
//@@SECTION@@
function ytcfgGet(key, defValue) {{
  return Object.prototype.hasOwnProperty.call(ytcfgData, key) ? ytcfgData[key] : defValue;
}}
function ytcfgSet(key, value) {{
  if (arguments.length === 1 && key && typeof key === "object") {{
    for (var k in key) {{
      if (Object.prototype.hasOwnProperty.call(key, k)) {{
        ytcfgData[k] = key[k];
      }}
    }}
    return;
  }}
  ytcfgData[key] = value;
}}
//@@SECTION@@
var ytcfg = ytcfgData;
ytcfg.data_ = ytcfgData;
ytcfg.d = ytcfgData;
ytcfg.get = ytcfgGet;
ytcfg.set = ytcfgSet;
window.ytcfg = ytcfg;

//@@SECTION@@
// ---- Date constructor (overrides core prelude stub) ----
var DateProto = {{}};
var getDateValue = function(obj) {{ return dateValueGet(obj); }};
var setDateValue = function(obj, value) {{ return dateValueSet(obj, value); }};
DateProto.getTime = function() {{ return getDateValue(this); }};
DateProto.valueOf = function() {{ return getDateValue(this); }};
DateProto.getFullYear = function() {{ return 1970; }};
DateProto.getMonth = function() {{ return 0; }};
DateProto.getDate = function() {{ return 1; }};
DateProto.getHours = function() {{ return 0; }};
DateProto.getMinutes = function() {{ return 0; }};
DateProto.getSeconds = function() {{ return 0; }};
DateProto.getMilliseconds = function() {{ return 0; }};
DateProto.getDay = function() {{ return 4; }};
DateProto.getTimezoneOffset = function() {{ return 0; }};
DateProto.getUTCFullYear = function() {{ return 1970; }};
DateProto.getUTCMonth = function() {{ return 0; }};
DateProto.getUTCDate = function() {{ return 1; }};
DateProto.getUTCHours = function() {{ return 0; }};
DateProto.getUTCMinutes = function() {{ return 0; }};
DateProto.getUTCSeconds = function() {{ return 0; }};
DateProto.getUTCMilliseconds = function() {{ return 0; }};
DateProto.getUTCDay = function() {{ return 4; }};
DateProto.toISOString = function() {{ return "1970-01-01T00:00:00.000Z"; }};
DateProto.toUTCString = function() {{ return "Thu, 01 Jan 1970 00:00:00 GMT"; }};
DateProto.toGMTString = DateProto.toUTCString;
DateProto.toString = function() {{ return "Thu Jan 01 1970 00:00:00 GMT+0000"; }};
DateProto.toDateString = function() {{ var s = this.toString(); return s.slice(0, 15); }};
DateProto.toTimeString = function() {{ var s = this.toString(); return s.slice(16); }};
DateProto.toJSON = function() {{ return this.toISOString(); }};
DateProto.toLocaleDateString = function() {{ return this.getFullYear() + "/" + (this.getMonth() + 1) + "/" + this.getDate(); }};
DateProto.toLocaleTimeString = function() {{ return this.getHours() + ":" + (this.getMinutes() < 10 ? "0" : "") + this.getMinutes() + ":" + (this.getSeconds() < 10 ? "0" : "") + this.getSeconds(); }};
DateProto.toLocaleString = function() {{ return this.toLocaleDateString() + " " + this.toLocaleTimeString(); }};
DateProto.setTime = function(ms) {{ return setDateValue(this, ms); }};
DateProto.setFullYear = function(y) {{ return getDateValue(this); }};
DateProto.setMonth = function(m) {{ return getDateValue(this); }};
DateProto.setDate = function(d) {{ return getDateValue(this); }};
DateProto.setHours = function(h) {{ return getDateValue(this); }};
DateProto.setMinutes = function(mi) {{ return getDateValue(this); }};
DateProto.setSeconds = function(s) {{ return getDateValue(this); }};
DateProto.setMilliseconds = function(ms) {{ return getDateValue(this); }};
Date = function Date(a, b, c, d, e, f, g) {{
  var obj = {{}};
  bridgeSetPrototype(obj, DateProto);
  if (a === undefined) {{
    setDateValue(obj, 0);
  }} else if (typeof a === "string" && b === undefined) {{
    setDateValue(obj, 0);
  }} else if (typeof a === "number" && b === undefined) {{
    setDateValue(obj, a);
  }} else {{
    setDateValue(obj, 0);
  }}
  return obj;
}};
Date.now = function() {{ return 0; }};
Date.parse = function(s) {{ return 0; }};
Date.UTC = function(y, m, d, h, mi, s, ms) {{
  var dt = Date(y, m !== undefined ? m : 0, d !== undefined ? d : 1, h !== undefined ? h : 0, mi !== undefined ? mi : 0, s !== undefined ? s : 0, ms !== undefined ? ms : 0);
  var offset = dt.getTimezoneOffset();
  return dt.getTime() + offset * 60000;
}};
window.Date = Date;

window.MessageEvent = MessageEvent;

// ---- MessageChannel (used by React 18 scheduler) ----
function MessagePort() {{
  this.onmessage = null;
  this._other = null;
}}
MessagePort.prototype.postMessage = function(data) {{
  var other = this._other;
  if (other && other.onmessage) {{
    var handler = other.onmessage;
    setTimeout(function() {{
      handler(new MessageEvent("message", {{ data: data }}));
    }}, 0);
  }}
}};
MessagePort.prototype.start = function() {{}};
MessagePort.prototype.close = function() {{ this.onmessage = null; }};
MessagePort.prototype.addEventListener = function(type, fn) {{
  if (type === "message") this.onmessage = fn;
}};
MessagePort.prototype.removeEventListener = function() {{}};

function MessageChannel() {{
  this.port1 = new MessagePort();
  this.port2 = new MessagePort();
  this.port1._other = this.port2;
  this.port2._other = this.port1;
}}
window.MessageChannel = MessageChannel;
window.MessagePort = MessagePort;

// ---- WebSocket ----
function CloseEvent(type, init) {{
  this.type = type;
  this.code = init && init.code !== undefined ? init.code : 1000;
  this.reason = init && init.reason !== undefined ? init.reason : "";
  this.wasClean = !!(init && init.wasClean);
  this.bubbles = false;
  this.cancelable = false;
  this.defaultPrevented = false;
  this.timeStamp = 0;
}}
CloseEvent.prototype.preventDefault = function() {{ this.defaultPrevented = true; }};
CloseEvent.prototype.stopPropagation = function() {{}};
CloseEvent.prototype.stopImmediatePropagation = function() {{}};
window.CloseEvent = CloseEvent;

function WebSocket(url, protocols) {{
  this.url = url;
  this.readyState = 0;
  this.protocol = "";
  this.extensions = "";
  this.bufferedAmount = 0;
  this.binaryType = "blob";
  this.onopen = null;
  this.onmessage = null;
  this.onclose = null;
  this.onerror = null;
}}
WebSocket.prototype.CONNECTING = 0;
WebSocket.prototype.OPEN = 1;
WebSocket.prototype.CLOSING = 2;
WebSocket.prototype.CLOSED = 3;
window.WebSocket = WebSocket;


// FormData runtime surface installed from F#

// =================================================================
// Blob / File / FileReader / URL.createObjectURL
// =================================================================

// MediaSource + SourceBuffer (MSE)
            """
            if browserDebugEnabled() then
                eprintfn "[apply-inline-scripts] after-bridge-prelude-string"
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] enter"
            // Make handle table available for builtins (e.g. $bc_computed_style)
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] before-handle-table"
            currentHandleTable <- Some handles
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] after-handle-table"
            // Reset JS heap and shape table to post-prelude state.
            // This prevents shape table OOM from accumulating 900+ shapes per navigation.
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] before-reset"
            Js.Program.resetForNavigation()
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] after-reset"
            // Drain stale ring events from previous page
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] before-drain"
            Browser.SharedMemory.drainBrowserToJs region
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] after-drain"
            let bridgePreludeSections =
                if browserDebugEnabled() then
                    eprintfn "[bridge-prelude-setup] before-sections"
                if System.Environment.GetEnvironmentVariable("NO_SECTION") <> null then
                    [bridgePrelude.Replace("//@@SECTION@@\n", "")]
                else
                    bridgePrelude.Split([|"//@@SECTION@@\n"|], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.toList
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-setup] after-sections count=%d" bridgePreludeSections.Length
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-call] start sections=%d" bridgePreludeSections.Length
            Js.Program.runBridgePrelude bridgePreludeSections |> ignore
            if browserDebugEnabled() then
                eprintfn "[bridge-prelude-call] done"
            let createLiveDomPrototypes () =
                let tryGetGlobalBits (name: string) =
                    Js.Runtime.NetRuntime.getGlobalProperty name
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let tryGetNamedBits targetBits name =
                    if targetBits = int64 Js.Value.Tagged.jsUndefined
                       || targetBits = int64 Js.Value.Tagged.jsNull
                       || targetBits = 0L then
                        int64 Js.Value.Tagged.jsUndefined
                    else
                        Js.Runtime.NetRuntime.getNamedProperty targetBits name
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let promoteCtorPrototype (ctorName: string) =
                    let ctorBits = tryGetGlobalBits ctorName
                    let oldProtoBits = tryGetNamedBits ctorBits "prototype"
                    if ctorBits <> int64 Js.Value.Tagged.jsUndefined
                       && ctorBits <> int64 Js.Value.Tagged.jsNull
                       && ctorBits <> 0L
                       && oldProtoBits <> int64 Js.Value.Tagged.jsUndefined
                       && oldProtoBits <> int64 Js.Value.Tagged.jsNull
                       && oldProtoBits <> 0L then
                        let liveProtoBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        Js.Compile.BridgeClass.setProto (int32 liveProtoBits) (int32 oldProtoBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe ctorBits "prototype" liveProtoBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe liveProtoBits "constructor" ctorBits)
                        livePrototypeRedirects.[oldProtoBits] <- liveProtoBits
                [
                    "Node"; "Element"; "HTMLElement"; "Document"
                    "DocumentFragment"; "ShadowRoot"
                    "CharacterData"; "Text"; "Comment"; "CDATASection"; "ProcessingInstruction"
                    "HTMLDivElement"; "HTMLSpanElement"; "HTMLAnchorElement"; "HTMLBodyElement"
                    "HTMLInputElement"; "HTMLCanvasElement"; "HTMLImageElement"; "Image"
                    "HTMLButtonElement"; "HTMLFormElement"; "HTMLSelectElement"; "HTMLOptionElement"
                    "HTMLTextAreaElement"; "HTMLTableElement"; "HTMLTableRowElement"; "HTMLTableCellElement"
                    "HTMLLabelElement"; "HTMLParagraphElement"; "HTMLHeadingElement"
                    "HTMLUListElement"; "HTMLOListElement"; "HTMLLIElement"; "HTMLPreElement"
                    "HTMLHRElement"; "HTMLBRElement"; "HTMLQuoteElement"; "HTMLMediaElement"
                    "HTMLVideoElement"; "HTMLAudioElement"; "HTMLSourceElement"; "HTMLIFrameElement"
                    "HTMLStyleElement"; "HTMLScriptElement"; "HTMLLinkElement"; "HTMLMetaElement"
                    "HTMLTemplateElement"; "HTMLUnknownElement"; "SVGElement"
                ]
                |> List.iter promoteCtorPrototype
                let documentBits = tryGetGlobalBits "document"
                let documentCtorBits = tryGetGlobalBits "Document"
                let documentProtoBits = tryGetNamedBits documentCtorBits "prototype"
                if documentBits <> int64 Js.Value.Tagged.jsUndefined
                   && documentBits <> int64 Js.Value.Tagged.jsNull
                   && documentBits <> 0L
                   && documentProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && documentProtoBits <> int64 Js.Value.Tagged.jsNull
                   && documentProtoBits <> 0L then
                    Js.Compile.BridgeClass.setProto (int32 documentBits) (int32 documentProtoBits)
            createLiveDomPrototypes()
            installCustomElementNativeMethods jit
            let installDocumentRuntimeAccessors () =
                let documentCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Document"
                if documentCtorBits <> int64 Js.Value.Tagged.jsUndefined && documentCtorBits <> 0L then
                    let documentProtoBits =
                        Js.Runtime.NetRuntime.getNamedProperty documentCtorBits "prototype"
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if documentProtoBits <> int64 Js.Value.Tagged.jsUndefined
                       && documentProtoBits <> int64 Js.Value.Tagged.jsNull
                       && documentProtoBits <> 0L then
                        let permanentStringBits (s: string) =
                            int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(s).Bits)
                        let getterName (name: string) = "Document." + name + "$get"
                        let setterName (name: string) = "Document." + name + "$set"
                        let makeGetter name impl =
                            Js.Runtime.ObjectDef.defineMethodValue jit (getterName name) impl
                        let makeSetter name impl =
                            Js.Runtime.ObjectDef.defineMethodValue jit (setterName name) impl
                        let defineDataProperty targetBits name valueBits =
                            Js.Runtime.ObjectDef.defineProperty targetBits { Name = name; Value = valueBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                        let defineAccessor name getterBits =
                            let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
                            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                            let keyBits = permanentStringBits name
                            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect documentProtoBits keyBits descBits)
                        let defineAccessorWithSetter name getterBits setterBits =
                            let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
                            Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                            Js.Runtime.ObjectDef.defineProperty descBits { Name = "set"; Value = setterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                            Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                            let keyBits = permanentStringBits name
                            ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect documentProtoBits keyBits descBits)
                        let hiddenSlotOrNullGetter name slot =
                            makeGetter name (fun thisBits _args ->
                                let value = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits slot
                                if value <> int64 Js.Value.Tagged.jsUndefined then value else int64 Js.Value.Tagged.jsNull)
                        let constantStringGetter name value =
                            makeGetter name (fun _thisBits _args -> permanentStringBits value)
                        let constantBitsGetter name valueBits =
                            makeGetter name (fun _thisBits _args -> valueBits)
                        let firstArgSetter name =
                            makeSetter name (fun _thisBits args ->
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined)
                        let currentScriptGetterBits =
                            hiddenSlotOrNullGetter "currentScript" Js.Runtime.NetRuntime.HiddenSlot.DocumentCurrentScript
                        let readyStateGetterBits =
                            makeGetter "readyState" (fun thisBits _args ->
                                let value = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentReadyState
                                if value <> int64 Js.Value.Tagged.jsUndefined then value
                                else permanentStringBits "loading")
                        let activeElementGetterBits =
                            makeGetter "activeElement" (fun thisBits _args ->
                                let value = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentActiveElement
                                if value <> int64 Js.Value.Tagged.jsUndefined && value <> int64 Js.Value.Tagged.jsNull then value
                                else
                                    let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                                    let hiddenValue =
                                        if hiddenBits <> int64 Js.Value.Tagged.jsUndefined && hiddenBits <> int64 Js.Value.Tagged.jsNull then
                                            Js.Runtime.NetRuntime.getNamedProperty hiddenBits "documentActiveElement"
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        else int64 Js.Value.Tagged.jsUndefined
                                    if hiddenValue <> int64 Js.Value.Tagged.jsUndefined && hiddenValue <> int64 Js.Value.Tagged.jsNull then hiddenValue
                                    else
                                        let bodyBits =
                                            Js.Runtime.NetRuntime.getNamedProperty thisBits "body"
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        if bodyBits <> int64 Js.Value.Tagged.jsUndefined then bodyBits else int64 Js.Value.Tagged.jsNull)
                        let documentElementGetterBits =
                            hiddenSlotOrNullGetter "documentElement" Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                        let singleDocumentElementArray thisBits =
                            let documentElementBits =
                                Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if documentElementBits <> int64 Js.Value.Tagged.jsUndefined
                               && documentElementBits <> int64 Js.Value.Tagged.jsNull
                               && documentElementBits <> 0L then
                                Js.Runtime.ObjectDef.arrayValue [| documentElementBits |]
                            else
                                Js.Runtime.ObjectDef.arrayValue [||]
                        let headGetterBits =
                            hiddenSlotOrNullGetter "head" Js.Runtime.NetRuntime.HiddenSlot.DocumentHeadNode
                        let bodyGetterBits =
                            hiddenSlotOrNullGetter "body" Js.Runtime.NetRuntime.HiddenSlot.DocumentBodyNode
                        let nodeTypeGetterBits =
                            constantBitsGetter "nodeType" (int64 (Js.Value.Tagged.mkSmi 9))
                        let nodeNameGetterBits =
                            constantStringGetter "nodeName" "#document"
                        let childNodesGetterBits =
                            makeGetter "childNodes" (fun thisBits _args ->
                                singleDocumentElementArray thisBits)
                        let childrenGetterBits =
                            makeGetter "children" (fun thisBits _args ->
                                singleDocumentElementArray thisBits)
                        let firstChildGetterBits =
                            hiddenSlotOrNullGetter "firstChild" Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                        let lastChildGetterBits =
                            hiddenSlotOrNullGetter "lastChild" Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                        let firstElementChildGetterBits =
                            hiddenSlotOrNullGetter "firstElementChild" Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                        let lastElementChildGetterBits =
                            hiddenSlotOrNullGetter "lastElementChild" Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                        let childElementCountGetterBits =
                            makeGetter "childElementCount" (fun thisBits _args ->
                                let value = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                                if value <> int64 Js.Value.Tagged.jsUndefined
                                   && value <> int64 Js.Value.Tagged.jsNull
                                   && value <> 0L then int64 (Js.Value.Tagged.mkSmi 1)
                                else int64 (Js.Value.Tagged.mkSmi 0))
                        let ownerDocumentGetterBits =
                            constantBitsGetter "ownerDocument" (int64 Js.Value.Tagged.jsNull)
                        let titleGetterBits =
                            makeGetter "title" (fun _thisBits _args ->
                                let titleHandle = querySelectorHandle "title"
                                if titleHandle > 0 then
                                    permanentStringBits (getTextContentByHandle titleHandle)
                                else
                                    permanentStringBits "")
                        let titleSetterBits =
                            makeSetter "title" (fun _thisBits args ->
                                let nextBits =
                                    if args.Length > 0 then args[0]
                                    else int64 Js.Value.Tagged.jsUndefined
                                let text =
                                    let value = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                    if value.IsNull || value.IsUndefined then ""
                                    else Js.Runtime.NetRuntime.valueToString value
                                let titleHandle =
                                    let existing = querySelectorHandle "title"
                                    if existing > 0 then existing
                                    else
                                        let headHandle = querySelectorHandle "head"
                                        if headHandle > 0 then
                                            let created = createElementHandle "title"
                                            if created > 0 then
                                                ignore (appendChildByHandle headHandle created)
                                                created
                                            else 0
                                        else 0
                                if titleHandle > 0 then
                                    ignore (setTextContentByHandle titleHandle text)
                                nextBits)
                        let cookieGetterBits =
                            constantStringGetter "cookie" ""
                        let cookieSetterBits = firstArgSetter "cookie"
                        let characterSetGetterBits = constantStringGetter "characterSet" "UTF-8"
                        let contentTypeGetterBits = constantStringGetter "contentType" "text/html"
                        let compatModeGetterBits = constantStringGetter "compatMode" "CSS1Compat"
                        let domainGetterBits =
                            makeGetter "domain" (fun _thisBits _args ->
                                let locationBits =
                                    Js.Runtime.NetRuntime.getGlobalProperty "location"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if locationBits <> int64 Js.Value.Tagged.jsUndefined
                                   && locationBits <> int64 Js.Value.Tagged.jsNull
                                   && locationBits <> 0L then
                                    let hostBits =
                                        Js.Runtime.NetRuntime.getNamedProperty locationBits "hostname"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if hostBits <> int64 Js.Value.Tagged.jsUndefined then hostBits
                                    else permanentStringBits ""
                                else
                                    permanentStringBits "")
                        let domainSetterBits = firstArgSetter "domain"
                        let referrerGetterBits = constantStringGetter "referrer" ""
                        let lastModifiedGetterBits = constantStringGetter "lastModified" ""
                        let defaultViewGetterBits =
                            makeGetter "defaultView" (fun _thisBits _args ->
                                Js.Runtime.NetRuntime.getGlobalProperty "window"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                        let urlGetterBits =
                            makeGetter "URL" (fun _thisBits _args ->
                                let locationBits =
                                    Js.Runtime.NetRuntime.getGlobalProperty "location"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if locationBits <> int64 Js.Value.Tagged.jsUndefined
                                   && locationBits <> int64 Js.Value.Tagged.jsNull
                                   && locationBits <> 0L then
                                    let hrefBits =
                                        Js.Runtime.NetRuntime.getNamedProperty locationBits "href"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if hrefBits <> int64 Js.Value.Tagged.jsUndefined then hrefBits
                                    else permanentStringBits ""
                                else
                                    permanentStringBits "")
                        let locationGetterBits =
                            makeGetter "location" (fun _thisBits _args ->
                                Js.Runtime.NetRuntime.getGlobalProperty "location"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                        let locationSetterBits =
                            makeSetter "location" (fun _thisBits args ->
                                let nextBits =
                                    if args.Length > 0 then args[0]
                                    else int64 Js.Value.Tagged.jsUndefined
                                let locationBits =
                                    Js.Runtime.NetRuntime.getGlobalProperty "location"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if locationBits <> int64 Js.Value.Tagged.jsUndefined
                                   && locationBits <> int64 Js.Value.Tagged.jsNull
                                   && locationBits <> 0L then
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty locationBits "href" nextBits)
                                nextBits)
                        let hiddenGetterBits = constantBitsGetter "hidden" (int64 Js.Value.Tagged.jsFalse)
                        let visibilityStateGetterBits = constantStringGetter "visibilityState" "visible"
                        let scrollingElementGetterBits =
                            makeGetter "scrollingElement" (fun thisBits _args ->
                                let documentElementBits =
                                    Js.Runtime.NetRuntime.getNamedProperty thisBits "documentElement"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if documentElementBits <> int64 Js.Value.Tagged.jsUndefined && documentElementBits <> int64 Js.Value.Tagged.jsNull then
                                    documentElementBits
                                else
                                    let bodyBits =
                                        Js.Runtime.NetRuntime.getNamedProperty thisBits "body"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if bodyBits <> int64 Js.Value.Tagged.jsUndefined then bodyBits else int64 Js.Value.Tagged.jsNull)
                        let mutable implementationBits = 0L
                        let createHtmlDocumentBits () =
                            let invokeMethod (targetBits: int64) (methodName: string) (args: int64[]) =
                                let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits methodName |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            let argString (args: int64[]) idx fallback =
                                if idx < args.Length then
                                    let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 args[idx])
                                    if jsValue.IsNull || jsValue.IsUndefined then fallback
                                    else Js.Runtime.NetRuntime.valueToString jsValue
                                else fallback
                            let newBody = wrappedCreateElement "body"
                            let newHead = wrappedCreateElement "head"
                            let newHtml = wrappedCreateElement "html"
                            ignore (invokeMethod newHtml "appendChild" [| newHead |])
                            ignore (invokeMethod newHtml "appendChild" [| newBody |])
                            let newDoc = int64 (Js.Compile.BridgeClass.createObject 8)
                            let docCtor = Js.Runtime.NetRuntime.getGlobalProperty "Document" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            let docProto = Js.Runtime.NetRuntime.getNamedProperty docCtor "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if docProto <> int64 Js.Value.Tagged.jsUndefined && docProto <> int64 Js.Value.Tagged.jsNull && docProto <> 0L then
                                Js.Compile.BridgeClass.setProto (int32 newDoc) (int32 docProto)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "body" newBody)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "head" newHead)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "documentElement" newHtml)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "defaultView" (int64 (Js.Compile.BridgeClass.createObject 4)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "createElement"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.createElement" (fun _ args ->
                                    let tagName = argString args 0 ""
                                    wrappedCreateElement tagName)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "createElementNS"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.createElementNS" (fun _ args ->
                                    let tagName = if args.Length > 1 then argString args 1 "" else argString args 0 ""
                                    wrappedCreateElement tagName)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "createTextNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.createTextNode" (fun _ args ->
                                    wrappedCreateTextNode (argString args 0 ""))))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "createComment"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.createComment" (fun _ args ->
                                    wrappedCreateComment (argString args 0 ""))))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "createDocumentFragment"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.createDocumentFragment" (fun _ _ ->
                                    wrappedCreateDocumentFragment ())))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "getElementById"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.getElementById" (fun _ _ ->
                                    int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "querySelector"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.querySelector" (fun _ _ ->
                                    int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "querySelectorAll"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument.querySelectorAll" (fun _ _ ->
                                    createArrayBits ())))
                            newDoc
                        let createTreeWalkerBits rootBits whatToShowBits filterBits =
                            let bitsToInt (bits: int64) =
                                let normalized = bits |> normalizeBits
                                if normalized = int64 Js.Value.Tagged.jsUndefined || normalized = int64 Js.Value.Tagged.jsNull then 0
                                else
                                    try Js.Value.Tagged.smiValue (int32 normalized)
                                    with _ ->
                                        try int (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 normalized)))
                                        with _ -> 0
                            let normalizeNode bits =
                                let normalized = bits |> normalizeBits
                                if normalized = int64 Js.Value.Tagged.jsUndefined then int64 Js.Value.Tagged.jsNull else normalized
                            let nodeMask bits =
                                let nodeTypeBits = Js.Runtime.NetRuntime.getNamedProperty bits "nodeType" |> normalizeBits
                                let nodeType = if nodeTypeBits <> int64 Js.Value.Tagged.jsNull && nodeTypeBits <> int64 Js.Value.Tagged.jsUndefined then bitsToInt nodeTypeBits else 0
                                match nodeType with
                                | 1 -> 0x1u
                                | 2 -> 0x2u
                                | 3 -> 0x4u
                                | 4 -> 0x8u
                                | 5 -> 0x10u
                                | 6 -> 0x20u
                                | 7 -> 0x40u
                                | 8 -> 0x80u
                                | 9 -> 0x100u
                                | 10 -> 0x200u
                                | 11 -> 0x400u
                                | _ -> 0u
                            let whatToShow =
                                if whatToShowBits = int64 Js.Value.Tagged.jsUndefined || whatToShowBits = int64 Js.Value.Tagged.jsNull then 0xFFFFFFFFu
                                else uint32 (max 0 (bitsToInt whatToShowBits))
                            let filterFnBits = normalizeBits filterBits
                            let acceptNode bits =
                                let nodeBits = normalizeNode bits
                                if nodeBits = int64 Js.Value.Tagged.jsNull then false
                                elif whatToShow <> 0xFFFFFFFFu && (nodeMask nodeBits &&& whatToShow) = 0u then false
                                elif filterFnBits = int64 Js.Value.Tagged.jsUndefined || filterFnBits = int64 Js.Value.Tagged.jsNull || filterFnBits = 0L then true
                                else
                                    let acceptMethod = Js.Runtime.NetRuntime.getNamedProperty filterFnBits "acceptNode" |> normalizeBits
                                    let resultBits =
                                        if acceptMethod <> int64 Js.Value.Tagged.jsUndefined && acceptMethod <> int64 Js.Value.Tagged.jsNull && acceptMethod <> 0L then
                                            Js.Runtime.ObjectDef.invokeMethod jit acceptMethod filterFnBits [| nodeBits |] |> normalizeBits
                                        else
                                            Js.Runtime.ObjectDef.invokeMethod jit filterFnBits (int64 Js.Value.Tagged.jsUndefined) [| nodeBits |] |> normalizeBits
                                    bitsToInt resultBits = 1
                            let rec nextInDocumentOrder nodeBits stayWithinBits =
                                let normalized = normalizeNode nodeBits
                                if normalized = int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsNull
                                else
                                    let childBits = Js.Runtime.NetRuntime.getNamedProperty normalized "firstChild" |> normalizeBits
                                    if childBits <> int64 Js.Value.Tagged.jsNull && childBits <> int64 Js.Value.Tagged.jsUndefined then childBits
                                    else
                                        let mutable scanBits = normalized
                                        let mutable found = int64 Js.Value.Tagged.jsNull
                                        while found = int64 Js.Value.Tagged.jsNull
                                              && scanBits <> int64 Js.Value.Tagged.jsNull
                                              && scanBits <> int64 Js.Value.Tagged.jsUndefined
                                              && scanBits <> stayWithinBits do
                                            let siblingBits = Js.Runtime.NetRuntime.getNamedProperty scanBits "nextSibling" |> normalizeBits
                                            if siblingBits <> int64 Js.Value.Tagged.jsNull && siblingBits <> int64 Js.Value.Tagged.jsUndefined then
                                                found <- siblingBits
                                            else
                                                scanBits <- Js.Runtime.NetRuntime.getNamedProperty scanBits "parentNode" |> normalizeBits
                                        found
                            let walkerBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            let currentNode = ref (normalizeNode rootBits)
                            let setCurrent bits =
                                currentNode := normalizeNode bits
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "currentNode" !currentNode)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "root" (normalizeNode rootBits))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "whatToShow" (int64 (Js.Value.Tagged.mkSmi (int whatToShow))))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "filter" filterFnBits)
                            setCurrent rootBits
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "nextNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.nextNode" (fun _ _ ->
                                    let mutable n = nextInDocumentOrder !currentNode (normalizeNode rootBits)
                                    let mutable found = int64 Js.Value.Tagged.jsNull
                                    while found = int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsUndefined do
                                        if acceptNode n then
                                            found <- n
                                        else
                                            n <- nextInDocumentOrder n (normalizeNode rootBits)
                                    if found <> int64 Js.Value.Tagged.jsNull then setCurrent found
                                    found)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "previousNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.previousNode" (fun _ _ -> int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "firstChild"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.firstChild" (fun _ _ ->
                                    let mutable n = Js.Runtime.NetRuntime.getNamedProperty !currentNode "firstChild" |> normalizeBits
                                    let mutable found = int64 Js.Value.Tagged.jsNull
                                    while found = int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsUndefined do
                                        if acceptNode n then found <- n
                                        else n <- nextInDocumentOrder n !currentNode
                                    if found <> int64 Js.Value.Tagged.jsNull then setCurrent found
                                    found)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "lastChild"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.lastChild" (fun _ _ -> int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "nextSibling"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.nextSibling" (fun _ _ ->
                                    let mutable n = Js.Runtime.NetRuntime.getNamedProperty !currentNode "nextSibling" |> normalizeBits
                                    let mutable found = int64 Js.Value.Tagged.jsNull
                                    while found = int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsUndefined do
                                        if acceptNode n then found <- n
                                        else n <- Js.Runtime.NetRuntime.getNamedProperty n "nextSibling" |> normalizeBits
                                    if found <> int64 Js.Value.Tagged.jsNull then setCurrent found
                                    found)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "previousSibling"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.previousSibling" (fun _ _ -> int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe walkerBits "parentNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createTreeWalker.parentNode" (fun _ _ ->
                                    let mutable n = Js.Runtime.NetRuntime.getNamedProperty !currentNode "parentNode" |> normalizeBits
                                    let rootNorm = normalizeNode rootBits
                                    let mutable found = int64 Js.Value.Tagged.jsNull
                                    while found = int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsNull && n <> int64 Js.Value.Tagged.jsUndefined && n <> rootNorm do
                                        if acceptNode n then found <- n
                                        else n <- Js.Runtime.NetRuntime.getNamedProperty n "parentNode" |> normalizeBits
                                    if found <> int64 Js.Value.Tagged.jsNull then setCurrent found
                                    found)))
                            walkerBits
                        let createNodeIteratorBits rootBits whatToShowBits filterBits =
                            let rootNorm = rootBits |> normalizeBits
                            let twBits = createTreeWalkerBits rootNorm whatToShowBits filterBits
                            let iterBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe iterBits "referenceNode" rootNorm)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe iterBits "nextNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createNodeIterator.nextNode" (fun _ _ ->
                                    let nextFn = Js.Runtime.NetRuntime.getNamedProperty twBits "nextNode" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    Js.Runtime.ObjectDef.invokeMethod jit nextFn twBits [||] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe iterBits "previousNode"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createNodeIterator.previousNode" (fun _ _ ->
                                    int64 Js.Value.Tagged.jsNull)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe iterBits "detach"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "Document.createNodeIterator.detach" (fun _ _ ->
                                    int64 Js.Value.Tagged.jsUndefined)))
                            iterBits
                        let ensureDocumentImplementationBits () =
                            if implementationBits <> 0L && implementationBits <> int64 Js.Value.Tagged.jsUndefined then
                                implementationBits
                            else
                                let implBits = int64 (Js.Compile.BridgeClass.createObject 4)
                                let createHtmlDocumentBits =
                                    Js.Runtime.ObjectDef.defineMethodValue jit "DocumentImplementation.createHTMLDocument" (fun _ args ->
                                        let newDoc = createHtmlDocumentBits ()
                                        if args.Length > 0 then
                                            let titleValue =
                                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 args[0])
                                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                                else Js.Runtime.NetRuntime.valueToString jsValue
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe newDoc "title" (permanentStringBits titleValue))
                                        newDoc)
                                defineDataProperty implBits "createHTMLDocument" createHtmlDocumentBits
                                implementationBits <- implBits
                                implBits
                        let implementationGetterBits =
                            makeGetter "implementation" (fun _thisBits _args ->
                                ensureDocumentImplementationBits ())
                        let queryTagCollectionGetter name tagName =
                            makeGetter name (fun thisBits _args ->
                                let documentElementBits =
                                    Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                let rootHandleBits =
                                    if documentElementBits <> int64 Js.Value.Tagged.jsUndefined
                                       && documentElementBits <> int64 Js.Value.Tagged.jsNull
                                       && documentElementBits <> 0L then
                                        Js.Runtime.NetRuntime.tryGetHiddenSlot documentElementBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    else
                                        int64 Js.Value.Tagged.jsUndefined
                                let rootHandle =
                                    if rootHandleBits <> int64 Js.Value.Tagged.jsUndefined && rootHandleBits <> 0L
                                    then Js.Value.Tagged.smiValue (int32 rootHandleBits)
                                    else 0
                                wrappedQueryByTagArray rootHandle tagName)
                        let formsGetterBits = queryTagCollectionGetter "forms" "form"
                        let imagesGetterBits = queryTagCollectionGetter "images" "img"
                        let linksGetterBits = queryTagCollectionGetter "links" "a"
                        let scriptsGetterBits = queryTagCollectionGetter "scripts" "script"
                        let anchorsGetterBits = queryTagCollectionGetter "anchors" "a"
                        let readOnlyAccessors : (string * int64) list =
                            [
                                "currentScript", currentScriptGetterBits
                                "readyState", readyStateGetterBits
                                "activeElement", activeElementGetterBits
                                "documentElement", documentElementGetterBits
                                "head", headGetterBits
                                "body", bodyGetterBits
                                "nodeType", nodeTypeGetterBits
                                "nodeName", nodeNameGetterBits
                                "childNodes", childNodesGetterBits
                                "children", childrenGetterBits
                                "firstChild", firstChildGetterBits
                                "lastChild", lastChildGetterBits
                                "firstElementChild", firstElementChildGetterBits
                                "lastElementChild", lastElementChildGetterBits
                                "childElementCount", childElementCountGetterBits
                                "ownerDocument", ownerDocumentGetterBits
                                "characterSet", characterSetGetterBits
                                "contentType", contentTypeGetterBits
                                "compatMode", compatModeGetterBits
                                "referrer", referrerGetterBits
                                "lastModified", lastModifiedGetterBits
                                "defaultView", defaultViewGetterBits
                                "URL", urlGetterBits
                                "documentURI", urlGetterBits
                                "implementation", implementationGetterBits
                                "forms", formsGetterBits
                                "images", imagesGetterBits
                                "links", linksGetterBits
                                "scripts", scriptsGetterBits
                                "anchors", anchorsGetterBits
                                "hidden", hiddenGetterBits
                                "visibilityState", visibilityStateGetterBits
                                "scrollingElement", scrollingElementGetterBits
                            ]
                        let readWriteAccessors : (string * int64 * int64) list =
                            [
                                "title", titleGetterBits, titleSetterBits
                                "cookie", cookieGetterBits, cookieSetterBits
                                "domain", domainGetterBits, domainSetterBits
                                "location", locationGetterBits, locationSetterBits
                            ]
                        for name, getterBits in readOnlyAccessors do
                            defineAccessor name getterBits
                        for name, getterBits, setterBits in readWriteAccessors do
                            defineAccessorWithSetter name getterBits setterBits
                        let installDocumentMethod name impl =
                            ignore (Js.Runtime.ObjectDef.defineMethodProperty jit documentProtoBits name Js.Runtime.ObjectDef.PropertyFlags.method_ impl)
                        let installDocumentMethodSource name source =
                            ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit documentProtoBits name Js.Runtime.ObjectDef.PropertyFlags.method_ source)
                        let makeLegacyEventShell kindBits =
                            let eventBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            defineDataProperty eventBits "type" (permanentStringBits "")
                            defineDataProperty eventBits "bubbles" (int64 Js.Value.Tagged.jsFalse)
                            defineDataProperty eventBits "cancelable" (int64 Js.Value.Tagged.jsFalse)
                            defineDataProperty eventBits "defaultPrevented" (int64 Js.Value.Tagged.jsFalse)
                            defineDataProperty eventBits "detail" (int64 Js.Value.Tagged.jsNull)
                            let preventDefaultBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$preventDefault" (fun thisBits _args ->
                                    let cancelableBits =
                                        Js.Runtime.NetRuntime.getNamedProperty thisBits "cancelable"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if cancelableBits = int64 Js.Value.Tagged.jsTrue then
                                        ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "defaultPrevented" (int64 Js.Value.Tagged.jsTrue))
                                    int64 Js.Value.Tagged.jsUndefined)
                            let stopPropagationBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$stopPropagation" (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            let stopImmediatePropagationBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$stopImmediatePropagation" (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            let initEventBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$initEvent" (fun thisBits args ->
                                    let typeBits = if args.Length > 0 then args[0] else permanentStringBits ""
                                    let bubblesBits = if args.Length > 1 && args[1] <> int64 Js.Value.Tagged.jsFalse && args[1] <> int64 Js.Value.Tagged.jsUndefined && args[1] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    let cancelableBits = if args.Length > 2 && args[2] <> int64 Js.Value.Tagged.jsFalse && args[2] <> int64 Js.Value.Tagged.jsUndefined && args[2] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "type" typeBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "bubbles" bubblesBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "cancelable" cancelableBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "defaultPrevented" (int64 Js.Value.Tagged.jsFalse))
                                    int64 Js.Value.Tagged.jsUndefined)
                            let initCustomEventBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$initCustomEvent" (fun thisBits args ->
                                    let typeBits = if args.Length > 0 then args[0] else permanentStringBits ""
                                    let bubblesBits = if args.Length > 1 && args[1] <> int64 Js.Value.Tagged.jsFalse && args[1] <> int64 Js.Value.Tagged.jsUndefined && args[1] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    let cancelableBits = if args.Length > 2 && args[2] <> int64 Js.Value.Tagged.jsFalse && args[2] <> int64 Js.Value.Tagged.jsUndefined && args[2] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    let detailBits = if args.Length > 3 then args[3] else int64 Js.Value.Tagged.jsNull
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "type" typeBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "bubbles" bubblesBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "cancelable" cancelableBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "detail" detailBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "defaultPrevented" (int64 Js.Value.Tagged.jsFalse))
                                    int64 Js.Value.Tagged.jsUndefined)
                            let initMouseEventBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createEvent$initMouseEvent" (fun thisBits args ->
                                    let typeBits = if args.Length > 0 then args[0] else permanentStringBits ""
                                    let bubblesBits = if args.Length > 1 && args[1] <> int64 Js.Value.Tagged.jsFalse && args[1] <> int64 Js.Value.Tagged.jsUndefined && args[1] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    let cancelableBits = if args.Length > 2 && args[2] <> int64 Js.Value.Tagged.jsFalse && args[2] <> int64 Js.Value.Tagged.jsUndefined && args[2] <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                                    let viewBits =
                                        if args.Length > 3 then args[3]
                                        else
                                            Js.Runtime.NetRuntime.getGlobalProperty "window"
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    let detailBits = if args.Length > 4 then args[4] else int64 (Js.Value.Tagged.mkSmi 0)
                                    let buttonBits = if args.Length > 13 then args[13] else int64 (Js.Value.Tagged.mkSmi 0)
                                    let relatedTargetBits = if args.Length > 14 then args[14] else int64 Js.Value.Tagged.jsNull
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "type" typeBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "bubbles" bubblesBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "cancelable" cancelableBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "view" viewBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "detail" detailBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "button" buttonBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "relatedTarget" relatedTargetBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedProperty thisBits "defaultPrevented" (int64 Js.Value.Tagged.jsFalse))
                                    int64 Js.Value.Tagged.jsUndefined)
                            defineDataProperty eventBits "preventDefault" preventDefaultBits
                            defineDataProperty eventBits "stopPropagation" stopPropagationBits
                            defineDataProperty eventBits "stopImmediatePropagation" stopImmediatePropagationBits
                            defineDataProperty eventBits "initEvent" initEventBits
                            defineDataProperty eventBits "initCustomEvent" initCustomEventBits
                            defineDataProperty eventBits "initMouseEvent" initMouseEventBits
                            if kindBits <> int64 Js.Value.Tagged.jsUndefined
                               && kindBits <> int64 Js.Value.Tagged.jsNull
                               && (Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 kindBits))).ToLowerInvariant() = "customevent" then
                                ignore (Js.Runtime.NetRuntime.setNamedProperty eventBits "detail" (int64 Js.Value.Tagged.jsNull))
                            eventBits
                        let makeLegacyRangeShell () =
                            let rangeBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            let noOpMethod localName =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.createRange$" + localName) (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            let selfMethod localName =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.createRange$" + localName) (fun thisBits _args ->
                                    thisBits)
                            let stringMethod localName value =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.createRange$" + localName) (fun _thisBits _args ->
                                    permanentStringBits value)
                            let rectMethodBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createRange$getBoundingClientRect" (fun _thisBits _args ->
                                    let rectBits = int64 (Js.Compile.BridgeClass.createObject 8)
                                    let zero = int64 (Js.Value.Tagged.mkSmi 0)
                                    defineDataProperty rectBits "top" zero
                                    defineDataProperty rectBits "right" zero
                                    defineDataProperty rectBits "bottom" zero
                                    defineDataProperty rectBits "left" zero
                                    defineDataProperty rectBits "width" zero
                                    defineDataProperty rectBits "height" zero
                                    rectBits)
                            let clientRectsBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createRange$getClientRects" (fun _thisBits _args ->
                                    Js.Runtime.ObjectDef.arrayValue [||])
                            let extractContentsBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit "Document.createRange$extractContents" (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            defineDataProperty rangeBits "setStart" (noOpMethod "setStart")
                            defineDataProperty rangeBits "setEnd" (noOpMethod "setEnd")
                            defineDataProperty rangeBits "collapse" (noOpMethod "collapse")
                            defineDataProperty rangeBits "cloneRange" (selfMethod "cloneRange")
                            defineDataProperty rangeBits "getBoundingClientRect" rectMethodBits
                            defineDataProperty rangeBits "getClientRects" clientRectsBits
                            defineDataProperty rangeBits "selectNode" (noOpMethod "selectNode")
                            defineDataProperty rangeBits "selectNodeContents" (noOpMethod "selectNodeContents")
                            defineDataProperty rangeBits "deleteContents" (noOpMethod "deleteContents")
                            defineDataProperty rangeBits "extractContents" extractContentsBits
                            defineDataProperty rangeBits "insertNode" (noOpMethod "insertNode")
                            defineDataProperty rangeBits "surroundContents" (noOpMethod "surroundContents")
                            defineDataProperty rangeBits "toString" (stringMethod "toString" "")
                            rangeBits
                        let makeLegacySelectionShell () =
                            let selectionBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            let noOpMethod localName =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.getSelection$" + localName) (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            let nullMethod localName =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.getSelection$" + localName) (fun _thisBits _args ->
                                    int64 Js.Value.Tagged.jsNull)
                            let stringMethod localName value =
                                Js.Runtime.ObjectDef.defineMethodValue jit ("Document.getSelection$" + localName) (fun _thisBits _args ->
                                    permanentStringBits value)
                            defineDataProperty selectionBits "anchorNode" (int64 Js.Value.Tagged.jsNull)
                            defineDataProperty selectionBits "anchorOffset" (int64 (Js.Value.Tagged.mkSmi 0))
                            defineDataProperty selectionBits "focusNode" (int64 Js.Value.Tagged.jsNull)
                            defineDataProperty selectionBits "focusOffset" (int64 (Js.Value.Tagged.mkSmi 0))
                            defineDataProperty selectionBits "isCollapsed" (int64 Js.Value.Tagged.jsTrue)
                            defineDataProperty selectionBits "rangeCount" (int64 (Js.Value.Tagged.mkSmi 0))
                            defineDataProperty selectionBits "type" (permanentStringBits "None")
                            defineDataProperty selectionBits "getRangeAt" (nullMethod "getRangeAt")
                            defineDataProperty selectionBits "addRange" (noOpMethod "addRange")
                            defineDataProperty selectionBits "removeAllRanges" (noOpMethod "removeAllRanges")
                            defineDataProperty selectionBits "collapse" (noOpMethod "collapse")
                            defineDataProperty selectionBits "collapseToStart" (noOpMethod "collapseToStart")
                            defineDataProperty selectionBits "collapseToEnd" (noOpMethod "collapseToEnd")
                            defineDataProperty selectionBits "selectAllChildren" (noOpMethod "selectAllChildren")
                            defineDataProperty selectionBits "toString" (stringMethod "toString" "")
                            selectionBits
                        installDocumentMethod "contains" (fun thisBits args ->
                            let otherBits =
                                if args.Length > 0 then args[0] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                else int64 Js.Value.Tagged.jsUndefined
                            if otherBits = int64 Js.Value.Tagged.jsUndefined || otherBits = int64 Js.Value.Tagged.jsNull || otherBits = 0L then
                                int64 Js.Value.Tagged.jsFalse
                            elif otherBits = thisBits then
                                int64 Js.Value.Tagged.jsTrue
                            else
                                let documentElementBits =
                                    Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if documentElementBits = int64 Js.Value.Tagged.jsUndefined
                                   || documentElementBits = int64 Js.Value.Tagged.jsNull
                                   || documentElementBits = 0L then
                                    int64 Js.Value.Tagged.jsFalse
                                elif otherBits = documentElementBits then
                                    int64 Js.Value.Tagged.jsTrue
                                else
                                    let thisHandleBits =
                                        Js.Runtime.NetRuntime.tryGetHiddenSlot documentElementBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    let otherHandleBits =
                                        Js.Runtime.NetRuntime.tryGetHiddenSlot otherBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    let thisHandle =
                                        if thisHandleBits <> int64 Js.Value.Tagged.jsUndefined && thisHandleBits <> 0L
                                        then Js.Value.Tagged.smiValue (int32 thisHandleBits)
                                        else 0
                                    let otherHandle =
                                        if otherHandleBits <> int64 Js.Value.Tagged.jsUndefined && otherHandleBits <> 0L
                                        then Js.Value.Tagged.smiValue (int32 otherHandleBits)
                                        else 0
                                    if thisHandle > 0 && otherHandle > 0 && containsByHandle thisHandle otherHandle then
                                        int64 Js.Value.Tagged.jsTrue
                                    else
                                        int64 Js.Value.Tagged.jsFalse)
                        installDocumentMethod "getElementById" (fun _thisBits args ->
                            let id =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedGetElementById id)
                        installDocumentMethod "querySelector" (fun _thisBits args ->
                            let selector =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedQuerySelector 0 selector)
                        installDocumentMethod "querySelectorAll" (fun _thisBits args ->
                            let selector =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedQueryAllArray 0 selector)
                        installDocumentMethod "getElementsByClassName" (fun _thisBits args ->
                            let className =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedQueryByClassArray 0 className)
                        installDocumentMethod "getElementsByTagName" (fun _thisBits args ->
                            let tagName =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedQueryByTagArray 0 tagName)
                        installDocumentMethod "adoptNode" (fun _thisBits args ->
                            if args.Length > 0 then args[0]
                            else int64 Js.Value.Tagged.jsUndefined)
                        installDocumentMethod "createEvent" (fun _thisBits args ->
                            let kindBits =
                                if args.Length > 0 then args[0] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                else int64 Js.Value.Tagged.jsUndefined
                            makeLegacyEventShell kindBits)
                        installDocumentMethod "createElement" (fun _thisBits args ->
                            let tagName =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedCreateElement tagName)
                        installDocumentMethod "createElementNS" (fun _thisBits args ->
                            let tagName =
                                if args.Length > 1 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[1]))
                                elif args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedCreateElement tagName)
                        installDocumentMethod "createTextNode" (fun _thisBits args ->
                            let text =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedCreateTextNode text)
                        installDocumentMethod "createComment" (fun _thisBits args ->
                            let text =
                                if args.Length > 0 then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                else ""
                            wrappedCreateComment text)
                        installDocumentMethod "createDocumentFragment" (fun _thisBits _args ->
                            wrappedCreateDocumentFragment ())
                        installDocumentMethod "createRange" (fun _thisBits _args ->
                            makeLegacyRangeShell ())
                        installDocumentMethod "createTreeWalker" (fun _thisBits args ->
                            let rootBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsNull
                            let whatToShowBits = if args.Length > 1 then args[1] else int64 Js.Value.Tagged.jsUndefined
                            let filterBits = if args.Length > 2 then args[2] else int64 Js.Value.Tagged.jsUndefined
                            createTreeWalkerBits rootBits whatToShowBits filterBits)
                        installDocumentMethod "createNodeIterator" (fun _thisBits args ->
                            let rootBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsNull
                            let whatToShowBits = if args.Length > 1 then args[1] else int64 Js.Value.Tagged.jsUndefined
                            let filterBits = if args.Length > 2 then args[2] else int64 Js.Value.Tagged.jsUndefined
                            createNodeIteratorBits rootBits whatToShowBits filterBits)
                        installDocumentMethodSource "importNode" "(function(node, deep) { if (node && node.cloneNode) return node.cloneNode(!!deep); return node; })"
                        installDocumentMethod "elementFromPoint" (fun _thisBits _args ->
                            int64 Js.Value.Tagged.jsNull)
                        installDocumentMethod "elementsFromPoint" (fun _thisBits _args ->
                            Js.Runtime.ObjectDef.arrayValue [||])
                        installDocumentMethod "getSelection" (fun _thisBits _args ->
                            makeLegacySelectionShell ())
                        installDocumentMethod "execCommand" (fun _thisBits _args ->
                            int64 Js.Value.Tagged.jsFalse)
                        installDocumentMethod "queryCommandEnabled" (fun _thisBits _args ->
                            int64 Js.Value.Tagged.jsFalse)
                        installDocumentMethod "queryCommandSupported" (fun _thisBits _args ->
                            int64 Js.Value.Tagged.jsFalse)
                        installDocumentMethod "hasFocus" (fun thisBits _args ->
                            let value = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.DocumentActiveElement
                            if value <> int64 Js.Value.Tagged.jsUndefined && value <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue
                            else
                                let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                                let hiddenValue =
                                    if hiddenBits <> int64 Js.Value.Tagged.jsUndefined && hiddenBits <> int64 Js.Value.Tagged.jsNull then
                                        Js.Runtime.NetRuntime.getNamedProperty hiddenBits "documentActiveElement"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    else int64 Js.Value.Tagged.jsUndefined
                                if hiddenValue <> int64 Js.Value.Tagged.jsUndefined && hiddenValue <> int64 Js.Value.Tagged.jsNull then int64 Js.Value.Tagged.jsTrue
                                else int64 Js.Value.Tagged.jsFalse)
                        Js.Compile.BridgeClass.syncAllocPtr()
            installDocumentRuntimeAccessors()
            installFetchAndXhrRuntimeSurface jit
            match storage, origin with
            | Some st, Some orig ->
                idbStorageContext <- Some st
                idbOriginContext <- orig
            | _ -> ()
            installIndexedDbRuntimeSurface jit
            installUrlAndBinaryRuntimeSurface jit
            installBlobAndFileRuntimeSurface jit
            installMediaSourceRuntimeSurface jit
            installFormDataRuntimeSurface jit
            installDateAndPerformanceRuntimeSurface jit
            let installWindowBootstrapObjects () =
                let normalize bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                let permanentStringBits (value: string) = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(value).Bits)
                let setNamed target name valueBits = ignore (Js.Runtime.NetRuntime.setNamedPropertySafe target name valueBits)
                let isUsable bits =
                    let bits = normalize bits
                    bits <> 0L
                    && bits <> int64 Js.Value.Tagged.jsUndefined
                    && bits <> int64 Js.Value.Tagged.jsNull
                let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> normalize
                if isUsable winBits then
                    let ensureNamedObject name size =
                        let existing = Js.Runtime.NetRuntime.getNamedProperty winBits name |> normalize
                        if isUsable existing then existing
                        else
                            let created = int64 (Js.Compile.BridgeClass.createObject size) |> normalize
                            setNamed winBits name created
                            Js.Runtime.NetRuntime.setGlobal name created
                            Js.Runtime.NetRuntime.setGlobalProperty name created
                            created
                    let locationBits = ensureNamedObject "location" 16
                    setNamed locationBits "href" (permanentStringBits locHref)
                    setNamed locationBits "protocol" (permanentStringBits locProtocol)
                    setNamed locationBits "host" (permanentStringBits locHost)
                    setNamed locationBits "hostname" (permanentStringBits locHostname)
                    setNamed locationBits "port" (permanentStringBits locPort)
                    setNamed locationBits "pathname" (permanentStringBits locPathname)
                    setNamed locationBits "search" (permanentStringBits locSearch)
                    setNamed locationBits "hash" (permanentStringBits locHash)
                    setNamed locationBits "origin" (permanentStringBits locOrigin)
                    let historyBits = ensureNamedObject "history" 8
                    setNamed historyBits "length" (int64 (Js.Value.Tagged.mkSmi 1))
                    setNamed historyBits "state" (int64 Js.Value.Tagged.jsNull)
                    let screenBits = ensureNamedObject "screen" 8
                    setNamed screenBits "width" (int64 (Js.Value.Tagged.mkSmi 1280))
                    setNamed screenBits "height" (int64 (Js.Value.Tagged.mkSmi 800))
                    setNamed screenBits "availWidth" (int64 (Js.Value.Tagged.mkSmi 1280))
                    setNamed screenBits "availHeight" (int64 (Js.Value.Tagged.mkSmi 800))
                    setNamed screenBits "colorDepth" (int64 (Js.Value.Tagged.mkSmi 24))
                    setNamed screenBits "pixelDepth" (int64 (Js.Value.Tagged.mkSmi 24))
                    setNamed winBits "devicePixelRatio" (int64 (Js.Value.Tagged.mkSmi 1))
                    setNamed winBits "scrollX" (int64 (Js.Value.Tagged.mkSmi 0))
                    setNamed winBits "scrollY" (int64 (Js.Value.Tagged.mkSmi 0))
                    setNamed winBits "pageXOffset" (int64 (Js.Value.Tagged.mkSmi 0))
                    setNamed winBits "pageYOffset" (int64 (Js.Value.Tagged.mkSmi 0))
            installWindowBootstrapObjects()
            installWindowPlatformRuntimeSurface jit
            match storage, origin with
            | Some st, Some orig -> installStorageRuntimeSurface jit st orig
            | _ -> ()
            installUtilityRuntimeSurface jit
            installParserRuntimeSurface jit
            installWasmRuntimeSurface jit
            installEncodingAndAbortRuntimeSurface jit
            installObserverRuntimeSurface jit
            installMessagingRuntimeSurface jit
            installWebSocketRuntimeSurface jit
            let clearDocumentOwnSurface = """
try {
  if (typeof document !== "undefined" && document) {
    [
      "currentScript","readyState","activeElement","hasFocus",
      "defaultView","hidden","visibilityState","scrollingElement",
      "URL","documentURI","location","documentElement","head","body",
      "title","nodeType","nodeName","childNodes","children","firstChild","lastChild",
      "firstElementChild","lastElementChild","childElementCount","ownerDocument",
      "cookie","characterSet","contentType","compatMode","domain","referrer","lastModified",
      "getElementById","querySelector","querySelectorAll","getElementsByClassName","getElementsByTagName",
      "adoptNode","createEvent","createElement","createElementNS","createTextNode","createComment",
      "createDocumentFragment","createRange","createTreeWalker","createNodeIterator","importNode",
      "contains","implementation","forms","images","links","scripts","anchors",
      "elementFromPoint","elementsFromPoint","getSelection","execCommand","queryCommandEnabled","queryCommandSupported"
    ].forEach(function(name) {
      try {
        if (Object.prototype.hasOwnProperty.call(document, name)) delete document[name];
      } catch (_bridge_doc_delete_err) {}
    });
  }
} catch (_bridge_doc_surface_err) {}
"""
            // B3 executes the bridge prelude directly; this legacy cleanup snippet
            // uses callback-heavy Array.prototype.forEach/delete patterns that are
            // not needed after the runtime-owned DOM surface is installed.
            if System.Environment.GetEnvironmentVariable("JS_BRIDGE_LEGACY_CLEAR_DOC_SURFACE") = "1" then
                Js.Program.runPageScript clearDocumentOwnSurface |> ignore

            let installNodeElementRuntimeAccessors () =
                let permanentStringBits (s: string) =
                    int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(s).Bits)
                let makeGetter scopeName localName impl =
                    Js.Runtime.ObjectDef.defineMethodValue jit (scopeName + "." + localName + "$get") impl
                let installMethod scopeName targetBits localName impl =
                    ignore (Js.Runtime.ObjectDef.defineMethodProperty jit targetBits localName Js.Runtime.ObjectDef.PropertyFlags.method_ impl)
                let installMethodSource targetBits localName source =
                    ignore (Js.Runtime.ObjectDef.defineMethodPropertyFromSource jit targetBits localName Js.Runtime.ObjectDef.PropertyFlags.method_ source)
                let makeSourceGetter targetScope localName source =
                    Js.Runtime.ObjectDef.defineMethodValueFromSource jit source
                let defineAccessor targetBits name getterBits =
                    let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
                    Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                    Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                    let keyBits = permanentStringBits name
                    ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits keyBits descBits)
                let defineAccessorWithSetter targetBits name getterBits setterBits =
                    let descBits = int64 (Js.Compile.BridgeClass.createObject 4)
                    Js.Runtime.ObjectDef.defineProperty descBits { Name = "get"; Value = getterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                    Js.Runtime.ObjectDef.defineProperty descBits { Name = "set"; Value = setterBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                    Js.Runtime.ObjectDef.defineProperty descBits { Name = "configurable"; Value = int64 Js.Value.Tagged.jsTrue; Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                    let keyBits = permanentStringBits name
                    ignore (Js.Runtime.ObjectDef.applyDefinePropertyDirect targetBits keyBits descBits)
                let defineAccessorSource targetBits name getterSource setterSourceOpt =
                    let getterBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit getterSource
                    match setterSourceOpt with
                    | Some setterSource ->
                        let setterBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit setterSource
                        defineAccessorWithSetter targetBits name getterBits setterBits
                    | None ->
                        defineAccessor targetBits name getterBits
                let normalizeBits bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                let isFunctionBits (bits: int64) =
                    try Js.Value.Tagged.JsValue.FromBits(int32 bits).IsFunction
                    with _ -> false
                let setHiddenNamedProperty targetBits name valueBits =
                    let hiddenBits =
                        let existing =
                            Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                            |> normalizeBits
                        if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> 0L then existing
                        else
                            let createdBits = int64 (Js.Compile.BridgeClass.createObject 4)
                            Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                            Js.Compile.BridgeClass.syncAllocPtr()
                            createdBits
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits name valueBits)
                let getHiddenNamedProperty targetBits name =
                    let hiddenBits =
                        Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                        |> normalizeBits
                    if hiddenBits <> int64 Js.Value.Tagged.jsUndefined
                       && hiddenBits <> int64 Js.Value.Tagged.jsNull
                       && hiddenBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty hiddenBits name |> normalizeBits
                    else
                        int64 Js.Value.Tagged.jsUndefined
                let invokeIfFunction targetBits name (args: int64 array) =
                    let fnBits = Js.Runtime.NetRuntime.getNamedProperty targetBits name |> normalizeBits
                    if fnBits <> int64 Js.Value.Tagged.jsUndefined
                       && fnBits <> int64 Js.Value.Tagged.jsNull
                       && fnBits <> 0L
                       && isFunctionBits fnBits then
                        Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args |> ignore
                let invokeBitsIfFunction fnBits thisBits (args: int64 array) =
                    if fnBits <> int64 Js.Value.Tagged.jsUndefined
                       && fnBits <> int64 Js.Value.Tagged.jsNull
                       && fnBits <> 0L
                       && isFunctionBits fnBits then
                        Js.Runtime.ObjectDef.invokeMethod jit fnBits thisBits args |> ignore
                let createEventBits kind =
                    let eventCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Event" |> normalizeBits
                    if eventCtorBits <> int64 Js.Value.Tagged.jsUndefined
                       && eventCtorBits <> int64 Js.Value.Tagged.jsNull
                       && eventCtorBits <> 0L
                       && isFunctionBits eventCtorBits then
                        Js.Runtime.ObjectDef.invokeMethod jit eventCtorBits (int64 Js.Value.Tagged.jsUndefined) [| permanentStringBits kind |]
                    else
                        int64 Js.Value.Tagged.jsNull
                let dispatchNodeEvent nodeBits kind extra =
                    let evBits = createEventBits kind
                    if evBits <> int64 Js.Value.Tagged.jsNull && evBits <> int64 Js.Value.Tagged.jsUndefined then
                        extra evBits
                    if kind = "load" then
                        invokeIfFunction nodeBits "onload" [| evBits |]
                        invokeIfFunction nodeBits "onreadystatechange" [||]
                    elif kind = "error" then
                        invokeIfFunction nodeBits "onerror" [| evBits |]
                    let dispatchBits = Js.Runtime.NetRuntime.getNamedProperty nodeBits "dispatchEvent" |> normalizeBits
                    invokeBitsIfFunction dispatchBits nodeBits [| evBits |]
                let notifyMutation kind targetBits (addedBits: int64 list) (removedBits: int64 list) extraProps =
                    let moCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "MutationObserver" |> normalizeBits
                    if moCtorBits <> int64 Js.Value.Tagged.jsUndefined
                       && moCtorBits <> int64 Js.Value.Tagged.jsNull
                       && moCtorBits <> 0L then
                        let notifyBits = getHiddenNamedProperty moCtorBits "notify"
                        if notifyBits <> int64 Js.Value.Tagged.jsUndefined
                           && notifyBits <> int64 Js.Value.Tagged.jsNull
                           && notifyBits <> 0L
                           && isFunctionBits notifyBits then
                            let detailBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            if not addedBits.IsEmpty then
                                Js.Runtime.ObjectDef.defineProperty detailBits {
                                    Name = "added"
                                    Value = Js.Runtime.ObjectDef.arrayValue (addedBits |> List.toArray)
                                    Flags = Js.Runtime.ObjectDef.PropertyFlags.data
                                }
                            if not removedBits.IsEmpty then
                                Js.Runtime.ObjectDef.defineProperty detailBits {
                                    Name = "removed"
                                    Value = Js.Runtime.ObjectDef.arrayValue (removedBits |> List.toArray)
                                    Flags = Js.Runtime.ObjectDef.PropertyFlags.data
                                }
                            for name, valueBits in extraProps do
                                Js.Runtime.ObjectDef.defineProperty detailBits {
                                    Name = name
                                    Value = valueBits
                                    Flags = Js.Runtime.ObjectDef.PropertyFlags.data
                                }
                            Js.Runtime.ObjectDef.invokeMethod jit notifyBits moCtorBits [| permanentStringBits kind; targetBits; detailBits |] |> ignore
                let isCustomElementUpgraded bits =
                    let valueBits = getHiddenNamedProperty bits "ceUp"
                    valueBits <> int64 Js.Value.Tagged.jsUndefined
                    && valueBits <> int64 Js.Value.Tagged.jsNull
                    && valueBits <> int64 Js.Value.Tagged.jsFalse
                    && valueBits <> 0L
                let invokeLifecycleCallback bits callbackName =
                    if isCustomElementUpgraded bits then
                        invokeIfFunction bits callbackName [||]
                let tryResolveScriptUrl (src: string) =
                    match pageUrl with
                    | Some baseUrl when not (String.IsNullOrWhiteSpace baseUrl) && not (String.IsNullOrWhiteSpace src) ->
                        if Browser.UrlService.isAbsoluteUrl src then src
                        else Browser.UrlService.resolve baseUrl src
                    | _ -> src
                let runScriptIfNeeded (nodeBits: int64) =
                    let handleBits =
                        Js.Runtime.NetRuntime.tryGetHiddenSlot nodeBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                        |> normalizeBits
                    let handle =
                        let v = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                        if v.IsSmi then v.ToSmi() else 0
                    if handle > 0 then
                        match handles.TryGetNode(handle) with
                        | Some node ->
                            match node.kind with
                            | Browser.MutableDom.ElementNode (tag, attrs, _, _) when String.Equals(tag, "script", StringComparison.OrdinalIgnoreCase) ->
                                let startedBits = getHiddenNamedProperty nodeBits "scriptStarted"
                                let alreadyStarted =
                                    startedBits <> int64 Js.Value.Tagged.jsUndefined
                                    && startedBits <> int64 Js.Value.Tagged.jsNull
                                    && startedBits <> int64 Js.Value.Tagged.jsFalse
                                    && startedBits <> 0L
                                if not alreadyStarted && (node.id = mutableRoot.id || Browser.MutableDomService.contains mutableRoot node) then
                                    let typ = attrs |> Map.tryFind "type" |> Option.defaultValue "" |> fun s -> s.Trim().ToLowerInvariant()
                                    let isClassic =
                                        typ = ""
                                        || typ = "text/javascript"
                                        || typ = "application/javascript"
                                        || typ = "application/ecmascript"
                                    if isClassic then
                                        setHiddenNamedProperty nodeBits "scriptStarted" (int64 Js.Value.Tagged.jsTrue)
                                        try
                                            try
                                                let src = attrs |> Map.tryFind "src" |> Option.defaultValue "" |> fun s -> s.Trim()
                                                let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalizeBits
                                                if documentBits <> int64 Js.Value.Tagged.jsUndefined
                                                   && documentBits <> int64 Js.Value.Tagged.jsNull
                                                   && documentBits <> 0L then
                                                    Js.Runtime.NetRuntime.setHiddenSlot documentBits Js.Runtime.NetRuntime.HiddenSlot.DocumentCurrentScript nodeBits
                                                if not (String.IsNullOrEmpty src) then
                                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeBits "readyState" (permanentStringBits "loading"))
                                                    let resolvedSrc = tryResolveScriptUrl src
                                                    let code = Browser.NetworkService.fetchString resolvedSrc
                                                    let sourceWrapped = if String.IsNullOrEmpty resolvedSrc then code else code + "\n//# sourceURL=" + resolvedSrc
                                                    Js.Program.runPageScript sourceWrapped |> ignore
                                                else
                                                    let code = getTextContentByHandle handle
                                                    if not (String.IsNullOrEmpty code) then
                                                        Js.Program.runPageScript code |> ignore
                                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeBits "readyState" (permanentStringBits "complete"))
                                                dispatchNodeEvent nodeBits "load" ignore
                                            with ex ->
                                                let errorMessageBits = permanentStringBits (if isNull ex then "script error" else ex.Message)
                                                dispatchNodeEvent nodeBits "error" (fun evBits ->
                                                    if evBits <> int64 Js.Value.Tagged.jsNull && evBits <> int64 Js.Value.Tagged.jsUndefined then
                                                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe evBits "message" errorMessageBits))
                                        finally
                                            let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> normalizeBits
                                            if documentBits <> int64 Js.Value.Tagged.jsUndefined
                                               && documentBits <> int64 Js.Value.Tagged.jsNull
                                               && documentBits <> 0L then
                                                Js.Runtime.NetRuntime.setHiddenSlot documentBits Js.Runtime.NetRuntime.HiddenSlot.DocumentCurrentScript (int64 Js.Value.Tagged.jsNull)
                            | _ -> ()
                        | None -> ()
                let ensureCtorBitsByName ctorName =
                    let existingBits =
                        Js.Runtime.NetRuntime.getGlobalProperty ctorName
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if existingBits <> int64 Js.Value.Tagged.jsUndefined
                       && existingBits <> int64 Js.Value.Tagged.jsNull
                       && existingBits <> 0L then
                        existingBits
                    else
                        let bridgeCtorProtoBits =
                            Js.Runtime.NetRuntime.getGlobalProperty "bridgeCtorProto"
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        if bridgeCtorProtoBits = int64 Js.Value.Tagged.jsUndefined
                           || bridgeCtorProtoBits = int64 Js.Value.Tagged.jsNull
                           || bridgeCtorProtoBits = 0L then
                            int64 Js.Value.Tagged.jsUndefined
                        else
                            let protoBits =
                                Js.Runtime.ObjectDef.invokeMethod jit bridgeCtorProtoBits (int64 Js.Value.Tagged.jsUndefined) [| permanentStringBits ctorName; int64 Js.Value.Tagged.jsNull |]
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            let fnBits =
                                Js.Runtime.ObjectDef.defineMethodValue jit ctorName (fun _this _args ->
                                    int64 Js.Value.Tagged.jsUndefined)
                            if protoBits <> int64 Js.Value.Tagged.jsUndefined
                               && protoBits <> int64 Js.Value.Tagged.jsNull
                               && protoBits <> 0L then
                                Js.Runtime.ObjectDef.defineProperty fnBits {
                                    Name = "prototype"
                                    Value = protoBits
                                    Flags = Js.Runtime.ObjectDef.PropertyFlags.method_
                                }
                                Js.Runtime.ObjectDef.defineProperty protoBits {
                                    Name = "constructor"
                                    Value = fnBits
                                    Flags = Js.Runtime.ObjectDef.PropertyFlags.method_
                                }
                            Js.Runtime.NetRuntime.setGlobal ctorName fnBits
                            Js.Runtime.NetRuntime.setGlobalProperty ctorName fnBits
                            Js.Compile.BridgeClass.syncAllocPtr()
                            fnBits
                let ctorProtoBitsByName ctorName =
                    let ctorBits = ensureCtorBitsByName ctorName
                    if ctorBits <> int64 Js.Value.Tagged.jsUndefined
                       && ctorBits <> int64 Js.Value.Tagged.jsNull
                       && ctorBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty ctorBits "prototype"
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                let nodeCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Node" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let elementCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Element" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let htmlElementCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "HTMLElement" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let eventTargetProtoBits = ctorProtoBitsByName "EventTarget"
                let eventProtoBits = ctorProtoBitsByName "Event"
                let validityStateBits =
                    let bits = int64 (Js.Compile.BridgeClass.createObject 16)
                    let setBool name value =
                        Js.Runtime.ObjectDef.defineProperty bits {
                            Name = name
                            Value = if value then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse
                            Flags = Js.Runtime.ObjectDef.PropertyFlags.data
                        }
                    setBool "valueMissing" false
                    setBool "typeMismatch" false
                    setBool "patternMismatch" false
                    setBool "tooLong" false
                    setBool "tooShort" false
                    setBool "rangeUnderflow" false
                    setBool "rangeOverflow" false
                    setBool "stepMismatch" false
                    setBool "badInput" false
                    setBool "customError" false
                    setBool "valid" true
                    bits
                let makeConstGetter scopeName localName valueBits =
                    Js.Runtime.ObjectDef.defineMethodValue jit (scopeName + "." + localName + "$get") (fun _thisBits _args -> valueBits)
                let nodeProtoBits =
                    if nodeCtorBits <> int64 Js.Value.Tagged.jsUndefined && nodeCtorBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty nodeCtorBits "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                let elementProtoBits =
                    if elementCtorBits <> int64 Js.Value.Tagged.jsUndefined && elementCtorBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty elementCtorBits "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                let htmlElementProtoBits =
                    if htmlElementCtorBits <> int64 Js.Value.Tagged.jsUndefined && htmlElementCtorBits <> 0L then
                        Js.Runtime.NetRuntime.getNamedProperty htmlElementCtorBits "prototype" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                if eventTargetProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && eventTargetProtoBits <> int64 Js.Value.Tagged.jsNull
                   && eventTargetProtoBits <> 0L then
                    installMethodSource eventTargetProtoBits "addEventListener" "(function(type, listener, options) { return bridgeAddEventListener(this, type, listener, options); })"
                    installMethodSource eventTargetProtoBits "removeEventListener" "(function(type, listener, options) { return bridgeRemoveEventListener(this, type, listener, options); })"
                    installMethodSource eventTargetProtoBits "dispatchEvent" "(function(ev) { return bridgeDispatchEvent(this, ev); })"
                if eventProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && eventProtoBits <> int64 Js.Value.Tagged.jsNull
                   && eventProtoBits <> 0L then
                    installMethodSource eventProtoBits "initEvent" "(function(type, bubbles, cancelable) { this.type = type || ''; this.bubbles = !!bubbles; this.cancelable = !!cancelable; this.defaultPrevented = false; this.target = null; this.currentTarget = null; this.eventPhase = 0; evResetInternal(this); })"
                    installMethodSource eventProtoBits "preventDefault" "(function() { if (this.cancelable && !evInPassive(this)) this.defaultPrevented = true; })"
                    installMethodSource eventProtoBits "stopPropagation" "(function() { evSetStopped(this); })"
                    installMethodSource eventProtoBits "stopImmediatePropagation" "(function() { evSetStopImmediate(this); })"
                    installMethodSource eventProtoBits "composedPath" "(function() { if (!this.target) return []; var out = []; var n = this.target; var parentOf = function(node) { if (!node) return null; if (node === window) return null; if (node === document) return window; if (!hostHandleOf(node)) return null; var parent = node.parentNode; if (parent) return parent; var root = (document && document.documentElement) || (document && document.body) || null; if (!root || typeof root.contains !== 'function') return null; if (node === root || root.contains(node)) return document; return null; }; while (n) { bridgeArrayPush(out, n); n = parentOf(n); } return out; })"
                    defineAccessorSource eventProtoBits "cancelBubble" "(function() { return !!evStopped(this); })" (Some "(function(v) { if (v) this.stopPropagation(); })")
                    defineAccessorSource eventProtoBits "returnValue" "(function() { return !this.defaultPrevented; })" (Some "(function(v) { if (!v) this.preventDefault(); })")
                    defineAccessorSource eventProtoBits "srcElement" "(function() { return this.target || null; })" None
                let customEventProtoBits = ctorProtoBitsByName "CustomEvent"
                if customEventProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && customEventProtoBits <> int64 Js.Value.Tagged.jsNull
                   && customEventProtoBits <> 0L then
                    installMethodSource customEventProtoBits "initCustomEvent" "(function(type, bubbles, cancelable, detail) { this.initEvent(type, bubbles, cancelable); this.detail = (detail !== undefined) ? detail : null; })"
                let keyboardEventProtoBits = ctorProtoBitsByName "KeyboardEvent"
                if keyboardEventProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && keyboardEventProtoBits <> int64 Js.Value.Tagged.jsNull
                   && keyboardEventProtoBits <> 0L then
                    installMethodSource keyboardEventProtoBits "getModifierState" "(function(key) { if (key === 'Control') return this.ctrlKey; if (key === 'Shift') return this.shiftKey; if (key === 'Alt') return this.altKey; if (key === 'Meta') return this.metaKey; return false; })"
                let mouseEventProtoBits = ctorProtoBitsByName "MouseEvent"
                if mouseEventProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && mouseEventProtoBits <> int64 Js.Value.Tagged.jsNull
                   && mouseEventProtoBits <> 0L then
                    installMethodSource mouseEventProtoBits "getModifierState" "(function(key) { if (key === 'Control') return this.ctrlKey; if (key === 'Shift') return this.shiftKey; if (key === 'Alt') return this.altKey; if (key === 'Meta') return this.metaKey; return false; })"
                    installMethodSource mouseEventProtoBits "initMouseEvent" "(function(type, bubbles, cancelable, view, detail, screenX, screenY, clientX, clientY, ctrlKey, altKey, shiftKey, metaKey, button, relatedTarget) { this.initEvent(type, bubbles, cancelable); this.view = view || window; this.detail = detail | 0; this.screenX = +screenX || 0; this.screenY = +screenY || 0; this.clientX = +clientX || 0; this.clientY = +clientY || 0; this.pageX = this.clientX; this.pageY = this.clientY; this.ctrlKey = !!ctrlKey; this.altKey = !!altKey; this.shiftKey = !!shiftKey; this.metaKey = !!metaKey; this.button = button | 0; this.buttons = (this.type === 'mouseup') ? 0 : 1; this.relatedTarget = relatedTarget || null; })"
                let nodeHandleOf bits =
                    let handleBits =
                        Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HostHandle
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if handleBits <> int64 Js.Value.Tagged.jsUndefined && handleBits <> 0L
                    then Js.Value.Tagged.smiValue (int32 handleBits)
                    else 0
                let wrapMaybeHandle handle =
                    if handle > 0 then tryWrapHostNodeBits handle else int64 Js.Value.Tagged.jsNull
                let getHiddenObjectBitsLocal bits =
                    Js.Runtime.NetRuntime.tryGetHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let ensureHiddenObjectBitsLocal bits =
                    let existing = getHiddenObjectBitsLocal bits
                    if existing <> int64 Js.Value.Tagged.jsUndefined
                       && existing <> int64 Js.Value.Tagged.jsNull
                       && existing <> 0L then existing
                    else
                        let hiddenBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        Js.Runtime.NetRuntime.setHiddenSlot bits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject hiddenBits
                        hiddenBits
                let bitsToIntOrZero bits =
                    let normalized = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                    if normalized = int64 Js.Value.Tagged.jsUndefined || normalized = int64 Js.Value.Tagged.jsNull || normalized = 0L then 0
                    else
                        let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 normalized)
                        if jsValue.IsInt32 then jsValue.ToInt32() else 0
                let wrapMaybeElementHandle handle =
                    if handle <= 0 then int64 Js.Value.Tagged.jsNull
                    else
                        match handles.TryGetNode(handle) with
                        | Some node ->
                            match node.kind with
                            | Browser.MutableDom.ElementNode (tag, _, _, _) when tag <> "#fragment" -> tryWrapHostNodeBits handle
                            | _ -> int64 Js.Value.Tagged.jsNull
                        | None -> int64 Js.Value.Tagged.jsNull
                let getArrayLengthBits arrayBits =
                    let lenBits =
                        Js.Runtime.NetRuntime.getNamedProperty arrayBits "length"
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if lenBits <> int64 Js.Value.Tagged.jsUndefined && lenBits <> int64 Js.Value.Tagged.jsNull && lenBits <> 0L then
                        Js.Value.Tagged.smiValue (int32 lenBits)
                    else 0
                let invokeGlobalFunction name args =
                    let fnBits =
                        Js.Runtime.NetRuntime.getGlobalProperty name
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if fnBits <> int64 Js.Value.Tagged.jsUndefined
                       && fnBits <> int64 Js.Value.Tagged.jsNull
                       && fnBits <> 0L then
                        Js.Runtime.ObjectDef.invokeMethod jit fnBits (int64 Js.Value.Tagged.jsUndefined) args
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    else int64 Js.Value.Tagged.jsUndefined
                let createArrayBits () =
                    Js.Runtime.ObjectDef.arrayValue [||]
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let arrayPushBits arrBits valueBits =
                    let len = getArrayLengthBits arrBits
                    ignore (Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
                let arrayItemBits arrBits index =
                    Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi index))
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                let jsBoolBits value =
                    if value then int64 Js.Value.Tagged.jsTrue
                    else int64 Js.Value.Tagged.jsFalse
                let isTruthyBits bits =
                    let normalized = normalizeBits bits
                    normalized <> int64 Js.Value.Tagged.jsFalse
                    && normalized <> int64 Js.Value.Tagged.jsUndefined
                    && normalized <> int64 Js.Value.Tagged.jsNull
                    && normalized <> 0L
                let stringBitsOrDefault bits fallback =
                    let normalized = normalizeBits bits
                    if normalized = int64 Js.Value.Tagged.jsUndefined
                       || normalized = int64 Js.Value.Tagged.jsNull then fallback
                    else Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 normalized))
                let argStringOrDefault (args: int64 array) index fallback =
                    if args.Length > index then stringBitsOrDefault args[index] fallback else fallback
                let argIntOrDefault (args: int64 array) index fallback =
                    if args.Length > index then bitsToIntOrZero args[index] else fallback
                let nodeFromArgBits argBits =
                    let normalized = normalizeBits argBits
                    if normalized = int64 Js.Value.Tagged.jsNull
                       || normalized = int64 Js.Value.Tagged.jsUndefined then
                        int64 Js.Value.Tagged.jsNull
                    elif nodeHandleOf normalized > 0 then
                        normalized
                    else
                        wrappedCreateTextNode (stringBitsOrDefault normalized "")
                let tryParseIntDefault (text: string) fallback =
                    match Int32.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture) with
                    | true, value -> value
                    | _ -> fallback
                let attrString handle name fallback =
                    if handle > 0 then getAttributeByHandle handle name |> Option.defaultValue fallback
                    else fallback
                let attrBool handle name =
                    handle > 0 && hasAttributeByHandle handle name
                let setTextContentBits thisBits value =
                    let handle = nodeHandleOf thisBits
                    if handle > 0 then ignore (setTextContentByHandle handle value)
                let elementTagLower handle =
                    tagNameHandle handle |> Option.defaultValue "" |> fun s -> s.ToLowerInvariant()
                let rec findAncestorHandleByTag (handle: int) (tagName: string) =
                    let parentHandle = parentNodeHandle handle
                    if parentHandle <= 0 then 0
                    elif elementTagLower parentHandle = tagName then parentHandle
                    else findAncestorHandleByTag parentHandle tagName
                let findAncestorBitsByTag thisBits tagName =
                    nodeHandleOf thisBits |> fun h -> findAncestorHandleByTag h tagName |> wrapMaybeElementHandle
                let labelsForControlBits thisBits =
                    let handle = nodeHandleOf thisBits
                    let controlId = if handle > 0 then attrString handle "id" "" else ""
                    let resultBits = createArrayBits ()
                    if not (String.IsNullOrEmpty controlId) then
                        let allBits = wrappedQueryByTagArray 0 "label"
                        let len = getArrayLengthBits allBits
                        let mutable i = 0
                        while i < len do
                            let labelBits = arrayItemBits allBits i
                            let labelHandle = nodeHandleOf labelBits
                            if labelHandle > 0 && attrString labelHandle "for" "" = controlId then
                                arrayPushBits resultBits labelBits
                            i <- i + 1
                    resultBits
                let makeEventInitBits bubbles cancelable =
                    let initBits = int64 (Js.Compile.BridgeClass.createObject 4)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (jsBoolBits bubbles))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (jsBoolBits cancelable))
                    initBits
                let dispatchSimpleEvent thisBits eventType bubbles cancelable =
                    let evBits = invokeGlobalFunction "Event" [| permanentStringBits eventType; makeEventInitBits bubbles cancelable |]
                    let resultBits = invokeGlobalFunction "bridgeDispatchEvent" [| thisBits; evBits |]
                    isTruthyBits resultBits
                let getCaretPosForHandle handle =
                    if handle <= 0 then 0
                    else
                        match handles.TryGetNode(handle) with
                        | Some node ->
                            match Browser.SelectionService.focusedEditableId () with
                            | Some focusedId when focusedId = node.id ->
                                match Browser.SelectionService.getCaretPosition () with
                                | Some pos -> pos.CharOffset
                                | None -> 0
                            | _ -> 0
                        | None -> 0
                let setCaretPosForHandle handle pos =
                    if handle > 0 then
                        match handles.TryGetNode(handle) with
                        | Some node ->
                            Browser.SelectionService.startSelection (Browser.SelectionService.makeTextPosition node.id (max 0 pos))
                            Browser.SelectionService.endSelection ()
                        | None -> ()
                let invokeMethodOn targetBits methodName args =
                    let fnBits =
                        Js.Runtime.NetRuntime.getNamedProperty targetBits methodName
                        |> normalizeBits
                    if fnBits <> int64 Js.Value.Tagged.jsUndefined
                       && fnBits <> int64 Js.Value.Tagged.jsNull
                       && fnBits <> 0L then
                        Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args
                        |> normalizeBits
                    else int64 Js.Value.Tagged.jsUndefined
                let formElementsBits thisBits =
                    let rootHandle = nodeHandleOf thisBits
                    let resultBits = createArrayBits ()
                    if rootHandle > 0 then
                        let stack = System.Collections.Generic.List<int>()
                        stack.Add(rootHandle)
                        while stack.Count > 0 do
                            let handle = stack.[stack.Count - 1]
                            stack.RemoveAt(stack.Count - 1)
                            if handle <> rootHandle then
                                let tag = elementTagLower handle
                                if tag = "input" || tag = "select" || tag = "textarea" || tag = "button" then
                                    arrayPushBits resultBits (wrapMaybeElementHandle handle)
                            let children = System.Collections.Generic.List<int>()
                            let mutable childHandle = firstChildHandle handle
                            while childHandle > 0 do
                                children.Add(childHandle)
                                childHandle <- nextSiblingHandle childHandle
                            let mutable i = children.Count - 1
                            while i >= 0 do
                                stack.Add(children.[i])
                                i <- i - 1
                    resultBits
                let optionsBitsForSelect thisBits =
                    nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "option"
                let selectedIndexForOptions optionsBits =
                    let len = getArrayLengthBits optionsBits
                    let mutable found = -1
                    let mutable i = 0
                    while i < len && found < 0 do
                        let optionBits = arrayItemBits optionsBits i
                        if attrBool (nodeHandleOf optionBits) "selected" then
                            found <- i
                        i <- i + 1
                    if found >= 0 then found
                    elif len > 0 then 0
                    else -1
                let selectedValueForOptions optionsBits =
                    let idx = selectedIndexForOptions optionsBits
                    if idx < 0 then ""
                    else
                        let optionBits = arrayItemBits optionsBits idx
                        let optionHandle = nodeHandleOf optionBits
                        getAttributeByHandle optionHandle "value"
                        |> Option.defaultValue (if optionHandle > 0 then getTextContentByHandle optionHandle else "")
                let notifyAttributeMutation thisBits name oldValue =
                    let mutationCtorBits =
                        Js.Runtime.NetRuntime.getGlobalProperty "MutationObserver"
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    if mutationCtorBits <> int64 Js.Value.Tagged.jsUndefined
                       && mutationCtorBits <> int64 Js.Value.Tagged.jsNull
                       && mutationCtorBits <> 0L then
                        let hiddenBits = getHiddenObjectBitsLocal mutationCtorBits
                        if hiddenBits <> int64 Js.Value.Tagged.jsUndefined
                           && hiddenBits <> int64 Js.Value.Tagged.jsNull
                           && hiddenBits <> 0L then
                            let observersBits =
                                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "observers"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if observersBits <> int64 Js.Value.Tagged.jsUndefined
                               && observersBits <> int64 Js.Value.Tagged.jsNull
                               && observersBits <> 0L
                               && getArrayLengthBits observersBits > 0 then
                                let notifyBits =
                                    Js.Runtime.NetRuntime.getNamedProperty hiddenBits "notify"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if notifyBits <> int64 Js.Value.Tagged.jsUndefined
                                   && notifyBits <> int64 Js.Value.Tagged.jsNull
                                   && notifyBits <> 0L then
                                    let optsBits = int64 (Js.Compile.BridgeClass.createObject 4)
                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optsBits "attrName" (permanentStringBits name))
                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe optsBits "oldVal" (match oldValue with Some v -> permanentStringBits v | None -> int64 Js.Value.Tagged.jsNull))
                                    ignore (Js.Runtime.ObjectDef.invokeMethod jit notifyBits mutationCtorBits [| permanentStringBits "attributes"; thisBits; optsBits |])
                let maybeRunAttributeChangedCallback thisBits name oldValue newValue =
                    let ceUpBits = getHiddenNamedProperty thisBits "ceUp"
                    if ceUpBits = int64 Js.Value.Tagged.jsTrue then
                        let callbackBits =
                            Js.Runtime.NetRuntime.getNamedProperty thisBits "attributeChangedCallback"
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                        if callbackBits <> int64 Js.Value.Tagged.jsUndefined
                           && callbackBits <> int64 Js.Value.Tagged.jsNull
                           && callbackBits <> 0L then
                            let customElementsBits =
                                Js.Runtime.NetRuntime.getGlobalProperty "customElements"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            let observedMatches =
                                if customElementsBits <> int64 Js.Value.Tagged.jsUndefined
                                   && customElementsBits <> int64 Js.Value.Tagged.jsNull
                                   && customElementsBits <> 0L then
                                    let getBits =
                                        Js.Runtime.NetRuntime.getNamedProperty customElementsBits "get"
                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if getBits <> int64 Js.Value.Tagged.jsUndefined
                                       && getBits <> int64 Js.Value.Tagged.jsNull
                                       && getBits <> 0L then
                                        let tagNameBits =
                                            Js.Runtime.NetRuntime.getNamedProperty thisBits "tagName"
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        let ctorBits =
                                            Js.Runtime.ObjectDef.invokeMethod jit getBits customElementsBits
                                                [| if tagNameBits <> int64 Js.Value.Tagged.jsUndefined && tagNameBits <> int64 Js.Value.Tagged.jsNull
                                                   then permanentStringBits ((Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 tagNameBits))).ToLowerInvariant())
                                                   else permanentStringBits "" |]
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        if ctorBits <> int64 Js.Value.Tagged.jsUndefined
                                           && ctorBits <> int64 Js.Value.Tagged.jsNull
                                           && ctorBits <> 0L then
                                            let observedBits =
                                                Js.Runtime.NetRuntime.getNamedProperty ctorBits "observedAttributes"
                                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                            if observedBits <> int64 Js.Value.Tagged.jsUndefined
                                               && observedBits <> int64 Js.Value.Tagged.jsNull
                                               && observedBits <> 0L then
                                                let len = getArrayLengthBits observedBits
                                                let mutable found = false
                                                let mutable i = 0
                                                while i < len && not found do
                                                    let itemBits =
                                                        Js.Runtime.Builtins.obj_get_by_val observedBits (int64 (Js.Value.Tagged.mkSmi i))
                                                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                                    if itemBits <> int64 Js.Value.Tagged.jsUndefined && itemBits <> int64 Js.Value.Tagged.jsNull then
                                                        let item = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 itemBits))
                                                        if item = name then found <- true
                                                    i <- i + 1
                                                found
                                            else false
                                        else false
                                    else false
                                else false
                            if observedMatches then
                                let oldBits = match oldValue with Some v -> permanentStringBits v | None -> int64 Js.Value.Tagged.jsNull
                                let newBits = match newValue with Some v -> permanentStringBits v | None -> int64 Js.Value.Tagged.jsNull
                                try ignore (Js.Runtime.ObjectDef.invokeMethod jit callbackBits thisBits [| permanentStringBits name; oldBits; newBits |]) with _ -> ()
                let setOrRemoveAttr thisBits name enabled =
                    let handle = nodeHandleOf thisBits
                    let oldVal = if handle > 0 then getAttributeByHandle handle name else None
                    if handle > 0 then
                        if enabled then ignore (setAttributeByHandle handle name "")
                        else ignore (removeAttributeByHandle handle name)
                    let newVal = if enabled then Some "" else None
                    notifyAttributeMutation thisBits name oldVal
                    maybeRunAttributeChangedCallback thisBits name oldVal newVal
                let setStringAttr thisBits name value =
                    let handle = nodeHandleOf thisBits
                    let oldVal = if handle > 0 then getAttributeByHandle handle name else None
                    if handle > 0 then ignore (setAttributeByHandle handle name value)
                    notifyAttributeMutation thisBits name oldVal
                    maybeRunAttributeChangedCallback thisBits name oldVal (Some value)
                let setOptionSelected optionBits isSelected =
                    setOrRemoveAttr optionBits "selected" isSelected
                if nodeProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && nodeProtoBits <> int64 Js.Value.Tagged.jsNull
                   && nodeProtoBits <> 0L then
                    let parentNodeGetterBits =
                        makeGetter "Node" "parentNode" (fun thisBits _args ->
                            nodeHandleOf thisBits |> parentNodeHandle |> wrapMaybeHandle)
                    let parentElementGetterBits =
                        makeGetter "Node" "parentElement" (fun thisBits _args ->
                            nodeHandleOf thisBits |> parentNodeHandle |> wrapMaybeElementHandle)
                    let firstChildGetterBits =
                        makeGetter "Node" "firstChild" (fun thisBits _args ->
                            nodeHandleOf thisBits |> firstChildHandle |> wrapMaybeHandle)
                    let lastChildGetterBits =
                        makeGetter "Node" "lastChild" (fun thisBits _args ->
                            nodeHandleOf thisBits |> lastChildHandle |> wrapMaybeHandle)
                    let nextSiblingGetterBits =
                        makeGetter "Node" "nextSibling" (fun thisBits _args ->
                            nodeHandleOf thisBits |> nextSiblingHandle |> wrapMaybeHandle)
                    let previousSiblingGetterBits =
                        makeGetter "Node" "previousSibling" (fun thisBits _args ->
                            nodeHandleOf thisBits |> previousSiblingHandle |> wrapMaybeHandle)
                    let childNodesGetterBits =
                        makeGetter "Node" "childNodes" (fun thisBits _args ->
                            nodeHandleOf thisBits |> wrappedChildNodesArray)
                    let textContentGetterBits =
                        makeGetter "Node" "textContent" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then getTextContentByHandle handle else ""))
                    let textContentSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Node.textContent$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setTextContentByHandle handle value)
                            nextBits)
                    let innerHtmlGetterBits =
                        makeGetter "Node" "innerHTML" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                let script = sprintf "try { (function(n) { return n && n.innerHTML !== undefined ? n.innerHTML : ''; })(bridgeWrapNode(%d)); } catch (_e) { ''; }" handle
                                int64 (Js.Program.runPageScript script).Bits
                            else permanentStringBits "")
                    let innerHtmlSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Node.innerHTML$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setInnerHtmlByHandle handle value)
                            nextBits)
                    let nodeTypeGetterBits =
                        makeGetter "Node" "nodeType" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then int64 (Js.Value.Tagged.mkSmi (nodeTypeHandle handle))
                            else int64 Js.Value.Tagged.jsUndefined)
                    let isConnectedGetterBits =
                        makeGetter "Node" "isConnected" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            let htmlHandle = querySelectorHandle "html"
                            if handle > 0 && ((htmlHandle > 0 && containsByHandle htmlHandle handle) || handle = htmlHandle) then int64 Js.Value.Tagged.jsTrue
                            else int64 Js.Value.Tagged.jsFalse)
                    let ownerDocumentGetterBits =
                        makeGetter "Node" "ownerDocument" (fun _thisBits _args ->
                            Js.Runtime.NetRuntime.getGlobalProperty "document"
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                    let namespaceUriGetterBits =
                        makeGetter "Node" "namespaceURI" (fun _thisBits _args ->
                            permanentStringBits "http://www.w3.org/1999/xhtml")
                    let nodeNameGetterBits =
                        makeGetter "Node" "nodeName" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle <= 0 then permanentStringBits ""
                            else
                                match nodeTypeHandle handle with
                                | 3 -> permanentStringBits "#text"
                                | 8 -> permanentStringBits "#comment"
                                | _ ->
                                    let tag = tagNameHandle handle |> Option.defaultValue ""
                                    permanentStringBits tag)
                    let nodeValueGetterBits =
                        makeGetter "Node" "nodeValue" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            match if handle > 0 then nodeTypeHandle handle else 0 with
                            | 3
                            | 8 -> permanentStringBits (if handle > 0 then getTextContentByHandle handle else "")
                            | _ -> int64 Js.Value.Tagged.jsNull)
                    let nodeValueSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Node.nodeValue$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            match if handle > 0 then nodeTypeHandle handle else 0 with
                            | 3
                            | 8 -> ignore (setTextContentByHandle handle value)
                            | _ -> ()
                            nextBits)
                    let baseUriGetterBits =
                        makeGetter "Node" "baseURI" (fun _thisBits _args ->
                            let locationBits =
                                Js.Runtime.NetRuntime.getGlobalProperty "location"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if locationBits <> int64 Js.Value.Tagged.jsUndefined
                               && locationBits <> int64 Js.Value.Tagged.jsNull
                               && locationBits <> 0L then
                                let hrefBits =
                                    Js.Runtime.NetRuntime.getNamedProperty locationBits "href"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if hrefBits <> int64 Js.Value.Tagged.jsUndefined then hrefBits
                                else permanentStringBits ""
                            else permanentStringBits "")
                    let nodeAccessors =
                        [
                            "parentNode", parentNodeGetterBits
                            "parentElement", parentElementGetterBits
                            "firstChild", firstChildGetterBits
                            "lastChild", lastChildGetterBits
                            "nextSibling", nextSiblingGetterBits
                            "previousSibling", previousSiblingGetterBits
                            "childNodes", childNodesGetterBits
                            "nodeType", nodeTypeGetterBits
                            "isConnected", isConnectedGetterBits
                            "ownerDocument", ownerDocumentGetterBits
                            "namespaceURI", namespaceUriGetterBits
                            "nodeName", nodeNameGetterBits
                            "baseURI", baseUriGetterBits
                        ]
                    for name, getterBits in nodeAccessors do
                        defineAccessor nodeProtoBits name getterBits
                    defineAccessorWithSetter nodeProtoBits "textContent" textContentGetterBits textContentSetterBits
                    defineAccessorWithSetter nodeProtoBits "innerHTML" innerHtmlGetterBits innerHtmlSetterBits
                    defineAccessorWithSetter nodeProtoBits "nodeValue" nodeValueGetterBits nodeValueSetterBits
                    installMethod "Node" nodeProtoBits "appendChild" (fun thisBits args ->
                        let childBits =
                            if args.Length > 0 then args[0]
                            else int64 Js.Value.Tagged.jsUndefined
                        let thisHandle = nodeHandleOf thisBits
                        let childHandle = nodeHandleOf childBits
                        if childHandle > 0 then
                            ignore (appendChildByHandle thisHandle childHandle)
                            notifyMutation "childList" thisBits [ childBits ] [] []
                            invokeLifecycleCallback childBits "connectedCallback"
                            runScriptIfNeeded childBits
                        childBits)
                    installMethod "Node" nodeProtoBits "removeChild" (fun thisBits args ->
                        let childBits =
                            if args.Length > 0 then args[0]
                            else int64 Js.Value.Tagged.jsUndefined
                        let thisHandle = nodeHandleOf thisBits
                        let childHandle = nodeHandleOf childBits
                        if childHandle > 0 then
                            ignore (removeChildByHandle thisHandle childHandle)
                            notifyMutation "childList" thisBits [] [ childBits ] []
                            invokeLifecycleCallback childBits "disconnectedCallback"
                        childBits)
                    installMethod "Node" nodeProtoBits "insertBefore" (fun thisBits args ->
                        let newChildBits =
                            if args.Length > 0 then args[0]
                            else int64 Js.Value.Tagged.jsUndefined
                        let refChildBits =
                            if args.Length > 1 then args[1]
                            else int64 Js.Value.Tagged.jsNull
                        let thisHandle = nodeHandleOf thisBits
                        let newHandle = nodeHandleOf newChildBits
                        let refHandle = nodeHandleOf refChildBits
                        if newHandle > 0 then
                            if refHandle > 0 then ignore (insertBeforeByHandle thisHandle newHandle refHandle)
                            else ignore (appendChildByHandle thisHandle newHandle)
                            notifyMutation "childList" thisBits [ newChildBits ] [] []
                            invokeLifecycleCallback newChildBits "connectedCallback"
                            runScriptIfNeeded newChildBits
                        newChildBits)
                    installMethod "Node" nodeProtoBits "replaceChild" (fun thisBits args ->
                        let newChildBits =
                            if args.Length > 0 then args[0]
                            else int64 Js.Value.Tagged.jsUndefined
                        let oldChildBits =
                            if args.Length > 1 then args[1]
                            else int64 Js.Value.Tagged.jsUndefined
                        let thisHandle = nodeHandleOf thisBits
                        let newHandle = nodeHandleOf newChildBits
                        let oldHandle = nodeHandleOf oldChildBits
                        if newHandle > 0 && oldHandle > 0 then
                            ignore (replaceChildByHandle thisHandle newHandle oldHandle)
                            notifyMutation "childList" thisBits [ newChildBits ] [ oldChildBits ] []
                            invokeLifecycleCallback oldChildBits "disconnectedCallback"
                            invokeLifecycleCallback newChildBits "connectedCallback"
                            runScriptIfNeeded newChildBits
                        oldChildBits)
                    installMethod "Node" nodeProtoBits "contains" (fun thisBits args ->
                        let otherBits =
                            if args.Length > 0 then normalizeBits args[0]
                            else int64 Js.Value.Tagged.jsNull
                        if otherBits = int64 Js.Value.Tagged.jsNull || otherBits = int64 Js.Value.Tagged.jsUndefined then
                            int64 Js.Value.Tagged.jsFalse
                        elif otherBits = thisBits then
                            int64 Js.Value.Tagged.jsTrue
                        else
                            let rec loop curBits =
                                let normalized = normalizeBits curBits
                                if normalized = int64 Js.Value.Tagged.jsNull || normalized = int64 Js.Value.Tagged.jsUndefined then false
                                elif normalized = thisBits then true
                                else loop (Js.Runtime.NetRuntime.getNamedProperty normalized "parentNode" |> normalizeBits)
                            jsBoolBits (loop (Js.Runtime.NetRuntime.getNamedProperty otherBits "parentNode" |> normalizeBits)))
                    installMethod "Node" nodeProtoBits "getRootNode" (fun thisBits _args ->
                        let rec loop curBits =
                            let parentBits = Js.Runtime.NetRuntime.getNamedProperty curBits "parentNode" |> normalizeBits
                            if parentBits = int64 Js.Value.Tagged.jsNull || parentBits = int64 Js.Value.Tagged.jsUndefined then curBits
                            else loop parentBits
                        loop thisBits)
                    installMethod "Node" nodeProtoBits "lookupPrefix" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull)
                    installMethod "Node" nodeProtoBits "lookupNamespaceURI" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull)
                    installMethod "Node" nodeProtoBits "isDefaultNamespace" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "Node" nodeProtoBits "remove" (fun thisBits _args ->
                        let parentBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode" |> normalizeBits
                        if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                            ignore (invokeMethodOn parentBits "removeChild" [| thisBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "append" (fun thisBits args ->
                        for arg in args do
                            let nodeBits = nodeFromArgBits arg
                            if nodeHandleOf nodeBits > 0 then
                                ignore (invokeMethodOn thisBits "appendChild" [| nodeBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "prepend" (fun thisBits args ->
                        let firstBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "firstChild" |> normalizeBits
                        for idx = args.Length - 1 downto 0 do
                            let nodeBits = nodeFromArgBits args[idx]
                            if nodeHandleOf nodeBits > 0 then
                                if firstBits <> int64 Js.Value.Tagged.jsNull && firstBits <> int64 Js.Value.Tagged.jsUndefined then
                                    ignore (invokeMethodOn thisBits "insertBefore" [| nodeBits; firstBits |])
                                else
                                    ignore (invokeMethodOn thisBits "appendChild" [| nodeBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "before" (fun thisBits args ->
                        let parentBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode" |> normalizeBits
                        if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                            for arg in args do
                                let nodeBits = nodeFromArgBits arg
                                if nodeHandleOf nodeBits > 0 then
                                    ignore (invokeMethodOn parentBits "insertBefore" [| nodeBits; thisBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "after" (fun thisBits args ->
                        let parentBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode" |> normalizeBits
                        if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                            let refBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "nextSibling" |> normalizeBits
                            for arg in args do
                                let nodeBits = nodeFromArgBits arg
                                if nodeHandleOf nodeBits > 0 then
                                    if refBits <> int64 Js.Value.Tagged.jsNull && refBits <> int64 Js.Value.Tagged.jsUndefined then
                                        ignore (invokeMethodOn parentBits "insertBefore" [| nodeBits; refBits |])
                                    else
                                        ignore (invokeMethodOn parentBits "appendChild" [| nodeBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "replaceWith" (fun thisBits args ->
                        let parentBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode" |> normalizeBits
                        if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                            let refBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "nextSibling" |> normalizeBits
                            ignore (invokeMethodOn parentBits "removeChild" [| thisBits |])
                            for arg in args do
                                let nodeBits = nodeFromArgBits arg
                                if nodeHandleOf nodeBits > 0 then
                                    if refBits <> int64 Js.Value.Tagged.jsNull && refBits <> int64 Js.Value.Tagged.jsUndefined then
                                        ignore (invokeMethodOn parentBits "insertBefore" [| nodeBits; refBits |])
                                    else
                                        ignore (invokeMethodOn parentBits "appendChild" [| nodeBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "replaceChildren" (fun thisBits args ->
                        let mutable childBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "firstChild" |> normalizeBits
                        while childBits <> int64 Js.Value.Tagged.jsNull && childBits <> int64 Js.Value.Tagged.jsUndefined do
                            let nextBits = Js.Runtime.NetRuntime.getNamedProperty childBits "nextSibling" |> normalizeBits
                            ignore (invokeMethodOn thisBits "removeChild" [| childBits |])
                            childBits <- nextBits
                        for arg in args do
                            let nodeBits = nodeFromArgBits arg
                            if nodeHandleOf nodeBits > 0 then
                                ignore (invokeMethodOn thisBits "appendChild" [| nodeBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Node" nodeProtoBits "cloneNode" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let deep =
                            args.Length > 0
                            && args[0] <> int64 Js.Value.Tagged.jsFalse
                            && args[0] <> int64 Js.Value.Tagged.jsUndefined
                            && args[0] <> int64 Js.Value.Tagged.jsNull
                        wrappedCloneNode handle deep)
                if elementProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && elementProtoBits <> int64 Js.Value.Tagged.jsNull
                   && elementProtoBits <> 0L then
                    let childrenGetterBits =
                        makeGetter "Element" "children" (fun thisBits _args ->
                            nodeHandleOf thisBits |> wrappedElementChildrenArray)
                    let childElementCountGetterBits =
                        makeGetter "Element" "childElementCount" (fun thisBits _args ->
                            let arrBits = nodeHandleOf thisBits |> wrappedElementChildrenArray
                            Js.Runtime.NetRuntime.getNamedProperty arrBits "length"
                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                    let firstElementChildGetterBits =
                        makeGetter "Element" "firstElementChild" (fun thisBits _args ->
                            nodeHandleOf thisBits |> tryGetFirstElementChildHandle |> wrapMaybeHandle)
                    let lastElementChildGetterBits =
                        makeGetter "Element" "lastElementChild" (fun thisBits _args ->
                            nodeHandleOf thisBits |> tryGetLastElementChildHandle |> wrapMaybeHandle)
                    let nextElementSiblingGetterBits =
                        makeGetter "Element" "nextElementSibling" (fun thisBits _args ->
                            nodeHandleOf thisBits |> tryGetNextElementSiblingHandle |> wrapMaybeHandle)
                    let previousElementSiblingGetterBits =
                        makeGetter "Element" "previousElementSibling" (fun thisBits _args ->
                            nodeHandleOf thisBits |> tryGetPreviousElementSiblingHandle |> wrapMaybeHandle)
                    let shadowRootGetterBits =
                        makeGetter "Element" "shadowRoot" (fun thisBits _args ->
                            let hiddenBits =
                                Js.Runtime.NetRuntime.tryGetHiddenSlot thisBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if hiddenBits <> int64 Js.Value.Tagged.jsUndefined
                               && hiddenBits <> int64 Js.Value.Tagged.jsNull
                               && hiddenBits <> 0L then
                                let value =
                                    Js.Runtime.NetRuntime.getNamedProperty hiddenBits "shadowRoot"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if value <> int64 Js.Value.Tagged.jsUndefined then value else int64 Js.Value.Tagged.jsNull
                            else int64 Js.Value.Tagged.jsNull)
                    let idGetterBits =
                        makeGetter "Element" "id" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then (getAttributeByHandle handle "id" |> Option.defaultValue "") else ""))
                    let idSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Element.id$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setAttributeByHandle handle "id" value)
                            nextBits)
                    let classNameGetterBits =
                        makeGetter "Element" "className" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then getClassNameByHandle handle else ""))
                    let classNameSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Element.className$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setClassNameByHandle handle value)
                            nextBits)
                    let tagNameGetterBits =
                        makeGetter "Element" "tagName" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then (tagNameHandle handle |> Option.defaultValue "") else ""))
                    let nodeNameElementGetterBits = tagNameGetterBits
                    let outerHtmlGetterBits =
                        makeGetter "Element" "outerHTML" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                let script = sprintf "try { (function(n) { return n && n.outerHTML !== undefined ? n.outerHTML : ''; })(bridgeWrapNode(%d)); } catch (_e) { ''; }" handle
                                int64 (Js.Program.runPageScript script).Bits
                            else permanentStringBits "")
                    let innerTextGetterBits =
                        makeGetter "Element" "innerText" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then getTextContentByHandle handle else ""))
                    let innerTextSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Element.innerText$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setTextContentByHandle handle value)
                            nextBits)
                    let slotGetterBits =
                        makeGetter "Element" "slot" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then (getAttributeByHandle handle "slot" |> Option.defaultValue "") else ""))
                    let slotSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "Element.slot$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setAttributeByHandle handle "slot" value)
                            nextBits)
                    let assignedSlotGetterBits =
                        makeGetter "Element" "assignedSlot" (fun _thisBits _args ->
                            int64 Js.Value.Tagged.jsNull)
                    let createArrayBits () =
                        Js.Runtime.ObjectDef.arrayValue [||]
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    let arrayPushBits arrBits valueBits =
                        let len = getArrayLengthBits arrBits
                        ignore (Js.Runtime.Builtins.obj_set_by_val arrBits (int64 (Js.Value.Tagged.mkSmi len)) valueBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe arrBits "length" (int64 (Js.Value.Tagged.mkSmi (len + 1))))
                    let arrayItemBits arrBits index =
                        Js.Runtime.Builtins.obj_get_by_val arrBits (int64 (Js.Value.Tagged.mkSmi index))
                        |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    let splitNonEmptySpaces (text: string) =
                        if String.IsNullOrEmpty text then [||]
                        else text.Split([|' '|], StringSplitOptions.RemoveEmptyEntries)
                    let jsBoolBits value =
                        if value then int64 Js.Value.Tagged.jsTrue
                        else int64 Js.Value.Tagged.jsFalse
                    let isTruthyBits bits =
                        let normalized = normalizeBits bits
                        normalized <> int64 Js.Value.Tagged.jsFalse
                        && normalized <> int64 Js.Value.Tagged.jsUndefined
                        && normalized <> int64 Js.Value.Tagged.jsNull
                        && normalized <> 0L
                    let stringBitsOrDefault bits fallback =
                        let normalized = normalizeBits bits
                        if normalized = int64 Js.Value.Tagged.jsUndefined
                           || normalized = int64 Js.Value.Tagged.jsNull then fallback
                        else Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 normalized))
                    let argStringOrDefault (args: int64 array) index fallback =
                        if args.Length > index then stringBitsOrDefault args[index] fallback else fallback
                    let argIntOrDefault (args: int64 array) index fallback =
                        if args.Length > index then bitsToIntOrZero args[index] else fallback
                    let tryParseIntDefault (text: string) fallback =
                        match Int32.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture) with
                        | true, value -> value
                        | _ -> fallback
                    let attrString handle name fallback =
                        if handle > 0 then getAttributeByHandle handle name |> Option.defaultValue fallback
                        else fallback
                    let attrBool handle name =
                        handle > 0 && hasAttributeByHandle handle name
                    let setOrRemoveAttr thisBits name enabled =
                        let handle = nodeHandleOf thisBits
                        let oldVal = if handle > 0 then getAttributeByHandle handle name else None
                        if handle > 0 then
                            if enabled then ignore (setAttributeByHandle handle name "")
                            else ignore (removeAttributeByHandle handle name)
                        let newVal = if enabled then Some "" else None
                        notifyAttributeMutation thisBits name oldVal
                        maybeRunAttributeChangedCallback thisBits name oldVal newVal
                    let setStringAttr thisBits name value =
                        let handle = nodeHandleOf thisBits
                        let oldVal = if handle > 0 then getAttributeByHandle handle name else None
                        if handle > 0 then ignore (setAttributeByHandle handle name value)
                        notifyAttributeMutation thisBits name oldVal
                        maybeRunAttributeChangedCallback thisBits name oldVal (Some value)
                    let setTextContentBits thisBits value =
                        let handle = nodeHandleOf thisBits
                        if handle > 0 then ignore (setTextContentByHandle handle value)
                    let elementTagLower handle =
                        tagNameHandle handle |> Option.defaultValue "" |> fun s -> s.ToLowerInvariant()
                    let rec findAncestorHandleByTag (handle: int) (tagName: string) =
                        let parentHandle = parentNodeHandle handle
                        if parentHandle <= 0 then 0
                        elif elementTagLower parentHandle = tagName then parentHandle
                        else findAncestorHandleByTag parentHandle tagName
                    let findAncestorBitsByTag thisBits tagName =
                        nodeHandleOf thisBits |> fun h -> findAncestorHandleByTag h tagName |> wrapMaybeElementHandle
                    let labelsForControlBits thisBits =
                        let handle = nodeHandleOf thisBits
                        let controlId = if handle > 0 then attrString handle "id" "" else ""
                        let resultBits = createArrayBits ()
                        if not (String.IsNullOrEmpty controlId) then
                            let allBits = wrappedQueryByTagArray 0 "label"
                            let len = getArrayLengthBits allBits
                            let mutable i = 0
                            while i < len do
                                let labelBits = arrayItemBits allBits i
                                let labelHandle = nodeHandleOf labelBits
                                if labelHandle > 0 && attrString labelHandle "for" "" = controlId then
                                    arrayPushBits resultBits labelBits
                                i <- i + 1
                        resultBits
                    let makeEventInitBits bubbles cancelable =
                        let initBits = int64 (Js.Compile.BridgeClass.createObject 4)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (jsBoolBits bubbles))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (jsBoolBits cancelable))
                        initBits
                    let dispatchSimpleEvent thisBits eventType bubbles cancelable =
                        let evBits = invokeGlobalFunction "Event" [| permanentStringBits eventType; makeEventInitBits bubbles cancelable |]
                        let resultBits = invokeGlobalFunction "bridgeDispatchEvent" [| thisBits; evBits |]
                        isTruthyBits resultBits
                    let getCaretPosForHandle handle =
                        if handle <= 0 then 0
                        else
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                match Browser.SelectionService.focusedEditableId () with
                                | Some focusedId when focusedId = node.id ->
                                    match Browser.SelectionService.getCaretPosition () with
                                    | Some pos -> pos.CharOffset
                                    | None -> 0
                                | _ -> 0
                            | None -> 0
                    let setCaretPosForHandle handle pos =
                        if handle > 0 then
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                Browser.SelectionService.startSelection (Browser.SelectionService.makeTextPosition node.id (max 0 pos))
                                Browser.SelectionService.endSelection ()
                            | None -> ()
                    let invokeMethodOn targetBits methodName args =
                        let fnBits =
                            Js.Runtime.NetRuntime.getNamedProperty targetBits methodName
                            |> normalizeBits
                        if fnBits <> int64 Js.Value.Tagged.jsUndefined
                           && fnBits <> int64 Js.Value.Tagged.jsNull
                           && fnBits <> 0L then
                            Js.Runtime.ObjectDef.invokeMethod jit fnBits targetBits args
                            |> normalizeBits
                        else int64 Js.Value.Tagged.jsUndefined
                    let formElementsBits thisBits =
                        let rootHandle = nodeHandleOf thisBits
                        let resultBits = createArrayBits ()
                        if rootHandle > 0 then
                            let stack = Collections.Generic.List<int>()
                            stack.Add(rootHandle)
                            while stack.Count > 0 do
                                let handle = stack.[stack.Count - 1]
                                stack.RemoveAt(stack.Count - 1)
                                if handle <> rootHandle then
                                    let tag = elementTagLower handle
                                    if tag = "input" || tag = "select" || tag = "textarea" || tag = "button" then
                                        arrayPushBits resultBits (wrapMaybeElementHandle handle)
                                let children = Collections.Generic.List<int>()
                                let mutable childHandle = firstChildHandle handle
                                while childHandle > 0 do
                                    children.Add(childHandle)
                                    childHandle <- nextSiblingHandle childHandle
                                let mutable i = children.Count - 1
                                while i >= 0 do
                                    stack.Add(children.[i])
                                    i <- i - 1
                        resultBits
                    let optionsBitsForSelect thisBits =
                        nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "option"
                    let setOptionSelected optionBits isSelected =
                        setOrRemoveAttr optionBits "selected" isSelected
                    let selectedIndexForOptions optionsBits =
                        let len = getArrayLengthBits optionsBits
                        let mutable found = -1
                        let mutable i = 0
                        while i < len && found < 0 do
                            let optionBits = arrayItemBits optionsBits i
                            if attrBool (nodeHandleOf optionBits) "selected" then
                                found <- i
                            i <- i + 1
                        if found >= 0 then found
                        elif len > 0 then 0
                        else -1
                    let selectedValueForOptions optionsBits =
                        let idx = selectedIndexForOptions optionsBits
                        if idx < 0 then ""
                        else
                            let optionBits = arrayItemBits optionsBits idx
                            let optionHandle = nodeHandleOf optionBits
                            let value = getAttributeByHandle optionHandle "value"
                            value |> Option.defaultValue (if optionHandle > 0 then getTextContentByHandle optionHandle else "")
                    let classListGetterBits =
                        makeGetter "Element" "classList" (fun thisBits _args ->
                            let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                            let existing =
                                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "classList"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if existing <> int64 Js.Value.Tagged.jsUndefined
                               && existing <> int64 Js.Value.Tagged.jsNull
                               && existing <> 0L then existing
                            else
                                let thisHandle = nodeHandleOf thisBits
                                let getClassName () = if thisHandle > 0 then getClassNameByHandle thisHandle else ""
                                let setClassName value = if thisHandle > 0 then ignore (setClassNameByHandle thisHandle value)
                                let addClass value = if thisHandle > 0 then ignore (addClassByHandle thisHandle value)
                                let removeClass value = if thisHandle > 0 then ignore (removeClassByHandle thisHandle value)
                                let hasClass value = thisHandle > 0 && hasClassByHandle thisHandle value
                                let toggleClass value = thisHandle > 0 && toggleClassByHandle thisHandle value
                                let clBits = int64 (Js.Compile.BridgeClass.createObject 8)
                                let getParts () = splitNonEmptySpaces (getClassName ())
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "add"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.add" (fun _ args ->
                                        for arg in args do
                                            let token = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 arg))
                                            addClass token
                                        int64 Js.Value.Tagged.jsUndefined)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "remove"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.remove" (fun _ args ->
                                        for arg in args do
                                            let token = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 arg))
                                            removeClass token
                                        int64 Js.Value.Tagged.jsUndefined)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "toggle"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.toggle" (fun _ args ->
                                        let token =
                                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                            else ""
                                        let forceBits = if args.Length > 1 then args[1] else int64 Js.Value.Tagged.jsUndefined
                                        if forceBits = int64 Js.Value.Tagged.jsTrue then
                                            addClass token
                                            int64 Js.Value.Tagged.jsTrue
                                        elif forceBits <> int64 Js.Value.Tagged.jsUndefined && forceBits <> int64 Js.Value.Tagged.jsNull && forceBits = int64 Js.Value.Tagged.jsFalse then
                                            removeClass token
                                            int64 Js.Value.Tagged.jsFalse
                                        else if toggleClass token then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "contains"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.contains" (fun _ args ->
                                        let token =
                                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                            else ""
                                        if hasClass token then int64 Js.Value.Tagged.jsTrue else int64 Js.Value.Tagged.jsFalse)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "replace"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.replace" (fun _ args ->
                                        let oldToken =
                                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                                            else ""
                                        let newToken =
                                            if args.Length > 1 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[1]))
                                            else ""
                                        if hasClass oldToken then
                                            removeClass oldToken
                                            addClass newToken
                                            int64 Js.Value.Tagged.jsTrue
                                        else int64 Js.Value.Tagged.jsFalse)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "item"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.item" (fun _ args ->
                                        let idx = if args.Length > 0 then bitsToIntOrZero args[0] else 0
                                        let parts = getParts ()
                                        if idx >= 0 && idx < parts.Length then permanentStringBits parts[idx]
                                        else int64 Js.Value.Tagged.jsNull)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "forEach"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.forEach" (fun _ args ->
                                        let cbBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                                        let thisArgBits = if args.Length > 1 then args[1] else int64 Js.Value.Tagged.jsUndefined
                                        if cbBits <> int64 Js.Value.Tagged.jsUndefined && cbBits <> int64 Js.Value.Tagged.jsNull then
                                            let parts = getParts ()
                                            for idx = 0 to parts.Length - 1 do
                                                ignore (Js.Runtime.ObjectDef.invokeMethod jit cbBits thisArgBits [| permanentStringBits parts[idx]; int64 (Js.Value.Tagged.mkSmi idx); clBits |])
                                        int64 Js.Value.Tagged.jsUndefined)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "entries"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.entries" (fun _ _ ->
                                        let resultBits = createArrayBits ()
                                        let parts = getParts ()
                                        for idx = 0 to parts.Length - 1 do
                                            let pairBits = createArrayBits ()
                                            arrayPushBits pairBits (int64 (Js.Value.Tagged.mkSmi idx))
                                            arrayPushBits pairBits (permanentStringBits parts[idx])
                                            arrayPushBits resultBits pairBits
                                        resultBits)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "keys"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.keys" (fun _ _ ->
                                        let resultBits = createArrayBits ()
                                        let parts = getParts ()
                                        for idx = 0 to parts.Length - 1 do
                                            arrayPushBits resultBits (int64 (Js.Value.Tagged.mkSmi idx))
                                        resultBits)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "values"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.values" (fun _ _ ->
                                        let resultBits = createArrayBits ()
                                        let parts = getParts ()
                                        for part in parts do arrayPushBits resultBits (permanentStringBits part)
                                        resultBits)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe clBits "toString"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.toString" (fun _ _ -> permanentStringBits (getClassName ()))))
                                defineAccessorWithSetter clBits "value"
                                    (makeGetter "DOMTokenList" "value" (fun _ _ -> permanentStringBits (getClassName ())))
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "DOMTokenList.value$set" (fun _ args ->
                                        let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                                        let value =
                                            let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                            if jsValue.IsNull || jsValue.IsUndefined then ""
                                            else Js.Runtime.NetRuntime.valueToString jsValue
                                        setClassName value
                                        nextBits))
                                defineAccessor clBits "length"
                                    (makeGetter "DOMTokenList" "length" (fun _ _ -> int64 (Js.Value.Tagged.mkSmi ((getParts ()).Length))))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "classList" clBits)
                                clBits)
                    let datasetGetterBits =
                        makeGetter "Element" "dataset" (fun thisBits _args ->
                            let datasetBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            let handle = nodeHandleOf thisBits
                            let names = if handle > 0 then getAttributeNamesByHandle handle else ""
                            let namesList =
                                if String.IsNullOrEmpty names then [||]
                                else names.Split([|','|], StringSplitOptions.RemoveEmptyEntries)
                            let attrToProp (name: string) =
                                let raw = name.Substring(5)
                                let sb = System.Text.StringBuilder(raw.Length)
                                let mutable upper = false
                                for ch in raw do
                                    if ch = '-' then
                                        upper <- true
                                    else
                                        if upper then sb.Append(Char.ToUpperInvariant ch) |> ignore
                                        else sb.Append(ch) |> ignore
                                        upper <- false
                                sb.ToString()
                            let propToAttr (prop: string) =
                                let sb = System.Text.StringBuilder(prop.Length + 5)
                                sb.Append("data-") |> ignore
                                for ch in prop do
                                    if Char.IsUpper ch then
                                        sb.Append('-').Append(Char.ToLowerInvariant ch) |> ignore
                                    else
                                        sb.Append(ch) |> ignore
                                sb.ToString()
                            setHiddenNamedProperty datasetBits "ownerElement" thisBits
                            for name in namesList do
                                if name.StartsWith("data-", StringComparison.OrdinalIgnoreCase) then
                                    let propName = attrToProp name
                                    let getterBits =
                                        makeGetter "DOMStringMap" (propName + "$get") (fun innerBits _ ->
                                            let ownerBits = getHiddenNamedProperty innerBits "ownerElement"
                                            let ownerHandle = nodeHandleOf ownerBits
                                            match if ownerHandle > 0 then getAttributeByHandle ownerHandle (propToAttr propName) else None with
                                            | Some value -> permanentStringBits value
                                            | None -> int64 Js.Value.Tagged.jsUndefined)
                                    let setterBits =
                                        Js.Runtime.ObjectDef.defineMethodValue jit ("DOMStringMap." + propName + "$set") (fun innerBits args ->
                                            let ownerBits = getHiddenNamedProperty innerBits "ownerElement"
                                            let value = argStringOrDefault args 0 ""
                                            setStringAttr ownerBits (propToAttr propName) value
                                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined)
                                    defineAccessorWithSetter datasetBits propName getterBits setterBits
                            datasetBits)
                    let attributesGetterBits =
                        makeGetter "Element" "attributes" (fun thisBits _args ->
                            let attrsBits = createArrayBits ()
                            let handle = nodeHandleOf thisBits
                            let names = if handle > 0 then getAttributeNamesByHandle handle else ""
                            let namesList =
                                if String.IsNullOrEmpty names then [||]
                                else names.Split([|','|], StringSplitOptions.RemoveEmptyEntries)
                            for name in namesList do
                                let value = getAttributeByHandle handle name |> Option.defaultValue ""
                                let attrBits = int64 (Js.Compile.BridgeClass.createObject 8)
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "name" (permanentStringBits name))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "value" (permanentStringBits value))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "localName" (permanentStringBits name))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "specified" (int64 Js.Value.Tagged.jsTrue))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "nodeName" (permanentStringBits name))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrBits "nodeValue" (permanentStringBits value))
                                arrayPushBits attrsBits attrBits
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrsBits "getNamedItem"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "NamedNodeMap.getNamedItem" (fun _ args ->
                                    let needle = argStringOrDefault args 0 ""
                                    let len = getArrayLengthBits attrsBits
                                    let mutable result = int64 Js.Value.Tagged.jsNull
                                    let mutable i = 0
                                    while i < len && result = int64 Js.Value.Tagged.jsNull do
                                        let attrBits = arrayItemBits attrsBits i
                                        let nameBits = Js.Runtime.NetRuntime.getNamedProperty attrBits "name" |> normalizeBits
                                        let curName = Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 nameBits))
                                        if curName = needle then result <- attrBits
                                        i <- i + 1
                                    result)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrsBits "setNamedItem"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "NamedNodeMap.setNamedItem" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrsBits "removeNamedItem"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "NamedNodeMap.removeNamedItem" (fun _ _ -> int64 Js.Value.Tagged.jsUndefined)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe attrsBits "item"
                                (Js.Runtime.ObjectDef.defineMethodValue jit "NamedNodeMap.item" (fun _ args ->
                                    let idx = argIntOrDefault args 0 -1
                                    if idx >= 0 && idx < getArrayLengthBits attrsBits then arrayItemBits attrsBits idx
                                    else int64 Js.Value.Tagged.jsNull)))
                            attrsBits)
                    let styleGetterBits =
                        makeGetter "Element" "style" (fun thisBits _args ->
                            let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                            let existing =
                                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "elementStyleObject"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if existing <> int64 Js.Value.Tagged.jsUndefined
                               && existing <> int64 Js.Value.Tagged.jsNull
                               && existing <> 0L then existing
                            else
                                let thisHandle = nodeHandleOf thisBits
                                let getStyleText () =
                                    if thisHandle > 0 then getAttributeByHandle thisHandle "style" |> Option.defaultValue ""
                                    else ""
                                let getPropertyValue (name: string) =
                                    let needle = name.Trim().ToLowerInvariant()
                                    let parts = (getStyleText ()).Split(';')
                                    let mutable found = ""
                                    let mutable i = 0
                                    while i < parts.Length && found = "" do
                                        let part = parts[i]
                                        let k = part.IndexOf(':')
                                        if k > 0 then
                                            let key = part.Substring(0, k).Trim().ToLowerInvariant()
                                            if key = needle then found <- part.Substring(k + 1).Trim()
                                        i <- i + 1
                                    found
                                let setProperty name value =
                                    if thisHandle > 0 then ignore (setStyleByHandle thisHandle name value)
                                let styleBits = int64 (Js.Compile.BridgeClass.createObject 8)
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe styleBits "setProperty"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "CSSStyleDeclaration.setProperty" (fun _ args ->
                                        let name = if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0])) else ""
                                        let value =
                                            if args.Length > 1 then
                                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 args[1])
                                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                                else Js.Runtime.NetRuntime.valueToString jsValue
                                            else ""
                                        setProperty name value
                                        int64 Js.Value.Tagged.jsUndefined)))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe styleBits "getPropertyValue"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "CSSStyleDeclaration.getPropertyValue" (fun _ args ->
                                        let name = if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0])) else ""
                                        permanentStringBits (getPropertyValue name))))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe styleBits "removeProperty"
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "CSSStyleDeclaration.removeProperty" (fun _ args ->
                                        let name = if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0])) else ""
                                        let prev = getPropertyValue name
                                        setProperty name ""
                                        permanentStringBits prev)))
                                defineAccessorWithSetter styleBits "cssText"
                                    (makeGetter "CSSStyleDeclaration" "cssText" (fun _ _ -> permanentStringBits (getStyleText ())))
                                    (Js.Runtime.ObjectDef.defineMethodValue jit "CSSStyleDeclaration.cssText$set" (fun _ args ->
                                        let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                                        let value =
                                            let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                            if jsValue.IsNull || jsValue.IsUndefined then ""
                                            else Js.Runtime.NetRuntime.valueToString jsValue
                                        if thisHandle > 0 then ignore (setAttributeByHandle thisHandle "style" value)
                                        nextBits))
                                let cssPropsBits =
                                    Js.Runtime.NetRuntime.getGlobalProperty "cssPropsData"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if cssPropsBits <> int64 Js.Value.Tagged.jsUndefined
                                   && cssPropsBits <> int64 Js.Value.Tagged.jsNull
                                   && cssPropsBits <> 0L then
                                    let len = getArrayLengthBits cssPropsBits
                                    for idx = 0 to len - 1 do
                                        let pairBits =
                                            Js.Runtime.Builtins.obj_get_by_val cssPropsBits (int64 (Js.Value.Tagged.mkSmi idx))
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        let camel =
                                            Js.Runtime.Builtins.obj_get_by_val pairBits (int64 (Js.Value.Tagged.mkSmi 0))
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                            |> fun bits -> Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 bits))
                                        let css =
                                            Js.Runtime.Builtins.obj_get_by_val pairBits (int64 (Js.Value.Tagged.mkSmi 1))
                                            |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                            |> fun bits -> Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 bits))
                                        defineAccessorWithSetter styleBits camel
                                            (makeGetter "CSSStyleDeclaration" camel (fun _ _ -> permanentStringBits (getPropertyValue css)))
                                            (Js.Runtime.ObjectDef.defineMethodValue jit ("CSSStyleDeclaration." + camel + "$set") (fun _ args ->
                                                let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                                                let value =
                                                    let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                                    if jsValue.IsNull || jsValue.IsUndefined then ""
                                                    else Js.Runtime.NetRuntime.valueToString jsValue
                                                setProperty css value
                                                nextBits))
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "elementStyleObject" styleBits)
                                styleBits)
                    let elementAccessors =
                        [
                            "children", childrenGetterBits
                            "childElementCount", childElementCountGetterBits
                            "firstElementChild", firstElementChildGetterBits
                            "lastElementChild", lastElementChildGetterBits
                            "nextElementSibling", nextElementSiblingGetterBits
                            "previousElementSibling", previousElementSiblingGetterBits
                            "shadowRoot", shadowRootGetterBits
                            "tagName", tagNameGetterBits
                            "nodeName", nodeNameElementGetterBits
                            "outerHTML", outerHtmlGetterBits
                            "assignedSlot", assignedSlotGetterBits
                            "classList", classListGetterBits
                            "dataset", datasetGetterBits
                            "attributes", attributesGetterBits
                            "style", styleGetterBits
                        ]
                    for name, getterBits in elementAccessors do
                        defineAccessor elementProtoBits name getterBits
                    defineAccessorWithSetter elementProtoBits "id" idGetterBits idSetterBits
                    defineAccessorWithSetter elementProtoBits "className" classNameGetterBits classNameSetterBits
                    defineAccessorWithSetter elementProtoBits "innerText" innerTextGetterBits innerTextSetterBits
                    defineAccessorWithSetter elementProtoBits "slot" slotGetterBits slotSetterBits
                    installMethod "Element" elementProtoBits "setAttribute" (fun thisBits args ->
                        let name =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        let value =
                            if args.Length > 1 then
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 args[1])
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            else ""
                        let handle = nodeHandleOf thisBits
                        let oldVal =
                            if handle > 0 then getAttributeByHandle handle name
                            else None
                        if handle > 0 then ignore (setAttributeByHandle handle name value)
                        notifyAttributeMutation thisBits name oldVal
                        maybeRunAttributeChangedCallback thisBits name oldVal (Some value)
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Element" elementProtoBits "getAttribute" (fun thisBits args ->
                        let name =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        let handle = nodeHandleOf thisBits
                        match if handle > 0 then getAttributeByHandle handle name else None with
                        | Some value -> permanentStringBits value
                        | None -> int64 Js.Value.Tagged.jsNull)
                    installMethod "Element" elementProtoBits "hasAttribute" (fun thisBits args ->
                        let name =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        jsBoolBits (attrBool (nodeHandleOf thisBits) name))
                    installMethod "Element" elementProtoBits "removeAttribute" (fun thisBits args ->
                        let name =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        let handle = nodeHandleOf thisBits
                        let oldVal =
                            if handle > 0 then getAttributeByHandle handle name
                            else None
                        if handle > 0 then ignore (removeAttributeByHandle handle name)
                        notifyAttributeMutation thisBits name oldVal
                        maybeRunAttributeChangedCallback thisBits name oldVal None
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Element" elementProtoBits "getAttributeNames" (fun thisBits _args ->
                        let handle = nodeHandleOf thisBits
                        let names = if handle > 0 then getAttributeNamesByHandle handle else ""
                        let resultBits = createArrayBits ()
                        if not (String.IsNullOrEmpty names) then
                            for name in names.Split([|','|], StringSplitOptions.RemoveEmptyEntries) do
                                arrayPushBits resultBits (permanentStringBits name)
                        resultBits)
                    installMethod "Element" elementProtoBits "toggleAttribute" (fun thisBits args ->
                        let name =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        if args.Length > 1 then
                            let enabled = isTruthyBits args[1]
                            setOrRemoveAttr thisBits name enabled
                            jsBoolBits enabled
                        else
                            let had = attrBool (nodeHandleOf thisBits) name
                            let enabled = not had
                            setOrRemoveAttr thisBits name enabled
                            jsBoolBits enabled)
                    installMethod "Element" elementProtoBits "matches" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let selector =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        if handle > 0 && matchesHandle handle selector then int64 Js.Value.Tagged.jsTrue
                        else int64 Js.Value.Tagged.jsFalse)
                    installMethod "Element" elementProtoBits "closest" (fun thisBits args ->
                        let selector =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        let rec loop bits =
                            let normalized = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                            if normalized = int64 Js.Value.Tagged.jsUndefined
                               || normalized = int64 Js.Value.Tagged.jsNull
                               || normalized = 0L then
                                int64 Js.Value.Tagged.jsNull
                            else
                                let handle = nodeHandleOf normalized
                                if handle > 0 && matchesHandle handle selector then normalized
                                else
                                    let parentHandle = parentNodeHandle handle
                                    let parentBits = wrapMaybeElementHandle parentHandle
                                    loop parentBits
                        loop thisBits)
                    installMethod "Element" elementProtoBits "querySelector" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let selector =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        wrappedQuerySelector handle selector)
                    installMethod "Element" elementProtoBits "querySelectorAll" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let selector =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        wrappedQueryAllArray handle selector)
                    installMethod "Element" elementProtoBits "getElementsByClassName" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let className =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        wrappedQueryByClassArray handle className)
                    installMethod "Element" elementProtoBits "getElementsByTagName" (fun thisBits args ->
                        let handle = nodeHandleOf thisBits
                        let tagName =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        wrappedQueryByTagArray handle tagName)
                    installMethod "Element" elementProtoBits "insertAdjacentElement" (fun thisBits args ->
                        let position = (argStringOrDefault args 0 "").ToLowerInvariant()
                        let elementBits =
                            if args.Length > 1 then nodeFromArgBits args[1]
                            else int64 Js.Value.Tagged.jsNull
                        if elementBits = int64 Js.Value.Tagged.jsNull || elementBits = int64 Js.Value.Tagged.jsUndefined || nodeHandleOf elementBits <= 0 then
                            int64 Js.Value.Tagged.jsNull
                        else
                            match position with
                            | "beforebegin" -> ignore (invokeMethodOn thisBits "before" [| elementBits |]); elementBits
                            | "afterbegin" -> ignore (invokeMethodOn thisBits "prepend" [| elementBits |]); elementBits
                            | "beforeend" -> ignore (invokeMethodOn thisBits "append" [| elementBits |]); elementBits
                            | "afterend" -> ignore (invokeMethodOn thisBits "after" [| elementBits |]); elementBits
                            | _ -> int64 Js.Value.Tagged.jsNull)
                    installMethod "Element" elementProtoBits "insertAdjacentText" (fun thisBits args ->
                        let position = (argStringOrDefault args 0 "").ToLowerInvariant()
                        let textArg = if args.Length > 1 then args[1] else permanentStringBits ""
                        let textBits = nodeFromArgBits textArg
                        if textBits <> int64 Js.Value.Tagged.jsNull && textBits <> int64 Js.Value.Tagged.jsUndefined && nodeHandleOf textBits > 0 then
                            match position with
                            | "beforebegin" -> ignore (invokeMethodOn thisBits "before" [| textBits |])
                            | "afterbegin" -> ignore (invokeMethodOn thisBits "prepend" [| textBits |])
                            | "beforeend" -> ignore (invokeMethodOn thisBits "append" [| textBits |])
                            | "afterend" -> ignore (invokeMethodOn thisBits "after" [| textBits |])
                            | _ -> ()
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Element" elementProtoBits "insertAdjacentHTML" (fun thisBits args ->
                        let position = argStringOrDefault args 0 ""
                        let html = argStringOrDefault args 1 ""
                        ignore (insertAdjacentHtmlByHandle (nodeHandleOf thisBits) position html)
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Element" elementProtoBits "click" (fun thisBits _args ->
                        let initBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (int64 Js.Value.Tagged.jsTrue))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (int64 Js.Value.Tagged.jsTrue))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "button" (int64 (Js.Value.Tagged.mkSmi 0)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "buttons" (int64 (Js.Value.Tagged.mkSmi 1)))
                        let evBits = invokeGlobalFunction "MouseEvent" [| permanentStringBits "click"; initBits |]
                        invokeGlobalFunction "bridgeDispatchEvent" [| thisBits; evBits |])
                    installMethod "Element" elementProtoBits "scrollIntoView" (fun thisBits _args ->
                        let handle = nodeHandleOf thisBits
                        if handle > 0 then
                            match scrollIntoViewCallback with
                            | Some cb -> cb handle
                            | None -> ()
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "Element" elementProtoBits "getBoundingClientRect" (fun thisBits _args ->
                        let handle = int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits))
                        computeRect handle
                        let rectBits = int64 (Js.Compile.BridgeClass.createObject 8)
                        let x, y, w, h =
                            match lastRectBox with
                            | Some b -> b.x, b.y, b.width, b.height
                            | None -> 0.0, 0.0, 0.0, 0.0
                        let set name value =
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe rectBits name (int64 ((Js.Value.Tagged.ofDouble value).Bits)))
                        set "left" x
                        set "top" y
                        set "right" (x + w)
                        set "bottom" (y + h)
                        set "width" w
                        set "height" h
                        set "x" x
                        set "y" y
                        rectBits)
                    installMethod "Element" elementProtoBits "getClientRects" (fun thisBits _args ->
                        let rectBits = invokeMethodOn thisBits "getBoundingClientRect" [||]
                        let arrBits = createArrayBits ()
                        arrayPushBits arrBits rectBits
                        arrBits)
                    installMethod "Element" elementProtoBits "attachShadow" (fun thisBits args ->
                        let mode =
                            if args.Length > 0 && args[0] <> int64 Js.Value.Tagged.jsUndefined && args[0] <> int64 Js.Value.Tagged.jsNull then
                                let initBits = args[0]
                                let modeBits =
                                    Js.Runtime.NetRuntime.getNamedProperty initBits "mode"
                                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                if modeBits <> int64 Js.Value.Tagged.jsUndefined && modeBits <> int64 Js.Value.Tagged.jsNull then
                                    Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 modeBits))
                                else "open"
                            else "open"
                        let hostHandle = nodeHandleOf thisBits
                        let shadowHandle = if hostHandle > 0 then createShadowRootHandle hostHandle mode else 0
                        if shadowHandle <= 0 then
                            let fallbackBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fallbackBits "host" thisBits)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fallbackBits "mode" (permanentStringBits mode))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fallbackBits "innerHTML" (permanentStringBits ""))
                            fallbackBits
                        else
                            let shadowBits = wrapMaybeHandle shadowHandle
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe shadowBits "host" thisBits)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe shadowBits "mode" (permanentStringBits mode))
                            if mode = "open" then setHiddenNamedProperty thisBits "shadowRoot" shadowBits
                            shadowBits)
                if htmlElementProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && htmlElementProtoBits <> int64 Js.Value.Tagged.jsNull
                   && htmlElementProtoBits <> 0L then
                    let boolAttrGetter name =
                        makeGetter "HTMLElement" name (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle > 0 && hasAttributeByHandle handle name then int64 Js.Value.Tagged.jsTrue
                            else int64 Js.Value.Tagged.jsFalse)
                    let boolAttrSetter name methodName =
                        Js.Runtime.ObjectDef.defineMethodValue jit methodName (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let isTrue =
                                nextBits <> int64 Js.Value.Tagged.jsFalse
                                && nextBits <> int64 Js.Value.Tagged.jsUndefined
                                && nextBits <> int64 Js.Value.Tagged.jsNull
                            if handle > 0 then
                                if isTrue then ignore (setAttributeByHandle handle name "")
                                else ignore (removeAttributeByHandle handle name)
                            nextBits)
                    let stringAttrGetter name =
                        makeGetter "HTMLElement" name (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (if handle > 0 then (getAttributeByHandle handle name |> Option.defaultValue "") else ""))
                    let stringAttrSetter name methodName =
                        Js.Runtime.ObjectDef.defineMethodValue jit methodName (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            if handle > 0 then ignore (setAttributeByHandle handle name value)
                            nextBits)
                    let tabIndexGetterBits =
                        makeGetter "HTMLElement" "tabIndex" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                let v = getAttributeByHandle handle "tabindex" |> Option.defaultValue ""
                                int64 (Js.Value.Tagged.mkSmi (try let n = int v in n with _ -> -1))
                            else int64 (Js.Value.Tagged.mkSmi -1))
                    let tabIndexSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLElement.tabIndex$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let handle = nodeHandleOf thisBits
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then "-1"
                                else
                                    try string (int (float (Js.Runtime.NetRuntime.valueToString jsValue)))
                                    with _ -> "-1"
                            if handle > 0 then ignore (setAttributeByHandle handle "tabindex" value)
                            nextBits)
                    let rectAccessorGetter accessorName selector =
                        makeGetter "HTMLElement" accessorName (fun thisBits _args ->
                            let handle = int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits))
                            computeRect handle
                            let value =
                                match lastRectBox with
                                | Some b ->
                                    match selector with
                                    | "w" -> b.width
                                    | "h" -> b.height
                                    | "x" -> b.x
                                    | "y" -> b.y
                                    | _ -> 0.0
                                | None -> 0.0
                            int64 ((Js.Value.Tagged.ofDouble value).Bits))
                    let zeroGetter name = makeGetter "HTMLElement" name (fun _thisBits _args -> int64 (Js.Value.Tagged.mkSmi 0))
                    let nullGetter name = makeGetter "HTMLElement" name (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull)
                    let zeroSetter methodName =
                        Js.Runtime.ObjectDef.defineMethodValue jit methodName (fun _thisBits args ->
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined)
                    let htmlAccessors =
                        [
                            "offsetWidth", rectAccessorGetter "offsetWidth" "w"
                            "offsetHeight", rectAccessorGetter "offsetHeight" "h"
                            "offsetLeft", rectAccessorGetter "offsetLeft" "x"
                            "offsetTop", rectAccessorGetter "offsetTop" "y"
                            "offsetParent", nullGetter "offsetParent"
                            "scrollWidth", rectAccessorGetter "scrollWidth" "w"
                            "scrollHeight", rectAccessorGetter "scrollHeight" "h"
                            "clientWidth", rectAccessorGetter "clientWidth" "w"
                            "clientHeight", rectAccessorGetter "clientHeight" "h"
                        ]
                    for name, getterBits in htmlAccessors do
                        defineAccessor htmlElementProtoBits name getterBits
                    defineAccessorWithSetter htmlElementProtoBits "hidden" (boolAttrGetter "hidden") (boolAttrSetter "hidden" "HTMLElement.hidden$set")
                    defineAccessorWithSetter htmlElementProtoBits "tabIndex" tabIndexGetterBits tabIndexSetterBits
                    defineAccessorWithSetter htmlElementProtoBits "title" (stringAttrGetter "title") (stringAttrSetter "title" "HTMLElement.title$set")
                    defineAccessorWithSetter htmlElementProtoBits "dir" (stringAttrGetter "dir") (stringAttrSetter "dir" "HTMLElement.dir$set")
                    defineAccessorWithSetter htmlElementProtoBits "lang" (stringAttrGetter "lang") (stringAttrSetter "lang" "HTMLElement.lang$set")
                    defineAccessorWithSetter htmlElementProtoBits "scrollLeft" (zeroGetter "scrollLeft") (zeroSetter "HTMLElement.scrollLeft$set")
                    defineAccessorWithSetter htmlElementProtoBits "scrollTop" (zeroGetter "scrollTop") (zeroSetter "HTMLElement.scrollTop$set")
                    installMethod "HTMLElement" htmlElementProtoBits "animate" (fun _thisBits _args ->
                        let animationBits = int64 (Js.Compile.BridgeClass.createObject 12)
                        let noopBits methodName =
                            Js.Runtime.ObjectDef.defineMethodValue jit methodName (fun _thisBits _args -> int64 Js.Value.Tagged.jsUndefined)
                        let resolvedBits =
                            let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalizeBits
                            if promiseBits = int64 Js.Value.Tagged.jsUndefined || promiseBits = int64 Js.Value.Tagged.jsNull || promiseBits = 0L then
                                int64 Js.Value.Tagged.jsUndefined
                            else
                                let resolveBits = Js.Runtime.NetRuntime.getNamedProperty promiseBits "resolve" |> normalizeBits
                                if resolveBits = int64 Js.Value.Tagged.jsUndefined || resolveBits = int64 Js.Value.Tagged.jsNull || resolveBits = 0L then
                                    int64 Js.Value.Tagged.jsUndefined
                                else
                                    Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| int64 Js.Value.Tagged.jsUndefined |]
                                    |> normalizeBits
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "play" (noopBits "HTMLElement.animate$play"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "pause" (noopBits "HTMLElement.animate$pause"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "cancel" (noopBits "HTMLElement.animate$cancel"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "finish" (noopBits "HTMLElement.animate$finish"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "reverse" (noopBits "HTMLElement.animate$reverse"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "commitStyles" (noopBits "HTMLElement.animate$commitStyles"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "updatePlaybackRate" (noopBits "HTMLElement.animate$updatePlaybackRate"))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "finished" resolvedBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "ready" resolvedBits)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe animationBits "playState" (permanentStringBits "finished"))
                        animationBits)
                    installMethod "HTMLElement" htmlElementProtoBits "focus" (fun thisBits _args ->
                        ignore (invokeGlobalFunction "documentActiveElementSet" [| thisBits |])
                        let initBits = int64 (Js.Compile.BridgeClass.createObject 4)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "isTrusted" (int64 Js.Value.Tagged.jsFalse))
                        let evBits = invokeGlobalFunction "Event" [| permanentStringBits "focus"; initBits |]
                        invokeGlobalFunction "bridgeDispatchEvent" [| thisBits; evBits |])
                    installMethod "HTMLElement" htmlElementProtoBits "blur" (fun thisBits _args ->
                        let activeElement = invokeGlobalFunction "documentActiveElementGet" [||] |> normalizeBits
                        if activeElement <> int64 Js.Value.Tagged.jsNull
                           && activeElement <> int64 Js.Value.Tagged.jsUndefined
                           && nodeHandleOf activeElement = nodeHandleOf thisBits then
                            ignore (invokeGlobalFunction "documentActiveElementSet" [| int64 Js.Value.Tagged.jsNull |])
                        let initBits = int64 (Js.Compile.BridgeClass.createObject 4)
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "bubbles" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "cancelable" (int64 Js.Value.Tagged.jsFalse))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe initBits "isTrusted" (int64 Js.Value.Tagged.jsFalse))
                        let evBits = invokeGlobalFunction "Event" [| permanentStringBits "blur"; initBits |]
                        invokeGlobalFunction "bridgeDispatchEvent" [| thisBits; evBits |])
                let anchorProtoBits = ctorProtoBitsByName "HTMLAnchorElement"
                if anchorProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && anchorProtoBits <> int64 Js.Value.Tagged.jsNull
                   && anchorProtoBits <> 0L then
                    let installAnchorStringAccessor localName attrName fallback =
                        defineAccessorWithSetter anchorProtoBits localName
                            (makeGetter "HTMLAnchorElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLAnchorElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let anchorHref thisBits =
                        attrString (nodeHandleOf thisBits) "href" ""
                    let tryAnchorUri href =
                        match Uri.TryCreate(href, UriKind.Absolute) with
                        | true, uri -> Some uri
                        | _ -> None
                    installAnchorStringAccessor "href" "href" ""
                    installAnchorStringAccessor "target" "target" ""
                    installAnchorStringAccessor "rel" "rel" ""
                    defineAccessor anchorProtoBits "protocol"
                        (makeGetter "HTMLAnchorElement" "protocol$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri -> permanentStringBits (uri.Scheme + ":")
                            | None -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "hostname"
                        (makeGetter "HTMLAnchorElement" "hostname$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri -> permanentStringBits uri.Host
                            | None -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "pathname"
                        (makeGetter "HTMLAnchorElement" "pathname$get" (fun thisBits _args ->
                            let href = anchorHref thisBits
                            match tryAnchorUri href with
                            | Some uri -> permanentStringBits (if String.IsNullOrEmpty uri.AbsolutePath then "/" else uri.AbsolutePath)
                            | None -> permanentStringBits href))
                    defineAccessor anchorProtoBits "search"
                        (makeGetter "HTMLAnchorElement" "search$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri ->
                                let q = uri.Query
                                permanentStringBits (if String.IsNullOrEmpty q then "" else q)
                            | None -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "hash"
                        (makeGetter "HTMLAnchorElement" "hash$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri ->
                                let f = uri.Fragment
                                permanentStringBits (if String.IsNullOrEmpty f then "" else f)
                            | None -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "host"
                        (makeGetter "HTMLAnchorElement" "host$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri -> permanentStringBits uri.Authority
                            | None -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "port"
                        (makeGetter "HTMLAnchorElement" "port$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri when not uri.IsDefaultPort && uri.Port >= 0 -> permanentStringBits (string uri.Port)
                            | _ -> permanentStringBits ""))
                    defineAccessor anchorProtoBits "origin"
                        (makeGetter "HTMLAnchorElement" "origin$get" (fun thisBits _args ->
                            match tryAnchorUri (anchorHref thisBits) with
                            | Some uri -> permanentStringBits (uri.GetLeftPart(UriPartial.Authority))
                            | None -> permanentStringBits ""))
                    defineAccessorWithSetter anchorProtoBits "text"
                        (makeGetter "HTMLAnchorElement" "text$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLAnchorElement.text$set" (fun thisBits args ->
                            setTextContentBits thisBits (argStringOrDefault args 0 "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installAnchorStringAccessor "download" "download" ""
                    installAnchorStringAccessor "referrerPolicy" "referrerpolicy" ""
                    installAnchorStringAccessor "ping" "ping" ""
                    installAnchorStringAccessor "type" "type" ""
                    installAnchorStringAccessor "hreflang" "hreflang" ""
                    installMethod "HTMLAnchorElement" anchorProtoBits "toString" (fun thisBits _args ->
                        permanentStringBits (anchorHref thisBits))
                let inputProtoBits = ctorProtoBitsByName "HTMLInputElement"
                if inputProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && inputProtoBits <> int64 Js.Value.Tagged.jsNull
                   && inputProtoBits <> 0L then
                    let installInputStringAccessor localName attrName fallback =
                        defineAccessorWithSetter inputProtoBits localName
                            (makeGetter "HTMLInputElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLInputElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installInputBoolAccessor localName attrName =
                        defineAccessorWithSetter inputProtoBits localName
                            (makeGetter "HTMLInputElement" (localName + "$get") (fun thisBits _args ->
                                jsBoolBits (attrBool (nodeHandleOf thisBits) attrName)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLInputElement." + localName + "$set") (fun thisBits args ->
                                setOrRemoveAttr thisBits attrName (args.Length > 0 && isTruthyBits args[0])
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installInputIntAccessor localName attrName fallback =
                        defineAccessorWithSetter inputProtoBits localName
                            (makeGetter "HTMLInputElement" (localName + "$get") (fun thisBits _args ->
                                let text = attrString (nodeHandleOf thisBits) attrName ""
                                int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then fallback else tryParseIntDefault text fallback))))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLInputElement." + localName + "$set") (fun thisBits args ->
                                let value = argIntOrDefault args 0 fallback
                                setStringAttr thisBits attrName (string value)
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installInputStringAccessor "value" "value" ""
                    installInputStringAccessor "placeholder" "placeholder" ""
                    defineAccessorWithSetter inputProtoBits "type"
                        (makeGetter "HTMLInputElement" "type$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "type" "text")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLInputElement.type$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 "text"
                            setStringAttr thisBits "type" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installInputStringAccessor "name" "name" ""
                    installInputBoolAccessor "checked" "checked"
                    installInputBoolAccessor "disabled" "disabled"
                    installInputBoolAccessor "required" "required"
                    installInputBoolAccessor "readOnly" "readonly"
                    installInputBoolAccessor "multiple" "multiple"
                    installInputBoolAccessor "autofocus" "autofocus"
                    installInputIntAccessor "maxLength" "maxlength" -1
                    installInputIntAccessor "minLength" "minlength" -1
                    installInputStringAccessor "min" "min" ""
                    installInputStringAccessor "max" "max" ""
                    installInputStringAccessor "step" "step" ""
                    installInputStringAccessor "pattern" "pattern" ""
                    installInputIntAccessor "size" "size" 20
                    installInputStringAccessor "autocomplete" "autocomplete" ""
                    installInputStringAccessor "defaultValue" "value" ""
                    defineAccessor inputProtoBits "form" (makeGetter "HTMLInputElement" "form$get" (fun thisBits _args ->
                        findAncestorBitsByTag thisBits "form"))
                    let inputSelectionGetterBits =
                        makeGetter "HTMLInputElement" "selectionStart$get" (fun thisBits _args ->
                            int64 (Js.Value.Tagged.mkSmi (getCaretPosForHandle (nodeHandleOf thisBits))))
                    let inputSelectionSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLInputElement.selectionStart$set" (fun thisBits args ->
                            setCaretPosForHandle (nodeHandleOf thisBits) (argIntOrDefault args 0 0)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined)
                    defineAccessorWithSetter inputProtoBits "selectionStart" inputSelectionGetterBits inputSelectionSetterBits
                    defineAccessorWithSetter inputProtoBits "selectionEnd" inputSelectionGetterBits inputSelectionSetterBits
                    defineAccessor inputProtoBits "validity" (makeConstGetter "HTMLInputElement" "validity" validityStateBits)
                    defineAccessor inputProtoBits "validationMessage" (makeGetter "HTMLInputElement" "validationMessage$get" (fun _thisBits _args -> permanentStringBits ""))
                    defineAccessor inputProtoBits "labels" (makeGetter "HTMLInputElement" "labels$get" (fun thisBits _args -> labelsForControlBits thisBits))
                    defineAccessorWithSetter inputProtoBits "valueAsNumber"
                        (makeGetter "HTMLInputElement" "valueAsNumber$get" (fun thisBits _args ->
                            let value = attrString (nodeHandleOf thisBits) "value" ""
                            match Double.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                            | true, parsed -> int64 ((Js.Value.Tagged.ofDouble parsed).Bits)
                            | _ -> int64 ((Js.Value.Tagged.ofDouble Double.NaN).Bits)))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLInputElement.valueAsNumber$set" (fun thisBits args ->
                            let value =
                                if args.Length > 0 then stringBitsOrDefault args[0] ""
                                else ""
                            setStringAttr thisBits "value" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter inputProtoBits "valueAsDate"
                        (makeGetter "HTMLInputElement" "valueAsDate$get" (fun thisBits _args ->
                            let value = attrString (nodeHandleOf thisBits) "value" ""
                            if String.IsNullOrEmpty value then int64 Js.Value.Tagged.jsNull
                            else invokeGlobalFunction "Date" [| permanentStringBits value |]))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLInputElement.valueAsDate$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then normalizeBits args[0]
                                else int64 Js.Value.Tagged.jsNull
                            if nextBits = int64 Js.Value.Tagged.jsNull || nextBits = int64 Js.Value.Tagged.jsUndefined then
                                setStringAttr thisBits "value" ""
                            else
                                let isoBits = invokeMethodOn nextBits "toISOString" [||]
                                let iso = stringBitsOrDefault isoBits ""
                                let day =
                                    if String.IsNullOrEmpty iso then ""
                                    else
                                        let t = iso.IndexOf('T')
                                        if t > 0 then iso.Substring(0, t) else iso
                                setStringAttr thisBits "value" day
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installMethod "HTMLInputElement" inputProtoBits "select" (fun thisBits _args ->
                        let value = attrString (nodeHandleOf thisBits) "value" ""
                        setCaretPosForHandle (nodeHandleOf thisBits) value.Length
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLInputElement" inputProtoBits "setSelectionRange" (fun thisBits args ->
                        setCaretPosForHandle (nodeHandleOf thisBits) (argIntOrDefault args 0 0)
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLInputElement" inputProtoBits "checkValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLInputElement" inputProtoBits "reportValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLInputElement" inputProtoBits "setCustomValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsUndefined)
                let buttonProtoBits = ctorProtoBitsByName "HTMLButtonElement"
                if buttonProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && buttonProtoBits <> int64 Js.Value.Tagged.jsNull
                   && buttonProtoBits <> 0L then
                    let installButtonStringAccessor localName attrName fallback =
                        defineAccessorWithSetter buttonProtoBits localName
                            (makeGetter "HTMLButtonElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLButtonElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter buttonProtoBits "disabled"
                        (makeGetter "HTMLButtonElement" "disabled$get" (fun thisBits _args ->
                            jsBoolBits (attrBool (nodeHandleOf thisBits) "disabled")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLButtonElement.disabled$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "disabled" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installButtonStringAccessor "name" "name" ""
                    installButtonStringAccessor "value" "value" ""
                    defineAccessorWithSetter buttonProtoBits "type"
                        (makeGetter "HTMLButtonElement" "type$get" (fun thisBits _args ->
                            permanentStringBits ((attrString (nodeHandleOf thisBits) "type" "submit").ToLowerInvariant())))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLButtonElement.type$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "type" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor buttonProtoBits "form" (makeGetter "HTMLButtonElement" "form$get" (fun thisBits _args -> findAncestorBitsByTag thisBits "form"))
                    installButtonStringAccessor "formAction" "formaction" ""
                    installButtonStringAccessor "formMethod" "formmethod" ""
                    defineAccessor buttonProtoBits "validity" (makeConstGetter "HTMLButtonElement" "validity" validityStateBits)
                    defineAccessor buttonProtoBits "validationMessage" (makeGetter "HTMLButtonElement" "validationMessage$get" (fun _thisBits _args -> permanentStringBits ""))
                    defineAccessor buttonProtoBits "labels" (makeGetter "HTMLButtonElement" "labels$get" (fun thisBits _args -> labelsForControlBits thisBits))
                    installMethod "HTMLButtonElement" buttonProtoBits "checkValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLButtonElement" buttonProtoBits "reportValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                let formProtoBits = ctorProtoBitsByName "HTMLFormElement"
                if formProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && formProtoBits <> int64 Js.Value.Tagged.jsNull
                   && formProtoBits <> 0L then
                    let installFormStringAccessor localName attrName fallback =
                        defineAccessorWithSetter formProtoBits localName
                            (makeGetter "HTMLFormElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLFormElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installFormStringAccessor "action" "action" ""
                    defineAccessorWithSetter formProtoBits "method"
                        (makeGetter "HTMLFormElement" "method$get" (fun thisBits _args ->
                            permanentStringBits ((attrString (nodeHandleOf thisBits) "method" "get").ToLowerInvariant())))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLFormElement.method$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "method" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor formProtoBits "elements" (makeGetter "HTMLFormElement" "elements$get" (fun thisBits _args -> formElementsBits thisBits))
                    installFormStringAccessor "enctype" "enctype" "application/x-www-form-urlencoded"
                    defineAccessorWithSetter formProtoBits "encoding"
                        (makeGetter "HTMLFormElement" "encoding$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "enctype" "application/x-www-form-urlencoded")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLFormElement.encoding$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "enctype" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installFormStringAccessor "acceptCharset" "accept-charset" ""
                    installFormStringAccessor "autocomplete" "autocomplete" "on"
                    defineAccessorWithSetter formProtoBits "noValidate"
                        (makeGetter "HTMLFormElement" "noValidate$get" (fun thisBits _args ->
                            jsBoolBits (attrBool (nodeHandleOf thisBits) "novalidate")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLFormElement.noValidate$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "novalidate" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installFormStringAccessor "target" "target" ""
                    installFormStringAccessor "name" "name" ""
                    defineAccessor formProtoBits "length" (makeGetter "HTMLFormElement" "length$get" (fun thisBits _args ->
                        int64 (Js.Value.Tagged.mkSmi (getArrayLengthBits (formElementsBits thisBits)))))
                    installMethod "HTMLFormElement" formProtoBits "submit" (fun thisBits _args ->
                        let handle = nodeHandleOf thisBits
                        if handle > 0 then
                            match handles.TryGetNode(handle) with
                            | Some formNode ->
                                match formSubmitCallback with
                                | Some cb -> cb formNode
                                | None -> ()
                            | None -> ()
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLFormElement" formProtoBits "reset" (fun thisBits _args ->
                        if dispatchSimpleEvent thisBits "reset" true true then
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                match handles.TryGetNode(handle) with
                                | Some formNode ->
                                    match formResetCallback with
                                    | Some cb -> cb formNode
                                    | None -> ()
                                | None -> ()
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLFormElement" formProtoBits "requestSubmit" (fun thisBits _args ->
                        if dispatchSimpleEvent thisBits "submit" true true then
                            ignore (invokeMethodOn thisBits "submit" [||])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLFormElement" formProtoBits "checkValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLFormElement" formProtoBits "reportValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                let selectProtoBits = ctorProtoBitsByName "HTMLSelectElement"
                if selectProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && selectProtoBits <> int64 Js.Value.Tagged.jsNull
                   && selectProtoBits <> 0L then
                    defineAccessorWithSetter selectProtoBits "value"
                        (makeGetter "HTMLSelectElement" "value$get" (fun thisBits _args ->
                            permanentStringBits (selectedValueForOptions (optionsBitsForSelect thisBits))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.value$set" (fun thisBits args ->
                            let nextValue = argStringOrDefault args 0 ""
                            let optionsBits = optionsBitsForSelect thisBits
                            let len = getArrayLengthBits optionsBits
                            let mutable i = 0
                            while i < len do
                                let optionBits = arrayItemBits optionsBits i
                                let optionHandle = nodeHandleOf optionBits
                                let optionValue = getAttributeByHandle optionHandle "value" |> Option.defaultValue (if optionHandle > 0 then getTextContentByHandle optionHandle else "")
                                setOptionSelected optionBits (optionValue = nextValue)
                                i <- i + 1
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter selectProtoBits "selectedIndex"
                        (makeGetter "HTMLSelectElement" "selectedIndex$get" (fun thisBits _args ->
                            int64 (Js.Value.Tagged.mkSmi (selectedIndexForOptions (optionsBitsForSelect thisBits)))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.selectedIndex$set" (fun thisBits args ->
                            let idx = argIntOrDefault args 0 -1
                            let optionsBits = optionsBitsForSelect thisBits
                            let len = getArrayLengthBits optionsBits
                            let mutable i = 0
                            while i < len do
                                setOptionSelected (arrayItemBits optionsBits i) (i = idx)
                                i <- i + 1
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor selectProtoBits "options" (makeGetter "HTMLSelectElement" "options$get" (fun thisBits _args -> optionsBitsForSelect thisBits))
                    defineAccessorWithSetter selectProtoBits "disabled"
                        (makeGetter "HTMLSelectElement" "disabled$get" (fun thisBits _args -> jsBoolBits (attrBool (nodeHandleOf thisBits) "disabled")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.disabled$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "disabled" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter selectProtoBits "name"
                        (makeGetter "HTMLSelectElement" "name$get" (fun thisBits _args -> permanentStringBits (attrString (nodeHandleOf thisBits) "name" "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.name$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "name" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter selectProtoBits "multiple"
                        (makeGetter "HTMLSelectElement" "multiple$get" (fun thisBits _args -> jsBoolBits (attrBool (nodeHandleOf thisBits) "multiple")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.multiple$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "multiple" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor selectProtoBits "length" (makeGetter "HTMLSelectElement" "length$get" (fun thisBits _args ->
                        int64 (Js.Value.Tagged.mkSmi (getArrayLengthBits (optionsBitsForSelect thisBits)))))
                    defineAccessor selectProtoBits "type" (makeGetter "HTMLSelectElement" "type$get" (fun thisBits _args ->
                        permanentStringBits (if attrBool (nodeHandleOf thisBits) "multiple" then "select-multiple" else "select-one")))
                    defineAccessor selectProtoBits "selectedOptions" (makeGetter "HTMLSelectElement" "selectedOptions$get" (fun thisBits _args ->
                        let optionsBits = optionsBitsForSelect thisBits
                        let resultBits = createArrayBits ()
                        let len = getArrayLengthBits optionsBits
                        let mutable i = 0
                        while i < len do
                            let optionBits = arrayItemBits optionsBits i
                            if attrBool (nodeHandleOf optionBits) "selected" then arrayPushBits resultBits optionBits
                            i <- i + 1
                        resultBits))
                    defineAccessorWithSetter selectProtoBits "required"
                        (makeGetter "HTMLSelectElement" "required$get" (fun thisBits _args -> jsBoolBits (attrBool (nodeHandleOf thisBits) "required")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLSelectElement.required$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "required" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor selectProtoBits "validity" (makeConstGetter "HTMLSelectElement" "validity" validityStateBits)
                    defineAccessor selectProtoBits "validationMessage" (makeGetter "HTMLSelectElement" "validationMessage$get" (fun _thisBits _args -> permanentStringBits ""))
                    defineAccessor selectProtoBits "labels" (makeGetter "HTMLSelectElement" "labels$get" (fun thisBits _args -> labelsForControlBits thisBits))
                    installMethod "HTMLSelectElement" selectProtoBits "add" (fun thisBits args ->
                        let elementBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                        let beforeBits = if args.Length > 1 then normalizeBits args[1] else int64 Js.Value.Tagged.jsNull
                        if beforeBits <> int64 Js.Value.Tagged.jsNull && beforeBits <> int64 Js.Value.Tagged.jsUndefined then
                            ignore (invokeMethodOn thisBits "insertBefore" [| elementBits; beforeBits |])
                        else
                            ignore (invokeMethodOn thisBits "appendChild" [| elementBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLSelectElement" selectProtoBits "remove" (fun thisBits args ->
                        let idx = argIntOrDefault args 0 -1
                        let optionsBits = optionsBitsForSelect thisBits
                        let len = getArrayLengthBits optionsBits
                        if idx >= 0 && idx < len then
                            ignore (invokeMethodOn thisBits "removeChild" [| arrayItemBits optionsBits idx |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLSelectElement" selectProtoBits "item" (fun thisBits args ->
                        let idx = argIntOrDefault args 0 -1
                        let optionsBits = optionsBitsForSelect thisBits
                        let len = getArrayLengthBits optionsBits
                        if idx >= 0 && idx < len then arrayItemBits optionsBits idx
                        else int64 Js.Value.Tagged.jsNull)
                    installMethod "HTMLSelectElement" selectProtoBits "checkValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLSelectElement" selectProtoBits "reportValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                let optionProtoBits = ctorProtoBitsByName "HTMLOptionElement"
                if optionProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && optionProtoBits <> int64 Js.Value.Tagged.jsNull
                   && optionProtoBits <> 0L then
                    defineAccessorWithSetter optionProtoBits "value"
                        (makeGetter "HTMLOptionElement" "value$get" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (getAttributeByHandle handle "value" |> Option.defaultValue (if handle > 0 then getTextContentByHandle handle else ""))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.value$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "value" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter optionProtoBits "selected"
                        (makeGetter "HTMLOptionElement" "selected$get" (fun thisBits _args ->
                            jsBoolBits (attrBool (nodeHandleOf thisBits) "selected")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.selected$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "selected" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter optionProtoBits "text"
                        (makeGetter "HTMLOptionElement" "text$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.text$set" (fun thisBits args ->
                            setTextContentBits thisBits (argStringOrDefault args 0 "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter optionProtoBits "label"
                        (makeGetter "HTMLOptionElement" "label$get" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (getAttributeByHandle handle "label" |> Option.defaultValue (if handle > 0 then getTextContentByHandle handle else ""))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.label$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "label" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor optionProtoBits "index" (makeGetter "HTMLOptionElement" "index$get" (fun thisBits _args ->
                        let parentBits =
                            Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode"
                            |> normalizeBits
                        if parentBits = int64 Js.Value.Tagged.jsNull || parentBits = int64 Js.Value.Tagged.jsUndefined then
                            int64 (Js.Value.Tagged.mkSmi 0)
                        else
                            let optionsBits = nodeHandleOf parentBits |> fun h -> wrappedQueryByTagArray h "option"
                            let len = getArrayLengthBits optionsBits
                            let mutable found = 0
                            let mutable i = 0
                            while i < len do
                                if arrayItemBits optionsBits i = thisBits then found <- i
                                i <- i + 1
                            int64 (Js.Value.Tagged.mkSmi found)))
                    defineAccessorWithSetter optionProtoBits "disabled"
                        (makeGetter "HTMLOptionElement" "disabled$get" (fun thisBits _args -> jsBoolBits (attrBool (nodeHandleOf thisBits) "disabled")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.disabled$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "disabled" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter optionProtoBits "defaultSelected"
                        (makeGetter "HTMLOptionElement" "defaultSelected$get" (fun thisBits _args -> jsBoolBits (attrBool (nodeHandleOf thisBits) "selected")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOptionElement.defaultSelected$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "selected" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor optionProtoBits "form" (makeGetter "HTMLOptionElement" "form$get" (fun thisBits _args -> findAncestorBitsByTag thisBits "form"))
                let textAreaProtoBits = ctorProtoBitsByName "HTMLTextAreaElement"
                if textAreaProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && textAreaProtoBits <> int64 Js.Value.Tagged.jsNull
                   && textAreaProtoBits <> 0L then
                    defineAccessorWithSetter textAreaProtoBits "value"
                        (makeGetter "HTMLTextAreaElement" "value$get" (fun thisBits _args ->
                            let handle = nodeHandleOf thisBits
                            permanentStringBits (getAttributeByHandle handle "value" |> Option.defaultValue (if handle > 0 then getTextContentByHandle handle else ""))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLTextAreaElement.value$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "value" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installTextAreaStringAccessor localName attrName fallback =
                        defineAccessorWithSetter textAreaProtoBits localName
                            (makeGetter "HTMLTextAreaElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTextAreaElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installTextAreaBoolAccessor localName attrName =
                        defineAccessorWithSetter textAreaProtoBits localName
                            (makeGetter "HTMLTextAreaElement" (localName + "$get") (fun thisBits _args ->
                                jsBoolBits (attrBool (nodeHandleOf thisBits) attrName)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTextAreaElement." + localName + "$set") (fun thisBits args ->
                                setOrRemoveAttr thisBits attrName (args.Length > 0 && isTruthyBits args[0])
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installTextAreaIntAccessor localName attrName fallback =
                        defineAccessorWithSetter textAreaProtoBits localName
                            (makeGetter "HTMLTextAreaElement" (localName + "$get") (fun thisBits _args ->
                                let text = attrString (nodeHandleOf thisBits) attrName ""
                                int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then fallback else tryParseIntDefault text fallback))))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTextAreaElement." + localName + "$set") (fun thisBits args ->
                                let value = argIntOrDefault args 0 fallback
                                setStringAttr thisBits attrName (string value)
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installTextAreaStringAccessor "placeholder" "placeholder" ""
                    installTextAreaIntAccessor "rows" "rows" 2
                    installTextAreaIntAccessor "cols" "cols" 20
                    installTextAreaBoolAccessor "disabled" "disabled"
                    installTextAreaStringAccessor "name" "name" ""
                    installTextAreaBoolAccessor "readOnly" "readonly"
                    installTextAreaBoolAccessor "required" "required"
                    installTextAreaIntAccessor "maxLength" "maxlength" -1
                    defineAccessorWithSetter textAreaProtoBits "defaultValue"
                        (makeGetter "HTMLTextAreaElement" "defaultValue$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLTextAreaElement.defaultValue$set" (fun thisBits args ->
                            setTextContentBits thisBits (argStringOrDefault args 0 "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installTextAreaStringAccessor "wrap" "wrap" "soft"
                    defineAccessor textAreaProtoBits "form" (makeGetter "HTMLTextAreaElement" "form$get" (fun thisBits _args -> findAncestorBitsByTag thisBits "form"))
                    let textAreaSelectionGetterBits =
                        makeGetter "HTMLTextAreaElement" "selectionStart$get" (fun thisBits _args ->
                            int64 (Js.Value.Tagged.mkSmi (getCaretPosForHandle (nodeHandleOf thisBits))))
                    let textAreaSelectionSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLTextAreaElement.selectionStart$set" (fun thisBits args ->
                            setCaretPosForHandle (nodeHandleOf thisBits) (argIntOrDefault args 0 0)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined)
                    defineAccessorWithSetter textAreaProtoBits "selectionStart" textAreaSelectionGetterBits textAreaSelectionSetterBits
                    defineAccessorWithSetter textAreaProtoBits "selectionEnd" textAreaSelectionGetterBits textAreaSelectionSetterBits
                    defineAccessor textAreaProtoBits "validity" (makeConstGetter "HTMLTextAreaElement" "validity" validityStateBits)
                    defineAccessor textAreaProtoBits "validationMessage" (makeGetter "HTMLTextAreaElement" "validationMessage$get" (fun _thisBits _args -> permanentStringBits ""))
                    defineAccessor textAreaProtoBits "labels" (makeGetter "HTMLTextAreaElement" "labels$get" (fun thisBits _args -> labelsForControlBits thisBits))
                    installMethod "HTMLTextAreaElement" textAreaProtoBits "select" (fun thisBits _args ->
                        let value =
                            let handle = nodeHandleOf thisBits
                            getAttributeByHandle handle "value" |> Option.defaultValue (if handle > 0 then getTextContentByHandle handle else "")
                        setCaretPosForHandle (nodeHandleOf thisBits) value.Length
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLTextAreaElement" textAreaProtoBits "setSelectionRange" (fun thisBits args ->
                        setCaretPosForHandle (nodeHandleOf thisBits) (argIntOrDefault args 0 0)
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLTextAreaElement" textAreaProtoBits "checkValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                    installMethod "HTMLTextAreaElement" textAreaProtoBits "reportValidity" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue)
                let labelProtoBits = ctorProtoBitsByName "HTMLLabelElement"
                if labelProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && labelProtoBits <> int64 Js.Value.Tagged.jsNull
                   && labelProtoBits <> 0L then
                    defineAccessorWithSetter labelProtoBits "htmlFor"
                        (makeGetter "HTMLLabelElement" "htmlFor$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "for" "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLLabelElement.htmlFor$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "for" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor labelProtoBits "control" (makeGetter "HTMLLabelElement" "control$get" (fun thisBits _args ->
                        let forId = attrString (nodeHandleOf thisBits) "for" ""
                        if String.IsNullOrEmpty forId then int64 Js.Value.Tagged.jsNull
                        else wrappedGetElementById forId))
                let tableProtoBits = ctorProtoBitsByName "HTMLTableElement"
                if tableProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && tableProtoBits <> int64 Js.Value.Tagged.jsNull
                   && tableProtoBits <> 0L then
                    let tableFirstMatchBits thisBits tagName =
                        let matchesBits = nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h tagName
                        if getArrayLengthBits matchesBits > 0 then arrayItemBits matchesBits 0
                        else int64 Js.Value.Tagged.jsNull
                    defineAccessor tableProtoBits "rows"
                        (makeGetter "HTMLTableElement" "rows$get" (fun thisBits _args ->
                            nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "tr"))
                    defineAccessor tableProtoBits "tBodies"
                        (makeGetter "HTMLTableElement" "tBodies$get" (fun thisBits _args ->
                            nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "tbody"))
                    let installTableReadOnlyAccessor localName tagName =
                        defineAccessorWithSetter tableProtoBits localName
                            (makeGetter "HTMLTableElement" (localName + "$get") (fun thisBits _args ->
                                tableFirstMatchBits thisBits tagName))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTableElement." + localName + "$set") (fun _thisBits args ->
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installTableReadOnlyAccessor "tHead" "thead"
                    installTableReadOnlyAccessor "tFoot" "tfoot"
                    installTableReadOnlyAccessor "caption" "caption"
                    installMethod "HTMLTableElement" tableProtoBits "createTHead" (fun thisBits _args ->
                        let existing = tableFirstMatchBits thisBits "thead"
                        if existing <> int64 Js.Value.Tagged.jsNull then existing
                        else
                            let theadBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "thead" |]
                            let firstBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "firstChild" |> normalizeBits
                            if firstBits <> int64 Js.Value.Tagged.jsNull && firstBits <> int64 Js.Value.Tagged.jsUndefined then
                                ignore (invokeMethodOn thisBits "insertBefore" [| theadBits; firstBits |])
                            else
                                ignore (invokeMethodOn thisBits "appendChild" [| theadBits |])
                            theadBits)
                    installMethod "HTMLTableElement" tableProtoBits "createTBody" (fun thisBits _args ->
                        let tbodyBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "tbody" |]
                        ignore (invokeMethodOn thisBits "appendChild" [| tbodyBits |])
                        tbodyBits)
                    installMethod "HTMLTableElement" tableProtoBits "createTFoot" (fun thisBits _args ->
                        let existing = tableFirstMatchBits thisBits "tfoot"
                        if existing <> int64 Js.Value.Tagged.jsNull then existing
                        else
                            let tfootBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "tfoot" |]
                            ignore (invokeMethodOn thisBits "appendChild" [| tfootBits |])
                            tfootBits)
                    installMethod "HTMLTableElement" tableProtoBits "createCaption" (fun thisBits _args ->
                        let existing = tableFirstMatchBits thisBits "caption"
                        if existing <> int64 Js.Value.Tagged.jsNull then existing
                        else
                            let captionBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "caption" |]
                            let firstBits = Js.Runtime.NetRuntime.getNamedProperty thisBits "firstChild" |> normalizeBits
                            if firstBits <> int64 Js.Value.Tagged.jsNull && firstBits <> int64 Js.Value.Tagged.jsUndefined then
                                ignore (invokeMethodOn thisBits "insertBefore" [| captionBits; firstBits |])
                            else
                                ignore (invokeMethodOn thisBits "appendChild" [| captionBits |])
                            captionBits)
                    installMethod "HTMLTableElement" tableProtoBits "insertRow" (fun thisBits args ->
                        let index =
                            if args.Length > 0 && normalizeBits args[0] <> int64 Js.Value.Tagged.jsUndefined then argIntOrDefault args 0 -1
                            else -1
                        let rowBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "tr" |]
                        let rowsBits = nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "tr"
                        let rowsLen = getArrayLengthBits rowsBits
                        if index < 0 || index >= rowsLen then
                            let mutable tbodyBits = tableFirstMatchBits thisBits "tbody"
                            if tbodyBits = int64 Js.Value.Tagged.jsNull then
                                tbodyBits <- invokeGlobalFunction "document.createElement" [| permanentStringBits "tbody" |]
                                ignore (invokeMethodOn thisBits "appendChild" [| tbodyBits |])
                            ignore (invokeMethodOn tbodyBits "appendChild" [| rowBits |])
                        else
                            let refBits = arrayItemBits rowsBits index
                            let parentBits = Js.Runtime.NetRuntime.getNamedProperty refBits "parentNode" |> normalizeBits
                            if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                                ignore (invokeMethodOn parentBits "insertBefore" [| rowBits; refBits |])
                            else
                                ignore (invokeMethodOn thisBits "appendChild" [| rowBits |])
                        rowBits)
                    installMethod "HTMLTableElement" tableProtoBits "deleteRow" (fun thisBits args ->
                        let index = argIntOrDefault args 0 -1
                        let rowsBits = nodeHandleOf thisBits |> fun h -> wrappedQueryByTagArray h "tr"
                        let rowsLen = getArrayLengthBits rowsBits
                        if index >= 0 && index < rowsLen then
                            let rowBits = arrayItemBits rowsBits index
                            let parentBits = Js.Runtime.NetRuntime.getNamedProperty rowBits "parentNode" |> normalizeBits
                            if parentBits <> int64 Js.Value.Tagged.jsNull && parentBits <> int64 Js.Value.Tagged.jsUndefined then
                                ignore (invokeMethodOn parentBits "removeChild" [| rowBits |])
                        int64 Js.Value.Tagged.jsUndefined)
                    let installTableDeleteMethod methodName tagName =
                        installMethod "HTMLTableElement" tableProtoBits methodName (fun thisBits _args ->
                            let matchBits = tableFirstMatchBits thisBits tagName
                            if matchBits <> int64 Js.Value.Tagged.jsNull then
                                ignore (invokeMethodOn thisBits "removeChild" [| matchBits |])
                            int64 Js.Value.Tagged.jsUndefined)
                    installTableDeleteMethod "deleteCaption" "caption"
                    installTableDeleteMethod "deleteTHead" "thead"
                    installTableDeleteMethod "deleteTFoot" "tfoot"
                let tableRowProtoBits = ctorProtoBitsByName "HTMLTableRowElement"
                if tableRowProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && tableRowProtoBits <> int64 Js.Value.Tagged.jsNull
                   && tableRowProtoBits <> 0L then
                    let rowCellsBits thisBits =
                        let resultBits = createArrayBits ()
                        let mutable childHandle = firstChildHandle (nodeHandleOf thisBits)
                        while childHandle > 0 do
                            let tag = elementTagLower childHandle
                            if tag = "td" || tag = "th" then
                                arrayPushBits resultBits (wrapMaybeElementHandle childHandle)
                            childHandle <- nextSiblingHandle childHandle
                        resultBits
                    let rowIndexIn rootBits rowBits =
                        let rowsBits = wrappedQueryByTagArray (nodeHandleOf rootBits) "tr"
                        let len = getArrayLengthBits rowsBits
                        let mutable found = -1
                        let mutable i = 0
                        while i < len && found < 0 do
                            if arrayItemBits rowsBits i = rowBits then found <- i
                            i <- i + 1
                        found
                    defineAccessor tableRowProtoBits "cells"
                        (makeGetter "HTMLTableRowElement" "cells$get" (fun thisBits _args -> rowCellsBits thisBits))
                    defineAccessor tableRowProtoBits "rowIndex"
                        (makeGetter "HTMLTableRowElement" "rowIndex$get" (fun thisBits _args ->
                            let parentBits =
                                Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode"
                                |> normalizeBits
                            if parentBits = int64 Js.Value.Tagged.jsNull || parentBits = int64 Js.Value.Tagged.jsUndefined then
                                int64 (Js.Value.Tagged.mkSmi -1)
                            else
                                let tableBits =
                                    let parentTag = elementTagLower (nodeHandleOf parentBits)
                                    if parentTag = "thead" || parentTag = "tbody" || parentTag = "tfoot" then
                                        Js.Runtime.NetRuntime.getNamedProperty parentBits "parentNode" |> normalizeBits
                                    else parentBits
                                if tableBits = int64 Js.Value.Tagged.jsNull || tableBits = int64 Js.Value.Tagged.jsUndefined then
                                    int64 (Js.Value.Tagged.mkSmi -1)
                                else int64 (Js.Value.Tagged.mkSmi (rowIndexIn tableBits thisBits))))
                    defineAccessor tableRowProtoBits "sectionRowIndex"
                        (makeGetter "HTMLTableRowElement" "sectionRowIndex$get" (fun thisBits _args ->
                            let sectionBits =
                                Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode"
                                |> normalizeBits
                            if sectionBits = int64 Js.Value.Tagged.jsNull || sectionBits = int64 Js.Value.Tagged.jsUndefined then
                                int64 (Js.Value.Tagged.mkSmi -1)
                            else int64 (Js.Value.Tagged.mkSmi (rowIndexIn sectionBits thisBits))))
                    installMethod "HTMLTableRowElement" tableRowProtoBits "insertCell" (fun thisBits args ->
                        let index =
                            if args.Length > 0 && normalizeBits args[0] <> int64 Js.Value.Tagged.jsUndefined then argIntOrDefault args 0 -1
                            else -1
                        let cellBits = invokeGlobalFunction "document.createElement" [| permanentStringBits "td" |]
                        let cellsBits = rowCellsBits thisBits
                        let len = getArrayLengthBits cellsBits
                        if index < 0 || index >= len then
                            ignore (invokeMethodOn thisBits "appendChild" [| cellBits |])
                        else
                            ignore (invokeMethodOn thisBits "insertBefore" [| cellBits; arrayItemBits cellsBits index |])
                        cellBits)
                    installMethod "HTMLTableRowElement" tableRowProtoBits "deleteCell" (fun thisBits args ->
                        let index = argIntOrDefault args 0 -1
                        let cellsBits = rowCellsBits thisBits
                        let len = getArrayLengthBits cellsBits
                        if index >= 0 && index < len then
                            ignore (invokeMethodOn thisBits "removeChild" [| arrayItemBits cellsBits index |])
                        int64 Js.Value.Tagged.jsUndefined)
                let tableCellProtoBits = ctorProtoBitsByName "HTMLTableCellElement"
                if tableCellProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && tableCellProtoBits <> int64 Js.Value.Tagged.jsNull
                   && tableCellProtoBits <> 0L then
                    let rowCellsBitsForCell rowBits =
                        let resultBits = createArrayBits ()
                        let mutable childHandle = firstChildHandle (nodeHandleOf rowBits)
                        while childHandle > 0 do
                            let tag = elementTagLower childHandle
                            if tag = "td" || tag = "th" then
                                arrayPushBits resultBits (wrapMaybeElementHandle childHandle)
                            childHandle <- nextSiblingHandle childHandle
                        resultBits
                    let installTableCellIntAccessor localName attrName fallback =
                        defineAccessorWithSetter tableCellProtoBits localName
                            (makeGetter "HTMLTableCellElement" (localName + "$get") (fun thisBits _args ->
                                let text = attrString (nodeHandleOf thisBits) attrName ""
                                int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then fallback else tryParseIntDefault text fallback))))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTableCellElement." + localName + "$set") (fun thisBits args ->
                                let value = argIntOrDefault args 0 fallback
                                setStringAttr thisBits attrName (string value)
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installTableCellStringAccessor localName attrName =
                        defineAccessorWithSetter tableCellProtoBits localName
                            (makeGetter "HTMLTableCellElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName "")))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTableCellElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 ""
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installTableCellIntAccessor "colSpan" "colspan" 1
                    installTableCellIntAccessor "rowSpan" "rowspan" 1
                    defineAccessor tableCellProtoBits "cellIndex"
                        (makeGetter "HTMLTableCellElement" "cellIndex$get" (fun thisBits _args ->
                            let rowBits =
                                Js.Runtime.NetRuntime.getNamedProperty thisBits "parentNode"
                                |> normalizeBits
                            if rowBits = int64 Js.Value.Tagged.jsNull || rowBits = int64 Js.Value.Tagged.jsUndefined then
                                int64 (Js.Value.Tagged.mkSmi -1)
                            else
                                let cellsBits = rowCellsBitsForCell rowBits
                                let len = getArrayLengthBits cellsBits
                                let mutable found = -1
                                let mutable i = 0
                                while i < len && found < 0 do
                                    if arrayItemBits cellsBits i = thisBits then found <- i
                                    i <- i + 1
                                int64 (Js.Value.Tagged.mkSmi found)))
                    installTableCellStringAccessor "headers" "headers"
                    installTableCellStringAccessor "scope" "scope"
                let oListProtoBits = ctorProtoBitsByName "HTMLOListElement"
                if oListProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && oListProtoBits <> int64 Js.Value.Tagged.jsNull
                   && oListProtoBits <> 0L then
                    defineAccessorWithSetter oListProtoBits "start"
                        (makeGetter "HTMLOListElement" "start$get" (fun thisBits _args ->
                            let text = attrString (nodeHandleOf thisBits) "start" ""
                            int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then 1 else tryParseIntDefault text 1))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOListElement.start$set" (fun thisBits args ->
                            let value = argIntOrDefault args 0 1
                            setStringAttr thisBits "start" (string value)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter oListProtoBits "reversed"
                        (makeGetter "HTMLOListElement" "reversed$get" (fun thisBits _args ->
                            jsBoolBits (attrBool (nodeHandleOf thisBits) "reversed")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLOListElement.reversed$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "reversed" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let liProtoBits = ctorProtoBitsByName "HTMLLIElement"
                if liProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && liProtoBits <> int64 Js.Value.Tagged.jsNull
                   && liProtoBits <> 0L then
                    defineAccessorWithSetter liProtoBits "value"
                        (makeGetter "HTMLLIElement" "value$get" (fun thisBits _args ->
                            let text = attrString (nodeHandleOf thisBits) "value" ""
                            int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then 0 else tryParseIntDefault text 0))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLLIElement.value$set" (fun thisBits args ->
                            let value = argIntOrDefault args 0 0
                            setStringAttr thisBits "value" (string value)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let quoteProtoBits = ctorProtoBitsByName "HTMLQuoteElement"
                if quoteProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && quoteProtoBits <> int64 Js.Value.Tagged.jsNull
                   && quoteProtoBits <> 0L then
                    defineAccessorWithSetter quoteProtoBits "cite"
                        (makeGetter "HTMLQuoteElement" "cite$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "cite" "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLQuoteElement.cite$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "cite" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let canvasProtoBits = ctorProtoBitsByName "HTMLCanvasElement"
                if canvasProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && canvasProtoBits <> int64 Js.Value.Tagged.jsNull
                   && canvasProtoBits <> 0L then
                    installMethod "HTMLCanvasElement" canvasProtoBits "getContext" (fun thisBits args ->
                        let kind =
                            if args.Length > 0 then Js.Runtime.NetRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 args[0]))
                            else ""
                        if kind = "2d" then
                            let hiddenBits = ensureHiddenObjectBitsLocal thisBits
                            let existing =
                                Js.Runtime.NetRuntime.getNamedProperty hiddenBits "canvasCtx"
                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                            if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> int64 Js.Value.Tagged.jsNull && existing <> 0L then existing
                            else
                                let ctxBits =
                                    match currentHandleTable with
                                    | Some handles -> createCanvasContextForHandle jit handles (nodeHandleOf thisBits)
                                    | None -> int64 Js.Value.Tagged.jsNull
                                ignore (Js.Runtime.NetRuntime.setNamedPropertySafe hiddenBits "canvasCtx" ctxBits)
                                ctxBits
                        else int64 Js.Value.Tagged.jsNull)
                    installMethod "HTMLCanvasElement" canvasProtoBits "toDataURL" (fun _thisBits _args ->
                        permanentStringBits "data:,")
                    installMethod "HTMLCanvasElement" canvasProtoBits "toBlob" (fun _thisBits args ->
                        if args.Length > 0 && normalizeBits args[0] <> int64 Js.Value.Tagged.jsUndefined && normalizeBits args[0] <> int64 Js.Value.Tagged.jsNull then
                            ignore (Js.Runtime.ObjectDef.invokeMethod jit args[0] (int64 Js.Value.Tagged.jsUndefined) [| int64 Js.Value.Tagged.jsNull |])
                        int64 Js.Value.Tagged.jsUndefined)
                    defineAccessorWithSetter canvasProtoBits "width"
                        (makeGetter "HTMLCanvasElement" "width$get" (fun thisBits _args ->
                            let text = attrString (nodeHandleOf thisBits) "width" ""
                            int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then 300 else tryParseIntDefault text 300))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLCanvasElement.width$set" (fun thisBits args ->
                            let value = argIntOrDefault args 0 300
                            setStringAttr thisBits "width" (string value)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessorWithSetter canvasProtoBits "height"
                        (makeGetter "HTMLCanvasElement" "height$get" (fun thisBits _args ->
                            let text = attrString (nodeHandleOf thisBits) "height" ""
                            int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then 150 else tryParseIntDefault text 150))))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLCanvasElement.height$set" (fun thisBits args ->
                            let value = argIntOrDefault args 0 150
                            setStringAttr thisBits "height" (string value)
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let imageProtoBits = ctorProtoBitsByName "HTMLImageElement"
                if imageProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && imageProtoBits <> int64 Js.Value.Tagged.jsNull
                   && imageProtoBits <> 0L then
                    let installImageStringAccessor localName attrName fallback =
                        defineAccessorWithSetter imageProtoBits localName
                            (makeGetter "HTMLImageElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLImageElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installImageIntAccessor localName attrName fallback =
                        defineAccessorWithSetter imageProtoBits localName
                            (makeGetter "HTMLImageElement" (localName + "$get") (fun thisBits _args ->
                                let text = attrString (nodeHandleOf thisBits) attrName ""
                                int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then fallback else tryParseIntDefault text fallback))))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLImageElement." + localName + "$set") (fun thisBits args ->
                                let value = argIntOrDefault args 0 fallback
                                setStringAttr thisBits attrName (string value)
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installImageStringAccessor "src" "src" ""
                    installImageStringAccessor "alt" "alt" ""
                    installImageIntAccessor "width" "width" 0
                    installImageIntAccessor "height" "height" 0
                    defineAccessor imageProtoBits "naturalWidth" (makeGetter "HTMLImageElement" "naturalWidth$get" (fun _thisBits _args -> int64 (Js.Value.Tagged.mkSmi 0)))
                    defineAccessor imageProtoBits "naturalHeight" (makeGetter "HTMLImageElement" "naturalHeight$get" (fun _thisBits _args -> int64 (Js.Value.Tagged.mkSmi 0)))
                    defineAccessor imageProtoBits "complete" (makeGetter "HTMLImageElement" "complete$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsTrue))
                    defineAccessorWithSetter imageProtoBits "crossOrigin"
                        (makeGetter "HTMLImageElement" "crossOrigin$get" (fun thisBits _args ->
                            match getAttributeByHandle (nodeHandleOf thisBits) "crossorigin" with
                            | Some value -> permanentStringBits value
                            | None -> int64 Js.Value.Tagged.jsNull))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLImageElement.crossOrigin$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then normalizeBits args[0] else int64 Js.Value.Tagged.jsNull
                            if nextBits = int64 Js.Value.Tagged.jsNull || nextBits = int64 Js.Value.Tagged.jsUndefined then
                                setOrRemoveAttr thisBits "crossorigin" false
                            else
                                setStringAttr thisBits "crossorigin" (stringBitsOrDefault nextBits "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installImageStringAccessor "loading" "loading" ""
                    installImageStringAccessor "decoding" "decoding" "auto"
                    defineAccessor imageProtoBits "currentSrc" (makeGetter "HTMLImageElement" "currentSrc$get" (fun thisBits _args ->
                        permanentStringBits (attrString (nodeHandleOf thisBits) "src" "")))
                    installImageStringAccessor "srcset" "srcset" ""
                    installImageStringAccessor "sizes" "sizes" ""
                    installImageStringAccessor "useMap" "usemap" ""
                    defineAccessorWithSetter imageProtoBits "isMap"
                        (makeGetter "HTMLImageElement" "isMap$get" (fun thisBits _args ->
                            jsBoolBits (attrBool (nodeHandleOf thisBits) "ismap")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLImageElement.isMap$set" (fun thisBits args ->
                            setOrRemoveAttr thisBits "ismap" (args.Length > 0 && isTruthyBits args[0])
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installMethod "HTMLImageElement" imageProtoBits "decode" (fun _thisBits _args -> int64 Js.Value.Tagged.jsUndefined)
                let mediaProtoBits = ctorProtoBitsByName "HTMLMediaElement"
                if mediaProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && mediaProtoBits <> int64 Js.Value.Tagged.jsNull
                   && mediaProtoBits <> 0L then
                    let mediaHostBits =
                        Js.Runtime.NetRuntime.getGlobalProperty "bridgeMediaHost"
                        |> normalizeBits
                    let invokeMediaHost methodName args =
                        if mediaHostBits = int64 Js.Value.Tagged.jsUndefined || mediaHostBits = int64 Js.Value.Tagged.jsNull || mediaHostBits = 0L then
                            int64 Js.Value.Tagged.jsUndefined
                        else
                            invokeMethodOn mediaHostBits methodName args
                    let promiseResolveBits valueBits =
                        let promiseBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise" |> normalizeBits
                        if promiseBits = int64 Js.Value.Tagged.jsUndefined || promiseBits = int64 Js.Value.Tagged.jsNull || promiseBits = 0L then
                            int64 Js.Value.Tagged.jsUndefined
                        else
                            let resolveBits = Js.Runtime.NetRuntime.getNamedProperty promiseBits "resolve" |> normalizeBits
                            if resolveBits = int64 Js.Value.Tagged.jsUndefined || resolveBits = int64 Js.Value.Tagged.jsNull || resolveBits = 0L then
                                int64 Js.Value.Tagged.jsUndefined
                            else
                                Js.Runtime.ObjectDef.invokeMethod jit resolveBits promiseBits [| valueBits |] |> normalizeBits
                    let mediaSrcSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLMediaElement.src$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined
                            let s =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then ignore (setAttributeByHandle handle "src" s)
                            if s.StartsWith("blob:") then
                                let urlObjBits =
                                    let bits = Js.Runtime.NetRuntime.getGlobalProperty "URL" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if bits <> int64 Js.Value.Tagged.jsUndefined && bits <> int64 Js.Value.Tagged.jsNull && bits <> 0L then bits
                                    else
                                        let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        Js.Runtime.NetRuntime.getNamedProperty winBits "URL" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                let urlHidden = getHiddenObjectBitsLocal urlObjBits
                                let blobUrlsBits =
                                    if urlHidden <> int64 Js.Value.Tagged.jsUndefined && urlHidden <> int64 Js.Value.Tagged.jsNull && urlHidden <> 0L then
                                        Js.Runtime.NetRuntime.getNamedProperty urlHidden "blobUrls" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    else int64 Js.Value.Tagged.jsUndefined
                                let objBits =
                                    if blobUrlsBits <> int64 Js.Value.Tagged.jsUndefined && blobUrlsBits <> int64 Js.Value.Tagged.jsNull && blobUrlsBits <> 0L then
                                        Js.Runtime.NetRuntime.getNamedProperty blobUrlsBits s |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    else int64 Js.Value.Tagged.jsUndefined
                                let objHidden = getHiddenObjectBitsLocal objBits
                                let isMse =
                                    if objHidden <> int64 Js.Value.Tagged.jsUndefined && objHidden <> int64 Js.Value.Tagged.jsNull && objHidden <> 0L then
                                        Js.Runtime.NetRuntime.getNamedProperty objHidden "isMSE" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue = int64 Js.Value.Tagged.jsTrue
                                    else false
                                if isMse then
                                    let mseIdBits = invokeMediaHost "mseOpen" [| int64 (Js.Value.Tagged.mkSmi handle) |]
                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objHidden "mseId" mseIdBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objHidden "mediaVideoEl" thisBits)
                                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe objBits "readyState" (permanentStringBits "open"))
                                    let onsourceopenBits = Js.Runtime.NetRuntime.getNamedProperty objHidden "onsourceopen" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                    if onsourceopenBits <> int64 Js.Value.Tagged.jsUndefined && onsourceopenBits <> int64 Js.Value.Tagged.jsNull && onsourceopenBits <> 0L then
                                        try ignore (Js.Runtime.ObjectDef.invokeMethod jit onsourceopenBits objBits [||]) with _ -> ()
                                elif s <> "" then
                                    ignore (invokeMediaHost "open" [| int64 (Js.Value.Tagged.mkSmi handle); permanentStringBits s |])
                            elif s <> "" then
                                ignore (invokeMediaHost "open" [| int64 (Js.Value.Tagged.mkSmi handle); permanentStringBits s |])
                            nextBits)
                    defineAccessorWithSetter mediaProtoBits "src"
                        (makeGetter "HTMLMediaElement" "src$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "src" "")))
                        mediaSrcSetterBits
                    defineAccessorWithSetter mediaProtoBits "currentTime"
                        (makeGetter "HTMLMediaElement" "currentTime$get" (fun thisBits _args ->
                            invokeMediaHost "getCurrentTime" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLMediaElement.currentTime$set" (fun _thisBits args ->
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor mediaProtoBits "duration"
                        (makeGetter "HTMLMediaElement" "duration$get" (fun thisBits _args ->
                            invokeMediaHost "getDuration" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                    defineAccessor mediaProtoBits "paused"
                        (makeGetter "HTMLMediaElement" "paused$get" (fun thisBits _args ->
                            invokeMediaHost "getPaused" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                    defineAccessor mediaProtoBits "ended" (makeGetter "HTMLMediaElement" "ended$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsFalse))
                    defineAccessorWithSetter mediaProtoBits "volume"
                        (makeGetter "HTMLMediaElement" "volume$get" (fun _thisBits _args -> int64 ((Js.Value.Tagged.ofDouble 1.0).Bits)))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLMediaElement.volume$set" (fun _thisBits args ->
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installMediaBoolAccessor localName attrName =
                        defineAccessorWithSetter mediaProtoBits localName
                            (makeGetter "HTMLMediaElement" (localName + "$get") (fun thisBits _args ->
                                jsBoolBits (attrBool (nodeHandleOf thisBits) attrName)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLMediaElement." + localName + "$set") (fun thisBits args ->
                                setOrRemoveAttr thisBits attrName (args.Length > 0 && isTruthyBits args[0])
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installMediaBoolAccessor "muted" "muted"
                    installMediaBoolAccessor "autoplay" "autoplay"
                    installMediaBoolAccessor "loop" "loop"
                    installMediaBoolAccessor "controls" "controls"
                    defineAccessorWithSetter mediaProtoBits "preload"
                        (makeGetter "HTMLMediaElement" "preload$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "preload" "auto")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLMediaElement.preload$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "preload" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor mediaProtoBits "readyState"
                        (makeGetter "HTMLMediaElement" "readyState$get" (fun thisBits _args ->
                            invokeMediaHost "getReadyState" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                    defineAccessor mediaProtoBits "networkState" (makeGetter "HTMLMediaElement" "networkState$get" (fun _thisBits _args -> int64 (Js.Value.Tagged.mkSmi 0)))
                    installMethod "HTMLMediaElement" mediaProtoBits "play" (fun thisBits _args ->
                        let handle = nodeHandleOf thisBits
                        let src = attrString handle "src" ""
                        if not (String.IsNullOrEmpty src) && not (src.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) then
                            ignore (invokeMediaHost "open" [| int64 (Js.Value.Tagged.mkSmi handle); permanentStringBits src |])
                        ignore (invokeMediaHost "play" [| int64 (Js.Value.Tagged.mkSmi handle) |])
                        promiseResolveBits (int64 Js.Value.Tagged.jsUndefined))
                    installMethod "HTMLMediaElement" mediaProtoBits "pause" (fun thisBits _args ->
                        ignore (invokeMediaHost "pause" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLMediaElement" mediaProtoBits "load" (fun thisBits _args ->
                        let handle = nodeHandleOf thisBits
                        let src = attrString handle "src" ""
                        if not (String.IsNullOrEmpty src) && not (src.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) then
                            ignore (invokeMediaHost "open" [| int64 (Js.Value.Tagged.mkSmi handle); permanentStringBits src |])
                        int64 Js.Value.Tagged.jsUndefined)
                    installMethod "HTMLMediaElement" mediaProtoBits "canPlayType" (fun _thisBits args ->
                        let mediaType = argStringOrDefault args 0 ""
                        let lower = mediaType.ToLowerInvariant()
                        if lower.Contains("mp4") || lower.Contains("webm") || lower.Contains("ogg") || lower.Contains("mpegurl") || lower.Contains("mp2t") then
                            permanentStringBits "maybe"
                        else permanentStringBits "")
                let videoProtoBits = ctorProtoBitsByName "HTMLVideoElement"
                if videoProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && videoProtoBits <> int64 Js.Value.Tagged.jsNull
                   && videoProtoBits <> 0L then
                    let mediaHostBitsForVideo =
                        Js.Runtime.NetRuntime.getGlobalProperty "bridgeMediaHost"
                        |> normalizeBits
                    let invokeMediaHostForVideo methodName args =
                        if mediaHostBitsForVideo = int64 Js.Value.Tagged.jsUndefined || mediaHostBitsForVideo = int64 Js.Value.Tagged.jsNull || mediaHostBitsForVideo = 0L then
                            int64 Js.Value.Tagged.jsUndefined
                        else
                            invokeMethodOn mediaHostBitsForVideo methodName args
                    let installVideoIntAccessor localName attrName fallback =
                        defineAccessorWithSetter videoProtoBits localName
                            (makeGetter "HTMLVideoElement" (localName + "$get") (fun thisBits _args ->
                                let text = attrString (nodeHandleOf thisBits) attrName ""
                                int64 (Js.Value.Tagged.mkSmi (if String.IsNullOrEmpty text then fallback else tryParseIntDefault text fallback))))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLVideoElement." + localName + "$set") (fun thisBits args ->
                                let value = argIntOrDefault args 0 fallback
                                setStringAttr thisBits attrName (string value)
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installVideoIntAccessor "width" "width" 0
                    installVideoIntAccessor "height" "height" 0
                    defineAccessor videoProtoBits "videoWidth"
                        (makeGetter "HTMLVideoElement" "videoWidth$get" (fun thisBits _args ->
                            invokeMediaHostForVideo "getVideoWidth" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                    defineAccessor videoProtoBits "videoHeight"
                        (makeGetter "HTMLVideoElement" "videoHeight$get" (fun thisBits _args ->
                            invokeMediaHostForVideo "getVideoHeight" [| int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)) |]))
                    defineAccessorWithSetter videoProtoBits "poster"
                        (makeGetter "HTMLVideoElement" "poster$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "poster" "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLVideoElement.poster$set" (fun thisBits args ->
                            let value = argStringOrDefault args 0 ""
                            setStringAttr thisBits "poster" value
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let sourceProtoBits = ctorProtoBitsByName "HTMLSourceElement"
                if sourceProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && sourceProtoBits <> int64 Js.Value.Tagged.jsNull
                   && sourceProtoBits <> 0L then
                    let installSourceStringAccessor localName attrName fallback =
                        defineAccessorWithSetter sourceProtoBits localName
                            (makeGetter "HTMLSourceElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLSourceElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installSourceStringAccessor "src" "src" ""
                    installSourceStringAccessor "type" "type" ""
                    installSourceStringAccessor "media" "media" ""
                    installSourceStringAccessor "srcset" "srcset" ""
                    installSourceStringAccessor "sizes" "sizes" ""
                let iframeProtoBits = ctorProtoBitsByName "HTMLIFrameElement"
                if iframeProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && iframeProtoBits <> int64 Js.Value.Tagged.jsNull
                   && iframeProtoBits <> 0L then
                    let installIFrameStringAccessor localName attrName fallback =
                        defineAccessorWithSetter iframeProtoBits localName
                            (makeGetter "HTMLIFrameElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLIFrameElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installIFrameStringAccessor "src" "src" ""
                    installIFrameStringAccessor "name" "name" ""
                    installIFrameStringAccessor "sandbox" "sandbox" ""
                    installIFrameStringAccessor "width" "width" ""
                    installIFrameStringAccessor "height" "height" ""
                    defineAccessor iframeProtoBits "contentWindow" (makeGetter "HTMLIFrameElement" "contentWindow$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull))
                    defineAccessor iframeProtoBits "contentDocument" (makeGetter "HTMLIFrameElement" "contentDocument$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull))
                let styleProtoBits = ctorProtoBitsByName "HTMLStyleElement"
                if styleProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && styleProtoBits <> int64 Js.Value.Tagged.jsNull
                   && styleProtoBits <> 0L then
                    let installStyleStringAccessor localName attrName fallback =
                        defineAccessorWithSetter styleProtoBits localName
                            (makeGetter "HTMLStyleElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLStyleElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installStyleStringAccessor "type" "type" ""
                    installStyleStringAccessor "media" "media" ""
                    defineAccessor styleProtoBits "sheet" (makeGetter "HTMLStyleElement" "sheet$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull))
                let scriptProtoBits = ctorProtoBitsByName "HTMLScriptElement"
                if scriptProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && scriptProtoBits <> int64 Js.Value.Tagged.jsNull
                   && scriptProtoBits <> 0L then
                    let installScriptStringAccessor localName attrName fallback =
                        defineAccessorWithSetter scriptProtoBits localName
                            (makeGetter "HTMLScriptElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLScriptElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let installScriptBoolAccessor localName attrName =
                        defineAccessorWithSetter scriptProtoBits localName
                            (makeGetter "HTMLScriptElement" (localName + "$get") (fun thisBits _args ->
                                jsBoolBits (attrBool (nodeHandleOf thisBits) attrName)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLScriptElement." + localName + "$set") (fun thisBits args ->
                                setOrRemoveAttr thisBits attrName (args.Length > 0 && isTruthyBits args[0])
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    let scriptSrcSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLScriptElement.src$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                ignore (setAttributeByHandle handle "src" value)
                                runScriptIfNeeded thisBits
                            nextBits)
                    let scriptSrcGetterBits =
                        makeGetter "HTMLScriptElement" "src$get" (fun thisBits _args ->
                            permanentStringBits (attrString (nodeHandleOf thisBits) "src" ""))
                    defineAccessorWithSetter scriptProtoBits "src"
                        scriptSrcGetterBits
                        scriptSrcSetterBits
                    installScriptStringAccessor "type" "type" ""
                    installScriptBoolAccessor "async" "async"
                    installScriptBoolAccessor "defer" "defer"
                    defineAccessorWithSetter scriptProtoBits "crossOrigin"
                        (makeGetter "HTMLScriptElement" "crossOrigin$get" (fun thisBits _args ->
                            match getAttributeByHandle (nodeHandleOf thisBits) "crossorigin" with
                            | Some value -> permanentStringBits value
                            | None -> int64 Js.Value.Tagged.jsNull))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLScriptElement.crossOrigin$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then normalizeBits args[0] else int64 Js.Value.Tagged.jsNull
                            if nextBits = int64 Js.Value.Tagged.jsNull || nextBits = int64 Js.Value.Tagged.jsUndefined then
                                setOrRemoveAttr thisBits "crossorigin" false
                            else
                                setStringAttr thisBits "crossorigin" (stringBitsOrDefault nextBits "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installScriptStringAccessor "integrity" "integrity" ""
                    installScriptBoolAccessor "noModule" "nomodule"
                    let scriptTextGetterBits =
                        makeGetter "HTMLScriptElement" "text$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else ""))
                    let scriptTextSetterBits =
                        Js.Runtime.ObjectDef.defineMethodValue jit "HTMLScriptElement.text$set" (fun thisBits args ->
                            let nextBits =
                                if args.Length > 0 then args[0]
                                else int64 Js.Value.Tagged.jsUndefined
                            let value =
                                let jsValue = Js.Value.Tagged.JsValue.FromBits(int32 nextBits)
                                if jsValue.IsNull || jsValue.IsUndefined then ""
                                else Js.Runtime.NetRuntime.valueToString jsValue
                            let handle = nodeHandleOf thisBits
                            if handle > 0 then
                                ignore (setTextContentByHandle handle value)
                                runScriptIfNeeded thisBits
                            nextBits)
                    defineAccessorWithSetter scriptProtoBits "text" scriptTextGetterBits scriptTextSetterBits
                let linkProtoBits = ctorProtoBitsByName "HTMLLinkElement"
                if linkProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && linkProtoBits <> int64 Js.Value.Tagged.jsNull
                   && linkProtoBits <> 0L then
                    let installLinkStringAccessor localName attrName fallback =
                        defineAccessorWithSetter linkProtoBits localName
                            (makeGetter "HTMLLinkElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLLinkElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installLinkStringAccessor "href" "href" ""
                    installLinkStringAccessor "rel" "rel" ""
                    installLinkStringAccessor "type" "type" ""
                    installLinkStringAccessor "media" "media" ""
                    defineAccessorWithSetter linkProtoBits "crossOrigin"
                        (makeGetter "HTMLLinkElement" "crossOrigin$get" (fun thisBits _args ->
                            match getAttributeByHandle (nodeHandleOf thisBits) "crossorigin" with
                            | Some value -> permanentStringBits value
                            | None -> int64 Js.Value.Tagged.jsNull))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLLinkElement.crossOrigin$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then normalizeBits args[0] else int64 Js.Value.Tagged.jsNull
                            if nextBits = int64 Js.Value.Tagged.jsNull || nextBits = int64 Js.Value.Tagged.jsUndefined then
                                setOrRemoveAttr thisBits "crossorigin" false
                            else
                                setStringAttr thisBits "crossorigin" (stringBitsOrDefault nextBits "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installLinkStringAccessor "integrity" "integrity" ""
                    defineAccessor linkProtoBits "sheet" (makeGetter "HTMLLinkElement" "sheet$get" (fun _thisBits _args -> int64 Js.Value.Tagged.jsNull))
                let metaProtoBits = ctorProtoBitsByName "HTMLMetaElement"
                if metaProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && metaProtoBits <> int64 Js.Value.Tagged.jsNull
                   && metaProtoBits <> 0L then
                    let installMetaStringAccessor localName attrName fallback =
                        defineAccessorWithSetter metaProtoBits localName
                            (makeGetter "HTMLMetaElement" (localName + "$get") (fun thisBits _args ->
                                permanentStringBits (attrString (nodeHandleOf thisBits) attrName fallback)))
                            (Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLMetaElement." + localName + "$set") (fun thisBits args ->
                                let value = argStringOrDefault args 0 fallback
                                setStringAttr thisBits attrName value
                                if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    installMetaStringAccessor "content" "content" ""
                    installMetaStringAccessor "name" "name" ""
                    installMetaStringAccessor "httpEquiv" "http-equiv" ""
                    defineAccessorWithSetter metaProtoBits "charset"
                        (makeGetter "HTMLMetaElement" "charset$get" (fun thisBits _args ->
                            match getAttributeByHandle (nodeHandleOf thisBits) "charset" with
                            | Some value -> permanentStringBits value
                            | None -> int64 Js.Value.Tagged.jsNull))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLMetaElement.charset$set" (fun thisBits args ->
                            let nextBits = if args.Length > 0 then normalizeBits args[0] else int64 Js.Value.Tagged.jsNull
                            if nextBits = int64 Js.Value.Tagged.jsNull || nextBits = int64 Js.Value.Tagged.jsUndefined then
                                setOrRemoveAttr thisBits "charset" false
                            else
                                setStringAttr thisBits "charset" (stringBitsOrDefault nextBits "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let textProtoBits = ctorProtoBitsByName "Text"
                if textProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && textProtoBits <> int64 Js.Value.Tagged.jsNull
                   && textProtoBits <> 0L then
                    defineAccessorWithSetter textProtoBits "data"
                        (makeGetter "Text" "data$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "Text.data$set" (fun thisBits args ->
                            setTextContentBits thisBits (argStringOrDefault args 0 "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                    defineAccessor textProtoBits "length"
                        (makeGetter "Text" "length$get" (fun thisBits _args ->
                            let text = if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else ""
                            int64 (Js.Value.Tagged.mkSmi text.Length)))
                    defineAccessor textProtoBits "wholeText"
                        (makeGetter "Text" "wholeText$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                let commentProtoBits = ctorProtoBitsByName "Comment"
                if commentProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && commentProtoBits <> int64 Js.Value.Tagged.jsNull
                   && commentProtoBits <> 0L then
                    defineAccessorWithSetter commentProtoBits "data"
                        (makeGetter "Comment" "data$get" (fun thisBits _args ->
                            permanentStringBits (if nodeHandleOf thisBits > 0 then getTextContentByHandle (nodeHandleOf thisBits) else "")))
                        (Js.Runtime.ObjectDef.defineMethodValue jit "Comment.data$set" (fun thisBits args ->
                            setTextContentBits thisBits (argStringOrDefault args 0 "")
                            if args.Length > 0 then args[0] else int64 Js.Value.Tagged.jsUndefined))
                let templateProtoBits = ctorProtoBitsByName "HTMLTemplateElement"
                if templateProtoBits <> int64 Js.Value.Tagged.jsUndefined
                   && templateProtoBits <> int64 Js.Value.Tagged.jsNull
                   && templateProtoBits <> 0L then
                    defineAccessor templateProtoBits "content" (Js.Runtime.ObjectDef.defineMethodValue jit "HTMLTemplateElement.content$get" (fun thisBits _args ->
                        let existing = getHiddenNamedProperty thisBits "contentFrag"
                        if existing <> int64 Js.Value.Tagged.jsUndefined && existing <> int64 Js.Value.Tagged.jsNull && existing <> 0L then existing
                        else
                            let fragBits = int64 (Js.Compile.BridgeClass.createObject 8)
                            let docFragProtoBits = ctorProtoBitsByName "DocumentFragment"
                            if docFragProtoBits <> int64 Js.Value.Tagged.jsUndefined && docFragProtoBits <> int64 Js.Value.Tagged.jsNull && docFragProtoBits <> 0L then
                                Js.Compile.BridgeClass.setProto (int32 fragBits) (int32 docFragProtoBits)
                            Js.Runtime.NetRuntime.setHiddenSlot fragBits Js.Runtime.NetRuntime.HiddenSlot.HostHandle (int64 (Js.Value.Tagged.mkSmi (nodeHandleOf thisBits)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "nodeType" (int64 (Js.Value.Tagged.mkSmi 11)))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "addEventListener" (Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(){})"))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "removeEventListener" (Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(){})"))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "dispatchEvent" (Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(){})"))
                            let defineForwardingGetter name getter =
                                let getterBits = Js.Runtime.ObjectDef.defineMethodValue jit ("HTMLTemplateElement.content." + name) (fun _ _ -> getter thisBits)
                                defineAccessor fragBits name getterBits
                            defineForwardingGetter "firstChild" (fun selfBits -> Js.Runtime.NetRuntime.getNamedProperty selfBits "firstChild" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                            defineForwardingGetter "lastChild" (fun selfBits -> Js.Runtime.NetRuntime.getNamedProperty selfBits "lastChild" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                            defineForwardingGetter "childNodes" (fun selfBits -> Js.Runtime.NetRuntime.getNamedProperty selfBits "childNodes" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                            defineForwardingGetter "children" (fun selfBits -> Js.Runtime.NetRuntime.getNamedProperty selfBits "children" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue)
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "appendChild" (Js.Runtime.NetRuntime.getNamedProperty thisBits "appendChild" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "removeChild" (Js.Runtime.NetRuntime.getNamedProperty thisBits "removeChild" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "insertBefore" (Js.Runtime.NetRuntime.getNamedProperty thisBits "insertBefore" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "replaceChild" (Js.Runtime.NetRuntime.getNamedProperty thisBits "replaceChild" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "cloneNode" (Js.Runtime.NetRuntime.getNamedProperty thisBits "cloneNode" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "querySelectorAll" (Js.Runtime.NetRuntime.getNamedProperty thisBits "querySelectorAll" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe fragBits "querySelector" (Js.Runtime.NetRuntime.getNamedProperty thisBits "querySelector" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue))
                            setHiddenNamedProperty thisBits "contentFrag" fragBits
                            fragBits))
            installNodeElementRuntimeAccessors()
            let stripLegacyBridgeProtoSurface = """
try {
  var deleteOwn = function(obj, names) {
    if (!obj) return;
    for (var i = 0; i < names.length; i++) {
      var name = names[i];
      try {
        if (Object.prototype.hasOwnProperty.call(obj, name)) delete obj[name];
      } catch (_bridge_proto_delete_err) {}
    }
  };
} catch (_bridge_proto_strip_err) {}
"""
            Js.Program.runPageScript stripLegacyBridgeProtoSurface |> ignore
            let repairRuntimeSurface () =
                try
                    let symbolBits = Js.Runtime.NetRuntime.getGlobalProperty "Symbol"
                    let symbolRaw = int32 symbolBits
                    let symbolForBits =
                        if Js.Value.Tagged.isHeap symbolRaw
                           && Js.Value.Tagged.readHeapTagVal symbolRaw = Js.Value.Tagged.HeapTag.Function then
                            Js.Runtime.NetRuntime.getNamedProperty symbolBits "for"
                        else
                            int64 Js.Value.Tagged.Tag.Undefined
                    let symbolForRaw = int32 symbolForBits
                    let brokenSymbol =
                        if not (Js.Value.Tagged.isHeap symbolRaw) then true
                        else
                            let headerTag = int (Js.Value.Tagged.readHeapTagVal symbolRaw)
                            headerTag <> int Js.Value.Tagged.HeapTag.Function
                            || not (Js.Value.Tagged.isHeap symbolForRaw
                                    && Js.Value.Tagged.readHeapTagVal symbolForRaw = Js.Value.Tagged.HeapTag.Function)
                    if brokenSymbol then
                        ignore (Js.Runtime.ObjectDef.installSymbolRuntime jit)
                with _ -> ()
                try
                    let arrayBits = Js.Runtime.NetRuntime.getGlobalProperty "Array"
                    let isArrayBits =
                        if arrayBits <> int64 Js.Value.Tagged.Tag.Undefined && arrayBits <> 0L then
                            Js.Runtime.NetRuntime.getNamedProperty arrayBits "isArray"
                        else
                            int64 Js.Value.Tagged.Tag.Undefined
                    let isArrayRaw = int32 isArrayBits
                    let hasIsArray =
                        Js.Value.Tagged.isHeap isArrayRaw
                        && Js.Value.Tagged.readHeapTagVal isArrayRaw = Js.Value.Tagged.HeapTag.Function
                    if not hasIsArray && arrayBits <> int64 Js.Value.Tagged.Tag.Undefined && arrayBits <> 0L then
                        let isArrayFn =
                            Js.Runtime.ObjectDef.defineMethodValueFromSource jit
                                "(function(value) { return !!value && typeof value === 'object' && typeof value.length === 'number' && typeof value.push === 'function'; })"
                        Js.Runtime.NetRuntime.setNamedProperty arrayBits "isArray" isArrayFn
                with _ -> ()
            repairRuntimeSurface ()
            try
                let winBits = int64 (Js.Runtime.Context.readCtx32 (int Js.Runtime.Context.ContextOffsets.GlobalThis))
                let winVal = Js.Value.Tagged.JsValue.FromBits(int32 winBits)
                if winVal.IsObject then
                    let winPtr = winVal.ToPointer()
                    let docBits = int64 (Js.Object.JsObject.getProperty winPtr "document").Bits
                    let syncWindowProp (name: string) =
                        let bits0 = int64 (Js.Object.JsObject.getProperty winPtr name).Bits
                        let traceBridgeSync =
                            System.Environment.GetEnvironmentVariable("JS_TRACE_BRIDGE_SYNC") = "1"
                        let isFunctionBits (bits: int64) =
                            let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                            let raw = int32 bits
                            (Js.Value.Tagged.isHeap raw
                             && Js.Value.Tagged.readHeapTagVal raw = Js.Value.Tagged.HeapTag.Function)
                            || (try (Js.Value.Tagged.JsValue.FromBits(raw)).IsFunction with _ -> false)
                        let hasLiveCallable bits =
                            if isFunctionBits bits then
                                let bits = Js.Runtime.NetRuntime.normalizeForwardedHeapValue bits
                                let raw = int32 bits
                                try
                                    let absPtr = nativeint (Js.Value.Tagged.heapAbsolute raw)
                                    let funcIdx = System.Runtime.InteropServices.Marshal.ReadInt32(absPtr + 4n) >>> 3
                                    Js.Runtime.FuncTable.lookup funcIdx <> 0L
                                with _ ->
                                    true
                            else
                                false
                        let synthesizeDomCtor (ctorName: string) (protoBits: int64) =
                            let fnBits =
                                if ctorName = "Image" then
                                    Js.Runtime.ObjectDef.defineMethodValue jit ctorName (fun _this args ->
                                        let docBits = Js.Runtime.NetRuntime.getGlobalProperty "document" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        let createElBits = Js.Runtime.NetRuntime.getNamedProperty docBits "createElement" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                        let imgBits =
                                            if isFunctionBits createElBits then
                                                Js.Runtime.ObjectDef.invokeMethod jit createElBits docBits [| int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("img").Bits) |]
                                                |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                                            else
                                                int64 (Js.Compile.BridgeClass.createObject 4)
                                        let widthBits = if args.Length > 0 then Js.Runtime.NetRuntime.normalizeForwardedHeapValue args.[0] else int64 Js.Value.Tagged.Tag.Undefined
                                        let heightBits = if args.Length > 1 then Js.Runtime.NetRuntime.normalizeForwardedHeapValue args.[1] else int64 Js.Value.Tagged.Tag.Undefined
                                        if widthBits <> int64 Js.Value.Tagged.Tag.Undefined then
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe imgBits "width" widthBits)
                                        if heightBits <> int64 Js.Value.Tagged.Tag.Undefined then
                                            ignore (Js.Runtime.NetRuntime.setNamedPropertySafe imgBits "height" heightBits)
                                        imgBits)
                                else
                                    Js.Runtime.ObjectDef.defineMethodValue jit ctorName (fun _this _args ->
                                        int64 Js.Value.Tagged.Tag.Undefined)
                            if protoBits <> int64 Js.Value.Tagged.Tag.Undefined then
                                Js.Runtime.ObjectDef.defineProperty fnBits { Name = "prototype"; Value = protoBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.method_ }
                                Js.Runtime.ObjectDef.defineProperty protoBits { Name = "constructor"; Value = fnBits; Flags = Js.Runtime.ObjectDef.PropertyFlags.method_ }
                            Js.Runtime.NetRuntime.setGlobal ctorName fnBits
                            Js.Runtime.NetRuntime.setGlobalProperty ctorName fnBits
                            Js.Compile.BridgeClass.syncAllocPtr()
                            fnBits
                        let bits =
                            if name = "Symbol" then
                                let liveBits = Js.Runtime.NetRuntime.getGlobalProperty "Symbol"
                                let hasCallableFor bits =
                                    if isFunctionBits bits then
                                        let forBits = Js.Runtime.NetRuntime.getNamedProperty bits "for"
                                        isFunctionBits forBits
                                    else
                                        false
                                if hasCallableFor liveBits && not (hasCallableFor bits0) then
                                    liveBits
                                else
                                    bits0
                            elif name = "RegExp" then
                                let liveBits = Js.Runtime.NetRuntime.getGlobalProperty "RegExp"
                                if hasLiveCallable liveBits && not (hasLiveCallable bits0) then
                                    liveBits
                                else
                                    bits0
                            elif name = "Promise" then
                                let liveBits = Js.Runtime.NetRuntime.getGlobalProperty "Promise"
                                let hasCallableResolve bits =
                                    if isFunctionBits bits then
                                        let resolveBits = Js.Runtime.NetRuntime.getNamedProperty bits "resolve"
                                        isFunctionBits resolveBits
                                    else
                                        false
                                if hasCallableResolve liveBits && not (hasCallableResolve bits0) then
                                    liveBits
                                else
                                    bits0
                            elif name = "Event" || name = "CustomEvent" || name = "KeyboardEvent" || name = "MouseEvent" then
                                bits0
                            elif name = "EventTarget" then
                                if isFunctionBits bits0 then bits0 else synthesizeDomCtor name bits0
                            elif name = "Node" || name = "Element" || name = "HTMLElement" || name = "HTMLUnknownElement"
                                 || name = "Document" || name = "DocumentFragment" || name = "ShadowRoot" || name = "Window"
                                 || name = "CustomElementRegistry" || name = "HTMLDivElement" || name = "HTMLSpanElement"
                                 || name = "HTMLAnchorElement" || name = "HTMLBodyElement" || name = "HTMLInputElement"
                                 || name = "HTMLCanvasElement" || name = "HTMLImageElement" || name = "Image"
                                 || name = "HTMLButtonElement" || name = "HTMLFormElement" || name = "HTMLSelectElement"
                                 || name = "HTMLOptionElement" || name = "HTMLTextAreaElement" || name = "HTMLTableElement"
                                 || name = "HTMLTableRowElement" || name = "HTMLTableCellElement" || name = "HTMLLabelElement"
                                 || name = "HTMLMediaElement" || name = "HTMLVideoElement" || name = "HTMLAudioElement"
                                 || name = "HTMLSourceElement" || name = "HTMLIFrameElement" || name = "HTMLStyleElement"
                                 || name = "HTMLScriptElement" || name = "HTMLLinkElement" || name = "HTMLMetaElement" then
                                let storedBits =
                                    match Js.Runtime.NetRuntime.tryGetGlobal name with
                                    | Some stored -> stored
                                    | None -> int64 Js.Value.Tagged.Tag.Undefined
                                let liveBits = Js.Runtime.NetRuntime.getGlobalProperty name
                                if traceBridgeSync && name = "HTMLElement" then
                                    eprintfn "[bridge-sync] %s bits0=%d bits0Fn=%b stored=%d storedFn=%b live=%d liveFn=%b"
                                        name bits0 (isFunctionBits bits0) storedBits (isFunctionBits storedBits) liveBits (isFunctionBits liveBits)
                                if hasLiveCallable storedBits && not (isFunctionBits bits0) then
                                    storedBits
                                elif hasLiveCallable liveBits && not (isFunctionBits bits0) then
                                    liveBits
                                elif not (isFunctionBits bits0) then
                                    synthesizeDomCtor name bits0
                                else
                                    bits0
                            else
                                bits0
                        let raw = int32 bits
                        let validBits =
                            bits = int64 Js.Value.Tagged.Tag.Undefined
                            || bits = int64 Js.Value.Tagged.Tag.Null
                            || bits = int64 Js.Value.Tagged.Tag.True
                            || bits = int64 Js.Value.Tagged.Tag.False
                            || Js.Value.Tagged.isSmi raw
                            || Js.Value.Tagged.isHeap raw
                        if validBits && bits <> int64 Js.Value.Tagged.Tag.Undefined then
                            Js.Runtime.NetRuntime.setGlobal name bits
                            Js.Runtime.NetRuntime.setGlobalProperty name bits
                    Js.Runtime.NetRuntime.setGlobal "window" winBits
                    Js.Runtime.NetRuntime.setGlobalProperty "window" winBits
                    Js.Runtime.NetRuntime.setGlobal "self" winBits
                    Js.Runtime.NetRuntime.setGlobalProperty "self" winBits
                    if docBits <> int64 Js.Value.Tagged.Tag.Undefined then
                        Js.Runtime.NetRuntime.setGlobal "document" docBits
                        Js.Runtime.NetRuntime.setGlobalProperty "document" docBits
                    syncWindowProp "Event"
                    syncWindowProp "CustomEvent"
                    syncWindowProp "FocusEvent"
                    syncWindowProp "UIEvent"
                    syncWindowProp "InputEvent"
                    syncWindowProp "KeyboardEvent"
                    syncWindowProp "MouseEvent"
                    syncWindowProp "WheelEvent"
                    syncWindowProp "PointerEvent"
                    syncWindowProp "TouchEvent"
                    syncWindowProp "AnimationEvent"
                    syncWindowProp "TransitionEvent"
                    syncWindowProp "ClipboardEvent"
                    syncWindowProp "DragEvent"
                    syncWindowProp "ErrorEvent"
                    syncWindowProp "ProgressEvent"
                    syncWindowProp "HashChangeEvent"
                    syncWindowProp "PopStateEvent"
                    syncWindowProp "SubmitEvent"
                    syncWindowProp "PageTransitionEvent"
                    syncWindowProp "MediaQueryListEvent"
                    syncWindowProp "EventTarget"
                    syncWindowProp "Node"
                    let nodeCtorBits = Js.Runtime.NetRuntime.getGlobalProperty "Node"
                    let nodeCtorIsFunction =
                        try Js.Value.Tagged.JsValue.FromBits(int32 nodeCtorBits).IsFunction
                        with _ -> false
                    if nodeCtorIsFunction then
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeCtorBits "ELEMENT_NODE" (int64 (Js.Value.Tagged.mkSmi 1)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeCtorBits "TEXT_NODE" (int64 (Js.Value.Tagged.mkSmi 3)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeCtorBits "COMMENT_NODE" (int64 (Js.Value.Tagged.mkSmi 8)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeCtorBits "DOCUMENT_NODE" (int64 (Js.Value.Tagged.mkSmi 9)))
                        ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeCtorBits "DOCUMENT_FRAGMENT_NODE" (int64 (Js.Value.Tagged.mkSmi 11)))
                    syncWindowProp "Element"
                    syncWindowProp "HTMLElement"
                    syncWindowProp "HTMLUnknownElement"
                    syncWindowProp "Document"
                    syncWindowProp "DocumentFragment"
                    syncWindowProp "ShadowRoot"
                    syncWindowProp "Window"
                    syncWindowProp "CustomElementRegistry"
                    syncWindowProp "customElements"
                    syncWindowProp "HTMLDivElement"
                    syncWindowProp "HTMLSpanElement"
                    syncWindowProp "HTMLAnchorElement"
                    syncWindowProp "HTMLBodyElement"
                    syncWindowProp "HTMLInputElement"
                    syncWindowProp "HTMLCanvasElement"
                    syncWindowProp "HTMLImageElement"
                    syncWindowProp "Image"
                    syncWindowProp "HTMLButtonElement"
                    syncWindowProp "HTMLFormElement"
                    syncWindowProp "HTMLSelectElement"
                    syncWindowProp "HTMLOptionElement"
                    syncWindowProp "HTMLTextAreaElement"
                    syncWindowProp "HTMLTableElement"
                    syncWindowProp "HTMLTableRowElement"
                    syncWindowProp "HTMLTableCellElement"
                    syncWindowProp "HTMLLabelElement"
                    syncWindowProp "HTMLMediaElement"
                    syncWindowProp "HTMLVideoElement"
                    syncWindowProp "HTMLAudioElement"
                    syncWindowProp "HTMLSourceElement"
                    syncWindowProp "HTMLIFrameElement"
                    syncWindowProp "HTMLStyleElement"
                    syncWindowProp "HTMLScriptElement"
                    syncWindowProp "HTMLLinkElement"
                    syncWindowProp "HTMLMetaElement"
                    syncWindowProp "SVGElement"
                    syncWindowProp "Array"
                    syncWindowProp "Map"
                    syncWindowProp "Set"
                    syncWindowProp "WeakMap"
                    syncWindowProp "WeakSet"
                    syncWindowProp "Error"
                    syncWindowProp "TypeError"
                    syncWindowProp "RangeError"
                    syncWindowProp "SyntaxError"
                    syncWindowProp "ReferenceError"
                    syncWindowProp "URIError"
                    syncWindowProp "EvalError"
                    syncWindowProp "Symbol"
                    syncWindowProp "Reflect"
                    syncWindowProp "Proxy"
                    syncWindowProp "Promise"
                    syncWindowProp "RegExp"
                    syncWindowProp "JSON"
                    syncWindowProp "ArrayBuffer"
                    syncWindowProp "DataView"
                    syncWindowProp "Uint8Array"
                    syncWindowProp "Int8Array"
                    syncWindowProp "Uint16Array"
                    syncWindowProp "Int16Array"
                    syncWindowProp "Uint32Array"
                    syncWindowProp "Int32Array"
                    syncWindowProp "Float32Array"
                    syncWindowProp "Float64Array"
                    syncWindowProp "Uint8ClampedArray"
                    let smi v = int64 (Js.Value.Tagged.mkSmi v)
                    let nodeFilterBits = int64 (Js.Compile.BridgeClass.createObject 16)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "FILTER_ACCEPT" (smi 1))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "FILTER_REJECT" (smi 2))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "FILTER_SKIP" (smi 3))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_ALL" (smi -1))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_ELEMENT" (smi 0x1))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_ATTRIBUTE" (smi 0x2))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_TEXT" (smi 0x4))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_CDATA_SECTION" (smi 0x8))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_ENTITY_REFERENCE" (smi 0x10))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_ENTITY" (smi 0x20))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_PROCESSING_INSTRUCTION" (smi 0x40))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_COMMENT" (smi 0x80))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_DOCUMENT" (smi 0x100))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_DOCUMENT_TYPE" (smi 0x200))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_DOCUMENT_FRAGMENT" (smi 0x400))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe nodeFilterBits "SHOW_NOTATION" (smi 0x800))
                    Js.Runtime.NetRuntime.setGlobal "NodeFilter" nodeFilterBits
                    Js.Runtime.NetRuntime.setGlobalProperty "NodeFilter" nodeFilterBits
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "NodeFilter" nodeFilterBits)
                    let navigatorBits = int64 (Js.Compile.BridgeClass.createObject 8)
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe navigatorBits "userAgent" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("BrowserBridge/0.1").Bits)))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe navigatorBits "platform" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("BridgeOS").Bits)))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe navigatorBits "language" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("en-US").Bits)))
                    let langsBits = Js.Runtime.ObjectDef.arrayValue [||] |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe langsBits "0" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("en-US").Bits)))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe langsBits "1" (int64 (Js.Runtime.Heap.get().AllocPermanentStringValue("en").Bits)))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe langsBits "length" (smi 2))
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe navigatorBits "languages" langsBits)
                    Js.Runtime.NetRuntime.setGlobal "navigator" navigatorBits
                    Js.Runtime.NetRuntime.setGlobalProperty "navigator" navigatorBits
                    ignore (Js.Runtime.NetRuntime.setNamedPropertySafe winBits "navigator" navigatorBits)
            with _ -> ()
            let debugBrowser = browserDebugEnabled()
            if debugBrowser then
                let postBridgeProbe =
                    Js.Program.runPageScript """
try {
  var w = typeof window !== "undefined" ? window : null;
  var d = typeof document !== "undefined" ? document : null;
  "tw=" + (typeof window) +
  " td=" + (typeof document) +
  " tgd=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global") +
  " wd=" + (w && w.document === d) +
  " tb=" + (d && d.body ? typeof d.body : "no-body");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                let postBridgeProbeDesc =
                    if postBridgeProbe.IsUndefined then "undefined"
                    elif postBridgeProbe.IsString then Js.Runtime.NetRuntime.valueToString postBridgeProbe
                    else sprintf "bits=0x%X" (uint64 postBridgeProbe.Bits)
                eprintfn "[post-bridge] %s" postBridgeProbeDesc
            let ensureHiddenObjectBits (targetBits: int64) =
                let hiddenBits = Js.Runtime.NetRuntime.tryGetHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject
                if hiddenBits <> int64 Js.Value.Tagged.jsUndefined && hiddenBits <> 0L then hiddenBits
                else
                    let createdBits = int64 (Js.Compile.BridgeClass.createObject 4)
                    Js.Runtime.NetRuntime.setHiddenSlot targetBits Js.Runtime.NetRuntime.HiddenSlot.HiddenObject createdBits
                    Js.Compile.BridgeClass.syncAllocPtr()
                    createdBits
            let setBridgeCurrentScript (sourceUrlOpt: string option) =
                let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document"
                if documentBits <> int64 Js.Value.Tagged.jsUndefined && documentBits <> 0L then
                    let currentScriptBits =
                        match sourceUrlOpt with
                        | Some sourceUrl when not (String.IsNullOrEmpty sourceUrl) ->
                            let sourceUrlJson = System.Text.Json.JsonSerializer.Serialize(sourceUrl)
                            let probe =
                                sprintf "try { (function() { var target = %s; var list = null; try { list = document && document.scripts ? document.scripts : null; } catch (_e0) { list = null; } if (!list || typeof list.length !== 'number') return null; for (var i = 0; i < list.length; i++) { var s = list[i]; if (!s) continue; var cur = ''; try { cur = s.src ? ('' + s.src) : ''; } catch (_e1) { cur = ''; } if (cur === target) return s; } return null; })(); } catch (_e) { null; }" sourceUrlJson
                            int64 (Js.Program.runPageScript probe).Bits
                        | _ -> int64 Js.Value.Tagged.jsNull
                    Js.Runtime.NetRuntime.setHiddenSlot documentBits Js.Runtime.NetRuntime.HiddenSlot.DocumentCurrentScript currentScriptBits
            let setBridgeDocumentReadyState (state: string) =
                let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document"
                if documentBits <> int64 Js.Value.Tagged.jsUndefined && documentBits <> 0L then
                    let stateBits = int64 (Js.Runtime.Heap.get().AllocPermanentStringValue(state).Bits)
                    Js.Runtime.NetRuntime.setHiddenSlot documentBits Js.Runtime.NetRuntime.HiddenSlot.DocumentReadyState stateBits
            let hydrateDocumentStructureSlots () =
                let documentBits = Js.Runtime.NetRuntime.getGlobalProperty "document"
                if documentBits <> int64 Js.Value.Tagged.jsUndefined && documentBits <> 0L then
                    let loadSlot slot probe =
                        let bits = int64 (Js.Program.runPageScript probe).Bits
                        let valueBits =
                            if bits <> int64 Js.Value.Tagged.jsUndefined then bits
                            else int64 Js.Value.Tagged.jsNull
                        Js.Runtime.NetRuntime.setHiddenSlot documentBits slot valueBits
                    loadSlot Js.Runtime.NetRuntime.HiddenSlot.DocumentElementNode """try { (typeof document !== "undefined" && document && typeof document.querySelector === "function") ? document.querySelector("html") : null; } catch (_e) { null; }"""
                    loadSlot Js.Runtime.NetRuntime.HiddenSlot.DocumentHeadNode """try { (typeof document !== "undefined" && document && typeof document.querySelector === "function") ? document.querySelector("head") : null; } catch (_e) { null; }"""
                    loadSlot Js.Runtime.NetRuntime.HiddenSlot.DocumentBodyNode """try { (typeof document !== "undefined" && document && typeof document.querySelector === "function") ? document.querySelector("body") : null; } catch (_e) { null; }"""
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
            for i, (script, isModule, sourceUrl) in scripts |> List.indexed do
                try
                    setBridgeCurrentScript (Some sourceUrl)
                    Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
                    let scriptToRun = script
                    if ceNativeDefineBits = 0L then
                        installCustomElementNativeMethods jit
                    hydrateDocumentStructureSlots()
                    let result =
                        let sourceKind =
                            if isModule then "module" else "script"
                        let sourceSummary =
                            if String.IsNullOrEmpty sourceUrl then "<inline>"
                            else sourceUrl
                        eprintfn "[run-script#%d] start kind=%s url=%s len=%d" i sourceKind sourceSummary scriptToRun.Length
                        match scriptDumpDir with
                        | Some dir ->
                            let ext = if isModule then ".mjs" else ".js"
                            let path = Path.Combine(dir, sprintf "script-%02d%s" i ext)
                            File.WriteAllText(path, scriptToRun)
                            File.WriteAllText(Path.Combine(dir, sprintf "script-%02d.url" i), sourceSummary)
                        | None -> ()
                        if isModule then
                            let modules = Js.Compile.ModuleLoader.resolveModulesFromUrl sourceUrl script moduleFetcher
                            Js.Program.runModuleGraph modules
                        else
                            Js.Program.runPageScript scriptToRun
                    eprintfn "[run-script#%d] done" i
                    if ceNativeDefineBits = 0L then
                        installCustomElementNativeMethods jit
                    hydrateDocumentStructureSlots()
                    let diagCount = if debugBrowser then Js.IR.LowCodeGen.typeErrorDiagCount else 0
                    let diagCountRaw = if debugBrowser then Js.IR.LowCodeGen.getTypeErrorDiagCountRaw() else 0L
                    let abortCount = if debugBrowser then Js.IR.LowCodeGen.typeErrorAbortCount else 0
                    let twuCount = if debugBrowser then Js.IR.LowCodeGen.getThrowWithUnwindCount() else 0L
                    let twuValue = if debugBrowser then Js.IR.LowCodeGen.getThrowWithUnwindLastValue() else 0L
                    let twuSiteId = if debugBrowser then Js.IR.LowCodeGen.getThrowWithUnwindLastSiteId() else 0
                    let teUndefCtx = if debugBrowser then Js.Runtime.Context.readCtx64(int Js.Runtime.Context.ContextOffsets.TypeErrorUndefinedValue) else 0L
                    let twuChain = if debugBrowser then Js.IR.LowCodeGen.getThrowWithUnwindLastChain() else 0L
                    let twuAbort = if debugBrowser then Js.IR.LowCodeGen.getThrowWithUnwindTookAbort() else 0L
                    let tePropHash = if debugBrowser then Js.IR.LowCodeGen.getTypeErrorPropHash() else 0L
                    let teReason = if debugBrowser then Js.IR.LowCodeGen.getTypeErrorReason() else 0
                    let teAux = if debugBrowser then Js.IR.LowCodeGen.getTypeErrorAux() else 0L
                    if debugBrowser then
                        let tePropName =
                            match Js.Runtime.StructuredClone.tryGetPropertyName tePropHash with
                            | Some name -> name
                            | None when tePropHash = 0L -> "<unknown>"
                            | None -> sprintf "hash=0x%X" (uint64 tePropHash)
                        eprintfn "[post-script#%d] twu=%d twuVal=0x%X twuSite=%d teUndef=0x%X chain=0x%X abort=%d diagRaw=%d diagManaged=%d icAbort=%d prop='%s' propHash=0x%X reason=%d aux=0x%X" i twuCount (uint64 twuValue) twuSiteId (uint64 teUndefCtx) (uint64 twuChain) twuAbort diagCountRaw diagCount abortCount tePropName (uint64 tePropHash) teReason (uint64 teAux)
                    if debugBrowser && twuAbort <> 0L && twuValue = teUndefCtx then
                        let teRetAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                        eprintfn "[post-script#%d] twu-undef-ret=0x%X" i (uint64 teRetAddr)
                        match Js.IR.LowCodeGen.findLabelForAddressHook with
                        | Some hook ->
                            match hook teRetAddr with
                            | Some (label, _, _, delta) -> eprintfn "[post-script#%d] twu-undef-label='%s'+%d" i label delta
                            | None -> eprintfn "[post-script#%d] twu-undef-label-miss" i
                        | None -> ()
                        match Js.IR.LowCodeGen.findFuncLabelForAddressHook with
                        | Some hook ->
                            match hook teRetAddr with
                            | Some (func, _, _, _) -> eprintfn "[post-script#%d] twu-undef-func='%s'" i func
                            | None -> eprintfn "[post-script#%d] twu-undef-func-miss" i
                        | None -> ()
                    if debugBrowser && (i = 12 || i = 13 || i = 32) then
                        let describeBits (bits: int64) =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                            if v.IsUndefined then "undefined"
                            elif v.IsNull then "null"
                            elif v.IsFunction then "function"
                            elif v.IsString then "string"
                            elif v.IsArray then "array"
                            elif v.IsObject then "object"
                            elif v.IsDouble then "double"
                            elif v.IsInt32 then "int32"
                            else sprintf "bits=0x%X" (uint64 bits)
                        let gtSlot = Js.Runtime.Context.readCtx32 (int Js.Runtime.Context.ContextOffsets.GlobalThis)
                        if gtSlot <> 0 then
                            let gtPtr = nativeint (Js.Value.Tagged.heapAbsolute gtSlot)
                            let header = System.Runtime.InteropServices.Marshal.ReadInt32(gtPtr)
                            let headerTag = header &&& 0xFF
                            let shapeId = Js.Object.JsObject.readShapeId gtPtr
                            let tableBase = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTableBase)
                            let descAddr =
                                if tableBase <> 0L then
                                    nativeint (tableBase + ((shapeId >>> 8) * int64 Js.Runtime.Context.ShapeDescriptorSize))
                                else 0n
                            let propCount =
                                if descAddr <> 0n then System.Runtime.InteropServices.Marshal.ReadInt32(descAddr) else -1
                            let shapeCount = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
                            let props =
                                Js.Runtime.StructuredClone.enumerateNativeProperties(int64 shapeId)
                                |> List.truncate 20
                                |> List.map fst
                                |> String.concat ","
                            let gtWindow = Js.Runtime.NetRuntime.getGlobalProperty "window"
                            let gtDocument = Js.Runtime.NetRuntime.getGlobalProperty "document"
                            eprintfn "[post-script#%d] global hdr=0x%08X tag=%d shape=0x%X propCount=%d shapeCount=%d props=%s window=%s document=%s" i header headerTag shapeId propCount shapeCount props (describeBits gtWindow) (describeBits gtDocument)
                        eprintfn "[post-script#%d] src module=%b url=%s" i isModule sourceUrl
                    // Look up the function/IC that caused the last TypeError
                    if debugBrowser && diagCountRaw > 0L then
                        let preview =
                            let oneLine = script.Replace("\r", " ").Replace("\n", " ")
                            if oneLine.Length <= 180 then oneLine else oneLine.Substring(0, 180)
                        eprintfn "[post-script#%d] src module=%b url=%s" i isModule sourceUrl
                        eprintfn "[post-script#%d] preview %s" i preview
                        let teRetAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                        match Js.IR.LowCodeGen.findLabelForAddressHook with
                        | Some hook ->
                            match hook teRetAddr with
                            | Some (label, _, _, delta) -> eprintfn "[post-script#%d] TypeError IC: '%s'+%d" i label delta
                            | None -> eprintfn "[post-script#%d] TypeError retAddr=0x%X (no IC label)" i (uint64 teRetAddr)
                        | None -> ()
                        match Js.IR.LowCodeGen.findFuncLabelForAddressHook with
                        | Some hook ->
                            match hook teRetAddr with
                            | Some (func, _, _, _) -> eprintfn "[post-script#%d] TypeError in function: '%s'" i func
                            | None -> eprintfn "[post-script#%d] TypeError retAddr=0x%X (no func label)" i (uint64 teRetAddr)
                        | None -> ()
                    flushAndCollectConsole() |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
                    // Macrotask completions (timers/fetch/ws) should not be delivered
                    // between parser-blocking scripts. Keep the old eager drain behind
                    // an env gate for diagnostics; normal page load drains after parser
                    // completion/lifecycle dispatch below.
                    if drainAsyncAfterEachScript then
                        try
                            let mutable rounds = 0
                            let mutable keepFiring = true
                            while keepFiring && rounds < 20 do
                                rounds <- rounds + 1
                                sweepAsyncToRing() |> ignore
                                runTick()
                                Browser.NativeBridge.processMessages region handles |> ignore
                                // Check quiescence: IDB/PM queues empty + no pending fetches/WS
                                let idbDone = hiddenArrayPendingCount "idbPending" <= 0
                                let pmDone = hiddenArrayPendingCount "pmPending" <= 0
                                let fetchDone = not (hasPendingFetches())
                                let wsDone = not (hasPendingWebSocketEvents())
                                if idbDone && pmDone && fetchDone && wsDone then
                                    keepFiring <- false
                        with _ -> ()
                    flushAndCollectConsole() |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
                    setBridgeCurrentScript None
                with ex ->
                    setBridgeCurrentScript None
                    let preview =
                        let oneLine = script.Replace("\r", " ").Replace("\n", " ")
                        if oneLine.Length <= 240 then oneLine else oneLine.Substring(0, 240)
                    eprintfn "[js-bridge] script#%d error (module=%b url=%s): %s" i isModule sourceUrl ex.Message
                    eprintfn "[js-bridge] script#%d preview: %s" i preview
                    let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
                    let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
                    if retAddr <> 0L || propHash <> 0L then
                        let propName =
                            match Js.Runtime.StructuredClone.tryGetPropertyName propHash with
                            | Some name -> name
                            | None -> sprintf "hash=0x%X" (uint64 propHash)
                        eprintfn "[js-bridge] TypeError diag: retAddr=0x%X prop='%s' propHash=0x%X" retAddr propName (uint64 propHash)
            try
                let traceLifecycle = System.Environment.GetEnvironmentVariable("JS_TRACE_BRIDGE_LIFECYCLE") = "1"
                let lifecycleDispatchBits =
                    Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function(step) { try { switch (step | 0) { case 0: return bridgeDispatchEvent(window, Event('script-load-dpj', { bubbles: false, cancelable: false })); case 1: return bridgeDispatchEvent(document, Event('readystatechange', { bubbles: false, cancelable: false })); case 2: return bridgeDispatchEvent(document, Event('DOMContentLoaded', { bubbles: true, cancelable: false })); case 3: return bridgeDispatchEvent(window, Event('load', { bubbles: false, cancelable: false })); default: return true; } } catch (_lifecycle_dispatch_err) { return true; } })"
                let invokeLifecycleDispatch (step: int) =
                    let argsBits = Js.Runtime.ObjectDef.arrayValue [| Js.Value.Tagged.ofInt32 step |> fun v -> v.Bits |]
                    Js.Compile.Compile.invokeFnApplyManaged jit lifecycleDispatchBits (int64 Js.Value.Tagged.jsUndefined) argsBits
                    |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    |> ignore
                let runLifecycleStep (label: string) (step: int) =
                    if traceLifecycle || baselineV3 then eprintfn "[bridge-lifecycle] step %s start" label
                    invokeLifecycleDispatch step
                    if traceLifecycle || baselineV3 then eprintfn "[bridge-lifecycle] step %s done" label
                if baselineV3 then
                    runLifecycleStep "script-load-dpj" 0
                    setBridgeDocumentReadyState "interactive"
                    runLifecycleStep "interactive-ready" 1
                    runLifecycleStep "domcontentloaded" 2
                    setBridgeDocumentReadyState "complete"
                    runLifecycleStep "complete-ready" 1
                    runLifecycleStep "window-load" 3
                    ()
                else
                    if traceLifecycle then eprintfn "[bridge-lifecycle] dispatch start"
                    runLifecycleStep "script-load-dpj" 0
                    setBridgeDocumentReadyState "interactive"
                    runLifecycleStep "interactive-ready" 1
                    runLifecycleStep "domcontentloaded" 2
                    setBridgeDocumentReadyState "complete"
                    runLifecycleStep "complete-ready" 1
                    runLifecycleStep "window-load" 3
                    if traceLifecycle then eprintfn "[bridge-lifecycle] dispatch done"
                flushAndCollectConsole() |> ignore
                if traceLifecycle then eprintfn "[bridge-lifecycle] process messages start"
                Browser.NativeBridge.processMessages region handles |> ignore
                if traceLifecycle then eprintfn "[bridge-lifecycle] process messages done"
                let mutable rounds = 0
                let mutable keepFiring = true
                while keepFiring && rounds < 20 do
                    rounds <- rounds + 1
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d start" rounds
                    sweepAsyncToRing() |> ignore
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d tick start" rounds
                    runTick()
                    if traceLifecycle then eprintfn "[bridge-lifecycle] drain round %d process start" rounds
                    Browser.NativeBridge.processMessages region handles |> ignore
                    let idbDone = hiddenArrayPendingCount "idbPending" <= 0
                    let pmDone = hiddenArrayPendingCount "pmPending" <= 0
                    let fetchDone = not (hasPendingFetches())
                    let wsDone = not (hasPendingWebSocketEvents())
                    if traceLifecycle then
                        eprintfn "[bridge-lifecycle] drain round %d state idbDone=%b pmDone=%b fetchDone=%b wsDone=%b" rounds idbDone pmDone fetchDone wsDone
                    if idbDone && pmDone && fetchDone && wsDone then
                        keepFiring <- false
                flushAndCollectConsole() |> ignore
                if traceLifecycle then eprintfn "[bridge-lifecycle] final process start"
                Browser.NativeBridge.processMessages region handles |> ignore
                if traceLifecycle then eprintfn "[bridge-lifecycle] final process done"
                if System.Environment.GetEnvironmentVariable("JS_ASYNC_DEBUG") = "1" then
                    let postBridgeConsoleProbe = """
try {
  console.log("[post-bridge-probe] td=" + (typeof document) +
              " tw=" + (typeof window) +
              " twd=" + (typeof window !== "undefined" ? typeof window.document : "no-window") +
              " tgd=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global"));
} catch (e) {
  console.log("[post-bridge-probe] err:" + (e && e.message ? e.message : e));
}
"""
                    Js.Program.runPageScript postBridgeConsoleProbe |> ignore
                    flushAndCollectConsole() |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
            with ex ->
                eprintfn "[js-bridge] lifecycle dispatch error: %s" ex.Message
            Some { Region = region; Handles = handles }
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
        Browser.NativeBridge.sendCustomEvent bridge.Region 0 handle handle eventType "" |> ignore
        runTick()
        Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        onMutated ()
        Some (not lastEventDefaultPrevented)
    with ex ->
        eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
        Some true

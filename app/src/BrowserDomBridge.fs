module App.BrowserDomBridge

open System
open System.Globalization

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
/// Handles IDBKeyRange-like objects (with __lower, __upper, __lopen, __uopen, __only props)
/// or primitive values (treated as Only(key)).
let private jitToKeyRange (bits: int64) : Storage.StorageKey.KeyRange =
    let compressed = int32 bits
    if compressed = Js.Value.Tagged.jsNull || compressed = Js.Value.Tagged.jsUndefined then
        Storage.StorageKey.All
    else
        // Check if it's an IDBKeyRange-like object
        let only = readJsIntProp bits "__only"
        if only = 1 then
            match jitToDbKey compressed with
            | Some k -> Storage.StorageKey.Only k
            | None ->
                // Try reading __val property for IDBKeyRange.only()
                let valProp = readJsIntProp bits "__val"
                match jitToDbKey (int32 valProp) with
                | Some k -> Storage.StorageKey.Only k
                | None -> Storage.StorageKey.All
        else
            let hasLower = readJsIntProp bits "__hasLower"
            let hasUpper = readJsIntProp bits "__hasUpper"
            if hasLower = 1 && hasUpper = 1 then
                let lower = readJsIntProp bits "__lowerVal"
                let upper = readJsIntProp bits "__upperVal"
                let lopen = readJsIntProp bits "__lopen" <> 0
                let uopen = readJsIntProp bits "__uopen" <> 0
                match jitToDbKey (int32 lower), jitToDbKey (int32 upper) with
                | Some l, Some u -> Storage.StorageKey.Bound(l, u, lopen, uopen)
                | _ -> Storage.StorageKey.All
            elif hasLower = 1 then
                let lower = readJsIntProp bits "__lowerVal"
                let lopen = readJsIntProp bits "__lopen" <> 0
                match jitToDbKey (int32 lower) with
                | Some l -> Storage.StorageKey.LowerBound(l, lopen)
                | None -> Storage.StorageKey.All
            elif hasUpper = 1 then
                let upper = readJsIntProp bits "__upperVal"
                let uopen = readJsIntProp bits "__uopen" <> 0
                match jitToDbKey (int32 upper) with
                | Some u -> Storage.StorageKey.UpperBound(u, uopen)
                | None -> Storage.StorageKey.All
            else
                // Primitive value → Only(key)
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
/// Returns JS glue string that creates localStorage/sessionStorage objects.
/// Builtins survive resetForNavigation; the JS glue re-creates objects each time the bridge prelude runs.
let mutable private storageGlueCache : string = ""

let private registerStorageTrampolines (jit: Js.Asm.Jit.JitCompiler) (storage: Storage.StorageEngine.StorageEngine) (origin: string) : string =
    resetStorageHandles()
    if storageBuiltinsRegistered then storageGlueCache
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

    // JS glue: creates localStorage/sessionStorage objects with wrapper methods
    let glue = """
var localStorage = {
  getItem: function(k) { return $bc_ls_getItem(k); },
  setItem: function(k, v) { return $bc_ls_setItem(k, v); },
  removeItem: function(k) { return $bc_ls_removeItem(k); },
  clear: function() { return $bc_ls_clear(); },
  key: function(i) { return $bc_ls_key(i); }
};
Object.defineProperty(localStorage, "length", {
  get: function() { return $bc_ls_length(); },
  configurable: true
});
var sessionStorage = {
  getItem: function(k) { return $bc_ss_getItem(k); },
  setItem: function(k, v) { return $bc_ss_setItem(k, v); },
  removeItem: function(k) { return $bc_ss_removeItem(k); },
  clear: function() { return $bc_ss_clear(); },
  key: function(i) { return $bc_ss_key(i); }
};
Object.defineProperty(sessionStorage, "length", {
  get: function() { return $bc_ss_length(); },
  configurable: true
});
if (typeof window !== 'undefined') {
  window.localStorage = localStorage;
  window.sessionStorage = sessionStorage;
}
"""
    storageGlueCache <- glue
    glue

// ============================================================================
// Cookie builtins for document.cookie
// ============================================================================

let mutable private cookieBuiltinsRegistered = false
let mutable private cookieGlueCache : string = ""

/// Register document.cookie get/set builtins.
/// Returns JS glue for Object.defineProperty(document, "cookie", ...).
let private registerCookieTrampolines (jit: Js.Asm.Jit.JitCompiler) (storage: Storage.StorageEngine.StorageEngine) (origin: string) : string =
    if cookieBuiltinsRegistered then cookieGlueCache
    else
    cookieBuiltinsRegistered <- true
    let domString = Js.Compile.Compile.domString
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString
    let reg0 = Js.Compile.Compile.registerDomBuiltin0
    let reg1 = Js.Compile.Compile.registerDomBuiltin1

    // $bc_cookie_get() → returns formatted cookie string for current origin
    reg0 jit "bc_cookie_get" (Js.Compile.Compile.DomNullaryDelegate(fun () ->
        try
            let jar = Storage.StorageEngine.getCookieJar storage
            let secure = origin.StartsWith("https://")
            // httpOnly=false: JS cannot see httpOnly cookies
            let cookies = Storage.WebStorage.getCookies jar origin secure false
            let result = Storage.WebStorage.formatCookieHeader cookies
            domString result
        with _ -> domString ""))

    // $bc_cookie_set(cookieStr) → parse and store a cookie
    reg1 jit "bc_cookie_set" (Js.Compile.Compile.DomUnaryDelegate(fun cookieStr ->
        try
            let s = domValueToString cookieStr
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
                    // Also update HttpFetch cookie jar
                    Browser.HttpFetch.cookieJar <- Some updated
                | _ -> ()
            | None -> ()
            domUndefined()
        with _ -> domUndefined()))

    let glue = """
if (typeof document !== 'undefined') {
  Object.defineProperty(document, "cookie", {
    get: function() { return $bc_cookie_get(); },
    set: function(v) { $bc_cookie_set(v); },
    configurable: true
  });
}
"""
    cookieGlueCache <- glue
    glue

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

// ============================================================================
// Per-tab bridge state save/restore (for tab switching)
// ============================================================================

type TimerEntry = { Expiry: DateTime; IsInterval: bool; DelayMs: int }

// Mutable state for timers and fetches (referenced by BridgeTabState save/restore and later code)
let mutable private timerEntries = System.Collections.Generic.Dictionary<int, TimerEntry>()
let timerEntryCount () = timerEntries.Count
let mutable private fetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>()
let mutable private completedFetches = System.Collections.Generic.Queue<int * int * string>()
let mutable private totalTimersScheduled = 0
let mutable private totalTimersFired = 0
let mutable private totalFetchesStarted = 0
let mutable private totalFetchesCompleted = 0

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
    FetchTasks: System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>
    CompletedFetches: System.Collections.Generic.Queue<int * int * string>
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
    FetchTasks = fetchTasks
    CompletedFetches = completedFetches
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
    fetchTasks <- s.FetchTasks
    completedFetches <- s.CompletedFetches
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
    FetchTasks = System.Collections.Generic.Dictionary<int, System.Threading.Tasks.Task<int * string>>()
    CompletedFetches = System.Collections.Generic.Queue<int * int * string>()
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
    match Browser.CssParser.parseColorValue s with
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
    let ctx = Browser.Units.Context.defaults
    let mutable parentComputed = Map.empty
    let mutable result = Map.empty
    for n in chain do
        match n.kind with
        | Browser.MutableDom.ElementNode _ ->
            let elem = toShallowElement n
            let computed = Browser.Cascade.computeElementStyle ctx currentStylesheet elem parentComputed (Some n.interactiveState) None None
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
                | Some v -> domString (Browser.Cascade.valueToString v)
                | None -> domString ""
            | None -> domString ""
        | None -> domString ""))

// ============================================================================
// Timer queue (setTimeout / setInterval / requestAnimationFrame)
// ============================================================================

let mutable private timerBuiltinsRegistered = false

let resetTimers () =
    timerEntries.Clear()
    totalTimersScheduled <- 0
    totalTimersFired <- 0

/// Sweep expired timers into the Browser→JS ring buffer. Returns true if any written.
let sweepTimersToRing () : bool =
    match currentRegion with
    | None -> false
    | Some region ->
    if timerEntries.Count = 0 then false
    else
    let now = DateTime.UtcNow
    let fired = System.Collections.Generic.List<int>()
    for kv in timerEntries |> Seq.toList do
        if kv.Value.Expiry <= now then
            fired.Add(kv.Key)
    if fired.Count = 0 then false
    else
        let ts = float (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        for id in fired do
            let entry = timerEntries.[id]
            if entry.IsInterval then
                timerEntries.[id] <- { entry with Expiry = now.AddMilliseconds(float entry.DelayMs) }
            else
                timerEntries.Remove(id) |> ignore
            Browser.NativeBridge.sendTimerFired region id ts |> ignore
            totalTimersFired <- totalTimersFired + 1
        true

let private registerTimerTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if timerBuiltinsRegistered then ()
    else
    timerBuiltinsRegistered <- true
    let domUndefined = Js.Compile.Compile.domUndefined

    // $bc_timer_set(id, delay, isInterval)
    Js.Compile.Compile.registerDomBuiltin3 jit "bc_timer_set"
        (Js.Compile.Compile.DomTernaryDelegate(fun idBits delayBits repeatBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            let delayJv = Js.Value.Tagged.JsValue.FromBits(int32 delayBits)
            let delay = if delayJv.IsSmi then max 0 (delayJv.ToSmi()) else 0
            let repeatJv = Js.Value.Tagged.JsValue.FromBits(int32 repeatBits)
            let isRepeat = repeatJv.IsSmi && repeatJv.ToSmi() <> 0
            timerEntries.[id] <- { Expiry = DateTime.UtcNow.AddMilliseconds(float delay); IsInterval = isRepeat; DelayMs = delay }
            totalTimersScheduled <- totalTimersScheduled + 1
            domUndefined()))

    // $bc_timer_clear(id)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_timer_clear"
        (Js.Compile.Compile.DomUnaryDelegate(fun idBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            timerEntries.Remove(id) |> ignore
            domUndefined()))

// ============================================================================
// TextEncoder / TextDecoder builtins
// ============================================================================

let mutable private textEncodingBuiltinsRegistered = false

let private registerTextEncodingTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if textEncodingBuiltinsRegistered then ()
    else
    textEncodingBuiltinsRegistered <- true
    let domString = Js.Compile.Compile.domString
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_text_encode(str) → comma-separated decimal UTF-8 bytes
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_text_encode"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                let bytes = System.Text.Encoding.UTF8.GetBytes(s)
                if bytes.Length = 0 then domString ""
                else domString (String.concat "," (bytes |> Array.map (fun b -> string (int b))))
            with _ -> domString ""))

    // $bc_text_decode(csv) → decoded UTF-8 string from comma-separated bytes
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_text_decode"
        (Js.Compile.Compile.DomUnaryDelegate(fun csvBits ->
            try
                let csv = domValueToString csvBits
                if String.IsNullOrEmpty(csv) then domString ""
                else
                    let parts = csv.Split(',')
                    let bytes = parts |> Array.map (fun p -> byte (Int32.Parse(p.Trim())))
                    domString (System.Text.Encoding.UTF8.GetString(bytes))
            with _ -> domString ""))

// ============================================================================
// URI encoding/decoding builtins
// ============================================================================

let mutable private uriBuiltinsRegistered = false

let private registerUriTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if uriBuiltinsRegistered then ()
    else
    uriBuiltinsRegistered <- true
    let domString = Js.Compile.Compile.domString
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_encode_uri_component(str) → percent-encoded string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_encode_uri_component"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                domString (Uri.EscapeDataString(s))
            with _ -> domString ""))

    // $bc_decode_uri_component(str) → decoded string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_decode_uri_component"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                domString (Uri.UnescapeDataString(s))
            with _ -> domString ""))

    // $bc_encode_uri(str) → URI-encoded string (preserves reserved chars)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_encode_uri"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                // EscapeDataString encodes everything; we need to unescape reserved URI chars
                let encoded = Uri.EscapeDataString(s)
                encoded
                    .Replace("%3A", ":").Replace("%2F", "/").Replace("%3F", "?")
                    .Replace("%23", "#").Replace("%5B", "[").Replace("%5D", "]")
                    .Replace("%40", "@").Replace("%21", "!").Replace("%24", "$")
                    .Replace("%26", "&").Replace("%27", "'").Replace("%28", "(")
                    .Replace("%29", ")").Replace("%2A", "*").Replace("%2B", "+")
                    .Replace("%2C", ",").Replace("%3B", ";").Replace("%3D", "=")
                |> domString
            with _ -> domString ""))

    // $bc_decode_uri(str) → decoded URI string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_decode_uri"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                domString (Uri.UnescapeDataString(s))
            with _ -> domString ""))

// ============================================================================
// Date builtins
// ============================================================================

let mutable private dateBuiltinsRegistered = false

let private registerDateTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if dateBuiltinsRegistered then ()
    else
    dateBuiltinsRegistered <- true
    let domFloat = Js.Compile.Compile.domFloat
    let domString = Js.Compile.Compile.domString
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_date_now_ms() → current time in milliseconds since epoch
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_date_now_ms"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            let ms = float (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            domFloat ms))

    // $bc_date_parts(ms) → "year,month,day,hours,minutes,seconds,ms,dow,tzOffsetMin" (local time)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_parts"
        (Js.Compile.Compile.DomUnaryDelegate(fun msBits ->
            try
                let msStr = domValueToString msBits
                let ms = Double.Parse(msStr, Globalization.CultureInfo.InvariantCulture)
                let dto = DateTimeOffset.FromUnixTimeMilliseconds(int64 ms)
                let local = dto.ToLocalTime()
                let parts = sprintf "%d,%d,%d,%d,%d,%d,%d,%d,%d"
                                local.Year (local.Month - 1) local.Day
                                local.Hour local.Minute local.Second local.Millisecond
                                (int local.DayOfWeek) (int -local.Offset.TotalMinutes)
                domString parts
            with _ -> domString "1970,0,1,0,0,0,0,4,0"))

    // $bc_date_utc_parts(ms) → "year,month,day,hours,minutes,seconds,ms,dow" (UTC)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_utc_parts"
        (Js.Compile.Compile.DomUnaryDelegate(fun msBits ->
            try
                let msStr = domValueToString msBits
                let ms = Double.Parse(msStr, Globalization.CultureInfo.InvariantCulture)
                let dto = DateTimeOffset.FromUnixTimeMilliseconds(int64 ms)
                let utc = dto.UtcDateTime
                let parts = sprintf "%d,%d,%d,%d,%d,%d,%d,%d"
                                utc.Year (utc.Month - 1) utc.Day
                                utc.Hour utc.Minute utc.Second utc.Millisecond
                                (int utc.DayOfWeek)
                domString parts
            with _ -> domString "1970,0,1,0,0,0,0,4"))

    // $bc_date_make(y,m,d,h,mi,s,ms) → ms timestamp from local time parts
    // Args passed as comma-separated string: "year,month,day,hour,minute,second,ms"
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_make"
        (Js.Compile.Compile.DomUnaryDelegate(fun argsBits ->
            try
                let argsStr = domValueToString argsBits
                let parts = argsStr.Split(',') |> Array.map (fun s -> Int32.Parse(s.Trim()))
                let y = if parts.[0] >= 0 && parts.[0] <= 99 then 1900 + parts.[0] else parts.[0]
                let m = parts.[1] + 1  // JS months are 0-based
                let d = if parts.Length > 2 then parts.[2] else 1
                let h = if parts.Length > 3 then parts.[3] else 0
                let mi = if parts.Length > 4 then parts.[4] else 0
                let s = if parts.Length > 5 then parts.[5] else 0
                let ms = if parts.Length > 6 then parts.[6] else 0
                let dt = new DateTime(y, m, d, h, mi, s, ms, DateTimeKind.Local)
                let local = new DateTimeOffset(dt)
                let result = float (local.ToUnixTimeMilliseconds())
                domFloat result
            with _ -> domFloat nan))

    // $bc_date_parse(str) → ms timestamp from ISO 8601 or common date string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_parse"
        (Js.Compile.Compile.DomUnaryDelegate(fun strBits ->
            try
                let s = domValueToString strBits
                let style = Globalization.DateTimeStyles.RoundtripKind
                let dto = DateTimeOffset.Parse(s, Globalization.CultureInfo.InvariantCulture, style)
                let result = float (dto.ToUnixTimeMilliseconds())
                domFloat result
            with _ -> domFloat nan))

    // $bc_date_to_string(ms) → local date string like "Mon Jan 01 2024 12:00:00 GMT+0000"
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_to_string"
        (Js.Compile.Compile.DomUnaryDelegate(fun msBits ->
            try
                let msStr = domValueToString msBits
                let ms = Double.Parse(msStr, Globalization.CultureInfo.InvariantCulture)
                let dto = DateTimeOffset.FromUnixTimeMilliseconds(int64 ms).ToLocalTime()
                let dayNames = [| "Sun"; "Mon"; "Tue"; "Wed"; "Thu"; "Fri"; "Sat" |]
                let monthNames = [| "Jan"; "Feb"; "Mar"; "Apr"; "May"; "Jun"; "Jul"; "Aug"; "Sep"; "Oct"; "Nov"; "Dec" |]
                let tz = dto.Offset
                let sign = if tz < TimeSpan.Zero then "-" else "+"
                let tzStr = sprintf "GMT%s%02d%02d" sign (abs tz.Hours) tz.Minutes
                domString (sprintf "%s %s %02d %04d %02d:%02d:%02d %s"
                    dayNames.[int dto.DayOfWeek] monthNames.[dto.Month - 1] dto.Day dto.Year
                    dto.Hour dto.Minute dto.Second tzStr)
            with _ -> domString "Invalid Date"))

    // $bc_date_to_iso(ms) → ISO 8601 UTC string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_to_iso"
        (Js.Compile.Compile.DomUnaryDelegate(fun msBits ->
            try
                let msStr = domValueToString msBits
                let ms = Double.Parse(msStr, Globalization.CultureInfo.InvariantCulture)
                let dto = DateTimeOffset.FromUnixTimeMilliseconds(int64 ms)
                domString (dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))
            with _ -> domString "Invalid Date"))

    // $bc_date_to_utc_string(ms) → UTC date string like "Mon, 01 Jan 2024 12:00:00 GMT"
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_date_to_utc_string"
        (Js.Compile.Compile.DomUnaryDelegate(fun msBits ->
            try
                let msStr = domValueToString msBits
                let ms = Double.Parse(msStr, Globalization.CultureInfo.InvariantCulture)
                let dto = DateTimeOffset.FromUnixTimeMilliseconds(int64 ms)
                domString (dto.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss", Globalization.CultureInfo.InvariantCulture) + " GMT")
            with _ -> domString "Invalid Date"))

// ============================================================================
// Fetch async (fetch() with background HTTP)
// ============================================================================

let mutable private fetchBuiltinsRegistered = false

let resetFetches () =
    fetchTasks.Clear()
    completedFetches.Clear()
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
        // consumed by $bc_ws_event_data() which JS calls from __Tick().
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

let private registerFetchTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if fetchBuiltinsRegistered then ()
    else
    fetchBuiltinsRegistered <- true
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_fetch_start(id, url, optsJson) — optsJson encodes method/headers/body
    Js.Compile.Compile.registerDomBuiltin3 jit "bc_fetch_start"
        (Js.Compile.Compile.DomTernaryDelegate(fun idBits urlBits optsBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            let url = domValueToString urlBits
            let optsJson = try domValueToString optsBits with _ -> "{}"
            // Parse simple fetch options from JSON-like string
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
            // Parse headers object: simple extraction of "key":"value" pairs from "headers":{...}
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
            let task = System.Threading.Tasks.Task.Run(fun () ->
                try
                    if httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && List.isEmpty headers && body.IsNone then
                        let content = Browser.HttpFetch.fetchString url
                        (200, content)
                    else
                        Browser.HttpFetch.fetchWithOptions url httpMethod headers body
                with ex ->
                    (0, ex.Message))
            fetchTasks.[id] <- task
            totalFetchesStarted <- totalFetchesStarted + 1
            domUndefined()))

    // $bc_fetch_poll() -> next completed fetch id, or 0
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_fetch_poll"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            if completedFetches.Count > 0 then
                let (id, _, _) = completedFetches.Peek()
                domInt id
            else domInt 0))

    // $bc_fetch_status(id) -> HTTP status of front completed fetch
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_fetch_status"
        (Js.Compile.Compile.DomUnaryDelegate(fun _idBits ->
            if completedFetches.Count > 0 then
                let (_, status, _) = completedFetches.Peek()
                domInt status
            else domInt 0))

    // $bc_fetch_body(id) -> body of front completed fetch, dequeues it
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_fetch_body"
        (Js.Compile.Compile.DomUnaryDelegate(fun _idBits ->
            if completedFetches.Count > 0 then
                let (_, _, body) = completedFetches.Dequeue()
                domString body
            else domString ""))

// ============================================================================
// WebAssembly builtins
// ============================================================================

let mutable private wasmBuiltinsRegistered = false

let resetWasmInstances () =
    // Free pinned memory for each instance
    for kv in wasmInstances do
        match kv.Value.Runtime with
        | Some rt -> WasmEngine.Compile.freeRuntime rt
        | None -> ()
    wasmInstances.Clear()
    nextWasmInstanceId <- 1

let mutable private wasmByteBuffer = ResizeArray<byte>()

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

let private registerWasmTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if wasmBuiltinsRegistered then ()
    else
    wasmBuiltinsRegistered <- true
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_wasm_instantiate(url) -> instanceId or 0 on failure
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_wasm_instantiate"
        (Js.Compile.Compile.DomUnaryDelegate(fun urlBits ->
            try
                let url = domValueToString urlBits
                let (wasmBytes, _) = Browser.HttpFetch.fetchBytesWithContentType url
                wasmByteBuffer.Clear()
                wasmByteBuffer.AddRange(wasmBytes)
                domInt (compileWasmFromBuffer jit)
            with ex ->
                eprintfn "[WASM] instantiate failed: %s" ex.Message
                domInt 0))

    // $bc_wasm_push_byte(byteValue) -> undefined
    // Push a byte to the WASM byte buffer
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_wasm_push_byte"
        (Js.Compile.Compile.DomUnaryDelegate(fun byteBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 byteBits)
            let b = if jv.IsSmi then byte (jv.ToSmi() &&& 0xFF) else 0uy
            wasmByteBuffer.Add(b)
            domUndefined()))

    // $bc_wasm_compile() -> instanceId or 0 on failure
    // Compile the accumulated byte buffer into a WASM instance
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_wasm_compile"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            domInt (compileWasmFromBuffer jit)))

    // $bc_wasm_set_arg(index, value) -> undefined
    // Stores raw JIT value bits; bc_wasm_call converts based on WASM param types
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_wasm_set_arg"
        (Js.Compile.Compile.DomBinaryDelegate(fun indexBits valueBits ->
            let idxJv = Js.Value.Tagged.JsValue.FromBits(int32 indexBits)
            let idx = if idxJv.IsSmi then idxJv.ToSmi() else 0
            if idx >= 0 && idx < wasmCallArgs.Length then
                wasmCallArgs.[idx] <- valueBits  // Store raw JIT value
            domUndefined()))

    // $bc_wasm_call(instanceId) -> result (SMI for i32, float for f64)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_wasm_call"
        (Js.Compile.Compile.DomUnaryDelegate(fun idBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            match wasmInstances.TryGetValue(id) with
            | true, inst ->
                try
                    // Extract funcIdx from slot 0 (always an Smi)
                    let slot0Jv = Js.Value.Tagged.JsValue.FromBits(int32 wasmCallArgs.[0])
                    let funcIdx = if slot0Jv.IsSmi then slot0Jv.ToSmi() else 0
                    wasmCallArgs.[0] <- int64 funcIdx  // Store as raw int for dispatch

                    // Look up function type for param/return conversion
                    let funcType = Map.tryFind funcIdx inst.FuncTypes

                    // Convert args from JIT values to WASM values based on param types
                    match funcType with
                    | Some ft ->
                        for i in 0..ft.Params.Length-1 do
                            let rawBits = wasmCallArgs.[i+1]
                            match ft.Params.[i] with
                            | WasmEngine.Ast.F64 | WasmEngine.Ast.F32 ->
                                // Float param: extract double from JIT value, store as IEEE 754 bits
                                let d = Js.Compile.Compile.domValueToFloat64 rawBits
                                wasmCallArgs.[i+1] <- System.BitConverter.DoubleToInt64Bits(d)
                            | WasmEngine.Ast.I32 | WasmEngine.Ast.I64 ->
                                // Integer param: extract int from JIT value
                                let jv = Js.Value.Tagged.JsValue.FromBits(int32 rawBits)
                                wasmCallArgs.[i+1] <- if jv.IsSmi then int64 (jv.ToSmi()) else 0L
                    | None -> ()

                    let result = WasmEngine.Compile.run inst.CompiledFunc Js.Runtime.Context.contextPtr

                    // Convert result based on return type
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
                        domInt (int result)
                with ex ->
                    eprintfn "[WASM] call failed: %s" ex.Message
                    domInt 0
            | false, _ -> domInt 0))

    // $bc_wasm_export_count(instanceId) -> number of exported functions
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_wasm_export_count"
        (Js.Compile.Compile.DomUnaryDelegate(fun idBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            match wasmInstances.TryGetValue(id) with
            | true, inst -> domInt inst.Exports.Length
            | false, _ -> domInt 0))

    // $bc_wasm_export_name(instanceId, index) -> export name
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_wasm_export_name"
        (Js.Compile.Compile.DomBinaryDelegate(fun idBits indexBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            let idxJv = Js.Value.Tagged.JsValue.FromBits(int32 indexBits)
            let idx = if idxJv.IsSmi then idxJv.ToSmi() else 0
            match wasmInstances.TryGetValue(id) with
            | true, inst when idx >= 0 && idx < inst.Exports.Length ->
                let (name, _) = inst.Exports.[idx]
                domString name
            | _ -> domString ""))

    // $bc_wasm_export_idx(instanceId, index) -> funcIdx for that export
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_wasm_export_idx"
        (Js.Compile.Compile.DomBinaryDelegate(fun idBits indexBits ->
            let idJv = Js.Value.Tagged.JsValue.FromBits(int32 idBits)
            let id = if idJv.IsSmi then idJv.ToSmi() else 0
            let idxJv = Js.Value.Tagged.JsValue.FromBits(int32 indexBits)
            let idx = if idxJv.IsSmi then idxJv.ToSmi() else 0
            match wasmInstances.TryGetValue(id) with
            | true, inst when idx >= 0 && idx < inst.Exports.Length ->
                let (_, funcIdx) = inst.Exports.[idx]
                domInt funcIdx
            | _ -> domInt 0))

    // $bc_register_global(name, value) -> undefined
    // Sets property directly on globalThis without going through var hoisting
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_register_global"
        (Js.Compile.Compile.DomBinaryDelegate(fun nameBits valueBits ->
            let name = domValueToString nameBits
            if name <> "" then
                Js.Runtime.NetRuntime.setGlobal name (int64 (int32 valueBits))
                Js.Runtime.NetRuntime.setGlobalProperty name (int64 (int32 valueBits))
            domUndefined()))

// ============================================================================
// WebSocket builtins
// ============================================================================

let mutable private wsBuiltinsRegistered = false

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

/// The single JS entry point for async event processing.
/// Calls __Tick() which polls the ring and dispatches events.
let runTick () =
    try
        Js.Program.runWithBuiltinAccess "__Tick();" |> ignore
    with _ -> ()

let private registerRingEventBuiltins (jit: Js.Asm.Jit.JitCompiler) : unit =
    if ringBuiltinsRegistered then ()
    else
    ringBuiltinsRegistered <- true
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString
    let domFloat = Js.Compile.Compile.domFloat

    // $bc_ev_poll() -> eventType SMI (0=nothing)
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ev_poll"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            match currentRegion with
            | None ->
                currentPayload <- [||]
                domInt 0
            | Some region ->
                match Browser.NativeBridge.readNextBrowserToJsEvent region with
                | Some (eventType, payload) ->
                    currentPayload <- payload
                    domInt (int eventType)
                | None ->
                    currentPayload <- [||]
                    domInt 0))

    // $bc_ev_i32(offset) -> int32 at byte offset in current payload
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ev_i32"
        (Js.Compile.Compile.DomUnaryDelegate(fun offsetBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 offsetBits)
            let offset = if jv.IsSmi then jv.ToSmi() else 0
            if offset >= 0 && offset + 4 <= currentPayload.Length then
                let v = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(currentPayload, offset, 4))
                domInt v
            else domInt 0))

    // $bc_ev_u16(offset) -> uint16 at byte offset in current payload
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ev_u16"
        (Js.Compile.Compile.DomUnaryDelegate(fun offsetBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 offsetBits)
            let offset = if jv.IsSmi then jv.ToSmi() else 0
            if offset >= 0 && offset + 2 <= currentPayload.Length then
                let v = System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2))
                domInt (int v)
            else domInt 0))

    // $bc_ev_f32(offset) -> float32 at byte offset in current payload
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ev_f32"
        (Js.Compile.Compile.DomUnaryDelegate(fun offsetBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 offsetBits)
            let offset = if jv.IsSmi then jv.ToSmi() else 0
            if offset >= 0 && offset + 4 <= currentPayload.Length then
                let v = System.Runtime.InteropServices.MemoryMarshal.Read<float32>(System.ReadOnlySpan(currentPayload, offset, 4))
                domFloat (float v)
            else domFloat 0.0))

    // $bc_ev_f64(offset) -> float64 at byte offset in current payload
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ev_f64"
        (Js.Compile.Compile.DomUnaryDelegate(fun offsetBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 offsetBits)
            let offset = if jv.IsSmi then jv.ToSmi() else 0
            if offset >= 0 && offset + 8 <= currentPayload.Length then
                let v = System.Runtime.InteropServices.MemoryMarshal.Read<float>(System.ReadOnlySpan(currentPayload, offset, 8))
                domFloat v
            else domFloat 0.0))

    // $bc_ev_str(offset) -> length-prefixed UTF-8 string from payload
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ev_str"
        (Js.Compile.Compile.DomUnaryDelegate(fun offsetBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 offsetBits)
            let offset = if jv.IsSmi then jv.ToSmi() else 0
            if offset >= 0 && offset + 2 <= currentPayload.Length then
                let len = int (System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(currentPayload, offset, 2)))
                if offset + 2 + len <= currentPayload.Length then
                    let s = System.Text.Encoding.UTF8.GetString(currentPayload, offset + 2, len)
                    domString s
                else domString ""
            else domString ""))

    // $bc_ev_set_cancelled() -> sets lastEventDefaultPrevented flag
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ev_set_cancelled"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            lastEventDefaultPrevented <- true
            domInt 0))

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
                let (bytes, _ct) = Browser.HttpFetch.fetchBytesWithContentType url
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

let private registerWebSocketTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if wsBuiltinsRegistered then ()
    else
    wsBuiltinsRegistered <- true
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString

    // $bc_ws_open(url, protocols) -> handle
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_ws_open"
        (Js.Compile.Compile.DomBinaryDelegate(fun urlBits protocolsBits ->
            let url = domValueToString urlBits
            let protocols = try domValueToString protocolsBits with _ -> ""
            let id = nextWsId
            nextWsId <- nextWsId + 1
            let cts = new System.Threading.CancellationTokenSource()
            let ws = new System.Net.WebSockets.ClientWebSocket()
            if protocols <> "" then
                for p in protocols.Split(',') do
                    let p = p.Trim()
                    if p <> "" then ws.Options.AddSubProtocol(p)
            let conn = { Socket = ws; Url = url; Protocols = ""; CancelSource = cts }
            wsConnections.[id] <- conn
            // Start connect + receive loop as background task
            let wsId = id
            System.Threading.Tasks.Task.Run(fun () ->
                task {
                    try
                        let uri = System.Uri(url)
                        do! ws.ConnectAsync(uri, cts.Token)
                        conn.Protocols <- if ws.SubProtocol <> null then ws.SubProtocol else ""
                        wsEvents.Enqueue((wsId, WsOpen))
                        // Receive loop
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
                                    // Binary frames: skip for now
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
            domInt id))

    // $bc_ws_send(handle, data)
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_ws_send"
        (Js.Compile.Compile.DomBinaryDelegate(fun handleBits dataBits ->
            let hJv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if hJv.IsSmi then hJv.ToSmi() else 0
            let data = domValueToString dataBits
            match wsConnections.TryGetValue(handle) with
            | true, conn ->
                try
                    let bytes = System.Text.Encoding.UTF8.GetBytes(data)
                    let seg = System.ArraySegment<byte>(bytes)
                    conn.Socket.SendAsync(seg, System.Net.WebSockets.WebSocketMessageType.Text, true, conn.CancelSource.Token)
                        .GetAwaiter().GetResult()
                with _ -> ()
            | _ -> ()
            domUndefined()))

    // $bc_ws_close(handle, code)
    Js.Compile.Compile.registerDomBuiltin2 jit "bc_ws_close"
        (Js.Compile.Compile.DomBinaryDelegate(fun handleBits codeBits ->
            let hJv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if hJv.IsSmi then hJv.ToSmi() else 0
            let cJv = Js.Value.Tagged.JsValue.FromBits(int32 codeBits)
            let code = if cJv.IsSmi then cJv.ToSmi() else 1000
            match wsConnections.TryGetValue(handle) with
            | true, conn ->
                // Start async close — the receive loop will pick up the close frame
                // and enqueue WsClose, so we don't enqueue one here
                System.Threading.Tasks.Task.Run(fun () ->
                    task {
                        try
                            let statusCode = enum<System.Net.WebSockets.WebSocketCloseStatus>(code)
                            do! conn.Socket.CloseAsync(statusCode, "", conn.CancelSource.Token)
                        with _ -> ()
                    } |> ignore) |> ignore
            | _ -> ()
            domUndefined()))

    // $bc_ws_poll() -> handle of front event, or 0
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ws_poll"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            match wsEvents.TryPeek() with
            | true, (handle, _) -> domInt handle
            | _ -> domInt 0))

    // $bc_ws_event_type() -> 1=open, 2=message, 3=close, 4=error
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ws_event_type"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            match wsEvents.TryPeek() with
            | true, (_, WsOpen) -> domInt 1
            | true, (_, WsMessage _) -> domInt 2
            | true, (_, WsClose _) -> domInt 3
            | true, (_, WsError _) -> domInt 4
            | _ -> domInt 0))

    // $bc_ws_event_code() -> close status code from front event
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ws_event_code"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            match wsEvents.TryPeek() with
            | true, (_, WsClose(code, _)) -> domInt code
            | _ -> domInt 0))

    // $bc_ws_event_data() -> dequeue front event, return data/reason string
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_ws_event_data"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            match wsEvents.TryDequeue() with
            | true, (_, WsMessage data) -> domString data
            | true, (_, WsClose(_, reason)) -> domString reason
            | true, (_, WsError msg) -> domString msg
            | true, (_, WsOpen) -> domString ""
            | _ -> domString ""))

    // $bc_ws_state(handle) -> JS readyState (0=CONNECTING, 1=OPEN, 2=CLOSING, 3=CLOSED)
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ws_state"
        (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
            let hJv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if hJv.IsSmi then hJv.ToSmi() else 0
            match wsConnections.TryGetValue(handle) with
            | true, conn ->
                let state =
                    match conn.Socket.State with
                    | System.Net.WebSockets.WebSocketState.Connecting -> 0
                    | System.Net.WebSockets.WebSocketState.Open -> 1
                    | System.Net.WebSockets.WebSocketState.CloseSent -> 2
                    | System.Net.WebSockets.WebSocketState.CloseReceived -> 2
                    | System.Net.WebSockets.WebSocketState.Closed -> 3
                    | System.Net.WebSockets.WebSocketState.Aborted -> 3
                    | _ -> 3
                domInt state
            | _ -> domInt 3))

    // $bc_ws_protocol(handle) -> negotiated sub-protocol string
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_ws_protocol"
        (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
            let hJv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
            let handle = if hJv.IsSmi then hJv.ToSmi() else 0
            match wsConnections.TryGetValue(handle) with
            | true, conn -> domString conn.Protocols
            | _ -> domString ""))

// ============================================================================
// performance.now() and crypto.getRandomValues() builtins
// ============================================================================

let mutable private perfBuiltinsRegistered = false
let private perfStopwatch = System.Diagnostics.Stopwatch()

let private registerPerfCryptoTrampolines (jit: Js.Asm.Jit.JitCompiler) : unit =
    if perfBuiltinsRegistered then ()
    else
    perfBuiltinsRegistered <- true
    if not perfStopwatch.IsRunning then perfStopwatch.Start()
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString

    // $bc_perf_now() -> float ms since page load
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_perf_now"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            let ms = perfStopwatch.Elapsed.TotalMilliseconds
            Js.Compile.Compile.domFloat ms))

    // $bc_diag_buf() -> returns last TypeError property hash (SMI) for debugging
    Js.Compile.Compile.registerDomBuiltin0 jit "bc_diag_buf"
        (Js.Compile.Compile.DomNullaryDelegate(fun () ->
            let retAddr = Js.IR.LowCodeGen.getTypeErrorRetAddr()
            let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
            eprintfn "[diag] TypeError diagBuf: retAddr=0x%X propHash=0x%X" retAddr propHash
            domInt (int propHash)))

    // $bc_crypto_random(count) -> comma-separated random bytes
    Js.Compile.Compile.registerDomBuiltin1 jit "bc_crypto_random"
        (Js.Compile.Compile.DomUnaryDelegate(fun countBits ->
            let jv = Js.Value.Tagged.JsValue.FromBits(int32 countBits)
            let count = if jv.IsSmi then jv.ToSmi() else 0
            if count <= 0 then domInt 0
            else
                let bytes = Array.zeroCreate<byte> count
                System.Security.Cryptography.RandomNumberGenerator.Fill(bytes)
                let csv = System.String.Join(",", bytes |> Array.map (fun b -> string (int b)))
                domString csv))

// ============================================================================
// IndexedDB simple builtins (delegate + JS prelude pattern)
// ============================================================================

let mutable private idbBuiltinsRegistered = false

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
    let heap = Js.Runtime.Heap.get()
    Js.Compile.BridgeClass.syncHeapFromContext()
    let arrPtr = heap.AllocRaw(8 + elements.Length * 4)
    // Array header: [tag:8|magic:8|length:16] at offset 0, companion at offset 4
    // length = number of elements (GC adds +1 for companion slot separately)
    let header = 4 ||| (0x42 <<< 8) ||| (elements.Length <<< 16)
    System.Runtime.InteropServices.Marshal.WriteInt32(arrPtr, header)
    System.Runtime.InteropServices.Marshal.WriteInt32(arrPtr + 4n, 0)  // no companion
    for i in 0..elements.Length-1 do
        System.Runtime.InteropServices.Marshal.WriteInt32(arrPtr + nativeint (8 + i * 4), elements.[i])
    let arrBits = int32 (int64 arrPtr - int64 Js.Value.Tagged.heapBase)
    Js.Compile.BridgeClass.syncAllocPtr()
    int64 arrBits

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
                let results = Browser.Query.getElementsByClassName root className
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
                let results = Browser.Query.getElementsByTagName root tagName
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
                let results = Browser.Query.querySelectorAll root selector
                bulkQueryCollect 0 results
            | None ->
                Js.Compile.BridgeClass.syncHeapFromContext()
                buildJsArray []
        with _ ->
            Js.Compile.BridgeClass.syncHeapFromContext()
            buildJsArray []))

let private registerIdbTrampolines (jit: Js.Asm.Jit.JitCompiler) (storage: Storage.StorageEngine.StorageEngine) (origin: string) : unit =
    if idbBuiltinsRegistered then ()
    else
    idbBuiltinsRegistered <- true
    // Register property names that StructuredClone needs for IDB option objects
    for name in ["keyPath"; "autoIncrement"; "__h"; "__txh"; "__dbh";
                  "__only"; "__val"; "__hasLower"; "__hasUpper"; "__lowerVal"; "__upperVal"; "__lopen"; "__uopen";
                  "__ov"; "__nv"; "__new"] do
        Js.Runtime.StructuredClone.registerPropertyName name
    let domInt = Js.Compile.Compile.domInt
    let domString = Js.Compile.Compile.domString
    let domNull = Js.Compile.Compile.domNull
    let domUndefined = Js.Compile.Compile.domUndefined
    let domValueToString = Js.Compile.Compile.domValueToString
    let domValueToFloat64 = Js.Compile.Compile.domValueToFloat64
    let reg0 = Js.Compile.Compile.registerDomBuiltin0
    let reg1 = Js.Compile.Compile.registerDomBuiltin1
    let reg2 = Js.Compile.Compile.registerDomBuiltin2
    let reg3 = Js.Compile.Compile.registerDomBuiltin3

    // ---- Database operations ----

    // $bc_idb_open(name, version) → object with __h, __new, __ov, __nv, __txh
    reg2 jit "bc_idb_open" (Js.Compile.Compile.DomBinaryDelegate(fun nameVal versionVal ->
        try
            let dbName = domValueToString nameVal
            let versionF = domValueToFloat64 versionVal
            let version = if System.Double.IsNaN(versionF) || versionF < 1.0 then 1 else int versionF
            let baseDir = storage.BaseDir
            let db, isNew, oldVersion =
                match Storage.IndexedDb.loadDatabase baseDir origin dbName with
                | Some existing ->
                    if existing.Meta.Version < version then
                        (existing, true, existing.Meta.Version)
                    else
                        (existing, false, existing.Meta.Version)
                | None ->
                    let newDb = Storage.IndexedDb.createDatabase baseDir origin dbName version
                    (newDb, true, 0)
            let dbHandle = allocIdbHandle()
            idbDatabases.[dbHandle] <- db
            // Build result object: { __h: dbHandle, __new: bool, __ov: oldVer, __nv: newVer, __txh: txHandle }
            let obj = Js.Compile.BridgeClass.createObject 8
            Js.Compile.BridgeClass.setProperty obj "__h" (Js.Value.Tagged.mkSmi dbHandle)
            if isNew then
                db.Meta <- { db.Meta with Version = version }
                let storeNames = db.Meta.ObjectStores |> Map.toList |> List.map fst
                let tx = Storage.IndexedDb.startTransaction db storeNames Storage.IndexedDb.VersionChange
                let txHandle = allocIdbHandle()
                idbTransactions.[txHandle] <- tx
                Js.Compile.BridgeClass.setProperty obj "__new" Js.Value.Tagged.jsTrue
                Js.Compile.BridgeClass.setProperty obj "__ov" (Js.Value.Tagged.mkSmi oldVersion)
                Js.Compile.BridgeClass.setProperty obj "__nv" (Js.Value.Tagged.mkSmi version)
                Js.Compile.BridgeClass.setProperty obj "__txh" (Js.Value.Tagged.mkSmi txHandle)
            else
                Js.Compile.BridgeClass.setProperty obj "__new" Js.Value.Tagged.jsFalse
            Js.Compile.BridgeClass.syncAllocPtr()
            int64 obj
        with ex ->
            eprintfn "[idb] open error: %A" ex.Message
            int64 Js.Value.Tagged.jsNull))

    // $bc_idb_db_close(dbHandle) → undefined
    reg1 jit "bc_idb_db_close" (Js.Compile.Compile.DomUnaryDelegate(fun handleVal ->
        try
            let handle = int (domValueToFloat64 handleVal)
            idbDatabases.Remove(handle) |> ignore
        with _ -> ()
        domUndefined()))

    // $bc_idb_db_name(dbHandle) → string
    reg1 jit "bc_idb_db_name" (Js.Compile.Compile.DomUnaryDelegate(fun handleVal ->
        try
            let handle = int (domValueToFloat64 handleVal)
            match idbDatabases.TryGetValue(handle) with
            | true, db -> domString db.Meta.Name
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_db_version(dbHandle) → SMI
    reg1 jit "bc_idb_db_version" (Js.Compile.Compile.DomUnaryDelegate(fun handleVal ->
        try
            let handle = int (domValueToFloat64 handleVal)
            match idbDatabases.TryGetValue(handle) with
            | true, db -> domInt db.Meta.Version
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_db_store_names(dbHandle) → JS array of strings
    reg1 jit "bc_idb_db_store_names" (Js.Compile.Compile.DomUnaryDelegate(fun handleVal ->
        try
            let handle = int (domValueToFloat64 handleVal)
            match idbDatabases.TryGetValue(handle) with
            | true, db ->
                let names = db.Meta.ObjectStores |> Map.toList |> List.map fst
                let elems = names |> List.map (fun n -> int32 (domString n))
                buildJsArray elems
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_create_store(dbHandle, name, optsObj) → storeHandle:SMI
    reg3 jit "bc_idb_create_store" (Js.Compile.Compile.DomTernaryDelegate(fun dbHandleVal nameVal optsVal ->
        try
            let dbHandle = int (domValueToFloat64 dbHandleVal)
            let storeName = domValueToString nameVal
            let keyPath = readJsStringProp optsVal "keyPath"
            let autoIncrement = readJsBoolProp optsVal "autoIncrement"
            // Find versionchange tx for this DB
            let txOpt = idbTransactions |> Seq.tryFind (fun kv ->
                kv.Value.Db.Meta.Name = (match idbDatabases.TryGetValue(dbHandle) with true, d -> d.Meta.Name | _ -> "") &&
                kv.Value.Mode = Storage.IndexedDb.VersionChange)
            match txOpt with
            | Some kv ->
                match Storage.IndexedDb.createObjectStore kv.Value storeName keyPath autoIncrement with
                | Ok () ->
                    let storeHandle = allocIdbHandle()
                    idbObjectStores.[storeHandle] <- (kv.Key, storeName)
                    domInt storeHandle
                | Error _ -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_delete_store(dbHandle, name) → undefined
    reg2 jit "bc_idb_delete_store" (Js.Compile.Compile.DomBinaryDelegate(fun dbHandleVal nameVal ->
        try
            let dbHandle = int (domValueToFloat64 dbHandleVal)
            let storeName = domValueToString nameVal
            let txOpt = idbTransactions |> Seq.tryFind (fun kv ->
                kv.Value.Db.Meta.Name = (match idbDatabases.TryGetValue(dbHandle) with true, d -> d.Meta.Name | _ -> "") &&
                kv.Value.Mode = Storage.IndexedDb.VersionChange)
            match txOpt with
            | Some kv -> Storage.IndexedDb.deleteObjectStore kv.Value storeName |> ignore
            | None -> ()
        with _ -> ()
        domUndefined()))

    // ---- Transaction operations ----

    // $bc_idb_tx(dbHandle, stores, mode) → txHandle:SMI
    reg3 jit "bc_idb_tx" (Js.Compile.Compile.DomTernaryDelegate(fun dbHandleVal storesVal modeVal ->
        try
            let dbHandle = int (domValueToFloat64 dbHandleVal)
            match idbDatabases.TryGetValue(dbHandle) with
            | true, db ->
                let storeNames = parseStoreNames storesVal
                let mode =
                    let modeStr = domValueToString modeVal
                    match modeStr with
                    | "readwrite" -> Storage.IndexedDb.ReadWrite
                    | "versionchange" -> Storage.IndexedDb.VersionChange
                    | _ -> Storage.IndexedDb.ReadOnly
                let tx = Storage.IndexedDb.startTransaction db storeNames mode
                let txHandle = allocIdbHandle()
                idbTransactions.[txHandle] <- tx
                domInt txHandle
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_tx_commit(txHandle) → undefined
    reg1 jit "bc_idb_tx_commit" (Js.Compile.Compile.DomUnaryDelegate(fun txHandleVal ->
        try
            let txHandle = int (domValueToFloat64 txHandleVal)
            match idbTransactions.TryGetValue(txHandle) with
            | true, tx -> Storage.IndexedDb.commit tx |> ignore
            | _ -> ()
        with _ -> ()
        domUndefined()))

    // $bc_idb_tx_abort(txHandle) → undefined
    reg1 jit "bc_idb_tx_abort" (Js.Compile.Compile.DomUnaryDelegate(fun txHandleVal ->
        try
            let txHandle = int (domValueToFloat64 txHandleVal)
            match idbTransactions.TryGetValue(txHandle) with
            | true, tx -> Storage.IndexedDb.abort tx
            | _ -> ()
        with _ -> ()
        domUndefined()))

    // $bc_idb_tx_mode(txHandle) → string
    reg1 jit "bc_idb_tx_mode" (Js.Compile.Compile.DomUnaryDelegate(fun txHandleVal ->
        try
            let txHandle = int (domValueToFloat64 txHandleVal)
            match idbTransactions.TryGetValue(txHandle) with
            | true, tx ->
                let s = match tx.Mode with Storage.IndexedDb.ReadOnly -> "readonly" | Storage.IndexedDb.ReadWrite -> "readwrite" | Storage.IndexedDb.VersionChange -> "versionchange"
                domString s
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_store(txHandle, name) → storeHandle:SMI
    reg2 jit "bc_idb_store" (Js.Compile.Compile.DomBinaryDelegate(fun txHandleVal nameVal ->
        try
            let txHandle = int (domValueToFloat64 txHandleVal)
            let storeName = domValueToString nameVal
            match idbTransactions.TryGetValue(txHandle) with
            | true, _tx ->
                let storeHandle = allocIdbHandle()
                idbObjectStores.[storeHandle] <- (txHandle, storeName)
                domInt storeHandle
            | _ -> domNull()
        with _ -> domNull()))

    // ---- ObjectStore CRUD ----

    // $bc_idb_put(storeHandle, value, key) → resultKey or null on error
    reg3 jit "bc_idb_put" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal valueBits keyBits ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let storedValue = jitToStoredValue (int32 valueBits)
                let key =
                    let kb = int32 keyBits
                    if kb = Js.Value.Tagged.jsUndefined || kb = Js.Value.Tagged.jsNull then None
                    else jitToDbKey kb
                let key =
                    match key with
                    | Some _ -> key
                    | None ->
                        match Storage.IndexedDb.getStore' tx storeName with
                        | Some store ->
                            match store.Def.KeyPath with
                            | Some kp -> extractKeyFromJsObject valueBits kp
                            | None -> None
                        | None -> None
                match Storage.IndexedDb.put tx storeName key storedValue with
                | Ok resultKey -> dbKeyToJit resultKey
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_add(storeHandle, value, key) → resultKey or null on error
    reg3 jit "bc_idb_add" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal valueBits keyBits ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let storedValue = jitToStoredValue (int32 valueBits)
                let key =
                    let kb = int32 keyBits
                    if kb = Js.Value.Tagged.jsUndefined || kb = Js.Value.Tagged.jsNull then None
                    else jitToDbKey kb
                let key =
                    match key with
                    | Some _ -> key
                    | None ->
                        match Storage.IndexedDb.getStore' tx storeName with
                        | Some store ->
                            match store.Def.KeyPath with
                            | Some kp -> extractKeyFromJsObject valueBits kp
                            | None -> None
                        | None -> None
                match Storage.IndexedDb.put tx storeName key storedValue with
                | Ok resultKey -> dbKeyToJit resultKey
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_get(storeHandle, key) → value or undefined
    reg2 jit "bc_idb_get" (Js.Compile.Compile.DomBinaryDelegate(fun storeHandleVal keyVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                match jitToDbKey (int32 keyVal) with
                | Some key ->
                    match Storage.IndexedDb.get tx storeName key with
                    | Ok (Some sv) ->
                        let resultBits = storedValueToJit sv
                        Js.Compile.BridgeClass.syncAllocPtr()
                        int64 resultBits
                    | Ok None -> domUndefined()
                    | Error _msg -> domNull()
                | None -> domUndefined()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_delete(storeHandle, key) → undefined or null on error
    reg2 jit "bc_idb_delete" (Js.Compile.Compile.DomBinaryDelegate(fun storeHandleVal keyVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                match jitToDbKey (int32 keyVal) with
                | Some key ->
                    match Storage.IndexedDb.delete tx storeName key with
                    | Ok () -> domUndefined()
                    | Error _msg -> domNull()
                | None -> domUndefined()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_clear(storeHandle) → undefined or null on error
    reg1 jit "bc_idb_clear" (Js.Compile.Compile.DomUnaryDelegate(fun storeHandleVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                match Storage.IndexedDb.clear tx storeName with
                | Ok () -> domUndefined()
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_count(storeHandle, query) → SMI
    reg2 jit "bc_idb_count" (Js.Compile.Compile.DomBinaryDelegate(fun storeHandleVal queryVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let range = parseOptionalRange queryVal
                match Storage.IndexedDb.count tx storeName range with
                | Ok n -> domInt n
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_getAll(storeHandle, query, count) → JS array
    reg3 jit "bc_idb_getAll" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal queryVal countVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let range = parseOptionalRange queryVal
                let count = parseOptionalCount countVal
                match Storage.IndexedDb.getAll tx storeName range count with
                | Ok results ->
                    let elems = results |> List.map (fun (_key, sv) ->
                        let bits = storedValueToJit sv
                        bits)
                    buildJsArray elems
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_getAllKeys(storeHandle, query, count) → JS array
    reg3 jit "bc_idb_getAllKeys" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal queryVal countVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let range = parseOptionalRange queryVal
                let count = parseOptionalCount countVal
                match Storage.IndexedDb.getAllKeys tx storeName range count with
                | Ok keys ->
                    let elems = keys |> List.map (fun key -> int32 (dbKeyToJit key))
                    buildJsArray elems
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // ---- Cursor ----

    // $bc_idb_openCursor(storeHandle, query, direction) → cursorHandle:SMI or null
    reg3 jit "bc_idb_openCursor" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal queryVal dirVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match lookupStoreAndTx storeHandle with
            | Some (tx, storeName) ->
                let range =
                    let compressed = int32 queryVal
                    if compressed = Js.Value.Tagged.jsUndefined || compressed = Js.Value.Tagged.jsNull then Storage.StorageKey.All
                    else jitToKeyRange queryVal
                let direction =
                    let dirStr = domValueToString dirVal
                    match dirStr with
                    | "prev" | "prevunique" -> Storage.ObjectStore.Reverse
                    | _ -> Storage.ObjectStore.Forward
                match Storage.IndexedDb.openCursor tx storeName range direction with
                | Ok cursor ->
                    let cursorHandle = allocIdbHandle()
                    idbCursors.[cursorHandle] <- cursor
                    match cursor.Current with
                    | Some (key, sv) ->
                        // Return object with { __h, key, primaryKey, value }
                        let obj = Js.Compile.BridgeClass.createObject 8
                        Js.Compile.BridgeClass.setProperty obj "__h" (Js.Value.Tagged.mkSmi cursorHandle)
                        let keyJit = int32 (dbKeyToJit key)
                        let valJit = storedValueToJit sv
                        Js.Compile.BridgeClass.setProperty obj "key" keyJit
                        Js.Compile.BridgeClass.setProperty obj "primaryKey" keyJit
                        Js.Compile.BridgeClass.setProperty obj "value" valJit
                        Js.Compile.BridgeClass.syncAllocPtr()
                        int64 obj
                    | None -> domNull()
                | Error _msg -> domNull()
            | None -> domNull()
        with _ -> domNull()))

    // $bc_idb_cursor_continue(cursorHandle) → object with {key, primaryKey, value} or null
    reg1 jit "bc_idb_cursor_continue" (Js.Compile.Compile.DomUnaryDelegate(fun cursorHandleVal ->
        try
            let cursorHandle = int (domValueToFloat64 cursorHandleVal)
            match idbCursors.TryGetValue(cursorHandle) with
            | true, cursor ->
                match Storage.IndexedDb.cursorContinue cursor with
                | Ok (Some (key, sv)) ->
                    let obj = Js.Compile.BridgeClass.createObject 4
                    let keyJit = int32 (dbKeyToJit key)
                    let valJit = storedValueToJit sv
                    Js.Compile.BridgeClass.setProperty obj "key" keyJit
                    Js.Compile.BridgeClass.setProperty obj "primaryKey" keyJit
                    Js.Compile.BridgeClass.setProperty obj "value" valJit
                    Js.Compile.BridgeClass.syncAllocPtr()
                    int64 obj
                | Ok None ->
                    idbCursors.Remove(cursorHandle) |> ignore
                    domNull()
                | Error _ -> domNull()
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_cursor_advance(cursorHandle, count) → object with {key, primaryKey, value} or null
    reg2 jit "bc_idb_cursor_advance" (Js.Compile.Compile.DomBinaryDelegate(fun cursorHandleVal countVal ->
        try
            let cursorHandle = int (domValueToFloat64 cursorHandleVal)
            let count = if Js.Value.Tagged.isSmi (int32 countVal) then Js.Value.Tagged.smiValue (int32 countVal) else 1
            match idbCursors.TryGetValue(cursorHandle) with
            | true, cursor ->
                let mutable i = 0
                let mutable last = cursor.Current
                while i < count do
                    match Storage.IndexedDb.cursorContinue cursor with
                    | Ok r -> last <- r
                    | Error _ -> last <- None
                    i <- i + 1
                match last with
                | Some (key, sv) ->
                    let obj = Js.Compile.BridgeClass.createObject 4
                    let keyJit = int32 (dbKeyToJit key)
                    let valJit = storedValueToJit sv
                    Js.Compile.BridgeClass.setProperty obj "key" keyJit
                    Js.Compile.BridgeClass.setProperty obj "primaryKey" keyJit
                    Js.Compile.BridgeClass.setProperty obj "value" valJit
                    Js.Compile.BridgeClass.syncAllocPtr()
                    int64 obj
                | None ->
                    idbCursors.Remove(cursorHandle) |> ignore
                    domNull()
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_cursor_key(cursorHandle) → key value
    reg1 jit "bc_idb_cursor_key" (Js.Compile.Compile.DomUnaryDelegate(fun cursorHandleVal ->
        try
            let cursorHandle = int (domValueToFloat64 cursorHandleVal)
            match idbCursors.TryGetValue(cursorHandle) with
            | true, cursor ->
                match cursor.Current with
                | Some (key, _) -> dbKeyToJit key
                | None -> domNull()
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_cursor_value(cursorHandle) → value
    reg1 jit "bc_idb_cursor_value" (Js.Compile.Compile.DomUnaryDelegate(fun cursorHandleVal ->
        try
            let cursorHandle = int (domValueToFloat64 cursorHandleVal)
            match idbCursors.TryGetValue(cursorHandle) with
            | true, cursor ->
                match cursor.Current with
                | Some (_, sv) ->
                    let bits = storedValueToJit sv
                    Js.Compile.BridgeClass.syncAllocPtr()
                    int64 bits
                | None -> domNull()
            | _ -> domNull()
        with _ -> domNull()))

    // $bc_idb_cursor_direction(cursorHandle) → string
    reg1 jit "bc_idb_cursor_direction" (Js.Compile.Compile.DomUnaryDelegate(fun cursorHandleVal ->
        try
            let cursorHandle = int (domValueToFloat64 cursorHandleVal)
            match idbCursors.TryGetValue(cursorHandle) with
            | true, cursor ->
                let s = match cursor.Direction with Storage.ObjectStore.Forward -> "next" | Storage.ObjectStore.Reverse -> "prev"
                domString s
            | _ -> domString "next"
        with _ -> domString "next"))

    // ---- Schema ----

    // $bc_idb_create_index(storeHandle, name, keyPath) → undefined
    reg3 jit "bc_idb_create_index" (Js.Compile.Compile.DomTernaryDelegate(fun storeHandleVal nameVal keyPathVal ->
        try
            let storeHandle = int (domValueToFloat64 storeHandleVal)
            match idbObjectStores.TryGetValue(storeHandle) with
            | true, (txHandle, storeName) ->
                match idbTransactions.TryGetValue(txHandle) with
                | true, tx ->
                    let indexName = domValueToString nameVal
                    let keyPath = domValueToString keyPathVal
                    Storage.IndexedDb.createIndex tx storeName indexName keyPath false false |> ignore
                | _ -> ()
            | _ -> ()
        with _ -> ()
        domUndefined()))

    // ---- Helpers ----

    // $bc_idb_set_proto(obj, proto) → undefined (set __proto__ from JS)
    reg2 jit "bc_idb_set_proto" (Js.Compile.Compile.DomBinaryDelegate(fun objVal protoVal ->
        try
            let objBits = int32 objVal
            let protoBits = int32 protoVal
            if Js.Value.Tagged.isHeap objBits && Js.Value.Tagged.isHeap protoBits then
                Js.Compile.BridgeClass.setProto objBits protoBits
        with _ -> ()
        domUndefined()))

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
                // Materialize the prototype once per navigation (cached)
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
                // Create context object
                let ctxBits = Js.Compile.BridgeClass.createObject 20
                Js.Compile.BridgeClass.setProto ctxBits protoBits
                // Determine canvas size from DOM attrs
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
                // Create framebuffer
                let fb = R.Framebuffer.create w h R.Color.white
                // Determine nodeId for paint phase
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
                // CRITICAL: sync context AllocPtr with Heap after F# allocations
                // Without this, subsequent JIT allocations overwrite our objects
                Js.Compile.BridgeClass.syncAllocPtr()
                int64 ctxBits
            with ex ->
                eprintfn "[canvas] getContext error: %A" ex.Message
                int64 Js.Value.Tagged.jsNull))

/// Materialize canvas prototype (called during getContext).
/// Returns empty string since style properties are handled via direct JS property sync.
let private materializeCanvasPrototype () : string = ""

/// Execute inline page scripts through JS JIT, bridging DOM writes via
/// SharedMemory (async mutations) + host-side id lookup (sync query).
/// A fetcher for module resolution in browser context
let private moduleFetcher (url: string) : string =
    Browser.HttpFetch.fetchString url

let applyInlineScripts (mutableRoot: Browser.MutableDom.DomNode) (scripts: (string * bool * string) list) (storage: Storage.StorageEngine.StorageEngine option) (origin: string option) (pageUrl: string option) : PageJsBridge option =
    if scripts.IsEmpty then None
    else
        // Wire up dynamic import fetcher so import() expressions can fetch modules
        Js.Compile.Compile.dynamicImportFetcher <- Some moduleFetcher
        let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
        let handles = Browser.NativeBridge.HandleTable()
        handles.AllocateTree mutableRoot
        let rec maxNodeId (node: Browser.MutableDom.DomNode) =
            node.children |> List.fold (fun acc child -> max acc (maxNodeId child)) node.id
        let maxExistingId = maxNodeId mutableRoot
        if handles.Factory.nextId <= maxExistingId then
            handles.Factory.nextId <- maxExistingId + 1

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
            match Browser.MutableDom.getElementById mutableRoot idValue with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let getBodyHandle () : int =
            match tryFindBodyNode mutableRoot with
            | Some node -> handles.GetOrAllocate(node)
            | None -> handles.GetOrAllocate(mutableRoot)

        let createElementHandle (tagName: string) : int =
            let node = Browser.MutableDom.createElement handles.Factory tagName []
            handles.Allocate(node)

        let createTextNodeHandle (text: string) : int =
            let node = Browser.MutableDom.createText handles.Factory text
            handles.Allocate(node)

        let createCommentHandle (text: string) : int =
            let node = Browser.MutableDom.createComment handles.Factory text
            handles.Allocate(node)

        let createDocumentFragmentHandle () : int =
            let node = Browser.MutableDom.createElement handles.Factory "#fragment" []
            handles.Allocate(node)

        let createShadowRootHandle (hostHandle: int) (mode: string) : int =
            match handles.TryGetNode(hostHandle) with
            | Some host ->
                let sr = Browser.MutableDom.createShadowRoot handles.Factory host mode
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
                parent.id = child.id || Browser.MutableDom.contains parent child
            | _ -> false

        let nextSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDom.getNextSibling node with
                | Some sib -> handles.GetOrAllocate(sib)
                | None -> 0
            | None -> 0

        let previousSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDom.getPreviousSibling node with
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

        let setAttributeByHandle (handle: int) (attrName: string) (attrValue: string) : bool =
            let namePayload = writeString attrName
            let valuePayload = writeString attrValue
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length + valuePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            Array.Copy(valuePayload, 0, payload, 4 + namePayload.Length, valuePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.SetAttribute payload

        let getAttributeByHandle (handle: int) (attrName: string) : string option =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getAttribute node attrName
            | None -> None

        let hasAttributeByHandle (handle: int) (attrName: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getAttribute node attrName |> Option.isSome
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
            | Some node -> Browser.MutableDom.hasClass node className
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
                | Some node -> Browser.MutableDom.hasClass node className
                | None -> false
            else false

        let setClassNameByHandle (handle: int) (className: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                Browser.MutableDom.setAttribute node "class" className
                true
            | None -> false

        let getClassNameByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> defaultArg (Browser.MutableDom.getAttribute node "class") ""
            | None -> ""

        let getTextContentByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getTextContent node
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
                let parsed = Browser.HtmlParser.parse html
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
                    |> List.map (fun c -> Browser.MutableDom.fromDomNode handles.Factory c)
                let pos = position.ToLowerInvariant()
                match pos with
                | "beforeend" ->
                    for child in newNodes do
                        Browser.MutableDom.appendChild node child
                        handles.AllocateTree(child)
                        Browser.Interactive.registerNode child
                | "afterbegin" ->
                    let firstChild = node.children |> List.tryHead
                    for child in List.rev newNodes do
                        match firstChild with
                        | Some ref -> Browser.MutableDom.insertBefore node child ref
                        | None -> Browser.MutableDom.appendChild node child
                        handles.AllocateTree(child)
                        Browser.Interactive.registerNode child
                | "beforebegin" ->
                    match node.parent with
                    | Some parent ->
                        for child in List.rev newNodes do
                            Browser.MutableDom.insertBefore parent child node
                            handles.AllocateTree(child)
                            Browser.Interactive.registerNode child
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
                            | Some ref -> Browser.MutableDom.insertBefore parent child ref
                            | None -> Browser.MutableDom.appendChild parent child
                            handles.AllocateTree(child)
                            Browser.Interactive.registerNode child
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
            match Browser.Query.querySelector mutableRoot selector with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let querySelectorAllNthHandle (rootHandle: int) (selector: string) (index: int) : int =
            let rootNodeOpt =
                if rootHandle <= 0 then Some mutableRoot
                else handles.TryGetNode(rootHandle)
            match rootNodeOpt with
            | Some rootNode ->
                let results = Browser.Query.querySelectorAll rootNode selector
                if index >= 0 && index < results.Length then
                    handles.GetOrAllocate(results.[index])
                else 0
            | None -> 0

        let matchesHandle (handle: int) (selector: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.Query.matches node selector
            | None -> false

        let setAttrByIdViaBridge (idValue: string) (attrName: string) (attrValue: string) : bool =
            let handle = getHandleById idValue
            if handle <= 0 then false
            else setAttributeByHandle handle attrName attrValue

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
        Js.Compile.Compile.setDomMatchesHandler (Some matchesHandle)
        Js.Compile.Compile.setDomQuerySelectorAllNthHandler (Some querySelectorAllNthHandle)
        Js.Compile.Compile.setDomInsertAdjacentHtmlHandler (Some insertAdjacentHtmlByHandle)
        Js.Compile.Compile.setDomGetAttributeNamesHandler (Some getAttributeNamesByHandle)
        // Register storage trampolines (JIT code, survives heap reset)
        let storageGlue =
            match storage, origin with
            | Some st, Some orig ->
                let jit = Js.Program.ensureJitInitialized()
                registerStorageTrampolines jit st orig
            | _ -> ""
        // Register cookie trampolines for document.cookie
        let cookieGlue =
            match storage, origin with
            | Some st, Some orig ->
                let jit = Js.Program.ensureJitInitialized()
                registerCookieTrampolines jit st orig
            | _ -> ""
        // Register canvas trampolines (JIT code, survives heap reset)
        let jit = Js.Program.ensureJitInitialized()
        registerCanvasTrampolines jit handles
        resetCanvasHandles()
        // Register IDB trampolines (JIT code, survives heap reset)
        match storage, origin with
        | Some st, Some orig ->
            registerIdbTrampolines jit st orig
        | _ -> ()
        // Register rect, timer, fetch, and computed style trampolines
        registerRectTrampolines jit
        registerTimerTrampolines jit
        registerFetchTrampolines jit
        registerWasmTrampolines jit
        registerWebSocketTrampolines jit
        registerPerfCryptoTrampolines jit
        registerComputedStyleTrampoline jit
        registerTextEncodingTrampolines jit
        registerUriTrampolines jit
        registerDateTrampolines jit
        registerBulkQueryTrampolines jit
        registerRingEventBuiltins jit
        registerVideoTrampolines jit
        resetVideoState()
        setBulkQueryContext handles mutableRoot
        setCurrentRegion region
        resetTimers()
        resetFetches()
        resetWasmInstances()
        resetWebSockets()
        lastRectHandle <- -1
        lastRectBox <- None
        lastComputedHandle <- -1
        lastComputedMap <- Map.empty
        // Debug: register $debug_log builtin for inspecting JS values
        Js.Compile.Compile.registerDomBuiltin1 jit "debug_log"
            (Js.Compile.Compile.DomUnaryDelegate(fun value ->
                try
                    let str = Js.Compile.Compile.domValueToString value
                    eprintfn "[debug_log] %s" str
                with _ ->
                    eprintfn "[debug_log] value=%d (0x%X)" value value
                int64 Js.Value.Tagged.jsUndefined))
        // Register $bc_form_submit(formHandle) — triggers form submission from JS
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_form_submit"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if jv.IsSmi then jv.ToSmi() else 0
                    match handles.TryGetNode(handle) with
                    | Some formNode ->
                        match formSubmitCallback with
                        | Some cb -> cb formNode
                        | None -> ()
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        // Register $bc_form_reset(formHandle) — triggers form reset from JS
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_form_reset"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if jv.IsSmi then jv.ToSmi() else 0
                    match handles.TryGetNode(handle) with
                    | Some formNode ->
                        match formResetCallback with
                        | Some cb -> cb formNode
                        | None -> ()
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        // Register $bc_get_caret_pos(handle) — returns caret CharOffset for focused input
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_get_caret_pos"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if jv.IsSmi then jv.ToSmi() else 0
                    let pos =
                        match handles.TryGetNode(handle) with
                        | Some node ->
                            match Browser.Selection.focusedEditableId with
                            | Some fid when fid = node.id ->
                                match Browser.Selection.getCaretPosition() with
                                | Some p -> p.CharOffset
                                | None -> 0
                            | _ -> 0
                        | None -> 0
                    int64 (Js.Value.Tagged.mkSmi pos)
                with _ -> int64 (Js.Value.Tagged.mkSmi 0)))
        // Register $bc_set_caret_pos(handle, pos) — sets caret position for input
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_set_caret_pos"
            (Js.Compile.Compile.DomBinaryDelegate(fun handleBits posBits ->
                try
                    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if jv.IsSmi then jv.ToSmi() else 0
                    let pv = Js.Value.Tagged.JsValue.FromBits(int32 posBits)
                    let pos = if pv.IsSmi then pv.ToSmi() else 0
                    match handles.TryGetNode(handle) with
                    | Some node ->
                        Browser.Selection.setEditFocus node.id
                        Browser.Selection.startSelection { Browser.Selection.NodeId = node.id; CharOffset = pos }
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        // Register scroll builtins
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_scroll_to"
            (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits ->
                try
                    let x = Js.Compile.Compile.domValueToFloat64 xBits
                    let y = Js.Compile.Compile.domValueToFloat64 yBits
                    match scrollToCallback with
                    | Some cb -> cb x y
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin2 jit "bc_scroll_by"
            (Js.Compile.Compile.DomBinaryDelegate(fun xBits yBits ->
                try
                    let x = Js.Compile.Compile.domValueToFloat64 xBits
                    let y = Js.Compile.Compile.domValueToFloat64 yBits
                    match scrollByCallback with
                    | Some cb -> cb x y
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
        Js.Compile.Compile.registerDomBuiltin1 jit "bc_scroll_into_view"
            (Js.Compile.Compile.DomUnaryDelegate(fun handleBits ->
                try
                    let jv = Js.Value.Tagged.JsValue.FromBits(int32 handleBits)
                    let handle = if jv.IsSmi then jv.ToSmi() else 0
                    match scrollIntoViewCallback with
                    | Some cb -> cb handle
                    | None -> ()
                with _ -> ()
                int64 Js.Value.Tagged.jsUndefined))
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
        // Register viewport size builtins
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
                    let parsed = Browser.HtmlParser.parse html
                    let root = Browser.MutableDom.fromDomNode handles.Factory parsed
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
                    let matches = Browser.Cascade.evaluateMediaQuery query vw vh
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
        let timerDebugEnabled = System.Environment.GetEnvironmentVariable("JS_TIMER_DEBUG") = "1"
        let tickDebugEnabled = System.Environment.GetEnvironmentVariable("JS_TICK_DEBUG") = "1"
        let timerDebugJs = if timerDebugEnabled then "true" else "false"
        let tickDebugJs = if tickDebugEnabled then "true" else "false"
        try
            let bridgePrelude = $"""
var __bridgeEventTargetProto = {{}};
var __bridgeEventProto = {{
  initEvent: function(type, bubbles, cancelable) {{
    this.type = type || "";
    this.bubbles = !!bubbles;
    this.cancelable = !!cancelable;
    this.defaultPrevented = false;
    this.target = null;
    this.currentTarget = null;
    this.eventPhase = 0;
    this.__stopped = false;
    this.__stopImmediate = false;
    this.__inPassive = false;
    this.__path = null;
  }},
  preventDefault: function() {{
    if (this.cancelable && !this.__inPassive) this.defaultPrevented = true;
  }},
  stopPropagation: function() {{
    this.__stopped = true;
  }},
  stopImmediatePropagation: function() {{
    this.__stopped = true;
    this.__stopImmediate = true;
  }},
  composedPath: function() {{
    if (!this.target) return [];
    var out = [];
    var n = this.target;
    while (n) {{
      bridgeArrayPush(out, n);
      n = bridgeEventParent(n);
    }}
    return out;
  }}
}};
Object.defineProperty(__bridgeEventProto, "cancelBubble", {{
  get: function() {{ return !!this.__stopped; }},
  set: function(v) {{ if (v) this.stopPropagation(); }}
}});
Object.defineProperty(__bridgeEventProto, "returnValue", {{
  get: function() {{ return !this.defaultPrevented; }},
  set: function(v) {{ if (!v) this.preventDefault(); }}
}});
Object.defineProperty(__bridgeEventProto, "srcElement", {{
  get: function() {{ return this.target || null; }}
}});
function Event(type, options) {{
  this.type = type || "";
  this.bubbles = !!(options && options.bubbles);
  this.cancelable = !!(options && options.cancelable);
  this.isTrusted = !!(options && options.isTrusted);
  this.timeStamp = 0;
  this.defaultPrevented = false;
  this.target = null;
  this.currentTarget = null;
  this.eventPhase = 0;
  this.__stopped = false;
  this.__stopImmediate = false;
  this.__inPassive = false;
  this.__path = null;
  // Some runtime paths do not reliably attach constructor prototypes;
  // install methods directly on each event instance for robustness.
  this.initEvent = __bridgeEventProto.initEvent;
  this.preventDefault = __bridgeEventProto.preventDefault;
  this.stopPropagation = __bridgeEventProto.stopPropagation;
  this.stopImmediatePropagation = __bridgeEventProto.stopImmediatePropagation;
  this.composedPath = __bridgeEventProto.composedPath;
  try {{
    Object.defineProperty(this, "cancelBubble", {{
      get: function() {{ return !!this.__stopped; }},
      set: function(v) {{ if (v) this.stopPropagation(); }}
    }});
    Object.defineProperty(this, "returnValue", {{
      get: function() {{ return !this.defaultPrevented; }},
      set: function(v) {{ if (!v) this.preventDefault(); }}
    }});
  }} catch (_eventPropErr) {{}}
}}
Event.prototype = __bridgeEventProto;
Event.NONE = 0;
Event.CAPTURING_PHASE = 1;
Event.AT_TARGET = 2;
Event.BUBBLING_PHASE = 3;
function CustomEvent(type, options) {{
  Event.call(this, type, options);
  this.detail = (options && options.detail !== undefined) ? options.detail : null;
  this.initCustomEvent = CustomEvent.prototype.initCustomEvent;
}}
CustomEvent.prototype = {{}};
CustomEvent.prototype.__proto__ = __bridgeEventProto;
CustomEvent.prototype.initCustomEvent = function(type, bubbles, cancelable, detail) {{
  this.initEvent(type, bubbles, cancelable);
  this.detail = (detail !== undefined) ? detail : null;
}};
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
  this.getModifierState = function(key) {{
    if (key === "Control") return this.ctrlKey;
    if (key === "Shift") return this.shiftKey;
    if (key === "Alt") return this.altKey;
    if (key === "Meta") return this.metaKey;
    return false;
  }};
}}
KeyboardEvent.prototype = {{}};
KeyboardEvent.prototype.__proto__ = __bridgeEventProto;
KeyboardEvent.DOM_KEY_LOCATION_STANDARD = 0;
KeyboardEvent.DOM_KEY_LOCATION_LEFT = 1;
KeyboardEvent.DOM_KEY_LOCATION_RIGHT = 2;
KeyboardEvent.DOM_KEY_LOCATION_NUMPAD = 3;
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
  this.getModifierState = function(key) {{
    if (key === "Control") return this.ctrlKey;
    if (key === "Shift") return this.shiftKey;
    if (key === "Alt") return this.altKey;
    if (key === "Meta") return this.metaKey;
    return false;
  }};
  this.initMouseEvent = MouseEvent.prototype.initMouseEvent;
}}
MouseEvent.prototype = {{}};
MouseEvent.prototype.__proto__ = __bridgeEventProto;
MouseEvent.prototype.initMouseEvent = function(type, bubbles, cancelable, view, detail, screenX, screenY, clientX, clientY, ctrlKey, altKey, shiftKey, metaKey, button, relatedTarget) {{
  this.initEvent(type, bubbles, cancelable);
  this.view = view || window;
  this.detail = detail | 0;
  this.screenX = +screenX || 0;
  this.screenY = +screenY || 0;
  this.clientX = +clientX || 0;
  this.clientY = +clientY || 0;
  this.pageX = this.clientX;
  this.pageY = this.clientY;
  this.ctrlKey = !!ctrlKey;
  this.altKey = !!altKey;
  this.shiftKey = !!shiftKey;
  this.metaKey = !!metaKey;
  this.button = button | 0;
  this.buttons = (this.type === "mouseup") ? 0 : 1;
  this.relatedTarget = relatedTarget || null;
}};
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
var __bridgeEventTargetId = 1;
var __bridgeEventCallbackId = 1;
var __bridgeHasEventListeners = false;
function evCallbackId(listener) {{
  if (!listener.__bridgeEventCallbackId) {{
    listener.__bridgeEventCallbackId = __bridgeEventCallbackId;
    __bridgeEventCallbackId = __bridgeEventCallbackId + 1;
  }}
  return listener.__bridgeEventCallbackId;
}}
function evCallbackLookup(target, callbackId) {{
  var callbacks = target.__listenerCallbacks;
  if (!callbacks) return null;
  return callbacks["" + callbackId] || null;
}}
function evListenerList(target, create) {{
  var list = target.__listenerMeta;
  if (!list && create) {{
    list = [];
    target.__listenerMeta = list;
  }}
  return list || null;
}}
function evListenerCallbacks(target, create) {{
  var callbacks = target.__listenerCallbacks;
  if (!callbacks && create) {{
    callbacks = {{}};
    target.__listenerCallbacks = callbacks;
  }}
  return callbacks || null;
}}
function evListenerEqualsAt(list, index, type, callbackId, capture) {{
  return !!list &&
         list[index] === type &&
         list[index + 1] === callbackId &&
         !!list[index + 2] === !!capture;
}}
function evInvokeListener(currentTarget, listener, ev) {{
  if (!listener) return;
  if (typeof listener === "function") {{
    currentTarget.__bridgeInvokeListener = listener;
    currentTarget.__bridgeInvokeListener(ev);
    currentTarget.__bridgeInvokeListener = null;
    return;
  }}
  if (listener.handleEvent) listener.handleEvent(ev);
}}
function evListenerPresent(list, type, callbackId, capture) {{
  if (!list) return false;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, callbackId, capture)) return true;
    i = i + 5;
  }}
  return false;
}}
function evRemoveListenerRecord(target, type, callbackId, capture) {{
  var list = evListenerList(target, false);
  if (!list) return;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, callbackId, capture)) {{
      list[i] = null;
      list[i + 1] = 0;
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
      if (typeof currentTarget["on" + ev.type] === "function" && !ev.__stopImmediate) currentTarget["on" + ev.type](ev);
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
    if (ev.__stopImmediate) return;
    var snapType = snapshot[i];
    var snapCallbackId = snapshot[i + 1];
    var snapCapture = !!snapshot[i + 2];
    var snapOnce = !!snapshot[i + 3];
    var snapPassive = !!snapshot[i + 4];
    if (evListenerPresent(list, snapType, snapCallbackId, snapCapture)) {{
      var snapListener = evCallbackLookup(currentTarget, snapCallbackId);
      if (!snapListener) {{
        i = i + 5;
        continue;
      }}
      ev.__inPassive = snapPassive;
      if (snapOnce) evRemoveListenerRecord(currentTarget, snapType, snapCallbackId, snapCapture);
      evInvokeListener(currentTarget, snapListener, ev);
      ev.__inPassive = false;
    }}
    i = i + 5;
  }}
  if (!capturePhase) {{
    if (typeof currentTarget["on" + ev.type] === "function" && !ev.__stopImmediate) currentTarget["on" + ev.type](ev);
  }}
}}
function evDispatchCapture(node, target, ev) {{
  if (!node) return;
  var parent = bridgeEventParent(node);
  if (parent) evDispatchCapture(parent, target, ev);
  if (node !== target && !ev.__stopped) {{
    ev.eventPhase = Event.CAPTURING_PHASE;
    ev.currentTarget = node;
    ev.__stopImmediate = false;
    evDispatchListenersForTarget(node, ev, true);
  }}
}}
function bridgeAddEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  __bridgeHasEventListeners = true;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, true);
  var callbacks = evListenerCallbacks(target, true);
  var callbackId = evCallbackId(listener);
  callbacks["" + callbackId] = listener;
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, callbackId, opts.capture)) return;
    i = i + 5;
  }}
  bridgeArrayPush(list, normalizedType);
  bridgeArrayPush(list, callbackId);
  bridgeArrayPush(list, !!opts.capture);
  bridgeArrayPush(list, !!opts.once);
  bridgeArrayPush(list, !!opts.passive);
}}
function bridgeRemoveEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, false);
  if (!list) return;
  var callbackId = listener.__bridgeEventCallbackId || 0;
  if (!callbackId) return;
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, callbackId, opts.capture)) {{
      list[i] = null;
      list[i + 1] = 0;
      list[i + 2] = false;
      list[i + 3] = false;
      list[i + 4] = false;
      return;
    }}
    i = i + 5;
  }}
}}
__bridgeEventTargetProto.addEventListener = function(type, listener) {{
  return bridgeAddEventListener(this, type, listener, arguments.length > 2 ? arguments[2] : null);
}};
__bridgeEventTargetProto.removeEventListener = function(type, listener) {{
  return bridgeRemoveEventListener(this, type, listener, arguments.length > 2 ? arguments[2] : null);
}};
function bridgeDispatchEvent(target, ev) {{
  if (!ev || !ev.type) return true;
  ev.target = target;
  ev.currentTarget = null;
  ev.defaultPrevented = false;
  ev.__stopped = false;
  ev.__stopImmediate = false;
  ev.__inPassive = false;
  ev.__path = null;
  evDispatchCapture(target, target, ev);

  if (!ev.__stopped) {{
    ev.eventPhase = Event.AT_TARGET;
    ev.currentTarget = target;
    ev.__stopImmediate = false;
    evDispatchListenersForTarget(target, ev, true);
    if (!ev.__stopImmediate) {{
      ev.__stopImmediate = false;
      evDispatchListenersForTarget(target, ev, false);
    }}
  }}

  if (ev.bubbles && !ev.__stopped) {{
    var bubbleTarget = bridgeEventParent(target);
    while (bubbleTarget) {{
      if (ev.__stopped) break;
      ev.eventPhase = Event.BUBBLING_PHASE;
      ev.currentTarget = bubbleTarget;
      ev.__stopImmediate = false;
      evDispatchListenersForTarget(bubbleTarget, ev, false);
      bubbleTarget = bridgeEventParent(bubbleTarget);
    }}
  }}

  ev.eventPhase = Event.NONE;
  ev.currentTarget = null;
  return !ev.defaultPrevented;
}}
function bridgeBindDispatchEvent(target) {{
  return function(ev) {{
    return bridgeDispatchEvent(target, ev);
  }};
}}
function bridgeBindAddEventListener(target) {{
  return function(type, listener, options) {{
    return bridgeAddEventListener(target, type, listener, options);
  }};
}}
function bridgeBindRemoveEventListener(target) {{
  return function(type, listener, options) {{
    return bridgeRemoveEventListener(target, type, listener, options);
  }};
}}
__bridgeEventTargetProto.dispatchEvent = function(ev) {{
  return bridgeDispatchEvent(this, ev);
}};
//@@SECTION@@
var __bridgeNodeProto = {{
  appendChild: function(child) {{
    if (!child || !child.__h) return child;
    $bridge_appendChild(this.__h, child.__h);
    __mutNotify("childList", this, {{added: [child]}});
    if (child.__ceUp && typeof child.connectedCallback === "function") try {{ child.connectedCallback(); }} catch(_e) {{}}
    return child;
  }},
  removeChild: function(child) {{
    if (!child || !child.__h) return child;
    $bridge_removeChild(this.__h, child.__h);
    __mutNotify("childList", this, {{removed: [child]}});
    if (child.__ceUp && typeof child.disconnectedCallback === "function") try {{ child.disconnectedCallback(); }} catch(_e) {{}}
    return child;
  }},
  insertBefore: function(newChild, refChild) {{
    if (!newChild || !newChild.__h) return newChild;
    if (!refChild || !refChild.__h) {{
      $bridge_appendChild(this.__h, newChild.__h);
    }} else {{
      $bridge_insertBefore(this.__h, newChild.__h, refChild.__h);
    }}
    __mutNotify("childList", this, {{added: [newChild]}});
    if (newChild.__ceUp && typeof newChild.connectedCallback === "function") try {{ newChild.connectedCallback(); }} catch(_e) {{}}
    return newChild;
  }},
  replaceChild: function(newChild, oldChild) {{
    if (!newChild || !newChild.__h || !oldChild || !oldChild.__h) return oldChild;
    $bridge_replaceChild(this.__h, newChild.__h, oldChild.__h);
    __mutNotify("childList", this, {{added: [newChild], removed: [oldChild]}});
    if (oldChild.__ceUp && typeof oldChild.disconnectedCallback === "function") try {{ oldChild.disconnectedCallback(); }} catch(_e) {{}}
    if (newChild.__ceUp && typeof newChild.connectedCallback === "function") try {{ newChild.connectedCallback(); }} catch(_e) {{}}
    return oldChild;
  }},
  contains: function(other) {{
    if (!other || !other.__h) return false;
    return $bridge_contains(this.__h, other.__h);
  }},
  getNextSibling: function() {{
    return bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto);
  }},
  getPreviousSibling: function() {{
    return bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto);
  }},
  getParentNode: function() {{
    return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto);
  }},
  getNodeType: function() {{
    return $bridge_getNodeType(this.__h);
  }},
  getFirstChild: function() {{
    return bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
  }},
  getLastChild: function() {{
    return bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto);
  }},
  getChildNodes: function() {{
    var arr = [];
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      bridgeArrayPush(arr, n);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return arr;
  }},
  hasChildNodes: function() {{
    return this.getFirstChild() !== null;
  }},
  cloneNode: function(deep) {{
    var nt = this.getNodeType();
    if (nt === 3) {{
      var t = bridgeWrapNode($bridge_createTextNode(this.textContent || ""), __bridgeTextProto);
      return t;
    }}
    if (nt === 8) {{
      var c = bridgeWrapNode($bridge_createComment(this.textContent || ""), __bridgeCommentProto);
      return c;
    }}
    var tag = $bridge_getTagName(this.__h);
    if (!tag) return null;
    var clone = bridgeWrapNode($bridge_createElement(tag), bridgeProtoForTag(tag));
    if (!clone) return null;
    // Copy all attributes
    var names = $bridge_getAttributeNames(this.__h);
    if (names && names.length > 0) {{
      var parts = names.split(",");
      var ai = 0;
      while (ai < parts.length) {{
        var aname = parts[ai];
        if (aname && aname.length > 0) {{
          var aval = $bridge_getAttribute(this.__h, aname);
          if (aval !== null) $bridge_setAttribute(clone.__h, aname, aval);
        }}
        ai = ai + 1;
      }}
    }}
    var cn = $bridge_getClassName(this.__h);
    if (cn) $bridge_setClassName(clone.__h, cn);
    if (deep) {{
      var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
      while (child) {{
        var childClone = child.cloneNode(true);
        if (childClone && childClone.__h) clone.appendChild(childClone);
        child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
      }}
    }}
    return clone;
  }},
  normalize: function() {{}},
  isSameNode: function(other) {{
    if (!other) return false;
    return this.__h === other.__h;
  }},
  isEqualNode: function(other) {{
    if (!other) return false;
    return this.__h === other.__h;
  }},
  compareDocumentPosition: function(other) {{
    if (!other || !other.__h) return 35;
    if (this.__h === other.__h) return 0;
    var anc1 = []; var n1 = this;
    while (n1) {{ anc1.push(n1); var p = bridgeWrapNode($bridge_parentNode(n1.__h), __bridgeNodeProto); n1 = (p && p.__h) ? p : null; }}
    var anc2 = []; var n2 = other;
    while (n2) {{ anc2.push(n2); var p2 = bridgeWrapNode($bridge_parentNode(n2.__h), __bridgeNodeProto); n2 = (p2 && p2.__h) ? p2 : null; }}
    if (anc1[anc1.length - 1].__h !== anc2[anc2.length - 1].__h) return 35;
    var contained = false; var contains = false;
    for (var ci = 0; ci < anc1.length; ci++) {{ if (anc1[ci].__h === other.__h) {{ contains = true; break; }} }}
    for (var di = 0; di < anc2.length; di++) {{ if (anc2[di].__h === this.__h) {{ contained = true; break; }} }}
    if (contains) return 10;
    if (contained) return 20;
    var i1 = anc1.length - 1; var i2 = anc2.length - 1;
    while (i1 > 0 && i2 > 0 && anc1[i1 - 1].__h === anc2[i2 - 1].__h) {{ i1 = i1 - 1; i2 = i2 - 1; }}
    var commonParent = anc1[i1];
    var sib1 = anc1[i1 - 1]; var sib2 = anc2[i2 - 1];
    var child = bridgeWrapNode($bridge_firstChild(commonParent.__h), __bridgeNodeProto);
    while (child && child.__h) {{
      if (child.__h === sib1.__h) return 4;
      if (child.__h === sib2.__h) return 2;
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    return 1;
  }},
  remove: function() {{
    var p = bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto);
    if (p) p.removeChild(this);
  }},
  append: function() {{
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) this.appendChild(n);
      i = i + 1;
    }}
  }},
  prepend: function() {{
    var first = this.getFirstChild();
    var i = arguments.length - 1;
    while (i >= 0) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (first) this.insertBefore(n, first);
        else this.appendChild(n);
      }}
      i = i - 1;
    }}
  }},
  before: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) p.insertBefore(n, this);
      i = i + 1;
    }}
  }},
  after: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var ref = this.getNextSibling();
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (ref) p.insertBefore(n, ref);
        else p.appendChild(n);
      }}
      i = i + 1;
    }}
  }},
  replaceWith: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var ref = this.getNextSibling();
    p.removeChild(this);
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (ref) p.insertBefore(n, ref);
        else p.appendChild(n);
      }}
      i = i + 1;
    }}
  }},
  replaceChildren: function() {{
    var c = this.getFirstChild();
    while (c) {{
      var next = c.getNextSibling();
      this.removeChild(c);
      c = next;
    }}
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) this.appendChild(n);
      i = i + 1;
    }}
  }},
  getTextContent: function() {{
    return this.textContent;
  }},
  setTextContent: function(value) {{
    return $bridge_setTextContent(this.__h, value);
  }},
  setInnerHTML: function(value) {{
    return $bridge_setInnerHTML(this.__h, value);
  }}
}};
__bridgeNodeProto.__proto__ = __bridgeEventTargetProto;
Object.defineProperty(__bridgeNodeProto, "textContent", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value); }}
}});
Object.defineProperty(__bridgeNodeProto, "innerHTML", {{
  get: function() {{
    var out = "";
    var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (child) {{
      var nt = child.getNodeType();
      if (nt === 3) {{
        out = out + ($bridge_getTextContent(child.__h) || "");
      }} else if (nt === 1) {{
        var tag = ($bridge_getTagName(child.__h) || "").toLowerCase();
        var open = "<" + tag;
        var attrNames = $bridge_getAttributeNames(child.__h);
        if (attrNames && attrNames.length > 0) {{
          var parts = attrNames.split(",");
          for (var ai = 0; ai < parts.length; ai++) {{
            var av = $bridge_getAttribute(child.__h, parts[ai]);
            if (av === null || av === "") open = open + " " + parts[ai];
            else open = open + " " + parts[ai] + "=\"" + av + "\"";
          }}
        }}
        out = out + open + ">" + (child.innerHTML || "") + "</" + tag + ">";
      }}
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    return out;
  }},
  set: function(value) {{
    $bridge_setInnerHTML(this.__h, value);
  }}
}});
Object.defineProperty(__bridgeNodeProto, "nextSibling", {{
  get: function() {{ return bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "previousSibling", {{
  get: function() {{ return bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "parentNode", {{
  get: function() {{ return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "parentElement", {{
  get: function() {{ return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "firstChild", {{
  get: function() {{ return bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "lastChild", {{
  get: function() {{ return bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "childNodes", {{
  get: function() {{ return this.getChildNodes(); }}
}});
Object.defineProperty(__bridgeNodeProto, "nodeType", {{
  get: function() {{ return this.getNodeType(); }}
}});
Object.defineProperty(__bridgeNodeProto, "isConnected", {{
  get: function() {{ return bridgeIsConnected(this); }}
}});
Object.defineProperty(__bridgeNodeProto, "ownerDocument", {{
  get: function() {{ return document; }}
}});
Object.defineProperty(__bridgeNodeProto, "namespaceURI", {{
  get: function() {{ return "http://www.w3.org/1999/xhtml"; }}
}});
Object.defineProperty(__bridgeNodeProto, "nodeName", {{
  get: function() {{
    var nt = this.getNodeType();
    if (nt === 3) return "#text";
    if (nt === 8) return "#comment";
    var t = $bridge_getTagName(this.__h);
    return t === null ? "" : t;
  }}
}});
Object.defineProperty(__bridgeNodeProto, "nodeValue", {{
  get: function() {{
    var nt = this.getNodeType();
    if (nt === 3 || nt === 8) return $bridge_getTextContent(this.__h);
    return null;
  }},
  set: function(value) {{
    var nt = this.getNodeType();
    if (nt === 3 || nt === 8) {{
      var oldVal = (__mutObservers.length > 0) ? $bridge_getTextContent(this.__h) : null;
      $bridge_setTextContent(this.__h, value == null ? "" : "" + value);
      __mutNotify("characterData", this, {{oldVal: oldVal}});
    }}
  }}
}});
Object.defineProperty(__bridgeNodeProto, "baseURI", {{
  get: function() {{ return (window.location && window.location.href) ? window.location.href : ""; }}
}});
__bridgeNodeProto.getRootNode = function(options) {{
  var composed = !!(options && options.composed);
  var n = this;
  while (true) {{
    var p = n.parentNode;
    if (!p) return n;
    n = p;
  }}
}};
__bridgeNodeProto.lookupPrefix = function(_ns) {{ return null; }};
__bridgeNodeProto.lookupNamespaceURI = function(_prefix) {{ return null; }};
__bridgeNodeProto.isDefaultNamespace = function(_ns) {{ return true; }};
//@@SECTION@@
var __bridgeElementProto = {{
  setAttribute: function(name, value) {{
    var oldVal = (__mutObservers.length > 0) ? $bridge_getAttribute(this.__h, name) : null;
    $bridge_setAttribute(this.__h, name, value);
    __mutNotify("attributes", this, {{attrName: name, oldVal: oldVal}});
    if (this.__ceUp && typeof this.attributeChangedCallback === "function") {{
      var entry = __ceRegistry && __ceRegistry[this.tagName ? this.tagName.toLowerCase() : ""];
      if (entry && entry.observedAttrs && entry.observedAttrs.indexOf(name) >= 0)
        try {{ this.attributeChangedCallback(name, oldVal, "" + value); }} catch(_e) {{}}
    }}
  }},
  getAttribute: function(name) {{
    return $bridge_getAttribute(this.__h, name);
  }},
  hasAttribute: function(name) {{
    return $bridge_hasAttribute(this.__h, name);
  }},
  setClassName: function(value) {{
    return $bridge_setClassName(this.__h, value);
  }},
  getClassName: function() {{
    return $bridge_getClassName(this.__h);
  }},
  removeAttribute: function(name) {{
    var oldVal = (__mutObservers.length > 0) ? $bridge_getAttribute(this.__h, name) : null;
    $bridge_removeAttribute(this.__h, name);
    __mutNotify("attributes", this, {{attrName: name, oldVal: oldVal}});
    if (this.__ceUp && typeof this.attributeChangedCallback === "function") {{
      var entry = __ceRegistry && __ceRegistry[this.tagName ? this.tagName.toLowerCase() : ""];
      if (entry && entry.observedAttrs && entry.observedAttrs.indexOf(name) >= 0)
        try {{ this.attributeChangedCallback(name, oldVal, null); }} catch(_e) {{}}
    }}
  }},
  getAttributeNames: function() {{
    var names = $bridge_getAttributeNames(this.__h);
    if (!names || names.length === 0) return [];
    return names.split(",");
  }},
  addClass: function(name) {{
    return $bridge_addClass(this.__h, name);
  }},
  hasClass: function(name) {{
    return $bridge_hasClass(this.__h, name);
  }},
  removeClass: function(name) {{
    return $bridge_removeClass(this.__h, name);
  }},
  toggleClass: function(name) {{
    return $bridge_toggleClass(this.__h, name);
  }},
  setStyle: function(name, value) {{
    return $bridge_setStyle(this.__h, name, value);
  }},
  toggleAttribute: function(name, force) {{
    if (force === true) {{
      this.setAttribute(name, "");
      return true;
    }}
    if (force === false) {{
      this.removeAttribute(name);
      return false;
    }}
    if (this.hasAttribute(name)) {{
      this.removeAttribute(name);
      return false;
    }}
    this.setAttribute(name, "");
    return true;
  }},
  getData: function(name) {{
    return this.getAttribute("data-" + name);
  }},
  setData: function(name, value) {{
    this.setAttribute("data-" + name, value);
  }},
  removeData: function(name) {{
    this.removeAttribute("data-" + name);
  }},
  getTagName: function() {{
    var v = $bridge_getTagName(this.__h);
    return v === null ? "" : v;
  }},
  getChildren: function() {{
    var arr = [];
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) bridgeArrayPush(arr, bridgeWrapNode(n.__h, __bridgeElementProto));
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return arr;
  }},
  getFirstElementChild: function() {{
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getLastElementChild: function() {{
    var n = bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_previousSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getNextElementSibling: function() {{
    var n = bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getPreviousElementSibling: function() {{
    var n = bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_previousSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  matches: function(selector) {{
    return $bridge_matches(this.__h, selector);
  }},
  closest: function(selector) {{
    var n = this;
    while (n) {{
      if ($bridge_isElement(n.__h) && $bridge_matches(n.__h, selector)) return n;
      n = n.parentElement;
    }}
    return null;
  }},
  querySelectorAll: function(selector) {{
    return bridgeCollectMatches(this, selector, false);
  }},
  querySelector: function(selector) {{
    var arr = bridgeCollectMatches(this, selector, false);
    return arr.length > 0 ? arr[0] : null;
  }},
  getElementsByClassName: function(className) {{
    if (!this || !this.__h) return [];
    return bridgeWrapHandleArray($bridge_queryByClass(this.__h, className));
  }},
  getElementsByTagName: function(tagName) {{
    if (!this || !this.__h) return [];
    return bridgeWrapHandleArray($bridge_queryByTag(this.__h, tagName));
  }},
  insertAdjacentElement: function(position, element) {{
    var pos = (position || "").toLowerCase();
    var el = bridgeNodeFromArg(element);
    if (!el || !el.__h) return null;
    if (pos === "beforebegin") this.before(el);
    else if (pos === "afterbegin") this.prepend(el);
    else if (pos === "beforeend") this.append(el);
    else if (pos === "afterend") this.after(el);
    else return null;
    return el;
  }},
  insertAdjacentText: function(position, text) {{
    var pos = (position || "").toLowerCase();
    var t = bridgeNodeFromArg(text);
    if (!t || !t.__h) return;
    if (pos === "beforebegin") this.before(t);
    else if (pos === "afterbegin") this.prepend(t);
    else if (pos === "beforeend") this.append(t);
    else if (pos === "afterend") this.after(t);
  }},
  insertAdjacentHTML: function(position, html) {{
    $bridge_insertAdjacentHTML(this.__h, position || "", html || "");
  }},
  click: function() {{
    var ev = new MouseEvent("click", {{
      bubbles: true,
      cancelable: true,
      isTrusted: false,
      clientX: 0,
      clientY: 0,
      button: 0,
      buttons: 1
    }});
    return bridgeDispatchEvent(this, ev);
  }},
  scrollIntoView: function(_arg) {{ $bc_scroll_into_view(this.__h); }},
  getClientRects: function() {{ return [this.getBoundingClientRect()]; }},
  getBoundingClientRect: function() {{
    var h = this.__h || 0;
    var x = $bridge_rect_x(h);
    var y = $bridge_rect_y(h);
    var w = $bridge_rect_w(h);
    var ht = $bridge_rect_h(h);
    return {{ left: x, top: y, right: x + w, bottom: y + ht, width: w, height: ht, x: x, y: y }};
  }},
  attachShadow: function(_init) {{
    var mode = (_init && _init.mode) || "open";
    var shadowHandle = $bridge_createShadowRoot(this.__h, mode);
    if (!shadowHandle || shadowHandle <= 0) {{
      return {{ host: this, mode: mode, innerHTML: "" }};
    }}
    var shadow = bridgeWrapNode(shadowHandle, __bridgeShadowRootProto);
    shadow.host = this;
    shadow.mode = mode;
    shadow.appendChild = __bridgeNodeProto.appendChild;
    shadow.removeChild = __bridgeNodeProto.removeChild;
    shadow.insertBefore = __bridgeNodeProto.insertBefore;
    shadow.querySelector = __bridgeNodeProto.querySelector;
    shadow.querySelectorAll = __bridgeNodeProto.querySelectorAll;
    shadow.getElementById = function(id) {{ return document.getElementById(id); }};
    Object.defineProperty(shadow, "innerHTML", {{
      get: function() {{ return ""; }},
      set: function(html) {{ $bridge_setInnerHTML(shadow.__h, html); }}
    }});
    if (mode === "open") this.__shadowRoot = shadow;
    return shadow;
  }}
}};
__bridgeElementProto.__proto__ = __bridgeNodeProto;
Object.defineProperty(__bridgeElementProto, "shadowRoot", {{
  get: function() {{ return this.__shadowRoot || null; }},
  configurable: true
}});
Object.defineProperty(__bridgeElementProto, "id", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "id");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "id", value); }}
}});
Object.defineProperty(__bridgeElementProto, "className", {{
  get: function() {{ return $bridge_getClassName(this.__h); }},
  set: function(value) {{ $bridge_setClassName(this.__h, value); }}
}});
Object.defineProperty(__bridgeElementProto, "classList", {{
  get: function() {{
    if (this.__bridgeClassList) return this.__bridgeClassList;
    var self = this;
    var cl = {{
      add: function() {{
        var i = 0;
        while (i < arguments.length) {{ self.addClass(arguments[i]); i = i + 1; }}
      }},
      remove: function() {{
        var i = 0;
        while (i < arguments.length) {{ self.removeClass(arguments[i]); i = i + 1; }}
      }},
      toggle: function(name, force) {{
        if (force === true) {{ self.addClass(name); return true; }}
        if (force === false) {{ self.removeClass(name); return false; }}
        return self.toggleClass(name);
      }},
      contains: function(name) {{ return self.hasClass(name); }},
      replace: function(oldToken, newToken) {{
        if (!self.hasClass(oldToken)) return false;
        self.removeClass(oldToken);
        self.addClass(newToken);
        return true;
      }},
      item: function(index) {{
        var cn = self.getClassName();
        if (!cn) return null;
        var parts = cn.split(" ");
        var filtered = [];
        var i = 0;
        while (i < parts.length) {{ if (parts[i] !== "") bridgeArrayPush(filtered, parts[i]); i = i + 1; }}
        return (index >= 0 && index < filtered.length) ? filtered[index] : null;
      }},
      forEach: function(cb, thisArg) {{
        var cn = self.getClassName();
        if (!cn) return;
        var parts = cn.split(" ");
        var idx = 0;
        var i = 0;
        while (i < parts.length) {{
          if (parts[i] !== "") {{ cb.call(thisArg, parts[i], idx, cl); idx = idx + 1; }}
          i = i + 1;
        }}
      }},
      entries: function() {{
        var cn = self.getClassName();
        var arr = [];
        if (cn) {{
          var parts = cn.split(" ");
          var idx = 0;
          var i = 0;
          while (i < parts.length) {{ if (parts[i] !== "") {{ bridgeArrayPush(arr, [idx, parts[i]]); idx = idx + 1; }} i = i + 1; }}
        }}
        return arr;
      }},
      keys: function() {{
        var cn = self.getClassName();
        var arr = [];
        if (cn) {{
          var parts = cn.split(" ");
          var idx = 0;
          var i = 0;
          while (i < parts.length) {{ if (parts[i] !== "") {{ bridgeArrayPush(arr, idx); idx = idx + 1; }} i = i + 1; }}
        }}
        return arr;
      }},
      values: function() {{
        var cn = self.getClassName();
        var arr = [];
        if (cn) {{
          var parts = cn.split(" ");
          var i = 0;
          while (i < parts.length) {{ if (parts[i] !== "") bridgeArrayPush(arr, parts[i]); i = i + 1; }}
        }}
        return arr;
      }},
      toString: function() {{ return self.getClassName(); }}
    }};
    try {{
      Object.defineProperty(cl, "value", {{
        get: function() {{ return self.getClassName(); }},
        set: function(v) {{ self.setClassName(v == null ? "" : "" + v); }}
      }});
      Object.defineProperty(cl, "length", {{
        get: function() {{
          var cn = self.getClassName();
          if (!cn) return 0;
          var parts = cn.split(" ");
          var count = 0;
          var i = 0;
          while (i < parts.length) {{ if (parts[i] !== "") count = count + 1; i = i + 1; }}
          return count;
        }}
      }});
    }} catch (_clErr) {{}}
    this.__bridgeClassList = cl;
    return cl;
  }}
}});
Object.defineProperty(__bridgeElementProto, "tagName", {{
  get: function() {{ return this.getTagName(); }}
}});
Object.defineProperty(__bridgeElementProto, "nodeName", {{
  get: function() {{ return this.getTagName(); }}
}});
Object.defineProperty(__bridgeElementProto, "children", {{
  get: function() {{ return this.getChildren(); }}
}});
Object.defineProperty(__bridgeElementProto, "childElementCount", {{
  get: function() {{ return this.getChildren().length; }}
}});
Object.defineProperty(__bridgeElementProto, "firstElementChild", {{
  get: function() {{ return this.getFirstElementChild(); }}
}});
Object.defineProperty(__bridgeElementProto, "lastElementChild", {{
  get: function() {{ return this.getLastElementChild(); }}
}});
Object.defineProperty(__bridgeElementProto, "nextElementSibling", {{
  get: function() {{ return this.getNextElementSibling(); }}
}});
Object.defineProperty(__bridgeElementProto, "previousElementSibling", {{
  get: function() {{ return this.getPreviousElementSibling(); }}
}});
Object.defineProperty(__bridgeElementProto, "dataset", {{
  get: function() {{
    var self = this;
    if (self.__datasetProxy) return self.__datasetProxy;
    var toAttr = function(name) {{
      var r = "data-";
      var i = 0;
      while (i < name.length) {{
        var c = name[i];
        if (c >= "A" && c <= "Z") {{ r = r + "-" + c.toLowerCase(); }}
        else {{ r = r + c; }}
        i = i + 1;
      }}
      return r;
    }};
    var p = new Proxy({{}}, {{
      get: function(_t, prop) {{
        if (typeof prop !== "string") return undefined;
        return self.getAttribute(toAttr(prop));
      }},
      set: function(_t, prop, val) {{
        if (typeof prop !== "string") return true;
        self.setAttribute(toAttr(prop), "" + val);
        return true;
      }},
      deleteProperty: function(_t, prop) {{
        if (typeof prop !== "string") return true;
        self.removeAttribute(toAttr(prop));
        return true;
      }}
    }});
    self.__datasetProxy = p;
    return p;
  }}
}});
Object.defineProperty(__bridgeElementProto, "outerHTML", {{
  get: function() {{
    var tag = (this.getTagName() || "").toLowerCase();
    if (!tag) return "";
    var cn = $bridge_getClassName(this.__h);
    var idAttr = $bridge_getAttribute(this.__h, "id");
    var open = "<" + tag;
    if (idAttr !== null) open = open + " id=\"" + idAttr + "\"";
    if (cn) open = open + " class=\"" + cn + "\"";
    open = open + ">";
    return open + (this.innerHTML || this.textContent || "") + "</" + tag + ">";
  }}
}});
Object.defineProperty(__bridgeElementProto, "innerText", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
Object.defineProperty(__bridgeElementProto, "slot", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "slot"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "slot", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeElementProto, "assignedSlot", {{
  get: function() {{ return null; }}
}});
Object.defineProperty(__bridgeElementProto, "attributes", {{
  get: function() {{
    var h = this.__h;
    var namesStr = $bridge_getAttributeNames(h);
    var names = (namesStr && namesStr.length > 0) ? namesStr.split(",") : [];
    var attrs = [];
    for (var ai = 0; ai < names.length; ai++) {{
      var aname = names[ai];
      var aval = $bridge_getAttribute(h, aname);
      attrs.push({{ name: aname, value: aval !== null ? aval : "", localName: aname, specified: true, nodeName: aname, nodeValue: aval !== null ? aval : "" }});
    }}
    attrs.length = names.length;
    attrs.getNamedItem = function(name) {{
      for (var gi = 0; gi < attrs.length; gi++) {{
        if (attrs[gi].name === name) return attrs[gi];
      }}
      return null;
    }};
    attrs.setNamedItem = function(_attr) {{}};
    attrs.removeNamedItem = function(_name) {{}};
    attrs.item = function(index) {{ return index >= 0 && index < attrs.length ? attrs[index] : null; }};
    return attrs;
  }}
}});
//@@SECTION@@
var __cssProps = [["display","display"],["visibility","visibility"],["opacity","opacity"],
["position","position"],["overflow","overflow"],["overflowX","overflow-x"],["overflowY","overflow-y"],
["width","width"],["height","height"],["minWidth","min-width"],["minHeight","min-height"],
["maxWidth","max-width"],["maxHeight","max-height"],["color","color"],
["backgroundColor","background-color"],["backgroundImage","background-image"],
["backgroundSize","background-size"],["backgroundPosition","background-position"],
["backgroundRepeat","background-repeat"],["background","background"],
["fontSize","font-size"],["fontFamily","font-family"],["fontWeight","font-weight"],
["fontStyle","font-style"],["lineHeight","line-height"],["letterSpacing","letter-spacing"],
["textAlign","text-align"],["textDecoration","text-decoration"],["textTransform","text-transform"],
["textOverflow","text-overflow"],["textIndent","text-indent"],["whiteSpace","white-space"],
["wordBreak","word-break"],["wordWrap","word-wrap"],["overflowWrap","overflow-wrap"],
["margin","margin"],["marginTop","margin-top"],["marginRight","margin-right"],
["marginBottom","margin-bottom"],["marginLeft","margin-left"],["padding","padding"],
["paddingTop","padding-top"],["paddingRight","padding-right"],["paddingBottom","padding-bottom"],
["paddingLeft","padding-left"],["border","border"],["borderTop","border-top"],
["borderRight","border-right"],["borderBottom","border-bottom"],["borderLeft","border-left"],
["borderWidth","border-width"],["borderStyle","border-style"],["borderColor","border-color"],
["borderRadius","border-radius"],["borderTopLeftRadius","border-top-left-radius"],
["borderTopRightRadius","border-top-right-radius"],["borderBottomLeftRadius","border-bottom-left-radius"],
["borderBottomRightRadius","border-bottom-right-radius"],["outline","outline"],
["outlineWidth","outline-width"],["outlineStyle","outline-style"],["outlineColor","outline-color"],
["top","top"],["left","left"],["right","right"],["bottom","bottom"],
["zIndex","z-index"],["float","float"],["cssFloat","float"],["clear","clear"],
["transform","transform"],["transition","transition"],["animation","animation"],
["flexDirection","flex-direction"],["flexWrap","flex-wrap"],["flex","flex"],
["flexGrow","flex-grow"],["flexShrink","flex-shrink"],["flexBasis","flex-basis"],
["justifyContent","justify-content"],["alignItems","align-items"],["alignSelf","align-self"],
["alignContent","align-content"],["gap","gap"],["rowGap","row-gap"],["columnGap","column-gap"],
["gridTemplateColumns","grid-template-columns"],["gridTemplateRows","grid-template-rows"],
["gridColumn","grid-column"],["gridRow","grid-row"],["gridArea","grid-area"],
["gridAutoFlow","grid-auto-flow"],["gridAutoColumns","grid-auto-columns"],
["gridAutoRows","grid-auto-rows"],["order","order"],
["cursor","cursor"],["pointerEvents","pointer-events"],["userSelect","user-select"],
["boxShadow","box-shadow"],["boxSizing","box-sizing"],["content","content"],
["listStyle","list-style"],["listStyleType","list-style-type"],
["verticalAlign","vertical-align"],["objectFit","object-fit"],["objectPosition","object-position"],
["resize","resize"],["appearance","appearance"],["willChange","will-change"],
["filter","filter"],["clipPath","clip-path"],["contain","contain"],
["touchAction","touch-action"],["overscrollBehavior","overscroll-behavior"],
["tableLayout","table-layout"],["borderCollapse","border-collapse"],["borderSpacing","border-spacing"],
["emptyCells","empty-cells"],["captionSide","caption-side"],
["fontVariant","font-variant"],["textShadow","text-shadow"],
["webkitLineClamp","webkit-line-clamp"],["webkitBoxOrient","webkit-box-orient"],
["backdropFilter","backdrop-filter"],["isolation","isolation"],["mixBlendMode","mix-blend-mode"],
["scrollBehavior","scroll-behavior"],["scrollMargin","scroll-margin"],["scrollPadding","scroll-padding"],
["aspectRatio","aspect-ratio"],["inset","inset"],["columnCount","column-count"],
["columnWidth","column-width"],["columns","columns"]];
Object.defineProperty(__bridgeElementProto, "style", {{
  get: function() {{
    if (this.__bridgeStyleObj) return this.__bridgeStyleObj;
    var self = this;
    var styleObj = {{
      setProperty: function(name, value) {{ return $bridge_setStyle(self.__h, name, value == null ? "" : "" + value); }},
      getPropertyValue: function(name) {{
        var styleText = $bridge_getAttribute(self.__h, "style");
        if (styleText === null) return "";
        var text = ("" + styleText).toLowerCase();
        var needle = ("" + name).toLowerCase();
        var parts = text.split(";");
        var i = 0;
        while (i < parts.length) {{
          var p = parts[i];
          var k = p.indexOf(":");
          if (k > 0) {{
            var key = p.slice(0, k).trim();
            if (key === needle) return p.slice(k + 1).trim();
          }}
          i = i + 1;
        }}
        return "";
      }},
      removeProperty: function(name) {{
        var prev = this.getPropertyValue(name);
        $bridge_setStyle(self.__h, name, "");
        return prev;
      }}
    }};
    try {{
      Object.defineProperty(styleObj, "cssText", {{
        get: function() {{
          var v = $bridge_getAttribute(self.__h, "style");
          return v === null ? "" : ("" + v);
        }},
        set: function(value) {{
          $bridge_setAttribute(self.__h, "style", value == null ? "" : "" + value);
        }}
      }});
    }} catch (_styleErr) {{}}
    var _si = 0;
    while (_si < __cssProps.length) {{
      (function(camel, css) {{
        try {{
          Object.defineProperty(styleObj, camel, {{
            get: function() {{ return styleObj.getPropertyValue(css); }},
            set: function(v) {{ styleObj.setProperty(css, v == null ? "" : "" + v); }},
            configurable: true
          }});
        }} catch (_cpe) {{}}
      }})(__cssProps[_si][0], __cssProps[_si][1]);
      _si = _si + 1;
    }}
    this.__bridgeStyleObj = styleObj;
    return styleObj;
  }}
}});
//@@SECTION@@
var __bridgeHTMLElementProto = {{}};
__bridgeHTMLElementProto.__proto__ = __bridgeElementProto;
__bridgeHTMLElementProto.focus = function() {{
  __bridgeActiveElement = this;
  return bridgeDispatchEvent(this, new Event("focus", {{ bubbles: false, cancelable: false, isTrusted: false }}));
}};
__bridgeHTMLElementProto.blur = function() {{
  if (__bridgeActiveElement && __bridgeActiveElement.__h === this.__h) __bridgeActiveElement = null;
  return bridgeDispatchEvent(this, new Event("blur", {{ bubbles: false, cancelable: false, isTrusted: false }}));
}};
Object.defineProperty(__bridgeHTMLElementProto, "hidden", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "hidden"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "hidden", "");
    else $bridge_removeAttribute(this.__h, "hidden");
  }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "tabIndex", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "tabindex");
    return v === null ? -1 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "tabindex", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "title", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "title");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "title", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "dir", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "dir");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "dir", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "lang", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "lang");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "lang", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetWidth", {{
  get: function() {{ return $bridge_rect_w(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetHeight", {{
  get: function() {{ return $bridge_rect_h(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetLeft", {{
  get: function() {{ return $bridge_rect_x(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetTop", {{
  get: function() {{ return $bridge_rect_y(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetParent", {{
  get: function() {{ return null; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollWidth", {{
  get: function() {{ return $bridge_rect_w(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollHeight", {{
  get: function() {{ return $bridge_rect_h(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollLeft", {{
  get: function() {{ return 0; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollTop", {{
  get: function() {{ return 0; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLElementProto, "clientWidth", {{
  get: function() {{ return $bridge_rect_w(this.__h || 0); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "clientHeight", {{
  get: function() {{ return $bridge_rect_h(this.__h || 0); }}
}});
var __bridgeHTMLDivElementProto = {{}};
__bridgeHTMLDivElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLSpanElementProto = {{}};
__bridgeHTMLSpanElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLAnchorElementProto = {{}};
__bridgeHTMLAnchorElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLAnchorElementProto, "href", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "href");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "href", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "target", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "target");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "target", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "rel", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rel");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rel", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "textContent", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "protocol", {{
  get: function() {{
    try {{ var u = this.href; var i = u.indexOf("://"); return i > 0 ? u.slice(0, i + 1) : ""; }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "hostname", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("://");
      if (i < 0) return "";
      var rest = u.slice(i + 3);
      var j = rest.indexOf("/"); var k = rest.indexOf(":");
      if (k > 0 && (j < 0 || k < j)) return rest.slice(0, k);
      return j > 0 ? rest.slice(0, j) : rest;
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "pathname", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("://");
      if (i < 0) return u;
      var rest = u.slice(i + 3);
      var j = rest.indexOf("/");
      if (j < 0) return "/";
      var k = rest.indexOf("?", j);
      var l = rest.indexOf("#", j);
      var end = rest.length;
      if (k > 0 && k < end) end = k;
      if (l > 0 && l < end) end = l;
      return rest.slice(j, end);
    }} catch(_e) {{ return "/"; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "search", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("?");
      if (i < 0) return "";
      var j = u.indexOf("#", i);
      return j > 0 ? u.slice(i, j) : u.slice(i);
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "hash", {{
  get: function() {{
    try {{ var u = this.href; var i = u.indexOf("#"); return i >= 0 ? u.slice(i) : ""; }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "host", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("://");
      if (i < 0) return "";
      var rest = u.slice(i + 3);
      var j = rest.indexOf("/");
      return j > 0 ? rest.slice(0, j) : rest;
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "port", {{
  get: function() {{
    try {{
      var h = this.host; var i = h.indexOf(":");
      return i > 0 ? h.slice(i + 1) : "";
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "origin", {{
  get: function() {{
    try {{ return this.protocol + "//" + this.host; }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "text", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
__bridgeHTMLAnchorElementProto.toString = function() {{ return this.href; }};
Object.defineProperty(__bridgeHTMLAnchorElementProto, "download", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "download"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "download", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "referrerPolicy", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "referrerpolicy"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "referrerpolicy", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "ping", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "ping"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "ping", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "hreflang", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "hreflang"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "hreflang", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLBodyElementProto = {{}};
__bridgeHTMLBodyElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLInputElementProto = {{}};
__bridgeHTMLInputElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLInputElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "placeholder", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "placeholder");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "placeholder", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "type", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "type");
    return v === null ? "text" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "text" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "checked", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "checked"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "checked", "");
    else $bridge_removeAttribute(this.__h, "checked");
  }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "required", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "required"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "required", ""); else $bridge_removeAttribute(this.__h, "required"); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "readOnly", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "readonly"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "readonly", ""); else $bridge_removeAttribute(this.__h, "readonly"); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "multiple", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "multiple"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "multiple", ""); else $bridge_removeAttribute(this.__h, "multiple"); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "autofocus", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "autofocus"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "autofocus", ""); else $bridge_removeAttribute(this.__h, "autofocus"); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "maxLength", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "maxlength"); return v === null ? -1 : (+v || -1); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "maxlength", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "minLength", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "minlength"); return v === null ? -1 : (+v || -1); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "minlength", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "min", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "min"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "min", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "max", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "max"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "max", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "step", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "step"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "step", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "pattern", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "pattern"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "pattern", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "size", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "size"); return v === null ? 20 : (+v || 20); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "size", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "autocomplete", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "autocomplete"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "autocomplete", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "defaultValue", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "value"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "form", {{
  get: function() {{
    var n = this.parentNode;
    while (n) {{
      if ($bridge_isElement(n.__h) && ($bridge_getTagName(n.__h) || "").toLowerCase() === "form") return n;
      n = n.parentNode;
    }}
    return null;
  }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "selectionStart", {{
  get: function() {{ return this.__h ? $bc_get_caret_pos(this.__h) : 0; }},
  set: function(v) {{ if (this.__h) $bc_set_caret_pos(this.__h, v); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "selectionEnd", {{
  get: function() {{ return this.__h ? $bc_get_caret_pos(this.__h) : 0; }},
  set: function(v) {{ if (this.__h) $bc_set_caret_pos(this.__h, v); }}
}});
__bridgeHTMLInputElementProto.select = function() {{
  if (this.__h) {{
    var len = (this.value || "").length;
    $bc_set_caret_pos(this.__h, len);
  }}
}};
__bridgeHTMLInputElementProto.setSelectionRange = function(start, _end, _dir) {{
  if (this.__h) $bc_set_caret_pos(this.__h, start);
}};
__bridgeHTMLInputElementProto.checkValidity = function() {{ return true; }};
__bridgeHTMLInputElementProto.reportValidity = function() {{ return true; }};
__bridgeHTMLInputElementProto.setCustomValidity = function(_msg) {{}};
// validity + validationMessage
var __validityStateProto = {{
  valueMissing: false, typeMismatch: false, patternMismatch: false,
  tooLong: false, tooShort: false, rangeUnderflow: false,
  rangeOverflow: false, stepMismatch: false, badInput: false,
  customError: false, valid: true
}};
Object.defineProperty(__bridgeHTMLInputElementProto, "validity", {{
  get: function() {{ return __validityStateProto; }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "validationMessage", {{
  get: function() {{ return ""; }}
}});
// labels property
Object.defineProperty(__bridgeHTMLInputElementProto, "labels", {{
  get: function() {{
    if (!this.id) return [];
    var id = this.id;
    var result = [];
    var all = document.getElementsByTagName("label");
    if (all) {{
      var i = 0;
      while (i < all.length) {{
        if (all[i].htmlFor === id) bridgeArrayPush(result, all[i]);
        i = i + 1;
      }}
    }}
    return result;
  }}
}});
// valueAsNumber / valueAsDate
Object.defineProperty(__bridgeHTMLInputElementProto, "valueAsNumber", {{
  get: function() {{ var n = parseFloat(this.value); return n; }},
  set: function(v) {{ this.value = "" + v; }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "valueAsDate", {{
  get: function() {{ try {{ return new Date(this.value); }} catch(e) {{ return null; }} }},
  set: function(v) {{ this.value = v ? v.toISOString().split("T")[0] : ""; }}
}});
//@@SECTION@@
var __bridgeHTMLCanvasElementProto = {{}};
__bridgeHTMLCanvasElementProto.__proto__ = __bridgeHTMLElementProto;
__bridgeHTMLCanvasElementProto.getContext = function(type) {{
  if (type === "2d") {{
    if (this.__ctx) return this.__ctx;
    var ctx = $bc_cvs_getContext(this.__h);
    this.__ctx = ctx;
    return ctx;
  }}
  return null;
}};
__bridgeHTMLCanvasElementProto.toDataURL = function() {{ return "data:,"; }};
__bridgeHTMLCanvasElementProto.toBlob = function(cb) {{ if (cb) cb(null); }};
Object.defineProperty(__bridgeHTMLCanvasElementProto, "width", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "width");
    return v === null ? 300 : (+v || 300);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "width", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLCanvasElementProto, "height", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "height");
    return v === null ? 150 : (+v || 150);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "height", "" + (value | 0)); }}
}});
var __bridgeHTMLImageElementProto = {{}};
__bridgeHTMLImageElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLImageElementProto, "src", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "src");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "src", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "alt", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "alt");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "alt", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "width", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "width");
    return v === null ? 0 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "width", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "height", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "height");
    return v === null ? 0 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "height", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "naturalWidth", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "naturalHeight", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "complete", {{
  get: function() {{ return true; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "crossOrigin", {{
  get: function() {{ return $bridge_getAttribute(this.__h, "crossorigin"); }},
  set: function(value) {{ if (value === null) $bridge_removeAttribute(this.__h, "crossorigin"); else $bridge_setAttribute(this.__h, "crossorigin", "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "loading", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "loading"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "loading", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "decoding", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "decoding"); return v === null ? "auto" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "decoding", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "currentSrc", {{
  get: function() {{ return this.src; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "srcset", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "srcset"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "srcset", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "sizes", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "sizes"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "sizes", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "useMap", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "usemap"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "usemap", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "isMap", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "ismap"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "ismap", ""); else $bridge_removeAttribute(this.__h, "ismap"); }}
}});
__bridgeHTMLImageElementProto.decode = function() {{ return undefined; }};
var __bridgeHTMLButtonElementProto = {{}};
__bridgeHTMLButtonElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLButtonElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "submit" : ("" + v).toLowerCase(); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "form", {{
  get: function() {{
    var n = this.parentNode;
    while (n) {{
      if ($bridge_isElement(n.__h) && ($bridge_getTagName(n.__h) || "").toLowerCase() === "form") return n;
      n = n.parentNode;
    }}
    return null;
  }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "formAction", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "formaction"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "formaction", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "formMethod", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "formmethod"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "formmethod", value == null ? "" : "" + value); }}
}});
__bridgeHTMLButtonElementProto.checkValidity = function() {{ return true; }};
__bridgeHTMLButtonElementProto.reportValidity = function() {{ return true; }};
Object.defineProperty(__bridgeHTMLButtonElementProto, "validity", {{
  get: function() {{ return __validityStateProto; }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "validationMessage", {{
  get: function() {{ return ""; }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "labels", {{
  get: function() {{
    if (!this.id) return [];
    var id = this.id;
    var result = [];
    var all = document.getElementsByTagName("label");
    if (all) {{
      var i = 0;
      while (i < all.length) {{
        if (all[i].htmlFor === id) bridgeArrayPush(result, all[i]);
        i = i + 1;
      }}
    }}
    return result;
  }}
}});
var __bridgeHTMLFormElementProto = {{}};
__bridgeHTMLFormElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLFormElementProto, "action", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "action");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "action", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "method", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "method");
    return v === null ? "get" : ("" + v).toLowerCase();
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "method", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "elements", {{
  get: function() {{
    var arr = [];
    var stack = [this];
    var rootH = this.__h;
    while (stack.length) {{
      var node = stack.pop();
      if (!node || !node.__h) continue;
      if (node.__h !== rootH && $bridge_isElement(node.__h)) {{
        var t = ($bridge_getTagName(node.__h) || "").toLowerCase();
        if (t === "input" || t === "select" || t === "textarea" || t === "button") {{
          bridgeArrayPush(arr, bridgeWrapNode(node.__h, __bridgeElementProto));
        }}
      }}
      var child = bridgeWrapNode($bridge_firstChild(node.__h), __bridgeNodeProto);
      var rev = [];
      while (child) {{ bridgeArrayPush(rev, child); child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto); }}
      var i = rev.length - 1;
      while (i >= 0) {{ bridgeArrayPush(stack, rev[i]); i = i - 1; }}
    }}
    return arr;
  }}
}});
__bridgeHTMLFormElementProto.submit = function() {{ if (this.__h) $bc_form_submit(this.__h); }};
__bridgeHTMLFormElementProto.reset = function() {{
  var ev = new Event("reset", {{ bubbles: true, cancelable: true }});
  var ok = bridgeDispatchEvent(this, ev);
  if (ok && this.__h) $bc_form_reset(this.__h);
}};
__bridgeHTMLFormElementProto.requestSubmit = function(_submitter) {{
  var ev = new Event("submit", {{ bubbles: true, cancelable: true }});
  var ok = bridgeDispatchEvent(this, ev);
  if (ok) this.submit();
}};
__bridgeHTMLFormElementProto.checkValidity = function() {{ return true; }};
__bridgeHTMLFormElementProto.reportValidity = function() {{ return true; }};
Object.defineProperty(__bridgeHTMLFormElementProto, "enctype", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "enctype"); return v === null ? "application/x-www-form-urlencoded" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "enctype", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "encoding", {{
  get: function() {{ return this.enctype; }},
  set: function(value) {{ this.enctype = value; }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "acceptCharset", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "accept-charset"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "accept-charset", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "autocomplete", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "autocomplete"); return v === null ? "on" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "autocomplete", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "noValidate", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "novalidate"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "novalidate", ""); else $bridge_removeAttribute(this.__h, "novalidate"); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "target", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "target"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "target", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "name", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "name"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "length", {{
  get: function() {{ return this.elements.length; }}
}});
//@@SECTION@@
var __bridgeHTMLSelectElementProto = {{}};
__bridgeHTMLSelectElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLSelectElementProto, "value", {{
  get: function() {{
    var opts = this.options;
    if (!opts || opts.length === 0) return "";
    var i = 0;
    while (i < opts.length) {{
      if (opts[i].selected) return opts[i].value;
      i = i + 1;
    }}
    return opts[0].value;
  }},
  set: function(value) {{
    var opts = this.options;
    if (!opts) return;
    var i = 0;
    while (i < opts.length) {{
      if (opts[i].value === ("" + value)) {{
        opts[i].selected = true;
      }} else {{
        opts[i].selected = false;
      }}
      i = i + 1;
    }}
  }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "selectedIndex", {{
  get: function() {{
    var opts = this.options;
    if (!opts) return -1;
    var i = 0;
    while (i < opts.length) {{
      if (opts[i].selected) return i;
      i = i + 1;
    }}
    return opts.length > 0 ? 0 : -1;
  }},
  set: function(idx) {{
    var opts = this.options;
    if (!opts) return;
    var i = 0;
    while (i < opts.length) {{
      opts[i].selected = (i === idx);
      i = i + 1;
    }}
  }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "options", {{
  get: function() {{ return bridgeCollectMatches(this, "option", false); }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "multiple", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "multiple"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "multiple", ""); else $bridge_removeAttribute(this.__h, "multiple"); }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "length", {{
  get: function() {{ return this.options.length; }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "type", {{
  get: function() {{ return this.multiple ? "select-multiple" : "select-one"; }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "selectedOptions", {{
  get: function() {{
    var opts = this.options;
    var selected = [];
    var i = 0;
    while (i < opts.length) {{ if (opts[i].selected) bridgeArrayPush(selected, opts[i]); i = i + 1; }}
    return selected;
  }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "required", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "required"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "required", ""); else $bridge_removeAttribute(this.__h, "required"); }}
}});
__bridgeHTMLSelectElementProto.add = function(element, before) {{
  if (before) this.insertBefore(element, before);
  else this.appendChild(element);
}};
__bridgeHTMLSelectElementProto.remove = function(index) {{
  var opts = this.options;
  if (index >= 0 && index < opts.length) this.removeChild(opts[index]);
}};
__bridgeHTMLSelectElementProto.item = function(index) {{
  var opts = this.options;
  return (index >= 0 && index < opts.length) ? opts[index] : null;
}};
__bridgeHTMLSelectElementProto.checkValidity = function() {{ return true; }};
__bridgeHTMLSelectElementProto.reportValidity = function() {{ return true; }};
Object.defineProperty(__bridgeHTMLSelectElementProto, "validity", {{
  get: function() {{ return __validityStateProto; }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "validationMessage", {{
  get: function() {{ return ""; }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "labels", {{
  get: function() {{
    if (!this.id) return [];
    var id = this.id;
    var result = [];
    var all = document.getElementsByTagName("label");
    if (all) {{
      var i = 0;
      while (i < all.length) {{
        if (all[i].htmlFor === id) bridgeArrayPush(result, all[i]);
        i = i + 1;
      }}
    }}
    return result;
  }}
}});
var __bridgeHTMLOptionElementProto = {{}};
__bridgeHTMLOptionElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLOptionElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? this.textContent : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "selected", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "selected"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "selected", "");
    else $bridge_removeAttribute(this.__h, "selected");
  }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "text", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "label", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "label");
    return v === null ? this.textContent : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "label", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "index", {{
  get: function() {{
    var parent = this.parentNode;
    if (!parent) return 0;
    var opts = bridgeCollectMatches(parent, "option", false);
    var i = 0;
    while (i < opts.length) {{ if (opts[i].__h === this.__h) return i; i = i + 1; }}
    return 0;
  }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "disabled", ""); else $bridge_removeAttribute(this.__h, "disabled"); }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "defaultSelected", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "selected"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "selected", ""); else $bridge_removeAttribute(this.__h, "selected"); }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "form", {{
  get: function() {{
    var n = this.parentNode;
    while (n) {{
      if ($bridge_isElement(n.__h) && ($bridge_getTagName(n.__h) || "").toLowerCase() === "form") return n;
      n = n.parentNode;
    }}
    return null;
  }}
}});
var __bridgeHTMLTextAreaElementProto = {{}};
__bridgeHTMLTextAreaElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    if (v !== null) return "" + v;
    return this.textContent;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "placeholder", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "placeholder");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "placeholder", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "rows", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rows");
    return v === null ? 2 : (+v || 2);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rows", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "cols", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "cols");
    return v === null ? 20 : (+v || 20);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "cols", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "readOnly", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "readonly"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "readonly", ""); else $bridge_removeAttribute(this.__h, "readonly"); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "required", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "required"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "required", ""); else $bridge_removeAttribute(this.__h, "required"); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "maxLength", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "maxlength"); return v === null ? -1 : (+v || -1); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "maxlength", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "defaultValue", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "wrap", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "wrap"); return v === null ? "soft" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "wrap", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "form", {{
  get: function() {{
    var n = this.parentNode;
    while (n) {{
      if ($bridge_isElement(n.__h) && ($bridge_getTagName(n.__h) || "").toLowerCase() === "form") return n;
      n = n.parentNode;
    }}
    return null;
  }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "selectionStart", {{
  get: function() {{ return this.__h ? $bc_get_caret_pos(this.__h) : 0; }},
  set: function(v) {{ if (this.__h) $bc_set_caret_pos(this.__h, v); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "selectionEnd", {{
  get: function() {{ return this.__h ? $bc_get_caret_pos(this.__h) : 0; }},
  set: function(v) {{ if (this.__h) $bc_set_caret_pos(this.__h, v); }}
}});
__bridgeHTMLTextAreaElementProto.select = function() {{
  if (this.__h) {{
    var len = (this.value || "").length;
    $bc_set_caret_pos(this.__h, len);
  }}
}};
__bridgeHTMLTextAreaElementProto.setSelectionRange = function(start, _end, _dir) {{
  if (this.__h) $bc_set_caret_pos(this.__h, start);
}};
__bridgeHTMLTextAreaElementProto.checkValidity = function() {{ return true; }};
__bridgeHTMLTextAreaElementProto.reportValidity = function() {{ return true; }};
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "validity", {{
  get: function() {{ return __validityStateProto; }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "validationMessage", {{
  get: function() {{ return ""; }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "labels", {{
  get: function() {{
    if (!this.id) return [];
    var id = this.id;
    var result = [];
    var all = document.getElementsByTagName("label");
    if (all) {{
      var i = 0;
      while (i < all.length) {{
        if (all[i].htmlFor === id) bridgeArrayPush(result, all[i]);
        i = i + 1;
      }}
    }}
    return result;
  }}
}});
var __bridgeHTMLTableElementProto = {{}};
__bridgeHTMLTableElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableElementProto, "rows", {{
  get: function() {{ return bridgeCollectMatches(this, "tr", false); }}
}});
Object.defineProperty(__bridgeHTMLTableElementProto, "tBodies", {{
  get: function() {{ return bridgeCollectMatches(this, "tbody", false); }}
}});
Object.defineProperty(__bridgeHTMLTableElementProto, "tHead", {{
  get: function() {{ return bridgeFirstMatch(this, "thead", false); }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLTableElementProto, "tFoot", {{
  get: function() {{ return bridgeFirstMatch(this, "tfoot", false); }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLTableElementProto, "caption", {{
  get: function() {{ return bridgeFirstMatch(this, "caption", false); }},
  set: function(_v) {{}}
}});
__bridgeHTMLTableElementProto.createTHead = function() {{
  var existing = bridgeFirstMatch(this, "thead", false);
  if (existing) return existing;
  var thead = bridgeWrapNode($bridge_createElement("thead"), bridgeProtoForTag("thead"));
  var first = this.getFirstChild();
  if (first) this.insertBefore(thead, first);
  else this.appendChild(thead);
  return thead;
}};
__bridgeHTMLTableElementProto.createTBody = function() {{
  var tbody = bridgeWrapNode($bridge_createElement("tbody"), bridgeProtoForTag("tbody"));
  this.appendChild(tbody);
  return tbody;
}};
__bridgeHTMLTableElementProto.createTFoot = function() {{
  var existing = bridgeFirstMatch(this, "tfoot", false);
  if (existing) return existing;
  var tfoot = bridgeWrapNode($bridge_createElement("tfoot"), bridgeProtoForTag("tfoot"));
  this.appendChild(tfoot);
  return tfoot;
}};
__bridgeHTMLTableElementProto.createCaption = function() {{
  var existing = bridgeFirstMatch(this, "caption", false);
  if (existing) return existing;
  var caption = bridgeWrapNode($bridge_createElement("caption"), bridgeProtoForTag("caption"));
  var first = this.getFirstChild();
  if (first) this.insertBefore(caption, first);
  else this.appendChild(caption);
  return caption;
}};
__bridgeHTMLTableElementProto.insertRow = function(index) {{
  var row = bridgeWrapNode($bridge_createElement("tr"), bridgeProtoForTag("tr"));
  var rows = this.rows;
  if (index === undefined || index < 0 || index >= rows.length) {{
    var tbody = bridgeFirstMatch(this, "tbody", false);
    if (!tbody) {{
      tbody = bridgeWrapNode($bridge_createElement("tbody"), bridgeProtoForTag("tbody"));
      this.appendChild(tbody);
    }}
    tbody.appendChild(row);
  }} else {{
    var ref = rows[index];
    var p = ref.parentNode;
    if (p) p.insertBefore(row, ref);
    else this.appendChild(row);
  }}
  return row;
}};
__bridgeHTMLTableElementProto.deleteRow = function(index) {{
  var rows = this.rows;
  if (index >= 0 && index < rows.length) {{
    var row = rows[index];
    var p = row.parentNode;
    if (p) p.removeChild(row);
  }}
}};
__bridgeHTMLTableElementProto.deleteCaption = function() {{
  var c = bridgeFirstMatch(this, "caption", false);
  if (c) this.removeChild(c);
}};
__bridgeHTMLTableElementProto.deleteTHead = function() {{
  var h = bridgeFirstMatch(this, "thead", false);
  if (h) this.removeChild(h);
}};
__bridgeHTMLTableElementProto.deleteTFoot = function() {{
  var f = bridgeFirstMatch(this, "tfoot", false);
  if (f) this.removeChild(f);
}};
var __bridgeHTMLTableRowElementProto = {{}};
__bridgeHTMLTableRowElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableRowElementProto, "cells", {{
  get: function() {{
    var arr = [];
    var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (child) {{
      if ($bridge_isElement(child.__h)) {{
        var t = ($bridge_getTagName(child.__h) || "").toLowerCase();
        if (t === "td" || t === "th") bridgeArrayPush(arr, bridgeWrapNode(child.__h, __bridgeElementProto));
      }}
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    return arr;
  }}
}});
Object.defineProperty(__bridgeHTMLTableRowElementProto, "rowIndex", {{
  get: function() {{
    var table = this.parentNode;
    if (!table) return -1;
    var parentTag = ($bridge_getTagName(table.__h) || "").toLowerCase();
    if (parentTag === "thead" || parentTag === "tbody" || parentTag === "tfoot") table = table.parentNode;
    if (!table) return -1;
    var rows = bridgeCollectMatches(table, "tr", false);
    var i = 0;
    while (i < rows.length) {{ if (rows[i].__h === this.__h) return i; i = i + 1; }}
    return -1;
  }}
}});
Object.defineProperty(__bridgeHTMLTableRowElementProto, "sectionRowIndex", {{
  get: function() {{
    var section = this.parentNode;
    if (!section) return -1;
    var rows = bridgeCollectMatches(section, "tr", false);
    var i = 0;
    while (i < rows.length) {{ if (rows[i].__h === this.__h) return i; i = i + 1; }}
    return -1;
  }}
}});
__bridgeHTMLTableRowElementProto.insertCell = function(index) {{
  var cell = bridgeWrapNode($bridge_createElement("td"), bridgeProtoForTag("td"));
  var cells = this.cells;
  if (index === undefined || index < 0 || index >= cells.length) {{
    this.appendChild(cell);
  }} else {{
    this.insertBefore(cell, cells[index]);
  }}
  return cell;
}};
__bridgeHTMLTableRowElementProto.deleteCell = function(index) {{
  var cells = this.cells;
  if (index >= 0 && index < cells.length) this.removeChild(cells[index]);
}};
var __bridgeHTMLTableCellElementProto = {{}};
__bridgeHTMLTableCellElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableCellElementProto, "colSpan", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "colspan");
    return v === null ? 1 : (+v || 1);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "colspan", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTableCellElementProto, "rowSpan", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rowspan");
    return v === null ? 1 : (+v || 1);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rowspan", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTableCellElementProto, "cellIndex", {{
  get: function() {{
    var row = this.parentNode;
    if (!row) return -1;
    var cells = [];
    var c = bridgeWrapNode($bridge_firstChild(row.__h), __bridgeNodeProto);
    while (c) {{
      if ($bridge_isElement(c.__h)) {{
        var ct = ($bridge_getTagName(c.__h) || "").toLowerCase();
        if (ct === "td" || ct === "th") bridgeArrayPush(cells, c);
      }}
      c = bridgeWrapNode($bridge_nextSibling(c.__h), __bridgeNodeProto);
    }}
    var i = 0;
    while (i < cells.length) {{ if (cells[i].__h === this.__h) return i; i = i + 1; }}
    return -1;
  }}
}});
Object.defineProperty(__bridgeHTMLTableCellElementProto, "headers", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "headers"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "headers", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTableCellElementProto, "scope", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "scope"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "scope", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLLabelElementProto = {{}};
__bridgeHTMLLabelElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLLabelElementProto, "htmlFor", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "for");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "for", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLabelElementProto, "control", {{
  get: function() {{
    var forId = this.htmlFor;
    return forId ? document.getElementById(forId) : null;
  }}
}});
//@@SECTION@@
var __bridgeDocumentFragmentProto = {{}};
__bridgeDocumentFragmentProto.__proto__ = __bridgeNodeProto;
var __bridgeShadowRootProto = {{}};
__bridgeShadowRootProto.__proto__ = __bridgeDocumentFragmentProto;
var __bridgeCharacterDataProto = {{}};
__bridgeCharacterDataProto.__proto__ = __bridgeNodeProto;
var __bridgeTextProto = {{}};
__bridgeTextProto.__proto__ = __bridgeCharacterDataProto;
Object.defineProperty(__bridgeTextProto, "data", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeTextProto, "length", {{
  get: function() {{ return ($bridge_getTextContent(this.__h) || "").length; }}
}});
Object.defineProperty(__bridgeTextProto, "wholeText", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }}
}});
var __bridgeCommentProto = {{}};
__bridgeCommentProto.__proto__ = __bridgeCharacterDataProto;
Object.defineProperty(__bridgeCommentProto, "data", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});
var __bridgeCDATASectionProto = {{}};
__bridgeCDATASectionProto.__proto__ = __bridgeCharacterDataProto;
var __bridgeProcessingInstructionProto = {{}};
__bridgeProcessingInstructionProto.__proto__ = __bridgeCharacterDataProto;

var __bridgeHTMLParagraphElementProto = {{}};
__bridgeHTMLParagraphElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLHeadingElementProto = {{}};
__bridgeHTMLHeadingElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLUListElementProto = {{}};
__bridgeHTMLUListElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLOListElementProto = {{}};
__bridgeHTMLOListElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLOListElementProto, "start", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "start"); return v === null ? 1 : (+v || 1); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "start", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLOListElementProto, "reversed", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "reversed"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "reversed", ""); else $bridge_removeAttribute(this.__h, "reversed"); }}
}});
var __bridgeHTMLLIElementProto = {{}};
__bridgeHTMLLIElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLLIElementProto, "value", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "value"); return v === null ? 0 : (+v || 0); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", "" + (value | 0)); }}
}});
var __bridgeHTMLPreElementProto = {{}};
__bridgeHTMLPreElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLHRElementProto = {{}};
__bridgeHTMLHRElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLBRElementProto = {{}};
__bridgeHTMLBRElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLQuoteElementProto = {{}};
__bridgeHTMLQuoteElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLQuoteElementProto, "cite", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "cite"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "cite", value == null ? "" : "" + value); }}
}});

var __bridgeHTMLMediaElementProto = {{}};
__bridgeHTMLMediaElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLMediaElementProto, "src", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "src"); return v === null ? "" : ("" + v); }},
  set: function(value) {{
    var s = value == null ? "" : "" + value;
    $bridge_setAttribute(this.__h, "src", s);
    if (s && s.substring(0, 5) === "blob:") {{
      var obj = typeof __blobUrls !== "undefined" ? __blobUrls[s] : undefined;
      if (obj && obj._isMSE) {{
        var mseId = $bc_mse_open(this.__h);
        obj._mseId = mseId;
        obj._videoEl = this;
        obj.readyState = "open";
        if (obj._onsourceopen) obj._onsourceopen();
        return;
      }}
    }}
    if (s) $bc_vid_open(this.__h, s);
  }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "currentTime", {{
  get: function() {{ return $bc_vid_getCurrentTime(this.__h); }}, set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "duration", {{
  get: function() {{ return $bc_vid_getDuration(this.__h); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "paused", {{
  get: function() {{ return $bc_vid_getPaused(this.__h); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "ended", {{
  get: function() {{ return false; }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "volume", {{
  get: function() {{ return 1; }}, set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "muted", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "muted"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "muted", ""); else $bridge_removeAttribute(this.__h, "muted"); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "autoplay", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "autoplay"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "autoplay", ""); else $bridge_removeAttribute(this.__h, "autoplay"); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "loop", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "loop"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "loop", ""); else $bridge_removeAttribute(this.__h, "loop"); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "controls", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "controls"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "controls", ""); else $bridge_removeAttribute(this.__h, "controls"); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "preload", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "preload"); return v === null ? "auto" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "preload", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "readyState", {{
  get: function() {{ return $bc_vid_getReadyState(this.__h); }}
}});
Object.defineProperty(__bridgeHTMLMediaElementProto, "networkState", {{
  get: function() {{ return 0; }}
}});
__bridgeHTMLMediaElementProto.play = function() {{
  var s = $bridge_getAttribute(this.__h, "src");
  if (s && s !== "" && !(s.substring(0, 5) === "blob:")) $bc_vid_open(this.__h, s);
  $bc_vid_play(this.__h);
  return Promise.resolve();
}};
__bridgeHTMLMediaElementProto.pause = function() {{ $bc_vid_pause(this.__h); }};
__bridgeHTMLMediaElementProto.load = function() {{
  var s = $bridge_getAttribute(this.__h, "src");
  if (s && s !== "") $bc_vid_open(this.__h, s);
}};
__bridgeHTMLMediaElementProto.canPlayType = function(type) {{
  if (type && (type.indexOf("mp4") >= 0 || type.indexOf("webm") >= 0 || type.indexOf("ogg") >= 0 || type.indexOf("mpegurl") >= 0 || type.indexOf("mp2t") >= 0)) return "maybe";
  return "";
}};

var __bridgeHTMLVideoElementProto = {{}};
__bridgeHTMLVideoElementProto.__proto__ = __bridgeHTMLMediaElementProto;
Object.defineProperty(__bridgeHTMLVideoElementProto, "width", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "width"); return v === null ? 0 : (+v || 0); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "width", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLVideoElementProto, "height", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "height"); return v === null ? 0 : (+v || 0); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "height", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLVideoElementProto, "videoWidth", {{ get: function() {{ return $bc_vid_getVideoWidth(this.__h); }} }});
Object.defineProperty(__bridgeHTMLVideoElementProto, "videoHeight", {{ get: function() {{ return $bc_vid_getVideoHeight(this.__h); }} }});
Object.defineProperty(__bridgeHTMLVideoElementProto, "poster", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "poster"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "poster", value == null ? "" : "" + value); }}
}});

var __bridgeHTMLAudioElementProto = {{}};
__bridgeHTMLAudioElementProto.__proto__ = __bridgeHTMLMediaElementProto;

var __bridgeHTMLSourceElementProto = {{}};
__bridgeHTMLSourceElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLSourceElementProto, "src", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "src"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "src", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSourceElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSourceElementProto, "media", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "media"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "media", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSourceElementProto, "srcset", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "srcset"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "srcset", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSourceElementProto, "sizes", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "sizes"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "sizes", value == null ? "" : "" + value); }}
}});

var __bridgeHTMLIFrameElementProto = {{}};
__bridgeHTMLIFrameElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLIFrameElementProto, "src", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "src"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "src", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "name", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "name"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "sandbox", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "sandbox"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "sandbox", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "width", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "width"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "width", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "height", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "height"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "height", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "contentWindow", {{ get: function() {{ return null; }} }});
Object.defineProperty(__bridgeHTMLIFrameElementProto, "contentDocument", {{ get: function() {{ return null; }} }});

var __bridgeHTMLStyleElementProto = {{}};
__bridgeHTMLStyleElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLStyleElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLStyleElementProto, "media", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "media"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "media", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLStyleElementProto, "sheet", {{ get: function() {{ return null; }} }});

var __bridgeHTMLScriptElementProto = {{}};
__bridgeHTMLScriptElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLScriptElementProto, "src", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "src"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "src", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "async", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "async"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "async", ""); else $bridge_removeAttribute(this.__h, "async"); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "defer", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "defer"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "defer", ""); else $bridge_removeAttribute(this.__h, "defer"); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "crossOrigin", {{
  get: function() {{ return $bridge_getAttribute(this.__h, "crossorigin"); }},
  set: function(value) {{ if (value === null) $bridge_removeAttribute(this.__h, "crossorigin"); else $bridge_setAttribute(this.__h, "crossorigin", "" + value); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "integrity", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "integrity"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "integrity", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "noModule", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "nomodule"); }},
  set: function(value) {{ if (value) $bridge_setAttribute(this.__h, "nomodule", ""); else $bridge_removeAttribute(this.__h, "nomodule"); }}
}});
Object.defineProperty(__bridgeHTMLScriptElementProto, "text", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});

var __bridgeHTMLLinkElementProto = {{}};
__bridgeHTMLLinkElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLLinkElementProto, "href", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "href"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "href", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "rel", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "rel"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rel", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "type", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "type"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "media", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "media"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "media", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "crossOrigin", {{
  get: function() {{ return $bridge_getAttribute(this.__h, "crossorigin"); }},
  set: function(value) {{ if (value === null) $bridge_removeAttribute(this.__h, "crossorigin"); else $bridge_setAttribute(this.__h, "crossorigin", "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "integrity", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "integrity"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "integrity", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLLinkElementProto, "sheet", {{ get: function() {{ return null; }} }});

var __bridgeHTMLMetaElementProto = {{}};
__bridgeHTMLMetaElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLMetaElementProto, "content", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "content"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "content", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLMetaElementProto, "name", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "name"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLMetaElementProto, "httpEquiv", {{
  get: function() {{ var v = $bridge_getAttribute(this.__h, "http-equiv"); return v === null ? "" : ("" + v); }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "http-equiv", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLMetaElementProto, "charset", {{
  get: function() {{ return $bridge_getAttribute(this.__h, "charset"); }},
  set: function(value) {{ if (value === null) $bridge_removeAttribute(this.__h, "charset"); else $bridge_setAttribute(this.__h, "charset", "" + value); }}
}});

function bridgeProtoForTag(tag) {{
  try {{ globalThis.__bridgeHelperMark = "proto-enter:" + (typeof tag); }} catch (_bridge_proto_mark_err) {{}}
  if (typeof tag !== "string") return __bridgeHTMLElementProto;
  var t = tag;
  if (t === "div") return __bridgeHTMLDivElementProto;
  if (t === "span") return __bridgeHTMLSpanElementProto;
  if (t === "a") return __bridgeHTMLAnchorElementProto;
  if (t === "body") return __bridgeHTMLBodyElementProto;
  if (t === "input") return __bridgeHTMLInputElementProto;
  if (t === "canvas") return __bridgeHTMLCanvasElementProto;
  if (t === "img") return __bridgeHTMLImageElementProto;
  if (t === "button") return __bridgeHTMLButtonElementProto;
  if (t === "form") return __bridgeHTMLFormElementProto;
  if (t === "select") return __bridgeHTMLSelectElementProto;
  if (t === "option") return __bridgeHTMLOptionElementProto;
  if (t === "textarea") return __bridgeHTMLTextAreaElementProto;
  if (t === "table") return __bridgeHTMLTableElementProto;
  if (t === "tr") return __bridgeHTMLTableRowElementProto;
  if (t === "td" || t === "th") return __bridgeHTMLTableCellElementProto;
  if (t === "label") return __bridgeHTMLLabelElementProto;
  if (t === "p") return __bridgeHTMLParagraphElementProto;
  if (t === "h1" || t === "h2" || t === "h3" || t === "h4" || t === "h5" || t === "h6") return __bridgeHTMLHeadingElementProto;
  if (t === "ul") return __bridgeHTMLUListElementProto;
  if (t === "ol") return __bridgeHTMLOListElementProto;
  if (t === "li") return __bridgeHTMLLIElementProto;
  if (t === "pre") return __bridgeHTMLPreElementProto;
  if (t === "hr") return __bridgeHTMLHRElementProto;
  if (t === "br") return __bridgeHTMLBRElementProto;
  if (t === "blockquote" || t === "q") return __bridgeHTMLQuoteElementProto;
  if (t === "video") return __bridgeHTMLVideoElementProto;
  if (t === "audio") return __bridgeHTMLAudioElementProto;
  if (t === "source") return __bridgeHTMLSourceElementProto;
  if (t === "iframe") return __bridgeHTMLIFrameElementProto;
  if (t === "style") return __bridgeHTMLStyleElementProto;
  if (t === "script") return __bridgeHTMLScriptElementProto;
  if (t === "link") return __bridgeHTMLLinkElementProto;
  if (t === "meta") return __bridgeHTMLMetaElementProto;
  if (t === "template") return __bridgeHTMLTemplateElementProto;
  try {{ globalThis.__bridgeHelperMark = "proto-exit:" + t; }} catch (_bridge_proto_mark2_err) {{}}
  return __bridgeHTMLElementProto;
}}

function bridgeNodeFromArg(arg) {{
  if (arg === null || arg === undefined) return null;
  if (arg.__h) return arg;
  if (typeof arg === "string") return bridgeWrapNode($bridge_createTextNode(arg), __bridgeTextProto);
  return bridgeWrapNode($bridge_createTextNode("" + arg), __bridgeTextProto);
}}

function bridgeWrapHandleArray(handles) {{
  var arr = [];
  var i = 0;
  while (i < handles.length) {{
    var w = bridgeWrapNode(handles[i], __bridgeElementProto);
    if (w) bridgeArrayPush(arr, w);
    i = i + 1;
  }}
  return arr;
}}

function bridgeCollectMatches(rootNode, selector, includeRoot) {{
  var rootH = rootNode ? rootNode.__h : 0;
  if (!rootH) return [];
  var handles = $bridge_queryAll(rootH, selector);
  return bridgeWrapHandleArray(handles);
}}

function bridgeSetPrototype(obj, proto) {{
  if (!obj || !proto) return obj;
  try {{
    obj.__proto__ = proto;
  }} catch (_bridge_set_proto_dunder_err) {{}}
  try {{
    obj["__proto_shadow__"] = proto;
    if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(obj, "__proto_shadow__", 5);
  }} catch (_bridge_set_proto_shadow_err) {{}}
  try {{
    if (typeof $bc_idb_set_proto === "function") $bc_idb_set_proto(obj, proto);
  }} catch (_bridge_set_proto_native_err) {{}}
  if (Object.setPrototypeOf) {{
    Object.setPrototypeOf(obj, proto);
  }} else {{
    obj.__proto__ = proto;
  }}
  return obj;
}}

function bridgeCopyProtoSurface(target, source) {{
  if (!target || !source) return target;
  var names = [];
  try {{
    names = Object.getOwnPropertyNames(source);
  }} catch (_bridge_copy_names_err) {{
    return target;
  }}
  var i = 0;
  while (i < names.length) {{
    var name = names[i];
    if (name !== "__proto__" && !Object.prototype.hasOwnProperty.call(target, name)) {{
      try {{
        Object.defineProperty(target, name, Object.getOwnPropertyDescriptor(source, name));
      }} catch (_bridge_copy_desc_err) {{
        try {{
          var v = source[name];
          if (v !== undefined) target[name] = v;
        }} catch (_bridge_copy_assign_err) {{}}
      }}
    }}
    i = i + 1;
  }}
  return target;
}}

function bridgeApplyKnownSurface(node, protoObj) {{
  if (!node) return node;
  if (!protoObj) protoObj = __bridgeElementProto;
  bridgeCopyProtoSurface(node, protoObj);
  if (protoObj === __bridgeHTMLBodyElementProto ||
      protoObj === __bridgeHTMLDivElementProto ||
      protoObj === __bridgeHTMLSpanElementProto ||
      protoObj === __bridgeHTMLAnchorElementProto ||
      protoObj === __bridgeHTMLInputElementProto ||
      protoObj === __bridgeHTMLCanvasElementProto ||
      protoObj === __bridgeHTMLImageElementProto ||
      protoObj === __bridgeHTMLButtonElementProto ||
      protoObj === __bridgeHTMLFormElementProto ||
      protoObj === __bridgeHTMLSelectElementProto ||
      protoObj === __bridgeHTMLOptionElementProto ||
      protoObj === __bridgeHTMLTextAreaElementProto ||
      protoObj === __bridgeHTMLTableElementProto ||
      protoObj === __bridgeHTMLTableRowElementProto ||
      protoObj === __bridgeHTMLTableCellElementProto ||
      protoObj === __bridgeHTMLLabelElementProto ||
      protoObj === __bridgeHTMLParagraphElementProto ||
      protoObj === __bridgeHTMLHeadingElementProto ||
      protoObj === __bridgeHTMLUListElementProto ||
      protoObj === __bridgeHTMLOListElementProto ||
      protoObj === __bridgeHTMLLIElementProto ||
      protoObj === __bridgeHTMLPreElementProto ||
      protoObj === __bridgeHTMLHRElementProto ||
      protoObj === __bridgeHTMLBRElementProto ||
      protoObj === __bridgeHTMLQuoteElementProto ||
      protoObj === __bridgeHTMLMediaElementProto ||
      protoObj === __bridgeHTMLVideoElementProto ||
      protoObj === __bridgeHTMLAudioElementProto ||
      protoObj === __bridgeHTMLSourceElementProto ||
      protoObj === __bridgeHTMLIFrameElementProto ||
      protoObj === __bridgeHTMLStyleElementProto ||
      protoObj === __bridgeHTMLScriptElementProto ||
      protoObj === __bridgeHTMLLinkElementProto ||
      protoObj === __bridgeHTMLMetaElementProto ||
      protoObj === __bridgeHTMLTemplateElementProto) {{
    bridgeCopyProtoSurface(node, __bridgeHTMLElementProto);
    bridgeCopyProtoSurface(node, __bridgeElementProto);
    bridgeCopyProtoSurface(node, __bridgeNodeProto);
  }} else if (protoObj === __bridgeHTMLElementProto) {{
    bridgeCopyProtoSurface(node, __bridgeElementProto);
    bridgeCopyProtoSurface(node, __bridgeNodeProto);
  }} else if (protoObj === __bridgeElementProto) {{
    bridgeCopyProtoSurface(node, __bridgeNodeProto);
  }} else if (protoObj === __bridgeShadowRootProto ||
             protoObj === __bridgeDocumentFragmentProto ||
             protoObj === __bridgeCharacterDataProto ||
             protoObj === __bridgeTextProto ||
             protoObj === __bridgeCommentProto ||
             protoObj === __bridgeCDATASectionProto ||
             protoObj === __bridgeProcessingInstructionProto) {{
    bridgeCopyProtoSurface(node, __bridgeNodeProto);
  }}
  return node;
}}

function bridgeFirstMatch(rootNode, selector, includeRoot) {{
  var arr = bridgeCollectMatches(rootNode, selector, includeRoot);
  return arr.length > 0 ? arr[0] : null;
}}

function bridgeEventParent(node) {{
  if (!node) return null;
  if (node === window) return null;
  if (node === document) return window;
  if (!node.__h) return null;
  var parent = node.parentNode;
  if (parent) return parent;
  if (bridgeIsConnected(node)) return document;
  return null;
}}

function bridgeIsConnected(node) {{
  if (!node) return false;
  if (node === document || node === window) return true;
  if (!node.__h) return false;
  var html = $bridge_querySelector("html");
  if (!html || html <= 0) return false;
  if (node.__h === html) return true;
  return $bridge_contains(html, node.__h);
}}

function bridgeDocumentRoot(docObj) {{
  if (docObj && docObj.body && docObj.body.__h) return docObj.body;
  var html = bridgeWrapNode($bridge_querySelector("html"), __bridgeElementProto);
  if (html && html.__h) return html;
  return null;
}}

//@@SECTION@@
// Maintain stable wrapper identity per host node handle so expando properties
// survive across repeated bridgeWrapNode(...) calls.
var __bridgeNodeCache = {{}};

function bridgeWrapNode(handle, protoObj) {{
  try {{ globalThis.__bridgeHelperMark = "wrap-enter:" + (!handle || handle <= 0 ? "null" : "handle") + ":" + (protoObj ? "proto" : "nop"); }} catch (_bridge_wrap_mark_err) {{}}
  if (!handle || handle <= 0) return null;
  // Auto-resolve prototype based on node type
  if (protoObj === __bridgeNodeProto || protoObj === __bridgeElementProto || protoObj === __bridgeHTMLElementProto) {{
    var __nt = $bridge_getNodeType(handle);
    if (__nt === 3) protoObj = __bridgeTextProto;
    else if (__nt === 8) protoObj = __bridgeCommentProto;
    else if ($bridge_isElement(handle)) {{
      var __tag = $bridge_getTagName(handle);
      if (__tag) protoObj = bridgeProtoForTag(__tag);
    }}
  }}
  var key = "" + handle;
  var node = __bridgeNodeCache[key];
  if (!node) {{
    node = {{}};
    try {{ node.__proto__ = (protoObj || __bridgeElementProto); }} catch (_bridge_wrap_proto_err) {{}}
    try {{
      node["__proto_shadow__"] = (protoObj || __bridgeElementProto);
      if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(node, "__proto_shadow__", 5);
    }} catch (_bridge_wrap_shadow_err) {{}}
    node.__h = handle;
    node.addEventListener = bridgeBindAddEventListener(node);
    node.removeEventListener = bridgeBindRemoveEventListener(node);
    node.dispatchEvent = bridgeBindDispatchEvent(node);
    __bridgeNodeCache[key] = node;
  }} else if (protoObj) {{
    try {{ node.__proto__ = protoObj; }} catch (_bridge_wrap_reproto_err) {{}}
    try {{
      node["__proto_shadow__"] = protoObj;
      if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(node, "__proto_shadow__", 5);
    }} catch (_bridge_wrap_reshadow_err) {{}}
  }}
  bridgeApplyKnownSurface(node, protoObj);
  if (!node.addEventListener) node.addEventListener = bridgeBindAddEventListener(node);
  if (!node.removeEventListener) node.removeEventListener = bridgeBindRemoveEventListener(node);
  if (!node.dispatchEvent) node.dispatchEvent = bridgeBindDispatchEvent(node);
  try {{ globalThis.__bridgeHelperMark = "wrap-exit:" + (node && node.__h ? "handle" : typeof node); }} catch (_bridge_wrap_mark2_err) {{}}
  return node;
}}

try {{ this.bridgeProtoForTag = bridgeProtoForTag; }} catch (_bridge_export_self_proto_err) {{}}
try {{ this.bridgeWrapNode = bridgeWrapNode; }} catch (_bridge_export_self_wrap_err) {{}}
try {{
  if (typeof globalThis !== "undefined") {{
    globalThis.__bridgeElementProto = __bridgeElementProto;
    globalThis.bridgeProtoForTag = bridgeProtoForTag;
    globalThis.bridgeWrapNode = bridgeWrapNode;
  }}
}} catch (_bridge_export_global_err) {{}}
try {{
  if (typeof $bc_register_global === "function") {{
    $bc_register_global("bridgeProtoForTag", bridgeProtoForTag);
    $bc_register_global("bridgeWrapNode", bridgeWrapNode);
  }}
}} catch (_bridge_export_native_global_err) {{}}

var __bridgeDocumentProto = {{
  getElementById: function(id) {{
    return bridgeWrapNode($bridge_getElementById(id), __bridgeElementProto);
  }},
  querySelector: function(selector) {{
    return bridgeWrapNode($bridge_querySelector(selector), __bridgeElementProto);
  }},
  querySelectorAll: function(selector) {{
    var root = bridgeDocumentRoot(this);
    if (!root) return [];
    return bridgeCollectMatches(root, selector, true);
  }},
  getElementsByClassName: function(className) {{
    return bridgeWrapHandleArray($bridge_queryByClass(0, className));
  }},
  getElementsByTagName: function(tagName) {{
    return bridgeWrapHandleArray($bridge_queryByTag(0, tagName));
  }},
  createElement: function(tag) {{
    var tagName = tag == null ? "" : ("" + tag);
    try {{ globalThis.__bridgeCreateStage = "start:" + typeof tag + ":" + tagName; }} catch(_ce_dbg) {{}}
    var el = bridgeWrapNode($bridge_createElement(tagName), __bridgeElementProto);
    var ceName = tagName.toLowerCase();
    try {{ globalThis.__bridgeCreateStage = "post:" + (el && el.__h ? "handle" : typeof el) + ":" + ceName; }} catch(_ce_dbg2) {{}}
    if (__ceRegistry[ceName]) __ceUpgrade(el, ceName);
    return el;
  }},
  createElementNS: function(namespaceUri, qualifiedName) {{
    var tagName = qualifiedName == null ? "" : ("" + qualifiedName);
    return this.createElement(tagName);
  }},
  createTextNode: function(text) {{
    return bridgeWrapNode($bridge_createTextNode(text), __bridgeTextProto);
  }},
  createComment: function(text) {{
    return bridgeWrapNode($bridge_createComment(text), __bridgeCommentProto);
  }},
  createDocumentFragment: function() {{
    return bridgeWrapNode($bridge_createDocumentFragment(), __bridgeDocumentFragmentProto);
  }}
}};
__bridgeDocumentProto.__proto__ = __bridgeNodeProto;

Object.defineProperty(__bridgeDocumentProto, "body", {{
  get: function() {{
    var n = bridgeWrapNode($bridge_getBody(), __bridgeHTMLBodyElementProto);
    if (!n) return n;
    n.__bodyGetterMark = 77;
    if (n.querySelector === undefined) n.querySelector = __bridgeElementProto.querySelector;
    if (n.querySelectorAll === undefined) n.querySelectorAll = __bridgeElementProto.querySelectorAll;
    if (n.getTagName === undefined) n.getTagName = __bridgeElementProto.getTagName;
    try {{
      if (!Object.prototype.hasOwnProperty.call(n, "tagName")) {{
        Object.defineProperty(n, "tagName", Object.getOwnPropertyDescriptor(__bridgeElementProto, "tagName"));
      }}
      if (!Object.prototype.hasOwnProperty.call(n, "nodeName")) {{
        Object.defineProperty(n, "nodeName", Object.getOwnPropertyDescriptor(__bridgeElementProto, "nodeName"));
      }}
    }} catch (_bridge_body_shape_err) {{}}
    return n;
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "documentElement", {{
  get: function() {{ return bridgeWrapNode($bridge_querySelector("html"), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeDocumentProto, "head", {{
  get: function() {{ return bridgeWrapNode($bridge_querySelector("head"), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeDocumentProto, "activeElement", {{
  get: function() {{ return __bridgeActiveElement || this.body || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "defaultView", {{
  get: function() {{ return window; }}
}});
Object.defineProperty(__bridgeDocumentProto, "readyState", {{
  get: function() {{ return __bridgeDocumentReadyState; }}
}});
Object.defineProperty(__bridgeDocumentProto, "hidden", {{
  get: function() {{ return false; }}
}});
Object.defineProperty(__bridgeDocumentProto, "visibilityState", {{
  get: function() {{ return "visible"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "scrollingElement", {{
  get: function() {{ return this.documentElement || this.body || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "title", {{
  get: function() {{
    var t = bridgeWrapNode($bridge_querySelector("title"), __bridgeElementProto);
    return t ? t.textContent : "";
  }},
  set: function(value) {{
    var t = bridgeWrapNode($bridge_querySelector("title"), __bridgeElementProto);
    if (!t) {{
      var head = bridgeWrapNode($bridge_querySelector("head"), __bridgeElementProto);
      if (!head) return;
      t = bridgeWrapNode($bridge_createElement("title"), __bridgeElementProto);
      if (!t) return;
      head.appendChild(t);
    }}
    t.textContent = value == null ? "" : "" + value;
  }}
}});
__bridgeDocumentProto.hasFocus = function() {{
  return !!__bridgeActiveElement;
}};
__bridgeDocumentProto.createEvent = function(type) {{
  type = (type || "").toLowerCase();
  if (type === "customevent") return new CustomEvent("", {{ bubbles: false, cancelable: false }});
  if (type === "mouseevent" || type === "mouseevents") return new MouseEvent("", {{ bubbles: false, cancelable: false }});
  return new Event("", {{ bubbles: false, cancelable: false }});
}};
__bridgeDocumentProto.createRange = function() {{
  return {{
    setStart: function() {{}},
    setEnd: function() {{}},
    collapse: function() {{}},
    cloneRange: function() {{ return this; }},
    getBoundingClientRect: function() {{
      return {{ top: 0, right: 0, bottom: 0, left: 0, width: 0, height: 0 }};
    }},
    getClientRects: function() {{ return []; }},
    selectNode: function() {{}},
    selectNodeContents: function() {{}},
    deleteContents: function() {{}},
    extractContents: function() {{ return document.createDocumentFragment(); }},
    insertNode: function() {{}},
    surroundContents: function() {{}},
    toString: function() {{ return ""; }}
  }};
}};
Object.defineProperty(__bridgeDocumentProto, "cookie", {{
  get: function() {{ return ""; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeDocumentProto, "characterSet", {{
  get: function() {{ return "UTF-8"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "contentType", {{
  get: function() {{ return "text/html"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "compatMode", {{
  get: function() {{ return "CSS1Compat"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "nodeType", {{
  get: function() {{ return 9; }}
}});
Object.defineProperty(__bridgeDocumentProto, "nodeName", {{
  get: function() {{ return "#document"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "childNodes", {{
  get: function() {{
    var de = this.documentElement;
    return de ? [de] : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "children", {{
  get: function() {{
    var de = this.documentElement;
    return de ? [de] : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "firstChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "lastChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "firstElementChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "lastElementChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "childElementCount", {{
  get: function() {{ return this.documentElement ? 1 : 0; }}
}});
Object.defineProperty(__bridgeDocumentProto, "ownerDocument", {{
  get: function() {{ return null; }}
}});
__bridgeDocumentProto.contains = function(other) {{
  if (!other) return false;
  if (other === this) return true;
  var de = this.documentElement;
  if (!de) return false;
  if (other === de) return true;
  if (de.contains) return de.contains(other);
  return false;
}};
__bridgeDocumentProto.implementation = {{
  createHTMLDocument: function(title) {{
    var newBody = document.createElement("body");
    var newHead = document.createElement("head");
    var newHtml = document.createElement("html");
    newHtml.appendChild(newHead);
    newHtml.appendChild(newBody);
    var newDoc = {{
      body: newBody,
      head: newHead,
      documentElement: newHtml,
      createElement: function(tag) {{ return document.createElement(tag); }},
      createElementNS: function(ns, tag) {{ return document.createElement(tag); }},
      createTextNode: function(t) {{ return document.createTextNode(t); }},
      createComment: function(t) {{ return document.createComment(t); }},
      createDocumentFragment: function() {{ return document.createDocumentFragment(); }},
      getElementById: function(id) {{ return null; }},
      querySelector: function(sel) {{ return null; }},
      querySelectorAll: function(sel) {{ return []; }},
      implementation: document.implementation
    }};
    newDoc.defaultView = {{}};
    return newDoc;
  }}
}};
Object.defineProperty(__bridgeDocumentProto, "forms", {{
  get: function() {{
    var root = bridgeDocumentRoot(this);
    return root ? bridgeCollectMatches(root, "form", true) : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "images", {{
  get: function() {{
    var root = bridgeDocumentRoot(this);
    return root ? bridgeCollectMatches(root, "img", true) : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "links", {{
  get: function() {{
    var root = bridgeDocumentRoot(this);
    return root ? bridgeCollectMatches(root, "a", true) : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "scripts", {{
  get: function() {{
    var root = bridgeDocumentRoot(this);
    return root ? bridgeCollectMatches(root, "script", true) : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "anchors", {{
  get: function() {{
    var root = bridgeDocumentRoot(this);
    return root ? bridgeCollectMatches(root, "a", true) : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "URL", {{
  get: function() {{ return (window.location && window.location.href) || ""; }}
}});
Object.defineProperty(__bridgeDocumentProto, "documentURI", {{
  get: function() {{ return (window.location && window.location.href) || ""; }}
}});
Object.defineProperty(__bridgeDocumentProto, "domain", {{
  get: function() {{ return (window.location && window.location.hostname) || ""; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeDocumentProto, "referrer", {{
  get: function() {{ return ""; }}
}});
Object.defineProperty(__bridgeDocumentProto, "lastModified", {{
  get: function() {{ return ""; }}
}});
Object.defineProperty(__bridgeDocumentProto, "location", {{
  get: function() {{ return window.location; }},
  set: function(v) {{ if (window.location) window.location.href = v; }}
}});
__bridgeDocumentProto.adoptNode = function(node) {{ return node; }};
__bridgeDocumentProto.importNode = function(node, deep) {{
  if (node && node.cloneNode) return node.cloneNode(!!deep);
  return node;
}};
__bridgeDocumentProto.createTreeWalker = function(root, _whatToShow, _filter) {{
  var whatToShow = (_whatToShow === undefined || _whatToShow === null) ? 0xFFFFFFFF : (_whatToShow >>> 0);
  var filter = _filter;
  function nodeMask(node) {{
    if (!node) return 0;
    switch (node.nodeType) {{
      case 1: return 0x1;
      case 2: return 0x2;
      case 3: return 0x4;
      case 4: return 0x8;
      case 5: return 0x10;
      case 6: return 0x20;
      case 7: return 0x40;
      case 8: return 0x80;
      case 9: return 0x100;
      case 10: return 0x200;
      case 11: return 0x400;
      default: return 0;
    }}
  }}
  function acceptNode(node) {{
    if (!node) return false;
    if (whatToShow !== 0xFFFFFFFF && (nodeMask(node) & whatToShow) === 0) return false;
    if (!filter) return true;
    if (typeof filter === "function") return filter(node) === 1;
    if (typeof filter.acceptNode === "function") return filter.acceptNode(node) === 1;
    return true;
  }}
  function firstDescendant(node) {{
    return node && node.firstChild ? node.firstChild : null;
  }}
  function nextInDocumentOrder(node, stayWithin) {{
    if (!node) return null;
    var child = firstDescendant(node);
    if (child) return child;
    while (node && node !== stayWithin) {{
      if (node.nextSibling) return node.nextSibling;
      node = node.parentNode;
    }}
    return null;
  }}
  var walker = {{
    root: root,
    whatToShow: whatToShow,
    filter: filter,
    currentNode: root,
    nextNode: function() {{
      var n = nextInDocumentOrder(this.currentNode, this.root);
      while (n) {{
        if (acceptNode(n)) {{
          this.currentNode = n;
          return n;
        }}
        n = nextInDocumentOrder(n, this.root);
      }}
      return null;
    }},
    previousNode: function() {{ return null; }},
    firstChild: function() {{
      var n = this.currentNode && this.currentNode.firstChild ? this.currentNode.firstChild : null;
      while (n) {{
        if (acceptNode(n)) {{
          this.currentNode = n;
          return n;
        }}
        n = nextInDocumentOrder(n, this.currentNode);
      }}
      return null;
    }},
    lastChild: function() {{ return null; }},
    nextSibling: function() {{
      var n = this.currentNode ? this.currentNode.nextSibling : null;
      while (n) {{
        if (acceptNode(n)) {{
          this.currentNode = n;
          return n;
        }}
        n = n.nextSibling;
      }}
      return null;
    }},
    previousSibling: function() {{ return null; }},
    parentNode: function() {{
      var n = this.currentNode ? this.currentNode.parentNode : null;
      while (n && n !== this.root) {{
        if (acceptNode(n)) {{
          this.currentNode = n;
          return n;
        }}
        n = n.parentNode;
      }}
      return null;
    }}
  }};
  return walker;
}};
__bridgeDocumentProto.createNodeIterator = function(root, _whatToShow, _filter) {{
  var tw = this.createTreeWalker(root, _whatToShow, _filter);
  return {{
    referenceNode: root,
    nextNode: function() {{ return tw.nextNode(); }},
    previousNode: function() {{ return null; }},
    detach: function() {{}}
  }};
}};
__bridgeDocumentProto.elementFromPoint = function(_x, _y) {{ return null; }};
__bridgeDocumentProto.elementsFromPoint = function(_x, _y) {{ return []; }};
__bridgeDocumentProto.getSelection = function() {{
  return {{
    anchorNode: null, anchorOffset: 0, focusNode: null, focusOffset: 0,
    isCollapsed: true, rangeCount: 0, type: "None",
    getRangeAt: function(_i) {{ return null; }},
    addRange: function(_r) {{}},
    removeAllRanges: function() {{}},
    collapse: function() {{}},
    collapseToStart: function() {{}},
    collapseToEnd: function() {{}},
    selectAllChildren: function() {{}},
    toString: function() {{ return ""; }}
  }};
}};
__bridgeDocumentProto.execCommand = function(_cmd, _show, _value) {{ return false; }};
__bridgeDocumentProto.queryCommandEnabled = function(_cmd) {{ return false; }};
__bridgeDocumentProto.queryCommandSupported = function(_cmd) {{ return false; }};

var EventTarget = function EventTarget() {{
  this.addEventListener = bridgeBindAddEventListener(this);
  this.removeEventListener = bridgeBindRemoveEventListener(this);
  this.dispatchEvent = bridgeBindDispatchEvent(this);
}};
EventTarget.prototype = __bridgeEventTargetProto;
var Node = function Node() {{}};
Node.prototype = __bridgeNodeProto;
Node.ELEMENT_NODE = 1;
Node.TEXT_NODE = 3;
Node.COMMENT_NODE = 8;
Node.DOCUMENT_NODE = 9;
Node.DOCUMENT_FRAGMENT_NODE = 11;
__bridgeNodeProto.ELEMENT_NODE = 1;
__bridgeNodeProto.TEXT_NODE = 3;
__bridgeNodeProto.COMMENT_NODE = 8;
__bridgeNodeProto.DOCUMENT_NODE = 9;
__bridgeNodeProto.DOCUMENT_FRAGMENT_NODE = 11;
var Element = function Element() {{}};
Element.prototype = __bridgeElementProto;
var HTMLElement = function HTMLElement() {{}};
HTMLElement.prototype = __bridgeHTMLElementProto;
var Document = function Document() {{}};
Document.prototype = __bridgeDocumentProto;
var HTMLDivElement = function HTMLDivElement() {{}};
HTMLDivElement.prototype = __bridgeHTMLDivElementProto;
var HTMLSpanElement = function HTMLSpanElement() {{}};
HTMLSpanElement.prototype = __bridgeHTMLSpanElementProto;
var HTMLAnchorElement = function HTMLAnchorElement() {{}};
HTMLAnchorElement.prototype = __bridgeHTMLAnchorElementProto;
var HTMLBodyElement = function HTMLBodyElement() {{}};
HTMLBodyElement.prototype = __bridgeHTMLBodyElementProto;
var HTMLInputElement = function HTMLInputElement() {{}};
HTMLInputElement.prototype = __bridgeHTMLInputElementProto;
var HTMLCanvasElement = function HTMLCanvasElement() {{}};
HTMLCanvasElement.prototype = __bridgeHTMLCanvasElementProto;
var HTMLImageElement = function HTMLImageElement() {{}};
HTMLImageElement.prototype = __bridgeHTMLImageElementProto;
var Image = function Image(width, height) {{
  var img = bridgeWrapNode($bridge_createElement("img"), __bridgeHTMLImageElementProto);
  if (width !== undefined) img.width = width;
  if (height !== undefined) img.height = height;
  return img;
}};
Image.prototype = __bridgeHTMLImageElementProto;
var HTMLButtonElement = function HTMLButtonElement() {{}};
HTMLButtonElement.prototype = __bridgeHTMLButtonElementProto;
var HTMLFormElement = function HTMLFormElement() {{}};
HTMLFormElement.prototype = __bridgeHTMLFormElementProto;
var DocumentFragment = function DocumentFragment() {{}};
DocumentFragment.prototype = __bridgeDocumentFragmentProto;
var ShadowRoot = function ShadowRoot() {{}};
ShadowRoot.prototype = __bridgeShadowRootProto;
var CharacterData = function CharacterData() {{}};
CharacterData.prototype = __bridgeCharacterDataProto;
var Text = function Text() {{}};
Text.prototype = __bridgeTextProto;
var Comment = function Comment() {{}};
Comment.prototype = __bridgeCommentProto;
var CDATASection = function CDATASection() {{}};
CDATASection.prototype = __bridgeCDATASectionProto;
var ProcessingInstruction = function ProcessingInstruction() {{}};
ProcessingInstruction.prototype = __bridgeProcessingInstructionProto;
__bridgeDocumentFragmentProto.constructor = DocumentFragment;
__bridgeShadowRootProto.constructor = ShadowRoot;
__bridgeCharacterDataProto.constructor = CharacterData;
__bridgeTextProto.constructor = Text;
__bridgeCommentProto.constructor = Comment;
__bridgeCDATASectionProto.constructor = CDATASection;
__bridgeProcessingInstructionProto.constructor = ProcessingInstruction;
var HTMLSelectElement = function HTMLSelectElement() {{}};
HTMLSelectElement.prototype = __bridgeHTMLSelectElementProto;
var HTMLOptionElement = function HTMLOptionElement() {{}};
HTMLOptionElement.prototype = __bridgeHTMLOptionElementProto;
var HTMLTextAreaElement = function HTMLTextAreaElement() {{}};
HTMLTextAreaElement.prototype = __bridgeHTMLTextAreaElementProto;
var HTMLTableElement = function HTMLTableElement() {{}};
HTMLTableElement.prototype = __bridgeHTMLTableElementProto;
var HTMLTableRowElement = function HTMLTableRowElement() {{}};
HTMLTableRowElement.prototype = __bridgeHTMLTableRowElementProto;
var HTMLTableCellElement = function HTMLTableCellElement() {{}};
HTMLTableCellElement.prototype = __bridgeHTMLTableCellElementProto;
var HTMLLabelElement = function HTMLLabelElement() {{}};
HTMLLabelElement.prototype = __bridgeHTMLLabelElementProto;
function FocusEvent(type, options) {{
  Event.call(this, type, options);
  this.relatedTarget = (options && options.relatedTarget) ? options.relatedTarget : null;
}}
FocusEvent.prototype = {{}};
FocusEvent.prototype.__proto__ = __bridgeEventProto;
function UIEvent(type, options) {{
  Event.call(this, type, options);
  this.detail = (options && options.detail !== undefined) ? options.detail : 0;
  this.view = (options && options.view) ? options.view : null;
}}
UIEvent.prototype = {{}};
UIEvent.prototype.__proto__ = __bridgeEventProto;
function InputEvent(type, options) {{
  Event.call(this, type, options);
  this.data = (options && options.data !== undefined) ? options.data : null;
  this.inputType = (options && options.inputType !== undefined) ? ("" + options.inputType) : "";
  this.isComposing = !!(options && options.isComposing);
}}
InputEvent.prototype = {{}};
InputEvent.prototype.__proto__ = __bridgeEventProto;
function WheelEvent(type, options) {{
  MouseEvent.call(this, type, options);
  this.deltaX = (options && options.deltaX !== undefined) ? (+options.deltaX) : 0;
  this.deltaY = (options && options.deltaY !== undefined) ? (+options.deltaY) : 0;
  this.deltaZ = (options && options.deltaZ !== undefined) ? (+options.deltaZ) : 0;
  this.deltaMode = (options && options.deltaMode !== undefined) ? (options.deltaMode | 0) : 0;
}}
WheelEvent.prototype = {{}};
WheelEvent.prototype.__proto__ = MouseEvent.prototype;
WheelEvent.DOM_DELTA_PIXEL = 0;
WheelEvent.DOM_DELTA_LINE = 1;
WheelEvent.DOM_DELTA_PAGE = 2;
function PointerEvent(type, options) {{
  MouseEvent.call(this, type, options);
  this.pointerId = (options && options.pointerId !== undefined) ? (options.pointerId | 0) : 0;
  this.width = (options && options.width !== undefined) ? (+options.width) : 1;
  this.height = (options && options.height !== undefined) ? (+options.height) : 1;
  this.pressure = (options && options.pressure !== undefined) ? (+options.pressure) : 0;
  this.tangentialPressure = (options && options.tangentialPressure !== undefined) ? (+options.tangentialPressure) : 0;
  this.tiltX = (options && options.tiltX !== undefined) ? (options.tiltX | 0) : 0;
  this.tiltY = (options && options.tiltY !== undefined) ? (options.tiltY | 0) : 0;
  this.twist = (options && options.twist !== undefined) ? (options.twist | 0) : 0;
  this.pointerType = (options && options.pointerType !== undefined) ? ("" + options.pointerType) : "";
  this.isPrimary = !!(options && options.isPrimary);
}}
PointerEvent.prototype = {{}};
PointerEvent.prototype.__proto__ = MouseEvent.prototype;
function TouchEvent(type, options) {{
  Event.call(this, type, options);
  this.touches = (options && options.touches) ? options.touches : [];
  this.targetTouches = (options && options.targetTouches) ? options.targetTouches : [];
  this.changedTouches = (options && options.changedTouches) ? options.changedTouches : [];
  this.ctrlKey = !!(options && options.ctrlKey);
  this.shiftKey = !!(options && options.shiftKey);
  this.altKey = !!(options && options.altKey);
  this.metaKey = !!(options && options.metaKey);
}}
TouchEvent.prototype = {{}};
TouchEvent.prototype.__proto__ = __bridgeEventProto;
function AnimationEvent(type, options) {{
  Event.call(this, type, options);
  this.animationName = (options && options.animationName !== undefined) ? ("" + options.animationName) : "";
  this.elapsedTime = (options && options.elapsedTime !== undefined) ? (+options.elapsedTime) : 0;
  this.pseudoElement = (options && options.pseudoElement !== undefined) ? ("" + options.pseudoElement) : "";
}}
AnimationEvent.prototype = {{}};
AnimationEvent.prototype.__proto__ = __bridgeEventProto;
function TransitionEvent(type, options) {{
  Event.call(this, type, options);
  this.propertyName = (options && options.propertyName !== undefined) ? ("" + options.propertyName) : "";
  this.elapsedTime = (options && options.elapsedTime !== undefined) ? (+options.elapsedTime) : 0;
  this.pseudoElement = (options && options.pseudoElement !== undefined) ? ("" + options.pseudoElement) : "";
}}
TransitionEvent.prototype = {{}};
TransitionEvent.prototype.__proto__ = __bridgeEventProto;
function ClipboardEvent(type, options) {{
  Event.call(this, type, options);
  this.clipboardData = (options && options.clipboardData) ? options.clipboardData : null;
}}
ClipboardEvent.prototype = {{}};
ClipboardEvent.prototype.__proto__ = __bridgeEventProto;
function DragEvent(type, options) {{
  MouseEvent.call(this, type, options);
  this.dataTransfer = (options && options.dataTransfer) ? options.dataTransfer : null;
}}
DragEvent.prototype = {{}};
DragEvent.prototype.__proto__ = MouseEvent.prototype;
function ErrorEvent(type, options) {{
  Event.call(this, type, options);
  this.message = (options && options.message !== undefined) ? ("" + options.message) : "";
  this.filename = (options && options.filename !== undefined) ? ("" + options.filename) : "";
  this.lineno = (options && options.lineno !== undefined) ? (options.lineno | 0) : 0;
  this.colno = (options && options.colno !== undefined) ? (options.colno | 0) : 0;
  this.error = (options && options.error !== undefined) ? options.error : null;
}}
ErrorEvent.prototype = {{}};
ErrorEvent.prototype.__proto__ = __bridgeEventProto;
function ProgressEvent(type, options) {{
  Event.call(this, type, options);
  this.lengthComputable = !!(options && options.lengthComputable);
  this.loaded = (options && options.loaded !== undefined) ? (+options.loaded) : 0;
  this.total = (options && options.total !== undefined) ? (+options.total) : 0;
}}
ProgressEvent.prototype = {{}};
ProgressEvent.prototype.__proto__ = __bridgeEventProto;
function HashChangeEvent(type, options) {{
  Event.call(this, type, options);
  this.oldURL = (options && options.oldURL !== undefined) ? ("" + options.oldURL) : "";
  this.newURL = (options && options.newURL !== undefined) ? ("" + options.newURL) : "";
}}
HashChangeEvent.prototype = {{}};
HashChangeEvent.prototype.__proto__ = __bridgeEventProto;
function PopStateEvent(type, options) {{
  Event.call(this, type, options);
  this.state = (options && options.state !== undefined) ? options.state : null;
}}
PopStateEvent.prototype = {{}};
PopStateEvent.prototype.__proto__ = __bridgeEventProto;
function SubmitEvent(type, options) {{
  Event.call(this, type, options);
  this.submitter = (options && options.submitter) ? options.submitter : null;
}}
SubmitEvent.prototype = {{}};
SubmitEvent.prototype.__proto__ = __bridgeEventProto;
function PageTransitionEvent(type, options) {{
  Event.call(this, type, options);
  this.persisted = !!(options && options.persisted);
}}
PageTransitionEvent.prototype = {{}};
PageTransitionEvent.prototype.__proto__ = __bridgeEventProto;
function MediaQueryListEvent(type, options) {{
  Event.call(this, type, options);
  this.media = (options && options.media !== undefined) ? ("" + options.media) : "";
  this.matches = !!(options && options.matches);
}}
MediaQueryListEvent.prototype = {{}};
MediaQueryListEvent.prototype.__proto__ = __bridgeEventProto;
var KeyboardEventCtor = function KeyboardEventCtor() {{}};
KeyboardEventCtor.prototype = KeyboardEvent.prototype;
var MouseEventCtor = function MouseEventCtor() {{}};
MouseEventCtor.prototype = MouseEvent.prototype;
[
  [CustomEvent.prototype, __bridgeEventProto],
  [KeyboardEvent.prototype, __bridgeEventProto],
  [MouseEvent.prototype, __bridgeEventProto],
  [__bridgeNodeProto, __bridgeEventTargetProto],
  [__bridgeElementProto, __bridgeNodeProto],
  [__bridgeHTMLElementProto, __bridgeElementProto],
  [__bridgeHTMLDivElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLSpanElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLAnchorElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLBodyElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLInputElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLCanvasElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLImageElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLButtonElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLFormElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLSelectElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLOptionElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLTextAreaElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLTableElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLTableRowElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLTableCellElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLLabelElementProto, __bridgeHTMLElementProto],
  [__bridgeDocumentFragmentProto, __bridgeNodeProto],
  [__bridgeShadowRootProto, __bridgeDocumentFragmentProto],
  [__bridgeCharacterDataProto, __bridgeNodeProto],
  [__bridgeTextProto, __bridgeCharacterDataProto],
  [__bridgeCommentProto, __bridgeCharacterDataProto],
  [__bridgeCDATASectionProto, __bridgeCharacterDataProto],
  [__bridgeProcessingInstructionProto, __bridgeCharacterDataProto],
  [__bridgeHTMLParagraphElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLHeadingElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLUListElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLOListElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLLIElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLPreElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLHRElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLBRElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLQuoteElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLMediaElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLVideoElementProto, __bridgeHTMLMediaElementProto],
  [__bridgeHTMLAudioElementProto, __bridgeHTMLMediaElementProto],
  [__bridgeHTMLSourceElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLIFrameElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLStyleElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLScriptElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLLinkElementProto, __bridgeHTMLElementProto],
  [__bridgeHTMLMetaElementProto, __bridgeHTMLElementProto],
  [__bridgeDocumentProto, __bridgeNodeProto],
  [FocusEvent.prototype, __bridgeEventProto],
  [UIEvent.prototype, __bridgeEventProto],
  [InputEvent.prototype, __bridgeEventProto],
  [WheelEvent.prototype, MouseEvent.prototype],
  [PointerEvent.prototype, MouseEvent.prototype],
  [TouchEvent.prototype, __bridgeEventProto],
  [AnimationEvent.prototype, __bridgeEventProto],
  [TransitionEvent.prototype, __bridgeEventProto],
  [ClipboardEvent.prototype, __bridgeEventProto],
  [DragEvent.prototype, MouseEvent.prototype],
  [ErrorEvent.prototype, __bridgeEventProto],
  [ProgressEvent.prototype, __bridgeEventProto],
  [HashChangeEvent.prototype, __bridgeEventProto],
  [PopStateEvent.prototype, __bridgeEventProto],
  [SubmitEvent.prototype, __bridgeEventProto],
  [PageTransitionEvent.prototype, __bridgeEventProto],
  [MediaQueryListEvent.prototype, __bridgeEventProto],
  [SVGElement.prototype, __bridgeElementProto],
  [__bridgeHTMLTemplateElementProto, __bridgeHTMLElementProto]
].forEach(function(pair) {{
  bridgeSetPrototype(pair[0], pair[1]);
  bridgeCopyProtoSurface(pair[0], pair[1]);
}});
//@@SECTION@@
if (typeof queueMicrotask === "undefined") {{
  var queueMicrotask = function(cb) {{
    if (typeof cb !== "function") return;
    try {{
      if (typeof $microtask_enqueue === "function") {{
        $microtask_enqueue(cb);
        return;
      }}
    }} catch (_e_qm_builtin_early) {{}}
    try {{
      if (typeof setTimeout === "function") {{
        setTimeout(cb, 0);
        return;
      }}
    }} catch (_e_qm_timeout_early) {{}}
    try {{ cb(); }} catch (_e_qm_sync_early) {{}}
  }};
}}
if (typeof Promise === "undefined") {{
  var __bridgePromiseSchedule = function(fn) {{
    try {{ queueMicrotask(fn); }}
    catch (_e_bp_sched) {{
      try {{ fn(); }} catch (_e_bp_sched2) {{}}
    }}
  }};
  var __bridgePromiseProto = {{}};
  var __bridgePromiseFlush = function(p) {{
    var handlers = p.__handlers || [];
    p.__handlers = [];
    for (var i = 0; i < handlers.length; i++) {{
      (function(h) {{
        __bridgePromiseSchedule(function() {{
          try {{
            if (p.__state === 1) {{
              if (typeof h.onFulfilled === "function") h.resolve(h.onFulfilled(p.__value));
              else h.resolve(p.__value);
            }} else {{
              if (typeof h.onRejected === "function") h.resolve(h.onRejected(p.__value));
              else h.reject(p.__value);
            }}
          }} catch (e) {{
            h.reject(e);
          }}
        }});
      }})(handlers[i]);
    }}
  }};
  var __bridgePromiseResolve = function(p, value) {{
    if (p.__state !== 0) return;
    if (value && typeof value.then === "function") {{
      try {{
        value.then(function(v) {{ __bridgePromiseResolve(p, v); }},
                   function(e) {{ __bridgePromiseReject(p, e); }});
        return;
      }} catch (e) {{
        __bridgePromiseReject(p, e);
        return;
      }}
    }}
    p.__state = 1;
    p.__value = value;
    __bridgePromiseFlush(p);
  }};
  var __bridgePromiseReject = function(p, reason) {{
    if (p.__state !== 0) return;
    p.__state = 2;
    p.__value = reason;
    __bridgePromiseFlush(p);
  }};
  __bridgePromiseProto.then = function(onFulfilled, onRejected) {{
    var self = this;
    return new Promise(function(resolve, reject) {{
      var h = {{ onFulfilled: onFulfilled, onRejected: onRejected, resolve: resolve, reject: reject }};
      if (self.__state === 0) self.__handlers.push(h);
      else {{
        self.__handlers.push(h);
        __bridgePromiseFlush(self);
      }}
    }});
  }};
  __bridgePromiseProto.catch = function(onRejected) {{
    return this.then(undefined, onRejected);
  }};
  __bridgePromiseProto.finally = function(onFinally) {{
    return this.then(
      function(v) {{
        if (typeof onFinally === "function") onFinally();
        return v;
      }},
      function(e) {{
        if (typeof onFinally === "function") onFinally();
        throw e;
      }});
  }};
  var Promise = function Promise(executor) {{
    var p = {{ __state: 0, __value: undefined, __handlers: [] }};
    p.__proto__ = __bridgePromiseProto;
    if (typeof executor === "function") {{
      try {{
        executor(function(v) {{ __bridgePromiseResolve(p, v); }},
                 function(e) {{ __bridgePromiseReject(p, e); }});
      }} catch (e) {{
        __bridgePromiseReject(p, e);
      }}
    }}
    return p;
  }};
  Promise.resolve = function(value) {{
    return new Promise(function(resolve) {{ resolve(value); }});
  }};
  Promise.reject = function(reason) {{
    return new Promise(function(_resolve, reject) {{ reject(reason); }});
  }};
  Promise.all = function(values) {{
    return new Promise(function(resolve, reject) {{
      if (!values || values.length === 0) {{ resolve([]); return; }}
      var out = [];
      var remaining = values.length;
      for (var i = 0; i < values.length; i++) {{
        (function(idx) {{
          Promise.resolve(values[idx]).then(function(v) {{
            out[idx] = v;
            remaining = remaining - 1;
            if (remaining === 0) resolve(out);
          }}, reject);
        }})(i);
      }}
    }});
  }};
  Promise.race = function(values) {{
    return new Promise(function(resolve, reject) {{
      for (var i = 0; values && i < values.length; i++) Promise.resolve(values[i]).then(resolve, reject);
    }});
  }};
  Promise.prototype = __bridgePromiseProto;
}}
try {{ this.Promise = Promise; }} catch (_bridge_prom_self_err) {{}}
try {{ this.queueMicrotask = queueMicrotask; }} catch (_bridge_qm_self_err) {{}}
try {{
  if (typeof globalThis !== "undefined") {{
    globalThis.Promise = Promise;
    globalThis.queueMicrotask = queueMicrotask;
  }}
}} catch (_bridge_prom_global_err) {{}}
try {{
  if (typeof $bc_register_global === "function") {{
    $bc_register_global("Promise", Promise);
    $bc_register_global("queueMicrotask", queueMicrotask);
  }}
}} catch (_bridge_prom_register_err) {{}}
var __bridgeActiveElement = null;
var __bridgeDocumentReadyState = "loading";

var __bridge_doc_stage = "s10-start";
var document = {{}};
__bridge_doc_stage = "s10-before-setproto";
try {{ document.__proto__ = __bridgeDocumentProto; }} catch (_bridge_doc_proto_err) {{}}
try {{
  document["__proto_shadow__"] = __bridgeDocumentProto;
  if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(document, "__proto_shadow__", 5);
}} catch (_bridge_doc_shadow_err) {{}}
__bridge_doc_stage = "s10-after-setproto";
__bridge_doc_stage = "s10-after-create";
try {{
  Object.getOwnPropertyNames(__bridgeDocumentProto).forEach(function(name) {{
    if (name === "__proto__") return;
    if (Object.prototype.hasOwnProperty.call(document, name)) return;
    try {{
      Object.defineProperty(document, name, Object.getOwnPropertyDescriptor(__bridgeDocumentProto, name));
    }} catch (_bridge_doc_copy_err) {{
      try {{
        var v = __bridgeDocumentProto[name];
        if (v !== undefined) document[name] = v;
      }} catch (_bridge_doc_copy_assign_err) {{}}
    }}
  }});
}} catch (_bridge_doc_copy_outer_err) {{}}
__bridge_doc_stage = "s10-after-copy";
document.addEventListener = bridgeBindAddEventListener(document);
document.removeEventListener = bridgeBindRemoveEventListener(document);
document.dispatchEvent = bridgeBindDispatchEvent(document);
document.__shady_native_addEventListener = document.addEventListener;
document.__shady_native_removeEventListener = document.removeEventListener;
document.__shady_native_dispatchEvent = document.dispatchEvent;
try {{ document.documentElement = bridgeWrapNode($bridge_querySelector("html"), __bridgeElementProto); }} catch (_bridge_doc_html_err) {{}}
try {{ document.head = bridgeWrapNode($bridge_querySelector("head"), __bridgeElementProto); }} catch (_bridge_doc_head_err) {{}}
try {{ document.body = bridgeWrapNode($bridge_getBody(), __bridgeHTMLBodyElementProto); }} catch (_bridge_doc_body_err) {{}}
try {{ document.activeElement = document.body || null; }} catch (_bridge_doc_active_err) {{}}
__bridge_doc_stage = "s10-after-doc-events";

var window = this;
__bridge_doc_stage = "s10-after-window";
window.addEventListener = bridgeBindAddEventListener(window);
window.removeEventListener = bridgeBindRemoveEventListener(window);
window.dispatchEvent = bridgeBindDispatchEvent(window);
window.__shady_native_addEventListener = window.addEventListener;
window.__shady_native_removeEventListener = window.removeEventListener;
window.__shady_native_dispatchEvent = window.dispatchEvent;
bridgeSetPrototype(window, __bridgeEventTargetProto);
function bridgeDefineStableGlobal(target, name, value) {{
  try {{
    Object.defineProperty(target, name, {{
      value: value,
      writable: false,
      configurable: false,
      enumerable: true
    }});
  }} catch (_e) {{
    target[name] = value;
  }}
}}
window.window = window;
window.self = window;
window.document = document;
try {{ document.defaultView = window; }} catch (_bridge_doc_default_view_err) {{}}
try {{ document.readyState = __bridgeDocumentReadyState; }} catch (_bridge_doc_ready_state_err) {{}}
try {{ window.window = window; }} catch (_e_ww) {{}}
try {{ window.self = window; }} catch (_e_ws) {{}}
try {{ window.document = document; }} catch (_e_wd) {{}}
__bridge_doc_stage = "s10-after-stable-doc";
if (typeof queueMicrotask === "undefined") {{
  var queueMicrotask = function(cb) {{
    if (typeof cb !== "function") return;
    try {{
      if (typeof $microtask_enqueue === "function") {{
        $microtask_enqueue(cb);
        return;
      }}
    }} catch (_e_qm_builtin) {{}}
    try {{
      if (typeof setTimeout === "function") {{
        setTimeout(cb, 0);
        return;
      }}
    }} catch (_e_qm_timeout) {{}}
    try {{ cb(); }} catch (_e_qm_sync) {{}}
  }};
}}
if (typeof Promise === "undefined") {{
  var __bridgePromiseSchedule = function(fn) {{
    try {{ queueMicrotask(fn); }}
    catch (_e_bp_sched) {{
      try {{ fn(); }} catch (_e_bp_sched2) {{}}
    }}
  }};
  var __bridgePromiseProto = {{}};
  var __bridgePromiseFlush = function(p) {{
    var handlers = p.__handlers || [];
    p.__handlers = [];
    for (var i = 0; i < handlers.length; i++) {{
      (function(h) {{
        __bridgePromiseSchedule(function() {{
          try {{
            if (p.__state === 1) {{
              if (typeof h.onFulfilled === "function") h.resolve(h.onFulfilled(p.__value));
              else h.resolve(p.__value);
            }} else {{
              if (typeof h.onRejected === "function") h.resolve(h.onRejected(p.__value));
              else h.reject(p.__value);
            }}
          }} catch (e) {{
            h.reject(e);
          }}
        }});
      }})(handlers[i]);
    }}
  }};
  var __bridgePromiseResolve = function(p, value) {{
    if (p.__state !== 0) return;
    if (value && typeof value.then === "function") {{
      try {{
        value.then(function(v) {{ __bridgePromiseResolve(p, v); }},
                   function(e) {{ __bridgePromiseReject(p, e); }});
        return;
      }} catch (e) {{
        __bridgePromiseReject(p, e);
        return;
      }}
    }}
    p.__state = 1;
    p.__value = value;
    __bridgePromiseFlush(p);
  }};
  var __bridgePromiseReject = function(p, reason) {{
    if (p.__state !== 0) return;
    p.__state = 2;
    p.__value = reason;
    __bridgePromiseFlush(p);
  }};
  __bridgePromiseProto.then = function(onFulfilled, onRejected) {{
    var self = this;
    return new Promise(function(resolve, reject) {{
      var h = {{ onFulfilled: onFulfilled, onRejected: onRejected, resolve: resolve, reject: reject }};
      if (self.__state === 0) self.__handlers.push(h);
      else {{
        self.__handlers.push(h);
        __bridgePromiseFlush(self);
      }}
    }});
  }};
  __bridgePromiseProto.catch = function(onRejected) {{
    return this.then(undefined, onRejected);
  }};
  __bridgePromiseProto.finally = function(onFinally) {{
    var self = this;
    return self.then(
      function(v) {{
        if (typeof onFinally === "function") onFinally();
        return v;
      }},
      function(e) {{
        if (typeof onFinally === "function") onFinally();
        throw e;
      }});
  }};
  var Promise = function Promise(executor) {{
    var p = {{ __state: 0, __value: undefined, __handlers: [] }};
    p.__proto__ = __bridgePromiseProto;
    if (typeof executor === "function") {{
      try {{
        executor(function(v) {{ __bridgePromiseResolve(p, v); }},
                 function(e) {{ __bridgePromiseReject(p, e); }});
      }} catch (e) {{
        __bridgePromiseReject(p, e);
      }}
    }}
    return p;
  }};
  Promise.resolve = function(value) {{
    return new Promise(function(resolve) {{ resolve(value); }});
  }};
  Promise.reject = function(reason) {{
    return new Promise(function(_resolve, reject) {{ reject(reason); }});
  }};
  Promise.all = function(values) {{
    return new Promise(function(resolve, reject) {{
      if (!values || values.length === 0) {{ resolve([]); return; }}
      var out = [];
      var remaining = values.length;
      for (var i = 0; i < values.length; i++) {{
        (function(idx) {{
          Promise.resolve(values[idx]).then(function(v) {{
            out[idx] = v;
            remaining = remaining - 1;
            if (remaining === 0) resolve(out);
          }}, reject);
        }})(i);
      }}
    }});
  }};
  Promise.race = function(values) {{
    return new Promise(function(resolve, reject) {{
      for (var i = 0; values && i < values.length; i++) Promise.resolve(values[i]).then(resolve, reject);
    }});
  }};
  Promise.prototype = __bridgePromiseProto;
}}
bridgeDefineStableGlobal(window, "Object", Object);
bridgeDefineStableGlobal(window, "Array", Array);
bridgeDefineStableGlobal(window, "Math", Math);
bridgeDefineStableGlobal(window, "Number", Number);
bridgeDefineStableGlobal(window, "Boolean", Boolean);
bridgeDefineStableGlobal(window, "String", String);
bridgeDefineStableGlobal(window, "Function", Function);
bridgeDefineStableGlobal(window, "Promise", Promise);
bridgeDefineStableGlobal(window, "__js_instanceof", __js_instanceof);
bridgeDefineStableGlobal(window, "bridgeProtoForTag", bridgeProtoForTag);
bridgeDefineStableGlobal(window, "bridgeWrapNode", bridgeWrapNode);
if (typeof window.bridgeProtoForTag !== "function") {{
  window.bridgeProtoForTag = function(tag) {{
    if (typeof tag !== "string") return __bridgeHTMLElementProto;
    var t = tag;
    if (t === "div") return __bridgeHTMLDivElementProto;
    if (t === "span") return __bridgeHTMLSpanElementProto;
    if (t === "a") return __bridgeHTMLAnchorElementProto;
    if (t === "body") return __bridgeHTMLBodyElementProto;
    if (t === "input") return __bridgeHTMLInputElementProto;
    if (t === "canvas") return __bridgeHTMLCanvasElementProto;
    if (t === "img") return __bridgeHTMLImageElementProto;
    if (t === "button") return __bridgeHTMLButtonElementProto;
    if (t === "form") return __bridgeHTMLFormElementProto;
    if (t === "select") return __bridgeHTMLSelectElementProto;
    if (t === "option") return __bridgeHTMLOptionElementProto;
    if (t === "textarea") return __bridgeHTMLTextAreaElementProto;
    if (t === "table") return __bridgeHTMLTableElementProto;
    if (t === "tr") return __bridgeHTMLTableRowElementProto;
    if (t === "td" || t === "th") return __bridgeHTMLTableCellElementProto;
    if (t === "label") return __bridgeHTMLLabelElementProto;
    if (t === "p") return __bridgeHTMLParagraphElementProto;
    if (t === "h1" || t === "h2" || t === "h3" || t === "h4" || t === "h5" || t === "h6") return __bridgeHTMLHeadingElementProto;
    if (t === "ul") return __bridgeHTMLUListElementProto;
    if (t === "ol") return __bridgeHTMLOListElementProto;
    if (t === "li") return __bridgeHTMLLIElementProto;
    if (t === "pre") return __bridgeHTMLPreElementProto;
    if (t === "hr") return __bridgeHTMLHRElementProto;
    if (t === "br") return __bridgeHTMLBRElementProto;
    if (t === "blockquote" || t === "q") return __bridgeHTMLQuoteElementProto;
    if (t === "video") return __bridgeHTMLVideoElementProto;
    if (t === "audio") return __bridgeHTMLAudioElementProto;
    if (t === "source") return __bridgeHTMLSourceElementProto;
    if (t === "iframe") return __bridgeHTMLIFrameElementProto;
    if (t === "style") return __bridgeHTMLStyleElementProto;
    if (t === "script") return __bridgeHTMLScriptElementProto;
    if (t === "link") return __bridgeHTMLLinkElementProto;
    if (t === "meta") return __bridgeHTMLMetaElementProto;
    if (t === "template") return __bridgeHTMLTemplateElementProto;
    return __bridgeHTMLElementProto;
  }};
}}
if (typeof globalThis !== "undefined") {{
  globalThis.window = window;
  globalThis.self = window;
  globalThis.document = document;
  try {{ globalThis.window = window; }} catch (_e_gw) {{}}
  try {{ globalThis.self = window; }} catch (_e_gs) {{}}
  try {{ globalThis.document = document; }} catch (_e_gd) {{}}
  bridgeDefineStableGlobal(globalThis, "Object", Object);
  bridgeDefineStableGlobal(globalThis, "Array", Array);
  bridgeDefineStableGlobal(globalThis, "Math", Math);
  bridgeDefineStableGlobal(globalThis, "Number", Number);
  bridgeDefineStableGlobal(globalThis, "Boolean", Boolean);
  bridgeDefineStableGlobal(globalThis, "String", String);
  bridgeDefineStableGlobal(globalThis, "Function", Function);
  bridgeDefineStableGlobal(globalThis, "Promise", Promise);
  bridgeDefineStableGlobal(globalThis, "__js_instanceof", __js_instanceof);
  bridgeDefineStableGlobal(globalThis, "bridgeProtoForTag", bridgeProtoForTag);
  bridgeDefineStableGlobal(globalThis, "bridgeWrapNode", bridgeWrapNode);
  if (typeof globalThis.bridgeProtoForTag !== "function") {{
    globalThis.bridgeProtoForTag = window.bridgeProtoForTag;
  }}
}}
var NodeFilter = {{
  FILTER_ACCEPT: 1,
  FILTER_REJECT: 2,
  FILTER_SKIP: 3,
  SHOW_ALL: 0xFFFFFFFF,
  SHOW_ELEMENT: 0x1,
  SHOW_ATTRIBUTE: 0x2,
  SHOW_TEXT: 0x4,
  SHOW_CDATA_SECTION: 0x8,
  SHOW_ENTITY_REFERENCE: 0x10,
  SHOW_ENTITY: 0x20,
  SHOW_PROCESSING_INSTRUCTION: 0x40,
  SHOW_COMMENT: 0x80,
  SHOW_DOCUMENT: 0x100,
  SHOW_DOCUMENT_TYPE: 0x200,
  SHOW_DOCUMENT_FRAGMENT: 0x400,
  SHOW_NOTATION: 0x800
}};
window.NodeFilter = NodeFilter;
window.Promise = Promise;
window.Symbol = Symbol;
window.RegExp = RegExp;
window.JSON = JSON;
window.Map = Map;
window.Set = Set;
window.WeakMap = WeakMap;
window.WeakSet = WeakSet;
window.Error = Error;
window.TypeError = TypeError;
window.RangeError = RangeError;
window.SyntaxError = SyntaxError;
window.ReferenceError = ReferenceError;
window.URIError = URIError;
window.EvalError = EvalError;
if (typeof Proxy !== "undefined") window.Proxy = Proxy;
if (typeof Reflect !== "undefined") window.Reflect = Reflect;
window.Event = Event;
window.CustomEvent = CustomEvent;
window.KeyboardEvent = KeyboardEvent;
window.MouseEvent = MouseEvent;
window.EventTarget = EventTarget;
window.Window = Window;
window.Node = Node;
window.Element = Element;
window.HTMLElement = HTMLElement;
window.Document = Document;
window.HTMLDivElement = HTMLDivElement;
window.HTMLSpanElement = HTMLSpanElement;
window.HTMLAnchorElement = HTMLAnchorElement;
window.HTMLBodyElement = HTMLBodyElement;
window.HTMLInputElement = HTMLInputElement;
window.HTMLCanvasElement = HTMLCanvasElement;
window.HTMLImageElement = HTMLImageElement;
window.Image = Image;
window.HTMLButtonElement = HTMLButtonElement;
window.HTMLFormElement = HTMLFormElement;
window.DocumentFragment = DocumentFragment;
window.ShadowRoot = ShadowRoot;
window.CustomElementRegistry = CustomElementRegistry;
window.CharacterData = CharacterData;
window.Text = Text;
window.Comment = Comment;
window.CDATASection = CDATASection;
window.ProcessingInstruction = ProcessingInstruction;
window.HTMLSelectElement = HTMLSelectElement;
window.HTMLOptionElement = HTMLOptionElement;
window.HTMLTextAreaElement = HTMLTextAreaElement;
window.HTMLTableElement = HTMLTableElement;
window.HTMLTableRowElement = HTMLTableRowElement;
window.HTMLTableCellElement = HTMLTableCellElement;
window.HTMLLabelElement = HTMLLabelElement;
var HTMLParagraphElement = function HTMLParagraphElement() {{}};
HTMLParagraphElement.prototype = __bridgeHTMLParagraphElementProto;
var HTMLHeadingElement = function HTMLHeadingElement() {{}};
HTMLHeadingElement.prototype = __bridgeHTMLHeadingElementProto;
var HTMLUListElement = function HTMLUListElement() {{}};
HTMLUListElement.prototype = __bridgeHTMLUListElementProto;
var HTMLOListElement = function HTMLOListElement() {{}};
HTMLOListElement.prototype = __bridgeHTMLOListElementProto;
var HTMLLIElement = function HTMLLIElement() {{}};
HTMLLIElement.prototype = __bridgeHTMLLIElementProto;
var HTMLPreElement = function HTMLPreElement() {{}};
HTMLPreElement.prototype = __bridgeHTMLPreElementProto;
var HTMLHRElement = function HTMLHRElement() {{}};
HTMLHRElement.prototype = __bridgeHTMLHRElementProto;
var HTMLBRElement = function HTMLBRElement() {{}};
HTMLBRElement.prototype = __bridgeHTMLBRElementProto;
var HTMLQuoteElement = function HTMLQuoteElement() {{}};
HTMLQuoteElement.prototype = __bridgeHTMLQuoteElementProto;
var HTMLMediaElement = function HTMLMediaElement() {{}};
HTMLMediaElement.prototype = __bridgeHTMLMediaElementProto;
var HTMLVideoElement = function HTMLVideoElement() {{}};
HTMLVideoElement.prototype = __bridgeHTMLVideoElementProto;
var HTMLAudioElement = function HTMLAudioElement() {{}};
HTMLAudioElement.prototype = __bridgeHTMLAudioElementProto;
var HTMLSourceElement = function HTMLSourceElement() {{}};
HTMLSourceElement.prototype = __bridgeHTMLSourceElementProto;
var HTMLIFrameElement = function HTMLIFrameElement() {{}};
HTMLIFrameElement.prototype = __bridgeHTMLIFrameElementProto;
var HTMLStyleElement = function HTMLStyleElement() {{}};
HTMLStyleElement.prototype = __bridgeHTMLStyleElementProto;
var HTMLScriptElement = function HTMLScriptElement() {{}};
HTMLScriptElement.prototype = __bridgeHTMLScriptElementProto;
var HTMLLinkElement = function HTMLLinkElement() {{}};
HTMLLinkElement.prototype = __bridgeHTMLLinkElementProto;
var HTMLMetaElement = function HTMLMetaElement() {{}};
HTMLMetaElement.prototype = __bridgeHTMLMetaElementProto;
window.HTMLParagraphElement = HTMLParagraphElement;
window.HTMLHeadingElement = HTMLHeadingElement;
window.HTMLUListElement = HTMLUListElement;
window.HTMLOListElement = HTMLOListElement;
window.HTMLLIElement = HTMLLIElement;
window.HTMLPreElement = HTMLPreElement;
window.HTMLHRElement = HTMLHRElement;
window.HTMLBRElement = HTMLBRElement;
window.HTMLQuoteElement = HTMLQuoteElement;
window.HTMLMediaElement = HTMLMediaElement;
window.HTMLVideoElement = HTMLVideoElement;
window.HTMLAudioElement = HTMLAudioElement;
window.HTMLSourceElement = HTMLSourceElement;
window.HTMLIFrameElement = HTMLIFrameElement;
window.HTMLStyleElement = HTMLStyleElement;
window.HTMLScriptElement = HTMLScriptElement;
window.HTMLLinkElement = HTMLLinkElement;
window.HTMLMetaElement = HTMLMetaElement;
var SVGElement = function SVGElement() {{}};
SVGElement.prototype = {{}};
SVGElement.prototype.__proto__ = __bridgeElementProto;
window.SVGElement = SVGElement;
var __bridgeHTMLTemplateElementProto = {{}};
__bridgeHTMLTemplateElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTemplateElementProto, "content", {{
  get: function() {{
    // Return a DocumentFragment-like object that wraps this template's children
    // In real DOM, <template>.content is a DocumentFragment holding the children
    var self = this;
    if (self.__contentFrag) return self.__contentFrag;
    var frag = Object.create(__bridgeDocumentFragmentProto);
    frag.__h = self.__h;
    frag.nodeType = 11;
    frag.addEventListener = function() {{}};
    frag.removeEventListener = function() {{}};
    frag.dispatchEvent = function() {{}};
    Object.defineProperty(frag, "firstChild", {{
      get: function() {{ return self.firstChild; }}
    }});
    Object.defineProperty(frag, "lastChild", {{
      get: function() {{ return self.lastChild; }}
    }});
    Object.defineProperty(frag, "childNodes", {{
      get: function() {{ return self.childNodes; }}
    }});
    Object.defineProperty(frag, "children", {{
      get: function() {{ return self.children; }}
    }});
    frag.appendChild = function(child) {{ return self.appendChild(child); }};
    frag.removeChild = function(child) {{ return self.removeChild(child); }};
    frag.insertBefore = function(newNode, refNode) {{ return self.insertBefore(newNode, refNode); }};
    frag.replaceChild = function(newNode, oldNode) {{ return self.replaceChild(newNode, oldNode); }};
    frag.cloneNode = function(deep) {{ return self.cloneNode(deep); }};
    frag.querySelectorAll = function(sel) {{ return self.querySelectorAll(sel); }};
    frag.querySelector = function(sel) {{ return self.querySelector(sel); }};
    self.__contentFrag = frag;
    return frag;
  }}
}});
var HTMLTemplateElement = function HTMLTemplateElement() {{}};
HTMLTemplateElement.prototype = __bridgeHTMLTemplateElementProto;
window.HTMLTemplateElement = HTMLTemplateElement;
window.FocusEvent = FocusEvent;
window.UIEvent = UIEvent;
window.InputEvent = InputEvent;
window.WheelEvent = WheelEvent;
window.PointerEvent = PointerEvent;
window.TouchEvent = TouchEvent;
window.AnimationEvent = AnimationEvent;
window.TransitionEvent = TransitionEvent;
window.ClipboardEvent = ClipboardEvent;
window.DragEvent = DragEvent;
window.ErrorEvent = ErrorEvent;
window.ProgressEvent = ProgressEvent;
window.HashChangeEvent = HashChangeEvent;
window.PopStateEvent = PopStateEvent;
window.SubmitEvent = SubmitEvent;
window.PageTransitionEvent = PageTransitionEvent;
window.MediaQueryListEvent = MediaQueryListEvent;
Object.defineProperty(window, "innerWidth", {{ get: function() {{ return $bc_viewport_width(); }} }});
Object.defineProperty(window, "innerHeight", {{ get: function() {{ return $bc_viewport_height(); }} }});
window.navigator = {{
  userAgent: "BrowserBridge/0.1",
  platform: "BridgeOS",
  language: "en-US",
  languages: ["en-US", "en"]
}};
//@@SECTION@@
var __bridgeTimerDebug = {timerDebugJs};
var __bridgeTickDebug = {tickDebugJs};
var __bridgeTimerDebugCount = 0;
var __bridgeTickDebugCount = 0;
var __bridgeTimerId = 1;
var __timerCallbacks = {{}};
var __timerIntervals = {{}};
var __timerIsRaf = {{}};
window.setTimeout = function(callback, delay) {{
  if (typeof callback !== "function") return 0;
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  __timerCallbacks[id] = callback;
  $bc_timer_set(id, delay || 0, 0);
  return id;
}};
window.clearTimeout = function(id) {{
  delete __timerCallbacks[id];
  $bc_timer_clear(id);
}};
window.setInterval = function(callback, delay) {{
  if (typeof callback !== "function") return 0;
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  __timerCallbacks[id] = callback;
  __timerIntervals[id] = 1;
  $bc_timer_set(id, delay || 0, 1);
  return id;
}};
window.clearInterval = function(id) {{
  delete __timerCallbacks[id];
  delete __timerIntervals[id];
  $bc_timer_clear(id);
}};
window.requestAnimationFrame = function(callback) {{
  if (typeof callback !== "function") return 0;
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  __timerCallbacks[id] = callback;
  __timerIsRaf[id] = 1;
  $bc_timer_set(id, 0, 0);
  return id;
}};
window.cancelAnimationFrame = function(id) {{
  delete __timerCallbacks[id];
  delete __timerIsRaf[id];
  $bc_timer_clear(id);
}};
function __timerFire(id) {{
  var cb = __timerCallbacks[id];
  if (__bridgeTimerDebug && (__bridgeTimerDebugCount < 200 || (__bridgeTimerDebugCount - ((Math.floor(__bridgeTimerDebugCount / 100)) * 100)) === 0)) {{
    __bridgeTimerDebugCount = __bridgeTimerDebugCount + 1;
    try {{ console.log("[timer]", "id=" + id, "hasCb=" + !!cb, "interval=" + !!__timerIntervals[id], "raf=" + !!__timerIsRaf[id]); }} catch(_eDbg) {{}}
  }}
  if (cb) {{
    if (!__timerIntervals[id]) delete __timerCallbacks[id];
    var isRaf = __timerIsRaf[id];
    if (isRaf) delete __timerIsRaf[id];
    try {{ if (isRaf) cb($bc_perf_now()); else cb(); }} catch(e) {{}}
  }}
}};
window.location = {{
  href: "{locHref}",
  protocol: "{locProtocol}",
  host: "{locHost}",
  hostname: "{locHostname}",
  port: "{locPort}",
  pathname: "{locPathname}",
  search: "{locSearch}",
  hash: "{locHash}",
  origin: "{locOrigin}",
  assign: function(url) {{ if (url !== undefined && url !== null) $bc_navigate("" + url); }},
  replace: function(url) {{ if (url !== undefined && url !== null) $bc_navigate("" + url); }},
  reload: function() {{ $bc_reload(); }},
  toString: function() {{ return this.href; }}
}};
window.history = {{
  length: 1,
  state: null,
  pushState: function(_state, _title, url) {{
    if (url !== undefined && url !== null) $bc_push_state("" + url);
  }},
  replaceState: function(_state, _title, url) {{
    if (url !== undefined && url !== null) $bc_replace_state("" + url);
  }},
  back: function() {{ $bc_go_back(); }},
  forward: function() {{ $bc_go_forward(); }},
  go: function(delta) {{ if (delta === -1) $bc_go_back(); else if (delta === 1) $bc_go_forward(); else if (delta === 0) $bc_reload(); }}
}};
window.screen = {{
  width: 1280,
  height: 800,
  availWidth: 1280,
  availHeight: 800,
  colorDepth: 24,
  pixelDepth: 24
}};
window.devicePixelRatio = 1;
window.scrollX = 0;
window.scrollY = 0;
window.pageXOffset = 0;
window.pageYOffset = 0;
window.scrollTo = function(xOrOpts, y) {{
  if (typeof xOrOpts === "object" && xOrOpts !== null) {{
    $bc_scroll_to(xOrOpts.left || 0, xOrOpts.top || 0);
  }} else {{ $bc_scroll_to(xOrOpts || 0, y || 0); }}
}};
window.scroll = window.scrollTo;
window.scrollBy = function(xOrOpts, y) {{
  if (typeof xOrOpts === "object" && xOrOpts !== null) {{
    $bc_scroll_by(xOrOpts.left || 0, xOrOpts.top || 0);
  }} else {{ $bc_scroll_by(xOrOpts || 0, y || 0); }}
}};
window.alert = function(_msg) {{}};
window.confirm = function(_msg) {{ return true; }};
window.prompt = function(_msg, _default) {{ return null; }};
window.atob = function(encoded) {{
  // Minimal base64 decode (ASCII subset only)
  var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  var str = ("" + encoded).replace(/[=]/g, "");
  var out = "";
  var bits = 0;
  var collected = 0;
  var i = 0;
  while (i < str.length) {{
    var idx = chars.indexOf(str[i]);
    if (idx >= 0) {{
      bits = (bits * 64) + idx;
      collected = collected + 6;
      if (collected >= 8) {{
        collected = collected - 8;
        var code = (bits >> collected) & 255;
        out = out + String.fromCharCode(code);
        bits = bits & ((1 << collected) - 1);
      }}
    }}
    i = i + 1;
  }}
  return out;
}};
window.btoa = function(str) {{
  var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  var s = "" + str;
  var out = "";
  var i = 0;
  while (i < s.length) {{
    var a = s.charCodeAt(i);
    var b = (i + 1 < s.length) ? s.charCodeAt(i + 1) : 0;
    var c = (i + 2 < s.length) ? s.charCodeAt(i + 2) : 0;
    var triple = (a << 16) | (b << 8) | c;
    out = out + chars[(triple >> 18) & 63];
    out = out + chars[(triple >> 12) & 63];
    out = out + ((i + 1 < s.length) ? chars[(triple >> 6) & 63] : "=");
    out = out + ((i + 2 < s.length) ? chars[triple & 63] : "=");
    i = i + 3;
  }}
  return out;
}};
window.performance = {{
  now: function() {{ return $bc_perf_now(); }},
  timing: {{ navigationStart: 0 }}
}};
window.ytcsi = window.ytcsi || {{
  now: function() {{ return Date.now ? Date.now() : 0; }},
  tick: function() {{}},
  mark: function() {{}},
  setStartTime: function() {{}},
  getReportedTime: function() {{ return 0; }},
  info: function() {{
    if (!this._info) this._info = {{}};
    return this._info;
  }}
}};
document.fonts = document.fonts || {{
  ready: Promise.resolve([]),
  status: "loaded",
  addEventListener: function() {{}},
  removeEventListener: function() {{}},
  dispatchEvent: function() {{ return false; }},
  check: function() {{ return true; }},
  load: function() {{ return Promise.resolve([]); }}
}};
window.crypto = {{
  getRandomValues: function(arr) {{
    var csv = $bc_crypto_random(arr.length);
    if (csv !== 0) {{
      var parts = ("" + csv).split(",");
      for (var ci = 0; ci < parts.length; ci++) {{
        arr[ci] = parseInt(parts[ci]);
      }}
    }}
    return arr;
  }},
  randomUUID: function() {{
    var bytes = [];
    var csv = $bc_crypto_random(16);
    var parts = ("" + csv).split(",");
    for (var ui = 0; ui < 16; ui++) bytes.push(parseInt(parts[ui]));
    bytes[6] = (bytes[6] & 15) | 64;
    bytes[8] = (bytes[8] & 63) | 128;
    var hex = "";
    for (var hi = 0; hi < 16; hi++) {{
      var b = bytes[hi];
      hex = hex + (b < 16 ? "0" : "") + b.toString(16);
      if (hi === 3 || hi === 5 || hi === 7 || hi === 9) hex = hex + "-";
    }}
    return hex;
  }}
}};
window.matchMedia = function(_query) {{
  var q = _query || "";
  var _listeners = [];
  var mql = {{
    matches: !!$bc_match_media(q),
    media: q,
    onchange: null,
    addListener: function(cb) {{ if (cb) _listeners[_listeners.length] = cb; }},
    removeListener: function(cb) {{
      var i = 0;
      while (i < _listeners.length) {{
        if (_listeners[i] === cb) {{ _listeners.splice(i, 1); return; }}
        i = i + 1;
      }}
    }},
    addEventListener: function(type, cb) {{ if (type === "change" && cb) _listeners[_listeners.length] = cb; }},
    removeEventListener: function(type, cb) {{
      if (type !== "change") return;
      var i = 0;
      while (i < _listeners.length) {{
        if (_listeners[i] === cb) {{ _listeners.splice(i, 1); return; }}
        i = i + 1;
      }}
    }}
  }};
  return mql;
}};
var __mutObservers = [];
var __mutPending = false;
function MutationObserver(callback) {{
  this._cb = callback;
  this._obs = [];
  this._recs = [];
}}
MutationObserver.prototype.observe = function(target, options) {{
  if (!target || !target.__h) return;
  for (var i = 0; i < this._obs.length; i++) {{
    if (this._obs[i].target === target) {{ this._obs.splice(i, 1); break; }}
  }}
  this._obs.push({{target: target, options: options || {{}}}});
  if (__mutObservers.indexOf(this) === -1) __mutObservers.push(this);
}};
MutationObserver.prototype.disconnect = function() {{
  this._obs = [];
  this._recs = [];
  var idx = __mutObservers.indexOf(this);
  if (idx >= 0) __mutObservers.splice(idx, 1);
}};
MutationObserver.prototype.takeRecords = function() {{
  var r = this._recs; this._recs = []; return r;
}};
function __mutRecord(type, target, opts) {{
  return {{
    type: type, target: target,
    addedNodes: opts.added || [], removedNodes: opts.removed || [],
    previousSibling: opts.prevSib || null, nextSibling: opts.nextSib || null,
    attributeName: opts.attrName || null, attributeNamespace: null,
    oldValue: opts.oldVal !== undefined ? opts.oldVal : null
  }};
}}
function __mutNotify(type, target, opts) {{
  if (__mutObservers.length === 0) return;
  for (var i = 0; i < __mutObservers.length; i++) {{
    var obs = __mutObservers[i];
    for (var j = 0; j < obs._obs.length; j++) {{
      var e = obs._obs[j], match = false;
      if (e.target === target) match = true;
      if (!match && e.options.subtree) {{
        var p = target.parentNode;
        while (p) {{ if (p === e.target) {{ match = true; break; }} p = p.parentNode; }}
      }}
      if (!match) continue;
      if (type === "childList" && e.options.childList) {{
        obs._recs.push(__mutRecord(type, target, opts));
      }} else if (type === "attributes" && e.options.attributes) {{
        if (e.options.attributeFilter) {{
          if (e.options.attributeFilter.indexOf(opts.attrName) >= 0)
            obs._recs.push(__mutRecord(type, target, opts));
        }} else {{
          obs._recs.push(__mutRecord(type, target, opts));
        }}
      }} else if (type === "characterData" && e.options.characterData) {{
        obs._recs.push(__mutRecord(type, target, opts));
      }}
    }}
  }}
  if (!__mutPending) {{
    __mutPending = true;
    queueMicrotask(function() {{
      __mutPending = false;
      for (var k = 0; k < __mutObservers.length; k++) {{
        var o = __mutObservers[k];
        if (o._recs.length > 0) {{
          var recs = o._recs; o._recs = [];
          try {{ o._cb(recs, o); }} catch(_e) {{}}
        }}
      }}
    }});
  }}
}}
window.MutationObserver = MutationObserver;
// --- Custom Elements ---
var __ceRegistry = {{}};
var __ceWhenDef = {{}};
var __ceDefineCount = 0;
var __ceUpgradeCount = 0;
var __ceConnectedCount = 0;
window.__ceDefineCount = 0;
window.__ceUpgradeCount = 0;
window.__ceConnectedCount = 0;
globalThis.__ceDefineCount = 0;
globalThis.__ceUpgradeCount = 0;
globalThis.__ceConnectedCount = 0;
function __ceUpgrade(el, name) {{
  if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceUpgrade:start", name, !!el, !!(el && el.__ceUp)); }} catch(_ce_dbg0) {{}}
  if (el.__ceUp) return;
  el.__ceUp = true;
  __ceUpgradeCount = __ceUpgradeCount + 1;
  window.__ceUpgradeCount = __ceUpgradeCount;
  globalThis.__ceUpgradeCount = __ceUpgradeCount;
  var entry = __ceRegistry[name];
  if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceUpgrade:entry", name, !!entry); }} catch(_ce_dbg1) {{}}
  if (!entry) return;
  var proto = entry.ctor.prototype;
  if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceUpgrade:proto", name, !!proto, proto && Object.getOwnPropertyNames(proto).join(",")); }} catch(_ce_dbg2) {{}}
  if (proto) {{
    try {{ el.__proto__ = proto; }} catch (_ce_proto_err) {{}}
    try {{
      el["__proto_shadow__"] = proto;
      if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(el, "__proto_shadow__", 5);
    }} catch (_ce_shadow_err) {{}}
    var keys = Object.getOwnPropertyNames(proto);
    for (var i = 0; i < keys.length; i++) {{
      if (keys[i] !== "constructor") {{
        var d = Object.getOwnPropertyDescriptor(proto, keys[i]);
        if (d) Object.defineProperty(el, keys[i], d);
      }}
    }}
  }}
  try {{ entry.ctor.call(el); }} catch(_e) {{
    if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceUpgrade:ctor-err", name, _e && _e.name, _e && (_e.message || ("" + _e))); }} catch(_ce_dbg3) {{}}
  }}
  if (typeof el.connectedCallback === "function") {{
    try {{ el.connectedCallback(); }} catch(_e2) {{
      if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceUpgrade:connected-err", name, _e2 && _e2.name, _e2 && (_e2.message || ("" + _e2))); }} catch(_ce_dbg4) {{}}
    }}
    __ceConnectedCount = __ceConnectedCount + 1;
    window.__ceConnectedCount = __ceConnectedCount;
    globalThis.__ceConnectedCount = __ceConnectedCount;
  }}
}}
function __ceUpgradeTree(root, name) {{
  if (!root) return;
  var target = ("" + name).toLowerCase();
  var stack = [root];
  while (stack.length > 0) {{
    var cur = stack.pop();
    if (!cur) continue;
    try {{
      if (cur.nodeType === 1) {{
        var curName = ((cur.localName || cur.tagName || "") + "").toLowerCase();
        if (curName === target) __ceUpgrade(cur, target);
      }}
      for (var child = cur.lastChild; child; child = child.previousSibling) stack.push(child);
    }} catch (_ce_walk_err) {{}}
  }}
}}
var __bridge_ce_stage = "ce-before-assign";
window.customElements = {{
  define: function(name, ctor, options) {{
    if (typeof name !== "string" || name.indexOf("-") === -1)
      throw new SyntaxError("Invalid custom element name");
    name = name.toLowerCase();
    if (__ceRegistry[name]) throw new Error("Already defined: " + name);
    var observed = [];
    try {{ observed = ctor.observedAttributes || []; }} catch(_e) {{}}
    __ceRegistry[name] = {{ctor: ctor, observedAttrs: observed}};
    __ceDefineCount = __ceDefineCount + 1;
    window.__ceDefineCount = __ceDefineCount;
    globalThis.__ceDefineCount = __ceDefineCount;
    if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceDefine", name); }} catch(_ce_dbgd0) {{}}
    if (__ceWhenDef[name]) {{
      var cbs = __ceWhenDef[name]; delete __ceWhenDef[name];
      for (var i = 0; i < cbs.length; i++) cbs[i](ctor);
    }}
    try {{
      var all = document.getElementsByTagName("*");
      if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceDefine:all", name, !!all, all && all.length); }} catch(_ce_dbgd1) {{}}
      if (all && typeof all.length === "number" && all.length > 0) {{
        for (var i = 0; i < all.length; i++) {{
          var cur = all[i];
          var curName = ((cur && (cur.localName || cur.tagName) || "") + "").toLowerCase();
          if (curName === name) __ceUpgrade(cur, name);
        }}
      }} else {{
        if (name === "x-test" || name === "ytd-app") try {{ console.log("__ceDefine:fallback", name); }} catch(_ce_dbgd2) {{}}
        __ceUpgradeTree(document.body || document.documentElement || document, name);
      }}
    }} catch(_e2) {{}}
  }},
  get: function(name) {{
    var e = __ceRegistry[name ? name.toLowerCase() : ""];
    return e ? e.ctor : undefined;
  }},
  whenDefined: function(name) {{
    name = name ? name.toLowerCase() : "";
    if (__ceRegistry[name]) return Promise.resolve(__ceRegistry[name].ctor);
    return new Promise(function(res) {{
      if (!__ceWhenDef[name]) __ceWhenDef[name] = [];
      __ceWhenDef[name].push(res);
    }});
  }}
}};
__bridge_ce_stage = "ce-after-assign";
try {{ window.customElements = window.customElements; }} catch (_e_cew) {{}}
var CustomElementRegistry = function CustomElementRegistry() {{}};
CustomElementRegistry.prototype = {{}};
CustomElementRegistry.prototype.constructor = CustomElementRegistry;
__bridge_ce_stage = "ce-after-ctor";
window.CustomElementRegistry = CustomElementRegistry;
globalThis.CustomElementRegistry = CustomElementRegistry;
try {{ if (typeof globalThis !== "undefined") globalThis.customElements = window.customElements; }} catch (_e_ceg) {{}}
try {{ window.customElements.__proto__ = CustomElementRegistry.prototype; }} catch (_e_ceproto) {{}}
try {{
  window.customElements["__proto_shadow__"] = CustomElementRegistry.prototype;
  if (typeof $obj_set_prop_flags === "function") $obj_set_prop_flags(window.customElements, "__proto_shadow__", 5);
}} catch (_e_ceshadow) {{}}
__bridge_ce_stage = "ce-after-proto";
var Window = function Window() {{}};
Window.prototype = __bridgeEventTargetProto;
Window.prototype.constructor = Window;
window.Window = Window;
globalThis.Window = Window;
var HTMLElement = function HTMLElement() {{}};
HTMLElement.prototype = __bridgeElementProto;
HTMLElement.prototype.constructor = HTMLElement;
window.HTMLElement = HTMLElement;
globalThis.HTMLElement = HTMLElement;
var HTMLUnknownElement = function HTMLUnknownElement() {{}};
HTMLUnknownElement.prototype = __bridgeHTMLElementProto;
HTMLUnknownElement.prototype.constructor = HTMLUnknownElement;
window.HTMLUnknownElement = HTMLUnknownElement;
globalThis.HTMLUnknownElement = HTMLUnknownElement;
window.ResizeObserver = function ResizeObserver(_callback) {{
  var cb = _callback;
  var targets = [];
  this.observe = function(target) {{
    if (!target) return;
    targets[targets.length] = target;
    var rect = target.getBoundingClientRect ? target.getBoundingClientRect() : {{ width: 0, height: 0 }};
    var entry = {{
      target: target,
      contentRect: {{ x: 0, y: 0, width: rect.width, height: rect.height, top: 0, left: 0, bottom: rect.height, right: rect.width }},
      borderBoxSize: [{{ inlineSize: rect.width, blockSize: rect.height }}],
      contentBoxSize: [{{ inlineSize: rect.width, blockSize: rect.height }}]
    }};
    if (cb) {{
      try {{ window.setTimeout(function() {{ cb([entry], this); }}, 0); }} catch(_e) {{}}
    }}
  }};
  this.unobserve = function(target) {{
    var i = 0;
    while (i < targets.length) {{
      if (targets[i] === target) {{ targets.splice(i, 1); return; }}
      i = i + 1;
    }}
  }};
  this.disconnect = function() {{ targets = []; cb = null; }};
}};
window.IntersectionObserver = function IntersectionObserver(_callback, _options) {{
  var cb = _callback;
  var targets = [];
  var opts = _options || {{}};
  var threshold = opts.threshold;
  if (threshold === undefined || threshold === null) threshold = [0];
  else if (typeof threshold === "number") threshold = [threshold];
  var rootMargin = opts.rootMargin || "0px";
  var root = opts.root || null;
  var self = this;
  this.root = root;
  this.rootMargin = rootMargin;
  this.thresholds = threshold;
  this.observe = function(target) {{
    if (!target) return;
    for (var k = 0; k < targets.length; k++) {{
      if (targets[k] === target) return;
    }}
    targets[targets.length] = target;
    if (cb) {{
      var t = target;
      window.setTimeout(function() {{
        if (!cb) return;
        var rect = t.getBoundingClientRect ? t.getBoundingClientRect() : {{ top: 0, left: 0, bottom: 0, right: 0, width: 0, height: 0 }};
        var entry = {{
          target: t,
          isIntersecting: true,
          intersectionRatio: 1.0,
          boundingClientRect: rect,
          intersectionRect: rect,
          rootBounds: null,
          time: $bc_perf_now()
        }};
        cb([entry], self);
      }}, 0);
    }}
  }};
  this.unobserve = function(target) {{
    for (var i = 0; i < targets.length; i++) {{
      if (targets[i] === target) {{ targets.splice(i, 1); return; }}
    }}
  }};
  this.disconnect = function() {{ targets = []; cb = null; }};
  this.takeRecords = function() {{ return []; }};
}};
Object.defineProperty(window, "outerWidth", {{ get: function() {{ return $bc_viewport_width(); }} }});
Object.defineProperty(window, "outerHeight", {{ get: function() {{ return $bc_viewport_height(); }} }});
window.structuredClone = function(value) {{
  try {{ return JSON.parse(JSON.stringify(value)); }} catch (_e) {{ return value; }}
}};
window.queueMicrotask = queueMicrotask;
window.getSelection = function() {{
  return document.getSelection();
}};
window.open = function(_url, _target, _features) {{ return null; }};
window.close = function() {{}};
window.print = function() {{}};
window.postMessage = function(_message, _targetOrigin) {{}};
window.focus = function() {{}};
window.blur = function() {{}};
window.stop = function() {{}};
//@@SECTION@@
var __nextFetchId = 1;
var __fetchWaiting = {{}};
window.fetch = function(url, options) {{
  var urlStr = typeof url === "string" ? url : (url && url.href ? url.href : "" + url);
  if (urlStr.substring(0, 5) === "blob:") {{
    var blobObj = __blobUrls[urlStr];
    if (!blobObj) return Promise.reject(new TypeError("Failed to fetch blob URL"));
    var blobResp = {{
      ok: true, status: 200, statusText: "OK", url: urlStr,
      headers: {{ get: function(_n) {{ return null; }}, has: function(_n) {{ return false; }}, forEach: function(_cb) {{}} }},
      text: function() {{ return Promise.resolve(blobObj._data || ""); }},
      json: function() {{ return Promise.resolve(JSON.parse(blobObj._data || "")); }},
      arrayBuffer: function() {{
        var d = blobObj._data || "";
        var arr = new Uint8Array(d.length);
        for (var k = 0; k < d.length; k++) arr[k] = d.charCodeAt(k) & 255;
        return Promise.resolve(arr.buffer || arr);
      }},
      blob: function() {{ return Promise.resolve(blobObj); }},
      clone: function() {{ return blobResp; }}
    }};
    return Promise.resolve(blobResp);
  }}
  var id = __nextFetchId;
  __nextFetchId = __nextFetchId + 1;
  var thenQ = [];
  var catchQ = [];
  __fetchWaiting[id] = {{ thenQ: thenQ, catchQ: catchQ }};
  var opts = "{{}}";
  if (options) {{
    var parts = [];
    parts.push("\"method\":\"" + (options.method || "GET") + "\"");
    var bodyStr = null;
    if (options.body) {{
      if (options.body._entries) {{
        bodyStr = options.body.toString();
        if (!options.headers || !options.headers["Content-Type"]) {{
          if (!options.headers) options.headers = {{}};
          options.headers["Content-Type"] = "application/x-www-form-urlencoded";
        }}
      }} else {{
        bodyStr = "" + options.body;
      }}
      parts.push("\"body\":\"" + bodyStr.split("\\\\").join("\\\\\\\\").split("\"").join("\\\\\"") + "\"");
    }}
    if (options.headers) {{
      var hParts = [];
      var hObj = options.headers;
      for (var hk in hObj) {{
        if (hObj.hasOwnProperty && hObj.hasOwnProperty(hk)) hParts.push("\"" + hk + "\":\"" + hObj[hk] + "\"");
        else hParts.push("\"" + hk + "\":\"" + hObj[hk] + "\"");
      }}
      parts.push("\"headers\":{{" + hParts.join(",") + "}}");
    }}
    opts = "{{" + parts.join(",") + "}}";
  }}
  $bc_fetch_start(id, urlStr, opts);
  var thenable = {{
    __url: urlStr,
    then: function(cb, errCb) {{
      thenQ[thenQ.length] = cb;
      if (errCb) catchQ[catchQ.length] = errCb;
      return thenable;
    }},
    catch: function(cb) {{
      catchQ[catchQ.length] = cb;
      return thenable;
    }}
  }};
  return thenable;
}};
function XMLHttpRequest() {{
  this.readyState = 0;
  this.status = 0;
  this.statusText = "";
  this.responseText = "";
  this.response = "";
  this.responseType = "";
  this.responseURL = "";
  this.timeout = 0;
  this.withCredentials = false;
  this._method = "GET";
  this._url = "";
  this._async = true;
  this._headers = {{}};
  this._onreadystatechange = null;
  this._onload = null;
  this._onerror = null;
  this._onloadend = null;
  this._onprogress = null;
  this._ontimeout = null;
  this._listeners = {{}};
  this.upload = {{ addEventListener: function() {{}} }};
}}
XMLHttpRequest.UNSENT = 0;
XMLHttpRequest.OPENED = 1;
XMLHttpRequest.HEADERS_RECEIVED = 2;
XMLHttpRequest.LOADING = 3;
XMLHttpRequest.DONE = 4;
XMLHttpRequest.prototype.open = function(method, url, isAsync) {{
  this._method = method || "GET";
  this._url = typeof url === "string" ? url : "";
  this._async = isAsync !== false;
  this.readyState = 1;
  this._fireRsc();
}};
XMLHttpRequest.prototype.setRequestHeader = function(name, value) {{
  this._headers[name] = value;
}};
XMLHttpRequest.prototype.getResponseHeader = function(name) {{
  if (name && name.toLowerCase() === "content-type") return "text/html";
  return null;
}};
XMLHttpRequest.prototype.getAllResponseHeaders = function() {{
  return "content-type: text/html\r\n";
}};
XMLHttpRequest.prototype.overrideMimeType = function(_mime) {{}};
XMLHttpRequest.prototype.abort = function() {{
  this.readyState = 0;
}};
XMLHttpRequest.prototype.addEventListener = function(type, fn) {{
  if (!this._listeners[type]) this._listeners[type] = [];
  this._listeners[type][this._listeners[type].length] = fn;
}};
XMLHttpRequest.prototype.removeEventListener = function(type, fn) {{
  if (!this._listeners[type]) return;
  var arr = this._listeners[type];
  for (var i = 0; i < arr.length; i = i + 1) {{
    if (arr[i] === fn) {{ arr.splice(i, 1); return; }}
  }}
}};
XMLHttpRequest.prototype._fireRsc = function() {{
  if (this._onreadystatechange) try {{ this._onreadystatechange(); }} catch(e) {{}}
  var fns = this._listeners["readystatechange"];
  if (fns) for (var i = 0; i < fns.length; i = i + 1) try {{ fns[i](); }} catch(e) {{}}
}};
XMLHttpRequest.prototype._fireEvent = function(name) {{
  var prop = "_on" + name;
  if (this[prop]) try {{ this[prop](); }} catch(e) {{}}
  var fns = this._listeners[name];
  if (fns) for (var i = 0; i < fns.length; i = i + 1) try {{ fns[i](); }} catch(e) {{}}
}};
XMLHttpRequest.prototype.send = function(_body) {{
  var self = this;
  var url = self._url;
  fetch(url).then(function(resp) {{
    self.status = resp.status;
    self.statusText = resp.statusText;
    self.responseURL = url;
    self.readyState = 2;
    self._fireRsc();
    resp.text().then(function(txt) {{
      self.responseText = txt;
      self.response = txt;
      self.readyState = 4;
      self._fireRsc();
      self._fireEvent("load");
      self._fireEvent("loadend");
    }});
  }}).catch(function(err) {{
    self.readyState = 4;
    self.status = 0;
    self._fireRsc();
    self._fireEvent("error");
    self._fireEvent("loadend");
  }});
}};
Object.defineProperty(XMLHttpRequest.prototype, "onreadystatechange", {{
  get: function() {{ return this._onreadystatechange; }},
  set: function(v) {{ this._onreadystatechange = v; }}
}});
Object.defineProperty(XMLHttpRequest.prototype, "onload", {{
  get: function() {{ return this._onload; }},
  set: function(v) {{ this._onload = v; }}
}});
Object.defineProperty(XMLHttpRequest.prototype, "onerror", {{
  get: function() {{ return this._onerror; }},
  set: function(v) {{ this._onerror = v; }}
}});
Object.defineProperty(XMLHttpRequest.prototype, "onloadend", {{
  get: function() {{ return this._onloadend; }},
  set: function(v) {{ this._onloadend = v; }}
}});
Object.defineProperty(XMLHttpRequest.prototype, "onprogress", {{
  get: function() {{ return this._onprogress; }},
  set: function(v) {{ this._onprogress = v; }}
}});
Object.defineProperty(XMLHttpRequest.prototype, "ontimeout", {{
  get: function() {{ return this._ontimeout; }},
  set: function(v) {{ this._ontimeout = v; }}
}});
window.XMLHttpRequest = XMLHttpRequest;
window.DOMParser = function DOMParser() {{
  this.parseFromString = function(str, type) {{
    var rootH = $bc_dom_parse_html(str || "");
    if (!rootH || rootH <= 0) return document;
    var rootNode = bridgeWrapNode(rootH, __bridgeElementProto);
    var _findByTag = function(h, tag) {{
      var all = $bridge_queryByTag(h, tag);
      return all && all.length > 0 ? bridgeWrapNode(all[0], bridgeProtoForTag(tag)) : null;
    }};
    var docEl = rootNode;
    var headEl = _findByTag(rootH, "head");
    var bodyEl = _findByTag(rootH, "body");
    var parsedDoc = {{
      nodeType: 9,
      nodeName: "#document",
      documentElement: docEl,
      head: headEl,
      body: bodyEl,
      childNodes: docEl ? [docEl] : [],
      children: docEl ? [docEl] : [],
      firstChild: docEl,
      querySelector: function(sel) {{
        var handles = $bridge_queryAll(rootH, sel);
        if (handles && handles.length > 0) return bridgeWrapNode(handles[0], __bridgeElementProto);
        return null;
      }},
      querySelectorAll: function(sel) {{
        return bridgeWrapHandleArray($bridge_queryAll(rootH, sel));
      }},
      getElementById: function(id) {{
        var handles = $bridge_queryAll(rootH, "#" + id);
        if (handles && handles.length > 0) return bridgeWrapNode(handles[0], __bridgeElementProto);
        return null;
      }},
      getElementsByTagName: function(tag) {{
        return bridgeWrapHandleArray($bridge_queryByTag(rootH, tag));
      }},
      getElementsByClassName: function(cls) {{
        return bridgeWrapHandleArray($bridge_queryByClass(rootH, cls));
      }},
      createDocumentFragment: function() {{
        return document.createDocumentFragment();
      }},
      createElement: function(tag) {{
        return document.createElement(tag);
      }},
      createTextNode: function(text) {{
        return document.createTextNode(text);
      }}
    }};
    return parsedDoc;
  }};
}};
window.XMLSerializer = function XMLSerializer() {{
  this.serializeToString = function(node) {{ return node && node.outerHTML ? node.outerHTML : ""; }};
}};

// WebAssembly API
var WebAssembly = {{}};
function __wasmBuildExports(instanceId) {{
  var exports = {{}};
  var count = $bc_wasm_export_count(instanceId);
  for (var i = 0; i < count; i = i + 1) {{
    var name = $bc_wasm_export_name(instanceId, i);
    var funcIdx = $bc_wasm_export_idx(instanceId, i);
    (function(fIdx) {{
      exports[name] = function() {{
        $bc_wasm_set_arg(0, fIdx);
        for (var j = 0; j < arguments.length; j = j + 1) {{
          $bc_wasm_set_arg(j + 1, arguments[j]);
        }}
        return $bc_wasm_call(instanceId);
      }};
    }})(funcIdx);
  }}
  return exports;
}}
function __wasmPushBytes(bytes) {{
  var len = bytes.length || 0;
  for (var i = 0; i < len; i = i + 1) {{
    $bc_wasm_push_byte((bytes[i] || 0) & 255);
  }}
  return $bc_wasm_compile();
}}
WebAssembly.instantiate = function(source, importObject) {{
  var instanceId = __wasmPushBytes(source);
  if (instanceId > 0) {{
    var exports = __wasmBuildExports(instanceId);
    var inst = {{ exports: exports }};
    var result = {{ module: {{}}, instance: inst }};
    return {{ then: function(cb) {{ if (cb) try {{ cb(result); }} catch(e) {{}} return this; }}, catch: function() {{ return this; }} }};
  }} else {{
    var err = {{ message: "WASM compilation failed" }};
    return {{ then: function() {{ return this; }}, catch: function(cb) {{ if (cb) try {{ cb(err); }} catch(e) {{}} return this; }} }};
  }}
}};
WebAssembly.instantiateStreaming = function(fetchPromise, importObject) {{
  var url = fetchPromise && fetchPromise.__url ? fetchPromise.__url : "";
  if (!url) {{
    return {{ then: function() {{ return this; }}, catch: function(cb) {{ if (cb) try {{ cb({{ message: "No URL" }}); }} catch(e) {{}} return this; }} }};
  }}
  var instanceId = $bc_wasm_instantiate(url);
  if (instanceId > 0) {{
    var exports = __wasmBuildExports(instanceId);
    var inst = {{ exports: exports }};
    var result = {{ module: {{}}, instance: inst }};
    return {{ then: function(cb) {{ if (cb) try {{ cb(result); }} catch(e) {{}} return this; }}, catch: function() {{ return this; }} }};
  }} else {{
    var err = {{ message: "WASM streaming compilation failed" }};
    return {{ then: function() {{ return this; }}, catch: function(cb) {{ if (cb) try {{ cb(err); }} catch(e) {{}} return this; }} }};
  }}
}};
WebAssembly.compile = function(source) {{
  return {{ then: function(cb) {{ if (cb) try {{ cb(source); }} catch(e) {{}} return this; }}, catch: function() {{ return this; }} }};
}};
WebAssembly.compileStreaming = function(fetchPromise) {{
  return WebAssembly.compile(null);
}};
WebAssembly.validate = function(source) {{ return true; }};
WebAssembly.Module = function WasmModule(bytes) {{ this.__bytes = bytes; }};
WebAssembly.Instance = function WasmInstance(module, importObject) {{
  var instanceId = __wasmPushBytes(module.__bytes || module);
  this.exports = instanceId > 0 ? __wasmBuildExports(instanceId) : {{}};
}};
WebAssembly.Memory = function WasmMemory(descriptor) {{
  this.buffer = new ArrayBuffer((descriptor && descriptor.initial || 1) * 65536);
  this.grow = function(delta) {{ return 0; }};
}};
WebAssembly.Table = function WasmTable(descriptor) {{
  this.length = (descriptor && descriptor.initial) || 0;
  this.get = function(idx) {{ return null; }};
  this.set = function(idx, value) {{}};
  this.grow = function(delta) {{ return this.length; }};
}};
WebAssembly.CompileError = function CompileError(msg) {{ this.message = msg; this.name = "CompileError"; }};
WebAssembly.LinkError = function LinkError(msg) {{ this.message = msg; this.name = "LinkError"; }};
WebAssembly.RuntimeError = function RuntimeError(msg) {{ this.message = msg; this.name = "RuntimeError"; }};
window.WebAssembly = WebAssembly;
//@@SECTION@@
var encodeURIComponent = function(s) {{ return $bc_encode_uri_component("" + s); }};
var decodeURIComponent = function(s) {{ return $bc_decode_uri_component("" + s); }};
var encodeURI = function(s) {{ return $bc_encode_uri("" + s); }};
var decodeURI = function(s) {{ return $bc_decode_uri("" + s); }};
window.encodeURIComponent = encodeURIComponent;
window.decodeURIComponent = decodeURIComponent;
window.encodeURI = encodeURI;
window.decodeURI = decodeURI;

window.URLSearchParams = function URLSearchParams(init) {{
  this.__e = [];
  if (typeof init === "string") {{
    var s = init; if (s[0] === "?") s = s.slice(1);
    var pairs = s.split("&");
    for (var __upi = 0; __upi < pairs.length; __upi = __upi + 1) {{
      if (pairs[__upi] === "") continue;
      var eq = pairs[__upi].indexOf("=");
      var k = eq >= 0 ? pairs[__upi].slice(0, eq) : pairs[__upi];
      var v = eq >= 0 ? pairs[__upi].slice(eq + 1) : "";
      this.__e.push([decodeURIComponent(k.split("+").join(" ")), decodeURIComponent(v.split("+").join(" "))]);
    }}
  }}
  this.get = function(n) {{ for (var i=0;i<this.__e.length;i=i+1) if(this.__e[i][0]===n) return this.__e[i][1]; return null; }};
  this.getAll = function(n) {{ var r=[]; for(var i=0;i<this.__e.length;i=i+1) if(this.__e[i][0]===n) r.push(this.__e[i][1]); return r; }};
  this.has = function(n) {{ for(var i=0;i<this.__e.length;i=i+1) if(this.__e[i][0]===n) return true; return false; }};
  this.set = function(n,v) {{ var found=false; var ne=[]; for(var i=0;i<this.__e.length;i=i+1) {{ if(this.__e[i][0]===n) {{ if(!found) {{ ne.push([n,v]); found=true; }} }} else ne.push(this.__e[i]); }} if(!found) ne.push([n,v]); this.__e=ne; }};
  this.append = function(n,v) {{ this.__e.push([n,v]); }};
  this.delete = function(n) {{ var ne=[]; for(var i=0;i<this.__e.length;i=i+1) if(this.__e[i][0]!==n) ne.push(this.__e[i]); this.__e=ne; }};
  this.forEach = function(cb) {{ for(var i=0;i<this.__e.length;i=i+1) cb(this.__e[i][1],this.__e[i][0],this); }};
  this.entries = function() {{ return this.__e.slice(); }};
  this.keys = function() {{ var r=[]; for(var i=0;i<this.__e.length;i=i+1) r.push(this.__e[i][0]); return r; }};
  this.values = function() {{ var r=[]; for(var i=0;i<this.__e.length;i=i+1) r.push(this.__e[i][1]); return r; }};
  this.toString = function() {{ var r=[]; for(var i=0;i<this.__e.length;i=i+1) r.push(encodeURIComponent(this.__e[i][0])+"="+encodeURIComponent(this.__e[i][1])); return r.join("&"); }};
  this.sort = function() {{ this.__e.sort(function(a,b){{ return a[0]<b[0]?-1:a[0]>b[0]?1:0; }}); }};
  this.size = this.__e.length;
}};
var URLSearchParams = window.URLSearchParams;

function __BridgeURL(urlStr, base) {{
  var full = "" + urlStr;
  if (base !== undefined) {{
    try {{
      var b = "" + base;
      if (full.indexOf("://") < 0) {{
        if (full[0] === "/") {{
          var proto = b.indexOf("://");
          if (proto > 0) {{
            var slashAfter = b.indexOf("/", proto + 3);
            full = (slashAfter > 0 ? b.slice(0, slashAfter) : b) + full;
          }}
        }} else {{
          var lastSlash = b.lastIndexOf("/");
          full = (lastSlash > 0 ? b.slice(0, lastSlash + 1) : b + "/") + full;
        }}
      }}
    }} catch (_be) {{}}
  }}
  this.href = full;
  var protoEnd = full.indexOf("://");
  this.protocol = protoEnd > 0 ? full.slice(0, protoEnd + 1) : "";
  var afterProto = protoEnd > 0 ? full.slice(protoEnd + 3) : full;
  var pathStart = afterProto.indexOf("/");
  this.host = pathStart > 0 ? afterProto.slice(0, pathStart) : afterProto;
  var colonIdx = this.host.indexOf(":");
  this.hostname = colonIdx > 0 ? this.host.slice(0, colonIdx) : this.host;
  this.port = colonIdx > 0 ? this.host.slice(colonIdx + 1) : "";
  this.origin = this.protocol + "//" + this.host;
  var rest = pathStart > 0 ? afterProto.slice(pathStart) : "/";
  var hashIdx = rest.indexOf("#");
  this.hash = hashIdx >= 0 ? rest.slice(hashIdx) : "";
  if (hashIdx >= 0) rest = rest.slice(0, hashIdx);
  var qIdx = rest.indexOf("?");
  this.search = qIdx >= 0 ? rest.slice(qIdx) : "";
  this.pathname = qIdx >= 0 ? rest.slice(0, qIdx) : rest;
  this.searchParams = new URLSearchParams(this.search);
  this.toString = function() {{ return this.href; }};
  this.toJSON = function() {{ return this.href; }};
}}
window.URL = __BridgeURL;
function __TypedArray(source) {{
  var d = [];
  if (typeof source === "number") {{
    for (var __ti = 0; __ti < source; __ti = __ti + 1) {{ this[__ti] = 0; d[__ti] = 0; }}
  }} else if (source && source._data) {{
    for (var __ti = 0; __ti < source._data.length; __ti = __ti + 1) {{ var v = source._data[__ti] & 0xff; this[__ti] = v; d[__ti] = v; }}
  }} else if (source && source.length !== undefined) {{
    for (var __ti = 0; __ti < source.length; __ti = __ti + 1) {{ var v = (source[__ti] || 0) & 0xff; this[__ti] = v; d[__ti] = v; }}
  }}
  this._data = d;
  this.length = d.length;
  this.buffer = this;
  this.byteLength = d.length;
  this.byteOffset = 0;
  this.set = function(arr, off) {{
    off = off || 0;
    for (var __si = 0; __si < arr.length; __si = __si + 1) {{ var v = (arr[__si] || 0) & 0xff; this[off + __si] = v; this._data[off + __si] = v; }}
    this.length = this._data.length;
    this.byteLength = this.length;
  }};
  this.slice = function(start, end) {{
    if (end === undefined) end = this._data.length;
    var r = new __TypedArray(end - start);
    for (var __si = 0; __si < r.length; __si = __si + 1) {{ r[__si] = this._data[start + __si]; r._data[__si] = this._data[start + __si]; }}
    return r;
  }};
  this.subarray = this.slice;
}}
__TypedArray.from = function(arr) {{ return new __TypedArray(arr); }};
var Uint8Array = __TypedArray;
var Int8Array = __TypedArray;
var Uint16Array = __TypedArray;
var Int16Array = __TypedArray;
var Uint32Array = __TypedArray;
var Int32Array = __TypedArray;
var Float32Array = __TypedArray;
var Float64Array = __TypedArray;
var Uint8ClampedArray = __TypedArray;
window.Uint8Array = __TypedArray;
window.Int8Array = __TypedArray;
window.Uint16Array = __TypedArray;
window.Int16Array = __TypedArray;
window.Uint32Array = __TypedArray;
window.Int32Array = __TypedArray;
window.Float32Array = __TypedArray;
window.Float64Array = __TypedArray;
window.Uint8ClampedArray = __TypedArray;
var ArrayBuffer = function(len) {{ this.byteLength = len || 0; }};
window.ArrayBuffer = ArrayBuffer;
var DataView = function(buf) {{
  this.buffer = buf;
  this.getUint8 = function(off) {{ return 0; }};
  this.setUint8 = function(off, v) {{}};
  this.getUint16 = function(off) {{ return 0; }};
  this.getUint32 = function(off) {{ return 0; }};
  this.getFloat32 = function(off) {{ return 0; }};
  this.getFloat64 = function(off) {{ return 0; }};
}};
window.DataView = DataView;
window.TextEncoder = function TextEncoder() {{
  this.encoding = "utf-8";
  this.encode = function(str) {{
    var csv = $bc_text_encode("" + str);
    if (csv === "") return new Uint8Array(0);
    var parts = csv.split(",");
    var arr = new Uint8Array(parts.length);
    for (var __tei = 0; __tei < parts.length; __tei = __tei + 1) arr[__tei] = parseInt(parts[__tei]);
    return arr;
  }};
  this.encodeInto = function(str, dest) {{
    var enc = this.encode(str);
    dest.set(enc);
    return {{ read: str.length, written: enc.length }};
  }};
}};
window.TextDecoder = function TextDecoder(_label, _options) {{
  this.encoding = "utf-8";
  this.fatal = false;
  this.ignoreBOM = false;
  this.decode = function(input) {{
    if (!input || input.length === 0) return "";
    var parts = [];
    for (var __tdi = 0; __tdi < input.length; __tdi = __tdi + 1) parts[__tdi] = input[__tdi];
    return $bc_text_decode(parts.join(","));
  }};
}};
window.AbortController = function AbortController() {{
  this.signal = {{ aborted: false, reason: undefined, addEventListener: function() {{}}, removeEventListener: function() {{}}, throwIfAborted: function() {{}} }};
  this.abort = function(_reason) {{ this.signal.aborted = true; this.signal.reason = _reason || "AbortError"; }};
}};
window.AbortSignal = {{ abort: function(_r) {{ return {{ aborted: true, reason: _r || "AbortError" }}; }}, timeout: function(_ms) {{ return {{ aborted: false }}; }} }};
window.getComputedStyle = function(el) {{
  if (!el || !el.__h) return {{ getPropertyValue: function(_n) {{ return ""; }}, length: 0, item: function(_i) {{ return ""; }} }};
  var h = el.__h;
  var _cssPropNames = [];
  var _ci2 = 0;
  while (_ci2 < __cssProps.length) {{
    _cssPropNames[_cssPropNames.length] = __cssProps[_ci2][1];
    _ci2 = _ci2 + 1;
  }}
  var csObj = {{
    getPropertyValue: function(name) {{
      return $bc_computed_style(h, "" + name) || "";
    }},
    length: _cssPropNames.length,
    item: function(i) {{ return (i >= 0 && i < _cssPropNames.length) ? _cssPropNames[i] : ""; }}
  }};
  var _ci = 0;
  while (_ci < __cssProps.length) {{
    (function(camel, css) {{
      try {{
        Object.defineProperty(csObj, camel, {{
          get: function() {{ return csObj.getPropertyValue(css); }},
          configurable: true
        }});
      }} catch (_cse) {{}}
    }})(__cssProps[_ci][0], __cssProps[_ci][1]);
    _ci = _ci + 1;
  }}
  return csObj;
}};
try {{
  Object.defineProperty(window, "__proto__", {{
    value: __bridgeEventTargetProto,
    writable: true,
    configurable: true
  }});
}} catch (_e4) {{}}
var self = window;
var globalThis = window;
var confirm = window.confirm;
var prompt = window.prompt;
var atob = window.atob;
var btoa = window.btoa;
var MutationObserver = window.MutationObserver;
var ResizeObserver = window.ResizeObserver;
var IntersectionObserver = window.IntersectionObserver;
var customElements = window.customElements;
var HTMLElement = window.HTMLElement;
var performance = window.performance;
var crypto = window.crypto;
var structuredClone = window.structuredClone;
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
var __ytcfgData = {{}};
var ytcfg = {{
  data_: __ytcfgData,
  d: __ytcfgData,
  get: function(key, defValue) {{
    return Object.prototype.hasOwnProperty.call(__ytcfgData, key) ? __ytcfgData[key] : defValue;
  }},
  set: function(key, value) {{
    if (arguments.length === 1 && key && typeof key === "object") {{
      for (var k in key) {{
        if (Object.prototype.hasOwnProperty.call(key, k)) {{
          __ytcfgData[k] = key[k];
        }}
      }}
      return;
    }}
    __ytcfgData[key] = value;
  }}
}};
window.ytcfg = ytcfg;
var console = (function() {{
  var _fmt = function(args) {{
    var s = "";
    var i = 0;
    while (i < args.length) {{
      if (i > 0) s = s + " ";
      var v = args[i];
      if (v === null) s = s + "null";
      else if (v === undefined) s = s + "undefined";
      else if (typeof v === "object") {{
        try {{ s = s + JSON.stringify(v); }} catch(_e) {{ s = s + "" + v; }}
      }} else s = s + "" + v;
      i = i + 1;
    }}
    return s;
  }};
  return {{
  log: function() {{ $bc_console_log(_fmt(arguments)); }},
  warn: function() {{ $bc_console_warn(_fmt(arguments)); }},
  error: function() {{ $bc_console_error(_fmt(arguments)); }},
  info: function() {{ $bc_console_log(_fmt(arguments)); }},
  debug: function() {{ $bc_console_log(_fmt(arguments)); }},
  dir: function() {{ $bc_console_log(_fmt(arguments)); }},
  table: function() {{ $bc_console_log(_fmt(arguments)); }},
  time: function() {{}},
  timeEnd: function() {{}},
  timeLog: function() {{}},
  assert: function() {{}},
  count: function() {{}},
  countReset: function() {{}},
  group: function() {{}},
  groupCollapsed: function() {{}},
  groupEnd: function() {{}},
  clear: function() {{}},
  trace: function() {{}}
  }};
}})();
window.console = console;
if (typeof globalThis !== "undefined") {{
  globalThis.console = console;
}}

// Ring-based event dispatch helpers (called from __Tick)
function __dispatchMouseFromRing() {{
  // Payload: [subType:u16][eventId:i32][target:i32][curTarget:i32][x:f32][y:f32][btn:u16][mods:u16]
  var subType = $bc_ev_u16(0);
  var targetH = $bc_ev_i32(6);
  var x = $bc_ev_f32(14);
  var y = $bc_ev_f32(18);
  var btn = $bc_ev_u16(22);
  var mods = $bc_ev_u16(24);
  var types = ["", "mousedown", "mouseup", "mousemove", "click", "dblclick"];
  var type = types[subType] || "click";
  var proto = __bridgeNodeProto;
  if ($bridge_isElement(targetH)) {{
    proto = bridgeProtoForTag($bridge_getTagName(targetH));
  }} else {{
    var nt = $bridge_getNodeType(targetH);
    if (nt === 3) proto = __bridgeTextProto;
    else if (nt === 8) proto = __bridgeCommentProto;
  }}
  var target = bridgeWrapNode(targetH, proto);
  if (!target) return;
  var ev = new MouseEvent(type, {{
    bubbles: true,
    cancelable: true,
    isTrusted: true,
    clientX: x,
    clientY: y,
    button: btn,
    buttons: (type === "mouseup") ? 0 : 1
  }});
  var result = bridgeDispatchEvent(target, ev);
  if (!result) $bc_ev_set_cancelled();
}}

function __dispatchKeyFromRing() {{
  // Payload: [subType:u16][eventId:i32][target:i32][curTarget:i32][keyCode:u16][mods:u16][keyStr:string]
  var subType = $bc_ev_u16(0);
  var mods = $bc_ev_u16(16);
  var keyStr = $bc_ev_str(18);
  var types = ["", "keydown", "keyup", "keypress"];
  var type = types[subType] || "keydown";
  var ev = new KeyboardEvent(type, {{
    bubbles: true,
    cancelable: true,
    isTrusted: true,
    key: keyStr,
    code: keyStr,
    ctrlKey: !!(mods & 1),
    shiftKey: !!(mods & 2),
    altKey: !!(mods & 4),
    metaKey: !!(mods & 8)
  }});
  var keyResult = bridgeDispatchEvent(document, ev);
  if (!keyResult) $bc_ev_set_cancelled();
}}

function __dispatchFocusFromRing() {{
  // Payload: [subType:u16][eventId:i32][target:i32][curTarget:i32]
  var subType = $bc_ev_u16(0);
  var targetH = $bc_ev_i32(6);
  var type = (subType === 1) ? "focus" : "blur";
  var proto = __bridgeNodeProto;
  if ($bridge_isElement(targetH)) {{
    proto = bridgeProtoForTag($bridge_getTagName(targetH));
  }} else {{
    var nt = $bridge_getNodeType(targetH);
    if (nt === 3) proto = __bridgeTextProto;
    else if (nt === 8) proto = __bridgeCommentProto;
  }}
  var target = bridgeWrapNode(targetH, proto);
  if (!target) return;
  if (type === "focus") {{
    __bridgeActiveElement = target;
    bridgeDispatchEvent(target, new Event("focusin", {{ bubbles: true, cancelable: false, isTrusted: true }}));
  }} else if (type === "blur" && __bridgeActiveElement && __bridgeActiveElement.__h === targetH) {{
    __bridgeActiveElement = null;
    bridgeDispatchEvent(target, new Event("focusout", {{ bubbles: true, cancelable: false, isTrusted: true }}));
  }}
  var ev = new Event(type, {{ bubbles: false, cancelable: false, isTrusted: true }});
  bridgeDispatchEvent(target, ev);
}}

function __handleFetchReady(fetchId) {{
  var status = $bc_fetch_status(fetchId);
  var bodyText = $bc_fetch_body(fetchId);
  var entry = __fetchWaiting[fetchId];
  delete __fetchWaiting[fetchId];
  if (entry) {{
    var ok = status >= 200 && status < 300;
    var resp = {{
      ok: ok,
      status: status,
      statusText: ok ? "OK" : "Error",
      url: "",
      headers: {{
        get: function(_n) {{ return null; }},
        has: function(_n) {{ return false; }},
        forEach: function(_cb) {{}}
      }},
      text: function() {{
        return Promise.resolve(bodyText);
      }},
      json: function() {{
        return Promise.resolve(JSON.parse(bodyText));
      }},
      arrayBuffer: function() {{
        var b = bodyText;
        var arr = new Uint8Array(b.length);
        for (var k = 0; k < b.length; k = k + 1) arr[k] = b.charCodeAt(k) & 255;
        return Promise.resolve(arr.buffer || arr);
      }},
      blob: function() {{
        return Promise.resolve(new Blob([bodyText], {{ type: "text/plain" }}));
      }},
      clone: function() {{ return resp; }}
    }};
    if (ok) {{
      for (var i = 0; i < entry.thenQ.length; i = i + 1) {{
        try {{ entry.thenQ[i](resp); }} catch(e) {{}}
      }}
    }} else {{
      for (var j = 0; j < entry.catchQ.length; j = j + 1) {{
        try {{ entry.catchQ[j](resp); }} catch(e) {{}}
      }}
    }}
  }}
}}

function __handleWsEvent(handle, subType) {{
  var ws = __wsRegistry[handle];
  if (subType === 1) {{
    $bc_ws_event_data();
    if (ws) {{
      ws.readyState = 1;
      ws.protocol = $bc_ws_protocol(ws.__handle);
      var openEv = new Event("open", {{ bubbles: false, cancelable: false }});
      bridgeDispatchEvent(ws, openEv);
    }}
  }} else if (subType === 2) {{
    var msgData = $bc_ws_event_data();
    if (ws) {{
      var msgEv = new MessageEvent("message", {{ data: msgData, origin: ws.url }});
      bridgeDispatchEvent(ws, msgEv);
    }}
  }} else if (subType === 3) {{
    var closeCode = $bc_ws_event_code();
    var closeReason = $bc_ws_event_data();
    if (ws) {{
      ws.readyState = 3;
      var closeEv = new CloseEvent("close", {{ code: closeCode, reason: closeReason, wasClean: closeCode === 1000 }});
      bridgeDispatchEvent(ws, closeEv);
      delete __wsRegistry[handle];
    }}
  }} else if (subType === 4) {{
    var errMsg = $bc_ws_event_data();
    if (ws) {{
      var errEv = new Event("error", {{ bubbles: false, cancelable: false }});
      errEv.message = errMsg;
      bridgeDispatchEvent(ws, errEv);
    }}
  }} else {{
    $bc_ws_event_data();
  }}
}}

// Main event loop entry point — polls ring buffer and dispatches events
function __Tick() {{
  var evType = $bc_ev_poll();
  var rounds = 0;
  while (evType > 0 && rounds < 500) {{
    rounds = rounds + 1;
    if (__bridgeTickDebug && (__bridgeTickDebugCount < 200 || (__bridgeTickDebugCount - ((Math.floor(__bridgeTickDebugCount / 100)) * 100)) === 0)) {{
      __bridgeTickDebugCount = __bridgeTickDebugCount + 1;
      try {{ console.log("[tick]", "round=" + rounds, "evType=" + evType); }} catch(_eDbg) {{}}
    }}
    if (evType === 16) __dispatchMouseFromRing();
    else if (evType === 17) __dispatchKeyFromRing();
    else if (evType === 18) __dispatchFocusFromRing();
    else if (evType === 23) {{
      // TimerFired: [callbackId:i32][timestamp:f64]
      var timerId = $bc_ev_i32(0);
      __timerFire(timerId);
    }}
    else if (evType === 96) {{
      // FetchResponse: [fetchId:i32]
      var fetchId = $bc_ev_i32(0);
      __handleFetchReady(fetchId);
    }}
    else if (evType === 24) {{
      // CustomEvent: [eventId:i32][target:i32][curTarget:i32][eventName:string][detail:string]
      var custTargetH = $bc_ev_i32(4);
      var custName = $bc_ev_str(12);
      var proto = __bridgeNodeProto;
      if ($bridge_isElement(custTargetH)) {{
        proto = bridgeProtoForTag($bridge_getTagName(custTargetH));
      }}
      var custTarget = bridgeWrapNode(custTargetH, proto);
      if (custTarget) {{
        var custEv = new Event(custName, {{ bubbles: true, cancelable: true, isTrusted: true }});
        var custResult = bridgeDispatchEvent(custTarget, custEv);
        if (!custResult) $bc_ev_set_cancelled();
      }}
    }}
    else if (evType === 98) {{
      // WsEvent: [wsHandle:i32][subType:i32]
      var wsH = $bc_ev_i32(0);
      var wsSub = $bc_ev_i32(4);
      __handleWsEvent(wsH, wsSub);
    }}
    evType = $bc_ev_poll();
  }}
  if (__bridgeTickDebug && rounds > 0) {{
    try {{ console.log("[tick]", "drained=" + rounds, "next=" + evType); }} catch(_eDbg) {{}}
  }}
  // Also drain IDB and postMessage (these use internal JS queues, not the ring)
  __idbDrain();
  __postMessageDrain();
}}
//@@SECTION@@
// ---- Date constructor (overrides core prelude stub) ----
var __DateProto = {{}};
__DateProto.getTime = function() {{ return this.__ms; }};
__DateProto.valueOf = function() {{ return this.__ms; }};
__DateProto.getFullYear = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[0]); }};
__DateProto.getMonth = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[1]); }};
__DateProto.getDate = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[2]); }};
__DateProto.getHours = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[3]); }};
__DateProto.getMinutes = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[4]); }};
__DateProto.getSeconds = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[5]); }};
__DateProto.getMilliseconds = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[6]); }};
__DateProto.getDay = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[7]); }};
__DateProto.getTimezoneOffset = function() {{ var p = $bc_date_parts("" + this.__ms).split(","); return parseInt(p[8]); }};
__DateProto.getUTCFullYear = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[0]); }};
__DateProto.getUTCMonth = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[1]); }};
__DateProto.getUTCDate = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[2]); }};
__DateProto.getUTCHours = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[3]); }};
__DateProto.getUTCMinutes = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[4]); }};
__DateProto.getUTCSeconds = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[5]); }};
__DateProto.getUTCMilliseconds = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[6]); }};
__DateProto.getUTCDay = function() {{ var p = $bc_date_utc_parts("" + this.__ms).split(","); return parseInt(p[7]); }};
__DateProto.toISOString = function() {{ return $bc_date_to_iso("" + this.__ms); }};
__DateProto.toUTCString = function() {{ return $bc_date_to_utc_string("" + this.__ms); }};
__DateProto.toGMTString = __DateProto.toUTCString;
__DateProto.toString = function() {{ return $bc_date_to_string("" + this.__ms); }};
__DateProto.toDateString = function() {{ var s = this.toString(); return s.slice(0, 15); }};
__DateProto.toTimeString = function() {{ var s = this.toString(); return s.slice(16); }};
__DateProto.toJSON = function() {{ return this.toISOString(); }};
__DateProto.toLocaleDateString = function() {{ return this.getFullYear() + "/" + (this.getMonth() + 1) + "/" + this.getDate(); }};
__DateProto.toLocaleTimeString = function() {{ return this.getHours() + ":" + (this.getMinutes() < 10 ? "0" : "") + this.getMinutes() + ":" + (this.getSeconds() < 10 ? "0" : "") + this.getSeconds(); }};
__DateProto.toLocaleString = function() {{ return this.toLocaleDateString() + " " + this.toLocaleTimeString(); }};
__DateProto.setTime = function(ms) {{ this.__ms = +ms; return this.__ms; }};
__DateProto.setFullYear = function(y) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(y + "," + p[1] + "," + p[2] + "," + p[3] + "," + p[4] + "," + p[5] + "," + p[6]); return this.__ms; }};
__DateProto.setMonth = function(m) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + m + "," + p[2] + "," + p[3] + "," + p[4] + "," + p[5] + "," + p[6]); return this.__ms; }};
__DateProto.setDate = function(d) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + p[1] + "," + d + "," + p[3] + "," + p[4] + "," + p[5] + "," + p[6]); return this.__ms; }};
__DateProto.setHours = function(h) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + p[1] + "," + p[2] + "," + h + "," + p[4] + "," + p[5] + "," + p[6]); return this.__ms; }};
__DateProto.setMinutes = function(mi) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + p[1] + "," + p[2] + "," + p[3] + "," + mi + "," + p[5] + "," + p[6]); return this.__ms; }};
__DateProto.setSeconds = function(s) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + p[1] + "," + p[2] + "," + p[3] + "," + p[4] + "," + s + "," + p[6]); return this.__ms; }};
__DateProto.setMilliseconds = function(ms) {{ var p = $bc_date_parts("" + this.__ms).split(","); this.__ms = +$bc_date_make(p[0] + "," + p[1] + "," + p[2] + "," + p[3] + "," + p[4] + "," + p[5] + "," + ms); return this.__ms; }};
Date = function Date(a, b, c, d, e, f, g) {{
  var obj = {{ __proto__: __DateProto }};
  if (a === undefined) {{
    obj.__ms = $bc_date_now_ms();
  }} else if (typeof a === "string" && b === undefined) {{
    obj.__ms = +$bc_date_parse(a);
  }} else if (typeof a === "number" && b === undefined) {{
    obj.__ms = a;
  }} else {{
    var parts = "" + (+a);
    if (b !== undefined) parts = parts + "," + (+b); else parts = parts + ",0";
    if (c !== undefined) parts = parts + "," + (+c); else parts = parts + ",1";
    if (d !== undefined) parts = parts + "," + (+d); else parts = parts + ",0";
    if (e !== undefined) parts = parts + "," + (+e); else parts = parts + ",0";
    if (f !== undefined) parts = parts + "," + (+f); else parts = parts + ",0";
    if (g !== undefined) parts = parts + "," + (+g); else parts = parts + ",0";
    obj.__ms = +$bc_date_make(parts);
  }}
  return obj;
}};
Date.now = function() {{ return $bc_date_now_ms(); }};
Date.parse = function(s) {{ return +$bc_date_parse("" + s); }};
Date.UTC = function(y, m, d, h, mi, s, ms) {{
  var dt = Date(y, m !== undefined ? m : 0, d !== undefined ? d : 1, h !== undefined ? h : 0, mi !== undefined ? mi : 0, s !== undefined ? s : 0, ms !== undefined ? ms : 0);
  var offset = dt.getTimezoneOffset();
  return dt.getTime() + offset * 60000;
}};
window.Date = Date;

// Storage bridge accessor glue (generated by BridgeClass)
{storageGlue}

// Cookie bridge glue
{cookieGlue}

// IndexedDB bridge — simple builtins wrapped by JS prototypes
var __idbPending = [];
var __idbPendingLen = 0;

function __idbMakeRequest(result, isError) {{
  var req = {{}};
  req.readyState = "done";
  if (isError) {{
    req.result = undefined;
    req.error = result;
  }} else {{
    req.result = result;
    req.error = undefined;
  }}
  req.onsuccess = null;
  req.onerror = null;
  __idbPending[__idbPendingLen] = {{ req: req, ok: !isError }};
  __idbPendingLen = __idbPendingLen + 1;
  return req;
}}

function __idbDrain() {{
  while (__idbPendingLen > 0) {{
    var batch = __idbPending;
    var batchLen = __idbPendingLen;
    __idbPending = [];
    __idbPendingLen = 0;
    for (var i = 0; i < batchLen; i = i + 1) {{
      var entry = batch[i];
      var req = entry.req;
      if (entry.type === 99) {{
        // upgradeneeded + onsuccess
        if (typeof req.onupgradeneeded === "function") {{
          var ev = {{ type: "upgradeneeded", target: req, bubbles: false, cancelable: false, oldVersion: entry.ov, newVersion: entry.nv }};
          req.onupgradeneeded(ev);
        }}
        if (entry.txh) {{ $bc_idb_tx_commit(entry.txh); }}
        if (typeof req.onsuccess === "function") {{
          var ev2 = {{ type: "success", target: req, bubbles: false, cancelable: false }};
          req.onsuccess(ev2);
        }}
      }} else if (entry.ok && typeof req.onsuccess === "function") {{
        var ev3 = {{ type: "success", target: req, bubbles: false, cancelable: false }};
        req.onsuccess(ev3);
      }} else if (!entry.ok && typeof req.onerror === "function") {{
        var ev4 = {{ type: "error", target: req, bubbles: true, cancelable: true }};
        req.onerror(ev4);
      }}
    }}
  }}
}}

// IDBKeyRange (pure JS)
function IDBKeyRange(lower, upper, lowerOpen, upperOpen) {{
  this.lower = lower !== undefined ? lower : null;
  this.upper = upper !== undefined ? upper : null;
  this.lowerOpen = !!lowerOpen;
  this.upperOpen = !!upperOpen;
}}
IDBKeyRange.only = function(value) {{
  var r = new IDBKeyRange(value, value, false, false);
  r.__only = 1;
  r.__val = value;
  return r;
}};
IDBKeyRange.lowerBound = function(lower, open) {{
  var r = new IDBKeyRange(lower, null, !!open, false);
  r.__hasLower = 1;
  r.__lowerVal = lower;
  r.__lopen = open ? 1 : 0;
  return r;
}};
IDBKeyRange.upperBound = function(upper, open) {{
  var r = new IDBKeyRange(null, upper, false, !!open);
  r.__hasUpper = 1;
  r.__upperVal = upper;
  r.__uopen = open ? 1 : 0;
  return r;
}};
IDBKeyRange.bound = function(lower, upper, lowerOpen, upperOpen) {{
  var r = new IDBKeyRange(lower, upper, !!lowerOpen, !!upperOpen);
  r.__hasLower = 1;
  r.__hasUpper = 1;
  r.__lowerVal = lower;
  r.__upperVal = upper;
  r.__lopen = lowerOpen ? 1 : 0;
  r.__uopen = upperOpen ? 1 : 0;
  return r;
}};

// IDBObjectStore prototype — wraps simple builtins
var __IDBStoreProto = {{}};
__IDBStoreProto.put = function(val, key) {{
  var r = $bc_idb_put(this.__h, val, key);
  return __idbMakeRequest(r, r === null);
}};
__IDBStoreProto.add = function(val, key) {{
  var r = $bc_idb_add(this.__h, val, key);
  return __idbMakeRequest(r, r === null);
}};
__IDBStoreProto.get = function(key) {{
  var r = $bc_idb_get(this.__h, key);
  return __idbMakeRequest(r, false);
}};
__IDBStoreProto.delete = function(key) {{
  var r = $bc_idb_delete(this.__h, key);
  return __idbMakeRequest(r === null ? undefined : r, r === null);
}};
__IDBStoreProto.clear = function() {{
  var r = $bc_idb_clear(this.__h);
  return __idbMakeRequest(r === null ? undefined : r, r === null);
}};
__IDBStoreProto.count = function(q) {{
  var r = $bc_idb_count(this.__h, q);
  return __idbMakeRequest(r, r === null);
}};
__IDBStoreProto.getAll = function(q, c) {{
  var r = $bc_idb_getAll(this.__h, q, c);
  return __idbMakeRequest(r, r === null);
}};
__IDBStoreProto.getAllKeys = function(q, c) {{
  var r = $bc_idb_getAllKeys(this.__h, q, c);
  return __idbMakeRequest(r, r === null);
}};
__IDBStoreProto.openCursor = function(q, d) {{
  var ch = $bc_idb_openCursor(this.__h, q, d);
  if (ch === null) return __idbMakeRequest(null, false);
  var cursor = {{}};
  cursor.key = ch.key;
  cursor.primaryKey = ch.primaryKey;
  cursor.value = ch.value;
  cursor.__h = ch.__h;
  cursor.continue = function() {{
    var next = $bc_idb_cursor_continue(this.__h);
    if (next) {{
      this.key = next.key;
      this.primaryKey = next.primaryKey;
      this.value = next.value;
    }} else {{
      this.key = null;
      this.primaryKey = null;
      this.value = null;
    }}
  }};
  return __idbMakeRequest(cursor, false);
}};
__IDBStoreProto.createIndex = function(n, kp, opts) {{
  $bc_idb_create_index(this.__h, n, kp);
}};

// IDBTransaction prototype
var __IDBTxProto = {{}};
__IDBTxProto.objectStore = function(name) {{
  var sh = $bc_idb_store(this.__h, name);
  if (sh === null) return null;
  var s = {{ __h: sh, name: name }};
  $bc_idb_set_proto(s, __IDBStoreProto);
  return s;
}};
__IDBTxProto.abort = function() {{
  $bc_idb_tx_abort(this.__h);
}};
__IDBTxProto.commit = function() {{
  $bc_idb_tx_commit(this.__h);
}};

// IDBDatabase prototype
var __IDBDbProto = {{}};
__IDBDbProto.transaction = function(stores, mode) {{
  var th = $bc_idb_tx(this.__h, stores, mode);
  if (th === null) return null;
  var tx = {{ __h: th, mode: mode || "readonly" }};
  $bc_idb_set_proto(tx, __IDBTxProto);
  return tx;
}};
__IDBDbProto.createObjectStore = function(name, opts) {{
  var sh = $bc_idb_create_store(this.__h, name, opts || {{}});
  if (sh === null) return null;
  var s = {{ __h: sh, name: name }};
  if (opts && opts.keyPath !== undefined) s.keyPath = opts.keyPath;
  if (opts && opts.autoIncrement) s.autoIncrement = true;
  $bc_idb_set_proto(s, __IDBStoreProto);
  return s;
}};
__IDBDbProto.deleteObjectStore = function(name) {{
  $bc_idb_delete_store(this.__h, name);
}};
__IDBDbProto.close = function() {{
  $bc_idb_db_close(this.__h);
}};

// indexedDB.open — handles onupgradeneeded + onsuccess
var indexedDB = {{}};
indexedDB.open = function(name, version) {{
  if (version === undefined) version = 1;
  var rawDb = $bc_idb_open(name, version);
  if (!rawDb) return __idbMakeRequest(null, true);

  var req = {{}};
  req.result = null;
  req.readyState = "pending";
  req.onsuccess = null;
  req.onerror = null;
  req.onupgradeneeded = null;

  var db = {{ __h: rawDb.__h }};
  $bc_idb_set_proto(db, __IDBDbProto);
  req.result = db;
  req.readyState = "done";

  if (rawDb.__new) {{
    __idbPending[__idbPendingLen] = {{ req: req, type: 99, ov: rawDb.__ov || 0, nv: rawDb.__nv || 1, txh: rawDb.__txh }};
    __idbPendingLen = __idbPendingLen + 1;
  }} else {{
    __idbPending[__idbPendingLen] = {{ req: req, ok: true }};
    __idbPendingLen = __idbPendingLen + 1;
  }}

  return req;
}};

indexedDB.deleteDatabase = function(name) {{
  return __idbMakeRequest(undefined, false);
}};

if (typeof window !== "undefined") {{
  window.indexedDB = indexedDB;
  window.IDBKeyRange = IDBKeyRange;
}}

// ---- postMessage / MessageEvent ----
function MessageEvent(type, init) {{
  this.type = type;
  this.data = init && init.data !== undefined ? init.data : null;
  this.origin = init && init.origin !== undefined ? init.origin : "";
  this.source = init && init.source !== undefined ? init.source : null;
  this.lastEventId = "";
  this.ports = [];
  this.bubbles = false;
  this.cancelable = false;
  this.defaultPrevented = false;
  this.timeStamp = 0;
}}
MessageEvent.prototype.preventDefault = function() {{ this.defaultPrevented = true; }};
MessageEvent.prototype.stopPropagation = function() {{}};
MessageEvent.prototype.stopImmediatePropagation = function() {{}};

var __pmPending = [];
var __pmPendingLen = 0;

window.postMessage = function(message, targetOrigin) {{
  var ev = new MessageEvent("message", {{
    data: message,
    origin: window.location ? window.location.origin : "",
    source: window
  }});
  __pmPending[__pmPendingLen] = ev;
  __pmPendingLen = __pmPendingLen + 1;
}};

function __postMessageDrain() {{
  while (__pmPendingLen > 0) {{
    var batch = __pmPending;
    var batchLen = __pmPendingLen;
    __pmPending = [];
    __pmPendingLen = 0;
    for (var i = 0; i < batchLen; i = i + 1) {{
      bridgeDispatchEvent(window, batch[i]);
    }}
  }}
}}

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
var __wsRegistry = {{}};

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
  var protocolStr = "";
  if (typeof protocols === "string") protocolStr = protocols;
  else if (protocols && typeof protocols.length === "number") {{
    for (var pi = 0; pi < protocols.length; pi = pi + 1) {{
      if (pi > 0) protocolStr = protocolStr + ",";
      protocolStr = protocolStr + protocols[pi];
    }}
  }}
  this.__handle = $bc_ws_open(url, protocolStr);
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
  this.__listeners = {{}};
  __wsRegistry[this.__handle] = this;
  this.addEventListener = bridgeBindAddEventListener(this);
  this.removeEventListener = bridgeBindRemoveEventListener(this);
  this.dispatchEvent = bridgeBindDispatchEvent(this);
}}
WebSocket.prototype.CONNECTING = 0;
WebSocket.prototype.OPEN = 1;
WebSocket.prototype.CLOSING = 2;
WebSocket.prototype.CLOSED = 3;
WebSocket.prototype.send = function(data) {{
  if (this.readyState !== 1) return;
  $bc_ws_send(this.__handle, "" + data);
}};
WebSocket.prototype.close = function(code, reason) {{
  if (this.readyState === 2 || this.readyState === 3) return;
  this.readyState = 2;
  $bc_ws_close(this.__handle, code !== undefined ? code : 1000);
}};
window.WebSocket = WebSocket;


// =================================================================
// FormData API
// =================================================================
function FormData(form) {{
    this._entries = [];
    if (form && form.elements) {{
        var elements = form.elements;
        for (var i = 0; i < elements.length; i++) {{
            var el = elements[i];
            var name = el.name;
            if (!name) continue;
            var tag = el.tagName ? el.tagName.toLowerCase() : "";
            var type = (el.type || "").toLowerCase();
            if (tag === "input" && (type === "checkbox" || type === "radio")) {{
                if (el.checked) this._entries.push([name, el.value || "on"]);
            }} else if (tag === "select") {{
                this._entries.push([name, el.value]);
            }} else {{
                this._entries.push([name, el.value || ""]);
            }}
        }}
    }}
}}
FormData.prototype.append = function(name, value) {{ this._entries.push(["" + name, "" + value]); }};
FormData.prototype.delete = function(name) {{ var n = "" + name; this._entries = this._entries.filter(function(e) {{ return e[0] !== n; }}); }};
FormData.prototype.get = function(name) {{ var n = "" + name; for (var i = 0; i < this._entries.length; i++) if (this._entries[i][0] === n) return this._entries[i][1]; return null; }};
FormData.prototype.getAll = function(name) {{ var n = "" + name; return this._entries.filter(function(e) {{ return e[0] === n; }}).map(function(e) {{ return e[1]; }}); }};
FormData.prototype.has = function(name) {{ var n = "" + name; for (var i = 0; i < this._entries.length; i++) if (this._entries[i][0] === n) return true; return false; }};
FormData.prototype.set = function(name, value) {{ this.delete(name); this.append(name, value); }};
FormData.prototype.entries = function() {{ return this._entries.slice(); }};
FormData.prototype.keys = function() {{ return this._entries.map(function(e) {{ return e[0]; }}); }};
FormData.prototype.values = function() {{ return this._entries.map(function(e) {{ return e[1]; }}); }};
FormData.prototype.forEach = function(cb) {{ for (var i = 0; i < this._entries.length; i++) cb(this._entries[i][1], this._entries[i][0], this); }};
FormData.prototype.toString = function() {{
    return this._entries.map(function(e) {{ return encodeURIComponent(e[0]) + "=" + encodeURIComponent(e[1]); }}).join("&");
}};
window.FormData = FormData;

// =================================================================
// Blob / File / FileReader / URL.createObjectURL
// =================================================================
function Blob(parts, options) {{
    this._data = "";
    if (parts) {{
        for (var i = 0; i < parts.length; i++) {{
            var p = parts[i];
            if (typeof p === "string") this._data = this._data + p;
            else if (p && p._data !== undefined) this._data = this._data + p._data;
            else this._data = this._data + ("" + p);
        }}
    }}
    this.size = this._data.length;
    this.type = (options && options.type) ? options.type : "";
}}
Blob.prototype.text = function() {{
    return Promise.resolve(this._data);
}};
Blob.prototype.arrayBuffer = function() {{
    var d = this._data;
    var arr = new Uint8Array(d.length);
    for (var i = 0; i < d.length; i++) arr[i] = d.charCodeAt(i) & 255;
    return Promise.resolve(arr.buffer || arr);
}};
Blob.prototype.slice = function(start, end, type) {{
    var s = this._data.substring(start || 0, end || this._data.length);
    return new Blob([s], {{ type: type || this.type }});
}};

function File(parts, name, options) {{
    Blob.call(this, parts, options);
    this.name = name || "";
    this.lastModified = Date.now();
}}
File.prototype = Object.create(Blob.prototype);
File.prototype.constructor = File;

// URL.createObjectURL / revokeObjectURL
var __blobUrls = {{}};
var __nextBlobId = 1;
if (typeof URL === "undefined") var URL = {{}};
URL.createObjectURL = function(blob) {{
    var id = __nextBlobId; __nextBlobId = __nextBlobId + 1;
    var url = "blob:null/" + id;
    __blobUrls[url] = blob;
    return url;
}};
URL.revokeObjectURL = function(url) {{ delete __blobUrls[url]; }};
window.URL = URL;

// MediaSource + SourceBuffer (MSE)
function MediaSource() {{
  this.readyState = "closed";
  this.duration = NaN;
  this._sourceBuffers = [];
  this._activeSourceBuffers = [];
  this._mseId = 0;
  this._videoEl = null;
  this._isMSE = true;
  this._onsourceopen = null;
  this._onsourceended = null;
  var self = this;
  this.addEventListener = function(type, fn) {{
    if (type === "sourceopen") self._onsourceopen = fn;
    else if (type === "sourceended") self._onsourceended = fn;
  }};
  this.removeEventListener = function() {{}};
  this.dispatchEvent = function(ev) {{
    if (ev && ev.type === "sourceopen" && self._onsourceopen) self._onsourceopen(ev);
    else if (ev && ev.type === "sourceended" && self._onsourceended) self._onsourceended(ev);
  }};
}}
MediaSource.isTypeSupported = function(mimeType) {{
  if (!mimeType) return false;
  var m = mimeType.toLowerCase();
  return m.indexOf("video/mp4") >= 0 || m.indexOf("video/webm") >= 0
      || m.indexOf("video/mp2t") >= 0 || m.indexOf("audio/") >= 0;
}};
Object.defineProperty(MediaSource.prototype, "sourceBuffers", {{
  get: function() {{ return this._sourceBuffers; }}
}});
Object.defineProperty(MediaSource.prototype, "activeSourceBuffers", {{
  get: function() {{ return this._activeSourceBuffers; }}
}});
MediaSource.prototype.addSourceBuffer = function(mimeType) {{
  var sb = new __SourceBuffer(this);
  this._sourceBuffers.push(sb);
  this._activeSourceBuffers.push(sb);
  return sb;
}};
MediaSource.prototype.removeSourceBuffer = function(sb) {{
  for (var i = 0; i < this._sourceBuffers.length; i++) {{
    if (this._sourceBuffers[i] === sb) {{ this._sourceBuffers.splice(i, 1); break; }}
  }}
}};
MediaSource.prototype.loadUrl = function(url) {{
  $bc_mse_load_url(this._mseId, url);
}};
MediaSource.prototype.endOfStream = function(error) {{
  if (this._mseId > 0) $bc_mse_end(this._mseId);
  this.readyState = "ended";
  this.dispatchEvent(new Event("sourceended"));
}};
window.MediaSource = MediaSource;

function __SourceBuffer(ms) {{
  this._ms = ms;
  this.updating = false;
  this.buffered = {{ length: 0, start: function() {{ return 0; }}, end: function() {{ return 0; }} }};
  this.timestampOffset = 0;
  this.appendWindowStart = 0;
  this.appendWindowEnd = Infinity;
  this.mode = "segments";
  this.addEventListener = bridgeBindAddEventListener(this);
  this.removeEventListener = bridgeBindRemoveEventListener(this);
  this.dispatchEvent = bridgeBindDispatchEvent(this);
}}
__SourceBuffer.prototype.appendBuffer = function(data) {{
  if (this.updating) return;
  this.updating = true;
  var d;
  if (data && data._data) d = data._data;
  else if (data && data.length !== undefined) d = data;
  else {{ this.updating = false; return; }}
  $bc_mse_begin(this._ms._mseId);
  for (var i = 0; i < d.length; i = i + 1) $bc_mse_push((d[i] || 0) & 255);
  $bc_mse_flush();
  var self = this;
  setTimeout(function() {{
    self.updating = false;
    self.dispatchEvent(new Event("updateend"));
  }}, 0);
}};
__SourceBuffer.prototype.remove = function(start, end) {{ }};
__SourceBuffer.prototype.abort = function() {{ this.updating = false; }};
window.SourceBuffer = __SourceBuffer;

// FileReader
function FileReader() {{
    this.readyState = 0;
    this.result = null;
    this.error = null;
    this.onload = null;
    this.onerror = null;
    this.onloadend = null;
}}
FileReader.EMPTY = 0; FileReader.LOADING = 1; FileReader.DONE = 2;
FileReader.prototype.readAsText = function(blob) {{
    var self = this;
    self.readyState = 1;
    setTimeout(function() {{
        self.result = blob._data || "";
        self.readyState = 2;
        if (self.onload) self.onload({{ target: self }});
        if (self.onloadend) self.onloadend({{ target: self }});
    }}, 0);
}};
FileReader.prototype.readAsDataURL = function(blob) {{
    var self = this;
    self.readyState = 1;
    setTimeout(function() {{
        self.result = "data:" + (blob.type || "application/octet-stream") + ";base64," + btoa(blob._data || "");
        self.readyState = 2;
        if (self.onload) self.onload({{ target: self }});
        if (self.onloadend) self.onloadend({{ target: self }});
    }}, 0);
}};
FileReader.prototype.readAsArrayBuffer = function(blob) {{
    var self = this;
    self.readyState = 1;
    setTimeout(function() {{
        var d = blob._data || "";
        var arr = new Uint8Array(d.length);
        for (var i = 0; i < d.length; i++) arr[i] = d.charCodeAt(i) & 255;
        self.result = arr;
        self.readyState = 2;
        if (self.onload) self.onload({{ target: self }});
        if (self.onloadend) self.onloadend({{ target: self }});
    }}, 0);
}};
FileReader.prototype.abort = function() {{ this.readyState = 2; }};
window.Blob = Blob;
window.File = File;
window.FileReader = FileReader;

// Dynamic import: wraps $dynamic_import builtin in a Promise for await support
var __dynamicImport = function(specifier) {{
    var ns = $dynamic_import(specifier);
    return Promise.resolve(ns);
}};

// Drain any pending IDB/postMessage work from prelude setup
try {{ __Tick(); }} catch (_eTick) {{}}

"""
            // Make handle table available for builtins (e.g. $bc_computed_style)
            currentHandleTable <- Some handles
            let preResetProbe =
                Js.Program.runPageScript """
try {
  "to=" + (typeof Object) +
  " tgo=" + (typeof globalThis !== "undefined" ? typeof globalThis.Object : "no-global");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
            let preResetProbeDesc =
                if preResetProbe.IsUndefined then "undefined"
                elif preResetProbe.IsString then Js.Runtime.NetRuntime.valueToString preResetProbe
                else sprintf "bits=0x%X" (uint64 preResetProbe.Bits)
            let preResetStoreObject =
                match Js.Runtime.NetRuntime.tryGetGlobal "Object" with
                | Some bits ->
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                    if v.IsFunction then "function" elif v.IsUndefined then "undefined" else sprintf "bits=0x%X" (uint64 bits)
                | None -> "<none>"
            eprintfn "[browser-pre-reset-probe] %s store.Object=%s" preResetProbeDesc preResetStoreObject
            let preResetExactProbe =
                Js.Program.runPageScript """
try {
  "to=" + (typeof Object) +
  " two=" + ((typeof window !== "undefined" && window) ? typeof window.Object : "no-window") +
  " tgo=" + (typeof globalThis !== "undefined" ? typeof globalThis.Object : "no-global") +
  " tdocp=" + (typeof __bridgeDocumentProto);
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
            let preResetExactProbeDesc =
                if preResetExactProbe.IsUndefined then "undefined"
                elif preResetExactProbe.IsString then Js.Runtime.NetRuntime.valueToString preResetExactProbe
                else sprintf "bits=0x%X" (uint64 preResetExactProbe.Bits)
            eprintfn "[browser-pre-reset-exact-probe] %s" preResetExactProbeDesc
            // Reset JS heap and shape table to post-prelude state.
            // This prevents shape table OOM from accumulating 900+ shapes per navigation.
            Js.Program.resetForNavigation()
            let postResetProbe =
                Js.Program.runPageScript """
try {
  "to=" + (typeof Object) +
  " tgo=" + (typeof globalThis !== "undefined" ? typeof globalThis.Object : "no-global");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
            let postResetProbeDesc =
                if postResetProbe.IsUndefined then "undefined"
                elif postResetProbe.IsString then Js.Runtime.NetRuntime.valueToString postResetProbe
                else sprintf "bits=0x%X" (uint64 postResetProbe.Bits)
            let postResetStoreObject =
                match Js.Runtime.NetRuntime.tryGetGlobal "Object" with
                | Some bits ->
                    let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                    if v.IsFunction then "function" elif v.IsUndefined then "undefined" else sprintf "bits=0x%X" (uint64 bits)
                | None -> "<none>"
            eprintfn "[browser-post-reset-probe] %s store.Object=%s" postResetProbeDesc postResetStoreObject
            // Drain stale ring events from previous page
            Browser.SharedMemory.drainBrowserToJs region
            let bridgePreludeSections =
                if System.Environment.GetEnvironmentVariable("NO_SECTION") <> null then
                    [bridgePrelude.Replace("//@@SECTION@@\n", "")]
                else
                    bridgePrelude.Split([|"//@@SECTION@@\n"|], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.toList
            Js.Program.runBridgePrelude bridgePreludeSections |> ignore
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
  " tbpt=" + (typeof globalThis !== "undefined" ? typeof globalThis.bridgeProtoForTag : "no-global") +
  " tbwn=" + (typeof globalThis !== "undefined" ? typeof globalThis.bridgeWrapNode : "no-global") +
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
            Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
            let ytScriptAllowList =
                match System.Environment.GetEnvironmentVariable("YT_SCRIPT_ALLOW") with
                | null
                | "" -> None
                | raw ->
                    raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.choose (fun s ->
                        match Int32.TryParse(s.Trim()) with
                        | true, n -> Some n
                        | _ -> None)
                    |> Set.ofArray
                    |> Some
            for i, (script, isModule, sourceUrl) in scripts |> List.indexed do
                try
                    Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
                    let isYoutubeWatch = sourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ"
                    let isYoutubeAsset = sourceUrl.Contains("youtube.com")
                    let isWebcomponentsProbe = sourceUrl.StartsWith("file://") && sourceUrl.Contains("test_youtube_webcomponents.html")
                    let skipForAllowList =
                        match ytScriptAllowList with
                        | Some allowed when isYoutubeAsset -> not (Set.contains i allowed)
                        | _ -> false
                    if skipForAllowList then
                        eprintfn "[run-script#%d] skipped by YT_SCRIPT_ALLOW" i
                    else
                    if debugBrowser && ((isYoutubeWatch && Set.contains i (set [11; 12; 13; 17; 23; 24; 26; 27]))
                       || ((isYoutubeWatch || isWebcomponentsProbe) && Set.contains i (set [7; 8]))
                       || (isWebcomponentsProbe && Set.contains i (set [0; 1; 2]))) then
                        let describe bits =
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
                        let gtYtcsi = Js.Runtime.NetRuntime.getGlobalProperty "ytcsi"
                        let gtWindow = Js.Runtime.NetRuntime.getGlobalProperty "window"
                        let gtDocument = Js.Runtime.NetRuntime.getGlobalProperty "document"
                        let gtSlot = Js.Runtime.Context.readCtx32 (int Js.Runtime.Context.ContextOffsets.GlobalThis)
                        let gtShapeDesc =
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
                                let shapeInfo =
                                    match Js.Object.JsObject.lookupSlotNative gtPtr "window" with
                                    | Some slot -> sprintf "hdr=0x%08X tag=%d shape=0x%X propCount=%d shapeCount=%d windowSlot=%d" header headerTag shapeId propCount shapeCount slot
                                    | None -> sprintf "hdr=0x%08X tag=%d shape=0x%X propCount=%d shapeCount=%d windowSlot=<none>" header headerTag shapeId propCount shapeCount
                                shapeInfo
                            else "shape=<no-global>"
                        let winYtcsi =
                            let w = Js.Value.Tagged.JsValue.FromBits(int32 gtWindow)
                            if w.IsObject then
                                let objPtr = w.ToPointer()
                                int64 (Js.Object.JsObject.getProperty objPtr "ytcsi").Bits
                            else int64 Js.Value.Tagged.Tag.Undefined
                        let docQuerySelector =
                            let d = Js.Value.Tagged.JsValue.FromBits(int32 gtDocument)
                            if d.IsObject then
                                let objPtr = d.ToPointer()
                                int64 (Js.Object.JsObject.getProperty objPtr "querySelector").Bits
                            else int64 Js.Value.Tagged.Tag.Undefined
                        eprintfn "[pre-script#%d] globalThisSlot=0x%X %s global.ytcsi=%s window=%s window.ytcsi=%s document=%s document.querySelector=%s" i gtSlot gtShapeDesc (describe gtYtcsi) (describe gtWindow) (describe winYtcsi) (describe gtDocument) (describe docQuerySelector)
                        let probe =
                            if (isYoutubeWatch && (i = 7 || i = 8)) || (isWebcomponentsProbe && Set.contains i (set [0; 1; 2])) then
                                """
try {
  var g = (function(a){
    var xs = [typeof globalThis === "object" && globalThis, a, typeof window === "object" && window, typeof self === "object" && self, typeof global === "object" && global];
    for (var j = 0; j < xs.length; ++j) {
      var c = xs[j];
      if (c && c.Math === Math) return c;
    }
    return null;
  })(this);
  __yt_probe =
    "tO=" + (typeof Object) +
    " twO=" + (typeof window !== "undefined" ? typeof window.Object : "no-window") +
    " tgO=" + (typeof globalThis !== "undefined" ? typeof globalThis.Object : "no-global") +
    " td=" + (typeof document) +
    " twD=" + (typeof window !== "undefined" ? typeof window.Document : "no-window") +
    " tE=" + (typeof window !== "undefined" ? typeof window.Event : "no-window") +
    " tCE=" + (typeof window !== "undefined" ? typeof window.CustomEvent : "no-window") +
    " tME=" + (typeof window !== "undefined" ? typeof window.MouseEvent : "no-window") +
    " tCD=" + (typeof window !== "undefined" ? typeof window.CharacterData : "no-window") +
    " tEl=" + (typeof window !== "undefined" ? typeof window.Element : "no-window") +
    " tHT=" + (typeof window !== "undefined" ? typeof window.HTMLElement : "no-window") +
    " tSVG=" + (typeof window !== "undefined" ? typeof window.SVGElement : "no-window") +
    " tDF=" + (typeof window !== "undefined" ? typeof window.DocumentFragment : "no-window") +
    " tTpl=" + (typeof window !== "undefined" ? typeof window.HTMLTemplateElement : "no-window") +
    " tWin=" + (typeof window !== "undefined" ? typeof window.Window : "no-window") +
    " tSR=" + (typeof window !== "undefined" ? typeof window.ShadowRoot : "no-window") +
    " tCER=" + (typeof window !== "undefined" ? typeof window.CustomElementRegistry : "no-window") +
    " tHUE=" + (typeof window !== "undefined" ? typeof window.HTMLUnknownElement : "no-window") +
    " pE=" + (typeof window !== "undefined" && window.Event ? typeof window.Event.prototype : "no-proto") +
    " pME=" + (typeof window !== "undefined" && window.MouseEvent ? typeof window.MouseEvent.prototype : "no-proto") +
    " pCD=" + (typeof window !== "undefined" && window.CharacterData ? typeof window.CharacterData.prototype : "no-proto") +
    " pEl=" + (typeof window !== "undefined" && window.Element ? typeof window.Element.prototype : "no-proto") +
    " pDF=" + (typeof window !== "undefined" && window.DocumentFragment ? typeof window.DocumentFragment.prototype : "no-proto") +
    " gWin=" + (typeof Window) +
    " gSR=" + (typeof ShadowRoot) +
    " gCER=" + (typeof CustomElementRegistry) +
    " gHUE=" + (typeof HTMLUnknownElement) +
    " g=" + (g === window ? "window" : g === globalThis ? "globalThis" : g === self ? "self" : g === global ? "global" : (g ? "other" : "null")) +
    " gO=" + (g ? typeof g.Object : "no-g");
} catch (e) {
  __yt_probe = "ERR:" + (e && e.message ? e.message : e);
}
"""
                            else
                                """
try {
  __yt_probe =
    "tw=" + (typeof window) +
    " tyd=" + (typeof window !== "undefined" ? typeof window.ytcsi : "no-window") +
    " td=" + (typeof document) +
    " tq=" + (typeof document !== "undefined" ? typeof document.querySelector : "no-document") +
    " tp=" + (typeof window !== "undefined" ? typeof window.ytplayer : "no-window");
} catch (e) {
  __yt_probe = "ERR:" + (e && e.message ? e.message : e);
}
"""
                        Js.Program.runPageScript probe |> ignore
                        let probeVal = Js.Runtime.NetRuntime.getGlobalProperty "__yt_probe"
                        let probeDesc =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 probeVal)
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else describe probeVal
                        eprintfn "[pre-script#%d] js-probe=%s" i probeDesc
                    if not isModule && not (String.IsNullOrEmpty sourceUrl) && sourceUrl.Contains("/scheduler.vflset/scheduler.js") then
                        let schedulerBuiltinProbeVal =
                            Js.Program.runWithBuiltinAccess """
try {
  var __sp_obj = {a:1,b:2,c:3};
  "keys=" + Object.keys(__sp_obj).length +
  " raw=" + $obj_keys_enum(__sp_obj).length +
  " hop=" + __sp_obj.hasOwnProperty("a");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                        let schedulerBuiltinProbeDesc =
                            if schedulerBuiltinProbeVal.IsUndefined then "undefined"
                            elif schedulerBuiltinProbeVal.IsString then Js.Runtime.NetRuntime.valueToString schedulerBuiltinProbeVal
                            else sprintf "bits=0x%X" (uint64 schedulerBuiltinProbeVal.Bits)
                        eprintfn "[sched-builtin-probe] %s" schedulerBuiltinProbeDesc
                        let schedulerProbe = """
try {
  var __sp_obj = {a:1,b:2,c:3};
  var __sp_keys = Object.keys(__sp_obj);
  var __sp_vals = Object.values({a:1,b:2,c:3});
  var __sp_max = Math.max.apply(Math, __sp_vals);
  __sched_probe_result =
    "keys=" + (__sp_keys && __sp_keys.length) +
    " k0=" + __sp_keys[0] +
    " hop=" + __sp_obj.hasOwnProperty("a") +
    "vals=" + (__sp_vals && __sp_vals.length) +
    " v0=" + __sp_vals[0] +
    " v1=" + __sp_vals[1] +
    " v2=" + __sp_vals[2] +
    " max=" + __sp_max +
    " tov=" + (typeof Object.values) +
    " tav=" + (typeof Array.prototype.values) +
    " tap=" + (typeof Function.prototype.apply) +
    " tcl=" + (typeof Function.prototype.call);
} catch (e) {
  __sched_probe_result = "ERR:" + (e && e.message ? e.message : e);
}
"""
                        Js.Program.runPageScript schedulerProbe |> ignore
                        let schedProbeVal = Js.Runtime.NetRuntime.getGlobalProperty "__sched_probe_result"
                        let schedProbeDesc =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 schedProbeVal)
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 schedProbeVal)
                        eprintfn "[sched-probe] %s" schedProbeDesc
                    let scriptToRun =
                        if not isModule && not (String.IsNullOrEmpty sourceUrl) && sourceUrl.Contains("/scheduler.vflset/scheduler.js") then
                            script
                                .Replace("function v(a){", "function v(a){ globalThis.__schedV=(globalThis.__schedV||0)+1; if((globalThis.__schedV&1023)===0) console.log('[sched] v#'+globalThis.__schedV+' '+a);")
                                .Replace("function w(a,b){", "function w(a,b){ globalThis.__schedW=(globalThis.__schedW||0)+1; if((globalThis.__schedW&255)===0) console.log('[sched] w#'+globalThis.__schedW+' '+a);")
                                .Replace("var ca=ba(this);", "var ca=ba(this); console.log('[sched] phase ca');")
                                .Replace("var t=this||self;", "var t=this||self; console.log('[sched] phase t');")
                                .Replace("var x=Math.max", "console.log('[sched] phase max'); var x=Math.max")
                                .Replace("g=L.prototype;", "console.log('[sched] phase proto'); g=L.prototype;")
                                .Replace(";v(\"yt.scheduler.initialized\")||(", ";console.log('[sched] phase init-check');v(\"yt.scheduler.initialized\")||(")
                        else
                            script
                    let result =
                        let sourceKind =
                            if isModule then "module" else "script"
                        let sourceSummary =
                            if String.IsNullOrEmpty sourceUrl then "<inline>"
                            else sourceUrl
                        eprintfn "[run-script#%d] start kind=%s url=%s len=%d" i sourceKind sourceSummary scriptToRun.Length
                        if isModule then
                            let modules = Js.Compile.ModuleLoader.resolveModulesFromUrl sourceUrl script moduleFetcher
                            Js.Program.runModuleGraph modules
                        else
                            Js.Program.runPageScript scriptToRun
                    eprintfn "[run-script#%d] done" i
                    if debugBrowser && sourceUrl = "https://www.youtube.com" then
                        let ytStateProbe = """
try {
  "yt=" + (typeof yt) +
  " ytcfg=" + (typeof ytcfg) +
  " ytInitialData=" + (typeof ytInitialData) +
  " ytcsi=" + (typeof ytcsi) +
  " ytcfg.set=" + (typeof ytcfg !== "undefined" ? typeof ytcfg.set : "no-ytcfg") +
  " ytcsi.tick=" + (typeof ytcsi !== "undefined" ? typeof ytcsi.tick : "no-ytcsi") +
  " ytcsi.infoGel=" + (typeof ytcsi !== "undefined" ? typeof ytcsi.infoGel : "no-ytcsi") +
  " customElements=" + (typeof customElements) +
  " document=" + (typeof document) +
  " window.document=" + (typeof window !== "undefined" ? typeof window.document : "no-window") +
  " globalThis.document=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                        let ytStateVal = Js.Program.runPageScript ytStateProbe
                        let ytStateDesc =
                            let v = ytStateVal
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 v.Bits)
                        eprintfn "[post-script#%d] yt-state %s" i ytStateDesc
                        if i = 41 || i = 42 || i = 43 then
                            let ytCallProbe = """
try {
  var a = (typeof window !== "undefined") ? window.ytcsi : undefined;
  var b = (typeof window !== "undefined") ? window.ytcsi : undefined;
  var tickResult;
  try {
    if (typeof window !== "undefined" && window.ytcsi) {
      window.ytcsi.tick('gcc', null, '');
      tickResult = "ok";
    } else {
      tickResult = "skip";
    }
  } catch (e) {
    tickResult = "ERR:" + (e && e.message ? e.message : e);
  }
  var setResult;
  try {
    if (typeof ytcfg !== "undefined" && ytcfg && typeof ytcfg.set === "function") {
      ytcfg.set({"CSI_SERVICE_NAME": 'youtube', "TIMING_INFO": {"GetHome_rid": 'probe'}});
      setResult = "ok";
    } else {
      setResult = "skip";
    }
  } catch (e) {
    setResult = "ERR:" + (e && e.message ? e.message : e);
  }
  var gelResult;
  try {
    if (typeof window !== "undefined" && window.ytcsi && typeof window.ytcsi.infoGel === "function") {
      window.ytcsi.infoGel({serverTimeMs: 166.0}, '');
      gelResult = "ok";
    } else {
      gelResult = "skip";
    }
  } catch (e) {
    gelResult = "ERR:" + (e && e.message ? e.message : e);
  }
  var innerDesc;
  try {
    var gtFn = (typeof window !== "undefined" && window.ytcsi) ? window.ytcsi.gt : undefined;
    var gtObj = (typeof gtFn === "function") ? gtFn.call(window.ytcsi, '') : undefined;
    var gel = gtObj ? gtObj.gel : undefined;
    var infos = gel ? gel.preLoggedGelInfos : undefined;
    innerDesc =
      "ytcsi.gt=" + (typeof gtFn) +
      " gtObj=" + (typeof gtObj) +
      " gel=" + (typeof gel) +
      " infos=" + (typeof infos) +
      " infos.push=" + (infos ? typeof infos.push : "no-infos") +
      " arr.push=" + (typeof [].push) +
      " Array.prototype.push=" + (typeof Array.prototype.push);
  } catch (e) {
    innerDesc = "ERR:" + (e && e.message ? e.message : e);
  }
  var arrPushResult;
  try {
    var arr = [];
    arr.push(1);
    arrPushResult = "ok:" + arr.length;
  } catch (e) {
    arrPushResult = "ERR:" + (e && e.message ? e.message : e);
  }
  "a=" + (typeof a) +
  " b=" + (typeof b) +
  " a.tick=" + (a ? typeof a.tick : "no-a") +
  " b.tick=" + (b ? typeof b.tick : "no-b") +
  " tickCall=" + tickResult +
  " ytcfg.set.call=" + setResult +
  " infoGel.call=" + gelResult +
  " inner=" + innerDesc +
  " arrPushCall=" + arrPushResult +
  " arrCtorType=" + (typeof Array) +
  " arrPushType=" + (function(){ try { return typeof [].push; } catch (e) { return "ERR:" + (e && e.message ? e.message : e); } })() +
  " arrProtoPushType=" + (typeof Array !== "undefined" && Array && Array.prototype ? typeof Array.prototype.push : "no-Array");
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                            let ytCallVal = Js.Program.runPageScript ytCallProbe
                            let ytCallDesc =
                                let v = ytCallVal
                                if v.IsUndefined then "undefined"
                                elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                                else sprintf "bits=0x%X" (uint64 v.Bits)
                            eprintfn "[post-script#%d] yt-call-probe %s" i ytCallDesc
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
                    if debugBrowser && sourceUrl.StartsWith("file://") && i = 1 then
                        let describeLiteralBits (bits: int64) =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 bits)
                        let stageBits = Js.Runtime.NetRuntime.getGlobalProperty "__bridgeCreateStage"
                        let stageDesc =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 stageBits)
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 stageBits)
                        eprintfn "[post-script#%d] bridgeCreateStage=%s" i stageDesc
                        let helperBits = Js.Runtime.NetRuntime.getGlobalProperty "__bridgeHelperMark"
                        let helperDesc =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 helperBits)
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 helperBits)
                        let describeGlobalBits (bits: int64) =
                            let v = Js.Value.Tagged.JsValue.FromBits(int32 bits)
                            if v.IsUndefined then "undefined"
                            elif v.IsFunction then "function"
                            elif v.IsObject then "object"
                            elif v.IsString then "string"
                            else sprintf "bits=0x%X" (uint64 bits)
                        let gtWrap = Js.Runtime.NetRuntime.getGlobalProperty "bridgeWrapNode"
                        let gtProto = Js.Runtime.NetRuntime.getGlobalProperty "bridgeProtoForTag"
                        eprintfn "[post-script#%d] bridgeHelperMark=%s" i helperDesc
                        eprintfn "[post-script#%d] helperGlobals wrap=%s proto=%s" i (describeGlobalBits gtWrap) (describeGlobalBits gtProto)
                        eprintfn "[post-script#%d] ft1065-name1=%s ft1065-name2=%s" i (describeLiteralBits 1073756984L) (describeLiteralBits 1073757440L)
                        let helperCallProbe = """
try {
  var p = globalThis.bridgeProtoForTag("div");
  "ptype=" + (typeof p) + " hasQS=" + (p && typeof p.querySelector);
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                        let helperCallProbeVal = Js.Program.runPageScript helperCallProbe
                        let helperCallProbeDesc =
                            let v = helperCallProbeVal
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 v.Bits)
                        eprintfn "[post-script#%d] helperCallProbe=%s" i helperCallProbeDesc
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
                    if debugBrowser && ((((sourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ"
                         || sourceUrl = "https://www.youtube.com")
                        && (i = 12 || i = 13 || i = 32))
                       || (sourceUrl.Contains("ytmainappweb.kevlar") && i = 32))) then
                        let probe = """
try {
  var w = typeof window !== "undefined" ? window : null;
  var b = document && document.body;
  (
    "i=" + (typeof __script_idx !== "undefined" ? __script_idx : "?") +
    "tw=" + (typeof window) +
    "td=" + (typeof document) +
    " tgd=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global") +
    " twg=" + (typeof window !== "undefined" && typeof globalThis !== "undefined" ? (window === globalThis) : "no-global") +
    " tsg=" + (typeof self !== "undefined" && typeof globalThis !== "undefined" ? (self === globalThis) : "no-self") +
    " tm=" + (typeof Math) +
    " twm=" + (typeof window !== "undefined" ? typeof window.Math : "no-window") +
    " tgm=" + (typeof globalThis !== "undefined" ? typeof globalThis.Math : "no-global") +
    " wd=" + (w && w.document === document) +
    " tb=" + (typeof b) +
    " bh=" + (b && b.__h) +
    " tcw=" + (b ? typeof b.clientWidth : "no-body") +
    " bcw=" + (b ? String(b.clientWidth) : "no-body"));
} catch (e) {
  "ERR:" + (e && e.message ? e.message : e);
}
"""
                        let probeVal = Js.Program.runPageScript probe
                        let probeDesc =
                            let v = probeVal
                            if v.IsUndefined then "undefined"
                            elif v.IsString then Js.Runtime.NetRuntime.valueToString v
                            else sprintf "bits=0x%X" (uint64 v.Bits)
                        eprintfn "[post-script#%d] js-probe32=%s" i probeDesc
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
                    // Sweep async completions + drain via __Tick(), loop until quiescent.
                    try
                        let mutable rounds = 0
                        let mutable keepFiring = true
                        while keepFiring && rounds < 20 do
                            rounds <- rounds + 1
                            sweepAsyncToRing() |> ignore
                            runTick()
                            Browser.NativeBridge.processMessages region handles |> ignore
                            // Check quiescence: IDB/PM queues empty + no pending fetches/WS
                            let idbPendingLen = Js.Runtime.NetRuntime.getGlobalProperty "__idbPendingLen"
                            let idbPending = Js.Value.Tagged.JsValue.FromBits(int32 idbPendingLen)
                            let pmPendingLen = Js.Runtime.NetRuntime.getGlobalProperty "__pmPendingLen"
                            let pmPending = Js.Value.Tagged.JsValue.FromBits(int32 pmPendingLen)
                            let idbDone = idbPending.IsSmi && idbPending.ToSmi() <= 0
                            let pmDone = pmPending.IsSmi && pmPending.ToSmi() <= 0
                            let fetchDone = not (hasPendingFetches())
                            let wsDone = not (hasPendingWebSocketEvents())
                            if idbDone && pmDone && fetchDone && wsDone then
                                keepFiring <- false
                    with _ -> ()
                    flushAndCollectConsole() |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
                with ex ->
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
            let lifecycleDispatchScript = """
try {
  __bridgeDocumentReadyState = "interactive";
  try { document.readyState = __bridgeDocumentReadyState; } catch (_eRs1Set) {}
  bridgeDispatchEvent(document, new Event("readystatechange", { bubbles: false, cancelable: false }));
} catch (_eRs1) {}
try {
  bridgeDispatchEvent(document, new Event("DOMContentLoaded", { bubbles: true, cancelable: false }));
} catch (_eDcl) {}
try {
  __bridgeDocumentReadyState = "complete";
  try { document.readyState = __bridgeDocumentReadyState; } catch (_eRs2Set) {}
  bridgeDispatchEvent(document, new Event("readystatechange", { bubbles: false, cancelable: false }));
} catch (_eRs2) {}
try {
  bridgeDispatchEvent(window, new Event("load", { bubbles: false, cancelable: false }));
} catch (_eLoad) {}
try {
  if (document) {
    if (!document.documentElement && document.querySelector) document.documentElement = document.querySelector("html");
    if (!document.head && document.querySelector) document.head = document.querySelector("head");
    if (!document.body && document.querySelector) document.body = document.querySelector("body");
    if (!document.activeElement) document.activeElement = document.body || null;
    if (!document.defaultView) document.defaultView = window;
  }
} catch (_eDocHydrate) {}
"""
            try
                Js.Program.runPageScript lifecycleDispatchScript |> ignore
                flushAndCollectConsole() |> ignore
                Browser.NativeBridge.processMessages region handles |> ignore
                let mutable rounds = 0
                let mutable keepFiring = true
                while keepFiring && rounds < 20 do
                    rounds <- rounds + 1
                    sweepAsyncToRing() |> ignore
                    runTick()
                    Browser.NativeBridge.processMessages region handles |> ignore
                    let idbPendingLen = Js.Runtime.NetRuntime.getGlobalProperty "__idbPendingLen"
                    let idbPending = Js.Value.Tagged.JsValue.FromBits(int32 idbPendingLen)
                    let pmPendingLen = Js.Runtime.NetRuntime.getGlobalProperty "__pmPendingLen"
                    let pmPending = Js.Value.Tagged.JsValue.FromBits(int32 pmPendingLen)
                    let idbDone = idbPending.IsSmi && idbPending.ToSmi() <= 0
                    let pmDone = pmPending.IsSmi && pmPending.ToSmi() <= 0
                    let fetchDone = not (hasPendingFetches())
                    let wsDone = not (hasPendingWebSocketEvents())
                    if idbDone && pmDone && fetchDone && wsDone then
                        keepFiring <- false
                flushAndCollectConsole() |> ignore
                Browser.NativeBridge.processMessages region handles |> ignore
                if System.Environment.GetEnvironmentVariable("JS_ASYNC_DEBUG") = "1" then
                    let postBridgeConsoleProbe = """
try {
  console.log("[post-bridge-probe] td=" + (typeof document) +
              " tw=" + (typeof window) +
              " twd=" + (typeof window !== "undefined" ? typeof window.document : "no-window") +
              " tgd=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global") +
              " tdocproto=" + (typeof __bridgeDocumentProto) +
              " tdocstage=" + (typeof __bridge_doc_stage !== "undefined" ? __bridge_doc_stage : "missing"));
} catch (e) {
  console.log("[post-bridge-probe] err:" + (e && e.message ? e.message : e));
}
"""
                    Js.Program.runPageScript postBridgeConsoleProbe |> ignore
                    flushAndCollectConsole() |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
                if System.Environment.GetEnvironmentVariable("JS_ASYNC_DEBUG") = "1" then
                    let lifecycleProbe = """
try {
  var __probe_parts = [];
  try { __probe_parts.push("readyState=" + (document ? document.readyState : "no-document")); } catch (e0) { __probe_parts.push("readyState=ERR:" + (e0 && e0.message ? e0.message : e0)); }
  try { __probe_parts.push("ce=" + (typeof customElements)); } catch (e1) { __probe_parts.push("ce=ERR:" + (e1 && e1.message ? e1.message : e1)); }
  try { __probe_parts.push("ceHasGet=" + (typeof customElements !== "undefined" ? typeof customElements.get : "no-ce")); } catch (e2) { __probe_parts.push("ceHasGet=ERR:" + (e2 && e2.message ? e2.message : e2)); }
  try { __probe_parts.push("ytdAppCtor=" + (typeof customElements !== "undefined" && customElements.get ? typeof customElements.get("ytd-app") : "no-ce")); } catch (e3) { __probe_parts.push("ytdAppCtor=ERR:" + (e3 && e3.message ? e3.message : e3)); }
  try { __probe_parts.push("ytdGridCtor=" + (typeof customElements !== "undefined" && customElements.get ? typeof customElements.get("ytd-rich-grid-renderer") : "no-ce")); } catch (e4) { __probe_parts.push("ytdGridCtor=ERR:" + (e4 && e4.message ? e4.message : e4)); }
  try { __probe_parts.push("ceDefine=" + (typeof globalThis !== "undefined" ? globalThis.__ceDefineCount : "no-global")); } catch (e5) { __probe_parts.push("ceDefine=ERR:" + (e5 && e5.message ? e5.message : e5)); }
  try { __probe_parts.push("ceUpgrade=" + (typeof globalThis !== "undefined" ? globalThis.__ceUpgradeCount : "no-global")); } catch (e6) { __probe_parts.push("ceUpgrade=ERR:" + (e6 && e6.message ? e6.message : e6)); }
  try { __probe_parts.push("ceConnected=" + (typeof globalThis !== "undefined" ? globalThis.__ceConnectedCount : "no-global")); } catch (e7) { __probe_parts.push("ceConnected=ERR:" + (e7 && e7.message ? e7.message : e7)); }
  var probe = __probe_parts.join(" ");
  if (document && document.body && document.body.setAttribute) {
    document.body.setAttribute("data-yt-lifecycle-probe", probe);
  }
} catch (e) {
  try {
    if (document && document.body && document.body.setAttribute) {
      document.body.setAttribute("data-yt-lifecycle-probe", "ERR:" + (e && e.message ? e.message : e));
    }
  } catch (_eProbe) {}
}
"""
                    Js.Program.runPageScript lifecycleProbe |> ignore
                    let lifecycleConsoleProbe = """
try {
  var __yt_tmp_var = 1;
  globalThis.__yt_tmp_prop = 2;
  globalThis.__yt_tmp_obj = { x: 3 };
  console.log("[yt-probe-1] td=" + (typeof document) +
              " tw=" + (typeof window) +
              " twd=" + (typeof window !== "undefined" ? typeof window.document : "no-window") +
              " tgd=" + (typeof globalThis !== "undefined" ? typeof globalThis.document : "no-global") +
              " tvar=" + (typeof __yt_tmp_var) +
              " tprop=" + (typeof globalThis.__yt_tmp_prop) +
              " propv=" + globalThis.__yt_tmp_prop +
              " tobj=" + (typeof globalThis.__yt_tmp_obj) +
              " tox=" + (globalThis.__yt_tmp_obj ? typeof globalThis.__yt_tmp_obj.x : "no-obj"));
  console.log("[yt-probe-2] tq=" + (typeof document.querySelector));
  console.log("[yt-probe-3] trs=" + (typeof document.readyState));
  console.log("[yt-probe-4] tqhtml=" + (document.querySelector("html") ? typeof document.querySelector("html") : "no-html"));
  console.log("[yt-probe-5] tqbody=" + (document.querySelector("body") ? typeof document.querySelector("body") : "no-qbody"));
  console.log("[yt-probe-6] tdv=" + (typeof document.defaultView));
  console.log("[yt-probe-7] tb=" + (document.body ? typeof document.body : "no-body"));
  console.log("[yt-probe-8] tsa=" + (document.body && document.body.setAttribute ? typeof document.body.setAttribute : "no-body"));
  console.log("[yt-probe-9] tce=" + (typeof customElements) +
              " twce=" + (typeof window !== "undefined" ? typeof window.customElements : "no-window") +
              " tgce=" + (typeof globalThis !== "undefined" ? typeof globalThis.customElements : "no-global") +
              " tcestage=" + (typeof __bridge_ce_stage !== "undefined" ? __bridge_ce_stage : "no-ce-stage") +
              " tprom=" + (typeof Promise) +
              " tytcfg=" + (typeof ytcfg) +
              " tyt=" + (typeof yt) +
              " tytdata=" + (typeof ytInitialData));
} catch (e) {
  console.log("[yt-probe-err] " + (e && e.name ? e.name + ":" : "") + (e && e.message ? e.message : e));
}
"""
                    Js.Program.runPageScript lifecycleConsoleProbe |> ignore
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

module Platform.VmDocumentSession

// ============================================================================
// Unified pure-F# Document VM wire protocol & ES module graph resolver.
//
// Shared by Linux `browser` and `rbt-os` (`user/browser/BrowserApp.fs` +
// `user/browser/BrowserVmSlots.fs`).
//
// Matches `browser/engine/vm/VmEntry.fs` and `browser/engine/VmWire.fs`
// byte-for-byte. Zero System.IO, zero reflection, zero Encoding.UTF8.
// Compiles cleanly under .NET, dotnet fsi, and rbtc.
// ============================================================================

open Platform.RjsAbi

// ---- Little-endian wire primitives -----------------------------------------

let private wrI32 (buf: ResizeArray<byte>) (v: int) : unit =
    buf.Add (byte (v &&& 0xFF))
    buf.Add (byte ((v >>> 8) &&& 0xFF))
    buf.Add (byte ((v >>> 16) &&& 0xFF))
    buf.Add (byte ((v >>> 24) &&& 0xFF))

let private wrF64 (buf: ResizeArray<byte>) (v: float) : unit =
    let bits = System.BitConverter.DoubleToInt64Bits v
    for shift = 0 to 7 do
        buf.Add (byte ((bits >>> (shift * 8)) &&& 0xFFL))

let private wrBool (buf: ResizeArray<byte>) (v: bool) : unit =
    buf.Add (if v then 1uy else 0uy)

let private wrUtf16Str (buf: ResizeArray<byte>) (s: string) : unit =
    wrI32 buf s.Length
    for i = 0 to s.Length - 1 do
        let cu = int s.[i]
        buf.Add (byte (cu &&& 0xFF))
        buf.Add (byte ((cu >>> 8) &&& 0xFF))

let private wrUtf8AsUtf16 (buf: ResizeArray<byte>) (src: byte[]) (len: int) : unit =
    let units = ResizeArray<int>()
    let mutable i = 0
    while i < len do
        let b = int src.[i]
        i <- i + 1
        let mutable cp = b
        let mutable n = 0
        if b >= 240 && b <= 244 then cp <- b &&& 7; n <- 3
        elif b >= 224 && b <= 239 then cp <- b &&& 15; n <- 2
        elif b >= 194 && b <= 223 then cp <- b &&& 31; n <- 1
        elif b >= 128 then cp <- 65533
        let mutable valid = true
        let mutable k = 0
        while k < n && valid do
            if i >= len then valid <- false
            else
                let nxt = int src.[i]
                if nxt < 128 || nxt > 191 then valid <- false
                else
                    cp <- (cp <<< 6) ||| (nxt &&& 63)
                    i <- i + 1
            k <- k + 1
        if not valid || cp > 1114111 || (cp >= 55296 && cp <= 57343)
           || (n = 1 && cp < 128) || (n = 2 && cp < 2048) || (n = 3 && cp < 65536) then cp <- 65533
        if cp < 65536 then units.Add cp
        else
            let c = cp - 65536
            units.Add (55296 + (c >>> 10))
            units.Add (56320 + (c &&& 1023))
    wrI32 buf units.Count
    for j = 0 to units.Count - 1 do
        let cu = units.[j]
        buf.Add (byte (cu &&& 0xFF))
        buf.Add (byte ((cu >>> 8) &&& 0xFF))

let private rdI32 (data: byte[]) (pos: int) : int =
    (int data.[pos] &&& 0xFF)
    ||| ((int data.[pos + 1] &&& 0xFF) <<< 8)
    ||| ((int data.[pos + 2] &&& 0xFF) <<< 16)
    ||| ((int data.[pos + 3] &&& 0xFF) <<< 24)

let private rdF64 (data: byte[]) (pos: int) : float =
    let mutable bits = 0L
    for shift = 0 to 7 do
        bits <- bits ||| (int64 (int data.[pos + shift] &&& 0xFF) <<< (shift * 8))
    System.BitConverter.Int64BitsToDouble bits

let private rdBool (data: byte[]) (pos: int) : bool =
    data.[pos] <> 0uy

let rdVmString (data: byte[]) (pos: int) : struct (string * int) =
    if pos + 4 > data.Length then struct ("", data.Length)
    else
        let units = rdI32 data pos
        let p0 = pos + 4
        if units <= 0 || p0 + units * 2 > data.Length then
            struct ("", if p0 < data.Length then p0 else data.Length)
        else
            let chars = Array.zeroCreate<char> units
            for i = 0 to units - 1 do
                let cu = (int data.[p0 + i * 2] &&& 0xFF) ||| ((int data.[p0 + i * 2 + 1] &&& 0xFF) <<< 8)
                chars.[i] <- char cu
            struct (System.String(chars), p0 + units * 2)

// ---- Document VM request/reply codec (VmEntry.fs opcodes 1..8) -------------

type VmInputEvent =
    | PointerMove of float * float
    | PointerDown of float * float
    | PointerUp of float * float
    | PointerLeave
    | Blur
    | KeyDown of string * bool * bool
    | KeyUp of string * bool * bool
    | CopySelection
    | LinkAt of float * float
    | Wheel of float * float * float * float
    | Paste of string

type VmInputResult = {
    Handled: bool
    LayoutDirty: bool
    PaintDirty: bool
    HoveredLink: string
    Navigate: string option
    ScrollY: float option
    Clipboard: string option
}

type VmFrameReply = {
    Width: float
    Height: float
    Title: string
    BgR: byte
    BgG: byte
    BgB: byte
    BgA: byte
    RootScrollbarWidth: float
    Ready: bool
    FiniteAnimRemainingMs: int
    OpsUnchanged: bool
    OpsOffset: int
    OpsLength: int
}

let encodeOpenDocument (url: string) (htmlUtf8: byte[]) (w: float) (h: float) (scale: float) : byte[] =
    let buf = ResizeArray<byte>()
    buf.Add 1uy
    wrUtf16Str buf url
    wrUtf8AsUtf16 buf htmlUtf8 htmlUtf8.Length
    wrF64 buf w
    wrF64 buf h
    wrF64 buf scale
    buf.ToArray()

let encodeRenderFrame (w: float) (h: float) (scale: float) (scrollX: float) (scrollY: float) : byte[] =
    let buf = ResizeArray<byte>()
    buf.Add 2uy
    wrF64 buf w
    wrF64 buf h
    wrF64 buf scale
    wrF64 buf scrollX
    wrF64 buf scrollY
    buf.ToArray()

let encodeCloseDocument () : byte[] = [| 3uy |]

let encodeInputEvent (ev: VmInputEvent) : byte[] =
    let buf = ResizeArray<byte>()
    buf.Add 4uy
    match ev with
    | PointerMove (x, y) -> buf.Add 0uy; wrF64 buf x; wrF64 buf y
    | PointerDown (x, y) -> buf.Add 1uy; wrF64 buf x; wrF64 buf y
    | PointerUp (x, y) -> buf.Add 2uy; wrF64 buf x; wrF64 buf y
    | PointerLeave -> buf.Add 3uy
    | Blur -> buf.Add 4uy
    | KeyDown (key, shift, ctrl) -> buf.Add 5uy; wrUtf16Str buf key; wrBool buf shift; wrBool buf ctrl
    | CopySelection -> buf.Add 6uy
    | LinkAt (x, y) -> buf.Add 7uy; wrF64 buf x; wrF64 buf y
    | Wheel (x, y, dx, dy) -> buf.Add 8uy; wrF64 buf x; wrF64 buf y; wrF64 buf dx; wrF64 buf dy
    | Paste text -> buf.Add 9uy; wrUtf16Str buf text
    | KeyUp (key, shift, ctrl) -> buf.Add 11uy; wrUtf16Str buf key; wrBool buf shift; wrBool buf ctrl
    buf.ToArray()

let encodeFinishInstall (navType: int) : byte[] =
    [| 5uy; byte (navType &&& 0xFF) |]

let encodeTurn () : byte[] = [| 6uy |]

let encodeCheckpoint () : byte[] = [| 7uy |]

let encodeGetUrl () : byte[] = [| 8uy |]

let decodeOpenReply (data: byte[]) : Result<(float * string) option, string> =
    if data.Length = 0 then Error "empty open reply"
    elif data.[0] = 2uy then
        let struct (msg, _) = rdVmString data 1
        Error msg
    elif data.[0] <> 0uy then Error "unexpected open reply tag"
    elif data.Length < 2 then Ok None
    elif not (rdBool data 1) then Ok None
    elif data.Length < 10 then Ok None
    else
        let delay = rdF64 data 2
        let struct (url, _) = rdVmString data 10
        Ok (Some (delay, url))

let decodeTurnReply (data: byte[]) : Result<bool, string> =
    if data.Length = 0 then Error "empty turn reply"
    elif data.[0] = 2uy then
        let struct (msg, _) = rdVmString data 1
        Error msg
    elif data.[0] <> 0uy then Error "unexpected turn reply tag"
    else Ok (data.Length >= 2 && data.[1] <> 0uy)

let decodeInputResult (data: byte[]) : Result<VmInputResult, string> =
    if data.Length = 0 then Error "empty input reply"
    elif data.[0] = 2uy then
        let struct (msg, _) = rdVmString data 1
        Error msg
    elif data.[0] <> 0uy then Error "unexpected input reply tag"
    elif data.Length < 4 then Error "truncated input reply"
    else
        let handled = rdBool data 1
        let layout = rdBool data 2
        let paint = rdBool data 3
        let struct (link, p1) = rdVmString data 4
        let mutable pos = p1
        let nav =
            if pos < data.Length && rdBool data pos then
                let struct (s, p2) = rdVmString data (pos + 1)
                pos <- p2
                Some s
            else
                pos <- pos + 1
                None
        let scroll =
            if pos + 9 <= data.Length && rdBool data pos then
                let y = rdF64 data (pos + 1)
                pos <- pos + 9
                Some y
            else
                pos <- pos + 1
                None
        let clip =
            if pos < data.Length && rdBool data pos then
                let struct (s, p2) = rdVmString data (pos + 1)
                pos <- p2
                Some s
            else
                None
        Ok {
            Handled = handled
            LayoutDirty = layout
            PaintDirty = paint
            HoveredLink = link
            Navigate = nav
            ScrollY = scroll
            Clipboard = clip
        }

let decodeFrameReply (data: byte[]) : Result<VmFrameReply, string> =
    if data.Length = 0 then Error "empty frame reply"
    elif data.[0] = 2uy then
        let struct (msg, _) = rdVmString data 1
        Error ("vm error: " + msg)
    elif data.[0] <> 0uy then Error "unexpected frame reply tag"
    elif data.Length < 1 + 8 + 8 + 4 then Error "truncated frame reply"
    else
        let w = rdF64 data 1
        let h = rdF64 data 9
        let struct (title, p1) = rdVmString data 17
        let mutable pos = p1
        if pos + 4 + 8 + 1 > data.Length then Error "truncated frame header"
        else
            let r = data.[pos]
            let g = data.[pos + 1]
            let b = data.[pos + 2]
            let a = data.[pos + 3]
            let sbW = rdF64 data (pos + 4)
            pos <- pos + 12
            let hasColors = data.[pos] <> 0uy
            pos <- pos + 1 + (if hasColors then 8 else 0)
            if pos + 1 + 4 + 1 > data.Length then Error "truncated frame tail"
            else
                let ready = data.[pos] <> 0uy
                let animMs = rdI32 data (pos + 1)
                let opsUnchanged = data.[pos + 5] <> 0uy
                pos <- pos + 6
                Ok {
                    Width = w
                    Height = h
                    Title = title
                    BgR = r; BgG = g; BgB = b; BgA = a
                    RootScrollbarWidth = sbW
                    Ready = ready
                    FiniteAnimRemainingMs = animMs
                    OpsUnchanged = opsUnchanged
                    OpsOffset = pos
                    OpsLength = data.Length - pos
                }

// ---- Pure-F# URL & ES Module Graph Resolver --------------------------------

let private indexOfChar (s: string) (ch: char) (startIdx: int) : int =
    let mutable i = startIdx
    let mutable found = -1
    while i < s.Length && found < 0 do
        if s.[i] = ch then found <- i
        i <- i + 1
    found

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private splitUrlLines4 (text: string) : (string * string * string * string) option =
    let first = indexOfChar text '\n' 0
    let second = if first < 0 then -1 else indexOfChar text '\n' (first + 1)
    let third = if second < 0 then -1 else indexOfChar text '\n' (second + 1)
    if third < 0 then None
    else
        Some (
            text.Substring(0, first),
            text.Substring(first + 1, second - first - 1),
            text.Substring(second + 1, third - second - 1),
            text.Substring(third + 1))

let private findSchemeEnd (url: string) : int =
    let colon = indexOfChar url ':' 0
    if colon > 0 && colon + 2 < url.Length && url.[colon + 1] = '/' && url.[colon + 2] = '/' then colon else -1

let private splitOrigin (url: string) : string * string =
    let sc = findSchemeEnd url
    if sc < 0 then "", url
    else
        let slash = indexOfChar url '/' (sc + 3)
        if slash < 0 then url, "/"
        else url.Substring(0, slash), url.Substring(slash)

let private normalizePath (rawPath: string) : string =
    let qPos = indexOfChar rawPath '?' 0
    let hPos = indexOfChar rawPath '#' 0
    let cut =
        if qPos >= 0 && hPos >= 0 then (if qPos < hPos then qPos else hPos)
        elif qPos >= 0 then qPos
        else hPos
    let pathOnly = if cut >= 0 then rawPath.Substring(0, cut) else rawPath
    let suffix = if cut >= 0 then rawPath.Substring(cut) else ""
    let parts = ResizeArray<string>()
    let mutable start = 0
    let mutable i = 0
    while i <= pathOnly.Length do
        if i = pathOnly.Length || pathOnly.[i] = '/' then
            let seg = pathOnly.Substring(start, i - start)
            if seg = ".." then
                if parts.Count > 0 then parts.RemoveAt(parts.Count - 1)
            elif seg <> "." && seg.Length > 0 then
                parts.Add seg
            start <- i + 1
        i <- i + 1
    let mutable res = "/"
    for j = 0 to parts.Count - 1 do
        if j > 0 then res <- res + "/"
        res <- res + parts.[j]
    res + suffix

let resolveUrl (baseUrl: string) (specifier: string) : string =
    if specifier.Length = 0 then baseUrl
    elif findSchemeEnd specifier >= 0 || strStartsWith specifier "data:" || strStartsWith specifier "blob:" then specifier
    elif strStartsWith specifier "//" then
        let sc = findSchemeEnd baseUrl
        if sc > 0 then baseUrl.Substring(0, sc + 1) + specifier else "https:" + specifier
    else
        let origin, basePath = splitOrigin baseUrl
        if specifier.[0] = '/' then
            origin + normalizePath specifier
        else
            let qPos = indexOfChar basePath '?' 0
            let cleanBase = if qPos >= 0 then basePath.Substring(0, qPos) else basePath
            let mutable lastSlash = -1
            for i = 0 to cleanBase.Length - 1 do
                if cleanBase.[i] = '/' then lastSlash <- i
            let dir = if lastSlash >= 0 then cleanBase.Substring(0, lastSlash + 1) else "/"
            origin + normalizePath (dir + specifier)

let private isWs (c: char) : bool =
    c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private isIdentChar (c: char) : bool =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c = '_' || c = '$'

let private skipWsAndComments (src: string) (start: int) : int =
    let mutable i = start
    let mutable cont = true
    while cont && i < src.Length do
        if isWs src.[i] then i <- i + 1
        elif src.[i] = '/' && i + 1 < src.Length && src.[i + 1] = '/' then
            i <- i + 2
            while i < src.Length && src.[i] <> '\n' do i <- i + 1
        elif src.[i] = '/' && i + 1 < src.Length && src.[i + 1] = '*' then
            i <- i + 2
            let mutable closed = false
            while not closed && i + 1 < src.Length do
                if src.[i] = '*' && src.[i + 1] = '/' then
                    i <- i + 2
                    closed <- true
                else
                    i <- i + 1
            if not closed then i <- src.Length
        else
            cont <- false
    i

let private readQuotedString (src: string) (start: int) : (string * int) option =
    if start >= src.Length || (src.[start] <> '"' && src.[start] <> '\'') then None
    else
        let q = src.[start]
        let chars = ResizeArray<char>()
        let mutable i = start + 1
        let mutable closed = false
        while not closed && i < src.Length do
            let c = src.[i]
            if c = '\\' && i + 1 < src.Length then
                chars.Add src.[i + 1]
                i <- i + 2
            elif c = q then
                i <- i + 1
                closed <- true
            else
                chars.Add c
                i <- i + 1
        if closed then
            let arr = Array.zeroCreate<char> chars.Count
            for k = 0 to chars.Count - 1 do arr.[k] <- chars.[k]
            Some (System.String(arr), i)
        else None

let private matchKeywordAt (src: string) (i: int) (kw: string) : bool =
    if i + kw.Length > src.Length then false
    elif i > 0 && isIdentChar src.[i - 1] then false
    elif i + kw.Length < src.Length && isIdentChar src.[i + kw.Length] then false
    else
        let mutable ok = true
        let mutable k = 0
        while ok && k < kw.Length do
            if src.[i + k] <> kw.[k] then ok <- false
            k <- k + 1
        ok

/// Extract static ESM dependency specifiers from `import ... from "s"`, `import "s"`,
/// and `export ... from "s"` while skipping comments and quoted literals.
let extractModuleSpecifiers (src: string) : string[] =
    let out = ResizeArray<string>()
    let mutable i = 0
    while i < src.Length do
        i <- skipWsAndComments src i
        if i >= src.Length then ()
        elif src.[i] = '"' || src.[i] = '\'' then
            match readQuotedString src i with
            | Some (_, nxt) -> i <- nxt
            | None -> i <- src.Length
        elif matchKeywordAt src i "import" then
            let afterKw = skipWsAndComments src (i + 6)
            if afterKw < src.Length && (src.[afterKw] = '"' || src.[afterKw] = '\'') then
                match readQuotedString src afterKw with
                | Some (spec, nxt) -> out.Add spec; i <- nxt
                | None -> i <- afterKw + 1
            elif afterKw < src.Length && (src.[afterKw] = '(' || src.[afterKw] = '.') then
                // Dynamic import() or import.meta — not a static graph edge.
                i <- afterKw + 1
            else
                // Scan until `from "spec"`
                let mutable j = afterKw
                let mutable found = false
                while not found && j < src.Length do
                    j <- skipWsAndComments src j
                    if j < src.Length && (src.[j] = '"' || src.[j] = '\'') then
                        match readQuotedString src j with
                        | Some (_, nxt) -> j <- nxt
                        | None -> j <- src.Length
                    elif j < src.Length && matchKeywordAt src j "from" then
                        let specStart = skipWsAndComments src (j + 4)
                        match readQuotedString src specStart with
                        | Some (spec, nxt) -> out.Add spec; i <- nxt; found <- true
                        | None -> j <- j + 4
                    elif j < src.Length && src.[j] = ';' then
                        i <- j + 1; found <- true
                    else
                        j <- j + 1
                if not found then i <- src.Length
        elif matchKeywordAt src i "export" then
            let mutable j = skipWsAndComments src (i + 6)
            let mutable found = false
            while not found && j < src.Length do
                j <- skipWsAndComments src j
                if j < src.Length && (src.[j] = '"' || src.[j] = '\'') then
                    match readQuotedString src j with
                    | Some (_, nxt) -> j <- nxt
                    | None -> j <- src.Length
                elif j < src.Length && matchKeywordAt src j "from" then
                    let specStart = skipWsAndComments src (j + 4)
                    match readQuotedString src specStart with
                    | Some (spec, nxt) -> out.Add spec; i <- nxt; found <- true
                    | None -> j <- j + 4
                elif j < src.Length && (src.[j] = ';' || src.[j] = '{' || src.[j] = '}') then
                    if src.[j] = '{' then
                        // Skip export { a, b } to check for trailing `from`
                        let mutable depth = 1
                        j <- j + 1
                        while j < src.Length && depth > 0 do
                            if src.[j] = '{' then depth <- depth + 1
                            elif src.[j] = '}' then depth <- depth - 1
                            j <- j + 1
                    else
                        i <- j + 1; found <- true
                else
                    j <- j + 1
            if not found then i <- src.Length
        else
            i <- i + 1
    out.ToArray()

/// Parse a minimal flat JSON import-map `{"imports": {"k": "v", ...}}`.
let parseImportMapEntries (mapText: string) : (string * string)[] =
    let out = ResizeArray<string * string>()
    if mapText.Length = 0 then [||]
    else
        let keyIdx = mapText.IndexOf("\"imports\"")
        if keyIdx < 0 then [||]
        else
            let braceIdx = indexOfChar mapText '{' (keyIdx + 9)
            if braceIdx < 0 then [||]
            else
                let mutable i = braceIdx + 1
                let mutable doneMap = false
                while not doneMap && i < mapText.Length do
                    i <- skipWsAndComments mapText i
                    if i >= mapText.Length || mapText.[i] = '}' then doneMap <- true
                    elif mapText.[i] = ',' then i <- i + 1
                    else
                        match readQuotedString mapText i with
                        | None -> doneMap <- true
                        | Some (k, afterK) ->
                            let colon = skipWsAndComments mapText afterK
                            if colon >= mapText.Length || mapText.[colon] <> ':' then doneMap <- true
                            else
                                let valStart = skipWsAndComments mapText (colon + 1)
                                match readQuotedString mapText valStart with
                                | Some (v, afterV) ->
                                    out.Add (k, v)
                                    i <- afterV
                                | None -> doneMap <- true
                out.ToArray()

let private resolveWithImportMap (mapEntries: (string * string)[]) (baseUrl: string) (specifier: string) : string =
    let mutable mapped : string option = None
    // Exact match first, then longest trailing-slash prefix match.
    let mutable bestLen = -1
    for i = 0 to mapEntries.Length - 1 do
        let (k, v) = mapEntries.[i]
        if k = specifier then
            mapped <- Some v
            bestLen <- 0x7FFFFFFF
        elif k.Length > bestLen && k.EndsWith("/") && strStartsWith specifier k then
            mapped <- Some (v + specifier.Substring(k.Length))
            bestLen <- k.Length
    match mapped with
    | Some target -> resolveUrl baseUrl target
    | None -> resolveUrl baseUrl specifier

type PreparedModuleGraph = {
    CacheEntry: bool
    EntryUrl: string
    Modules: RjsModuleEntry[]
    Edges: RjsModuleEdge[]
    EntryIndex: int
}

/// Pure-F# ES module graph resolver state backing browser_execute_module_script_*
/// and browser_execute_dynamic_module_script_* host slots.
type ModuleResolverState = {
    FetchModule: string -> Result<string, string>
    CompileGraph: bool -> RjsModuleEntry[] -> RjsModuleEdge[] -> int -> Result<int64, string>
    LookupSourceBase: int -> string
    Log: string -> unit
    Sources: ResizeArray<string * string>
    PreparedGraphs: ResizeArray<int * PreparedModuleGraph>
    PreparedEntries: ResizeArray<int * int64>
    CompiledEntries: ResizeArray<string * int64>
    ResolvedModules: ResizeArray<string * string * string>
    mutable NextToken: int
}

let createModuleResolverWithSourceBase
    (fetchModule: string -> Result<string, string>)
    (compileGraph: bool -> RjsModuleEntry[] -> RjsModuleEdge[] -> int -> Result<int64, string>)
    (lookupSourceBase: int -> string)
    (logFn: string -> unit)
    : ModuleResolverState =
    { FetchModule = fetchModule
      CompileGraph = compileGraph
      LookupSourceBase = lookupSourceBase
      Log = logFn
      Sources = ResizeArray<string * string>()
      PreparedGraphs = ResizeArray<int * PreparedModuleGraph>()
      PreparedEntries = ResizeArray<int * int64>()
      CompiledEntries = ResizeArray<string * int64>()
      ResolvedModules = ResizeArray<string * string * string>()
      NextToken = 1 }

let createModuleResolver
    (fetchModule: string -> Result<string, string>)
    (compileGraph: bool -> RjsModuleEntry[] -> RjsModuleEdge[] -> int -> Result<int64, string>)
    (logFn: string -> unit)
    : ModuleResolverState =
    createModuleResolverWithSourceBase fetchModule compileGraph (fun _ -> "") logFn

let private findSource (st: ModuleResolverState) (url: string) : string option =
    let mutable found = None
    for i = 0 to st.Sources.Count - 1 do
        let (u, s) = st.Sources.[i]
        if u = url then found <- Some s
    found

let private putSource (st: ModuleResolverState) (url: string) (src: string) : unit =
    let mutable exists = false
    for i = 0 to st.Sources.Count - 1 do
        let (u, _) = st.Sources.[i]
        if u = url then exists <- true
    if not exists then st.Sources.Add (url, src)

let private findCompiled (st: ModuleResolverState) (key: string) : int64 option =
    let mutable found = None
    for i = 0 to st.CompiledEntries.Count - 1 do
        let (k, va) = st.CompiledEntries.[i]
        if k = key then found <- Some va
    found

let private fetchCached (st: ModuleResolverState) (url: string) : Result<string, string> =
    match findSource st url with
    | Some s -> Ok s
    | None ->
        match st.FetchModule url with
        | Ok s ->
            putSource st url s
            Ok s
        | Error e -> Error e

let private buildGraph (st: ModuleResolverState) (cacheEntry: bool) (mapText: string) (entryUrl: string) (entryBaseUrl: string) (entrySource: string) : Result<PreparedModuleGraph, string> =
    let mapEntries = parseImportMapEntries mapText
    let visited = ResizeArray<string>()
    let order = ResizeArray<string * string * string>() // (url, baseUrl, source)
    let rawEdges = ResizeArray<string * string * string>() // (importerUrl, targetUrl, specifier)
    let isVisited u =
        let mutable found = false
        for i = 0 to visited.Count - 1 do
            if visited.[i] = u then found <- true
        found
    let mutable errMsg = ""
    let rec visit (url: string) (baseUrl: string) (src: string) =
        if not (isVisited url) && errMsg = "" then
            visited.Add url
            let specs = extractModuleSpecifiers src
            for sIdx = 0 to specs.Length - 1 do
                let spec = specs.[sIdx]
                let depUrl = resolveWithImportMap mapEntries baseUrl spec
                st.ResolvedModules.Add (baseUrl, spec, depUrl)
                rawEdges.Add (url, depUrl, spec)
                if not (isVisited depUrl) && errMsg = "" then
                    match fetchCached st depUrl with
                    | Ok depSrc -> visit depUrl depUrl depSrc
                    | Error e -> errMsg <- "module fetch failed for " + depUrl + ": " + e
            order.Add (url, baseUrl, src)
    visit entryUrl entryBaseUrl entrySource
    if errMsg <> "" then Error errMsg
    else
        let mods = Array.zeroCreate<RjsModuleEntry> order.Count
        let findIdx u =
            let mutable idx = -1
            for i = 0 to order.Count - 1 do
                let (mu, _, _) = order.[i]
                if mu = u then idx <- i
            idx
        for i = 0 to order.Count - 1 do
            let (u, b, s) = order.[i]
            mods.[i] <- { Url = u; BaseUrl = b; SourceUtf8 = utf8Encode s; SourceId = 0; ShmSourceOffset = 0; ShmSourceLength = 0 }
        let edges = ResizeArray<RjsModuleEdge>()
        for i = 0 to rawEdges.Count - 1 do
            let (impUrl, tgtUrl, spec) = rawEdges.[i]
            let impIdx = findIdx impUrl
            let tgtIdx = findIdx tgtUrl
            if impIdx >= 0 && tgtIdx >= 0 then
                edges.Add { ImporterIdx = impIdx; TargetIdx = tgtIdx; Specifier = spec }
        Ok {
            CacheEntry = cacheEntry
            EntryUrl = entryUrl
            Modules = mods
            Edges = edges.ToArray()
            EntryIndex = order.Count - 1
        }

let private prepare (st: ModuleResolverState) (cacheEntry: bool) (mapText: string) (url: string) (baseUrl: string) (source: string) : int option =
    let token = st.NextToken
    st.NextToken <- token + 1
    if cacheEntry then
        match findCompiled st url with
        | Some va ->
            st.PreparedEntries.Add (token, va)
            Some token
        | None ->
            match buildGraph st true mapText url baseUrl source with
            | Ok g ->
                st.PreparedGraphs.Add (token, g)
                Some token
            | Error e ->
                st.Log ("[ESM] resolve error: " + e)
                None
    else
        match buildGraph st false mapText url baseUrl source with
        | Ok g ->
            st.PreparedGraphs.Add (token, g)
            Some token
        | Error e ->
            st.Log ("[ESM] resolve error: " + e)
            None

/// Resolve a static `<script type="module">` request payload (`url\nbaseUrl\nmapText\n('1'|'0')source`).
let resolveStaticModule (st: ModuleResolverState) (requestText: string) : int option =
    match splitUrlLines4 requestText with
    | None -> None
    | Some (url, baseUrl, mapText, payload) ->
        if payload.Length = 0 then None
        else
            let cacheEntry = payload.[0] = '1'
            let src = payload.Substring(1)
            if cacheEntry then putSource st url src
            prepare st cacheEntry mapText url baseUrl src

let private parseDecInt (s: string) : int =
    let mutable v = 0
    let mutable i = 0
    let mutable ok = s.Length > 0
    while i < s.Length && ok do
        let c = int s.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10 + (c - 48)
        else
            ok <- false
        i <- i + 1
    if ok then v else -1

/// Resolve a dynamic `import(spec)` request payload (`pageBase\nmapText\nsourceId\nspecifier`).
let resolveDynamicModule (st: ModuleResolverState) (requestText: string) : int option =
    match splitUrlLines4 requestText with
    | None -> None
    | Some (pageBase, mapText, sourceId, specifier) ->
        let mapEntries = parseImportMapEntries mapText
        let sid = parseDecInt sourceId
        let sourceBase = if sid >= 0 then st.LookupSourceBase sid else ""
        let effectiveBase = if sourceBase <> "" then sourceBase else pageBase
        let url = resolveWithImportMap mapEntries effectiveBase specifier
        match fetchCached st url with
        | Error e ->
            st.Log ("[ESM] dynamic fetch error: " + e)
            None
        | Ok src ->
            prepare st true mapText url url src

/// Compile a previously resolved module graph token via RjsInstaller.
let compilePreparedModule (st: ModuleResolverState) (token: int) : int64 =
    let mutable entryOpt : int64 option = None
    for i = 0 to st.PreparedEntries.Count - 1 do
        let (t, va) = st.PreparedEntries.[i]
        if t = token then
            entryOpt <- Some va
            st.PreparedEntries.RemoveAt i
    match entryOpt with
    | Some va -> va
    | None ->
        let mutable gOpt : PreparedModuleGraph option = None
        let mutable i = 0
        while i < st.PreparedGraphs.Count && gOpt = None do
            let (t, g) = st.PreparedGraphs.[i]
            if t = token then
                gOpt <- Some g
                st.PreparedGraphs.RemoveAt i
            else
                i <- i + 1
        match gOpt with
        | None -> 0L
        | Some g ->
            match st.CompileGraph g.CacheEntry g.Modules g.Edges g.EntryIndex with
            | Ok entryVa ->
                if g.CacheEntry then
                    st.CompiledEntries.Add (g.EntryUrl, entryVa)
                entryVa
            | Error e ->
                st.Log ("[ESM] compile error: " + e)
                0L

/// Drain resolved-module records as UTF-8 bytes matching Browser.ImportMap.serializeRecords.
let takeResolvedModulesBytes (st: ModuleResolverState) : byte[] =
    if st.ResolvedModules.Count = 0 then [||]
    else
        let sb = ResizeArray<char>()
        for i = 0 to st.ResolvedModules.Count - 1 do
            let (b, s, d) = st.ResolvedModules.[i]
            for j = 0 to b.Length - 1 do sb.Add b.[j]
            sb.Add '\t'
            for j = 0 to s.Length - 1 do sb.Add s.[j]
            sb.Add '\t'
            for j = 0 to d.Length - 1 do sb.Add d.[j]
            sb.Add '\n'
        st.ResolvedModules.Clear()
        let chars = Array.zeroCreate<char> sb.Count
        for k = 0 to sb.Count - 1 do chars.[k] <- sb.[k]
        utf8Encode (System.String(chars))

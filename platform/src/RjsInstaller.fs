module Platform.RjsInstaller

// ============================================================================
// Unified pure-F# RJS1 session & guest VM table installer.
//
// Shared by BOTH Linux `browser` (App.RjsWorkerClient) and `rbt-os`
// (user/browser/RjsHost.fs) so classic scripts, page scripts, and ES module
// graphs use one exact implementation across platforms.
//
// Zero System.IO, zero Marshal, zero Buffer.BlockCopy, zero reflection.
// Compiles cleanly under .NET, dotnet fsi, and rbtc.
// ============================================================================

open Platform.RjsAbi

let private protoPropHash = -4281576306335601325L // FNV-1a 64-bit of "__proto__"
let private maxPropsPerBlock = 41
let private shapeBlockSize = 1024L
let private shapeHeaderSize = 16L
let private shapeDescSize = 24L
let private icSlotSize = 88L
/// An IC entry that holds no shape (Js.Compile.IcSlots.resetSlotPayload): its low byte is no object tag.
let private icEmptyShapeId = 0xDEADBEEFL
// Allocation cursors in the runtime context.
let private ctxShapeCountVa = 0x500000000000L + 24L
let private ctxIcSlotCountVa = 0x500000000000L + 56L
let private ctxNameTableCountVa = 0x500000000000L + 520L
let private nameEntrySize = 16L
let private codeRegistryBaseVa = 0x530000000000L
let private codeRegistrySlotsVa = 0x530000100000L
let private maxCodeRegistryEntries = 65536L

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private writeI64Le (dst: byte[]) (off: int) (v: int64) : unit =
    writeI32Le dst off (int (v &&& 0xFFFFFFFFL))
    writeI32Le dst (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    uint32 (int buf.[off] &&& 0xFF)
    ||| (uint32 (int buf.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int buf.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int buf.[off + 3] &&& 0xFF) <<< 24)

let private readI32Le (buf: byte[]) (off: int) : int =
    int (readU32Le buf off)

let private readI64Le (buf: byte[]) (off: int) : int64 =
    let lo = uint64 (readU32Le buf off)
    let hi = uint64 (readU32Le buf (off + 4))
    int64 (lo ||| (hi <<< 32))

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let private u64ToHex (v: int64) : string =
    let u = uint64 v
    let buf = Array.zeroCreate<char> 16
    let mutable started = false
    let mutable len = 0
    for shift = 60 downto 0 do
        if shift % 4 = 0 then
            let d = int ((u >>> shift) &&& 0xFUL)
            if d <> 0 || started || shift = 0 then
                started <- true
                buf.[len] <- hexDigit d
                len <- len + 1
    let mutable out = ""
    for i = 0 to len - 1 do
        out <- out + string buf.[i]
    out

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let neg = v < 0L
        let mutable u = if neg then 0UL - uint64 v else uint64 v
        let digits = Array.zeroCreate<char> 20
        let mutable n = 0
        while u > 0UL do
            digits.[n] <- char (48 + int (u % 10UL))
            u <- u / 10UL
            n <- n + 1
        let mutable out = if neg then "-" else ""
        for i = n - 1 downto 0 do
            out <- out + string digits.[i]
        out

let private intToDec (v: int) : string = int64ToDec (int64 v)

/// Platform seam implemented by each host (Linux browser or rbt-os RjsHost).
type RjsHostOps = {
    ReadGuest: int64 -> byte[] -> int -> int -> bool
    WriteGuest: int64 -> byte[] -> int -> int -> bool
    InstallCodeRx: int64 -> byte[] -> Result<int64, string>
    ExchangeRequest: RjsCompileRequest -> Result<RjsCompileResponse, string>
    Log: string -> unit
}

/// Persistent session state matching a single Document VM instance.
type RjsSession = {
    Seed: RjsCompileRequest
    Ops: RjsHostOps
    mutable FirstCompile: bool
    /// Only persistent, single-document transports can retain a seed.
    mutable SentNames: int option
    mutable TierHelpers: RjsWordCacheEntry[]
    /// Hosts with native callbacks arm probes only after all guest writes.
    mutable AfterInstall: (RjsCompileResponse -> unit) option
    mutable CodeVaCursor: int64
    mutable DataVaCursor: int64
    mutable PermFreeCursor: int
    mutable NextFuncIdx: int
    mutable NextSourceId: int
    mutable NextIcSlotIndex: int
    mutable NextSymbolId: int
    mutable NextShapeCounter: int64
    /// The seed's names and every name installed since. The worker keeps no names
    /// between requests: one it is not told about gets a second symbol.
    NameSymbols: ResizeArray<RjsNameSymbolIn>
    /// Base URL recorded for each assigned SourceId (used to resolve relative dynamic import()).
    SourceBases: ResizeArray<int * string>
}

let createSession (seed: RjsCompileRequest) (ops: RjsHostOps) : RjsSession =
    let names = ResizeArray<RjsNameSymbolIn>()
    for i = 0 to seed.NameSymbols.Length - 1 do
        names.Add seed.NameSymbols.[i]
    { Seed = seed
      Ops = ops
      FirstCompile = true
      SentNames = None
      TierHelpers = Array.empty
      AfterInstall = None
      CodeVaCursor = seed.CodeVaCursor
      DataVaCursor = seed.DataVaCursor
      PermFreeCursor = seed.PermFreeCursor
      NextFuncIdx = seed.NextFuncIdx
      NextSourceId = seed.NextSourceId
      NextIcSlotIndex = seed.NextIcSlotIndex
      NextSymbolId = seed.NextSymbolId
      NextShapeCounter = seed.NextShapeCounter
      NameSymbols = names
      SourceBases = ResizeArray<int * string>() }

let private recordSourceBase (sess: RjsSession) (sourceId: int) (baseUrl: string) : unit =
    if sourceId > 0 && baseUrl <> "" then
        let mutable updated = false
        let mutable i = 0
        while i < sess.SourceBases.Count && not updated do
            let (id, _) = sess.SourceBases.[i]
            if id = sourceId then
                sess.SourceBases.[i] <- (sourceId, baseUrl)
                updated <- true
            i <- i + 1
        if not updated then
            sess.SourceBases.Add (sourceId, baseUrl)

/// Return the recorded module base URL for `sourceId` (or "" if unknown).
let lookupSourceBase (sess: RjsSession) (sourceId: int) : string =
    let mutable found = ""
    let mutable i = 0
    while i < sess.SourceBases.Count && found = "" do
        let (id, url) = sess.SourceBases.[i]
        if id = sourceId then found <- url
        i <- i + 1
    found

let private rdGuestI32 (ops: RjsHostOps) (va: int64) : int =
    let b = Array.zeroCreate<byte> 4
    if ops.ReadGuest va b 0 4 then readI32Le b 0 else 0

let private rdGuestI64 (ops: RjsHostOps) (va: int64) : int64 =
    let b = Array.zeroCreate<byte> 8
    if ops.ReadGuest va b 0 8 then readI64Le b 0 else 0L

let private wrGuestI32 (ops: RjsHostOps) (va: int64) (v: int) : bool =
    let b = Array.zeroCreate<byte> 4
    writeI32Le b 0 v
    ops.WriteGuest va b 0 4

let private wrGuestI64 (ops: RjsHostOps) (va: int64) (v: int64) : bool =
    let b = Array.zeroCreate<byte> 8
    writeI64Le b 0 v
    ops.WriteGuest va b 0 8

let private wrGuestBytes (ops: RjsHostOps) (va: int64) (src: byte[]) : bool =
    if src.Length = 0 then true else ops.WriteGuest va src 0 src.Length

/// The text of a string the response placed in PermBytes: [i32 tag=1 | units << 8][UTF-16LE units].
let private nameText (sess: RjsSession) (resp: RjsCompileResponse) (stringBits: int) : string option =
    let off =
        sess.Seed.HeapBaseVa + int64 (uint32 stringBits)
        - sess.Seed.PermBaseVa - int64 sess.PermFreeCursor
    if off < 0L || off + 4L > int64 resp.PermBytes.Length then None
    else
        let header = readI32Le resp.PermBytes (int off)
        let units = int ((uint32 header) >>> 8)
        if (header &&& 0xFF) <> 1 || off + 4L + int64 units * 2L > int64 resp.PermBytes.Length then None
        else
            let chars = Array.zeroCreate<char> units
            for i = 0 to units - 1 do
                let p = int off + 4 + i * 2
                chars.[i] <- char ((int resp.PermBytes.[p] &&& 0xFF) ||| ((int resp.PermBytes.[p + 1] &&& 0xFF) <<< 8))
            Some (System.String(chars))

/// Install a validated RJSP response into the guest VM address space.
/// Handles code (strict W^X), RoData, PermBytes, FuncTable/Meta, IC slots,
/// NameTable/NameMap, and ShapeTable including >41-property overflow blocks.
let installResponse (sess: RjsSession) (resp: RjsCompileResponse) : Result<int64, string> =
    if resp.Status <> StatusOk then
        Error ("status=" + intToDec resp.Status + " msg=" + resp.ErrorMessage)
    elif resp.ImportSlots.Length > 0 then
        // The seed lists every import slot the runtime image fills. Code that binds
        // another one would call through an empty slot.
        Error ("worker code needs import '" + resp.ImportSlots.[0].Key + "', which the runtime image does not have")
    else
        let ops = sess.Ops
        let codeVa = sess.CodeVaCursor
        let mutable ok = true
        let mutable errMsg = ""
        // 1. Install machine code via host W^X seam + update VM code registry.
        let codeLen = if resp.CodeInShm then resp.CodeByteLength else resp.CodeBytes.Length
        if codeLen > 0 then
            match ops.InstallCodeRx codeVa resp.CodeBytes with
            | Error e ->
                ok <- false
                errMsg <- e
            | Ok installedVa ->
                let cnt = rdGuestI64 ops codeRegistryBaseVa
                // A host owning the executable segment may have published
                // the interval itself while installing the bytes.
                let last = codeRegistrySlotsVa + (cnt - 1L) * 16L
                let registered =
                    cnt > 0L && cnt <= maxCodeRegistryEntries &&
                    rdGuestI64 ops last <= installedVa &&
                    rdGuestI64 ops (last + 8L) >= installedVa + int64 codeLen
                if not registered && cnt >= 0L && cnt < maxCodeRegistryEntries then
                    let slotVa = codeRegistrySlotsVa + cnt * 16L
                    wrGuestI64 ops slotVa installedVa |> ignore
                    wrGuestI64 ops (slotVa + 8L) (installedVa + int64 codeLen) |> ignore
                    wrGuestI64 ops codeRegistryBaseVa (cnt + 1L) |> ignore
        // 2. Write RoData and PermBytes.
        if ok && resp.RoDataBytes.Length > 0 then
            if not (wrGuestBytes ops sess.DataVaCursor resp.RoDataBytes) then
                ok <- false
                errMsg <- "RoData writeGuest failed at 0x" + u64ToHex sess.DataVaCursor
        if ok && resp.PermBytes.Length > 0 then
            let permVa = sess.Seed.PermBaseVa + int64 sess.PermFreeCursor
            if not (wrGuestBytes ops permVa resp.PermBytes) then
                ok <- false
                errMsg <- "PermBytes writeGuest failed at 0x" + u64ToHex permVa
        // 3. Patch FuncTable + FuncTableMeta (16B: i32 formal, i32 srcLen, i64 srcVa).
        if ok then
            let mutable i = 0
            while ok && i < resp.FuncSlots.Length do
                let f = resp.FuncSlots.[i]
                let ftVa = sess.Seed.FuncTableBaseVa + int64 f.FtIdx * 8L
                let metaVa = sess.Seed.FuncMetaBaseVa + int64 f.FtIdx * 16L
                let metaBuf = Array.zeroCreate<byte> 16
                writeI32Le metaBuf 0 f.FormalLenFlags
                writeI32Le metaBuf 4 f.SourceLenUnits
                writeI64Le metaBuf 8 f.SourceVa
                if not (wrGuestI64 ops ftVa f.CodeVa) || not (wrGuestBytes ops metaVa metaBuf) then
                    ok <- false
                    errMsg <- "FuncTable patch failed ftIdx=" + intToDec f.FtIdx
                i <- i + 1
        // 4. Patch IC slots (88B each).
        if ok then
            let mutable i = 0
            while ok && i < resp.IcSlots.Length do
                let ic = resp.IcSlots.[i]
                let slotVa = sess.Seed.IcDataBaseVa + int64 ic.SlotIndex * icSlotSize
                let slot = Array.zeroCreate<byte> (int icSlotSize)
                for entry = 0 to 3 do
                    writeI64Le slot (8 + entry * 16) icEmptyShapeId
                writeI32Le slot 72 ic.NameStrBits
                writeI32Le slot 76 ic.NameMagic
                writeI64Le slot 80 ic.PropHash
                wrGuestBytes ops slotVa slot |> ignore
                i <- i + 1
            let curIc = rdGuestI64 ops ctxIcSlotCountVa
            if int64 resp.NewNextIcSlotIndex > curIc then
                wrGuestI64 ops ctxIcSlotCountVa (int64 resp.NewNextIcSlotIndex) |> ignore
        // 5. Install NameSymbols into NameTable and NameMap.
        if ok && resp.NameSymbols.Length > 0 then
            let nameTblBase = rdGuestI64 ops (0x500000000000L + 512L)
            let nameMapBase = rdGuestI64 ops (0x500000000000L + 536L)
            let nameMapCap = rdGuestI64 ops (0x500000000000L + 544L)
            let mask = if nameMapCap > 0L then nameMapCap - 1L else 0L
            let mutable maxSym = rdGuestI64 ops ctxNameTableCountVa
            let mutable i = 0
            while ok && i < resp.NameSymbols.Length do
                let sym = resp.NameSymbols.[i]
                if nameTblBase <> 0L then
                    let entVa = nameTblBase + int64 sym.SymbolId * nameEntrySize
                    let ent = Array.zeroCreate<byte> 16
                    writeI32Le ent 0 sym.StringBits
                    writeI32Le ent 4 sym.Flags
                    writeI64Le ent 8 sym.Hash
                    wrGuestBytes ops entVa ent |> ignore
                if nameMapBase <> 0L && nameMapCap > 0L then
                    let mutable slot = (sym.Hash &&& 0x7FFFFFFFFFFFFFFFL) &&& mask
                    let mutable probes = 0L
                    let mutable placed = false
                    while not placed && probes < nameMapCap do
                        let mVa = nameMapBase + slot * 16L
                        let existingSym = rdGuestI32 ops (mVa + 8L)
                        if existingSym = 0 || existingSym = sym.SymbolId then
                            wrGuestI64 ops mVa sym.Hash |> ignore
                            wrGuestI32 ops (mVa + 8L) sym.SymbolId |> ignore
                            placed <- true
                        else
                            slot <- (slot + 1L) &&& mask
                            probes <- probes + 1L
                match nameText sess resp sym.StringBits with
                | Some name ->
                    sess.NameSymbols.Add
                        { SymbolId = sym.SymbolId; StringBits = sym.StringBits; Hash = sym.Hash; Name = name }
                | None -> ops.Log ("[RJS1] symbol " + intToDec sym.SymbolId + " has no name in PermBytes")
                if int64 (sym.SymbolId + 1) > maxSym then
                    maxSym <- int64 (sym.SymbolId + 1)
                i <- i + 1
            wrGuestI64 ops ctxNameTableCountVa maxSym |> ignore
        // 6. Install Shapes + ShapeProps (including >41-property overflow blocks).
        if ok && resp.Shapes.Length > 0 then
            let shapeBase = sess.Seed.ShapeTableBaseVa
            let mutable maxShape = rdGuestI64 ops ctxShapeCountVa
            let overflowStarts = Array.zeroCreate<int> resp.Shapes.Length
            let mutable totalEntries = int maxShape
            if int resp.NewNextShapeCounter > totalEntries then
                totalEntries <- int resp.NewNextShapeCounter
            for i = 0 to resp.Shapes.Length - 1 do
                let sh = resp.Shapes.[i]
                let endIdx = sh.TableIndex + 1
                if endIdx > totalEntries then totalEntries <- endIdx
            for i = 0 to resp.Shapes.Length - 1 do
                let sh = resp.Shapes.[i]
                if sh.PropCount > maxPropsPerBlock then
                    let overflowCount = (sh.PropCount - 1) / maxPropsPerBlock
                    if sh.OverflowStart > 0 then
                        overflowStarts.[i] <- sh.OverflowStart
                        let endOv = sh.OverflowStart + overflowCount
                        if endOv > totalEntries then totalEntries <- endOv
                    else
                        overflowStarts.[i] <- totalEntries
                        totalEntries <- totalEntries + overflowCount
            let mutable i = 0
            while ok && i < resp.Shapes.Length do
                let sh = resp.Shapes.[i]
                let first = sh.FirstPropIdx
                let mutable flags = sh.Flags
                for k = 0 to sh.PropCount - 1 do
                    if first + k < resp.ShapeProps.Length && resp.ShapeProps.[first + k].NameHash = protoPropHash then
                        flags <- flags ||| 0x800
                // JsObjectHeader is five words aligned to 8 bytes. Properties
                // live in a separate array regardless of the public slot count.
                let objSize = 24
                let mainVa = shapeBase + int64 sh.TableIndex * shapeBlockSize
                let hdr = Array.zeroCreate<byte> 16
                writeI32Le hdr 0 sh.PropCount
                writeI32Le hdr 4 objSize
                writeI32Le hdr 8 flags
                writeI32Le hdr 12 0
                wrGuestBytes ops mainVa hdr |> ignore
                let mutable curBlockVa = mainVa
                let mutable slotInBlock = 0
                let mutable nextOvIdx = overflowStarts.[i]
                let mutable k = 0
                while k < sh.PropCount && (first + k) < resp.ShapeProps.Length do
                    if slotInBlock >= maxPropsPerBlock then
                        let ovVa = shapeBase + int64 nextOvIdx * shapeBlockSize
                        nextOvIdx <- nextOvIdx + 1
                        let link = Array.zeroCreate<byte> 24
                        writeI64Le link 0 ovVa
                        writeI32Le link 8 0xFFFF
                        wrGuestBytes ops (curBlockVa + shapeHeaderSize + int64 maxPropsPerBlock * shapeDescSize) link |> ignore
                        let zeroHdr = Array.zeroCreate<byte> 16
                        wrGuestBytes ops ovVa zeroHdr |> ignore
                        curBlockVa <- ovVa
                        slotInBlock <- 0
                    let p = resp.ShapeProps.[first + k]
                    let d = Array.zeroCreate<byte> 24
                    writeI64Le d 0 p.NameHash
                    writeI32Le d 8 p.SlotIndex
                    writeI32Le d 12 p.NameStrBits
                    writeI32Le d 16 p.NameSymbol
                    writeI32Le d 20 0
                    wrGuestBytes ops (curBlockVa + shapeHeaderSize + int64 slotInBlock * shapeDescSize) d |> ignore
                    slotInBlock <- slotInBlock + 1
                    k <- k + 1
                if sh.TableIndex + 1 > int maxShape then
                    maxShape <- int64 (sh.TableIndex + 1)
                i <- i + 1
            if int64 totalEntries > maxShape then maxShape <- int64 totalEntries
            wrGuestI64 ops ctxShapeCountVa maxShape |> ignore
        if not ok then
            Error errMsg
        else
            sess.CodeVaCursor <- (codeVa + int64 codeLen + 4095L) &&& (~~~4095L)
            sess.DataVaCursor <- (sess.DataVaCursor + int64 resp.RoDataBytes.Length + 7L) &&& (~~~7L)
            sess.PermFreeCursor <- resp.NewPermFreeCursor
            sess.NextFuncIdx <- resp.NewNextFuncIdx
            sess.NextSourceId <- resp.NewNextSourceId
            sess.NextIcSlotIndex <- resp.NewNextIcSlotIndex
            sess.NextSymbolId <- resp.NewNextSymbolId
            sess.NextShapeCounter <- resp.NewNextShapeCounter
            if resp.WordCache.Length > 0 then
                sess.TierHelpers <- Array.append sess.TierHelpers resp.WordCache
            match sess.AfterInstall with
            | Some arm -> arm resp
            | None -> ()
            ops.Log (
                "[RJS1] compiled code=" + intToDec codeLen +
                (if resp.CodeInShm then "B(shm)" else "B") +
                " rodata=" + intToDec resp.RoDataBytes.Length +
                "B perm=" + intToDec resp.PermBytes.Length +
                "B funcs=" + intToDec resp.FuncSlots.Length +
                " shapes=" + intToDec resp.Shapes.Length +
                " syms=" + intToDec resp.NameSymbols.Length +
                " exports=" + intToDec resp.ModuleExports.Length +
                " entry=0x" + u64ToHex resp.EntryVa)
            Ok resp.EntryVa

let makeRequest (sess: RjsSession) (kind: int) (extraFlags: int) (mods: RjsModuleEntry[]) (edges: RjsModuleEdge[]) (entryIdx: int) =
    // The VM allocates between two compiles: every new object layout takes a shape-table
    // entry. A cursor from the seed or from the last response would hand entries that are
    // in use to the worker, and the install would overwrite the shapes of live objects.
    // The live count also covers the overflow blocks that installResponse placed itself.
    let liveShapes = rdGuestI64 sess.Ops ctxShapeCountVa
    if liveShapes > sess.NextShapeCounter then sess.NextShapeCounter <- liveShapes
    let liveIcSlots = int (rdGuestI64 sess.Ops ctxIcSlotCountVa)
    if liveIcSlots > sess.NextIcSlotIndex then sess.NextIcSlotIndex <- liveIcSlots
    let liveSymbols = int (rdGuestI64 sess.Ops ctxNameTableCountVa)
    if liveSymbols > sess.NextSymbolId then sess.NextSymbolId <- liveSymbols
    let delta = sess.SentNames.IsSome && not sess.FirstCompile
    let reqFlags = (if sess.FirstCompile then ReqFlagResetCaches elif delta then ReqFlagSeedDelta else 0) ||| extraFlags
    let names =
        if delta then
            let start = sess.SentNames.Value
            Array.init (sess.NameSymbols.Count - start) (fun i -> sess.NameSymbols.[start + i])
        else sess.NameSymbols.ToArray()
    let req : RjsCompileRequest = {
        sess.Seed with
            Kind = kind
            Flags = reqFlags
            CodeVaCursor = sess.CodeVaCursor
            DataVaCursor = sess.DataVaCursor
            PermFreeCursor = sess.PermFreeCursor
            NextFuncIdx = sess.NextFuncIdx
            NextSourceId = sess.NextSourceId
            NextIcSlotIndex = sess.NextIcSlotIndex
            NextSymbolId = sess.NextSymbolId
            NextShapeCounter = sess.NextShapeCounter
            NameSymbols = names
            Builtins = if delta then Array.empty else sess.Seed.Builtins
            ImportSlots = if delta then Array.empty else sess.Seed.ImportSlots
            WordCache = if kind = KindTierSite then sess.TierHelpers else sess.Seed.WordCache
            Modules = mods
            Edges = edges
            EntryModuleIndex = entryIdx
    }
    req

let private compileRequest sess kind extraFlags mods edges entryIdx =
    let req = makeRequest sess kind extraFlags mods edges entryIdx
    match sess.Ops.ExchangeRequest req with
    | Error e -> Error e
    | Ok resp ->
        sess.FirstCompile <- false
        if sess.SentNames.IsSome then sess.SentNames <- Some sess.NameSymbols.Count
        installResponse sess resp

/// A lazy body is identified by its already-installed function slot.
let compileLazyBody sess ftIdx =
    compileRequest sess KindLazyFunctionBody 0 [||] [||] ftIdx
let compileClassicScript (sess: RjsSession) (url: string) (srcUtf8: byte[]) : Result<int64, string> =
    let sid = sess.NextSourceId
    recordSourceBase sess sid url
    let mods = [| { Url = url; BaseUrl = url; SourceUtf8 = srcUtf8; SourceId = sid; ShmSourceOffset = 0; ShmSourceLength = 0 } |]
    compileRequest sess KindClassicScript 0 mods [||] 0

let compilePageScript (sess: RjsSession) (url: string) (srcUtf8: byte[]) : Result<int64, string> =
    let sid = sess.NextSourceId
    recordSourceBase sess sid url
    let mods = [| { Url = url; BaseUrl = url; SourceUtf8 = srcUtf8; SourceId = sid; ShmSourceOffset = 0; ShmSourceLength = 0 } |]
    compileRequest sess KindPageScript 0 mods [||] 0

let compileModuleGraph (sess: RjsSession) (cacheEntry: bool) (mods: RjsModuleEntry[]) (edges: RjsModuleEdge[]) (entryIdx: int) : Result<int64, string> =
    let flags = if cacheEntry then ReqFlagCacheEntry else 0
    let numbered = Array.zeroCreate<RjsModuleEntry> mods.Length
    for i = 0 to mods.Length - 1 do
        let m = mods.[i]
        let sid = if m.SourceId > 0 then m.SourceId else sess.NextSourceId + i
        recordSourceBase sess sid (if m.BaseUrl <> "" then m.BaseUrl else m.Url)
        numbered.[i] <- { m with SourceId = sid }
    compileRequest sess KindEsModuleGraph flags numbered edges entryIdx

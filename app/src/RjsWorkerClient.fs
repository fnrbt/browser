module App.RjsWorkerClient

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text

// ============================================================================
// RJS1 Flat Little-Endian Binary ABI (v1)
// Byte-for-byte mirror of rbt-compiler/js/CompilerWorker/RjsAbi.fs
// ============================================================================

[<Literal>]
let private RequestMagic = 0x52534A52u // "RJSR"

[<Literal>]
let private ResponseMagic = 0x50534A52u // "RJSP"

[<Literal>]
let private AbiVersion = 1u

[<Literal>]
let private RequestHeaderSize = 272

[<Literal>]
let private ResponseHeaderSize = 208

// Request kinds
[<Literal>]
let private KindClassicScript = 0u
[<Literal>]
let private KindPageScript = 1u
[<Literal>]
let private KindEsModuleGraph = 2u

// Request flags
[<Literal>]
let private ReqFlagCacheEntry = 2u
[<Literal>]
let private ReqFlagFailOnUnsupported = 16u
[<Literal>]
let private ReqFlagResetCaches = 64u

// Response status codes
[<Literal>]
let private StatusOk = 0u

// Target architectures
[<Literal>]
let private ArchX86_64 = 0u
[<Literal>]
let private ArchArm64 = 1u

// Record sizes (bytes)
[<Literal>]
let private ModuleEntrySize = 32
[<Literal>]
let private ModuleEdgeSize = 16
[<Literal>]
let private BuiltinEntrySize = 24
[<Literal>]
let private ImportSlotEntrySize = 16
[<Literal>]
let private NameSymbolInSize = 24
[<Literal>]
let private WordCacheEntrySize = 16
[<Literal>]
let private GlobalIcEntrySize = 16

[<Literal>]
let private RelocSize = 24
[<Literal>]
let private FuncSlotPatchSize = 32
[<Literal>]
let private NameSymbolOutSize = 24
[<Literal>]
let private IcSlotPatchSize = 24
[<Literal>]
let private ShapeHeaderPatchSize = 32
[<Literal>]
let private ShapePropPatchSize = 24
[<Literal>]
let private LazyStubMetaSize = 32
[<Literal>]
let private CodeBlockPosSize = 24
[<Literal>]
let private PosEntrySize = 16
[<Literal>]
let private ModuleExportSize = 24

[<Literal>]
let private DefaultWorkerPath = "/home/dave/Dev/rbt-os/.cache/dotnet-aot-musl/rjs-linux-x64/Js.CompilerWorker"

[<Literal>]
let private RoDataSlabSize = 64 * 1024 * 1024

[<Literal>]
let private RoDataMinHeadroom = 1024 * 1024

[<Literal>]
let private MaxNameTableEntries = 4194304

[<Literal>]
let private MaxNameMapEntries = 4194304

// Public module input types for ES module graph compilation.
type ModuleInput = {
    Url: string
    BaseUrl: string
    Source: string
}

type ModuleEdgeInput = {
    ImporterIdx: int
    TargetIdx: int
    Specifier: string
}

type CompileStats = {
    CodeBytes: int
    RoDataBytes: int
    PermBytes: int
    FuncSlots: int
    NameSymbols: int
    IcSlots: int
    Shapes: int
    ShapeProps: int
    Relocs: int
    ResetCachesSent: bool
    EntryVa: uint64
}

// Wire types (mirroring RjsAbi.fs)
type private RjsModuleEntry = {
    Url: string
    BaseUrl: string
    SourceUtf8: byte[]
    SourceId: uint32
}

type private RjsModuleEdge = {
    ImporterIdx: uint32
    TargetIdx: uint32
    Specifier: string
}

type private RjsBuiltinEntry = {
    Name: string
    Flags: uint32
    AddressVa: uint64
}

type private RjsImportSlotEntry = {
    Key: string
    SlotIndex: uint32
}

type private RjsNameSymbolIn = {
    SymbolId: uint32
    StringBits: uint32
    Hash: int64
    Name: string
}

type private RjsWordCacheEntry = {
    WordKey: uint64
    WordVa: uint64
}

type private RjsGlobalIcEntry = {
    Name: string
    IcSlotVa: uint64
}

type private RjsCompileRequest = {
    Kind: uint32
    Flags: uint32
    TargetArch: uint32
    CodeVaCursor: uint64
    DataVaCursor: uint64
    HeapBaseVa: uint64
    PermBaseVa: uint64
    PermFreeCursor: uint32
    NextFuncIdx: uint32
    NextSourceId: uint32
    NextIcSlotIndex: uint32
    NextShapeCounter: uint64
    FuncTableBaseVa: uint64
    FuncMetaBaseVa: uint64
    ActivationCountVa: uint64
    IcDataBaseVa: uint64
    ShapeTableBaseVa: uint64
    ImportTableBaseVa: uint64
    GlobalLexicalEpochVa: uint64
    IcSlowGetVa: uint64
    TypeErrorThrowVa: uint64
    GcTrampolineVa: uint64
    TypeErrorDiagBaseVa: uint64
    ComputedKeyWriteFlagVa: uint64
    TypedArrayFastCacheVa: uint64
    NextSymbolId: uint32
    EntryModuleIndex: uint32
    Modules: RjsModuleEntry[]
    Edges: RjsModuleEdge[]
    Builtins: RjsBuiltinEntry[]
    ImportSlots: RjsImportSlotEntry[]
    NameSymbols: RjsNameSymbolIn[]
    WordCache: RjsWordCacheEntry[]
    GlobalIcs: RjsGlobalIcEntry[]
}

type private RjsReloc = {
    SiteKind: byte
    TargetKind: byte
    CodeOffset: uint32
    TargetValue: uint64
}

type private RjsFuncSlotPatch = {
    FtIdx: uint32
    FormalLenFlags: int32
    CodeVa: uint64
    SourceLenUnits: uint32
    SourceVa: uint64
}

type private RjsNameSymbolOut = {
    SymbolId: uint32
    StringBits: uint32
    Hash: int64
    Flags: uint32
}

type private RjsIcSlotPatch = {
    SlotIndex: uint32
    NameMagic: uint32
    NameStrBits: uint32
    PropHash: int64
}

type private RjsShapeHeaderPatch = {
    ShapeId: int64
    TableIndex: uint32
    Flags: uint32
    SlotCount: uint32
    PropCount: uint32
    FirstPropIdx: uint32
    OverflowStart: uint32
}

type private RjsShapePropPatch = {
    NameHash: int64
    SlotIndex: int32
    NameStrBits: uint32
    NameSymbol: int32
}

type private RjsLazyStubMeta = {
    FtIdx: uint32
    SourceId: uint32
    SourceStart: uint32
    SourceEnd: uint32
    Flags: uint32
    Name: string
    StubCodeOffset: uint32
}

type private RjsCodeBlockPos = {
    StartVa: uint64
    Length: uint32
    Name: string
    FirstPosIdx: uint32
}

type private RjsPosEntry = {
    CodeOffset: uint32
    SourceId: uint32
    Line: uint32
    Column: uint32
}

type private RjsModuleExport = {
    ModuleIdx: uint32
    ExtName: string
    LocalName: string
}

type private RjsCompileResponse = {
    Status: uint32
    ErrorMessage: string
    UnsupportedCount: uint32
    WordCount: uint32
    EntryVa: uint64
    EntryCodeOffset: uint32
    NewPermFreeCursor: uint32
    NewNextFuncIdx: uint32
    NewNextSourceId: uint32
    NewNextIcSlotIndex: uint32
    NewNextSymbolId: uint32
    NewNextShapeCounter: uint64
    CodeBytes: byte[]
    RoDataBytes: byte[]
    PermBytes: byte[]
    Relocs: RjsReloc[]
    FuncSlots: RjsFuncSlotPatch[]
    NameSymbols: RjsNameSymbolOut[]
    IcSlots: RjsIcSlotPatch[]
    Shapes: RjsShapeHeaderPatch[]
    ShapeProps: RjsShapePropPatch[]
    ImportSlots: RjsImportSlotEntry[]
    WordCache: RjsWordCacheEntry[]
    GlobalIcs: RjsGlobalIcEntry[]
    LazyStubs: RjsLazyStubMeta[]
    CodeBlocks: RjsCodeBlockPos[]
    PosEntries: RjsPosEntry[]
    ModuleExports: RjsModuleExport[]
}

// ============================================================================
// Low-level LE binary codec
// ============================================================================

let private align8 (n: int) : int = (n + 7) &&& (~~~7)
let private align16 (n: int) : int = (n + 15) &&& (~~~15)

let private writeU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeU64 (buf: byte[]) (off: int) (v: uint64) =
    writeU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32 buf (off + 4) (uint32 (v >>> 32))

let private writeI64 (buf: byte[]) (off: int) (v: int64) =
    writeU64 buf off (uint64 v)

let private readU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private readI32 (buf: byte[]) (off: int) : int32 =
    int32 (readU32 buf off)

let private readU64 (buf: byte[]) (off: int) : uint64 =
    uint64 (readU32 buf off) ||| (uint64 (readU32 buf (off + 4)) <<< 32)

let private readI64 (buf: byte[]) (off: int) : int64 =
    int64 (readU64 buf off)

type private StringPool() =
    let bytes = ResizeArray<byte>()
    member _.AddBytes(data: byte[]) : struct (uint32 * uint32) =
        let src = if isNull data then Array.empty else data
        let off = uint32 bytes.Count
        if src.Length > 0 then bytes.AddRange(src)
        struct (off, uint32 src.Length)
    member this.AddString(s: string) : struct (uint32 * uint32) =
        if String.IsNullOrEmpty s then struct (0u, 0u)
        else this.AddBytes(Encoding.UTF8.GetBytes s)
    member _.ToArray() : byte[] = bytes.ToArray()

let private allocSection (cursor: byref<int>) (count: int) (recSize: int) : uint32 =
    if count <= 0 then 0u
    else
        cursor <- align8 cursor
        let off = uint32 cursor
        cursor <- cursor + count * recSize
        off

let private allocBlob (cursor: byref<int>) (len: int) : uint32 =
    if len <= 0 then 0u
    else
        cursor <- align8 cursor
        let off = uint32 cursor
        cursor <- cursor + len
        off

let private checkSection (bufLen: int) (headerSize: int) (secOff: uint32) (secCount: uint32) (recSize: int) (label: string) : Result<struct (int * int), string> =
    if secCount = 0u then
        if secOff = 0u then Ok (struct (0, 0))
        elif uint64 secOff > uint64 bufLen || uint64 secOff < uint64 headerSize then
            Error (label + ": invalid offset for empty section")
        else Ok (struct (int secOff, 0))
    else
        let off64 = uint64 secOff
        let bytes64 = uint64 secCount * uint64 recSize
        if (off64 &&& 7UL) <> 0UL then Error (label + ": section offset not 8-byte aligned")
        elif off64 < uint64 headerSize || off64 > uint64 bufLen then Error (label + ": section offset out of bounds")
        elif bytes64 > uint64 bufLen - off64 then Error (label + ": section length overflows buffer")
        elif uint64 secCount > uint64 Int32.MaxValue then Error (label + ": section count overflows int32")
        else Ok (struct (int off64, int secCount))

let private checkBlob (bufLen: int) (headerSize: int) (secOff: uint32) (secLen: uint32) (label: string) : Result<struct (int * int), string> =
    if secLen = 0u then
        if secOff = 0u then Ok (struct (0, 0))
        elif uint64 secOff > uint64 bufLen || uint64 secOff < uint64 headerSize then
            Error (label + ": invalid offset for empty blob")
        else Ok (struct (int secOff, 0))
    else
        let off64 = uint64 secOff
        let len64 = uint64 secLen
        if (off64 &&& 7UL) <> 0UL then Error (label + ": blob offset not 8-byte aligned")
        elif off64 < uint64 headerSize || off64 > uint64 bufLen then Error (label + ": blob offset out of bounds")
        elif len64 > uint64 bufLen - off64 then Error (label + ": blob length overflows buffer")
        else Ok (struct (int off64, int len64))

let private readSliceStr (buf: byte[]) (strBase: int) (strLen: int) (relOff: uint32) (len: uint32) (label: string) : Result<string, string> =
    if len = 0u then Ok ""
    else
        let o = uint64 relOff
        let l = uint64 len
        if o > uint64 strLen || l > uint64 strLen - o then
            Error (label + ": string slice out of bounds")
        else
            Ok (Encoding.UTF8.GetString(buf, strBase + int o, int l))

let private encodeRequest (req: RjsCompileRequest) : byte[] =
    let pool = StringPool()
    let mods = req.Modules
    let edges = req.Edges
    let builtins = req.Builtins
    let imports = req.ImportSlots
    let syms = req.NameSymbols
    let words = req.WordCache
    let gics = req.GlobalIcs

    let modStrs = mods |> Array.map (fun m ->
        struct (pool.AddString m.Url, pool.AddString m.BaseUrl, pool.AddBytes m.SourceUtf8))
    let edgeStrs = edges |> Array.map (fun e -> pool.AddString e.Specifier)
    let builtinStrs = builtins |> Array.map (fun b -> pool.AddString b.Name)
    let importStrs = imports |> Array.map (fun imp -> pool.AddString imp.Key)
    let symStrs = syms |> Array.map (fun s -> pool.AddString s.Name)
    let gicStrs = gics |> Array.map (fun g -> pool.AddString g.Name)
    let strBytes = pool.ToArray()

    let mutable cur = RequestHeaderSize
    let modsOff = allocSection &cur mods.Length ModuleEntrySize
    let edgesOff = allocSection &cur edges.Length ModuleEdgeSize
    let builtinsOff = allocSection &cur builtins.Length BuiltinEntrySize
    let importsOff = allocSection &cur imports.Length ImportSlotEntrySize
    let symsOff = allocSection &cur syms.Length NameSymbolInSize
    let wordsOff = allocSection &cur words.Length WordCacheEntrySize
    let gicsOff = allocSection &cur gics.Length GlobalIcEntrySize
    let stringsOff = allocBlob &cur strBytes.Length
    let totalBytes = align8 cur

    let buf = Array.zeroCreate<byte> totalBytes
    writeU32 buf 0x00 RequestMagic
    writeU32 buf 0x04 AbiVersion
    writeU32 buf 0x08 (uint32 totalBytes)
    writeU32 buf 0x0C req.Kind
    writeU32 buf 0x10 req.Flags
    writeU32 buf 0x14 req.TargetArch
    writeU64 buf 0x18 req.CodeVaCursor
    writeU64 buf 0x20 req.DataVaCursor
    writeU64 buf 0x28 req.HeapBaseVa
    writeU64 buf 0x30 req.PermBaseVa
    writeU32 buf 0x38 req.PermFreeCursor
    writeU32 buf 0x3C req.NextFuncIdx
    writeU32 buf 0x40 req.NextSourceId
    writeU32 buf 0x44 req.NextIcSlotIndex
    writeU64 buf 0x48 req.NextShapeCounter
    writeU64 buf 0x50 req.FuncTableBaseVa
    writeU64 buf 0x58 req.FuncMetaBaseVa
    writeU64 buf 0x60 req.ActivationCountVa
    writeU64 buf 0x68 req.IcDataBaseVa
    writeU64 buf 0x70 req.ShapeTableBaseVa
    writeU64 buf 0x78 req.ImportTableBaseVa
    writeU64 buf 0x80 req.GlobalLexicalEpochVa
    writeU64 buf 0x88 req.IcSlowGetVa
    writeU64 buf 0x90 req.TypeErrorThrowVa
    writeU64 buf 0x98 req.GcTrampolineVa
    writeU64 buf 0xA0 req.TypeErrorDiagBaseVa
    writeU64 buf 0xA8 req.ComputedKeyWriteFlagVa
    writeU64 buf 0xB0 req.TypedArrayFastCacheVa
    writeU32 buf 0xB8 req.NextSymbolId
    writeU32 buf 0xBC req.EntryModuleIndex
    writeU32 buf 0xC0 modsOff
    writeU32 buf 0xC4 (uint32 mods.Length)
    writeU32 buf 0xC8 edgesOff
    writeU32 buf 0xCC (uint32 edges.Length)
    writeU32 buf 0xD0 builtinsOff
    writeU32 buf 0xD4 (uint32 builtins.Length)
    writeU32 buf 0xD8 importsOff
    writeU32 buf 0xDC (uint32 imports.Length)
    writeU32 buf 0xE0 symsOff
    writeU32 buf 0xE4 (uint32 syms.Length)
    writeU32 buf 0xE8 wordsOff
    writeU32 buf 0xEC (uint32 words.Length)
    writeU32 buf 0xF0 gicsOff
    writeU32 buf 0xF4 (uint32 gics.Length)
    writeU32 buf 0xF8 stringsOff
    writeU32 buf 0xFC (uint32 strBytes.Length)
    writeU64 buf 0x100 0UL
    writeU64 buf 0x108 0UL

    for i = 0 to mods.Length - 1 do
        let p = int modsOff + i * ModuleEntrySize
        let struct (struct (uO, uL), struct (bO, bL), struct (sO, sL)) = modStrs.[i]
        writeU32 buf p uO
        writeU32 buf (p + 4) uL
        writeU32 buf (p + 8) bO
        writeU32 buf (p + 12) bL
        writeU32 buf (p + 16) sO
        writeU32 buf (p + 20) sL
        writeU32 buf (p + 24) mods.[i].SourceId
        writeU32 buf (p + 28) 0u

    for i = 0 to edges.Length - 1 do
        let p = int edgesOff + i * ModuleEdgeSize
        let struct (sO, sL) = edgeStrs.[i]
        writeU32 buf p edges.[i].ImporterIdx
        writeU32 buf (p + 4) edges.[i].TargetIdx
        writeU32 buf (p + 8) sO
        writeU32 buf (p + 12) sL

    for i = 0 to builtins.Length - 1 do
        let p = int builtinsOff + i * BuiltinEntrySize
        let struct (nO, nL) = builtinStrs.[i]
        writeU32 buf p nO
        writeU32 buf (p + 4) nL
        writeU32 buf (p + 8) builtins.[i].Flags
        writeU32 buf (p + 12) 0u
        writeU64 buf (p + 16) builtins.[i].AddressVa

    for i = 0 to imports.Length - 1 do
        let p = int importsOff + i * ImportSlotEntrySize
        let struct (kO, kL) = importStrs.[i]
        writeU32 buf p kO
        writeU32 buf (p + 4) kL
        writeU32 buf (p + 8) imports.[i].SlotIndex
        writeU32 buf (p + 12) 0u

    for i = 0 to syms.Length - 1 do
        let p = int symsOff + i * NameSymbolInSize
        let struct (nO, nL) = symStrs.[i]
        writeU32 buf p syms.[i].SymbolId
        writeU32 buf (p + 4) syms.[i].StringBits
        writeI64 buf (p + 8) syms.[i].Hash
        writeU32 buf (p + 16) nO
        writeU32 buf (p + 20) nL

    for i = 0 to words.Length - 1 do
        let p = int wordsOff + i * WordCacheEntrySize
        writeU64 buf p words.[i].WordKey
        writeU64 buf (p + 8) words.[i].WordVa

    for i = 0 to gics.Length - 1 do
        let p = int gicsOff + i * GlobalIcEntrySize
        let struct (nO, nL) = gicStrs.[i]
        writeU32 buf p nO
        writeU32 buf (p + 4) nL
        writeU64 buf (p + 8) gics.[i].IcSlotVa

    if strBytes.Length > 0 then
        Buffer.BlockCopy(strBytes, 0, buf, int stringsOff, strBytes.Length)
    buf

let private decodeResponse (buf: byte[]) : Result<RjsCompileResponse, string> =
    if isNull buf || buf.Length < ResponseHeaderSize then
        Error "RJSP: buffer truncated (< 208 bytes)"
    elif readU32 buf 0x00 <> ResponseMagic then
        Error "RJSP: bad magic"
    elif readU32 buf 0x04 <> AbiVersion then
        Error "RJSP: unsupported ABI version"
    else
        let total = readU32 buf 0x08
        if uint64 total < uint64 ResponseHeaderSize || uint64 total > uint64 buf.Length then
            Error "RJSP: totalBytes out of bounds"
        else
            let tLen = int total
            let checks = [|
                checkBlob    tLen ResponseHeaderSize (readU32 buf 0x48) (readU32 buf 0x4C) "code"
                checkBlob    tLen ResponseHeaderSize (readU32 buf 0x50) (readU32 buf 0x54) "roData"
                checkBlob    tLen ResponseHeaderSize (readU32 buf 0x58) (readU32 buf 0x5C) "perm"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x60) (readU32 buf 0x64) RelocSize "relocs"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x68) (readU32 buf 0x6C) FuncSlotPatchSize "funcSlots"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x70) (readU32 buf 0x74) NameSymbolOutSize "nameSymbols"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x78) (readU32 buf 0x7C) IcSlotPatchSize "icSlots"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x80) (readU32 buf 0x84) ShapeHeaderPatchSize "shapes"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x88) (readU32 buf 0x8C) ShapePropPatchSize "shapeProps"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x90) (readU32 buf 0x94) ImportSlotEntrySize "importSlots"
                checkSection tLen ResponseHeaderSize (readU32 buf 0x98) (readU32 buf 0x9C) WordCacheEntrySize "wordCache"
                checkSection tLen ResponseHeaderSize (readU32 buf 0xA0) (readU32 buf 0xA4) GlobalIcEntrySize "globalIcs"
                checkSection tLen ResponseHeaderSize (readU32 buf 0xA8) (readU32 buf 0xAC) LazyStubMetaSize "lazyStubs"
                checkSection tLen ResponseHeaderSize (readU32 buf 0xB0) (readU32 buf 0xB4) CodeBlockPosSize "codeBlocks"
                checkSection tLen ResponseHeaderSize (readU32 buf 0xB8) (readU32 buf 0xBC) PosEntrySize "posEntries"
                checkSection tLen ResponseHeaderSize (readU32 buf 0xC0) (readU32 buf 0xC4) ModuleExportSize "moduleExports"
                checkBlob    tLen ResponseHeaderSize (readU32 buf 0xC8) (readU32 buf 0xCC) "strings"
            |]
            let mutable firstErr : string option = None
            for c in checks do
                match c with
                | Error e when firstErr.IsNone -> firstErr <- Some ("RJSP: " + e)
                | _ -> ()
            match firstErr with
            | Some e -> Error e
            | None ->
                let unwrap = function Ok v -> v | Error _ -> struct (0, 0)
                let struct (codeO, codeL) = unwrap checks.[0]
                let struct (roO, roL) = unwrap checks.[1]
                let struct (permO, permL) = unwrap checks.[2]
                let struct (relocsO, relocsN) = unwrap checks.[3]
                let struct (funcsO, funcsN) = unwrap checks.[4]
                let struct (symsO, symsN) = unwrap checks.[5]
                let struct (icsO, icsN) = unwrap checks.[6]
                let struct (shapesO, shapesN) = unwrap checks.[7]
                let struct (spropsO, spropsN) = unwrap checks.[8]
                let struct (importsO, importsN) = unwrap checks.[9]
                let struct (wordsO, wordsN) = unwrap checks.[10]
                let struct (gicsO, gicsN) = unwrap checks.[11]
                let struct (stubsO, stubsN) = unwrap checks.[12]
                let struct (blocksO, blocksN) = unwrap checks.[13]
                let struct (possO, possN) = unwrap checks.[14]
                let struct (expsO, expsN) = unwrap checks.[15]
                let struct (strBase, strLen) = unwrap checks.[16]

                let copyBlob off len =
                    if len = 0 then Array.empty
                    else
                        let dst = Array.zeroCreate<byte> len
                        Buffer.BlockCopy(buf, off, dst, 0, len)
                        dst

                let mutable err : string option = None
                let errMsg =
                    match readSliceStr buf strBase strLen (readU32 buf 0x10) (readU32 buf 0x14) "error" with
                    | Ok s -> s
                    | Error e -> err <- Some ("RJSP: " + e); ""

                let relocs = Array.init relocsN (fun i ->
                    let p = relocsO + i * RelocSize
                    { SiteKind = buf.[p]; TargetKind = buf.[p + 1]; CodeOffset = readU32 buf (p + 4); TargetValue = readU64 buf (p + 8) })
                let funcs = Array.init funcsN (fun i ->
                    let p = funcsO + i * FuncSlotPatchSize
                    { FtIdx = readU32 buf p; FormalLenFlags = readI32 buf (p + 4); CodeVa = readU64 buf (p + 8); SourceLenUnits = readU32 buf (p + 16); SourceVa = readU64 buf (p + 24) })
                let syms = Array.init symsN (fun i ->
                    let p = symsO + i * NameSymbolOutSize
                    { SymbolId = readU32 buf p; StringBits = readU32 buf (p + 4); Hash = readI64 buf (p + 8); Flags = readU32 buf (p + 16) })
                let ics = Array.init icsN (fun i ->
                    let p = icsO + i * IcSlotPatchSize
                    { SlotIndex = readU32 buf p; NameMagic = readU32 buf (p + 4); NameStrBits = readU32 buf (p + 8); PropHash = readI64 buf (p + 16) })
                let shapes = Array.init shapesN (fun i ->
                    let p = shapesO + i * ShapeHeaderPatchSize
                    { ShapeId = readI64 buf p; TableIndex = readU32 buf (p + 8); Flags = readU32 buf (p + 12); SlotCount = readU32 buf (p + 16); PropCount = readU32 buf (p + 20); FirstPropIdx = readU32 buf (p + 24); OverflowStart = readU32 buf (p + 28) })
                let sprops = Array.init spropsN (fun i ->
                    let p = spropsO + i * ShapePropPatchSize
                    { NameHash = readI64 buf p; SlotIndex = readI32 buf (p + 8); NameStrBits = readU32 buf (p + 12); NameSymbol = readI32 buf (p + 16) })

                let imports = Array.zeroCreate<RjsImportSlotEntry> importsN
                let mutable i = 0
                while i < importsN && err.IsNone do
                    let p = importsO + i * ImportSlotEntrySize
                    match readSliceStr buf strBase strLen (readU32 buf p) (readU32 buf (p + 4)) "importSlot.key" with
                    | Ok k -> imports.[i] <- { Key = k; SlotIndex = readU32 buf (p + 8) }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let words = Array.init wordsN (fun j ->
                    let p = wordsO + j * WordCacheEntrySize
                    { WordKey = readU64 buf p; WordVa = readU64 buf (p + 8) })

                let gics = Array.zeroCreate<RjsGlobalIcEntry> gicsN
                i <- 0
                while i < gicsN && err.IsNone do
                    let p = gicsO + i * GlobalIcEntrySize
                    match readSliceStr buf strBase strLen (readU32 buf p) (readU32 buf (p + 4)) "globalIc.name" with
                    | Ok nm -> gics.[i] <- { Name = nm; IcSlotVa = readU64 buf (p + 8) }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let stubs = Array.zeroCreate<RjsLazyStubMeta> stubsN
                i <- 0
                while i < stubsN && err.IsNone do
                    let p = stubsO + i * LazyStubMetaSize
                    match readSliceStr buf strBase strLen (readU32 buf (p + 20)) (readU32 buf (p + 24)) "lazyStub.name" with
                    | Ok nm ->
                        stubs.[i] <- {
                            FtIdx = readU32 buf p
                            SourceId = readU32 buf (p + 4)
                            SourceStart = readU32 buf (p + 8)
                            SourceEnd = readU32 buf (p + 12)
                            Flags = readU32 buf (p + 16)
                            Name = nm
                            StubCodeOffset = readU32 buf (p + 28)
                        }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let blocks = Array.zeroCreate<RjsCodeBlockPos> blocksN
                i <- 0
                while i < blocksN && err.IsNone do
                    let p = blocksO + i * CodeBlockPosSize
                    match readSliceStr buf strBase strLen (readU32 buf (p + 12)) (readU32 buf (p + 16)) "codeBlock.name" with
                    | Ok nm ->
                        blocks.[i] <- {
                            StartVa = readU64 buf p
                            Length = readU32 buf (p + 8)
                            Name = nm
                            FirstPosIdx = readU32 buf (p + 20)
                        }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let poss = Array.init possN (fun j ->
                    let p = possO + j * PosEntrySize
                    { CodeOffset = readU32 buf p; SourceId = readU32 buf (p + 4); Line = readU32 buf (p + 8); Column = readU32 buf (p + 12) })

                let exps = Array.zeroCreate<RjsModuleExport> expsN
                i <- 0
                while i < expsN && err.IsNone do
                    let p = expsO + i * ModuleExportSize
                    match
                        readSliceStr buf strBase strLen (readU32 buf (p + 4)) (readU32 buf (p + 8)) "export.extName",
                        readSliceStr buf strBase strLen (readU32 buf (p + 12)) (readU32 buf (p + 16)) "export.localName"
                    with
                    | Ok en, Ok ln -> exps.[i] <- { ModuleIdx = readU32 buf p; ExtName = en; LocalName = ln }
                    | Error e, _ | _, Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                match err with
                | Some e -> Error e
                | None ->
                    Ok {
                        Status = readU32 buf 0x0C
                        ErrorMessage = errMsg
                        UnsupportedCount = readU32 buf 0x18
                        WordCount = readU32 buf 0x1C
                        EntryVa = readU64 buf 0x20
                        EntryCodeOffset = readU32 buf 0x28
                        NewPermFreeCursor = readU32 buf 0x2C
                        NewNextFuncIdx = readU32 buf 0x30
                        NewNextSourceId = readU32 buf 0x34
                        NewNextIcSlotIndex = readU32 buf 0x38
                        NewNextSymbolId = readU32 buf 0x3C
                        NewNextShapeCounter = readU64 buf 0x40
                        CodeBytes = copyBlob codeO codeL
                        RoDataBytes = copyBlob roO roL
                        PermBytes = copyBlob permO permL
                        Relocs = relocs
                        FuncSlots = funcs
                        NameSymbols = syms
                        IcSlots = ics
                        Shapes = shapes
                        ShapeProps = sprops
                        ImportSlots = imports
                        WordCache = words
                        GlobalIcs = gics
                        LazyStubs = stubs
                        CodeBlocks = blocks
                        PosEntries = poss
                        ModuleExports = exps
                    }

// ============================================================================
// Persistent RMP1 shared-memory MemPipe worker transport (replaces stdin/stdout)
// ============================================================================

let private resolveWorkerPath () =
    match Environment.GetEnvironmentVariable("RBT_RJS_WORKER_PATH") with
    | null | "" -> DefaultWorkerPath
    | p -> p

type private WorkerTransport(workerPath: string) =
    let pipe, childFd =
        if not (File.Exists workerPath) then
            failwithf "RJS worker binary not found at '%s' (override with RBT_RJS_WORKER_PATH)" workerPath
        match Rbt.Ipc.LinuxMemPipe.createPair "rjs-mempipe" 65536 64 with
        | Error e -> failwithf "Failed to create RJS MemPipe: %s" e
        | Ok (p, cfd) -> p, cfd

    let proc =
        try
            let psi = ProcessStartInfo(workerPath, "--mempipe-fd " + string childFd)
            psi.UseShellExecute <- false
            psi.RedirectStandardError <- true
            let p = Process.Start(psi)
            if isNull p then
                failwithf "Failed to start RJS worker '%s'" workerPath
            p.ErrorDataReceived.Add(fun ev ->
                if not (String.IsNullOrEmpty ev.Data) then
                    eprintfn "[rjs-worker] %s" ev.Data)
            p.BeginErrorReadLine()
            p
        finally
            Rbt.Ipc.LinuxMemPipe.closeChildFd childFd

    let mutable disposed = false

    member _.IsAlive = not disposed && not proc.HasExited

    member _.Path = workerPath

    member _.Exchange(reqBytes: byte[]) : byte[] =
        if disposed then invalidOp "RjsWorkerClient transport is disposed"
        if proc.HasExited then
            failwithf "RJS worker '%s' exited unexpectedly with code %d" workerPath proc.ExitCode
        match Rbt.Ipc.MemPipe.writeMessageBytes pipe.Endpoint 1u reqBytes with
        | Error e -> failwithf "RJS worker MemPipe write failed: %s" e
        | Ok _ ->
            match Rbt.Ipc.MemPipe.readMessageBytes pipe.Endpoint -1 with
            | Error e -> failwithf "RJS worker MemPipe read failed: %s" e
            | Ok None ->
                let code = if proc.HasExited then sprintf " (exit %d)" proc.ExitCode else ""
                failwithf "RJS worker '%s' closed MemPipe while reading response%s" workerPath code
            | Ok (Some (_kind, respBytes)) ->
                if respBytes.Length = 0 then
                    failwithf "RJS worker '%s' returned empty response" workerPath
                respBytes

    member _.Shutdown() =
        if not disposed then
            disposed <- true
            try
                if not proc.HasExited then
                    Rbt.Ipc.MemPipe.writeMessageBytes pipe.Endpoint 0u [||] |> ignore
                    pipe.Dispose()
                    if not (proc.WaitForExit(1500)) then
                        proc.Kill(true)
                        proc.WaitForExit(1000) |> ignore
                else
                    pipe.Dispose()
            with _ ->
                try pipe.Dispose() with _ -> ()
                try
                    if not proc.HasExited then proc.Kill(true)
                with _ -> ()
            try proc.Dispose() with _ -> ()

    interface IDisposable with
        member this.Dispose() = this.Shutdown()

// ============================================================================
// Persistent RW RoData slab arena (non-executable, strict W^X)
// ============================================================================

type private RoDataSlab = {
    Base: nativeint
    Size: int
    mutable Position: int
}

let private roDataSlabs = ResizeArray<RoDataSlab>()

let private allocRoDataSlab (size: int) : RoDataSlab =
    let flags =
        Js.Asm.Memory.Unix.MAP_PRIVATE
        ||| Js.Asm.Memory.Unix.MAP_ANON_FLAG
    let prot = Js.Asm.Memory.Unix.PROT_READ ||| Js.Asm.Memory.Unix.PROT_WRITE
    let ptr = Js.Asm.Memory.Unix.mmap(0n, unativeint size, prot, flags, -1, 0L)
    if ptr = nativeint -1 then
        failwithf "RjsWorkerClient: RoData mmap(%d) failed (errno %d)" size (Marshal.GetLastWin32Error())
    let slab = { Base = ptr; Size = size; Position = 0 }
    roDataSlabs.Add slab
    slab

let private ensureRoDataSlab (minBytes: int) : RoDataSlab =
    let needed = max RoDataMinHeadroom (align8 minBytes)
    if roDataSlabs.Count = 0 then
        allocRoDataSlab (max RoDataSlabSize needed)
    else
        let cur = roDataSlabs.[roDataSlabs.Count - 1]
        let aligned = align8 cur.Position
        if cur.Size - aligned >= needed then
            cur.Position <- aligned
            cur
        else
            allocRoDataSlab (max RoDataSlabSize needed)

// ============================================================================
// Global client state
// ============================================================================

let private syncRoot = obj()
let mutable private activeTransport : WorkerTransport option = None
let mutable private isFirstCompile = true
let mutable private lastCodeVaEnd = 0UL
let mutable private nextSourceId = 1u
let mutable private lastStats : CompileStats option = None

// Live 8-byte global lexical epoch cell read by worker-compiled global ICs.
let private globalLexicalEpochPtr : nativeint =
    let p = Marshal.AllocHGlobal(8)
    Marshal.WriteInt64(p, 1L)
    p

let private shutdownInternal () =
    match activeTransport with
    | Some t ->
        activeTransport <- None
        t.Shutdown()
    | None -> ()

do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> lock syncRoot shutdownInternal)

let private getTransport () : WorkerTransport =
    let path = resolveWorkerPath ()
    match activeTransport with
    | Some t when t.IsAlive && t.Path = path -> t
    | Some t ->
        activeTransport <- None
        t.Shutdown()
        let fresh = new WorkerTransport(path)
        activeTransport <- Some fresh
        isFirstCompile <- true
        fresh
    | None ->
        let fresh = new WorkerTransport(path)
        activeTransport <- Some fresh
        isFirstCompile <- true
        fresh

// ============================================================================
// Host state collection
// ============================================================================

let private hashPropertyName (name: string) : int64 =
    let mutable h = 0xcbf29ce484222325UL
    for c in name do
        h <- h ^^^ uint64 c
        h <- h * 0x100000001b3UL
    int64 h

let private protoPropHash = hashPropertyName "__proto__"

let private positiveHashBits (hash: int64) : uint64 =
    uint64 hash &&& 0x7FFF_FFFF_FFFF_FFFFUL

let private readHeapStringAtBits (heapBase: nativeint) (stringBits: int32) : string option =
    if stringBits = 0 then None
    else
        let abs = heapBase + nativeint stringBits
        let header = Marshal.ReadInt32(abs)
        let tag = header &&& 0xFF
        let len = header >>> 8
        if tag <> int Js.QuoteLang.TypedPtr.HeapTags.String || len < 0 || len > 0x00FF_FFFF then
            None
        elif len = 0 then Some ""
        else
            let chars = Array.zeroCreate<char> len
            for i = 0 to len - 1 do
                chars.[i] <- char (uint16 (Marshal.ReadInt16(abs + nativeint (4 + i * 2))))
            Some (new string(chars))

let private collectBuiltins () : RjsBuiltinEntry[] =
    let names = Js.Runtime.BuiltinRegistry.getAllNames()
    let list = ResizeArray<RjsBuiltinEntry>()
    for name in names do
        match Js.Runtime.BuiltinRegistry.tryGet name with
        | Some b ->
            let flags =
                match b.Mode with
                | Some Js.QuoteLang.Compile.LowLevelNoGc -> 1u
                | _ -> 0u
            list.Add { Name = name; Flags = flags; AddressVa = uint64 b.Address }
        | None -> ()
    list.ToArray()

let private collectNameSymbols (heapBase: nativeint) : RjsNameSymbolIn[] * uint32 =
    let snap = Js.Runtime.NameSymbols.snapshot()
    let out = ResizeArray<RjsNameSymbolIn>()
    let entrySize = Js.Runtime.NameSymbols.EntrySize
    let strOff = Js.Runtime.NameSymbols.StringBitsOffset
    let hashOff = Js.Runtime.NameSymbols.HashOffset
    for symId = 1 to snap.Count - 1 do
        let p = symId * entrySize
        if p + entrySize <= snap.TableBytes.Length then
            let stringBits = BitConverter.ToInt32(snap.TableBytes, p + strOff)
            let hash = BitConverter.ToInt64(snap.TableBytes, p + hashOff)
            if stringBits <> 0 then
                match readHeapStringAtBits heapBase stringBits with
                | Some name ->
                    out.Add {
                        SymbolId = uint32 symId
                        StringBits = uint32 stringBits
                        Hash = hash
                        Name = name
                    }
                | None -> ()
    out.ToArray(), uint32 (max 1 snap.Count)

let private collectImportSlots () : RjsImportSlotEntry[] =
    Js.Asm.Memory.ImportSlots.entries()
    |> Array.map (fun (key, idx) -> { Key = key; SlotIndex = uint32 idx })

// Align the active JIT segment position to a 16-byte boundary using INT3 padding
// so `RjsHostShims.emitCodeWithSites` (which uses align16List) lands blockOff 0
// at the exact CodeVaCursor on both x86-64 and ARM64.
let private prepareCodeCursor (jit: Js.Asm.Jit.JitCompiler) : Js.Asm.Memory.DualMappedRegion * int * uint64 =
    let seg = jit.Segments |> Seq.last
    let rem = seg.Position &&& 15
    if rem <> 0 then
        let pad = 16 - rem
        if seg.Position + pad <= seg.Size then
            let padBytes = Array.create pad (if Js.Asm.Target.isArm64() then 0uy else 0xCCuy)
            seg.Write(padBytes) |> ignore
    let align = Js.Asm.Memory.codeAlignment ()
    let start = (seg.Position + align - 1) &&& (~~~(align - 1))
    let va = uint64 seg.ExecPtr + uint64 start
    seg, start, va

// ============================================================================
// Host state installation
// ============================================================================

let private installPermBytes (heap: Js.Runtime.Heap.Heap) (reqPermCursor: uint32) (resp: RjsCompileResponse) =
    if resp.PermBytes.Length > 0 then
        let dst = heap.PermanentBase + nativeint (int reqPermCursor)
        Marshal.Copy(resp.PermBytes, 0, dst, resp.PermBytes.Length)
    if int resp.NewPermFreeCursor > heap.PermanentUsed then
        heap.SyncPermanentUsed(int resp.NewPermFreeCursor)

let private installRoDataBytes (slab: RoDataSlab) (reqDataCursor: uint64) (resp: RjsCompileResponse) =
    if resp.RoDataBytes.Length > 0 then
        let actualCursor = uint64 slab.Base + uint64 slab.Position
        if actualCursor <> reqDataCursor then
            failwithf "RjsWorkerClient: RoData cursor drifted (expected 0x%X, got 0x%X)" reqDataCursor actualCursor
        if slab.Position + resp.RoDataBytes.Length > slab.Size then
            failwithf "RjsWorkerClient: RoData overflow (%d bytes > %d remaining)" resp.RoDataBytes.Length (slab.Size - slab.Position)
        Marshal.Copy(resp.RoDataBytes, 0, slab.Base + nativeint slab.Position, resp.RoDataBytes.Length)
        slab.Position <- align8 (slab.Position + resp.RoDataBytes.Length)

let private installCodeBytes (seg: Js.Asm.Memory.DualMappedRegion) (expectedStart: int) (expectedVa: uint64) (resp: RjsCompileResponse) : nativeint =
    if resp.CodeBytes.Length = 0 then
        failwith "RjsWorkerClient: worker returned empty CodeBytes"
    if expectedStart + resp.CodeBytes.Length > seg.Size then
        failwithf "RjsWorkerClient: CodeBytes (%d bytes) exceeds remaining JIT segment capacity (%d bytes)" resp.CodeBytes.Length (seg.Size - expectedStart)
    // DualMappedRegion.Write writes through the RW mapping and exposes the RX mapping (strict W^X).
    let execAddr = seg.Write(resp.CodeBytes)
    if uint64 execAddr <> expectedVa then
        failwithf "RjsWorkerClient: CodeBytes installed at 0x%X, expected 0x%X" (uint64 execAddr) expectedVa
    Js.Asm.Jit.JitCompiler.RegisterExecInterval(int64 execAddr, resp.CodeBytes.Length)
    let expectedEntry = expectedVa + uint64 resp.EntryCodeOffset
    if resp.EntryVa <> expectedEntry then
        failwithf "RjsWorkerClient: EntryVa mismatch (response 0x%X, expected 0x%X)" resp.EntryVa expectedEntry
    nativeint resp.EntryVa

let private installFuncSlots (resp: RjsCompileResponse) =
    let mutable targetCount = int resp.NewNextFuncIdx
    for p in resp.FuncSlots do
        if int p.FtIdx + 1 > targetCount then
            targetCount <- int p.FtIdx + 1
    let mutable curCount = Js.Runtime.FuncTable.snapshot().Count
    while curCount < targetCount do
        Js.Runtime.FuncTable.allocSlot() |> ignore
        curCount <- curCount + 1
    let metaBase = Js.Runtime.FuncTable.metaBaseAddress
    for p in resp.FuncSlots do
        Js.Runtime.FuncTable.patch (int p.FtIdx) (int64 p.CodeVa)
        // 16B meta layout: [formalLenFlags: i32][sourceLenUnits: i32][sourceVa: i64]
        let metaPtr = nativeint (metaBase + int64 p.FtIdx * 16L)
        Marshal.WriteInt32(metaPtr, p.FormalLenFlags)
        Marshal.WriteInt32(metaPtr + 4n, int32 p.SourceLenUnits)
        Marshal.WriteInt64(metaPtr + 8n, int64 p.SourceVa)

let private mapWriteEntry (buf: byte[]) (slot: int) (hash: int64) (symbol: int32) =
    let off = slot * Js.Runtime.NameSymbols.MapEntrySize
    Buffer.BlockCopy(BitConverter.GetBytes hash, 0, buf, off + Js.Runtime.NameSymbols.MapHashOffset, 8)
    Buffer.BlockCopy(BitConverter.GetBytes symbol, 0, buf, off + Js.Runtime.NameSymbols.MapSymbolOffset, 4)

let private mapInsertKnown (mapBuf: byte[]) (mapCap: int) (hash: int64) (symbol: int32) : bool =
    let mask = mapCap - 1
    let mutable slot = int (positiveHashBits hash &&& uint64 mask)
    let mutable done' = false
    let mutable inserted = false
    while not done' do
        let off = slot * Js.Runtime.NameSymbols.MapEntrySize
        let existing = BitConverter.ToInt32(mapBuf, off + Js.Runtime.NameSymbols.MapSymbolOffset)
        if existing = Js.Runtime.NameSymbols.Invalid then
            mapWriteEntry mapBuf slot hash symbol
            done' <- true
            inserted <- true
        elif existing = symbol then
            done' <- true
        else
            slot <- (slot + 1) &&& mask
    inserted

let private rehashNameMap (oldBuf: byte[]) (oldCap: int) (newCap: int) : byte[] =
    if newCap > MaxNameMapEntries then
        failwithf "RjsWorkerClient: NameSymbols map capacity exceeded (%d > %d)" newCap MaxNameMapEntries
    let newBuf = Array.zeroCreate<byte> (newCap * Js.Runtime.NameSymbols.MapEntrySize)
    for slot = 0 to oldCap - 1 do
        let off = slot * Js.Runtime.NameSymbols.MapEntrySize
        let sym = BitConverter.ToInt32(oldBuf, off + Js.Runtime.NameSymbols.MapSymbolOffset)
        if sym <> Js.Runtime.NameSymbols.Invalid then
            let h = BitConverter.ToInt64(oldBuf, off + Js.Runtime.NameSymbols.MapHashOffset)
            mapInsertKnown newBuf newCap h sym |> ignore
    newBuf

let private installNameSymbols (resp: RjsCompileResponse) =
    if resp.NameSymbols.Length > 0 then
        let snap = Js.Runtime.NameSymbols.snapshot()
        let entrySize = Js.Runtime.NameSymbols.EntrySize
        let mutable maxSymId = snap.Count - 1
        for s in resp.NameSymbols do
            if int s.SymbolId > maxSymId then maxSymId <- int s.SymbolId
        let neededCount = max snap.Count (max (int resp.NewNextSymbolId) (maxSymId + 1))
        let mutable cap = max 1 snap.Capacity
        while neededCount > cap do
            if cap >= MaxNameTableEntries then
                failwithf "RjsWorkerClient: NameSymbols table capacity exceeded (%d)" neededCount
            cap <- min MaxNameTableEntries (cap * 2)
        let tableBytes =
            if cap * entrySize <= snap.TableBytes.Length then
                Array.copy snap.TableBytes
            else
                let grown = Array.zeroCreate<byte> (cap * entrySize)
                Buffer.BlockCopy(snap.TableBytes, 0, grown, 0, min snap.TableBytes.Length grown.Length)
                grown
        let mutable mapCap = max 1 snap.MapCapacity
        let mutable mapBytes = Array.copy snap.MapBytes
        let mutable mapUsed = snap.MapUsed
        for s in resp.NameSymbols do
            let symId = int32 s.SymbolId
            let off = int s.SymbolId * entrySize
            Buffer.BlockCopy(BitConverter.GetBytes (int32 s.StringBits), 0, tableBytes, off + Js.Runtime.NameSymbols.StringBitsOffset, 4)
            Buffer.BlockCopy(BitConverter.GetBytes (int32 s.Flags), 0, tableBytes, off + Js.Runtime.NameSymbols.FlagsOffset, 4)
            Buffer.BlockCopy(BitConverter.GetBytes s.Hash, 0, tableBytes, off + Js.Runtime.NameSymbols.HashOffset, 8)
            if (mapUsed + 1) * 4 >= mapCap * 3 then
                let nextCap = mapCap * 2
                mapBytes <- rehashNameMap mapBytes mapCap nextCap
                mapCap <- nextCap
            if mapInsertKnown mapBytes mapCap s.Hash symId then
                mapUsed <- mapUsed + 1
        Js.Runtime.NameSymbols.restore {
            Capacity = cap
            Count = neededCount
            MapCapacity = mapCap
            MapUsed = mapUsed
            TableBytes = tableBytes
            MapBytes = mapBytes
        }

let private installIcSlots (icDataBaseVa: uint64) (resp: RjsCompileResponse) =
    let mutable targetCount = int64 resp.NewNextIcSlotIndex
    for ic in resp.IcSlots do
        if int64 ic.SlotIndex + 1L > targetCount then
            targetCount <- int64 ic.SlotIndex + 1L
    while Js.Compile.IcSlots.getICSlotCount() < targetCount do
        Js.Compile.IcSlots.allocICSlot() |> ignore
    for ic in resp.IcSlots do
        if ic.NameMagic <> 0u then
            let addr = nativeint (icDataBaseVa + uint64 ic.SlotIndex * uint64 Js.Runtime.Context.ICDataSlotSize)
            Marshal.WriteInt32(addr + nativeint Js.Runtime.Context.ICDataNameStrOffset, int32 ic.NameStrBits)
            Marshal.WriteInt32(addr + nativeint Js.Runtime.Context.ICDataNameMagicOffset, int32 ic.NameMagic)
            Marshal.WriteInt64(addr + nativeint Js.Runtime.Context.ICDataPropHashOffset, ic.PropHash)

let private installShapes (shapeTableBaseVa: uint64) (resp: RjsCompileResponse) =
    let curShapeCount = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
    let mutable totalEntries = max (int curShapeCount) (int resp.NewNextShapeCounter)
    for sh in resp.Shapes do
        let endIdx = int sh.TableIndex + 1
        if endIdx > totalEntries then totalEntries <- endIdx

    let maxPropsPerBlock = Js.Runtime.Context.MaxPropsPerBlock
    let overflowStarts = Array.zeroCreate<int> resp.Shapes.Length
    for i = 0 to resp.Shapes.Length - 1 do
        let sh = resp.Shapes.[i]
        let propCount = int sh.PropCount
        if propCount > maxPropsPerBlock then
            let overflowCount = (propCount - 1) / maxPropsPerBlock
            if sh.OverflowStart > 0u then
                overflowStarts.[i] <- int sh.OverflowStart
                let endOv = int sh.OverflowStart + overflowCount
                if endOv > totalEntries then totalEntries <- endOv
            else
                overflowStarts.[i] <- totalEntries
                totalEntries <- totalEntries + overflowCount

    Js.Compile.Compile.ensureShapeCapacity totalEntries

    let descSize = Marshal.SizeOf<Js.Runtime.Context.PropDescriptor>()
    let headerSize = Marshal.SizeOf<Js.Runtime.Context.ShapeHeader>()
    let blockSize = int64 Js.Runtime.Context.ShapeDescriptorSize
    let shapeTableBase = int64 shapeTableBaseVa

    for i = 0 to resp.Shapes.Length - 1 do
        let sh = resp.Shapes.[i]
        let first = int sh.FirstPropIdx
        let propCount = int sh.PropCount
        let mutable flags = int32 sh.Flags
        for k = 0 to propCount - 1 do
            if resp.ShapeProps.[first + k].NameHash = protoPropHash then
                flags <- flags ||| 0x800
        let rawSize = Js.Object.JsObject.objectSize (int sh.SlotCount)
        let objSize = (rawSize + 7) &&& (~~~7)
        let mainAddr = nativeint (shapeTableBase + int64 sh.TableIndex * blockSize)
        Marshal.WriteInt32(mainAddr, propCount)
        Marshal.WriteInt32(mainAddr + 4n, objSize)
        Marshal.WriteInt32(mainAddr + 8n, flags)
        Marshal.WriteInt32(mainAddr + 12n, 0)

        let mutable curBlockAddr = mainAddr
        let mutable slotInBlock = 0
        let mutable nextOverflowIdx = overflowStarts.[i]
        for k = 0 to propCount - 1 do
            if slotInBlock >= maxPropsPerBlock then
                let ovAddr = nativeint (shapeTableBase + int64 nextOverflowIdx * blockSize)
                nextOverflowIdx <- nextOverflowIdx + 1
                let linkAddr = curBlockAddr + nativeint headerSize + nativeint (maxPropsPerBlock * descSize)
                Marshal.WriteInt64(linkAddr, int64 ovAddr)
                Marshal.WriteInt32(linkAddr + 8n, 0xFFFF)
                Marshal.WriteInt32(linkAddr + 12n, 0)
                Marshal.WriteInt32(linkAddr + 16n, 0)
                Marshal.WriteInt32(ovAddr, 0)
                Marshal.WriteInt32(ovAddr + 4n, 0)
                Marshal.WriteInt32(ovAddr + 8n, 0)
                Marshal.WriteInt32(ovAddr + 12n, 0)
                curBlockAddr <- ovAddr
                slotInBlock <- 0
            let prop = resp.ShapeProps.[first + k]
            let descAddr = curBlockAddr + nativeint headerSize + nativeint (slotInBlock * descSize)
            Marshal.WriteInt64(descAddr, prop.NameHash)
            Marshal.WriteInt32(descAddr + 8n, prop.SlotIndex)
            Marshal.WriteInt32(descAddr + 12n, int32 prop.NameStrBits)
            Marshal.WriteInt32(descAddr + 16n, prop.NameSymbol)
            slotInBlock <- slotInBlock + 1

        // Cold-host descriptor attributes matching Compile.syncShapeTable.
        if sh.TableIndex = 2u && propCount = 1 then
            Marshal.WriteInt32(mainAddr + 24n, 1 ||| (0x85 <<< 16))
        elif sh.TableIndex = 3u && propCount = 1 then
            Marshal.WriteInt32(mainAddr + 24n, 0 ||| (0x81 <<< 16))

    if int64 totalEntries > curShapeCount then
        Js.Runtime.Context.writeCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount) (int64 totalEntries)

let private installImportSlots (resp: RjsCompileResponse) =
    if resp.ImportSlots.Length > 0 then
        let merged = Dictionary<string, int>(StringComparer.Ordinal)
        for (key, idx) in Js.Asm.Memory.ImportSlots.entries() do
            merged.[key] <- idx
        for imp in resp.ImportSlots do
            merged.[imp.Key] <- int imp.SlotIndex
        let arr = merged |> Seq.map (fun kv -> kv.Key, kv.Value) |> Seq.toArray
        Js.Asm.Memory.ImportSlots.restore arr
        for imp in resp.ImportSlots do
            match Js.Compile.Compile.tryResolveSnapshotExternalCallTarget imp.Key with
            | Some target -> Js.Asm.Memory.ImportSlots.set imp.Key target
            | None -> ()

let private installCodePositions (resp: RjsCompileResponse) =
    if resp.CodeBlocks.Length > 0 then
        for i = 0 to resp.CodeBlocks.Length - 1 do
            let blk = resp.CodeBlocks.[i]
            let first = int blk.FirstPosIdx
            let last =
                if i + 1 < resp.CodeBlocks.Length then int resp.CodeBlocks.[i + 1].FirstPosIdx
                else resp.PosEntries.Length
            let entries =
                if last > first && first >= 0 && last <= resp.PosEntries.Length then
                    Array.init (last - first) (fun k ->
                        let p = resp.PosEntries.[first + k]
                        struct (int p.CodeOffset, int p.SourceId, int p.Line, int p.Column))
                else Array.empty
            Js.Runtime.FuncTable.registerCodePositions (int64 blk.StartVa) (int blk.Length) blk.Name entries

// ============================================================================
// Core compile & install pipeline
// ============================================================================

/// The request that describes the runtime as it is now: every table address and
/// every allocation cursor is read from the live context.
let private liveRequest kind flags (codeVaCursor: uint64) (dataVaCursor: uint64) (permCursor: uint32) (sourceId: uint32) mods edges entryIdx : RjsCompileRequest =
    let heap = Js.Runtime.Heap.get()
    let builtins = collectBuiltins ()
    let nameSyms, nextSymId = collectNameSymbols heap.HeapBase
    let importSlots = collectImportSlots ()
    {
        Kind = kind
        Flags = flags
        TargetArch = if Js.Asm.Target.isArm64() then ArchArm64 else ArchX86_64
        CodeVaCursor = codeVaCursor
        DataVaCursor = dataVaCursor
        HeapBaseVa = uint64 heap.HeapBase
        PermBaseVa = uint64 heap.PermanentBase
        PermFreeCursor = permCursor
        NextFuncIdx = uint32 (Js.Runtime.FuncTable.snapshot().Count)
        NextSourceId = sourceId
        NextIcSlotIndex = uint32 (Js.Compile.IcSlots.getICSlotCount())
        NextShapeCounter = uint64 (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount))
        FuncTableBaseVa = uint64 (Js.Runtime.FuncTable.baseAddress())
        FuncMetaBaseVa = uint64 Js.Runtime.FuncTable.metaBaseAddress
        ActivationCountVa = uint64 (Js.Runtime.FuncTable.activationCountAddress())
        IcDataBaseVa = uint64 (Js.Compile.IcSlots.getICDataBase())
        ShapeTableBaseVa = uint64 (Js.Compile.Compile.getShapeTableBase())
        ImportTableBaseVa = uint64 Js.Asm.Memory.ImportSlots.TableBase
        GlobalLexicalEpochVa = uint64 globalLexicalEpochPtr
        IcSlowGetVa = uint64 (Js.IR.LowCodeGen.getICSlowPath())
        TypeErrorThrowVa = uint64 (Js.IR.LowCodeGen.getTypeErrorThrow())
        GcTrampolineVa = uint64 (Js.IR.LowCodeGen.getGcTrampoline())
        TypeErrorDiagBaseVa = uint64 (int64 Js.IR.LowCodeGen.typeErrorDiagBuf)
        ComputedKeyWriteFlagVa = uint64 Js.Runtime.Builtins.computedKeyWriteFlagAddr
        TypedArrayFastCacheVa = uint64 Js.Runtime.Builtins.typedArrayFastCacheBase
        NextSymbolId = nextSymId
        EntryModuleIndex = entryIdx
        Modules = mods
        Edges = edges
        Builtins = builtins
        ImportSlots = importSlots
        NameSymbols = nameSyms
        WordCache = Array.empty
        GlobalIcs = Array.empty
    }

/// The same description as the RJSR seed bytes rbt-os ships beside its runtime image
/// (rbt-os scripts/export_browser_vm.fsx): no modules, first source id 1.
let encodeLiveSeed (codeVa: int64) (dataVa: int64) : byte[] =
    liveRequest KindClassicScript 0u (uint64 codeVa) (uint64 dataVa)
        (uint32 (Js.Runtime.Heap.get().PermanentUsed)) 1u Array.empty Array.empty 0u
    |> encodeRequest

/// One raw RJSR -> RJSP exchange with the worker process.
let exchangeBytes (request: byte[]) : byte[] =
    lock syncRoot (fun () -> getTransport().Exchange request)

let private compileAndInstall
    (jit: Js.Asm.Jit.JitCompiler)
    (kind: uint32)
    (extraFlags: uint32)
    (mods: RjsModuleEntry[])
    (edges: RjsModuleEdge[])
    (entryIdx: uint32)
    : nativeint =
    lock syncRoot (fun () ->
        let transport = getTransport ()
        let heap = Js.Runtime.Heap.get()
        let permCursor = heap.PermanentUsed
        if (permCursor &&& 7) <> 0 then
            failwithf "RjsWorkerClient: PermanentUsed (%d) is not 8-byte aligned" permCursor

        let runAttempt (slab: RoDataSlab) (attempt: int) =
            let seg, startOff, codeVaCursor = prepareCodeCursor jit
            let dataVaCursor = uint64 slab.Base + uint64 slab.Position
            let resetCaches = isFirstCompile || codeVaCursor < lastCodeVaEnd
            let flags =
                extraFlags
                ||| (if resetCaches then ReqFlagResetCaches else 0u)
            let req = liveRequest kind flags codeVaCursor dataVaCursor (uint32 permCursor) nextSourceId mods edges entryIdx

            let respBytes = transport.Exchange(encodeRequest req)
            let resp =
                match decodeResponse respBytes with
                | Ok r -> r
                | Error e -> failwithf "RjsWorkerClient: failed to decode RJSP response: %s" e
            if resp.Status <> StatusOk then
                failwithf "RjsWorkerClient: compile failed (status %u): %s" resp.Status resp.ErrorMessage

            // Retry once with a larger fresh RoData slab if this compile overflowed the current slab.
            if resp.RoDataBytes.Length > slab.Size - slab.Position && attempt = 0 then
                Choice2Of2 resp.RoDataBytes.Length
            else
                // Install order: PermBytes -> RoDataBytes -> NameSymbols -> Shapes -> IcSlots -> ImportSlots -> FuncSlots -> CodeBytes -> CodePositions
                installPermBytes heap (uint32 permCursor) resp
                installRoDataBytes slab dataVaCursor resp
                installNameSymbols resp
                installShapes req.ShapeTableBaseVa resp
                installIcSlots req.IcDataBaseVa resp
                installImportSlots resp
                installFuncSlots resp
                let entryPtr = installCodeBytes seg startOff codeVaCursor resp
                installCodePositions resp

                if resp.NewNextSourceId > nextSourceId then
                    nextSourceId <- resp.NewNextSourceId
                lastCodeVaEnd <- codeVaCursor + uint64 resp.CodeBytes.Length
                isFirstCompile <- false
                lastStats <- Some {
                    CodeBytes = resp.CodeBytes.Length
                    RoDataBytes = resp.RoDataBytes.Length
                    PermBytes = resp.PermBytes.Length
                    FuncSlots = resp.FuncSlots.Length
                    NameSymbols = resp.NameSymbols.Length
                    IcSlots = resp.IcSlots.Length
                    Shapes = resp.Shapes.Length
                    ShapeProps = resp.ShapeProps.Length
                    Relocs = resp.Relocs.Length
                    ResetCachesSent = resetCaches
                    EntryVa = uint64 entryPtr
                }
                Choice1Of2 entryPtr

        let slab0 = ensureRoDataSlab RoDataMinHeadroom
        let entry =
            match runAttempt slab0 0 with
            | Choice1Of2 e -> e
            | Choice2Of2 needed ->
                let slab1 = allocRoDataSlab (max RoDataSlabSize (align8 needed))
                match runAttempt slab1 1 with
                | Choice1Of2 e -> e
                | Choice2Of2 n -> failwithf "RjsWorkerClient: RoData overflow after retry (%d bytes)" n

        let curShapeCount = int (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount))
        Js.Compile.Compile.ensureShapeCapacity (curShapeCount + 2048)
        entry)

// ============================================================================
// Public API
// ============================================================================

let isEnabled () : bool =
    Environment.GetEnvironmentVariable("RBT_USE_RJS_WORKER") = "1"

let lastCompileStats () : CompileStats option =
    lock syncRoot (fun () -> lastStats)

let resetCacheState () : unit =
    lock syncRoot (fun () ->
        isFirstCompile <- true
        lastCodeVaEnd <- 0UL)

let shutdown () : unit =
    lock syncRoot shutdownInternal

let compileClassicScript (jit: Js.Asm.Jit.JitCompiler) (url: string) (baseUrl: string) (source: string) : nativeint =
    let srcId =
        lock syncRoot (fun () ->
            let id = nextSourceId
            nextSourceId <- nextSourceId + 1u
            id)
    let mods = [| { Url = url; BaseUrl = baseUrl; SourceUtf8 = Encoding.UTF8.GetBytes source; SourceId = srcId } |]
    compileAndInstall jit KindClassicScript 0u mods Array.empty 0u

let compilePageScript (jit: Js.Asm.Jit.JitCompiler) (source: string) : nativeint =
    let srcId =
        lock syncRoot (fun () ->
            let id = nextSourceId
            nextSourceId <- nextSourceId + 1u
            id)
    let mods = [| { Url = "inline:page-script.js"; BaseUrl = "inline:"; SourceUtf8 = Encoding.UTF8.GetBytes source; SourceId = srcId } |]
    compileAndInstall jit KindPageScript ReqFlagFailOnUnsupported mods Array.empty 0u

let compileModuleGraph
    (jit: Js.Asm.Jit.JitCompiler)
    (cacheEntry: bool)
    (modules: ModuleInput[])
    (edges: ModuleEdgeInput[])
    (entryIdx: int)
    : nativeint =
    if modules.Length = 0 then
        invalidArg "modules" "Module graph must contain at least one module"
    let modEntries =
        lock syncRoot (fun () ->
            modules |> Array.map (fun m ->
                let id = nextSourceId
                nextSourceId <- nextSourceId + 1u
                { Url = m.Url; BaseUrl = m.BaseUrl; SourceUtf8 = Encoding.UTF8.GetBytes m.Source; SourceId = id }))
    let edgeEntries =
        edges |> Array.map (fun e ->
            { ImporterIdx = uint32 e.ImporterIdx; TargetIdx = uint32 e.TargetIdx; Specifier = e.Specifier })
    let flags = if cacheEntry then ReqFlagCacheEntry else 0u
    compileAndInstall jit KindEsModuleGraph flags modEntries edgeEntries (uint32 entryIdx)

/// Linux bindings for the same compiler protocol and installer used by rbt-os.
module App.RjsSharedHost

open System
open System.Runtime.InteropServices
open System.Text
open Platform.RjsAbi
open Platform.RjsInstaller
open Js.Runtime
open Js.Compile

let isEnabled () =
    match Environment.GetEnvironmentVariable "RBT_USE_RJS_WORKER" with
    | "1" | "shared" -> true
    | null | "" ->
#if PUBLISH_RJS_WORKER
        true
#else
        false
#endif
    | _ -> false

// Code, function metadata and source text can remain reachable through a
// checkpoint after a world switch. Never rewind their storage with the heap.
let private code = lazy ((Js.Program.ensureJitInitialized()).CreateCodeSegment(0x40000000, 0x468000000000L))
let private dataSize = 0x40000000L
let private dataBase = lazy (
    let flags = Js.Asm.Memory.Unix.MAP_PRIVATE ||| Js.Asm.Memory.Unix.MAP_ANON_FLAG
    let prot = Js.Asm.Memory.Unix.PROT_READ ||| Js.Asm.Memory.Unix.PROT_WRITE
    let p = Js.Asm.Memory.Unix.mmap(0n, unativeint dataSize, prot, flags, -1, 0L)
    if p = -1n then failwithf "RjsSharedHost: RoData mmap failed (errno %d)" (Marshal.GetLastWin32Error())
    int64 p)
let mutable private dataUsed = 0L
let private codeCursor () = (int64 code.Value.ExecPtr + int64 code.Value.Position + 4095L) &&& ~~~4095L
let private dataCursor () = dataBase.Value + dataUsed

let private contextCount (offset: int64) = Context.readCtx64 (int offset)

let private liveSymbol id : RjsNameSymbolIn =
    let bits = NameSymbols.stringBits id
    let ptr = (Heap.get()).HeapBase + nativeint bits
    let name = Marshal.PtrToStringUni(ptr + 4n, Marshal.ReadInt32(ptr) >>> 8)
    { SymbolId = id; StringBits = bits; Hash = NameSymbols.hash id; Name = name }

let private liveBuiltins () =
    [| for name in BuiltinRegistry.getAllNames() do
           let builtin = BuiltinRegistry.tryGet name |> Option.get
           let flags = if builtin.Mode = Some Js.QuoteLang.Compile.LowLevelNoGc then 1 else 0
           yield { Name = name; Flags = flags; AddressVa = int64 builtin.Address }
       yield { Name = "rjs:heap_exhausted"; Flags = 0; AddressVa = Js.IR.LowCodeGen.getHeapExhaustedHandler() }
       yield { Name = "rjs:exec_interval_count"; Flags = 0; AddressVa = int64 Js.Asm.Jit.JitCompiler.ExecIntervalCountAddress }
       yield { Name = "rjs:exec_interval_table"; Flags = 0; AddressVa = int64 Js.Asm.Jit.JitCompiler.ExecIntervalTableAddress } |]

let private liveSeed seedShapeCount : RjsCompileRequest =
    let heap = Heap.get()
    Js.Asm.Memory.ImportSlots.set BaselineV4.tierCompileImportKey (BaselineV4.tierCompileCallbackPtr ())
    Js.Asm.Memory.ImportSlots.set BaselineV4.baselineLazyCompileImportKey (BaselineV4.baselineLazyCompileCallbackPtr ())
    Js.Asm.Memory.ImportSlots.set BaselineV4.globalLexicalEpochBumpImportKey (BaselineV4.globalLexicalEpochBumpCallbackPtr ())
    let nextSymbol = int (contextCount Context.ContextOffsets.NameTableCount)
    { Kind = KindClassicScript
      Flags = 0
      TargetArch = if Js.Asm.Target.isArm64() then ArchArm64 else ArchX86_64
      CodeVaCursor = codeCursor ()
      DataVaCursor = dataCursor ()
      HeapBaseVa = int64 heap.HeapBase
      PermBaseVa = int64 heap.PermanentBase
      PermFreeCursor = heap.PermanentUsed
      NextFuncIdx = FuncTable.slotCount ()
      NextSourceId = FuncTable.reserveSourceIds 0
      NextIcSlotIndex = int (IcSlots.getICSlotCount ())
      NextShapeCounter = defaultArg seedShapeCount (contextCount Context.ContextOffsets.ShapeCount)
      FuncTableBaseVa = int64 (FuncTable.baseAddress ())
      FuncMetaBaseVa = FuncTable.metaBaseAddress
      ActivationCountVa = int64 (FuncTable.activationCountAddress ())
      IcDataBaseVa = IcSlots.getICDataBase ()
      ShapeTableBaseVa = Compile.getShapeTableBase ()
      ImportTableBaseVa = Js.Asm.Memory.ImportSlots.TableBase
      GlobalLexicalEpochVa = BaselineV4.globalLexicalEpochAddress ()
      IcSlowGetVa = Js.IR.LowCodeGen.getICSlowPath ()
      TypeErrorThrowVa = Js.IR.LowCodeGen.getTypeErrorThrow ()
      GcTrampolineVa = Js.IR.LowCodeGen.getGcTrampoline ()
      TypeErrorDiagBaseVa = int64 Js.IR.LowCodeGen.typeErrorDiagBuf
      ComputedKeyWriteFlagVa = int64 Builtins.computedKeyWriteFlagAddr
      TypedArrayFastCacheVa = int64 Builtins.typedArrayFastCacheBase
      NextSymbolId = nextSymbol
      EntryModuleIndex = 0
      SourceShmBytes = 0
      Modules = Array.empty
      Edges = Array.empty
      Builtins = liveBuiltins ()
      ImportSlots = Js.Asm.Memory.ImportSlots.entries() |> Array.map (fun (key, idx) -> { Key = key; SlotIndex = idx })
      NameSymbols = Array.init (nextSymbol - 1) (fun i -> liveSymbol (i + 1))
      WordCache = Array.empty
      GlobalIcs = Array.empty }

let private requestLock = obj()
let private exchangeRaw req observations =
    let bytes = encodeRequestWithFeedback req observations
    lock requestLock (fun () -> App.RjsWorkerClient.exchangeBytes bytes) |> decodeResponse

let private installCode va (bytes: byte[]) =
    let segment = code.Value
    let offset = int (va - int64 segment.ExecPtr)
    if offset < segment.Position || offset > segment.Size - bytes.Length then
        Error (sprintf "code region cannot take %d bytes at 0x%X" bytes.Length va)
    else
        if offset > segment.Position then
            let aligned = segment.Reserve 0
            segment.Reserve(offset - aligned) |> ignore
        let installed = int64 (segment.Write bytes)
        Js.Asm.Jit.JitCompiler.RegisterExecInterval(installed, bytes.Length)
        Ok installed

/// Reserve managed cursors and backing memory before the shared installer fills
/// the live tables. In particular, grow and rehash the name map before insertion.
let prepareInstall (resp: RjsCompileResponse) =
    if resp.Status = StatusOk && resp.ImportSlots.Length = 0 then
        if int64 resp.RoDataBytes.Length > dataSize - dataUsed then failwith "RJS worker data arena exhausted"
        if codeCursor () + int64 resp.CodeBytes.Length > int64 code.Value.ExecPtr + int64 code.Value.Size then
            failwith "RJS worker code arena exhausted"
        let mutable shapes = int resp.NewNextShapeCounter
        for shape in resp.Shapes do
            if shape.PropCount > Context.MaxPropsPerBlock && shape.OverflowStart = 0 then
                shapes <- shapes + (shape.PropCount - 1) / Context.MaxPropsPerBlock
        Compile.ensureShapeCapacity shapes
        let heap = Heap.get()
        if resp.NewPermFreeCursor > heap.PermanentUsed then heap.SyncPermanentUsed resp.NewPermFreeCursor
        for _ = FuncTable.slotCount () to resp.NewNextFuncIdx - 1 do FuncTable.allocSlot () |> ignore
        for _ = int (IcSlots.getICSlotCount ()) to resp.NewNextIcSlotIndex - 1 do IcSlots.allocICSlot () |> ignore
        if resp.NameSymbols.Length > 0 then NameSymbols.reserveForInstall resp.NewNextSymbolId
        dataUsed <- (dataUsed + int64 resp.RoDataBytes.Length + 7L) &&& ~~~7L
        for i = 0 to resp.CodeBlocks.Length - 1 do
            let block = resp.CodeBlocks.[i]
            let stop = if i + 1 < resp.CodeBlocks.Length then resp.CodeBlocks.[i + 1].FirstPosIdx else resp.PosEntries.Length
            let positions = seq {
                for j = block.FirstPosIdx to stop - 1 do
                    let p = resp.PosEntries.[j]
                    yield struct (p.CodeOffset, p.SourceId, p.Line, p.Column) }
            FuncTable.registerCodePositions block.StartVa block.Length block.Name positions

// Parser jobs in the host use the same source-id space. Reserve the whole graph
// atomically, then bind its URLs before any dynamic import or stack capture.
let private bindSources (req: RjsCompileRequest) =
    if req.Kind <> KindClassicScript && req.Kind <> KindPageScript && req.Kind <> KindEsModuleGraph then req
    else
        let first = FuncTable.reserveSourceIds req.Modules.Length
        let modules =
            if first = req.NextSourceId then req.Modules
            else req.Modules |> Array.mapi (fun i m -> { m with SourceId = first + i })
        for m in modules do
            FuncTable.setSourceUrl m.SourceId m.Url
            let importBase = if req.Kind = KindPageScript then FuncTable.currentSourceImportBase else m.BaseUrl
            FuncTable.setSourceImportBase m.SourceId importBase
        let calls, loops = BaselineV4.pageTierThresholds ()
        let probes = if calls > 0 || loops > 0 then ReqFlagTierProbes else 0
        let size = modules |> Array.sumBy (fun m -> m.SourceUtf8.Length)
        let lazyBodies = if Compile.baselineV4DeferBodiesForSourceLength size then ReqFlagDeferFunctionBodies else 0
        { req with Modules = modules; NextSourceId = first
                   Flags = req.Flags ||| ReqFlagEmitSourcePositions ||| probes ||| lazyBodies }

let private sessionLock = obj()

let private synchronize (session: RjsSession) =
    session.PermFreeCursor <- (Heap.get()).PermanentUsed
    session.NextFuncIdx <- FuncTable.slotCount ()
    session.NextSourceId <- FuncTable.reserveSourceIds 0
    session.NextIcSlotIndex <- int (IcSlots.getICSlotCount ())
    session.NextShapeCounter <- contextCount Context.ContextOffsets.ShapeCount
    session.CodeVaCursor <- codeCursor ()
    session.DataVaCursor <- dataCursor ()
    let nextSymbol = int (contextCount Context.ContextOffsets.NameTableCount)
    for id = session.NextSymbolId to nextSymbol - 1 do session.NameSymbols.Add(liveSymbol id)
    session.NextSymbolId <- nextSymbol

let entryOrFail (result: Result<int64, string>) : nativeint =
    match result with
    | Ok entry ->
        NameSymbols.adoptInstalled ()
        nativeint entry
    | Error e -> failwithf "RjsInstaller: %s" e

// The baseline records a tagged function index per method call, zero before
// the first call and -1 after conflicting targets. Follow one level of callees
// to match the worker's two-level inliner. Read only on the VM thread.
type private CallSites = Collections.Generic.Dictionary<int, ResizeArray<int>>

let private observeCalls (sites: CallSites option) caller =
    match sites with
    | Some table when table.ContainsKey caller ->
        let observations = ResizeArray<int * int>()
        let addCalls owner =
            match table.TryGetValue owner with
            | false, _ -> ()
            | true, cells ->
                let mutable i = 0
                while i < cells.Count && observations.Count < MaxCallObservations do
                    let cell = cells.[i]
                    let value = Marshal.ReadInt64(nativeint (FuncTable.tierSiteAddress cell))
                    if value > 0L then observations.Add(cell, int (value >>> 3))
                    i <- i + 1
        addCalls caller
        if observations.Count > 0 && observations.Count < MaxCallObservations then
            let seen = Collections.Generic.HashSet<int>()
            seen.Add caller |> ignore
            for i = 0 to observations.Count - 1 do
                let _, target = observations.[i]
                if seen.Add target then addCalls target
        observations.ToArray()
    | _ -> Array.empty

/// The compiler thread receives an immutable snapshot, never VM pointers to
/// dereference. If a lazy/script compile consumed the reserved addresses in
/// the meantime, regenerate against the current cursors before publishing.
let private captureTier (session: RjsSession) sites caller site () =
    let world = NameSymbols.worldGeneration ()
    let snapshot () =
        synchronize session
        makeRequest session KindTierSite 0 [||] [||] site
    let req, observations = lock sessionLock (fun () -> snapshot (), observeCalls sites caller)
    fun current ->
        // A previous world must not send a symbol delta after a new seed.
        let response =
            lock requestLock (fun () ->
                if current () && world = NameSymbols.worldGeneration () then exchangeRaw req observations
                else Error "expired worker tier")
        match response with
        | Error e -> Error e
        | Ok resp when resp.Status <> StatusOk -> Error resp.ErrorMessage
        | Ok resp ->
            Ok (fun () ->
                lock sessionLock (fun () ->
                    if not (current ()) || world <> NameSymbols.worldGeneration () then
                        invalidOp "expired worker tier"
                    synchronize session
                    let reply =
                        if session.CodeVaCursor = req.CodeVaCursor && session.DataVaCursor = req.DataVaCursor
                           && session.NextFuncIdx = req.NextFuncIdx && session.NextIcSlotIndex = req.NextIcSlotIndex
                           && session.PermFreeCursor = req.PermFreeCursor && session.NextSymbolId = req.NextSymbolId
                           && (resp.Shapes.Length = 0 || session.NextShapeCounter = req.NextShapeCounter) then resp
                        else
                            match exchangeRaw (snapshot ()) observations with
                            | Error e -> failwith e
                            | Ok fresh -> fresh
                    prepareInstall reply
                    installResponse session reply |> entryOrFail |> int64))

let private armDeferred (session: RjsSession) (sites: CallSites option) (response: RjsCompileResponse) =
    for descriptor in response.LazyStubs do
        match tierDescriptor descriptor with
        | Some (site, funcId, ft, loop, threshold, trace) ->
            BaselineV4.registerWorkerTierSite site funcId ft loop threshold trace (captureTier session sites ft site)
        | None when descriptor.Flags = CallFeedbackDescriptor ->
            let table = Option.get sites
            let cell = descriptor.SourceId
            if cell <= 0 || cell >= response.NewNextFuncIdx then invalidOp "Invalid worker call feedback slot"
            match table.TryGetValue descriptor.FtIdx with
            | true, cells -> cells.Add cell
            | false, _ ->
                let cells = ResizeArray<int>()
                cells.Add cell
                table.Add(descriptor.FtIdx, cells)
        | None ->
            let ft = descriptor.FtIdx
            BaselineV4.registerWorkerLazyBody ft (fun () ->
                lock sessionLock (fun () ->
                    synchronize session
                    compileLazyBody session ft |> entryOrFail |> ignore))

let createLiveSession (seedShapeCount: int64 option) (log: string -> unit) : RjsSession =
    let sites =
        match Environment.GetEnvironmentVariable "JS_TIER_INLINE" with
        | "calls" | "fields" -> Some (CallSites())
        | _ -> None
    let ops : RjsHostOps = {
        ReadGuest = fun va dst off len ->
            Marshal.Copy(nativeint va, dst, off, len)
            true
        WriteGuest = fun va src off len ->
            Marshal.Copy(src, off, nativeint va, len)
            true
        InstallCodeRx = installCode
        ExchangeRequest = fun request ->
            let req = bindSources request
            let req =
                if sites.IsSome then { req with Flags = req.Flags ||| ReqFlagCallFeedback }
                else req
            match exchangeRaw req Array.empty with
            | Error e -> Error e
            | Ok response ->
                prepareInstall response
                Ok response
        Log = log
    }
    let session = createSession (liveSeed seedShapeCount) ops
    session.SentNames <- Some 0
    session.AfterInstall <- Some (armDeferred session sites)
    session

let mutable private pageSession : (int64 * RjsSession) option = None

/// A navigation or checkpoint restore can replace tables without changing any
/// of their addresses or sizes. Within a world, native thunks may advance the
/// cursors or intern new names between worker requests.
let withPageSession action =
    lock sessionLock (fun () ->
        let generation = NameSymbols.worldGeneration ()
        let session =
            match pageSession with
            | Some (world, session) when world = generation -> session
            | _ ->
                BaselineV4.clearWorkerLazyBodies ()
                let session = createLiveSession None ignore
                pageSession <- Some (generation, session)
                session
        synchronize session
        action session)

let compilePageSource (source: string) : nativeint =
    withPageSession (fun session ->
        compilePageScript session FuncTable.currentSourceUrl (Encoding.UTF8.GetBytes source) |> entryOrFail)

let compilePageModules cacheEntry modules edges entryIdx : nativeint =
    withPageSession (fun session -> compileModuleGraph session cacheEntry modules edges entryIdx |> entryOrFail)

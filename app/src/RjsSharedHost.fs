module App.RjsSharedHost

// ============================================================================
// Linux host for the shared Platform.RjsInstaller.
//
// App.RjsWorkerClient installs worker output with its own code. rbt-os installs it
// with Platform.RjsInstaller, from a seed exported beside the runtime image. This
// module runs that second path in the live Linux runtime (same table addresses,
// strict W^X code, a seed that went through the RJSR codec), so that a page or a
// test exercises exactly what rbt-os executes, without a VM.
//
// RBT_USE_RJS_WORKER=shared selects it for page scripts; --rjs-installer-test uses
// it directly.
// ============================================================================

open System
open System.Runtime.InteropServices
open System.Text
open Platform.RjsAbi
open Platform.RjsInstaller

let isEnabled () : bool =
    Environment.GetEnvironmentVariable("RBT_USE_RJS_WORKER") = "shared"

// Clear of the runtime's fixed reservations and of its own JIT segments.
[<Literal>]
let private CodeBase = 0x468000000000L

[<Literal>]
let private CodeSize = 0x10000000 // 256 MiB, demand-paged

[<Literal>]
let private RoDataSize = 0x10000000L

/// The managed side keeps its own copies of the allocation cursors. Bring them up to
/// `resp` before it is installed, so that a later native compile (a runtime thunk)
/// does not allocate over it, and make room for the new names.
let private reserveManaged (resp: RjsCompileResponse) =
    let heap = Js.Runtime.Heap.get()
    if resp.NewPermFreeCursor > heap.PermanentUsed then heap.SyncPermanentUsed resp.NewPermFreeCursor
    let mutable funcs = Js.Runtime.FuncTable.snapshot().Count
    while funcs < resp.NewNextFuncIdx do
        Js.Runtime.FuncTable.allocSlot () |> ignore
        funcs <- funcs + 1
    while Js.Compile.IcSlots.getICSlotCount () < int64 resp.NewNextIcSlotIndex do
        let slot = Js.Compile.IcSlots.allocICSlot ()
        // Demand-zero, as the slot is on rbt-os: RjsInstaller must initialise it.
        for off in 0 .. 8 .. 80 do Marshal.WriteInt64(slot + nativeint off, 0L)
    let names = Js.Runtime.NameSymbols.snapshot ()
    if resp.NewNextSymbolId > names.Capacity then
        let mutable capacity = max 1 names.Capacity
        while capacity < resp.NewNextSymbolId do capacity <- capacity * 2
        Js.Runtime.NameSymbols.restore { names with Capacity = capacity }

let private adoptInstalledNames () =
    let live = int (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.NameTableCount))
    let names = Js.Runtime.NameSymbols.snapshot ()
    if live > names.Count then
        Js.Runtime.NameSymbols.restore { names with Count = live; MapUsed = names.MapUsed + live - names.Count }

/// A session over the live runtime, seeded with its state now. `seedShapeCount`
/// overrides the shape counter of the seed: rbt-os exports the seed with the runtime
/// image, before the document VM has started and created shapes of its own.
let createLiveSession (seedShapeCount: int64 option) (log: string -> unit) : RjsSession =
    let roData =
        let flags = Js.Asm.Memory.Unix.MAP_PRIVATE ||| Js.Asm.Memory.Unix.MAP_ANON_FLAG
        let prot = Js.Asm.Memory.Unix.PROT_READ ||| Js.Asm.Memory.Unix.PROT_WRITE
        let p = Js.Asm.Memory.Unix.mmap(0n, unativeint RoDataSize, prot, flags, -1, 0L)
        if p = nativeint -1 then failwithf "RjsSharedHost: RoData mmap failed (errno %d)" (Marshal.GetLastWin32Error())
        int64 p
    let code = Js.Asm.Memory.DualMappedRegion(CodeSize, nativeint CodeBase)
    let seed =
        match decodeRequest (App.RjsWorkerClient.encodeLiveSeed (int64 code.ExecPtr) roData) with
        | Ok seed -> { seed with NextShapeCounter = defaultArg seedShapeCount seed.NextShapeCounter }
        | Error e -> failwithf "RjsSharedHost: seed does not decode: %s" e
    let ops : RjsHostOps = {
        ReadGuest = fun va dst off len ->
            Marshal.Copy(nativeint va, dst, off, len)
            true
        WriteGuest = fun va src off len ->
            Marshal.Copy(src, off, nativeint va, len)
            true
        InstallCodeRx = fun va bytes ->
            let gap = int (va - int64 code.ExecPtr) - code.Position
            if gap < 0 || code.Position + gap + bytes.Length > code.Size then
                Error (sprintf "code region cannot take %d bytes at 0x%X" bytes.Length va)
            else
                if gap > 0 then code.Write(Array.create gap 0xCCuy) |> ignore
                Ok (int64 (code.Write bytes))
        ExchangeRequest = fun req ->
            match decodeResponse (App.RjsWorkerClient.exchangeBytes (encodeRequest req)) with
            | Ok resp ->
                if resp.Status = StatusOk then reserveManaged resp
                Ok resp
            | Error e -> Error e
        Log = log
    }
    createSession seed ops

/// Fail with the installer's message, or return the entry address.
let entryOrFail (result: Result<int64, string>) : nativeint =
    match result with
    | Ok entry ->
        adoptInstalledNames ()
        nativeint entry
    | Error e -> failwithf "RjsInstaller: %s" e

/// The shape count of the engine image on disk: what rbt-os exports into its seed.
/// (Js.Program.currentRuntimeImageSnapshot recaptures the image, which collects: not
/// allowed here, inside a call from a running script.)
let private engineImageShapeCount () : int64 =
    let path = System.IO.Path.Combine(AppContext.BaseDirectory, "js-runtime-blv4.fsharp+javascript.snap")
    match Platform.SnapshotLoader.parseSnapshot (System.IO.File.ReadAllBytes path) with
    | Platform.SnapshotLoader.SnapOk image ->
        match image.RuntimeExtension with
        | Some extension -> extension.RuntimeImage.ShapeCount
        | None -> failwithf "RjsSharedHost: %s has no runtime image" path
    | Platform.SnapshotLoader.SnapErr e -> failwithf "RjsSharedHost: %s: %s" path e

let private pageSession =
    lazy (createLiveSession (Some (engineImageShapeCount ())) (eprintfn "%s"))

let compilePageSource (source: string) : nativeint =
    compilePageScript pageSession.Value "inline:page.js" (Encoding.UTF8.GetBytes source) |> entryOrFail

let compilePageModules (cacheEntry: bool) (mods: App.RjsWorkerClient.ModuleInput[]) (edges: App.RjsWorkerClient.ModuleEdgeInput[]) (entryIdx: int) : nativeint =
    let mods =
        mods |> Array.map (fun m ->
            { Url = m.Url; BaseUrl = m.BaseUrl; SourceUtf8 = Encoding.UTF8.GetBytes m.Source; SourceId = 0; ShmSourceOffset = 0; ShmSourceLength = 0 })
    let edges =
        edges |> Array.map (fun e ->
            { ImporterIdx = int e.ImporterIdx; TargetIdx = int e.TargetIdx; Specifier = e.Specifier })
    compileModuleGraph pageSession.Value cacheEntry mods edges entryIdx |> entryOrFail

module App.BrowserWasm

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open Js.Compile.Compile
open Js.Value.Tagged
open WasmEngine.Compile
open WasmEngine.Validation

module Slot = Js.QuoteLang.JsHeap.HiddenSlot
module Layout = Js.QuoteLang.TypedPtr.Offsets
module Shape = Js.QuoteLang.TypedPtr.HiddenShapeLayout
module Obj = Js.Object.JsObject
module Ctx = Js.Runtime.Context
module JsHeap = Js.QuoteLang.JsHeap

exception private ImportThrew

[<Struct>]
type private Invocation =
    | Direct of backing: struct (nativeint * int) voption
    | Importing of refresh: (unit -> struct (nativeint * int) voption) * dispatch: (int -> int64[] -> int64)

/// One asynchronous compilation (WebAssembly.compile, instantiate and their
/// streaming forms): the bytes are copied on the page's thread when it starts,
/// validated and compiled on the compile thread, and published into the realm
/// by the page's thread when a task of the page polls it (WebAssembly.js).
[<Sealed; AllowNullLiteral>]
type private CompileJob(bytes: byte[]) =
    let finished = new Threading.ManualResetEventSlim(false)
    let gate = obj()
    let mutable compiled: CompiledModule option = None
    let mutable error: string = null
    let mutable abandoned = false

    member _.Bytes = bytes

    member _.Run() =
        let started = Diagnostics.Stopwatch.GetTimestamp()
        let result, message =
            try
                match WasmEngine.Validation.validate bytes with
                | Error message -> None, message
                | Ok wasm -> Some(new CompiledModule(wasm, EntryPolicy.Page)), null
            with ex -> None, ex.Message
        if Environment.GetEnvironmentVariable "WASM_PAGE_TRACE" = "1" then
            eprintfn "[wasm-page] async compile bytes=%d tier=%s ms=%.1f%s" bytes.Length
                (match result with Some m -> m.CompilationTier | None -> "-")
                (Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds)
                (if String.IsNullOrEmpty message then "" else " error=" + message)
        lock gate (fun () ->
            if abandoned then result |> Option.iter (fun m -> (m :> IDisposable).Dispose())
            else
                compiled <- result
                error <- message)
        finished.Set()

    /// Published with no wait: the supervised harness links its prepared units on the page's thread.
    member _.Complete(module': CompiledModule) =
        compiled <- Some module'
        finished.Set()

    member _.Wait(milliseconds: int) = finished.Wait(milliseconds)

    member _.Take() =
        lock gate (fun () ->
            let result = struct (compiled, error)
            compiled <- None
            result)

    /// The realm went away first: a compile still running disposes its own result.
    member _.Abandon() =
        lock gate (fun () ->
            abandoned <- true
            compiled |> Option.iter (fun m -> (m :> IDisposable).Dispose())
            compiled <- None)

/// One compile thread per process takes the jobs in order; each compiles its
/// units on the worker pool (wasm/Compile.fs parallelUnits).
let private compileQueue = lazy (
    let queue = new Collections.Concurrent.BlockingCollection<CompileJob>()
    let thread =
        Threading.Thread((fun () ->
            for job in queue.GetConsumingEnumerable() do
                try job.Run() with _ -> ()), 16 * 1024 * 1024)
    thread.IsBackground <- true
    thread.Name <- "wasm-page-compile"
    thread.Start()
    queue)

let private resultKindCode = function
    | ValueNone -> 0
    | ValueSome WasmEngine.Ast.I32 -> 1
    | ValueSome WasmEngine.Ast.F64 -> 2
    | ValueSome WasmEngine.Ast.I64 -> 3
    | ValueSome WasmEngine.Ast.F32 -> 4

let private paramTypeCode (signature: WasmEngine.WasmIR.CallableSignature) (index: int) =
    if uint index >= uint signature.Arity then -1
    else
        let bit = 1u <<< index
        if (signature.I64ParameterMask &&& bit) <> 0u then 1
        elif (signature.F32ParameterMask &&& bit) <> 0u then 2
        elif (signature.F64ParameterMask &&& bit) <> 0u then 3
        else 0

/// Kept in the existing browser world checkpoint, never in JS or a process-wide handle table.
type Realm(serial: int) =
    // Engines set no such counts. This realm keeps every module and instance
    // until the page goes away (nothing tells it that the JS heap dropped a
    // WebAssembly.Module or Instance), so it bounds how many a page creates.
    let moduleLimit = 1024
    let modules = ResizeArray<CompiledModule>()
    let moduleBytes = ResizeArray<byte[]>()
    let moduleSharedHandles = Collections.Generic.Dictionary<int, int>()
    let instanceLimit = 1024
    // Memory handles are independent of instance handles. A standalone memory
    // or an instance-defined export is charged once, regardless of its importers.
    let memoryLimit = 1024
    let memories = ResizeArray<BorrowedMemory>()
    let sharedHandles = Collections.Generic.Dictionary<int, int>()
    let instances = ResizeArray<struct (ValidatedInstance * bool * int)>()

    let createSharedMemoryFromRegistry (initial: int) (maximum: int) : struct (int * BorrowedMemory) =
        let initBytes = int64 initial <<< 16
        let maxBytes = int64 maximum <<< 16
        let struct (handleId, _, _) = Js.Runtime.SharedBuffer.SharedBufferRegistry.create initBytes maxBytes false true
        try
            match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor handleId with
            | None -> invalidOp "Missing SharedBufferDescriptor"
            | Some d ->
                let limits : WasmEngine.Ast.MemType = { Min = initial; Max = Some maximum; Shared = true }
                let mem = BorrowedMemory.FromSharedDescriptor(limits, d.Fd, d.BasePtr, d.LengthPtr, d.DataPtr, false)
                struct (handleId, mem)
        with _ ->
            Js.Runtime.SharedBuffer.SharedBufferRegistry.release handleId
            reraise ()
    // The native instance keeps this relay, never a JS value. An export binds it
    // only while Invoke is on the stack; nested entries restore the outer call.
    let mutable dispatchImport : int -> int64[] -> int64 = fun _ _ -> invalidOp "No active Wasm import call"
    let import index args = dispatchImport index args
    let externalTable callbackIndex args = dispatchImport (-(callbackIndex + 2)) args
    let mutable lastResult = 0L
    let mutable disposed = false
    let jobs = Collections.Generic.Dictionary<int, CompileJob>()
    let mutable nextJob = 0
    // The message of the last failed compilation, read by WebAssembly.js.
    let mutable lastError = ""
    // The import or export entry whose fields the page reads next.
    let mutable selectedEntry = 0
    let publish (compiled: CompiledModule) (bytes: byte[]) =
        if modules.Count >= moduleLimit then
            (compiled :> IDisposable).Dispose()
            lastError <- sprintf "This page already holds %d WebAssembly modules" moduleLimit
            -1
        else
            try
                modules.Add compiled
                moduleBytes.Add bytes
            with _ ->
                if moduleBytes.Count < modules.Count then
                    modules.RemoveAt(modules.Count - 1)
                (compiled :> IDisposable).Dispose()
                reraise()
            modules.Count

    // One raw byte per Wasm byte in a width-1 BytesBlock (no 4x Smi scaling).
    let backingCost (length: int64) =
        int64 Layout.BlockData + length
    // Include the complete staged replacement alongside the current backing.
    // The ArrayBuffer byte length must also be representable as a JS Smi.
    let oldSpaceSize = Ctx.readCtx64 (int Js.IR.RuntimeContextLayout.GcOldSpaceSize)
    let linearBudget = min (384L * 1024L * 1024L + 1024L) (oldSpaceSize / 2L)
    let mutable chargedBytes = 0L
    // Synchronous JS finally blocks unwind these in order, even if an
    // ArrayBuffer constructor/prototype lookup reenters the Wasm facade.
    let pending = ResizeArray<struct (int * int64)>()
    let reserve key cost jsBacked =
        let fitsHeap () =
            let oldBase = Ctx.readCtx64 (int Js.IR.RuntimeContextLayout.GcOldCurBase)
            let oldFree = oldSpaceSize - (Ctx.readCtx64 (int Ctx.ContextOffsets.OldAllocPtr) - oldBase)
            cost <= oldFree - Ctx.readCtx64 (int Ctx.ContextOffsets.YoungSize)
        if cost < 0L || cost > linearBudget - chargedBytes || pending.Count >= instanceLimit
           || (jsBacked && (cost > backingCost 268435455L || not (fitsHeap ()))) then false
        else
            pending.Add(struct (key, cost))
            chargedBytes <- chargedBytes + cost
            true
    let isPending key cost =
        pending.Count > 0 && pending.[pending.Count - 1] = struct (key, cost)
    let commitReservation retired =
        pending.[pending.Count - 1] <- struct (0, 0L)
        chargedBytes <- chargedBytes - retired
    // A memory the module keeps to itself is a reservation (wasm/Compile.fs
    // LinearMemory) that costs address space, not JS heap: its whole capacity,
    // up to 4 GiB, is charged against the realm's address space instead.
    let initialCost (compiled: CompiledModule) =
        if compiled.IsSharedMemory then 0L
        else
            match compiled.DefinedExportMemory with
            | Some limits -> backingCost (int64 limits.Min <<< 16)
            | None -> 0L
    let addressSpaceBudget = 1L <<< 40 // 1 TiB, as V8 bounds its Wasm memory reservations
    let mutable reservedAddressSpace = 0L

    member _.Serial = serial

    member _.Validate(bytes: byte[]) = isValidBinary bytes

    member internal _.CanCompile(length: int) =
        not disposed && modules.Count < moduleLimit && length <= MaxModuleBytes

    /// Synchronous (new WebAssembly.Module): a module handle, 0 for a
    /// CompileError (LastError says why) or -1 past the realm's module count.
    member this.Compile(bytes: byte[]) =
        if not (this.CanCompile bytes.Length) then
            lastError <- sprintf "This page already holds %d WebAssembly modules" moduleLimit
            -1
        else
            // Synchronous host work: it runs outside the calling script's
            // execution budget (Js.Program.withoutExecutionBudget).
            Js.Program.withoutExecutionBudget (fun () ->
                match WasmEngine.Compile.tryLoadSupervisedModule bytes with
                | ValueSome compiled -> publish compiled bytes
                | ValueNone ->
                    let started = Diagnostics.Stopwatch.GetTimestamp()
                    let result =
                        match WasmEngine.Validation.validate bytes with
                        | Error message ->
                            lastError <- message
                            0
                        | Ok wasm ->
                            // A module that validates but that this engine cannot
                            // compile (a frame or code limit) is a CompileError too.
                            match (try Ok(new CompiledModule(wasm, EntryPolicy.Page)) with ex -> Error ex.Message) with
                            | Ok compiled -> publish compiled bytes
                            | Error message ->
                                lastError <- message
                                0
                    if Environment.GetEnvironmentVariable "WASM_PAGE_TRACE" = "1" then
                        eprintfn "[wasm-page] sync compile bytes=%d ms=%.1f result=%d" bytes.Length
                            (Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds) result
                    result)

    /// Asynchronous: a ticket for PollCompile, or -1 past the module count.
    member this.StartCompile(bytes: byte[]) =
        if not (this.CanCompile bytes.Length) then
            lastError <- sprintf "This page already holds %d WebAssembly modules" moduleLimit
            -1
        else
            nextJob <- nextJob + 1
            let job = CompileJob(bytes)
            jobs.[nextJob] <- job
            match WasmEngine.Compile.tryLoadSupervisedModule bytes with
            | ValueSome compiled -> job.Complete compiled
            | ValueNone -> compileQueue.Value.Add job
            nextJob

    /// Wait at most `milliseconds` for a ticket: 0 while it compiles, then
    /// the module handle, -3 for a CompileError (LastError) or -1 past the
    /// module count. A finished ticket is gone.
    member _.PollCompile(ticket: int, milliseconds: int) =
        match jobs.TryGetValue ticket with
        | false, _ -> -1
        | true, job ->
            if disposed then -1
            elif not (job.Wait(max 0 (min milliseconds 50))) then 0
            else
                jobs.Remove ticket |> ignore
                match job.Take() with
                | struct (Some compiled, _) ->
                    let handle = publish compiled job.Bytes
                    if Environment.GetEnvironmentVariable "WASM_PAGE_TRACE" = "1" then
                        eprintfn "[wasm-page] published ticket=%d handle=%d" ticket handle
                    handle
                | struct (None, message) ->
                    lastError <- (if String.IsNullOrEmpty message then "WebAssembly compilation failed" else message)
                    -3

    member _.LastErrorField(index: int) =
        if index < 0 then lastError.Length
        elif index < lastError.Length then int lastError.[index]
        else -1

    member _.SelectEntry(index: int) =
        selectedEntry <- index
        0

    member internal _.ReserveStandalone(pages: int) =
        not disposed && memories.Count < memoryLimit && uint pages <= uint MaxMemoryPages
        && reserve 0 (backingCost (int64 pages <<< 16)) true

    member internal _.CreateStandalone(length: int, maximum: int) =
        if disposed || memories.Count >= memoryLimit || not (isPending 0 (backingCost (int64 length))) then -1
        else
            let limits : WasmEngine.Ast.MemType =
                { Min = length >>> 16; Max = (if maximum = -1 then None else Some maximum); Shared = false }
            memories.Add(new BorrowedMemory(limits))
            commitReservation 0L
            memories.Count

    member internal _.CreateSharedStandalone(initial: int, maximum: int) =
        if disposed || memories.Count >= memoryLimit
           || uint initial > uint MaxMemoryPages
           || uint maximum > uint MaxMemoryPages
           || initial > maximum then -1
        else
            let created =
                try Some (createSharedMemoryFromRegistry initial maximum)
                with _ -> None
            match created with
            | None -> -1
            | Some struct (handleId, mem) ->
                memories.Add mem
                sharedHandles.[memories.Count] <- handleId
                memories.Count

    member internal _.AdoptSharedMemory(handleId: int, maxPages: int) =
        if disposed || memories.Count >= memoryLimit || uint maxPages > uint MaxMemoryPages then -1
        else
            match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor handleId with
            | None -> -1
            | Some d ->
                let expectedMaxBytes = int64 maxPages <<< 16
                if d.MaxByteLength <> expectedMaxBytes || (d.Flags &&& Js.Runtime.SharedBuffer.FlagWasm) = 0L then -1
                else
                    let curBytes = Js.Runtime.SharedBuffer.atomicLoad d.LengthPtr 8
                    let curPages = int (curBytes >>> 16)
                    if curPages < 0 || curPages > maxPages then -1
                    else
                        Js.Runtime.SharedBuffer.SharedBufferRegistry.retain handleId
                        try
                            let limits : WasmEngine.Ast.MemType = { Min = curPages; Max = Some maxPages; Shared = true }
                            let mem = BorrowedMemory.FromSharedDescriptor(limits, d.Fd, d.BasePtr, d.LengthPtr, d.DataPtr, false)
                            memories.Add mem
                            sharedHandles.[memories.Count] <- handleId
                            memories.Count
                        with _ ->
                            Js.Runtime.SharedBuffer.SharedBufferRegistry.release handleId
                            -1

    member internal _.GrowShared(id: int, deltaPages: int) =
        if disposed || id <= 0 || id > memories.Count then -1
        else
            let mem = memories.[id - 1]
            if not mem.Shared then -1 else mem.GrowShared(deltaPages)

    member internal _.SharedMemoryField(id: int, field: int) =
        if disposed || id <= 0 || id > memories.Count then -1
        else
            let mem = memories.[id - 1]
            match field with
            | 0 -> int (mem.ByteLength >>> 16)
            | 1 -> if mem.Shared then 1 else 0
            | 2 -> mem.MaxPages
            | 3 -> mem.SharedMemfd
            | 4 ->
                match sharedHandles.TryGetValue id with
                | true, h -> h
                | false, _ -> -1
            | _ -> -1

    member internal _.TrySharedMemory(id: int) : BorrowedMemory option =
        if disposed || id <= 0 || id > memories.Count then None
        else
            let mem = memories.[id - 1]
            if mem.Shared then Some mem else None

    member _.ReserveInstanceMemory(id: int) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then -2
        else
            let compiled = modules.[id - 1]
            if compiled.DefinedExportMemory.IsSome && memories.Count >= memoryLimit then -2
            elif compiled.DefinedExportMemory.IsNone && compiled.OwnedMemoryBytes > addressSpaceBudget - reservedAddressSpace then -2
            elif reserve id (initialCost compiled) (compiled.DefinedExportMemory.IsSome && not compiled.IsSharedMemory) then
                match compiled.DefinedExportMemory with
                | Some limits -> limits.Min <<< 16
                | None -> -1
            else -2

    member _.EndMemoryReservation() =
        let index = pending.Count - 1
        let struct (_, cost) = pending.[index]
        pending.RemoveAt index
        chargedBytes <- chargedBytes - cost

    member _.Instantiate(id: int, memoryId: int, backing: struct (nativeint * int) voption) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then 0
        else
            let compiled = modules.[id - 1]
            let fresh = compiled.DefinedExportMemory.IsSome
            if not (isPending id (initialCost compiled)) || compiled.ImportedMemory.IsSome <> (memoryId > 0)
               || (fresh || memoryId > 0) <> backing.IsSome then 0
            elif fresh && memories.Count >= memoryLimit then -3
            else
                let hasCallback = compiled.FunctionImportCount <> 0 || compiled.UsesHostMemoryGrow
                let mutable freshSharedHandleId = -1
                let instance =
                    try
                        Some(
                            if compiled.IsSharedMemory && fresh then
                                let limits = compiled.DefinedExportMemory.Value
                                let struct (handleId, mem) = createSharedMemoryFromRegistry limits.Min (defaultArg limits.Max MaxMemoryPages)
                                try
                                    let callback = if hasCallback then Some import else None
                                    let inst = compiled.Instantiate(mem, ?callback = callback, externalCallback = externalTable)
                                    freshSharedHandleId <- handleId
                                    inst
                                with _ ->
                                    (mem :> IDisposable).Dispose()
                                    Js.Runtime.SharedBuffer.SharedBufferRegistry.release handleId
                                    reraise()
                            elif compiled.IsSharedMemory && memoryId > 0 then
                                let mem = memories.[memoryId - 1]
                                let callback = if hasCallback then Some import else None
                                compiled.Instantiate(mem, ?callback = callback, externalCallback = externalTable)
                            else
                                match backing with
                                | ValueSome(struct (words, length)) ->
                                    let memory = if fresh then None else Some memories.[memoryId - 1]
                                    let callback = if hasCallback then Some import else None
                                    compiled.Instantiate(words, length, ?callback = callback, ?importedMemory = memory, externalCallback = externalTable)
                                | ValueNone when hasCallback -> compiled.Instantiate(Some import, Some externalTable)
                                | ValueNone -> compiled.Instantiate(None, Some externalTable))
                    with :? OutOfMemoryException -> None
                // -3: the system refused the memory reservation (a RangeError in JS).
                match instance with
                | None -> -3
                | Some instance ->
                    if fresh then
                        memories.Add instance.BorrowedMemory.Value
                        if freshSharedHandleId > 0 then sharedHandles.[memories.Count] <- freshSharedHandleId
                    let owner = if fresh then memories.Count else memoryId
                    instances.Add(struct (instance, hasCallback, owner))
                    if backing.IsNone then reservedAddressSpace <- reservedAddressSpace + compiled.OwnedMemoryBytes
                    commitReservation 0L
                    instances.Count

    member private _.Instance(id: int) =
        if disposed || id <= 0 || id > instances.Count then invalidArg (nameof id) "Unknown Wasm instance"
        instances.[id - 1]

    member internal this.BorrowedInstance(id: int) =
        let struct (instance, _, _) = this.Instance id
        instance

    member internal this.InstanceMemoryId(id: int) =
        let struct (_, _, memoryId) = this.Instance id
        memoryId

    member internal _.ReserveGrowth(id, deltaPages) =
        let pages = memories.[id - 1].GrowTarget(deltaPages)
        if pages >= 0 && reserve (-id) (backingCost (int64 pages * 65536L)) true then pages else -1

    member internal _.ReplaceMemory(id, oldWords, oldLength, newWords, newLength) =
        if newLength < oldLength || oldLength < 0 || not (isPending (-id) (backingCost (int64 newLength))) then -1
        else
            let result = memories.[id - 1].Replace(oldWords, oldLength, newWords, newLength)
            if result >= 0 then commitReservation (backingCost (int64 oldLength))
            result

    member internal this.HasImports(id: int) =
        let struct (instance, hasImports, _) = this.Instance id
        hasImports || instance.HasExternalTable

    member internal this.TableSet(id: int, target: int) =
        let instance = this.BorrowedInstance id
        if target >= -1 then instance.TableSetLocal(selectedEntry, target)
        else instance.TableSetExternal(selectedEntry, -target - 2)

    member internal this.RegisterExternalTableFunction(id: int, text: string) =
        if disposed || id <= 0 || id > instances.Count || text.Length < 4 then -1
        else
            let callbackIndex = int text.[0] ||| (int text.[1] <<< 16)
            let resKind =
                match int text.[2] with
                | 0 -> ValueSome ValueNone
                | 1 -> ValueSome (ValueSome WasmEngine.Ast.I32)
                | 2 -> ValueSome (ValueSome WasmEngine.Ast.F64)
                | 3 -> ValueSome (ValueSome WasmEngine.Ast.I64)
                | 4 -> ValueSome (ValueSome WasmEngine.Ast.F32)
                | _ -> ValueNone
            let arity = int text.[3]
            if callbackIndex < 0 || resKind.IsNone || arity < 0 || arity > 32 || text.Length <> 4 + arity then -1
            else
                let mutable ok = true
                let paramTypes = Array.zeroCreate<WasmEngine.Ast.ValType> arity
                for i = 0 to arity - 1 do
                    match int text.[4 + i] with
                    | 0 -> paramTypes.[i] <- WasmEngine.Ast.I32
                    | 1 -> paramTypes.[i] <- WasmEngine.Ast.I64
                    | 2 -> paramTypes.[i] <- WasmEngine.Ast.F32
                    | 3 -> paramTypes.[i] <- WasmEngine.Ast.F64
                    | _ -> ok <- false
                if not ok then -1
                else (this.BorrowedInstance id).AddExternalTableFunction(paramTypes, resKind.Value, callbackIndex)

    member internal _.ImportCount(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else modules.[id - 1].ImportCount

    member internal _.UsesHostMemoryGrow(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        elif modules.[id - 1].UsesHostMemoryGrow then 1
        else 0

    member internal this.ExportSignature(id: int, index: int) =
        let signature = (this.BorrowedInstance id).CallableSignature index
        signature.Arity * 8 + resultKindCode signature.Result

    member internal this.SelectedParamType(id: int, paramIndex: int) =
        let signature = (this.BorrowedInstance id).CallableSignature selectedEntry
        paramTypeCode signature paramIndex

    member internal _.ImportField(id: int, field: int) =
        if disposed || id <= 0 || id > modules.Count || field < 0 then -1
        else
            let compiled = modules.[id - 1]
            let index = selectedEntry
            if index >= compiled.ImportCount then -1
            else
                let struct (namespaceName, name, signature) = compiled.ImportAt index
                match field with
                | 0 -> namespaceName.Length
                | 1 -> name.Length
                | 2 ->
                    match signature with
                    | ValueSome fn -> fn.Arity * 8 + resultKindCode fn.Result
                    | ValueNone -> -1 // memory
                | n when n - 3 < namespaceName.Length -> int namespaceName.[n - 3]
                | n when n - 3 - namespaceName.Length < name.Length -> int name.[n - 3 - namespaceName.Length]
                | n -> paramTypeCode signature.Value (n - 3 - namespaceName.Length - name.Length)

    member _.ExportCount(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else modules.[id - 1].ExportCount

    member _.StartFunction(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else defaultArg modules.[id - 1].StartFunction -1

    member _.ExportModuleShared(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else
            match moduleSharedHandles.TryGetValue id with
            | true, h -> h
            | false, _ ->
                let bytes = moduleBytes.[id - 1]
                if obj.ReferenceEquals(bytes, null) || bytes.Length = 0 then -1
                else
                    try
                        let struct (handleId, _, _) =
                            Js.Runtime.SharedBuffer.SharedBufferRegistry.create (int64 bytes.Length) (int64 bytes.Length) false false
                        match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor handleId with
                        | None ->
                            Js.Runtime.SharedBuffer.SharedBufferRegistry.release handleId
                            -1
                        | Some d ->
                            Marshal.Copy(bytes, 0, d.DataPtr, bytes.Length)
                            moduleSharedHandles.[id] <- handleId
                            handleId
                    with _ -> -1

    member this.AdoptModuleShared(handleId: int) =
        if disposed || handleId <= 0 then
            lastError <- "Invalid shared WebAssembly.Module handle"
            -1
        else
            match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor handleId with
            | None ->
                lastError <- "Missing shared WebAssembly.Module descriptor"
                -1
            | Some d ->
                let curBytes = Js.Runtime.SharedBuffer.atomicLoad d.LengthPtr 8
                let len = int curBytes
                let bytes =
                    try
                        if len <= 0 || int64 len <> curBytes || len > MaxModuleBytes then None
                        else
                            let buf = Array.zeroCreate<byte> len
                            Marshal.Copy(d.DataPtr, buf, 0, len)
                            Some buf
                    finally
                        Js.Runtime.SharedBuffer.SharedBufferRegistry.release handleId
                match bytes with
                | None ->
                    lastError <- "Invalid shared WebAssembly.Module size"
                    -1
                | Some buf -> this.Compile buf

    member _.ExportField(id: int, field: int) =
        if disposed || id <= 0 || id > modules.Count || field < 0 then -1
        else
            let compiled = modules.[id - 1]
            let index = selectedEntry
            if index >= compiled.ExportCount then -1
            else
                // Nonnegative targets are function indices; each other export kind has a sentinel.
                let struct (name, target) =
                    match compiled.ExportAt index with
                    | ExportDescriptor.Function(name, fn, _) -> struct (name, fn)
                    | ExportDescriptor.Memory name -> struct (name, -1)
                    | ExportDescriptor.Table name -> struct (name, -2)
                match field with
                | 0 -> target
                | 1 -> name.Length
                | n when n - 2 < name.Length -> int name.[n - 2]
                | _ -> -1

    member private _.InvokeCore(id: int, arguments: string, invocation: Invocation) =
        // Header: instance id, then the function index in two 16-bit halves.
        if disposed || id <= 0 || id > instances.Count || arguments.Length < 3 || arguments.Length % 2 <> 1 then -1
        else
            let fn = int arguments.[1] ||| (int arguments.[2] <<< 16)
            let struct (instance, hasImports, _) = instances.[id - 1]
            let signature = instance.CallableSignature fn
            let mask = signature.F64ParameterMask ||| signature.I64ParameterMask
            let wide = System.Numerics.BitOperations.PopCount(mask)
            if arguments.Length <> 3 + 2 * (signature.Arity + wide) then
                invalidArg (nameof arguments) "Incorrect Wasm invocation packet length"
            let argv = if signature.Arity = 0 then Array.empty else Array.zeroCreate<int64> signature.Arity
            let word p = int32 arguments.[p] ||| (int32 arguments.[p + 1] <<< 16)
            let mutable p = 3
            for i = 0 to argv.Length - 1 do
                let low = word p
                p <- p + 2
                let bit = 1u <<< i
                if (mask &&& bit) = 0u then
                    argv.[i] <- if (signature.F32ParameterMask &&& bit) <> 0u then int64 (uint32 low) else int64 low
                else
                    argv.[i] <- int64 (uint32 low) ||| (int64 (word p) <<< 32)
                    p <- p + 2
            let result =
                match invocation with
                | Importing(refresh, dispatch) when hasImports || instance.HasExternalTable ->
                    let outer = dispatchImport
                    dispatchImport <- dispatch
                    try instance.Invoke(fn, argv, refresh)
                    finally dispatchImport <- outer
                | Direct(ValueSome(struct (words, length))) when not hasImports -> instance.Invoke(fn, argv, words, length)
                | Direct ValueNone when not hasImports -> instance.Invoke(fn, argv)
                | _ -> invalidOp "Incorrect Wasm invocation state"
            lastResult <- result
            int (result &&& 65535L)

    member this.Invoke(id: int, arguments: string, backing: struct (nativeint * int) voption) =
        this.InvokeCore(id, arguments, Direct backing)

    member internal this.InvokeImported(id, arguments, refresh, dispatch) =
        this.InvokeCore(id, arguments, Importing(refresh, dispatch))

    member _.ResultLane lane = int ((lastResult >>> (16 * lane)) &&& 65535L)

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                for job in jobs.Values do job.Abandon()
                jobs.Clear()
                for struct (instance, _, _) in instances do (instance :> IDisposable).Dispose()
                instances.Clear()
                for mem in memories do (mem :> IDisposable).Dispose()
                memories.Clear()
                for h in sharedHandles.Values do Js.Runtime.SharedBuffer.SharedBufferRegistry.release h
                sharedHandles.Clear()
                for h in moduleSharedHandles.Values do Js.Runtime.SharedBuffer.SharedBufferRegistry.release h
                moduleSharedHandles.Clear()
                for compiled in modules do (compiled :> IDisposable).Dispose()
                modules.Clear()
                moduleBytes.Clear()

let mutable private active: Realm option = None
let capture () = active
let restore realm = active <- realm

let dispose realm = realm |> Option.iter (fun (value: Realm) -> (value :> IDisposable).Dispose())

let disposeActive () =
    dispose active
    active <- None

let private smi bits =
    let value = int32 bits
    if value &&& 7 = 1 then value >>> 3 else -1

// None of the following source reads may invoke JS or collect in the JS heap.
// Only tagged references from the command and the runtime's own fields are
// decompressed; a public property, numeric handle or JS-supplied address is never used.
let private liveValue value =
    let mutable v = value
    while isHeap v && readHeapTagVal v = 7uy do
        v <- Marshal.ReadInt32(nativeint (heapAbsolute v), sizeof<int32>)
    v

[<Struct>]
type private HiddenSlots = { ShapeId: int64; Props: nativeint; Capacity: int }

let private hiddenSlots value =
    let v = liveValue value
    if not (isObject v) then Unchecked.defaultof<HiddenSlots>
    else
        let storage = Marshal.ReadInt32(Obj.hiddenRefAddress (nativeint (heapAbsolute v))) |> liveValue
        if not (isObject storage) then Unchecked.defaultof<HiddenSlots>
        else
            let address = nativeint (heapAbsolute storage)
            let props = Marshal.ReadInt32(Obj.propsRefAddress address) |> liveValue
            if not (isHeap props) || readHeapTagVal props <> byte Layout.PropsArrayTag then Unchecked.defaultof<HiddenSlots>
            else
                let propsAddress = nativeint (heapAbsolute props)
                { ShapeId = int64 (Marshal.ReadInt32(Obj.shapeIdAddress address))
                  Props = propsAddress
                  Capacity = int (uint32 (Marshal.ReadInt32 propsAddress) >>> int Layout.PropsArrayCapShift) }

// The shape table and dense property array used by the runtime's hidden_slot_get.
let private hiddenAddress slots slotId =
    let count = Ctx.readCtx64 (int Ctx.ContextOffsets.HiddenShapeCount)
    let table = Ctx.readCtx (int Ctx.ContextOffsets.HiddenShapeEntriesBase)
    let rec find shape =
        let index = shape >>> Shape.ShapeIdShift
        if index <= 0L || index >= count || index >= int64 Shape.EntryCapacity
           || (shape &&& ((1L <<< Shape.ShapeIdShift) - 1L)) <> Shape.ShapeIdTag then 0n
        else
            let entry = Marshal.PtrToStructure<Js.QuoteLang.TypedPtr.HiddenShapeEntry>(
                            table + nativeint (index * int64 Ctx.NativeHiddenShapeEntrySize))
            if entry.SlotId = slotId then
                if entry.DenseIndex < 0L || entry.DenseIndex >= int64 slots.Capacity then 0n
                else Obj.propsSlotAddress slots.Props (int entry.DenseIndex)
            elif entry.ParentShapeId < shape then find entry.ParentShapeId
            else 0n
    find slots.ShapeId

let private readSlot addr = if addr = 0n then jsUndefined else Marshal.ReadInt32 addr
let private hidden slots key = readSlot (hiddenAddress slots key)

[<Struct>]
type private ByteStorage =
    | HeapBytes of data: nativeint
    | HeapWords of data: nativeint
    | HostChain of chainId: int * chainOffset: int

let private bytesBlock data =
    let v = liveValue data
    if not (isHeap v) || readHeapTagVal v <> byte Layout.BytesBlockTag then ValueNone
    else
        let addr = nativeint (heapAbsolute v)
        let header = uint32 (Marshal.ReadInt32 addr)
        if (header &&& 0xFFFFu) <> uint32 (Layout.bytesBlockHeader 1L) then ValueNone
        else
            let length = Marshal.ReadInt32(addr, int Layout.BlockLength)
            if length < 0 then ValueNone
            else ValueSome(struct (addr + nativeint Layout.BlockData, length))

let private heapWords rawOnly data =
    if not (isArray data) then ValueNone
    else
        let addr = nativeint (heapAbsolute data)
        let header = uint32 (Marshal.ReadInt32 addr)
        let magic = (header >>> 8) &&& 255u
        // BrowserNetworkRuntime also creates genuine buffers backed by ordinary
        // JS arrays (e.g. Response.arrayBuffer from text), not just Arr.createRaw.
        if magic <> uint32 Layout.RawPayloadMagic && (rawOnly || magic <> 0x42u) then ValueNone
        else
            let shortLength = int (header >>> 16)
            if shortLength = int Layout.LargeArrayLengthSentinel then
                let length = Marshal.ReadInt32(addr, int Layout.LargeArrayLength)
                let capacity = Marshal.ReadInt32(addr, int Layout.LargeArrayCapacity)
                if length < 0 || length > capacity then ValueNone
                else ValueSome(struct (addr + nativeint Layout.LargeArrayData, length))
            else
                // For a small array the inline length is itself the minimum
                // allocated capacity (the companion may reserve extra slots).
                ValueSome(struct (addr + nativeint Layout.ArrayData, shortLength))

let private backing slots =
    let data = liveValue (hidden slots Slot.arrayBufferData)
    match bytesBlock data with
    | ValueSome(struct (bytesPtr, length)) -> ValueSome(struct (HeapBytes bytesPtr, length))
    | ValueNone ->
        if isArray data then
            match heapWords false data with
            | ValueSome(struct (words, length)) -> ValueSome(struct (HeapWords words, length))
            | ValueNone -> ValueNone
        elif data = jsUndefined then
            let id = smi (int64 (hidden slots Slot.arrayBufferHostChain))
            let offset = smi (int64 (hidden slots Slot.arrayBufferHostOffset))
            let length = smi (int64 (hidden slots Slot.arrayBufferHostLength))
            if id <= 0 || offset < 0 || length < 0 then ValueNone
            else
                match Browser.SharedMemory.immutableBufferChainLength id with
                | Some total when offset <= total && length <= total - offset ->
                    ValueSome(struct (HostChain(id, offset), length))
                | _ -> ValueNone
        else ValueNone // jsNull marks a detached buffer; it cannot fall back to a host chain.

// Private holder shared with WebAssembly.js. The native side never stores a JS
// reference outside the JS heap: GC can move the holder and both its buffers.
let private holderSlot (holder: nativeint) index =
    holder + nativeint Layout.ArrayData + nativeint (index * sizeof<int32>)

let private memoryHolder serial owner =
    if not (isArray owner) then invalidArg "buffer" "Unbranded Wasm memory"
    let addr = nativeint (heapAbsolute owner)
    let header = uint32 (Marshal.ReadInt32 addr)
    if header >>> 16 <> 5u || ((header >>> 8) &&& 255u) <> 0x42u
       || Marshal.ReadInt32(holderSlot addr 0) <> mkSmi (serial <<< 6) then
        invalidArg "buffer" "Incorrect Wasm memory holder"
    let memoryId = smi (int64 (Marshal.ReadInt32(holderSlot addr 1)))
    let current = smi (int64 (Marshal.ReadInt32(holderSlot addr 2)))
    if memoryId < 0 || (current <> 3 && current <> 4) then invalidArg "buffer" "Invalid Wasm memory state"
    struct (addr, memoryId, current)

let private rawBacking data =
    match bytesBlock (liveValue data) with
    | ValueSome backing -> backing
    | ValueNone -> invalidArg "buffer" "Expected a raw ArrayBuffer backing"

let private borrowedBacking (realm: Realm) serial bits =
    if int32 bits = jsUndefined then struct (0, ValueNone)
    else
        let buffer = liveValue (int32 bits)
        let slots = hiddenSlots buffer
        let struct (holder, id, current) = memoryHolder serial (liveValue (hidden slots Slot.wasmMemoryOwner))
        if liveValue (Marshal.ReadInt32(holderSlot holder current)) <> buffer then
            invalidArg "buffer" "Incorrect or stale Wasm memory"
        match realm.TrySharedMemory id with
        | Some sharedMem -> struct (id, ValueSome(struct (sharedMem.SharedDataPtr, int sharedMem.ByteLength)))
        | None -> struct (id, ValueSome(rawBacking (hidden slots Slot.arrayBufferData)))

// Imported instances pass a fixed dense JS array. It owns the dispatcher, its
// exception slot, and the memory holder (not a particular, detachable buffer).
// Native writes only Smis; all reference stores are made by JS with its barrier.
let private activationAddress (value: int64) =
    let v = liveValue (int32 value)
    if not (isArray v) then invalidArg "activation" "Expected a Wasm import activation"
    let addr = nativeint (heapAbsolute v)
    let header = uint32 (Marshal.ReadInt32 addr)
    if header >>> 16 <> 137u || ((header >>> 8) &&& 255u) <> 0x42u then
        invalidArg "activation" "Invalid Wasm import activation"
    addr

let private invokeImported (realm: Realm) (entry: CompiledFuncWithHeap) id text bits =
    let scratch = int Ctx.ContextOffsets.RuntimeScratchRoot0
    let exceptionValue = int Ctx.ContextOffsets.ExceptionValue
    let entryRbp = int Ctx.ContextOffsets.EntryRBP
    let outerEntry = Ctx.readCtx64 entryRbp
    Js.Runtime.Roots.withRoots [| bits; Ctx.readCtx64 scratch; Ctx.readCtx64 exceptionValue |] (fun rooted ->
        let activation () = activationAddress (rooted 0)
        let refresh () =
            let owner = liveValue (Marshal.ReadInt32(holderSlot (activation ()) 0))
            if owner = jsUndefined then ValueNone
            else
                let struct (holder, ownerId, current) = memoryHolder realm.Serial owner
                if ownerId <> realm.InstanceMemoryId id then invalidArg "activation" "Incorrect Wasm memory owner"
                let buffer = liveValue (Marshal.ReadInt32(holderSlot holder current))
                let slots = hiddenSlots buffer
                if liveValue (hidden slots Slot.wasmMemoryOwner) <> owner then
                    invalidArg "buffer" "Unbranded Wasm memory buffer"
                match realm.TrySharedMemory ownerId with
                | Some sharedMem -> ValueSome(struct (sharedMem.SharedDataPtr, int sharedMem.ByteLength))
                | None -> ValueSome(rawBacking (hidden slots Slot.arrayBufferData))
        let dispatch index (args: int64[]) =
            let addr = activation ()
            let fn = liveValue (Marshal.ReadInt32(holderSlot addr 1))
            if not (isFunction fn) || args.Length > 32 then invalidOp "Invalid Wasm import dispatch"
            let set index value = Marshal.WriteInt32(holderSlot addr index, mkSmi value)
            set 3 index
            set 4 args.Length
            set 5 -2 // Only the dispatcher can publish a result or a pending JS exception.
            for i = 0 to args.Length - 1 do
                let bits = uint64 args.[i]
                for j = 0 to 3 do
                    set (9 + 4 * i + j) (int ((bits >>> (16 * j)) &&& 65535UL))
            // Re-enter on this thread, with the outer JS spill chain still
            // linked. A top-level runWithHeap would reset it and run microtasks.
            Ctx.writeCtx64 scratch (int64 fn)
            entry.Invoke(Ctx.contextPtr) |> ignore
            let doneAddr = activation ()
            let lowBits = Marshal.ReadInt32(holderSlot doneAddr 5)
            if lowBits = mkSmi -1 then raise ImportThrew
            if Ctx.readCtx64 exceptionValue <> 0L then invalidOp "Wasm import dispatcher failed"
            let lane word =
                let value = smi (int64 word)
                if uint value > 65535u then invalidOp "Invalid Wasm import result lane"
                int64 value
            let mutable result = lane lowBits
            for i = 1 to 3 do
                result <- result ||| (lane (Marshal.ReadInt32(holderSlot doneAddr (5 + i))) <<< (16 * i))
            result
        try realm.InvokeImported(id, text, refresh, dispatch)
        finally
            Ctx.writeCtx64 scratch (rooted 1)
            Ctx.writeCtx64 exceptionValue (rooted 2)
            Ctx.writeCtx64 entryRbp outerEntry)

// A single no-JS/JS-GC callback: verify both privately branded buffers and
// the exact staged pair, resolve their payloads here, then copy and publish.
// The replacement reference already passed through a normal barriered JS
// store. All writes to the JS heap below clear references or store a Smi.
let private replaceBacking (realm: Realm) oldBuffer newBuffer =
    let oldBuffer, newBuffer = liveValue oldBuffer, liveValue newBuffer
    let oldSlots, newSlots = hiddenSlots oldBuffer, hiddenSlots newBuffer
    let ownerSlot = hiddenAddress oldSlots Slot.wasmMemoryOwner
    let owner = liveValue (readSlot ownerSlot)
    let struct (holder, id, current) = memoryHolder realm.Serial owner
    let pending = 7 - current
    let currentSlot = holderSlot holder current
    if oldBuffer = newBuffer || liveValue (hidden newSlots Slot.wasmMemoryOwner) <> owner
       || liveValue (Marshal.ReadInt32 currentSlot) <> oldBuffer
       || liveValue (Marshal.ReadInt32(holderSlot holder pending)) <> newBuffer then -1
    else
        let dataSlot = hiddenAddress oldSlots Slot.arrayBufferData
        let struct (oldWords, oldLength) = rawBacking (readSlot dataSlot)
        let struct (newWords, newLength) = rawBacking (hidden newSlots Slot.arrayBufferData)
        let previousPages = realm.ReplaceMemory(id, oldWords, oldLength, newWords, newLength)
        if previousPages >= 0 then
            Marshal.WriteInt32(dataSlot, jsNull)
            Js.Runtime.Builtins.bumpTypedArrayCacheEpoch ()
            Marshal.WriteInt32(ownerSlot, jsUndefined)
            Marshal.WriteInt32(currentSlot, jsNull)
            Marshal.WriteInt32(holderSlot holder 2, mkSmi pending)
        previousPages

let private copyBytes storage offset (bytes: byte[]) =
    match storage with
    | HeapBytes data ->
        if bytes.Length > 0 then
            Marshal.Copy(data + nativeint offset, bytes, 0, bytes.Length)
        true
    | HeapWords data ->
        let start = data + nativeint offset * nativeint sizeof<int32>
        let mutable i = 0
        let mutable valid = true
        while valid && i < bytes.Length do
            let word = Marshal.ReadInt32(start, i * sizeof<int32>)
            // Unwritten elements (the array hole, or a zero word) read as zero
            // in a typed-array view. Written bytes are tagged Smis.
            if word = int Tag.Reserved2 || word = 0 then bytes.[i] <- 0uy
            elif isSmi word && uint32 (smiValue word) <= 255u then bytes.[i] <- byte (smiValue word)
            else valid <- false
            i <- i + 1
        valid
    | HostChain(id, start) ->
        if bytes.Length = 0 then true
        else
            let pin = GCHandle.Alloc(bytes, GCHandleType.Pinned)
            try Browser.SharedMemory.copyImmutableBufferChainTo id (start + offset) (pin.AddrOfPinnedObject()) bytes.Length = bytes.Length
            finally pin.Free()

let private sharedBacking slots =
    let desc = liveValue (hidden slots Slot.sharedBufferDesc)
    if not (isHeap desc) || readHeapTagVal desc <> byte Layout.BytesBlockTag then ValueNone
    else
        let addr = nativeint (heapAbsolute desc)
        let header = uint32 (Marshal.ReadInt32 addr)
        if (header &&& 0xFFFFu) <> uint32 (Layout.bytesBlockHeader 8L) then ValueNone
        else
            let dataPtr = Marshal.ReadIntPtr(addr, int Layout.BlockData)
            let lenPtr = Marshal.ReadIntPtr(addr, int Layout.BlockData + 8)
            if dataPtr = 0n || lenPtr = 0n then ValueNone
            else
                let len = Marshal.ReadInt64 lenPtr
                if len < 0L then ValueNone
                else ValueSome(struct (dataPtr, len))

let private copyBufferBacking slots =
    match backing slots with
    | ValueSome(struct (storage, len)) -> ValueSome(struct (storage, int64 len))
    | ValueNone ->
        match sharedBacking slots with
        | ValueSome(struct (ptr, len)) -> ValueSome(struct (HeapBytes ptr, len))
        | ValueNone -> ValueNone

// -1 is a length-tracking view. DataView counts bytes, while a typed
// array cannot expose an incomplete element at the end of a resized buffer.
let private effectiveViewBytes slots offset bufferLength stored =
    if stored <> -1 || offset < 0L || offset > bufferLength then int64 stored
    else
        let available = bufferLength - offset
        let width = hidden slots Slot.typedArrayBytesPerElement
        if not (isSmi width) then available
        else available - available % int64 (smi (int64 width))

/// Copies up to `destLen` bytes from a JS TypedArray view directly into a native byte buffer.
/// Never allocates in or invokes the VM/JS heap. Returns bytes copied, or -1 if invalid/detached.
let internal copyTypedArrayToNative (viewBits: int32) (destPtr: nativeint) (destLen: int) : int =
    if destPtr = 0n || destLen < 0 then -1
    else
        let slots = hiddenSlots viewBits
        if not (isSmi (hidden slots Slot.typedArrayBytesPerElement)) then -1
        else
            let buffer = hiddenSlots (hidden slots Slot.typedArrayBuffer)
            let offset = int64 (smi (int64 (hidden slots Slot.typedArrayByteOffset)))
            let rawViewLength = smi (int64 (hidden slots Slot.typedArrayByteLength))
            match copyBufferBacking buffer with
            | ValueNone -> -1
            | ValueSome(struct (storage, bufferLength)) ->
                let viewLength = effectiveViewBytes slots offset bufferLength rawViewLength
                if offset < 0L || viewLength < 0L || offset > bufferLength || viewLength > bufferLength - offset then -1
                else
                    let count = int (min viewLength (int64 destLen))
                    if count = 0 then 0
                    else
                        match storage with
                        | HeapBytes data ->
                            NativeMemory.Copy((data + nativeint offset).ToPointer(), destPtr.ToPointer(), unativeint count)
                            count
                        | HeapWords data ->
                            let srcPtr = NativePtr.ofNativeInt<int> (data + nativeint offset * nativeint sizeof<int32>)
                            let dstPtr = NativePtr.ofNativeInt<byte> destPtr
                            let mutable i = 0
                            let mutable valid = true
                            while valid && i < count do
                                let word = NativePtr.get srcPtr i
                                if word = int Tag.Reserved2 || word = 0 then
                                    NativePtr.set dstPtr i 0uy
                                elif isSmi word then
                                    NativePtr.set dstPtr i (byte (smiValue word &&& 0xFF))
                                else
                                    valid <- false
                                i <- i + 1
                            if valid then count else -1
                        | HostChain(id, start) ->
                            Browser.SharedMemory.copyImmutableBufferChainTo id (start + int offset) destPtr count

/// Copies up to `srcLen` bytes from a native byte buffer directly into a materialized JS TypedArray view.
/// Never allocates in or invokes the VM/JS heap. Returns bytes copied, or -1 if invalid/detached.
let internal copyNativeToTypedArray (viewBits: int32) (srcPtr: nativeint) (srcLen: int) : int =
    if srcPtr = 0n || srcLen < 0 then -1
    else
        let slots = hiddenSlots viewBits
        if not (isSmi (hidden slots Slot.typedArrayBytesPerElement)) then -1
        else
            let buffer = hiddenSlots (hidden slots Slot.typedArrayBuffer)
            let offset = int64 (smi (int64 (hidden slots Slot.typedArrayByteOffset)))
            let rawViewLength = smi (int64 (hidden slots Slot.typedArrayByteLength))
            match copyBufferBacking buffer with
            | ValueNone -> -1
            | ValueSome(struct (storage, bufferLength)) ->
                let viewLength = effectiveViewBytes slots offset bufferLength rawViewLength
                if offset < 0L || viewLength < 0L || offset > bufferLength || viewLength > bufferLength - offset then -1
                else
                    let count = int (min viewLength (int64 srcLen))
                    if count = 0 then 0
                    else
                        match storage with
                        | HeapBytes data ->
                            NativeMemory.Copy(srcPtr.ToPointer(), (data + nativeint offset).ToPointer(), unativeint count)
                            count
                        | HeapWords data ->
                            let srcPtr = NativePtr.ofNativeInt<byte> srcPtr
                            let dstPtr = NativePtr.ofNativeInt<int> (data + nativeint offset * nativeint sizeof<int32>)
                            for i = 0 to count - 1 do
                                NativePtr.set dstPtr i (mkSmi (int (NativePtr.get srcPtr i)))
                            count
                        | HostChain _ -> -1

/// mode 0: validate, 1: compile now, 2: start an asynchronous compile.
let private sourceCommand (realm: Realm) (mode: int) source =
    let compile = mode <> 0
    let slots = hiddenSlots source
    let view bufferSlot offsetSlot lengthSlot =
        struct (hiddenSlots (hidden slots bufferSlot), smi (int64 (hidden slots offsetSlot)),
                ValueSome(smi (int64 (hidden slots lengthSlot))))
    let struct (buffer, offset, viewLength) =
        if hidden slots Slot.dataViewBrand = mkSmi 1 then
            view Slot.dataViewBuffer Slot.dataViewByteOffset Slot.dataViewByteLength
        elif isSmi (hidden slots Slot.typedArrayBytesPerElement) then
            view Slot.typedArrayBuffer Slot.typedArrayByteOffset Slot.typedArrayByteLength
        else struct (slots, 0, ValueNone)
    match backing buffer with
    | ValueNone -> -2L
    | ValueSome(struct (storage, bufferLength)) ->
        let length = int (effectiveViewBytes slots (int64 offset) (int64 bufferLength) (ValueOption.defaultValue bufferLength viewLength))
        if offset < 0 || length < 0 || offset > bufferLength || length > bufferLength - offset then -2L
        elif length > MaxModuleBytes then 0L
        elif compile && not (realm.CanCompile length) then -1L
        else
            let bytes = Array.zeroCreate<byte> length
            if not (copyBytes storage offset bytes) then -2L
            elif mode = 2 then int64 (realm.StartCompile bytes)
            elif compile then int64 (realm.Compile bytes)
            elif realm.Validate bytes then 1L
            else 0L

// The small packed invocation arguments remain a bounded JS string.
let private boundedString maxLength bits =
    let value = int32 bits
    if not (isHeap value) || readHeapTagVal value <> HeapTag.String then None
    else
        let address = nativeint (heapAbsolute value)
        let length = Marshal.ReadInt32(address) >>> 8
        if length > maxLength then None
        else Js.Runtime.Builtins.tryDecodeTaggedString bits

// WASM_PAGE_TRACE=2: every facade command with its result.
let private commandTrace = Environment.GetEnvironmentVariable "WASM_PAGE_TRACE" = "2"

let rec private command entry (op: int64) (a: int64) (b: int64) : int64 =
    if commandTrace then
        let result = commandCore entry op a b
        eprintfn "[wasm-page] command op=%d a=%d b=%d -> %d" ((smi op) &&& 63) (smi a) (smi b) result
        result
    else commandCore entry op a b

and private commandCore entry (op: int64) (a: int64) (b: int64) : int64 =
    // A managed exception must never unwind across the native JS callback frame.
    try
        let request = smi op
        match active with
        // A request is the realm serial above a 6-bit command.
        | Some realm when request >= 0 && (request >>> 6) = realm.Serial ->
            match request &&& 63 with
            | 0 -> sourceCommand realm 0 (int32 a)
            | 1 -> sourceCommand realm 1 (int32 a)
            | 2 ->
                let struct (memoryId, backing) = borrowedBacking realm realm.Serial b
                int64 (realm.Instantiate(smi a, memoryId, backing))
            | 3 -> int64 (realm.ExportCount(smi a))
            | 4 -> int64 (realm.ExportField(smi a, smi b))
            | 5 ->
                match boundedString (3 + 4 * 32) b with
                | Some text when text.Length >= 3 ->
                    let id = int text.[0]
                    if realm.HasImports id then int64 (invokeImported realm entry id text a)
                    else
                        let struct (memoryId, backing) = borrowedBacking realm realm.Serial a
                        if memoryId <> realm.InstanceMemoryId id then -1L
                        else int64 (realm.Invoke(id, text, backing))
                | _ -> -1L
            | 6 -> int64 (realm.ResultLane(smi a))
            | 7 -> int64 (realm.ReserveInstanceMemory(smi a))
            | 8 -> int64 (realm.ReserveGrowth(smi a, smi b))
            | 9 -> int64 (replaceBacking realm (int32 a) (int32 b))
            | 10 -> int64 ((realm.BorrowedInstance(smi a)).TableLength)
            // Reserve zero for a null slot so a rejected command (-1) never looks like null.
            | 11 -> int64 ((realm.BorrowedInstance(smi a)).TableFunction(smi b) + 1)
            | 12 ->
                let index = smi b
                if index < 0 then -1L else int64 (realm.ExportSignature(smi a, index))
            | 13 -> int64 (realm.ImportCount(smi a))
            | 14 -> int64 (realm.ImportField(smi a, smi b))
            | 15 -> realm.EndMemoryReservation(); 0L
            | 16 -> sourceCommand realm 2 (int32 a)
            | 17 -> int64 (realm.PollCompile(smi a, smi b))
            | 18 -> int64 (realm.LastErrorField(smi a))
            | 19 -> int64 (realm.SelectEntry(smi a))
            | 20 -> int64 (realm.SelectedParamType(smi a, smi b))
            | 21 -> int64 (realm.UsesHostMemoryGrow(smi a))
            | 22 -> if realm.ReserveStandalone(smi a) then 1L else 0L
            | 23 ->
                match borrowedBacking realm realm.Serial b with
                | struct (0, ValueSome(struct (_, length))) -> int64 (realm.CreateStandalone(length, smi a))
                | _ -> -1L
            | 24 -> int64 (realm.InstanceMemoryId(smi a))
            | 25 -> int64 (realm.CreateSharedStandalone(smi a, smi b))
            | 26 -> int64 (realm.GrowShared(smi a, smi b))
            | 27 -> int64 (realm.SharedMemoryField(smi a, smi b))
            | 28 -> int64 (realm.AdoptSharedMemory(smi a, smi b))
            | 29 -> int64 ((realm.BorrowedInstance(smi a)).TableGrow(smi b))
            | 30 -> int64 (realm.TableSet(smi a, smi b))
            | 31 ->
                match boundedString 36 b with
                | Some text -> int64 (realm.RegisterExternalTableFunction(smi a, text))
                | None -> -1L
            | 32 -> int64 (realm.StartFunction(smi a))
            | 33 -> int64 (realm.ExportModuleShared(smi a))
            | 34 -> int64 (realm.AdoptModuleShared(smi a))
            | _ -> -1L
        | _ -> -1L
    with
    | WasmTrap Trap.OutOfBounds -> -2L
    | WasmTrap Trap.FuelExhausted -> -3L
    | WasmTrap Trap.Unreachable -> -4L
    | WasmTrap Trap.DivideByZero -> -5L
    | WasmTrap Trap.IntegerOverflow -> -6L
    | WasmTrap Trap.TableBounds -> -7L
    | WasmTrap Trap.NullElement -> -8L
    | WasmTrap Trap.SignatureMismatch -> -9L
    | WasmTrap Trap.InvalidConversion -> -10L
    | WasmTrap Trap.CallDepth -> -11L
    | ImportThrew -> -12L
    | WasmTrap Trap.UnalignedAtomic -> -13L
    | WasmTrap Trap.ExpectedSharedMemory -> -14L
    | _ -> -1L

let private compileImportEntry jit =
    // The facade catches the actual import and coercion exceptions; a protected
    // call additionally prevents a dispatcher failure escaping the managed frame.
    // fn_apply accepts undefined for a zero-length argument list.
    let dispatch = <@ JsHeap.callProtected (JsHeap.runtimeScratchRoot0()) (JsHeap.undefined()) (JsHeap.undefined()) @>
    let ir = Js.QuoteLang.Compile.compileGcQuotation dispatch.Raw
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    let address = compileIRToMachineCode backend jit ir
    Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(address)

let private source = lazy Browser.EmbeddedScripts.webAssembly

let mutable private nextSerial = 0
let mutable private registeredJit: Js.Asm.Jit.JitCompiler option = None

let resetForNewWorld () =
    disposeActive ()

let compileAndPrepare (jit: Js.Asm.Jit.JitCompiler) : nativeint =
    disposeActive ()
    let serial = System.Threading.Interlocked.Increment(&nextSerial)
    if serial >= (1 <<< 22) then invalidOp "Wasm realm limit exceeded"
    let realm = new Realm(serial)
    active <- Some realm
    try
        if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
            // Evaluate once: partial application inside the delegate constructor would re-JIT
            // the import entry trampoline on every single `$browser_wasm_command` call.
            let importEntry = compileImportEntry jit
            let callback = DomTernaryDelegate(fun op a b -> command importEntry op a b)
            registerManagedHostBuiltin jit "browser_wasm_command" [ HostArg.Raw; HostArg.Raw; HostArg.Raw ] HostResult.Smi callback
            registeredJit <- Some jit
        // hidden_slot_set takes a raw integer key. The registered Wasm slot is
        // representable verbatim by a JS Smi (no address or pointer involved).
        let key = int32 Slot.wasmMemoryOwner
        if not (isSmi key) then invalidOp "Wasm owner slot is not Smi-encodable"
        let init = sprintf "(%d,%d);" (serial <<< 6) (smiValue key)
        compileWithBuiltinAccessNative true jit (source.Value + init)
    with _ ->
        (realm :> IDisposable).Dispose()
        active <- None
        reraise()

let install (jit: Js.Asm.Jit.JitCompiler) =
    let addr = compileAndPrepare jit
    let entry = Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(addr)
    runWithHeapNamed "browser-wasm-install" entry |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

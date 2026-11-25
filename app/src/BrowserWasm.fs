module App.BrowserWasm

open System
open System.Runtime.InteropServices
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
    | Importing of refresh: (unit -> struct (nativeint * int) voption) * dispatch: (int -> int32[] -> int64)

/// Kept in the existing browser world checkpoint, never in JS or a process-wide handle table.
type Realm(serial: int) =
    // Engines set no such counts. This realm keeps every module and instance
    // until the page goes away (nothing tells it that the JS heap dropped a
    // WebAssembly.Module or Instance), so it bounds how many a page creates.
    let moduleLimit = 1024
    let modules = ResizeArray<CompiledModule>()
    let instanceLimit = 1024
    let instances = ResizeArray<struct (ValidatedInstance * bool)>()
    // The native instance keeps this relay, never a JS value. An export binds it
    // only while Invoke is on the stack; nested entries restore the outer call.
    let mutable dispatchImport : int -> int32[] -> int64 = fun _ _ -> invalidOp "No active Wasm import call"
    let import index args = dispatchImport index args
    let mutable lastResult = 0L
    let mutable disposed = false

    // One int32 per Wasm byte in a JS raw array; a zero-length small array
    // reserves four slots. Nonempty page multiples use the large-array header.
    let backingCost (length: int64) =
        if length = 0L then Layout.ArrayData + 4L * int64 sizeof<int32>
        else Layout.LargeArrayData + length * int64 sizeof<int32>
    // Include the complete staged replacement alongside the current backing.
    // At default geometry this permits two 384-page backings (or the decoder's
    // 308 + 370), not 32 instances each with an independent allowance.
    let oldSpaceSize = Ctx.readCtx64 (int Js.IR.RuntimeContextLayout.GcOldSpaceSize)
    let linearBudget = min (192L * 1024L * 1024L + 1024L) (oldSpaceSize / 4L)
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
           || (jsBacked && not (fitsHeap ())) then false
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
        match compiled.ExportedMemoryBytes with
        | ValueSome n -> backingCost n
        | ValueNone -> 0L
    let addressSpaceBudget = 1L <<< 40 // 1 TiB, as V8 bounds its Wasm memory reservations
    let mutable reservedAddressSpace = 0L

    member _.Serial = serial

    member _.Validate(bytes: byte[]) = isValidBinary bytes

    member internal _.CanCompile(length: int) =
        not disposed && modules.Count < moduleLimit && length <= MaxModuleBytes

    member this.Compile(bytes: byte[]) =
        if not (this.CanCompile bytes.Length) then -1
        else
            let publish (compiled: CompiledModule) =
                try modules.Add compiled
                with _ ->
                    (compiled :> IDisposable).Dispose()
                    reraise()
                modules.Count
            match WasmEngine.Compile.tryLoadSupervisedModule bytes with
            | ValueSome compiled -> publish compiled
            | ValueNone ->
                match validate bytes with
                | Error _ -> 0
                | Ok wasm -> publish (new CompiledModule(wasm, EntryPolicy.Page))

    member _.ReserveInstanceMemory(id: int) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then -2
        else
            let compiled = modules.[id - 1]
            if compiled.ExportedMemoryBytes |> ValueOption.exists (fun n -> n > int64 Int32.MaxValue) then -2
            elif compiled.ExportedMemoryBytes.IsNone && compiled.OwnedMemoryBytes > addressSpaceBudget - reservedAddressSpace then -2
            elif reserve id (initialCost compiled) compiled.ExportedMemoryBytes.IsSome then
                compiled.ExportedMemoryBytes |> ValueOption.map int |> ValueOption.defaultValue -1
            else -2

    member _.EndMemoryReservation() =
        let index = pending.Count - 1
        let struct (_, cost) = pending.[index]
        pending.RemoveAt index
        chargedBytes <- chargedBytes - cost

    member _.Instantiate(id: int, backing: struct (nativeint * int) voption) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then 0
        else
            let compiled = modules.[id - 1]
            if not (isPending id (initialCost compiled)) || compiled.ExportedMemoryBytes.IsSome <> backing.IsSome then 0
            else
                let hasImports = compiled.ImportCount <> 0
                let instance =
                    match backing with
                    | ValueSome(struct (words, length)) when hasImports -> compiled.Instantiate(words, length, import)
                    | ValueSome(struct (words, length)) -> compiled.Instantiate(words, length)
                    | ValueNone when hasImports -> compiled.Instantiate(import)
                    | ValueNone -> compiled.Instantiate()
                instances.Add(struct (instance, hasImports))
                if backing.IsNone then reservedAddressSpace <- reservedAddressSpace + compiled.OwnedMemoryBytes
                commitReservation 0L
                instances.Count

    member private _.Instance(id: int) =
        if disposed || id <= 0 || id > instances.Count then invalidArg (nameof id) "Unknown Wasm instance"
        instances.[id - 1]

    member internal this.BorrowedInstance(id: int) =
        let struct (instance, _) = this.Instance id
        instance

    member internal this.ReserveGrowth(id, deltaPages) =
        let pages = (this.BorrowedInstance id).BorrowedGrowTarget(deltaPages)
        if pages >= 0 && reserve (-id) (backingCost (int64 pages * 65536L)) true then pages else -1

    member internal this.ReplaceMemory(id, oldWords, oldLength, newWords, newLength) =
        if newLength < oldLength || oldLength < 0 || not (isPending (-id) (backingCost (int64 newLength))) then -1
        else
            let result = (this.BorrowedInstance id).ReplaceBorrowedMemory(oldWords, oldLength, newWords, newLength)
            if result >= 0 then commitReservation (backingCost (int64 oldLength))
            result

    member internal this.HasImports(id: int) =
        let struct (_, hasImports) = this.Instance id
        hasImports

    member internal _.ImportCount(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else modules.[id - 1].ImportCount

    member internal _.ImportField(id: int, packed: int) =
        if disposed || id <= 0 || id > modules.Count || packed < 0 then -1
        else
            let compiled = modules.[id - 1]
            let index, field = packed >>> 16, packed &&& 65535
            if index >= compiled.ImportCount then -1
            else
                let struct (namespaceName, name, arity, resultType) = compiled.ImportAt index
                match field with
                | 0 -> namespaceName.Length
                | 1 -> name.Length
                | 2 ->
                    let kind =
                        match resultType with
                        | ValueNone -> 0
                        | ValueSome WasmEngine.Ast.I32 -> 1
                        | ValueSome WasmEngine.Ast.F64 -> 2
                        | _ -> invalidOp "Invalid Wasm import result type"
                    arity * 4 + kind
                | n when n - 3 < namespaceName.Length -> int namespaceName.[n - 3]
                | n when n - 3 - namespaceName.Length < name.Length -> int name.[n - 3 - namespaceName.Length]
                | _ -> -1

    member _.ExportCount(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else modules.[id - 1].ExportCount

    member _.ExportField(id: int, packed: int) =
        if disposed || id <= 0 || id > modules.Count || packed < 0 then -1
        else
            let compiled = modules.[id - 1]
            let index, field = packed >>> 16, packed &&& 65535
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
        if disposed || id <= 0 || id > instances.Count || arguments.Length < 2 || arguments.Length % 2 <> 0 then -1
        else
            let fn = int arguments.[1]
            let struct (instance, hasImports) = instances.[id - 1]
            let signature = instance.CallableSignature fn
            let mask = signature.F64ParameterMask ||| signature.I64ParameterMask
            let wide = System.Numerics.BitOperations.PopCount(uint32 mask)
            if arguments.Length <> 2 + 2 * (signature.Arity + wide) then
                invalidArg (nameof arguments) "Incorrect Wasm invocation packet length"
            let argv = if signature.Arity = 0 then Array.empty else Array.zeroCreate<int64> signature.Arity
            let word p = int32 arguments.[p] ||| (int32 arguments.[p + 1] <<< 16)
            let mutable p = 2
            for i = 0 to argv.Length - 1 do
                let low = word p
                p <- p + 2
                if mask &&& (1 <<< i) = 0 then argv.[i] <- int64 low
                else
                    argv.[i] <- int64 (uint32 low) ||| (int64 (word p) <<< 32)
                    p <- p + 2
            let result =
                match invocation with
                | Importing(refresh, dispatch) when hasImports ->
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
                for struct (instance, _) in instances do (instance :> IDisposable).Dispose()
                instances.Clear()
                for compiled in modules do (compiled :> IDisposable).Dispose()
                modules.Clear()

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
    | HeapWords of data: nativeint
    | HostChain of chainId: int * chainOffset: int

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
       || Marshal.ReadInt32(holderSlot addr 0) <> mkSmi (serial <<< 4) then
        invalidArg "buffer" "Incorrect Wasm memory holder"
    let instanceId = smi (int64 (Marshal.ReadInt32(holderSlot addr 1)))
    let current = smi (int64 (Marshal.ReadInt32(holderSlot addr 2)))
    if instanceId < 0 || (current <> 3 && current <> 4) then invalidArg "buffer" "Invalid Wasm memory state"
    struct (addr, instanceId, current)

let private rawBacking data =
    match heapWords true (liveValue data) with
    | ValueSome backing -> backing
    | ValueNone -> invalidArg "buffer" "Expected a raw ArrayBuffer backing"

let private borrowedBacking serial instanceId bits =
    if int32 bits = jsUndefined then ValueNone
    else
        let buffer = liveValue (int32 bits)
        let slots = hiddenSlots buffer
        let struct (holder, id, current) = memoryHolder serial (liveValue (hidden slots Slot.wasmMemoryOwner))
        if id <> instanceId || liveValue (Marshal.ReadInt32(holderSlot holder current)) <> buffer then
            invalidArg "buffer" "Incorrect or stale Wasm memory"
        ValueSome(rawBacking (hidden slots Slot.arrayBufferData))

// Imported instances pass a fixed dense JS array. It owns the dispatcher, its
// exception slot, and the memory holder (not a particular, detachable buffer).
// Native writes only Smis; all reference stores are made by JS with its barrier.
let private activationAddress (value: int64) =
    let v = liveValue (int32 value)
    if not (isArray v) then invalidArg "activation" "Expected a Wasm import activation"
    let addr = nativeint (heapAbsolute v)
    let header = uint32 (Marshal.ReadInt32 addr)
    if header >>> 16 <> 41u || ((header >>> 8) &&& 255u) <> 0x42u then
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
                if ownerId <> id then invalidArg "activation" "Incorrect Wasm memory owner"
                let buffer = liveValue (Marshal.ReadInt32(holderSlot holder current))
                let slots = hiddenSlots buffer
                if liveValue (hidden slots Slot.wasmMemoryOwner) <> owner then
                    invalidArg "buffer" "Unbranded Wasm memory buffer"
                ValueSome(rawBacking (hidden slots Slot.arrayBufferData))
        let dispatch index (args: int32[]) =
            let addr = activation ()
            let fn = liveValue (Marshal.ReadInt32(holderSlot addr 1))
            if not (isFunction fn) || args.Length > 16 then invalidOp "Invalid Wasm import dispatch"
            let set index value = Marshal.WriteInt32(holderSlot addr index, mkSmi value)
            set 3 index
            set 4 args.Length
            set 5 -2 // Only the dispatcher can publish a result or a pending JS exception.
            for i = 0 to args.Length - 1 do
                set (9 + 2 * i) (args.[i] &&& 65535)
                set (10 + 2 * i) (int (uint32 args.[i] >>> 16))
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
            Marshal.WriteInt32(ownerSlot, jsUndefined)
            Marshal.WriteInt32(currentSlot, jsNull)
            Marshal.WriteInt32(holderSlot holder 2, mkSmi pending)
        previousPages

let private copyBytes storage offset (bytes: byte[]) =
    match storage with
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

let private sourceCommand (realm: Realm) compile source =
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
        let length = ValueOption.defaultValue bufferLength viewLength
        if offset < 0 || length < 0 || offset > bufferLength || length > bufferLength - offset then -2L
        elif length > MaxModuleBytes then 0L
        elif compile && not (realm.CanCompile length) then -1L
        else
            let bytes = Array.zeroCreate<byte> length
            if not (copyBytes storage offset bytes) then -2L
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

let private command entry (op: int64) (a: int64) (b: int64) : int64 =
    // A managed exception must never unwind across the native JS callback frame.
    try
        let request = smi op
        match active with
        | Some realm when request >= 0 && (request >>> 4) = realm.Serial ->
            match request &&& 15 with
            | 0 -> sourceCommand realm false (int32 a)
            | 1 -> sourceCommand realm true (int32 a)
            | 2 -> int64 (realm.Instantiate(smi a, borrowedBacking realm.Serial 0 b))
            | 3 -> int64 (realm.ExportCount(smi a))
            | 4 -> int64 (realm.ExportField(smi a, smi b))
            | 5 ->
                match boundedString (2 + 4 * 16) b with
                | Some text when text.Length >= 2 ->
                    let id = int text.[0]
                    if realm.HasImports id then int64 (invokeImported realm entry id text a)
                    else int64 (realm.Invoke(id, text, borrowedBacking realm.Serial id a))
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
                let signature = (realm.BorrowedInstance(smi a)).CallableSignature(if index < 0 then ~~~index else index)
                if index < 0 then int64 signature.I64ParameterMask
                else
                    let result = if signature.Result = ValueSome WasmEngine.Ast.I64 then 3 elif signature.ReturnsI32 then 1 else 0
                    // Bit 23 distinguishes wide signatures from every supported import.
                    let wide = if signature.I64ParameterMask <> 0 then 1 <<< 23 else 0
                    int64 (wide ||| (signature.F64ParameterMask <<< 7) ||| (signature.Arity <<< 2) ||| result)
            | 13 -> int64 (realm.ImportCount(smi a))
            | 14 -> int64 (realm.ImportField(smi a, smi b))
            | 15 -> realm.EndMemoryReservation(); 0L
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

let private source = lazy (
    use stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Browser.WebAssembly.js")
    use reader = new IO.StreamReader(stream)
    reader.ReadToEnd())

let mutable private nextSerial = 0
let mutable private registeredJit: Js.Asm.Jit.JitCompiler option = None

let install (jit: Js.Asm.Jit.JitCompiler) =
    disposeActive ()
    let serial = System.Threading.Interlocked.Increment(&nextSerial)
    if serial >= (1 <<< 24) then invalidOp "Wasm realm limit exceeded"
    let realm = new Realm(serial)
    active <- Some realm
    try
        if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
            let callback = DomTernaryDelegate(command (compileImportEntry jit))
            registerManagedHostBuiltin jit "browser_wasm_command" [ HostArg.Raw; HostArg.Raw; HostArg.Raw ] HostResult.Smi callback
            registeredJit <- Some jit
        // hidden_slot_set takes a raw integer key. The registered Wasm slot is
        // representable verbatim by a JS Smi (no address or pointer involved).
        let key = int32 Slot.wasmMemoryOwner
        if not (isSmi key) then invalidOp "Wasm owner slot is not Smi-encodable"
        let init = sprintf "(%d,%d);" (serial <<< 4) (smiValue key)
        let entry = compileWithBuiltinAccess true jit (source.Value + init)
        runWithHeapNamed "browser-wasm-install" entry |> ignore
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        (realm :> IDisposable).Dispose()
        active <- None
        reraise()

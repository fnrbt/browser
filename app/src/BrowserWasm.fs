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

/// Kept in the existing browser world checkpoint, never in JS or a process-wide handle table.
type Realm(serial: int) =
    let moduleLimit = 64
    let modules = ResizeArray<CompiledModule>(moduleLimit)
    let instanceLimit = 32
    let instances = ResizeArray<ValidatedInstance>(instanceLimit)
    let mutable byteBudget = 262144
    let mutable highResult = 0
    let mutable disposed = false

    member _.Serial = serial

    member _.Validate(bytes: byte[]) = Result.isOk (validate bytes)

    member internal _.CanCompile(length: int) =
        not disposed && modules.Count < moduleLimit && length <= byteBudget

    member this.Compile(bytes: byte[]) =
        if not (this.CanCompile bytes.Length) then -1
        else
            match validate bytes with
            | Error _ -> 0
            | Ok wasm ->
                let compiled = new CompiledModule(wasm)
                try modules.Add compiled
                with _ ->
                    (compiled :> IDisposable).Dispose()
                    reraise()
                byteBudget <- byteBudget - bytes.Length
                modules.Count

    member _.ExportedMemoryBytes(id: int) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then -2
        else ValueOption.defaultValue -1 modules.[id - 1].ExportedMemoryBytes

    member _.Instantiate(id: int, backing: struct (nativeint * int) voption) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then 0
        else
            let compiled = modules.[id - 1]
            if compiled.ExportedMemoryBytes.IsSome <> backing.IsSome then 0
            else
                let instance =
                    match backing with
                    | ValueSome(struct (words, length)) -> compiled.Instantiate(words, length)
                    | ValueNone -> compiled.Instantiate()
                instances.Add instance
                instances.Count

    member internal _.BorrowedInstance(id: int) =
        if disposed || id <= 0 || id > instances.Count then invalidArg (nameof id) "Unknown Wasm instance"
        instances.[id - 1]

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
                    | ExportDescriptor.Function(name, fn, _, _) -> struct (name, fn)
                    | ExportDescriptor.Memory name -> struct (name, -1)
                    | ExportDescriptor.Table name -> struct (name, -2)
                match field with
                | 0 -> target
                | 1 -> name.Length
                | n when n - 2 < name.Length -> int name.[n - 2]
                | _ -> -1

    member _.Invoke(id: int, arguments: string, backing: struct (nativeint * int) voption) =
        if disposed || id <= 0 || id > instances.Count || arguments.Length < 2 || arguments.Length % 2 <> 0 then -1
        else
            let fn = int arguments.[1]
            let argc = (arguments.Length - 2) / 2
            let argv = Array.zeroCreate<int32> argc
            for i in 0 .. argc - 1 do
                argv.[i] <- int32 arguments.[2 + 2 * i] ||| (int32 arguments.[3 + 2 * i] <<< 16)
            let instance = instances.[id - 1]
            let result =
                match backing with
                | ValueSome(struct (words, length)) -> instance.Invoke(fn, argv, words, length)
                | ValueNone -> instance.Invoke(fn, argv)
            highResult <- int (uint32 result >>> 16)
            int (result &&& 65535)

    member _.HighResult = highResult

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                for instance in instances do (instance :> IDisposable).Dispose()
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
        let instance = realm.BorrowedInstance id
        let dataSlot = hiddenAddress oldSlots Slot.arrayBufferData
        let struct (oldWords, oldLength) = rawBacking (readSlot dataSlot)
        let struct (newWords, newLength) = rawBacking (hidden newSlots Slot.arrayBufferData)
        let previousPages = instance.ReplaceBorrowedMemory(oldWords, oldLength, newWords, newLength)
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
        elif length > 65536 then 0L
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

let private command (op: int64) (a: int64) (b: int64) : int64 =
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
                match boundedString 130 b with
                | Some text when text.Length >= 2 ->
                    let id = int text.[0]
                    int64 (realm.Invoke(id, text, borrowedBacking realm.Serial id a))
                | _ -> -1L
            | 6 -> int64 realm.HighResult
            | 7 -> int64 (realm.ExportedMemoryBytes(smi a))
            | 8 -> int64 ((realm.BorrowedInstance(smi a)).BorrowedGrowTarget(smi b))
            | 9 -> int64 (replaceBacking realm (int32 a) (int32 b))
            | 10 -> int64 ((realm.BorrowedInstance(smi a)).TableLength)
            // Reserve zero for a null slot so a rejected command (-1) never looks like null.
            | 11 -> int64 ((realm.BorrowedInstance(smi a)).TableFunction(smi b) + 1)
            | 12 ->
                let struct (arity, result) = (realm.BorrowedInstance(smi a)).CallableSignature(smi b)
                int64 (arity * 2 + (if result then 1 else 0))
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
    | _ -> -1L

let private callback = DomTernaryDelegate(command)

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
    if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
        registerManagedHostBuiltin jit "browser_wasm_command" [ HostArg.Raw; HostArg.Raw; HostArg.Raw ] HostResult.Smi callback
        registeredJit <- Some jit
    try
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

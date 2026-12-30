/// HTML §2.7 structured serialization. IndexedDB's stored values and worker
/// messages share this wire format. The object table is in encounter order:
/// reserve a slot *before* visiting any children (including a view's buffer).
module Browser.DomBindings.StructuredClone

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let viewTags =
    [ "Int8Array"; "Uint8Array"; "Uint8ClampedArray"; "Int16Array"; "Uint16Array"; "Int32Array"; "Uint32Array"
      "Float16Array"; "Float32Array"; "Float64Array"; "BigInt64Array"; "BigUint64Array"; "DataView" ]

let private errorTags = [ "Error"; "EvalError"; "RangeError"; "ReferenceError"; "SyntaxError"; "TypeError"; "URIError" ]

/// Use the realm's originals. In particular script can rebind Map, replace
/// window.structuredClone, or give a buffer its own transfer method.
type private Intrinsics = {
    Constructors: Map<string, JsValue>
    ObjectTag: JsValue
    Keys: JsValue
    IsPrototypeOf: JsValue
    Unsupported: JsValue list
    ArrayFrom: JsValue
    MapGet: JsValue
    MapSet: JsValue
    Entries: JsValue
    SetAdd: JsValue
    Values: JsValue
    GetTime: JsValue
    Detached: JsValue
    Resizable: JsValue
    MaxByteLength: JsValue
    Transfer: JsValue
    Iterator: JsValue
    ReflectGet: JsValue
}

let mutable private current: Intrinsics option = None
let mutable private viewFields: JsValue option = None
let mutable private lazyInit: (unit -> unit) option = None
let registerLazyInit fn = lazyInit <- Some fn
let private ensureLazyInit () =
    match lazyInit with
    | Some fn ->
        lazyInit <- None
        fn ()
    | None -> ()
let registerViewFields fn = viewFields <- Some fn
let private realm () = (world ()).Realm
let private construct name args = Binding.construct (realm ()) (Map.find name current.Value.Constructors) args
let private dataCloneError<'T> (what: string) : 'T =
    Binding.throwDomException<'T> "DataCloneError" (what + " could not be cloned.")

/// Optional host/runtime hooks for SharedArrayBuffer (tag 19) and shared WebAssembly.Memory (tag 20).
/// Track 2 / Integration wires these to SharedBufferRegistry & fd transfer; by default
/// SharedArrayBuffer and shared WebAssembly.Memory raise DataCloneError.
type private SharedBufferHooks = {
    TryDupShared: JsValue -> (int * int * int64 * int64 * bool) option
    AdoptSharedArrayBuffer: int -> int64 -> int64 -> bool -> JsValue
    AdoptSharedWasmMemory: int -> int -> int -> JsValue
    AdoptWasmModule: int -> JsValue
}

let mutable private sharedBufferHooks: SharedBufferHooks option = None

let registerSharedBufferHooks
    (dupFn: JsValue -> (int * int * int64 * int64 * bool) option)
    (adoptSabFn: int -> int64 -> int64 -> bool -> JsValue)
    (adoptWasmMemFn: int -> int -> int -> JsValue)
    (adoptWasmModFn: int -> JsValue) =
    sharedBufferHooks <- Some {
        TryDupShared = dupFn
        AdoptSharedArrayBuffer = adoptSabFn
        AdoptSharedWasmMemory = adoptWasmMemFn
        AdoptWasmModule = adoptWasmModFn
    }

let private writeInt64 (w: VmWire.Writer) (value: int64) =
    for shift in 0 .. 7 do
        w.Byte (int ((value >>> (shift * 8)) &&& 255L))

let private readInt64 (r: VmWire.Reader) : int64 =
    let mutable v = 0L
    for shift in 0 .. 7 do
        v <- v ||| (int64 (r.Byte ()) <<< (shift * 8))
    v

let objectTag (value: JsValue) =
    let tag = JsInterop.toString (Binding.callWith current.Value.ObjectTag value [])
    if tag.StartsWith("[object ", System.StringComparison.Ordinal) && tag.EndsWith("]", System.StringComparison.Ordinal) then
        tag.Substring(8, tag.Length - 9)
    else tag

/// The getter tests the internal slot, not a script-visible property. A brand
/// failure returns undefined through Swallow; only an attached buffer gives false.
let private checkBuffer (value: JsValue) =
    let detached = JsInterop.invokeCatching current.Value.Detached value (JsInterop.newArray 0) (world ()).Swallow
    if not (JsInterop.strictEquals detached (JsInterop.ofBoolean false)) then
        dataCloneError<unit> "A detached or invalid ArrayBuffer"

let private writeBytes (w: VmWire.Writer) (bytes: byte[]) =
    VmWire.writeInt w bytes.Length
    VmWire.writeBytes w bytes 0 bytes.Length

let private readBytes (r: VmWire.Reader) = VmWire.readBytes r (VmWire.readInt r)

let rec private serializeInto (w: VmWire.Writer) (memory: JsValue) (count: int ref) (transferredPorts: JsValue list) (allowShared: bool) (value: JsValue) =
    let kind = JsInterop.valueKind value
    match kind with
    | 0 | 1 | 2 | 3 -> w.Byte kind
    | 4 -> w.Byte 4; VmWire.writeFloat w (JsInterop.toNumber value)
    | 5 -> w.Byte 5; VmWire.writeString w (JsInterop.toString value)
    | 10 -> w.Byte 6; VmWire.writeString w (JsInterop.toString value)
    | 8 -> dataCloneError<unit> "A function"
    // RegExp is a separate heap kind, reported as 'other' like a Symbol.
    | 9 when objectTag value <> "RegExp" -> dataCloneError<unit> "A symbol"
    | _ ->
        let runtime = current.Value
        let seen = Binding.callWith runtime.MapGet memory [ value ]
        if not (Binding.isUndefined seen) then
            w.Byte 7
            VmWire.writeInt w (JsInterop.toInt seen)
        else
            Binding.callWith runtime.MapSet memory [ value; JsInterop.ofInt count.Value ] |> ignore
            count.Value <- count.Value + 1
            let properties () =
                let keys = Binding.callWith runtime.Keys (realm ()).ObjectCtor [ value ]
                let n = JsInterop.arrayLength keys
                w.Byte 8
                VmWire.writeInt w n
                for i in 0 .. n - 1 do
                    let key = JsInterop.toString (JsInterop.getIndex keys i)
                    VmWire.writeString w key
                    serializeInto w memory count transferredPorts allowShared (JsInterop.get value key)
            if kind = 6 then
                w.Byte 9
                VmWire.writeInt w (JsInterop.arrayLength value)
                properties ()
            elif JsInterop.strictEquals value (realm ()).Global || (JsInterop.tryShared<DomNode> value).IsSome then
                dataCloneError<unit> "A platform object"
            else
                match JsInterop.tryShared<MessagePortState> value with
                | Some port ->
                    match List.tryFindIndex (fun p -> JsInterop.strictEquals value p) transferredPorts with
                    | Some idx ->
                        if port.Closed then dataCloneError<unit> "A closed MessagePort"
                        w.Byte 18
                        VmWire.writeInt w idx
                    | None -> dataCloneError<unit> "A platform object"
                | None ->
                    match Files.tryBlob value with
                    | Some blob ->
                        w.Byte 16
                        VmWire.writeBool w blob.IsFile
                        writeBytes w blob.Bytes
                        VmWire.writeString w blob.Type
                        VmWire.writeString w blob.Name
                        VmWire.writeFloat w (float blob.LastModified)
                    | None ->
                        let sharedDup =
                            if allowShared then
                                ensureLazyInit ()
                                match sharedBufferHooks with
                                | Some hooks -> hooks.TryDupShared value
                                | None -> None
                            else None
                        match sharedDup with
                        | Some (19, fdIndex, byteLength, maxByteLength, isGrowable) ->
                            w.Byte 19
                            VmWire.writeInt w fdIndex
                            writeInt64 w byteLength
                            writeInt64 w maxByteLength
                            w.Byte (if isGrowable then 1 else 0)
                        | Some (20, fdIndex, initialPages, maxPages, _) ->
                            w.Byte 20
                            VmWire.writeInt w fdIndex
                            VmWire.writeInt w (int initialPages)
                            VmWire.writeInt w (int maxPages)
                        | Some (21, fdIndex, _, _, _) ->
                            w.Byte 21
                            VmWire.writeInt w fdIndex
                        | Some _ -> dataCloneError<unit> "An invalid shared buffer"
                        | None ->
                            match objectTag value with
                            | "Object" ->
                                if runtime.Unsupported |> List.exists (fun proto ->
                                    JsInterop.toBoolean (Binding.callWith runtime.IsPrototypeOf proto [ value ])) then
                                    dataCloneError<unit> "A non-serializable object"
                                properties ()
                            | "Date" -> w.Byte 10; VmWire.writeFloat w (JsInterop.toNumber (Binding.callWith runtime.GetTime value []))
                            | "RegExp" ->
                                w.Byte 11
                                VmWire.writeString w (JsInterop.toString (JsInterop.get value "source"))
                                VmWire.writeString w (JsInterop.toString (JsInterop.get value "flags"))
                            | "ArrayBuffer" ->
                                checkBuffer value
                                let view = construct "Uint8Array" [ value ]
                                let bytes = Array.zeroCreate<byte> (JsInterop.arrayLength view)
                                if bytes.Length > 0 && JsInterop.copyViewToBytes view bytes <> bytes.Length then
                                    dataCloneError<unit> "An unreadable ArrayBuffer"
                                if JsInterop.toBoolean (Binding.callWith runtime.Resizable value []) then
                                    w.Byte 21
                                    VmWire.writeFloat w (JsInterop.toNumber (Binding.callWith runtime.MaxByteLength value []))
                                else w.Byte 12
                                writeBytes w bytes
                            | t when List.contains t viewTags ->
                                // Read the slots, not shadowable properties. -1 denotes
                                // omitted length even at the current end of the buffer.
                                ensureLazyInit ()
                                let fields = Binding.callWith viewFields.Value (JsInterop.undefined ()) [ value; JsInterop.ofBoolean (t = "DataView") ]
                                if JsInterop.isNullOrUndefined fields then dataCloneError<unit> "An out-of-bounds view"
                                w.Byte 13
                                VmWire.writeString w t
                                serializeInto w memory count transferredPorts allowShared (JsInterop.getIndex fields 0)
                                VmWire.writeFloat w (JsInterop.toNumber (JsInterop.getIndex fields 1))
                                VmWire.writeFloat w (JsInterop.toNumber (JsInterop.getIndex fields 2))
                            | ("Map" | "Set") as tag ->
                                let isMap = tag = "Map"
                                // Take a snapshot before serializing any keys or values. Getters
                                // in the graph may mutate the collection during serialization.
                                let iter = Binding.callWith (if isMap then runtime.Entries else runtime.Values) value []
                                let items = Binding.callWith runtime.ArrayFrom (JsInterop.undefined ()) [ iter ]
                                let n = JsInterop.arrayLength items
                                w.Byte (if isMap then 14 else 15)
                                VmWire.writeInt w n
                                for i in 0 .. n - 1 do
                                    let item = JsInterop.getIndex items i
                                    if isMap then
                                        serializeInto w memory count transferredPorts allowShared (JsInterop.getIndex item 0)
                                        serializeInto w memory count transferredPorts allowShared (JsInterop.getIndex item 1)
                                    else serializeInto w memory count transferredPorts allowShared item
                            | "Error" ->
                                w.Byte 17
                                VmWire.writeString w (JsInterop.toString (JsInterop.get value "name"))
                                VmWire.writeString w (JsInterop.toString (JsInterop.get value "message"))
                            | t -> dataCloneError<unit> ("An object of type " + t)

/// A local clone can read a small graph straight from the writer's buffer.
/// For storage or IPC, return exactly the bytes written, never the unused tail.
let private encode (local: bool) (transferredPorts: JsValue list) (allowShared: bool) (value: JsValue) =
    let mutable blocks = []
    let w = VmWire.createWriter 1024 System.Int32.MaxValue (fun buffer _ ->
        blocks <- Array.copy buffer :: blocks)
    let memory = construct "Map" []
    serializeInto w memory (ref 0) transferredPorts allowShared value
    let length = VmWire.written w
    if blocks.IsEmpty && (local || length = w.Buffer.Length) then w.Buffer
    else
        let result = Array.zeroCreate<byte> length
        let mutable offset = length - w.Cursor.[0]
        Array.blit w.Buffer 0 result offset w.Cursor.[0]
        for block in blocks do
            offset <- offset - block.Length
            Array.blit block 0 result offset block.Length
        result

let serializeForStorage (value: JsValue) = encode false [] false value

let private byteReader (bytes: byte[]) : VmWire.Reader =
    let position = ref 0
    { Byte = (fun () ->
        if position.Value >= bytes.Length then dataCloneError<unit> "A truncated value"
        let b = int bytes.[position.Value]
        position.Value <- position.Value + 1
        b)
      Remaining = fun () -> bytes.Length - position.Value
      ReadBytes = fun count ->
        let slice = Array.zeroCreate<byte> count
        Array.blit bytes position.Value slice 0 count
        position.Value <- position.Value + count
        slice
      ReadString = fun count ->
        if count < 0 || count * 2 > bytes.Length - position.Value then dataCloneError<unit> "A truncated value"
        let s = VmWire.readUtf16FromBytes bytes position.Value count
        position.Value <- position.Value + count * 2
        s }

let rec private deserializeFrom (r: VmWire.Reader) (objects: ResizeArray<JsValue>) (receivedPorts: JsValue[]) : JsValue =
    let remember (value: JsValue) = objects.Add value; value
    let properties (target: JsValue) =
        let n = VmWire.readInt r
        for _ in 1 .. n do
            let key = VmWire.readString r
            // CreateDataProperty, not assignment: do not invoke inherited
            // setters, including Object.prototype.__proto__.
            Binding.defineValue (realm ()) target key (deserializeFrom r objects receivedPorts) true true true
        target
    match r.Byte () with
    | 0 -> JsInterop.undefined ()
    | 1 -> JsInterop.nullValue ()
    | 2 -> JsInterop.ofBoolean false
    | 3 -> JsInterop.ofBoolean true
    | 4 -> JsInterop.ofNumber (VmWire.readFloat r)
    | 5 -> JsInterop.ofString (VmWire.readString r)
    | 6 -> Binding.callWith (Map.find "BigInt" current.Value.Constructors) (JsInterop.undefined ()) [ JsInterop.ofString (VmWire.readString r) ]
    | 7 ->
        let index = VmWire.readInt r
        if index < 0 || index >= objects.Count then dataCloneError<JsValue> "An invalid back-reference"
        else objects.[index]
    | 8 -> properties (remember (JsInterop.newObject ()))
    | 9 ->
        let length = VmWire.readInt r
        let target = remember (JsInterop.newArray 0)
        JsInterop.set target "length" (JsInterop.ofInt length)
        if r.Byte () <> 8 then dataCloneError<unit> "An invalid array"
        properties target
    | 10 -> remember (construct "Date" [ JsInterop.ofNumber (VmWire.readFloat r) ])
    | 11 ->
        let source = VmWire.readString r
        let flags = VmWire.readString r
        remember (construct "RegExp" [ JsInterop.ofString source; JsInterop.ofString flags ])
    | (12 | 21) as tag ->
        let capacity = if tag = 21 then VmWire.readFloat r else 0.0
        let bytes = readBytes r
        let size = JsInterop.ofInt bytes.Length
        let view =
            if tag = 12 then construct "Uint8Array" [ size ]
            else
                let options = JsInterop.newObject ()
                Binding.defineValue (realm ()) options "maxByteLength" (JsInterop.ofNumber capacity) true true true
                construct "Uint8Array" [ construct "ArrayBuffer" [ size; options ] ]
        if bytes.Length > 0 && JsInterop.copyBytesToView view bytes <> bytes.Length then
            dataCloneError<unit> "An invalid ArrayBuffer"
        remember (JsInterop.get view "buffer")
    | 13 ->
        let ctor = VmWire.readString r
        if not (List.contains ctor viewTags) then dataCloneError<unit> "An invalid view type"
        let index = objects.Count
        objects.Add (JsInterop.undefined ())
        let buffer = deserializeFrom r objects receivedPorts
        if objectTag buffer <> "SharedArrayBuffer" then checkBuffer buffer
        let offset = VmWire.readFloat r
        let length = VmWire.readFloat r
        let view =
            if length = -1.0 then construct ctor [ buffer; JsInterop.ofNumber offset ]
            else construct ctor [ buffer; JsInterop.ofNumber offset; JsInterop.ofNumber length ]
        objects.[index] <- view
        view
    | 14 ->
        let map = remember (construct "Map" [])
        let n = VmWire.readInt r
        for _ in 1 .. n do
            let k = deserializeFrom r objects receivedPorts
            let v = deserializeFrom r objects receivedPorts
            Binding.callWith current.Value.MapSet map [ k; v ] |> ignore
        map
    | 15 ->
        let set = remember (construct "Set" [])
        let n = VmWire.readInt r
        for _ in 1 .. n do Binding.callWith current.Value.SetAdd set [ deserializeFrom r objects receivedPorts ] |> ignore
        set
    | 16 ->
        let isFile = VmWire.readBool r
        let bytes = readBytes r
        let contentType = VmWire.readString r
        let name = VmWire.readString r
        let lastModified = VmWire.readFloat r
        let blob =
            if isFile then Files.newFile bytes name contentType (int64 lastModified)
            else Files.newBlob bytes contentType
        remember (JsInterop.ofShared blob)
    | 17 ->
        let name = VmWire.readString r
        let message = VmWire.readString r
        let ctor = if List.contains name errorTags then name else "Error"
        remember (construct ctor [ JsInterop.ofString message ])
    | 18 ->
        let idx = VmWire.readInt r
        if idx < 0 || idx >= receivedPorts.Length then dataCloneError<JsValue> "An invalid transferred port"
        else remember receivedPorts.[idx]
    | 19 ->
        let fdIndex = VmWire.readInt r
        let byteLength = readInt64 r
        let maxByteLength = readInt64 r
        let isGrowable = r.Byte () <> 0
        ensureLazyInit ()
        match sharedBufferHooks with
        | Some hooks -> remember (hooks.AdoptSharedArrayBuffer fdIndex byteLength maxByteLength isGrowable)
        | None -> dataCloneError<JsValue> "A SharedArrayBuffer"
    | 20 ->
        let fdIndex = VmWire.readInt r
        let initialPages = VmWire.readInt r
        let maxPages = VmWire.readInt r
        ensureLazyInit ()
        match sharedBufferHooks with
        | Some hooks -> remember (hooks.AdoptSharedWasmMemory fdIndex initialPages maxPages)
        | None -> dataCloneError<JsValue> "A shared WebAssembly.Memory"
    | 21 ->
        let fdIndex = VmWire.readInt r
        ensureLazyInit ()
        match sharedBufferHooks with
        | Some hooks -> remember (hooks.AdoptWasmModule fdIndex)
        | None -> dataCloneError<JsValue> "A WebAssembly.Module"
    | _ -> dataCloneError<JsValue> "An invalid value"

let readMessage (r: VmWire.Reader) (receivedPorts: JsValue[]) =
    deserializeFrom r (ResizeArray<JsValue>()) receivedPorts

let private deserializeWithPorts (bytes: byte[]) (receivedPorts: JsValue[]) : JsValue =
    readMessage (byteReader bytes) receivedPorts

let deserialize (bytes: byte[]) : JsValue = deserializeWithPorts bytes [||]

// postMessage takes either a sequence or a dictionary. structuredClone
// takes only the dictionary. Validate the complete list before reading data.
let private transfers (allowSequence: bool) (options: JsValue) : JsValue list * (JsValue * MessagePortState) list =
    let iterator value = Binding.callWith current.Value.ReflectGet (JsInterop.undefined ()) [ value; current.Value.Iterator ]
    if JsInterop.isNullOrUndefined options then [], []
    else
        let init = Binding.dictionary "StructuredSerializeOptions" options
        let method' = if allowSequence then iterator init else JsInterop.undefined ()
        let items = if JsInterop.isNullOrUndefined method' then JsInterop.get init "transfer" else init
        if Binding.isUndefined items then [], []
        else
            let method' = if JsInterop.isNullOrUndefined method' then iterator items else method'
            let mutable seen = []
            let mutable buffers = []
            let mutable ports = []
            Binding.forEachSequence items method' (fun item ->
                let kind = JsInterop.valueKind item
                if kind <> 6 && kind <> 7 && kind <> 8 then Binding.typeError<unit> "A transfer list item is not an object."
                if List.exists (fun other -> JsInterop.strictEquals item other) seen then dataCloneError<unit> "A duplicate transfer"
                seen <- item :: seen
                match JsInterop.tryShared<MessagePortState> item with
                | Some port ->
                    if port.Closed then dataCloneError<unit> "A closed MessagePort"
                    ports <- (item, port) :: ports
                | None ->
                    checkBuffer item
                    buffers <- item :: buffers)
            List.rev buffers, List.rev ports

let private validateTransfers (buffers: JsValue list) (ports: (JsValue * MessagePortState) list) =
    // Getters during serialization may have detached a buffer or closed a port.
    // Do not detach or close any transfer item until the graph and whole list are valid.
    for buffer in buffers do checkBuffer buffer
    for _, port in ports do
        if port.Closed then dataCloneError<unit> "A closed MessagePort"

let private detachBuffers (buffers: JsValue list) =
    for buffer in buffers do
        // The bytes are already serialized, so request a zero-length result.
        Binding.callWith current.Value.Transfer buffer [ JsInterop.ofInt 0 ] |> ignore

let private closePort (port: MessagePortState) =
    port.Closed <- true
    port.Peer <- None
    port.Pending <- []
    port.Incoming <- []

/// Transfers MessagePorts to fresh instances entangled with the original peers.
let transferPorts (ports: (JsValue * MessagePortState) list) : JsValue list =
    ports |> List.map (fun (_, port) ->
        let fresh = Events.newMessagePort ()
        match port.Peer with
        | Some peer ->
            fresh.Peer <- Some peer
            peer.Peer <- Some fresh
        | None -> ()
        fresh.Pending <- port.Pending
        fresh.Incoming <- port.Incoming
        closePort port
        JsInterop.ofShared fresh)

/// Encode before detaching; the caller installs the transferred endpoints in
/// the worker's route table, including those not mentioned by the value.
let serializeMessage value ports = encode false ports true value

let prepareWorkerMessage (value: JsValue) (options: JsValue) =
    let buffers, ports = transfers true options
    let bytes = serializeMessage value (ports |> List.map fst)
    validateTransfers buffers ports
    bytes, ports.Length, (fun () ->
        detachBuffers buffers
        transferPorts ports)

let private cloneWithPorts (allowSequence: bool) (source: JsValue) (value: JsValue) (options: JsValue) : JsValue * JsValue[] =
    let buffers, ports = transfers allowSequence options
    if ports |> List.exists (fun (item, _) -> JsInterop.strictEquals item source) then
        dataCloneError<unit> "The sending MessagePort"
    let portJs = ports |> List.map fst
    let kind = JsInterop.valueKind value
    let bytes = if kind <= 5 || kind = 10 then [||] else encode true portJs true value
    validateTransfers buffers ports
    detachBuffers buffers
    let transferred = transferPorts ports |> List.toArray
    let result = if kind <= 5 || kind = 10 then value else deserializeWithPorts bytes transferred
    result, transferred

let cloneMessageWithPorts source value options =
    cloneWithPorts true source value options

let cloneMessage (value: JsValue) (options: JsValue) =
    cloneWithPorts true (JsInterop.undefined ()) value options |> fst

let install (realm: Binding.Realm) =
    let globalNamed name = JsInterop.get realm.Global name
    let proto name = Binding.prototypeOf realm name
    let methodOf name key = JsInterop.get (proto name) key
    let getter key =
        let descriptor = Binding.callMethod realm.ObjectCtor "getOwnPropertyDescriptor" [ proto "ArrayBuffer"; JsInterop.ofString key ]
        JsInterop.get descriptor "get"
    let names = [ "Map"; "Set"; "BigInt"; "Date"; "RegExp"; "ArrayBuffer" ] @ viewTags @ errorTags
    current <- Some {
        Constructors = names |> List.map (fun name -> name, globalNamed name) |> Map.ofList
        ObjectTag = methodOf "Object" "toString"
        Keys = JsInterop.get realm.ObjectCtor "keys"
        IsPrototypeOf = methodOf "Object" "isPrototypeOf"
        Unsupported = [ "Promise"; "WeakMap"; "WeakSet" ] |> List.choose (fun name ->
            if JsInterop.isCallable (globalNamed name) then Some (proto name) else None)
        ArrayFrom = JsInterop.get (globalNamed "Array") "from"
        MapGet = methodOf "Map" "get"
        MapSet = methodOf "Map" "set"
        Entries = methodOf "Map" "entries"
        SetAdd = methodOf "Set" "add"
        Values = methodOf "Set" "values"
        GetTime = methodOf "Date" "getTime"
        Detached = getter "detached"
        Resizable = getter "resizable"
        MaxByteLength = getter "maxByteLength"
        Transfer = methodOf "ArrayBuffer" "transfer"
        Iterator = JsInterop.get (globalNamed "Symbol") "iterator"
        ReflectGet = JsInterop.get (globalNamed "Reflect") "get" }
    Binding.operation2 realm realm.Global "structuredClone" 1 (fun _ argc value options ->
        Binding.requireArgumentCount "Window" "structuredClone" 1 argc
        cloneWithPorts false (JsInterop.undefined ()) value options |> fst)

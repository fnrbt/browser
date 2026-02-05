/// Native Bridge - processes async messages via ring buffer
/// Handles DOM mutations, WASM instantiation, console logging
/// Sync queries (getElementById, getBoundingRect, etc.) use delegates instead
module Browser.NativeBridge

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading.Tasks
open Browser.SharedMemory

/// Helper to write int32 to span
let inline writeInt32ToSpan (span: Span<byte>) (value: int) =
    let mutable v = value
    MemoryMarshal.Write(span, &v)

/// Helper to write uint16 to span
let inline writeUInt16ToSpan (span: Span<byte>) (value: uint16) =
    let mutable v = value
    MemoryMarshal.Write(span, &v)

/// Helper to write float32 to span
let inline writeFloat32ToSpan (span: Span<byte>) (value: float32) =
    let mutable v = value
    MemoryMarshal.Write(span, &v)

/// Message types from JS → Host (async, via ring buffer)
module MsgType =
    // DOM mutations (0x01-0x1F)
    [<Literal>]
    let CreateElement = 0x01us
    [<Literal>]
    let CreateTextNode = 0x02us
    [<Literal>]
    let AppendChild = 0x03us
    [<Literal>]
    let RemoveChild = 0x04us
    [<Literal>]
    let SetAttribute = 0x05us
    [<Literal>]
    let RemoveAttribute = 0x06us
    [<Literal>]
    let SetTextContent = 0x07us
    [<Literal>]
    let SetStyle = 0x08us
    [<Literal>]
    let AddEventListener = 0x20us
    [<Literal>]
    let RemoveEventListener = 0x21us

    // WASM (0x40-0x4F)
    [<Literal>]
    let InstantiateWasm = 0x40us        // url: string, instanceId: i32
    [<Literal>]
    let InstantiateWasmInline = 0x41us  // instanceId: i32, bytesOffset: i32, bytesLen: i32 (in shared mem)

    // Console (0x50-0x5F)
    [<Literal>]
    let ConsoleLog = 0x50us
    [<Literal>]
    let ConsoleError = 0x51us
    [<Literal>]
    let ConsoleWarn = 0x52us

/// Event types from Host → JS (async, via ring buffer)
module EventType =
    // DOM events (0x10-0x1F)
    [<Literal>]
    let MouseEvent = 0x10us
    [<Literal>]
    let KeyboardEvent = 0x11us
    [<Literal>]
    let FocusEvent = 0x12us
    [<Literal>]
    let InputEvent = 0x13us

    // WASM events (0x40-0x4F)
    [<Literal>]
    let WasmReady = 0x40us      // instanceId: i32, funcTablePtr: i64, memoryPtr: i64
    [<Literal>]
    let WasmError = 0x41us      // instanceId: i32, error: string

    // Fetch events (0x60-0x6F)
    [<Literal>]
    let FetchResponse = 0x60us  // requestId: i32, status: i32, bodyPtr: i64, bodyLen: i32
    [<Literal>]
    let FetchError = 0x61us     // requestId: i32, error: string

/// Mouse event sub-type discriminators
module MouseSubType =
    [<Literal>]
    let MouseDown = 1us
    [<Literal>]
    let MouseUp = 2us
    [<Literal>]
    let MouseMove = 3us
    [<Literal>]
    let Click = 4us

/// Keyboard event sub-type discriminators
module KeySubType =
    [<Literal>]
    let KeyDown = 1us
    [<Literal>]
    let KeyUp = 2us
    [<Literal>]
    let KeyPress = 3us

/// Focus event sub-type discriminators
module FocusSubType =
    [<Literal>]
    let Focus = 1us
    [<Literal>]
    let Blur = 2us

/// Node handle mapping
type HandleTable() =
    let mutable nextHandle = 1
    let handleToNode = Dictionary<int, MutableDom.DomNode>()
    let nodeToHandle = Dictionary<int, int>()
    let factory = MutableDom.createFactory ()

    /// Get the node factory for creating new nodes
    member _.Factory = factory

    /// Allocate a new handle for a node
    member _.Allocate(node: MutableDom.DomNode) : int =
        let handle = nextHandle
        nextHandle <- nextHandle + 1
        handleToNode.[handle] <- node
        nodeToHandle.[node.id] <- handle
        handle

    /// Get node by handle
    member _.TryGetNode(handle: int) : MutableDom.DomNode option =
        match handleToNode.TryGetValue(handle) with
        | true, node -> Some node
        | false, _ -> None

    /// Get handle by node
    member _.TryGetHandle(node: MutableDom.DomNode) : int option =
        match nodeToHandle.TryGetValue(node.id) with
        | true, handle -> Some handle
        | false, _ -> None

    /// Invalidate handle (node removed)
    member _.Invalidate(handle: int) =
        match handleToNode.TryGetValue(handle) with
        | true, node ->
            nodeToHandle.Remove(node.id) |> ignore
            handleToNode.Remove(handle) |> ignore
        | false, _ -> ()

/// Read a length-prefixed UTF-8 string from payload
let readString (data: byte[]) (offset: int) : string * int =
    let len = int (MemoryMarshal.Read<uint16>(ReadOnlySpan(data, offset, 2)))
    let str = Text.Encoding.UTF8.GetString(data, offset + 2, len)
    (str, offset + 2 + len)

/// Write a length-prefixed UTF-8 string to buffer
let writeString (str: string) : byte[] =
    let strBytes = Text.Encoding.UTF8.GetBytes(str)
    let result = Array.zeroCreate<byte> (2 + strBytes.Length)
    let mutable len = uint16 strBytes.Length
    MemoryMarshal.Write(Span(result, 0, 2), &len)
    Array.Copy(strBytes, 0, result, 2, strBytes.Length)
    result

/// Build an event message (fire-and-forget, no response)
let buildEvent (eventType: uint16) (payload: byte[]) : byte[] =
    let result = Array.zeroCreate<byte> (MSG_HEADER_SIZE + payload.Length)
    let span = Span(result)
    let mutable evType = eventType
    let mutable flags = 0us
    let mutable seq = 0u
    let mutable plen = uint32 payload.Length
    MemoryMarshal.Write(span, &evType)
    MemoryMarshal.Write(span.Slice(2), &flags)
    MemoryMarshal.Write(span.Slice(4), &seq)
    MemoryMarshal.Write(span.Slice(8), &plen)
    if payload.Length > 0 then
        Array.Copy(payload, 0, result, MSG_HEADER_SIZE, payload.Length)
    result

/// Process a single async mutation message from JS
/// NOTE: Sync queries (getElementById, getBoundingRect) use delegates, not ring buffer
let processMessage
    (handles: HandleTable)
    (msgType: uint16)
    (payload: byte[])
    : unit =

    match msgType with
    | MsgType.CreateElement ->
        // Payload: [parentHandle:i32][tagName:string]
        let parentHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let tagName, _ = readString payload 4
        let node = MutableDom.createElement handles.Factory tagName []
        let _handle = handles.Allocate(node)
        // Append to parent if specified
        if parentHandle > 0 then
            match handles.TryGetNode(parentHandle) with
            | Some parent -> MutableDom.appendChild parent node
            | None -> ()

    | MsgType.CreateTextNode ->
        // Payload: [parentHandle:i32][text:string]
        let parentHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let text, _ = readString payload 4
        let node = MutableDom.createText handles.Factory text
        let _handle = handles.Allocate(node)
        if parentHandle > 0 then
            match handles.TryGetNode(parentHandle) with
            | Some parent -> MutableDom.appendChild parent node
            | None -> ()

    | MsgType.AppendChild ->
        // Payload: [parentHandle:i32][childHandle:i32]
        let parentHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let childHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 4, 4))
        match handles.TryGetNode(parentHandle), handles.TryGetNode(childHandle) with
        | Some parent, Some child -> MutableDom.appendChild parent child
        | _ -> ()

    | MsgType.RemoveChild ->
        // Payload: [parentHandle:i32][childHandle:i32]
        let parentHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let childHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 4, 4))
        match handles.TryGetNode(parentHandle), handles.TryGetNode(childHandle) with
        | Some parent, Some child -> MutableDom.removeChild parent child
        | _ -> ()

    | MsgType.SetAttribute ->
        // Payload: [nodeHandle:i32][key:string][value:string]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let key, offset1 = readString payload 4
        let value, _ = readString payload offset1
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.setAttribute node key value
        | None -> ()

    | MsgType.RemoveAttribute ->
        // Payload: [nodeHandle:i32][key:string]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let key, _ = readString payload 4
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.removeAttribute node key
        | None -> ()

    | MsgType.SetTextContent ->
        // Payload: [nodeHandle:i32][text:string]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let text, _ = readString payload 4
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.setText node text
        | None -> ()

    | MsgType.SetStyle ->
        // Payload: [nodeHandle:i32][property:string][value:string]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let prop, offset1 = readString payload 4
        let value, _ = readString payload offset1
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.setStyle node prop value
        | None -> ()

    | MsgType.AddEventListener ->
        // Payload: [nodeHandle:i32][eventType:string][callbackId:i32]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let eventType, offset1 = readString payload 4
        let callbackId = MemoryMarshal.Read<int>(ReadOnlySpan(payload, offset1, 4))
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.addEventListener node eventType callbackId
        | None -> ()

    | MsgType.RemoveEventListener ->
        // Payload: [nodeHandle:i32][eventType:string][callbackId:i32]
        let nodeHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let eventType, offset1 = readString payload 4
        let callbackId = MemoryMarshal.Read<int>(ReadOnlySpan(payload, offset1, 4))
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.removeEventListener node eventType callbackId
        | None -> ()

    | _ ->
        // Unknown message type - ignore
        ()

/// Process all pending async mutation messages from JS
let processMessages (region: SharedRegion) (handles: HandleTable) : int =
    let mutable processed = 0

    while hasDataFromJs region do
        match peekMessageHeader region with
        | Some (msgType, payloadLen) ->
            let totalLen = MSG_HEADER_SIZE + int payloadLen

            // Read full message
            match readFromJs region totalLen with
            | Some msgData ->
                let payload =
                    if payloadLen > 0u then
                        let p = Array.zeroCreate<byte> (int payloadLen)
                        Array.Copy(msgData, MSG_HEADER_SIZE, p, 0, int payloadLen)
                        p
                    else
                        [||]

                processMessage handles msgType payload
                processed <- processed + 1
            | None ->
                // Not enough data, stop processing
                ()
        | None ->
            // Not enough data for header
            ()

    processed

/// Send a mouse event to JS
let sendMouseEvent
    (region: SharedRegion)
    (eventType: uint16)
    (targetHandle: int)
    (x: float32)
    (y: float32)
    (button: uint16)
    : bool =

    // Payload: [type:u16][target:i32][x:f32][y:f32][button:u16]
    let payload = Array.zeroCreate<byte> 16
    let span = Span(payload)
    writeUInt16ToSpan span eventType
    writeInt32ToSpan (span.Slice(2)) targetHandle
    writeFloat32ToSpan (span.Slice(6)) x
    writeFloat32ToSpan (span.Slice(10)) y
    writeUInt16ToSpan (span.Slice(14)) button

    writeToJs region (buildEvent EventType.MouseEvent payload)

/// Send a keyboard event to JS
let sendKeyboardEvent
    (region: SharedRegion)
    (eventType: uint16)
    (targetHandle: int)
    (keyCode: uint16)
    (key: string)
    : bool =

    // Payload: [type:u16][target:i32][keyCode:u16][key:string]
    let keyBytes = writeString key
    let payload = Array.zeroCreate<byte> (8 + keyBytes.Length)
    let span = Span(payload)
    writeUInt16ToSpan span eventType
    writeInt32ToSpan (span.Slice(2)) targetHandle
    writeUInt16ToSpan (span.Slice(6)) keyCode
    Array.Copy(keyBytes, 0, payload, 8, keyBytes.Length)

    writeToJs region (buildEvent EventType.KeyboardEvent payload)

/// Send a focus event to JS
let sendFocusEvent
    (region: SharedRegion)
    (eventType: uint16)
    (targetHandle: int)
    : bool =

    // Payload: [type:u16][target:i32]
    let payload = Array.zeroCreate<byte> 6
    let span = Span(payload)
    writeUInt16ToSpan span eventType
    writeInt32ToSpan (span.Slice(2)) targetHandle

    writeToJs region (buildEvent EventType.FocusEvent payload)

/// Send an input event to JS
let sendInputEvent
    (region: SharedRegion)
    (targetHandle: int)
    (data: string)
    : bool =

    // Payload: [target:i32][data:string]
    let dataBytes = writeString data
    let payload = Array.zeroCreate<byte> (4 + dataBytes.Length)
    let span = Span(payload)
    writeInt32ToSpan span targetHandle
    Array.Copy(dataBytes, 0, payload, 4, dataBytes.Length)

    writeToJs region (buildEvent EventType.InputEvent payload)

/// Send WASM ready event to JS
let sendWasmReady
    (region: SharedRegion)
    (instanceId: int)
    (funcTablePtr: nativeint)
    (memoryPtr: nativeint)
    : bool =

    // Payload: [instanceId:i32][funcTablePtr:i64][memoryPtr:i64]
    let payload = Array.zeroCreate<byte> 20
    let span = Span(payload)
    writeInt32ToSpan span instanceId
    let mutable funcPtr = int64 funcTablePtr
    let mutable memPtr = int64 memoryPtr
    MemoryMarshal.Write(span.Slice(4), &funcPtr)
    MemoryMarshal.Write(span.Slice(12), &memPtr)

    writeToJs region (buildEvent EventType.WasmReady payload)

/// Send WASM error event to JS
let sendWasmError
    (region: SharedRegion)
    (instanceId: int)
    (errorMessage: string)
    : bool =

    // Payload: [instanceId:i32][error:string]
    let errorBytes = writeString errorMessage
    let payload = Array.zeroCreate<byte> (4 + errorBytes.Length)
    let span = Span(payload)
    writeInt32ToSpan span instanceId
    Array.Copy(errorBytes, 0, payload, 4, errorBytes.Length)

    writeToJs region (buildEvent EventType.WasmError payload)

#if !FABLE_COMPILER
/// WASM instantiation callback type
type WasmInstantiateCallback = int * string -> Task<Result<nativeint * nativeint, string>>
type WasmInstantiateInlineCallback = int * byte[] -> Task<Result<nativeint * nativeint, string>>

/// Extended message processor with WASM support
type MessageProcessor(handles: HandleTable, region: SharedRegion) =
    let mutable wasmInstantiateUrl: WasmInstantiateCallback option = None
    let mutable wasmInstantiateInline: WasmInstantiateInlineCallback option = None

    /// Set callback for URL-based WASM instantiation
    member _.SetWasmUrlCallback(callback: WasmInstantiateCallback) =
        wasmInstantiateUrl <- Some callback

    /// Set callback for inline WASM instantiation
    member _.SetWasmInlineCallback(callback: WasmInstantiateInlineCallback) =
        wasmInstantiateInline <- Some callback

    /// Process a message, potentially starting async work
    member _.ProcessMessage(msgType: uint16, payload: byte[]) : unit =
        match msgType with
        | t when t = MsgType.InstantiateWasm ->
            // Payload: [instanceId:i32][url:string]
            let instanceId = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
            let url, _ = readString payload 4

            match wasmInstantiateUrl with
            | Some callback ->
                // Fire and forget - result comes back via ring buffer
                let doWork () : Task =
                    task {
                        let! result = callback(instanceId, url)
                        match result with
                        | Ok (funcTablePtr, memoryPtr) ->
                            sendWasmReady region instanceId funcTablePtr memoryPtr |> ignore
                        | Error msg ->
                            sendWasmError region instanceId msg |> ignore
                    }
                Task.Run(Func<Task>(doWork)) |> ignore
            | None ->
                sendWasmError region instanceId "WASM instantiation not configured" |> ignore

        | t when t = MsgType.InstantiateWasmInline ->
            // Payload: [instanceId:i32][bytesLen:i32][bytes...]
            let instanceId = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
            let bytesLen = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 4, 4))
            let wasmBytes = Array.zeroCreate<byte> bytesLen
            Array.Copy(payload, 8, wasmBytes, 0, bytesLen)

            match wasmInstantiateInline with
            | Some callback ->
                let doWork () : Task =
                    task {
                        let! result = callback(instanceId, wasmBytes)
                        match result with
                        | Ok (funcTablePtr, memoryPtr) ->
                            sendWasmReady region instanceId funcTablePtr memoryPtr |> ignore
                        | Error msg ->
                            sendWasmError region instanceId msg |> ignore
                    }
                Task.Run(Func<Task>(doWork)) |> ignore
            | None ->
                sendWasmError region instanceId "WASM instantiation not configured" |> ignore

        | t when t = MsgType.ConsoleLog ->
            let text, _ = readString payload 0
            printfn "[JS] %s" text

        | t when t = MsgType.ConsoleError ->
            let text, _ = readString payload 0
            eprintfn "[JS ERROR] %s" text

        | t when t = MsgType.ConsoleWarn ->
            let text, _ = readString payload 0
            printfn "[JS WARN] %s" text

        | _ ->
            // Delegate to standard DOM message processing
            processMessage handles msgType payload

    /// Process all pending messages
    member this.ProcessMessages() : int =
        let mutable processed = 0

        while hasDataFromJs region do
            match peekMessageHeader region with
            | Some (msgType, payloadLen) ->
                let totalLen = MSG_HEADER_SIZE + int payloadLen

                match readFromJs region totalLen with
                | Some msgData ->
                    let payload =
                        if payloadLen > 0u then
                            let p = Array.zeroCreate<byte> (int payloadLen)
                            Array.Copy(msgData, MSG_HEADER_SIZE, p, 0, int payloadLen)
                            p
                        else
                            [||]

                    this.ProcessMessage(msgType, payload)
                    processed <- processed + 1
                | None -> ()
            | None -> ()

        processed
#endif

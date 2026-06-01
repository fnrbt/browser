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
    let InsertBefore = 0x09us
    [<Literal>]
    let ReplaceChild = 0x0Aus
    [<Literal>]
    let SetInnerHTML = 0x0Bus
    [<Literal>]
    let SetScrollPosition = 0x0Cus
    [<Literal>]
    let InsertAdjacentHTML = 0x10us
    [<Literal>]
    let ReleaseHandle = 0x0Fus
    [<Literal>]
    let CancelDefault = 0x0Dus
    [<Literal>]
    let StopPropagation = 0x0Eus
    [<Literal>]
    let AddEventListener = 0x20us
    [<Literal>]
    let RemoveEventListener = 0x21us
    [<Literal>]
    let AddStylesheet = 0x22us
    [<Literal>]
    let RemoveStylesheet = 0x23us
    [<Literal>]
    let AttachShadowRoot = 0x24us
    [<Literal>]
    let SetTimeout = 0x30us
    [<Literal>]
    let SetInterval = 0x31us
    [<Literal>]
    let ClearTimer = 0x32us
    [<Literal>]
    let RequestAnimationFrame = 0x33us

    // Extended DOM operations (0x14-0x1F)
    [<Literal>]
    let CloneNode = 0x14us
    [<Literal>]
    let AddClass = 0x15us
    [<Literal>]
    let RemoveClass = 0x16us
    [<Literal>]
    let ToggleClass = 0x17us
    [<Literal>]
    let Focus = 0x18us
    [<Literal>]
    let Blur = 0x19us
    [<Literal>]
    let CreateComment = 0x1Aus
    [<Literal>]
    let ScrollIntoView = 0x1Bus
    [<Literal>]
    let ClickElement = 0x1Cus
    [<Literal>]
    let CreateDocumentFragment = 0x1Dus
    [<Literal>]
    let DispatchEvent = 0x1Eus
    [<Literal>]
    let SetDocumentTitle = 0x1Fus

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

    // Shared blob descriptor (payload stored in shared blob arena)
    [<Literal>]
    let BlobRef = 0x70us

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
    [<Literal>]
    let WheelEvent = 0x14us
    [<Literal>]
    let ResizeEvent = 0x15us
    [<Literal>]
    let ScrollEvent = 0x16us
    [<Literal>]
    let TimerFired = 0x17us
    [<Literal>]
    let CustomEvent = 0x18us

    // WASM events (0x40-0x4F)
    [<Literal>]
    let WasmReady = 0x40us      // instanceId: i32, funcTablePtr: i64, memoryPtr: i64
    [<Literal>]
    let WasmError = 0x41us      // instanceId: i32, error: string

    // Fetch events (0x60-0x6F)
    [<Literal>]
    let FetchResponse = 0x60us  // requestId:i32, status:i32, jsBodyChainId:i32, contentType:string, error:string
    [<Literal>]
    let FetchError = 0x61us     // requestId: i32, error: string
    [<Literal>]
    let WsEvent = 0x62us        // wsHandle:i32, subType:i32, opcode:i32, code:i32, bufferChainId:i32
    [<Literal>]
    let RtcEvent = 0x63us       // pcHandle: i32, subType: i32 (1=icecandidate, 2=connectionstate, 3=icestate, 4=dc_open, 5=dc_msg, 6=dc_close, 7=error)
    [<Literal>]
    let MediaEvent = 0x64us     // targetHandle:i32, eventCode:u16, readyState:i32, networkState:i32, errorCode:i32, message:string

    // IndexedDB callback events (0x80-0x8F)
    [<Literal>]
    let IdbCallback = 0x80us    // requestHandle:i32, callbackType:u8 (0=success, 1=error, 2=complete)

/// Modifier key flags (DOM spec bit layout)
module ModifierFlags =
    [<Literal>]
    let None = 0us
    [<Literal>]
    let Ctrl = 1us
    [<Literal>]
    let Shift = 2us
    [<Literal>]
    let Alt = 4us
    [<Literal>]
    let Meta = 8us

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
    [<Literal>]
    let DblClick = 5us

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

/// Node handle mapping.
///
/// Handles are generation-checked primitive ids. A released handle cannot
/// resolve after its slot is reused, which keeps JS-side references from
/// accidentally targeting a different managed node.
type HandleTable() =
    let slotBits = 18
    let slotMask = (1 <<< slotBits) - 1
    let maxGeneration = 1023
    let mutable nextSlot = 1
    let slots = Dictionary<int, struct (MutableDom.DomNode option * int * int)>()
    let freeSlots = Stack<int>()
    let nodeToHandle = Dictionary<int, int>()
    let factory = MutableDom.createFactory ()

    let encodeHandle slot generation =
        (generation <<< slotBits) ||| slot

    let decodeHandle handle =
        if handle <= 0 then struct (0, 0)
        else struct (handle &&& slotMask, handle >>> slotBits)

    let nextGeneration generation =
        if generation >= maxGeneration then 1 else generation + 1

    let tryGetLiveSlot (handle: int) : (int * MutableDom.DomNode * int * int) option =
        let struct (slot, generation) = decodeHandle handle
        match slots.TryGetValue(slot) with
        | true, struct (Some node, slotGeneration, refs) when slotGeneration = generation && refs > 0 ->
            Some(slot, node, slotGeneration, refs)
        | _ -> None

    let clearSlot (slot: int) (node: MutableDom.DomNode) (generation: int) =
        nodeToHandle.Remove(node.id) |> ignore
        slots.[slot] <- struct (None, nextGeneration generation, 0)
        freeSlots.Push(slot)

    let allocateFreshSlot () =
        if freeSlots.Count > 0 then
            freeSlots.Pop()
        else
            if nextSlot > slotMask then failwith "NativeBridge handle table exhausted"
            let slot = nextSlot
            nextSlot <- nextSlot + 1
            slots.[slot] <- struct (None, 1, 0)
            slot

    /// Get the node factory for creating new nodes
    member _.Factory = factory

    /// Allocate a new handle for a node
    member this.Allocate(node: MutableDom.DomNode) : int =
        match this.TryGetHandle(node) with
        | Some existing -> existing
        | None ->
            let slot = allocateFreshSlot ()
            let struct (_, generation, _) = slots.[slot]
            let handle = encodeHandle slot generation
            slots.[slot] <- struct (Some node, generation, 1)
            nodeToHandle.[node.id] <- handle
            handle

    /// Get node by handle
    member _.TryGetNode(handle: int) : MutableDom.DomNode option =
        match tryGetLiveSlot handle with
        | Some(_, node, _, _) -> Some node
        | None -> None

    /// Get handle by node
    member _.TryGetHandle(node: MutableDom.DomNode) : int option =
        match nodeToHandle.TryGetValue(node.id) with
        | true, handle ->
            match tryGetLiveSlot handle with
            | Some _ -> Some handle
            | None ->
                nodeToHandle.Remove(node.id) |> ignore
                None
        | false, _ -> None

    /// Get or allocate a handle for a node
    member this.GetOrAllocate(node: MutableDom.DomNode) : int =
        match this.TryGetHandle(node) with
        | Some h -> h
        | None -> this.Allocate(node)

    /// Retain a handle when ownership is shared across async boundaries.
    member _.AddRef(handle: int) : bool =
        match tryGetLiveSlot handle with
        | Some(slot, node, generation, refs) ->
            slots.[slot] <- struct (Some node, generation, refs + 1)
            true
        | None -> false

    /// Release a handle. The slot is invalidated when the refcount reaches zero.
    member _.Release(handle: int) : bool =
        match tryGetLiveSlot handle with
        | Some(slot, node, generation, refs) ->
            if refs <= 1 then
                clearSlot slot node generation
            else
                slots.[slot] <- struct (Some node, generation, refs - 1)
            true
        | None -> false

    /// Allocate handles for an entire subtree
    member this.AllocateTree(node: MutableDom.DomNode) : unit =
        this.Allocate(node) |> ignore
        for child in node.children do
            this.AllocateTree(child)

    /// Invalidate handle (node removed)
    member _.Invalidate(handle: int) =
        match tryGetLiveSlot handle with
        | Some(slot, node, generation, _) -> clearSlot slot node generation
        | None -> ()

/// Read a length-prefixed UTF-8 string from payload
let readString (data: byte[]) (offset: int) : string * int =
    let len = int (MemoryMarshal.Read<uint16>(ReadOnlySpan(data, offset, 2)))
    let str = Text.Encoding.UTF8.GetString(data, offset + 2, len)
    (str, offset + 2 + len)

let private readPayloadInt32 (data: byte[]) (offset: int) : int =
    MemoryMarshal.Read<int>(ReadOnlySpan(data, offset, 4))

[<Struct; StructLayout(LayoutKind.Sequential, Pack = 1)>]
type Int32PairPayload =
    val First: int
    val Second: int
    new(first, second) = { First = first; Second = second }

[<Struct; StructLayout(LayoutKind.Sequential, Pack = 1)>]
type Int32TriplePayload =
    val First: int
    val Second: int
    val Third: int
    new(first, second, third) = { First = first; Second = second; Third = third }

let buildInt32PairPayload (first: int) (second: int) : byte[] =
    let mutable payload = Int32PairPayload(first, second)
    let bytes = Array.zeroCreate<byte> (Marshal.SizeOf<Int32PairPayload>())
    MemoryMarshal.Write(Span<byte>(bytes), &payload)
    bytes

let buildInt32TriplePayload (first: int) (second: int) (third: int) : byte[] =
    let mutable payload = Int32TriplePayload(first, second, third)
    let bytes = Array.zeroCreate<byte> (Marshal.SizeOf<Int32TriplePayload>())
    MemoryMarshal.Write(Span<byte>(bytes), &payload)
    bytes

let private readInt32PairPayload (data: byte[]) =
    MemoryMarshal.Read<Int32PairPayload>(ReadOnlySpan<byte>(data))

let private readInt32TriplePayload (data: byte[]) =
    MemoryMarshal.Read<Int32TriplePayload>(ReadOnlySpan<byte>(data))

let private takeUtf8Chain (chainId: int) : string =
    if chainId <= 0 then
        ""
    else
        let text =
            match readImmutableBufferChain chainId with
            | Some bytes -> Text.Encoding.UTF8.GetString(bytes)
            | None -> ""
        releaseImmutableBufferChain chainId |> ignore
        text

/// Write a length-prefixed UTF-8 string to buffer
let writeString (str: string) : byte[] =
    let strBytes = Text.Encoding.UTF8.GetBytes(str)
    let result = Array.zeroCreate<byte> (2 + strBytes.Length)
    let mutable len = uint16 strBytes.Length
    MemoryMarshal.Write(Span(result, 0, 2), &len)
    Array.Copy(strBytes, 0, result, 2, strBytes.Length)
    result

// ============================================================================
// Zero-copy event writing helpers
// ============================================================================

/// Write event header directly to a span (8 bytes)
let inline writeEventHeader (s: Span<byte>) (eventType: uint16) (payloadLen: int) =
    let mutable evType = eventType
    let mutable reserved = 0us
    let mutable plen = uint32 payloadLen
    MemoryMarshal.Write(s, &evType)
    MemoryMarshal.Write(s.Slice(2), &reserved)
    MemoryMarshal.Write(s.Slice(4), &plen)

/// Write mouse event payload (26 bytes) to a span
let inline writeMousePayload (p: Span<byte>) subType eventId targetHandle currentTargetHandle x y button modifiers =
    writeUInt16ToSpan p subType
    writeInt32ToSpan (p.Slice(2)) eventId
    writeInt32ToSpan (p.Slice(6)) targetHandle
    writeInt32ToSpan (p.Slice(10)) currentTargetHandle
    writeFloat32ToSpan (p.Slice(14)) x
    writeFloat32ToSpan (p.Slice(18)) y
    writeUInt16ToSpan (p.Slice(22)) button
    writeUInt16ToSpan (p.Slice(24)) modifiers

/// Write focus event payload (14 bytes) to a span
let inline writeFocusPayload (p: Span<byte>) subType eventId targetHandle currentTargetHandle =
    writeUInt16ToSpan p subType
    writeInt32ToSpan (p.Slice(2)) eventId
    writeInt32ToSpan (p.Slice(6)) targetHandle
    writeInt32ToSpan (p.Slice(10)) currentTargetHandle

/// Write wheel event payload (24 bytes) to a span
let inline writeWheelPayload (p: Span<byte>) eventId targetHandle currentTargetHandle deltaX deltaY deltaZ =
    writeInt32ToSpan p eventId
    writeInt32ToSpan (p.Slice(4)) targetHandle
    writeInt32ToSpan (p.Slice(8)) currentTargetHandle
    writeFloat32ToSpan (p.Slice(12)) deltaX
    writeFloat32ToSpan (p.Slice(16)) deltaY
    writeFloat32ToSpan (p.Slice(20)) deltaZ

/// Write resize event payload (12 bytes) to a span
let inline writeResizePayload (p: Span<byte>) eventId width height =
    writeInt32ToSpan p eventId
    writeInt32ToSpan (p.Slice(4)) width
    writeInt32ToSpan (p.Slice(8)) height

/// Write scroll event payload (20 bytes) to a span
let inline writeScrollPayload (p: Span<byte>) eventId targetHandle currentTargetHandle scrollX scrollY =
    writeInt32ToSpan p eventId
    writeInt32ToSpan (p.Slice(4)) targetHandle
    writeInt32ToSpan (p.Slice(8)) currentTargetHandle
    writeFloat32ToSpan (p.Slice(12)) scrollX
    writeFloat32ToSpan (p.Slice(16)) scrollY

/// Write timer fired payload (12 bytes) to a span
let inline writeTimerPayload (p: Span<byte>) callbackId (timestamp: float) =
    writeInt32ToSpan p callbackId
    let mutable ts = timestamp
    MemoryMarshal.Write(p.Slice(4), &ts)

/// Write keyboard event payload to a span (variable length due to key string)
let inline writeKeyboardPayload (p: Span<byte>) subType eventId targetHandle currentTargetHandle keyCode modifiers (keyUtf8: byte[]) =
    writeUInt16ToSpan p subType
    writeInt32ToSpan (p.Slice(2)) eventId
    writeInt32ToSpan (p.Slice(6)) targetHandle
    writeInt32ToSpan (p.Slice(10)) currentTargetHandle
    writeUInt16ToSpan (p.Slice(14)) keyCode
    writeUInt16ToSpan (p.Slice(16)) modifiers
    let mutable keyLen = uint16 keyUtf8.Length
    MemoryMarshal.Write(p.Slice(18), &keyLen)
    for i = 0 to keyUtf8.Length - 1 do
        p.[20 + i] <- keyUtf8.[i]

/// Write input event payload to a span (variable length due to data string)
let inline writeInputPayload (p: Span<byte>) eventId targetHandle currentTargetHandle (dataUtf8: byte[]) =
    writeInt32ToSpan p eventId
    writeInt32ToSpan (p.Slice(4)) targetHandle
    writeInt32ToSpan (p.Slice(8)) currentTargetHandle
    let mutable dataLen = uint16 dataUtf8.Length
    MemoryMarshal.Write(p.Slice(12), &dataLen)
    for i = 0 to dataUtf8.Length - 1 do
        p.[14 + i] <- dataUtf8.[i]

let inline writeCustomEventPayload (p: Span<byte>) eventId targetHandle currentTargetHandle bubbles cancelable (nameUtf8: byte[]) (detailUtf8: byte[]) =
    writeInt32ToSpan p eventId
    writeInt32ToSpan (p.Slice(4)) targetHandle
    writeInt32ToSpan (p.Slice(8)) currentTargetHandle
    let mutable flags =
        (if bubbles then 1us else 0us)
        ||| (if cancelable then 2us else 0us)
    MemoryMarshal.Write(p.Slice(12), &flags)
    let mutable nameLen = uint16 nameUtf8.Length
    MemoryMarshal.Write(p.Slice(14), &nameLen)
    for i = 0 to nameUtf8.Length - 1 do
        p.[16 + i] <- nameUtf8.[i]
    let detailOffset = 16 + nameUtf8.Length
    let mutable detailLen = uint16 detailUtf8.Length
    MemoryMarshal.Write(p.Slice(detailOffset), &detailLen)
    for i = 0 to detailUtf8.Length - 1 do
        p.[detailOffset + 2 + i] <- detailUtf8.[i]

let inline writeMediaEventPayload (p: Span<byte>) targetHandle eventCode readyState networkState errorCode (messageUtf8: byte[]) =
    writeInt32ToSpan p targetHandle
    writeUInt16ToSpan (p.Slice(4)) eventCode
    writeInt32ToSpan (p.Slice(6)) readyState
    writeInt32ToSpan (p.Slice(10)) networkState
    writeInt32ToSpan (p.Slice(14)) errorCode
    let mutable messageLen = uint16 messageUtf8.Length
    MemoryMarshal.Write(p.Slice(18), &messageLen)
    for i = 0 to messageUtf8.Length - 1 do
        p.[20 + i] <- messageUtf8.[i]

/// Build an event message (fire-and-forget, no response) — used for wrap fallback and WASM events
let buildEvent (eventType: uint16) (payload: byte[]) : byte[] =
    let result = Array.zeroCreate<byte> (MSG_HEADER_SIZE + payload.Length)
    let span = Span(result)
    writeEventHeader span eventType payload.Length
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
        let data = readInt32PairPayload payload
        match handles.TryGetNode(data.First), handles.TryGetNode(data.Second) with
        | Some parent, Some child -> MutableDom.appendChild parent child
        | _ -> ()

    | MsgType.RemoveChild ->
        // Payload: [parentHandle:i32][childHandle:i32]
        let data = readInt32PairPayload payload
        match handles.TryGetNode(data.First), handles.TryGetNode(data.Second) with
        | Some parent, Some child -> MutableDom.removeChild parent child
        | _ -> ()

    | MsgType.InsertBefore ->
        // Payload: [parent:i32][newChild:i32][refChild:i32]
        let data = readInt32TriplePayload payload
        match handles.TryGetNode(data.First), handles.TryGetNode(data.Second) with
        | Some p, Some n when data.Third = 0 -> MutableDom.appendChild p n
        | Some p, Some n ->
            match handles.TryGetNode(data.Third) with
            | Some r -> MutableDom.insertBefore p n r
            | None -> ()
        | _ -> ()

    | MsgType.ReplaceChild ->
        // Payload: [parent:i32][newChild:i32][oldChild:i32]
        let data = readInt32TriplePayload payload
        match handles.TryGetNode(data.First), handles.TryGetNode(data.Second), handles.TryGetNode(data.Third) with
        | Some p, Some n, Some o ->
            MutableDom.replaceChild p n o
            // Don't invalidate oldH — JS may re-insert it (same as removeChild).
            // JS sends ReleaseHandle when it's truly done with the node.
        | _ -> ()

    | MsgType.ReleaseHandle ->
        // Payload: [handle:i32]
        let handle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        match handles.TryGetNode(handle) with
        | Some node ->
            let rec invalidateTree (n: MutableDom.DomNode) =
                match handles.TryGetHandle(n) with
                | Some h -> handles.Invalidate(h)
                | None -> ()
                for c in n.children do invalidateTree c
            invalidateTree node
        | None -> ()

    | MsgType.SetInnerHTML ->
        // Payload: [node:i32][htmlChain:i32]
        let data = readInt32PairPayload payload
        let nodeHandle = data.First
        let html = takeUtf8Chain data.Second
        match handles.TryGetNode(nodeHandle) with
        | Some node ->
            // Invalidate old subtree handles
            let rec invalidateTree (n: MutableDom.DomNode) =
                match handles.TryGetHandle(n) with
                | Some h -> handles.Invalidate(h)
                | None -> ()
                for c in n.children do invalidateTree c
            for c in node.children do invalidateTree c
            // Clear and rebuild
            MutableDom.clearChildren node
            let parsedChildren = HtmlParser.parseFragment html
            let newChildren =
                parsedChildren
                |> List.map (fun c ->
                    let m = MutableDom.fromDomNode handles.Factory c
                    MutableDom.appendChild node m
                    m)
            for child in newChildren do
                handles.AllocateTree(child)
                Interactive.registerNode child
        | None -> ()

    | MsgType.InsertAdjacentHTML ->
        // Payload: [node:i32][positionChain:i32][htmlChain:i32]
        let data = readInt32TriplePayload payload
        let nodeHandle = data.First
        let position = takeUtf8Chain data.Second
        let html = takeUtf8Chain data.Third
        match handles.TryGetNode(nodeHandle) with
        | Some node ->
            let newNodes =
                HtmlParser.parseFragment html
                |> List.map (fun c -> MutableDom.fromDomNode handles.Factory c)
            let register (child: MutableDom.DomNode) =
                handles.AllocateTree(child)
                Interactive.registerNode child
            match position.Trim().ToLowerInvariant() with
            | "beforeend" ->
                for child in newNodes do
                    MutableDom.appendChild node child
                    register child
            | "afterbegin" ->
                let firstChild = node.children |> List.tryHead
                for child in newNodes do
                    match firstChild with
                    | Some refChild -> MutableDom.insertBefore node child refChild
                    | None -> MutableDom.appendChild node child
                    register child
            | "beforebegin" ->
                match node.parent with
                | Some parent ->
                    for child in newNodes do
                        MutableDom.insertBefore parent child node
                        register child
                | None -> ()
            | "afterend" ->
                match node.parent with
                | Some parent ->
                    let nextSibling = MutableDom.getNextSibling node
                    for child in newNodes do
                        match nextSibling with
                        | Some refChild -> MutableDom.insertBefore parent child refChild
                        | None -> MutableDom.appendChild parent child
                        register child
                | None -> ()
            | _ -> ()
        | None -> ()

    | MsgType.SetAttribute ->
        // Payload: [nodeHandle:i32][keyChain:i32][valueChain:i32]
        let data = readInt32TriplePayload payload
        let nodeHandle = data.First
        let key = takeUtf8Chain data.Second
        let value = takeUtf8Chain data.Third
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.setAttribute node key value
        | None -> ()

    | MsgType.RemoveAttribute ->
        // Payload: [nodeHandle:i32][keyChain:i32]
        let data = readInt32PairPayload payload
        let nodeHandle = data.First
        let key = takeUtf8Chain data.Second
        match handles.TryGetNode(nodeHandle) with
        | Some node -> MutableDom.removeAttribute node key
        | None -> ()

    | MsgType.SetTextContent ->
        // Payload: [nodeHandle:i32][textChain:i32]
        let data = readInt32PairPayload payload
        let nodeHandle = data.First
        let text = takeUtf8Chain data.Second
        match handles.TryGetNode(nodeHandle) with
        | Some node ->
            match node.kind with
            | MutableDom.ElementNode _ ->
                // DOM semantics: Element.textContent replaces children, not the element itself.
                let rec invalidateTree (n: MutableDom.DomNode) =
                    match handles.TryGetHandle(n) with
                    | Some h -> handles.Invalidate(h)
                    | None -> ()
                    for c in n.children do
                        invalidateTree c
                for c in node.children do
                    invalidateTree c
                MutableDom.clearChildren node
                if text <> "" then
                    let t = MutableDom.createText handles.Factory text
                    MutableDom.appendChild node t
                    handles.Allocate(t) |> ignore
            | _ ->
                MutableDom.setText node text
        | None -> ()

    | MsgType.SetStyle ->
        // Payload: [nodeHandle:i32][propertyChain:i32][valueChain:i32]
        let data = readInt32TriplePayload payload
        let nodeHandle = data.First
        let prop = takeUtf8Chain data.Second
        let value = takeUtf8Chain data.Third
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

    | MsgType.AddClass ->
        // Payload: [handle:i32][classNameChain:i32]
        let data = readInt32PairPayload payload
        let handle = data.First
        let className = takeUtf8Chain data.Second
        match handles.TryGetNode(handle) with
        | Some node -> MutableDom.addClass node className
        | None -> ()

    | MsgType.RemoveClass ->
        // Payload: [handle:i32][classNameChain:i32]
        let data = readInt32PairPayload payload
        let handle = data.First
        let className = takeUtf8Chain data.Second
        match handles.TryGetNode(handle) with
        | Some node -> MutableDom.removeClass node className
        | None -> ()

    | MsgType.ToggleClass ->
        // Payload: [handle:i32][classNameChain:i32]
        let data = readInt32PairPayload payload
        let handle = data.First
        let className = takeUtf8Chain data.Second
        match handles.TryGetNode(handle) with
        | Some node -> MutableDom.toggleClass node className |> ignore
        | None -> ()

    | MsgType.CreateComment ->
        // Payload: [parentHandle:i32][text:string]
        let parentHandle = MemoryMarshal.Read<int>(ReadOnlySpan(payload, 0, 4))
        let text, _ = readString payload 4
        let node = MutableDom.createComment handles.Factory text
        let _handle = handles.Allocate(node)
        if parentHandle > 0 then
            match handles.TryGetNode(parentHandle) with
            | Some parent -> MutableDom.appendChild parent node
            | None -> ()

    | MsgType.CreateDocumentFragment ->
        // Payload: (none — just allocates a fragment node)
        let node = MutableDom.createElement handles.Factory "#fragment" []
        handles.Allocate(node) |> ignore

    | MsgType.AttachShadowRoot ->
        // Payload: [hostHandle:i32][shadowRootHandle:i32]
        let data = readInt32PairPayload payload
        match handles.TryGetNode(data.First), handles.TryGetNode(data.Second) with
        | Some host, Some shadowRoot ->
            match host.shadowRoot with
            | Some oldRoot when oldRoot.id <> shadowRoot.id -> oldRoot.parent <- None
            | _ -> ()
            shadowRoot.parent <- Some host
            host.shadowRoot <- Some shadowRoot
            MutableDom.markDirty host
            MutableDom.markDirty shadowRoot
        | _ -> ()

    | _ ->
        // Unknown message type - ignore
        ()

/// Process all pending async mutation messages from JS
let processMessages (region: SharedRegion) (handles: HandleTable) : int =
    let mutable processed = 0
    let mutable keepProcessing = true

    while keepProcessing && hasDataFromJs region do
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
                if msgType = MsgType.BlobRef then
                    if payload.Length >= 16 then
                        let innerMsgType = MemoryMarshal.Read<uint16>(ReadOnlySpan(payload, 0, 2))
                        let inlineLen = int (MemoryMarshal.Read<uint32>(ReadOnlySpan(payload, 4, 4)))
                        let blobOffset = int (MemoryMarshal.Read<uint32>(ReadOnlySpan(payload, 8, 4)))
                        let blobLen = int (MemoryMarshal.Read<uint32>(ReadOnlySpan(payload, 12, 4)))
                        if payload.Length >= 16 + inlineLen then
                            match readBlobFromJs region blobOffset blobLen with
                            | Some blobBytes ->
                                let expanded = Array.zeroCreate<byte> (inlineLen + blobBytes.Length)
                                Array.Copy(payload, 16, expanded, 0, inlineLen)
                                Array.Copy(blobBytes, 0, expanded, inlineLen, blobBytes.Length)
                                processMessage handles innerMsgType expanded
                                processed <- processed + 1
                            | None ->
                                keepProcessing <- false
                        else
                            processed <- processed + 1
                    else
                        processed <- processed + 1
                else
                    processMessage handles msgType payload
                    processed <- processed + 1
            | None ->
                // Header became visible before the full payload was committed.
                // Stop and retry on the next pump instead of spinning.
                keepProcessing <- false
        | None ->
            // Not enough data for a full header yet.
            keepProcessing <- false

    processed

/// Send a mouse event to JS (zero-copy on the common non-wrapping path)
let sendMouseEvent
    (region: SharedRegion)
    (subType: uint16)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (x: float32)
    (y: float32)
    (button: uint16)
    (modifiers: uint16)
    : bool =
    let payloadLen = 26
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.MouseEvent payloadLen
        writeMousePayload (s.Slice(MSG_HEADER_SIZE)) subType eventId targetHandle currentTargetHandle x y button modifiers
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeMousePayload (Span(payload)) subType eventId targetHandle currentTargetHandle x y button modifiers
        writeToJs region (buildEvent EventType.MouseEvent payload)

/// Send a keyboard event to JS (zero-copy on the common non-wrapping path)
let sendKeyboardEvent
    (region: SharedRegion)
    (subType: uint16)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (keyCode: uint16)
    (modifiers: uint16)
    (key: string)
    : bool =
    // Pre-encode key string (small alloc, typically <20 bytes)
    let keyUtf8 = Text.Encoding.UTF8.GetBytes(key)
    let payloadLen = 18 + 2 + keyUtf8.Length  // fixed fields + len prefix + string
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.KeyboardEvent payloadLen
        writeKeyboardPayload (s.Slice(MSG_HEADER_SIZE)) subType eventId targetHandle currentTargetHandle keyCode modifiers keyUtf8
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeKeyboardPayload (Span(payload)) subType eventId targetHandle currentTargetHandle keyCode modifiers keyUtf8
        writeToJs region (buildEvent EventType.KeyboardEvent payload)

/// Send a focus event to JS (zero-copy)
let sendFocusEvent
    (region: SharedRegion)
    (subType: uint16)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    : bool =
    let payloadLen = 14
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.FocusEvent payloadLen
        writeFocusPayload (s.Slice(MSG_HEADER_SIZE)) subType eventId targetHandle currentTargetHandle
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeFocusPayload (Span(payload)) subType eventId targetHandle currentTargetHandle
        writeToJs region (buildEvent EventType.FocusEvent payload)

/// Send an input event to JS (zero-copy)
let sendInputEvent
    (region: SharedRegion)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (data: string)
    : bool =
    let dataUtf8 = Text.Encoding.UTF8.GetBytes(data)
    let payloadLen = 12 + 2 + dataUtf8.Length
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.InputEvent payloadLen
        writeInputPayload (s.Slice(MSG_HEADER_SIZE)) eventId targetHandle currentTargetHandle dataUtf8
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeInputPayload (Span(payload)) eventId targetHandle currentTargetHandle dataUtf8
        writeToJs region (buildEvent EventType.InputEvent payload)

/// Send a wheel event to JS (zero-copy)
let sendWheelEvent
    (region: SharedRegion)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (deltaX: float32)
    (deltaY: float32)
    (deltaZ: float32)
    : bool =
    let payloadLen = 24
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.WheelEvent payloadLen
        writeWheelPayload (s.Slice(MSG_HEADER_SIZE)) eventId targetHandle currentTargetHandle deltaX deltaY deltaZ
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeWheelPayload (Span(payload)) eventId targetHandle currentTargetHandle deltaX deltaY deltaZ
        writeToJs region (buildEvent EventType.WheelEvent payload)

/// Send a resize event to JS (zero-copy)
let sendResizeEvent
    (region: SharedRegion)
    (eventId: int)
    (width: int)
    (height: int)
    : bool =
    let payloadLen = 12
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.ResizeEvent payloadLen
        writeResizePayload (s.Slice(MSG_HEADER_SIZE)) eventId width height
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeResizePayload (Span(payload)) eventId width height
        writeToJs region (buildEvent EventType.ResizeEvent payload)

/// Send a scroll event to JS (zero-copy)
let sendScrollEvent
    (region: SharedRegion)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (scrollX: float32)
    (scrollY: float32)
    : bool =
    let payloadLen = 20
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.ScrollEvent payloadLen
        writeScrollPayload (s.Slice(MSG_HEADER_SIZE)) eventId targetHandle currentTargetHandle scrollX scrollY
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeScrollPayload (Span(payload)) eventId targetHandle currentTargetHandle scrollX scrollY
        writeToJs region (buildEvent EventType.ScrollEvent payload)

/// Send a timer fired event to JS (zero-copy)
let sendTimerFired
    (region: SharedRegion)
    (callbackId: int)
    (timestamp: float)
    : bool =
    let payloadLen = 12
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.TimerFired payloadLen
        writeTimerPayload (s.Slice(MSG_HEADER_SIZE)) callbackId timestamp
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeTimerPayload (Span(payload)) callbackId timestamp
        writeToJs region (buildEvent EventType.TimerFired payload)

/// Send a custom event to JS (zero-copy for common case)
/// Payload: [eventId:i32][targetHandle:i32][currentTargetHandle:i32][flags:u16][eventName:string][detail:string]
let sendCustomEvent
    (region: SharedRegion)
    (eventId: int)
    (targetHandle: int)
    (currentTargetHandle: int)
    (bubbles: bool)
    (cancelable: bool)
    (eventName: string)
    (detail: string)
    : bool =
    let nameUtf8 = Text.Encoding.UTF8.GetBytes(eventName)
    let detailUtf8 = Text.Encoding.UTF8.GetBytes(detail)
    let payloadLen = 14 + 2 + nameUtf8.Length + 2 + detailUtf8.Length
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.CustomEvent payloadLen
        writeCustomEventPayload (s.Slice(MSG_HEADER_SIZE)) eventId targetHandle currentTargetHandle bubbles cancelable nameUtf8 detailUtf8
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeCustomEventPayload (Span(payload)) eventId targetHandle currentTargetHandle bubbles cancelable nameUtf8 detailUtf8
        writeToJs region (buildEvent EventType.CustomEvent payload)

/// Write IDB callback payload (5 bytes) to a span
let inline writeIdbCallbackPayload (p: Span<byte>) requestHandle (callbackType: byte) =
    writeInt32ToSpan p requestHandle
    p.[4] <- callbackType

/// Send an IDB callback event to JS (zero-copy)
/// callbackType: 0=success, 1=error, 2=complete
let sendIdbCallback
    (region: SharedRegion)
    (requestHandle: int)
    (callbackType: byte)
    : bool =
    let payloadLen = 5
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.IdbCallback payloadLen
        writeIdbCallbackPayload (s.Slice(MSG_HEADER_SIZE)) requestHandle callbackType
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeIdbCallbackPayload (Span(payload)) requestHandle callbackType
        writeToJs region (buildEvent EventType.IdbCallback payload)

/// Send a fetch response event to JS.
/// Payload: [requestId:i32][status:i32][jsBodyChainId:i32][contentTypeLen:u16][contentType:utf8][errorLen:u16][error:utf8]
let sendFetchResponse
    (region: SharedRegion)
    (fetchId: int)
    (status: int)
    (jsBodyChainId: int)
    (contentType: string)
    (error: string)
    : bool =
    let contentTypeBytes = Text.Encoding.UTF8.GetBytes(contentType)
    let errorBytes = Text.Encoding.UTF8.GetBytes(error)
    let payloadLen = 16 + contentTypeBytes.Length + errorBytes.Length
    let payload = Array.zeroCreate<byte> payloadLen
    let p = Span(payload)
    writeInt32ToSpan p fetchId
    writeInt32ToSpan (p.Slice(4)) status
    writeInt32ToSpan (p.Slice(8)) jsBodyChainId
    let mutable contentTypeLen = uint16 contentTypeBytes.Length
    MemoryMarshal.Write(p.Slice(12), &contentTypeLen)
    for i = 0 to contentTypeBytes.Length - 1 do
        p.[14 + i] <- contentTypeBytes.[i]
    let errorOffset = 14 + contentTypeBytes.Length
    let mutable errorLen = uint16 errorBytes.Length
    MemoryMarshal.Write(p.Slice(errorOffset), &errorLen)
    for i = 0 to errorBytes.Length - 1 do
        p.[errorOffset + 2 + i] <- errorBytes.[i]
    writeToJs region (buildEvent EventType.FetchResponse payload)

/// Send a WebSocket event to JS.
/// Payload: [wsHandle:i32][subType:i32][opcode:i32][code:i32][bufferChainId:i32]
let sendWsEvent
    (region: SharedRegion)
    (wsHandle: int)
    (subType: byte)
    (opcode: int)
    (code: int)
    (bufferChainId: int)
    : bool =
    let payloadLen = 20
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.WsEvent payloadLen
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE)) wsHandle
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE + 4)) (int subType)
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE + 8)) opcode
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE + 12)) code
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE + 16)) bufferChainId
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        let p = Span(payload)
        writeInt32ToSpan p wsHandle
        writeInt32ToSpan (p.Slice(4)) (int subType)
        writeInt32ToSpan (p.Slice(8)) opcode
        writeInt32ToSpan (p.Slice(12)) code
        writeInt32ToSpan (p.Slice(16)) bufferChainId
        writeToJs region (buildEvent EventType.WsEvent payload)

/// Send a WebRTC event to JS (pcHandle + subType, data accessed via builtins)
let sendRtcEvent
    (region: SharedRegion)
    (pcHandle: int)
    (subType: int)
    : bool =
    let payloadLen = 8  // [pcHandle:i32][subType:i32]
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.RtcEvent payloadLen
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE)) pcHandle
        writeInt32ToSpan (s.Slice(MSG_HEADER_SIZE + 4)) subType
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeInt32ToSpan (Span(payload)) pcHandle
        writeInt32ToSpan (Span(payload).Slice(4)) subType
        writeToJs region (buildEvent EventType.RtcEvent payload)

/// Send a media event to JS (zero-copy on the common non-wrapping path).
let sendMediaEvent
    (region: SharedRegion)
    (targetHandle: int)
    (eventCode: uint16)
    (readyState: int)
    (networkState: int)
    (errorCode: int)
    (message: string)
    : bool =
    let messageUtf8 = Text.Encoding.UTF8.GetBytes(if isNull message then "" else message)
    let payloadLen = 20 + messageUtf8.Length
    let totalLen = MSG_HEADER_SIZE + payloadLen
    if not (canWriteToJs region totalLen) then false
    else
    let struct(wp, contig) = getWritePosition region
    if totalLen <= contig then
        let s = region.Memory.Span.Slice(region.BrowserToJsDataOffset + wp, totalLen)
        writeEventHeader s EventType.MediaEvent payloadLen
        writeMediaEventPayload (s.Slice(MSG_HEADER_SIZE)) targetHandle eventCode readyState networkState errorCode messageUtf8
        advanceWriteHead region totalLen
        true
    else
        let payload = Array.zeroCreate<byte> payloadLen
        writeMediaEventPayload (Span(payload)) targetHandle eventCode readyState networkState errorCode messageUtf8
        writeToJs region (buildEvent EventType.MediaEvent payload)

/// Read next event from Browser→JS ring. Returns (eventType, payload) or None.
let readNextBrowserToJsEvent (region: SharedRegion) : (uint16 * byte[]) option =
    match peekBrowserToJsHeader region with
    | Some (msgType, payloadLen) ->
        let totalLen = MSG_HEADER_SIZE + int payloadLen
        match readBrowserToJs region totalLen with
        | Some msgData ->
            let payload =
                if payloadLen > 0u then
                    let p = Array.zeroCreate<byte> (int payloadLen)
                    Array.Copy(msgData, MSG_HEADER_SIZE, p, 0, int payloadLen)
                    p
                else
                    [||]
            Some (msgType, payload)
        | None -> None
    | None -> None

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

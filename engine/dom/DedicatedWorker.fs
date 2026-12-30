/// Classic dedicated Worker. The document owns the EventTargets and clones; the
/// host owns only a bounded mailbox, script bytes and an isolated JS process.
module Browser.DomBindings.DedicatedWorker

open Browser
open Browser.DomBindings.Types

[<SharedJsObject>]
type private State = {
    mutable Id: int
    Url: string
    mutable NextRoute: int
    mutable Routes: Map<int, MessagePortState>
    mutable InFlight: Map<int, int list>
}

module Port = Browser.DomImpl.MessagePort
let mutable private pending: (unit -> unit) option = None
let mutable private ipcHooks: ((bool -> unit) * (bool -> unit)) option = None
let mutable private lazyInit: (unit -> unit) option = None
let registerLazyInit fn = lazyInit <- Some fn
let private ensureLazyInit () =
    match lazyInit with
    | Some fn ->
        lazyInit <- None
        fn ()
    | None -> ()

let registerIpcCloneScope (setIpcSend: bool -> unit) (setIpcRecv: bool -> unit) =
    ipcHooks <- Some (setIpcSend, setIpcRecv)

let private withIpcSend action =
    ensureLazyInit ()
    match ipcHooks with
    | Some (setSend, _) ->
        setSend true
        try action () finally setSend false
    | None -> action ()

let private withIpcRecv action =
    ensureLazyInit ()
    match ipcHooks with
    | Some (_, setRecv) ->
        setRecv true
        try action () finally setRecv false
    | None -> action ()

let pump () =
    match pending with
    | Some run -> run ()
    | None -> ()

let private fire (worker: State) iface name init =
    let saved = Events.enterHostTask ()
    try
        let event = Events.construct iface name init
        event.Trusted <- true
        if name = "message" then JsInterop.set event.Fields "data" (JsInterop.get init "data")
        match Events.targetOf (JsInterop.ofShared worker) with
        | Some target -> Events.dispatch event target
        | None -> true
    finally Events.leaveHostTask saved

// Retire routes for any nested ports in an unacknowledged packet. The
// original packet, including those endpoints, stays on its owner's queue.
let private unroute (worker: State) id =
    let port = Map.find id worker.Routes
    match Map.tryFind id worker.InFlight with
    | Some children ->
        for child in children do worker.Routes <- Map.remove child worker.Routes
        worker.InFlight <- Map.remove id worker.InFlight
    | None -> ()
    worker.Routes <- Map.remove id worker.Routes
    port.Forward <- None
    port.Disconnect <- None
    port.Enabled <- false
    port.Scheduled <- false
    port

let private report (worker: State) message =
    let init = JsInterop.newObject ()
    JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
    JsInterop.set init "message" (JsInterop.ofString message)
    JsInterop.set init "filename" (JsInterop.ofString worker.Url)
    JsInterop.set init "error" (JsInterop.nullValue ())
    if fire worker "ErrorEvent" "error" init then
        (world ()).ReportToConsole (JsInterop.ofString message) worker.Url

let private resolve (owner: string) (baseUrl: string) (input: string) =
    match WhatwgUrl.parse input (WhatwgUrl.parse baseUrl None) with
    | None -> Binding.throwDomException<string> "SyntaxError" "Invalid worker script URL"
    | Some url ->
        let allowed =
            match url.Scheme with
            | "data" | "blob" -> true
            | "http" | "https" ->
                match WhatwgUrl.parse owner None with
                | Some document -> WhatwgUrl.origin document = WhatwgUrl.origin url && url.Username = "" && url.Password = ""
                | None -> false
            | _ -> false
        if not allowed then Binding.throwDomException<string> "SecurityError" "Worker script must be same-origin"
        else WhatwgUrl.serialize url true

let install (realm: Binding.Realm) (owner: string) (baseUrl: unit -> string)
            (query: (VmWire.Writer -> unit) -> (VmWire.Reader -> unit) -> unit) =
    pending <- None
    let active: State list ref = ref []
    let remove (worker: State) =
        active.Value <- active.Value |> List.filter (fun other -> other.Id <> worker.Id)
        worker.Id <- 0
        let routes = worker.Routes
        worker.Routes <- Map.empty
        worker.InFlight <- Map.empty
        for _, port in Map.toList routes do Port.close port
        if active.Value.IsEmpty then pending <- None
    let send op write read =
        query (fun w -> w.Byte VmWire.DedicatedWorkerQuery; w.Byte op; write w) (fun r ->
            match r.Byte () with
            | 9 -> read r
            | 2 -> Binding.throwDomException<unit> "QuotaExceededError" (VmWire.readString r)
            | _ -> failwith "Invalid worker response")
    // Kind 1 uses the existing worker mailbox and fd staging in both
    // directions. Its header is destination (0 = global), then either a
    // control code or a list of endpoint ids in transfer-list order.
    let post (worker: State) destination (bytes: byte[]) count (commit: unit -> JsValue list) =
        if count > 4096 || bytes.Length + 4 * count > 4 * 1024 * 1024 then
            Binding.throwDomException<unit> "QuotaExceededError" "Worker message too large"
        if worker.Id = 0 then
            for value in commit () do Port.close (Port.receiver value).Value
        else
            let first = worker.NextRoute
            send 2 (fun w ->
                VmWire.writeInt w worker.Id
                VmWire.writeInt w destination
                VmWire.writeInt w count
                for i in 0 .. count - 1 do VmWire.writeInt w (first + i)
                VmWire.writeBytesDirect w bytes) ignore
            let ports = commit ()
            if count > 0 && destination <> 0 then
                worker.InFlight <- Map.add destination [first .. first + count - 1] worker.InFlight
            for value in ports do
                let port = (Port.receiver value).Value
                worker.Routes <- Map.add worker.NextRoute port worker.Routes
                worker.NextRoute <- worker.NextRoute + 1
    let forward worker id packet =
        withIpcSend (fun () ->
            let items = JsInterop.getIndex packet 1
            let n = JsInterop.arrayLength items
            let ports = [ for i in 0 .. n - 1 -> JsInterop.getIndex items i ]
            let bytes = StructuredClone.serializeMessage (JsInterop.getIndex packet 0) ports
            post worker id bytes n (fun () -> ports))
    let control (worker: State) id code =
        send 2 (fun w ->
            VmWire.writeInt w worker.Id
            VmWire.writeInt w id
            VmWire.writeInt w code) ignore
    let importPort (worker: State) id =
        if id > 0 then JsInterop.ofShared (unroute worker id)
        else
            // A worker-created channel. Keep a private endpoint entangled
            // with the one that enters the document (and may move again).
            let bridge = Events.newMessagePort ()
            let local = Events.newMessagePort ()
            bridge.Peer <- Some local
            local.Peer <- Some bridge
            bridge.Forward <- Some (forward worker id)
            bridge.Disconnect <- Some (fun () ->
                if worker.Id <> 0 then
                    unroute worker id |> ignore
                    control worker id -1)
            worker.Routes <- Map.add id bridge worker.Routes
            Port.start bridge
            JsInterop.ofShared local
    let deliver (worker: State) (r: VmWire.Reader) =
        let id = VmWire.readInt r
        let count = VmWire.readInt r
        let route = Map.tryFind id worker.Routes
        match count, route with
        | -1, Some _ -> Port.close (unroute worker id)
        | -2, Some port ->
            port.Forward <- Some (forward worker id)
            Port.start port
        | -3, Some port ->
            worker.InFlight <- Map.remove id worker.InFlight
            Port.acknowledge port
        | -4, Some port ->
            // A worker-local transfer disables the new endpoint. Fence
            // off any old delivery before accepting another start.
            unroute worker id |> ignore
            worker.Routes <- Map.add id port worker.Routes
            control worker id -4
        | -5, _ ->
            let other = VmWire.readInt r
            match route, Map.tryFind other worker.Routes with
            | Some _, Some _ -> Port.linkBridges (unroute worker id) (unroute worker other)
            | Some _, None -> Port.close (unroute worker id)
            | None, Some _ -> Port.close (unroute worker other)
            | _ -> ()
        | n, _ when n < 0 -> ()
        | n, _ when n > 4096 || n > r.Remaining () / 4 -> failwith "Invalid worker ports"
        | _ ->
            let ports = Array.init count (fun _ -> importPort worker (VmWire.readInt r))
            let values = JsInterop.newArray count
            for i in 0 .. count - 1 do JsInterop.setIndex values i ports.[i]
            let data =
                try Some (StructuredClone.readMessage r ports)
                with _ -> None
            match route, data with
            | Some port, Some value -> Port.sendPacket port value values
            | None, Some value when id = 0 ->
                let init = JsInterop.newObject ()
                JsInterop.set init "ports" values
                JsInterop.set init "source" (JsInterop.nullValue ())
                JsInterop.set init "data" value
                fire worker "MessageEvent" "message" init |> ignore
            | _, None -> fire worker "MessageEvent" "messageerror" (JsInterop.newObject ()) |> ignore
            | _ -> ()
    // One queued event is one task. The broker wakes the document for the next
    // one. A call to terminate from a handler discards the rest synchronously.
    let takeEvent () =
        withIpcRecv (fun () ->
            send 4 ignore (fun r ->
                let kind = r.Byte ()
                if kind <> 0 then
                    let id = VmWire.readInt r
                    match active.Value |> List.tryFind (fun worker -> worker.Id = id) with
                    | None -> ()
                    | Some worker ->
                        match kind with
                        | 1 -> deliver worker r
                        | 2 -> report worker (VmWire.readString r)
                        | 3 -> remove worker
                        | 4 -> fire worker "MessageEvent" "messageerror" (JsInterop.newObject ()) |> ignore
                        | _ -> failwith "Invalid worker event"))
    let create this args =
        Binding.requireArguments "Worker" "constructor" 1 args
        let input = Binding.toUSVString (Binding.arg args 0)
        let options = Binding.dictionary "Worker" (Binding.arg args 1)
        let option name fallback =
            let value = Binding.dictionaryValue options name
            if Binding.isUndefined value then fallback else Binding.toDOMString value
        let name = option "name" ""
        let isModule =
            match option "type" "classic" with
            | "classic" -> false
            | "module" -> true
            | _ -> Binding.typeError<bool> "Invalid worker type"
        let url = resolve owner (baseUrl ()) input
        let worker = { Id = 0; Url = url; NextRoute = 1; Routes = Map.empty; InFlight = Map.empty }
        let value = Binding.constructed realm this (JsInterop.ofShared worker)
        // Snapshot Blob bytes here: revocation after construction must not race
        // the asynchronous load. A missing entry fails asynchronously.
        let blob = Browser.DomImpl.URL.resolveBlobUrl url |> Option.bind Files.tryBlob
        if url.Length > 2 * 1024 * 1024 || name.Length > 65536 then
            Binding.throwDomException<unit> "QuotaExceededError" "Worker URL or name too large"
        send 1 (fun w ->
            VmWire.writeString w url
            VmWire.writeString w name
            VmWire.writeBool w isModule
            match blob with
            | Some source ->
                if source.Bytes.Length > 4 * 1024 * 1024 || source.Type.Length > 65536 then
                    Binding.throwDomException<unit> "QuotaExceededError" "Worker script too large"
                VmWire.writeBool w true
                VmWire.writeString w source.Type
                VmWire.writeBytesDirect w source.Bytes
            | None -> VmWire.writeBool w false) (fun r -> worker.Id <- VmWire.readInt r)
        if active.Value.IsEmpty then pending <- Some takeEvent
        active.Value <- worker :: active.Value
        value
    let prototype = Binding.defineInterface realm "Worker" (Some "EventTarget") 1 (Some create)
    let receiver this = Binding.receiverOf "Worker" (fun value -> JsInterop.tryShared<State> value) this
    Binding.operation2 realm prototype "postMessage" 1 (fun this argc message options ->
        let worker = receiver this
        Binding.requireArgumentCount "Worker" "postMessage" 1 argc
        withIpcSend (fun () ->
            let bytes, count, commit = StructuredClone.prepareWorkerMessage message options
            post worker 0 bytes count commit)
        JsInterop.undefined ())
    Binding.operation0 realm prototype "terminate" 0 (fun this _ ->
        let worker = receiver this
        if worker.Id <> 0 then
            send 3 (fun w -> VmWire.writeInt w worker.Id) ignore
            remove worker
        JsInterop.undefined ())
    for name in [ "message"; "messageerror"; "error" ] do
        Binding.attribute realm prototype ("on" + name)
            (fun this -> receiver this |> ignore; Events.getHandler this name)
            (Some (fun this value -> receiver this |> ignore; Events.setHandler this name value))

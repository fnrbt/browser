/// Classic dedicated Worker. The document owns the EventTargets and clones; the
/// host owns only a bounded mailbox, script bytes and an isolated JS process.
module Browser.DomBindings.DedicatedWorker

open Browser
open Browser.DomBindings.Types

[<SharedJsObject>]
type private State = { mutable Id: int; Url: string }
let mutable private pending: (unit -> unit) option = None
let mutable private ipcHooks: ((bool -> unit) * (bool -> unit)) option = None

let registerIpcCloneScope (setIpcSend: bool -> unit) (setIpcRecv: bool -> unit) =
    ipcHooks <- Some (setIpcSend, setIpcRecv)

let private withIpcSend action =
    match ipcHooks with
    | Some (setSend, _) ->
        setSend true
        try action () finally setSend false
    | None -> action ()

let private withIpcRecv action =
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
        match Events.targetOf (JsInterop.ofShared worker) with
        | Some target -> Events.dispatch event target
        | None -> true
    finally Events.leaveHostTask saved

let private deliver (worker: State) (payload: byte[]) =
    let data =
        try Some (StructuredClone.deserialize payload)
        with _ -> None
    let init = JsInterop.newObject ()
    JsInterop.set init "ports" (JsInterop.newArray 0)
    JsInterop.set init "source" (JsInterop.nullValue ())
    match data with
    | Some value ->
        JsInterop.set init "data" value
        fire worker "MessageEvent" "message" init |> ignore
    | None -> fire worker "MessageEvent" "messageerror" init |> ignore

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
        if active.Value.IsEmpty then pending <- None
    let send op write read =
        query (fun w -> w.Byte VmWire.DedicatedWorkerQuery; w.Byte op; write w) (fun r ->
            match r.Byte () with
            | 9 -> read r
            | 2 -> Binding.throwDomException<unit> "QuotaExceededError" (VmWire.readString r)
            | _ -> failwith "Invalid worker response")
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
                        | 1 -> deliver worker (VmWire.readBytes r (r.Remaining ()))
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
        let worker = { Id = 0; Url = url }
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
            let bytes = StructuredClone.serialize message options
            if bytes.Length > 4 * 1024 * 1024 then
                Binding.throwDomException<unit> "QuotaExceededError" "Worker message too large"
            if worker.Id <> 0 then
                send 2 (fun w -> VmWire.writeInt w worker.Id; VmWire.writeBytesDirect w bytes) ignore)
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

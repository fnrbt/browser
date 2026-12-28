/// MessagePort (HTML §9.4.4): an event target entangled with another port. A message posted on
/// one waits in the other's port message queue until that queue is enabled (start(), or
/// setting onmessage), and is then delivered in a task as a MessageEvent.
module Browser.DomImpl.MessagePort

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<MessagePortState> value

/// Queues a task (a timer of 0 ms; timers are not clamped).
let private queueTask (task: unit -> unit) =
    let w = world ()
    let callback = JsInterop.export0 "messagePortTask" 0 (fun _ _ -> task (); JsInterop.undefined ())
    Binding.callWith (JsInterop.get w.Realm.Global "setTimeout") w.Realm.Global [ callback; JsInterop.ofInt 0 ] |> ignore

/// Fires a message event at the port (HTML §9.4.4, the message port post message steps).
let private deliver (port: MessagePortState) (packet: JsValue) =
    let data = JsInterop.getIndex packet 0
    let ports = JsInterop.getIndex packet 1
    let init = JsInterop.newObject ()
    JsInterop.set init "origin" (JsInterop.ofString "")
    JsInterop.set init "lastEventId" (JsInterop.ofString "")
    JsInterop.set init "source" (JsInterop.nullValue ())
    JsInterop.set init "ports" ports
    let e = Events.construct "MessageEvent" "message" init
    // Set the actual payload after WebIDL conversion: explicit undefined in the
    // constructor's init dictionary would otherwise default to null.
    JsInterop.set e.Fields "data" data
    e.Trusted <- true
    Events.dispatchWith e (ObjectTarget (portTarget port)) None |> ignore

/// Two stacks: each packet is consed once and reversed at most once. A
/// transferred port takes both stacks, not the delivery task of the old owner.
let private fill (port: MessagePortState) =
    if port.Pending.IsEmpty && not port.Incoming.IsEmpty then
        port.Pending <- List.rev port.Incoming
        port.Incoming <- []

/// A remote consumer has one credit. Keep the packet until it acknowledges
/// delivery: a transfer back can overtake the in-flight packet.
let rec private schedule (port: MessagePortState) =
    if port.Enabled && not port.Scheduled then
        fill port
        match port.Pending with
        | [] -> ()
        | packet :: _ ->
            port.Scheduled <- true
            match port.Forward with
            | Some send ->
                let mutable sent = false
                try
                    send packet
                    sent <- true
                finally
                    if not sent then port.Scheduled <- false
            | None ->
                queueTask (fun () ->
                    port.Scheduled <- false
                    match port.Pending with
                    | data :: rest when port.Enabled && not port.Closed ->
                        port.Pending <- rest
                        deliver port data
                        schedule port
                    | _ -> ())

let acknowledge (port: MessagePortState) =
    match port.Pending with
    | _ :: rest when port.Scheduled && port.Forward.IsSome ->
        port.Pending <- rest
        port.Scheduled <- false
        schedule port
    | _ -> ()

let sendPacket (self: MessagePortState) (data: JsValue) (ports: JsValue) =
    match self.Peer with
    | Some peer when not self.Closed && not peer.Closed ->
        let packet = JsInterop.newArray 2
        JsInterop.setIndex packet 0 data
        JsInterop.setIndex packet 1 ports
        peer.Incoming <- packet :: peer.Incoming
        schedule peer
    | _ -> ()

/// Both ends of a worker-created channel now live in this document. Return
/// unacknowledged outgoing packets to the opposite inbox before reconnecting.
let linkBridges (a: MessagePortState) (b: MessagePortState) =
    let drain (sender: MessagePortState) (receiver: MessagePortState) =
        let forward packet = sendPacket receiver (JsInterop.getIndex packet 0) (JsInterop.getIndex packet 1)
        List.iter forward sender.Pending
        List.iter forward (List.rev sender.Incoming)
    drain a b
    drain b a
    match a.Peer with
    | Some peer -> peer.Peer <- b.Peer
    | None -> ()
    match b.Peer with
    | Some peer -> peer.Peer <- a.Peer
    | None -> ()

/// Clone synchronously, even on a disentangled port. A getter can close either
/// port, and a cloning error must reach the caller without enqueuing a task.
let postMessage (self: MessagePortState) (args: JsValue) =
    let data, ports = StructuredClone.cloneMessageWithPorts (JsInterop.ofShared self) (Binding.arg args 0) (Binding.arg args 1)
    if self.Peer.IsSome then
        let portArray = JsInterop.newArray ports.Length
        for i in 0 .. ports.Length - 1 do
            JsInterop.setIndex portArray i ports.[i]
        sendPacket self data portArray
    JsInterop.undefined ()

let start (self: MessagePortState) =
    if not self.Enabled then
        self.Enabled <- true
        schedule self

/// close(): the port is disentangled; messages already queued at it are dropped.
let close (self: MessagePortState) =
    self.Closed <- true
    self.Pending <- []
    self.Incoming <- []
    self.Enabled <- false
    self.Forward <- None
    self.Disconnect <- None
    let other = self.Peer
    self.Peer <- None
    match other with
    | Some peer ->
        peer.Peer <- None
        match peer.Disconnect with
        | Some disconnect ->
            peer.Disconnect <- None
            disconnect ()
        | None -> ()
    | None -> ()

let get_onmessage (self: MessagePortState) = Events.getHandler (JsInterop.ofShared self) "message"

/// Setting onmessage enables the port message queue (HTML §9.4.4, as start()).
let set_onmessage (self: MessagePortState) (value: JsValue) =
    Events.setHandler (JsInterop.ofShared self) "message" value
    start self

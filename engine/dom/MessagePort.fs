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

/// One task per message, in order, while the queue is enabled and the port open.
let rec private schedule (port: MessagePortState) =
    if port.Enabled && not port.Scheduled && not port.Pending.IsEmpty then
        port.Scheduled <- true
        queueTask (fun () ->
            port.Scheduled <- false
            match port.Pending with
            | data :: rest when port.Enabled && not port.Closed ->
                port.Pending <- rest
                deliver port data
                schedule port
            | _ -> ())

/// Clone synchronously, even on a disentangled port. A getter can close either
/// port, and a cloning error must reach the caller without enqueuing a task.
let postMessage (self: MessagePortState) (args: JsValue) =
    let data, ports = StructuredClone.cloneMessageWithPorts (Binding.arg args 0) (Binding.arg args 1)
    match self.Peer with
    | Some peer when not self.Closed && not peer.Closed ->
        let portArray = JsInterop.newArray ports.Length
        for i in 0 .. ports.Length - 1 do
            JsInterop.setIndex portArray i ports.[i]
        let packet = JsInterop.newArray 2
        JsInterop.setIndex packet 0 data
        JsInterop.setIndex packet 1 portArray
        peer.Pending <- peer.Pending @ [ packet ]
        schedule peer
    | _ -> ()
    JsInterop.undefined ()

let start (self: MessagePortState) =
    if not self.Enabled then
        self.Enabled <- true
        schedule self

/// close(): the port is disentangled; messages already queued at it are dropped.
let close (self: MessagePortState) =
    self.Closed <- true
    self.Pending <- []
    match self.Peer with
    | Some peer -> peer.Peer <- None
    | None -> ()
    self.Peer <- None

let get_onmessage (self: MessagePortState) = Events.getHandler (JsInterop.ofShared self) "message"

/// Setting onmessage enables the port message queue (HTML §9.4.4, as start()).
let set_onmessage (self: MessagePortState) (value: JsValue) =
    Events.setHandler (JsInterop.ofShared self) "message" value
    start self

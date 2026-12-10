/// MessagePort (HTML §9.4.4): an event target entangled with another port. A message posted on
/// one waits in the other's port message queue until that queue is enabled (start(), or
/// setting onmessage), and is then delivered in a task as a MessageEvent.
/// The message is not cloned: structuredClone is the identity in this engine too.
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
let private deliver (port: MessagePortState) (data: JsValue) =
    let init = JsInterop.newObject ()
    JsInterop.set init "data" data
    JsInterop.set init "origin" (JsInterop.ofString "")
    JsInterop.set init "lastEventId" (JsInterop.ofString "")
    JsInterop.set init "source" (JsInterop.nullValue ())
    JsInterop.set init "ports" (JsInterop.newArray 0)
    let e = Events.construct "MessageEvent" "message" init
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

/// postMessage(message, transfer) / postMessage(message, options): queued at the entangled
/// port; nothing happens when this port is not entangled (closed, or its peer closed).
let postMessage (self: MessagePortState) (args: JsValue) =
    let data = Binding.arg args 0
    match self.Peer with
    | Some peer when not self.Closed && not peer.Closed ->
        peer.Pending <- peer.Pending @ [ data ]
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

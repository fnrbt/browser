/// MessageChannel (HTML §9.4.3): two entangled ports.
module Browser.DomImpl.MessageChannel

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

[<SharedJsObject>]
type ChannelState = { Port1: MessagePortState; Port2: MessagePortState }

let receiver (value: JsValue) = JsInterop.tryShared<ChannelState> value

let construct () : ChannelState =
    let port1 = Events.newMessagePort ()
    let port2 = Events.newMessagePort ()
    port1.Peer <- Some port2
    port2.Peer <- Some port1
    { Port1 = port1; Port2 = port2 }

let get_port1 (self: ChannelState) = JsInterop.ofShared self.Port1
let get_port2 (self: ChannelState) = JsInterop.ofShared self.Port2

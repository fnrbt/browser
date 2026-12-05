/// AbortController (DOM §3.1).
module Browser.DomImpl.AbortController

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

[<SharedJsObject>]
type ControllerState = { Signal: TargetState }

let receiver (value: JsValue) = JsInterop.tryShared<ControllerState> value

let construct () : ControllerState = { Signal = Events.newSignal () }

let get_signal (self: ControllerState) = JsInterop.ofShared self.Signal

let abort (self: ControllerState) (reason: JsValue) = Events.signalAbort self.Signal reason

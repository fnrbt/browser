/// AbortSignal (DOM §3.2): an event target (TargetState) whose abort state Events.fs keeps.
module Browser.DomImpl.AbortSignal

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) =
    match JsInterop.tryShared<TargetState> value with
    | Some state when state.IsSignal -> Some state
    | _ -> None

let static_abort (reason: JsValue) = JsInterop.ofShared (Events.abortedSignal reason)
let static_timeout (milliseconds: int64) = JsInterop.ofShared (Events.timeoutSignal milliseconds)
let static_any (signals: JsValue) = JsInterop.ofShared (Events.anySignal signals)

let get_aborted (self: TargetState) = self.Aborted
let get_reason (self: TargetState) = self.Reason

let throwIfAborted (self: TargetState) =
    if self.Aborted then JsInterop.throwValue<unit> self.Reason

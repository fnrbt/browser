/// Event (DOM §2.2). The generated constructor converts the EventInit dictionary and calls
/// Events.create; dispatch is in Events.fs.
module Browser.DomImpl.Event

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<EventState> value

let get_type (self: EventState) = self.Type
let get_target (self: EventState) = self.Target
let get_srcElement (self: EventState) = self.Target
let get_currentTarget (self: EventState) = self.CurrentTarget
let composedPath (self: EventState) = Events.composedPath self
let get_eventPhase (self: EventState) = self.Phase
let stopPropagation (self: EventState) = self.StopPropagation <- true
let get_cancelBubble (self: EventState) = self.StopPropagation
let set_cancelBubble (self: EventState) (value: bool) = if value then self.StopPropagation <- true
let stopImmediatePropagation (self: EventState) =
    self.StopPropagation <- true
    self.StopImmediate <- true
let get_bubbles (self: EventState) = self.Bubbles
let get_cancelable (self: EventState) = self.Cancelable
let get_returnValue (self: EventState) = not self.Canceled
let set_returnValue (self: EventState) (value: bool) = if not value then Events.cancel self
let preventDefault (self: EventState) = Events.cancel self
let get_defaultPrevented (self: EventState) = self.Canceled
let get_composed (self: EventState) = self.Composed
let get_isTrusted (self: EventState) = self.Trusted
let get_timeStamp (self: EventState) = JsInterop.ofNumber self.TimeStamp
let initEvent (self: EventState) (eventType: string) (bubbles: bool) (cancelable: bool) =
    Events.initialize self eventType bubbles cancelable

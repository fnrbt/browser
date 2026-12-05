/// FocusEvent (UI Events §3.4): its relatedTarget is retargeted by dispatch.
module Browser.DomImpl.FocusEvent

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = Events.eventOf "FocusEvent" value

let get_relatedTarget (self: EventState) = self.RelatedTarget

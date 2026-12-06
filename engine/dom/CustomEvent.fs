/// CustomEvent (DOM §2.4): `detail` is its init dictionary's member (generated).
module Browser.DomImpl.CustomEvent

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = Events.eventOf "CustomEvent" value

let initCustomEvent (self: EventState) (eventType: string) (bubbles: bool) (cancelable: bool) (detail: JsValue) =
    if not self.Dispatching then
        Events.initialize self eventType bubbles cancelable
        JsInterop.set self.Fields "detail" (if Binding.isUndefined detail then JsInterop.nullValue () else detail)

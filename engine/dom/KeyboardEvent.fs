/// KeyboardEvent (UI Events §3.6): its attributes are its init dictionary's members.
module Browser.DomImpl.KeyboardEvent

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = Events.eventOf "KeyboardEvent" value

let getModifierState (self: EventState) (key: string) = Events.modifierState self key

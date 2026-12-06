/// EventTarget (DOM §2.7): nodes, the window, `new EventTarget()` and AbortSignal; the
/// listener lists and dispatch are in Events.fs.
module Browser.DomImpl.EventTarget

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = Events.targetOf value

let construct () = newTargetState (JsInterop.nullValue ()) false

let addEventListener (self: Target) (eventType: string) (callback: JsValue) (options: JsValue) =
    Events.addListener self eventType callback options

let removeEventListener (self: Target) (eventType: string) (callback: JsValue) (options: JsValue) =
    Events.removeListenerCall self eventType callback options

let dispatchEvent (self: Target) (event: JsValue) = Events.dispatchEventCall self event

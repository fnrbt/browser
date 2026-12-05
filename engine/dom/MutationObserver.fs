/// MutationObserver (DOM §4.3.1); Observers.fs queues and delivers the records.
module Browser.DomImpl.MutationObserver

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<MutationObserverState> value

let construct (callback: JsValue) =
    if not (JsInterop.isCallable callback) then
        Binding.typeError<MutationObserverState>
            "Failed to construct 'MutationObserver': parameter 1 is not of type 'MutationCallback'."
    else Observers.create callback

let observe (self: MutationObserverState) (target: DomNode) (options: JsValue) = Observers.observe self target options
let disconnect (self: MutationObserverState) = Observers.disconnect self
let takeRecords (self: MutationObserverState) = Observers.takeRecords self

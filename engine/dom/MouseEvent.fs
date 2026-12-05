/// MouseEvent (UI Events §3.5, CSSOM View §12): the attributes not read from the init
/// dictionary (the retargeted relatedTarget and the coordinates derived from clientX / clientY).
module Browser.DomImpl.MouseEvent

open Browser
open Browser.DomBindings
open Browser.MutableDom
open Browser.DomBindings.Types

let receiver (value: JsValue) = Events.eventOf "MouseEvent" value

let get_relatedTarget (self: EventState) = self.RelatedTarget

let private number (self: EventState) (name: string) = JsInterop.toNumber (JsInterop.get self.Fields name)

let private scroll (name: string) = JsInterop.toNumber (JsInterop.get (world ()).Realm.Global name)

let get_x (self: EventState) = number self "clientX"
let get_y (self: EventState) = number self "clientY"
let get_pageX (self: EventState) = number self "clientX" + scroll "scrollX"
let get_pageY (self: EventState) = number self "clientY" + scroll "scrollY"

/// The position relative to the target's box (its border box: the engine has no padding-edge query).
let private offset (self: EventState) (coordinate: string) (edge: string) =
    let position = number self coordinate
    match JsInterop.tryShared<DomNode> self.Target with
    | Some node when nodeKind node = 1 ->
        let rect = Binding.callMethod self.Target "getBoundingClientRect" []
        position - JsInterop.toNumber (JsInterop.get rect edge)
    | _ -> position

let get_offsetX (self: EventState) = offset self "clientX" "left"
let get_offsetY (self: EventState) = offset self "clientY" "top"

let getModifierState (self: EventState) (key: string) = Events.modifierState self key

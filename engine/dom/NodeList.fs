/// NodeList (DOM §4.2.10.1): a live list (childNodes, getElementsByName) or a static one
/// (querySelectorAll); Collections.fs makes them.
module Browser.DomImpl.NodeList

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind <= Kind.childNodes || state.Kind = Kind.byName -> Some state
    | _ -> None

let get_length (self: CollectionState) = int64 (length self)

let item (self: CollectionState) (index: int64) : DomNode option =
    if index > 2147483647L then None else itemAt self (int index)

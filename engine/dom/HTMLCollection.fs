/// HTMLCollection (DOM §4.2.10.2): children and the getElementsBy* collections.
module Browser.DomImpl.HTMLCollection

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind >= Kind.children && state.Kind <= Kind.byClassName -> Some state
    | _ -> None

let get_length (self: CollectionState) = int64 (length self)

let item (self: CollectionState) (index: int64) : DomNode option =
    if index > 2147483647L then None else itemAt self (int index)

let namedItem (self: CollectionState) (name: string) : DomNode option = Collections.namedItem self name

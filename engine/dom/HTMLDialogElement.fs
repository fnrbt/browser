/// HTMLDialogElement (HTML §4.11.4): show, showModal, close, requestClose, returnValue; the
/// close and cancel events (Events.fs).
module Browser.DomImpl.HTMLDialogElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "dialog"

let get_open (self: DomNode) = (getAttribute self "open").IsSome
let set_open (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "open" "" None
    else
        Attributes.remove ctx self "open"
        (nodeState self).Modal <- false
        removeFromTopLayer self

let get_returnValue (self: DomNode) = (nodeState self).ReturnValue
let set_returnValue (self: DomNode) (value: string) = (nodeState self).ReturnValue <- value

let show (ctx: VmDom.Context) (self: DomNode) =
    let state = nodeState self
    if (getAttribute self "open").IsSome then
        if state.Modal then
            Binding.throwDomException<unit> "InvalidStateError"
                "Failed to execute 'show' on 'HTMLDialogElement': The dialog is already open as a modal dialog, and therefore cannot be opened as a non-modal dialog."
    else Attributes.set ctx self "open" "" None

let showModal (ctx: VmDom.Context) (self: DomNode) =
    let state = nodeState self
    if (getAttribute self "open").IsSome then
        if not state.Modal then
            Binding.throwDomException<unit> "InvalidStateError"
                "Failed to execute 'showModal' on 'HTMLDialogElement': The element already has an 'open' attribute, and therefore cannot be opened modally."
    elif not (isConnected self) then
        Binding.throwDomException<unit> "InvalidStateError"
            "Failed to execute 'showModal' on 'HTMLDialogElement': The element is not in a Document."
    else
        Attributes.set ctx self "open" "" None
        state.Modal <- true
        addToTopLayer self

let close (self: DomNode) (returnValue: string option) = Events.closeDialog self returnValue

let requestClose (self: DomNode) (returnValue: string option) = Events.requestCloseDialog self returnValue

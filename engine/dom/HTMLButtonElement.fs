/// HTMLButtonElement (HTML §4.10.6): its form owner and constraint validation (Forms.fs,
/// Events.fs).
module Browser.DomImpl.HTMLButtonElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "button"

let get_form (self: DomNode) = Forms.formOwnerNode self

let get_formNoValidate (self: DomNode) = (getAttribute self "formnovalidate").IsSome
let set_formNoValidate (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "formnovalidate" "" None else Attributes.remove ctx self "formnovalidate"

let get_willValidate (self: DomNode) = Forms.willValidate self
let get_validity (self: DomNode) = Forms.validityObject self
let get_validationMessage (self: DomNode) = Forms.validationMessage self
let checkValidity (self: DomNode) = Events.checkValidity self
let reportValidity (self: DomNode) = Events.reportValidity self
let setCustomValidity (self: DomNode) (error: string) = Forms.setCustomValidity self error

/// HTMLTextAreaElement (HTML §4.10.11): the raw value (the control's state) and the default
/// value, its child text content; constraint validation (Forms.fs, Events.fs).
module Browser.DomImpl.HTMLTextAreaElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "textarea"

let get_type (_self: DomNode) = "textarea"

/// The API value: the raw value with line breaks normalized to LF.
let get_value (self: DomNode) = (controlValue self).Replace("\r\n", "\n").Replace("\r", "\n")
let set_value (self: DomNode) (value: string) = setControlValue self (value.Replace("\r\n", "\n").Replace("\r", "\n"))

let get_defaultValue (self: DomNode) = defaultControlValue self
let set_defaultValue (ctx: VmDom.Context) (self: DomNode) (value: string) = Tree.stringReplaceAll ctx value self

/// The API value's length in UTF-16 code units.
let get_textLength (self: DomNode) = int64 (get_value self).Length

let get_form (self: DomNode) = Forms.formOwnerNode self

let get_maxLength (self: DomNode) = defaultArg (Forms.nonNegativeAttribute self "maxlength") -1
let set_maxLength (ctx: VmDom.Context) (self: DomNode) (value: int) = Forms.setNonNegativeAttribute ctx self "HTMLTextAreaElement" "maxlength" value
let get_minLength (self: DomNode) = defaultArg (Forms.nonNegativeAttribute self "minlength") -1
let set_minLength (ctx: VmDom.Context) (self: DomNode) (value: int) = Forms.setNonNegativeAttribute ctx self "HTMLTextAreaElement" "minlength" value

let get_willValidate (self: DomNode) = Forms.willValidate self
let get_validity (self: DomNode) = Forms.validityObject self
let get_validationMessage (self: DomNode) = Forms.validationMessage self
let checkValidity (self: DomNode) = Events.checkValidity self
let reportValidity (self: DomNode) = Events.reportValidity self
let setCustomValidity (self: DomNode) (error: string) = Forms.setCustomValidity self error

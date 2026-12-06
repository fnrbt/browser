/// ValidityState (HTML §4.10.20.3): the validity states of a form control (Forms.fs).
module Browser.DomImpl.ValidityState

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) : DomNode option =
    match JsInterop.tryShared<Forms.ValidityStateObject> value with
    | Some v -> Some v.Element
    | None -> None

let get_valueMissing (self: DomNode) = (Forms.validity self).ValueMissing
let get_typeMismatch (self: DomNode) = (Forms.validity self).TypeMismatch
let get_patternMismatch (self: DomNode) = (Forms.validity self).PatternMismatch
let get_tooLong (self: DomNode) = (Forms.validity self).TooLong
let get_tooShort (self: DomNode) = (Forms.validity self).TooShort
let get_rangeUnderflow (self: DomNode) = (Forms.validity self).RangeUnderflow
let get_rangeOverflow (self: DomNode) = (Forms.validity self).RangeOverflow
let get_stepMismatch (self: DomNode) = (Forms.validity self).StepMismatch
let get_badInput (self: DomNode) = (Forms.validity self).BadInput
let get_customError (self: DomNode) = (Forms.validity self).CustomError
let get_valid (self: DomNode) = Forms.isValid (Forms.validity self)

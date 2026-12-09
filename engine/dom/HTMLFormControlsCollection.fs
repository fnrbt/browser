/// HTMLFormControlsCollection (HTML §2.6.2.1): a form's elements. Its members are
/// HTMLCollection's (HTMLCollection.fs); namedItem returns the first match, not a RadioNodeList.
module Browser.DomImpl.HTMLFormControlsCollection

open Browser
open Browser.DomBindings
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind = Kind.formControls -> Some state
    | _ -> None

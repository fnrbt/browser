/// HTMLOptionElement (HTML §4.10.10): selectedness (the option's state) and the default the
/// selected attribute reflects, its value, text and index.
module Browser.DomImpl.HTMLOptionElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "option"

let get_selected (self: DomNode) =
    match Forms.selectOf self with
    | Some select -> List.exists (fun o -> obj.ReferenceEquals(o, self)) (Forms.selectedOptions select)
    | None -> isSelected self

/// Sets the selectedness and the dirtiness; in a single-choice select the other options are
/// no longer selected.
let set_selected (self: DomNode) (value: bool) = Forms.setOptionSelected self value

let get_defaultSelected (self: DomNode) = (getAttribute self "selected").IsSome
let set_defaultSelected (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "selected" "" None else Attributes.remove ctx self "selected"

let get_value (self: DomNode) = Forms.optionValue self
let set_value (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "value" value None

/// The text: the descendant text (not inside script elements) with white space stripped and
/// collapsed.
let get_text (self: DomNode) = Forms.optionText self
let set_text (ctx: VmDom.Context) (self: DomNode) (value: string) = Tree.stringReplaceAll ctx value self

let get_label (self: DomNode) =
    match getAttribute self "label" with
    | Some label -> label
    | None -> Forms.optionText self
let set_label (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "label" value None

/// The index among its select's options, or 0.
let get_index (self: DomNode) =
    match Forms.selectOf self with
    | Some select ->
        match Forms.optionsOf select |> List.tryFindIndex (fun o -> obj.ReferenceEquals(o, self)) with
        | Some i -> i
        | None -> 0
    | None -> 0

let get_form (self: DomNode) =
    match Forms.selectOf self with
    | Some select -> Forms.formOwnerNode select
    | None -> None

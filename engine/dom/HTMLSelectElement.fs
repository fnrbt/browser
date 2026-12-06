/// HTMLSelectElement (HTML §4.10.7): the selected options (their selectedness), selectedIndex
/// and value; constraint validation (Forms.fs, Events.fs).
module Browser.DomImpl.HTMLSelectElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "select"

let get_type (self: DomNode) = if (getAttribute self "multiple").IsSome then "select-multiple" else "select-one"

let get_options (self: DomNode) = Collections.options self
let get_selectedOptions (self: DomNode) = Collections.selectedOptions self

let private optionsCollection (self: DomNode) =
    match Collections.stateOf (Collections.options self) with
    | Some state -> state
    | None -> Binding.typeError<Collections.CollectionState> "Illegal invocation"

let get_length (self: DomNode) = int64 (Forms.optionsOf self).Length
let set_length (self: DomNode) (value: int64) =
    Browser.DomImpl.HTMLOptionsCollection.set_length (optionsCollection self) value

let add (self: DomNode) (element: JsValue) (before: JsValue) =
    Browser.DomImpl.HTMLOptionsCollection.add (optionsCollection self) element before

/// remove(index) (remove() with no argument is ChildNode's: Install.fs).
let removeOption (self: DomNode) (index: int) =
    Browser.DomImpl.HTMLOptionsCollection.remove (optionsCollection self) index

let item (self: DomNode) (index: int64) : DomNode option =
    let options = Forms.optionsOf self
    if index < int64 options.Length then Some (List.item (int index) options) else None

let namedItem (self: DomNode) (name: string) : DomNode option =
    if name = "" then None
    else
        Forms.optionsOf self
        |> List.tryFind (fun o -> getAttribute o "id" = Some name || getAttribute o "name" = Some name)

/// The index of the first selected option, or -1.
let get_selectedIndex (self: DomNode) =
    let options = Forms.optionsOf self
    match Forms.selectedOptions self with
    | first :: _ -> defaultArg (options |> List.tryFindIndex (fun o -> obj.ReferenceEquals(o, first))) -1
    | [] -> -1

/// Every option's selectedness false, then the option at the index (if any) selected; all
/// dirty.
let set_selectedIndex (self: DomNode) (index: int) =
    let options = Forms.optionsOf self
    for o in options do setSelectedness o false true
    if index >= 0 && index < options.Length then Forms.setOptionSelected (List.item index options) true
    else Forms.markNoneSelected self

/// The value of the first selected option, or "".
let get_value (self: DomNode) =
    match Forms.selectedOptions self with
    | first :: _ -> Forms.optionValue first
    | [] -> ""

/// The first option with the value selected and the others not (all dirty).
let set_value (self: DomNode) (value: string) =
    let options = Forms.optionsOf self
    for o in options do setSelectedness o false true
    match options |> List.tryFind (fun o -> Forms.optionValue o = value) with
    | Some chosen -> Forms.setOptionSelected chosen true
    | None -> Forms.markNoneSelected self

let get_form (self: DomNode) = Forms.formOwnerNode self

let get_willValidate (self: DomNode) = Forms.willValidate self
let get_validity (self: DomNode) = Forms.validityObject self
let get_validationMessage (self: DomNode) = Forms.validationMessage self
let checkValidity (self: DomNode) = Events.checkValidity self
let reportValidity (self: DomNode) = Events.reportValidity self
let setCustomValidity (self: DomNode) (error: string) = Forms.setCustomValidity self error

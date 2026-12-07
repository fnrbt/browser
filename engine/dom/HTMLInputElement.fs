/// HTMLInputElement (HTML §4.10.5): the value (by the type's value mode) and checkedness, which
/// are the control's state (MutableDom.ControlState), and the defaults the value and checked
/// attributes reflect; constraint validation (Forms.fs, Events.fs).
module Browser.DomImpl.HTMLInputElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "input"

/// The value mode of the element's type (HTML §4.10.5.4).
let private valueMode (self: DomNode) =
    match Forms.inputType self with
    | "hidden" | "submit" | "image" | "reset" | "button" -> 0 // default
    | "checkbox" | "radio" -> 1 // default/on
    | "file" -> 2 // filename
    | _ -> 3 // value

let get_value (self: DomNode) =
    match valueMode self with
    | 0 -> defaultArg (getAttribute self "value") ""
    | 1 -> defaultArg (getAttribute self "value") "on"
    | 2 ->
        // The first selected file's name, behind a fake path.
        match Forms.selectedFiles self with
        | first :: _ -> "C:\\fakepath\\" + first.Name
        | [] -> ""
    | _ -> controlValue self

let set_value (ctx: VmDom.Context) (self: DomNode) (value: string) =
    match valueMode self with
    | 0 | 1 -> Attributes.set ctx self "value" value None
    | 2 ->
        if value <> "" then
            Binding.throwDomException<unit> "InvalidStateError"
                "Failed to set the 'value' property on 'HTMLInputElement': This input element accepts a filename, which may only be programmatically set to the empty string."
    | _ -> setControlValue self value

/// files (HTML §4.10.5.4): a file input's FileList ([SameObject] until it changes), null for
/// any other type. Setting it to a FileList replaces a file input's selected files; null, or any
/// other type, changes nothing.
let get_files (self: DomNode) : JsValue =
    if Forms.inputType self <> "file" then JsInterop.nullValue ()
    else
        let state = nodeState self
        match state.Files with
        | Some list -> list
        | None ->
            let list = Files.newFileList []
            state.Files <- Some list
            list

let set_files (self: DomNode) (value: JsValue) =
    if Forms.inputType self = "file" && (Files.tryFileList value).IsSome then
        (nodeState self).Files <- Some value
        match Files.tryFileList value with
        | Some list -> setSelectedFileNames self (list.Items |> List.map (fun file -> file.Name))
        | None -> ()
        self.hooks.selectorStateVersion <- self.hooks.selectorStateVersion + 1

let get_defaultValue (self: DomNode) = defaultArg (getAttribute self "value") ""
let set_defaultValue (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "value" value None

let get_checked (self: DomNode) = isChecked self
let set_checked (self: DomNode) (value: bool) = Events.setCheckedness self value

let get_indeterminate (self: DomNode) = isIndeterminate self
let set_indeterminate (self: DomNode) (value: bool) = setIndeterminate self value

let get_defaultChecked (self: DomNode) = (getAttribute self "checked").IsSome
let set_defaultChecked (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "checked" "" None else Attributes.remove ctx self "checked"

let get_form (self: DomNode) = Forms.formOwnerNode self

let get_formNoValidate (self: DomNode) = (getAttribute self "formnovalidate").IsSome
let set_formNoValidate (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "formnovalidate" "" None else Attributes.remove ctx self "formnovalidate"

let get_maxLength (self: DomNode) = defaultArg (Forms.nonNegativeAttribute self "maxlength") -1
let set_maxLength (ctx: VmDom.Context) (self: DomNode) (value: int) = Forms.setNonNegativeAttribute ctx self "HTMLInputElement" "maxlength" value
let get_minLength (self: DomNode) = defaultArg (Forms.nonNegativeAttribute self "minlength") -1
let set_minLength (ctx: VmDom.Context) (self: DomNode) (value: int) = Forms.setNonNegativeAttribute ctx self "HTMLInputElement" "minlength" value

let get_willValidate (self: DomNode) = Forms.willValidate self
let get_validity (self: DomNode) = Forms.validityObject self
let get_validationMessage (self: DomNode) = Forms.validationMessage self
let checkValidity (self: DomNode) = Events.checkValidity self
let reportValidity (self: DomNode) = Events.reportValidity self
let setCustomValidity (self: DomNode) (error: string) = Forms.setCustomValidity self error

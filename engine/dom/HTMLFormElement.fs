/// HTMLFormElement (HTML §4.10.3): submitting and resetting (Events.fs, Forms.fs).
module Browser.DomImpl.HTMLFormElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "form"

/// submit(): submits the form from itself, without the submit event.
let submit (self: DomNode) = Events.submitForm self self true

let requestSubmit (self: DomNode) (submitter: DomNode option) = Events.requestSubmit self submitter

let reset (self: DomNode) = Events.resetForm self

let checkValidity (self: DomNode) = Events.formCheckValidity self
let reportValidity (self: DomNode) = Events.formReportValidity self

let get_noValidate (self: DomNode) = (getAttribute self "novalidate").IsSome
let set_noValidate (ctx: VmDom.Context) (self: DomNode) (value: bool) =
    if value then Attributes.set ctx self "novalidate" "" None else Attributes.remove ctx self "novalidate"

/// elements ([SameObject]): the form's listed controls except image buttons.
let get_elements (self: DomNode) = Collections.formElements self
let get_length (self: DomNode) = int64 (List.length (FormOwner.elementsOf self))

let private reflect (ctx: VmDom.Context) (self: DomNode) (name: string) (value: string) =
    Attributes.set ctx self name value None

let get_name (self: DomNode) = defaultArg (getAttribute self "name") ""
let set_name (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "name" value
let get_target (self: DomNode) = defaultArg (getAttribute self "target") ""
let set_target (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "target" value
let get_acceptCharset (self: DomNode) = defaultArg (getAttribute self "accept-charset") ""
let set_acceptCharset (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "accept-charset" value
let get_rel (self: DomNode) = defaultArg (getAttribute self "rel") ""
let set_rel (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "rel" value

/// action: the action attribute resolved against the document's base URL; the document's URL
/// when it is missing or empty.
let get_action (ctx: VmDom.Context) (self: DomNode) =
    match getAttribute self "action" with
    | Some value when value <> "" -> ctx.ResolveUrl value
    | _ -> ctx.ResolveUrl ""
let set_action (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "action" value

/// method: an enumerated attribute (get, post, dialog), invalid and missing values "get".
let get_method (self: DomNode) =
    match (defaultArg (getAttribute self "method") "").ToLowerInvariant() with
    | "post" -> "post"
    | "dialog" -> "dialog"
    | _ -> "get"
let set_method (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "method" value

/// enctype (and its alias encoding): urlencoded, multipart or text/plain.
let get_enctype (self: DomNode) =
    match (defaultArg (getAttribute self "enctype") "").ToLowerInvariant() with
    | "multipart/form-data" -> "multipart/form-data"
    | "text/plain" -> "text/plain"
    | _ -> "application/x-www-form-urlencoded"
let set_enctype (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "enctype" value
let get_encoding (self: DomNode) = get_enctype self
let set_encoding (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "enctype" value

/// autocomplete: on or off (missing and invalid values "on").
let get_autocomplete (self: DomNode) =
    if (defaultArg (getAttribute self "autocomplete") "").ToLowerInvariant() = "off" then "off" else "on"
let set_autocomplete (ctx: VmDom.Context) (self: DomNode) (value: string) = reflect ctx self "autocomplete" value

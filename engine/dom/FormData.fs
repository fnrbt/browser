/// FormData (XHR §5): an entry list, made empty or from a form (constructing its entry list,
/// with the formdata event: Events.fs). append and set (overloaded) and the iteration methods
/// are defined in Install.fs.
module Browser.DomImpl.FormData

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<Forms.FormDataState> value

/// new FormData(form, submitter): the submitter must be a submit button of the form; a form
/// whose entry list is being constructed (from a formdata listener) is an InvalidStateError.
let construct (form: DomNode option) (submitter: DomNode option) : Forms.FormDataState =
    match form with
    | None -> Forms.newFormDataState []
    | Some f ->
        match submitter with
        | Some s when not (Forms.isSubmitButton s) ->
            Binding.typeError<unit> "Failed to construct 'FormData': The specified element is not a submit button."
        | Some s when not (match Forms.formOwnerNode s with Some o -> obj.ReferenceEquals(o, f) | None -> false) ->
            Binding.throwDomException<unit> "NotFoundError"
                "Failed to construct 'FormData': The specified element is not owned by this form element."
        | _ -> ()
        match Events.constructEntryList f (defaultArg submitter f) with
        | Some state -> state
        | None ->
            Binding.throwDomException<Forms.FormDataState> "InvalidStateError"
                "Failed to construct 'FormData': The form's entry list is being constructed."

let delete (self: Forms.FormDataState) (name: string) =
    self.Entries <- self.Entries |> List.filter (fun e -> e.Key <> name)

let get (self: Forms.FormDataState) (name: string) : JsValue =
    match self.Entries |> List.tryFind (fun e -> e.Key = name) with
    | Some e -> e.Item
    | None -> JsInterop.nullValue ()

let getAll (self: Forms.FormDataState) (name: string) : JsValue =
    let items = self.Entries |> List.filter (fun e -> e.Key = name)
    let array = JsInterop.newArray items.Length
    items |> List.iteri (fun i e -> JsInterop.setIndex array i e.Item)
    array

let has (self: Forms.FormDataState) (name: string) = self.Entries |> List.exists (fun e -> e.Key = name)

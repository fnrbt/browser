/// HTMLOptionsCollection (HTML §2.6.4): a select's options, with add, remove, a length setter,
/// selectedIndex and (Collections.fs) an indexed setter.
module Browser.DomImpl.HTMLOptionsCollection

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind = Kind.options -> Some state
    | _ -> None

let get_length (self: CollectionState) = int64 (length self)

/// Setting the length appends new empty options or removes options from the end.
let set_length (self: CollectionState) (value: int64) =
    let current = int64 (length self)
    if value <= 100000L then
        if value > current then appendNewOptions self (int (value - current))
        else
            let mutable i = int current - 1
            while i >= int value do
                removeOptionAt self i
                i <- i - 1

let private isElementNamed (node: DomNode) (name: string) = isHtmlElement node && localNameOf node = name

/// add(element, before): before an element (which must be a descendant of the select) or the
/// option at an index; at the end when null or no option has the index.
let add (self: CollectionState) (element: JsValue) (before: JsValue) =
    let select = self.Root
    let node =
        match JsInterop.tryShared<DomNode> element with
        | Some n when isElementNamed n "option" || isElementNamed n "optgroup" -> n
        | _ ->
            Binding.typeError<DomNode>
                "Failed to execute 'add' on 'HTMLOptionsCollection': The provided value is not of type '(HTMLOptionElement or HTMLOptGroupElement)'."
    let reference =
        if JsInterop.isNullOrUndefined before then None
        else
            match JsInterop.tryShared<DomNode> before with
            | Some n ->
                let mutable a = n.parent
                let mutable inside = false
                while not inside && a.IsSome do
                    if obj.ReferenceEquals(a.Value, select) then inside <- true
                    a <- a.Value.parent
                if not inside then
                    Binding.throwDomException<unit> "NotFoundError"
                        "Failed to execute 'add' on 'HTMLOptionsCollection': The node before which the new node is to be inserted is not a child of this node."
                Some n
            | None -> itemAt self (Binding.toLong before)
    let mutable a = Some select
    while a.IsSome do
        if obj.ReferenceEquals(a.Value, node) then
            Binding.throwDomException<unit> "HierarchyRequestError"
                "Failed to execute 'add' on 'HTMLOptionsCollection': The new child element contains the parent."
        a <- a.Value.parent
    match reference with
    | Some r when obj.ReferenceEquals(r, node) -> ()
    | Some r ->
        match r.parent with
        | Some parent -> Tree.preInsert (world ()).Ctx "add" node parent (Some r) |> ignore
        | None -> ()
    | None -> Tree.preInsert (world ()).Ctx "add" node select None |> ignore

/// remove(index): removes the option at the index, if any.
let remove (self: CollectionState) (index: int) = removeOptionAt self index

let get_selectedIndex (self: CollectionState) =
    let options = Selects.optionsOf self.Root
    match Selects.selectedOptions self.Root with
    | first :: _ -> defaultArg (options |> List.tryFindIndex (fun o -> obj.ReferenceEquals(o, first))) -1
    | [] -> -1

let set_selectedIndex (self: CollectionState) (index: int) =
    let options = Selects.optionsOf self.Root
    for o in options do setSelectedness o false true
    if index >= 0 && index < options.Length then Selects.setOptionSelected (List.item index options) true
    else Selects.markNoneSelected self.Root

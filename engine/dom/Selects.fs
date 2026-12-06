/// The select element's list of options and their selectedness (HTML §4.10.7, §4.10.10): the
/// selectedness setting algorithm, run when the list of options changes, when an option asks
/// for a reset, and before the selection is read (a select the parser built before the
/// bindings were installed has never run it).
module Browser.DomBindings.Selects

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private isElementNamed (node: DomNode) (name: string) = isHtmlElement node && localNameOf node = name

/// The options of a select, in tree order (children and optgroup children).
let optionsOf (select: DomNode) : DomNode list =
    [ for child in select.children do
        if isElementNamed child "option" then yield child
        elif isElementNamed child "optgroup" then
            for grandchild in child.children do
                if isElementNamed grandchild "option" then yield grandchild ]

/// An option's text: its descendant text (not in script elements), white space stripped and
/// collapsed.
let optionText (option: DomNode) =
    let rec text (node: DomNode) : string =
        match node.kind with
        | TextNode t -> t
        | _ when isElementNamed node "script" -> ""
        | _ -> node.children |> Seq.map text |> String.concat ""
    (text option).Split([| ' '; '\t'; '\n'; '\r'; '\012' |], System.StringSplitOptions.RemoveEmptyEntries)
    |> String.concat " "

/// An option's value: its value attribute, or its text.
let optionValue (option: DomNode) =
    match getAttribute option "value" with
    | Some value -> value
    | None -> optionText option

/// The select an option belongs to: its parent, or its optgroup parent's parent.
let selectOf (option: DomNode) : DomNode option =
    match option.parent with
    | Some p when isElementNamed p "select" -> Some p
    | Some p when isElementNamed p "optgroup" ->
        match p.parent with
        | Some s when isElementNamed s "select" -> Some s
        | _ -> None
    | _ -> None

/// A disabled option: its disabled attribute, or a disabled optgroup parent.
let isOptionDisabled (option: DomNode) =
    (getAttribute option "disabled").IsSome
    || (match option.parent with
        | Some p when isElementNamed p "optgroup" -> (getAttribute p "disabled").IsSome
        | _ -> false)

/// A select whose options script deselected all of them (selectedIndex = -1, a value no option
/// has): it shows none until the selectedness setting algorithm runs again. Kept as the
/// select's own selectedness.
let private noneChosen (select: DomNode) =
    match select.control with
    | Some c -> c.DirtySelected && c.Selected
    | None -> false

let markNoneSelected (select: DomNode) = setSelectedness select true true

let private clearNoneChosen (select: DomNode) =
    if noneChosen select then setSelectedness select false true

let private isMultiple (select: DomNode) = (getAttribute select "multiple").IsSome

/// The display size of a select: its size attribute, or 4 for a multiple select, 1 otherwise.
let displaySize (select: DomNode) =
    match getAttribute select "size" with
    | Some v ->
        match System.Int32.TryParse (v.Trim()) with
        | true, n when n > 0 -> n
        | _ -> if isMultiple select then 4 else 1
    | None -> if isMultiple select then 4 else 1

/// The selectedness setting algorithm over `options` (a single-choice select only): with none
/// selected and a display size of 1, the first option that is not disabled is selected; with
/// several, only the last of them stays selected.
let private settle (select: DomNode) (options: DomNode list) =
    if not (isMultiple select) then
        let selected = options |> List.filter isSelected
        match selected with
        | [] ->
            if displaySize select = 1 && not (noneChosen select) then
                match options |> List.tryFind (fun o -> not (isOptionDisabled o)) with
                | Some o -> setSelectedness o true false
                | None -> ()
        | [ _ ] -> ()
        | _ ->
            match List.tryLast selected with
            | Some last ->
                for o in selected do
                    if not (obj.ReferenceEquals(o, last)) then setSelectedness o false false
            | None -> ()

/// Runs the selectedness setting algorithm.
let ensureSelectedness (select: DomNode) = settle select (optionsOf select)

/// The selected options of a select (after the selectedness setting algorithm).
let selectedOptions (select: DomNode) : DomNode list =
    let options = optionsOf select
    settle select options
    options |> List.filter isSelected

/// Sets an option's selectedness and dirtiness (option.selected, the user's choice);
/// selecting one in a single-choice select deselects the others; then the option asks for a
/// reset.
let setOptionSelected (option: DomNode) (value: bool) =
    setSelectedness option value true
    match selectOf option with
    | Some select ->
        clearNoneChosen select
        if value && not (isMultiple select) then
            for other in optionsOf select do
                if not (obj.ReferenceEquals(other, option)) then setSelectedness other false false
        ensureSelectedness select
    | None -> ()

/// An option's selected attribute changed (its selectedness followed it when not dirty): an
/// option that became selected deselects the others of a single-choice select; then it asks
/// for a reset.
let selectedAttributeChanged (option: DomNode) =
    match selectOf option with
    | Some select ->
        if isSelected option && not (isMultiple select) then
            for other in optionsOf select do
                if not (obj.ReferenceEquals(other, option)) then setSelectedness other false false
        ensureSelectedness select
    | None -> ()

/// The options a node is or contains as the select's list sees them (itself, or an optgroup's
/// option children).
let private optionsIn (node: DomNode) : DomNode list =
    if isElementNamed node "option" then [ node ]
    elif isElementNamed node "optgroup" then node.children |> List.filter (fun c -> isElementNamed c "option")
    else []

/// The select whose list of options a change of `parent`'s children affects.
let private affectedSelect (parent: DomNode) : DomNode option =
    if isElementNamed parent "select" then Some parent
    elif isElementNamed parent "optgroup" then
        match parent.parent with
        | Some s when isElementNamed s "select" -> Some s
        | _ -> None
    else None

/// Nodes were inserted into or removed from `parent`: when that changes a select's list of
/// options, the selection the list had before is settled, an inserted option that is selected
/// deselects the others (single choice), and the selectedness setting algorithm runs.
let childrenChanged (parent: DomNode) (added: DomNode list) (removed: DomNode list) =
    match affectedSelect parent with
    | Some select ->
        let addedOptions = added |> List.collect optionsIn
        let removedOptions = removed |> List.collect optionsIn
        if not addedOptions.IsEmpty || not removedOptions.IsEmpty then
            let options = optionsOf select
            if not (isMultiple select) then
                let isAdded (o: DomNode) = addedOptions |> List.exists (fun a -> obj.ReferenceEquals(a, o))
                settle select (options |> List.filter (fun o -> not (isAdded o)))
                clearNoneChosen select
                match addedOptions |> List.filter isSelected |> List.tryLast with
                | Some chosen ->
                    for o in options do
                        if not (obj.ReferenceEquals(o, chosen)) then setSelectedness o false false
                | None -> ()
            else clearNoneChosen select
            settle select options
    | None -> ()

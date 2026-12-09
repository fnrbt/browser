/// Form owners and listed elements (HTML §4.10.2, §4.10.17.3): shared by the collections
/// (a form's elements) and the forms module (submission, reset).
module Browser.DomBindings.FormOwner

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private isElementNamed (node: DomNode) (name: string) = isHtmlElement node && localNameOf node = name

let private formAssociated =
    [ "button"; "fieldset"; "input"; "object"; "output"; "select"; "textarea"; "img" ]

let private listed = [ "button"; "fieldset"; "input"; "object"; "output"; "select"; "textarea" ]

let rootOf (node: DomNode) =
    let mutable current = node
    while (treeParent current).IsSome do current <- (treeParent current).Value
    current

/// The descendants of a node in tree order (not into shadow trees).
let descendants (node: DomNode) : DomNode list =
    let found = ResizeArray<DomNode>()
    let rec walk (n: DomNode) =
        for child in n.children do
            found.Add child
            walk child
    walk node
    List.ofSeq found

/// The form owner of a form-associated element: the form its form attribute names (in its
/// tree), or its nearest form ancestor.
let formOwnerNode (element: DomNode) : DomNode option =
    if isHtmlElement element && List.contains (localNameOf element) formAssociated then
        match getAttribute element "form" with
        | Some id ->
            if id = "" then None
            else
                descendants (rootOf element)
                |> List.tryFind (fun n -> getAttribute n "id" = Some id)
                |> Option.filter (fun n -> isElementNamed n "form")
        | None ->
            let mutable current = element.parent
            let mutable form = None
            while form.IsNone && current.IsSome do
                let c = current.Value
                if isElementNamed c "form" then form <- Some c
                current <- c.parent
            form
    else None

/// The form's controls (listed form-associated elements whose form owner it is), in tree order.
let controlsOf (form: DomNode) : DomNode list =
    descendants (rootOf form)
    |> List.filter (fun n ->
        isHtmlElement n && List.contains (localNameOf n) listed
        && (match formOwnerNode n with Some f -> obj.ReferenceEquals(f, form) | None -> false))

/// The form's elements (HTML §4.10.3): its controls except image buttons.
let elementsOf (form: DomNode) : DomNode list =
    controlsOf form
    |> List.filter (fun n ->
        not (isElementNamed n "input" && (defaultArg (getAttribute n "type") "").ToLowerInvariant() = "image"))

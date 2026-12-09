/// HTMLSlotElement (HTML §4.12.4): its name and assigned nodes. Assignment is by name only
/// (Events.fs "find a slot"); there is no manual assignment.
module Browser.DomImpl.HTMLSlotElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "slot"

let get_name (self: DomNode) = defaultArg (getAttribute self "name") ""
let set_name (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "name" value None

/// The slot's assigned nodes (DOM §4.2.2.3 "find slottables"): the children of its shadow
/// root's host whose slot it is.
let private treeRoot (node: DomNode) =
    let mutable root = node
    while (treeParent root).IsSome do root <- (treeParent root).Value
    root

let private assigned (slot: DomNode) : DomNode list =
    let root = treeRoot slot
    if not (isShadowRoot root) then []
    else
        match root.parent with
        | Some host ->
            [ for child in host.children do
                match Events.slotOf child with
                | Some s when obj.ReferenceEquals(s, slot) -> yield child
                | _ -> () ]
        | None -> []

/// "Find flattened slottables": a slot among the assigned nodes (or, with none, among the
/// slot's own children as its fallback) is replaced by its own flattened slottables.
let rec private flattened (slot: DomNode) : DomNode list =
    let nodes =
        match assigned slot with
        | [] -> [ for c in slot.children do if nodeKind c = 1 || nodeKind c = 3 then yield c ]
        | some -> some
    nodes |> List.collect (fun n -> if is n && isShadowRoot (treeRoot n) then flattened n else [ n ])

let private flattenOption (options: JsValue) =
    not (JsInterop.isNullOrUndefined options) && JsInterop.valueKind options >= 6
    && JsInterop.toBoolean (JsInterop.get options "flatten")

let private toArray (nodes: DomNode list) =
    let array = JsInterop.newArray nodes.Length
    nodes |> List.iteri (fun i n -> JsInterop.setIndex array i (JsInterop.ofShared n))
    array

let assignedNodes (self: DomNode) (options: JsValue) : JsValue =
    toArray (if flattenOption options then flattened self else assigned self)

let assignedElements (self: DomNode) (options: JsValue) : JsValue =
    toArray ((if flattenOption options then flattened self else assigned self) |> List.filter (fun n -> nodeKind n = 1))

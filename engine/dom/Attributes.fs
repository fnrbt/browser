/// An element's attribute list (DOM §4.9.2) over the tree's attribute map: the order the
/// attributes were added in and the namespace of those set through a namespaced method, kept
/// in the node's binding state. Every change goes through the tree's primitives, whose hook
/// queues the mutation record and the attributeChangedCallback reaction ("handle attribute
/// changes").
module Browser.DomBindings.Attributes

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private attributeMap (element: DomNode) =
    match element.kind with
    | ElementNode (_, attrs, _, _) -> attrs
    | _ -> Map.empty

/// Qualified names in the attribute list's order.
let names (element: DomNode) : string list =
    let attrs = attributeMap element
    match tryNodeState element with
    | Some state when not state.AttributeOrder.IsEmpty ->
        let added = state.AttributeOrder |> List.filter (fun n -> Map.containsKey n attrs) |> List.rev
        let original = attrs |> Map.toList |> List.map fst |> List.filter (fun n -> not (List.contains n added))
        original @ added
    | _ -> attrs |> Map.toList |> List.map fst

let value (element: DomNode) (qualified: string) : string option = getAttribute element qualified

/// The namespace, prefix and local name of an attribute.
let identity (element: DomNode) (qualified: string) : AttributeName =
    let known =
        match tryNodeState element with
        | Some state -> state.AttributeNames |> List.tryFind (fun a -> a.Qualified = qualified)
        | None -> None
    match known with
    | Some a -> a
    | None -> { Qualified = qualified; Namespace = None; Prefix = None; Local = qualified }

/// Every attribute: qualified name, value, namespace.
let entries (element: DomNode) : (string * string * string option) list =
    let attrs = attributeMap element
    names element |> List.map (fun n -> n, Map.find n attrs, (identity element n).Namespace)

/// "Get an attribute by namespace and local name": its qualified name.
let findNS (element: DomNode) (ns: string option) (local: string) : string option =
    names element |> List.tryFind (fun n ->
        let a = identity element n
        a.Namespace = ns && a.Local = local)

// ---- Attr objects ------------------------------------------------------------------------------

/// An Attr (DOM §4.9.2). One of an element's attributes while `Element` is set; a detached one
/// (document.createAttribute, or removed from its element) keeps its own value.
[<SharedJsObject>]
type AttrState = {
    Name: AttributeName
    mutable Element: DomNode option
    mutable Value: string
    Document: DomNode
}

let newAttr (name: AttributeName) (element: DomNode option) (value: string) (document: DomNode) : AttrState =
    let attr = { Name = name; Element = element; Value = value; Document = document }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared attr) (prototypeNamed "Attr")
    attr

/// The Attr object of an element's attribute ([SameObject] while it is the element's).
let attrNode (element: DomNode) (qualified: string) : JsValue =
    let state = nodeState element
    match state.AttrObjects |> List.tryFind (fun (n, _) -> n = qualified) with
    | Some (_, attr) -> attr
    | None ->
        let attr = JsInterop.ofShared (newAttr (identity element qualified) (Some element) "" (documentOf element))
        state.AttrObjects <- (qualified, attr) :: state.AttrObjects
        attr

/// The value of an Attr.
let attrValue (attr: AttrState) =
    match attr.Element with
    | Some element -> value element attr.Name.Qualified |> Option.defaultValue attr.Value
    | None -> attr.Value

/// "Change an attribute" / "append an attribute": sets the value; a new attribute goes to the
/// end of the list. `name` gives a namespaced attribute's identity.
let set (ctx: VmDom.Context) (element: DomNode) (qualified: string) (newValue: string) (name: AttributeName option) =
    let isNew = (getAttribute element qualified).IsNone
    if isNew || name.IsSome then
        let state = nodeState element
        if isNew then state.AttributeOrder <- qualified :: (state.AttributeOrder |> List.filter (fun n -> n <> qualified))
        match name with
        | Some a when a.Namespace.IsSome ->
            state.AttributeNames <- a :: (state.AttributeNames |> List.filter (fun x -> x.Qualified <> qualified))
        | _ -> ()
    setAttribute element qualified newValue
    VmDom.notifyScriptMutation ctx element

/// "Remove an attribute".
let remove (ctx: VmDom.Context) (element: DomNode) (qualified: string) =
    match getAttribute element qualified with
    | None -> ()
    | Some old ->
        match tryNodeState element with
        | Some state ->
            for n, attr in state.AttrObjects do
                if n = qualified then
                    match JsInterop.tryShared<AttrState> attr with
                    | Some a ->
                        a.Value <- old
                        a.Element <- None
                    | None -> ()
            state.AttributeOrder <- state.AttributeOrder |> List.filter (fun n -> n <> qualified)
            state.AttrObjects <- state.AttrObjects |> List.filter (fun (n, _) -> n <> qualified)
        | None -> ()
        removeAttribute element qualified
        match tryNodeState element with
        | Some state -> state.AttributeNames <- state.AttributeNames |> List.filter (fun a -> a.Qualified <> qualified)
        | None -> ()
        VmDom.notifyScriptMutation ctx element

let toAttr (value: JsValue) =
    match JsInterop.tryShared<AttrState> value with
    | Some attr -> attr
    | None -> Binding.typeError<AttrState> "parameter 1 is not of type 'Attr'."

/// "Set an attribute" from an Attr: the Attr it replaced, or null.
let setNode (ctx: VmDom.Context) (self: DomNode) (attr: JsValue) : JsValue =
    let a = toAttr attr
    match a.Element with
    | Some other when not (obj.ReferenceEquals(other, self)) ->
        Binding.throwDomException<JsValue> "InUseAttributeError" "The attribute is in use by another element."
    | Some _ -> attr
    | None ->
        let existing =
            match a.Name.Namespace with
            | Some _ -> findNS self a.Name.Namespace a.Name.Local
            | None -> if (value self a.Name.Qualified).IsSome then Some a.Name.Qualified else None
        let old =
            match existing with
            | Some q -> attrNode self q
            | None -> JsInterop.nullValue ()
        match existing with
        | Some q when q <> a.Name.Qualified -> remove ctx self q
        | _ -> ()
        // The replaced Attr keeps the value it had.
        match JsInterop.tryShared<AttrState> old with
        | Some o -> o.Value <- attrValue o; o.Element <- None
        | None -> ()
        let state = nodeState self
        state.AttrObjects <- (a.Name.Qualified, attr) :: (state.AttrObjects |> List.filter (fun (n, _) -> n <> a.Name.Qualified))
        set ctx self a.Name.Qualified a.Value (if a.Name.Namespace.IsSome then Some a.Name else None)
        a.Element <- Some self
        old


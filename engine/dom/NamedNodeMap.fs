/// NamedNodeMap (DOM §4.9.1): an element's attribute list as Attr objects.
module Browser.DomImpl.NamedNodeMap

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind = Kind.attributes -> Some state
    | _ -> None

let get_length (self: CollectionState) = int64 (length self)

let item (self: CollectionState) (index: int64) : JsValue =
    let names = Attributes.names self.Root
    if index < int64 names.Length then Attributes.attrNode self.Root (List.item (int index) names)
    else JsInterop.nullValue ()

let private key (element: DomNode) (qualifiedName: string) =
    if isHtmlElementInHtmlDocument element then qualifiedName.ToLowerInvariant() else qualifiedName

let getNamedItem (self: CollectionState) (qualifiedName: string) : JsValue =
    let name = key self.Root qualifiedName
    if (Attributes.value self.Root name).IsSome then Attributes.attrNode self.Root name else JsInterop.nullValue ()

let getNamedItemNS (self: CollectionState) (ns: string option) (localName: string) : JsValue =
    match Attributes.findNS self.Root (match ns with Some "" -> None | other -> other) localName with
    | Some qualified -> Attributes.attrNode self.Root qualified
    | None -> JsInterop.nullValue ()

let setNamedItem (ctx: VmDom.Context) (self: CollectionState) (attr: JsValue) : JsValue =
    Attributes.setNode ctx self.Root attr

let setNamedItemNS (ctx: VmDom.Context) (self: CollectionState) (attr: JsValue) : JsValue =
    Attributes.setNode ctx self.Root attr

let private notFound<'T> () : 'T =
    Binding.throwDomException<'T> "NotFoundError" "Failed to execute 'removeNamedItem' on 'NamedNodeMap': No item with the name was found."

let removeNamedItem (ctx: VmDom.Context) (self: CollectionState) (qualifiedName: string) : JsValue =
    let name = key self.Root qualifiedName
    if (Attributes.value self.Root name).IsNone then notFound<JsValue> ()
    else
        let attr = Attributes.attrNode self.Root name
        Attributes.remove ctx self.Root name
        attr

let removeNamedItemNS (ctx: VmDom.Context) (self: CollectionState) (ns: string option) (localName: string) : JsValue =
    match Attributes.findNS self.Root (match ns with Some "" -> None | other -> other) localName with
    | Some qualified ->
        let attr = Attributes.attrNode self.Root qualified
        Attributes.remove ctx self.Root qualified
        attr
    | None -> notFound<JsValue> ()

/// Attr (DOM §4.9.2). Attributes.fs makes them; the Node members an Attr answers are on its
/// prototype (Install.fs), since an Attr is not a node of the tree here.
module Browser.DomImpl.Attr

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Attributes

let receiver (value: JsValue) = JsInterop.tryShared<AttrState> value

let get_namespaceURI (self: AttrState) = self.Name.Namespace
let get_prefix (self: AttrState) = self.Name.Prefix
let get_localName (self: AttrState) = self.Name.Local
let get_name (self: AttrState) = self.Name.Qualified
let get_value (self: AttrState) = attrValue self

let set_value (ctx: VmDom.Context) (self: AttrState) (value: string) =
    match self.Element with
    | Some element -> Attributes.set ctx element self.Name.Qualified value None
    | None -> self.Value <- value

let get_ownerElement (self: AttrState) = self.Element
let get_specified (_self: AttrState) = true

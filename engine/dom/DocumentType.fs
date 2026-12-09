/// DocumentType (DOM §4.6): the declaration node, not an HTML element.
module Browser.DomImpl.DocumentType

open Browser.MutableDom

let is (node: DomNode) = nodeKind node = 10

let private field name node = getAttribute node name |> Option.defaultValue ""

let get_name (self: DomNode) = field "name" self
let get_publicId (self: DomNode) = field "publicId" self
let get_systemId (self: DomNode) = field "systemId" self

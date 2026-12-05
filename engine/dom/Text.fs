/// Text (DOM §4.11).
module Browser.DomImpl.Text

open Browser
open Browser.MutableDom
open Browser.DomBindings

let is (node: DomNode) = match node.kind with TextNode _ -> true | _ -> false

let construct (ctx: VmDom.Context) (data: string) =
    VmDom.withOwner ctx ctx.Document (fun () -> createText ctx.Factory data)

let splitText (ctx: VmDom.Context) (self: DomNode) (offset: int64) =
    let data = CharacterData.get_data self
    if offset > int64 data.Length then
        Binding.throwDomException<unit> "IndexSizeError" "The offset is larger than the Text node's length."
    let o = int offset
    let created = VmDom.withOwner ctx (Binding.ownerOf self) (fun () -> createText ctx.Factory (data.Substring o))
    match Types.treeParent self with
    | Some parent -> Tree.insert ctx created parent self.nextSibling false
    | None -> ()
    CharacterData.set_data ctx self (data.Substring(0, o))
    created

/// The data of the contiguous Text nodes around this one, in order.
let get_wholeText (self: DomNode) =
    let mutable first = self
    while first.previousSibling.IsSome && is first.previousSibling.Value do first <- first.previousSibling.Value
    let mutable text = ""
    let mutable current = Some first
    while current.IsSome && is current.Value do
        text <- text + CharacterData.get_data current.Value
        current <- current.Value.nextSibling
    text

/// assignedSlot (DOM §4.2.9, Slottable): the slot it is assigned to, unless in a closed tree.
let get_assignedSlot (self: DomNode) = Events.slotOf self

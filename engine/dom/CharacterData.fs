/// CharacterData (DOM §4.10).
module Browser.DomImpl.CharacterData

open Browser
open Browser.MutableDom
open Browser.DomBindings

let is (node: DomNode) = match node.kind with TextNode _ | CommentNode _ -> true | _ -> false

let get_data (self: DomNode) =
    match self.kind with
    | TextNode data | CommentNode data -> data
    | _ -> ""

let set_data (ctx: VmDom.Context) (self: DomNode) (value: string) =
    setCharacterData self value
    VmDom.notifyScriptMutation ctx self

let get_length (self: DomNode) = int64 (get_data self).Length

/// "Replace data": count clamped to the end; offset past the end is an IndexSizeError.
let private replace (ctx: VmDom.Context) (self: DomNode) (offset: int64) (count: int64) (data: string) =
    let current = get_data self
    let length = int64 current.Length
    if offset > length then Binding.throwDomException<unit> "IndexSizeError" "The offset is larger than the data's length."
    let count = if offset + count > length then length - offset else count
    let o = int offset
    set_data ctx self (current.Substring(0, o) + data + current.Substring(o + int count))

let substringData (self: DomNode) (offset: int64) (count: int64) =
    let current = get_data self
    let length = int64 current.Length
    if offset > length then Binding.throwDomException<string> "IndexSizeError" "The offset is larger than the data's length."
    else
        let count = if offset + count > length then length - offset else count
        current.Substring(int offset, int count)

let appendData (ctx: VmDom.Context) (self: DomNode) (data: string) =
    replace ctx self (get_length self) 0L data

let insertData (ctx: VmDom.Context) (self: DomNode) (offset: int64) (data: string) =
    replace ctx self offset 0L data

let deleteData (ctx: VmDom.Context) (self: DomNode) (offset: int64) (count: int64) =
    replace ctx self offset count ""

let replaceData (ctx: VmDom.Context) (self: DomNode) (offset: int64) (count: int64) (data: string) =
    replace ctx self offset count data

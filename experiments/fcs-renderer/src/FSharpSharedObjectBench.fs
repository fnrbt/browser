module Browser.FSharpSharedObjectBench

open Browser

type Kind =
    | Text of string
    | Element of string * int

[<SharedJsObject>]
type Shared = {
    mutable kind: Kind
    mutable number: int64
    mutable flag: bool
    mutable link: Shared option
}

// The harness compares this with the same function on .NET. In particular, savedKind and
// copy.kind must not change when the original record is subsequently mutated.
let sharedObjectBench (iterations: int) : int64 =
    let mutable score = 0L
    for i in 0 .. iterations - 1 do
        let node = { kind = Element("old", i); number = 0x123456789ABCDEFL; flag = true; link = None }
        let savedKind = node.kind
        let copy = { node with flag = false }
        node.kind <- Text "new"
        node.number <- -0x123456789ABCDEFL
        node.link <- Some copy
        if savedKind = Element("old", i) then score <- score + 1L
        if copy.kind = savedKind && not copy.flag then score <- score + 2L
        if node.number = -0x123456789ABCDEFL then score <- score + 4L
        if node.flag && node.link = Some copy then score <- score + 8L
        let equalCopy = { copy with flag = false }
        if copy = equalCopy && compare copy equalCopy = 0 && hash copy = hash equalCopy then
            score <- score + 16L
    score

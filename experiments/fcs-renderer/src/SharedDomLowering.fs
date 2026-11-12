module DocumentWorldLayout

type NodeKind =
    | ElementNode of tagName: string
    | TextNode of text: string

[<Browser.SharedJsObject>]
type DomNode = {
    mutable kind: NodeKind
    mutable width: int64
    mutable height: int64
}

let render () =
    let node = { kind = ElementNode "div"; width = 640L; height = 360L }
    node.width <- node.width + 1L
    match node.kind with
    | ElementNode _ ->
        if node.width = 641L && node.height = 360L then 1L else 0L
    | TextNode _ ->
        0L

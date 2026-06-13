module DocumentWorldLayout

module Native =
    let store64 (_addr: int64) (_value: int64) : int64 =
        failwith "offline compiler intrinsic"

let displayBase = 0x560000000000L
let displayBytes = 65536L

type NodeKind =
    | ElementNode of tagName: string
    | TextNode of text: string

type DomNode = {
    mutable kind: NodeKind
    mutable parent: DomNode
    mutable firstChild: DomNode
    mutable nextSibling: DomNode
    mutable text: string
    mutable x: int64
    mutable y: int64
    mutable width: int64
    mutable height: int64
    mutable dirty: int64
}

let writeSlot index slot value =
    Native.store64 (displayBase + index * 64L + slot * 8L) value

let emitRect index x y w h r g b =
    writeSlot index 0L 1L
    writeSlot index 1L x
    writeSlot index 2L y
    writeSlot index 3L w
    writeSlot index 4L h
    writeSlot index 5L r
    writeSlot index 6L g
    writeSlot index 7L b

let layout body =
    match body.kind with
    | ElementNode _ ->
        let child = body.firstChild
        let label = child.text
        child.x <- 24L
        child.y <- 24L
        child.width <- 96L
        child.height <- 32L
        child.dirty <- 0L
        body.x <- 0L
        body.y <- 0L
        body.width <- 320L
        body.height <- 120L
        body.dirty <- 0L
        emitRect 0L body.x body.y body.width body.height 241L 245L 249L
        emitRect 1L child.x child.y child.width child.height 63L 131L 248L
        if child.text = label then 2L else 0L
    | TextNode _ ->
        0L

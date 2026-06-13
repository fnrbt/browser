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
    mutable lastChild: DomNode
    mutable nextSibling: DomNode
    mutable text: string
    mutable x: int64
    mutable y: int64
    mutable width: int64
    mutable height: int64
    mutable dirty: int64
    mutable pendingInput: int64
    mutable pendingFetch: int64
    mutable inputDispatchCount: int64
    mutable fetchDispatchCount: int64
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

let rec layoutChildren node index y =
    if node = null then
        index
    else
        match node.kind with
        | ElementNode _ ->
            node.x <- 24L
            node.y <- y
            node.width <- if index = 0L then 96L else 88L
            node.height <- if index = 0L then 32L else 28L
            node.dirty <- 0L
            if index = 0L then
                emitRect (index + 1L) node.x node.y node.width node.height 63L 131L 248L
            else
                emitRect (index + 1L) node.x node.y node.width node.height 16L 185L 129L
            layoutChildren node.nextSibling (index + 1L) (y + 44L)
        | TextNode _ ->
            node.x <- 32L
            node.y <- y
            node.width <- 72L
            node.height <- 20L
            node.dirty <- 0L
            emitRect (index + 1L) node.x node.y node.width node.height 234L 179L 8L
            layoutChildren node.nextSibling (index + 1L) (y + 32L)

let layout body =
    match body.kind with
    | ElementNode _ ->
        body.x <- 0L
        body.y <- 0L
        body.width <- 320L
        body.height <- 204L
        body.dirty <- 0L
        emitRect 0L body.x body.y body.width body.height 241L 245L 249L
        let count = layoutChildren body.firstChild 0L 24L
        count + 1L
    | TextNode _ ->
        0L

let drainHooks body =
    if body.pendingInput <> 0L then
        body.pendingInput <- 0L
        body.inputDispatchCount <- body.inputDispatchCount + 1L
    if body.pendingFetch <> 0L then
        body.pendingFetch <- 0L
        body.fetchDispatchCount <- body.fetchDispatchCount + 1L
    0L

let documentTick body =
    let drained = drainHooks body
    if body.dirty = drained then
        0L
    else
        layout body

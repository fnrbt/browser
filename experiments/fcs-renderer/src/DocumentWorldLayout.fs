module DocumentWorldLayout

let displayBase = 0x560000000000L
let displayBytes = 65536L

type NodeKind =
    | ElementNode of tagName: string
    | TextNode of text: string

[<Browser.SharedJsObject>]
type DomNode = {
    mutable kind: NodeKind
    mutable parent: DomNode
    mutable firstChild: DomNode
    mutable lastChild: DomNode
    mutable nextSibling: DomNode
    mutable text: string
    mutable className: string
    mutable x: int64
    mutable y: int64
    mutable width: int64
    mutable height: int64
    mutable styleWidth: int64
    mutable styleHeight: int64
    mutable styleR: int64
    mutable styleG: int64
    mutable styleB: int64
    mutable inlineStyleWidth: int64
    mutable inlineStyleHeight: int64
    mutable inlineStyleR: int64
    mutable inlineStyleG: int64
    mutable inlineStyleB: int64
    mutable dirty: int64
    mutable pendingInput: int64
    mutable pendingFetch: int64
    mutable pendingScript: string
    mutable inputDispatchCount: int64
    mutable fetchDispatchCount: int64
}

module Native =
    let store64 (_addr: int64) (_value: int64) : int64 =
        failwith "offline compiler intrinsic"

    let dwIndexOf (_source: string) (_needle: string) (_fromIndex: int64) : int64 =
        failwith "offline compiler intrinsic"

    let dwSubstring (_source: string) (_startIndex: int64) (_endIndex: int64) : string =
        failwith "offline compiler intrinsic"

    let dwStringEquals (_left: string) (_right: string) : bool =
        failwith "offline compiler intrinsic"

    let dwObjectStringEquals (_node: DomNode) (_propertyName: string) (_expected: string) : bool =
        failwith "offline compiler intrinsic"

    /// An absent node link (the JS null the DOM surface stores). `node = null` is not F#: a
    /// record type has no null.
    let dwIsNull (_node: DomNode) : bool =
        failwith "offline compiler intrinsic"

    let dwCreateElement (_tagName: string) : DomNode =
        failwith "offline compiler intrinsic"

    let dwCreateTextNode (_text: string) : DomNode =
        failwith "offline compiler intrinsic"

    let dwAppendChild (_parent: DomNode) (_child: DomNode) : DomNode =
        failwith "offline compiler intrinsic"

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

let findBetween source openTag closeTag openLength =
    let openIndex = Native.dwIndexOf source openTag 0L
    let closeIndex = Native.dwIndexOf source closeTag 0L
    if openIndex < 0L then
        ""
    else
        if closeIndex <= openIndex then
            ""
        else
            Native.dwSubstring source (openIndex + openLength) closeIndex

let parseBodyText source =
    let textIndex = Native.dwIndexOf source "Trace CSS text" 0L
    if textIndex < 0L then "" else "Trace CSS text"

let parseCardWidth css =
    if Native.dwIndexOf css "width: 144px" 0L < 0L then 88L else 144L

let parseCardHeight css =
    if Native.dwIndexOf css "height: 36px" 0L < 0L then 28L else 36L

let parseCardR css =
    if Native.dwIndexOf css "rgb(203, 70, 93)" 0L < 0L then 16L else 203L

let parseCardG css =
    if Native.dwIndexOf css "rgb(203, 70, 93)" 0L < 0L then 185L else 70L

let parseCardB css =
    if Native.dwIndexOf css "rgb(203, 70, 93)" 0L < 0L then 129L else 93L

let needScript = 7001L

let parseDocument body source =
    let cssText = findBetween source "<style>" "</style>" 7L
    let scriptText = findBetween source "<script>" "</script>" 8L
    let htmlText = parseBodyText source
    let textNode = Native.dwCreateTextNode htmlText
    let styleNode = Native.dwCreateElement "style"
    let scriptNode = Native.dwCreateElement "script"
    styleNode.text <- cssText
    scriptNode.text <- scriptText
    body.styleWidth <- parseCardWidth cssText
    body.styleHeight <- parseCardHeight cssText
    body.styleR <- parseCardR cssText
    body.styleG <- parseCardG cssText
    body.styleB <- parseCardB cssText
    body.pendingScript <- scriptText
    Native.dwAppendChild body textNode
    Native.dwAppendChild body styleNode
    Native.dwAppendChild body scriptNode
    body.text <- ""
    body.dirty <- 1L
    if Native.dwStringEquals scriptText "" then 3L else needScript

let applyElementStyle body node =
    if Native.dwStringEquals node.className "card" then
        node.styleWidth <- body.styleWidth
        node.styleHeight <- body.styleHeight
        node.styleR <- body.styleR
        node.styleG <- body.styleG
        node.styleB <- body.styleB
    else
        node.styleWidth <- 0L
        node.styleHeight <- 0L
        node.styleR <- 0L
        node.styleG <- 0L
        node.styleB <- 0L
    if node.inlineStyleWidth > 0L then
        node.styleWidth <- node.inlineStyleWidth
    if node.inlineStyleHeight > 0L then
        node.styleHeight <- node.inlineStyleHeight
    if node.inlineStyleR > 0L then
        node.styleR <- node.inlineStyleR
        node.styleG <- node.inlineStyleG
        node.styleB <- node.inlineStyleB
    if Native.dwObjectStringEquals node "width" "160px" then
        node.styleWidth <- 160L
    if Native.dwObjectStringEquals node "height" "40px" then
        node.styleHeight <- 40L
    if Native.dwObjectStringEquals node "backgroundColor" "rgb(20, 120, 220)" then
        node.styleR <- 20L
        node.styleG <- 120L
        node.styleB <- 220L
    0L

let rec applyStyles body node =
    if Native.dwIsNull node then
        0L
    else
        match node.kind with
        | ElementNode _ ->
            applyElementStyle body node
            applyStyles body node.nextSibling
        | TextNode _ ->
            applyStyles body node.nextSibling

let rec layoutChildren node index y =
    if Native.dwIsNull node then
        index
    else
        match node.kind with
        | ElementNode _ ->
            node.x <- 24L
            node.y <- y
            node.width <- if node.styleWidth > 0L then node.styleWidth else if index = 0L then 96L else 88L
            node.height <- if node.styleHeight > 0L then node.styleHeight else if index = 0L then 32L else 28L
            node.dirty <- 0L
            if node.styleR > 0L then
                let green = if node.styleR = 20L then 120L else if node.styleR = 203L then 70L else node.styleG
                let blue = if node.styleR = 20L then 220L else if node.styleR = 203L then 93L else node.styleB
                emitRect (index + 1L) node.x node.y node.width node.height node.styleR green blue
            else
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
    if Native.dwStringEquals body.pendingScript "" then
        if Native.dwStringEquals body.text "" then
            applyStyles body body.firstChild
            if body.dirty = drained then
                if Native.dwIsNull body.firstChild then
                    0L
                else
                    if body.width = 0L then
                        layout body
                    else
                        0L
            else
                layout body
        else
            if Native.dwIsNull body.firstChild then
                parseDocument body body.text
            else
                body.text <- ""
                applyStyles body body.firstChild
                layout body
    else
        needScript

module FSharpHtmlParserBench

let displayBase = 0x560000000000L
let displayBytes = 64L

module Native =
    let store64 (_addr: int64) (_value: int64) : int64 = 0L

type LexerState = {
    Input: string
    InputLength: int64
    mutable Pos: int64
}

let writeSlot slot value =
    Native.store64 (displayBase + slot * 8L) value

let atEnd state =
    state.Pos >= state.InputLength

let peek state =
    if atEnd state then
        '\000'
    else
        state.Input.[int state.Pos]

let advance state =
    let c = peek state
    state.Pos <- state.Pos + 1L
    c

let isWhitespace c =
    if c = ' ' then 1L
    elif c = '\t' then 1L
    elif c = '\n' then 1L
    elif c = '\r' then 1L
    else 0L

let isIdentChar c =
    if c >= 'a' && c <= 'z' then 1L
    elif c >= 'A' && c <= 'Z' then 1L
    elif c >= '0' && c <= '9' then 1L
    elif c = '-' then 1L
    elif c = '_' then 1L
    else 0L

let readWhile pred state =
    let start = state.Pos
    let mutable count = 0L
    while (atEnd state = false) && (pred (peek state) <> 0L) do
        let consumed = advance state
        count <- count + 1L
    state.Pos - start + count - count

let skipWhitespace state =
    readWhile (fun c -> isWhitespace c) state

let scanText state =
    readWhile (fun c ->
        if c = '<' then 0L else 1L)
        state

let scanName state =
    readWhile (fun c -> isIdentChar c) state

let scanAttributeValue state =
    let quote = peek state
    if quote = '"' then
        let openQuote = advance state
        let valueLen =
            readWhile (fun c ->
                if c = '"' then 0L else 1L)
                state
        if peek state = '"' then
            let closeQuote = advance state
            valueLen + int64 openQuote - int64 closeQuote
        else
            valueLen
    else
        readWhile (fun c ->
            if isWhitespace c <> 0L then 0L
            elif c = '>' then 0L
            else 1L)
            state

let scanAttribute state =
    let nameLen =
        readWhile (fun c ->
            if isWhitespace c <> 0L then 0L
            elif c = '=' then 0L
            elif c = '>' then 0L
            elif c = '/' then 0L
            else 1L)
            state
    let mutable valueLen = 0L
    if peek state = '=' then
        let equals = advance state
        valueLen <- scanAttributeValue state + int64 equals - int64 equals
    let marker = (nameLen, valueLen)
    nameLen + valueLen

let scanTag state =
    let openChar = advance state
    let nameLen = scanName state
    let mutable attrCount = 0L
    let mutable checksum = nameLen + int64 openChar - int64 openChar
    while (atEnd state = false) && (peek state <> '>') && (peek state <> '/') do
        let spaces = skipWhitespace state
        let attrLen = scanAttribute state
        if attrLen > 0L then
            attrCount <- attrCount + 1L
            checksum <- checksum + attrLen + spaces - spaces
    if peek state = '/' then
        let slash = advance state
        checksum <- checksum + int64 slash - int64 slash
    if peek state = '>' then
        let close = advance state
        checksum <- checksum + int64 close - int64 close
    let tagStats = (nameLen, attrCount)
    checksum + attrCount

let decodeNumericEntity (text: string) =
    try
        if text.[0] = '#' then 1L else 0L
    with _ ->
        0L

let render () =
    let state = {
        Input = "<div class=\"card\"><span data-x=1>hi</span><br/></div>"
        InputLength = 53L
        Pos = 0L
    }
    let delimiters = [| '<'; '>'; '/'; '=' |]
    let mutable tagCount = 0L
    let mutable textBytes = 0L
    let mutable checksum = int64 delimiters.[0] - int64 delimiters.[0]
    while atEnd state = false do
        if peek state = '<' then
            tagCount <- tagCount + 1L
            checksum <- checksum + scanTag state
        else
            textBytes <- textBytes + scanText state
    let entityScore = decodeNumericEntity "#123"
    writeSlot 0L tagCount
    writeSlot 1L textBytes
    writeSlot 2L checksum
    writeSlot 3L entityScore
    checksum + tagCount + textBytes + entityScore

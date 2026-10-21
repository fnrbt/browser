module FSharpHtmlParserRuntimeBench

type LexerState = {
    Input: string
    InputLength: int64
    mutable Pos: int64
}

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
        advance state |> ignore
        count <- count + 1L
    state.Pos - start + count - count

let skipWhitespace state =
    readWhile (fun c -> isWhitespace c) state

let scanName state =
    readWhile (fun c -> isIdentChar c) state

let scanText state =
    readWhile (fun c ->
        if c = '<' then 0L else 1L)
        state

let scanAttributeValue state =
    let quote = peek state
    if quote = '"' then
        advance state |> ignore
        let valueLen =
            readWhile (fun c ->
                if c = '"' then 0L else 1L)
                state
        if peek state = '"' then
            advance state |> ignore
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
        advance state |> ignore
        valueLen <- scanAttributeValue state
    nameLen + valueLen

let scanTag state =
    advance state |> ignore
    let nameLen = scanName state
    let mutable attrCount = 0L
    let mutable checksum = nameLen
    while (atEnd state = false) && (peek state <> '>') && (peek state <> '/') do
        skipWhitespace state |> ignore
        let attrLen = scanAttribute state
        if attrLen > 0L then
            attrCount <- attrCount + 1L
            checksum <- checksum + attrLen
    if peek state = '/' then
        advance state |> ignore
    if peek state = '>' then
        advance state |> ignore
    checksum + attrCount

let scanDocument input inputLength repeats =
    let mutable total = 0L
    let mutable iter = 0L
    while iter < repeats do
        let state = {
            Input = input
            InputLength = inputLength
            Pos = 0L
        }
        let mutable tagCount = 0L
        let mutable textBytes = 0L
        let mutable checksum = 0L
        while atEnd state = false do
            if peek state = '<' then
                tagCount <- tagCount + 1L
                checksum <- checksum + scanTag state
            else
                textBytes <- textBytes + scanText state
        total <- total + checksum + tagCount + textBytes
        iter <- iter + 1L
    total

let render () =
    scanDocument "<div class=\"card\"><span data-x=1>hi</span><br/></div>" 53L 64L

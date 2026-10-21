module FSharpCssParserRuntimeBench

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

let skipWhitespace state =
    let mutable count = 0L
    while (atEnd state = false) && (isWhitespace (peek state) <> 0L) do
        advance state |> ignore
        count <- count + 1L
    count

let scanUntil3 stopA stopB stopC state =
    let start = state.Pos
    while (atEnd state = false) && (peek state <> stopA) && (peek state <> stopB) && (peek state <> stopC) do
        advance state |> ignore
    state.Pos - start

let consumeIf ch state =
    if peek state = ch then
        advance state |> ignore
        1L
    else
        0L

let scanDeclarationBlock state =
    let mutable checksum = 0L
    let mutable declarations = 0L
    consumeIf '{' state |> ignore
    while (atEnd state = false) && (peek state <> '}') do
        skipWhitespace state |> ignore
        let propertyLen = scanUntil3 ':' ';' '}' state
        if peek state = ':' then
            advance state |> ignore
            let valueLen = scanUntil3 ';' '}' '\000' state
            declarations <- declarations + 1L
            checksum <- checksum + propertyLen + valueLen
        if peek state = ';' then
            advance state |> ignore
        skipWhitespace state |> ignore
    consumeIf '}' state |> ignore
    checksum + declarations

let scanStylesheet input inputLength repeats =
    let mutable total = 0L
    let mutable iter = 0L
    while iter < repeats do
        let state = {
            Input = input
            InputLength = inputLength
            Pos = 0L
        }
        let mutable rules = 0L
        let mutable checksum = 0L
        while atEnd state = false do
            skipWhitespace state |> ignore
            let selectorLen = scanUntil3 '{' ';' '}' state
            if peek state = '{' then
                rules <- rules + 1L
                checksum <- checksum + selectorLen + scanDeclarationBlock state
            elif peek state = ';' then
                advance state |> ignore
            elif peek state = '}' then
                advance state |> ignore
            else
                advance state |> ignore
        total <- total + checksum + rules
        iter <- iter + 1L
    total

let render () =
    scanStylesheet ".card { width: 10px; height: 20px; color: rgb(1, 2, 3); }" 61L 64L

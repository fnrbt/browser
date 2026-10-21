module FSharpRuntimeSmoke

type Box = {
    Value: int64
    Text: string
    mutable Pos: int64
}

type Box32 = {
    mutable Pos32: int
}

type LexState = {
    Input: string
    mutable Pos: int
}

type SmokeToken =
    | SmokeText of string
    | SmokeEmpty

let constValue () =
    42L

let loopValue () =
    let mutable i = 0L
    let mutable acc = 0L
    while i < 10L do
        acc <- acc + i
        i <- i + 1L
    acc

let recordValue () =
    let box = {
        Value = 11L
        Text = "abc"
        Pos = 0L
    }
    box.Value + box.Pos

let mutableRecordUpdateValue () =
    let box = {
        Value = 0L
        Text = "abc"
        Pos = 0L
    }
    let mutable i = 0
    while i < 4 do
        box.Pos <- box.Pos + 1L
        i <- i + 1
    box.Pos

let mutableRecordInt32UpdateValue () =
    let box = { Pos32 = 0 }
    let mutable i = 0
    while i < 4 do
        box.Pos32 <- box.Pos32 + 1
        i <- i + 1
    int64 box.Pos32

let whitespaceScanValue () =
    let input = "   x"
    let length = input.Length
    let mutable p = 0
    while p < length && (input.[p] = ' ' || input.[p] = '\t' || input.[p] = '\n' || input.[p] = '\r') do
        p <- p + 1
    int64 p

let private smokeIsWhitespace c =
    c = ' ' || c = '\t' || c = '\n' || c = '\r'

let whitespaceFunctionScanValue () =
    let input = "   x"
    let length = input.Length
    let mutable p = 0
    while p < length && smokeIsWhitespace input.[p] do
        p <- p + 1
    int64 p

let readQuotedSmoke (state: LexState) quote =
    let input = state.Input
    let length = input.Length
    let mutable pos = state.Pos + 1
    let sb = System.Text.StringBuilder()
    while pos < length && input.[pos] <> quote && input.[pos] <> '\n' && input.[pos] <> '\r' do
        sb.Append(input.[pos]) |> ignore
        pos <- pos + 1
    if pos < length && input.[pos] = quote then
        pos <- pos + 1
    state.Pos <- pos
    sb.ToString()

let readQuotedValue () =
    let state = { Input = "\"3\"]"; Pos = 0 }
    let text = readQuotedSmoke state '"'
    int64 (state.Pos + text.Length)

let private readAndAdvanceSmoke (state: LexState) =
    state.Pos <- state.Pos + 1
    state.Input

let unionPayloadEffectValue () =
    let state = { Input = "x"; Pos = 0 }
    let token = SmokeText (readAndAdvanceSmoke state)
    match token with
    | SmokeText text -> int64 (state.Pos + text.Length)
    | SmokeEmpty -> -100L

let stringIndexValue () =
    let box = {
        Value = 0L
        Text = "<x>"
        Pos = 0L
    }
    let c = box.Text.[int box.Pos]
    if c = '<' then 7L else 3L

let listIndexValue () =
    let values = [10L; 20L; 30L]
    values.[0] + values.[1] + values.[2]

let arrayToListIndexValue () =
    let values = [|3L; 5L; 7L|] |> Array.toList
    values.[1] + values.[2]

let render () =
    constValue ()
    + loopValue ()
    + recordValue ()
    + mutableRecordUpdateValue ()
    + mutableRecordInt32UpdateValue ()
    + whitespaceScanValue ()
    + whitespaceFunctionScanValue ()
    + readQuotedValue ()
    + unionPayloadEffectValue ()
    + stringIndexValue ()
    + listIndexValue ()
    + arrayToListIndexValue ()

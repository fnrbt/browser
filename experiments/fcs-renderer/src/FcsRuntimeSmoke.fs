module FcsRuntimeSmoke

type Box = {
    Value: int64
    Text: string
    mutable Pos: int64
}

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

let stringIndexValue () =
    let box = {
        Value = 0L
        Text = "<x>"
        Pos = 0L
    }
    let c = box.Text.[box.Pos]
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
    + stringIndexValue ()
    + listIndexValue ()
    + arrayToListIndexValue ()

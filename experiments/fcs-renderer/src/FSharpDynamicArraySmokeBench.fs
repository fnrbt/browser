module Browser.FSharpDynamicArraySmokeBench

open Browser.ParserCombinators

type SmokeToken =
    | SmokeText of string
    | SmokeEnd

let dynamicStringArraySmokeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let values = ResizeArray<string>()
        values.Add(input)
        values.Add("x")
        let arr = values |> Seq.toArray
        checksum <- checksum + arr.Length + arr.[0].Length + arr.[1].Length
        i <- i + 1
    checksum

let dynamicUnionArraySmokeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let values = ResizeArray<SmokeToken>()
        values.Add(SmokeText input)
        values.Add(SmokeEnd)
        let arr = values |> Seq.toArray
        checksum <-
            checksum
            + arr.Length
            + match arr.[0] with
              | SmokeText text -> text.Length
              | SmokeEnd -> 7
        i <- i + 1
    checksum

let dynamicParserStateArraySmokeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let values = ResizeArray<SmokeToken>()
        values.Add(SmokeText input)
        values.Add(SmokeEnd)
        let state = values |> Seq.toArray |> createArray
        match peek state with
        | Some (SmokeText text) -> checksum <- checksum + text.Length
        | Some SmokeEnd -> checksum <- checksum + 7
        | None -> checksum <- checksum + 11
        match advance state with
        | Some (SmokeText text) -> checksum <- checksum + text.Length + state.Pos
        | Some SmokeEnd -> checksum <- checksum + 7 + state.Pos
        | None -> checksum <- checksum + 11 + state.Pos
        checksum <- checksum + state.Tokens.Length
        i <- i + 1
    checksum

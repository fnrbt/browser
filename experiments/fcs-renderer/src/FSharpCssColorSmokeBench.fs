module Browser.FSharpCssColorSmokeBench

open Browser.CssParser

let parseHexColorValueBench (_input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        match parseColorValue "#abc" with
        | Some (r, g, b, a) ->
            checksum <- checksum + int r + int g + int b + int a
        | None ->
            checksum <- checksum - 1
        i <- i + 1
    checksum

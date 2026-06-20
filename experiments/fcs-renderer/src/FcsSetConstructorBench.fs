module Browser.FcsSetConstructorBench

open System

let private voidTags =
    set ["area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"; "link"; "meta"; "param"; "source"; "track"; "wbr"]

let private scoreTag tag =
    if Set.contains tag voidTags then
        int64 tag.Length * 17L + 101L
    else
        int64 tag.Length * 19L - 37L

let setConstructorBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let tag =
            if i % 5 = 0 then "img"
            elif i % 5 = 1 then "div"
            elif i % 5 = 2 then "wbr"
            elif i % 5 = 3 then "main"
            else "source"
        checksum <- checksum + scoreTag tag
        i <- i + 1
    checksum

let private envFlag name =
    match Environment.GetEnvironmentVariable(name) with
    | "1"
    | "true"
    | "True"
    | "TRUE" -> true
    | _ -> false

let environmentDefaultBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        if envFlag "JS_FCS_ENV_DEFAULT_REGRESSION_MUST_BE_UNSET" then
            let sw = Diagnostics.Stopwatch.StartNew()
            checksum <- checksum + 1000000L + sw.ElapsedMilliseconds + Diagnostics.Stopwatch.GetTimestamp()
        else
            checksum <- checksum + int64 (i % 7) + 13L
        i <- i + 1
    checksum

let optionIsNoneBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let value = if i % 3 = 0 then None else Some i
        if value.IsNone then
            checksum <- checksum + 17L
        else
            checksum <- checksum + int64 value.Value * 3L
        if Option.isNone value then
            checksum <- checksum + 19L
        else
            checksum <- checksum + 23L
        i <- i + 1
    checksum

type private ProbeDisplay =
    | ProbeBlock
    | ProbeInlineBlock
    | ProbeInlineFlex

type private ProbeStyle =
    { Display: ProbeDisplay
      Width: int option }

module private QualifiedProbe =
    type ProbeDisplay =
        | ProbeBlock
        | ProbeInlineBlock
        | ProbeInlineFlex

    type ProbeStyle =
        { Display: ProbeDisplay
          Width: int option }

    let defaults =
        { Display = ProbeBlock
          Width = None }

    let resolved i : ProbeStyle * int =
        let display =
            if i % 5 = 0 then ProbeInlineBlock
            elif i % 5 = 1 then ProbeInlineFlex
            else ProbeBlock
        ({ Display = display
           Width = if i % 3 = 0 then None else Some (i + 11) }, i)

let optionIsNoneBooleanChainBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let display =
            if i % 5 = 0 then ProbeInlineBlock
            elif i % 5 = 1 then ProbeInlineFlex
            else ProbeBlock
        let style =
            { Display = display
              Width = if i % 3 = 0 then None else Some (i + 7) }
        let widthScore =
            match style.Width with
            | Some w -> int64 (w % 17)
            | None -> 29L
        if (style.Display = ProbeInlineBlock || style.Display = ProbeInlineFlex) && style.Width.IsNone then
            checksum <- checksum + 101L + widthScore
        else
            checksum <- checksum + int64 (i % 11) + widthScore
        i <- i + 1
    checksum

let optionIsNoneQualifiedTupleBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let (style, seed) =
            if i % 7 = 0 then
                (QualifiedProbe.defaults, i)
            else
                QualifiedProbe.resolved i
        let widthScore =
            match style.Width with
            | Some w -> int64 (w % 19)
            | None -> 31L
        if (style.Display = QualifiedProbe.ProbeInlineBlock || style.Display = QualifiedProbe.ProbeInlineFlex) && style.Width.IsNone then
            checksum <- checksum + 107L + widthScore + int64 seed
        else
            checksum <- checksum + int64 (i % 13) + widthScore + int64 (seed % 5)
        i <- i + 1
    checksum

let charUpperLowerBench (iterations: int) =
    let sample = "aB-cZ9_yQ"
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let c = sample.[i % sample.Length]
        if Char.IsUpper c then
            checksum <- checksum + int64 (int c) * 3L + 11L
        elif Char.IsLower c then
            checksum <- checksum + int64 (int c) * 5L + 17L
        else
            checksum <- checksum + int64 (int c) * 7L + 23L
        i <- i + 1
    checksum

let stringJoinBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text =
            if i % 3 = 0 then "alpha  beta\tgamma"
            elif i % 3 = 1 then " one\n two \r three "
            else "solo"
        let words = text.Split([|' '; '\t'; '\n'; '\r'|], StringSplitOptions.RemoveEmptyEntries)
        let joined = String.Join(" ", words)
        checksum <- checksum + int64 joined.Length * 17L
        if joined.Length > 0 then
            checksum <- checksum + int64 (int joined.[0]) * 3L
            checksum <- checksum + int64 (int joined.[joined.Length - 1]) * 5L
        i <- i + 1
    checksum

let optionValueLengthBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 4 = 0 then Some [i; i + 1; i + 2]
            elif i % 4 = 1 then Some []
            elif i % 4 = 2 then Some [i]
            else None
        if values.IsSome then
            checksum <- checksum + int64 values.Value.Length * 29L + int64 (i % 17)
        else
            checksum <- checksum + 7L
        i <- i + 1
    checksum

let mutable private floatArrayOptionState: float[] option = None

let floatArrayOptionSliceBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [| float i; float (i + 1); float (i + 2); float (i + 3) |]
            else
                [| float (i + 5); float (i + 6); float (i + 7) |]
        let startIndex = i % 2
        let endIndex = min (startIndex + 2) values.Length
        let sliced = values.[startIndex .. endIndex - 1]
        floatArrayOptionState <- Some sliced
        if floatArrayOptionState.IsSome then
            checksum <- checksum + int64 floatArrayOptionState.Value.Length * 31L
            checksum <- checksum + int64 (int (floatArrayOptionState.Value |> Array.sum)) * 7L
            let stored = floatArrayOptionState.Value
            if stored.Length > 0 then
                checksum <- checksum + int64 (int stored.[0]) * 3L
        else
            checksum <- checksum + 11L
        i <- i + 1
    checksum

let regexReplaceBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text =
            if i % 3 = 0 then "500 px and 1.5 em"
            elif i % 3 = 1 then "no change"
            else "16 rem 20 vw 33%"
        let normalized =
            System.Text.RegularExpressions.Regex.Replace(
                text,
                @"(\d+\.?\d*)\s+(px|em|rem|%|vw|vh)",
                "$1$2")
        checksum <- checksum + int64 normalized.Length * 37L
        if normalized.Length > 0 then
            checksum <- checksum + int64 (int normalized.[0]) * 3L
            checksum <- checksum + int64 (int normalized.[normalized.Length - 1]) * 5L
        i <- i + 1
    checksum

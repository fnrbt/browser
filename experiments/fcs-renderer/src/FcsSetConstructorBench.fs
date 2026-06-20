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

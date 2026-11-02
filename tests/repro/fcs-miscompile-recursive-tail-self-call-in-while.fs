// TEMP-PROBE
let private m (h: int64) = abs (h % 9973L)
let private over (f: string -> int64) =
    let mutable t = 0L
    for s in cssScanInputs do
        t <- t * 3L + f s
    m t
let private isT (c: char) = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '3'
let private isF (c: char) = (c >= 'a' && c <= 'z') || c = '-'
let probeA (_: int) =
    over (fun s -> scoreTexts (CssScan.numberTokens s)) * 100000000000000L
    + over (fun s -> scoreText (CssScan.stripUrlFunctions s)) * 10000000000L
    + over (fun s -> match CssScan.firstUrlArgument s with Some v -> scoreText v | None -> -1L) * 100000L
    + over (fun s -> scoreText (CssScan.collapseUnitSpacing s))
let probeB (_: int) =
    over (fun s -> scoreTexts (CssScan.doubleQuotedStrings s)) * 100000000000000L
    + over (fun s -> scoreTexts (CssScan.functionCalls isT s)) * 10000000000L
    + over (fun s -> scoreTexts (CssScan.functionCalls isF s)) * 100000L
    + over (fun s -> flag (CssScan.parensBalanced s))
let probeC (_: int) =
    scoreLanguage "*-ch" "de-ch" * 100000L + scoreLanguage "de-*-ch" "de-latn-ch" * 10000L + scoreLanguage "de-*-ch" "de-ch" * 1000L
    + scoreLanguage "de-*-ch" "de-latn-ch-1996" * 100L + scoreLanguage "de-*" "fr-ch" * 10L + scoreLanguage "de-*-c" "de-x-ch"
let probeD (_: int) =
    let a = "de-latn-ch".Split('-')
    let b = "de-latn-ch".Split([| '-' |], System.StringSplitOptions.RemoveEmptyEntries)
    let alnum (tag: string) =
        let mutable ok = tag.Length > 0
        for c in tag do
            if not ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) then ok <- false
        ok
    let rec f (n: int) : bool =
        if n = 0 then true
        else
            let mutable matched = false
            let mutable last = 0
            while not matched && last < 3 do
                matched <- f (n - 1)
                last <- last + 1
            matched
    let parts = [| "de"; "*" |]
    int64 a.Length * 100000000L + int64 b.Length * 10000000L + int64 a.[0].Length * 1000000L + int64 b.[1].Length * 100000L
    + (if alnum "x1" then 10000L else 20000L)
    + (if alnum "X" then 1000L else 2000L)
    + (if f 3 then 100L else 200L)
    + (if parts.[1] = "*" then 10L else 20L)
    + (if a.[0] = parts.[0] then 1L else 2L)
let private lit (rangeParts: string[]) (language: string) : bool =
    let tags = language.Split('-')
    let rec go (part: int) (tag: int) : bool =
        if part = rangeParts.Length then true
        elif tag >= tags.Length then false
        else tags.[tag] = rangeParts.[part] && go (part + 1) (tag + 1)
    go 0 0
let private lit2 (rangeParts: string[]) (language: string) : bool =
    let tags = language.Split('-')
    let rec go (part: int) (tag: int) : bool =
        if part = rangeParts.Length then true
        elif tag >= tags.Length then false
        elif tags.[tag] = rangeParts.[part] then go (part + 1) (tag + 1)
        else false
    go 0 0
let private star (rangeParts: string[]) (language: string) : bool =
    let tags = language.Split('-')
    let rec go (part: int) (tag: int) : bool =
        if part = rangeParts.Length then true
        elif tag >= tags.Length then false
        elif rangeParts.[part] = "*" then
            let mutable matched = false
            let mutable last = tag
            while not matched && last < tags.Length do
                matched <- go (part + 1) (last + 1)
                last <- last + 1
            matched
        else tags.[tag] = rangeParts.[part] && go (part + 1) (tag + 1)
    go 0 0
let probeE (_: int) =
    let p (b: bool) = if b then 1L else 2L
    p (lit [| "de"; "ch" |] "de-ch") * 100000L
    + p (lit2 [| "de"; "ch" |] "de-ch") * 10000L
    + p (star [| "*"; "ch" |] "de-ch") * 1000L
    + p (lit ("de-ch".Split('-')) "de-ch") * 100L
    + p (CssScan.matchesExtendedLanguageRange [| "de"; "ch" |] "de-ch") * 10L
    + p (CssScan.matchesExtendedLanguageRange [| "de" |] "de-ch")
let private v1 (n: int) (limit: int) : bool =
    let rec go (i: int) : bool =
        if i = limit then true
        elif i = 100 then
            let mutable matched = false
            let mutable k = 0
            while not matched && k < 2 do
                matched <- go 0
                k <- k + 1
            matched
        else i >= 0 && go (i + 1)
    go n
let private v2 (n: int) (limit: int) : bool =
    let rec go (i: int) : bool =
        if i = limit then true
        elif i = 100 then
            let mutable matched = false
            let mutable k = 0
            while not matched && k < 2 do
                matched <- go 0
                k <- k + 1
            matched
        elif i >= 0 then go (i + 1)
        else false
    go n
let private v3 (n: int) (limit: int) : bool =
    let rec go (i: int) : bool =
        if i = limit then true
        elif i = 100 then
            let matched = go 0
            matched
        else i >= 0 && go (i + 1)
    go n
let probeF (_: int) =
    let p (b: bool) = if b then 1L else 2L
    p (v1 0 2) * 100L + p (v2 0 2) * 10L + p (v3 0 2)

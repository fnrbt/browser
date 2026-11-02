module Browser.FSharpTextLayoutBench

open Browser.TextLayout

let private scaled value =
    int64 (value * 10.0)

let private seg text width height isNewline : MeasuredSegment =
    { Text = text; Width = width; Height = height; IsNewline = isNewline; DiscretionaryHyphenAfter = false }

let private scoreWord (index: int) (word: Word) (x: float) =
    int64 index * 101L
    + int64 word.Text.Length * 17L
    + scaled word.Width * 3L
    + scaled word.Height * 5L
    + scaled x * 7L

let private scoreLine (index: int) (line: TextLine) =
    let rec scoreWords wordIndex words acc =
        match words with
        | [] -> acc
        | (word, x) :: rest ->
            scoreWords (wordIndex + 1) rest (acc + scoreWord wordIndex word x)

    int64 index * 1009L
    + scaled line.Width
    + scaled line.Height * 11L
    + scaled line.Y * 13L
    + scoreWords 1 line.Words 0L

let private scoreLines (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLine index line)
    loop 1 lines 0L

let private scoreMeasuredSegment (index: int) (segment: MeasuredSegment) =
    int64 index * 211L
    + int64 segment.Text.Length * 19L
    + scaled segment.Width * 23L
    + scaled segment.Height * 29L
    + (if segment.IsNewline then 31L else 0L)
    + (if segment.DiscretionaryHyphenAfter then 37L else 0L)

let private scoreMeasuredSegments (segments: MeasuredSegment list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | segment :: rest -> loop (index + 1) rest (acc + scoreMeasuredSegment index segment)
    loop 1 segments 0L

let private scoreTransform () =
    let upper = applyTextTransform "mixed case words" Browser.Style.Uppercase
    let lower = applyTextTransform "MIXED CASE WORDS" Browser.Style.Lowercase
    let cap = applyTextTransform "mixed case words" Browser.Style.Capitalize
    (if upper = "MIXED CASE WORDS" then 101L else -101L)
    + (if lower = "mixed case words" then 103L else -103L)
    + (if cap = "Mixed Case Words" then 107L else -107L)

let private measureSynthetic (segment: TextSegment) : MeasuredSegment =
    if segment.IsNewline then
        seg "" 0.0 18.0 true
    else
        let width = float segment.Text.Length * 7.0 + float (segment.Text.Length % 3) * 1.5
        seg segment.Text width 18.0 false

let private textSegmentsA =
    [ seg "alpha" 38.0 18.0 false
      seg "beta" 31.0 18.0 false
      seg "gamma" 44.0 19.0 false
      seg "delta" 37.0 17.0 false
      seg "epsilon" 55.0 18.0 false ]

let private textSegmentsB =
    [ seg "wide" 42.0 20.0 false
      seg "line" 33.0 18.0 false
      seg "" 0.0 18.0 true
      seg "after" 39.0 19.0 false
      seg "break" 45.0 18.0 false
      seg "tail" 28.0 18.0 false ]

let private textSegmentsC =
    [ seg "\u65e5" 18.0 20.0 false
      seg "\u672c" 18.0 20.0 false
      seg "\u8a9e" 18.0 20.0 false
      seg "latin" 36.0 18.0 false
      seg "\u6587" 18.0 20.0 false
      seg "\u5b57" 18.0 20.0 false ]

let private wrapBeforeNewlineSegments =
    [ seg "CPS" 25.5 19.0 false
      seg "text" 23.0 18.0 false
      seg "layout" 37.0 18.0 false
      seg "" 0.0 18.0 true
      seg "alpha" 33.5 19.0 false
      seg "beta" 26.0 18.0 false
      seg "gamma" 35.5 19.0 false
      seg "delta" 33.5 19.0 false
      seg "" 0.0 18.0 true
      seg "tail" 27.0 18.0 false
      seg "text" 23.0 18.0 false ]

let private htmlLikeSegments =
    [ seg "CPS" 25.5 19.0 false
      seg "text" 23.5 18.0 false
      seg "layout" 37.0 18.0 false
      seg "" 0.0 18.0 true
      seg "alpha" 33.5 19.0 false
      seg "beta" 26.0 18.0 false
      seg "gamma" 36.0 19.0 false
      seg "delta" 31.0 19.0 false
      seg "" 0.0 18.0 true
      seg "wide" 26.0 18.0 false
      seg "layout" 37.0 18.0 false
      seg "text" 23.5 18.0 false
      seg "with" 23.5 18.0 false
      seg "\u65e5" 15.5 19.0 false
      seg "\u672c" 15.5 19.0 false
      seg "\u8a9e" 15.5 19.0 false
      seg "words" 36.0 19.0 false
      seg "" 0.0 18.0 true
      seg "" 0.0 18.0 true
      seg "tail" 21.0 18.0 false
      seg "text" 23.5 18.0 false ]

let private legacyWords =
    [ { Text = "legacy"; Width = 42.0; Height = 18.0 }
      { Text = "word"; Width = 34.0; Height = 18.0 }
      { Text = "layout"; Width = 46.0; Height = 19.0 }
      { Text = "path"; Width = 33.0; Height = 17.0 } ]

let private brokenSegments iteration =
    let text =
        if iteration % 2 = 0 then
            "alpha  beta\nwrapped \u65e5\u672c\u8a9e tail"
        else
            "nowrap words with\tmixed spacing"
    let whiteSpace =
        match iteration % 3 with
        | 0 -> Normal
        | 1 -> PreLine
        | _ -> PreWrap
    breakWords text whiteSpace |> List.map measureSynthetic

let private scoreParsers iteration =
    let whiteSpace =
        parseWhiteSpace (
            match iteration % 5 with
            | 0 -> Some "nowrap"
            | 1 -> Some "pre"
            | 2 -> Some "pre-wrap"
            | 3 -> Some "pre-line"
            | _ -> None)
    let align =
        parseTextAlign (
            match iteration % 4 with
            | 0 -> Some "center"
            | 1 -> Some "right"
            | 2 -> Some "justify"
            | _ -> None)
    let wordBreak =
        parseWordBreak (
            match iteration % 4 with
            | 0 -> Some "break-all"
            | 1 -> Some "keep-all"
            | 2 -> Some "break-word"
            | _ -> None)
    let overflowWrap =
        parseOverflowWrap (
            match iteration % 3 with
            | 0 -> Some "break-word"
            | 1 -> Some "anywhere"
            | _ -> None)

    (match whiteSpace with Normal -> 11L | Nowrap -> 13L | Pre -> 17L | PreWrap -> 19L | PreLine -> 23L | BreakSpaces -> 27L)
    + (match align with Left -> 29L | Center -> 31L | Right -> 37L | Justify -> 41L)
    + (match wordBreak with WordBreakNormal -> 43L | BreakAll -> 47L | KeepAll -> 53L | BreakWord -> 59L)
    + (match overflowWrap with OverflowWrapNormal -> 61L | OverflowWrapBreakWord -> 67L | OverflowWrapAnywhere -> 71L)

let private selectSegments iteration =
    match iteration % 4 with
    | 0 -> textSegmentsA
    | 1 -> textSegmentsB
    | 2 -> textSegmentsC
    | _ -> brokenSegments iteration

let private runCase iteration =
    let maxWidth =
        match iteration % 5 with
        | 0 -> 82.0
        | 1 -> 116.0
        | 2 -> 148.0
        | 3 -> 190.0
        | _ -> 72.0
    let align =
        match iteration % 4 with
        | 0 -> Left
        | 1 -> Center
        | 2 -> Right
        | _ -> Justify
    let whiteSpace =
        match iteration % 3 with
        | 0 -> Normal
        | 1 -> Pre
        | _ -> PreWrap
    let wordSpacing =
        if iteration % 2 = 0 then Some 2.0 else None
    let wordBreak =
        match iteration % 4 with
        | 0 -> WordBreakNormal
        | 1 -> BreakAll
        | 2 -> BreakWord
        | _ -> KeepAll
    let overflowWrap =
        match iteration % 3 with
        | 0 -> OverflowWrapNormal
        | 1 -> OverflowWrapBreakWord
        | _ -> OverflowWrapAnywhere

    let lines =
        layoutSegmentsWithBreak
            (selectSegments iteration)
            maxWidth
            align
            whiteSpace
            wordSpacing
            18.0
            wordBreak
            overflowWrap
            None

    let legacy =
        layoutWords legacyWords (maxWidth + 24.0) align whiteSpace wordSpacing

    scoreLines lines + scoreLines legacy + scoreParsers iteration + scoreTransform ()

let textLayoutScoreWordBench (iterations: int) =
    let word = { Text = "diagnostic"; Width = 71.0; Height = 19.0 }
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreWord (i + 1) word (float (i % 7) * 2.0)
        i <- i + 1
    checksum

let textLayoutScoreLineBench (iterations: int) =
    let line =
        {
            Text = "one two three"
            Words =
                [ ({ Text = "one"; Width = 21.0; Height = 18.0 }, 0.0)
                  ({ Text = "two"; Width = 22.0; Height = 18.0 }, 26.0)
                  ({ Text = "three"; Width = 35.0; Height = 19.0 }, 53.0) ]
            Width = 88.0
            Height = 19.0
            Y = 7.0
        }
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLine (i + 1) line
        i <- i + 1
    checksum

let textLayoutTransformBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreTransform ()
        i <- i + 1
    checksum

let textLayoutParserBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreParsers i
        i <- i + 1
    checksum

let private countLines lines =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | _ :: rest -> loop rest (acc + 1L)
    loop lines 0L

let private countLineWords (line: TextLine) =
    let rec loop (words: (Word * float) list) acc =
        match words with
        | [] -> acc
        | _ :: rest -> loop rest (acc + 1L)
    loop line.Words 0L

let private scoreLineWordCountCode (line: TextLine) =
    countLineWords line

let private scoreLinesWordCountCode (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc * 32L + scoreLineWordCountCode line)
    loop lines 0L

let private wrapBeforeNewlineLines () =
    layoutSegmentsWithBreak
        wrapBeforeNewlineSegments
        92.0
        Left
        Normal
        (Some 2.0)
        18.0
        WordBreakNormal
        OverflowWrapBreakWord
        None

let private htmlLikeLines () =
    layoutSegmentsWithBreak
        htmlLikeSegments
        92.0
        Left
        Normal
        (Some 2.0)
        18.0
        WordBreakNormal
        OverflowWrapBreakWord
        None

let textLayoutWrapBeforeNewlineBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLines (wrapBeforeNewlineLines ())
        i <- i + 1
    checksum

let textLayoutWrapBeforeNewlineWordCountCodeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLinesWordCountCode (wrapBeforeNewlineLines ())
        i <- i + 1
    checksum

let textLayoutHtmlLikeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLines (htmlLikeLines ())
        i <- i + 1
    checksum

let textLayoutHtmlLikeWordCountCodeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLinesWordCountCode (htmlLikeLines ())
        i <- i + 1
    checksum

let textLayoutOptionEqualityBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let expected = if i % 2 = 0 then Some "h1" else None
        checksum <-
            checksum
            + (if Some "h1" = expected then 101L else 0L)
            + (if Some "p" = expected then 1009L else 0L)
            + (if None = expected then 10007L else 0L)
        i <- i + 1
    checksum

let textLayoutBreakWordsBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLines (layoutSegments (brokenSegments i) 120.0 Left Normal None 18.0)
        i <- i + 1
    checksum

let textLayoutBrokenSegments0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreMeasuredSegments (brokenSegments 0)
        i <- i + 1
    checksum

let textLayoutBrokenSegments0CountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 ((brokenSegments 0).Length)
        i <- i + 1
    checksum

let textLayoutBreakWordsLines0CountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countLines (layoutSegments (brokenSegments 0) 120.0 Left Normal None 18.0)
        i <- i + 1
    checksum

let textLayoutCase0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runCase 0
        i <- i + 1
    checksum

let textLayoutCase1Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runCase 1
        i <- i + 1
    checksum

let textLayoutCase2Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runCase 2
        i <- i + 1
    checksum

let textLayoutCase3Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runCase 3
        i <- i + 1
    checksum

let private case0Lines () =
    layoutSegmentsWithBreak
        textSegmentsA
        82.0
        Left
        Normal
        (Some 2.0)
        18.0
        WordBreakNormal
        OverflowWrapNormal
        None

let private case0LegacyLines () =
    layoutWords legacyWords 106.0 Left Normal (Some 2.0)

let textLayoutSegments0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLines (case0Lines ())
        i <- i + 1
    checksum

let textLayoutSegments0CountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countLines (case0Lines ())
        i <- i + 1
    checksum

let textLayoutLegacy0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreLines (case0LegacyLines ())
        i <- i + 1
    checksum

let textLayoutLegacy0CountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countLines (case0LegacyLines ())
        i <- i + 1
    checksum

let textLayoutSpaceWidth0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let baseSpaceWidth =
            textSegmentsA
            |> List.tryHead
            |> Option.map (fun s -> if s.Width > 0.0 then s.Width * 0.3 else 5.0)
            |> Option.defaultValue 5.0
        let spaceWidth = baseSpaceWidth + (Some 2.0 |> Option.defaultValue 0.0)
        checksum <- checksum + scaled spaceWidth
        i <- i + 1
    checksum

let private spaceWidthForSegments (segments: MeasuredSegment list) =
    let baseSpaceWidth =
        segments
        |> List.tryHead
        |> Option.map (fun s -> if s.Width > 0.0 then s.Width * 0.3 else 5.0)
        |> Option.defaultValue 5.0
    baseSpaceWidth + (Some 2.0 |> Option.defaultValue 0.0)

let textLayoutSpaceWidthParam0Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scaled (spaceWidthForSegments textSegmentsA)
        i <- i + 1
    checksum

let textLayoutBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runCase i
        i <- i + 1
    checksum

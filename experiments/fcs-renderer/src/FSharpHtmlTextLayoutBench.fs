module Browser.FSharpHtmlTextLayoutBench

open Browser.Dom
open Browser.HtmlParser
open Browser.TextLayout

let private scaled value =
    int64 (value * 10.0)

let private newlineSegment : TextSegment =
    { Text = ""; IsNewline = true }

let private htmlA =
    "<main><h1>CPS text layout</h1><p>alpha beta gamma delta</p><p>wide layout text with 日本語 words</p><br/><span>tail text</span></main>"

let private htmlB =
    "<section><h2>Small parser path</h2><p>inline words with entities &amp; spacing</p><p>second line wraps here</p></section>"

let private htmlForIteration iteration =
    if iteration % 2 = 0 then htmlA else htmlB

let private scoreString (text: string) =
    let mutable score = int64 text.Length * 13L
    for c in text do
        score <- score + int64 (int c)
    score

let rec private scoreDom node =
    match node with
    | Text text ->
        101L + scoreString text * 3L
    | Comment text ->
        211L + scoreString text * 5L
    | Element (tag, _, _, children) ->
        307L + scoreString tag * 7L + scoreDomChildren 1 children

and private scoreDomChildren index nodes =
    match nodes with
    | [] -> 0L
    | node :: rest ->
        int64 index * 401L + scoreDom node + scoreDomChildren (index + 1) rest

let private syntheticWidth (text: string) =
    let mutable width = 0.0
    for c in text do
        let code = int c
        let advance =
            if code >= 0x3000 then
                15.0
            elif c >= 'A' && c <= 'Z' then
                8.5
            elif c = 'i' || c = 'l' || c = 't' then
                4.5
            else
                7.0
        width <- width + advance
    width + float (text.Length % 3) * 0.5

let private measureTextSegment (segment: TextSegment) : MeasuredSegment =
    if segment.IsNewline then
        { Text = ""; Width = 0.0; Height = 18.0; IsNewline = true; DiscretionaryHyphenAfter = false }
    else
        { Text = segment.Text
          Width = syntheticWidth segment.Text
          Height = 18.0 + float (segment.Text.Length % 2)
          IsNewline = false
          DiscretionaryHyphenAfter = false }

let rec private collectTextSegments node =
    match node with
    | Text text ->
        breakWords text Normal
    | Comment _ ->
        []
    | Element (tag, _, _, children) ->
        let childSegments = collectTextSegmentsFromChildren children
        if tag = "br" then
            newlineSegment :: childSegments
        elif tag = "p" || tag = "h1" || tag = "h2" then
            childSegments @ [newlineSegment]
        else
            childSegments

and private collectTextSegmentsFromChildren nodes =
    match nodes with
    | [] -> []
    | node :: rest ->
        collectTextSegments node @ collectTextSegmentsFromChildren rest

let private scoreTextSegment (index: int) (segment: TextSegment) =
    int64 index * 149L
    + scoreString segment.Text * 3L
    + (if segment.IsNewline then 17L else 0L)

let private scoreTextSegments (segments: TextSegment list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | segment :: rest -> loop (index + 1) rest (acc + scoreTextSegment index segment)
    loop 1 segments 0L

let private scoreTextSegmentsOrdered (segments: TextSegment list) =
    let rec loop (remaining: TextSegment list) acc =
        match remaining with
        | [] -> acc
        | segment :: rest ->
            let segmentScore = scoreString segment.Text * 3L + (if segment.IsNewline then 17L else 0L)
            loop rest ((acc * 131L + segmentScore) % 1000000007L)
    loop segments 0L

let private scoreTextSegmentNewlineBits (segments: TextSegment list) =
    let rec loop index (remaining: TextSegment list) acc =
        match remaining with
        | [] -> acc
        | segment :: rest ->
            let next =
                if segment.IsNewline then
                    acc + (1L <<< index)
                else
                    acc
            loop (index + 1) rest next
    loop 0 segments 0L

let private scoreWord (index: int) (word: Word) (x: float) =
    int64 index * 97L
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

let private scoreLineMetrics (index: int) (line: TextLine) =
    int64 index * 1009L
    + scaled line.Width
    + scaled line.Height * 11L
    + scaled line.Y * 13L

let private scoreLineWords (line: TextLine) =
    let rec scoreWords wordIndex words acc =
        match words with
        | [] -> acc
        | (word, x) :: rest ->
            scoreWords (wordIndex + 1) rest (acc + scoreWord wordIndex word x)
    scoreWords 1 line.Words 0L

let private scoreLineWidth (index: int) (line: TextLine) =
    int64 index * 17L + scaled line.Width

let private scoreLineHeight (index: int) (line: TextLine) =
    int64 index * 19L + scaled line.Height

let private scoreLineHeightWeighted (index: int) (line: TextLine) =
    int64 index * scaled line.Height

let private scoreLineHeightCode (line: TextLine) =
    int64 line.Height

let private scoreWordHeightCode (word: Word) =
    int64 word.Height

let private scoreLineWordHeightCode (line: TextLine) =
    let rec loop (words: (Word * float) list) acc =
        match words with
        | [] -> acc
        | (word, _) :: rest -> loop rest (acc * 32L + scoreWordHeightCode word)
    loop line.Words 0L

let private scoreLineY (index: int) (line: TextLine) =
    int64 index * 23L + scaled line.Y

let private countLineWords (line: TextLine) =
    let rec loop (words: (Word * float) list) acc =
        match words with
        | [] -> acc
        | _ :: rest -> loop rest (acc + 1L)
    loop line.Words 0L

let private scoreLineWordCountCode (line: TextLine) =
    countLineWords line

let private scoreLineWidthCode (line: TextLine) =
    scaled line.Width

let private scoreLineWordTexts (line: TextLine) =
    let rec loop index (words: (Word * float) list) acc =
        match words with
        | [] -> acc
        | (word, _) :: rest ->
            loop (index + 1) rest (acc + int64 index * 31L + scoreString word.Text)
    loop 1 line.Words 0L

let private scoreLines (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLine index line)
    loop 1 lines 0L

let private scoreLinesMetrics (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLineMetrics index line)
    loop 1 lines 0L

let private scoreLinesWords (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc + scoreLineWords line)
    loop lines 0L

let private scoreLinesWidth (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLineWidth index line)
    loop 1 lines 0L

let private scoreLinesHeight (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLineHeight index line)
    loop 1 lines 0L

let private scoreLinesHeightWeighted (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLineHeightWeighted index line)
    loop 1 lines 0L

let private scoreLinesHeightCode (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc * 32L + scoreLineHeightCode line)
    loop lines 0L

let private scoreLinesWordCountCode (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc * 32L + scoreLineWordCountCode line)
    loop lines 0L

let private scoreLinesWidthCode (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc * 1024L + scoreLineWidthCode line)
    loop lines 0L

let private scoreLinesY (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + scoreLineY index line)
    loop 1 lines 0L

let private scoreLineWordPositions (line: TextLine) =
    let rec loop index words acc =
        match words with
        | [] -> acc
        | (_, x) :: rest -> loop (index + 1) rest (acc + int64 index * 29L + scaled x)
    loop 1 line.Words 0L

let private scoreSelectedLineHeight target (lines: TextLine list) =
    let rec loop index remaining =
        match remaining with
        | [] -> -1L
        | line :: rest ->
            if index = target then scoreLineHeight index line else loop (index + 1) rest
    loop 1 lines

let private scoreSelectedLineWordHeights target (lines: TextLine list) =
    let rec loop index remaining =
        match remaining with
        | [] -> -1L
        | line :: rest ->
            if index = target then scoreLineWordHeightCode line else loop (index + 1) rest
    loop 1 lines

let private scoreSelectedLineWordPositions target (lines: TextLine list) =
    let rec loop index remaining =
        match remaining with
        | [] -> -1L
        | line :: rest ->
            if index = target then scoreLineWordPositions line else loop (index + 1) rest
    loop 1 lines

let private scoreLine2Details (lines: TextLine list) =
    scoreSelectedLineHeight 2 lines * 1000000L
    + scoreSelectedLineWordHeights 2 lines * 1000L
    + scoreSelectedLineWordPositions 2 lines

let private scoreLinesWordPositions (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc + scoreLineWordPositions line)
    loop lines 0L

let private scoreLinesWordPositionsWeighted (lines: TextLine list) =
    let rec loop lineIndex remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest ->
            loop (lineIndex + 1) rest (acc + int64 lineIndex * scoreLineWordPositions line)
    loop 1 lines 0L

let private scoreLinesWordPositionsWeighted2 (lines: TextLine list) =
    let rec loop lineIndex remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest ->
            let weight = int64 (lineIndex * lineIndex)
            loop (lineIndex + 1) rest (acc + weight * scoreLineWordPositions line)
    loop 1 lines 0L

let private scoreLinesWordCounts (lines: TextLine list) =
    let rec loop index remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop (index + 1) rest (acc + int64 index * 37L + countLineWords line)
    loop 1 lines 0L

let private scoreLinesWordTexts (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | line :: rest -> loop rest (acc + scoreLineWordTexts line)
    loop lines 0L

let private countLines (lines: TextLine list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | _ :: rest -> loop rest (acc + 1L)
    loop lines 0L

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

let private scoreMeasuredSegmentNewlineBits (segments: MeasuredSegment list) =
    let rec loop index (remaining: MeasuredSegment list) acc =
        match remaining with
        | [] -> acc
        | segment :: rest ->
            let next =
                if segment.IsNewline then
                    acc + (1L <<< index)
                else
                    acc
            loop (index + 1) rest next
    loop 0 segments 0L

let private runOnce iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    let measuredSegments = textSegments |> List.map measureTextSegment
    let maxWidth =
        match iteration % 4 with
        | 0 -> 92.0
        | 1 -> 124.0
        | 2 -> 156.0
        | _ -> 188.0
    let align =
        match iteration % 3 with
        | 0 -> Left
        | 1 -> Center
        | _ -> Right
    let lines =
        layoutSegmentsWithBreak
            measuredSegments
            maxWidth
            align
            Normal
            (Some 2.0)
            18.0
            WordBreakNormal
            OverflowWrapBreakWord
            None
    scoreMeasuredSegments measuredSegments + scoreLines lines + int64 textSegments.Length * 409L

let private runDomShape iteration =
    parse (htmlForIteration iteration) |> scoreDom

let private runTextSegments iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    scoreTextSegments textSegments + int64 textSegments.Length * 409L

let private runTextSegmentsOrdered iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    scoreTextSegmentsOrdered textSegments + int64 textSegments.Length * 409L

let private runTextSegmentNewlineBits iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    scoreTextSegmentNewlineBits textSegments

let private runMeasuredSegments iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    textSegments |> List.map measureTextSegment |> scoreMeasuredSegments

let private runMeasuredSegmentNewlineBits iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    textSegments |> List.map measureTextSegment |> scoreMeasuredSegmentNewlineBits

let private layoutForIteration iteration =
    let root = parse (htmlForIteration iteration)
    let textSegments = collectTextSegments root
    let measuredSegments = textSegments |> List.map measureTextSegment
    let maxWidth =
        match iteration % 4 with
        | 0 -> 92.0
        | 1 -> 124.0
        | 2 -> 156.0
        | _ -> 188.0
    let align =
        match iteration % 3 with
        | 0 -> Left
        | 1 -> Center
        | _ -> Right
    layoutSegmentsWithBreak
        measuredSegments
        maxWidth
        align
        Normal
        (Some 2.0)
        18.0
        WordBreakNormal
        OverflowWrapBreakWord
        None

let private runLines iteration =
    layoutForIteration iteration |> scoreLines

let private runLineCount iteration =
    layoutForIteration iteration |> countLines

let private runLineMetrics iteration =
    layoutForIteration iteration |> scoreLinesMetrics

let private runLineWords iteration =
    layoutForIteration iteration |> scoreLinesWords

let private runLineWidths iteration =
    layoutForIteration iteration |> scoreLinesWidth

let private runLineHeights iteration =
    layoutForIteration iteration |> scoreLinesHeight

let private runLineHeightsWeighted iteration =
    layoutForIteration iteration |> scoreLinesHeightWeighted

let private runLineHeightCode iteration =
    layoutForIteration iteration |> scoreLinesHeightCode

let private runLineWordCountCode iteration =
    layoutForIteration iteration |> scoreLinesWordCountCode

let private runLineWidthCode iteration =
    layoutForIteration iteration |> scoreLinesWidthCode

let private runLineYs iteration =
    layoutForIteration iteration |> scoreLinesY

let private runLineWordPositions iteration =
    layoutForIteration iteration |> scoreLinesWordPositions

let private runLine2Details iteration =
    layoutForIteration iteration |> scoreLine2Details

let private runLineWordPositionsWeighted iteration =
    layoutForIteration iteration |> scoreLinesWordPositionsWeighted

let private runLineWordPositionsWeighted2 iteration =
    layoutForIteration iteration |> scoreLinesWordPositionsWeighted2

let private runLineWordCounts iteration =
    layoutForIteration iteration |> scoreLinesWordCounts

let private runLineWordTexts iteration =
    layoutForIteration iteration |> scoreLinesWordTexts

let private runBench iterations runOne =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runOne i
        i <- i + 1
    checksum

let htmlTextLayoutBench (iterations: int) =
    runBench iterations runOnce

let htmlDomShapeBench (iterations: int) =
    runBench iterations runDomShape

let htmlTextSegmentsBench (iterations: int) =
    runBench iterations runTextSegments

let htmlTextSegmentsOrderedBench (iterations: int) =
    runBench iterations runTextSegmentsOrdered

let htmlTextSegmentNewlineBitsBench (iterations: int) =
    runBench iterations runTextSegmentNewlineBits

let htmlMeasuredSegmentsBench (iterations: int) =
    runBench iterations runMeasuredSegments

let htmlMeasuredSegmentNewlineBitsBench (iterations: int) =
    runBench iterations runMeasuredSegmentNewlineBits

let htmlLinesBench (iterations: int) =
    runBench iterations runLines

let htmlLineCountBench (iterations: int) =
    runBench iterations runLineCount

let htmlLineMetricsBench (iterations: int) =
    runBench iterations runLineMetrics

let htmlLineWordsBench (iterations: int) =
    runBench iterations runLineWords

let htmlLineWidthsBench (iterations: int) =
    runBench iterations runLineWidths

let htmlLineHeightsBench (iterations: int) =
    runBench iterations runLineHeights

let htmlLineHeightsWeightedBench (iterations: int) =
    runBench iterations runLineHeightsWeighted

let htmlLineHeightCodeBench (iterations: int) =
    runBench iterations runLineHeightCode

let htmlLineWordCountCodeBench (iterations: int) =
    runBench iterations runLineWordCountCode

let htmlLineWidthCodeBench (iterations: int) =
    runBench iterations runLineWidthCode

let htmlLineYsBench (iterations: int) =
    runBench iterations runLineYs

let htmlLineWordPositionsBench (iterations: int) =
    runBench iterations runLineWordPositions

let htmlLine2DetailsBench (iterations: int) =
    runBench iterations runLine2Details

let htmlLineWordPositionsWeightedBench (iterations: int) =
    runBench iterations runLineWordPositionsWeighted

let htmlLineWordPositionsWeighted2Bench (iterations: int) =
    runBench iterations runLineWordPositionsWeighted2

let htmlLineWordCountsBench (iterations: int) =
    runBench iterations runLineWordCounts

let htmlLineWordTextsBench (iterations: int) =
    runBench iterations runLineWordTexts

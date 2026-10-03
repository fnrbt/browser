module Text.FSharpBidiLooseBench

let private directionScore = function
    | Rbt.Bidi.Types.LTR -> 1L
    | Rbt.Bidi.Types.RTL -> 2L

let private mirrorScore = function
    | Rbt.Bidi.Types.NoMirror -> 0L
    | Rbt.Bidi.Types.MirrorTo cp -> int64 cp

let private checksumArray (values: int array) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < values.Length do
        checksum <- (checksum * 257L + int64 values.[i] + int64 i) % 1000000007L
        i <- i + 1
    checksum

let private inputs =
    [| "abc \u05d0\u05d1 123"
       "start (\u05d0\u05d1) end"
       "\u05e9\u05dc\u05d5\u05dd world"
       "LTR \u05d0\u05d1 45 \u05d2" |]

let private classScore = function
    | Rbt.Bidi.Types.L -> 1L
    | Rbt.Bidi.Types.R -> 2L
    | Rbt.Bidi.Types.AL -> 3L
    | Rbt.Bidi.Types.EN -> 4L
    | Rbt.Bidi.Types.ES -> 5L
    | Rbt.Bidi.Types.ET -> 6L
    | Rbt.Bidi.Types.AN -> 7L
    | Rbt.Bidi.Types.CS -> 8L
    | Rbt.Bidi.Types.NSM -> 9L
    | Rbt.Bidi.Types.BN -> 10L
    | Rbt.Bidi.Types.B -> 11L
    | Rbt.Bidi.Types.S -> 12L
    | Rbt.Bidi.Types.WS -> 13L
    | Rbt.Bidi.Types.ON -> 14L
    | Rbt.Bidi.Types.LRE -> 15L
    | Rbt.Bidi.Types.RLE -> 16L
    | Rbt.Bidi.Types.LRO -> 17L
    | Rbt.Bidi.Types.RLO -> 18L
    | Rbt.Bidi.Types.PDF -> 19L
    | Rbt.Bidi.Types.LRI -> 20L
    | Rbt.Bidi.Types.RLI -> 21L
    | Rbt.Bidi.Types.FSI -> 22L
    | Rbt.Bidi.Types.PDI -> 23L

let private stringChecksum (value: string) =
    let mutable checksum = int64 value.Length
    let mutable i = 0
    while i < value.Length do
        checksum <- (checksum * 257L + int64 (int value.[i]) + int64 i) % 1000000007L
        i <- i + 1
    checksum

let bidiLooseFirstCodepointsBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints inputs.[0]
    let mutable checksum = int64 codePoints.Length
    let mutable i = 0
    while i < codePoints.Length do
        checksum <- checksum * 65599L + int64 codePoints.[i] + int64 i
        i <- i + 1
    checksum

let bidiLooseFirstClassesPackedBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints inputs.[0]
    let mutable checksum = int64 codePoints.Length
    let mutable i = 0
    while i < codePoints.Length do
        checksum <- checksum * 31L + classScore (Rbt.Bidi.CharData.bidiClassOf codePoints.[i])
        i <- i + 1
    checksum

let bidiLooseFirstLevelsPackedBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    let mutable checksum = int64 result.ParagraphLevel
    let mutable i = 0
    while i < result.Levels.Length do
        checksum <- checksum * 10L + int64 result.Levels.[i]
        i <- i + 1
    checksum

let bidiLooseFirstReorderPackedBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    let mutable checksum = int64 result.ReorderMap.Length
    let mutable i = 0
    while i < result.ReorderMap.Length do
        checksum <- checksum * 16L + int64 result.ReorderMap.[i]
        i <- i + 1
    checksum

let bidiLooseFirstForceRtlLevelsPackedBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolveWith inputs.[0] Rbt.Bidi.Types.ForceRTL
    let mutable checksum = int64 result.ParagraphLevel
    let mutable i = 0
    while i < result.Levels.Length do
        checksum <- checksum * 10L + int64 result.Levels.[i]
        i <- i + 1
    checksum

let bidiLooseFirstForceRtlReorderPackedBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolveWith inputs.[0] Rbt.Bidi.Types.ForceRTL
    let mutable checksum = int64 result.ReorderMap.Length
    let mutable i = 0
    while i < result.ReorderMap.Length do
        checksum <- checksum * 16L + int64 result.ReorderMap.[i]
        i <- i + 1
    checksum

let bidiLooseFirstLevelsChecksumBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    checksumArray result.Levels

let bidiLooseFirstReorderChecksumBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    checksumArray result.ReorderMap

let bidiLooseFirstForceRtlLevelsChecksumBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolveWith inputs.[0] Rbt.Bidi.Types.ForceRTL
    checksumArray result.Levels

let bidiLooseFirstForceRtlReorderChecksumBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolveWith inputs.[0] Rbt.Bidi.Types.ForceRTL
    checksumArray result.ReorderMap

let bidiLooseFirstResultBeforeAfterForcedBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    let beforeLevels = checksumArray result.Levels
    let beforeReorder = checksumArray result.ReorderMap
    let forced = Rbt.Bidi.Algorithm.resolveWith inputs.[0] Rbt.Bidi.Types.ForceRTL
    let afterLevels = checksumArray result.Levels
    let afterReorder = checksumArray result.ReorderMap
    let forcedLevels = checksumArray forced.Levels
    let combined =
        ((((beforeLevels * 1009L + beforeReorder) * 1009L + afterLevels) * 1009L + afterReorder) * 1009L + forcedLevels)
    combined % 1000000007L

let bidiLooseFirstResultBeforeAfterParagraphBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    let beforeLevels = checksumArray result.Levels
    let beforeReorder = checksumArray result.ReorderMap
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph inputs.[0]
    let afterLevels = checksumArray result.Levels
    let afterReorder = checksumArray result.ReorderMap
    let combined =
        ((((beforeLevels * 1009L + beforeReorder) * 1009L + afterLevels) * 1009L + afterReorder) * 1009L + int64 paragraph.VisualRuns.Length)
    combined % 1000000007L

let bidiLooseFirstResultBeforeAfterReorderStringBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve inputs.[0]
    let beforeLevels = checksumArray result.Levels
    let beforeReorder = checksumArray result.ReorderMap
    let visual = Rbt.Bidi.Algorithm.reorderString inputs.[0] result
    let afterLevels = checksumArray result.Levels
    let afterReorder = checksumArray result.ReorderMap
    let visualChecksum = stringChecksum visual
    let combined =
        ((((beforeLevels * 1009L + beforeReorder) * 1009L + afterLevels) * 1009L + afterReorder) * 1009L + visualChecksum)
    combined % 1000000007L

let bidiLooseResolveProbeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable checksum = 0L
    let mutable i = 0
    while i < n do
        let text = inputs.[i % inputs.Length]
        let result = Rbt.Bidi.Algorithm.resolve text
        let forced = Rbt.Bidi.Algorithm.resolveWith text Rbt.Bidi.Types.ForceRTL
        checksum <- (checksum * 1009L + int64 result.ParagraphLevel + 1L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray result.Levels + 2L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray result.ReorderMap + 3L) % 1000000007L
        checksum <- (checksum * 1009L + int64 forced.ParagraphLevel + 4L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray forced.Levels + 5L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray forced.ReorderMap + 6L) % 1000000007L
        i <- i + 1
    checksum

let bidiLooseResolveFirstStepBench (selector: int) =
    let text = inputs.[0]
    let result = Rbt.Bidi.Algorithm.resolve text
    let forced = Rbt.Bidi.Algorithm.resolveWith text Rbt.Bidi.Types.ForceRTL
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + int64 result.ParagraphLevel + 1L) % 1000000007L
    if selector = 1 then checksum
    else
    checksum <- (checksum * 1009L + checksumArray result.Levels + 2L) % 1000000007L
    if selector = 2 then checksum
    else
    checksum <- (checksum * 1009L + checksumArray result.ReorderMap + 3L) % 1000000007L
    if selector = 3 then checksum
    else
    checksum <- (checksum * 1009L + int64 forced.ParagraphLevel + 4L) % 1000000007L
    if selector = 4 then checksum
    else
    checksum <- (checksum * 1009L + checksumArray forced.Levels + 5L) % 1000000007L
    if selector = 5 then checksum
    else
    checksum <- (checksum * 1009L + checksumArray forced.ReorderMap + 6L) % 1000000007L
    checksum

let bidiLooseReorderStringProbeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable checksum = 0L
    let mutable i = 0
    while i < n do
        let text = inputs.[i % inputs.Length]
        let result = Rbt.Bidi.Algorithm.resolve text
        let visual = Rbt.Bidi.Algorithm.reorderString text result
        checksum <- (checksum * 1009L + stringChecksum visual + 1L) % 1000000007L
        i <- i + 1
    checksum

let bidiLooseParagraphProbeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable checksum = 0L
    let mutable i = 0
    while i < n do
        let text = inputs.[i % inputs.Length]
        let paragraph = Rbt.Bidi.Algorithm.resolveParagraph text
        checksum <- (checksum * 1009L + directionScore paragraph.ParagraphDirection + 1L) % 1000000007L
        checksum <- (checksum * 1009L + int64 paragraph.VisualRuns.Length + 2L) % 1000000007L
        let mutable runIndex = 0
        while runIndex < paragraph.VisualRuns.Length do
            let run = paragraph.VisualRuns.[runIndex]
            checksum <- (checksum * 1009L + int64 run.Level + directionScore run.RunDirection + 3L) % 1000000007L
            let mutable charIndex = 0
            while charIndex < run.Characters.Length do
                let c = run.Characters.[charIndex]
                let contribution =
                    checksum * 1009L
                    + int64 c.CodePoint
                    + int64 c.OriginalIndex * 3L
                    + int64 c.ResolvedLevel * 5L
                    + directionScore c.ResolvedDirection * 7L
                    + mirrorScore c.Mirror * 11L
                    + 4L
                checksum <- contribution % 1000000007L
                charIndex <- charIndex + 1
            runIndex <- runIndex + 1
        i <- i + 1
    checksum

let bidiLooseApiProbeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable checksum = 0L
    let mutable i = 0
    while i < n do
        let text = inputs.[i % inputs.Length]
        let result = Rbt.Bidi.Algorithm.resolve text
        let visual = Rbt.Bidi.Algorithm.reorderString text result
        let paragraph = Rbt.Bidi.Algorithm.resolveParagraph text
        let forced = Rbt.Bidi.Algorithm.resolveWith text Rbt.Bidi.Types.ForceRTL

        checksum <- (checksum * 1009L + int64 result.ParagraphLevel + 1L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray result.Levels + 2L) % 1000000007L
        checksum <- (checksum * 1009L + checksumArray result.ReorderMap + 3L) % 1000000007L
        checksum <- (checksum * 1009L + int64 visual.Length + 4L) % 1000000007L
        checksum <- (checksum * 1009L + int64 forced.ParagraphLevel + 5L) % 1000000007L
        checksum <- (checksum * 1009L + directionScore paragraph.ParagraphDirection + 6L) % 1000000007L
        checksum <- (checksum * 1009L + int64 paragraph.VisualRuns.Length + 7L) % 1000000007L

        let mutable runIndex = 0
        while runIndex < paragraph.VisualRuns.Length do
            let run = paragraph.VisualRuns.[runIndex]
            checksum <- (checksum * 1009L + int64 run.Level + directionScore run.RunDirection + 8L) % 1000000007L
            let mutable charIndex = 0
            while charIndex < run.Characters.Length do
                let c = run.Characters.[charIndex]
                let contribution =
                    checksum * 1009L
                    + int64 c.CodePoint
                    + int64 c.OriginalIndex * 3L
                    + int64 c.ResolvedLevel * 5L
                    + directionScore c.ResolvedDirection * 7L
                    + mirrorScore c.Mirror * 11L
                    + 9L
                checksum <- contribution % 1000000007L
                charIndex <- charIndex + 1
            runIndex <- runIndex + 1

        i <- i + 1

    checksum

module Text.FSharpShaperLooseBench

let private tinyTrueTypeFontData () =
    let byteAt index =
        match index with
        | 1 -> 1uy
        | 5 -> 7uy
        | 12 | 44 | 45 | 60 -> 104uy
        | 13 | 46 -> 101uy
        | 14 | 29 | 47 | 78 | 95 -> 97uy
        | 15 -> 100uy
        | 23 -> 124uy
        | 27 -> 52uy
        | 28 | 61 | 77 -> 109uy
        | 30 | 63 -> 120uy
        | 31 | 79 -> 112uy
        | 39 -> 176uy
        | 43 -> 6uy
        | 55 -> 182uy
        | 59 -> 36uy
        | 62 -> 116uy
        | 71 -> 218uy
        | 75 -> 8uy
        | 76 | 94 -> 99uy
        | 87 -> 226uy
        | 91 | 287 | 296 -> 40uy
        | 92 -> 108uy
        | 93 -> 111uy
        | 102 | 118 | 218 | 279 | 181 | 217 | 229 | 253 -> 1uy
        | 103 -> 10uy
        | 107 | 237 | 239 -> 12uy
        | 108 -> 103uy
        | 109 -> 108uy
        | 110 -> 121uy
        | 111 -> 102uy
        | 119 -> 22uy
        | 123 | 273 -> 19uy
        | 142 | 231 -> 3uy
        | 143 -> 232uy
        | 164 -> 80uy
        | 166 -> 90uy
        | 186 | 222 | 289 -> 2uy
        | 187 -> 188uy
        | 188 | 220 -> 255uy
        | 189 -> 56uy
        | 190 | 285 | 295 -> 50uy
        | 219 -> 244uy
        | 221 -> 246uy
        | 223 -> 138uy
        | 225 -> 15uy
        | 233 -> 10uy
        | 245 -> 28uy
        | 257 | 261 -> 65uy
        | 292 -> 49uy
        | 293 -> 51uy
        | 294 -> 53uy
        | _ -> 0uy
    Array.init 297 byteAt

let private scoreGlyph (glyph: Rbt.Shaper.Shaper.ShapedGlyph) =
    int64 glyph.GlyphId * 101L
    + int64 glyph.XAdvance * 103L
    + int64 glyph.YAdvance * 107L
    + int64 glyph.XOffset * 109L
    + int64 glyph.YOffset * 113L
    + int64 glyph.Cluster * 127L

let private scoreRun (run: Rbt.Shaper.Shaper.ShapedRun) =
    let mutable checksum =
        int64 run.Glyphs.Length * 131L
        + int64 run.TotalXAdvance * 137L
        + int64 run.TotalYAdvance * 139L
        + (if run.Direction = Rbt.Shaper.Shaper.RightToLeft then 149L else 151L)
    let mutable i = 0
    while i < run.Glyphs.Length do
        checksum <- checksum * 257L + scoreGlyph run.Glyphs.[i] + int64 i * 263L
        i <- i + 1
    checksum

let shaperLooseParseTinyTrueTypeSmokeBenchOnce (_iteration: int) =
    let font = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics = Rbt.Shaper.Shaper.getMetrics font
    let run = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x41; 0x42; 0x43 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 metrics.UnitsPerEm * 1000000000000L
    + int64 metrics.Ascender * 1000000000L
    + int64 metrics.Descender * 1000000L
    + int64 metrics.LineGap * 1000L
    + scoreRun run * 3L
    + scoreRun codepointRun * 5L

// Iterations mean iterations: the body above runs `iterations` times (at least once) and the
// checksum is the sum of the per-iteration results, so one iteration gives the old checksum.
let shaperLooseParseTinyTrueTypeSmokeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable acc = 0L
    let mutable i = 0
    while i < n do
        acc <- acc + shaperLooseParseTinyTrueTypeSmokeBenchOnce i
        i <- i + 1
    acc

let shaperLooseParseTinyTrueTypeSmokeFailuresBenchOnce (_iteration: int) =
    let font = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics = Rbt.Shaper.Shaper.getMetrics font
    let run = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x41; 0x42; 0x43 |]
            Rbt.Shaper.Shaper.LeftToRight
    let mutable failures = 0L
    if metrics.UnitsPerEm <> 1000 then failures <- failures + 1L
    if metrics.Ascender <> 700 then failures <- failures + 2L
    if metrics.Descender <> -200 then failures <- failures + 3L
    if metrics.LineGap <> 12800 then failures <- failures + 4L
    if run.Direction <> Rbt.Shaper.Shaper.LeftToRight then failures <- failures + 5L
    if run.Glyphs.Length <> 1 then failures <- failures + 6L
    if run.TotalXAdvance <> 500 then failures <- failures + 7L
    if codepointRun.Glyphs.Length <> 3 then failures <- failures + 8L
    if codepointRun.TotalXAdvance <> 1500 then failures <- failures + 9L
    if run.Glyphs.Length > 0 then
        let glyph = run.Glyphs.[0]
        if glyph.GlyphId <> 0 then failures <- failures + 10L
        if glyph.XAdvance <> 500 then failures <- failures + 11L
        if glyph.Cluster <> 0 then failures <- failures + 12L
    failures

// Iterations mean iterations: the body above runs `iterations` times (at least once) and the
// checksum is the sum of the per-iteration results, so one iteration gives the old checksum.
let shaperLooseParseTinyTrueTypeSmokeFailuresBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable acc = 0L
    let mutable i = 0
    while i < n do
        acc <- acc + shaperLooseParseTinyTrueTypeSmokeFailuresBenchOnce i
        i <- i + 1
    acc

let shaperLooseApiProbeBenchOnce (_iteration: int) =
    let apiFont: Rbt.Shaper.Shaper.ParsedFont =
        {
            Data = [||]
            Cmap = Rbt.Shaper.OpenType.Types.EmptyCmap
            GlyphWidths = [||]
            UnitsPerEm = 1000
            Ascender = 750
            Descender = -250
            LineGap = 50
            GSUB = lazy None
            GPOS = lazy None
            GDEF = lazy None
        }

    let metrics: Rbt.Shaper.Shaper.FontMetrics = Rbt.Shaper.Shaper.getMetrics apiFont
    let pipelineFont: Rbt.Shaper.Pipeline.Engine.ParsedFont =
        {
            Data = [||]
            Cmap = Rbt.Shaper.OpenType.Types.EmptyCmap
            GlyphWidths = [||]
            UnitsPerEm = metrics.UnitsPerEm
            Ascender = metrics.Ascender
            Descender = metrics.Descender
            LineGap = metrics.LineGap
            GSUB = None
            GPOS = None
            GDEF = None
        }

    let features: Rbt.Shaper.Pipeline.FeatureCollector.CollectedFeatures =
        {
            Features = Set.empty
            GsubLookups = []
            GposLookups = []
        }

    let ctx: Rbt.Shaper.Pipeline.Engine.ShapingContext =
        {
            Font = pipelineFont
            Features = features
            Script = Rbt.Shaper.Unicode.Scripts.detectScript "A"
            ScriptTag = Rbt.Shaper.OpenType.Types.Tag 0x6c61746eu
            Language = None
        }

    let buffer =
        Rbt.Shaper.Pipeline.Engine.shapeCodepoints
            ctx
            [||]
            Rbt.Shaper.Pipeline.Buffer.BufferDirection.LeftToRight

    int64 metrics.UnitsPerEm * 3L
    + int64 metrics.Ascender * 5L
    + int64 metrics.Descender * 7L
    + int64 metrics.LineGap * 11L
    + int64 buffer.Length * 13L

// Iterations mean iterations: the body above runs `iterations` times (at least once) and the
// checksum is the sum of the per-iteration results, so one iteration gives the old checksum.
let shaperLooseApiProbeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable acc = 0L
    let mutable i = 0
    while i < n do
        acc <- acc + shaperLooseApiProbeBenchOnce i
        i <- i + 1
    acc

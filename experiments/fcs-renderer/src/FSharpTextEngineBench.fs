module Text.FSharpTextEngineBench

open Rbt.Text

type private FloatProbeRecord = {
    A: float
    B: float
}

let private scaled value =
    int64 (value * 10.0)

let private shapedTextA () : Engine.ShapedText =
    {
        Text = "abcdef"
        FontSize = 16.0
        Runs = []
        PrefixAdvances = [| 0.0; 4.5; 9.0; 15.0; 21.5; 29.0; 37.0 |]
        TotalAdvance = 37.0
    }

let textEngineRangeBench (iterations: int) =
    let shaped = shapedTextA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let start = i % 5
        let length = (i % 3) + 1
        let range = Engine.measureRange shaped start length
        let advance = Engine.advanceAt shaped ((i * 2) % 8)
        checksum <- checksum + int64 (i + 1) * 17L + scaled range * 3L + scaled advance * 5L
        i <- i + 1
    checksum

let private parsedFontA () : Rbt.Shaper.Shaper.ParsedFont =
    {
        Data = [||]
        Cmap = Rbt.Shaper.OpenType.Types.CmapLookup.EmptyCmap
        GlyphWidths = [| 500; 520; 610; 480 |]
        UnitsPerEm = 2048
        Ascender = 1900
        Descender = -500
        LineGap = 120
        GSUB = null
        GPOS = null
        GDEF = null
    }

let private textFontA () =
    Engine.createFont (parsedFontA ())

let private asciiWidths () =
    let widths = Array.zeroCreate<int> 128
    let mutable i = 0
    while i < widths.Length do
        widths.[i] <- 480 + (i % 11) * 7
        i <- i + 1
    widths

let private parsedAsciiFontA () : Rbt.Shaper.Shaper.ParsedFont =
    {
        Data = [||]
        Cmap =
            Rbt.Shaper.OpenType.Types.CmapLookup.Format12Lookup
                [| { StartCode = 0; EndCode = 127; StartGlyphId = 0 } |]
        GlyphWidths = asciiWidths ()
        UnitsPerEm = 1000
        Ascender = 760
        Descender = -240
        LineGap = 80
        GSUB = lazy None
        GPOS = lazy None
        GDEF = lazy None
    }

let private textAsciiFontA () =
    Engine.createFont (parsedAsciiFontA ())

let textEngineClearCachesProbeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        Engine.clearCaches ()
        checksum <- checksum + int64 (i + 1) * 17L
        i <- i + 1
    checksum

let textEngineFontMetricsProbeBench (iterations: int) =
    let font = textAsciiFontA ()
    let metrics = Engine.metrics font
    let mutable checksum =
        int64 metrics.UnitsPerEm * 3L
        + int64 metrics.Ascender * 5L
        + int64 metrics.Descender * 7L
        + int64 metrics.LineGap * 11L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 (i + 1) * 13L
        i <- i + 1
    checksum

let private shapeInputs =
    [| "abcdef"
       "CPS text"
       "shape-123"
       "layout engine" |]

let private mixedBidiInputs =
    [| "abc \u05d0\u05d1\u05d2 123"
       "start (\u05d0\u05d1) end"
       "\u05e9\u05dc\u05d5\u05dd world"
       "LTR \u05d0\u05d1 45 \u05d2" |]

let private asciiCodepoints =
    [| 97; 98; 99; 100; 101; 102 |]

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

let private scoreShaperRun (run: Rbt.Shaper.Shaper.ShapedRun) =
    let mutable checksum =
        int64 run.Glyphs.Length * 31L
        + int64 run.TotalXAdvance * 37L
        + int64 run.TotalYAdvance * 41L
    let mutable i = 0
    while i < run.Glyphs.Length do
        let glyph = run.Glyphs.[i]
        checksum <-
            checksum
            + int64 (glyph.GlyphId + 1) * 3L
            + int64 (glyph.Cluster + 1) * 5L
            + int64 glyph.XAdvance * 7L
            + int64 glyph.YAdvance * 11L
            + int64 glyph.XOffset * 13L
            + int64 glyph.YOffset * 17L
        i <- i + 1
    checksum

let shaperShapeAsciiBench (iterations: int) =
    let font = parsedAsciiFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let shaped =
            Rbt.Shaper.Shaper.shapeCodepoints
                font
                Rbt.Shaper.Shaper.ShaperConfig.defaults
                asciiCodepoints
                Rbt.Shaper.Shaper.LeftToRight
        checksum <- checksum + int64 (i + 1) * 23L + scoreShaperRun shaped
        i <- i + 1
    checksum

let shaperParseTinyTrueTypeSmokeBench (_iterations: int) =
    let font: Rbt.Shaper.Shaper.ParsedFont = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics: Rbt.Shaper.Shaper.FontMetrics = Rbt.Shaper.Shaper.getMetrics font
    let run: Rbt.Shaper.Shaper.ShapedRun = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun: Rbt.Shaper.Shaper.ShapedRun =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x41; 0x42; 0x43 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 metrics.UnitsPerEm * 1000000000000L
    + int64 metrics.Ascender * 1000000000L
    + int64 metrics.Descender * 1000000L
    + int64 metrics.LineGap * 1000L
    + scoreShaperRun run * 3L
    + scoreShaperRun codepointRun * 5L

let shaperParseTinyTrueTypeDetailBench (selector: int) =
    let font: Rbt.Shaper.Shaper.ParsedFont = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics: Rbt.Shaper.Shaper.FontMetrics = Rbt.Shaper.Shaper.getMetrics font
    let run: Rbt.Shaper.Shaper.ShapedRun = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun: Rbt.Shaper.Shaper.ShapedRun =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x41; 0x42; 0x43 |]
            Rbt.Shaper.Shaper.LeftToRight
    let dirBit =
        if run.Direction = Rbt.Shaper.Shaper.RightToLeft then 1L else 0L
    let glyph0 =
        if run.Glyphs.Length = 0 then
            0L
        else
            int64 run.Glyphs.[0].GlyphId * 1000000L
            + int64 run.Glyphs.[0].XAdvance * 1000L
            + int64 run.Glyphs.[0].Cluster
    match selector with
    | 1 ->
        int64 metrics.UnitsPerEm * 1000000000L
        + int64 metrics.Ascender * 1000000L
        + int64 (metrics.Descender + 1000) * 1000L
        + int64 metrics.LineGap
    | 2 ->
        dirBit * 1000000000L
        + int64 run.Glyphs.Length * 1000000L
        + int64 run.TotalXAdvance * 1000L
        + int64 run.TotalYAdvance
    | 3 ->
        glyph0
    | 4 ->
        int64 codepointRun.Glyphs.Length * 1000000L
        + int64 codepointRun.TotalXAdvance * 1000L
        + int64 codepointRun.TotalYAdvance
    | 5 -> if metrics.UnitsPerEm <> 1000 then 1L else 0L
    | 6 -> if metrics.Ascender <> 700 then 1L else 0L
    | 7 -> if metrics.Descender <> -200 then 1L else 0L
    | 8 -> if metrics.LineGap <> 12800 then 1L else 0L
    | 9 -> if run.Direction <> Rbt.Shaper.Shaper.LeftToRight then 1L else 0L
    | 10 -> if run.Glyphs.Length <> 1 then 1L else 0L
    | 11 -> if run.TotalXAdvance <> 500 then 1L else 0L
    | 12 -> if codepointRun.Glyphs.Length <> 3 then 1L else 0L
    | 13 -> if codepointRun.TotalXAdvance <> 1500 then 1L else 0L
    | 14 ->
        if run.Glyphs.Length > 0 && run.Glyphs.[0].GlyphId <> 0 then 1L else 0L
    | 15 ->
        if run.Glyphs.Length > 0 && run.Glyphs.[0].XAdvance <> 500 then 1L else 0L
    | 16 ->
        if run.Glyphs.Length > 0 && run.Glyphs.[0].Cluster <> 0 then 1L else 0L
    | 17 -> int64 metrics.Descender
    | 18 -> int64 metrics.LineGap
    | 19 -> int64 codepointRun.Glyphs.Length
    | _ -> int64 codepointRun.TotalXAdvance

let shaperParseTinyTrueTypeSmokeFailuresBench (_iterations: int) =
    let font: Rbt.Shaper.Shaper.ParsedFont = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics: Rbt.Shaper.Shaper.FontMetrics = Rbt.Shaper.Shaper.getMetrics font
    let run: Rbt.Shaper.Shaper.ShapedRun = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun: Rbt.Shaper.Shaper.ShapedRun =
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

let shaperParseTinyTrueTypeSmokeFailureMaskBench (_iterations: int) =
    let font: Rbt.Shaper.Shaper.ParsedFont = Rbt.Shaper.Shaper.parseFont (tinyTrueTypeFontData ())
    let metrics: Rbt.Shaper.Shaper.FontMetrics = Rbt.Shaper.Shaper.getMetrics font
    let run: Rbt.Shaper.Shaper.ShapedRun = Rbt.Shaper.Shaper.shape font Rbt.Shaper.Shaper.ShaperConfig.defaults "A"
    let codepointRun: Rbt.Shaper.Shaper.ShapedRun =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x41; 0x42; 0x43 |]
            Rbt.Shaper.Shaper.LeftToRight
    let mutable failures = 0L
    if metrics.UnitsPerEm <> 1000 then failures <- failures + 1L
    if metrics.Ascender <> 700 then failures <- failures + 2L
    if metrics.Descender <> -200 then failures <- failures + 4L
    if metrics.LineGap <> 12800 then failures <- failures + 8L
    if run.Direction <> Rbt.Shaper.Shaper.LeftToRight then failures <- failures + 16L
    if run.Glyphs.Length <> 1 then failures <- failures + 32L
    if run.TotalXAdvance <> 500 then failures <- failures + 64L
    if codepointRun.Glyphs.Length <> 3 then failures <- failures + 128L
    if codepointRun.TotalXAdvance <> 1500 then failures <- failures + 256L
    if run.Glyphs.Length > 0 then
        let glyph = run.Glyphs.[0]
        if glyph.GlyphId <> 0 then failures <- failures + 512L
        if glyph.XAdvance <> 500 then failures <- failures + 1024L
        if glyph.Cluster <> 0 then failures <- failures + 2048L
    failures

let private scoreRun (run: Engine.GlyphRun) =
    let mutable checksum = int64 run.Glyphs.Length * 31L
    let mutable i = 0
    while i < run.Glyphs.Length do
        let glyph = run.Glyphs.[i]
        checksum <-
            checksum
            + int64 (glyph.GlyphId + 1) * 3L
            + int64 (glyph.Cluster + 1) * 5L
            + scaled glyph.X * 7L
            + scaled glyph.Y * 11L
            + scaled glyph.XAdv * 13L
        i <- i + 1
    checksum

let private scoreRuns (runs: Engine.GlyphRun list) =
    let mutable checksum = 0L
    let mutable rest = runs
    while not rest.IsEmpty do
        checksum <- checksum + scoreRun rest.Head
        rest <- rest.Tail
    checksum

let private scoreShapedText (shaped: Engine.ShapedText) =
    let mutable checksum =
        int64 shaped.Text.Length * 17L
        + scaled shaped.FontSize * 19L
        + scaled shaped.TotalAdvance * 23L
        + int64 shaped.PrefixAdvances.Length * 29L
        + scoreRuns shaped.Runs
    let mutable i = 0
    while i < shaped.PrefixAdvances.Length do
        checksum <- checksum + scaled shaped.PrefixAdvances.[i] * int64 (i + 1)
        i <- i + 1
    checksum

let textEngineShapeAsciiBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let measured = Engine.measureWidth font (fontSize + float (i % 3)) text
        checksum <-
            checksum
            + int64 (i + 1) * 23L
            + scoreShapedText shaped * 3L
            + scaled measured * 5L
        i <- i + 1
    checksum

let textEngineShapeOnlyAsciiBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        checksum <- checksum + int64 (i + 1) * 23L + scoreShapedText shaped
        i <- i + 1
    checksum

let textEngineMeasureAsciiBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let measured = Engine.measureWidth font (fontSize + float (i % 3)) text
        checksum <- checksum + int64 (i + 1) * 23L + scaled measured
        i <- i + 1
    checksum

let private pack3 a b c =
    a * 1000000L + b * 1000L + c

let textEngineFloatScaleProbeBench (_iterations: int) =
    let scaleFromInt = 10.0 / float 1000
    let fontSize = 10.0 + float 8
    let cachedFontSize = 10.0 + float 0
    let ratio = fontSize / cachedFontSize
    let from501 = float 501 * scaleFromInt * ratio
    let from550 = float 550 * scaleFromInt * ratio
    let glyph: Engine.PositionedGlyph =
        { GlyphId = 98
          X = 0.0
          Y = 0.0
          XAdv = float 550 * scaleFromInt
          Cluster = 1 }
    let fromGlyph550 = glyph.XAdv * ratio
    pack3 (scaled from501) (scaled from550) (scaled fromGlyph550)

let textEngineShapeAsciiLastScoreBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        result <- scoreShapedText shaped
        i <- i + 1
    result

let textEngineShapeAsciiLastRunScoreBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        result <- scoreRun run
        i <- i + 1
    result

let textEngineShapeAsciiLastTotalBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        result <- scaled shaped.TotalAdvance
        i <- i + 1
    result

let textEngineShapeAsciiLastPrefixChecksumBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable outer = 0
    while outer < iterations do
        let text = shapeInputs.[outer % shapeInputs.Length]
        let fontSize = 10.0 + float (outer % 9)
        let shaped = Engine.shapeText font fontSize text
        let mutable checksum = 0L
        let mutable i = 0
        while i < shaped.PrefixAdvances.Length do
            checksum <- checksum + scaled shaped.PrefixAdvances.[i] * int64 (i + 1)
            i <- i + 1
        result <- checksum
        outer <- outer + 1
    result

let textEngineShapeAsciiLastGlyph5XAdvBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyph = run.Glyphs.[5]
        result <- scaled glyph.XAdv
        i <- i + 1
    result

let textEngineShapeAsciiLastGlyph5XBench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyph = run.Glyphs.[5]
        result <- scaled glyph.X
        i <- i + 1
    result

let textEngineShapeAsciiLastGlyphXAdvFirst3Bench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyphs = run.Glyphs
        result <- pack3 (scaled glyphs.[0].XAdv) (scaled glyphs.[1].XAdv) (scaled glyphs.[2].XAdv)
        i <- i + 1
    result

let textEngineShapeAsciiLastGlyphXAdvLast3Bench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyphs = run.Glyphs
        result <- pack3 (scaled glyphs.[3].XAdv) (scaled glyphs.[4].XAdv) (scaled glyphs.[5].XAdv)
        i <- i + 1
    result

let textEngineShapeAsciiLastGlyphXFirst3Bench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyphs = run.Glyphs
        result <- pack3 (scaled glyphs.[0].X) (scaled glyphs.[1].X) (scaled glyphs.[2].X)
        i <- i + 1
    result

let textEngineShapeAsciiLastGlyphXLast3Bench iterations =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable result = 0L
    let mutable i = 0
    while i < iterations do
        let text = shapeInputs.[i % shapeInputs.Length]
        let fontSize = 10.0 + float (i % 9)
        let shaped = Engine.shapeText font fontSize text
        let run = shaped.Runs.Head
        let glyphs = run.Glyphs
        result <- pack3 (scaled glyphs.[3].X) (scaled glyphs.[4].X) (scaled glyphs.[5].X)
        i <- i + 1
    result

let textEngineShapeMixedBidiBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text = mixedBidiInputs.[i % mixedBidiInputs.Length]
        let fontSize = 11.0 + float (i % 7)
        let shaped = Engine.shapeText font fontSize text
        checksum <- checksum + int64 (i + 1) * 29L + scoreShapedText shaped
        i <- i + 1
    checksum

let textEngineAsciiCacheScaledScoreBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    Engine.shapeText font 10.0 "abcdef" |> ignore
    let shaped = Engine.shapeText font 18.0 "abcdef"
    scoreShapedText shaped

let textEngineAsciiCacheScaledTotalBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    Engine.shapeText font 10.0 "abcdef" |> ignore
    let shaped = Engine.shapeText font 18.0 "abcdef"
    scaled shaped.TotalAdvance

let textEngineAsciiCacheScaledMeasuredBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    Engine.shapeText font 10.0 "abcdef" |> ignore
    let measured = Engine.measureWidth font 20.0 "abcdef"
    scaled measured

let textEngineAsciiCacheScaledPrefix6Bench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    Engine.shapeText font 10.0 "abcdef" |> ignore
    let shaped = Engine.shapeText font 18.0 "abcdef"
    scaled shaped.PrefixAdvances.[6]

let private scaledOrSentinel value =
    if value <> value then -999999L else scaled value

let private scaledGuarded value =
    if value <> value then -999999L
    elif value > 9.0e17 then 999999L
    elif value < -9.0e17 then -999998L
    else scaled value

let textEngineMixedBidiSummaryBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let mutable checksum =
        int64 shaped.Runs.Length * 1000000L
        + int64 shaped.PrefixAdvances.Length * 10000L
        + scaledOrSentinel shaped.TotalAdvance
    let mutable runIndex = 0
    let mutable rest = shaped.Runs
    while not rest.IsEmpty do
        let run = rest.Head
        checksum <- checksum + int64 (runIndex + 1) * int64 (run.Glyphs.Length + 1) * 101L
        checksum <- checksum + if run.Direction = Rbt.Shaper.Shaper.RightToLeft then 70000000L else 30000000L
        let mutable glyphIndex = 0
        while glyphIndex < run.Glyphs.Length do
            let glyph = run.Glyphs.[glyphIndex]
            checksum <-
                checksum
                + int64 (glyph.GlyphId + 1) * 3L
                + int64 (glyph.Cluster + 1) * 5L
                + scaledOrSentinel glyph.X * 7L
                + scaledOrSentinel glyph.XAdv * 11L
            glyphIndex <- glyphIndex + 1
        runIndex <- runIndex + 1
        rest <- rest.Tail
    checksum

let textEngineMixedBidiHeaderBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    int64 shaped.Runs.Length * 1000000L
    + int64 shaped.PrefixAdvances.Length * 10000L
    + scaledOrSentinel shaped.TotalAdvance

let textEngineListLengthProbeBench (_iterations: int) =
    let runs: Engine.GlyphRun list =
        [ { FontSize = 11.0; Glyphs = [||]; Direction = Rbt.Shaper.Shaper.LeftToRight }
          { FontSize = 11.0; Glyphs = [||]; Direction = Rbt.Shaper.Shaper.RightToLeft }
          { FontSize = 11.0; Glyphs = [||]; Direction = Rbt.Shaper.Shaper.LeftToRight } ]
    int64 runs.Length

let textEngineMixedBidiRunCountLengthProbeBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    int64 shaped.Runs.Length

let textEngineMixedBidiRunCountManualProbeBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let mutable count = 0L
    let mutable rest = shaped.Runs
    while not rest.IsEmpty do
        count <- count + 1L
        rest <- rest.Tail
    count

let textEngineMixedBidiTotalProbeBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    scaledOrSentinel shaped.TotalAdvance

let textEngineMixedBidiPrefixBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let mutable checksum = int64 shaped.PrefixAdvances.Length * 1000000L
    let mutable i = 0
    while i < shaped.PrefixAdvances.Length do
        let value = shaped.PrefixAdvances.[i]
        let scaledValue =
            if value <> value then -999999L
            elif value > 1.0e100 then 999999L
            elif value < -1.0e100 then -999998L
            else scaled value
        checksum <- checksum + int64 (i + 1) * scaledValue
        i <- i + 1
    checksum

let textEngineMixedBidiPrefixAtBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let value = shaped.PrefixAdvances.[iterations - 1]
    if value <> value then -999999L
    elif value > 1.0e100 then 999999L
    elif value < -1.0e100 then -999998L
    else scaled value

let private pack4 a b c d =
    a * 1000000000L + b * 1000000L + c * 1000L + d

let textEngineMixedBidiPrefixFirst4Bench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    pack4
        (scaledOrSentinel shaped.PrefixAdvances.[0])
        (scaledOrSentinel shaped.PrefixAdvances.[1])
        (scaledOrSentinel shaped.PrefixAdvances.[2])
        (scaledOrSentinel shaped.PrefixAdvances.[3])

let textEngineFloatArrayMaxProbeBench (_iterations: int) =
    let values = Array.zeroCreate<float> 4
    let zero = float 0
    for i in 0 .. values.Length - 1 do
        values.[i] <- zero
    values.[1] <- max values.[1] 5.6
    let mutable current = zero
    for i in 0 .. values.Length - 1 do
        current <- max current values.[i]
        values.[i] <- current
    pack4
        (scaledOrSentinel values.[0])
        (scaledOrSentinel values.[1])
        (scaledOrSentinel values.[2])
        (scaledOrSentinel values.[3])

let textEngineFloatRecordProbeBench (_iterations: int) =
    let value = 5.6
    let record = { A = value; B = 0.0 }
    pack4 (scaledGuarded record.A) (scaledGuarded record.B) 0L 0L

let textEnginePositionedGlyphFloatProbeBench (_iterations: int) =
    let glyph: Engine.PositionedGlyph =
        { GlyphId = 1
          X = 2.25
          Y = 0.0
          XAdv = 5.6
          Cluster = 0 }
    pack4
        (scaledGuarded glyph.X)
        (scaledGuarded glyph.Y)
        (scaledGuarded glyph.XAdv)
        (int64 glyph.Cluster)

let textEngineFloatAccumProbeBench (_iterations: int) =
    let mutable total = 0.0
    total <- total + 5.973
    total <- total + 6.05
    total <- total + 5.28
    total <- total + 6.05
    scaledGuarded total

let textEngineFloatAccumLoopProbeBench (_iterations: int) =
    let values = [| 5.973; 6.05; 5.28; 6.05 |]
    let mutable total = 0.0
    for i in 0 .. values.Length - 1 do
        total <- total + values.[i]
    scaledGuarded total

let textEngineSyntheticPrefixFirst4Bench (_iterations: int) =
    let text = "abc \u05d0\u05d1\u05d2 123"
    let run0: Engine.GlyphRun =
        { FontSize = 11.0
          Glyphs =
            [| { GlyphId = 97; X = 0.0; Y = 0.0; XAdv = 5.973; Cluster = 0 }
               { GlyphId = 98; X = 5.973; Y = 0.0; XAdv = 6.05; Cluster = 1 }
               { GlyphId = 99; X = 12.023; Y = 0.0; XAdv = 5.28; Cluster = 2 }
               { GlyphId = 32; X = 17.303; Y = 0.0; XAdv = 6.05; Cluster = 3 } |]
          Direction = Rbt.Shaper.Shaper.LeftToRight }
    let run1: Engine.GlyphRun =
        { FontSize = 11.0
          Glyphs =
            [| { GlyphId = 49; X = 23.353; Y = 0.0; XAdv = 5.665; Cluster = 0 }
               { GlyphId = 50; X = 29.018; Y = 0.0; XAdv = 5.742; Cluster = 1 }
               { GlyphId = 51; X = 34.76; Y = 0.0; XAdv = 5.819; Cluster = 2 } |]
          Direction = Rbt.Shaper.Shaper.LeftToRight }
    let run2: Engine.GlyphRun =
        { FontSize = 11.0
          Glyphs =
            [| { GlyphId = 32; X = 40.579; Y = 0.0; XAdv = 6.05; Cluster = 3 }
               { GlyphId = 0; X = 46.629; Y = 0.0; XAdv = 5.28; Cluster = 2 }
               { GlyphId = 0; X = 51.909; Y = 0.0; XAdv = 5.28; Cluster = 1 }
               { GlyphId = 0; X = 57.189; Y = 0.0; XAdv = 5.28; Cluster = 0 } |]
          Direction = Rbt.Shaper.Shaper.RightToLeft }
    let shaped: Engine.ShapedText =
        { Text = text
          FontSize = 11.0
          Runs = [run0; run1; run2]
          PrefixAdvances = [||]
          TotalAdvance = 0.0 }
    let prefixes =
        let local = Array.zeroCreate<float> (text.Length + 1)
        let zero = float 0
        for i in 0 .. local.Length - 1 do
            local.[i] <- zero
        let mutable total = zero
        for run in shaped.Runs do
            for index in 0 .. run.Glyphs.Length - 1 do
                let glyph = run.Glyphs.[index]
                let nextCluster =
                    if index + 1 < run.Glyphs.Length then run.Glyphs.[index + 1].Cluster
                    else text.Length
                let startCluster = max 0 (min text.Length glyph.Cluster)
                let endCluster = max startCluster (min text.Length nextCluster)
                let span = endCluster - startCluster
                if span <= 1 then
                    total <- total + glyph.XAdv
                    local.[endCluster] <- max local.[endCluster] total
                else
                    let perStep = glyph.XAdv / float span
                    for step in 1 .. span do
                        let pos = startCluster + step
                        let advanceAtPos = total + perStep * float step
                        local.[pos] <- max local.[pos] advanceAtPos
                    total <- total + glyph.XAdv
        let mutable current = zero
        for i in 0 .. local.Length - 1 do
            current <- max current local.[i]
            local.[i] <- current
        local
    pack4
        (scaledGuarded prefixes.[0])
        (scaledGuarded prefixes.[1])
        (scaledGuarded prefixes.[2])
        (scaledGuarded prefixes.[3])

let textEngineMixedBidiPrefixFirstBadBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let mutable result = 0L
    let mutable i = 0
    while result = 0L && i < shaped.PrefixAdvances.Length do
        let value = shaped.PrefixAdvances.[i]
        if value = value && value <= 1.0e100 && value >= -1.0e100 then
            let scaledValue = scaled value
            if scaledValue = System.Int64.MinValue then
                result <- int64 (i + 1)
        i <- i + 1
    result

let textEngineMixedBidiRunDetailBench (iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let runIndex = iterations - 1
    let mutable rest = shaped.Runs
    let mutable i = 0
    while i < runIndex do
        rest <- rest.Tail
        i <- i + 1
    let run = rest.Head
    let mutable checksum =
        (if run.Direction = Rbt.Shaper.Shaper.RightToLeft then 70000000L else 30000000L)
        + int64 run.Glyphs.Length * 100000L
    let mutable glyphIndex = 0
    while glyphIndex < run.Glyphs.Length do
        let glyph = run.Glyphs.[glyphIndex]
        checksum <-
            checksum
            + int64 (glyphIndex + 1) * 1000000000L
            + int64 (glyph.GlyphId + 1) * 1000000L
            + int64 (glyph.Cluster + 1) * 10000L
            + scaledOrSentinel glyph.X * 100L
            + scaledOrSentinel glyph.XAdv
        glyphIndex <- glyphIndex + 1
    checksum

let textEngineMixedBidiRunDetailAfterWarmBench (iterations: int) =
    textEngineMixedBidiSummaryBench iterations |> ignore
    textEngineMixedBidiHeaderBench iterations |> ignore
    textEngineMixedBidiRunDetailBench iterations

let textEngineMixedBidiRunDetailAfterFullWarmClearShaperBench (iterations: int) =
    textEngineClearCachesProbeBench iterations |> ignore
    textEngineFontMetricsProbeBench iterations |> ignore
    textEngineShapeOnlyAsciiBench iterations |> ignore
    textEngineMeasureAsciiBench iterations |> ignore
    textEngineFloatScaleProbeBench iterations |> ignore
    textEngineMixedBidiSummaryBench iterations |> ignore
    textEngineMixedBidiHeaderBench iterations |> ignore
    ()
    textEngineMixedBidiRunDetailBench iterations

let textEngineMixedBidiClustersBench (_iterations: int) =
    Engine.clearCaches ()
    let font = textAsciiFontA ()
    let shaped = Engine.shapeText font 11.0 mixedBidiInputs.[0]
    let mutable checksum = 0L
    let mutable rest = shaped.Runs
    while not rest.IsEmpty do
        let run = rest.Head
        let mutable i = 0
        while i < run.Glyphs.Length do
            checksum <- checksum * 10L + int64 (run.Glyphs.[i].Cluster + 1)
            i <- i + 1
        rest <- rest.Tail
    checksum

let textEngineShaperRtlClustersBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 32; 0x05d2; 0x05d1; 0x05d0 |]
            Rbt.Shaper.Shaper.RightToLeft
    let mutable checksum = int64 shaped.Glyphs.Length
    let mutable i = 0
    while i < shaped.Glyphs.Length do
        checksum <- checksum * 10L + int64 (shaped.Glyphs.[i].Cluster + 1)
        i <- i + 1
    checksum

let textEngineShaperLtrMixedTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 97; 98; 99; 32 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineShaperDigitsTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 49; 50; 51 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineShaperRtlMixedTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 32; 0x05d2; 0x05d1; 0x05d0 |]
            Rbt.Shaper.Shaper.RightToLeft
    int64 shaped.TotalXAdvance

let textEngineShaperHebrewLtrMixedTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 32; 0x05d2; 0x05d1; 0x05d0 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineShaperSpaceTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 32 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineShaperHebrewSingleTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 0x05d0 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineShaperSpaceHebrewTotalBench (_iterations: int) =
    let font = parsedAsciiFontA ()
    let shaped =
        Rbt.Shaper.Shaper.shapeCodepoints
            font
            Rbt.Shaper.Shaper.ShaperConfig.defaults
            [| 32; 0x05d0 |]
            Rbt.Shaper.Shaper.LeftToRight
    int64 shaped.TotalXAdvance

let textEngineFSharpConstructsProbeBench (_iterations: int) =
    let values = [| 1; 2; 3; 4; 5 |]
    System.Array.Copy(values, 1, values, 2, 3)
    let copied = Array.zeroCreate<int> 4
    Array.blit values 1 copied 0 4
    let flags =
        Rbt.Shaper.OpenType.Types.LookupFlags.IgnoreMarks
        ||| Rbt.Shaper.OpenType.Types.LookupFlags.IgnoreBaseGlyphs
    let hasMarks = flags.HasFlag(Rbt.Shaper.OpenType.Types.LookupFlags.IgnoreMarks)
    let hasLigatures = flags.HasFlag(Rbt.Shaper.OpenType.Types.LookupFlags.IgnoreLigatures)
    let maybe = Some copied.[0]
    let distinct =
        [copied.[0]; copied.[1]; copied.[2]; copied.[3]; copied.[0]]
        |> Seq.distinct
        |> List.ofSeq
    let mutable checksum =
        if hasMarks then 100000000L else 0L
    checksum <- checksum + if hasLigatures then 10000000L else 0L
    checksum <- checksum + if Option.isSome maybe then 1000000L else 0L
    checksum <- checksum + int64 distinct.Length * 100000L
    let mutable i = 0
    while i < values.Length do
        checksum <- checksum + int64 values.[i] * int64 (i + 1) * 100L
        i <- i + 1
    i <- 0
    while i < copied.Length do
        checksum <- checksum + int64 copied.[i] * int64 (i + 1)
        i <- i + 1
    checksum

let textEngineShaperScriptProbeBench (_iterations: int) =
    let tagScore (tag: Rbt.Shaper.OpenType.Types.Tag) =
        if tag = Rbt.Shaper.OpenType.Types.Features.init then 1003L
        else 0L

    let hasFeature
        (features: Set<Rbt.Shaper.OpenType.Types.Tag>)
        (tag: Rbt.Shaper.OpenType.Types.Tag)
        =
        if Set.contains tag features then 1L else 0L

    let optionScore (value: uint32 option) =
        match value with
        | Some n -> int64 n
        | None -> -1L

    let arabicBuffer =
        Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
    let arabicForms = Rbt.Shaper.Shapers.Arabic.analyzeJoining arabicBuffer
    Rbt.Shaper.Shapers.Arabic.preProcess arabicBuffer

    let hangulBuffer =
        Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x1100; 0x1161; 0x11A8 |]
    Rbt.Shaper.Shapers.Hangul.preProcess hangulBuffer
    Rbt.Shaper.Shapers.Hangul.postProcess hangulBuffer

    let indicBuffer =
        Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0915; 0x094D; 0x0937 |]
    Rbt.Shaper.Shapers.Indic.preProcess indicBuffer
    Rbt.Shaper.Shapers.Indic.postProcess indicBuffer

    let thaiBuffer =
        Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0E01; 0x0E34; 0x0E48 |]
    Rbt.Shaper.Shapers.Thai.preProcess thaiBuffer
    Rbt.Shaper.Shapers.Thai.postProcess thaiBuffer

    let arabicFeatures = Rbt.Shaper.Shapers.Arabic.getFeatures ()
    let hangulFeatures = Rbt.Shaper.Shapers.Hangul.getFeatures ()
    let indicFeatures = Rbt.Shaper.Shapers.Indic.getFeatures ()
    let thaiFeatures = Rbt.Shaper.Shapers.Thai.getFeatures ()
    let arabicScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0628\u0627"
    let devanagariScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0915\u094D"
    let thaiScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0E01\u0E48"

    let mutable checksum =
        int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType 0x0628u)) * 1000000000000L
        + int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType 0x0627u)) * 10000000000L
        + int64 arabicForms.Length * 100000000L
        + int64 (int arabicForms.[0]) * 1000000L
        + int64 (int arabicForms.[1]) * 10000L
        + tagScore (Rbt.Shaper.Shapers.Arabic.getPositionalFeature Rbt.Shaper.Shapers.Arabic.PositionalForm.Initial)

    checksum <-
        checksum
        + int64 (int (Rbt.Shaper.Shapers.Hangul.getJamoType 0x1100u)) * 97L
        + int64 (int (Rbt.Shaper.Shapers.Hangul.getJamoType 0x1161u)) * 101L
        + optionScore (Rbt.Shaper.Shapers.Hangul.composeJamo 0x1100u 0x1161u (Some 0x11A8u)) * 103L
        + optionScore (Rbt.Shaper.Shapers.Hangul.composeJamo 0x0041u 0x1161u None) * 107L

    checksum <-
        checksum
        + int64 (int (Rbt.Shaper.Shapers.Indic.getIndicCategory devanagariScript 0x0915u)) * 109L
        + int64 (int (Rbt.Shaper.Shapers.Indic.getIndicCategory devanagariScript 0x094Du)) * 113L
        + int64 (int (Rbt.Shaper.Shapers.Thai.getThaiCategory 0x0E01u)) * 127L
        + int64 (int (Rbt.Shaper.Shapers.Thai.getThaiCategory 0x0E48u)) * 131L

    checksum <-
        checksum
        + (if Rbt.Shaper.Unicode.Scripts.getScriptTag arabicScript = Rbt.Shaper.Unicode.Scripts.getScriptTag devanagariScript then 0L else 137L)
        + (if Rbt.Shaper.Unicode.Scripts.getScriptTag thaiScript = Rbt.Shaper.Unicode.Scripts.getScriptTag thaiScript then 139L else 0L)
        + int64 (int (Rbt.Shaper.Unicode.Scripts.getDirection arabicScript)) * 149L
        + (if Rbt.Shaper.Unicode.Scripts.isComplexScript thaiScript then 151L else 0L)
        + int64 (int (Rbt.Shaper.Unicode.Scripts.detectScript "\u0628\u0627 abc")) * 157L

    checksum <-
        checksum
        + hasFeature arabicFeatures Rbt.Shaper.OpenType.Types.Features.init * 163L
        + hasFeature arabicFeatures Rbt.Shaper.OpenType.Types.Features.medi * 167L
        + hasFeature hangulFeatures Rbt.Shaper.OpenType.Types.Features.locl * 173L
        + hasFeature indicFeatures Rbt.Shaper.OpenType.Types.Features.mark * 179L
        + hasFeature thaiFeatures Rbt.Shaper.OpenType.Types.Features.mark * 181L
        + int64 arabicBuffer.Length * 191L
        + int64 hangulBuffer.Length * 193L
        + int64 indicBuffer.Length * 197L
        + int64 thaiBuffer.Length * 199L

    checksum

let textEngineShaperScriptScalarProbeBench (selector: int) =
    match selector with
    | 1 ->
        let arabicScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0628\u0627"
        let devanagariScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0915\u094D"
        int64 (int arabicScript) * 1000L + int64 (int devanagariScript)
    | 2 ->
        let arabicScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0628\u0627"
        let devanagariScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0915\u094D"
        let arabicTag = Rbt.Shaper.Unicode.Scripts.getScriptTag arabicScript
        let devanagariTag = Rbt.Shaper.Unicode.Scripts.getScriptTag devanagariScript
        let same = arabicTag = devanagariTag
        (if same then 1L else 2L)
        + int64 (int (Rbt.Shaper.Unicode.Scripts.getDirection arabicScript)) * 10L
    | 3 ->
        let arabicFeatures = Rbt.Shaper.Shapers.Arabic.getFeatures ()
        let hangulFeatures = Rbt.Shaper.Shapers.Hangul.getFeatures ()
        (if Set.contains Rbt.Shaper.OpenType.Types.Features.init arabicFeatures then 100L else 0L)
        + (if Set.contains Rbt.Shaper.OpenType.Types.Features.locl hangulFeatures then 10L else 0L)
    | 4 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let forms = Rbt.Shaper.Shapers.Arabic.analyzeJoining arabicBuffer
        int64 forms.Length * 100L + int64 (int forms.[0]) * 10L + int64 (int forms.[1])
    | 5 ->
        let composed = Rbt.Shaper.Shapers.Hangul.composeJamo 0x1100u 0x1161u (Some 0x11A8u)
        match composed with
        | Some n -> int64 n
        | None -> -1L
    | 6 ->
        int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType 0x0628u)) * 100L
        + int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType 0x0627u))
    | 7 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        int64 arabicBuffer.Length * 1000000L
        + int64 arabicBuffer.Info.[0].Codepoint * 1000L
        + int64 arabicBuffer.Info.[1].Codepoint
    | 8 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[0].Codepoint)) * 100L
        + int64 (int (Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[1].Codepoint))
    | 9 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        int64 joiningTypes.Length * 10000L
        + int64 (int joiningTypes.[0]) * 100L
        + int64 (int joiningTypes.[1])
    | 10 ->
        let joinsFromNext jt =
            match jt with
            | Rbt.Shaper.Shapers.Arabic.JoiningType.DualJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.JoinCausing -> true
            | _ -> false
        if joinsFromNext Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining then 1L else 0L
    | 11 ->
        match Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining with
        | Rbt.Shaper.Shapers.Arabic.JoiningType.DualJoining
        | Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining
        | Rbt.Shaper.Shapers.Arabic.JoiningType.JoinCausing -> 1L
        | _ -> 0L
    | 12 ->
        let joinsFromNext jt =
            match jt with
            | Rbt.Shaper.Shapers.Arabic.JoiningType.DualJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.JoinCausing -> true
            | _ -> false
        let maybe = Some Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining
        let nextJoins = maybe |> Option.map joinsFromNext |> Option.defaultValue false
        if nextJoins then 1L else 0L
    | 13 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let findNextJoining i =
            let mutable j = i + 1
            while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
                j <- j + 1
            if j < arabicBuffer.Length then Some joiningTypes.[j] else None
        if Option.isSome (findNextJoining 0) then 1L else 0L
    | 14 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let findNextJoining i =
            let mutable j = i + 1
            while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
                j <- j + 1
            if j < arabicBuffer.Length then Some joiningTypes.[j] else None
        match findNextJoining 0 with
        | Some jt -> 100L + int64 (int jt)
        | None -> 0L
    | 15 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let mutable j = 0 + 1
        while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
            j <- j + 1
        int64 j * 100L + int64 (int joiningTypes.[j])
    | 16 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let findNextIndex i =
            let mutable j = i + 1
            while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
                j <- j + 1
            j
        let j = findNextIndex 0
        int64 j * 100L + int64 (int joiningTypes.[j])
    | 17 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let findNextValue i =
            let mutable j = i + 1
            while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
                j <- j + 1
            joiningTypes.[j]
        100L + int64 (int (findNextValue 0))
    | 18 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let joiningTypes =
            Array.init arabicBuffer.Length (fun i ->
                Rbt.Shaper.Shapers.Arabic.getJoiningType arabicBuffer.Info.[i].Codepoint)
        let findNextJoining i =
            let mutable j = i + 1
            while j < arabicBuffer.Length && joiningTypes.[j] = Rbt.Shaper.Shapers.Arabic.JoiningType.Transparent do
                j <- j + 1
            if j < arabicBuffer.Length then Some joiningTypes.[j] else None
        let joinsFromNext jt =
            match jt with
            | Rbt.Shaper.Shapers.Arabic.JoiningType.DualJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.RightJoining
            | Rbt.Shaper.Shapers.Arabic.JoiningType.JoinCausing -> true
            | _ -> false
        let nextJoins = findNextJoining 0 |> Option.map joinsFromNext |> Option.defaultValue false
        if nextJoins then 1L else 0L
    | 19 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let forms = Rbt.Shaper.Shapers.Arabic.analyzeJoining arabicBuffer
        Rbt.Shaper.Shapers.Arabic.preProcess arabicBuffer
        int64 arabicBuffer.Length * 1000000L
        + int64 forms.Length * 10000L
        + int64 (int forms.[0]) * 100L
        + int64 (int forms.[1])
    | 20 ->
        let optionScore (value: uint32 option) =
            match value with
            | Some n -> int64 n
            | None -> -1L
        let hangulBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x1100; 0x1161; 0x11A8 |]
        Rbt.Shaper.Shapers.Hangul.preProcess hangulBuffer
        Rbt.Shaper.Shapers.Hangul.postProcess hangulBuffer
        int64 hangulBuffer.Length * 1000000L
        + int64 (int (Rbt.Shaper.Shapers.Hangul.getJamoType 0x1100u)) * 10000L
        + optionScore (Rbt.Shaper.Shapers.Hangul.composeJamo 0x1100u 0x1161u (Some 0x11A8u))
        + optionScore (Rbt.Shaper.Shapers.Hangul.composeJamo 0x0041u 0x1161u None) * 10L
    | 21 ->
        let indicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0915; 0x094D; 0x0937 |]
        Rbt.Shaper.Shapers.Indic.preProcess indicBuffer
        Rbt.Shaper.Shapers.Indic.postProcess indicBuffer
        let script = Rbt.Shaper.Unicode.Scripts.detectScript "\u0915\u094D"
        int64 indicBuffer.Length * 1000000L
        + int64 (int (Rbt.Shaper.Shapers.Indic.getIndicCategory script 0x0915u)) * 1000L
        + int64 (int (Rbt.Shaper.Shapers.Indic.getIndicCategory script 0x094Du))
    | 22 ->
        let thaiBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0E01; 0x0E34; 0x0E48 |]
        Rbt.Shaper.Shapers.Thai.preProcess thaiBuffer
        Rbt.Shaper.Shapers.Thai.postProcess thaiBuffer
        int64 thaiBuffer.Length * 1000000L
        + int64 (int (Rbt.Shaper.Shapers.Thai.getThaiCategory 0x0E01u)) * 1000L
        + int64 (int (Rbt.Shaper.Shapers.Thai.getThaiCategory 0x0E48u))
    | 23 ->
        let hasFeature
            (features: Set<Rbt.Shaper.OpenType.Types.Tag>)
            (tag: Rbt.Shaper.OpenType.Types.Tag)
            =
            if Set.contains tag features then 1L else 0L
        let arabicFeatures = Rbt.Shaper.Shapers.Arabic.getFeatures ()
        let hangulFeatures = Rbt.Shaper.Shapers.Hangul.getFeatures ()
        let indicFeatures = Rbt.Shaper.Shapers.Indic.getFeatures ()
        let thaiFeatures = Rbt.Shaper.Shapers.Thai.getFeatures ()
        hasFeature arabicFeatures Rbt.Shaper.OpenType.Types.Features.init * 1000L
        + hasFeature arabicFeatures Rbt.Shaper.OpenType.Types.Features.medi * 100L
        + hasFeature hangulFeatures Rbt.Shaper.OpenType.Types.Features.locl * 10L
        + hasFeature indicFeatures Rbt.Shaper.OpenType.Types.Features.mark * 3L
        + hasFeature thaiFeatures Rbt.Shaper.OpenType.Types.Features.mark
    | 24 ->
        let arabicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0628; 0x0627; 0x0644 |]
        let hangulBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x1100; 0x1161; 0x11A8 |]
        let indicBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0915; 0x094D; 0x0937 |]
        let thaiBuffer =
            Rbt.Shaper.Pipeline.Buffer.GlyphBuffer.fromCodepoints [| 0x0E01; 0x0E34; 0x0E48 |]
        Rbt.Shaper.Shapers.Arabic.preProcess arabicBuffer
        Rbt.Shaper.Shapers.Hangul.preProcess hangulBuffer
        Rbt.Shaper.Shapers.Hangul.postProcess hangulBuffer
        Rbt.Shaper.Shapers.Indic.preProcess indicBuffer
        Rbt.Shaper.Shapers.Indic.postProcess indicBuffer
        Rbt.Shaper.Shapers.Thai.preProcess thaiBuffer
        Rbt.Shaper.Shapers.Thai.postProcess thaiBuffer
        int64 arabicBuffer.Length * 1000000L
        + int64 hangulBuffer.Length * 10000L
        + int64 indicBuffer.Length * 100L
        + int64 thaiBuffer.Length
    | 25 ->
        let tagScore (tag: Rbt.Shaper.OpenType.Types.Tag) =
            if tag = Rbt.Shaper.OpenType.Types.Features.init then 1003L else 0L
        tagScore (Rbt.Shaper.Shapers.Arabic.getPositionalFeature Rbt.Shaper.Shapers.Arabic.PositionalForm.Initial)
    | 26 ->
        let arabicScript = Rbt.Shaper.Unicode.Scripts.detectScript "\u0628\u0627"
        int64 (int (Rbt.Shaper.Unicode.Scripts.getDirection arabicScript))
    | _ ->
        -777L

let textEngineUnicodeCccProbeBench (_iterations: int) =
    int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0020) * 1000000L
    + int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x05d2) * 1000L
    + int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0300)

let textEngineUnicodeDecompositionProbeBench (_iterations: int) =
    let hebrew = Rbt.Unicode.Ucd.canonicalDecomposition 0x05d2
    let grave = Rbt.Unicode.Ucd.canonicalDecomposition 0x0300
    int64 hebrew.Length * 1000L + int64 grave.Length

let textEngineUnicodePublicApiProbeBench (_iterations: int) =
    let boolBit flag bit =
        if flag then bit else 0L
    let valueOptionOrMinusOne (value: int voption) =
        match value with
        | ValueSome n -> int64 n
        | ValueNone -> -1L
    let decompScore (values: int[]) =
        let mutable score = int64 values.Length
        let mutable i = 0
        while i < values.Length do
            score <- score * 1000003L + int64 values.[i]
            i <- i + 1
        score
    let mutable checksum = 0L
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0041))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0300))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.bidiClass 0x05D0))
    checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0300)
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0028))
    checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.bidiPairedBracket 0x0028)
    checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0028)
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.script 0x05D0))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.joiningType 0x0627))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.joiningGroup 0x0628))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.indicSyllabicCategory 0x0915))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.indicPositionalCategory 0x093F))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x0300))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.wordBreak 0x0041))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.sentenceBreak 0x002E))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.lineBreak 0x000A))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0x4E00))
    checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.verticalOrientation 0x0041))
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmoji 0x1F600) 11L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiPresentation 0x1F600) 13L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiModifier 0x1F3FB) 17L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiModifierBase 0x1F9D1) 19L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiComponent 0x200D) 23L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isExtendedPictographic 0x1F9D1) 29L
    checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfcQuickCheck 0x0041)) * 31L
    checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x00C0)) * 37L
    checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfkcQuickCheck 0x00A0)) * 41L
    checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfkdQuickCheck 0x00A0)) * 43L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isAlphabetic 0x0041) 47L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isWhiteSpace 0x0020) 53L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isDefaultIgnorable 0x00AD) 59L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isGraphemeBase 0x0041) 61L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isGraphemeExtend 0x0300) 67L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isBidiControl 0x202A) 71L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isJoinControl 0x200D) 73L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isIdStart 0x0041) 79L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isIdContinue 0x0030) 83L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isXidStart 0x0041) 89L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isXidContinue 0x0030) 97L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isMath 0x002B) 101L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isUppercase 0x0041) 103L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isLowercase 0x0061) 107L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isNoncharacter 0xFFFE) 109L
    checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isVariationSelector 0xFE00) 113L
    checksum <- checksum + decompScore (Rbt.Unicode.Ucd.canonicalDecomposition 0x00C0)
    checksum <- checksum + decompScore (Rbt.Unicode.Ucd.compatibilityDecomposition 0x00A0) * 3L
    checksum <- checksum + valueOptionOrMinusOne (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0300) * 5L
    checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0061) * 7L
    checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleLowercase 0x0041) * 11L
    checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleTitlecase 0x0061) * 13L
    checksum

let textEngineUnicodePublicApiGroupProbeBench (selector: int) =
    let boolBit flag bit =
        if flag then bit else 0L
    let valueOptionOrMinusOne (value: int voption) =
        match value with
        | ValueSome n -> int64 n
        | ValueNone -> -1L
    let decompScore (values: int[]) =
        let mutable score = int64 values.Length
        let mutable i = 0
        while i < values.Length do
            score <- score * 1000003L + int64 values.[i]
            i <- i + 1
        score
    match selector with
    | 0 ->
        let mutable checksum = 0L
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0041))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0300))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.bidiClass 0x05D0))
        checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0300)
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0028))
        checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.bidiPairedBracket 0x0028)
        checksum <- checksum * 97L + int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0028)
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.script 0x05D0))
        checksum
    | 1 ->
        let mutable checksum = 0L
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.joiningType 0x0627))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.joiningGroup 0x0628))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.indicSyllabicCategory 0x0915))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.indicPositionalCategory 0x093F))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x0300))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.wordBreak 0x0041))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.sentenceBreak 0x002E))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.lineBreak 0x000A))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0x4E00))
        checksum <- checksum * 97L + int64 (int (Rbt.Unicode.Ucd.verticalOrientation 0x0041))
        checksum
    | 2 ->
        let mutable checksum = 0L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmoji 0x1F600) 11L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiPresentation 0x1F600) 13L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiModifier 0x1F3FB) 17L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiModifierBase 0x1F9D1) 19L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isEmojiComponent 0x200D) 23L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isExtendedPictographic 0x1F9D1) 29L
        checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfcQuickCheck 0x0041)) * 31L
        checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x00C0)) * 37L
        checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfkcQuickCheck 0x00A0)) * 41L
        checksum <- checksum + int64 (int (Rbt.Unicode.Ucd.nfkdQuickCheck 0x00A0)) * 43L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isAlphabetic 0x0041) 47L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isWhiteSpace 0x0020) 53L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isDefaultIgnorable 0x00AD) 59L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isGraphemeBase 0x0041) 61L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isGraphemeExtend 0x0300) 67L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isBidiControl 0x202A) 71L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isJoinControl 0x200D) 73L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isIdStart 0x0041) 79L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isIdContinue 0x0030) 83L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isXidStart 0x0041) 89L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isXidContinue 0x0030) 97L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isMath 0x002B) 101L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isUppercase 0x0041) 103L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isLowercase 0x0061) 107L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isNoncharacter 0xFFFE) 109L
        checksum <- checksum + boolBit (Rbt.Unicode.Ucd.isVariationSelector 0xFE00) 113L
        checksum
    | _ ->
        let mutable checksum = 0L
        checksum <- checksum + decompScore (Rbt.Unicode.Ucd.canonicalDecomposition 0x00C0)
        checksum <- checksum + decompScore (Rbt.Unicode.Ucd.compatibilityDecomposition 0x00A0) * 3L
        checksum <- checksum + valueOptionOrMinusOne (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0300) * 5L
        checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0061) * 7L
        checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleLowercase 0x0041) * 11L
        checksum <- checksum + int64 (Rbt.Unicode.Ucd.simpleTitlecase 0x0061) * 13L
        checksum

let textEngineUnicodePublicApiScalarProbeBench (selector: int) =
    let valueOptionOrMinusOne (value: int voption) =
        match value with
        | ValueSome n -> int64 n
        | ValueNone -> -1L
    let decompScore (values: int[]) =
        let mutable score = int64 values.Length
        let mutable i = 0
        while i < values.Length do
            score <- score * 1000003L + int64 values.[i]
            i <- i + 1
        score
    match selector with
    | 0 -> decompScore (Rbt.Unicode.Ucd.canonicalDecomposition 0x00C0)
    | 1 -> decompScore (Rbt.Unicode.Ucd.compatibilityDecomposition 0x00A0)
    | 2 -> valueOptionOrMinusOne (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0300)
    | 3 -> int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0061)
    | 4 -> int64 (Rbt.Unicode.Ucd.simpleLowercase 0x0041)
    | _ -> int64 (Rbt.Unicode.Ucd.simpleTitlecase 0x0061)

let private unicodeMiniMix (checksum: int64) (value: int64) =
    let modulus = 1000000007L
    let normalized = (value % modulus + modulus) % modulus
    (checksum * 1009L + normalized + 17L) % modulus

let private unicodeMiniOptionValue (value: int voption) =
    match value with
    | ValueSome n -> int64 n + 1L
    | ValueNone -> 0L

let private unicodeMiniArrayScore (values: int[]) =
    let mutable score = int64 values.Length
    let mutable i = 0
    while i < values.Length do
        score <- unicodeMiniMix score (int64 values.[i])
        i <- i + 1
    score

let private unicodeMiniFailInt (actual: int) (expected: int) (weight: int) =
    if actual = expected then 0L else int64 weight

let private unicodeMiniFailBool actual expected weight =
    if actual = expected then 0L else int64 weight

let private unicodeMiniFailArray2 (values: int[]) expected0 expected1 weight =
    if values.Length <> 2 then
        int64 weight
    else
        unicodeMiniFailInt values.[0] expected0 weight
        + unicodeMiniFailInt values.[1] expected1 (weight + 1)

let private unicodeMiniFailEmptyArray (values: int[]) weight =
    if values.Length = 0 then 0L else int64 weight

let private unicodeMiniFailComposeSome (value: int voption) expected weight =
    match value with
    | ValueSome actual -> unicodeMiniFailInt actual expected weight
    | ValueNone -> int64 weight

let private unicodeMiniFailComposeNone (value: int voption) weight =
    match value with
    | ValueNone -> 0L
    | ValueSome _ -> int64 weight

let textEngineUnicodeMiniConformanceBench (_iterations: int) =
    let mutable checksum = 0L

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0061)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0030)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0020)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0028)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0029)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x002B)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0300)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0903)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x4E00)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0xFFFF)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x10000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x10FFFF)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x200D)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0xD800)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0xE000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x1F4A9)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x20000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x1D400)))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x05D0)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0627)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0030)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0660)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x000A)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0020)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x202A)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x2066)))

    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0041))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0300))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0327))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x094D))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0334))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0391)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0410)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0627)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0905)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x4E00)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0020)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0300)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x1D400)))

    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0028))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0029))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x003C))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0041))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0028)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0029)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.bidiPairedBracket 0x0028))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.joiningType 0x0627)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.joiningType 0x0628)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.joiningType 0x0041)))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x000D)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x000A)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x0300)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x200D)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x1F1E6)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.wordBreak 0x000D)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.sentenceBreak 0x000A)))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0x000A)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0x000D)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0x0020)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0x0041)))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0x4E00)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0xFF01)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.eastAsianWidth 0xFF61)))

    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isEmoji 0x1F600 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isEmojiPresentation 0x1F600 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isEmojiPresentation 0x0041 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isEmojiModifier 0x1F3FB then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isExtendedPictographic 0x1F9D1 then 1L else 0L)

    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isAlphabetic 0x0041 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isAlphabetic 0x0030 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isWhiteSpace 0x0020 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isWhiteSpace 0x0009 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isWhiteSpace 0x0041 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isDefaultIgnorable 0x00AD then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isIdStart 0x0041 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isIdContinue 0x0030 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isUppercase 0x0041 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isLowercase 0x0061 then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isNoncharacter 0xFFFE then 1L else 0L)
    checksum <- unicodeMiniMix checksum (if Rbt.Unicode.Ucd.isVariationSelector 0xFE00 then 1L else 0L)

    checksum <- unicodeMiniMix checksum (unicodeMiniArrayScore (Rbt.Unicode.Ucd.canonicalDecomposition 0x00C0))
    checksum <- unicodeMiniMix checksum (unicodeMiniArrayScore (Rbt.Unicode.Ucd.canonicalDecomposition 0x0041))
    checksum <- unicodeMiniMix checksum (unicodeMiniOptionValue (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0300))
    checksum <- unicodeMiniMix checksum (unicodeMiniOptionValue (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0041))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.nfcQuickCheck 0x0041)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x0340)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x00C0)))

    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0061))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.simpleLowercase 0x0041))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0041))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.simpleUppercase 0x0030))
    checksum <- unicodeMiniMix checksum (int64 (Rbt.Unicode.Ucd.simpleUppercase 0x00DF))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.verticalOrientation 0x0041)))

    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0x0000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.bidiClass 0x0000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x0000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.generalCategory 0xFFFF)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0xFFFF)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.script 0x10000)))
    checksum <- unicodeMiniMix checksum (int64 (int (Rbt.Unicode.Ucd.lineBreak 0x10FFFF)))
    checksum

let textEngineUnicodeMiniConformanceFailuresBench (_iterations: int) =
    let mutable failures = 0L

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0000)) (int Rbt.Unicode.GeneralCategory.Cc) 1
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0041)) (int Rbt.Unicode.GeneralCategory.Lu) 2
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0061)) (int Rbt.Unicode.GeneralCategory.Ll) 3
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0030)) (int Rbt.Unicode.GeneralCategory.Nd) 4
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0020)) (int Rbt.Unicode.GeneralCategory.Zs) 5
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0028)) (int Rbt.Unicode.GeneralCategory.Ps) 6
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0029)) (int Rbt.Unicode.GeneralCategory.Pe) 7
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x002B)) (int Rbt.Unicode.GeneralCategory.Sm) 8
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0300)) (int Rbt.Unicode.GeneralCategory.Mn) 9
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x0903)) (int Rbt.Unicode.GeneralCategory.Mc) 10
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x4E00)) (int Rbt.Unicode.GeneralCategory.Lo) 11
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0xFFFF)) (int Rbt.Unicode.GeneralCategory.Cn) 12
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x10000)) (int Rbt.Unicode.GeneralCategory.Lo) 13
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x10FFFF)) (int Rbt.Unicode.GeneralCategory.Cn) 14
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x200D)) (int Rbt.Unicode.GeneralCategory.Cf) 15
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0xD800)) (int Rbt.Unicode.GeneralCategory.Cs) 16
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0xE000)) (int Rbt.Unicode.GeneralCategory.Co) 17
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x1F4A9)) (int Rbt.Unicode.GeneralCategory.So) 18
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x20000)) (int Rbt.Unicode.GeneralCategory.Lo) 19
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.generalCategory 0x1D400)) (int Rbt.Unicode.GeneralCategory.Lu) 20

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x0041)) (int Rbt.Unicode.BidiClass.L) 21
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x05D0)) (int Rbt.Unicode.BidiClass.R) 22
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x0627)) (int Rbt.Unicode.BidiClass.AL) 23
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x0030)) (int Rbt.Unicode.BidiClass.EN) 24
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x0660)) (int Rbt.Unicode.BidiClass.AN) 25
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x000A)) (int Rbt.Unicode.BidiClass.B) 26
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x0020)) (int Rbt.Unicode.BidiClass.WS) 27
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x202A)) (int Rbt.Unicode.BidiClass.LRE) 28
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiClass 0x2066)) (int Rbt.Unicode.BidiClass.LRI) 29

    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0041) 0 30
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0300) 230 31
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0327) 202 32
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.canonicalCombiningClass 0x094D) 9 33
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.canonicalCombiningClass 0x0334) 1 34

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0041)) (int Rbt.Unicode.Script.Latin) 35
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0391)) (int Rbt.Unicode.Script.Greek) 36
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0410)) (int Rbt.Unicode.Script.Cyrillic) 37
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0627)) (int Rbt.Unicode.Script.Arabic) 38
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0905)) (int Rbt.Unicode.Script.Devanagari) 39
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x4E00)) (int Rbt.Unicode.Script.Han) 40
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0020)) (int Rbt.Unicode.Script.Common) 41
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x0300)) (int Rbt.Unicode.Script.Inherited) 42
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.script 0x1D400)) (int Rbt.Unicode.Script.Common) 43

    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0028) 0x0029 44
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0029) 0x0028 45
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x003C) 0x003E 46
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.bidiMirroringGlyph 0x0041) 0x0041 47
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0028)) (int Rbt.Unicode.BidiPairedBracketType.Open) 48
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0029)) (int Rbt.Unicode.BidiPairedBracketType.Close) 49
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.bidiPairedBracketType 0x0041)) (int Rbt.Unicode.BidiPairedBracketType.None) 50
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.bidiPairedBracket 0x0028) 0x0029 51

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.joiningType 0x0627)) (int Rbt.Unicode.JoiningType.R) 52
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.joiningType 0x0628)) (int Rbt.Unicode.JoiningType.D) 53
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.joiningType 0x0041)) (int Rbt.Unicode.JoiningType.U) 54

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x000D)) (int Rbt.Unicode.GraphemeClusterBreak.CR) 55
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x000A)) (int Rbt.Unicode.GraphemeClusterBreak.LF) 56
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x0300)) (int Rbt.Unicode.GraphemeClusterBreak.Extend) 57
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x200D)) (int Rbt.Unicode.GraphemeClusterBreak.ZWJ) 58
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.graphemeClusterBreak 0x1F1E6)) (int Rbt.Unicode.GraphemeClusterBreak.Regional_Indicator) 59
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.wordBreak 0x000D)) (int Rbt.Unicode.WordBreak.CR) 60
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.sentenceBreak 0x000A)) (int Rbt.Unicode.SentenceBreak.LF) 61

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.lineBreak 0x000A)) (int Rbt.Unicode.LineBreak.LF) 62
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.lineBreak 0x000D)) (int Rbt.Unicode.LineBreak.CR) 63
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.lineBreak 0x0020)) (int Rbt.Unicode.LineBreak.SP) 64
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.lineBreak 0x0041)) (int Rbt.Unicode.LineBreak.AL) 65

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.eastAsianWidth 0x0041)) (int Rbt.Unicode.EastAsianWidth.Na) 66
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.eastAsianWidth 0x4E00)) (int Rbt.Unicode.EastAsianWidth.W) 67
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.eastAsianWidth 0xFF01)) (int Rbt.Unicode.EastAsianWidth.F) 68
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.eastAsianWidth 0xFF61)) (int Rbt.Unicode.EastAsianWidth.H) 69

    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isEmoji 0x1F600) true 70
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isEmojiPresentation 0x1F600) true 71
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isEmojiPresentation 0x0041) false 72
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isEmojiModifier 0x1F3FB) true 73
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isExtendedPictographic 0x1F9D1) true 74

    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isAlphabetic 0x0041) true 75
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isAlphabetic 0x0030) false 76
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isWhiteSpace 0x0020) true 77
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isWhiteSpace 0x0009) true 78
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isWhiteSpace 0x0041) false 79
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isDefaultIgnorable 0x00AD) true 80
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isIdStart 0x0041) true 81
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isIdContinue 0x0030) true 82
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isUppercase 0x0041) true 83
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isLowercase 0x0061) true 84
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isNoncharacter 0xFFFE) true 85
    failures <- failures + unicodeMiniFailBool (Rbt.Unicode.Ucd.isVariationSelector 0xFE00) true 86

    failures <- failures + unicodeMiniFailArray2 (Rbt.Unicode.Ucd.canonicalDecomposition 0x00C0) 0x0041 0x0300 87
    failures <- failures + unicodeMiniFailEmptyArray (Rbt.Unicode.Ucd.canonicalDecomposition 0x0041) 89
    failures <- failures + unicodeMiniFailComposeSome (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0300) 0x00C0 90
    failures <- failures + unicodeMiniFailComposeNone (Rbt.Unicode.Ucd.canonicalCompose 0x0041 0x0041) 91

    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.nfcQuickCheck 0x0041)) (int Rbt.Unicode.QuickCheckResult.Y) 92
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x0340)) (int Rbt.Unicode.QuickCheckResult.N) 93
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.nfdQuickCheck 0x00C0)) (int Rbt.Unicode.QuickCheckResult.N) 94

    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.simpleUppercase 0x0061) 0x0041 95
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.simpleLowercase 0x0041) 0x0061 96
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.simpleUppercase 0x0041) 0x0041 97
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.simpleUppercase 0x0030) 0x0030 98
    failures <- failures + unicodeMiniFailInt (Rbt.Unicode.Ucd.simpleUppercase 0x00DF) 0x00DF 99
    failures <- failures + unicodeMiniFailInt (int (Rbt.Unicode.Ucd.verticalOrientation 0x0041)) (int Rbt.Unicode.VerticalOrientation.R) 100
    failures

let textEngineBidiClassProbeBench (_iterations: int) =
    let classify cp =
        match Rbt.Bidi.CharData.bidiClassOf cp with
        | Rbt.Bidi.Types.L -> 1L
        | Rbt.Bidi.Types.R -> 2L
        | Rbt.Bidi.Types.AL -> 3L
        | Rbt.Bidi.Types.EN -> 4L
        | Rbt.Bidi.Types.WS -> 5L
        | Rbt.Bidi.Types.ON -> 6L
        | _ -> 99L
    classify 0x0041 * 1000000L
    + classify 0x05D0 * 10000L
    + classify 0x0031 * 100L
    + classify 0x0020

let textEngineBidiPublicHelpersProbeBench (_iterations: int) =
    let classScore cls =
        match cls with
        | Rbt.Bidi.Types.L -> 1L
        | Rbt.Bidi.Types.R -> 2L
        | Rbt.Bidi.Types.AL -> 3L
        | Rbt.Bidi.Types.EN -> 4L
        | Rbt.Bidi.Types.ON -> 5L
        | _ -> 9L
    let bracketScore cp =
        let bracketType, paired = Rbt.Bidi.CharData.bracketPairOf cp
        let bracketKind =
            match bracketType with
            | Rbt.Bidi.Types.Open -> 1L
            | Rbt.Bidi.Types.Close -> 2L
            | Rbt.Bidi.Types.NoBracket -> 3L
        bracketKind * 100000L + int64 paired
    let mirrorScore cp =
        match Rbt.Bidi.Mirroring.mirrorActionOf cp with
        | Rbt.Bidi.Types.NoMirror -> 0L
        | Rbt.Bidi.Types.MirrorTo mirrored -> int64 mirrored
    let chars: Rbt.Bidi.Types.BidiCharData array =
        [| { CodePoint = 0x0028
             OriginalClass = Rbt.Bidi.Types.ON
             CurrentClass = Rbt.Bidi.Types.ON
             Level = 0 }
           { CodePoint = 0x0041
             OriginalClass = Rbt.Bidi.Types.L
             CurrentClass = Rbt.Bidi.Types.L
             Level = 0 }
           { CodePoint = 0x0029
             OriginalClass = Rbt.Bidi.Types.ON
             CurrentClass = Rbt.Bidi.Types.ON
             Level = 0 } |]
    let indices = [| 0; 1; 2 |]
    let pairs = Rbt.Bidi.Brackets.findBracketPairs chars indices
    Rbt.Bidi.Brackets.resolveN0 chars indices pairs 0 Rbt.Bidi.Types.L
    let mutable checksum =
        classScore (Rbt.Bidi.CharData.bidiClassOf 0x0041) * 1000000000L
        + classScore (Rbt.Bidi.CharData.bidiClassOf 0x05D0) * 10000000L
        + bracketScore 0x0028 * 100L
        + bracketScore 0x0029
    checksum <- checksum + if Rbt.Bidi.Mirroring.isMirrored 0x0028 then 17L else 0L
    checksum <- checksum + mirrorScore 0x0028 * 19L
    checksum <- checksum + int64 pairs.Length * 23L
    let mutable i = 0
    while i < chars.Length do
        checksum <- checksum * 10L + classScore chars.[i].CurrentClass
        i <- i + 1
    checksum

let private runBidiMiniCase
    failureOnly
    (codePoints: int array)
    (direction: Rbt.Bidi.Types.ParagraphDirection)
    expectedParagraphLevel
    (expectedLevels: int array)
    (expectedReorder: int array)
    =
    let chars, result = Rbt.Bidi.Algorithm.resolveCoreFromCodePoints codePoints direction
    let mutable mismatches = 0L
    let mutable checksum =
        int64 result.ParagraphLevel * 1000003L
        + int64 result.Levels.Length * 10007L
        + int64 result.ReorderMap.Length * 1009L
        + int64 chars.Length * 101L
    if result.ParagraphLevel <> expectedParagraphLevel then
        mismatches <- mismatches + 1L
    if result.Levels.Length <> expectedLevels.Length then
        mismatches <- mismatches + 10L
    else
        let mutable i = 0
        while i < result.Levels.Length do
            checksum <- checksum * 31L + int64 (result.Levels.[i] + 1)
            if result.Levels.[i] <> expectedLevels.[i] then
                mismatches <- mismatches + int64 (i + 1) * 13L
            i <- i + 1
    if result.ReorderMap.Length <> expectedReorder.Length then
        mismatches <- mismatches + 100L
    else
        let mutable i = 0
        while i < result.ReorderMap.Length do
            checksum <- checksum * 37L + int64 (result.ReorderMap.[i] + 1)
            if result.ReorderMap.[i] <> expectedReorder.[i] then
                mismatches <- mismatches + int64 (i + 1) * 17L
            i <- i + 1
    let mutable i = 0
    while i < chars.Length do
        checksum <- checksum * 41L + int64 (chars.[i].Level + 1) * 3L + int64 (chars.[i].CodePoint + 1)
        i <- i + 1
    if failureOnly then
        mismatches
    else
        mismatches * 1000000000000000L + (checksum % 1000000000000000L)

let private scoreBidiMiniCase codePoints direction expectedParagraphLevel expectedLevels expectedReorder =
    runBidiMiniCase false codePoints direction expectedParagraphLevel expectedLevels expectedReorder

let private failBidiMiniCase codePoints direction expectedParagraphLevel expectedLevels expectedReorder =
    runBidiMiniCase true codePoints direction expectedParagraphLevel expectedLevels expectedReorder

let textEngineBidiMiniConformanceBench (_iterations: int) =
    let mutable checksum = 0L
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x0042; 0x0043 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 0 |] [| 0; 1; 2 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x05D0; 0x05D1; 0x05D2 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 1 |] [| 2; 1; 0 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x0020; 0x05D0; 0x05D1; 0x0020; 0x0031; 0x0032 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 1; 1; 2; 2 |] [| 0; 1; 5; 6; 4; 3; 2 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x0031; 0x0032; 0x0020; 0x05D0 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 2; 2; 1; 1 |] [| 4; 3; 0; 1; 2 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x05D0; 0x0020; 0x0028; 0x0041; 0x0042; 0x0029; 0x0020; 0x05D1 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 1; 2; 2; 1; 1; 1 |] [| 7; 6; 5; 3; 4; 2; 1; 0 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x2067; 0x05D0; 0x0031; 0x2069; 0x0042 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 2; 0; 0 |] [| 0; 1; 3; 2; 4; 5 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x202B; 0x0042; 0x0031; 0x202C; 0x0043 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 2; 2; 2; 0 |] [| 0; 1; 2; 3; 4; 5 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0627; 0x0020; 0x0031; 0x0032; 0x002C; 0x0033 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 2; 2; 2; 2 |] [| 2; 3; 4; 5; 1; 0 |]
    checksum <- checksum + scoreBidiMiniCase [| 0x0041; 0x1F600; 0x05D0; 0x0042 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 0 |] [| 0; 1; 2; 3 |]
    checksum

let textEngineBidiMiniConformanceFailuresBench (_iterations: int) =
    let mutable failures = 0L
    failures <- failures + failBidiMiniCase [| 0x0041; 0x0042; 0x0043 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 0 |] [| 0; 1; 2 |]
    failures <- failures + failBidiMiniCase [| 0x05D0; 0x05D1; 0x05D2 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 1 |] [| 2; 1; 0 |]
    failures <- failures + failBidiMiniCase [| 0x0041; 0x0020; 0x05D0; 0x05D1; 0x0020; 0x0031; 0x0032 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 1; 1; 2; 2 |] [| 0; 1; 5; 6; 4; 3; 2 |]
    failures <- failures + failBidiMiniCase [| 0x0041; 0x0031; 0x0032; 0x0020; 0x05D0 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 2; 2; 1; 1 |] [| 4; 3; 0; 1; 2 |]
    failures <- failures + failBidiMiniCase [| 0x05D0; 0x0020; 0x0028; 0x0041; 0x0042; 0x0029; 0x0020; 0x05D1 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 1; 2; 2; 1; 1; 1 |] [| 7; 6; 5; 3; 4; 2; 1; 0 |]
    failures <- failures + failBidiMiniCase [| 0x0041; 0x2067; 0x05D0; 0x0031; 0x2069; 0x0042 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 2; 0; 0 |] [| 0; 1; 3; 2; 4; 5 |]
    failures <- failures + failBidiMiniCase [| 0x0041; 0x202B; 0x0042; 0x0031; 0x202C; 0x0043 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 2; 2; 2; 0 |] [| 0; 1; 2; 3; 4; 5 |]
    failures <- failures + failBidiMiniCase [| 0x0627; 0x0020; 0x0031; 0x0032; 0x002C; 0x0033 |] Rbt.Bidi.Types.AutoLTR 1 [| 1; 1; 2; 2; 2; 2 |] [| 2; 3; 4; 5; 1; 0 |]
    failures <- failures + failBidiMiniCase [| 0x0041; 0x1F600; 0x05D0; 0x0042 |] Rbt.Bidi.Types.AutoLTR 0 [| 0; 0; 1; 0 |] [| 0; 1; 2; 3 |]
    failures

let private runBidiUcdSampleCase
    caseId
    failureOnly
    (codePoints: int array)
    (direction: Rbt.Bidi.Types.ParagraphDirection)
    expectedParagraphLevel
    (expectedLevels: int array)
    (expectedReorder: int array)
    =
    let (_chars, result) = Rbt.Bidi.Algorithm.resolveCoreFromCodePoints codePoints direction
    let mutable mismatches = 0L
    let mutable checksum =
        int64 caseId * 1000003L
        + int64 result.ParagraphLevel * 10007L
        + int64 result.Levels.Length * 1009L
        + int64 result.ReorderMap.Length * 101L
        + int64 codePoints.Length

    if expectedParagraphLevel >= 0 && result.ParagraphLevel <> expectedParagraphLevel then
        mismatches <- mismatches + int64 caseId * 3L + 1L

    if result.Levels.Length <> expectedLevels.Length then
        mismatches <- mismatches + int64 caseId * 5L + 2L
    else
        let mutable i = 0
        while i < result.Levels.Length do
            checksum <- checksum * 31L + int64 (result.Levels.[i] + 2) * 3L + int64 (expectedLevels.[i] + 2)
            if expectedLevels.[i] >= 0 && result.Levels.[i] <> expectedLevels.[i] then
                mismatches <- mismatches + int64 (caseId * 100 + i + 1)
            i <- i + 1

    let actualReorder = Array.zeroCreate<int> result.ReorderMap.Length
    let mutable actualLen = 0
    let mutable i = 0
    while i < result.ReorderMap.Length do
        let idx = result.ReorderMap.[i]
        if idx < expectedLevels.Length && expectedLevels.[idx] >= 0 then
            actualReorder.[actualLen] <- idx
            actualLen <- actualLen + 1
        i <- i + 1

    if actualLen <> expectedReorder.Length then
        mismatches <- mismatches + int64 caseId * 7L + 3L
    else
        let mutable j = 0
        while j < expectedReorder.Length do
            checksum <- checksum * 37L + int64 (actualReorder.[j] + 1) * 5L + int64 (expectedReorder.[j] + 1)
            if actualReorder.[j] <> expectedReorder.[j] then
                mismatches <- mismatches + int64 (caseId * 1000 + j + 1)
            j <- j + 1

    if failureOnly then
        mismatches
    else
        mismatches * 1000000000000000L + (checksum % 1000000000000000L)

let private scoreBidiUcdSampleCase caseId codePoints direction expectedParagraphLevel expectedLevels expectedReorder =
    runBidiUcdSampleCase caseId false codePoints direction expectedParagraphLevel expectedLevels expectedReorder

let private failBidiUcdSampleCase caseId codePoints direction expectedParagraphLevel expectedLevels expectedReorder =
    runBidiUcdSampleCase caseId true codePoints direction expectedParagraphLevel expectedLevels expectedReorder

let textEngineBidiUcdSampleConformanceBench (_iterations: int) =
    let mutable checksum = 0L
    checksum <- checksum + scoreBidiUcdSampleCase 1 [| 8234; 1488; 40; 1489; 8236; 8237; 41 |] Rbt.Bidi.Types.AutoLTR 1 [| -1; 3; 3; 3; -1; -1; 2 |] [| 3; 2; 1; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 2 [| 40; 41; 97; 40; 9856; 98; 41; 9857 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 3 [| 40; 40; 41; 1488; 9856; 41; 97 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 1; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 4 [| 1488; 40; 40; 97; 9856; 41; 9857; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 5 [| 40; 97; 9856; 98; 41; 91; 99; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    checksum <- checksum + scoreBidiUcdSampleCase 6 [| 40; 1488; 9856; 91; 93; 41; 1489 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 7 [| 1488; 40; 97; 9856; 91; 98; 93; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 8 [| 97; 9856; 40; 91; 98; 41; 93; 1488 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 1 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    checksum <- checksum + scoreBidiUcdSampleCase 9 [| 40; 9856; 1488; 9857; 40; 9858; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 10 [| 91; 40; 1488; 9856; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4 |]
    checksum <- checksum + scoreBidiUcdSampleCase 11 [| 97; 40; 91; 1488; 9856; 98; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 12 [| 9856; 41; 9857; 97; 40; 41; 98 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 13 [| 1488; 40; 41; 97; 1489; 41; 98 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 14 [| 97; 40; 9856; 98; 1488; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 15 [| 9856; 40; 9857; 1488; 40; 41; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 16 [| 9856; 40; 40; 41; 1488; 9857; 97; 40; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    checksum <- checksum + scoreBidiUcdSampleCase 17 [| 97; 40; 40; 1488; 41; 98; 1489; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 18 [| 40; 40; 1488; 97; 91; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 19 [| 9856; 40; 1488; 9857; 40; 91; 9858; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    checksum <- checksum + scoreBidiUcdSampleCase 20 [| 40; 40; 91; 97; 1488; 93; 98; 9856; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 21 [| 97; 40; 40; 91; 41; 93; 9856 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    checksum <- checksum + scoreBidiUcdSampleCase 22 [| 40; 40; 9856; 97; 1488; 91; 98; 41; 93 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 23 [| 97; 40; 1488; 98; 9856; 40; 91; 41; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    checksum <- checksum + scoreBidiUcdSampleCase 24 [| 40; 40; 1488; 91; 1489; 41; 1490; 93; 1491 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 25 [| 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1 |] [||]
    checksum <- checksum + scoreBidiUcdSampleCase 26 [| 8235; 32; 8234; 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1; 0; -1; -1 |] [| 1 |]
    checksum <- checksum + scoreBidiUcdSampleCase 27 [| 8238; 8237; 8234; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; -1; -1; 5 |] [| 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 28 [| 32; 8235; 1632; 8234 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 2; -1 |] [| 0; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 29 [| 1488; 8235; 8297; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; -1; 0; -1 |] [| 0; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 30 [| 8236; 65; 65; 8237 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 0; 0; -1 |] [| 1; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 31 [| 8234; 48; 33; 8234 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; -1 |] [| 1; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 32 [| 8237; 8235; 9; 768 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; -1; 1; 3 |] [| 3; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 33 [| 33; 8296; 9; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; -1 |] [| 0; 1; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 34 [| 32; 44; 8237; 768 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; -1; 2 |] [| 0; 1; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 35 [| 9; 8238; 32; 8294 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 0; 0 |] [| 0; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 36 [| 1488; 36; 65; 8235 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 0; 0; -1 |] [| 0; 1; 2 |]
    checksum <- checksum + scoreBidiUcdSampleCase 37 [| 8297; 8295; 8236; 32 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; -1; 1 |] [| 3; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 38 [| 8295; 8235; 8294; 8294 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; -1; 1; 1 |] [| 3; 2; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 39 [| 65; 1488; 8238; 36 |] Rbt.Bidi.Types.ForceRTL -1 [| 2; 1; -1; 3 |] [| 3; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 40 [| 8235; 44; 33; 8296 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 1; 1; 0 |] [| 2; 1; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 41 [| 8234; 33; 65; 43 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; 2 |] [| 1; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 42 [| 43; 44; 65; 8296 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; 0; 0 |] [| 0; 1; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 43 [| 8297; 43; 48; 1575 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; 1 |] [| 0; 1; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 44 [| 9; 1488; 8294; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 1; 0; 3 |] [| 0; 1; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 45 [| 1488; 36; 9; 1632 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 1; 0; 2 |] [| 1; 0; 2; 3 |]
    checksum <- checksum + scoreBidiUcdSampleCase 46 [| 9; 43; 1488; 48 |] Rbt.Bidi.Types.AutoLTR -1 [| 1; 1; 1; 2 |] [| 3; 2; 1; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 47 [| 1488; 1632; 768; 65 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 2; 2; 2 |] [| 1; 2; 3; 0 |]
    checksum <- checksum + scoreBidiUcdSampleCase 48 [| 33; 8296; 65; 8297; 8294; 65; 8297; 1488 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; 2; 1; 1; 2; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    checksum

let textEngineBidiUcdSampleConformanceFailuresBench (_iterations: int) =
    let mutable failures = 0L
    failures <- failures + failBidiUcdSampleCase 1 [| 8234; 1488; 40; 1489; 8236; 8237; 41 |] Rbt.Bidi.Types.AutoLTR 1 [| -1; 3; 3; 3; -1; -1; 2 |] [| 3; 2; 1; 6 |]
    failures <- failures + failBidiUcdSampleCase 2 [| 40; 41; 97; 40; 9856; 98; 41; 9857 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 3 [| 40; 40; 41; 1488; 9856; 41; 97 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 1; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    failures <- failures + failBidiUcdSampleCase 4 [| 1488; 40; 40; 97; 9856; 41; 9857; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 5 [| 40; 97; 9856; 98; 41; 91; 99; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    failures <- failures + failBidiUcdSampleCase 6 [| 40; 1488; 9856; 91; 93; 41; 1489 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 7 [| 1488; 40; 97; 9856; 91; 98; 93; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 8 [| 97; 9856; 40; 91; 98; 41; 93; 1488 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 1 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    failures <- failures + failBidiUcdSampleCase 9 [| 40; 9856; 1488; 9857; 40; 9858; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 10 [| 91; 40; 1488; 9856; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4 |]
    failures <- failures + failBidiUcdSampleCase 11 [| 97; 40; 91; 1488; 9856; 98; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 12 [| 9856; 41; 9857; 97; 40; 41; 98 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    failures <- failures + failBidiUcdSampleCase 13 [| 1488; 40; 41; 97; 1489; 41; 98 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 14 [| 97; 40; 9856; 98; 1488; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    failures <- failures + failBidiUcdSampleCase 15 [| 9856; 40; 9857; 1488; 40; 41; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 16 [| 9856; 40; 40; 41; 1488; 9857; 97; 40; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    failures <- failures + failBidiUcdSampleCase 17 [| 97; 40; 40; 1488; 41; 98; 1489; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 18 [| 40; 40; 1488; 97; 91; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    failures <- failures + failBidiUcdSampleCase 19 [| 9856; 40; 1488; 9857; 40; 91; 9858; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    failures <- failures + failBidiUcdSampleCase 20 [| 40; 40; 91; 97; 1488; 93; 98; 9856; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 21 [| 97; 40; 40; 91; 41; 93; 9856 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    failures <- failures + failBidiUcdSampleCase 22 [| 40; 40; 9856; 97; 1488; 91; 98; 41; 93 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 23 [| 97; 40; 1488; 98; 9856; 40; 91; 41; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    failures <- failures + failBidiUcdSampleCase 24 [| 40; 40; 1488; 91; 1489; 41; 1490; 93; 1491 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 25 [| 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1 |] [||]
    failures <- failures + failBidiUcdSampleCase 26 [| 8235; 32; 8234; 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1; 0; -1; -1 |] [| 1 |]
    failures <- failures + failBidiUcdSampleCase 27 [| 8238; 8237; 8234; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; -1; -1; 5 |] [| 3 |]
    failures <- failures + failBidiUcdSampleCase 28 [| 32; 8235; 1632; 8234 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 2; -1 |] [| 0; 2 |]
    failures <- failures + failBidiUcdSampleCase 29 [| 1488; 8235; 8297; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; -1; 0; -1 |] [| 0; 2 |]
    failures <- failures + failBidiUcdSampleCase 30 [| 8236; 65; 65; 8237 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 0; 0; -1 |] [| 1; 2 |]
    failures <- failures + failBidiUcdSampleCase 31 [| 8234; 48; 33; 8234 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; -1 |] [| 1; 2 |]
    failures <- failures + failBidiUcdSampleCase 32 [| 8237; 8235; 9; 768 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; -1; 1; 3 |] [| 3; 2 |]
    failures <- failures + failBidiUcdSampleCase 33 [| 33; 8296; 9; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; -1 |] [| 0; 1; 2 |]
    failures <- failures + failBidiUcdSampleCase 34 [| 32; 44; 8237; 768 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; -1; 2 |] [| 0; 1; 3 |]
    failures <- failures + failBidiUcdSampleCase 35 [| 9; 8238; 32; 8294 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 0; 0 |] [| 0; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 36 [| 1488; 36; 65; 8235 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 0; 0; -1 |] [| 0; 1; 2 |]
    failures <- failures + failBidiUcdSampleCase 37 [| 8297; 8295; 8236; 32 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; -1; 1 |] [| 3; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 38 [| 8295; 8235; 8294; 8294 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; -1; 1; 1 |] [| 3; 2; 0 |]
    failures <- failures + failBidiUcdSampleCase 39 [| 65; 1488; 8238; 36 |] Rbt.Bidi.Types.ForceRTL -1 [| 2; 1; -1; 3 |] [| 3; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 40 [| 8235; 44; 33; 8296 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 1; 1; 0 |] [| 2; 1; 3 |]
    failures <- failures + failBidiUcdSampleCase 41 [| 8234; 33; 65; 43 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; 2 |] [| 1; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 42 [| 43; 44; 65; 8296 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; 0; 0 |] [| 0; 1; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 43 [| 8297; 43; 48; 1575 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; 1 |] [| 0; 1; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 44 [| 9; 1488; 8294; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 1; 0; 3 |] [| 0; 1; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 45 [| 1488; 36; 9; 1632 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 1; 0; 2 |] [| 1; 0; 2; 3 |]
    failures <- failures + failBidiUcdSampleCase 46 [| 9; 43; 1488; 48 |] Rbt.Bidi.Types.AutoLTR -1 [| 1; 1; 1; 2 |] [| 3; 2; 1; 0 |]
    failures <- failures + failBidiUcdSampleCase 47 [| 1488; 1632; 768; 65 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 2; 2; 2 |] [| 1; 2; 3; 0 |]
    failures <- failures + failBidiUcdSampleCase 48 [| 33; 8296; 65; 8297; 8294; 65; 8297; 1488 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; 2; 1; 1; 2; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    failures

let textEngineBidiUcdSampleFirstFailureBench (_iterations: int) =
    let mutable first = 0L
    let check caseId codePoints direction expectedParagraphLevel expectedLevels expectedReorder =
        if first = 0L then
            let failure = failBidiUcdSampleCase caseId codePoints direction expectedParagraphLevel expectedLevels expectedReorder
            if failure <> 0L then
                first <- int64 caseId * 1000000L + failure
    check 1 [| 8234; 1488; 40; 1489; 8236; 8237; 41 |] Rbt.Bidi.Types.AutoLTR 1 [| -1; 3; 3; 3; -1; -1; 2 |] [| 3; 2; 1; 6 |]
    check 2 [| 40; 41; 97; 40; 9856; 98; 41; 9857 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    check 3 [| 40; 40; 41; 1488; 9856; 41; 97 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 1; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    check 4 [| 1488; 40; 40; 97; 9856; 41; 9857; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 5 [| 40; 97; 9856; 98; 41; 91; 99; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    check 6 [| 40; 1488; 9856; 91; 93; 41; 1489 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    check 7 [| 1488; 40; 97; 9856; 91; 98; 93; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 2; 2; 2; 2; 2; 1 |] [| 7; 2; 3; 4; 5; 6; 1; 0 |]
    check 8 [| 97; 9856; 40; 91; 98; 41; 93; 1488 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0; 1 |] [| 0; 1; 2; 3; 4; 5; 6; 7 |]
    check 9 [| 40; 9856; 1488; 9857; 40; 9858; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    check 10 [| 91; 40; 1488; 9856; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4 |]
    check 11 [| 97; 40; 91; 1488; 9856; 98; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    check 12 [| 9856; 41; 9857; 97; 40; 41; 98 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    check 13 [| 1488; 40; 41; 97; 1489; 41; 98 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2 |] [| 6; 5; 4; 3; 2; 1; 0 |]
    check 14 [| 97; 40; 9856; 98; 1488; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    check 15 [| 9856; 40; 9857; 1488; 40; 41; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 16 [| 9856; 40; 40; 41; 1488; 9857; 97; 40; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    check 17 [| 97; 40; 40; 1488; 41; 98; 1489; 40; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 2; 1; 1; 1; 1; 2; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 18 [| 40; 40; 1488; 97; 91; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    check 19 [| 9856; 40; 1488; 9857; 40; 91; 9858; 93; 41 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    check 20 [| 40; 40; 91; 97; 1488; 93; 98; 9856; 41 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 21 [| 97; 40; 40; 91; 41; 93; 9856 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6 |]
    check 22 [| 40; 40; 9856; 97; 1488; 91; 98; 41; 93 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 2; 1; 1; 2; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 23 [| 97; 40; 1488; 98; 9856; 40; 91; 41; 93 |] Rbt.Bidi.Types.ForceLTR 0 [| 0; 0; 1; 0; 0; 0; 0; 0; 0 |] [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]
    check 24 [| 40; 40; 1488; 91; 1489; 41; 1490; 93; 1491 |] Rbt.Bidi.Types.ForceRTL 1 [| 1; 1; 1; 1; 1; 1; 1; 1; 1 |] [| 8; 7; 6; 5; 4; 3; 2; 1; 0 |]
    check 25 [| 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1 |] [||]
    check 26 [| 8235; 32; 8234; 8234 |] Rbt.Bidi.Types.AutoLTR -1 [| -1; 0; -1; -1 |] [| 1 |]
    check 27 [| 8238; 8237; 8234; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; -1; -1; 5 |] [| 3 |]
    check 28 [| 32; 8235; 1632; 8234 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 2; -1 |] [| 0; 2 |]
    check 29 [| 1488; 8235; 8297; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; -1; 0; -1 |] [| 0; 2 |]
    check 30 [| 8236; 65; 65; 8237 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 0; 0; -1 |] [| 1; 2 |]
    check 31 [| 8234; 48; 33; 8234 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; -1 |] [| 1; 2 |]
    check 32 [| 8237; 8235; 9; 768 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; -1; 1; 3 |] [| 3; 2 |]
    check 33 [| 33; 8296; 9; 8203 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; -1 |] [| 0; 1; 2 |]
    check 34 [| 32; 44; 8237; 768 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; -1; 2 |] [| 0; 1; 3 |]
    check 35 [| 9; 8238; 32; 8294 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; -1; 0; 0 |] [| 0; 2; 3 |]
    check 36 [| 1488; 36; 65; 8235 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 0; 0; -1 |] [| 0; 1; 2 |]
    check 37 [| 8297; 8295; 8236; 32 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; -1; 1 |] [| 3; 1; 0 |]
    check 38 [| 8295; 8235; 8294; 8294 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; -1; 1; 1 |] [| 3; 2; 0 |]
    check 39 [| 65; 1488; 8238; 36 |] Rbt.Bidi.Types.ForceRTL -1 [| 2; 1; -1; 3 |] [| 3; 1; 0 |]
    check 40 [| 8235; 44; 33; 8296 |] Rbt.Bidi.Types.ForceLTR -1 [| -1; 1; 1; 0 |] [| 2; 1; 3 |]
    check 41 [| 8234; 33; 65; 43 |] Rbt.Bidi.Types.ForceRTL -1 [| -1; 2; 2; 2 |] [| 1; 2; 3 |]
    check 42 [| 43; 44; 65; 8296 |] Rbt.Bidi.Types.AutoLTR -1 [| 0; 0; 0; 0 |] [| 0; 1; 2; 3 |]
    check 43 [| 8297; 43; 48; 1575 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 0; 0; 1 |] [| 0; 1; 2; 3 |]
    check 44 [| 9; 1488; 8294; 1488 |] Rbt.Bidi.Types.ForceLTR -1 [| 0; 1; 0; 3 |] [| 0; 1; 2; 3 |]
    check 45 [| 1488; 36; 9; 1632 |] Rbt.Bidi.Types.ForceLTR -1 [| 1; 1; 0; 2 |] [| 1; 0; 2; 3 |]
    check 46 [| 9; 43; 1488; 48 |] Rbt.Bidi.Types.AutoLTR -1 [| 1; 1; 1; 2 |] [| 3; 2; 1; 0 |]
    check 47 [| 1488; 1632; 768; 65 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 2; 2; 2 |] [| 1; 2; 3; 0 |]
    check 48 [| 33; 8296; 65; 8297; 8294; 65; 8297; 1488 |] Rbt.Bidi.Types.ForceRTL -1 [| 1; 1; 2; 1; 1; 2; 1; 1 |] [| 7; 6; 5; 4; 3; 2; 1; 0 |]
    first

let textEngineBidiUcdSampleCase1DetailBench (selector: int) =
    let codePoints = [| 8234; 1488; 40; 1489; 8236; 8237; 41 |]
    let expectedLevels = [| -1; 3; 3; 3; -1; -1; 2 |]
    let expectedReorder = [| 3; 2; 1; 6 |]
    let (_chars, result) = Rbt.Bidi.Algorithm.resolveCoreFromCodePoints codePoints Rbt.Bidi.Types.AutoLTR
    match selector with
    | 1 ->
        let mutable checksum = int64 result.ParagraphLevel
        let mutable i = 0
        while i < result.Levels.Length do
            checksum <- checksum * 10L + int64 result.Levels.[i]
            i <- i + 1
        checksum
    | 2 ->
        let mutable checksum = int64 result.ReorderMap.Length
        let mutable i = 0
        while i < result.ReorderMap.Length do
            checksum <- checksum * 10L + int64 result.ReorderMap.[i]
            i <- i + 1
        checksum
    | 3 ->
        let actualReorder = Array.zeroCreate<int> result.ReorderMap.Length
        let mutable actualLen = 0
        let mutable i = 0
        while i < result.ReorderMap.Length do
            let idx = result.ReorderMap.[i]
            if idx < expectedLevels.Length && expectedLevels.[idx] >= 0 then
                actualReorder.[actualLen] <- idx
                actualLen <- actualLen + 1
            i <- i + 1
        let mutable checksum = int64 actualLen
        let mutable j = 0
        while j < actualLen do
            checksum <- checksum * 10L + int64 actualReorder.[j]
            j <- j + 1
        checksum
    | _ ->
        failBidiUcdSampleCase 1 codePoints Rbt.Bidi.Types.AutoLTR 1 expectedLevels expectedReorder

let textEngineStringProbeBench (_iterations: int) =
    let text = mixedBidiInputs.[0]
    int64 text.Length * 1000000000L
    + int64 (int text.[0]) * 1000000L
    + int64 (int text.[3]) * 10000L
    + int64 (int text.[4]) * 100L
    + int64 (int text.[10])

let textEngineDecodeProbeBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let mutable checksum = int64 codePoints.Length * 1000000L
    let mutable i = 0
    while i < codePoints.Length do
        checksum <- checksum + int64 (i + 1) * int64 (codePoints.[i] + 1) * 7L
        i <- i + 1
    checksum

let textEngineResolveLevelsProbeBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let resolved = Rbt.Bidi.Algorithm.resolveLevelsFromCodePoints codePoints Rbt.Bidi.Types.AutoLTR
    let mutable checksum =
        int64 resolved.Chars.Length * 1000000L
        + int64 resolved.ParagraphLevel * 10000L
    let mutable i = 0
    while i < resolved.Chars.Length do
        let ch = resolved.Chars.[i]
        checksum <-
            checksum
            + int64 (i + 1) * int64 (ch.CodePoint + 1) * 3L
            + int64 (ch.Level + 1) * 5L
        i <- i + 1
    checksum

let textEngineResolveLevelsDetailBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let resolved = Rbt.Bidi.Algorithm.resolveLevelsFromCodePoints codePoints Rbt.Bidi.Types.AutoLTR
    let mutable checksum = int64 resolved.ParagraphLevel
    let mutable i = 0
    while i < resolved.Chars.Length do
        checksum <- checksum * 10L + int64 resolved.Chars.[i].Level
        i <- i + 1
    checksum

let textEngineNeutralClassDetailBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let chars: Rbt.Bidi.Types.BidiCharData array =
        codePoints
        |> Array.map (fun cp ->
            let cls = Rbt.Bidi.CharData.bidiClassOf cp
            { CodePoint = cp
              OriginalClass = cls
              CurrentClass = cls
              Level = 0 })
    let paragraphLevel = Rbt.Bidi.Algorithm.resolveParagraphLevel chars Rbt.Bidi.Types.AutoLTR
    Rbt.Bidi.Algorithm.resolveExplicitLevels chars paragraphLevel
    let sequences = Rbt.Bidi.Algorithm.buildIsolatingRunSequences chars paragraphLevel
    for seq in sequences do
        let indices = Rbt.Bidi.Algorithm.sequenceIndices chars seq
        Rbt.Bidi.Algorithm.resolveWeakTypes chars indices seq.Sos
        Rbt.Bidi.Algorithm.resolveNeutralTypes chars indices seq.Level seq.Sos seq.Eos
    let classDigit cls =
        if cls = Rbt.Bidi.Types.L then 1L
        elif cls = Rbt.Bidi.Types.R then 2L
        elif cls = Rbt.Bidi.Types.EN then 4L
        elif cls = Rbt.Bidi.Types.WS then 5L
        elif cls = Rbt.Bidi.Types.ON then 6L
        else 9L
    let mutable checksum = int64 paragraphLevel
    let mutable i = 0
    while i < chars.Length do
        checksum <- checksum * 10L + classDigit chars.[i].CurrentClass
        i <- i + 1
    checksum

let textEngineMutableClassFieldProbeBench (_iterations: int) =
    let chars: Rbt.Bidi.Types.BidiCharData array =
        [| { CodePoint = 32
             OriginalClass = Rbt.Bidi.Types.WS
             CurrentClass = Rbt.Bidi.Types.WS
             Level = 0 } |]
    chars.[0].CurrentClass <- Rbt.Bidi.Types.R
    Rbt.Bidi.Algorithm.resolveImplicitLevels chars [| 0 |]
    int64 (chars.[0].Level + 10)

let textEngineSequenceIndicesDetailBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let chars: Rbt.Bidi.Types.BidiCharData array =
        codePoints
        |> Array.map (fun cp ->
            let cls = Rbt.Bidi.CharData.bidiClassOf cp
            { CodePoint = cp
              OriginalClass = cls
              CurrentClass = cls
              Level = 0 })
    let paragraphLevel = Rbt.Bidi.Algorithm.resolveParagraphLevel chars Rbt.Bidi.Types.AutoLTR
    Rbt.Bidi.Algorithm.resolveExplicitLevels chars paragraphLevel
    let sequences = Rbt.Bidi.Algorithm.buildIsolatingRunSequences chars paragraphLevel
    let mutable checksum = int64 sequences.Length
    for seq in sequences do
        let indices = Rbt.Bidi.Algorithm.sequenceIndices chars seq
        checksum <- checksum * 100L + int64 indices.Length
        let mutable i = 0
        while i < indices.Length do
            checksum <- checksum + int64 (i + 1) * int64 (indices.[i] + 1)
            i <- i + 1
    checksum

let textEngineSequenceIndicesPackedBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let chars: Rbt.Bidi.Types.BidiCharData array =
        codePoints
        |> Array.map (fun cp ->
            let cls = Rbt.Bidi.CharData.bidiClassOf cp
            { CodePoint = cp
              OriginalClass = cls
              CurrentClass = cls
              Level = 0 })
    let paragraphLevel = Rbt.Bidi.Algorithm.resolveParagraphLevel chars Rbt.Bidi.Types.AutoLTR
    Rbt.Bidi.Algorithm.resolveExplicitLevels chars paragraphLevel
    let sequences = Rbt.Bidi.Algorithm.buildIsolatingRunSequences chars paragraphLevel
    let mutable checksum = int64 sequences.Length
    for seq in sequences do
        let indices = Rbt.Bidi.Algorithm.sequenceIndices chars seq
        checksum <- checksum * 16L + int64 indices.Length
        let mutable i = 0
        while i < indices.Length do
            checksum <- checksum * 16L + int64 indices.[i]
            i <- i + 1
    checksum

let textEngineBidiParagraphProbeBench (_iterations: int) =
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph mixedBidiInputs.[0]
    let mutable checksum =
        int64 paragraph.VisualRuns.Length * 1000000L
        + int64 paragraph.ParagraphLevel * 100000L
        + (if paragraph.ParagraphDirection = Rbt.Bidi.Types.RTL then 50000L else 10000L)
        + int64 paragraph.RawResult.ReorderMap.Length * 100L
    let mutable i = 0
    while i < paragraph.VisualRuns.Length do
        let run = paragraph.VisualRuns.[i]
        checksum <-
            checksum
            + int64 (i + 1) * int64 (run.Characters.Length + 1) * 37L
            + (if run.RunDirection = Rbt.Bidi.Types.RTL then 7000L else 3000L)
        let mutable j = 0
        while j < run.Characters.Length do
            let ch = run.Characters.[j]
            checksum <-
                checksum
                + int64 (ch.CodePoint &&& 0xFFFF) * 3L
                + int64 (ch.OriginalIndex + 1) * 5L
                + int64 (ch.ResolvedLevel + 1) * 7L
            j <- j + 1
        i <- i + 1
    checksum

let textEngineBidiRawProbeBench (_iterations: int) =
    let result = Rbt.Bidi.Algorithm.resolve mixedBidiInputs.[0]
    let mutable checksum =
        int64 result.Levels.Length * 1000000L
        + int64 result.ReorderMap.Length * 10000L
        + int64 result.ParagraphLevel * 100L
    let mutable i = 0
    while i < result.Levels.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.Levels.[i] + 1) * 7L
        i <- i + 1
    i <- 0
    while i < result.ReorderMap.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.ReorderMap.[i] + 1) * 11L
        i <- i + 1
    checksum

let textEngineReorderLineSyntheticBench (_iterations: int) =
    let codePoints = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let levels = [| 0; 0; 0; 0; 1; 1; 1; 1; 2; 2; 2 |]
    let chars: Rbt.Bidi.Types.BidiCharData array =
        Array.init codePoints.Length (fun i ->
            let cls = Rbt.Bidi.CharData.bidiClassOf codePoints.[i]
            { CodePoint = codePoints.[i]
              OriginalClass = cls
              CurrentClass = cls
              Level = levels.[i] })
    let resolved: Rbt.Bidi.Types.ResolvedParagraph =
        { Chars = chars
          ParagraphLevel = 0 }
    let result = Rbt.Bidi.Algorithm.reorderLine resolved 0 chars.Length
    let mutable checksum =
        int64 result.Levels.Length * 1000000L
        + int64 result.ReorderMap.Length * 10000L
    let mutable i = 0
    while i < result.Levels.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.Levels.[i] + 1) * 7L
        i <- i + 1
    i <- 0
    while i < result.ReorderMap.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.ReorderMap.[i] + 1) * 11L
        i <- i + 1
    checksum

let textEngineDowntoArrayLoopProbeBench (_iterations: int) =
    let levels = [| 0; 0; 0; 0; 1; 1; 1; 1; 2; 2; 2 |]
    let reorderMap = Array.init levels.Length (fun i -> i)
    let maxLevel = Array.max levels
    for level = maxLevel downto 1 do
        let mutable j = 0
        while j < reorderMap.Length do
            if levels.[reorderMap.[j]] >= level then
                let mutable runEnd = j + 1
                while runEnd < reorderMap.Length && levels.[reorderMap.[runEnd]] >= level do
                    runEnd <- runEnd + 1
                let mutable a = j
                let mutable b = runEnd - 1
                while a < b do
                    let tmp = reorderMap.[a]
                    reorderMap.[a] <- reorderMap.[b]
                    reorderMap.[b] <- tmp
                    a <- a + 1
                    b <- b - 1
                j <- runEnd
            else
                j <- j + 1
    let mutable checksum = int64 maxLevel * 1000000L
    let mutable i = 0
    while i < reorderMap.Length do
        checksum <- checksum + int64 (i + 1) * int64 (reorderMap.[i] + 1) * 17L
        i <- i + 1
    checksum

let textEngineBidiVisualRunsProbeBench (_iterations: int) =
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph mixedBidiInputs.[0]
    let mutable checksum =
        int64 paragraph.VisualRuns.Length * 1000000L
        + int64 paragraph.ParagraphLevel * 100000L
    let mutable i = 0
    while i < paragraph.VisualRuns.Length do
        let run = paragraph.VisualRuns.[i]
        checksum <-
            checksum
            + int64 (i + 1) * int64 (run.Level + 1) * 101L
            + int64 (run.Characters.Length + 1) * 103L
            + (if run.RunDirection = Rbt.Bidi.Types.RTL then 7000L else 3000L)
        let mutable j = 0
        while j < run.Characters.Length do
            let ch = run.Characters.[j]
            checksum <-
                checksum
                + int64 (i + 1) * int64 (j + 1) * int64 (ch.OriginalIndex + 1) * 5L
                + int64 (ch.ResolvedLevel + 1) * 7L
                + int64 (ch.CodePoint &&& 0xFF) * 3L
            j <- j + 1
        i <- i + 1
    checksum

let textEngineVisualRunsPackedBench (_iterations: int) =
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph mixedBidiInputs.[0]
    let mutable checksum = int64 paragraph.VisualRuns.Length
    let mutable i = 0
    while i < paragraph.VisualRuns.Length do
        let run = paragraph.VisualRuns.[i]
        checksum <- checksum * 16L + int64 run.Level
        checksum <- checksum * 16L + (if run.RunDirection = Rbt.Bidi.Types.RTL then 1L else 0L)
        checksum <- checksum * 16L + int64 run.Characters.Length
        let mutable j = 0
        while j < run.Characters.Length do
            checksum <- checksum * 16L + int64 run.Characters.[j].OriginalIndex
            j <- j + 1
        i <- i + 1
    checksum

let textEngineVisualRunHeadersPackedBench (_iterations: int) =
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph mixedBidiInputs.[0]
    let mutable checksum = int64 paragraph.VisualRuns.Length
    let mutable i = 0
    while i < paragraph.VisualRuns.Length do
        let run = paragraph.VisualRuns.[i]
        let len = run.Characters.Length
        let firstIndex = if len = 0 then 15 else run.Characters.[0].OriginalIndex
        let lastIndex = if len = 0 then 15 else run.Characters.[len - 1].OriginalIndex
        checksum <- checksum * 16L + int64 run.Level
        checksum <- checksum * 16L + (if run.RunDirection = Rbt.Bidi.Types.RTL then 1L else 0L)
        checksum <- checksum * 16L + int64 len
        checksum <- checksum * 16L + int64 firstIndex
        checksum <- checksum * 16L + int64 lastIndex
        i <- i + 1
    checksum

let private visualRunHeadersChecksum (runs: Rbt.Bidi.Types.DirectionalRun array) =
    let mutable checksum = int64 runs.Length
    let mutable i = 0
    while i < runs.Length do
        let run = runs.[i]
        let len = run.Characters.Length
        let firstIndex = if len = 0 then 15 else run.Characters.[0].OriginalIndex
        let lastIndex = if len = 0 then 15 else run.Characters.[len - 1].OriginalIndex
        checksum <- checksum * 16L + int64 run.Level
        checksum <- checksum * 16L + (if run.RunDirection = Rbt.Bidi.Types.RTL then 1L else 0L)
        checksum <- checksum * 16L + int64 len
        checksum <- checksum * 16L + int64 firstIndex
        checksum <- checksum * 16L + int64 lastIndex
        i <- i + 1
    checksum

let textEngineResolveCoreRawProbeBench (_iterations: int) =
    let (_chars, result) = Rbt.Bidi.Algorithm.resolveCore mixedBidiInputs.[0]
    let mutable checksum =
        int64 result.Levels.Length * 1000000L
        + int64 result.ReorderMap.Length * 10000L
        + int64 result.ParagraphLevel * 100L
    let mutable i = 0
    while i < result.Levels.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.Levels.[i] + 1) * 7L
        i <- i + 1
    i <- 0
    while i < result.ReorderMap.Length do
        checksum <- checksum + int64 (i + 1) * int64 (result.ReorderMap.[i] + 1) * 11L
        i <- i + 1
    checksum

let textEngineSyntheticVisualRunsHeadersBench (_iterations: int) =
    let levels = [| 0; 0; 0; 0; 1; 1; 1; 1; 2; 2; 2 |]
    let reorder = [| 0; 1; 2; 3; 8; 9; 10; 7; 6; 5; 4 |]
    let cps = Rbt.Bidi.Algorithm.decodeCodePoints mixedBidiInputs.[0]
    let annotated: Rbt.Bidi.Types.AnnotatedChar array =
        Array.init cps.Length (fun i ->
            let level = levels.[i]
            { CodePoint = cps.[i]
              OriginalIndex = i
              ResolvedLevel = level
              ResolvedDirection = Rbt.Bidi.Algorithm.directionOfLevel level
              OriginalClass = Rbt.Bidi.CharData.bidiClassOf cps.[i]
              Mirror = Rbt.Bidi.Types.NoMirror })
    let runs = Rbt.Bidi.Algorithm.buildVisualRuns annotated reorder
    visualRunHeadersChecksum runs

let textEngineVisualRunHeaderAtBench (iterations: int) =
    let paragraph = Rbt.Bidi.Algorithm.resolveParagraph mixedBidiInputs.[0]
    let runIndex = iterations - 1
    let run = paragraph.VisualRuns.[runIndex]
    let len = run.Characters.Length
    let firstIndex = if len = 0 then -1 else run.Characters.[0].OriginalIndex
    let lastIndex = if len = 0 then -1 else run.Characters.[len - 1].OriginalIndex
    int64 run.Level * 1000000000000L
    + (if run.RunDirection = Rbt.Bidi.Types.RTL then 1L else 0L) * 100000000000L
    + int64 len * 1000000L
    + int64 firstIndex * 1000L
    + int64 lastIndex

let textEngineMetricsBench (iterations: int) =
    let font = textFontA ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let fontSize = 9.0 + float (i % 11)
        let metrics = Engine.metrics font
        let ascender = Engine.ascender font fontSize
        let descender = Engine.descender font fontSize
        let lineHeight = Engine.lineHeight font fontSize
        checksum <-
            checksum
            + int64 (i + 1) * 19L
            + int64 metrics.UnitsPerEm
            + int64 metrics.Ascender * 3L
            + int64 metrics.Descender * 5L
            + int64 metrics.LineGap * 7L
            + scaled ascender * 11L
            + scaled descender * 13L
            + scaled lineHeight * 17L
        i <- i + 1
    checksum

let textEngineFullStackSmokeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    ()
    let runDetail = textEngineMixedBidiRunDetailBench n
    checksum <- (checksum * 1009L + normalize runDetail + 8L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiClustersBench n) + 9L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShaperRtlClustersBench n) + 10L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptProbeBench n) + 11L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 1) + 12L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 2) + 13L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 3) + 14L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiProbeBench n) + 15L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 1) + 16L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 2) + 17L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 3) + 18L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 1) + 19L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 2) + 20L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 3) + 21L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiClassProbeBench n) + 22L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiPublicHelpersProbeBench n) + 23L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineDecodeProbeBench n) + 24L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineResolveLevelsProbeBench n) + 25L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineResolveLevelsDetailBench n) + 26L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineNeutralClassDetailBench n) + 27L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineSequenceIndicesPackedBench n) + 28L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiParagraphProbeBench n) + 29L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiVisualRunsProbeBench n) + 30L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineVisualRunsPackedBench n) + 31L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineVisualRunHeadersPackedBench n) + 32L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFSharpConstructsProbeBench n) + 33L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodeMiniConformanceFailuresBench n) + 34L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineUnicodeMiniConformanceBench n) + 35L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiUcdSampleConformanceFailuresBench n) + 36L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineBidiUcdSampleConformanceBench n) + 37L) % modulus
    checksum

let textEngineFullStackSmokePrefix8Bench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    ()
    let runDetail = textEngineMixedBidiRunDetailBench n
    checksum <- (checksum * 1009L + normalize runDetail + 8L) % modulus
    checksum

let textEngineFullStackSmokeRunDetailAt8Bench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    ()
    textEngineMixedBidiRunDetailBench n

let textEngineFullStackSmokePrefix7Bench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    checksum

let textEngineFullStackSmokeRunDetailModAt8Bench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    let mutable checksum = 0L
    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    ()
    let runDetail = textEngineMixedBidiRunDetailBench n
    normalize runDetail

let textEngineFullStackSmokePrefix8ConstPrefixBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    Engine.clearCaches ()
    textEngineClearCachesProbeBench n |> ignore
    textEngineFontMetricsProbeBench n |> ignore
    textEngineShapeOnlyAsciiBench n |> ignore
    textEngineMeasureAsciiBench n |> ignore
    textEngineFloatScaleProbeBench n |> ignore
    textEngineMixedBidiSummaryBench n |> ignore
    textEngineMixedBidiHeaderBench n |> ignore
    ()
    let runDetail = textEngineMixedBidiRunDetailBench n
    (977590523L * 1009L + normalize runDetail + 8L) % modulus

let textEngineFullStackSmokePrefixCheckBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let modulus = 1000000007L
    let normalize value =
        let rem = value % modulus
        if rem < 0L then rem + modulus else rem

    let mutable checksum = 0L
    let mutable mismatch = 0L
    Engine.clearCaches ()

    checksum <- (checksum * 1009L + normalize (textEngineClearCachesProbeBench n) + 1L) % modulus
    if mismatch = 0L && checksum <> 18L then mismatch <- 1000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineFontMetricsProbeBench n) + 2L) % modulus
    if mismatch = 0L && checksum <> 24177L then mismatch <- 2000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShapeOnlyAsciiBench n) + 3L) % modulus
    if mismatch = 0L && checksum <> 24421116L then mismatch <- 3000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineMeasureAsciiBench n) + 4L) % modulus
    if mismatch = 0L && checksum <> 640906208L then mismatch <- 4000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineFloatScaleProbeBench n) + 5L) % modulus
    if mismatch = 0L && checksum <> 764458454L then mismatch <- 5000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiSummaryBench n) + 6L) % modulus
    if mismatch = 0L && checksum <> 471728913L then mismatch <- 6000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiHeaderBench n) + 7L) % modulus
    if mismatch = 0L && checksum <> 977590523L then mismatch <- 7000000000L + checksum
    ()
    let runDetail = textEngineMixedBidiRunDetailBench n
    checksum <- (checksum * 1009L + normalize runDetail + 8L) % modulus
    if mismatch = 0L && checksum <> 749366174L then mismatch <- 8000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineMixedBidiClustersBench n) + 9L) % modulus
    if mismatch = 0L && checksum <> 451698520L then mismatch <- 9000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShaperRtlClustersBench n) + 10L) % modulus
    if mismatch = 0L && checksum <> 763847826L then mismatch <- 10000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptProbeBench n) + 11L) % modulus
    if mismatch = 0L && checksum <> 28001953L then mismatch <- 11000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 1) + 12L) % modulus
    if mismatch = 0L && checksum <> 253978404L then mismatch <- 12000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 2) + 13L) % modulus
    if mismatch = 0L && checksum <> 264207869L then mismatch <- 13000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineShaperScriptScalarProbeBench 3) + 14L) % modulus
    if mismatch = 0L && checksum <> 585738083L then mismatch <- 14000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiProbeBench n) + 15L) % modulus
    if mismatch = 0L && checksum <> 160701504L then mismatch <- 15000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 1) + 16L) % modulus
    if mismatch = 0L && checksum <> 732860450L then mismatch <- 16000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 2) + 17L) % modulus
    if mismatch = 0L && checksum <> 456190439L then mismatch <- 17000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiGroupProbeBench 3) + 18L) % modulus
    if mismatch = 0L && checksum <> 376140578L then mismatch <- 18000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 1) + 19L) % modulus
    if mismatch = 0L && checksum <> 526840603L then mismatch <- 19000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 2) + 20L) % modulus
    if mismatch = 0L && checksum <> 582164922L then mismatch <- 20000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodePublicApiScalarProbeBench 3) + 21L) % modulus
    if mismatch = 0L && checksum <> 404402275L then mismatch <- 21000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiClassProbeBench n) + 22L) % modulus
    if mismatch = 0L && checksum <> 42913046L then mismatch <- 22000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiPublicHelpersProbeBench n) + 23L) % modulus
    if mismatch = 0L && checksum <> 504215037L then mismatch <- 23000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineDecodeProbeBench n) + 24L) % modulus
    if mismatch = 0L && checksum <> 764174223L then mismatch <- 24000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineResolveLevelsProbeBench n) + 25L) % modulus
    if mismatch = 0L && checksum <> 62873778L then mismatch <- 25000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineResolveLevelsDetailBench n) + 26L) % modulus
    if mismatch = 0L && checksum <> 440752809L then mismatch <- 26000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineNeutralClassDetailBench n) + 27L) % modulus
    if mismatch = 0L && checksum <> 831803567L then mismatch <- 27000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineSequenceIndicesPackedBench n) + 28L) % modulus
    if mismatch = 0L && checksum <> 497160551L then mismatch <- 28000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiParagraphProbeBench n) + 29L) % modulus
    if mismatch = 0L && checksum <> 638033019L then mismatch <- 29000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiVisualRunsProbeBench n) + 30L) % modulus
    if mismatch = 0L && checksum <> 778332827L then mismatch <- 30000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineVisualRunsPackedBench n) + 31L) % modulus
    if mismatch = 0L && checksum <> 326115516L then mismatch <- 31000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineVisualRunHeadersPackedBench n) + 32L) % modulus
    if mismatch = 0L && checksum <> 482597526L then mismatch <- 32000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineFSharpConstructsProbeBench n) + 33L) % modulus
    if mismatch = 0L && checksum <> 42204689L then mismatch <- 33000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodeMiniConformanceFailuresBench n) + 34L) % modulus
    if mismatch = 0L && checksum <> 584530941L then mismatch <- 34000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineUnicodeMiniConformanceBench n) + 35L) % modulus
    if mismatch = 0L && checksum <> 537097436L then mismatch <- 35000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiUcdSampleConformanceFailuresBench n) + 36L) % modulus
    if mismatch = 0L && checksum <> 931309173L then mismatch <- 36000000000L + checksum
    checksum <- (checksum * 1009L + normalize (textEngineBidiUcdSampleConformanceBench n) + 37L) % modulus
    if mismatch = 0L && checksum <> 211007635L then mismatch <- 37000000000L + checksum

    mismatch

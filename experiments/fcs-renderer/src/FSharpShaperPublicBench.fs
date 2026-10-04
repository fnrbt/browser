/// The public `Rbt.Shaper` API over a tiny synthetic TrueType font.
///
/// These benches used to live in FSharpTextEngineBench.fs, which also opens `Rbt.Text` (the
/// text engine) and the bidi library. Their sweep/matrix rows compile against the Unicode and
/// Shaper projects ONLY, so the file did not type-check on those rows: the legacy front-end
/// never type-checks and silently dropped what it could not resolve, the typed front-end
/// reported 732 errors. The benches depend on nothing but the shaper, so they have a file that
/// says so.
module Text.FSharpShaperPublicBench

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

let shaperParseTinyTrueTypeSmokeBenchOnce (_iteration: int) =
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

// Iterations mean iterations: the body above runs `iterations` times (at least once) and the
// checksum is the sum of the per-iteration results, so one iteration gives the old checksum.
let shaperParseTinyTrueTypeSmokeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable acc = 0L
    let mutable i = 0
    while i < n do
        acc <- acc + shaperParseTinyTrueTypeSmokeBenchOnce i
        i <- i + 1
    acc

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

let shaperParseTinyTrueTypeSmokeFailureMaskBenchOnce (_iteration: int) =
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

// Iterations mean iterations: the body above runs `iterations` times (at least once) and the
// checksum is the sum of the per-iteration results, so one iteration gives the old checksum.
let shaperParseTinyTrueTypeSmokeFailureMaskBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable acc = 0L
    let mutable i = 0
    while i < n do
        acc <- acc + shaperParseTinyTrueTypeSmokeFailureMaskBenchOnce i
        i <- i + 1
    acc

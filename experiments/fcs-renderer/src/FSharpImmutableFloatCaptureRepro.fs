module Browser.FSharpImmutableFloatCaptureRepro

// Minimal repro of the "immutable raw-f64 capture read as 0.0" miscompile (typed leg).
//
// Mirrors engine/TextLayout.fs layoutSegmentsWithBreak: the local `widthAtConst _ _ =
// (maxWidth, 0.0)` closure captures the IMMUTABLE float parameter `maxWidth` and is passed to
// `breakIntoLines`, which calls it to get the available width. The typed front-end keeps floats
// as RAW f64 bits in locals; when `widthAtConst` is MATERIALISED (it is a first-class value
// handed to a HOF, so it cannot be inlined) the raw f64 crosses into the ClosureConvert
// environment, where it is truncated by the 32-bit env slot and reads back 0.0. Every word then
// satisfied `currentX + w > 0` and wrapped onto its own line.
//
// This is the IMMUTABLE-capture cousin of the 082481fc `let mutable` box truncation: ClosureConvert
// boxes captured-and-MUTATED locals (082481fc tags those), but an immutable capture is tagged by
// the FRONT-END on the way into the closure - which the plain materialisation path failed to do.
//
// `greedyLineCount 92.0 [25.5; 23.0; 37.0]` = 1 line (all three fit in 92). Buggy = 3 (maxWidth
// read 0, so every item after the first over-wrapped). Expect benchF = 100.

let private greedyCore (widthAt: float -> float -> float * float) (widths: float list) =
    let mutable currentX = 0.0
    let mutable lineCount = 1L
    for w in widths do
        let (availW0, _) = widthAt currentX 20.0   // availW0 = maxWidth; 0.0 when the capture truncates
        if currentX > 0.0 && currentX + w > availW0 then
            lineCount <- lineCount + 1L
            currentX <- w
        else
            currentX <- currentX + w
    lineCount

let private greedyLineCount (maxWidth: float) (widths: float list) =
    // `widthAt` captures the immutable `maxWidth` and is passed to a HOF - exactly widthAtConst.
    let widthAt (_: float) (_: float) = (maxWidth, 0.0)
    greedyCore widthAt widths

let benchF (iterations: int) : int64 =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + greedyLineCount 92.0 [ 25.5; 23.0; 37.0 ]
        i <- i + 1
    checksum

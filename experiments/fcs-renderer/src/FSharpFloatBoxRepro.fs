module Browser.FSharpFloatBoxRepro

// Minimal repro of the ClosureConvert raw-f64 boxing miscompile (typed leg).
// Mirrors engine/TextLayout.fs breakIntoLines: multiple local closures capture
// an overlapping set of `let mutable` accumulators mixing a heap-ref mutable
// (currentLine : list) with float mutables (currentX / lineAscent / lineDescent).
// finishLine mutates its captured floats, so ClosureConvert boxes them; the
// enclosing loop's writes to currentX (a raw f64) are truncated by the 32-bit
// box slot -> currentX reads back 0.0.  Expect 30, buggy = 0.
let breakLoopF (n: int) : float =
    let mutable currentLine : float list = []
    let mutable currentX = 0.0
    let mutable lineAscent = 0.0
    let mutable lineDescent = 0.0
    let currentLineHeight () =
        if lineAscent + lineDescent > 0.0 then lineAscent + lineDescent else 20.0
    let applyBreakSuffix () =
        currentLine <- currentX :: currentLine
        currentX <- currentX + 1.0
    let finishLine () =
        if not (List.isEmpty currentLine) || lineAscent + lineDescent > 0.0 then
            currentLine <- []
            currentX <- 0.0
            lineAscent <- 0.0
            lineDescent <- 0.0
    let mutable i = 0
    while i < n do
        let h = currentLineHeight ()
        if currentX > 1000000.0 then applyBreakSuffix ()
        if currentX > 1000000.0 then finishLine ()
        currentX <- currentX + 10.0 + (h - h)
        currentLine <- currentX :: currentLine
        lineAscent <- if lineAscent > 5.0 then lineAscent else 5.0
        i <- i + 1
    currentX + float (List.length currentLine) * 0.0

let benchF (iterations: int) : int64 = int64 (breakLoopF 3)

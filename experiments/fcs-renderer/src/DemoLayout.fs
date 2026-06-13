module DemoLayout

module Native =
    // Temporary display-list output ABI for this experiment harness.
    // DOM/layout data must not use native loads; it should live in the JS heap.
    let store64 (_addr: int64) (_value: int64) : int64 =
        failwith "offline compiler intrinsic"

let displayBase = 0x560000000000L
let displayBytes = 65536L
let viewportWidth = 800L
let viewportHeight = 450L

let writeSlot index slot value =
    Native.store64 (displayBase + index * 64L + slot * 8L) value

let emitRect index x y w h r g b =
    writeSlot index 0L 1L
    writeSlot index 1L x
    writeSlot index 2L y
    writeSlot index 3L w
    writeSlot index 4L h
    writeSlot index 5L r
    writeSlot index 6L g
    writeSlot index 7L b

let columnY top row rowHeight gap =
    top + row * (rowHeight + gap)

let centeredX parentWidth childWidth =
    (parentWidth - childWidth) / 2L

let render () =
    let margin = 24L
    let panelTop = 124L
    let gap = 14L
    let heroWidth = 560L
    let cardHeight = 44L
    let stripHeight = 44L
    let heroX = centeredX viewportWidth heroWidth
    let rowY = columnY panelTop 1L cardHeight gap
    let stripY = columnY panelTop 2L stripHeight gap
    emitRect 0L 0L 0L viewportWidth viewportHeight 246L 247L 241L
    emitRect 1L margin margin 752L 72L 30L 92L 139L
    emitRect 2L heroX 48L heroWidth 24L 226L 239L 218L
    emitRect 3L margin panelTop 752L 230L 255L 255L 255L
    emitRect 4L 52L rowY 340L cardHeight 218L 90L 67L
    emitRect 5L 408L rowY 340L cardHeight 71L 126L 186L
    emitRect 6L 52L stripY 696L stripHeight 49L 54L 63L
    7L

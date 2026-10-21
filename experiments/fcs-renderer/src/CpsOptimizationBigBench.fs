module CpsOptimizationBigBench

let displayBase = 0x560000000000L
let displayBytes = 131072L

module Native =
    let store64 (_addr: int64) (_value: int64) : int64 =
        failwith "offline compiler intrinsic"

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

let clamp value low high =
    if value < low then
        low
    elif value > high then
        high
    else
        value

let abs64 value =
    if value < 0L then -value else value

let mixColor seed channel =
    let folded = (seed ^^^ (seed >>> 3) ^^^ (channel * 97L)) &&& 255L
    clamp folded 0L 255L

let packStyle r g b flags =
    ((r &&& 255L) <<< 24) ||| ((g &&& 255L) <<< 16) ||| ((b &&& 255L) <<< 8) ||| (flags &&& 255L)

let styleR style =
    (style >>> 24) &&& 255L

let styleG style =
    (style >>> 16) &&& 255L

let styleB style =
    (style >>> 8) &&& 255L

let styleFlags style =
    style &&& 255L

let emitStyledRect index x y w h style shade =
    let r = clamp (styleR style + shade) 0L 255L
    let g = clamp (styleG style + shade / 2L) 0L 255L
    let b = clamp (styleB style - shade / 3L) 0L 255L
    emitRect index x y w h r g b

let measureRun textSeed widthLimit =
    let mutable i = 0L
    let mutable width = 0L
    let mutable lineCount = 1L
    while i < 38L do
        let advance = 4L + ((textSeed + i * 13L) &&& 7L)
        if width + advance > widthLimit then
            lineCount <- lineCount + 1L
            width <- advance
        else
            width <- width + advance
        i <- i + 1L
    lineCount * 16L + width / 3L

let renderNodeRange firstIndex count originX originY stride seed style =
    let mutable i = 0L
    let mutable checksum = 0L
    while i < count do
        let row = i / 7L
        let col = i % 7L
        let jitter = abs64 (((seed + i * 19L) &&& 31L) - 16L)
        let w = 18L + ((seed + i * 5L) &&& 15L)
        let h = 12L + ((seed + i * 7L) &&& 11L)
        let x = originX + col * stride + jitter
        let y = originY + row * 27L + ((seed >>> int (i &&& 7L)) &&& 5L)
        let shade =
            if (i &&& 3L) = 0L then
                12L
            elif (i &&& 3L) = 1L then
                -8L
            else
                0L
        emitStyledRect (firstIndex + i) x y w h style shade
        checksum <- checksum + x + y + w + h + styleFlags style
        i <- i + 1L
    checksum

let renderParagraph firstIndex originX originY seed style =
    let mutable line = 0L
    let mutable index = firstIndex
    let mutable checksum = 0L
    let mutable cursorY = originY
    while line < 9L do
        let measured = measureRun (seed + line * 41L) 170L
        let words = 4L + ((seed + line) &&& 5L)
        let mutable word = 0L
        let mutable cursorX = originX
        while word < words do
            let w = 12L + ((seed + word * 23L + line) &&& 31L)
            let h = 5L + (measured &&& 3L)
            emitStyledRect index cursorX cursorY w h style (line - word)
            checksum <- checksum + cursorX + cursorY + w + h
            cursorX <- cursorX + w + 4L
            index <- index + 1L
            word <- word + 1L
        cursorY <- cursorY + 13L + (measured &&& 7L)
        line <- line + 1L
    checksum

let renderPanel firstIndex x y width height seed =
    let baseStyle =
        packStyle
            (mixColor seed 3L)
            (mixColor (seed + width) 5L)
            (mixColor (seed + height) 7L)
            (seed &&& 15L)
    emitStyledRect firstIndex x y width height baseStyle 0L
    let headerStyle = packStyle 245L 247L 250L 1L
    emitStyledRect (firstIndex + 1L) (x + 8L) (y + 8L) (width - 16L) 18L headerStyle 0L
    let listSum = renderNodeRange (firstIndex + 2L) 28L (x + 10L) (y + 35L) 31L seed baseStyle
    let paraSum = renderParagraph (firstIndex + 30L) (x + 12L) (y + height - 128L) (seed + 17L) baseStyle
    listSum + paraSum + styleFlags baseStyle

let renderDashboard () =
    let mutable panel = 0L
    let mutable checksum = 0L
    while panel < 6L do
        let row = panel / 3L
        let col = panel % 3L
        let x = 12L + col * 214L
        let y = 10L + row * 238L
        let w = 198L + ((panel * 7L) &&& 15L)
        let h = 218L + ((panel * 11L) &&& 15L)
        let seed = 1009L + panel * 131L
        checksum <- checksum + renderPanel (panel * 96L) x y w h seed
        panel <- panel + 1L
    checksum

let renderOverlay firstIndex seed =
    let mutable i = 0L
    let mutable checksum = 0L
    let overlayStyle = packStyle 20L 120L 220L 3L
    while i < 64L do
        let x = 32L + ((seed + i * 29L) % 570L)
        let y = 28L + ((seed + i * 17L) % 390L)
        let radius = 5L + ((seed >>> int (i &&& 7L)) &&& 9L)
        let size = radius * 2L + (i &&& 3L)
        emitStyledRect (firstIndex + i) x y size size overlayStyle (i - 18L)
        checksum <- checksum + x + y + size
        i <- i + 1L
    checksum

let render () =
    let dashboard = renderDashboard ()
    let overlay = renderOverlay 576L (dashboard &&& 4095L)
    dashboard + overlay

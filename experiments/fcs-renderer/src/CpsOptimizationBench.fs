module CpsOptimizationBench

let displayBase = 0x560000000000L
let displayBytes = 65536L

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

let render () =
    let color channel seed =
        (seed * channel + 17L) % 255L

    let mutable i = 0L
    let mutable acc = 0L
    while i < 96L do
        let x = (i * 7L) % 300L
        let y = (i * 11L) % 220L
        let w = 18L + (i % 9L)
        let h = 12L + (i % 7L)
        let r = color 3L i
        let g = color 5L i
        let b = color 7L i
        emitRect i x y w h r g b
        acc <- acc + w + h + r + g + b
        i <- i + 1L
    acc

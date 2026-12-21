/// Self-contained pure-F# FIPS 180-4 SHA-256 implementation (no BCL crypto dependency).
module Storage.Sha256

open System

let private k = [|
    0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u; 0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
    0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u; 0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
    0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu; 0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
    0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u; 0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
    0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u; 0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
    0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u; 0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
    0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u; 0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
    0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u; 0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u
|]

let inline private rotr (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

type State = {
    mutable H0: uint32
    mutable H1: uint32
    mutable H2: uint32
    mutable H3: uint32
    mutable H4: uint32
    mutable H5: uint32
    mutable H6: uint32
    mutable H7: uint32
    Buffer: byte[]
    W: uint32[]
    mutable BufLen: int
    mutable TotalBytes: uint64
}

let create () : State = {
    H0 = 0x6a09e667u
    H1 = 0xbb67ae85u
    H2 = 0x3c6ef372u
    H3 = 0xa54ff53au
    H4 = 0x510e527fu
    H5 = 0x9b05688cu
    H6 = 0x1f83d9abu
    H7 = 0x5be0cd19u
    Buffer = Array.zeroCreate 64
    W = Array.zeroCreate 64
    BufLen = 0
    TotalBytes = 0UL
}

let private compress (s: State) (block: byte[]) (offset: int) =
    let w = s.W
    for i = 0 to 15 do
        let j = offset + i * 4
        w.[i] <-
            (uint32 block.[j] <<< 24)
            ||| (uint32 block.[j + 1] <<< 16)
            ||| (uint32 block.[j + 2] <<< 8)
            ||| uint32 block.[j + 3]
    for i = 16 to 63 do
        let s0 = rotr w.[i - 15] 7 ^^^ rotr w.[i - 15] 18 ^^^ (w.[i - 15] >>> 3)
        let s1 = rotr w.[i - 2] 17 ^^^ rotr w.[i - 2] 19 ^^^ (w.[i - 2] >>> 10)
        w.[i] <- w.[i - 16] + s0 + w.[i - 7] + s1

    let mutable a = s.H0
    let mutable b = s.H1
    let mutable c = s.H2
    let mutable d = s.H3
    let mutable e = s.H4
    let mutable f = s.H5
    let mutable g = s.H6
    let mutable h = s.H7

    for i = 0 to 63 do
        let s1 = rotr e 6 ^^^ rotr e 11 ^^^ rotr e 25
        let ch = (e &&& f) ^^^ ((~~~e) &&& g)
        let temp1 = h + s1 + ch + k.[i] + w.[i]
        let s0 = rotr a 2 ^^^ rotr a 13 ^^^ rotr a 22
        let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
        let temp2 = s0 + maj
        h <- g
        g <- f
        f <- e
        e <- d + temp1
        d <- c
        c <- b
        b <- a
        a <- temp1 + temp2

    s.H0 <- s.H0 + a
    s.H1 <- s.H1 + b
    s.H2 <- s.H2 + c
    s.H3 <- s.H3 + d
    s.H4 <- s.H4 + e
    s.H5 <- s.H5 + f
    s.H6 <- s.H6 + g
    s.H7 <- s.H7 + h

let updateSlice (s: State) (data: byte[]) (offset: int) (count: int) =
    if count > 0 then
        s.TotalBytes <- s.TotalBytes + uint64 count
        let mutable pos = offset
        let mutable rem = count
        if s.BufLen > 0 then
            let take = min (64 - s.BufLen) rem
            for i = 0 to take - 1 do s.Buffer.[s.BufLen + i] <- data.[pos + i]
            s.BufLen <- s.BufLen + take
            pos <- pos + take
            rem <- rem - take
            if s.BufLen = 64 then
                compress s s.Buffer 0
                s.BufLen <- 0
        while rem >= 64 do
            compress s data pos
            pos <- pos + 64
            rem <- rem - 64
        if rem > 0 then
            for i = 0 to rem - 1 do s.Buffer.[i] <- data.[pos + i]
            s.BufLen <- rem

let update (s: State) (data: byte[]) =
    updateSlice s data 0 data.Length

let updateText (s: State) (text: string) =
    if text.Length > 0 then
        update s (Storage.StorageKey.utf8Encode text)

let private writeBE32 (dst: byte[]) (offset: int) (v: uint32) =
    dst.[offset] <- byte (v >>> 24)
    dst.[offset + 1] <- byte (v >>> 16)
    dst.[offset + 2] <- byte (v >>> 8)
    dst.[offset + 3] <- byte v

let finalize (s: State) : byte[] =
    let bitLen = s.TotalBytes * 8UL
    s.Buffer.[s.BufLen] <- 0x80uy
    s.BufLen <- s.BufLen + 1
    if s.BufLen > 56 then
        for i = s.BufLen to 63 do s.Buffer.[i] <- 0uy
        compress s s.Buffer 0
        s.BufLen <- 0
    for i = s.BufLen to 55 do s.Buffer.[i] <- 0uy
    writeBE32 s.Buffer 56 (uint32 (bitLen >>> 32))
    writeBE32 s.Buffer 60 (uint32 bitLen)
    compress s s.Buffer 0
    let digest = Array.zeroCreate<byte> 32
    writeBE32 digest 0 s.H0
    writeBE32 digest 4 s.H1
    writeBE32 digest 8 s.H2
    writeBE32 digest 12 s.H3
    writeBE32 digest 16 s.H4
    writeBE32 digest 20 s.H5
    writeBE32 digest 24 s.H6
    writeBE32 digest 28 s.H7
    digest

let hash (data: byte[]) : byte[] =
    let s = create ()
    update s data
    finalize s

let hashUtf8 (text: string) : byte[] =
    hash (Storage.StorageKey.utf8Encode text)

let toHexLower (bytes: byte[]) : string =
    let hexChars = "0123456789abcdef"
    let chars = Array.zeroCreate<char> (bytes.Length * 2)
    for i = 0 to bytes.Length - 1 do
        let b = int bytes.[i]
        chars.[i * 2] <- hexChars.[b >>> 4]
        chars.[i * 2 + 1] <- hexChars.[b &&& 0xF]
    String(chars)

let hashUtf8Hex (text: string) : string =
    toHexLower (hashUtf8 text)

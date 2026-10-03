/// Pixel-level image comparison utilities
module App.Sim.ImageCompare

open Rbt.Renderer

/// Comparison result between two framebuffers
type CompareResult = {
    MaxDelta: int
    RMSE: float
    DiffCount: int        // pixels that differ at all
    Over5Count: int       // pixels with delta > 5
    Over50Count: int      // pixels with delta > 50
    TotalPixels: int
    WorstX: int
    WorstY: int
}

/// Compare two framebuffers pixel by pixel
let compare (a: Framebuffer) (b: Framebuffer) : CompareResult =
    if a.W <> b.W || a.H <> b.H then
        failwithf "Framebuffer size mismatch: %dx%d vs %dx%d" a.W a.H b.W b.H

    let mutable maxDelta = 0
    let mutable maxX = 0
    let mutable maxY = 0
    let mutable sumSq = 0.0
    let mutable nDiff = 0
    let mutable nOver5 = 0
    let mutable nOver50 = 0

    let apx = a.Px.Span
    let bpx = b.Px.Span
    for i = 0 to a.Px.Length - 1 do
        let pa = apx.[i]
        let pb = bpx.[i]
        let dr = abs (int (Pixel.r pa) - int (Pixel.r pb))
        let dg = abs (int (Pixel.g pa) - int (Pixel.g pb))
        let db = abs (int (Pixel.b pa) - int (Pixel.b pb))
        let da = abs (int (Pixel.a pa) - int (Pixel.a pb))
        let d = max dr (max dg (max db da))
        if d > 0 then nDiff <- nDiff + 1
        if d > 5 then nOver5 <- nOver5 + 1
        if d > 50 then nOver50 <- nOver50 + 1
        if d > maxDelta then
            maxDelta <- d
            maxX <- i % a.W
            maxY <- i / a.W
        sumSq <- sumSq + float (dr*dr + dg*dg + db*db + da*da)

    let rmse = sqrt (sumSq / float (a.Px.Length * 4))

    { MaxDelta = maxDelta
      RMSE = rmse
      DiffCount = nDiff
      Over5Count = nOver5
      Over50Count = nOver50
      TotalPixels = a.Px.Length
      WorstX = maxX
      WorstY = maxY }

/// Calculate Peak Signal-to-Noise Ratio
let psnr (result: CompareResult) : float =
    if result.RMSE < 1e-10 then infinity
    else 20.0 * log10 (255.0 / result.RMSE)

/// Check if a pixel at (x, y) has a specific color (with tolerance)
let pixelMatches (fb: Framebuffer) (x: int) (y: int) (expected: Color) (tolerance: int) : bool =
    if x < 0 || x >= fb.W || y < 0 || y >= fb.H then false
    else
        let px = fb.Px.Span.[y * fb.W + x]
        abs (int (Pixel.r px) - int expected.R) <= tolerance &&
        abs (int (Pixel.g px) - int expected.G) <= tolerance &&
        abs (int (Pixel.b px) - int expected.B) <= tolerance &&
        abs (int (Pixel.a px) - int expected.A) <= tolerance

/// Count pixels of a given color in a rectangular region
let countColor (fb: Framebuffer) (x: int) (y: int) (w: int) (h: int) (color: Color) (tolerance: int) : int =
    let mutable count = 0
    for py = y to min (y + h - 1) (fb.H - 1) do
        for px = x to min (x + w - 1) (fb.W - 1) do
            if pixelMatches fb px py color tolerance then
                count <- count + 1
    count

/// Write a PNG file from a framebuffer (minimal encoder, no dependencies)
let writePng (path: string) (fb: Framebuffer) =
    use fs = new System.IO.FileStream(path, System.IO.FileMode.Create)
    let write (bytes: byte[]) = fs.Write(bytes, 0, bytes.Length)

    // CRC32 for PNG chunks
    let crc32table =
        Array.init 256 (fun n ->
            let mutable c = uint32 n
            for _ = 0 to 7 do
                if c &&& 1u <> 0u then c <- 0xEDB88320u ^^^ (c >>> 1) else c <- c >>> 1
            c)
    let crc32 (data: byte[]) (offset: int) (length: int) =
        let mutable c = 0xFFFFFFFFu
        for i = offset to offset + length - 1 do
            c <- crc32table.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
        c ^^^ 0xFFFFFFFFu

    let writeU32BE (v: uint32) (buf: byte[]) (off: int) =
        buf.[off] <- byte (v >>> 24); buf.[off+1] <- byte (v >>> 16)
        buf.[off+2] <- byte (v >>> 8); buf.[off+3] <- byte v

    let writeChunk (chunkType: string) (data: byte[]) =
        let lenBuf = Array.zeroCreate 4
        writeU32BE (uint32 data.Length) lenBuf 0
        write lenBuf
        let typeBytes = System.Text.Encoding.ASCII.GetBytes(chunkType)
        write typeBytes
        write data
        // CRC over type + data
        let crcBuf = Array.zeroCreate (4 + data.Length)
        System.Array.Copy(typeBytes, 0, crcBuf, 0, 4)
        System.Array.Copy(data, 0, crcBuf, 4, data.Length)
        let crcVal = crc32 crcBuf 0 crcBuf.Length
        let crcOut = Array.zeroCreate 4
        writeU32BE crcVal crcOut 0
        write crcOut

    // PNG signature
    write [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]

    // IHDR
    let ihdr = Array.zeroCreate 13
    writeU32BE (uint32 fb.W) ihdr 0
    writeU32BE (uint32 fb.H) ihdr 4
    ihdr.[8] <- 8uy   // bit depth
    ihdr.[9] <- 2uy   // color type: RGB
    ihdr.[10] <- 0uy  // compression
    ihdr.[11] <- 0uy  // filter
    ihdr.[12] <- 0uy  // interlace
    writeChunk "IHDR" ihdr

    // IDAT — raw image data compressed with deflate
    let rawData = Array.zeroCreate (fb.H * (1 + fb.W * 3))  // filter byte + RGB per row
    let fpx = fb.Px.Span
    for y = 0 to fb.H - 1 do
        let rowOff = y * (1 + fb.W * 3)
        rawData.[rowOff] <- 0uy  // filter: None
        for x = 0 to fb.W - 1 do
            let px = fpx.[y * fb.W + x]
            let off = rowOff + 1 + x * 3
            rawData.[off] <- Pixel.r px
            rawData.[off + 1] <- Pixel.g px
            rawData.[off + 2] <- Pixel.b px
    // Compress with zlib (deflate with 2-byte header + 4-byte adler32)
    use ms = new System.IO.MemoryStream()
    ms.WriteByte(0x78uy)  // zlib header: CM=8, CINFO=7
    ms.WriteByte(0x01uy)  // FLG: FCHECK=1
    use deflate = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)
    deflate.Write(rawData, 0, rawData.Length)
    deflate.Close()
    // Adler32
    let mutable a = 1u
    let mutable b = 0u
    for i = 0 to rawData.Length - 1 do
        a <- (a + uint32 rawData.[i]) % 65521u
        b <- (b + a) % 65521u
    let adler = (b <<< 16) ||| a
    let adlerBuf = Array.zeroCreate 4
    writeU32BE adler adlerBuf 0
    ms.Write(adlerBuf, 0, 4)
    writeChunk "IDAT" (ms.ToArray())

    // IEND
    writeChunk "IEND" [||]

/// Encode a framebuffer as PNG bytes in memory
let writePngToBytes (fb: Framebuffer) : byte[] =
    use output = new System.IO.MemoryStream()
    let write (bytes: byte[]) = output.Write(bytes, 0, bytes.Length)

    let crc32table =
        Array.init 256 (fun n ->
            let mutable c = uint32 n
            for _ = 0 to 7 do
                if c &&& 1u <> 0u then c <- 0xEDB88320u ^^^ (c >>> 1) else c <- c >>> 1
            c)
    let crc32 (data: byte[]) (offset: int) (length: int) =
        let mutable c = 0xFFFFFFFFu
        for i = offset to offset + length - 1 do
            c <- crc32table.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
        c ^^^ 0xFFFFFFFFu

    let writeU32BE (v: uint32) (buf: byte[]) (off: int) =
        buf.[off] <- byte (v >>> 24); buf.[off+1] <- byte (v >>> 16)
        buf.[off+2] <- byte (v >>> 8); buf.[off+3] <- byte v

    let writeChunk (chunkType: string) (data: byte[]) =
        let lenBuf = Array.zeroCreate 4
        writeU32BE (uint32 data.Length) lenBuf 0
        write lenBuf
        let typeBytes = System.Text.Encoding.ASCII.GetBytes(chunkType)
        write typeBytes
        write data
        let crcBuf = Array.zeroCreate (4 + data.Length)
        System.Array.Copy(typeBytes, 0, crcBuf, 0, 4)
        System.Array.Copy(data, 0, crcBuf, 4, data.Length)
        let crcVal = crc32 crcBuf 0 crcBuf.Length
        let crcOut = Array.zeroCreate 4
        writeU32BE crcVal crcOut 0
        write crcOut

    write [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]

    let ihdr = Array.zeroCreate 13
    writeU32BE (uint32 fb.W) ihdr 0
    writeU32BE (uint32 fb.H) ihdr 4
    ihdr.[8] <- 8uy; ihdr.[9] <- 2uy; ihdr.[10] <- 0uy; ihdr.[11] <- 0uy; ihdr.[12] <- 0uy
    writeChunk "IHDR" ihdr

    let rawData = Array.zeroCreate (fb.H * (1 + fb.W * 3))
    let fpx = fb.Px.Span
    for y = 0 to fb.H - 1 do
        let rowOff = y * (1 + fb.W * 3)
        rawData.[rowOff] <- 0uy
        for x = 0 to fb.W - 1 do
            let px = fpx.[y * fb.W + x]
            let off = rowOff + 1 + x * 3
            rawData.[off] <- Pixel.r px
            rawData.[off + 1] <- Pixel.g px
            rawData.[off + 2] <- Pixel.b px
    use ms = new System.IO.MemoryStream()
    ms.WriteByte(0x78uy)
    ms.WriteByte(0x01uy)
    use deflate = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)
    deflate.Write(rawData, 0, rawData.Length)
    deflate.Close()
    let mutable a = 1u
    let mutable b = 0u
    for i = 0 to rawData.Length - 1 do
        a <- (a + uint32 rawData.[i]) % 65521u
        b <- (b + a) % 65521u
    let adler = (b <<< 16) ||| a
    let adlerBuf = Array.zeroCreate 4
    writeU32BE adler adlerBuf 0
    ms.Write(adlerBuf, 0, 4)
    writeChunk "IDAT" (ms.ToArray())

    writeChunk "IEND" [||]
    output.ToArray()

/// Write framebuffer as binary PPM (P6) image file
let writePpm (path: string) (fb: Framebuffer) =
    use fs = new System.IO.FileStream(path, System.IO.FileMode.Create)
    let header = System.Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" fb.W fb.H)
    fs.Write(header, 0, header.Length)
    let row = Array.zeroCreate (fb.W * 3)
    let fpx = fb.Px.Span
    for y = 0 to fb.H - 1 do
        for x = 0 to fb.W - 1 do
            let px = fpx.[y * fb.W + x]
            row.[x * 3] <- Pixel.r px
            row.[x * 3 + 1] <- Pixel.g px
            row.[x * 3 + 2] <- Pixel.b px
        fs.Write(row, 0, row.Length)

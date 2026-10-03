module Text.FSharpOpenTypeCoreBench

let private u16be (value: uint16) =
    [| byte (value >>> 8)
       byte value |]

let private i16be (value: int16) =
    u16be (uint16 value)

let private u32be (value: uint32) =
    [| byte (value >>> 24)
       byte (value >>> 16)
       byte (value >>> 8)
       byte value |]

let private i32be (value: int32) =
    u32be (uint32 value)

let private tag (text: string) =
    [| for ch in text do byte ch |]

let private zeroes count =
    Array.zeroCreate<byte> count

let private format12CmapSubtable () =
    Array.concat
        [ [| 0uy; 12uy; 0uy; 0uy |]
          u32be 28u
          u32be 0u
          u32be 1u
          u32be 0x41u
          u32be 0x43u
          u32be 10u ]

let private format12CmapSubtableOneGlyph () =
    Array.concat
        [ [| 0uy; 12uy; 0uy; 0uy |]
          u32be 28u
          u32be 0u
          u32be 1u
          u32be 0x41u
          u32be 0x41u
          u32be 1u ]

let private cmapTableOneGlyph () =
    Array.concat
        [ u16be 0us
          u16be 1us
          u16be 3us
          u16be 10us
          u32be 12u
          format12CmapSubtableOneGlyph () ]

let private scorePairs (pairs: (int * int) list) =
    let mutable checksum = 0L
    for codepoint, glyphId in pairs do
        checksum <- checksum * 131L + int64 codepoint * 17L + int64 glyphId * 19L
    checksum

let openTypeCmapFormat12Bench (iterations: int) =
    let data = format12CmapSubtable ()
    let subtable = Rbt.OpenType.Cmap.parseSubtable (Rbt.OpenType.Binary.R(data, 0))
    let pairs = Rbt.OpenType.Cmap.enumerate subtable |> Seq.toList
    let mutable checksum = int64 pairs.Length * 97L + scorePairs pairs
    let mutable i = 0
    while i < iterations do
        let codepoint = 0x41 + (i % 4)
        checksum <-
            checksum
            + int64 (i + 1) * 23L
            + int64 (Rbt.OpenType.Cmap.lookup subtable codepoint) * 31L
        i <- i + 1
    checksum

let openTypeCmapFormat12HeaderBench (iterations: int) =
    let data = format12CmapSubtable ()
    let r = Rbt.OpenType.Binary.R(data, 0)
    let mutable checksum =
        int64 data.Length * 97L
        + int64 (int (r.u16())) * 101L
        + int64 (int (r.u16())) * 103L
        + int64 (int (r.u32())) * 107L
        + int64 r.pos * 109L
        + int64 r.len * 113L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 data.[i % data.Length] * 17L + int64 i * 19L
        i <- i + 1
    checksum

let openTypeCmapFormat12PairsProbeBench (iterations: int) =
    let data = format12CmapSubtable ()
    let subtable = Rbt.OpenType.Cmap.parseSubtable (Rbt.OpenType.Binary.R(data, 0))
    let pairs = Rbt.OpenType.Cmap.enumerate subtable |> Seq.toList
    let mutable count = 0L
    let mutable codepointSum = 0L
    let mutable glyphSum = 0L
    for codepoint, glyphId in pairs do
        count <- count + 1L
        codepointSum <- codepointSum + int64 codepoint
        glyphSum <- glyphSum + int64 glyphId
    let mutable checksum =
        int64 pairs.Length * 97L
        + count * 101L
        + codepointSum * 103L
        + glyphSum * 107L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 (Rbt.OpenType.Cmap.lookup subtable (0x41 + (i % 4))) * 127L + int64 i * 131L
        i <- i + 1
    checksum

let openTypeCmapFormat12DirectProbeBench (iterations: int) =
    let data = format12CmapSubtable ()
    let subtable = Rbt.OpenType.Cmap.parseSubtable (Rbt.OpenType.Binary.R(data, 0))
    let mutable checksum =
        match subtable with
        | Rbt.OpenType.Cmap.Format12 groups when groups.Length > 0 ->
            let g = groups.[0]
            int64 groups.Length * 97L
            + int64 g.StartCharCode * 101L
            + int64 g.EndCharCode * 103L
            + int64 g.StartGlyphID * 107L
        | Rbt.OpenType.Cmap.Format12 groups ->
            int64 groups.Length * 97L
        | Rbt.OpenType.Cmap.Unsupported format ->
            int64 format * -109L
        | _ ->
            -1L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 (Rbt.OpenType.Cmap.lookup subtable (0x41 + (i % 4))) * 127L + int64 i * 131L
        i <- i + 1
    checksum

let private scoreOpenTypeTableRecord (record: Rbt.OpenType.Tables.TableRecord) =
    int64 record.Tag.Length * 101L
    + int64 record.Offset * 103L
    + int64 record.Length * 107L

let private scoreOpenTypeHmtxEntry (entry: Rbt.OpenType.Tables.HmtxEntry) =
    int64 (int entry.AdvanceWidth) * 109L
    + int64 (int entry.LeftSideBearing) * 113L

let private scoreOpenTypeVmtxEntry (entry: Rbt.OpenType.Tables.VmtxEntry) =
    int64 (int entry.AdvanceHeight) * 127L
    + int64 (int entry.TopSideBearing) * 131L

let private simpleGlyfGlyphBytes () =
    Array.concat
        [ i16be 1s
          i16be 0s; i16be 0s; i16be 50s; i16be 40s
          u16be 2us
          u16be 0us
          [| 0x31uy; 0x33uy; 0x35uy; 50uy; 40uy |] ]

let private compoundGlyfGlyphBytes () =
    Array.concat
        [ i16be -1s
          i16be 10s; i16be 20s; i16be 60s; i16be 60s
          u16be 0x000Bus
          u16be 0us
          i16be 10s
          i16be 20s
          i16be 16384s ]

let private glyfOutlineData () =
    let simple = simpleGlyfGlyphBytes ()
    let compound = compoundGlyfGlyphBytes ()
    Array.concat [ simple; compound ], [| 0; simple.Length; simple.Length + compound.Length |]

let private tinyFontHeadData () =
    Array.concat
        [ zeroes 18
          u16be 1000us
          zeroes 16
          i16be 0s; i16be 0s; i16be 80s; i16be 90s
          zeroes 6
          i16be 1s ]

let private tinyFontMaxpData () =
    Array.concat [ zeroes 4; u16be 2us ]

let private tinyFontHheaData () =
    Array.concat
        [ zeroes 4
          i16be 700s; i16be -200s; i16be 50s
          zeroes 24
          u16be 2us ]

let private tinyFontHmtxData () =
    Array.concat
        [ u16be 500us; i16be -10s
          u16be 650us; i16be 15s ]

let private tinyFontLocaData (loca: int[]) =
    loca |> Array.collect (uint32 >> u32be)

let private writeBytes (w: Rbt.OpenType.Binary.W) (bytes: byte[]) =
    for b in bytes do
        w.u8 b

let private writeSimpleGlyph (w: Rbt.OpenType.Binary.W) =
    writeBytes w (simpleGlyfGlyphBytes ())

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

let private scaled100 value =
    int64 (value * 100.0)

let private scoreOutlineBBox (bbox: Rbt.OpenType.Outline.BBox option) =
    match bbox with
    | Some b ->
        scaled100 b.XMin * 157L
        + scaled100 b.YMin * 163L
        + scaled100 b.XMax * 167L
        + scaled100 b.YMax * 173L
    | None -> -19L

let private scoreGlyfBBox (bbox: (int * int * int * int) option) =
    match bbox with
    | Some (xMin, yMin, xMax, yMax) ->
        int64 xMin * 251L
        + int64 yMin * 257L
        + int64 xMax * 263L
        + int64 yMax * 269L
    | None -> -23L

let private scoreOutlinePath (path: Rbt.OpenType.Outline.PathCmd[]) =
    let mutable checksum = int64 path.Length * 151L
    for cmd in path do
        checksum <-
            checksum +
                match cmd with
                | Rbt.OpenType.Outline.MoveTo(x, y) ->
                    3L + scaled100 x * 5L + scaled100 y * 7L
                | Rbt.OpenType.Outline.LineTo(x, y) ->
                    11L + scaled100 x * 13L + scaled100 y * 17L
                | Rbt.OpenType.Outline.QuadTo(cx, cy, x, y) ->
                    19L + scaled100 cx * 23L + scaled100 cy * 29L + scaled100 x * 31L + scaled100 y * 37L
                | Rbt.OpenType.Outline.CubicTo(cx1, cy1, cx2, cy2, x, y) ->
                    41L
                    + scaled100 cx1 * 43L
                    + scaled100 cy1 * 47L
                    + scaled100 cx2 * 53L
                    + scaled100 cy2 * 59L
                    + scaled100 x * 61L
                    + scaled100 y * 67L
                | Rbt.OpenType.Outline.Close -> 71L
    checksum

let openTypeFloatSentinelCompareProbeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let mutable minX = System.Double.MaxValue
        let mutable maxX = System.Double.MinValue
        if 0.0 < minX then minX <- 0.0
        if 50.0 < minX then minX <- 50.0
        if 50.0 > maxX then maxX <- 50.0
        checksum <-
            checksum
            + scaled100 minX * 1000000000L
            + scaled100 maxX * 1000L
            + int64 i * 313L
        i <- i + 1
    checksum

let openTypeDirectPathBBoxPackedProbeBench (iterations: int) =
    let path =
        [| Rbt.OpenType.Outline.MoveTo(0.0, 0.0)
           Rbt.OpenType.Outline.LineTo(50.0, 0.0)
           Rbt.OpenType.Outline.LineTo(50.0, 40.0)
           Rbt.OpenType.Outline.Close |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let packed =
            match Rbt.OpenType.Outline.bboxFromPath path with
            | Some b ->
                scaled100 b.XMin * 1000000000L
                + scaled100 b.YMin * 1000000L
                + scaled100 b.XMax * 1000L
                + scaled100 b.YMax
            | None -> -1L
        checksum <- checksum + packed + int64 i * 317L
        i <- i + 1
    checksum

let openTypeSimplePathFirstCommandPackedProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) -> Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        let packed =
            if path.Length = 0 then -1L
            else
                match path.[0] with
                | Rbt.OpenType.Outline.MoveTo(x, y) ->
                    1L * 1000000L + scaled100 x * 1000L + scaled100 y
                | Rbt.OpenType.Outline.LineTo(x, y) ->
                    2L * 1000000L + scaled100 x * 1000L + scaled100 y
                | Rbt.OpenType.Outline.QuadTo(cx, cy, x, y) ->
                    3L * 1000000L + scaled100 cx * 1000L + scaled100 cy + scaled100 x + scaled100 y
                | Rbt.OpenType.Outline.CubicTo(cx1, cy1, cx2, cy2, x, y) ->
                    4L * 1000000L + scaled100 cx1 * 1000L + scaled100 cy1 + scaled100 cx2 + scaled100 cy2 + scaled100 x + scaled100 y
                | Rbt.OpenType.Outline.Close -> 5L * 1000000L
        checksum <- checksum + packed + int64 i * 331L
        i <- i + 1
    checksum

let openTypeSimplePathFirstCommandCompareProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) -> Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        let score =
            if path.Length = 0 then -1L
            else
                match path.[0] with
                | Rbt.OpenType.Outline.MoveTo(x, y) ->
                    100L
                    + (if x = 0.0 then 10L else 0L)
                    + (if y = 0.0 then 1L else 0L)
                | Rbt.OpenType.Outline.LineTo(x, y) ->
                    200L
                    + (if x = 0.0 then 10L else 0L)
                    + (if y = 0.0 then 1L else 0L)
                | _ -> 300L
        checksum <- checksum + score + int64 i * 337L
        i <- i + 1
    checksum

let openTypeTablesDirectoryProbeBench (iterations: int) =
    let directory =
        Array.concat
            [ tag "OTTO"
              u16be 2us
              zeroes 6
              tag "head"; u32be 0u; u32be 100u; u32be 54u
              tag "cmap"; u32be 0u; u32be 200u; u32be 28u ]

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let tables = Rbt.OpenType.Tables.parseTableDirectory (Rbt.OpenType.Binary.R(directory, 0))
        checksum <-
            checksum
            + int64 tables.Length * 17L
            + scoreOpenTypeTableRecord tables.[0]
            + scoreOpenTypeTableRecord tables.[1]
            + int64 i * 149L
        i <- i + 1
    checksum

let openTypeTablesMetricsProbeBench (iterations: int) =
    let headData =
        Array.concat
            [ zeroes 18
              u16be 1000us
              zeroes 16
              i16be -20s; i16be -30s; i16be 800s; i16be 900s
              zeroes 6
              i16be 1s ]

    let maxpData = Array.concat [ zeroes 4; u16be 4us ]

    let hheaData =
        Array.concat
            [ zeroes 4
              i16be 700s; i16be -200s; i16be 50s
              zeroes 24
              u16be 2us ]

    let hmtxData =
        Array.concat
            [ u16be 500us; i16be -10s
              u16be 600us; i16be -20s
              i16be -30s
              i16be -40s ]

    let locaShortData = Array.concat [ u16be 0us; u16be 10us; u16be 20us ]
    let locaLongData = Array.concat [ u32be 0u; u32be 100u; u32be 200u ]

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let head = Rbt.OpenType.Tables.parseHead (Rbt.OpenType.Binary.R(headData, 0))
        let maxp = Rbt.OpenType.Tables.parseMaxp (Rbt.OpenType.Binary.R(maxpData, 0))
        let hhea = Rbt.OpenType.Tables.parseHhea (Rbt.OpenType.Binary.R(hheaData, 0))
        let hmtx = Rbt.OpenType.Tables.parseHmtx (Rbt.OpenType.Binary.R(hmtxData, 0)) hhea.NumberOfHMetrics maxp.NumGlyphs
        let locaShort = Rbt.OpenType.Tables.parseLoca (Rbt.OpenType.Binary.R(locaShortData, 0)) 2 0
        let locaLong = Rbt.OpenType.Tables.parseLoca (Rbt.OpenType.Binary.R(locaLongData, 0)) 2 1
        checksum <-
            checksum
            + int64 head.UnitsPerEm * 19L
            + int64 (int head.XMin) * 23L
            + int64 head.IndexToLocFormat * 29L
            + int64 maxp.NumGlyphs * 31L
            + int64 (int hhea.Ascender) * 37L
            + int64 hhea.NumberOfHMetrics * 41L
            + int64 hmtx.Length * 43L
            + scoreOpenTypeHmtxEntry hmtx.[0]
            + scoreOpenTypeHmtxEntry hmtx.[2]
            + int64 locaShort.[2] * 47L
            + int64 locaLong.[2] * 53L
            + int64 i * 149L
        i <- i + 1
    checksum

let openTypeTablesNameOs2PostProbeBench (iterations: int) =
    let nameData =
        Array.concat
            [ u16be 0us; u16be 2us; u16be 30us
              u16be 3us; u16be 1us; u16be 0us; u16be 1us; u16be 2us; u16be 0us
              u16be 1us; u16be 0us; u16be 0us; u16be 2us; u16be 2us; u16be 2us
              u16be 65us
              [| byte 'B'; byte 'C' |] ]

    let os2Data =
        Array.concat
            [ zeroes 4
              u16be 400us; u16be 5us
              zeroes 2
              zeroes 20
              zeroes 2
              zeroes 10
              zeroes 16
              zeroes 4
              u16be 0x40us
              zeroes 4
              i16be 710s; i16be -210s; i16be 40s
              u16be 900us; u16be 220us ]

    let postData =
        Array.concat
            [ zeroes 4
              i32be 0x00018000
              i16be -75s
              i16be 50s
              u32be 1u ]

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let names = Rbt.OpenType.Tables.parseName (Rbt.OpenType.Binary.R(nameData, 0))
        let os2 = Rbt.OpenType.Tables.parseOS2 (Rbt.OpenType.Binary.R(os2Data, 0))
        let post = Rbt.OpenType.Tables.parsePost (Rbt.OpenType.Binary.R(postData, 0))
        checksum <-
            checksum
            + int64 names.Length * 59L
            + int64 names.[0].Value.Length * 61L
            + int64 names.[1].Value.Length * 67L
            + int64 os2.WeightClass * 71L
            + int64 (int os2.TypoDescender) * 73L
            + int64 (if post.IsFixedPitch then 1 else 0) * 79L
            + int64 (int post.UnderlinePosition) * 83L
            + int64 i * 149L
        i <- i + 1
    checksum

let openTypeTablesKernVerticalProbeBench (iterations: int) =
    let kernData =
        Array.concat
            [ u16be 0us; u16be 1us
              u16be 0us; u16be 20us; u16be 1us
              u16be 2us; zeroes 6
              u16be 10us; u16be 20us; i16be -3s
              u16be 30us; u16be 40us; i16be 4s ]

    let vheaData =
        Array.concat
            [ zeroes 4
              i16be 800s; i16be -250s; i16be 60s
              zeroes 24
              u16be 1us ]

    let vmtxData =
        Array.concat
            [ u16be 900us; i16be -11s
              i16be -22s
              i16be -33s ]

    let vorgData =
        Array.concat
            [ zeroes 4
              i16be 880s
              u16be 2us
              u16be 5us; i16be 881s
              u16be 8us; i16be 882s ]

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let kern = Rbt.OpenType.Tables.parseKern (Rbt.OpenType.Binary.R(kernData, 0))
        let vhea = Rbt.OpenType.Tables.parseVhea (Rbt.OpenType.Binary.R(vheaData, 0))
        let vmtx = Rbt.OpenType.Tables.parseVmtx (Rbt.OpenType.Binary.R(vmtxData, 0)) vhea.NumberOfVMetrics 3
        let vorg = Rbt.OpenType.Tables.parseVorg (Rbt.OpenType.Binary.R(vorgData, 0))
        checksum <-
            checksum
            + int64 kern.Pairs.Length * 89L
            + int64 (int kern.Pairs.[0].Value) * 97L
            + int64 (int vhea.Descender) * 101L
            + int64 vmtx.Length * 103L
            + scoreOpenTypeVmtxEntry vmtx.[2]
            + int64 (int vorg.DefaultVertOriginY) * 137L
            + int64 (int vorg.Entries.[1].VertOriginY) * 139L
            + int64 i * 149L
        i <- i + 1
    checksum

let openTypeTablesCoreBench (iterations: int) =
    let scoreTableRecord (record: Rbt.OpenType.Tables.TableRecord) =
        int64 record.Tag.Length * 101L
        + int64 record.Offset * 103L
        + int64 record.Length * 107L

    let scoreHmtxEntry (entry: Rbt.OpenType.Tables.HmtxEntry) =
        int64 (int entry.AdvanceWidth) * 109L
        + int64 (int entry.LeftSideBearing) * 113L

    let scoreVmtxEntry (entry: Rbt.OpenType.Tables.VmtxEntry) =
        int64 (int entry.AdvanceHeight) * 127L
        + int64 (int entry.TopSideBearing) * 131L

    let directory =
        Array.concat
            [ tag "OTTO"
              u16be 2us
              zeroes 6
              tag "head"; u32be 0u; u32be 100u; u32be 54u
              tag "cmap"; u32be 0u; u32be 200u; u32be 28u ]

    let headData =
        Array.concat
            [ zeroes 18
              u16be 1000us
              zeroes 16
              i16be -20s; i16be -30s; i16be 800s; i16be 900s
              zeroes 6
              i16be 1s ]

    let maxpData = Array.concat [ zeroes 4; u16be 4us ]

    let hheaData =
        Array.concat
            [ zeroes 4
              i16be 700s; i16be -200s; i16be 50s
              zeroes 24
              u16be 2us ]

    let hmtxData =
        Array.concat
            [ u16be 500us; i16be -10s
              u16be 600us; i16be -20s
              i16be -30s
              i16be -40s ]

    let locaShortData = Array.concat [ u16be 0us; u16be 10us; u16be 20us ]
    let locaLongData = Array.concat [ u32be 0u; u32be 100u; u32be 200u ]

    let nameData =
        Array.concat
            [ u16be 0us; u16be 2us; u16be 30us
              u16be 3us; u16be 1us; u16be 0us; u16be 1us; u16be 2us; u16be 0us
              u16be 1us; u16be 0us; u16be 0us; u16be 2us; u16be 2us; u16be 2us
              u16be 65us
              [| byte 'B'; byte 'C' |] ]

    let os2Data =
        Array.concat
            [ zeroes 4
              u16be 400us; u16be 5us
              zeroes 2
              zeroes 20
              zeroes 2
              zeroes 10
              zeroes 16
              zeroes 4
              u16be 0x40us
              zeroes 4
              i16be 710s; i16be -210s; i16be 40s
              u16be 900us; u16be 220us ]

    let postData =
        Array.concat
            [ zeroes 4
              i32be 0x00018000
              i16be -75s
              i16be 50s
              u32be 1u ]

    let kernData =
        Array.concat
            [ u16be 0us; u16be 1us
              u16be 0us; u16be 20us; u16be 1us
              u16be 2us; zeroes 6
              u16be 10us; u16be 20us; i16be -3s
              u16be 30us; u16be 40us; i16be 4s ]

    let vheaData =
        Array.concat
            [ zeroes 4
              i16be 800s; i16be -250s; i16be 60s
              zeroes 24
              u16be 1us ]

    let vmtxData =
        Array.concat
            [ u16be 900us; i16be -11s
              i16be -22s
              i16be -33s ]

    let vorgData =
        Array.concat
            [ zeroes 4
              i16be 880s
              u16be 2us
              u16be 5us; i16be 881s
              u16be 8us; i16be 882s ]

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let tables = Rbt.OpenType.Tables.parseTableDirectory (Rbt.OpenType.Binary.R(directory, 0))
        let head = Rbt.OpenType.Tables.parseHead (Rbt.OpenType.Binary.R(headData, 0))
        let maxp = Rbt.OpenType.Tables.parseMaxp (Rbt.OpenType.Binary.R(maxpData, 0))
        let hhea = Rbt.OpenType.Tables.parseHhea (Rbt.OpenType.Binary.R(hheaData, 0))
        let hmtx = Rbt.OpenType.Tables.parseHmtx (Rbt.OpenType.Binary.R(hmtxData, 0)) hhea.NumberOfHMetrics maxp.NumGlyphs
        let locaShort = Rbt.OpenType.Tables.parseLoca (Rbt.OpenType.Binary.R(locaShortData, 0)) 2 0
        let locaLong = Rbt.OpenType.Tables.parseLoca (Rbt.OpenType.Binary.R(locaLongData, 0)) 2 1
        let names = Rbt.OpenType.Tables.parseName (Rbt.OpenType.Binary.R(nameData, 0))
        let os2 = Rbt.OpenType.Tables.parseOS2 (Rbt.OpenType.Binary.R(os2Data, 0))
        let post = Rbt.OpenType.Tables.parsePost (Rbt.OpenType.Binary.R(postData, 0))
        let kern = Rbt.OpenType.Tables.parseKern (Rbt.OpenType.Binary.R(kernData, 0))
        let vhea = Rbt.OpenType.Tables.parseVhea (Rbt.OpenType.Binary.R(vheaData, 0))
        let vmtx = Rbt.OpenType.Tables.parseVmtx (Rbt.OpenType.Binary.R(vmtxData, 0)) vhea.NumberOfVMetrics 3
        let vorg = Rbt.OpenType.Tables.parseVorg (Rbt.OpenType.Binary.R(vorgData, 0))

        checksum <-
            checksum
            + int64 tables.Length * 17L
            + scoreTableRecord tables.[0]
            + scoreTableRecord tables.[1]
            + int64 head.UnitsPerEm * 19L
            + int64 (int head.XMin) * 23L
            + int64 head.IndexToLocFormat * 29L
            + int64 maxp.NumGlyphs * 31L
            + int64 (int hhea.Ascender) * 37L
            + int64 hhea.NumberOfHMetrics * 41L
            + int64 hmtx.Length * 43L
            + scoreHmtxEntry hmtx.[0]
            + scoreHmtxEntry hmtx.[2]
            + int64 locaShort.[2] * 47L
            + int64 locaLong.[2] * 53L
            + int64 names.Length * 59L
            + int64 names.[0].Value.Length * 61L
            + int64 names.[1].Value.Length * 67L
            + int64 os2.WeightClass * 71L
            + int64 (int os2.TypoDescender) * 73L
            + int64 (if post.IsFixedPitch then 1 else 0) * 79L
            + int64 (int post.UnderlinePosition) * 83L
            + int64 kern.Pairs.Length * 89L
            + int64 (int kern.Pairs.[0].Value) * 97L
            + int64 (int vhea.Descender) * 101L
            + int64 vmtx.Length * 103L
            + scoreVmtxEntry vmtx.[2]
            + int64 (int vorg.DefaultVertOriginY) * 137L
            + int64 (int vorg.Entries.[1].VertOriginY) * 139L
            + int64 i * 149L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimpleProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let bbox = Rbt.OpenType.Glyf.parseGlyphBBox 0 loca 0 data
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) ->
                checksum <-
                    checksum
                    + int64 endPts.Length * 179L
                    + int64 points.Length * 181L
                    + int64 points.[1].X * 191L
                    + int64 points.[2].Y * 193L
                    + int64 (if points.[0].OnCurve then 1 else 0) * 197L
                Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        checksum <-
            checksum
            + scoreOutlineBBox (bbox |> Option.map (fun (xMin, yMin, xMax, yMax) ->
                { Rbt.OpenType.Outline.XMin = float xMin
                  YMin = float yMin
                  XMax = float xMax
                  YMax = float yMax }))
            + scoreOutlinePath path
            + scoreOutlineBBox (Rbt.OpenType.Outline.bboxFromPath path)
            + int64 i * 199L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimpleParsedBBoxProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreGlyfBBox (Rbt.OpenType.Glyf.parseGlyphBBox 0 loca 0 data) + int64 i * 271L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimpleParsedBBoxOutlineProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let bbox = Rbt.OpenType.Glyf.parseGlyphBBox 0 loca 0 data
        checksum <-
            checksum
            + scoreOutlineBBox (bbox |> Option.map (fun (xMin, yMin, xMax, yMax) ->
                { Rbt.OpenType.Outline.XMin = float xMin
                  YMin = float yMin
                  XMax = float xMax
                  YMax = float yMax }))
            + int64 i * 272L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimplePathProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) -> Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        checksum <- checksum + scoreOutlinePath path + int64 path.Length * 277L + int64 i * 281L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimplePathBBoxProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) -> Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        checksum <- checksum + scoreOutlineBBox (Rbt.OpenType.Outline.bboxFromPath path) + int64 i * 283L
        i <- i + 1
    checksum

let openTypeGlyfOutlineSimplePathBBoxPackedProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let glyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let path =
            match glyph with
            | Rbt.OpenType.Glyf.Simple(endPts, points) -> Rbt.OpenType.Outline.simpleToPath endPts points
            | _ -> [||]
        let packed =
            match Rbt.OpenType.Outline.bboxFromPath path with
            | Some b ->
                scaled100 b.XMin * 1000000000L
                + scaled100 b.YMin * 1000000L
                + scaled100 b.XMax * 1000L
                + scaled100 b.YMax
            | None -> -1L
        checksum <- checksum + packed + int64 i * 311L
        i <- i + 1
    checksum

let openTypeGlyfOutlineCompoundPathProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let simpleGlyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let compoundGlyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 1 data
        let resolve index =
            if index = 0 then simpleGlyph else Rbt.OpenType.Glyf.Empty
        let path = Rbt.OpenType.Outline.glyphToPath resolve compoundGlyph
        checksum <-
            checksum
            + int64 path.Length * 293L
            + scoreOutlinePath path
            + scoreOutlineBBox (Rbt.OpenType.Outline.bboxFromPath path)
            + int64 i * 307L
        i <- i + 1
    checksum

let openTypeGlyfOutlineCompoundProbeBench (iterations: int) =
    let data, loca = glyfOutlineData ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let simpleGlyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 0 data
        let compoundGlyph = Rbt.OpenType.Glyf.parseGlyph 0 loca 1 data
        let path =
            match compoundGlyph with
            | Rbt.OpenType.Glyf.Compound components ->
                checksum <-
                    checksum
                    + int64 components.Length * 211L
                    + int64 components.[0].GlyphIndex * 223L
                    + int64 components.[0].XOffset * 227L
                    + int64 components.[0].YOffset * 229L
                    + scaled100 components.[0].XX * 233L
                    + scaled100 components.[0].YY * 239L
                let resolve index =
                    if index = 0 then simpleGlyph else Rbt.OpenType.Glyf.Empty
                Rbt.OpenType.Outline.glyphToPath resolve compoundGlyph
            | _ -> [||]
        checksum <-
            checksum
            + scoreOutlinePath path
            + scoreOutlineBBox (Rbt.OpenType.Outline.bboxFromPath path)
            + int64 i * 241L
        i <- i + 1
    checksum

let openTypeFontLoadTinyTrueTypeBench (iterations: int) =
    let data = tinyTrueTypeFontData ()
    let mutable checksum = int64 data.Length * 97L
    let mutable i = 0
    while i < iterations do
        let font = Rbt.OpenType.Font.load data
        let glyphId = Rbt.OpenType.Font.glyphId font 0x41
        let path = Rbt.OpenType.Font.outline font glyphId
        let bbox = Rbt.OpenType.Font.glyphBBox font glyphId
        let outlineScore =
            match font.Outlines with
            | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) ->
                int64 glyfOffset * 353L
                + int64 loca.Length * 359L
                + int64 loca.[1] * 367L
            | _ -> -29L
        checksum <-
            checksum
            + int64 font.Head.UnitsPerEm * 251L
            + int64 font.Maxp.NumGlyphs * 257L
            + int64 font.Hmtx.Length * 263L
            + int64 glyphId * 269L
            + int64 (Rbt.OpenType.Font.advanceWidth font glyphId) * 271L
            + int64 (Rbt.OpenType.Font.leftSideBearing font glyphId) * 277L
            + scoreOutlinePath path
            + scoreOutlineBBox bbox
            + outlineScore
            + int64 i * 281L
        i <- i + 1
    checksum

let openTypeFontLoadTinyHeaderProbeBench (iterations: int) =
    let data = tinyTrueTypeFontData ()
    let mutable checksum = int64 data.Length * 97L
    let mutable i = 0
    while i < iterations do
        let font = Rbt.OpenType.Font.load data
        let glyphId = Rbt.OpenType.Font.glyphId font 0x41
        let outlineScore =
            match font.Outlines with
            | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) ->
                int64 glyfOffset * 353L
                + int64 loca.Length * 359L
                + int64 loca.[1] * 367L
            | _ -> -29L
        checksum <-
            checksum
            + int64 font.Head.UnitsPerEm * 251L
            + int64 font.Maxp.NumGlyphs * 257L
            + int64 font.Hmtx.Length * 263L
            + int64 glyphId * 269L
            + int64 (Rbt.OpenType.Font.advanceWidth font glyphId) * 271L
            + int64 (Rbt.OpenType.Font.leftSideBearing font glyphId) * 277L
            + outlineScore
            + int64 i * 281L
        i <- i + 1
    checksum

let openTypeFontLoadSfntCoreTinyHeaderBench (iterations: int) =
    let data = tinyTrueTypeFontData ()
    let mutable checksum = int64 data.Length * 97L
    let mutable i = 0
    while i < iterations do
        let font = Rbt.OpenType.Font.load data
        let glyphId = Rbt.OpenType.Font.glyphId font 0x41
        let outlineScore =
            match font.Outlines with
            | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) ->
                int64 glyfOffset * 353L
                + int64 loca.Length * 359L
                + int64 loca.[1] * 367L
            | _ -> -29L
        checksum <-
            checksum
            + int64 font.Head.UnitsPerEm * 251L
            + int64 font.Maxp.NumGlyphs * 257L
            + int64 font.Hmtx.Length * 263L
            + int64 glyphId * 269L
            + int64 (Rbt.OpenType.Font.advanceWidth font glyphId) * 271L
            + int64 (Rbt.OpenType.Font.leftSideBearing font glyphId) * 277L
            + outlineScore
            + int64 i * 281L
        i <- i + 1
    checksum

let openTypeFontLoadSfntCoreTinyTrueTypeBench (iterations: int) =
    let data = tinyTrueTypeFontData ()
    let mutable checksum = int64 data.Length * 97L
    let mutable i = 0
    while i < iterations do
        let font = Rbt.OpenType.Font.load data
        let glyphId = Rbt.OpenType.Font.glyphId font 0x41
        let path = Rbt.OpenType.Font.outline font glyphId
        let bbox = Rbt.OpenType.Font.glyphBBox font glyphId
        let outlineScore =
            match font.Outlines with
            | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) ->
                int64 glyfOffset * 353L
                + int64 loca.Length * 359L
                + int64 loca.[1] * 367L
            | _ -> -29L
        checksum <-
            checksum
            + int64 font.Head.UnitsPerEm * 251L
            + int64 font.Maxp.NumGlyphs * 257L
            + int64 font.Hmtx.Length * 263L
            + int64 glyphId * 269L
            + int64 (Rbt.OpenType.Font.advanceWidth font glyphId) * 271L
            + int64 (Rbt.OpenType.Font.leftSideBearing font glyphId) * 277L
            + scoreOutlinePath path
            + scoreOutlineBBox bbox
            + outlineScore
            + int64 i * 281L
        i <- i + 1
    checksum

let openTypeTinyFontDirectoryPackBench (_iterations: int) =
    let data = tinyTrueTypeFontData ()
    let tables = Rbt.OpenType.Tables.parseTableDirectory (Rbt.OpenType.Binary.R(data, 0))
    let mutable glyfOffset = 0
    let mutable glyfLength = 0
    let mutable cmapOffset = 0
    let mutable locaOffset = 0
    for table in tables do
        if table.Tag = "glyf" then
            glyfOffset <- table.Offset
            glyfLength <- table.Length
        elif table.Tag = "cmap" then
            cmapOffset <- table.Offset
        elif table.Tag = "loca" then
            locaOffset <- table.Offset
    int64 data.Length * 1000000000000L
    + int64 tables.Length * 1000000000L
    + int64 cmapOffset * 1000000L
    + int64 locaOffset * 1000L
    + int64 glyfOffset * 10L
    + int64 glyfLength

let openTypeSimpleGlyphBytesLengthBench (_iterations: int) =
    int64 (simpleGlyfGlyphBytes ()).Length

let openTypeTinyFontDataLengthBench (_iterations: int) =
    int64 (tinyTrueTypeFontData ()).Length

let openTypeTinyFontByteAtBench index =
    int64 (tinyTrueTypeFontData ()).[index]

let openTypeFontLoadSfntCoreTinyHeaderPackBench (_iterations: int) =
    let font = Rbt.OpenType.Font.load (tinyTrueTypeFontData ())
    let glyphId = Rbt.OpenType.Font.glyphId font 0x41
    let glyfOffset, locaLength, loca1 =
        match font.Outlines with
        | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) -> glyfOffset, loca.Length, loca.[1]
        | _ -> -1, -1, -1
    int64 font.Head.UnitsPerEm * 1000000000000L
    + int64 font.Maxp.NumGlyphs * 1000000000L
    + int64 font.Hmtx.Length * 1000000L
    + int64 glyphId * 100000L
    + int64 (Rbt.OpenType.Font.advanceWidth font glyphId) * 100L
    + int64 (Rbt.OpenType.Font.leftSideBearing font glyphId)
    + int64 glyfOffset * 10000000L
    + int64 locaLength * 10000L
    + int64 loca1

let openTypeFontLoadSfntCoreTinyFieldBench selector =
    let font = Rbt.OpenType.Font.load (tinyTrueTypeFontData ())
    let glyphId = Rbt.OpenType.Font.glyphId font 0x41
    let glyfOffset, locaLength, loca1 =
        match font.Outlines with
        | Rbt.OpenType.Font.TrueTypeOutlines(glyfOffset, loca) -> glyfOffset, loca.Length, loca.[1]
        | _ -> -1, -1, -1
    match selector with
    | 1 -> int64 font.Head.UnitsPerEm
    | 2 -> int64 font.Maxp.NumGlyphs
    | 3 -> int64 font.Hmtx.Length
    | 4 -> int64 glyphId
    | 5 -> int64 (Rbt.OpenType.Font.advanceWidth font glyphId)
    | 6 -> int64 (Rbt.OpenType.Font.leftSideBearing font glyphId)
    | 7 -> int64 glyfOffset
    | 8 -> int64 locaLength
    | 9 -> int64 loca1
    | _ -> -1L

let openTypeBinaryReaderBench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; byte 'n'; byte 'a'; byte 'm'; byte 'e' |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let r = Rbt.OpenType.Binary.R(data, 0)
        checksum <-
            checksum
            + int64 (int (r.u16()))
            + int64 (int (r.i16()))
            + int64 (r.tag().Length * 7)
            + int64 i * 11L
        i <- i + 1
    checksum

let openTypeByteArrayIndexSumBench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; byte 'n'; byte 'a'; byte 'm'; byte 'e' |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let index = i % data.Length
        checksum <- checksum + int64 (int data.[index]) + int64 i * 3L
        i <- i + 1
    checksum

let openTypeByteArrayU16Bench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; byte 'n'; byte 'a'; byte 'm'; byte 'e' |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let p = (i % 4) * 2
        let value = (uint16 data.[p] <<< 8) ||| uint16 data.[p + 1]
        checksum <- checksum + int64 (int value) + int64 i * 5L
        i <- i + 1
    checksum

let openTypeByteArrayU32Bench (iterations: int) =
    let data = [| 0x01uy; 0x23uy; 0x45uy; 0x67uy; 0x10uy; 0x20uy; 0x30uy; 0x40uy |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let p = (i % 2) * 4
        let value =
            (uint32 data.[p] <<< 24)
            ||| (uint32 data.[p + 1] <<< 16)
            ||| (uint32 data.[p + 2] <<< 8)
            ||| uint32 data.[p + 3]
        checksum <- checksum + int64 (int value) + int64 i * 7L
        i <- i + 1
    checksum

let openTypeBinaryReaderU16OnlyBench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; byte 'n'; byte 'a'; byte 'm'; byte 'e' |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let r = Rbt.OpenType.Binary.R(data, 0)
        checksum <-
            checksum
            + int64 (int (r.u16()))
            + int64 (int (r.i16()))
            + int64 i * 7L
        i <- i + 1
    checksum

let openTypeBinaryReaderDynamicU16OnlyBench (iterations: int) =
    let seed = iterations &&& 0xFF
    let data =
        [| byte seed
           byte ((seed + 0x34) &&& 0xFF)
           byte ((seed + 0xFE) &&& 0xFF)
           byte ((seed + 0xDC) &&& 0xFF)
           byte ((seed + int 'n') &&& 0xFF)
           byte ((seed + int 'a') &&& 0xFF)
           byte ((seed + int 'm') &&& 0xFF)
           byte ((seed + int 'e') &&& 0xFF) |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let r = Rbt.OpenType.Binary.R(data, 0)
        checksum <-
            checksum
            + int64 (int (r.u16()))
            + int64 (int (r.i16()))
            + int64 i * 7L
        i <- i + 1
    checksum

let openTypeBinaryReaderTagOnlyBench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; byte 'n'; byte 'a'; byte 'm'; byte 'e' |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let r = Rbt.OpenType.Binary.R(data, 4)
        checksum <- checksum + int64 (r.tag().Length * 7) + int64 i * 11L
        i <- i + 1
    checksum

let private f2dot14be value =
    i16be (int16 value)

let private fixed1616be value =
    i32be (value <<< 16)

let private u24be (value: int) =
    [| byte (value >>> 16)
       byte (value >>> 8)
       byte value |]

let private scoreFloat value =
    int64 (value * 1000.0)

let private fvarData () =
    Array.concat
        [ u16be 1us; u16be 0us
          u16be 16us
          u16be 0us
          u16be 2us
          u16be 20us
          u16be 2us
          u16be 12us
          tag "wght"; fixed1616be 100; fixed1616be 400; fixed1616be 900; u16be 0us; u16be 256us
          tag "wdth"; fixed1616be 50; fixed1616be 100; fixed1616be 200; u16be 0us; u16be 257us
          u16be 300us; u16be 0us; fixed1616be 700; fixed1616be 75
          u16be 301us; u16be 0us; fixed1616be 350; fixed1616be 125 ]

let private avarData () =
    Array.concat
        [ u16be 1us; u16be 0us; u16be 0us
          u16be 3us
          f2dot14be -16384; f2dot14be -16384
          f2dot14be 0; f2dot14be 0
          f2dot14be 16384; f2dot14be 8192
          u16be 3us
          f2dot14be -16384; f2dot14be -8192
          f2dot14be 0; f2dot14be 0
          f2dot14be 16384; f2dot14be 16384 ]

let openTypeVariationNormalizeBench (iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    let avar = Rbt.OpenType.Variation.parseAvar (Rbt.OpenType.Binary.R(avarData (), 0)) fvar.Axes.Length
    let coords = Map.ofList [ "wght", 700.0; "wdth", 75.0 ]
    let mutable checksum =
        int64 fvar.Axes.Length * 101L
        + int64 fvar.Instances.Length * 103L
        + int64 fvar.Axes.[0].Tag.Length * 107L
        + int64 fvar.Axes.[1].NameID * 109L
        + int64 fvar.Instances.[0].Coords.Length * 113L
    let mutable i = 0
    while i < iterations do
        let normalized = Rbt.OpenType.Variation.normalizeCoords fvar.Axes (Some avar) coords
        checksum <-
            checksum
            + scoreFloat normalized.[0] * 127L
            + scoreFloat normalized.[1] * 131L
            + int64 i * 137L
        i <- i + 1
    checksum

let openTypeVariationNormalizeDetailsBench (_iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    let avar = Rbt.OpenType.Variation.parseAvar (Rbt.OpenType.Binary.R(avarData (), 0)) fvar.Axes.Length
    let coords = Map.ofList [ "wght", 700.0; "wdth", 75.0 ]
    let rawWdth = Rbt.OpenType.Variation.normalizeValue fvar.Axes.[1] 75.0
    let avarWdth = Rbt.OpenType.Variation.applyAvarSegment avar.[1] rawWdth
    let normalized = Rbt.OpenType.Variation.normalizeCoords fvar.Axes (Some avar) coords
    scoreFloat rawWdth * 1000000L
    + scoreFloat avarWdth * 1000L
    + scoreFloat normalized.[1]

let openTypeVariationNormalizeRawWdthBench (_iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    scoreFloat (Rbt.OpenType.Variation.normalizeValue fvar.Axes.[1] 75.0)

let openTypeVariationFvarWdthRawBench (_iterations: int) =
    let r = Rbt.OpenType.Binary.R(fvarData (), 36)
    let tag = r.tag()
    let minValue = r.i32()
    let defaultValue = r.i32()
    let maxValue = r.i32()
    let flags = int (r.u16())
    let nameID = int (r.u16())
    (((int64 minValue * 131L + int64 defaultValue) * 131L + int64 maxValue) * 131L
     + int64 flags) * 131L
    + int64 nameID
    + int64 tag.Length * 137L

let openTypeVariationFvarWdthAxisBench (_iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    let axis = fvar.Axes.[1]
    (((scoreFloat axis.MinValue * 131L + scoreFloat axis.DefaultValue) * 131L + scoreFloat axis.MaxValue) * 131L
     + int64 axis.NameID) * 131L
    + int64 axis.Tag.Length * 137L

let openTypeVariationNormalizeAvarWdthBench (_iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    let avar = Rbt.OpenType.Variation.parseAvar (Rbt.OpenType.Binary.R(avarData (), 0)) fvar.Axes.Length
    let rawWdth = Rbt.OpenType.Variation.normalizeValue fvar.Axes.[1] 75.0
    scoreFloat (Rbt.OpenType.Variation.applyAvarSegment avar.[1] rawWdth)

let openTypeVariationNormalizeFullWdthBench (_iterations: int) =
    let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(fvarData (), 0))
    let avar = Rbt.OpenType.Variation.parseAvar (Rbt.OpenType.Binary.R(avarData (), 0)) fvar.Axes.Length
    let coords = Map.ofList [ "wght", 700.0; "wdth", 75.0 ]
    let normalized = Rbt.OpenType.Variation.normalizeCoords fvar.Axes (Some avar) coords
    scoreFloat normalized.[1]

let private itemVariationStoreData () =
    Array.concat
        [ u16be 1us
          u32be 12u
          u16be 1us
          u32be 22u
          u16be 1us
          u16be 1us
          f2dot14be 0; f2dot14be 8192; f2dot14be 16384
          u16be 2us
          u16be 1us
          u16be 1us
          u16be 0us
          i16be 10s
          i16be 20s ]

let private deltaSetIndexMapData () =
    [| 0uy; 0uy; 0uy; 3uy; 0uy; 1uy; 0uy |]

let private hvarData () =
    let ivs = itemVariationStoreData ()
    let map = deltaSetIndexMapData ()
    Array.concat
        [ u16be 1us; u16be 0us
          u32be 20u
          u32be (uint32 (20 + ivs.Length))
          u32be 0u
          u32be 0u
          ivs
          map ]

let private mvarData () =
    let ivs = itemVariationStoreData ()
    Array.concat
        [ u16be 1us; u16be 0us
          u16be 0us
          u16be 8us
          u16be 1us
          u16be 20us
          tag "hasc"; u16be 0us; u16be 1us
          ivs ]

let openTypeVariationDeltaBench (iterations: int) =
    let ivs = Rbt.OpenType.Variation.parseItemVariationStore (itemVariationStoreData ()) 0
    let deltaMap = Rbt.OpenType.Variation.parseDeltaSetIndexMap (deltaSetIndexMapData ()) 0
    let hvar = Rbt.OpenType.Variation.parseHvar (hvarData ()) 0
    let mvar = Rbt.OpenType.Variation.parseMvar (mvarData ()) 0
    let coords = [| 0.25 |]
    let mutable checksum =
        int64 ivs.Regions.Length * 149L
        + int64 ivs.ItemVariationData.Length * 151L
        + int64 deltaMap.Entries.Length * 157L
        + int64 mvar.Entries.Length * 163L
    let mutable i = 0
    while i < iterations do
        checksum <-
            checksum
            + scoreFloat (Rbt.OpenType.Variation.getItemDelta ivs coords 0 0) * 167L
            + scoreFloat (Rbt.OpenType.Variation.getItemDelta ivs coords 0 1) * 173L
            + scoreFloat (Rbt.OpenType.Variation.getAdvanceWidthDelta hvar coords 1) * 179L
            + scoreFloat (Rbt.OpenType.Variation.getMvarDelta mvar coords "hasc") * 181L
            + int64 i * 191L
        i <- i + 1
    checksum

let private cpalData () =
    Array.concat
        [ u16be 0us
          u16be 2us
          u16be 1us
          u16be 2us
          u32be 14u
          u16be 0us
          [| 1uy; 2uy; 3uy; 255uy
             10uy; 20uy; 30uy; 128uy |] ]

let private colrV0Data () =
    Array.concat
        [ u16be 0us
          u16be 1us
          u32be 14u
          u32be 20u
          u16be 2us
          u16be 42us; u16be 0us; u16be 2us
          u16be 10us; u16be 1us
          u16be 11us; u16be 0us ]

let private colrV1Data () =
    Array.concat
        [ u16be 1us
          u16be 0us
          u32be 0u
          u32be 0u
          u16be 0us
          u32be 26u
          u32be 0u
          u32be 0u
          u32be 1u
          u16be 77us
          u32be 36u
          [| 2uy |]
          u16be 3us
          f2dot14be 8192 ]

let private scorePaint paint =
    match paint with
    | Rbt.OpenType.Colr.PaintSolid(index, alpha) ->
        int64 index * 197L + scoreFloat alpha * 199L
    | Rbt.OpenType.Colr.PaintColrGlyph glyph ->
        int64 glyph * 211L
    | Rbt.OpenType.Colr.PaintUnsupported format ->
        int64 format * -223L
    | _ -> 307L

let private colorTablesFixture () =
    let cpal = Rbt.OpenType.Colr.parseCpal (Rbt.OpenType.Binary.R(cpalData (), 0))
    let colr0 = Rbt.OpenType.Colr.parseColr (colrV0Data ()) 0
    let colr1 = Rbt.OpenType.Colr.parseColr (colrV1Data ()) 0
    cpal, colr0, colr1

let openTypeColorTablesColor0Bench (_iterations: int) =
    let cpal, _, _ = colorTablesFixture ()
    match Rbt.OpenType.Colr.paletteColor cpal 0 0 with
    | Some color ->
        int64 color.Red * 251L
        + int64 color.Green * 257L
        + int64 color.Blue * 263L
        + int64 color.Alpha * 269L
    | None -> -271L

let openTypeColorTablesColor1Bench (_iterations: int) =
    let cpal, _, _ = colorTablesFixture ()
    match Rbt.OpenType.Colr.paletteColor cpal 0 1 with
    | Some color ->
        int64 color.Red * 251L
        + int64 color.Green * 257L
        + int64 color.Blue * 263L
        + int64 color.Alpha * 269L
    | None -> -271L

let openTypeColorTablesLayerBench (_iterations: int) =
    let _, colr0, _ = colorTablesFixture ()
    match Map.tryFind 42 colr0.V0Layers with
    | Some layers ->
        int64 layers.Length * 277L
        + int64 layers.[0].GlyphID * 281L
        + int64 layers.[1].PaletteIndex * 283L
    | None -> -293L

let openTypeColorTablesLayerDetailsBench (_iterations: int) =
    let _, colr0, _ = colorTablesFixture ()
    match Map.tryFind 42 colr0.V0Layers with
    | Some layers ->
        let glyph0 = if layers.Length > 0 then layers.[0].GlyphID else -1
        let palette1 = if layers.Length > 1 then layers.[1].PaletteIndex else -1
        int64 layers.Length * 1000000L + int64 glyph0 * 1000L + int64 palette1
    | None -> -293L

let openTypeColorTablesPaintBench (_iterations: int) =
    let _, _, colr1 = colorTablesFixture ()
    match Map.tryFind 77 colr1.V1BaseGlyphs with
    | Some paint -> scorePaint paint
    | None -> -307L

let openTypeColorTablesBench (iterations: int) =
    let cpal, colr0, colr1 = colorTablesFixture ()
    let mutable checksum =
        int64 cpal.ColorsPerPalette * 227L
        + int64 cpal.NumPalettes * 229L
        + int64 cpal.Colors.Length * 233L
        + int64 colr0.Version * 239L
        + int64 colr1.Version * 241L
    let mutable i = 0
    while i < iterations do
        let colorScore =
            match Rbt.OpenType.Colr.paletteColor cpal 0 (i % 2) with
            | Some color ->
                int64 color.Red * 251L
                + int64 color.Green * 257L
                + int64 color.Blue * 263L
                + int64 color.Alpha * 269L
            | None -> -271L
        let layerScore =
            match Map.tryFind 42 colr0.V0Layers with
            | Some layers ->
                int64 layers.Length * 277L
                + int64 layers.[0].GlyphID * 281L
                + int64 layers.[1].PaletteIndex * 283L
            | None -> -293L
        let paintScore =
            match Map.tryFind 77 colr1.V1BaseGlyphs with
            | Some paint -> scorePaint paint
            | None -> -307L
        checksum <- checksum + colorScore + layerScore + paintScore + int64 i * 311L
        i <- i + 1
    checksum

let private woffData () =
    let tableData = [| 1uy; 2uy; 3uy; 4uy; 5uy |]
    Array.concat
        [ tag "wOFF"
          [| 0uy; 1uy; 0uy; 0uy |]
          u32be (uint32 (64 + tableData.Length))
          u16be 1us
          u16be 0us
          u32be 33u
          u16be 1us; u16be 0us
          u32be 0u; u32be 0u; u32be 0u
          u32be 0u; u32be 0u
          tag "head"
          u32be 64u
          u32be (uint32 tableData.Length)
          u32be (uint32 tableData.Length)
          u32be 0u
          tableData ]

let openTypeWoffDecodeBench (iterations: int) =
    let source = woffData ()
    let mutable checksum =
        (if Rbt.OpenType.Woff.isWoff source then 313L else -313L)
        + (if Rbt.OpenType.Woff.isWoff2 source then -317L else 317L)
    let mutable i = 0
    while i < iterations do
        let decoded = Rbt.OpenType.Woff.decodeWoff source
        let r = Rbt.OpenType.Binary.R(decoded, 0)
        let flavor = r.u32()
        let numTables = int (r.u16())
        r.skip 6
        let tableTag = r.tag()
        r.skip 4
        let tableOffset = int (r.u32())
        let tableLength = int (r.u32())
        checksum <-
            checksum
            + int64 flavor * 331L
            + int64 numTables * 337L
            + int64 tableTag.Length * 347L
            + int64 tableOffset * 349L
            + int64 tableLength * 353L
            + int64 decoded.[tableOffset] * 359L
            + int64 decoded.[tableOffset + tableLength - 1] * 367L
            + int64 i * 373L
        i <- i + 1
    checksum

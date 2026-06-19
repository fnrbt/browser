module Text.FcsOpenTypeCharStringBench

let private scaled100 value =
    int64 (value * 100.0)

let private scoreOutlineBBox (bbox: OpenType.Outline.BBox option) =
    match bbox with
    | Some b ->
        scaled100 b.XMin * 157L
        + scaled100 b.YMin * 163L
        + scaled100 b.XMax * 167L
        + scaled100 b.YMax * 173L
    | None -> -19L

let private scoreOutlinePath (path: OpenType.Outline.PathCmd[]) =
    let mutable checksum = int64 path.Length * 151L
    for cmd in path do
        checksum <-
            checksum +
                match cmd with
                | OpenType.Outline.MoveTo(x, y) ->
                    3L + scaled100 x * 5L + scaled100 y * 7L
                | OpenType.Outline.LineTo(x, y) ->
                    11L + scaled100 x * 13L + scaled100 y * 17L
                | OpenType.Outline.QuadTo(cx, cy, x, y) ->
                    19L + scaled100 cx * 23L + scaled100 cy * 29L + scaled100 x * 31L + scaled100 y * 37L
                | OpenType.Outline.CubicTo(cx1, cy1, cx2, cy2, x, y) ->
                    41L
                    + scaled100 cx1 * 43L
                    + scaled100 cy1 * 47L
                    + scaled100 cx2 * 53L
                    + scaled100 cy2 * 59L
                    + scaled100 x * 61L
                    + scaled100 y * 67L
                | OpenType.Outline.Close -> 71L
    checksum

let private cffWidthCharString () =
    [| 146uy; 149uy; 159uy; 21uy
       189uy; 139uy; 5uy
       14uy |]

let openTypeCffCharStringStackBench (iterations: int) =
    let privateData: OpenType.Cff.PrivateData =
        { LocalSubrs = [||]
          DefaultWidthX = 0.0
          NominalWidthX = 0.0 }
    let cff: OpenType.Cff.CffData =
        { CharStrings = [| cffWidthCharString () |]
          GlobalSubrs = [||]
          Privates = [| privateData |]
          FDSelect = fun _ -> 0 }
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let path = OpenType.Cff.interpret cff 0
        checksum <-
            checksum
            + scoreOutlinePath path
            + scoreOutlineBBox (OpenType.Outline.bboxFromPath path)
            + int64 i * 293L
        i <- i + 1
    checksum

let private cff2BlendCharString () =
    [| 149uy; 159uy; 140uy; 16uy
       144uy; 21uy |]

let private cff2BlendFixture () =
    let region: OpenType.Variation.VariationRegion =
        { StartCoord = 0.0
          PeakCoord = 1.0
          EndCoord = 1.0 }
    let itemVariationData: OpenType.Variation.ItemVariationData =
        { RegionIndices = [| 0 |]
          DeltaSets = [| [| 0s |] |] }
    let itemVariationStore: OpenType.Variation.ItemVariationStore =
        { Regions = [| [| region |] |]
          ItemVariationData = [| itemVariationData |] }
    let privateData: OpenType.Cff2.Cff2PrivateData =
        { LocalSubrs = [||] }
    let cff2: OpenType.Cff2.Cff2Data =
        { CharStrings = [| cff2BlendCharString () |]
          GlobalSubrs = [||]
          Privates = [| privateData |]
          FDSelect = fun _ -> 0
          ItemVariationStore = Some itemVariationStore }
    cff2, Some [| 0.5 |]

let private cff2BlendPath () =
    let cff2, coords = cff2BlendFixture ()
    OpenType.Cff2.interpret2 cff2 0 coords

let openTypeCff2RegionScalarProbeBench (_iterations: int) =
    let region: OpenType.Variation.VariationRegion =
        { StartCoord = 0.0
          PeakCoord = 1.0
          EndCoord = 1.0 }
    scaled100 (OpenType.Variation.regionScalar [| 0.5 |] [| [| region |] |] 0)

let openTypeCff2BlendPathLengthBench (_iterations: int) =
    int64 (cff2BlendPath ()).Length

let openTypeCff2BlendFirstMoveXBench (_iterations: int) =
    let path = cff2BlendPath ()
    if path.Length = 0 then -1L
    else
        match path.[0] with
        | OpenType.Outline.MoveTo(x, _) -> scaled100 x
        | _ -> -2L

let openTypeCff2BlendFirstMoveYBench (_iterations: int) =
    let path = cff2BlendPath ()
    if path.Length = 0 then -1L
    else
        match path.[0] with
        | OpenType.Outline.MoveTo(_, y) -> scaled100 y
        | _ -> -2L

let openTypeCff2BlendStackBench (iterations: int) =
    let cff2, coords = cff2BlendFixture ()
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let path = OpenType.Cff2.interpret2 cff2 0 coords
        checksum <-
            checksum
            + scoreOutlinePath path
            + scoreOutlineBBox (OpenType.Outline.bboxFromPath path)
            + int64 i * 307L
        i <- i + 1
    checksum

let private smokeMix slot value =
    value * (int64 slot * 31L + 7L)

let private openTypeSmokeCoreA n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 1 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12Bench n)
    checksum <- checksum + smokeMix 2 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12HeaderBench n)
    checksum <- checksum + smokeMix 3 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12PairsProbeBench n)
    checksum <- checksum + smokeMix 4 (Text.FcsOpenTypeCoreBench.openTypeTablesDirectoryProbeBench n)
    checksum <- checksum + smokeMix 5 (Text.FcsOpenTypeCoreBench.openTypeTablesMetricsProbeBench n)
    checksum <- checksum + smokeMix 6 (Text.FcsOpenTypeCoreBench.openTypeTablesNameOs2PostProbeBench n)
    checksum <- checksum + smokeMix 7 (Text.FcsOpenTypeCoreBench.openTypeTablesKernVerticalProbeBench n)
    checksum <- checksum + smokeMix 8 (Text.FcsOpenTypeCoreBench.openTypeTablesCoreBench n)
    checksum <- checksum + smokeMix 9 (Text.FcsOpenTypeCoreBench.openTypeFloatSentinelCompareProbeBench n)
    checksum <- checksum + smokeMix 10 (Text.FcsOpenTypeCoreBench.openTypeDirectPathBBoxPackedProbeBench n)
    checksum <- checksum + smokeMix 11 (Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandPackedProbeBench n)
    checksum <- checksum + smokeMix 12 (Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandCompareProbeBench n)
    checksum

let private openTypeSmokeCoreA1 n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 1 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12Bench n)
    checksum <- checksum + smokeMix 2 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12HeaderBench n)
    checksum <- checksum + smokeMix 3 (Text.FcsOpenTypeCoreBench.openTypeCmapFormat12PairsProbeBench n)
    checksum <- checksum + smokeMix 4 (Text.FcsOpenTypeCoreBench.openTypeTablesDirectoryProbeBench n)
    checksum

let private openTypeSmokeCoreA2 n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 5 (Text.FcsOpenTypeCoreBench.openTypeTablesMetricsProbeBench n)
    checksum <- checksum + smokeMix 6 (Text.FcsOpenTypeCoreBench.openTypeTablesNameOs2PostProbeBench n)
    checksum <- checksum + smokeMix 7 (Text.FcsOpenTypeCoreBench.openTypeTablesKernVerticalProbeBench n)
    checksum <- checksum + smokeMix 8 (Text.FcsOpenTypeCoreBench.openTypeTablesCoreBench n)
    checksum

let private openTypeSmokeCoreA3 n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 9 (Text.FcsOpenTypeCoreBench.openTypeFloatSentinelCompareProbeBench n)
    checksum <- checksum + smokeMix 10 (Text.FcsOpenTypeCoreBench.openTypeDirectPathBBoxPackedProbeBench n)
    checksum <- checksum + smokeMix 11 (Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandPackedProbeBench n)
    checksum <- checksum + smokeMix 12 (Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandCompareProbeBench n)
    checksum

let private openTypeSmokeCoreB n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 13 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleProbeBench n)
    checksum <- checksum + smokeMix 14 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxProbeBench n)
    checksum <- checksum + smokeMix 15 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxOutlineProbeBench n)
    checksum <- checksum + smokeMix 16 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathProbeBench n)
    checksum <- checksum + smokeMix 17 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxProbeBench n)
    checksum <- checksum + smokeMix 18 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxPackedProbeBench n)
    checksum <- checksum + smokeMix 19 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineCompoundProbeBench n)
    checksum <- checksum + smokeMix 20 (Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineCompoundPathProbeBench n)
    checksum <- checksum + smokeMix 21 (Text.FcsOpenTypeCoreBench.openTypeFontLoadTinyTrueTypeBench n)
    checksum <- checksum + smokeMix 22 (Text.FcsOpenTypeCoreBench.openTypeFontLoadTinyHeaderProbeBench n)
    checksum <- checksum + smokeMix 23 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderBench n)
    checksum <- checksum + smokeMix 24 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyTrueTypeBench n)
    checksum

let private openTypeSmokeCoreC n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 25 (Text.FcsOpenTypeCoreBench.openTypeTinyFontDirectoryPackBench n)
    checksum <- checksum + smokeMix 26 (Text.FcsOpenTypeCoreBench.openTypeSimpleGlyphBytesLengthBench n)
    checksum <- checksum + smokeMix 27 (Text.FcsOpenTypeCoreBench.openTypeTinyFontDataLengthBench n)
    checksum <- checksum + smokeMix 28 (Text.FcsOpenTypeCoreBench.openTypeTinyFontByteAtBench 1)
    checksum <- checksum + smokeMix 29 (Text.FcsOpenTypeCoreBench.openTypeTinyFontByteAtBench 60)
    checksum <- checksum + smokeMix 30 (Text.FcsOpenTypeCoreBench.openTypeTinyFontByteAtBench 296)
    checksum <- checksum + smokeMix 31 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderPackBench n)
    checksum <- checksum + smokeMix 32 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench 1)
    checksum <- checksum + smokeMix 33 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench 4)
    checksum <- checksum + smokeMix 34 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench 7)
    checksum <- checksum + smokeMix 35 (Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench 9)
    checksum <- checksum + smokeMix 36 (Text.FcsOpenTypeCoreBench.openTypeBinaryReaderBench n)
    checksum

let private openTypeSmokeCoreD n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 37 (Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeBench n)
    checksum <- checksum + smokeMix 38 (Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeDetailsBench n)
    checksum <- checksum + smokeMix 39 (Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeRawWdthBench n)
    checksum <- checksum + smokeMix 40 (Text.FcsOpenTypeCoreBench.openTypeVariationFvarWdthRawBench n)
    checksum <- checksum + smokeMix 41 (Text.FcsOpenTypeCoreBench.openTypeVariationFvarWdthAxisBench n)
    checksum <- checksum + smokeMix 42 (Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeAvarWdthBench n)
    checksum <- checksum + smokeMix 43 (Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeFullWdthBench n)
    checksum <- checksum + smokeMix 44 (Text.FcsOpenTypeCoreBench.openTypeVariationDeltaBench n)
    checksum

let private openTypeSmokeCoreE n =
    let mutable checksum = 0L
    checksum <- checksum + smokeMix 45 (Text.FcsOpenTypeCoreBench.openTypeColorTablesColor0Bench n)
    checksum <- checksum + smokeMix 46 (Text.FcsOpenTypeCoreBench.openTypeColorTablesColor1Bench n)
    checksum <- checksum + smokeMix 47 (Text.FcsOpenTypeCoreBench.openTypeColorTablesLayerBench n)
    checksum <- checksum + smokeMix 48 (Text.FcsOpenTypeCoreBench.openTypeColorTablesLayerDetailsBench n)
    checksum <- checksum + smokeMix 49 (Text.FcsOpenTypeCoreBench.openTypeColorTablesPaintBench n)
    checksum <- checksum + smokeMix 50 (Text.FcsOpenTypeCoreBench.openTypeColorTablesBench n)
    checksum <- checksum + smokeMix 51 (Text.FcsOpenTypeCoreBench.openTypeWoffDecodeBench n)
    checksum <- checksum + smokeMix 52 (openTypeCffCharStringStackBench n)
    checksum <- checksum + smokeMix 53 (openTypeCff2RegionScalarProbeBench n)
    checksum <- checksum + smokeMix 54 (openTypeCff2BlendPathLengthBench n)
    checksum <- checksum + smokeMix 55 (openTypeCff2BlendFirstMoveXBench n)
    checksum <- checksum + smokeMix 56 (openTypeCff2BlendFirstMoveYBench n)
    checksum <- checksum + smokeMix 57 (openTypeCff2BlendStackBench n)
    checksum

let private smokeIterations iterations =
    if iterations <= 0 then 1 else iterations

let openTypeSmokeCoreABench iterations =
    openTypeSmokeCoreA (smokeIterations iterations)

let openTypeSmokeCoreA1Bench iterations =
    openTypeSmokeCoreA1 (smokeIterations iterations)

let openTypeSmokeCoreA2Bench iterations =
    openTypeSmokeCoreA2 (smokeIterations iterations)

let openTypeSmokeCoreA3Bench iterations =
    openTypeSmokeCoreA3 (smokeIterations iterations)

let openTypeSmokeCoreBBench iterations =
    openTypeSmokeCoreB (smokeIterations iterations)

let openTypeSmokeCoreCBench iterations =
    openTypeSmokeCoreC (smokeIterations iterations)

let openTypeSmokeCoreDBench iterations =
    openTypeSmokeCoreD (smokeIterations iterations)

let openTypeSmokeCoreEBench iterations =
    openTypeSmokeCoreE (smokeIterations iterations)

let openTypeFullSmokeBench (iterations: int) =
    let n = if iterations <= 0 then 1 else iterations
    let mutable checksum = 0L
    checksum <- checksum + openTypeSmokeCoreA n
    checksum <- checksum + openTypeSmokeCoreB n
    checksum <- checksum + openTypeSmokeCoreC n
    checksum <- checksum + openTypeSmokeCoreD n
    checksum <- checksum + openTypeSmokeCoreE n
    checksum

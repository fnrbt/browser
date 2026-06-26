module Browser.FcsSetConstructorBench

open System

let private voidTags =
    set ["area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"; "link"; "meta"; "param"; "source"; "track"; "wbr"]

let private scoreTag tag =
    if Set.contains tag voidTags then
        int64 tag.Length * 17L + 101L
    else
        int64 tag.Length * 19L - 37L

let setConstructorBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let tag =
            if i % 5 = 0 then "img"
            elif i % 5 = 1 then "div"
            elif i % 5 = 2 then "wbr"
            elif i % 5 = 3 then "main"
            else "source"
        checksum <- checksum + scoreTag tag
        i <- i + 1
    checksum

let private envFlag name =
    match Environment.GetEnvironmentVariable(name) with
    | "1"
    | "true"
    | "True"
    | "TRUE" -> true
    | _ -> false

let environmentDefaultBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        if envFlag "JS_FCS_ENV_DEFAULT_REGRESSION_MUST_BE_UNSET" then
            let sw = Diagnostics.Stopwatch.StartNew()
            checksum <- checksum + 1000000L + sw.ElapsedMilliseconds + Diagnostics.Stopwatch.GetTimestamp()
        else
            checksum <- checksum + int64 (i % 7) + 13L
        i <- i + 1
    checksum

let rec private mutualRecIndexRoot values =
    mutualRecIndexLoop 1 values

and private mutualRecIndexLoop index values =
    match values with
    | [] -> 0L
    | value :: rest ->
        int64 index * 997L + int64 value * 17L + mutualRecIndexLoop (index + 1) rest

let mutualRecIndexBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [3; 5]
            else
                [7; 11; 13]
        checksum <- checksum + mutualRecIndexRoot values
        i <- i + 1
    checksum

let twoConsListPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 3 = 0 then
                [11]
            elif i % 3 = 1 then
                [11; 13]
            else
                []
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

let rec private triParamRecRoot remaining values =
    triParamRecLoop remaining 1 values

and private triParamRecLoop remaining index values =
    match values with
    | [] -> 0L
    | value :: rest ->
        int64 remaining * 31L
        + int64 index * 997L
        + int64 value * 17L
        + triParamRecLoop remaining (index + 1) rest

let triParamRecIndexBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [3; 5]
            else
                [7; 11; 13]
        checksum <- checksum + triParamRecRoot (i % 5) values
        i <- i + 1
    checksum

type private DepthScoreBox =
    { NodeId: int
      Tag: string
      X: int
      Y: int
      Width: int
      Height: int
      Recomputed: bool
      Children: DepthScoreBox list }

let private scoreDepthBoxShallow (box: DepthScoreBox) =
    int64 box.NodeId * 17L
    + int64 box.Tag.Length * 31L
    + int64 box.X * 3L
    + int64 box.Y * 5L
    + int64 box.Width * 7L
    + int64 box.Height * 11L
    + int64 box.Children.Length * 41L
    + (if box.Recomputed then 13L else 0L)

let rec private scoreDepthBox remainingDepth (box: DepthScoreBox) =
    int64 box.NodeId * 17L
    + int64 box.Tag.Length * 31L
    + int64 box.X * 3L
    + int64 box.Y * 5L
    + int64 box.Width * 7L
    + int64 box.Height * 11L
    + (if box.Recomputed then 13L else 0L)
    + if remainingDepth <= 0 then int64 box.Children.Length * 41L else scoreDepthChildren (remainingDepth - 1) 1 box.Children

and private scoreDepthChildren remainingDepth index boxes =
    match boxes with
    | [] -> 0L
    | child :: rest ->
        int64 index * 997L + scoreDepthBox remainingDepth child + scoreDepthChildren remainingDepth (index + 1) rest

let private depthScoreTree i =
    let grandchild =
        { NodeId = 17 + i % 3
          Tag = "span"
          X = 3
          Y = 5
          Width = 11
          Height = 13
          Recomputed = i % 2 = 0
          Children = [] }
    let first =
        { NodeId = 3
          Tag = "main"
          X = 1
          Y = 2
          Width = 5
          Height = 7
          Recomputed = false
          Children = [] }
    let second =
        { NodeId = 5
          Tag = "div"
          X = 2
          Y = 3
          Width = 7
          Height = 11
          Recomputed = true
          Children = [grandchild] }
    if i % 2 = 0 then [first; second] else [second; first]

let recursiveDepthScorePackBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        match depthScoreTree i with
        | first :: second :: _ ->
            checksum <-
                checksum
                + scoreDepthBoxShallow first * 1000000000000L
                + scoreDepthBoxShallow second * 1000000L
                + scoreDepthBox 1 second
        | first :: _ ->
            checksum <- checksum + scoreDepthBoxShallow first * 1000000000000L - 1L
        | [] ->
            checksum <- checksum - 1L
        i <- i + 1
    checksum

let optionIsNoneBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let value = if i % 3 = 0 then None else Some i
        if value.IsNone then
            checksum <- checksum + 17L
        else
            checksum <- checksum + int64 value.Value * 3L
        if Option.isNone value then
            checksum <- checksum + 19L
        else
            checksum <- checksum + 23L
        i <- i + 1
    checksum

type private ProbeDisplay =
    | ProbeBlock
    | ProbeInlineBlock
    | ProbeInlineFlex

type private ProbeStyle =
    { Display: ProbeDisplay
      Width: int option }

module private QualifiedProbe =
    type ProbeDisplay =
        | ProbeBlock
        | ProbeInlineBlock
        | ProbeInlineFlex

    type ProbeStyle =
        { Display: ProbeDisplay
          Width: int option }

    let defaults =
        { Display = ProbeBlock
          Width = None }

    let resolved i : ProbeStyle * int =
        let display =
            if i % 5 = 0 then ProbeInlineBlock
            elif i % 5 = 1 then ProbeInlineFlex
            else ProbeBlock
        ({ Display = display
           Width = if i % 3 = 0 then None else Some (i + 11) }, i)

type private DictCacheValue =
    | DictCacheKeyword of string
    | DictCachePx of int

type private DictCacheContext =
    { ViewportWidth: int
      ViewportHeight: int }

type private DictCacheStyle =
    { Display: ProbeDisplay
      Width: int option
      Label: string }

type private DictCache =
    { Cache: System.Collections.Generic.Dictionary<Map<string, DictCacheValue> * DictCacheContext, DictCacheStyle>
      mutable Hits: int
      mutable Misses: int }

let private createDictCache () : DictCache =
    { Cache = System.Collections.Generic.Dictionary<Map<string, DictCacheValue> * DictCacheContext, DictCacheStyle>()
      Hits = 0
      Misses = 0 }

let dictionaryCounterFieldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache = createDictCache ()
        cache.Misses <- cache.Misses + 1
        checksum <-
            checksum
            + int64 cache.Cache.Count * 29L
            + int64 cache.Hits * 101L
            + int64 cache.Misses * 103L
        i <- i + 1
    checksum

let dictionaryCounterFieldBeforeSetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache = createDictCache ()
        checksum <- checksum + int64 cache.Cache.Count * 29L
        cache.Misses <- cache.Misses + 1
        checksum <- checksum + int64 cache.Hits * 101L + int64 cache.Misses * 103L
        i <- i + 1
    checksum

let private dictCacheGetOrAdd (cache: DictCache) (ctx: DictCacheContext) computed (compute: unit -> DictCacheStyle) : DictCacheStyle =
    let key = (computed, ctx)
    match cache.Cache.TryGetValue(key) with
    | true, style ->
        cache.Hits <- cache.Hits + 1
        style
    | false, _ ->
        cache.Misses <- cache.Misses + 1
        let style = compute ()
        cache.Cache.[key] <- style
        style

let private callUnitInt (compute: unit -> int) =
    compute ()

let unitCallbackIntBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let value = callUnitInt (fun () -> i + 7)
        checksum <- checksum + int64 value * 13L
        i <- i + 1
    checksum

let private callUnitDictCacheStyle (compute: unit -> DictCacheStyle) =
    compute ()

let unitCallbackRecordBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let style =
            callUnitDictCacheStyle (fun () ->
                { Display = ProbeBlock
                  Width = Some (i + 11)
                  Label = if i % 2 = 0 then "a" else "bb" })
        checksum <-
            checksum
            + int64 (style.Width |> Option.defaultValue 0) * 17L
            + int64 style.Label.Length * 19L
        i <- i + 1
    checksum

type private MutableCounter =
    { mutable Hits: int
      mutable Misses: int }

let mutableCounterFieldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let counter = { Hits = 0; Misses = 0 }
        counter.Misses <- counter.Misses + 1
        checksum <- checksum + int64 counter.Hits * 101L + int64 counter.Misses * 103L
        i <- i + 1
    checksum

type private MutableCounterWithRoot =
    { Label: string
      mutable Hits: int
      mutable Misses: int }

let mutableCounterWithRootFieldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let counter = { Label = (if i % 2 = 0 then "a" else "bb"); Hits = 0; Misses = 0 }
        counter.Misses <- counter.Misses + 1
        checksum <-
            checksum
            + int64 counter.Hits * 101L
            + int64 counter.Misses * 103L
            + int64 counter.Label.Length * 107L
        i <- i + 1
    checksum

let resizeArrayEmptyCountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let items = System.Collections.Generic.List<int>()
        if iterations < 0 then
            items.Add i
        checksum <- checksum + int64 items.Count * 29L
        i <- i + 1
    checksum

let private dictCacheTryComputeNoSet (cache: DictCache) (ctx: DictCacheContext) computed (compute: unit -> DictCacheStyle) : DictCacheStyle =
    let key = (computed, ctx)
    match cache.Cache.TryGetValue(key) with
    | true, style -> style
    | false, _ -> compute ()

let dictionaryTupleRecordTryComputeNoSetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache = createDictCache ()
        let ctx =
            { ViewportWidth = if i % 3 = 0 then 420 else 360
              ViewportHeight = 640 }
        let computed = Map.empty |> Map.add "width" (DictCachePx ctx.ViewportWidth)
        let style =
            dictCacheTryComputeNoSet cache ctx computed (fun () ->
                { Display = ProbeBlock
                  Width = Some ctx.ViewportWidth
                  Label = if i % 2 = 0 then "a" else "b" })
        checksum <- checksum + int64 (style.Width |> Option.defaultValue 0) + int64 style.Label.Length * 23L
        i <- i + 1
    checksum

let private dictCacheComputeAndSet (cache: DictCache) (ctx: DictCacheContext) computed (compute: unit -> DictCacheStyle) : DictCacheStyle =
    let key = (computed, ctx)
    let style = compute ()
    cache.Cache.[key] <- style
    style

let dictionaryTupleRecordComputeSetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache = createDictCache ()
        let ctx =
            { ViewportWidth = if i % 3 = 0 then 420 else 360
              ViewportHeight = 640 }
        let computed = Map.empty |> Map.add "width" (DictCachePx ctx.ViewportWidth)
        let style =
            dictCacheComputeAndSet cache ctx computed (fun () ->
                { Display = ProbeBlock
                  Width = Some ctx.ViewportWidth
                  Label = if i % 2 = 0 then "a" else "b" })
        checksum <- checksum + int64 cache.Cache.Count * 29L + int64 (style.Width |> Option.defaultValue 0)
        i <- i + 1
    checksum

let dictionaryTupleRecordCacheBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache = createDictCache ()
        let ctx =
            { ViewportWidth = if i % 3 = 0 then 420 else 360
              ViewportHeight = 640 }
        let computed =
            Map.empty
            |> Map.add "display" (DictCacheKeyword "block")
            |> Map.add "width" (DictCachePx ctx.ViewportWidth)
            |> Map.add "label" (DictCacheKeyword (if i % 2 = 0 then "a" else "b"))
        let style =
            dictCacheGetOrAdd cache ctx computed (fun () ->
                { Display = ProbeBlock
                  Width = Some ctx.ViewportWidth
                  Label = if i % 2 = 0 then "a" else "b" })
        checksum <-
            checksum
            + int64 cache.Hits * 101L
            + int64 cache.Misses * 103L
            + int64 style.Label.Length * 107L
            + int64 (style.Width |> Option.defaultValue 0)
        i <- i + 1
    checksum

let dictionaryTryGetBoolPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = System.Collections.Generic.Dictionary<string, int>()
        values.["a"] <- i + 3
        let key = if i % 2 = 0 then "a" else "missing"
        match values.TryGetValue(key) with
        | true, value -> checksum <- checksum + int64 value * 11L
        | false, _ -> checksum <- checksum + 17L
        i <- i + 1
    checksum

let private dictionaryTryGetParam (values: System.Collections.Generic.Dictionary<string, int>) key =
    match values.TryGetValue(key) with
    | true, value -> int64 value * 11L
    | false, _ -> 17L

let dictionaryTryGetParamBoolPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = System.Collections.Generic.Dictionary<string, int>()
        values.["a"] <- i + 3
        let key = if i % 2 = 0 then "a" else "missing"
        checksum <- checksum + dictionaryTryGetParam values key
        i <- i + 1
    checksum

type private SimpleDictionaryCache =
    { Cache: System.Collections.Generic.Dictionary<string, int> }

type private TupleDictionaryCache =
    { Cache: System.Collections.Generic.Dictionary<(string * int), int> }

type private MapTupleContext =
    { Width: int
      Height: int }

type private MapTupleDictionaryCache =
    { Cache: System.Collections.Generic.Dictionary<(Map<string, int> * MapTupleContext), int> }

type private UnparenthesizedMapTupleDictionaryCache =
    { Cache: System.Collections.Generic.Dictionary<Map<string, int> * MapTupleContext, int> }

let private simpleDictionaryCacheTryGet (cache: SimpleDictionaryCache) key =
    match cache.Cache.TryGetValue(key) with
    | true, value -> int64 value * 11L
    | false, _ -> 17L

let dictionaryRecordFieldTryGetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache: SimpleDictionaryCache =
            { Cache = System.Collections.Generic.Dictionary<string, int>() }
        cache.Cache.["a"] <- i + 3
        let key = if i % 2 = 0 then "a" else "missing"
        checksum <- checksum + simpleDictionaryCacheTryGet cache key
        i <- i + 1
    checksum

let private tupleDictionaryCacheTryGet (cache: TupleDictionaryCache) key =
    match cache.Cache.TryGetValue(key) with
    | true, value -> int64 value * 11L
    | false, _ -> 17L

let dictionaryTupleKeyRecordFieldTryGetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache: TupleDictionaryCache =
            { Cache = System.Collections.Generic.Dictionary<(string * int), int>() }
        cache.Cache.[("a", i % 3)] <- i + 3
        let key = if i % 2 = 0 then ("a", i % 3) else ("missing", i % 3)
        checksum <- checksum + tupleDictionaryCacheTryGet cache key
        i <- i + 1
    checksum

let private mapTupleDictionaryCacheTryGet (cache: MapTupleDictionaryCache) key =
    match cache.Cache.TryGetValue(key) with
    | true, value -> int64 value * 11L
    | false, _ -> 17L

let dictionaryMapTupleKeyRecordFieldTryGetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache: MapTupleDictionaryCache =
            { Cache = System.Collections.Generic.Dictionary<(Map<string, int> * MapTupleContext), int>() }
        let ctx =
            { Width = if i % 3 = 0 then 420 else 360
              Height = 640 }
        let mapKey = Map.empty |> Map.add "width" ctx.Width |> Map.add "height" ctx.Height
        cache.Cache.[(mapKey, ctx)] <- i + 3
        let key = if i % 2 = 0 then (mapKey, ctx) else (Map.empty, ctx)
        checksum <- checksum + mapTupleDictionaryCacheTryGet cache key
        i <- i + 1
    checksum

let dictionaryMapTupleKeyEmptyTryGetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache: MapTupleDictionaryCache =
            { Cache = System.Collections.Generic.Dictionary<(Map<string, int> * MapTupleContext), int>() }
        let ctx = { Width = 360; Height = 640 }
        let key = (Map.empty |> Map.add "width" ctx.Width, ctx)
        checksum <- checksum + mapTupleDictionaryCacheTryGet cache key
        i <- i + 1
    checksum

let private unparenthesizedMapTupleDictionaryCacheTryGet (cache: UnparenthesizedMapTupleDictionaryCache) key =
    match cache.Cache.TryGetValue(key) with
    | true, value -> int64 value * 11L
    | false, _ -> 17L

let dictionaryUnparenthesizedMapTupleKeyEmptyTryGetBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let cache: UnparenthesizedMapTupleDictionaryCache =
            { Cache = System.Collections.Generic.Dictionary<Map<string, int> * MapTupleContext, int>() }
        let ctx = { Width = 360; Height = 640 }
        let key = (Map.empty |> Map.add "width" ctx.Width, ctx)
        checksum <- checksum + unparenthesizedMapTupleDictionaryCacheTryGet cache key
        i <- i + 1
    checksum

let optionIsNoneBooleanChainBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let display =
            if i % 5 = 0 then ProbeInlineBlock
            elif i % 5 = 1 then ProbeInlineFlex
            else ProbeBlock
        let style =
            { Display = display
              Width = if i % 3 = 0 then None else Some (i + 7) }
        let widthScore =
            match style.Width with
            | Some w -> int64 (w % 17)
            | None -> 29L
        if (style.Display = ProbeInlineBlock || style.Display = ProbeInlineFlex) && style.Width.IsNone then
            checksum <- checksum + 101L + widthScore
        else
            checksum <- checksum + int64 (i % 11) + widthScore
        i <- i + 1
    checksum

let optionIsNoneQualifiedTupleBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let (style, seed) =
            if i % 7 = 0 then
                (QualifiedProbe.defaults, i)
            else
                QualifiedProbe.resolved i
        let widthScore =
            match style.Width with
            | Some w -> int64 (w % 19)
            | None -> 31L
        if (style.Display = QualifiedProbe.ProbeInlineBlock || style.Display = QualifiedProbe.ProbeInlineFlex) && style.Width.IsNone then
            checksum <- checksum + 107L + widthScore + int64 seed
        else
            checksum <- checksum + int64 (i % 13) + widthScore + int64 (seed % 5)
        i <- i + 1
    checksum

let charUpperLowerBench (iterations: int) =
    let sample = "aB-cZ9_yQ"
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let c = sample.[i % sample.Length]
        if Char.IsUpper c then
            checksum <- checksum + int64 (int c) * 3L + 11L
        elif Char.IsLower c then
            checksum <- checksum + int64 (int c) * 5L + 17L
        else
            checksum <- checksum + int64 (int c) * 7L + 23L
        i <- i + 1
    checksum

let stringJoinBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text =
            if i % 3 = 0 then "alpha  beta\tgamma"
            elif i % 3 = 1 then " one\n two \r three "
            else "solo"
        let words = text.Split([|' '; '\t'; '\n'; '\r'|], StringSplitOptions.RemoveEmptyEntries)
        let joined = String.Join(" ", words)
        checksum <- checksum + int64 joined.Length * 17L
        if joined.Length > 0 then
            checksum <- checksum + int64 (int joined.[0]) * 3L
            checksum <- checksum + int64 (int joined.[joined.Length - 1]) * 5L
        i <- i + 1
    checksum

let optionValueLengthBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 4 = 0 then Some [i; i + 1; i + 2]
            elif i % 4 = 1 then Some []
            elif i % 4 = 2 then Some [i]
            else None
        if values.IsSome then
            checksum <- checksum + int64 values.Value.Length * 29L + int64 (i % 17)
        else
            checksum <- checksum + 7L
        i <- i + 1
    checksum

let mutable private floatArrayOptionState: float[] option = None

let floatArrayOptionSliceBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [| float i; float (i + 1); float (i + 2); float (i + 3) |]
            else
                [| float (i + 5); float (i + 6); float (i + 7) |]
        let startIndex = i % 2
        let endIndex = min (startIndex + 2) values.Length
        let sliced = values.[startIndex .. endIndex - 1]
        floatArrayOptionState <- Some sliced
        if floatArrayOptionState.IsSome then
            checksum <- checksum + int64 floatArrayOptionState.Value.Length * 31L
            checksum <- checksum + int64 (int (floatArrayOptionState.Value |> Array.sum)) * 7L
            let stored = floatArrayOptionState.Value
            if stored.Length > 0 then
                checksum <- checksum + int64 (int stored.[0]) * 3L
        else
            checksum <- checksum + 11L
        i <- i + 1
    checksum

let regexReplaceBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text =
            if i % 3 = 0 then "500 px and 1.5 em"
            elif i % 3 = 1 then "no change"
            else "16 rem 20 vw 33%"
        let normalized =
            System.Text.RegularExpressions.Regex.Replace(
                text,
                @"(\d+\.?\d*)\s+(px|em|rem|%|vw|vh)",
                "$1$2")
        checksum <- checksum + int64 normalized.Length * 37L
        if normalized.Length > 0 then
            checksum <- checksum + int64 (int normalized.[0]) * 3L
            checksum <- checksum + int64 (int normalized.[normalized.Length - 1]) * 5L
        i <- i + 1
    checksum

type private GenericSides<'T> =
    { Top: 'T
      Bottom: 'T }

type private GenericBorder =
    { Width: float
      Code: int }

type private Cursor =
    { Input: string
      mutable Pos: int }

let private cursorAtEnd p =
    p.Pos >= p.Input.Length

let private cursorPeek p =
    if cursorAtEnd p then '\000' else p.Input.[p.Pos]

let private cursorAdvance p =
    p.Pos <- p.Pos + 1

let private nestedGenericRecordScore (padding: GenericSides<float>) (border: GenericSides<GenericBorder>) =
    if padding.Top = 0.0 && border.Top.Width > 0.0 then
        int64 border.Top.Code + int64 (int border.Top.Width) * 17L
    elif padding.Bottom = 0.0 && border.Bottom.Width > 0.0 then
        int64 border.Bottom.Code + int64 (int border.Bottom.Width) * 19L
    else
        3L

let nestedGenericRecordFieldChainBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let padding =
            { Top = if i % 2 = 0 then 0.0 else 1.0
              Bottom = if i % 3 = 0 then 0.0 else 2.0 }
        let border =
            { Top = { Width = float ((i % 5) + 1); Code = i % 11 }
              Bottom = { Width = float ((i % 7) + 1); Code = i % 13 } }
        checksum <- checksum + nestedGenericRecordScore padding border
        i <- i + 1
    checksum

let listAppendOptionToListBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let left = if i % 2 = 0 then Some (i + 3) else None
        let right = if i % 3 = 0 then Some (i + 7) else None
        let values = List.append (left |> Option.toList) (right |> Option.toList)
        for value in values do
            checksum <- checksum + int64 (value % 23) * 31L + int64 values.Length
        i <- i + 1
    checksum

let optionBindMapTryFindBench (iterations: int) =
    let values =
        Map.ofList [
            "a", "17"
            "b", "not-a-number"
            "c", "41"
        ]
    let parseIntOption (text: string) =
        match System.Int32.TryParse(text) with
        | true, value -> Some value
        | _ -> None
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let key =
            if i % 3 = 0 then "a"
            elif i % 3 = 1 then "b"
            else "missing"
        match values.TryFind key |> Option.bind parseIntOption with
        | Some value -> checksum <- checksum + int64 value * 37L + int64 (i % 11)
        | None -> checksum <- checksum + 19L + int64 (i % 7)
        i <- i + 1
    checksum

let boxOptionCastBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let payload = [ i; i + 1; i + 2 ]
        let boxed = if i % 2 = 0 then Some (box payload) else None
        match boxed with
        | Some value ->
            checksum <- checksum + if isNull value then 5L else int64 payload.Length * 17L + int64 (i % 29)
        | None ->
            checksum <- checksum + 7L
        i <- i + 1
    checksum

let mapChangeUpdateRemoveBench (iterations: int) =
    let mutable values = Map.empty<string, int>
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let key =
            if i % 3 = 0 then "a"
            elif i % 3 = 1 then "b"
            else "c"
        values <-
            values
            |> Map.change key (function
                | Some old when i % 5 = 0 -> None
                | Some old -> Some(old + (i % 7) + 1)
                | None -> Some((i % 11) + 3))
        match Map.tryFind key values with
        | Some value -> checksum <- checksum + int64 value * 13L + int64 (i % 17)
        | None -> checksum <- checksum + 23L + int64 (i % 19)
        i <- i + 1
    checksum

type private IntMapRecord = {
    NodeId: int
    Score: int
}

let intMapRecordTryFindBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values: Map<int, IntMapRecord> =
            Map.empty<int, IntMapRecord>
            |> Map.add 3 { NodeId = 3; Score = i + 30 }
            |> Map.add 6 { NodeId = 6; Score = i + 60 }
            |> Map.add 7 { NodeId = 7; Score = i + 70 }
        let key =
            if i % 4 = 0 then 7
            elif i % 4 = 1 then 3
            elif i % 4 = 2 then 6
            else 11
        match Map.tryFind key values with
        | Some value ->
            checksum <- checksum + int64 value.NodeId * 1000L + int64 value.Score
        | None ->
            checksum <- checksum + 17L + int64 (i % 13)
        i <- i + 1
    checksum

let listConcatBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let groups =
            [
                [ i; i + 1 ]
                []
                [ i + 2; i + 3; i % 7 ]
            ]
        let values = groups |> List.concat
        for value in values do
            checksum <- checksum + int64 (value % 31) * 11L + int64 values.Length
        i <- i + 1
    checksum

let listTryLastBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 4 = 0 then []
            else [ i % 7; i % 11; i % 13 ]
        match List.tryLast values with
        | Some value -> checksum <- checksum + int64 value * 17L + int64 values.Length
        | None -> checksum <- checksum + 23L

        let arrayValues =
            if i % 5 = 0 then [||]
            else [| i % 3; i % 5; i % 17; i % 19 |]
        match Array.tryLast arrayValues with
        | Some value -> checksum <- checksum + int64 value * 29L + int64 arrayValues.Length
        | None -> checksum <- checksum + 31L
        i <- i + 1
    checksum

let mapContainsKeyBench (iterations: int) =
    let mutable values =
        Map.empty<string, int>
        |> Map.add "a" 1
        |> Map.add "b" 2
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        if i % 4 = 0 then
            values <- values |> Map.change "c" (function Some old -> Some(old + 1) | None -> Some i)
        let key =
            if i % 3 = 0 then "a"
            elif i % 3 = 1 then "c"
            else "missing"
        if values |> Map.containsKey key then
            checksum <- checksum + 31L + int64 (i % 17)
        else
            checksum <- checksum + 7L + int64 (i % 11)
        i <- i + 1
    checksum

let defaultOfBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text = Unchecked.defaultof<string>
        let border = Unchecked.defaultof<GenericBorder>
        if isNull text then
            checksum <- checksum + 17L + int64 (i % 13)
        else
            checksum <- checksum + 3L
        if isNull (box border) then
            checksum <- checksum + 23L + int64 (i % 7)
        else
            checksum <- checksum + 5L
        i <- i + 1
    checksum

let floorFloatBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let value =
            if i % 2 = 0 then float i / 3.0 + 0.75
            else -((float i / 5.0) + 0.25)
        checksum <- checksum + int64 (int (floor value)) * 17L + int64 (i % 23)
        i <- i + 1
    checksum

let listFoldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [ i % 7; i % 11; i % 13 ]
        let sum = values |> List.fold (fun acc value -> acc + value * 3) 5
        let maxValue = List.fold max 0 values
        checksum <- checksum + int64 sum * 17L + int64 maxValue
        i <- i + 1
    checksum

let mapFoldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let baseMap =
            Map.empty<string, int>
            |> Map.add "base" (i % 5)
        let sourceMap =
            Map.empty<string, int>
            |> Map.add "a" (i % 7)
            |> Map.add "b" (i % 11)
            |> Map.add "c" (i % 13)
        let merged =
            Map.fold
                (fun (acc: Map<string, int>) (key: string) (value: int) -> Map.add key (value + i % 3 + key.Length) acc)
                baseMap
                sourceMap
        let sum = Map.fold (fun (acc: int) (key: string) (value: int) -> acc + value * 3 + key.Length) 0 merged
        checksum <- checksum + int64 sum * 19L + int64 (i % 17)
        i <- i + 1
    checksum

let optionPredicateUnqualifiedBench (iterations: int) =
    let attr (key: string) (attrs: (string * string) list) : string option =
        attrs |> List.tryPick (fun (k, v) -> if k = key then Some v else None)
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let attrs =
            if i % 2 = 0 then [ "disabled", "true"; "href", string i ]
            else [ "href", string i ]
        if Option.isSome (attr "href" attrs) then
            checksum <- checksum + 17L + int64 (i % 11)
        if Option.isNone (attr "disabled" attrs) then
            checksum <- checksum + 31L + int64 (i % 13)
        i <- i + 1
    checksum

let listIteriBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [ i % 5; i % 7; i % 11 ]
        values |> List.iteri (fun index value ->
            checksum <- checksum + int64 ((index + 1) * (value + 3)) + int64 (i % 13))
        i <- i + 1
    checksum

let listIndexedBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [ i % 5; i % 7; i % 11 ]
        for index, value in values |> List.indexed do
            checksum <- checksum + int64 ((index + 1) * (value + 3)) + int64 (i % 13)
        i <- i + 1
    checksum

type private IndexedRecord = {
    Id: int
    Weight: int
}

let listIndexedRecordBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [
                    { Id = i + 3; Weight = 5 }
                    { Id = i + 7; Weight = 11 }
                    { Id = i + 13; Weight = 17 }
                ]
            else
                [
                    { Id = i + 19; Weight = 23 }
                    { Id = i + 29; Weight = 31 }
                ]
        for index, value in values |> List.indexed do
            checksum <- checksum + int64 ((index + 1) * value.Id + value.Weight * 37)
        i <- i + 1
    checksum

type private NestedResizeRecord = {
    NodeId: int
    Children: NestedResizeRecord list
}

let resizeArrayNestedRecordListOfSeqBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let leaf id =
            { NodeId = id + i % 3; Children = [] }
        let firstGrandchildChildren = ResizeArray<NestedResizeRecord>()
        firstGrandchildChildren.Add(leaf 6)
        firstGrandchildChildren.Add(leaf 7)
        let firstGrandchild =
            {
                NodeId = 5 + i % 3
                Children = firstGrandchildChildren |> List.ofSeq
            }
        let firstChildChildren = ResizeArray<NestedResizeRecord>()
        firstChildChildren.Add(firstGrandchild)
        firstChildChildren.Add({ NodeId = 8 + i % 3; Children = [leaf 9; leaf 10] })
        let firstChild =
            {
                NodeId = 4 + i % 3
                Children = firstChildChildren |> List.ofSeq
            }
        match firstChild.Children with
        | nested :: _ ->
            match nested.Children with
            | a :: b :: _ ->
                checksum <-
                    checksum
                    + int64 firstChild.NodeId * 1000000000000000L
                    + int64 nested.NodeId * 1000000000000L
                    + int64 a.NodeId * 1000000000L
                    + int64 b.NodeId * 1000000L
                    + int64 nested.Children.Length
            | _ ->
                checksum <- checksum + 17L
        | _ ->
            checksum <- checksum + 31L
        i <- i + 1
    checksum

let listMap2Bench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let left = [ i % 5; i % 7; i % 11 ]
        let right = [ i % 13; i % 17; i % 19 ]
        let values = (left, right) ||> List.map2 (fun a b -> a * 3 + b * 5)
        checksum <- checksum + int64 (values |> List.fold (fun acc value -> acc + value) 0) * 23L + int64 (i % 29)
        i <- i + 1
    checksum

let collectionMinMaxByBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let listValues =
            [
                { Width = float ((i % 9) + 7); Code = i % 17 }
                { Width = float ((i % 5) + 3); Code = i % 19 }
                { Width = float ((i % 7) + 5); Code = i % 23 }
            ]
        let arrayValues =
            [|
                { Width = float ((i % 11) + 1); Code = i % 13 }
                { Width = float ((i % 13) + 2); Code = i % 29 }
                { Width = float ((i % 3) + 4); Code = i % 31 }
            |]
        let narrowest = listValues |> List.minBy (fun value -> value.Width)
        let highestCode = arrayValues |> Array.maxBy (fun value -> value.Code)
        checksum <-
            checksum
            + int64 (int narrowest.Width) * 37L
            + int64 narrowest.Code * 11L
            + int64 highestCode.Code * 17L
            + int64 (int highestCode.Width) * 5L
        i <- i + 1
    checksum

let optionOrElseWithLazyBench (iterations: int) =
    let mutable fallbackCalls = 0
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let source =
            if i % 3 = 0 then Some (i + 5)
            else None
        let fallback () =
            fallbackCalls <- fallbackCalls + 1
            if i % 2 = 0 then Some (i + 11) else None
        match source |> Option.orElseWith fallback with
        | Some value -> checksum <- checksum + int64 value * 13L + int64 fallbackCalls
        | None -> checksum <- checksum + 17L + int64 fallbackCalls
        i <- i + 1
    checksum + int64 fallbackCalls * 101L

let inputPosRecordInferenceBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let text =
            if i % 3 = 0 then "abc"
            elif i % 3 = 1 then "a9"
            else ""
        let p = { Input = text; Pos = 0 }
        while not (cursorAtEnd p) do
            let c = cursorPeek p
            checksum <- checksum + int64 (int c) * 7L + int64 p.Pos
            cursorAdvance p
        checksum <- checksum + int64 p.Input.Length * 11L + int64 p.Pos * 13L
        i <- i + 1
    checksum

let collectionSortWithBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            [
                i % 7
                (i + 5) % 11
                (i + 3) % 13
                i % 5
            ]
        let sorted =
            values
            |> List.sortWith (fun a b ->
                let parity = compare (a % 2) (b % 2)
                if parity <> 0 then parity else compare b a)
        let arraySorted =
            [| i % 17; (i + 2) % 19; (i + 4) % 23 |]
            |> Array.sortWith (fun a b -> compare b a)
        checksum <-
            checksum
            + int64 (sorted |> List.fold (fun acc value -> acc * 31 + value) 7)
            + int64 (arraySorted |> Array.fold (fun acc value -> acc * 17 + value) 3)
        i <- i + 1
    checksum

let collectionSumByBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let listValues =
            [
                { Width = float ((i % 7) + 1); Code = i % 11 }
                { Width = float ((i % 5) + 2); Code = i % 13 }
                { Width = float ((i % 3) + 3); Code = i % 17 }
            ]
        let arrayValues =
            [|
                { Width = float ((i % 9) + 4); Code = i % 19 }
                { Width = float ((i % 4) + 5); Code = i % 23 }
            |]
        let codeTotal = listValues |> List.sumBy (fun value -> value.Code + int value.Width)
        let widthTotal = arrayValues |> Array.sumBy (fun value -> value.Width + float (value.Code % 3))
        checksum <- checksum + int64 codeTotal * 17L + int64 (int widthTotal) * 23L + int64 (i % 29)
        i <- i + 1
    checksum

let localRecFunctionValueSumByBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [ i % 7; (i + 3) % 11; (i + 5) % 13 ]
        let rec recursiveScore =
            function
            | value when value <= 0 -> 0.0
            | value when value % 2 = 0 -> float value
            | value -> recursiveScore (value - 1)
        let rec fixedScore available =
            function
            | value when recursiveScore value > 0.0 -> 0.0
            | value -> available + float value
        let scoreTotal = values |> List.sumBy recursiveScore
        let fixedTotal = values |> List.sumBy (fixedScore (float (i % 5)))
        checksum <- checksum + int64 (int scoreTotal) * 31L + int64 (int fixedTotal) * 37L + int64 (i % 17)
        i <- i + 1
    checksum

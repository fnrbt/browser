module Browser.FSharpSetConstructorBench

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
        if envFlag "JS_CPS_ENV_DEFAULT_REGRESSION_MUST_BE_UNSET" then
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

let emptyListSortByThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let empty =
            if i % 2 = 0 then
                []
            else
                [] |> List.rev
        empty
        |> List.sortBy id
        |> List.iter (fun value -> checksum <- checksum + int64 value)
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

type private MiniLayerItem =
    | MiniNormal of int
    | MiniLayer of string option * MiniLayerItem list
    | MiniLayerStatement of string list

type private MiniIndexedItem =
    { Item: MiniLayerItem
      ItemIndex: int }

type private MiniRecordItem =
    { Name: string
      Value: MiniLayerItem
      Order: int
      Important: bool }

let private collectMiniLayeredItems collectItem indexedItems =
    let mutable nameToIndex = Map.empty<string, int>
    let mutable next = 0
    let registerName n =
        match Map.tryFind n nameToIndex with
        | Some existing -> existing
        | None ->
            let i = next
            nameToIndex <- Map.add n i nameToIndex
            next <- next + 1
            i
    let registerAnonymous () =
        let i = next
        next <- next + 1
        i
    let results = ResizeArray<int64>()
    let addValues activeLayer values =
        match activeLayer with
        | Some layerOrder ->
            values |> List.iter (fun value -> results.Add(value + int64 layerOrder))
        | None ->
            values |> List.iter results.Add

    let rec collectItems itemIndex activeLayer activeLayerName nestedIdx items =
        let mutable nextNestedIdx = nestedIdx
        for item in items do
            match item with
            | MiniNormal value ->
                collectItem (itemIndex * 100000 + nextNestedIdx * 1000) value |> addValues activeLayer
                nextNestedIdx <- nextNestedIdx + 1
            | MiniLayer (name, children) ->
                let layerName =
                    match name with
                    | Some n ->
                        match activeLayerName with
                        | Some parent -> Some (parent + "." + n)
                        | None -> Some n
                    | None -> None
                let layerOrder =
                    match layerName with
                    | Some n -> registerName n
                    | None -> registerAnonymous ()
                nextNestedIdx <- collectItems itemIndex (Some layerOrder) layerName nextNestedIdx children
            | MiniLayerStatement names ->
                for n in names do
                    let qualified =
                        match activeLayerName with
                        | Some parent -> parent + "." + n
                        | None -> n
                    registerName qualified |> ignore
        nextNestedIdx

    indexedItems
    |> List.sortBy (fun indexedItem -> indexedItem.ItemIndex)
    |> List.iter (fun indexedItem ->
        match indexedItem.Item with
        | MiniLayerStatement names ->
            for n in names do registerName n |> ignore
        | _ ->
            collectItems indexedItem.ItemIndex None None 0 [indexedItem.Item] |> ignore)
    results |> Seq.toList

let emptyMiniLayeredThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let emptyItems : MiniIndexedItem list = []
        let collected =
            collectMiniLayeredItems
                (fun orderBase value -> [int64 orderBase + int64 value])
                emptyItems
        checksum <- checksum + int64 collected.Length
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

let emptyResizeArrayRecordToListThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let results = ResizeArray<MiniRecordItem>()
        let collected = results |> Seq.toList
        checksum <- checksum + int64 collected.Length
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

let resizeArrayToListSecondPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = ResizeArray<int>()
        values.Add(11 + (i &&& 1))
        values.Add(13 + (i &&& 1))
        values.Add(17)
        let listValues = values |> Seq.toList
        checksum <-
            checksum
            + match listValues with
              | _ :: second :: _ -> int64 second
              | _ -> -1L
        i <- i + 1
    checksum

let largeClosureThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let a0 = i + 1
        let a1 = i + 2
        let a2 = i + 3
        let a3 = i + 4
        let a4 = i + 5
        let a5 = i + 6
        let a6 = i + 7
        let a7 = i + 8
        let a8 = i + 9
        let a9 = i + 10
        let a10 = i + 11
        let a11 = i + 12
        let a12 = i + 13
        let a13 = i + 14
        let a14 = i + 15
        let a15 = i + 16
        let a16 = i + 17
        let f x =
            x + a0 + a1 + a2 + a3 + a4 + a5 + a6 + a7 + a8
            + a9 + a10 + a11 + a12 + a13 + a14 + a15 + a16
        let g = f
        checksum <- checksum + int64 (g 0)
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

let largeClosure33ThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let a0 = i + 1
        let a1 = i + 2
        let a2 = i + 3
        let a3 = i + 4
        let a4 = i + 5
        let a5 = i + 6
        let a6 = i + 7
        let a7 = i + 8
        let a8 = i + 9
        let a9 = i + 10
        let a10 = i + 11
        let a11 = i + 12
        let a12 = i + 13
        let a13 = i + 14
        let a14 = i + 15
        let a15 = i + 16
        let a16 = i + 17
        let a17 = i + 18
        let a18 = i + 19
        let a19 = i + 20
        let a20 = i + 21
        let a21 = i + 22
        let a22 = i + 23
        let a23 = i + 24
        let a24 = i + 25
        let a25 = i + 26
        let a26 = i + 27
        let a27 = i + 28
        let a28 = i + 29
        let a29 = i + 30
        let a30 = i + 31
        let a31 = i + 32
        let a32 = i + 33
        let f x =
            x + a0 + a1 + a2 + a3 + a4 + a5 + a6 + a7 + a8
            + a9 + a10 + a11 + a12 + a13 + a14 + a15 + a16
            + a17 + a18 + a19 + a20 + a21 + a22 + a23 + a24
            + a25 + a26 + a27 + a28 + a29 + a30 + a31 + a32
        let g = f
        checksum <- checksum + int64 (g 0)
        checksum <-
            checksum
            + match values with
              | first :: second :: _ -> int64 first * 1000L + int64 second
              | first :: _ -> int64 first * 1000L - 1L
              | [] -> -7L
        i <- i + 1
    checksum

let largeRootClosure33ThenTwoConsPatternBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values = [11; 13]
        let a0 = "a0"
        let a1 = "a1"
        let a2 = "a2"
        let a3 = "a3"
        let a4 = "a4"
        let a5 = "a5"
        let a6 = "a6"
        let a7 = "a7"
        let a8 = "a8"
        let a9 = "a9"
        let a10 = "a10"
        let a11 = "a11"
        let a12 = "a12"
        let a13 = "a13"
        let a14 = "a14"
        let a15 = "a15"
        let a16 = "a16"
        let a17 = "a17"
        let a18 = "a18"
        let a19 = "a19"
        let a20 = "a20"
        let a21 = "a21"
        let a22 = "a22"
        let a23 = "a23"
        let a24 = "a24"
        let a25 = "a25"
        let a26 = "a26"
        let a27 = "a27"
        let a28 = "a28"
        let a29 = "a29"
        let a30 = "a30"
        let a31 = "a31"
        let a32 = "a32"
        let f x =
            x + a0.Length + a1.Length + a2.Length + a3.Length + a4.Length
            + a5.Length + a6.Length + a7.Length + a8.Length + a9.Length
            + a10.Length + a11.Length + a12.Length + a13.Length + a14.Length
            + a15.Length + a16.Length + a17.Length + a18.Length + a19.Length
            + a20.Length + a21.Length + a22.Length + a23.Length + a24.Length
            + a25.Length + a26.Length + a27.Length + a28.Length + a29.Length
            + a30.Length + a31.Length + a32.Length
        let g = f
        checksum <- checksum + int64 (g 0)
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

let private stringByteTupleMap =
    Map.ofList [
        "alpha", (1uy, 2uy, 3uy, 4uy)
        "beta", (5uy, 7uy, 11uy, 13uy)
        "gamma", (17uy, 19uy, 23uy, 29uy)
    ]

let private scoreByteTupleMap key =
    match Map.tryFind key stringByteTupleMap with
    | Some (a, b, c, d) ->
        int64 a * 1000000L + int64 b * 10000L + int64 c * 100L + int64 d
    | None ->
        -31L

let stringByteTupleMapTryFindBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let key =
            if i % 4 = 0 then "alpha"
            elif i % 4 = 1 then "beta"
            elif i % 4 = 2 then "gamma"
            else "missing"
        checksum <- checksum + scoreByteTupleMap key + int64 (i % 17)
        i <- i + 1
    checksum

let arrayToListPipeBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            [| "alpha"; "beta"; "gamma" |]
            |> Array.toList
        match values with
        | first :: second :: rest ->
            checksum <- checksum + int64 first.Length * 101L + int64 second.Length * 103L + int64 rest.Length * 107L
        | _ ->
            checksum <- checksum - 31L
        i <- i + 1
    checksum

module private LocalSpecificityLike =
    type Score = int * int * int * int

    let zero : Score = (0, 0, 0, 0)

    let max left right =
        let (a1, b1, c1, d1) = left
        let (a2, b2, c2, d2) = right
        if (a1, b1, c1, d1) > (a2, b2, c2, d2) then
            (a1, b1, c1, d1)
        else
            (a2, b2, c2, d2)

let localQualifiedMaxFoldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [(0, 1, i % 5, 2); (0, 1, 3, 4); (0, 0, 9, 9)]
            else
                [(0, 0, i % 7, 8); (0, 1, 2, 3)]
        let (a, b, c, d) =
            values |> List.fold LocalSpecificityLike.max LocalSpecificityLike.zero
        checksum <- checksum + int64 a * 1000000L + int64 b * 10000L + int64 c * 100L + int64 d
        i <- i + 1
    checksum

let resizeArrayToArrayBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let buf = ResizeArray<int>()
        buf.Add(i)
        buf.Add(i + 3)
        let values = buf.ToArray()
        checksum <- checksum + int64 values.[0] * 17L + int64 values.[1] * 19L + int64 values.Length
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

type private RecursiveStringRecord = {
    Name: string
    Weight: int64
}

let private scoreProbeString (text: string) =
    let mutable score = int64 text.Length * 13L
    for c in text do
        score <- score + int64 (int c)
    score

let rec private scoreRecursiveStringRecords index values =
    match values with
    | [] -> 0L
    | value :: rest ->
        int64 index * 1013L
        + scoreProbeString value.Name * 1019L
        + value.Weight
        + scoreRecursiveStringRecords (index + 1) rest

let recursiveStringRecordListBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let values =
            if i % 2 = 0 then
                [
                    { Name = "display"; Weight = 17L }
                    { Name = "width"; Weight = 19L }
                    { Name = "padding"; Weight = 23L }
                    { Name = "margin"; Weight = 29L }
                    { Name = "border"; Weight = 31L }
                ]
            else
                [
                    { Name = "height"; Weight = 37L }
                    { Name = "color"; Weight = 41L }
                    { Name = "overflow"; Weight = 43L }
                ]
        checksum <- checksum + int64 values.Length * 100003L + scoreRecursiveStringRecords 1 values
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

type private FunctionArgRootValue =
    | FunctionArgKeyword of string
    | FunctionArgLength of float * string

type private FunctionArgRecord =
    { Name: string
      Value: FunctionArgRootValue
      Order: int }

type private FunctionArgContainer =
    { Main: FunctionArgRecord list
      Media: FunctionArgRecord list
      Other: FunctionArgRecord list
      Count: int }

type private FunctionArgRule =
    { RuleIndex: int
      Decls: FunctionArgRecord list }

let private scoreFunctionArgRootValue value =
    match value with
    | FunctionArgKeyword text -> 1000L + int64 text.Length * 17L
    | FunctionArgLength(number, unitName) -> 9000L + int64 (int number) * 31L + int64 unitName.Length * 43L

let private allocateWithUnusedFunctionArg (callback: FunctionArgRecord -> FunctionArgRecord list) (items: FunctionArgRecord list) =
    let buffer = ResizeArray<FunctionArgRecord>()
    let addNoise name order =
        buffer.Add(
            { Name = name
              Value = FunctionArgKeyword name
              Order = order })
    addNoise "alpha" 1
    addNoise "beta" 2
    addNoise "gamma" 3
    if items.IsEmpty then
        callback { Name = "fallback"; Value = FunctionArgKeyword "none"; Order = 0 } |> ignore
    buffer |> Seq.toList

let functionArgRootPreservationBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let target =
            { Name = "width"
              Value = FunctionArgLength(float (360 + i % 3), "px")
              Order = i }
        let localCollector item =
            [
                { Name = item.Name
                  Value = item.Value
                  Order = item.Order + 1 }
            ]
        allocateWithUnusedFunctionArg localCollector [] |> ignore
        checksum <- checksum + scoreFunctionArgRootValue target.Value + int64 target.Order
        i <- i + 1
    checksum

// A traced list parameter must remain rooted while a callee allocates, even
// before the first match/load that would otherwise reveal it as a reference.
let private allocateBeforeListRead () =
    let scratch =
        Array.init 640 (fun n ->
            "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx" + string n)
    int64 scratch.[scratch.Length - 1].Length

let private scoreRootedName (name: string) =
    int64 name.Length * 37L + int64 (int name.[name.Length - 1]) * 11L

let private scoreTopLevelListParameter (items: string list) =
    let seed = allocateBeforeListRead ()
    let rec visit remaining total =
        match remaining with
        | [] -> total
        | name :: rest -> visit rest (total + scoreRootedName name)
    visit items seed

let functionArgListBeforeReadBench (iterations: int) =
    let mutable checksum = 0L
    for i in 0 .. iterations - 1 do
        let suffix = string (i % 5)
        let names = [ "aa" + suffix; "bb" + suffix ]
        let scoreLocalListParameter (items: string list) =
            let seed = allocateBeforeListRead ()
            List.fold (fun total name -> total + scoreRootedName name) seed items
        let top = scoreTopLevelListParameter names
        let local = scoreLocalListParameter names
        checksum <- checksum + top * 100L + local
    checksum

let functionArgRecordFieldAfterHelperBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let target =
            { Name = "width"
              Value = FunctionArgLength(float (360 + i % 3), "px")
              Order = i }
        let container =
            { Main = [ target ]
              Media = []
              Other = []
              Count = 1 }
        let localCollector item =
            [
                { Name = item.Name
                  Value = item.Value
                  Order = item.Order + container.Count }
            ]
        allocateWithUnusedFunctionArg localCollector (container.Media @ container.Other) |> ignore
        match container.Main with
        | first :: _ ->
            checksum <- checksum + scoreFunctionArgRootValue first.Value + int64 first.Order
        | [] ->
            checksum <- checksum + 17L
        i <- i + 1
    checksum

let functionArgEscapedLocalDirectCallBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let decls =
            [
                { Name = "display"; Value = FunctionArgKeyword "block"; Order = 0 }
                { Name = "width"; Value = FunctionArgLength(float (360 + i % 3), "px"); Order = 1 }
            ]
        let rule = { RuleIndex = i % 5; Decls = decls }
        let container =
            { Main = decls
              Media = []
              Other = []
              Count = 1 }
        let collectDecls origin orderBase item =
            item.Decls
            |> List.mapi (fun declIndex decl ->
                { Name = decl.Name
                  Value = decl.Value
                  Order = origin + orderBase + declIndex })
        allocateWithUnusedFunctionArg (fun item -> collectDecls 0 0 { RuleIndex = 0; Decls = [ item ] }) (container.Media @ container.Other) |> ignore
        match collectDecls container.Count (rule.RuleIndex * 1000) rule with
        | _ :: second :: _ ->
            checksum <- checksum + scoreFunctionArgRootValue second.Value + int64 second.Order
        | _ ->
            checksum <- checksum + 17L
        i <- i + 1
    checksum

// --- dead cons-head recursion (regression gate) ------------------------------------------------
// A `_ :: rest` cons match whose HEAD is DEAD leaves the list element type UNCONSTRAINED, so the
// recursive local `loop` generalises to `'a list -> ...`. Its self-reference is then a type
// instantiation (`loop<'a>`), which the typed front-end used to lower to an under-applied
// `fsharp_call(loop)()` wrapped in an outer call - a malformed double-call that never terminated
// (input-independent stack overflow). The monomorphic sibling below (`h :: rest`, head used) is
// the control: it already lowered to a clean single call. Both must equal the .NET oracle.
let private deadConsHeadCount (items: int list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | _ :: rest -> loop rest (acc + 1L)
    loop items 0L

let private liveConsHeadSum (items: int list) =
    let rec loop remaining acc =
        match remaining with
        | [] -> acc
        | h :: rest -> loop rest (acc + int64 h)
    loop items 0L

let deadConsHeadCountBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let items =
            if i % 4 = 0 then [11; 13; 17; 19; 23]
            elif i % 4 = 1 then [11]
            elif i % 4 = 2 then [11; 13; 17]
            else []
        checksum <- checksum + (int64 i + 1L) * deadConsHeadCount items
        i <- i + 1
    checksum

let liveConsHeadSumBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let items =
            if i % 4 = 0 then [11; 13; 17; 19; 23]
            elif i % 4 = 1 then [11]
            elif i % 4 = 2 then [11; 13; 17]
            else []
        checksum <- checksum + (int64 i + 1L) * liveConsHeadSum items
        i <- i + 1
    checksum

// Under-application of a record-field function must capture, not invoke, the callee.
type private PartialFieldHost = { Join: string -> string -> string }
type private PartialFieldEffects = { mutable Count: int }

let private choosePartialFieldHost (effects: PartialFieldEffects) (host: PartialFieldHost) =
    effects.Count <- effects.Count + 1
    host

let private partialFieldPrefix (effects: PartialFieldEffects) =
    let value = if effects.Count = 1 then "prefix" else "wrong"
    effects.Count <- effects.Count + 10
    value

let partialRecordFieldBench (iterations: int) =
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        let effects = { Count = 0 }
        let host = { Join = fun prefix suffix -> prefix + ":" + suffix }
        let join = (choosePartialFieldHost effects host).Join (partialFieldPrefix effects)
        effects.Count <- effects.Count + 100
        let first = join "one"
        let second = join "two"
        checksum <- checksum + int64 effects.Count
        if first = "prefix:one" then checksum <- checksum + 1000L
        if second = "prefix:two" then checksum <- checksum + 10000L
        // A function that performs an effect before returning another function has physical
        // arity one even though its F# type has two arrows.
        let eagerEffects = { Count = 0 }
        let effectful = { Join = fun prefix ->
            eagerEffects.Count <- eagerEffects.Count + 1
            fun suffix -> prefix + ":" + suffix }
        let later = effectful.Join "eager"
        let countBeforeCall = eagerEffects.Count
        let result = later "value"
        if countBeforeCall = 1 && eagerEffects.Count = 1 && result = "eager:value" then
            checksum <- checksum + 100000L
    checksum

// The first physical call returns a closure which captures an unboxed float.
// Both a fully applied chain and a stored partial must execute both stages.
type private PhysicalArityFieldHost = { Eval: float -> float -> float }

let physicalArityRecordFieldBench (iterations: int) =
    let mutable checksum = 0L
    for i in 0 .. iterations - 1 do
        let effects = { Count = 0 }
        let host = { Eval = fun left ->
            effects.Count <- effects.Count + 1
            let captured = left + 0.5
            fun right ->
                effects.Count <- effects.Count + 10
                captured + right }
        let offset = float (i % 7) + 0.25
        let fullyApplied = host.Eval offset 2.0
        let stored = host.Eval (offset + 4.0)
        let beforeStoredCall = effects.Count
        let fromStored = stored 3.25
        // A full application evaluates the callee and both arguments before
        // entering either body. A partial application enters its first body
        // before the later argument is evaluated.
        let order = { Count = 0 }
        let mark digit = order.Count <- order.Count * 10 + digit
        let argument digit value = mark digit; value
        let chooseHost () : PhysicalArityFieldHost =
            mark 1
            { Eval = fun left ->
                mark 4
                fun right ->
                    mark 5
                    left + right }
        let _full = (chooseHost()).Eval (argument 2 1.25) (argument 3 2.5)
        let fullOrder = order.Count
        order.Count <- 0
        let partial = (chooseHost()).Eval (argument 2 1.25)
        let partialOrder = order.Count
        let _completed = partial (argument 3 2.5)
        checksum <-
            checksum
            + int64 effects.Count * 100000L
            + int64 beforeStoredCall * 1000L
            + int64 (fullyApplied * 4.0) * 10L
            + int64 (fromStored * 4.0)
            + int64 fullOrder * 10000L
            + int64 partialOrder * 100L
            + int64 order.Count
    checksum

// A function-valued record field has twelve logical arguments but can have
// either twelve physical parameters or three four-argument closures.
type private TwelveArgFieldHost = {
    Apply: string -> float -> int -> int -> int -> int
           -> int -> int -> int -> int -> int -> string -> int
}

let private scoreTwelve (name: string) (scale: float) a b c d e f g h j (late: string) =
    name.Length * 100 + int (scale * 4.0) * 10
    + a + 2 * b + 3 * c + 4 * d + 5 * e
    + 6 * f + 7 * g + 8 * h + 9 * j
    + late.Length * 13 + int late.[5]

let twelveArgRecordFieldBench (iterations: int) =
    let mutable checksum = 0L
    for i in 0 .. iterations - 1 do
        let effects = { Count = 0 }
        let directHost : TwelveArgFieldHost =
            { Apply = fun name scale a b c d e f g h j late ->
                effects.Count <- effects.Count + 1000
                scoreTwelve name scale a b c d e f g h j late }
        let splitHost : TwelveArgFieldHost =
            { Apply = fun name scale a b ->
                effects.Count <- effects.Count + 1
                fun c d e f ->
                    let temporary = Array.init 24 (fun n -> name + string n)
                    effects.Count <- effects.Count + 10 * temporary.Length / 24
                    fun g h j late ->
                        effects.Count <- effects.Count + 100
                        scoreTwelve name scale a b c d e f g h j late }
        let name = "root-" + string (i % 3)
        let late = "late-" + string (i % 5)
        let partial =
            (if i % 2 = 0 then directHost.Apply else splitHost.Apply)
                name 1.25 1 2
        let afterFour = effects.Count
        let middle = partial 3 4 5 6
        let afterEight = effects.Count
        let fromPartial = middle 7 8 9 late
        let afterPartial = effects.Count
        let fullyApplied =
            (if i % 2 = 0 then splitHost.Apply else directHost.Apply)
                name 1.25 1 2 3 4 5 6 7 8 9 late
        checksum <-
            checksum + int64 afterFour * 1000000L
            + int64 afterEight * 10000L
            + int64 afterPartial * 100L
            + int64 effects.Count
            + int64 fromPartial * 10L
            + int64 fullyApplied
    checksum

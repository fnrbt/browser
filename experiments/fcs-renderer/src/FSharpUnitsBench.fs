module Browser.FSharpUnitsBench

open Browser.CssParser
open Browser.Units

let private scaled value =
    int64 (value * 100.0)

let private scoreOption value =
    match value with
    | Some px -> scaled px
    | None -> -97L

let private unitScore ctx iteration =
    let ctx =
        if iteration % 3 = 0 then
            { ctx with ContainingWidth = None; ContainingHeight = None }
        elif iteration % 3 = 1 then
            Context.withContainingWidth (240.0 + float (iteration % 11) * 8.0) ctx
        else
            ctx
            |> Context.withContainingWidth (320.0 + float (iteration % 17) * 5.0)
            |> Context.withContainingHeight (180.0 + float (iteration % 13) * 4.0)

    let baseLen = 5.0 + float (iteration % 9)
    let calc =
        CalcAdd(
            CalcLength(baseLen, "em"),
            CalcClamp(
                CalcLength(8.0, "px"),
                CalcSub(CalcLength(50.0, "%"), CalcLength(1.5, "rem")),
                CalcMax [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]))

    scoreOption (lengthToPixels ctx baseLen "px")
    + scoreOption (lengthToPixels ctx 2.0 "em")
    + scoreOption (lengthToPixels ctx 1.25 "rem")
    + scoreOption (lengthToPixels ctx 50.0 "%")
    + scoreOption (lengthToPixels ctx 10.0 "vw")
    + scoreOption (lengthToPixels ctx 10.0 "vh")
    + scoreOption (evalCalc ctx calc)
    + scaled (resolveOr ctx (Length(42.0, "px")) -1.0)
    + scaled (resolveOr ctx (Keyword "auto") 7.0)

let private baseContext () =
    {
        Context.defaults with
            RootFontSize = 18.0
            FontSize = 14.0
            ViewportWidth = 1024.0
            ViewportHeight = 768.0
            ChRatio = 0.55
            ExRatio = 0.48
    }

let private contextFor iteration =
    let ctx = baseContext ()
    if iteration % 3 = 0 then
        { ctx with ContainingWidth = None; ContainingHeight = None }
    elif iteration % 3 = 1 then
        Context.withContainingWidth (240.0 + float (iteration % 11) * 8.0) ctx
    else
        ctx
        |> Context.withContainingWidth (320.0 + float (iteration % 17) * 5.0)
        |> Context.withContainingHeight (180.0 + float (iteration % 13) * 4.0)

let private calcFor iteration =
    let baseLen = 5.0 + float (iteration % 9)
    CalcAdd(
        CalcLength(baseLen, "em"),
        CalcClamp(
            CalcLength(8.0, "px"),
            CalcSub(CalcLength(50.0, "%"), CalcLength(1.5, "rem")),
            CalcMax [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]))

let private calcBaseLengthFor iteration =
    CalcLength(5.0 + float (iteration % 9), "em")

let private calcSubFor _ =
    CalcSub(CalcLength(50.0, "%"), CalcLength(1.5, "rem"))

let private calcMaxFor _ =
    CalcMax [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]

let private calcClampFor _ =
    CalcClamp(
        CalcLength(8.0, "px"),
        CalcSub(CalcLength(50.0, "%"), CalcLength(1.5, "rem")),
        CalcMax [CalcLength(32.0, "px"); CalcLength(12.0, "vw")])

let private runProbe iterations probe =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + probe i
        i <- i + 1
    checksum

let unitsLengthPxBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) (5.0 + float (i % 9)) "px"))

let unitsLengthEmBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) 2.0 "em"))

let unitsLengthRemBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) 1.25 "rem"))

let unitsLengthPercentBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) 50.0 "%"))

let unitsLengthVwBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) 10.0 "vw"))

let unitsLengthVhBench iterations =
    runProbe iterations (fun i -> scoreOption (lengthToPixels (contextFor i) 10.0 "vh"))

let unitsEvalCalcBench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (calcFor i)))

let unitsEvalCalcBaseLengthBench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (calcBaseLengthFor i)))

let unitsEvalCalcSubBench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (calcSubFor i)))

let unitsEvalCalcMaxBench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (calcMaxFor i)))

let unitsEvalCalcMaxInternalsBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let args = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let values = args |> List.choose (evalCalcTyped ctx)
        let propertyLength = int64 values.Length
        let sameKind =
            match values with
            | (_, k0) :: _ when values |> List.forall (fun (_, k) -> k = k0) -> 1L
            | _ -> 0L
        let maxValue =
            match values with
            | [] -> -97L
            | _ -> scaled (values |> List.map fst |> List.max)
        propertyLength * 100000000L + sameKind * 10000L + maxValue)

let unitsEvalCalcMaxArg0Bench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (CalcLength(32.0, "px"))))

let unitsEvalCalcMaxArg1Bench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (CalcLength(12.0, "vw"))))

let private scoreTyped value =
    match value with
    | Some (px, _) -> scaled px
    | None -> -97L

let private chooseConst _ctx _expr =
    Some 1L

let unitsChooseConstDirectBench iterations =
    runProbe iterations (fun i ->
        match chooseConst (contextFor i) (CalcLength(32.0, "px")) with
        | Some value -> value
        | None -> -97L)

let unitsPartialChooseConstLengthBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let args = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let values = args |> List.choose (chooseConst ctx)
        int64 values.Length)

let unitsBoundPartialChooseConstLengthBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let f = chooseConst ctx
        let args = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let values = args |> List.choose f
        int64 values.Length)

let unitsBoundPartialChooseConstManualLoopBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let f = chooseConst ctx
        let values = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let mutable rest = values
        let mutable count = 0L
        while not rest.IsEmpty do
            match f rest.Head with
            | Some _ -> count <- count + 1L
            | None -> ()
            rest <- rest.Tail
        count)

let unitsEvalCalcTypedDirectArg0Bench iterations =
    runProbe iterations (fun i ->
        scoreTyped (evalCalcTyped (contextFor i) (CalcLength(32.0, "px"))))

let unitsEvalCalcTypedDirectArg1Bench iterations =
    runProbe iterations (fun i ->
        scoreTyped (evalCalcTyped (contextFor i) (CalcLength(12.0, "vw"))))

let unitsEvalCalcTypedPartialArg0Bench iterations =
    runProbe iterations (fun i ->
        let f = evalCalcTyped (contextFor i)
        scoreTyped (f (CalcLength(32.0, "px"))))

let unitsEvalCalcTypedApplyLocalBench iterations =
    let apply f value = f value
    runProbe iterations (fun i ->
        scoreTyped (apply (evalCalcTyped (contextFor i)) (CalcLength(32.0, "px"))))

let unitsEvalCalcMaxChooseLambdaLengthBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let args = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let values = args |> List.choose (fun expr -> evalCalcTyped ctx expr)
        int64 values.Length)

let unitsEvalCalcMaxChooseLengthBench iterations =
    runProbe iterations (fun i ->
        let ctx = contextFor i
        let args = [CalcLength(32.0, "px"); CalcLength(12.0, "vw")]
        let values = args |> List.choose (evalCalcTyped ctx)
        int64 values.Length)

let unitsOptionChooseLengthBench iterations =
    runProbe iterations (fun _ ->
        let values = [Some 1L; Some 2L] |> List.choose id
        int64 values.Length)

let unitsEvalCalcClampBench iterations =
    runProbe iterations (fun i -> scoreOption (evalCalc (contextFor i) (calcClampFor i)))

let unitsResolveLengthBench iterations =
    runProbe iterations (fun i -> scaled (resolveOr (contextFor i) (Length(42.0, "px")) -1.0))

let unitsResolveAutoBench iterations =
    runProbe iterations (fun i -> scaled (resolveOr (contextFor i) (Keyword "auto") 7.0))

let unitsBench (iterations: int) =
    let baseCtx = baseContext ()

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + unitScore baseCtx i
        i <- i + 1
    checksum

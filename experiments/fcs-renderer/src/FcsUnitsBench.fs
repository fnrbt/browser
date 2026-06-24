module Browser.FcsUnitsBench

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

let unitsBench (iterations: int) =
    let baseCtx =
        {
            Context.defaults with
                RootFontSize = 18.0
                FontSize = 14.0
                ViewportWidth = 1024.0
                ViewportHeight = 768.0
                ChRatio = 0.55
                ExRatio = 0.48
        }

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + unitScore baseCtx i
        i <- i + 1
    checksum

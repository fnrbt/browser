module TestCps.ContificationTests

open Js.IR.Contification
open Js.IR.CpsConvert
open Js.IR.Ident
open Js.IR.Types

let private expect label condition =
    if condition then
        printfn "  PASS: %s" label
        0
    else
        printfn "  FAIL: %s" label
        1

let rec private countContDef target expr =
    match expr with
    | CpsLetCont(name, _, _, contBody, body) ->
        (if name = target then 1 else 0) + countContDef target contBody + countContDef target body
    | CpsLetVal(_, _, body)
    | CpsLetPrim(_, _, _, body)
    | CpsLetLoad(_, _, _, body)
    | CpsStore(_, _, _, body)
    | CpsLetAllocBox(_, _, body)
    | CpsLetLoadBox(_, _, body)
    | CpsStoreBox(_, _, body)
    | CpsLetMakeClosure(_, _, _, body)
    | CpsLetEnvGet(_, _, body)
    | CpsLetJsPropGet(_, _, _, body)
    | CpsJsPropSet(_, _, _, body)
    | CpsLetJsPropGetDyn(_, _, _, body)
    | CpsJsPropSetDyn(_, _, _, body)
    | CpsLetJsArrayGet(_, _, _, body)
    | CpsJsArraySet(_, _, _, body)
    | CpsLetJsNewArray(_, _, body)
    | CpsLetJsNewObject(_, _, body)
    | CpsLetFuncAddr(_, _, body)
    | CpsLetICGet(_, _, _, _, body)
    | CpsPushCatch(_, body)
    | CpsPopCatch body ->
        countContDef target body
    | CpsIfJsBool(_, thn, els)
    | CpsIfRawBool(_, thn, els) ->
        countContDef target thn + countContDef target els
    | CpsTry(body, catches, catchAll) ->
        countContDef target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countContDef target handler))
        + (catchAll |> Option.map (countContDef target) |> Option.defaultValue 0)
    | CpsLetRec(funs, body) ->
        countContDef target body + (funs |> List.sumBy (fun f -> countContDef target f.Body))
    | CpsAppCont _
    | CpsAppFun _
    | CpsAppFunIndirect _
    | CpsAppJsFun _
    | CpsAppJsFunIndirect _
        | CpsAppJsClosure _
        | CpsAppInternalClosure _
    | CpsAppFSharpClosure _
    | CpsThrow _
    | CpsRethrow _
    | CpsHalt _ ->
        0

let rec private countAppCont target expr =
    match expr with
    | CpsAppCont(name, _) ->
        if name = target then 1 else 0
    | CpsLetCont(_, _, _, contBody, body) ->
        countAppCont target contBody + countAppCont target body
    | CpsLetVal(_, _, body)
    | CpsLetPrim(_, _, _, body)
    | CpsLetLoad(_, _, _, body)
    | CpsStore(_, _, _, body)
    | CpsLetAllocBox(_, _, body)
    | CpsLetLoadBox(_, _, body)
    | CpsStoreBox(_, _, body)
    | CpsLetMakeClosure(_, _, _, body)
    | CpsLetEnvGet(_, _, body)
    | CpsLetJsPropGet(_, _, _, body)
    | CpsJsPropSet(_, _, _, body)
    | CpsLetJsPropGetDyn(_, _, _, body)
    | CpsJsPropSetDyn(_, _, _, body)
    | CpsLetJsArrayGet(_, _, _, body)
    | CpsJsArraySet(_, _, _, body)
    | CpsLetJsNewArray(_, _, body)
    | CpsLetJsNewObject(_, _, body)
    | CpsLetFuncAddr(_, _, body)
    | CpsLetICGet(_, _, _, _, body)
    | CpsPushCatch(_, body)
    | CpsPopCatch body ->
        countAppCont target body
    | CpsIfJsBool(_, thn, els)
    | CpsIfRawBool(_, thn, els) ->
        countAppCont target thn + countAppCont target els
    | CpsTry(body, catches, catchAll) ->
        countAppCont target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countAppCont target handler))
        + (catchAll |> Option.map (countAppCont target) |> Option.defaultValue 0)
    | CpsLetRec(funs, body) ->
        countAppCont target body + (funs |> List.sumBy (fun f -> countAppCont target f.Body))
    | CpsAppFun _
    | CpsAppFunIndirect _
    | CpsAppJsFun _
    | CpsAppJsFunIndirect _
        | CpsAppJsClosure _
        | CpsAppInternalClosure _
    | CpsAppFSharpClosure _
    | CpsThrow _
    | CpsRethrow _
    | CpsHalt _ ->
        0

let rec private countAppFun target expr =
    match expr with
    | CpsAppFun(name, _, _) ->
        if name = target then 1 else 0
    | CpsLetCont(_, _, _, contBody, body) ->
        countAppFun target contBody + countAppFun target body
    | CpsLetVal(_, _, body)
    | CpsLetPrim(_, _, _, body)
    | CpsLetLoad(_, _, _, body)
    | CpsStore(_, _, _, body)
    | CpsLetAllocBox(_, _, body)
    | CpsLetLoadBox(_, _, body)
    | CpsStoreBox(_, _, body)
    | CpsLetMakeClosure(_, _, _, body)
    | CpsLetEnvGet(_, _, body)
    | CpsLetJsPropGet(_, _, _, body)
    | CpsJsPropSet(_, _, _, body)
    | CpsLetJsPropGetDyn(_, _, _, body)
    | CpsJsPropSetDyn(_, _, _, body)
    | CpsLetJsArrayGet(_, _, _, body)
    | CpsJsArraySet(_, _, _, body)
    | CpsLetJsNewArray(_, _, body)
    | CpsLetJsNewObject(_, _, body)
    | CpsLetFuncAddr(_, _, body)
    | CpsLetICGet(_, _, _, _, body)
    | CpsPushCatch(_, body)
    | CpsPopCatch body ->
        countAppFun target body
    | CpsIfJsBool(_, thn, els)
    | CpsIfRawBool(_, thn, els) ->
        countAppFun target thn + countAppFun target els
    | CpsTry(body, catches, catchAll) ->
        countAppFun target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countAppFun target handler))
        + (catchAll |> Option.map (countAppFun target) |> Option.defaultValue 0)
    | CpsLetRec(funs, body) ->
        countAppFun target body + (funs |> List.sumBy (fun f -> countAppFun target f.Body))
    | CpsAppFunIndirect _
    | CpsAppJsFun _
    | CpsAppJsFunIndirect _
        | CpsAppJsClosure _
        | CpsAppInternalClosure _
    | CpsAppFSharpClosure _
    | CpsAppCont _
    | CpsThrow _
    | CpsRethrow _
    | CpsHalt _ ->
        0

let rec private countLetRecFun target expr =
    match expr with
    | CpsLetRec(funs, body) ->
        (funs |> List.sumBy (fun f -> if f.Name = target then 1 else 0))
        + countLetRecFun target body
        + (funs |> List.sumBy (fun f -> countLetRecFun target f.Body))
    | CpsLetCont(_, _, _, contBody, body) ->
        countLetRecFun target contBody + countLetRecFun target body
    | CpsLetVal(_, _, body)
    | CpsLetPrim(_, _, _, body)
    | CpsLetLoad(_, _, _, body)
    | CpsStore(_, _, _, body)
    | CpsLetAllocBox(_, _, body)
    | CpsLetLoadBox(_, _, body)
    | CpsStoreBox(_, _, body)
    | CpsLetMakeClosure(_, _, _, body)
    | CpsLetEnvGet(_, _, body)
    | CpsLetJsPropGet(_, _, _, body)
    | CpsJsPropSet(_, _, _, body)
    | CpsLetJsPropGetDyn(_, _, _, body)
    | CpsJsPropSetDyn(_, _, _, body)
    | CpsLetJsArrayGet(_, _, _, body)
    | CpsJsArraySet(_, _, _, body)
    | CpsLetJsNewArray(_, _, body)
    | CpsLetJsNewObject(_, _, body)
    | CpsLetFuncAddr(_, _, body)
    | CpsLetICGet(_, _, _, _, body)
    | CpsPushCatch(_, body)
    | CpsPopCatch body ->
        countLetRecFun target body
    | CpsIfJsBool(_, thn, els)
    | CpsIfRawBool(_, thn, els) ->
        countLetRecFun target thn + countLetRecFun target els
    | CpsTry(body, catches, catchAll) ->
        countLetRecFun target body
        + (catches |> List.sumBy (fun (_, _, handler) -> countLetRecFun target handler))
        + (catchAll |> Option.map (countLetRecFun target) |> Option.defaultValue 0)
    | CpsAppFun _
    | CpsAppFunIndirect _
    | CpsAppJsFun _
    | CpsAppJsFunIndirect _
        | CpsAppJsClosure _
        | CpsAppInternalClosure _
    | CpsAppFSharpClosure _
    | CpsAppCont _
    | CpsThrow _
    | CpsRethrow _
    | CpsHalt _ ->
        0

let private testTailLetRecContifies () =
    let f = ("f", 1)
    let x = ("x", 1)
    let k = ("K", 1)
    let r = ("r", 1)
    let expr =
        CpsLetRec(
            [{ Name = f; Params = [x]; Conv = Js.IR.Ident.FunConv.plain; Body = CpsHalt(CpsVar x) }],
            CpsLetCont(k, [r], OneShot, CpsHalt(CpsVar r), CpsAppFun(f, [CpsConst 7L], k)))
    let optimized = contify expr
    expect
        "CPS contification converts local tail letrec call"
        (countContDef f optimized = 1
         && countAppCont f optimized = 1
         && countAppFun f optimized = 0
         && countLetRecFun f optimized = 0)

let private testNonTailLetRecRejected () =
    let f = ("f", 2)
    let x = ("x", 2)
    let k = ("K", 2)
    let r = ("r", 2)
    let y = ("y", 2)
    let expr =
        CpsLetRec(
            [{ Name = f; Params = [x]; Conv = Js.IR.Ident.FunConv.plain; Body = CpsHalt(CpsVar x) }],
            CpsLetCont(
                k,
                [r],
                OneShot,
                CpsLetPrim(y, CpsOp(IAdd W64), [CpsVar r; CpsConst 1L], CpsHalt(CpsVar y)),
                CpsAppFun(f, [CpsConst 7L], k)))
    let optimized = contify expr
    expect
        "CPS contification rejects non-tail local calls"
        (countLetRecFun f optimized = 1
         && countAppFun f optimized = 1
         && countContDef f optimized = 0)

let private testNestedLetRecReferencesAreRenamed () =
    let f = ("f", 3)
    let g = ("g", 3)
    let x = ("x", 3)
    let y = ("y", 3)
    let k = ("K", 3)
    let z = ("z", 3)
    let ret = ("ret", 3)
    let retArg = ("retArg", 3)
    let fBody =
        CpsLetRec(
            [{ Name = g; Params = [y]; Conv = Js.IR.Ident.FunConv.plain; Body = CpsHalt(CpsVar y) }],
            CpsLetCont(k, [z], OneShot, CpsHalt(CpsVar z), CpsAppFun(g, [CpsVar x], k)))
    let expr =
        CpsLetRec(
            [{ Name = f; Params = [x]; Conv = Js.IR.Ident.FunConv.plain; Body = fBody }],
            CpsLetCont(ret, [retArg], OneShot, CpsHalt(CpsVar retArg), CpsAppFun(f, [CpsConst 9L], ret)))
    let optimized = contify expr
    expect
        "CPS contification alpha-renames nested letrec references"
        (countContDef f optimized = 1
         && countLetRecFun g optimized = 0
         && countAppFun g optimized = 0)

let runAll () =
    printfn ""
    printfn "=========================================="
    printfn "  CPS Contification Tests"
    printfn "=========================================="
    [ testTailLetRecContifies
      testNonTailLetRecRejected
      testNestedLetRecReferencesAreRenamed ]
    |> List.sumBy (fun test -> test())

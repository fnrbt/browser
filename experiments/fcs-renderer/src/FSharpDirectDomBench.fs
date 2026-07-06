module Browser.FSharpDirectDomBench

open Browser

let private createElement factory tag styleText =
    MutableDom.createElement factory tag ["style", styleText]

let private append parent child =
    MutableDom.appendChild parent child
    child

let private createDirectBlockTree () =
    let factory = MutableDom.createFactory ()
    let root =
        createElement
            factory
            "main"
            "display:block;width:360px;padding:12px;margin:0;border:2px solid #224466"
    let card =
        append root (
            createElement
                factory
                "section"
                "display:block;width:180px;margin:6px;padding:4px;border:1px solid #336699")
    append card (
        createElement
            factory
            "div"
            "display:block;width:64px;height:40px;margin-bottom:3px")
    |> ignore
    append card (
        createElement
            factory
            "div"
            "display:block;width:120px;height:18px;margin-left:5px")
    |> ignore
    let grid =
        append root (
            createElement
                factory
                "section"
                "display:block;width:260px;margin:4px;padding:3px")
    append grid (
        createElement
            factory
            "div"
            "display:block;width:70px;height:22px;margin:2px;border:1px solid #222")
    |> ignore
    append grid (
        createElement
            factory
            "div"
            "display:block;width:110px;height:22px;margin:2px;border:1px solid #222")
    |> ignore
    root

let private countDirectChildren (node: MutableDom.DomNode) =
    int64 node.children.Length

let private countEffectiveChildren (node: MutableDom.DomNode) =
    int64 (MutableDom.effectiveChildren node).Length

let private shadowRootCode (node: MutableDom.DomNode) =
    match node.shadowRoot with
    | Some _ -> 1L
    | None -> 0L

let private scoreDirectDomTree () =
    let root = createDirectBlockTree ()
    let first =
        match root.children with
        | child :: _ -> child
        | [] -> root
    let second =
        match root.children with
        | _ :: child :: _ -> child
        | _ -> root
    countDirectChildren root * 1000000000000L
    + countEffectiveChildren root * 1000000000L
    + shadowRootCode root * 1000000L
    + countDirectChildren first * 10000L
    + countEffectiveChildren first * 100L
    + countDirectChildren second * 10L
    + countEffectiveChildren second

let private literalListLength () =
    int64 [1; 2; 3].Length

let private directChildrenAssignmentLength () =
    let factory = MutableDom.createFactory ()
    let root = MutableDom.createElement factory "main" []
    let child = MutableDom.createElement factory "section" []
    root.children <- [child]
    int64 root.children.Length

let private appendChildLength () =
    let factory = MutableDom.createFactory ()
    let root = MutableDom.createElement factory "main" []
    let child = MutableDom.createElement factory "section" []
    MutableDom.appendChild root child
    int64 root.children.Length

let private appendWrapperLength () =
    let factory = MutableDom.createFactory ()
    let root = MutableDom.createElement factory "main" []
    append root (MutableDom.createElement factory "section" []) |> ignore
    int64 root.children.Length

let private runBench iterations body =
    let mutable acc = 0L
    for i in 0 .. iterations - 1 do
        acc <- acc + body i
    acc

let directMutableDomTreeSummaryBench (iterations: int) =
    runBench iterations (fun _ -> scoreDirectDomTree ())

let directMutableDomListLengthBench (iterations: int) =
    runBench iterations (fun _ -> literalListLength ())

let directMutableDomAssignChildrenBench (iterations: int) =
    runBench iterations (fun _ -> directChildrenAssignmentLength ())

let directMutableDomAppendChildBench (iterations: int) =
    runBench iterations (fun _ -> appendChildLength ())

let directMutableDomAppendWrapperBench (iterations: int) =
    runBench iterations (fun _ -> appendWrapperLength ())

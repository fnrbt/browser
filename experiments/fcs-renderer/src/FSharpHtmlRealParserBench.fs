module Browser.FSharpHtmlRealParserBench

open Browser.Dom
open Browser.HtmlParser

let htmlLexProgressBench (input: string) (inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlLexerProgressShape input inputLength
        i <- i + 1
    checksum

let htmlTokenPrefixBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + tokenizePrefixShape input 32
        i <- i + 1
    checksum

let htmlIndexOfBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlIndexOfStartShape input
        i <- i + 1
    checksum

let htmlScriptCloseFromOpenBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let lowerInput = input.ToLowerInvariant()
        let scriptOpen = lowerInput.IndexOf("<script>", 0)
        let closeIndex =
            if scriptOpen >= 0 then
                lowerInput.IndexOf("</script>", scriptOpen + 8)
            else
                -1
        checksum <- checksum + scriptOpen + closeIndex
        i <- i + 1
    checksum

let htmlScriptClosePrefixFromOpenBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let lowerInput = input.ToLowerInvariant()
        let scriptOpen = lowerInput.IndexOf("<script>", 0)
        let closeIndex =
            if scriptOpen >= 0 then
                lowerInput.IndexOf("</script", scriptOpen + 8)
            else
                -1
        checksum <- checksum + scriptOpen + closeIndex
        i <- i + 1
    checksum

let htmlRawScriptManualBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlRawScriptManualShape input
        i <- i + 1
    checksum

let htmlRawScriptBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlRawScriptShape input
        i <- i + 1
    checksum

let htmlScriptRawStateBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlScriptRawStateShape input
        i <- i + 1
    checksum

let private htmlScriptRawStateComponentLoop (input: string) part iterations =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + htmlScriptRawStateComponent input part
        i <- i + 1
    checksum

let htmlScriptAfterOpenBench (input: string) (_inputLength: int) (iterations: int) =
    htmlScriptRawStateComponentLoop input 0 iterations

let htmlScriptCloseIndexBench (input: string) (_inputLength: int) (iterations: int) =
    htmlScriptRawStateComponentLoop input 1 iterations

let htmlScriptAfterReadBench (input: string) (_inputLength: int) (iterations: int) =
    htmlScriptRawStateComponentLoop input 2 iterations

let htmlScriptAfterSkipBench (input: string) (_inputLength: int) (iterations: int) =
    htmlScriptRawStateComponentLoop input 3 iterations

let htmlScriptRawLengthBench (input: string) (_inputLength: int) (iterations: int) =
    htmlScriptRawStateComponentLoop input 4 iterations

let rec private countTokens tokens =
    match tokens with
    | [] -> 0
    | _ :: rest -> 1 + countTokens rest

let tokenizeHtmlBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (tokenize input).Length
        i <- i + 1
    checksum

let tokenizeHtmlWalkCountBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countTokens (tokenize input)
        i <- i + 1
    checksum

let rec private countScriptTokens tokens =
    match tokens with
    | [] -> 0
    | TOpenTag (name, _, _) :: rest when name = "script" -> 100 + countScriptTokens rest
    | TCloseTag name :: rest when name = "script" -> 10 + countScriptTokens rest
    | TText text :: rest when text = "globalThis.documentWorldYardstick = 1;" -> 1 + countScriptTokens rest
    | _ :: rest -> countScriptTokens rest

let htmlScriptTokenShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countScriptTokens (tokenize input)
        i <- i + 1
    checksum

let rec private countStructuralCloseTokens tokens =
    match tokens with
    | [] -> 0
    | TCloseTag name :: rest when name = "body" -> 100 + countStructuralCloseTokens rest
    | TCloseTag name :: rest when name = "html" -> 10 + countStructuralCloseTokens rest
    | TCloseTag name :: rest when name = "script" -> 1 + countStructuralCloseTokens rest
    | _ :: rest -> countStructuralCloseTokens rest

let htmlStructuralCloseShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countStructuralCloseTokens (tokenize input)
        i <- i + 1
    checksum

let parseHtmlDocumentBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let root = parse input
        checksum <-
            checksum
            + match root with
              | Element (tag, _, attrs, children) -> tag.Length + attrs.Length + children.Length
              | Text text -> text.Length
              | Comment text -> text.Length
        i <- i + 1
    checksum

let rec private countAttrs (attrs: (string * string) list) =
    match attrs with
    | [] -> 0
    | _ :: rest -> 1 + countAttrs rest

let rec private countDomNode (node: Node) =
    match node with
    | Element (_, _, attrs, children) ->
        1 + countAttrs attrs + countDomNodes children
    | Text text ->
        1 + text.Length
    | Comment text ->
        1 + text.Length

and private countDomNodes (nodes: Node list) =
    match nodes with
    | [] -> 0
    | node :: rest -> countDomNode node + countDomNodes rest

let parseHtmlShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countDomNode (parse input)
        i <- i + 1
    checksum

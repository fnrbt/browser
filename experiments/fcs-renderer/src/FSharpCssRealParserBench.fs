module Browser.FSharpCssRealParserBench

open Browser.CssParser
open Browser.ParserCombinators

let cssInputShapeBench (input: string) (inputLength: int) (_iterations: int) =
    if input.Length = 0 then
        inputLength
    else
        inputLength + input.Length + int input.[0]

let tokenizeCssBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let tokens = tokenize input
        checksum <- checksum + tokens.Length
        i <- i + 1
    checksum

let private tokenKindCode (tok: Token) =
    match tok with
    | TIdent _ -> 1
    | THash _ -> 2
    | TNumber _ -> 3
    | TDot -> 4
    | TStar -> 5
    | TComma -> 6
    | TLParen -> 7
    | TRParen -> 8
    | TLBrace -> 9
    | TRBrace -> 10
    | TLBracket -> 11
    | TRBracket -> 12
    | TEquals -> 13
    | TCaretEquals -> 14
    | TDollarEquals -> 15
    | TStarEquals -> 16
    | TPipeEquals -> 17
    | TColon -> 18
    | TDoubleColon -> 19
    | TSemi -> 20
    | TGt -> 21
    | TPlus -> 22
    | TTilde -> 23
    | TMinus -> 24
    | TSlash -> 25
    | TPercent -> 26
    | TWhitespace -> 27
    | TString _ -> 28
    | TAtKeyword _ -> 29
    | TExclamation -> 30
    | TEof -> 31

let rec private tokenPrefixWeighted count index tokens =
    if count <= 0 then
        0
    else
        match tokens with
        | [] -> 0
        | tok :: rest -> (index + 1) * tokenKindCode tok + tokenPrefixWeighted (count - 1) (index + 1) rest

let rec private tokenCodeAt target index tokens =
    match tokens with
    | [] -> 0
    | tok :: rest ->
        if index = target then
            tokenKindCode tok
        else
            tokenCodeAt target (index + 1) rest

let tokenizeCssPrefixWeightedBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + tokenPrefixWeighted 18 0 (tokenize input)
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderWindowBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let tokens = tokenize input
        let value =
            (((tokenCodeAt 10 0 tokens * 40
               + tokenCodeAt 11 0 tokens) * 40
              + tokenCodeAt 12 0 tokens) * 40
             + tokenCodeAt 13 0 tokens) * 40
            + tokenCodeAt 14 0 tokens
        checksum <- checksum + value
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderIndexedWindowBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let tokens = tokenize input
        let value =
            (((tokenKindCode tokens.[10] * 40
               + tokenKindCode tokens.[11]) * 40
              + tokenKindCode tokens.[12]) * 40
             + tokenKindCode tokens.[13]) * 40
            + tokenKindCode tokens.[14]
        checksum <- checksum + value
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderNextTokenWindowBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenWindowBenchmarkShape input
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderNextTokenWindow0Bench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenWindow0BenchmarkShape input
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderNextTokenWindow5Bench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenWindow5BenchmarkShape input
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderNextTokenPosBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenWindowPosBenchmarkShape input
        i <- i + 1
    checksum

// The two probes below used to drive `CssParser.nextToken` directly. It is `private`: the legacy
// front-end never type-checks and did not notice, the typed front-end (and fsc) reject the
// access, which made EVERY entry in this file - tokenizeCssBench included - uncompilable. They
// now go through the public `tokenize`, which is `nextToken` in a loop, so the token stream they
// score is the same one. What is lost is the lexer POSITION after the n-th token, which the
// prefix probe used to fold into its result: nothing public exposes it for an arbitrary n
// (`nextTokenWindowPosBenchmarkShape` does, for tokens 10..14 only).
let nextTokenPrefixProgressBench (input: string) (_inputLength: int) (maxTokens: int) =
    let mutable idx = 0
    let mutable code = 0
    let mutable rest = tokenize input
    while idx < maxTokens do
        match rest with
        | tok :: tail ->
            code <- tokenKindCode tok
            rest <- tail
        | [] ->
            // `nextToken` keeps answering TEof once the input is exhausted.
            code <- tokenKindCode TEof
        idx <- idx + 1
    ((idx * 1000000) + code)

let firstNextTokenAtKeywordPayloadBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        match tokenize input with
        | TAtKeyword name :: _ ->
            let mutable sum = 0
            let mutable j = 0
            while j < name.Length do
                sum <- sum + int name.[j]
                j <- j + 1
            checksum <- checksum + name.Length * 1000 + sum
        | _ ->
            checksum <- checksum - 1
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderCode12Bench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenCode12BenchmarkShape input
        i <- i + 1
    checksum

let tokenizeCssMediaHeaderCharCode12Bench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + nextTokenCharCode12BenchmarkShape input
        i <- i + 1
    checksum

let parserCombinatorTokenWalkBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let tokens = tokenize input
        let state = create tokens
        while not (check state TEof) && not (ParserCombinators.atEnd state) do
            match ParserCombinators.advance state with
            | Some _ -> checksum <- checksum + 1
            | None -> ()
        i <- i + 1
    checksum

let peekFirstTokenBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + peekFirstTokenBenchmarkShape input
        i <- i + 1
    checksum

let parseSimpleSelectorBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSimpleSelectorBenchmarkShape input
        i <- i + 1
    checksum

let parseSelectorListBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSelectorListBenchmarkShape input
        i <- i + 1
    checksum

let parseSelectorListPosBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSelectorListPosBenchmarkShape input
        i <- i + 1
    checksum

let parseSelectorListNextTokenBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSelectorListNextTokenBenchmarkShape input
        i <- i + 1
    checksum

let parseSelectorListAtLBraceBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSelectorListAtLBraceBenchmarkShape input
        i <- i + 1
    checksum

let parseAttributeStringSelectorPosBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseAttributeStringSelectorPosBenchmarkShape input
        i <- i + 1
    checksum

let parseRuleHeaderBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseRuleHeaderBenchmarkShape input
        i <- i + 1
    checksum

let parseDeclarationsBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseDeclarationsBenchmarkShape input
        i <- i + 1
    checksum

let parseFirstDeclarationPosBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseFirstDeclarationPosBenchmarkShape input
        i <- i + 1
    checksum

let parseFirstDeclarationPropertyBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseFirstDeclarationPropertyBenchmarkShape input
        i <- i + 1
    checksum

let parseManyDeclarationsBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseManyDeclarationsBenchmarkShape input
        i <- i + 1
    checksum

let parseManualDeclarationsBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseManualDeclarationsBenchmarkShape input
        i <- i + 1
    checksum

let scanDeclarationTokensBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scanDeclarationTokensBenchmarkShape input
        i <- i + 1
    checksum

let parseSecondDeclarationPropertyBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSecondDeclarationPropertyBenchmarkShape input
        i <- i + 1
    checksum

let parseSecondDeclarationPosBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseSecondDeclarationPosBenchmarkShape input
        i <- i + 1
    checksum

let parseThirdDeclarationPropertyBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseThirdDeclarationPropertyBenchmarkShape input
        i <- i + 1
    checksum

let parseFourthDeclarationPropertyBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseFourthDeclarationPropertyBenchmarkShape input
        i <- i + 1
    checksum

let parseFourDeclarationsPropertySumBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseFourDeclarationsPropertySumBenchmarkShape input
        i <- i + 1
    checksum

let splitGradientPartsBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + splitGradientPartsBenchmarkShape input
        i <- i + 1
    checksum

let parseGradientStopsBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseGradientStopsBenchmarkShape input
        i <- i + 1
    checksum

let parseColorValueBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseColorValueBenchmarkShape input
        i <- i + 1
    checksum

let parseRgbColorValueBench (_input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        match parseColorValue "rgb(255, 0, 128)" with
        | Some (r, g, b, a) ->
            checksum <- checksum + int r + int g + int b + int a
        | None ->
            checksum <- checksum - 1
        i <- i + 1
    checksum

let parseHslColorValueBench (_input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        match parseColorValue "hsl(210, 50%, 40%)" with
        | Some (r, g, b, a) ->
            checksum <- checksum + int r + int g + int b + int a
        | None ->
            checksum <- checksum - 1
        i <- i + 1
    checksum

let addGradientStopRecordBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + addGradientStopRecordBenchmarkShape input
        i <- i + 1
    checksum

let parseGradientStopColorCountBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseGradientStopColorCountBenchmarkShape input
        i <- i + 1
    checksum

let parseLinearGradientBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseLinearGradientBenchmarkShape input
        i <- i + 1
    checksum

let parseLinearGradientValueBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseLinearGradientValueBenchmarkShape input
        i <- i + 1
    checksum

let parseRuleBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseRuleBenchmarkShape input
        i <- i + 1
    checksum

let parseCssFirstItemBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + parseFirstItemBenchmarkShape input
        i <- i + 1
    checksum

let firstAtKeywordPayloadLengthBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + firstAtKeywordPayloadLengthBenchmarkShape input
        i <- i + 1
    checksum

let firstAtKeywordEqualsMediaBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + firstAtKeywordEqualsMediaBenchmarkShape input
        i <- i + 1
    checksum

let firstAtKeywordMediaPatternBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + firstAtKeywordMediaPatternBenchmarkShape input
        i <- i + 1
    checksum

let parseCssCallOnlyBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        parse input |> ignore
        checksum <- checksum + 1
        i <- i + 1
    checksum

let parseCssStylesheetBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let stylesheet = parse input
        checksum <- checksum + stylesheet.Length
        i <- i + 1
    checksum

let rec private countList items =
    match items with
    | [] -> 0
    | _ :: rest -> 1 + countList rest

let rec private countNormalSelectors (items: StyleSheetItem list) =
    match items with
    | [] -> 0
    | item :: rest ->
        let here =
            match item with
            | NormalRule rule -> countList rule.Selectors
            | MediaRule rule -> countNormalSelectors rule.Items
            | SupportsRule rule -> countNormalSelectors rule.Items
            | LayerRule rule -> countNormalSelectors rule.Items
            | ContainerRule rule -> countNormalSelectors rule.Items
            | ScopeRule rule -> countNormalSelectors rule.Items
            | _ -> 0
        here + countNormalSelectors rest

let rec private countNormalDeclarations (items: StyleSheetItem list) =
    match items with
    | [] -> 0
    | item :: rest ->
        let here =
            match item with
            | NormalRule rule -> countList rule.Declarations
            | MediaRule rule -> countNormalDeclarations rule.Items
            | SupportsRule rule -> countNormalDeclarations rule.Items
            | LayerRule rule -> countNormalDeclarations rule.Items
            | ContainerRule rule -> countNormalDeclarations rule.Items
            | ScopeRule rule -> countNormalDeclarations rule.Items
            | _ -> 0
        here + countNormalDeclarations rest

let rec private countNormalRules (items: StyleSheetItem list) =
    match items with
    | [] -> 0
    | item :: rest ->
        let here =
            match item with
            | NormalRule _ -> 1
            | MediaRule rule -> countNormalRules rule.Items
            | SupportsRule rule -> countNormalRules rule.Items
            | LayerRule rule -> countNormalRules rule.Items
            | ContainerRule rule -> countNormalRules rule.Items
            | ScopeRule rule -> countNormalRules rule.Items
            | _ -> 0
        here + countNormalRules rest

let private countKeyframeShapeFrame (frame: Keyframe) =
    countList frame.Selectors + countList frame.Declarations

let rec private countKeyframeListShape (frames: Keyframe list) =
    match frames with
    | [] -> 0
    | frame :: rest ->
        countKeyframeShapeFrame frame + countKeyframeListShape rest

let rec private countKeyframeShape (items: StyleSheetItem list) =
    match items with
    | [] -> 0
    | item :: rest ->
        let here =
            match item with
            | KeyframesRule rule ->
                countList rule.Keyframes + countKeyframeListShape rule.Keyframes
            | MediaRule rule -> countKeyframeShape rule.Items
            | SupportsRule rule -> countKeyframeShape rule.Items
            | LayerRule rule -> countKeyframeShape rule.Items
            | ContainerRule rule -> countKeyframeShape rule.Items
            | ScopeRule rule -> countKeyframeShape rule.Items
            | _ -> 0
        here + countKeyframeShape rest

let parseCssNormalSelectorCountBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countNormalSelectors (parse input)
        i <- i + 1
    checksum

let parseCssNormalDeclarationCountBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countNormalDeclarations (parse input)
        i <- i + 1
    checksum

let parseCssNormalRuleCountBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countNormalRules (parse input)
        i <- i + 1
    checksum

let parseCssKeyframeShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countKeyframeShape (parse input)
        i <- i + 1
    checksum

let private optionStringLength (value: string option) =
    match value with
    | Some text -> text.Length
    | None -> 0

let private importLayerLength (value: ImportLayer option) =
    match value with
    | Some (NamedImportLayer name) -> name.Length
    | Some AnonymousImportLayer -> 1
    | None -> 0

let private countKeyframe (frame: Keyframe) =
    countList frame.Selectors + countList frame.Declarations

let rec private countCssItems (items: StyleSheetItem list) =
    match items with
    | [] -> 0
    | item :: rest -> countCssItem item + countCssItems rest

and private countKeyframes (frames: Keyframe list) =
    match frames with
    | [] -> 0
    | frame :: rest -> countKeyframe frame + countKeyframes rest

and private countCssItem (item: StyleSheetItem) =
    match item with
    | NormalRule rule ->
        1 + countList rule.Selectors + countList rule.Declarations
    | KeyframesRule rule ->
        1 + countList rule.Keyframes + countKeyframes rule.Keyframes
    | MediaRule rule ->
        1 + rule.Query.Length + countCssItems rule.Items
    | FontFaceRule rule ->
        1 + countList rule.Declarations
    | ImportRule rule ->
        1 + rule.Url.Length + importLayerLength rule.Layer + optionStringLength rule.MediaQuery
    | SupportsRule rule ->
        1 + rule.Condition.Length + countCssItems rule.Items
    | PageRule rule ->
        1 + optionStringLength rule.Selector + countList rule.Declarations
    | LayerRule rule ->
        1 + optionStringLength rule.Name + countCssItems rule.Items
    | ContainerRule rule ->
        1 + rule.Query.Length + countCssItems rule.Items
    | PropertyRule rule ->
        1 + rule.Name.Length + countList rule.Declarations
    | ScopeRule rule ->
        1 + optionStringLength rule.Root + optionStringLength rule.Limit + countCssItems rule.Items

let parseCssShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + countCssItems (parse input)
        i <- i + 1
    checksum

let parseCssShapeFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let expected = countCssItems (parse input)
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let value = countCssItems (parse input)
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssNormalRuleFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let expected = countNormalRules (parse input)
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let value = countNormalRules (parse input)
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssNormalSelectorFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let expected = countNormalSelectors (parse input)
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let value = countNormalSelectors (parse input)
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssNormalDeclarationFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let expected = countNormalDeclarations (parse input)
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let value = countNormalDeclarations (parse input)
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssKeyframeShapeFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let expected = countKeyframeShape (parse input)
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let value = countKeyframeShape (parse input)
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssOtherShapeFirstMismatchBench (input: string) (_inputLength: int) (iterations: int) =
    let items0 = parse input
    let total0 = countCssItems items0
    let normal0 = countNormalRules items0 + countNormalSelectors items0 + countNormalDeclarations items0
    let expected = total0 - normal0 - countKeyframeShape items0
    let mutable result = 0
    let mutable i = 0
    while i < iterations do
        if result = 0 then
            let items = parse input
            let total = countCssItems items
            let normal = countNormalRules items + countNormalSelectors items + countNormalDeclarations items
            let value = total - normal - countKeyframeShape items
            if value <> expected then
                result <- ((i + 1) * 100000) + value
        i <- i + 1
    result

let parseCssOtherShapeBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let items = parse input
        let total = countCssItems items
        let normal = countNormalRules items + countNormalSelectors items + countNormalDeclarations items
        checksum <- checksum + total - normal - countKeyframeShape items
        i <- i + 1
    checksum

let parseCssNormalCountsPackedBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let items = parse input
        let packed =
            countNormalRules items * 1000000
            + countNormalSelectors items * 1000
            + countNormalDeclarations items
        checksum <- checksum + packed
        i <- i + 1
    checksum

let parseCssRemainderCountsPackedBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        let items = parse input
        let total = countCssItems items
        let normal = countNormalRules items + countNormalSelectors items + countNormalDeclarations items
        let keyframeShape = countKeyframeShape items
        let otherShape = total - normal - keyframeShape
        let packed = keyframeShape * 1000000 + otherShape * 10000 + total
        checksum <- checksum + packed
        i <- i + 1
    checksum

let private firstMediaQuery items =
    match items with
    | MediaRule rule :: _ -> rule.Query
    | _ -> ""

let private stringCharSum (text: string) =
    let mutable sum = 0
    let mutable i = 0
    while i < text.Length do
        sum <- sum + int text.[i]
        i <- i + 1
    sum

let parseCssFirstMediaQueryLengthBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (firstMediaQuery (parse input)).Length
        i <- i + 1
    checksum

let parseCssFirstMediaQueryCharSumBench (input: string) (_inputLength: int) (iterations: int) =
    let mutable checksum = 0
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + stringCharSum (firstMediaQuery (parse input))
        i <- i + 1
    checksum

/// Shared parser combinator library for manual recursive descent parsers
module Browser.ParserCombinators

/// Parser state with token array and position
type ParserState<'Token> = {
    Tokens: 'Token array
    mutable Pos: int
}

let create tokens =
    { Tokens = Array.ofList tokens; Pos = 0 }

let atEnd state =
    state.Pos >= state.Tokens.Length

let peek state =
    if atEnd state then None
    else Some state.Tokens.[state.Pos]

let advance state =
    if atEnd state then None
    else
        let tok = state.Tokens.[state.Pos]
        state.Pos <- state.Pos + 1
        Some tok

let check state tok =
    match peek state with
    | Some t when t = tok -> true
    | _ -> false

let matchTok state tok =
    if check state tok then
        advance state |> ignore
        true
    else false

let expect state tok =
    if not (matchTok state tok) then
        match peek state with
        | Some actual -> failwithf "Expected %A but got %A at position %d" tok actual state.Pos
        | None -> failwithf "Expected %A but got EOF at position %d" tok state.Pos

/// Parse zero-or-more until stop token
let manyUntil state stop parseItem =
    let mutable items = []
    while not (check state stop) && not (atEnd state) do
        let posBefore = state.Pos
        items <- parseItem state :: items
        // If parser made no progress, advance one token to avoid infinite loops
        if state.Pos = posBefore then
            advance state |> ignore
    List.rev items

/// Parse separated list until stop token
let sepByUntil state stop sep parseItem =
    let mutable items = []
    while not (check state stop) && not (atEnd state) do
        let posBefore = state.Pos
        items <- parseItem state :: items
        if not (check state stop) then expect state sep
        // If parser made no progress, advance one token to avoid infinite loops
        if state.Pos = posBefore then
            advance state |> ignore
    List.rev items

/// Parse between delimiters
let bracketed state open' close parser =
    expect state open'
    let result = parser state
    expect state close
    result

/// Optional parse with lookahead
let optional state tok f =
    if matchTok state tok then Some (f()) else None

/// Parse binary operators left-associative
let binaryOp state parseOperand tokOpPairs =
    let mutable left = parseOperand state
    let tokens = tokOpPairs |> List.map fst
    while List.exists (check state) tokens do
        let tok = advance state |> Option.get
        let op = tokOpPairs |> List.find (fst >> (=) tok) |> snd
        let right = parseOperand state
        left <- op left right
    left

/// Parse postfix operations (for call chains)
let postfix state parseBase handlers =
    let mutable expr = parseBase state
    let mutable cont = true
    while cont do
        match List.tryFind (fun (tok, _) -> check state tok) handlers with
        | Some (tok, handler) ->
            advance state |> ignore
            expr <- handler state expr
        | None -> cont <- false
    expr

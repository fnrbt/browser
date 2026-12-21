/// Pure-F# JavaScript interpreter fallback for environments without the native JS JIT
/// (e.g. ring-3 rbt-os Document VM where `browser_compile_page_script` returns 0).
/// Runs directly inside the Document VM against live `Browser.JsInterop` objects,
/// prototypes, DOM bindings, and first-class JS closures.
module Browser.JsFallbackInterp

open System
open System.Collections.Generic
open System.Text
open Browser

// ============================================================================
// Lexer
// ============================================================================

type private TokKind =
    | TNumber of float
    | TString of string
    | TIdent of string
    | TPlus | TMinus | TStar | TSlash | TPercent
    | TPlusPlus | TMinusMinus
    | TPlusEq | TMinusEq | TStarEq | TSlashEq
    | TEq | TEqEq | TEqEqEq | TBangEq | TBangEqEq
    | TLt | TLtEq | TGt | TGtEq
    | TAndAnd | TOrOr | TBang
    | TQuestion | TColon | TComma | TDot | TSemicolon | TArrow
    | TLParen | TRParen | TLBrace | TRBrace | TLBracket | TRBracket
    | TEof

let private isIdentStart (c: char) =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_' || c = '$'

let private isIdentPart (c: char) =
    isIdentStart c || (c >= '0' && c <= '9')

let private isDigit (c: char) = c >= '0' && c <= '9'

let private parseNumberLiteral (s: string) : float =
    if s.Length >= 2 && s.[0] = '0' && (s.[1] = 'x' || s.[1] = 'X') then
        let mutable acc = 0.0
        for i = 2 to s.Length - 1 do
            let c = s.[i]
            let d =
                if c >= '0' && c <= '9' then int c - int '0'
                elif c >= 'a' && c <= 'f' then 10 + int c - int 'a'
                elif c >= 'A' && c <= 'F' then 10 + int c - int 'A'
                else 0
            acc <- acc * 16.0 + float d
        acc
    else
        let mutable i = 0
        let n = s.Length
        let mutable intPart = 0.0
        while i < n && isDigit s.[i] do
            intPart <- intPart * 10.0 + float (int s.[i] - int '0')
            i <- i + 1
        let mutable fracPart = 0.0
        if i < n && s.[i] = '.' then
            i <- i + 1
            let mutable scale = 0.1
            while i < n && isDigit s.[i] do
                fracPart <- fracPart + float (int s.[i] - int '0') * scale
                scale <- scale * 0.1
                i <- i + 1
        let mutable value = intPart + fracPart
        if i < n && (s.[i] = 'e' || s.[i] = 'E') then
            i <- i + 1
            let mutable sign = 1
            if i < n && s.[i] = '-' then sign <- -1; i <- i + 1
            elif i < n && s.[i] = '+' then i <- i + 1
            let mutable exp = 0
            while i < n && isDigit s.[i] do
                exp <- exp * 10 + (int s.[i] - int '0')
                i <- i + 1
            let mutable pow10 = 1.0
            for _ = 1 to exp do pow10 <- pow10 * 10.0
            if sign >= 0 then value <- value * pow10 else value <- value / pow10
        value

let private hexVal (c: char) : int =
    if c >= '0' && c <= '9' then int c - int '0'
    elif c >= 'a' && c <= 'f' then 10 + int c - int 'a'
    elif c >= 'A' && c <= 'F' then 10 + int c - int 'A'
    else -1

let private tokenize (src: string) : TokKind[] =
    let toks = ResizeArray<TokKind>()
    let n = src.Length
    let mutable i = 0
    while i < n do
        let c = src.[i]
        if c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\f' || c = '\v' then
            i <- i + 1
        elif c = '/' && i + 1 < n && src.[i + 1] = '/' then
            i <- i + 2
            while i < n && src.[i] <> '\n' && src.[i] <> '\r' do i <- i + 1
        elif c = '/' && i + 1 < n && src.[i + 1] = '*' then
            i <- i + 2
            while i + 1 < n && not (src.[i] = '*' && src.[i + 1] = '/') do i <- i + 1
            if i + 1 < n then i <- i + 2 else i <- n
        elif isDigit c || (c = '.' && i + 1 < n && isDigit src.[i + 1]) then
            let start = i
            if c = '0' && i + 1 < n && (src.[i + 1] = 'x' || src.[i + 1] = 'X') then
                i <- i + 2
                while i < n && hexVal src.[i] >= 0 do i <- i + 1
            else
                while i < n && isDigit src.[i] do i <- i + 1
                if i < n && src.[i] = '.' then
                    i <- i + 1
                    while i < n && isDigit src.[i] do i <- i + 1
                if i < n && (src.[i] = 'e' || src.[i] = 'E') then
                    i <- i + 1
                    if i < n && (src.[i] = '+' || src.[i] = '-') then i <- i + 1
                    while i < n && isDigit src.[i] do i <- i + 1
            toks.Add (TNumber (parseNumberLiteral (src.Substring(start, i - start))))
        elif c = '"' || c = '\'' then
            let quote = c
            i <- i + 1
            let sb = StringBuilder()
            while i < n && src.[i] <> quote do
                if src.[i] = '\\' && i + 1 < n then
                    i <- i + 1
                    let esc = src.[i]
                    match esc with
                    | 'n' -> sb.Append '\n' |> ignore; i <- i + 1
                    | 'r' -> sb.Append '\r' |> ignore; i <- i + 1
                    | 't' -> sb.Append '\t' |> ignore; i <- i + 1
                    | '\\' -> sb.Append '\\' |> ignore; i <- i + 1
                    | '\'' -> sb.Append '\'' |> ignore; i <- i + 1
                    | '"' -> sb.Append '"' |> ignore; i <- i + 1
                    | '0' -> sb.Append '\000' |> ignore; i <- i + 1
                    | 'x' when i + 2 < n ->
                        let h1 = hexVal src.[i + 1]
                        let h2 = hexVal src.[i + 2]
                        if h1 >= 0 && h2 >= 0 then
                            sb.Append (char ((h1 <<< 4) ||| h2)) |> ignore
                            i <- i + 3
                        else
                            sb.Append esc |> ignore; i <- i + 1
                    | 'u' when i + 4 < n ->
                        let h1 = hexVal src.[i + 1]
                        let h2 = hexVal src.[i + 2]
                        let h3 = hexVal src.[i + 3]
                        let h4 = hexVal src.[i + 4]
                        if h1 >= 0 && h2 >= 0 && h3 >= 0 && h4 >= 0 then
                            sb.Append (char ((h1 <<< 12) ||| (h2 <<< 8) ||| (h3 <<< 4) ||| h4)) |> ignore
                            i <- i + 5
                        else
                            sb.Append esc |> ignore; i <- i + 1
                    | _ -> sb.Append esc |> ignore; i <- i + 1
                else
                    sb.Append src.[i] |> ignore
                    i <- i + 1
            if i < n then i <- i + 1
            toks.Add (TString (sb.ToString()))
        elif isIdentStart c then
            let start = i
            i <- i + 1
            while i < n && isIdentPart src.[i] do i <- i + 1
            toks.Add (TIdent (src.Substring(start, i - start)))
        else
            let next = if i + 1 < n then src.[i + 1] else '\000'
            let next2 = if i + 2 < n then src.[i + 2] else '\000'
            match c, next, next2 with
            | '=', '=', '=' -> toks.Add TEqEqEq; i <- i + 3
            | '!', '=', '=' -> toks.Add TBangEqEq; i <- i + 3
            | '=', '=', _ -> toks.Add TEqEq; i <- i + 2
            | '!', '=', _ -> toks.Add TBangEq; i <- i + 2
            | '=', '>', _ -> toks.Add TArrow; i <- i + 2
            | '<', '=', _ -> toks.Add TLtEq; i <- i + 2
            | '>', '=', _ -> toks.Add TGtEq; i <- i + 2
            | '&', '&', _ -> toks.Add TAndAnd; i <- i + 2
            | '|', '|', _ -> toks.Add TOrOr; i <- i + 2
            | '+', '+', _ -> toks.Add TPlusPlus; i <- i + 2
            | '-', '-', _ -> toks.Add TMinusMinus; i <- i + 2
            | '+', '=', _ -> toks.Add TPlusEq; i <- i + 2
            | '-', '=', _ -> toks.Add TMinusEq; i <- i + 2
            | '*', '=', _ -> toks.Add TStarEq; i <- i + 2
            | '/', '=', _ -> toks.Add TSlashEq; i <- i + 2
            | '+', _, _ -> toks.Add TPlus; i <- i + 1
            | '-', _, _ -> toks.Add TMinus; i <- i + 1
            | '*', _, _ -> toks.Add TStar; i <- i + 1
            | '/', _, _ -> toks.Add TSlash; i <- i + 1
            | '%', _, _ -> toks.Add TPercent; i <- i + 1
            | '=', _, _ -> toks.Add TEq; i <- i + 1
            | '<', _, _ -> toks.Add TLt; i <- i + 1
            | '>', _, _ -> toks.Add TGt; i <- i + 1
            | '!', _, _ -> toks.Add TBang; i <- i + 1
            | '?', _, _ -> toks.Add TQuestion; i <- i + 1
            | ':', _, _ -> toks.Add TColon; i <- i + 1
            | ',', _, _ -> toks.Add TComma; i <- i + 1
            | '.', _, _ -> toks.Add TDot; i <- i + 1
            | ';', _, _ -> toks.Add TSemicolon; i <- i + 1
            | '(', _, _ -> toks.Add TLParen; i <- i + 1
            | ')', _, _ -> toks.Add TRParen; i <- i + 1
            | '{', _, _ -> toks.Add TLBrace; i <- i + 1
            | '}', _, _ -> toks.Add TRBrace; i <- i + 1
            | '[', _, _ -> toks.Add TLBracket; i <- i + 1
            | ']', _, _ -> toks.Add TRBracket; i <- i + 1
            | _ -> i <- i + 1
    toks.Add TEof
    toks.ToArray()

// ============================================================================
// AST
// ============================================================================

type private Expr =
    | ENum of float
    | EStr of string
    | EBool of bool
    | ENull
    | EUndefined
    | EThis
    | EVar of string
    | EArray of Expr[]
    | EObject of (string * Expr)[]
    | EFunct of name: string option * parms: string[] * body: Stmt[]
    | EMember of target: Expr * name: string
    | EIndex of target: Expr * index: Expr
    | ECall of callee: Expr * args: Expr[]
    | ENew of ctor: Expr * args: Expr[]
    | EUnary of op: string * operand: Expr
    | EPostfix of op: string * target: Expr
    | EBinary of op: string * left: Expr * right: Expr
    | ETernary of cond: Expr * whenTrue: Expr * whenFalse: Expr
    | EAssign of op: string * target: Expr * value: Expr

and private Stmt =
    | SBlock of Stmt[]
    | SVar of decls: (string * Expr option)[] * isLexical: bool
    | SFunc of name: string * parms: string[] * body: Stmt[]
    | SIf of cond: Expr * thenBr: Stmt * elseBr: Stmt option
    | SWhile of cond: Expr * body: Stmt
    | SDoWhile of body: Stmt * cond: Expr
    | SFor of init: Stmt option * cond: Expr option * step: Expr option * body: Stmt
    | SReturn of Expr option
    | SBreak
    | SContinue
    | SThrow of Expr
    | STry of body: Stmt[] * catchName: string option * catchBody: Stmt[] option * finallyBody: Stmt[] option
    | SExpr of Expr
    | SEmpty

// ============================================================================
// Parser
// ============================================================================

type private ParseState = {
    Tokens: TokKind[]
    mutable Pos: int
}

let private pPeek (ps: ParseState) =
    if ps.Pos < ps.Tokens.Length then ps.Tokens.[ps.Pos] else TEof

let private pPeekAt (ps: ParseState) (off: int) =
    let idx = ps.Pos + off
    if idx >= 0 && idx < ps.Tokens.Length then ps.Tokens.[idx] else TEof

let private pAdvance (ps: ParseState) =
    let t = pPeek ps
    if ps.Pos < ps.Tokens.Length then ps.Pos <- ps.Pos + 1
    t

let private pEatSemi (ps: ParseState) =
    if pPeek ps = TSemicolon then pAdvance ps |> ignore

let private pExpect (ps: ParseState) (tok: TokKind) =
    if pPeek ps = tok then pAdvance ps |> ignore
    else failwith "SyntaxError: unexpected token"

let private pIsIdentNamed (ps: ParseState) (name: string) =
    match pPeek ps with
    | TIdent s -> s = name
    | _ -> false

let private pEatIdentNamed (ps: ParseState) (name: string) =
    if pIsIdentNamed ps name then pAdvance ps |> ignore; true
    else false

let private pExpectIdent (ps: ParseState) =
    match pAdvance ps with
    | TIdent s -> s
    | _ -> failwith "SyntaxError: expected identifier"

let private pParseParamList (ps: ParseState) : string[] =
    pExpect ps TLParen
    let parms = ResizeArray<string>()
    if pPeek ps <> TRParen then
        let mutable more = true
        while more do
            parms.Add (pExpectIdent ps)
            if pPeek ps = TComma then pAdvance ps |> ignore
            else more <- false
    pExpect ps TRParen
    parms.ToArray()

let rec private pParseArgList (ps: ParseState) : Expr[] =
    pExpect ps TLParen
    let args = ResizeArray<Expr>()
    if pPeek ps <> TRParen then
        let mutable more = true
        while more do
            args.Add (pParseAssignment ps)
            if pPeek ps = TComma then pAdvance ps |> ignore
            else more <- false
    pExpect ps TRParen
    args.ToArray()

and private pTryParseArrowParams (ps: ParseState) : string[] option =
    match pPeek ps with
    | TIdent name when pPeekAt ps 1 = TArrow ->
        pAdvance ps |> ignore
        pAdvance ps |> ignore
        Some [| name |]
    | TLParen ->
        let saved = ps.Pos
        let mutable ok = true
        let parms = ResizeArray<string>()
        ps.Pos <- ps.Pos + 1
        if pPeek ps <> TRParen then
            let mutable more = true
            while ok && more do
                match pPeek ps with
                | TIdent name ->
                    parms.Add name
                    ps.Pos <- ps.Pos + 1
                    if pPeek ps = TComma then ps.Pos <- ps.Pos + 1
                    else more <- false
                | _ -> ok <- false
        if ok && pPeek ps = TRParen && pPeekAt ps 1 = TArrow then
            ps.Pos <- ps.Pos + 2
            Some (parms.ToArray())
        else
            ps.Pos <- saved
            None
    | _ -> None

and private pParsePrimary (ps: ParseState) : Expr =
    match pTryParseArrowParams ps with
    | Some parms ->
        let body =
            if pPeek ps = TLBrace then pParseBlockStmts ps
            else [| SReturn (Some (pParseAssignment ps)) |]
        EFunct (None, parms, body)
    | None ->
        match pPeek ps with
        | TNumber v -> pAdvance ps |> ignore; ENum v
        | TString s -> pAdvance ps |> ignore; EStr s
        | TIdent "true" -> pAdvance ps |> ignore; EBool true
        | TIdent "false" -> pAdvance ps |> ignore; EBool false
        | TIdent "null" -> pAdvance ps |> ignore; ENull
        | TIdent "undefined" -> pAdvance ps |> ignore; EUndefined
        | TIdent "this" -> pAdvance ps |> ignore; EThis
        | TIdent "function" ->
            pAdvance ps |> ignore
            let fname =
                match pPeek ps with
                | TIdent s -> pAdvance ps |> ignore; Some s
                | _ -> None
            let parms = pParseParamList ps
            let body = pParseBlockStmts ps
            EFunct (fname, parms, body)
        | TIdent name -> pAdvance ps |> ignore; EVar name
        | TLParen ->
            pAdvance ps |> ignore
            let e = pParseExpression ps
            pExpect ps TRParen
            e
        | TLBracket ->
            pAdvance ps |> ignore
            let elems = ResizeArray<Expr>()
            while pPeek ps <> TRBracket && pPeek ps <> TEof do
                elems.Add (pParseAssignment ps)
                if pPeek ps = TComma then pAdvance ps |> ignore
            pExpect ps TRBracket
            EArray (elems.ToArray())
        | TLBrace ->
            pAdvance ps |> ignore
            let props = ResizeArray<string * Expr>()
            while pPeek ps <> TRBrace && pPeek ps <> TEof do
                let key =
                    match pAdvance ps with
                    | TIdent s -> s
                    | TString s -> s
                    | TNumber v -> string v
                    | _ -> failwith "SyntaxError: invalid object key"
                if pPeek ps = TColon then
                    pAdvance ps |> ignore
                    let v = pParseAssignment ps
                    props.Add (key, v)
                else
                    props.Add (key, EVar key)
                if pPeek ps = TComma then pAdvance ps |> ignore
            pExpect ps TRBrace
            EObject (props.ToArray())
        | _ -> failwith "SyntaxError: expected expression"

and private pParseMemberOrCall (ps: ParseState) (allowCall: bool) : Expr =
    let mutable expr =
        if pEatIdentNamed ps "new" then
            let ctor = pParseMemberOrCall ps false
            let args = if pPeek ps = TLParen then pParseArgList ps else [||]
            ENew (ctor, args)
        else
            pParsePrimary ps
    let mutable cont = true
    while cont do
        match pPeek ps with
        | TDot ->
            pAdvance ps |> ignore
            let prop =
                match pAdvance ps with
                | TIdent s -> s
                | _ -> failwith "SyntaxError: expected property name"
            expr <- EMember (expr, prop)
        | TLBracket ->
            pAdvance ps |> ignore
            let idx = pParseExpression ps
            pExpect ps TRBracket
            expr <- EIndex (expr, idx)
        | TLParen when allowCall ->
            let args = pParseArgList ps
            expr <- ECall (expr, args)
        | _ -> cont <- false
    expr

and private pParsePostfix (ps: ParseState) : Expr =
    let e = pParseMemberOrCall ps true
    match pPeek ps with
    | TPlusPlus -> pAdvance ps |> ignore; EPostfix ("++", e)
    | TMinusMinus -> pAdvance ps |> ignore; EPostfix ("--", e)
    | _ -> e

and private pParseUnary (ps: ParseState) : Expr =
    match pPeek ps with
    | TBang -> pAdvance ps |> ignore; EUnary ("!", pParseUnary ps)
    | TMinus -> pAdvance ps |> ignore; EUnary ("-", pParseUnary ps)
    | TPlus -> pAdvance ps |> ignore; EUnary ("+", pParseUnary ps)
    | TPlusPlus -> pAdvance ps |> ignore; EUnary ("++", pParseUnary ps)
    | TMinusMinus -> pAdvance ps |> ignore; EUnary ("--", pParseUnary ps)
    | TIdent "typeof" -> pAdvance ps |> ignore; EUnary ("typeof", pParseUnary ps)
    | _ -> pParsePostfix ps

and private pParseMultiplicative (ps: ParseState) : Expr =
    let mutable left = pParseUnary ps
    let mutable cont = true
    while cont do
        match pPeek ps with
        | TStar -> pAdvance ps |> ignore; left <- EBinary ("*", left, pParseUnary ps)
        | TSlash -> pAdvance ps |> ignore; left <- EBinary ("/", left, pParseUnary ps)
        | TPercent -> pAdvance ps |> ignore; left <- EBinary ("%", left, pParseUnary ps)
        | _ -> cont <- false
    left

and private pParseAdditive (ps: ParseState) : Expr =
    let mutable left = pParseMultiplicative ps
    let mutable cont = true
    while cont do
        match pPeek ps with
        | TPlus -> pAdvance ps |> ignore; left <- EBinary ("+", left, pParseMultiplicative ps)
        | TMinus -> pAdvance ps |> ignore; left <- EBinary ("-", left, pParseMultiplicative ps)
        | _ -> cont <- false
    left

and private pParseRelational (ps: ParseState) : Expr =
    let mutable left = pParseAdditive ps
    let mutable cont = true
    while cont do
        match pPeek ps with
        | TLt -> pAdvance ps |> ignore; left <- EBinary ("<", left, pParseAdditive ps)
        | TLtEq -> pAdvance ps |> ignore; left <- EBinary ("<=", left, pParseAdditive ps)
        | TGt -> pAdvance ps |> ignore; left <- EBinary (">", left, pParseAdditive ps)
        | TGtEq -> pAdvance ps |> ignore; left <- EBinary (">=", left, pParseAdditive ps)
        | TIdent "in" -> pAdvance ps |> ignore; left <- EBinary ("in", left, pParseAdditive ps)
        | TIdent "instanceof" -> pAdvance ps |> ignore; left <- EBinary ("instanceof", left, pParseAdditive ps)
        | _ -> cont <- false
    left

and private pParseEquality (ps: ParseState) : Expr =
    let mutable left = pParseRelational ps
    let mutable cont = true
    while cont do
        match pPeek ps with
        | TEqEqEq -> pAdvance ps |> ignore; left <- EBinary ("===", left, pParseRelational ps)
        | TBangEqEq -> pAdvance ps |> ignore; left <- EBinary ("!==", left, pParseRelational ps)
        | TEqEq -> pAdvance ps |> ignore; left <- EBinary ("==", left, pParseRelational ps)
        | TBangEq -> pAdvance ps |> ignore; left <- EBinary ("!=", left, pParseRelational ps)
        | _ -> cont <- false
    left

and private pParseLogicalAnd (ps: ParseState) : Expr =
    let mutable left = pParseEquality ps
    while pPeek ps = TAndAnd do
        pAdvance ps |> ignore
        left <- EBinary ("&&", left, pParseEquality ps)
    left

and private pParseLogicalOr (ps: ParseState) : Expr =
    let mutable left = pParseLogicalAnd ps
    while pPeek ps = TOrOr do
        pAdvance ps |> ignore
        left <- EBinary ("||", left, pParseLogicalAnd ps)
    left

and private pParseTernary (ps: ParseState) : Expr =
    let cond = pParseLogicalOr ps
    if pPeek ps = TQuestion then
        pAdvance ps |> ignore
        let t = pParseAssignment ps
        pExpect ps TColon
        let f = pParseAssignment ps
        ETernary (cond, t, f)
    else cond

and private pParseAssignment (ps: ParseState) : Expr =
    let left = pParseTernary ps
    match pPeek ps with
    | TEq -> pAdvance ps |> ignore; EAssign ("=", left, pParseAssignment ps)
    | TPlusEq -> pAdvance ps |> ignore; EAssign ("+=", left, pParseAssignment ps)
    | TMinusEq -> pAdvance ps |> ignore; EAssign ("-=", left, pParseAssignment ps)
    | TStarEq -> pAdvance ps |> ignore; EAssign ("*=", left, pParseAssignment ps)
    | TSlashEq -> pAdvance ps |> ignore; EAssign ("/=", left, pParseAssignment ps)
    | _ -> left

and private pParseExpression (ps: ParseState) : Expr =
    let mutable e = pParseAssignment ps
    while pPeek ps = TComma do
        pAdvance ps |> ignore
        e <- EBinary (",", e, pParseAssignment ps)
    e

and private pParseVarDecl (ps: ParseState) (isLexical: bool) : Stmt =
    let decls = ResizeArray<string * Expr option>()
    let mutable more = true
    while more do
        let name = pExpectIdent ps
        let init =
            if pPeek ps = TEq then
                pAdvance ps |> ignore
                Some (pParseAssignment ps)
            else None
        decls.Add (name, init)
        if pPeek ps = TComma then pAdvance ps |> ignore
        else more <- false
    SVar (decls.ToArray(), isLexical)

and private pParseBlockStmts (ps: ParseState) : Stmt[] =
    pExpect ps TLBrace
    let stmts = ResizeArray<Stmt>()
    while pPeek ps <> TRBrace && pPeek ps <> TEof do
        stmts.Add (pParseStatement ps)
    pExpect ps TRBrace
    stmts.ToArray()

and private pParseStatement (ps: ParseState) : Stmt =
    match pPeek ps with
    | TSemicolon -> pAdvance ps |> ignore; SEmpty
    | TLBrace -> SBlock (pParseBlockStmts ps)
    | TIdent "var" ->
        pAdvance ps |> ignore
        let s = pParseVarDecl ps false
        pEatSemi ps
        s
    | TIdent "let" ->
        pAdvance ps |> ignore
        let s = pParseVarDecl ps true
        pEatSemi ps
        s
    | TIdent "const" ->
        pAdvance ps |> ignore
        let s = pParseVarDecl ps true
        pEatSemi ps
        s
    | TIdent "function" ->
        pAdvance ps |> ignore
        let name = pExpectIdent ps
        let parms = pParseParamList ps
        let body = pParseBlockStmts ps
        SFunc (name, parms, body)
    | TIdent "if" ->
        pAdvance ps |> ignore
        pExpect ps TLParen
        let cond = pParseExpression ps
        pExpect ps TRParen
        let thenBr = pParseStatement ps
        let elseBr =
            if pEatIdentNamed ps "else" then Some (pParseStatement ps)
            else None
        SIf (cond, thenBr, elseBr)
    | TIdent "while" ->
        pAdvance ps |> ignore
        pExpect ps TLParen
        let cond = pParseExpression ps
        pExpect ps TRParen
        SWhile (cond, pParseStatement ps)
    | TIdent "do" ->
        pAdvance ps |> ignore
        let body = pParseStatement ps
        if not (pEatIdentNamed ps "while") then failwith "SyntaxError: expected while"
        pExpect ps TLParen
        let cond = pParseExpression ps
        pExpect ps TRParen
        pEatSemi ps
        SDoWhile (body, cond)
    | TIdent "for" ->
        pAdvance ps |> ignore
        pExpect ps TLParen
        let init =
            match pPeek ps with
            | TSemicolon -> pAdvance ps |> ignore; None
            | TIdent "var" ->
                pAdvance ps |> ignore
                let s = pParseVarDecl ps false
                pExpect ps TSemicolon
                Some s
            | TIdent "let" | TIdent "const" ->
                pAdvance ps |> ignore
                let s = pParseVarDecl ps true
                pExpect ps TSemicolon
                Some s
            | _ ->
                let e = pParseExpression ps
                pExpect ps TSemicolon
                Some (SExpr e)
        let cond =
            if pPeek ps = TSemicolon then None
            else Some (pParseExpression ps)
        pExpect ps TSemicolon
        let step =
            if pPeek ps = TRParen then None
            else Some (pParseExpression ps)
        pExpect ps TRParen
        SFor (init, cond, step, pParseStatement ps)
    | TIdent "return" ->
        pAdvance ps |> ignore
        let value =
            match pPeek ps with
            | TSemicolon | TRBrace | TEof -> None
            | _ -> Some (pParseExpression ps)
        pEatSemi ps
        SReturn value
    | TIdent "break" ->
        pAdvance ps |> ignore; pEatSemi ps; SBreak
    | TIdent "continue" ->
        pAdvance ps |> ignore; pEatSemi ps; SContinue
    | TIdent "throw" ->
        pAdvance ps |> ignore
        let e = pParseExpression ps
        pEatSemi ps
        SThrow e
    | TIdent "try" ->
        pAdvance ps |> ignore
        let body = pParseBlockStmts ps
        let catchName, catchBody =
            if pEatIdentNamed ps "catch" then
                let cname =
                    if pPeek ps = TLParen then
                        pAdvance ps |> ignore
                        let n = pExpectIdent ps
                        pExpect ps TRParen
                        Some n
                    else None
                cname, Some (pParseBlockStmts ps)
            else None, None
        let finallyBody =
            if pEatIdentNamed ps "finally" then Some (pParseBlockStmts ps)
            else None
        STry (body, catchName, catchBody, finallyBody)
    | _ ->
        let e = pParseExpression ps
        pEatSemi ps
        SExpr e

let private parseProgram (tokens: TokKind[]) : Stmt[] =
    let ps = { Tokens = tokens; Pos = 0 }
    let stmts = ResizeArray<Stmt>()
    while pPeek ps <> TEof do
        stmts.Add (pParseStatement ps)
    stmts.ToArray()

// ============================================================================
// Runtime environment & evaluator (directly against live Browser.JsInterop)
// ============================================================================

type private Env = {
    Vars: Dictionary<string, JsValue>
    Parent: Env option
    IsGlobal: bool
}

type private Control =
    | CNormal
    | CReturn of JsValue
    | CBreak
    | CContinue
    | CThrow of JsValue

let private isArrayLike (v: JsValue) = JsInterop.valueKind v = 6

let private getProp (target: JsValue) (key: JsValue) : JsValue =
    if JsInterop.isNullOrUndefined target then
        JsInterop.typeError<JsValue> "Cannot read properties of null or undefined"
    elif isArrayLike target && JsInterop.valueKind key = 4 then
        JsInterop.getIndex target (JsInterop.toInt key)
    else
        JsInterop.get target (JsInterop.toString key)

let private setProp (target: JsValue) (key: JsValue) (value: JsValue) : unit =
    if JsInterop.isNullOrUndefined target then
        JsInterop.typeError<unit> "Cannot set properties of null or undefined"
    elif isArrayLike target && JsInterop.valueKind key = 4 then
        JsInterop.setIndex target (JsInterop.toInt key) value
    else
        JsInterop.set target (JsInterop.toString key) value

let private envLookup (env: Env) (name: string) : JsValue =
    let mutable cur = Some env
    let mutable found = false
    let mutable res = JsInterop.undefined ()
    while cur.IsSome && not found do
        let e = cur.Value
        match e.Vars.TryGetValue name with
        | true, v -> res <- v; found <- true
        | false, _ -> cur <- e.Parent
    if found then res
    else
        let g = JsInterop.globalThis ()
        JsInterop.get g name

let private envDefine (env: Env) (name: string) (value: JsValue) : unit =
    env.Vars.[name] <- value
    if env.IsGlobal then
        JsInterop.set (JsInterop.globalThis ()) name value

let private envAssign (env: Env) (name: string) (value: JsValue) : unit =
    let mutable cur = Some env
    let mutable assigned = false
    while cur.IsSome && not assigned do
        let e = cur.Value
        if e.Vars.ContainsKey name then
            e.Vars.[name] <- value
            if e.IsGlobal then
                JsInterop.set (JsInterop.globalThis ()) name value
            assigned <- true
        else
            cur <- e.Parent
    if not assigned then
        let g = JsInterop.globalThis ()
        JsInterop.set g name value

let private strCompare (a: string) (b: string) : int =
    let n = if a.Length < b.Length then a.Length else b.Length
    let mutable i = 0
    let mutable res = 0
    while i < n && res = 0 do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then res <- -1
        elif ca > cb then res <- 1
        i <- i + 1
    if res <> 0 then res
    elif a.Length < b.Length then -1
    elif a.Length > b.Length then 1
    else 0

let private typeofValue (v: JsValue) : string =
    match JsInterop.valueKind v with
    | 0 -> "undefined"
    | 1 -> "object"
    | 2 | 3 -> "boolean"
    | 4 -> "number"
    | 5 -> "string"
    | 6 | 7 -> "object"
    | 8 -> "function"
    | 9 -> "symbol"
    | 10 -> "bigint"
    | _ -> "undefined"

let private looseEquals (a: JsValue) (b: JsValue) : bool =
    if JsInterop.strictEquals a b then true
    elif JsInterop.isNullOrUndefined a && JsInterop.isNullOrUndefined b then true
    else
        let ka = JsInterop.valueKind a
        let kb = JsInterop.valueKind b
        if ka = 4 && kb = 5 || ka = 5 && kb = 4 then
            JsInterop.toNumber a = JsInterop.toNumber b
        elif ka = 2 || ka = 3 || kb = 2 || kb = 3 then
            JsInterop.toNumber a = JsInterop.toNumber b
        else false

let private jsAdd (a: JsValue) (b: JsValue) : JsValue =
    if JsInterop.valueKind a = 5 || JsInterop.valueKind b = 5 then
        JsInterop.ofString (JsInterop.toString a + JsInterop.toString b)
    else
        JsInterop.ofNumber (JsInterop.toNumber a + JsInterop.toNumber b)

let private jsNumOp (op: string) (a: float) (b: float) : JsValue =
    match op with
    | "-" -> JsInterop.ofNumber (a - b)
    | "*" -> JsInterop.ofNumber (a * b)
    | "/" -> JsInterop.ofNumber (a / b)
    | "%" -> JsInterop.ofNumber (a % b)
    | "<" -> JsInterop.ofBoolean (a < b)
    | "<=" -> JsInterop.ofBoolean (a <= b)
    | ">" -> JsInterop.ofBoolean (a > b)
    | ">=" -> JsInterop.ofBoolean (a >= b)
    | _ -> JsInterop.undefined ()

let private constructValue (ctor: JsValue) (argsArr: JsValue) : JsValue =
    let g = JsInterop.globalThis ()
    let reflect = JsInterop.get g "Reflect"
    if not (JsInterop.isNullOrUndefined reflect) then
        let constructFn = JsInterop.get reflect "construct"
        if JsInterop.isCallable constructFn then
            let callArgs = JsInterop.newArray 2
            JsInterop.setIndex callArgs 0 ctor
            JsInterop.setIndex callArgs 1 argsArr
            JsInterop.invoke constructFn reflect callArgs
        else
            JsInterop.invoke ctor (JsInterop.newObject ()) argsArr
    else
        JsInterop.invoke ctor (JsInterop.newObject ()) argsArr

let private applyCompound (op: string) (cur: JsValue) (rhs: JsValue) : JsValue =
    match op with
    | "=" -> rhs
    | "+=" -> jsAdd cur rhs
    | "-=" -> JsInterop.ofNumber (JsInterop.toNumber cur - JsInterop.toNumber rhs)
    | "*=" -> JsInterop.ofNumber (JsInterop.toNumber cur * JsInterop.toNumber rhs)
    | "/=" -> JsInterop.ofNumber (JsInterop.toNumber cur / JsInterop.toNumber rhs)
    | _ -> rhs

let rec private makeClosure (captureEnv: Env) (nameOpt: string option) (parms: string[]) (body: Stmt[]) : JsValue =
    let fname = match nameOpt with Some n -> n | None -> ""
    JsInterop.export fname parms.Length (fun thisArg argsArr ->
        let fnEnv = { Vars = Dictionary<string, JsValue>(); Parent = Some captureEnv; IsGlobal = false }
        fnEnv.Vars.["this"] <- thisArg
        let argLen =
            if JsInterop.isNullOrUndefined argsArr then 0
            else JsInterop.arrayLength argsArr
        for i = 0 to parms.Length - 1 do
            let v = if i < argLen then JsInterop.getIndex argsArr i else JsInterop.undefined ()
            fnEnv.Vars.[parms.[i]] <- v
        fnEnv.Vars.["arguments"] <- argsArr
        hoistBlock fnEnv body
        match execStmts fnEnv body with
        | CReturn v -> v
        | CThrow err -> JsInterop.throwValue<JsValue> err
        | _ -> JsInterop.undefined ())

and private hoistBlock (env: Env) (stmts: Stmt[]) : unit =
    for i = 0 to stmts.Length - 1 do
        match stmts.[i] with
        | SFunc (name, parms, body) ->
            let fn = makeClosure env (Some name) parms body
            envDefine env name fn
        | SVar (decls, false) ->
            for j = 0 to decls.Length - 1 do
                let name, _ = decls.[j]
                if not (env.Vars.ContainsKey name) then
                    envDefine env name (JsInterop.undefined ())
        | _ -> ()

and private evalExpr (env: Env) (expr: Expr) : JsValue =
    match expr with
    | ENum v -> JsInterop.ofNumber v
    | EStr s -> JsInterop.ofString s
    | EBool b -> JsInterop.ofBoolean b
    | ENull -> JsInterop.nullValue ()
    | EUndefined -> JsInterop.undefined ()
    | EThis -> envLookup env "this"
    | EVar name -> envLookup env name
    | EArray elems ->
        let arr = JsInterop.newArray elems.Length
        for i = 0 to elems.Length - 1 do
            JsInterop.setIndex arr i (evalExpr env elems.[i])
        arr
    | EObject props ->
        let o = JsInterop.newObject ()
        for i = 0 to props.Length - 1 do
            let k, vExpr = props.[i]
            JsInterop.set o k (evalExpr env vExpr)
        o
    | EFunct (nameOpt, parms, body) -> makeClosure env nameOpt parms body
    | EMember (target, name) ->
        let t = evalExpr env target
        if JsInterop.isNullOrUndefined t then
            JsInterop.typeError<JsValue> ("Cannot read property '" + name + "' of null or undefined")
        else
            JsInterop.get t name
    | EIndex (target, idx) ->
        let t = evalExpr env target
        let k = evalExpr env idx
        getProp t k
    | ECall (callee, args) ->
        let recv, fn =
            match callee with
            | EMember (target, name) ->
                let t = evalExpr env target
                t, JsInterop.get t name
            | EIndex (target, idx) ->
                let t = evalExpr env target
                let k = evalExpr env idx
                t, getProp t k
            | _ ->
                JsInterop.undefined (), evalExpr env callee
        if not (JsInterop.isCallable fn) then
            JsInterop.typeError<JsValue> "Value is not a function"
        else
            let arr = JsInterop.newArray args.Length
            for i = 0 to args.Length - 1 do
                JsInterop.setIndex arr i (evalExpr env args.[i])
            JsInterop.invoke fn recv arr
    | ENew (ctorExpr, args) ->
        let ctor = evalExpr env ctorExpr
        let arr = JsInterop.newArray args.Length
        for i = 0 to args.Length - 1 do
            JsInterop.setIndex arr i (evalExpr env args.[i])
        constructValue ctor arr
    | EUnary (op, operand) ->
        match op with
        | "!" -> JsInterop.ofBoolean (not (JsInterop.toBoolean (evalExpr env operand)))
        | "-" -> JsInterop.ofNumber (-(JsInterop.toNumber (evalExpr env operand)))
        | "+" -> JsInterop.ofNumber (JsInterop.toNumber (evalExpr env operand))
        | "typeof" ->
            match operand with
            | EVar name ->
                let v = envLookup env name
                JsInterop.ofString (typeofValue v)
            | _ ->
                JsInterop.ofString (typeofValue (evalExpr env operand))
        | "++" | "--" ->
            let delta = if op = "++" then 1.0 else -1.0
            let next = JsInterop.ofNumber (JsInterop.toNumber (evalExpr env operand) + delta)
            assignTarget env "=" operand next |> ignore
            next
        | _ -> JsInterop.undefined ()
    | EPostfix (op, target) ->
        let delta = if op = "++" then 1.0 else -1.0
        let cur = JsInterop.ofNumber (JsInterop.toNumber (evalExpr env target))
        let next = JsInterop.ofNumber (JsInterop.toNumber cur + delta)
        assignTarget env "=" target next |> ignore
        cur
    | EBinary (op, left, right) ->
        match op with
        | "&&" ->
            let lv = evalExpr env left
            if JsInterop.toBoolean lv then evalExpr env right else lv
        | "||" ->
            let lv = evalExpr env left
            if JsInterop.toBoolean lv then lv else evalExpr env right
        | "," ->
            evalExpr env left |> ignore
            evalExpr env right
        | "+" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            jsAdd lv rv
        | "===" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            JsInterop.ofBoolean (JsInterop.strictEquals lv rv)
        | "!==" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            JsInterop.ofBoolean (not (JsInterop.strictEquals lv rv))
        | "==" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            JsInterop.ofBoolean (looseEquals lv rv)
        | "!=" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            JsInterop.ofBoolean (not (looseEquals lv rv))
        | "<" | "<=" | ">" | ">=" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            if JsInterop.valueKind lv = 5 && JsInterop.valueKind rv = 5 then
                let cmp = strCompare (JsInterop.toString lv) (JsInterop.toString rv)
                let res =
                    match op with
                    | "<" -> cmp < 0
                    | "<=" -> cmp <= 0
                    | ">" -> cmp > 0
                    | _ -> cmp >= 0
                JsInterop.ofBoolean res
            else
                jsNumOp op (JsInterop.toNumber lv) (JsInterop.toNumber rv)
        | "in" ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            JsInterop.ofBoolean (JsInterop.has rv (JsInterop.toString lv))
        | "instanceof" ->
            let _ = evalExpr env left
            let _ = evalExpr env right
            JsInterop.ofBoolean false
        | _ ->
            let lv = evalExpr env left
            let rv = evalExpr env right
            jsNumOp op (JsInterop.toNumber lv) (JsInterop.toNumber rv)
    | ETernary (cond, whenTrue, whenFalse) ->
        if JsInterop.toBoolean (evalExpr env cond) then evalExpr env whenTrue
        else evalExpr env whenFalse
    | EAssign (op, target, value) ->
        let rhs = evalExpr env value
        assignTarget env op target rhs

and private assignTarget (env: Env) (op: string) (target: Expr) (rhs: JsValue) : JsValue =
    match target with
    | EVar name ->
        let next = if op = "=" then rhs else applyCompound op (envLookup env name) rhs
        envAssign env name next
        next
    | EMember (objExpr, prop) ->
        let o = evalExpr env objExpr
        let next = if op = "=" then rhs else applyCompound op (JsInterop.get o prop) rhs
        JsInterop.set o prop next
        next
    | EIndex (objExpr, idxExpr) ->
        let o = evalExpr env objExpr
        let k = evalExpr env idxExpr
        let next = if op = "=" then rhs else applyCompound op (getProp o k) rhs
        setProp o k next
        next
    | _ ->
        JsInterop.typeError<JsValue> "Invalid left-hand side in assignment"

and private isNormal (c: Control) =
    match c with
    | CNormal -> true
    | _ -> false

and private execStmts (env: Env) (stmts: Stmt[]) : Control =
    let mutable ctrl = CNormal
    let mutable i = 0
    while i < stmts.Length && isNormal ctrl do
        ctrl <- execStmt env stmts.[i]
        i <- i + 1
    ctrl

and private execStmt (env: Env) (stmt: Stmt) : Control =
    match stmt with
    | SEmpty -> CNormal
    | SExpr e ->
        evalExpr env e |> ignore
        CNormal
    | SBlock stmts ->
        let blockEnv = { Vars = Dictionary<string, JsValue>(); Parent = Some env; IsGlobal = false }
        execStmts blockEnv stmts
    | SVar (decls, isLexical) ->
        for i = 0 to decls.Length - 1 do
            let name, initOpt = decls.[i]
            let v = match initOpt with Some e -> evalExpr env e | None -> JsInterop.undefined ()
            if isLexical then
                env.Vars.[name] <- v
            else
                envDefine env name v
        CNormal
    | SFunc (name, parms, body) ->
        let fn = makeClosure env (Some name) parms body
        envDefine env name fn
        CNormal
    | SIf (cond, thenBr, elseBr) ->
        if JsInterop.toBoolean (evalExpr env cond) then
            execStmt env thenBr
        else
            match elseBr with
            | Some eb -> execStmt env eb
            | None -> CNormal
    | SWhile (cond, body) ->
        let mutable ctrl = CNormal
        let mutable keep = true
        while keep && isNormal ctrl && JsInterop.toBoolean (evalExpr env cond) do
            match execStmt env body with
            | CContinue -> ()
            | CBreak -> keep <- false
            | CReturn v -> ctrl <- CReturn v
            | CThrow e -> ctrl <- CThrow e
            | CNormal -> ()
        ctrl
    | SDoWhile (body, cond) ->
        let mutable ctrl = CNormal
        let mutable again = true
        while again && isNormal ctrl do
            match execStmt env body with
            | CBreak -> again <- false
            | CReturn v -> ctrl <- CReturn v
            | CThrow e -> ctrl <- CThrow e
            | CNormal | CContinue ->
                again <- JsInterop.toBoolean (evalExpr env cond)
        ctrl
    | SFor (initOpt, condOpt, stepOpt, body) ->
        let loopEnv = { Vars = Dictionary<string, JsValue>(); Parent = Some env; IsGlobal = false }
        match initOpt with
        | Some init -> execStmt loopEnv init |> ignore
        | None -> ()
        let mutable ctrl = CNormal
        let mutable keep = true
        while keep && isNormal ctrl do
            let ok =
                match condOpt with
                | Some c -> JsInterop.toBoolean (evalExpr loopEnv c)
                | None -> true
            if not ok then
                keep <- false
            else
                match execStmt loopEnv body with
                | CBreak -> keep <- false
                | CReturn v -> ctrl <- CReturn v
                | CThrow e -> ctrl <- CThrow e
                | CNormal | CContinue ->
                    match stepOpt with
                    | Some s -> evalExpr loopEnv s |> ignore
                    | None -> ()
        ctrl
    | SReturn exprOpt ->
        let v = match exprOpt with Some e -> evalExpr env e | None -> JsInterop.undefined ()
        CReturn v
    | SBreak -> CBreak
    | SContinue -> CContinue
    | SThrow e -> CThrow (evalExpr env e)
    | STry (body, catchName, catchBody, finallyBody) ->
        let mutable ctrl =
            try execStmts env body
            with ex -> CThrow (JsInterop.ofString ex.Message)
        match ctrl, catchBody with
        | CThrow err, Some cb ->
            let catchEnv = { Vars = Dictionary<string, JsValue>(); Parent = Some env; IsGlobal = false }
            match catchName with
            | Some n -> catchEnv.Vars.[n] <- err
            | None -> ()
            ctrl <- execStmts catchEnv cb
        | _ -> ()
        match finallyBody with
        | Some fb ->
            match execStmts env fb with
            | CNormal -> ()
            | fc -> ctrl <- fc
        | None -> ()
        ctrl

/// Evaluate a classic JavaScript source string directly against the active VM world.
/// Returns `true` on success, `false` if a parse or uncaught runtime error occurred.
let eval (source: string) : bool =
    try
        let tokens = tokenize source
        let program = parseProgram tokens
        let globalEnv = { Vars = Dictionary<string, JsValue>(); Parent = None; IsGlobal = true }
        globalEnv.Vars.["this"] <- JsInterop.globalThis ()
        hoistBlock globalEnv program
        match execStmts globalEnv program with
        | CThrow _ -> false
        | _ -> true
    with _ ->
        false

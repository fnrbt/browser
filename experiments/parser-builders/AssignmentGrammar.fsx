// Expression productions shared by the eager and lightweight prototype parsers.
#r "../../app/bin/Release/net10.0/Js.dll"
open System
open Js.Lang
open Js.Lang.Ast
open Js.Lang.Lexer

// Pattern eligibility is a grammar fact, independent of the output format.
// A default is legal as a pattern element but not as the lhs of a new assignment.
type Target = Value | Reference | Pattern | Default
[<Struct>]
type Parsed<'e> = { Node: 'e; Target: Target }
let result target node = { Node = node; Target = target }

type Builder<'e,'items,'props> = {
    Name: string -> 'e
    Number: float -> 'e
    Binary: BinOp -> 'e -> 'e -> 'e
    Assign: 'e -> 'e -> 'e
    AddAssign: 'e -> 'e -> 'e
    Items: 'items; Item: 'items -> 'e -> 'items; Array: 'items -> 'e
    Props: 'props; Prop: 'props -> string -> 'e -> 'props; Object: 'props -> 'e
}
let tree = {
    Name = EVar; Number = ENumber; Binary = fun op a b -> EBinary(op,a,b)
    Assign = (fun a b -> EAssign(a,b)); AddAssign = (fun a b -> ECompoundAssign(AddAssign,a,b))
    Items = []; Item = (fun xs x -> x::xs); Array = List.rev >> EArray
    Props = []; Prop = (fun xs k v -> (PropName k,v)::xs); Object = List.rev >> EObject
}
// Each use of a name is reported immediately. No exprs, pattern lists, or
// per-occurrence name copies need to survive the lightweight parse.
let summary useName = {
    Name = useName; Number = ignore; Binary = fun _ () () -> ()
    Assign = (fun () () -> ()); AddAssign = (fun () () -> ())
    Items = (); Item = (fun () () -> ()); Array = id
    Props = (); Prop = (fun () _ () -> ()); Object = id
}
exception SliceError of int * string

// Both a contiguous token array and a reparse with skipped children expose
// the same cursor. Offset always refers to the original source.
[<AbstractClass>]
type Cursor() =
    abstract Token: Token
    abstract Offset: int
    abstract Advance: unit -> unit

type ArrayCursor(tokens:TokenInfo array) =
    inherit Cursor()
    let mutable pos = 0
    member _.Position = pos
    override _.Token = tokens.[pos].Token
    override _.Offset = tokens.[pos].Offset
    override _.Advance() = pos <- pos+1

let expression build (cursor:Cursor) =
    let peek() = cursor.Token
    let take() = let t = peek() in cursor.Advance(); t
    let eat t = if peek() = t then cursor.Advance(); true else false
    let error msg = raise(SliceError(cursor.Offset,msg))
    let expect t = if not(eat t) then error (sprintf "Expected %A" t)
    let name() = match peek() with TIdent n -> take() |> ignore; n | _ -> error "Expected name"
    let rec assignment() =
        let lhs = binary 0
        match peek() with
        | TAssign | TPlusAssign as op ->
            if lhs.Target <> Reference && not(op = TAssign && lhs.Target = Pattern) then error "Invalid assignment target"
            take() |> ignore
            let rhs = assignment()
            if op = TAssign then result Default (build.Assign lhs.Node rhs.Node)
            else result Value (build.AddAssign lhs.Node rhs.Node)
        | _ -> lhs
    and binary minPrec =
        let mutable lhs = primary()
        let mutable more = true
        while more do
            let prec,op = match peek() with TPlus -> 1,Add | TStar -> 2,Mul | _ -> -1,Add
            if prec < minPrec then more <- false
            else
                take() |> ignore
                let rhs = binary (prec+1)
                lhs <- result Value (build.Binary op lhs.Node rhs.Node)
        lhs
    and primary() =
        match peek() with
        | TIdent _ -> result Reference (build.Name(name()))
        | TNumber n -> take() |> ignore; result Value (build.Number n)
        | TLParen -> take() |> ignore; let x = assignment() in expect TRParen; x
        | TLBracket ->
            take() |> ignore
            let mutable items = build.Items
            let mutable valid = true
            let mutable more = peek() <> TRBracket
            while more do
                let x = assignment()
                valid <- valid && x.Target <> Value
                items <- build.Item items x.Node
                more <- eat TComma && peek() <> TRBracket
            expect TRBracket
            result (if valid then Pattern else Value) (build.Array items)
        | TLBrace ->
            take() |> ignore
            let mutable props = build.Props
            let mutable valid = true
            let mutable more = peek() <> TRBrace
            while more do
                let key = name()
                let x = if eat TColon then assignment() else result Reference (build.Name key)
                valid <- valid && x.Target <> Value
                props <- build.Prop props key x.Node
                more <- eat TComma && peek() <> TRBrace
            expect TRBrace
            result (if valid then Pattern else Value) (build.Object props)
        | _ -> error "Expected expression"
    (assignment()).Node

let parse build tokens =
    let cursor = ArrayCursor tokens
    let node = expression build cursor
    if cursor.Token <> TEof then raise(SliceError(cursor.Offset,"Expected end of expression"))
    struct(node,cursor.Position)


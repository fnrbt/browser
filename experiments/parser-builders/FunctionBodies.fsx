// Standalone ordinary-function prototype. No shipping parser entry point uses this grammar.
#load "AssignmentGrammar.fsx"
open System
open System.Collections.Generic
open AssignmentGrammar
open Js.Lang.Ast
open Js.Lang.Lexer

type Body = { Name:string; Parameters:string list; Statements:Statement list }
and Statement = Let of string * Expr | Return of Expr | Expression of Expr | Nested of string | Block of Statement list
type Summary = { Name:string; Start:int; Finish:int; Free:string array; Captured:string array; CapturedBindings:(int*string) array; Children:Summary array }

// Delay resolution until all declarations in a block are known. A reference
// crossing a block isn't a capture unless it also crossed a function boundary.
type private Binding = Parameter | Function | Lexical
type private Scope(isBlock:bool) =
    let declared = Dictionary<string,struct(Binding*int)>(StringComparer.Ordinal)
    let direct = HashSet<string>(StringComparer.Ordinal)
    let descendant = HashSet<string>(StringComparer.Ordinal)
    member _.Declare(offset,name,kind) =
        match declared.TryGetValue name with
        | true,struct(previous,_) when previous = Lexical || kind = Lexical || isBlock ->
            raise(SliceError(offset,"Duplicate binding: " + name))
        | true,_ -> ()
        | _ -> declared.[name] <- struct(kind,offset)
    member _.Use name = direct.Add name |> ignore
    member _.FromChild name = descendant.Add name |> ignore
    member _.Resolve(onFree,onChildFree,onCapture) =
        // Ordinary functions own an implicit arguments binding. Blocks don't;
        // an arrow-function production would have to inherit it instead.
        for n in direct do
            if not(declared.ContainsKey n || (not isBlock && n = "arguments")) then onFree n
        for n in descendant do
            match declared.TryGetValue n with
            | true,struct(_,offset) -> onCapture(offset,n)
            | _ -> onChildFree n

// Statement actions consume children as they arrive. Summary mode doesn't build
// expression or statement lists; tree mode doesn't compute free-name metadata.
type private Actions<'e,'i,'p,'ss,'fn,'children> = {
    Expr: Scope -> Builder<'e,'i,'p>
    Statements: unit -> 'ss
    Let: 'ss -> string -> 'e -> unit
    Return: 'ss -> 'e -> unit
    Expression: 'ss -> 'e -> unit
    Block: 'ss -> 'ss -> unit
    Nested: 'ss -> string -> unit
    Children: unit -> 'children
    Child: 'children -> 'fn -> unit
    Finish: int -> int -> string -> string list -> 'ss -> 'children -> Scope -> ResizeArray<int*string> -> 'fn
}
let private trees record = {
    Expr = fun _ -> tree
    Statements = fun () -> ResizeArray<Statement>()
    Let = fun ss n e -> ss.Add(Let(n,e))
    Return = fun ss e -> ss.Add(Return e)
    Expression = fun ss e -> ss.Add(Expression e)
    Block = fun ss block -> ss.Add(Block(List.ofSeq block))
    Nested = fun ss n -> ss.Add(Nested n)
    Children = ignore; Child = fun () (_:Body) -> ()
    Finish = fun start _ n ps ss () _ _ ->
        let body = { Name=n; Parameters=ps; Statements=List.ofSeq ss }
        record start body; body
}
let private summaries = {
    Expr = fun scope -> summary scope.Use
    Statements = ignore
    Let = (fun () _ () -> ()); Return = (fun () () -> ())
    Expression = (fun () () -> ()); Block = (fun () () -> ()); Nested = (fun () _ -> ())
    Children = fun () -> ResizeArray<Summary>()
    Child = fun children fn -> children.Add fn
    Finish = fun start finish name _ () children scope captured ->
        let free = HashSet<string>(StringComparer.Ordinal)
        let addFree n = free.Add n |> ignore
        scope.Resolve(addFree,addFree,captured.Add)
        let bindings = captured.ToArray()
        { Name=name; Start=start; Finish=finish; Free=Seq.toArray free; Captured=bindings |> Array.map snd |> Array.distinct
          CapturedBindings=bindings; Children=children.ToArray() }
}

let private parseFunctions (source:string) actions (cursor:Cursor) knownChild propagate =
    let take() = cursor.Advance()
    let eat t = if cursor.Token = t then take(); true else false
    let expect t = if not(eat t) then raise(SliceError(cursor.Offset,sprintf "Expected %A" t))
    let endStatement() = if cursor.Token <> TRBrace then expect TSemi
    let name() =
        match cursor.Token with
        | TIdent n -> take(); n
        | _ -> raise(SliceError(cursor.Offset,"Expected name"))
    let rec fn declare =
        let start = cursor.Offset
        expect TFunction
        let offset = cursor.Offset
        let n = name()
        declare offset n
        let scope = Scope(false)
        expect TLParen
        let mutable ps = []
        if cursor.Token <> TRParen then
            let param() =
                let offset = cursor.Offset
                let p = name()
                scope.Declare(offset,p,Parameter)
                ps <- p::ps
            param(); while eat TComma do param()
        expect TRParen
        let children = actions.Children()
        let captured = ResizeArray<int*string>()
        let rec block (scope:Scope) =
            expect TLBrace
            let ss = actions.Statements()
            let expr = actions.Expr scope
            while cursor.Token <> TRBrace do
                match cursor.Token with
                | TFunction ->
                    match knownChild cursor.Offset with
                    | Some (offset,childName) ->
                        scope.Declare(offset,childName,Function)
                        take(); actions.Nested ss childName
                    | None ->
                        let struct(childName,child) = fn (fun offset n -> scope.Declare(offset,n,Function))
                        actions.Child children child
                        propagate scope child
                        actions.Nested ss childName
                | TLBrace ->
                    let local = Scope(true)
                    let struct(body,_) = block local
                    local.Resolve(scope.Use,scope.FromChild,captured.Add)
                    actions.Block ss body
                | TLet ->
                    take()
                    let offset = cursor.Offset
                    let id = name()
                    scope.Declare(offset,id,Lexical)
                    expect TAssign
                    let value = expression expr cursor
                    endStatement(); actions.Let ss id value
                | TReturn ->
                    let afterKeyword = cursor.Offset + "return".Length
                    take()
                    if source.AsSpan(afterKeyword,cursor.Offset-afterKeyword).IndexOfAny("\r\n\u2028\u2029".AsSpan()) >= 0 then
                        raise(SliceError(afterKeyword,"Return without expression outside prototype grammar"))
                    let value = expression expr cursor
                    endStatement(); actions.Return ss value
                | _ ->
                    let value = expression expr cursor
                    endStatement(); actions.Expression ss value
            let finish = cursor.Offset+1
            take(); struct(ss,finish)
        let struct(stmts,finish) = block scope
        struct(n, actions.Finish start finish n (List.rev ps) stmts children scope captured)
    let roots = ResizeArray<_>()
    while cursor.Token <> TEof do
        let struct(_,r) = fn (fun _ _ -> ())
        roots.Add r
    roots.ToArray()

let eager source = parseFunctions source (trees (fun _ _ -> ())) (ArrayCursor(tokenizeArray source)) (fun _ -> None) (fun _ _ -> ())
let eagerIndex source =
    let mutable index = Map.empty
    parseFunctions source (trees (fun start body -> index <- Map.add start body index)) (ArrayCursor(tokenizeArray source)) (fun _ -> None) (fun _ _ -> ()) |> ignore
    index
let preparse source =
    parseFunctions source summaries (ArrayCursor(tokenizeArray source)) (fun _ -> None) (fun scope child -> Array.iter scope.FromChild child.Free)

// Lex only gaps between direct children. End each non-final gap immediately
// after its actual `function` keyword so the grammar sees a declaration. Taking
// that token advances to the gap after the child; no body tokens are replayed.
type private SavedCursor(source:string, saved:Summary) =
    inherit Cursor()
    let mutable child = 0
    let mutable origin = saved.Start
    let lexGap start =
        let stop = if child < saved.Children.Length then saved.Children.[child].Start + "function".Length else saved.Finish
        tokenizeArray(source.Substring(start,stop-start))
    let mutable tokens = lexGap origin
    let mutable pos = 0
    member _.ChildAt(offset) =
        if child < saved.Children.Length && saved.Children.[child].Start = offset then Some(offset,saved.Children.[child].Name) else None
    override _.Token = tokens.[pos].Token
    override _.Offset = origin+tokens.[pos].Offset
    override _.Advance() =
        pos <- pos+1
        if pos = tokens.Length-1 && child < saved.Children.Length then
            origin <- saved.Children.[child].Finish
            child <- child+1
            tokens <- lexGap origin
            pos <- 0
let materialize source saved =
    let cursor = SavedCursor(source,saved)
    (parseFunctions source (trees (fun _ _ -> ())) cursor cursor.ChildAt (fun _ _ -> ())).[0]

/// DOM XPath (DOM §7 / XPath 1.0): XPathEvaluator, XPathExpression, XPathResult and
/// Document.evaluate / createExpression / createNSResolver.
module Browser.DomBindings.XPath

open System
open System.Collections.Generic
open System.Text
open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

// ---- XPath result constants ------------------------------------------------------------------

let [<Literal>] ANY_TYPE = 0
let [<Literal>] NUMBER_TYPE = 1
let [<Literal>] STRING_TYPE = 2
let [<Literal>] BOOLEAN_TYPE = 3
let [<Literal>] UNORDERED_NODE_ITERATOR_TYPE = 4
let [<Literal>] ORDERED_NODE_ITERATOR_TYPE = 5
let [<Literal>] UNORDERED_NODE_SNAPSHOT_TYPE = 6
let [<Literal>] ORDERED_NODE_SNAPSHOT_TYPE = 7
let [<Literal>] ANY_UNORDERED_NODE_TYPE = 8
let [<Literal>] FIRST_ORDERED_NODE_TYPE = 9

// ---- Node abstraction (DOM nodes + attributes) ----------------------------------------------

type private XNode =
    | Dom of DomNode
    | Attr of owner: DomNode * qualified: string * identity: AttributeName
    | DetachedAttr of Attributes.AttrState

let private unwrapAttrStateValue (attr: Attributes.AttrState) : XNode =
    match attr.Element with
    | Some owner -> Attr (owner, attr.Name.Qualified, attr.Name)
    | None -> DetachedAttr attr

let private toXNode (node: DomNode) : XNode = Dom node

let private toJsNode (xnode: XNode) : JsValue =
    match xnode with
    | Dom n -> Binding.ofNode n
    | Attr (owner, qualified, _) -> Attributes.attrNode owner qualified
    | DetachedAttr a -> JsInterop.ofShared a

let private xOwnerDocument (xnode: XNode) : DomNode option =
    match xnode with
    | Dom n -> if nodeKind n = 9 then Some n else n.ownerDocument
    | Attr (owner, _, _) -> if nodeKind owner = 9 then Some owner else owner.ownerDocument
    | DetachedAttr a -> Some a.Document

let private isHtmlDoc (docOpt: DomNode option) =
    match docOpt with
    | Some d -> isHtmlDocument d
    | None -> false

let private isTreeElement (n: DomNode) = nodeKind n = 1 && not (isShadowRoot n)

let private xTreeParent (xnode: XNode) : DomNode option =
    match xnode with
    | Dom n -> treeParent n
    | Attr (owner, _, _) -> Some owner
    | DetachedAttr _ -> None

let private xTreeRoot (xnode: XNode) : XNode =
    match xnode with
    | DetachedAttr _ -> xnode
    | Attr (owner, _, _) ->
        let mutable cur = owner
        let mutable next = treeParent cur
        while next.IsSome do
            cur <- next.Value
            next <- treeParent cur
        Dom cur
    | Dom n ->
        let mutable cur = n
        let mutable next = treeParent cur
        while next.IsSome do
            cur <- next.Value
            next <- treeParent cur
        Dom cur

let private xChildren (node: DomNode) : DomNode list =
    node.children |> List.filter (fun c -> nodeKind c <> 10 && not (isShadowRoot c))

let private xAttributes (xnode: XNode) : XNode list =
    match xnode with
    | Dom n when isTreeElement n ->
        Attributes.names n
        |> List.filter (fun q -> q <> "xmlns" && not (q.StartsWith("xmlns:")))
        |> List.map (fun q -> Attr (n, q, Attributes.identity n q))
    | _ -> []

let private xStringValue (xnode: XNode) : string =
    match xnode with
    | DetachedAttr a -> Attributes.attrValue a
    | Attr (owner, qualified, _) -> Attributes.value owner qualified |> Option.defaultValue ""
    | Dom n ->
        match nodeKind n with
        | 3 | 4 | 8 | 7 -> getTextContent n
        | 1 | 9 | 11 ->
            let sb = StringBuilder()
            let rec collect (cur: DomNode) =
                for child in cur.children do
                    match nodeKind child with
                    | 3 | 4 -> sb.Append(getTextContent child) |> ignore
                    | 1 when not (isShadowRoot child) -> collect child
                    | _ -> ()
            collect n
            sb.ToString()
        | _ -> getTextContent n

let private xNodeName (xnode: XNode) : string =
    match xnode with
    | DetachedAttr a -> a.Name.Qualified
    | Attr (_, qualified, _) -> qualified
    | Dom n ->
        match nodeKind n with
        | 1 -> qualifiedNameOf n
        | 7 -> localNameOf n
        | _ -> ""

let private xLocalName (xnode: XNode) : string =
    match xnode with
    | DetachedAttr a -> a.Name.Local
    | Attr (_, _, id) -> id.Local
    | Dom n ->
        match nodeKind n with
        | 1 | 7 -> localNameOf n
        | _ -> ""

let private xNamespaceUri (xnode: XNode) : string =
    match xnode with
    | DetachedAttr a -> a.Name.Namespace |> Option.defaultValue ""
    | Attr (_, _, id) -> id.Namespace |> Option.defaultValue ""
    | Dom n ->
        match nodeKind n with
        | 1 -> n.namespaceUri |> Option.defaultValue ""
        | _ -> ""

let private xSameNode (a: XNode) (b: XNode) : bool =
    match a, b with
    | Dom na, Dom nb -> na.id = nb.id
    | Attr (oa, qa, _), Attr (ob, qb, _) -> oa.id = ob.id && qa = qb
    | DetachedAttr aa, DetachedAttr ab -> obj.ReferenceEquals(aa, ab)
    | _ -> false

// ---- Document-order comparison & deduplication -----------------------------------------------

type private OrderContext() =
    let siblingIndices = Dictionary<int, int>()
    let populatedParents = HashSet<int>()
    let attrIndices = Dictionary<int, Dictionary<string, int>>()

    let ensureParent (parent: DomNode) =
        if populatedParents.Add parent.id then
            let mutable i = 0
            for child in parent.children do
                siblingIndices.[child.id] <- i
                i <- i + 1

    let ensureAttrs (owner: DomNode) =
        if not (attrIndices.ContainsKey owner.id) then
            let d = Dictionary<string, int>()
            let mutable i = 0
            for q in Attributes.names owner do
                d.[q] <- i
                i <- i + 1
            attrIndices.[owner.id] <- d
            d
        else
            attrIndices.[owner.id]

    member _.PathOf(xnode: XNode) : int * int list =
        match xnode with
        | DetachedAttr _ -> (-1, [ 0 ])
        | Attr (owner, q, _) ->
            let mutable cur = owner
            let mutable rev = []
            let mutable p = treeParent cur
            while p.IsSome do
                ensureParent p.Value
                let idx = match siblingIndices.TryGetValue cur.id with true, v -> v | _ -> 0
                rev <- idx :: rev
                cur <- p.Value
                p <- treeParent cur
            let attrIdx =
                let d = ensureAttrs owner
                match d.TryGetValue q with true, v -> v | _ -> 0
            cur.id, (rev @ [ -1; attrIdx ])
        | Dom n ->
            let mutable cur = n
            let mutable rev = []
            let mutable p = treeParent cur
            while p.IsSome do
                ensureParent p.Value
                let idx = match siblingIndices.TryGetValue cur.id with true, v -> v | _ -> 0
                rev <- idx :: rev
                cur <- p.Value
                p <- treeParent cur
            cur.id, rev

let rec private compareIntLists (a: int list) (b: int list) : int =
    match a, b with
    | [], [] -> 0
    | [], _ -> -1
    | _, [] -> 1
    | ha :: ta, hb :: tb ->
        if ha < hb then -1
        elif ha > hb then 1
        else compareIntLists ta tb

let private normalizeNodeSet (nodes: XNode list) : XNode list =
    match nodes with
    | [] -> []
    | [ _ ] -> nodes
    | _ ->
        let seenDom = HashSet<int>()
        let seenAttr = HashSet<string>()
        let detached = ResizeArray<Attributes.AttrState>()
        let unique = ResizeArray<XNode>()
        for n in nodes do
            match n with
            | Dom dn ->
                if seenDom.Add dn.id then unique.Add n
            | Attr (owner, q, _) ->
                if seenAttr.Add(string owner.id + "\0" + q) then unique.Add n
            | DetachedAttr a ->
                let mutable dup = false
                for existing in detached do
                    if obj.ReferenceEquals(existing, a) then dup <- true
                if not dup then
                    detached.Add a
                    unique.Add n
        if unique.Count <= 1 then
            unique |> Seq.toList
        else
            let ctx = OrderContext()
            unique
            |> Seq.map (fun n -> n, ctx.PathOf n)
            |> Seq.toList
            |> List.sortWith (fun (_, (ra, pa)) (_, (rb, pb)) ->
                if ra <> rb then compare ra rb
                else compareIntLists pa pb)
            |> List.map fst

// ---- XPath AST -------------------------------------------------------------------------------

type private Axis =
    | Child
    | Descendant
    | Parent
    | Ancestor
    | FollowingSibling
    | PrecedingSibling
    | Following
    | Preceding
    | Attribute
    | Namespace
    | Self
    | DescendantOrSelf
    | AncestorOrSelf

type private NodeTest =
    | Wildcard
    | PrefixWildcard of prefix: string
    | NameTest of prefix: string option * local: string
    | NodeTypeAny
    | NodeTypeText
    | NodeTypeComment
    | NodeTypePI of target: string option

type private EqOp = Eq | Neq
type private RelOp = Lt | Le | Gt | Ge
type private AddOp = Plus | Minus
type private MulOp = Times | Div | Mod

type private Step = {
    Axis: Axis
    Test: NodeTest
    Predicates: Expr list
}

and private Expr =
    | Or of Expr * Expr
    | And of Expr * Expr
    | EqExpr of EqOp * Expr * Expr
    | RelExpr of RelOp * Expr * Expr
    | AddExpr of AddOp * Expr * Expr
    | MulExpr of MulOp * Expr * Expr
    | NegExpr of Expr
    | UnionExpr of Expr * Expr
    | PathExpr of Expr * Step list
    | FilterExpr of Expr * Expr list
    | LocationPath of isAbsolute: bool * Step list
    | LiteralExpr of string
    | NumberExpr of float
    | VariableExpr of prefix: string option * local: string
    | FunctionCall of prefix: string option * local: string * Expr list

// ---- XPath Lexer & Parser --------------------------------------------------------------------

type private Token =
    | TokSlash
    | TokSlashSlash
    | TokDot
    | TokDotDot
    | TokAt
    | TokColonColon
    | TokLParen
    | TokRParen
    | TokLBracket
    | TokRBracket
    | TokComma
    | TokPipe
    | TokPlus
    | TokMinus
    | TokEq
    | TokNeq
    | TokLt
    | TokLe
    | TokGt
    | TokGe
    | TokStar
    | TokOpAnd
    | TokOpOr
    | TokOpMod
    | TokOpDiv
    | TokNumber of float
    | TokLiteral of string
    | TokVar of prefix: string option * local: string
    | TokNodeType of string
    | TokFunc of prefix: string option * local: string
    | TokAxis of string
    | TokName of prefix: string option * local: string
    | TokPrefixStar of string
    | TokEof

let private syntaxError<'T> (msg: string) : 'T =
    Binding.throwDomException<'T> "SyntaxError" ("Failed to execute XPath: " + msg)

let private namespaceError<'T> (msg: string) : 'T =
    Binding.throwDomException<'T> "NamespaceError" ("Failed to execute XPath: " + msg)

let private isWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private isNameStart (c: char) =
    (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c = '_' || int c >= 0x80

let private isNameChar (c: char) =
    isNameStart c || (c >= '0' && c <= '9') || c = '-' || c = '.'

let private parseXPathFloat (s: string) : float =
    let mutable i = 0
    let len = s.Length
    while i < len && isWs s.[i] do i <- i + 1
    let mutable endIdx = len
    while endIdx > i && isWs s.[endIdx - 1] do endIdx <- endIdx - 1
    if i >= endIdx then nan
    else
        let sub = s.Substring(i, endIdx - i)
        let mutable pos = 0
        if pos < sub.Length && sub.[pos] = '-' then pos <- pos + 1
        let mutable hasDigit = false
        let mutable hasDot = false
        let mutable ok = true
        while pos < sub.Length && ok do
            let ch = sub.[pos]
            if ch >= '0' && ch <= '9' then
                hasDigit <- true
                pos <- pos + 1
            elif ch = '.' && not hasDot then
                hasDot <- true
                pos <- pos + 1
            else
                ok <- false
        if not ok || not hasDigit then nan
        else
            match Double.TryParse(sub) with
            | true, v -> v
            | _ -> nan

let private tokenize (input: string) : Token array =
    let tokens = ResizeArray<Token>()
    let len = input.Length
    let mutable i = 0

    let skipWs () =
        while i < len && isWs input.[i] do i <- i + 1

    let peekNonWs (start: int) =
        let mutable j = start
        while j < len && isWs input.[j] do j <- j + 1
        j

    let prevActsAsOpOrDelim () =
        if tokens.Count = 0 then true
        else
            match tokens.[tokens.Count - 1] with
            | TokAt | TokColonColon | TokLParen | TokLBracket | TokComma
            | TokSlash | TokSlashSlash | TokPipe | TokPlus | TokMinus
            | TokEq | TokNeq | TokLt | TokLe | TokGt | TokGe
            | TokStar | TokOpAnd | TokOpOr | TokOpMod | TokOpDiv -> true
            | _ -> false

    let readNCName () =
        let start = i
        if i < len && isNameStart input.[i] then
            i <- i + 1
            while i < len && isNameChar input.[i] do i <- i + 1
            input.Substring(start, i - start)
        else ""

    let readQNameOrWildcard () =
        let first = readNCName ()
        if first = "" then syntaxError<string option * string * bool> "Unexpected character in name"
        elif i < len && input.[i] = ':' then
            if i + 1 < len && input.[i + 1] = ':' then
                None, first, false
            else
                i <- i + 1
                if i < len && input.[i] = '*' then
                    i <- i + 1
                    Some first, "*", true
                else
                    let second = readNCName ()
                    if second = "" then syntaxError<string option * string * bool> "Expected local name after ':'"
                    else Some first, second, false
        else
            None, first, false

    while i < len do
        skipWs ()
        if i < len then
            let c = input.[i]
            match c with
            | '/' ->
                if i + 1 < len && input.[i + 1] = '/' then
                    tokens.Add TokSlashSlash; i <- i + 2
                else
                    tokens.Add TokSlash; i <- i + 1
            | '.' ->
                if i + 1 < len && input.[i + 1] = '.' then
                    tokens.Add TokDotDot; i <- i + 2
                elif i + 1 < len && input.[i + 1] >= '0' && input.[i + 1] <= '9' then
                    let start = i
                    i <- i + 1
                    while i < len && input.[i] >= '0' && input.[i] <= '9' do i <- i + 1
                    tokens.Add(TokNumber(parseXPathFloat (input.Substring(start, i - start))))
                else
                    tokens.Add TokDot; i <- i + 1
            | '@' -> tokens.Add TokAt; i <- i + 1
            | '(' -> tokens.Add TokLParen; i <- i + 1
            | ')' -> tokens.Add TokRParen; i <- i + 1
            | '[' -> tokens.Add TokLBracket; i <- i + 1
            | ']' -> tokens.Add TokRBracket; i <- i + 1
            | ',' -> tokens.Add TokComma; i <- i + 1
            | '|' -> tokens.Add TokPipe; i <- i + 1
            | '+' -> tokens.Add TokPlus; i <- i + 1
            | '-' -> tokens.Add TokMinus; i <- i + 1
            | '=' -> tokens.Add TokEq; i <- i + 1
            | '!' ->
                if i + 1 < len && input.[i + 1] = '=' then
                    tokens.Add TokNeq; i <- i + 2
                else syntaxError<unit> "Unexpected '!'"
            | '<' ->
                if i + 1 < len && input.[i + 1] = '=' then
                    tokens.Add TokLe; i <- i + 2
                else
                    tokens.Add TokLt; i <- i + 1
            | '>' ->
                if i + 1 < len && input.[i + 1] = '=' then
                    tokens.Add TokGe; i <- i + 2
                else
                    tokens.Add TokGt; i <- i + 1
            | '*' ->
                tokens.Add TokStar; i <- i + 1
            | '\'' | '"' ->
                let quote = c
                i <- i + 1
                let start = i
                while i < len && input.[i] <> quote do i <- i + 1
                if i >= len then syntaxError<unit> "Unterminated string literal"
                tokens.Add(TokLiteral(input.Substring(start, i - start)))
                i <- i + 1
            | '$' ->
                i <- i + 1
                let pfx, loc, isStar = readQNameOrWildcard ()
                if isStar then syntaxError<unit> "Invalid variable name"
                tokens.Add(TokVar(pfx, loc))
            | d when d >= '0' && d <= '9' ->
                let start = i
                while i < len && input.[i] >= '0' && input.[i] <= '9' do i <- i + 1
                if i < len && input.[i] = '.' then
                    i <- i + 1
                    while i < len && input.[i] >= '0' && input.[i] <= '9' do i <- i + 1
                tokens.Add(TokNumber(parseXPathFloat (input.Substring(start, i - start))))
            | ':' ->
                if i + 1 < len && input.[i + 1] = ':' then
                    tokens.Add TokColonColon; i <- i + 2
                else syntaxError<unit> "Unexpected ':'"
            | _ when isNameStart c ->
                let opContext = not (prevActsAsOpOrDelim ())
                let pfx, loc, isPrefixStar = readQNameOrWildcard ()
                if isPrefixStar then
                    tokens.Add(TokPrefixStar pfx.Value)
                elif opContext && pfx.IsNone then
                    match loc with
                    | "and" -> tokens.Add TokOpAnd
                    | "or" -> tokens.Add TokOpOr
                    | "mod" -> tokens.Add TokOpMod
                    | "div" -> tokens.Add TokOpDiv
                    | _ ->
                        let nextIdx = peekNonWs i
                        if nextIdx + 1 < len && input.[nextIdx] = ':' && input.[nextIdx + 1] = ':' then
                            tokens.Add(TokAxis loc)
                        elif nextIdx < len && input.[nextIdx] = '(' then
                            match loc with
                            | "node" | "text" | "comment" | "processing-instruction" -> tokens.Add(TokNodeType loc)
                            | _ -> tokens.Add(TokFunc(None, loc))
                        else
                            tokens.Add(TokName(None, loc))
                else
                    let nextIdx = peekNonWs i
                    if pfx.IsNone && nextIdx + 1 < len && input.[nextIdx] = ':' && input.[nextIdx + 1] = ':' then
                        tokens.Add(TokAxis loc)
                    elif nextIdx < len && input.[nextIdx] = '(' then
                        if pfx.IsNone && (loc = "node" || loc = "text" || loc = "comment" || loc = "processing-instruction") then
                            tokens.Add(TokNodeType loc)
                        else
                            tokens.Add(TokFunc(pfx, loc))
                    else
                        tokens.Add(TokName(pfx, loc))
            | _ -> syntaxError<unit> ("Unexpected character '" + string c + "'")
    tokens.Add TokEof
    tokens.ToArray()

type private Parser(tokens: Token array) =
    let mutable pos = 0

    let peek () = tokens.[pos]
    let consume () = let t = tokens.[pos] in pos <- pos + 1; t
    let expect (expected: Token) (msg: string) =
        if peek () = expected then pos <- pos + 1
        else syntaxError<unit> msg

    let parseAxisName name =
        match name with
        | "child" -> Child
        | "descendant" -> Descendant
        | "parent" -> Parent
        | "ancestor" -> Ancestor
        | "following-sibling" -> FollowingSibling
        | "preceding-sibling" -> PrecedingSibling
        | "following" -> Following
        | "preceding" -> Preceding
        | "attribute" -> Attribute
        | "namespace" -> Namespace
        | "self" -> Self
        | "descendant-or-self" -> DescendantOrSelf
        | "ancestor-or-self" -> AncestorOrSelf
        | _ -> syntaxError<Axis> ("Unknown axis '" + name + "'")

    let rec parseNodeTest () =
        match consume () with
        | TokStar -> Wildcard
        | TokPrefixStar pfx -> PrefixWildcard pfx
        | TokName (pfx, loc) -> NameTest (pfx, loc)
        | TokNodeType nt ->
            expect TokLParen ("Expected '(' after '" + nt + "'")
            let result =
                match nt with
                | "node" -> NodeTypeAny
                | "text" -> NodeTypeText
                | "comment" -> NodeTypeComment
                | "processing-instruction" ->
                    match peek () with
                    | TokLiteral target ->
                        consume () |> ignore
                        NodeTypePI (Some target)
                    | _ -> NodeTypePI None
                | _ -> syntaxError<NodeTest> ("Unknown node test '" + nt + "'")
            expect TokRParen ("Expected ')' after node test '" + nt + "'")
            result
        | _ -> syntaxError<NodeTest> "Expected node test"

    and parsePredicates () =
        let preds = ResizeArray<Expr>()
        while peek () = TokLBracket do
            consume () |> ignore
            preds.Add(parseExpr ())
            expect TokRBracket "Expected ']' after predicate"
        preds |> Seq.toList

    and canStartStep () =
        match peek () with
        | TokDot | TokDotDot | TokAt | TokAxis _ | TokStar | TokPrefixStar _ | TokName _ | TokNodeType _ -> true
        | _ -> false

    and parseStep () : Step =
        match peek () with
        | TokDot ->
            consume () |> ignore
            { Axis = Self; Test = NodeTypeAny; Predicates = [] }
        | TokDotDot ->
            consume () |> ignore
            { Axis = Parent; Test = NodeTypeAny; Predicates = [] }
        | TokAt ->
            consume () |> ignore
            let test = parseNodeTest ()
            let preds = parsePredicates ()
            { Axis = Attribute; Test = test; Predicates = preds }
        | TokAxis axisName ->
            consume () |> ignore
            expect TokColonColon "Expected '::' after axis name"
            let axis = parseAxisName axisName
            let test = parseNodeTest ()
            let preds = parsePredicates ()
            { Axis = axis; Test = test; Predicates = preds }
        | _ ->
            let test = parseNodeTest ()
            let preds = parsePredicates ()
            { Axis = Child; Test = test; Predicates = preds }

    and parseRelativeSteps () : Step list =
        let steps = ResizeArray<Step>()
        steps.Add(parseStep ())
        while peek () = TokSlash || peek () = TokSlashSlash do
            let isDesc = (consume () = TokSlashSlash)
            if isDesc then
                steps.Add { Axis = DescendantOrSelf; Test = NodeTypeAny; Predicates = [] }
            steps.Add(parseStep ())
        steps |> Seq.toList

    and parseLocationPath () : Expr =
        match peek () with
        | TokSlash ->
            consume () |> ignore
            if canStartStep () then
                LocationPath (true, parseRelativeSteps ())
            else
                LocationPath (true, [])
        | TokSlashSlash ->
            consume () |> ignore
            let steps = { Axis = DescendantOrSelf; Test = NodeTypeAny; Predicates = [] } :: parseRelativeSteps ()
            LocationPath (true, steps)
        | _ ->
            LocationPath (false, parseRelativeSteps ())

    and parsePrimary () : Expr =
        match peek () with
        | TokLParen ->
            consume () |> ignore
            let inner = parseExpr ()
            expect TokRParen "Expected ')'"
            inner
        | TokLiteral s -> consume () |> ignore; LiteralExpr s
        | TokNumber n -> consume () |> ignore; NumberExpr n
        | TokVar (pfx, loc) -> consume () |> ignore; VariableExpr (pfx, loc)
        | TokFunc (pfx, loc) ->
            consume () |> ignore
            expect TokLParen "Expected '(' after function name"
            let args = ResizeArray<Expr>()
            if peek () <> TokRParen then
                args.Add(parseExpr ())
                while peek () = TokComma do
                    consume () |> ignore
                    args.Add(parseExpr ())
            expect TokRParen "Expected ')' after function arguments"
            FunctionCall (pfx, loc, args |> Seq.toList)
        | _ -> syntaxError<Expr> "Unexpected token in primary expression"

    and parseFilterExpr () : Expr =
        let primary = parsePrimary ()
        let preds = parsePredicates ()
        if preds.IsEmpty then primary else FilterExpr (primary, preds)

    and parsePathExpr () : Expr =
        match peek () with
        | TokSlash | TokSlashSlash | TokDot | TokDotDot | TokAt | TokAxis _
        | TokStar | TokPrefixStar _ | TokName _ | TokNodeType _ ->
            parseLocationPath ()
        | _ ->
            let filter = parseFilterExpr ()
            match peek () with
            | TokSlash ->
                consume () |> ignore
                PathExpr (filter, parseRelativeSteps ())
            | TokSlashSlash ->
                consume () |> ignore
                let steps = { Axis = DescendantOrSelf; Test = NodeTypeAny; Predicates = [] } :: parseRelativeSteps ()
                PathExpr (filter, steps)
            | _ -> filter

    and parseUnion () : Expr =
        let mutable left = parsePathExpr ()
        while peek () = TokPipe do
            consume () |> ignore
            left <- UnionExpr (left, parsePathExpr ())
        left

    and parseUnary () : Expr =
        if peek () = TokMinus then
            consume () |> ignore
            NegExpr (parseUnary ())
        else
            parseUnion ()

    and parseMultiplicative () : Expr =
        let mutable left = parseUnary ()
        let mutable loop = true
        while loop do
            match peek () with
            | TokStar -> consume () |> ignore; left <- MulExpr (Times, left, parseUnary ())
            | TokOpDiv -> consume () |> ignore; left <- MulExpr (Div, left, parseUnary ())
            | TokOpMod -> consume () |> ignore; left <- MulExpr (Mod, left, parseUnary ())
            | _ -> loop <- false
        left

    and parseAdditive () : Expr =
        let mutable left = parseMultiplicative ()
        let mutable loop = true
        while loop do
            match peek () with
            | TokPlus -> consume () |> ignore; left <- AddExpr (Plus, left, parseMultiplicative ())
            | TokMinus -> consume () |> ignore; left <- AddExpr (Minus, left, parseMultiplicative ())
            | _ -> loop <- false
        left

    and parseRelational () : Expr =
        let mutable left = parseAdditive ()
        let mutable loop = true
        while loop do
            match peek () with
            | TokLt -> consume () |> ignore; left <- RelExpr (Lt, left, parseAdditive ())
            | TokLe -> consume () |> ignore; left <- RelExpr (Le, left, parseAdditive ())
            | TokGt -> consume () |> ignore; left <- RelExpr (Gt, left, parseAdditive ())
            | TokGe -> consume () |> ignore; left <- RelExpr (Ge, left, parseAdditive ())
            | _ -> loop <- false
        left

    and parseEquality () : Expr =
        let mutable left = parseRelational ()
        let mutable loop = true
        while loop do
            match peek () with
            | TokEq -> consume () |> ignore; left <- EqExpr (Eq, left, parseRelational ())
            | TokNeq -> consume () |> ignore; left <- EqExpr (Neq, left, parseRelational ())
            | _ -> loop <- false
        left

    and parseAnd () : Expr =
        let mutable left = parseEquality ()
        while peek () = TokOpAnd do
            consume () |> ignore
            left <- And (left, parseEquality ())
        left

    and parseOr () : Expr =
        let mutable left = parseAnd ()
        while peek () = TokOpOr do
            consume () |> ignore
            left <- Or (left, parseAnd ())
        left

    and parseExpr () : Expr = parseOr ()

    member _.Parse() =
        let expr = parseExpr ()
        if peek () <> TokEof then syntaxError<unit> "Unexpected trailing tokens"
        expr

// ---- Namespace resolution --------------------------------------------------------------------

let private resolvePrefix (resolver: JsValue) (prefix: string) : string option =
    if prefix = "xml" then Some xmlNamespace
    elif JsInterop.isNullOrUndefined resolver then
        namespaceError<string option> ("Unable to resolve namespace prefix '" + prefix + "'")
    else
        let resolved =
            if JsInterop.isCallable resolver then
                Binding.callWith resolver (JsInterop.undefined ()) [ JsInterop.ofString prefix ]
            else
                let fn = JsInterop.get resolver "lookupNamespaceURI"
                if JsInterop.isCallable fn then
                    Binding.callWith fn resolver [ JsInterop.ofString prefix ]
                else
                    Binding.typeError<JsValue> "Invalid XPathNSResolver"
        if JsInterop.isNullOrUndefined resolved then
            namespaceError<string option> ("Unable to resolve namespace prefix '" + prefix + "'")
        else
            let s = Binding.toDOMString resolved
            if s = "" then None else Some s

let rec private validateStepNamespaces (resolver: JsValue) (step: Step) =
    match step.Test with
    | PrefixWildcard pfx -> resolvePrefix resolver pfx |> ignore
    | NameTest (Some pfx, _) -> resolvePrefix resolver pfx |> ignore
    | _ -> ()
    for pred in step.Predicates do
        validateExprNamespaces resolver pred

and private validateExprNamespaces (resolver: JsValue) (expr: Expr) =
    match expr with
    | Or (a, b) | And (a, b) | UnionExpr (a, b)
    | EqExpr (_, a, b) | RelExpr (_, a, b) | AddExpr (_, a, b) | MulExpr (_, a, b) ->
        validateExprNamespaces resolver a
        validateExprNamespaces resolver b
    | NegExpr a -> validateExprNamespaces resolver a
    | FilterExpr (a, preds) ->
        validateExprNamespaces resolver a
        for p in preds do validateExprNamespaces resolver p
    | PathExpr (a, steps) ->
        validateExprNamespaces resolver a
        for s in steps do validateStepNamespaces resolver s
    | LocationPath (_, steps) ->
        for s in steps do validateStepNamespaces resolver s
    | FunctionCall (Some pfx, _, args) ->
        resolvePrefix resolver pfx |> ignore
        for a in args do validateExprNamespaces resolver a
    | FunctionCall (None, _, args) ->
        for a in args do validateExprNamespaces resolver a
    | VariableExpr (Some pfx, _) -> resolvePrefix resolver pfx |> ignore
    | VariableExpr (None, _) | LiteralExpr _ | NumberExpr _ -> ()

// ---- XPath 1.0 Value representation & conversions -------------------------------------------

type private XValue =
    | VNodeSet of XNode list
    | VBoolean of bool
    | VNumber of float
    | VString of string

let private xNumberToString (n: float) : string =
    if Double.IsNaN n then "NaN"
    elif n = 0.0 then "0"
    elif Double.IsPositiveInfinity n then "Infinity"
    elif Double.IsNegativeInfinity n then "-Infinity"
    elif n = Math.Truncate n && Math.Abs n < 9007199254740992.0 then
        string (int64 n)
    else
        string n

let private xToString (v: XValue) : string =
    match v with
    | VString s -> s
    | VNodeSet [] -> ""
    | VNodeSet (first :: _) -> xStringValue first
    | VBoolean true -> "true"
    | VBoolean false -> "false"
    | VNumber n -> xNumberToString n

let private xToNumber (v: XValue) : float =
    match v with
    | VNumber n -> n
    | VBoolean true -> 1.0
    | VBoolean false -> 0.0
    | VString s -> parseXPathFloat s
    | VNodeSet _ as ns -> parseXPathFloat (xToString ns)

let private xToBoolean (v: XValue) : bool =
    match v with
    | VBoolean b -> b
    | VNumber n -> not (Double.IsNaN n) && n <> 0.0
    | VString s -> s.Length > 0
    | VNodeSet ns -> not ns.IsEmpty

let private xRound (n: float) : float =
    if Double.IsNaN n || Double.IsInfinity n || n = 0.0 then n
    else
        let r = Math.Floor(n + 0.5)
        if r = 0.0 && n < 0.0 then -0.0 else r

// ---- XPath 1.0 Evaluator ---------------------------------------------------------------------

type private EvalCtx = {
    Node: XNode
    Position: int
    Size: int
}

let private matchesAttrTest (resolver: JsValue) (ownerOpt: DomNode option) (attrId: AttributeName) (htmlDoc: bool) (test: NodeTest) : bool =
    match test with
    | Wildcard | NodeTypeAny -> true
    | NodeTypeText | NodeTypeComment | NodeTypePI _ -> false
    | PrefixWildcard pfx -> attrId.Namespace = resolvePrefix resolver pfx
    | NameTest (Some pfx, local) ->
        attrId.Namespace = resolvePrefix resolver pfx && attrId.Local = local
    | NameTest (None, local) ->
        attrId.Namespace.IsNone &&
        (match ownerOpt with
         | Some owner when htmlDoc && isHtmlElement owner ->
             attrId.Local.ToLowerInvariant() = local.ToLowerInvariant()
         | _ -> attrId.Local = local)

let private matchesNodeTest (resolver: JsValue) (axis: Axis) (test: NodeTest) (htmlDoc: bool) (candidate: XNode) : bool =
    match axis, candidate with
    | Attribute, Attr (owner, _, attrId) ->
        matchesAttrTest resolver (Some owner) attrId htmlDoc test
    | Attribute, DetachedAttr a ->
        matchesAttrTest resolver a.Element a.Name htmlDoc test
    | Attribute, Dom _ -> false
    | Namespace, _ -> false
    | _, (Attr _ | DetachedAttr _) ->
        match test with
        | NodeTypeAny -> true
        | _ -> false
    | _, Dom node ->
        let kind = nodeKind node
        match test with
        | NodeTypeAny -> kind <> 10
        | NodeTypeText -> kind = 3 || kind = 4
        | NodeTypeComment -> kind = 8
        | NodeTypePI None -> kind = 7
        | NodeTypePI (Some t) -> kind = 7 && localNameOf node = t
        | Wildcard -> isTreeElement node
        | PrefixWildcard pfx ->
            isTreeElement node && node.namespaceUri = resolvePrefix resolver pfx
        | NameTest (Some pfx, local) ->
            isTreeElement node &&
            node.namespaceUri = resolvePrefix resolver pfx &&
            localNameOf node = local
        | NameTest (None, local) ->
            if not (isTreeElement node) then false
            elif htmlDoc then
                if isHtmlElement node then
                    (localNameOf node).ToLowerInvariant() = local.ToLowerInvariant()
                else
                    node.namespaceUri.IsNone && localNameOf node = local
            else
                node.namespaceUri.IsNone && localNameOf node = local

let private collectDescendants (node: DomNode) (includeSelf: bool) : XNode list =
    let acc = ResizeArray<XNode>()
    let rec walk (cur: DomNode) =
        for c in cur.children do
            if nodeKind c <> 10 && not (isShadowRoot c) then
                acc.Add(Dom c)
                walk c
    if includeSelf then acc.Add(Dom node)
    walk node
    acc |> Seq.toList

let private axisCandidates (axis: Axis) (node: XNode) : XNode list * bool =
    match axis with
    | Self -> [ node ], false
    | Parent ->
        match xTreeParent node with
        | Some p -> [ Dom p ], false
        | None -> [], false
    | Attribute -> xAttributes node, false
    | Namespace -> [], false
    | Child ->
        match node with
        | Dom n -> xChildren n |> List.map Dom, false
        | _ -> [], false
    | Descendant ->
        match node with
        | Dom n -> collectDescendants n false, false
        | _ -> [], false
    | DescendantOrSelf ->
        match node with
        | Dom n -> collectDescendants n true, false
        | _ -> [ node ], false
    | Ancestor | AncestorOrSelf ->
        let acc = ResizeArray<XNode>()
        if axis = AncestorOrSelf then acc.Add node
        let mutable cur = xTreeParent node
        while cur.IsSome do
            acc.Add(Dom cur.Value)
            cur <- treeParent cur.Value
        acc |> Seq.toList, true
    | FollowingSibling ->
        match node with
        | Dom n when not (isShadowRoot n) ->
            let acc = ResizeArray<XNode>()
            let mutable sib = n.nextSibling
            while sib.IsSome do
                if nodeKind sib.Value <> 10 && not (isShadowRoot sib.Value) then
                    acc.Add(Dom sib.Value)
                sib <- sib.Value.nextSibling
            acc |> Seq.toList, false
        | _ -> [], false
    | PrecedingSibling ->
        match node with
        | Dom n when not (isShadowRoot n) ->
            let acc = ResizeArray<XNode>()
            let mutable sib = n.previousSibling
            while sib.IsSome do
                if nodeKind sib.Value <> 10 && not (isShadowRoot sib.Value) then
                    acc.Add(Dom sib.Value)
                sib <- sib.Value.previousSibling
            acc |> Seq.toList, true
        | _ -> [], false
    | Following ->
        let anchor = match node with Attr (o, _, _) -> Some o | Dom n -> Some n | DetachedAttr _ -> None
        match anchor with
        | None -> [], false
        | Some startNode ->
            let acc = ResizeArray<XNode>()
            let mutable cur = Some startNode
            while cur.IsSome do
                let n = cur.Value
                let mutable sib = n.nextSibling
                while sib.IsSome do
                    if nodeKind sib.Value <> 10 && not (isShadowRoot sib.Value) then
                        acc.AddRange(collectDescendants sib.Value true)
                    sib <- sib.Value.nextSibling
                cur <- treeParent n
            acc |> Seq.toList, false
    | Preceding ->
        let anchor = match node with Attr (o, _, _) -> Some o | Dom n -> Some n | DetachedAttr _ -> None
        match anchor with
        | None -> [], true
        | Some startNode ->
            let acc = ResizeArray<XNode>()
            let mutable cur = Some startNode
            while cur.IsSome do
                let n = cur.Value
                let mutable sib = n.previousSibling
                while sib.IsSome do
                    if nodeKind sib.Value <> 10 && not (isShadowRoot sib.Value) then
                        let sub = collectDescendants sib.Value true
                        for i in sub.Length - 1 .. -1 .. 0 do
                            acc.Add sub.[i]
                    sib <- sib.Value.previousSibling
                cur <- treeParent n
            acc |> Seq.toList, true

let private evalEqOp (op: EqOp) (a: XValue) (b: XValue) : bool =
    let neg res = match op with Eq -> res | Neq -> not res
    let cmpStr (x: string) (y: string) = match op with Eq -> x = y | Neq -> x <> y
    let cmpNum (x: float) (y: float) = match op with Eq -> x = y | Neq -> x <> y
    match a, b with
    | VNodeSet ns1, VNodeSet ns2 ->
        let s2 = ns2 |> List.map xStringValue
        ns1 |> List.exists (fun n1 ->
            let s1 = xStringValue n1
            s2 |> List.exists (cmpStr s1))
    | VNodeSet ns, VBoolean bv | VBoolean bv, VNodeSet ns ->
        neg ((not ns.IsEmpty) = bv)
    | VNodeSet ns, VNumber nv | VNumber nv, VNodeSet ns ->
        ns |> List.exists (fun n -> cmpNum (parseXPathFloat (xStringValue n)) nv)
    | VNodeSet ns, VString sv | VString sv, VNodeSet ns ->
        ns |> List.exists (fun n -> cmpStr (xStringValue n) sv)
    | VBoolean _, _ | _, VBoolean _ -> neg (xToBoolean a = xToBoolean b)
    | VNumber _, _ | _, VNumber _ -> cmpNum (xToNumber a) (xToNumber b)
    | _ -> cmpStr (xToString a) (xToString b)

let private evalRelOp (op: RelOp) (a: XValue) (b: XValue) : bool =
    let cmp (x: float) (y: float) =
        match op with
        | Lt -> x < y
        | Le -> x <= y
        | Gt -> x > y
        | Ge -> x >= y
    match a, b with
    | VNodeSet ns1, VNodeSet ns2 ->
        let nums2 = ns2 |> List.map (xStringValue >> parseXPathFloat)
        ns1 |> List.exists (fun n1 ->
            let x = parseXPathFloat (xStringValue n1)
            nums2 |> List.exists (cmp x))
    | VNodeSet ns, other ->
        let y = xToNumber other
        ns |> List.exists (fun n -> cmp (parseXPathFloat (xStringValue n)) y)
    | other, VNodeSet ns ->
        let x = xToNumber other
        ns |> List.exists (fun n -> cmp x (parseXPathFloat (xStringValue n)))
    | _ -> cmp (xToNumber a) (xToNumber b)

let private splitWs (s: string) : string list =
    let res = ResizeArray<string>()
    let mutable i = 0
    while i < s.Length do
        while i < s.Length && isWs s.[i] do i <- i + 1
        let start = i
        while i < s.Length && not (isWs s.[i]) do i <- i + 1
        if i > start then res.Add(s.Substring(start, i - start))
    res |> Seq.toList

let private normalizeSpace (s: string) : string =
    String.concat " " (splitWs s)

let private findElementsByIds (root: XNode) (ids: string list) : XNode list =
    if ids.IsEmpty then []
    else
        let idSet = HashSet<string>()
        for id in ids do idSet.Add id |> ignore
        let res = ResizeArray<XNode>()
        let rec walk (cur: DomNode) =
            if isTreeElement cur then
                match getAttribute cur "id" with
                | Some v when idSet.Contains v -> res.Add(Dom cur)
                | _ -> ()
            for c in cur.children do
                if nodeKind c <> 10 && not (isShadowRoot c) then walk c
        match root with
        | Dom r -> walk r
        | Attr (o, _, _) -> walk (match xTreeRoot (Dom o) with Dom r -> r | _ -> o)
        | DetachedAttr _ -> ()
        res |> Seq.toList

let rec private evalExpr (resolver: JsValue) (htmlDoc: bool) (ctx: EvalCtx) (expr: Expr) : XValue =
    let eval = evalExpr resolver htmlDoc ctx
    match expr with
    | LiteralExpr s -> VString s
    | NumberExpr n -> VNumber n
    | VariableExpr _ -> Binding.throwDomException<XValue> "SyntaxError" "XPath variables are not supported"
    | Or (a, b) -> VBoolean (xToBoolean (eval a) || xToBoolean (eval b))
    | And (a, b) -> VBoolean (xToBoolean (eval a) && xToBoolean (eval b))
    | EqExpr (op, a, b) -> VBoolean (evalEqOp op (eval a) (eval b))
    | RelExpr (op, a, b) -> VBoolean (evalRelOp op (eval a) (eval b))
    | AddExpr (op, a, b) ->
        let x, y = xToNumber (eval a), xToNumber (eval b)
        VNumber (match op with Plus -> x + y | Minus -> x - y)
    | MulExpr (op, a, b) ->
        let x, y = xToNumber (eval a), xToNumber (eval b)
        VNumber (match op with Times -> x * y | Div -> x / y | Mod -> x % y)
    | NegExpr a -> VNumber -(xToNumber (eval a))
    | UnionExpr (a, b) ->
        match eval a, eval b with
        | VNodeSet ns1, VNodeSet ns2 -> VNodeSet (normalizeNodeSet (ns1 @ ns2))
        | _ -> Binding.typeError<XValue> "Union operator requires node-set operands"
    | FilterExpr (primary, preds) ->
        match eval primary with
        | VNodeSet ns -> VNodeSet (filterPredicates resolver htmlDoc ns preds)
        | _ -> Binding.typeError<XValue> "Filter predicates require a node-set"
    | PathExpr (filterExpr, steps) ->
        match eval filterExpr with
        | VNodeSet ns -> VNodeSet (evalSteps resolver htmlDoc ns steps)
        | _ -> Binding.typeError<XValue> "Path expression requires a node-set"
    | LocationPath (isAbsolute, steps) ->
        let start = if isAbsolute then [ xTreeRoot ctx.Node ] else [ ctx.Node ]
        VNodeSet (evalSteps resolver htmlDoc start steps)
    | FunctionCall (pfx, name, args) -> evalFunc resolver htmlDoc ctx pfx name args

and private filterPredicates (resolver: JsValue) (htmlDoc: bool) (nodes: XNode list) (preds: Expr list) : XNode list =
    let mutable current = nodes
    for pred in preds do
        if not current.IsEmpty then
            let size = current.Length
            let kept = ResizeArray<XNode>()
            current |> List.iteri (fun idx node ->
                let ctx = { Node = node; Position = idx + 1; Size = size }
                let value = evalExpr resolver htmlDoc ctx pred
                let pass =
                    match value with
                    | VNumber n -> n = float (idx + 1)
                    | _ -> xToBoolean value
                if pass then kept.Add node)
            current <- kept |> Seq.toList
    current

and private evalSteps (resolver: JsValue) (htmlDoc: bool) (startNodes: XNode list) (steps: Step list) : XNode list =
    let mutable current = startNodes
    for step in steps do
        if not current.IsEmpty then
            let nextAll = ResizeArray<XNode>()
            for node in current do
                let raw, isReverse = axisCandidates step.Axis node
                let matched =
                    raw |> List.filter (matchesNodeTest resolver step.Axis step.Test htmlDoc)
                let filtered =
                    if step.Predicates.IsEmpty then matched
                    else
                        let res = filterPredicates resolver htmlDoc matched step.Predicates
                        if isReverse then List.rev res else res
                nextAll.AddRange filtered
            current <- normalizeNodeSet (nextAll |> Seq.toList)
    current

and private evalFunc (resolver: JsValue) (htmlDoc: bool) (ctx: EvalCtx) (pfx: string option) (name: string) (args: Expr list) : XValue =
    if pfx.IsSome then syntaxError<unit> ("Unknown function '" + pfx.Value + ":" + name + "'")
    let need (minArgs: int) (maxArgs: int) =
        if args.Length < minArgs || args.Length > maxArgs then
            syntaxError<unit> ("Wrong number of arguments to '" + name + "'")
    let evalArg idx = evalExpr resolver htmlDoc ctx args.[idx]
    let optNodeSetArg () =
        match args with
        | [] -> [ ctx.Node ]
        | [ a ] ->
            match evalExpr resolver htmlDoc ctx a with
            | VNodeSet ns -> ns
            | _ -> syntaxError<XNode list> ("'" + name + "' expects a node-set argument")
        | _ -> syntaxError<XNode list> ("Wrong number of arguments to '" + name + "'")
    match name with
    | "last" -> need 0 0; VNumber (float ctx.Size)
    | "position" -> need 0 0; VNumber (float ctx.Position)
    | "count" ->
        need 1 1
        match evalArg 0 with
        | VNodeSet ns -> VNumber (float ns.Length)
        | _ -> syntaxError<XValue> "'count' expects a node-set"
    | "id" ->
        need 1 1
        let idList =
            match evalArg 0 with
            | VNodeSet ns -> ns |> List.collect (xStringValue >> splitWs)
            | other -> splitWs (xToString other)
        VNodeSet (findElementsByIds (xTreeRoot ctx.Node) idList)
    | "local-name" ->
        need 0 1
        match optNodeSetArg () with
        | [] -> VString ""
        | first :: _ -> VString (xLocalName first)
    | "namespace-uri" ->
        need 0 1
        match optNodeSetArg () with
        | [] -> VString ""
        | first :: _ -> VString (xNamespaceUri first)
    | "name" ->
        need 0 1
        match optNodeSetArg () with
        | [] -> VString ""
        | first :: _ -> VString (xNodeName first)
    | "string" ->
        need 0 1
        if args.IsEmpty then VString (xStringValue ctx.Node)
        else VString (xToString (evalArg 0))
    | "concat" ->
        if args.Length < 2 then syntaxError<unit> "'concat' requires at least 2 arguments"
        let sb = StringBuilder()
        for a in args do
            sb.Append(xToString (evalExpr resolver htmlDoc ctx a)) |> ignore
        VString (sb.ToString())
    | "starts-with" ->
        need 2 2
        let s1 = xToString (evalArg 0)
        let s2 = xToString (evalArg 1)
        VBoolean (s1.StartsWith(s2))
    | "contains" ->
        need 2 2
        let s1 = xToString (evalArg 0)
        let s2 = xToString (evalArg 1)
        VBoolean (s1.IndexOf(s2) >= 0)
    | "substring-before" ->
        need 2 2
        let s1 = xToString (evalArg 0)
        let s2 = xToString (evalArg 1)
        let idx = s1.IndexOf(s2)
        VString (if idx < 0 then "" else s1.Substring(0, idx))
    | "substring-after" ->
        need 2 2
        let s1 = xToString (evalArg 0)
        let s2 = xToString (evalArg 1)
        if s2.Length = 0 then VString s1
        else
            let idx = s1.IndexOf(s2)
            VString (if idx < 0 then "" else s1.Substring(idx + s2.Length))
    | "substring" ->
        need 2 3
        let s = xToString (evalArg 0)
        let startNum = xRound (xToNumber (evalArg 1))
        if Double.IsNaN startNum then VString ""
        elif args.Length = 2 then
            let startIdx = if Double.IsNegativeInfinity startNum then 0 else int startNum - 1
            if startIdx >= s.Length then VString ""
            else VString (s.Substring(max 0 startIdx))
        else
            let lenNum = xRound (xToNumber (evalArg 2))
            if Double.IsNaN lenNum then VString ""
            else
                let startPos = startNum
                let endPos = startNum + lenNum
                if Double.IsNaN endPos then VString ""
                else
                    let i0 = if Double.IsNegativeInfinity startPos then 0 else max 0 (int startPos - 1)
                    let i1 =
                        if Double.IsPositiveInfinity endPos then s.Length
                        elif Double.IsNegativeInfinity endPos then 0
                        else min s.Length (max 0 (int endPos - 1))
                    if i1 <= i0 || i0 >= s.Length then VString ""
                    else VString (s.Substring(i0, i1 - i0))
    | "string-length" ->
        need 0 1
        let s = if args.IsEmpty then xStringValue ctx.Node else xToString (evalArg 0)
        VNumber (float s.Length)
    | "normalize-space" ->
        need 0 1
        let s = if args.IsEmpty then xStringValue ctx.Node else xToString (evalArg 0)
        VString (normalizeSpace s)
    | "translate" ->
        need 3 3
        let s = xToString (evalArg 0)
        let src = xToString (evalArg 1)
        let dst = xToString (evalArg 2)
        let sb = StringBuilder(s.Length)
        for ch in s do
            let idx = src.IndexOf ch
            if idx < 0 then sb.Append ch |> ignore
            elif idx < dst.Length then sb.Append dst.[idx] |> ignore
        VString (sb.ToString())
    | "boolean" ->
        need 1 1
        VBoolean (xToBoolean (evalArg 0))
    | "not" ->
        need 1 1
        VBoolean (not (xToBoolean (evalArg 0)))
    | "true" -> need 0 0; VBoolean true
    | "false" -> need 0 0; VBoolean false
    | "lang" ->
        need 1 1
        let target = xToString (evalArg 0)
        let mutable cur =
            match ctx.Node with
            | Dom n -> Some n
            | Attr (o, _, _) -> Some o
            | DetachedAttr _ -> None
        let mutable foundLang : string option = None
        while cur.IsSome && foundLang.IsNone do
            let n = cur.Value
            if isTreeElement n then
                match getAttribute n "xml:lang" with
                | Some l -> foundLang <- Some l
                | None ->
                    match getAttribute n "lang" with
                    | Some l -> foundLang <- Some l
                    | None -> ()
            cur <- treeParent n
        match foundLang with
        | None -> VBoolean false
        | Some l ->
            let ll = l.ToLowerInvariant()
            let tl = target.ToLowerInvariant()
            let matches =
                ll = tl ||
                (ll.Length > tl.Length && ll.StartsWith(tl) && ll.[tl.Length] = '-')
            VBoolean matches
    | "number" ->
        need 0 1
        if args.IsEmpty then VNumber (parseXPathFloat (xStringValue ctx.Node))
        else VNumber (xToNumber (evalArg 0))
    | "sum" ->
        need 1 1
        match evalArg 0 with
        | VNodeSet ns ->
            let mutable total = 0.0
            for n in ns do total <- total + parseXPathFloat (xStringValue n)
            VNumber total
        | _ -> syntaxError<XValue> "'sum' expects a node-set"
    | "floor" ->
        need 1 1
        VNumber (Math.Floor(xToNumber (evalArg 0)))
    | "ceiling" ->
        need 1 1
        VNumber (Math.Ceiling(xToNumber (evalArg 0)))
    | "round" ->
        need 1 1
        VNumber (xRound (xToNumber (evalArg 0)))
    | _ -> syntaxError<XValue> ("Unknown XPath function '" + name + "'")

// ---- DOM binding state & API installation ----------------------------------------------------

[<SharedJsObject>]
type private XPathEvaluatorState = { Marker: unit }

[<SharedJsObject>]
type private XPathExpressionState = {
    Ast: Expr
    Resolver: JsValue
}

[<SharedJsObject>]
type private XPathResultState = {
    mutable ResultType: int
    mutable NumberValue: float
    mutable StringValue: string
    mutable BooleanValue: bool
    mutable Nodes: XNode array
    mutable Cursor: int
}

let private requireXPathResult (this: JsValue) =
    Binding.receiverOf "XPathResult" (JsInterop.tryShared<XPathResultState>) this

let private requireXPathExpression (this: JsValue) =
    Binding.receiverOf "XPathExpression" (JsInterop.tryShared<XPathExpressionState>) this

let private requireXPathEvaluator (this: JsValue) =
    Binding.receiverOf "XPathEvaluator" (JsInterop.tryShared<XPathEvaluatorState>) this

let private contextXNodeOf (value: JsValue) : XNode =
    match JsInterop.tryShared<DomNode> value with
    | Some node -> Dom node
    | None ->
        match JsInterop.tryShared<Attributes.AttrState> value with
        | Some attr -> unwrapAttrStateValue attr
        | None -> Binding.typeError<XNode> "parameter 1 is not of type 'Node'."

let private compileExpression (exprStr: string) (resolver: JsValue) : XPathExpressionState =
    let tokens = tokenize exprStr
    let ast = Parser(tokens).Parse()
    validateExprNamespaces resolver ast
    { Ast = ast; Resolver = resolver }

let private evaluateCompiled (compiled: XPathExpressionState) (contextVal: JsValue) (requestedType: int) (reuseResult: JsValue) : JsValue =
    if requestedType < ANY_TYPE || requestedType > FIRST_ORDERED_NODE_TYPE then
        Binding.throwDomException<unit> "NotSupportedError" ("The requested XPathResult type " + string requestedType + " is not supported.")
    let contextXNode = contextXNodeOf contextVal
    let htmlDoc = isHtmlDoc (xOwnerDocument contextXNode)
    let rawValue = evalExpr compiled.Resolver htmlDoc { Node = contextXNode; Position = 1; Size = 1 } compiled.Ast
    let resolvedType =
        if requestedType <> ANY_TYPE then requestedType
        else
            match rawValue with
            | VNumber _ -> NUMBER_TYPE
            | VString _ -> STRING_TYPE
            | VBoolean _ -> BOOLEAN_TYPE
            | VNodeSet _ -> UNORDERED_NODE_ITERATOR_TYPE
    let state =
        match JsInterop.tryShared<XPathResultState> reuseResult with
        | Some existing -> existing
        | None ->
            let fresh =
                { ResultType = resolvedType
                  NumberValue = nan
                  StringValue = ""
                  BooleanValue = false
                  Nodes = [||]
                  Cursor = 0 }
            Binding.setPrototype (world ()).Realm (JsInterop.ofShared fresh) (prototypeNamed "XPathResult")
            fresh
    state.ResultType <- resolvedType
    state.Cursor <- 0
    match resolvedType with
    | NUMBER_TYPE ->
        state.NumberValue <- xToNumber rawValue
        state.StringValue <- ""
        state.BooleanValue <- false
        state.Nodes <- [||]
    | STRING_TYPE ->
        state.StringValue <- xToString rawValue
        state.NumberValue <- nan
        state.BooleanValue <- false
        state.Nodes <- [||]
    | BOOLEAN_TYPE ->
        state.BooleanValue <- xToBoolean rawValue
        state.NumberValue <- nan
        state.StringValue <- ""
        state.Nodes <- [||]
    | _ ->
        match rawValue with
        | VNodeSet ns ->
            state.Nodes <- ns |> List.toArray
            state.NumberValue <- nan
            state.StringValue <- ""
            state.BooleanValue <- false
        | _ ->
            Binding.throwDomException<unit> "TypeMismatchError" "The result of the expression is not a node-set."
    JsInterop.ofShared state

let install (_ctx: VmDom.Context) (realm: Binding.Realm) =
    let resultProto = Binding.defineInterface realm "XPathResult" None 0 None
    let constants =
        [ "ANY_TYPE", ANY_TYPE
          "NUMBER_TYPE", NUMBER_TYPE
          "STRING_TYPE", STRING_TYPE
          "BOOLEAN_TYPE", BOOLEAN_TYPE
          "UNORDERED_NODE_ITERATOR_TYPE", UNORDERED_NODE_ITERATOR_TYPE
          "ORDERED_NODE_ITERATOR_TYPE", ORDERED_NODE_ITERATOR_TYPE
          "UNORDERED_NODE_SNAPSHOT_TYPE", UNORDERED_NODE_SNAPSHOT_TYPE
          "ORDERED_NODE_SNAPSHOT_TYPE", ORDERED_NODE_SNAPSHOT_TYPE
          "ANY_UNORDERED_NODE_TYPE", ANY_UNORDERED_NODE_TYPE
          "FIRST_ORDERED_NODE_TYPE", FIRST_ORDERED_NODE_TYPE ]
    for name, value in constants do
        Binding.constant realm resultProto name (JsInterop.ofInt value)

    Binding.attribute realm resultProto "resultType" (fun this ->
        JsInterop.ofInt (requireXPathResult this).ResultType) None
    Binding.attribute realm resultProto "numberValue" (fun this ->
        let r = requireXPathResult this
        if r.ResultType <> NUMBER_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not NUMBER_TYPE."
        else JsInterop.ofNumber r.NumberValue) None
    Binding.attribute realm resultProto "stringValue" (fun this ->
        let r = requireXPathResult this
        if r.ResultType <> STRING_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not STRING_TYPE."
        else JsInterop.ofString r.StringValue) None
    Binding.attribute realm resultProto "booleanValue" (fun this ->
        let r = requireXPathResult this
        if r.ResultType <> BOOLEAN_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not BOOLEAN_TYPE."
        else JsInterop.ofBoolean r.BooleanValue) None
    Binding.attribute realm resultProto "singleNodeValue" (fun this ->
        let r = requireXPathResult this
        if r.ResultType <> ANY_UNORDERED_NODE_TYPE && r.ResultType <> FIRST_ORDERED_NODE_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not a single node type."
        elif r.Nodes.Length = 0 then JsInterop.nullValue ()
        else toJsNode r.Nodes.[0]) None
    Binding.attribute realm resultProto "invalidIteratorState" (fun this ->
        requireXPathResult this |> ignore
        JsInterop.ofBoolean false) None
    Binding.attribute realm resultProto "snapshotLength" (fun this ->
        let r = requireXPathResult this
        if r.ResultType <> UNORDERED_NODE_SNAPSHOT_TYPE && r.ResultType <> ORDERED_NODE_SNAPSHOT_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not a snapshot type."
        else JsInterop.ofInt r.Nodes.Length) None
    Binding.operation0 realm resultProto "iterateNext" 0 (fun this _ ->
        let r = requireXPathResult this
        if r.ResultType <> UNORDERED_NODE_ITERATOR_TYPE && r.ResultType <> ORDERED_NODE_ITERATOR_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not an iterator type."
        elif r.Cursor >= r.Nodes.Length then
            JsInterop.nullValue ()
        else
            let node = r.Nodes.[r.Cursor]
            r.Cursor <- r.Cursor + 1
            toJsNode node)
    Binding.operation1 realm resultProto "snapshotItem" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "XPathResult" "snapshotItem" 1 argc
        let r = requireXPathResult this
        if r.ResultType <> UNORDERED_NODE_SNAPSHOT_TYPE && r.ResultType <> ORDERED_NODE_SNAPSHOT_TYPE then
            Binding.throwDomException<JsValue> "TypeMismatchError" "The result type is not a snapshot type."
        else
            let idx = Binding.toUnsignedLong a0
            if idx < 0L || idx >= int64 r.Nodes.Length then JsInterop.nullValue ()
            else toJsNode r.Nodes.[int idx])

    let exprProto = Binding.defineInterface realm "XPathExpression" None 0 None
    Binding.operation3 realm exprProto "evaluate" 1 (fun this argc a0 a1 a2 ->
        Binding.requireArgumentCount "XPathExpression" "evaluate" 1 argc
        let compiled = requireXPathExpression this
        let reqType = if Binding.isUndefined a1 then ANY_TYPE else Binding.toUnsignedShort a1
        evaluateCompiled compiled a0 reqType a2)

    let evalProto =
        Binding.defineInterface realm "XPathEvaluator" None 0 (Some (fun this _args ->
            Binding.constructed realm this (JsInterop.ofShared { Marker = () })))

    let installEvaluatorMembers (proto: JsValue) (ifaceName: string) (requireReceiver: JsValue -> unit) =
        Binding.operation2 realm proto "createExpression" 1 (fun this argc a0 a1 ->
            Binding.requireArgumentCount ifaceName "createExpression" 1 argc
            requireReceiver this
            let expr = compileExpression (Binding.toDOMString a0) a1
            let obj = JsInterop.ofShared expr
            Binding.setPrototype realm obj exprProto
            obj)
        Binding.operation1 realm proto "createNSResolver" 1 (fun this argc a0 ->
            Binding.requireArgumentCount ifaceName "createNSResolver" 1 argc
            requireReceiver this
            contextXNodeOf a0 |> ignore
            a0)
        Binding.operation5 realm proto "evaluate" 2 (fun this argc a0 a1 a2 a3 a4 ->
            Binding.requireArgumentCount ifaceName "evaluate" 2 argc
            requireReceiver this
            let compiled = compileExpression (Binding.toDOMString a0) a2
            let reqType = if Binding.isUndefined a3 then ANY_TYPE else Binding.toUnsignedShort a3
            evaluateCompiled compiled a1 reqType a4)

    installEvaluatorMembers evalProto "XPathEvaluator" (fun this -> requireXPathEvaluator this |> ignore)

    let docProto = Binding.prototypeOf realm "Document"
    installEvaluatorMembers docProto "Document" (fun this ->
        Binding.receiver "Document" Browser.DomImpl.Document.is this |> ignore)

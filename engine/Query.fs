/// CSS selector parsing and matching for querySelector/querySelectorAll
module Browser.Query

open Browser.MutableDom

// --- Selector AST ---

type AttrOperator =
    | Exists                     // [disabled]
    | Equals                     // [type="text"]
    | Contains                   // [class~="active"]
    | StartsWith                 // [href^="https"]
    | EndsWith                   // [href$=".pdf"]
    | Substring                  // [href*="example"]

type AttrSelector = {
    Name: string
    Op: AttrOperator
    Value: string option
}

type PseudoClass =
    | FirstChild
    | LastChild
    | OnlyChild
    | Empty
    | NthChild of int                    // :nth-child(3)
    | NthChildFormula of int * int       // :nth-child(2n+1) → (2, 1)
    | Not of SimpleSelector list         // :not(.hidden)
    | FirstOfType
    | LastOfType
    | Root
    | Checked                            // :checked (checkedness, selectedness)
    | Modal                              // :modal (an element in the top layer)

and SimpleSelector =
    | Universal                           // *
    | Element of string                   // div
    | Class of string                     // .container
    | Id of string                        // #header
    | Attribute of AttrSelector           // [attr=value]
    | Pseudo of PseudoClass               // :first-child

type CombinatorType =
    | Descendant        // (space) div p
    | Child             // > div > p
    | NextSibling       // + div + p
    | SubsequentSibling // ~ div ~ p

type Selector =
    | Simple of SimpleSelector
    | Sequence of SimpleSelector list     // div.container#main
    | Combinator of Selector * CombinatorType * Selector

// --- Tokenizer ---

type Token =
    | Star              // *
    | Hash of string    // #id
    | Dot of string     // .class
    | Ident of string   // div
    | LBracket          // [
    | RBracket          // ]
    | Equals            // =
    | TildeEquals       // ~=
    | CaretEquals       // ^=
    | DollarEquals      // $=
    | StarEquals        // *=
    | Colon             // :
    | Greater           // >
    | Plus              // +
    | Tilde             // ~
    | Comma             // ,
    | LParen            // (
    | RParen            // )
    | String of string  // "value" or 'value'
    | Whitespace
    | EOF

let private isIdentStart c =
    System.Char.IsLetter c || c = '_' || c = '-'

let private isIdentChar c =
    System.Char.IsLetterOrDigit c || c = '_' || c = '-'

let private parseIdent (input: string) (start: int) : string * int =
    let mutable pos = start
    while pos < input.Length && isIdentChar input.[pos] do
        pos <- pos + 1
    (input.Substring(start, pos - start), pos)

let private parseString (input: string) (start: int) (quote: char) : string * int =
    let mutable pos = start + 1
    let mutable result = ""
    while pos < input.Length && input.[pos] <> quote do
        result <- result + string input.[pos]
        pos <- pos + 1
    if pos < input.Length then
        (result, pos + 1)  // Skip closing quote
    else
        (result, pos)

let tokenize (input: string) : Token list =
    let mutable pos = 0
    let mutable tokens = []

    while pos < input.Length do
        match input.[pos] with
        | '*' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- StarEquals :: tokens
            pos <- pos + 2

        | '*' ->
            tokens <- Star :: tokens
            pos <- pos + 1

        | '#' when pos + 1 < input.Length && isIdentStart input.[pos + 1] ->
            let (name, newPos) = parseIdent input (pos + 1)
            tokens <- Hash name :: tokens
            pos <- newPos

        | '.' when pos + 1 < input.Length && isIdentStart input.[pos + 1] ->
            let (name, newPos) = parseIdent input (pos + 1)
            tokens <- Dot name :: tokens
            pos <- newPos

        | '[' ->
            tokens <- LBracket :: tokens
            pos <- pos + 1

        | ']' ->
            tokens <- RBracket :: tokens
            pos <- pos + 1

        | '~' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- TildeEquals :: tokens
            pos <- pos + 2

        | '^' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- CaretEquals :: tokens
            pos <- pos + 2

        | '$' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- DollarEquals :: tokens
            pos <- pos + 2

        | '=' ->
            tokens <- Equals :: tokens
            pos <- pos + 1

        | ':' ->
            tokens <- Colon :: tokens
            pos <- pos + 1

        | '>' ->
            tokens <- Greater :: tokens
            pos <- pos + 1

        | '+' ->
            tokens <- Plus :: tokens
            pos <- pos + 1

        | '~' ->
            tokens <- Tilde :: tokens
            pos <- pos + 1

        | ',' ->
            tokens <- Comma :: tokens
            pos <- pos + 1

        | '(' ->
            tokens <- LParen :: tokens
            pos <- pos + 1

        | ')' ->
            tokens <- RParen :: tokens
            pos <- pos + 1

        | '"' ->
            let (str, newPos) = parseString input pos '"'
            tokens <- String str :: tokens
            pos <- newPos

        | '\'' ->
            let (str, newPos) = parseString input pos '\''
            tokens <- String str :: tokens
            pos <- newPos

        | ' ' | '\t' | '\n' | '\r' ->
            tokens <- Whitespace :: tokens
            pos <- pos + 1

        | c when isIdentStart c ->
            let (name, newPos) = parseIdent input pos
            tokens <- Ident name :: tokens
            pos <- newPos

        | _ ->
            pos <- pos + 1  // Skip unknown chars

    List.rev tokens

// --- Parser ---

/// Parse :nth-child(...) argument: number, odd, even, or An+B formula
let private parseNthArg (tokens: Token list) : (PseudoClass * Token list) option =
    let rec skipWs ts = match ts with Whitespace :: r -> skipWs r | _ -> ts
    let ts = skipWs tokens
    match ts with
    | Ident "odd" :: rest ->
        let rest = skipWs rest
        match rest with RParen :: r -> Some (NthChildFormula(2, 1), r) | _ -> None
    | Ident "even" :: rest ->
        let rest = skipWs rest
        match rest with RParen :: r -> Some (NthChildFormula(2, 0), r) | _ -> None
    | Ident "n" :: rest ->
        // bare "n" means 1n+0
        let rest = skipWs rest
        match rest with
        | Plus :: rest' ->
            let rest' = skipWs rest'
            match rest' with
            | Ident b :: rest'' when System.Int32.TryParse(b) |> fst ->
                let rest'' = skipWs rest''
                match rest'' with RParen :: r -> Some (NthChildFormula(1, int b), r) | _ -> None
            | _ -> match rest with RParen :: r -> Some (NthChildFormula(1, 0), r) | _ -> None
        | RParen :: r -> Some (NthChildFormula(1, 0), r)
        | _ -> None
    | _ ->
        // Try to parse a number, possibly followed by 'n'
        // Collect chars that look like a number or "n"
        let mutable numStr = ""
        let mutable remaining = ts
        // Check for minus sign
        match remaining with
        | Ident s :: rest when s.Length > 0 ->
            // Could be "2n+1", "3", "-2n+1", etc.
            let s = s
            let nPos = s.IndexOf('n')
            if nPos >= 0 then
                let aStr = if nPos = 0 then "1" else s.Substring(0, nPos)
                let a = try int aStr with _ -> 1
                let afterN = s.Substring(nPos + 1)
                let rest = skipWs rest
                if afterN.Length > 0 then
                    // e.g. "2n1" — unusual but try
                    let b = try int afterN with _ -> 0
                    match rest with RParen :: r -> Some (NthChildFormula(a, b), r) | _ -> None
                else
                    // Check for +B or -B after
                    match rest with
                    | Plus :: rest' ->
                        let rest' = skipWs rest'
                        match rest' with
                        | Ident b :: rest'' when System.Int32.TryParse(b) |> fst ->
                            let rest'' = skipWs rest''
                            match rest'' with RParen :: r -> Some (NthChildFormula(a, int b), r) | _ -> None
                        | _ -> match rest with RParen :: r -> Some (NthChildFormula(a, 0), r) | _ -> None
                    | RParen :: r -> Some (NthChildFormula(a, 0), r)
                    | _ -> None
            else
                // Just a number
                match System.Int32.TryParse(s) with
                | true, n ->
                    let rest = skipWs rest
                    match rest with RParen :: r -> Some (NthChild n, r) | _ -> None
                | _ -> None
        | _ -> None

/// Parse :not(...) argument as list of simple selectors
let rec private parseNotArg (tokens: Token list) : (SimpleSelector list * Token list) option =
    let rec skipWs ts = match ts with Whitespace :: r -> skipWs r | _ -> ts
    let rec loop acc ts =
        let ts = skipWs ts
        match ts with
        | RParen :: rest -> Some (List.rev acc, rest)
        | Comma :: rest -> loop acc rest
        | _ ->
            match parseSimpleSelectorInner ts with
            | Some (sel, rest) -> loop (sel :: acc) rest
            | None ->
                match ts with
                | RParen :: rest -> Some (List.rev acc, rest)
                | _ -> None
    loop [] tokens

and private parseSimpleSelectorInner (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Star :: rest -> Some (Universal, rest)
    | Ident name :: rest -> Some (Element name, rest)
    | Hash id :: rest -> Some (Id id, rest)
    | Dot cls :: rest -> Some (Class cls, rest)
    | LBracket :: rest -> parseAttribute rest
    | Colon :: rest -> parsePseudoInner rest
    | _ -> None

and private parsePseudoInner (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Ident "first-child" :: rest -> Some (Pseudo FirstChild, rest)
    | Ident "last-child" :: rest -> Some (Pseudo LastChild, rest)
    | Ident "only-child" :: rest -> Some (Pseudo OnlyChild, rest)
    | Ident "empty" :: rest -> Some (Pseudo Empty, rest)
    | Ident "first-of-type" :: rest -> Some (Pseudo FirstOfType, rest)
    | Ident "last-of-type" :: rest -> Some (Pseudo LastOfType, rest)
    | Ident "root" :: rest -> Some (Pseudo Root, rest)
    | Ident "checked" :: rest -> Some (Pseudo Checked, rest)
    | Ident "modal" :: rest -> Some (Pseudo Modal, rest)
    | Ident "nth-child" :: LParen :: rest ->
        match parseNthArg rest with
        | Some (pseudo, rest') -> Some (Pseudo pseudo, rest')
        | None -> None
    | Ident "not" :: LParen :: rest ->
        match parseNotArg rest with
        | Some (sels, rest') -> Some (Pseudo (Not sels), rest')
        | None -> None
    // Skip unknown pseudo-classes with or without parens
    | Ident _ :: LParen :: rest ->
        // Skip to matching RParen
        let rec skipParen depth ts =
            match ts with
            | [] -> ts
            | RParen :: r -> if depth <= 1 then r else skipParen (depth - 1) r
            | LParen :: r -> skipParen (depth + 1) r
            | _ :: r -> skipParen depth r
        Some (Universal, skipParen 1 rest)
    | Colon :: rest ->
        // ::pseudo-element — skip it
        match rest with
        | Ident _ :: LParen :: rest' ->
            let rec skipParen depth ts =
                match ts with
                | [] -> ts
                | RParen :: r -> if depth <= 1 then r else skipParen (depth - 1) r
                | LParen :: r -> skipParen (depth + 1) r
                | _ :: r -> skipParen depth r
            Some (Universal, skipParen 1 rest')
        | Ident _ :: rest' -> Some (Universal, rest')
        | _ -> None
    | _ -> None

and private parseAttribute (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Ident name :: Equals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Equals; Value = Some value }, rest)
    | Ident name :: Equals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Equals; Value = Some value }, rest)
    | Ident name :: TildeEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Contains; Value = Some value }, rest)
    | Ident name :: TildeEquals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Contains; Value = Some value }, rest)
    | Ident name :: CaretEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.StartsWith; Value = Some value }, rest)
    | Ident name :: CaretEquals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.StartsWith; Value = Some value }, rest)
    | Ident name :: DollarEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.EndsWith; Value = Some value }, rest)
    | Ident name :: DollarEquals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.EndsWith; Value = Some value }, rest)
    | Ident name :: StarEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Substring; Value = Some value }, rest)
    | Ident name :: StarEquals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Substring; Value = Some value }, rest)
    | Ident name :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Exists; Value = None }, rest)
    | _ -> None

let rec private parseSimpleSelector (tokens: Token list) : (SimpleSelector * Token list) option =
    parseSimpleSelectorInner tokens

let rec private parseSequence (tokens: Token list) : (Selector * Token list) option =
    let rec loop acc tokens =
        match parseSimpleSelector tokens with
        | Some (sel, rest) ->
            // Check if we can continue the sequence
            match rest with
            | Hash _ :: _
            | Dot _ :: _
            | LBracket :: _
            | Colon :: _ ->
                loop (sel :: acc) rest
            | _ ->
                // End of sequence
                let selectors = List.rev (sel :: acc)
                Some ((if selectors.Length = 1 then
                        Simple selectors.[0]
                       else
                        Sequence selectors), rest)
        | None ->
            if acc.IsEmpty then None
            else
                let selectors = List.rev acc
                Some ((if selectors.Length = 1 then
                        Simple selectors.[0]
                       else
                        Sequence selectors), tokens)

    loop [] tokens

let rec private parseCombinator (tokens: Token list) : (Selector * Token list) option =
    match parseSequence tokens with
    | None -> None
    | Some (left, rest) ->
        // Skip whitespace and check for combinator
        let rest = rest |> List.skipWhile (fun t -> t = Whitespace)

        match rest with
        | Greater :: rest' ->
            let rest' = rest' |> List.skipWhile (fun t -> t = Whitespace)
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, Child, right), rest'')
            | None -> Some (left, rest)

        | Plus :: rest' ->
            let rest' = rest' |> List.skipWhile (fun t -> t = Whitespace)
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, NextSibling, right), rest'')
            | None -> Some (left, rest)

        | Tilde :: rest' ->
            let rest' = rest' |> List.skipWhile (fun t -> t = Whitespace)
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, SubsequentSibling, right), rest'')
            | None -> Some (left, rest)

        | (Ident _ :: _ | Hash _ :: _ | Dot _ :: _ | Star :: _ | LBracket :: _ | Colon :: _) as rest' ->
            // Descendant combinator (implicit whitespace)
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, Descendant, right), rest'')
            | None -> Some (left, rest)

        | _ -> Some (left, rest)

let parse (selectorString: string) : Selector option =
    let tokens = tokenize selectorString
    match parseCombinator tokens with
    | Some (selector, _) -> Some selector
    | None -> None

/// Parse comma-separated selector list
let parseList (selectorString: string) : Selector list =
    let tokens = tokenize selectorString
    let rec loop acc tokens =
        let tokens = tokens |> List.skipWhile (fun t -> t = Whitespace)
        match parseCombinator tokens with
        | Some (selector, rest) ->
            let rest = rest |> List.skipWhile (fun t -> t = Whitespace)
            match rest with
            | Comma :: rest' -> loop (selector :: acc) rest'
            | _ -> List.rev (selector :: acc)
        | None ->
            // Skip past comma if stuck
            match tokens with
            | Comma :: rest' -> loop acc rest'
            | _ -> List.rev acc
    loop [] tokens

// --- Matcher ---

let private getAttr (node: DomNode) (name: string) : string option =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> Map.tryFind name attrs
    | _ -> None

let private matchesAttrSelector (node: DomNode) (attrSel: AttrSelector) : bool =
    match getAttr node attrSel.Name with
    | None -> false
    | Some value ->
        match attrSel.Op with
        | AttrOperator.Exists -> true
        | AttrOperator.Equals ->
            match attrSel.Value with
            | Some expected -> value = expected
            | None -> true
        | AttrOperator.Contains ->
            match attrSel.Value with
            | Some expected ->
                value.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.contains expected
            | None -> false
        | AttrOperator.StartsWith ->
            match attrSel.Value with
            | Some expected -> value.StartsWith(expected)
            | None -> false
        | AttrOperator.EndsWith ->
            match attrSel.Value with
            | Some expected -> value.EndsWith(expected)
            | None -> false
        | AttrOperator.Substring ->
            match attrSel.Value with
            | Some expected -> value.Contains(expected)
            | None -> false

/// Get only element children (skip text nodes)
let private elementChildren (node: DomNode) =
    node.children |> List.filter (fun c ->
        match c.kind with ElementNode _ -> true | _ -> false)

let private getTag (node: DomNode) =
    match node.kind with ElementNode (tag, _, _, _) -> Some tag | _ -> None

let private isElement (node: DomNode) =
    match node.kind with
    | ElementNode _ -> true
    | _ -> false

let private collectPreOrder (predicate: DomNode -> bool) (root: DomNode) : DomNode list =
    let rec collect acc (node: DomNode) =
        let acc = if predicate node then node :: acc else acc
        node.children |> List.fold collect acc
    collect [] root |> List.rev

let rec private matchesPseudo (node: DomNode) (pseudo: PseudoClass) : bool =
    match pseudo with
    | FirstChild ->
        match node.parent with
        | Some p ->
            match elementChildren p with
            | first :: _ -> first.id = node.id
            | [] -> false
        | None -> false

    | LastChild ->
        match node.parent with
        | Some p ->
            match List.tryLast (elementChildren p) with
            | Some last -> last.id = node.id
            | None -> false
        | None -> false

    | OnlyChild ->
        match node.parent with
        | Some p -> (elementChildren p).Length = 1
        | None -> false

    | Empty ->
        node.firstChild.IsNone

    | NthChild n ->
        match node.parent with
        | Some p ->
            let elems = elementChildren p
            let idx = elems |> List.tryFindIndex (fun c -> c.id = node.id)
            match idx with Some i -> i + 1 = n | None -> false
        | None -> false

    | NthChildFormula (a, b) ->
        match node.parent with
        | Some p ->
            let elems = elementChildren p
            let idx = elems |> List.tryFindIndex (fun c -> c.id = node.id)
            match idx with
            | Some i ->
                let pos = i + 1 // 1-based
                if a = 0 then pos = b
                else (pos - b) % a = 0 && (pos - b) / a >= 0
            | None -> false
        | None -> false

    | Not sels ->
        sels |> List.forall (fun s -> not (matchesSimpleSelector node s))

    | FirstOfType ->
        match node.parent with
        | Some p ->
            let tag = getTag node
            match tag with
            | None -> false
            | Some t ->
                let sameType = elementChildren p |> List.filter (fun c -> getTag c = Some t)
                match sameType with first :: _ -> first.id = node.id | [] -> false
        | None -> false

    | LastOfType ->
        match node.parent with
        | Some p ->
            let tag = getTag node
            match tag with
            | None -> false
            | Some t ->
                let sameType = elementChildren p |> List.filter (fun c -> getTag c = Some t)
                match List.tryLast sameType with Some last -> last.id = node.id | None -> false
        | None -> false

    | Modal -> node.topLayer <> 0
    | Checked ->
        match node.kind with
        | ElementNode (("input" | "option") as tag, _, _, _) when node.namespaceKind = Dom.HTML ->
            if tag = "option" then isSelected node
            else
                let t = (getAttribute node "type" |> Option.defaultValue "").ToLowerInvariant()
                (t = "checkbox" || t = "radio") && isChecked node
        | _ -> false

    | Root ->
        match node.parent with
        | None -> true
        | Some p ->
            // Root is the document element (html), whose parent is the document root
            match p.kind with
            | ElementNode _ -> false
            | _ -> true

and private matchesSimpleSelector (node: DomNode) (selector: SimpleSelector) : bool =
    match selector with
    | Universal -> true

    | Element tagName ->
        match node.kind with
        | ElementNode (tag, _, _, _) ->
            // HTML tag name matching is case-insensitive.
            tag.Equals(tagName, System.StringComparison.OrdinalIgnoreCase)
        | _ -> false

    | Class className ->
        match getAttr node "class" with
        | Some classList ->
            classList.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
            |> Array.contains className
        | None -> false

    | Id id ->
        getAttr node "id" = Some id

    | Attribute attrSel ->
        matchesAttrSelector node attrSel

    | Pseudo pseudo ->
        matchesPseudo node pseudo

let private getPreviousSibling (node: DomNode) : DomNode option =
    match node.parent with
    | None -> None
    | Some parent ->
        let elems = elementChildren parent
        let rec findPrev prev remaining =
            match remaining with
            | [] -> None
            | current :: _ when current.id = node.id -> prev
            | current :: rest -> findPrev (Some current) rest
        findPrev None elems

let rec private hasAncestorMatching (node: DomNode) (selector: Selector) : bool =
    match node.parent with
    | None -> false
    | Some parent ->
        if matchesSelector parent selector then true
        else hasAncestorMatching parent selector

and private hasPrecedingSiblingMatching (node: DomNode) (selector: Selector) : bool =
    match node.parent with
    | None -> false
    | Some parent ->
        let elems = elementChildren parent
        let rec checkSiblings siblings =
            match siblings with
            | [] -> false
            | current :: _ when current.id = node.id -> false
            | current :: rest ->
                if matchesSelector current selector then true
                else checkSiblings rest
        checkSiblings elems

and matchesSelector (node: DomNode) (selector: Selector) : bool =
    match selector with
    | Simple simple ->
        matchesSimpleSelector node simple

    | Sequence selectors ->
        selectors |> List.forall (matchesSimpleSelector node)

    | Combinator(left, combType, right) ->
        // Check if node matches right selector
        if not (matchesSelector node right) then false
        else
            // Check if there's an ancestor/sibling matching left
            match combType with
            | Descendant ->
                hasAncestorMatching node left

            | Child ->
                match node.parent with
                | Some parent -> matchesSelector parent left
                | None -> false

            | NextSibling ->
                match getPreviousSibling node with
                | Some prev -> matchesSelector prev left
                | None -> false

            | SubsequentSibling ->
                hasPrecedingSiblingMatching node left

/// Match against a list of selectors (any match = true)
let matchesSelectorList (node: DomNode) (selectors: Selector list) : bool =
    selectors |> List.exists (matchesSelector node)

// --- Traversal ---

let querySelector (root: DomNode) (selectorString: string) : DomNode option =
    if selectorString.Trim() = "*" then
        let rec search (node: DomNode) =
            if isElement node then Some node
            else node.children |> List.tryPick search
        search root
    else
        let selectors = parseList selectorString
        if selectors.IsEmpty then None
        else
            let rec search (node: DomNode) =
                if matchesSelectorList node selectors then
                    Some node
                else
                    node.children |> List.tryPick search
            search root

let querySelectorAll (root: DomNode) (selectorString: string) : DomNode list =
    if selectorString.Trim() = "*" then
        collectPreOrder isElement root
    else
        let selectors = parseList selectorString
        if selectors.IsEmpty then []
        else collectPreOrder (fun node -> matchesSelectorList node selectors) root

let getElementsByTagName (root: DomNode) (tagName: string) : DomNode list =
    let tag = tagName.ToLowerInvariant()
    collectPreOrder
        (fun node ->
            match node.kind with
            | ElementNode (t, _, _, _) -> t = tag || tag = "*"
            | _ -> false)
        root

let getElementsByClassName (root: DomNode) (className: string) : DomNode list =
    collectPreOrder
        (fun node ->
            match node.kind with
            | ElementNode (_, attrs, _, _) ->
                match Map.tryFind "class" attrs with
                | Some cls ->
                    cls.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.contains className
                | _ -> false
            | _ -> false)
        root

let closest (node: DomNode) (selectorString: string) : DomNode option =
    let selectors = parseList selectorString
    if selectors.IsEmpty then None
    else
        let rec walkUp (n: DomNode) =
            if matchesSelectorList n selectors then Some n
            else match n.parent with Some p -> walkUp p | None -> None
        walkUp node

let matches (node: DomNode) (selectorString: string) : bool =
    let selectors = parseList selectorString
    if selectors.IsEmpty then false
    else matchesSelectorList node selectors

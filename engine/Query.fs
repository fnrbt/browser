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

type CombinatorType =
    | Descendant        // (space) div p
    | Child             // > div > p
    | NextSibling       // + div + p
    | SubsequentSibling // ~ div ~ p

type PseudoClass =
    | FirstChild
    | LastChild
    | OnlyChild
    | Empty
    | NthChild of int                    // :nth-child(3)
    | NthChildFormula of int * int       // :nth-child(2n+1) → (2, 1)
    | Not of Selector list               // :not(.hidden)
    | FirstOfType
    | LastOfType
    | Root
    | Scope
    | Checked                            // :checked (checkedness, selectedness)
    | Modal                              // :modal (an element in the top layer)
    | Defined                            // :defined (not an undefined / failed custom element)

and SimpleSelector =
    | Universal                           // *
    | Element of string                   // div
    | Class of string                     // .container
    | Id of string                        // #header
    | Attribute of AttrSelector           // [attr=value]
    | Pseudo of PseudoClass               // :first-child

and Selector =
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

/// Parse :not(...) as a nonempty list of selectors.
let rec private parseNotArg (tokens: Token list) : (Selector list * Token list) option =
    let tokens = List.skipWhile ((=) Whitespace) tokens
    match parseCombinator tokens with
    | Some (selector, RParen :: rest) -> Some ([selector], rest)
    | Some (selector, Comma :: rest) ->
        parseNotArg rest |> Option.map (fun (selectors, remaining) -> selector :: selectors, remaining)
    | _ -> None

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
    | Ident name :: rest when name.Equals("scope", System.StringComparison.OrdinalIgnoreCase) ->
        match rest with
        | LParen :: _ -> None
        | _ -> Some (Pseudo Scope, rest)
    | Ident "checked" :: rest -> Some (Pseudo Checked, rest)
    | Ident "modal" :: rest -> Some (Pseudo Modal, rest)
    | Ident "defined" :: rest -> Some (Pseudo Defined, rest)
    | Ident "nth-child" :: LParen :: rest ->
        match parseNthArg rest with
        | Some (pseudo, rest') -> Some (Pseudo pseudo, rest')
        | None -> None
    | Ident name :: LParen :: rest when name.Equals("not", System.StringComparison.OrdinalIgnoreCase) ->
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

and private parseSequence (tokens: Token list) : (Selector * Token list) option =
    let rec loop acc tokens =
        match parseSimpleSelectorInner tokens with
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

and private parseCombinator (tokens: Token list) : (Selector * Token list) option =
    let rec loop left remaining =
        let rest = List.skipWhile ((=) Whitespace) remaining
        match rest with
        | Greater :: next -> extend left Child next rest
        | Plus :: next -> extend left NextSibling next rest
        | Tilde :: next -> extend left SubsequentSibling next rest
        | Ident _ :: _ | Hash _ :: _ | Dot _ :: _ | Star :: _ | LBracket :: _ | Colon :: _ ->
            extend left Descendant rest rest
        | _ -> Some (left, rest)
    and extend left combinator next rest =
        match parseSequence (List.skipWhile ((=) Whitespace) next) with
        | Some (right, remaining) -> loop (Combinator(left, combinator, right)) remaining
        | None -> Some (left, rest)
    match parseSequence tokens with
    | Some (left, rest) -> loop left rest
    | None -> None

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
    node.children |> List.filter (fun c -> nodeKind c = 1)

let private getTag (node: DomNode) =
    match node.kind with ElementNode (tag, _, _, _) -> Some tag | _ -> None

let private isElement (node: DomNode) = nodeKind node = 1

/// Documents scope to their document element; fragments have no scoping element.
let private queryScope (root: DomNode) =
    match nodeKind root with
    | 1 -> Some root
    | 9 ->
        let mutable child = root.firstChild
        while child.IsSome && not (isElement child.Value) do
            child <- child.Value.nextSibling
        child
    | _ -> None

let private collectPreOrder (predicate: DomNode -> bool) (root: DomNode) : DomNode list =
    let rec collect acc (node: DomNode) =
        let acc = if predicate node then node :: acc else acc
        node.children |> List.fold collect acc
    collect [] root |> List.rev

let rec private matchesPseudo (scope: DomNode option) (node: DomNode) (pseudo: PseudoClass) : bool =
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
        not (List.exists (matchesSelector scope node) sels)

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
    | Defined -> not (notDefined node)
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
        | Some p -> nodeKind p = 9
        | None -> false

    | Scope ->
        match scope with
        | Some root -> obj.ReferenceEquals(root, node)
        | None -> false

and private matchesSimpleSelector (scope: DomNode option) (node: DomNode) (selector: SimpleSelector) : bool =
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
        matchesPseudo scope node pseudo

and private matchesSelector (scope: DomNode option) (node: DomNode) (selector: Selector) : bool =
    if not (isElement node) then false
    else
        match selector with
        | Simple simple -> matchesSimpleSelector scope node simple
        | Sequence selectors -> List.forall (matchesSimpleSelector scope node) selectors
        | Combinator(left, combType, right) ->
            matchesSelector scope node right &&
            (match combType with
             | Descendant -> hasAncestorMatching scope node left
             | Child ->
                 match node.parent with
                 | Some parent -> matchesSelector scope parent left
                 | None -> false
             | NextSibling -> hasPrecedingSiblingMatching scope node left false
             | SubsequentSibling -> hasPrecedingSiblingMatching scope node left true)

and private hasAncestorMatching scope (node: DomNode) selector =
    match node.parent with
    | Some parent -> matchesSelector scope parent selector || hasAncestorMatching scope parent selector
    | None -> false

and private hasPrecedingSiblingMatching scope (node: DomNode) selector allowGaps =
    match node.previousSibling with
    | Some prev ->
        if isElement prev then
            matchesSelector scope prev selector || (allowGaps && hasPrecedingSiblingMatching scope prev selector true)
        else
            hasPrecedingSiblingMatching scope prev selector allowGaps
    | None -> false

/// Match against a list of selectors (any match = true)
let matchesSelectorList scope node selectors =
    List.exists (matchesSelector scope node) selectors

// --- Traversal ---

let selectFirst (root: DomNode) selectors =
    if List.isEmpty selectors then None
    else
        let scope = queryScope root
        let rec search (node: DomNode) =
            let mutable child = node.firstChild
            let mutable found = None
            while found.IsNone && child.IsSome do
                let c = child.Value
                if matchesSelectorList scope c selectors then found <- Some c
                else found <- search c
                child <- c.nextSibling
            found
        search root

let selectAll (root: DomNode) selectors =
    if List.isEmpty selectors then []
    else
        let scope = queryScope root
        let rec search acc (node: DomNode) =
            let mutable child = node.firstChild
            let mutable results = acc
            while child.IsSome do
                let c = child.Value
                if matchesSelectorList scope c selectors then results <- c :: results
                results <- search results c
                child <- c.nextSibling
            results
        search [] root |> List.rev

let querySelector root selectorString = selectFirst root (parseList selectorString)
let querySelectorAll root selectorString = selectAll root (parseList selectorString)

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

let closestFrom (node: DomNode) selectors =
    if List.isEmpty selectors then None
    else
        let scope = Some node
        let rec walkUp (n: DomNode) =
            if not (isElement n) then None
            elif matchesSelectorList scope n selectors then Some n
            else match n.parent with Some p -> walkUp p | None -> None
        walkUp node

let closest node selectorString = closestFrom node (parseList selectorString)

let matches node selectorString =
    matchesSelectorList (Some node) node (parseList selectorString)

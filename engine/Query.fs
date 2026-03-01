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

type CombinatorType =
    | Descendant        // (space) div p
    | Child             // > div > p
    | NextSibling       // + div + p
    | SubsequentSibling // ~ div ~ p

type SimpleSelector =
    | Universal                           // *
    | Element of string                   // div
    | Class of string                     // .container
    | Id of string                        // #header
    | Attribute of AttrSelector           // [attr=value]
    | Pseudo of PseudoClass               // :first-child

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

let rec private parseSimpleSelector (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Star :: rest -> Some (Universal, rest)
    | Ident name :: rest -> Some (Element name, rest)
    | Hash id :: rest -> Some (Id id, rest)
    | Dot cls :: rest -> Some (Class cls, rest)
    | LBracket :: rest -> parseAttribute rest
    | Colon :: rest -> parsePseudo rest
    | _ -> None

and private parseAttribute (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Ident name :: Equals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Equals; Value = Some value }, rest)
    | Ident name :: Equals :: Ident value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Equals; Value = Some value }, rest)
    | Ident name :: TildeEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Contains; Value = Some value }, rest)
    | Ident name :: CaretEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.StartsWith; Value = Some value }, rest)
    | Ident name :: DollarEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.EndsWith; Value = Some value }, rest)
    | Ident name :: StarEquals :: String value :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Substring; Value = Some value }, rest)
    | Ident name :: RBracket :: rest ->
        Some (Attribute { Name = name; Op = AttrOperator.Exists; Value = None }, rest)
    | _ -> None

and private parsePseudo (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Ident "first-child" :: rest -> Some (Pseudo FirstChild, rest)
    | Ident "last-child" :: rest -> Some (Pseudo LastChild, rest)
    | Ident "only-child" :: rest -> Some (Pseudo OnlyChild, rest)
    | Ident "empty" :: rest -> Some (Pseudo Empty, rest)
    | _ -> None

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
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, Child, right), rest'')
            | None -> Some (left, rest)

        | Plus :: rest' ->
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, NextSibling, right), rest'')
            | None -> Some (left, rest)

        | Tilde :: rest' ->
            match parseCombinator rest' with
            | Some (right, rest'') ->
                Some (Combinator(left, SubsequentSibling, right), rest'')
            | None -> Some (left, rest)

        | (Ident _ :: _ | Hash _ :: _ | Dot _ :: _ | Star :: _) as rest' ->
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

let private matchesPseudo (node: DomNode) (pseudo: PseudoClass) : bool =
    match pseudo with
    | FirstChild ->
        match node.parent with
        | Some p ->
            match p.children with
            | first :: _ -> first.id = node.id
            | [] -> false
        | None -> false

    | LastChild ->
        match node.parent with
        | Some p ->
            match List.tryLast p.children with
            | Some last -> last.id = node.id
            | None -> false
        | None -> false

    | OnlyChild ->
        match node.parent with
        | Some p -> p.children.Length = 1
        | None -> false

    | Empty ->
        node.children.IsEmpty

let private matchesSimpleSelector (node: DomNode) (selector: SimpleSelector) : bool =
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
        let rec findPrev prev remaining =
            match remaining with
            | [] -> None
            | current :: _ when current.id = node.id -> prev
            | current :: rest -> findPrev (Some current) rest
        findPrev None parent.children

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
        let rec checkSiblings siblings =
            match siblings with
            | [] -> false
            | current :: _ when current.id = node.id -> false
            | current :: rest ->
                if matchesSelector current selector then true
                else checkSiblings rest
        checkSiblings parent.children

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

// --- Traversal ---

let querySelector (root: DomNode) (selectorString: string) : DomNode option =
    match parse selectorString with
    | None -> None
    | Some selector ->
        // Depth-first search
        let rec search (node: DomNode) =
            if matchesSelector node selector then
                Some node
            else
                node.children |> List.tryPick search

        search root

let querySelectorAll (root: DomNode) (selectorString: string) : DomNode list =
    match parse selectorString with
    | None -> []
    | Some selector ->
        // Collect all matches
        let rec collect (node: DomNode) =
            let current = if matchesSelector node selector then [node] else []
            let descendants = node.children |> List.collect collect
            current @ descendants

        collect root

let getElementsByTagName (root: DomNode) (tagName: string) : DomNode list =
    let tag = tagName.ToLowerInvariant()
    let rec collect (node: DomNode) =
        let hit = match node.kind with
                  | ElementNode (t, _, _, _) when t = tag || tag = "*" -> [node]
                  | _ -> []
        hit @ (node.children |> List.collect collect)
    collect root

let getElementsByClassName (root: DomNode) (className: string) : DomNode list =
    let rec collect (node: DomNode) =
        let hit = match node.kind with
                  | ElementNode (_, attrs, _, _) ->
                      match Map.tryFind "class" attrs with
                      | Some cls when cls.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.contains className -> [node]
                      | _ -> []
                  | _ -> []
        hit @ (node.children |> List.collect collect)
    collect root

let closest (node: DomNode) (selectorString: string) : DomNode option =
    match parse selectorString with
    | None -> None
    | Some selector ->
        let rec walkUp (n: DomNode) =
            if matchesSelector n selector then Some n
            else match n.parent with Some p -> walkUp p | None -> None
        walkUp node

let matches (node: DomNode) (selectorString: string) : bool =
    match parse selectorString with
    | None -> false
    | Some selector -> matchesSelector node selector

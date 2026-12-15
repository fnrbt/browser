/// CSS selector parsing and matching for querySelector/querySelectorAll
module Browser.Query

open Browser.MutableDom

// --- Selector AST ---

type AttrOperator =
    | Exists                     // [disabled]
    | Equals                     // [type="text"]
    | Contains                   // [class~="active"]
    | DashMatch                  // [lang|="en"]
    | StartsWith                 // [href^="https"]
    | EndsWith                   // [href$=".pdf"]
    | Substring                  // [href*="example"]

type AttrSelector = {
    Name: string
    Op: AttrOperator
    Value: string option
    CaseInsensitive: bool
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
    | NthLastChild of int * int          // :nth-last-child(2n+1) → (2, 1)
    | NthOfType of int * int             // :nth-of-type(3n+1) → (3, 1)
    | NthLastOfType of int * int         // :nth-last-of-type(3n+1) → (3, 1)
    | Not of Selector list               // :not(.hidden)
    | Is of Selector list                // :is(.a, .b) / :where(.a, .b)
    | Has of (CombinatorType * Selector) list // :has(> .a)
    | FirstOfType
    | LastOfType
    | OnlyOfType
    | Root
    | Scope
    | Target
    | Checked                            // :checked (checkedness, selectedness)
    | Modal                              // :modal (an element in the top layer)
    | PopoverOpen                        // :popover-open
    | Defined                            // :defined (not an undefined / failed custom element)
    | Disabled
    | Enabled
    | Link
    | Required
    | Optional
    | ReadOnly
    | ReadWrite
    | Focus
    | FocusVisible
    | FocusWithin
    | NeverMatch                         // ::pseudo-element or inactive interaction state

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
    | Number of string  // 2, 2n, 3n-1
    | LBracket          // [
    | RBracket          // ]
    | Equals            // =
    | TildeEquals       // ~=
    | PipeEquals        // |=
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
    | Invalid
    | EOF

let private isIdentStart c =
    System.Char.IsLetter c || c = '_' || c = '-' || int c >= 0x80

let private isIdentChar c =
    System.Char.IsLetterOrDigit c || c = '_' || c = '-' || int c >= 0x80

let private isHexDigit c =
    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')

let private isNewline c =
    c = '\n' || c = '\r' || c = '\u000C'

let private isValidEscape (input: string) (pos: int) =
    pos + 1 < input.Length && input.[pos] = '\\' && not (isNewline input.[pos + 1])

let private decodeEscape (input: string) (pos: int) : string * int =
    let next = input.[pos + 1]
    if isHexDigit next then
        let mutable hexEnd = pos + 1
        let mutable hexCount = 0
        while hexEnd < input.Length && hexCount < 6 && isHexDigit input.[hexEnd] do
            hexEnd <- hexEnd + 1
            hexCount <- hexCount + 1
        let hexStr = input.Substring(pos + 1, hexEnd - (pos + 1))
        let decoded =
            match System.Int32.TryParse(hexStr, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) with
            | true, codePoint when codePoint > 0 && codePoint <= 0x10FFFF && not (codePoint >= 0xD800 && codePoint <= 0xDFFF) ->
                System.Char.ConvertFromUtf32(codePoint)
            | _ -> "\uFFFD"
        let afterWs =
            if hexEnd + 1 < input.Length && input.[hexEnd] = '\r' && input.[hexEnd + 1] = '\n' then hexEnd + 2
            elif hexEnd < input.Length && (input.[hexEnd] = ' ' || input.[hexEnd] = '\t' || isNewline input.[hexEnd]) then hexEnd + 1
            else hexEnd
        (decoded, afterWs)
    else
        (string next, pos + 2)

let private parseIdent (input: string) (start: int) : string * int =
    let sb = System.Text.StringBuilder()
    let mutable pos = start
    let mutable cont = true
    while cont && pos < input.Length do
        let c = input.[pos]
        if isIdentChar c then
            sb.Append(c) |> ignore
            pos <- pos + 1
        elif isValidEscape input pos then
            let (decoded, nextPos) = decodeEscape input pos
            sb.Append(decoded) |> ignore
            pos <- nextPos
        else
            cont <- false
    (sb.ToString(), pos)

let private parseString (input: string) (start: int) (quote: char) : string * int =
    let sb = System.Text.StringBuilder()
    let mutable pos = start + 1
    while pos < input.Length && input.[pos] <> quote do
        let c = input.[pos]
        if c = '\\' then
            if pos + 1 < input.Length then
                if isNewline input.[pos + 1] then
                    if pos + 2 < input.Length && input.[pos + 1] = '\r' && input.[pos + 2] = '\n' then
                        pos <- pos + 3
                    else
                        pos <- pos + 2
                else
                    let (decoded, nextPos) = decodeEscape input pos
                    sb.Append(decoded) |> ignore
                    pos <- nextPos
            else
                pos <- pos + 1
        else
            sb.Append(c) |> ignore
            pos <- pos + 1
    if pos < input.Length then
        (sb.ToString(), pos + 1)  // Skip closing quote
    else
        (sb.ToString(), pos)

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

        | '#' when pos + 1 < input.Length && (isIdentStart input.[pos + 1] || isValidEscape input (pos + 1)) ->
            let (name, newPos) = parseIdent input (pos + 1)
            tokens <- Hash name :: tokens
            pos <- newPos

        | '.' when pos + 1 < input.Length && (isIdentStart input.[pos + 1] || isValidEscape input (pos + 1)) ->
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

        | '|' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- PipeEquals :: tokens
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

        | c when c >= '0' && c <= '9' ->
            let sb = System.Text.StringBuilder()
            sb.Append(c) |> ignore
            pos <- pos + 1
            while pos < input.Length && isIdentChar input.[pos] do
                sb.Append(input.[pos]) |> ignore
                pos <- pos + 1
            tokens <- Number (sb.ToString()) :: tokens

        | c when isIdentStart c || isValidEscape input pos ->
            let (name, newPos) = parseIdent input pos
            tokens <- Ident name :: tokens
            pos <- newPos

        | _ ->
            tokens <- Invalid :: tokens
            pos <- pos + 1

    List.rev tokens

// --- Parser ---

/// Parse CSS An+B formula argument inside :nth-*().
let private parseNthFormula (tokens: Token list) : ((int * int) * Token list) option =
    let rec collect acc ts =
        match ts with
        | RParen :: rest -> Some (List.rev acc, rest)
        | Whitespace :: rest -> collect acc rest
        | Number s :: rest | Ident s :: rest -> collect (s :: acc) rest
        | Plus :: rest -> collect ("+" :: acc) rest
        | _ -> None
    let parseSignedInt (text: string) =
        if text = "" then None
        else
            match System.Int32.TryParse(text) with
            | true, v -> Some v
            | _ -> None
    match collect [] tokens with
    | None -> None
    | Some (parts, rest) ->
        let sb = System.Text.StringBuilder()
        for p in parts do sb.Append(p) |> ignore
        let raw = sb.ToString().ToLowerInvariant()
        if raw = "odd" then Some ((2, 1), rest)
        elif raw = "even" then Some ((2, 0), rest)
        elif raw = "" then None
        else
            let nPos = raw.IndexOf('n')
            if nPos < 0 then
                match parseSignedInt raw with
                | Some b -> Some ((0, b), rest)
                | None -> None
            else
                let aPart = raw.Substring(0, nPos)
                let aOpt =
                    if aPart = "" || aPart = "+" then Some 1
                    elif aPart = "-" then Some -1
                    else parseSignedInt aPart
                let bPart = raw.Substring(nPos + 1)
                let bOpt =
                    if bPart = "" then Some 0
                    elif (bPart.[0] = '+' || bPart.[0] = '-') && bPart.Length > 1 then
                        parseSignedInt bPart
                    else None
                match aOpt, bOpt with
                | Some a, Some b -> Some ((a, b), rest)
                | _ -> None

/// Parse comma-separated selector list inside :not(...), :is(...), :where(...).
let rec private parseNotArg (tokens: Token list) : (Selector list * Token list) option =
    let rec skipWs ts = match ts with Whitespace :: r -> skipWs r | _ -> ts
    let ts = skipWs tokens
    match parseCombinator ts with
    | Some (selector, rest) ->
        match skipWs rest with
        | RParen :: rem -> Some ([selector], rem)
        | Comma :: rem ->
            parseNotArg rem |> Option.map (fun (selectors, remaining) -> selector :: selectors, remaining)
        | _ -> None
    | _ -> None

/// Parse relative selector list inside :has(...).
and private parseHasArg (tokens: Token list) : ((CombinatorType * Selector) list * Token list) option =
    let rec skipWs ts = match ts with Whitespace :: r -> skipWs r | _ -> ts
    let ts = skipWs tokens
    let comb, afterComb =
        match ts with
        | Greater :: r -> Child, skipWs r
        | Plus :: r -> NextSibling, skipWs r
        | Tilde :: r -> SubsequentSibling, skipWs r
        | _ -> Descendant, ts
    match parseCombinator afterComb with
    | Some (selector, rest) ->
        match skipWs rest with
        | RParen :: rem -> Some ([(comb, selector)], rem)
        | Comma :: rem ->
            parseHasArg rem |> Option.map (fun (items, remaining) -> (comb, selector) :: items, remaining)
        | _ -> None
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
    let rec skipParen depth ts =
        match ts with
        | [] -> None
        | Invalid :: _ -> None
        | RParen :: r -> if depth <= 1 then Some r else skipParen (depth - 1) r
        | LParen :: r -> skipParen (depth + 1) r
        | _ :: r -> skipParen depth r
    let lower (s: string) = s.ToLowerInvariant()
    match tokens with
    | Ident name :: LParen :: rest ->
        match lower name with
        | "nth-child" ->
            parseNthFormula rest |> Option.map (fun ((a, b), r) -> Pseudo (NthChildFormula (a, b)), r)
        | "nth-last-child" ->
            parseNthFormula rest |> Option.map (fun ((a, b), r) -> Pseudo (NthLastChild (a, b)), r)
        | "nth-of-type" ->
            parseNthFormula rest |> Option.map (fun ((a, b), r) -> Pseudo (NthOfType (a, b)), r)
        | "nth-last-of-type" ->
            parseNthFormula rest |> Option.map (fun ((a, b), r) -> Pseudo (NthLastOfType (a, b)), r)
        | "not" ->
            parseNotArg rest |> Option.map (fun (sels, r) -> Pseudo (Not sels), r)
        | "is" | "where" ->
            parseNotArg rest |> Option.map (fun (sels, r) -> Pseudo (Is sels), r)
        | "has" ->
            parseHasArg rest |> Option.map (fun (rels, r) -> Pseudo (Has rels), r)
        | "lang" | "dir" ->
            skipParen 1 rest |> Option.map (fun r -> Pseudo NeverMatch, r)
        | _ -> None
    | Ident name :: rest ->
        match lower name with
        | "first-child" -> Some (Pseudo FirstChild, rest)
        | "last-child" -> Some (Pseudo LastChild, rest)
        | "only-child" -> Some (Pseudo OnlyChild, rest)
        | "empty" -> Some (Pseudo Empty, rest)
        | "first-of-type" -> Some (Pseudo FirstOfType, rest)
        | "last-of-type" -> Some (Pseudo LastOfType, rest)
        | "only-of-type" -> Some (Pseudo OnlyOfType, rest)
        | "root" -> Some (Pseudo Root, rest)
        | "scope" -> Some (Pseudo Scope, rest)
        | "target" -> Some (Pseudo Target, rest)
        | "checked" -> Some (Pseudo Checked, rest)
        | "modal" -> Some (Pseudo Modal, rest)
        | "popover-open" -> Some (Pseudo PopoverOpen, rest)
        | "defined" -> Some (Pseudo Defined, rest)
        | "disabled" -> Some (Pseudo Disabled, rest)
        | "enabled" -> Some (Pseudo Enabled, rest)
        | "link" | "any-link" -> Some (Pseudo Link, rest)
        | "required" -> Some (Pseudo Required, rest)
        | "optional" -> Some (Pseudo Optional, rest)
        | "read-only" -> Some (Pseudo ReadOnly, rest)
        | "read-write" -> Some (Pseudo ReadWrite, rest)
        | "focus" -> Some (Pseudo Focus, rest)
        | "focus-visible" -> Some (Pseudo FocusVisible, rest)
        | "focus-within" -> Some (Pseudo FocusWithin, rest)
        | "hover" | "active" | "visited"
        | "placeholder-shown" | "indeterminate" | "valid" | "invalid" | "default"
        | "in-range" | "out-of-range" | "autofill" | "fullscreen" | "picture-in-picture"
        | "playing" | "paused" | "seeking" | "buffering" | "stalled" | "muted" ->
            Some (Pseudo NeverMatch, rest)
        | _ -> None
    | Colon :: rest ->
        // ::pseudo-element never matches a DOM element
        match rest with
        | Ident _ :: LParen :: rest' ->
            skipParen 1 rest' |> Option.map (fun r -> Pseudo NeverMatch, r)
        | Ident _ :: rest' -> Some (Pseudo NeverMatch, rest')
        | _ -> None
    | _ -> None

and private parseAttribute (tokens: Token list) : (SimpleSelector * Token list) option =
    let rec skipWs ts = match ts with Whitespace :: r -> skipWs r | _ -> ts
    let parseVal ts =
        match skipWs ts with
        | String value :: r -> Some (value, r)
        | Ident value :: r -> Some (value, r)
        | Number value :: r -> Some (value, r)
        | _ -> None
    let parseClose ts =
        match skipWs ts with
        | RBracket :: r -> Some (false, r)
        | Ident f :: r when f.Equals("i", System.StringComparison.OrdinalIgnoreCase) ->
            match skipWs r with
            | RBracket :: r2 -> Some (true, r2)
            | _ -> None
        | Ident f :: r when f.Equals("s", System.StringComparison.OrdinalIgnoreCase) ->
            match skipWs r with
            | RBracket :: r2 -> Some (false, r2)
            | _ -> None
        | _ -> None
    match skipWs tokens with
    | Ident name :: rest ->
        match skipWs rest with
        | RBracket :: afterClose ->
            Some (Attribute { Name = name; Op = AttrOperator.Exists; Value = None; CaseInsensitive = false }, afterClose)
        | opTok :: afterOp ->
            let opOpt =
                match opTok with
                | Equals -> Some AttrOperator.Equals
                | TildeEquals -> Some AttrOperator.Contains
                | PipeEquals -> Some AttrOperator.DashMatch
                | CaretEquals -> Some AttrOperator.StartsWith
                | DollarEquals -> Some AttrOperator.EndsWith
                | StarEquals -> Some AttrOperator.Substring
                | _ -> None
            match opOpt with
            | None -> None
            | Some op ->
                match parseVal afterOp with
                | None -> None
                | Some (value, afterVal) ->
                    match parseClose afterVal with
                    | Some (ci, afterClose) ->
                        Some (Attribute { Name = name; Op = op; Value = Some value; CaseInsensitive = ci }, afterClose)
                    | None -> None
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
        | Greater :: next -> extend left Child next true
        | Plus :: next -> extend left NextSibling next true
        | Tilde :: next -> extend left SubsequentSibling next true
        | Ident _ :: _ | Hash _ :: _ | Dot _ :: _ | Star :: _ | LBracket :: _ | Colon :: _ ->
            extend left Descendant rest false
        | _ -> Some (left, rest)
    and extend left combinator next explicit =
        match parseSequence (List.skipWhile ((=) Whitespace) next) with
        | Some (right, remaining) -> loop (Combinator(left, combinator, right)) remaining
        | None -> if explicit then None else Some (left, next)
    match parseSequence tokens with
    | Some (left, rest) -> loop left rest
    | None -> None

let parse (selectorString: string) : Selector option =
    let tokens = tokenize selectorString |> List.skipWhile ((=) Whitespace)
    match parseCombinator tokens with
    | Some (selector, rest) ->
        let rest = rest |> List.skipWhile ((=) Whitespace)
        if List.isEmpty rest then Some selector else None
    | None -> None

/// Parse comma-separated selector list (rejects any syntax error anywhere in the list).
let parseList (selectorString: string) : Selector list =
    let tokens = tokenize selectorString
    let rec loop acc tokens =
        let tokens = tokens |> List.skipWhile ((=) Whitespace)
        match parseCombinator tokens with
        | Some (selector, rest) ->
            let rest = rest |> List.skipWhile ((=) Whitespace)
            match rest with
            | [] -> List.rev (selector :: acc)
            | Comma :: rest' ->
                let rest' = rest' |> List.skipWhile ((=) Whitespace)
                if List.isEmpty rest' then [] else loop (selector :: acc) rest'
            | _ -> []
        | None -> []
    loop [] tokens

// --- Matcher ---

let private getAttr (node: DomNode) (name: string) : string option =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> Map.tryFind name attrs
    | _ -> None

let private matchesAttrSelector (node: DomNode) (attrSel: AttrSelector) : bool =
    match getAttr node attrSel.Name with
    | None -> false
    | Some rawValue ->
        let value = if attrSel.CaseInsensitive then rawValue.ToLowerInvariant() else rawValue
        let norm (s: string) = if attrSel.CaseInsensitive then s.ToLowerInvariant() else s
        match attrSel.Op with
        | AttrOperator.Exists -> true
        | AttrOperator.Equals ->
            match attrSel.Value with
            | Some expected -> value = norm expected
            | None -> true
        | AttrOperator.Contains ->
            match attrSel.Value with
            | Some expected ->
                let e = norm expected
                value.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.contains e
            | None -> false
        | AttrOperator.DashMatch ->
            match attrSel.Value with
            | Some expected ->
                let e = norm expected
                value = e || value.StartsWith(e + "-")
            | None -> false
        | AttrOperator.StartsWith ->
            match attrSel.Value with
            | Some expected -> value.StartsWith(norm expected)
            | None -> false
        | AttrOperator.EndsWith ->
            match attrSel.Value with
            | Some expected -> value.EndsWith(norm expected)
            | None -> false
        | AttrOperator.Substring ->
            match attrSel.Value with
            | Some expected -> value.Contains(norm expected)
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

let private matchesNth (a: int) (b: int) (pos: int) =
    if a = 0 then pos = b
    elif a > 0 then pos >= b && (pos - b) % a = 0
    else pos <= b && (b - pos) % (-a) = 0

let private sameTypeElements (parent: DomNode) (tag: string) =
    elementChildren parent |> List.filter (fun c ->
        match getTag c with
        | Some ct -> ct.Equals(tag, System.StringComparison.OrdinalIgnoreCase)
        | None -> false)

let private isDisableableTag (tag: string) =
    let t = tag.ToLowerInvariant()
    t = "button" || t = "input" || t = "select" || t = "textarea" || t = "optgroup" || t = "option" || t = "fieldset"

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
            | Some i -> matchesNth a b (i + 1)
            | None -> false
        | None -> false

    | NthLastChild (a, b) ->
        match node.parent with
        | Some p ->
            let elems = elementChildren p
            let idx = elems |> List.tryFindIndex (fun c -> c.id = node.id)
            match idx with
            | Some i -> matchesNth a b (elems.Length - i)
            | None -> false
        | None -> false

    | NthOfType (a, b) ->
        match node.parent, getTag node with
        | Some p, Some t ->
            let sameType = sameTypeElements p t
            let idx = sameType |> List.tryFindIndex (fun c -> c.id = node.id)
            match idx with
            | Some i -> matchesNth a b (i + 1)
            | None -> false
        | _ -> false

    | NthLastOfType (a, b) ->
        match node.parent, getTag node with
        | Some p, Some t ->
            let sameType = sameTypeElements p t
            let idx = sameType |> List.tryFindIndex (fun c -> c.id = node.id)
            match idx with
            | Some i -> matchesNth a b (sameType.Length - i)
            | None -> false
        | _ -> false

    | Not sels ->
        not (List.exists (matchesSelector scope node) sels)

    | Is sels ->
        List.exists (matchesSelector scope node) sels

    | Has rels ->
        let hasScope = Some node
        let rec anyDescendant (parent: DomNode) (sel: Selector) =
            let mutable c = parent.firstChild
            let mutable hit = false
            while not hit && c.IsSome do
                let child = c.Value
                if isElement child && (matchesSelector hasScope child sel || anyDescendant child sel) then
                    hit <- true
                elif anyDescendant child sel then
                    hit <- true
                c <- child.nextSibling
            hit
        let checkRel (comb, sel) =
            match comb with
            | Child ->
                let mutable c = node.firstChild
                let mutable hit = false
                while not hit && c.IsSome do
                    let child = c.Value
                    if isElement child && matchesSelector hasScope child sel then hit <- true
                    c <- child.nextSibling
                hit
            | NextSibling ->
                let mutable n = node.nextSibling
                while n.IsSome && not (isElement n.Value) do n <- n.Value.nextSibling
                match n with Some sib -> matchesSelector hasScope sib sel | None -> false
            | SubsequentSibling ->
                let mutable n = node.nextSibling
                let mutable hit = false
                while not hit && n.IsSome do
                    if isElement n.Value && matchesSelector hasScope n.Value sel then hit <- true
                    n <- n.Value.nextSibling
                hit
            | Descendant -> anyDescendant node sel
        List.exists checkRel rels

    | FirstOfType ->
        match node.parent, getTag node with
        | Some p, Some t ->
            match sameTypeElements p t with first :: _ -> first.id = node.id | [] -> false
        | _ -> false

    | LastOfType ->
        match node.parent, getTag node with
        | Some p, Some t ->
            match List.tryLast (sameTypeElements p t) with Some last -> last.id = node.id | None -> false
        | _ -> false

    | OnlyOfType ->
        match node.parent, getTag node with
        | Some p, Some t -> (sameTypeElements p t).Length = 1
        | _ -> false

    | Disabled ->
        match getTag node with
        | Some t when isDisableableTag t -> getAttr node "disabled" |> Option.isSome
        | _ -> false

    | Enabled ->
        match getTag node with
        | Some t when isDisableableTag t -> getAttr node "disabled" |> Option.isNone
        | _ -> false

    | Link ->
        match getTag node with
        | Some t ->
            let lt = t.ToLowerInvariant()
            (lt = "a" || lt = "area") && (getAttr node "href" |> Option.isSome)
        | None -> false

    | Required ->
        match getTag node with
        | Some t ->
            let lt = t.ToLowerInvariant()
            (lt = "input" || lt = "select" || lt = "textarea") && (getAttr node "required" |> Option.isSome)
        | None -> false

    | Optional ->
        match getTag node with
        | Some t ->
            let lt = t.ToLowerInvariant()
            (lt = "input" || lt = "select" || lt = "textarea") && (getAttr node "required" |> Option.isNone)
        | None -> false

    | ReadOnly ->
        match getTag node with
        | Some t ->
            let lt = t.ToLowerInvariant()
            (lt = "input" || lt = "textarea") && (getAttr node "readonly" |> Option.isSome || getAttr node "disabled" |> Option.isSome)
        | None -> false

    | ReadWrite ->
        match getTag node with
        | Some t ->
            let lt = t.ToLowerInvariant()
            (lt = "input" || lt = "textarea") && (getAttr node "readonly" |> Option.isNone && getAttr node "disabled" |> Option.isNone)
        | None -> false

    | Focus | FocusVisible -> node.interactiveState.IsFocused
    | FocusWithin -> node.interactiveState.IsFocused || node.focusedDescendants <> 0
    | NeverMatch -> false

    | Modal -> node.topLayer <> 0
    | PopoverOpen -> getAttr node " popover-open" |> Option.isSome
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

    | Target -> isFragmentTarget node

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

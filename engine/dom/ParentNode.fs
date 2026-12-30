/// The ParentNode mixin (DOM §4.2.6): Element, Document, DocumentFragment.
module Browser.DomImpl.ParentNode

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let private firstElement (start: DomNode option) (forward: bool) =
    let mutable current = start
    while current.IsSome && nodeKind current.Value <> 1 do
        current <- if forward then current.Value.nextSibling else current.Value.previousSibling
    current

let get_children (self: DomNode) = Collections.children self
let get_firstElementChild (self: DomNode) = firstElement self.firstChild true
let get_lastElementChild (self: DomNode) = firstElement self.lastChild false
let get_childElementCount (self: DomNode) = int64 self.elementChildCount

let prepend (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.preInsert ctx "prepend" node self self.firstChild |> ignore

let append (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.preInsert ctx "append" node self None |> ignore

let replaceChildren (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.ensurePreInsertionValidity "replaceChildren" node self None
    Tree.replaceAll ctx (Some node) self

/// CSS Syntax Level 3 closes unclosed strings, parentheses, and square brackets at EOF.
/// Only used when `Query.parseList` rejects the input so genuinely malformed selectors stay invalid.
let private closeUnclosedSelector (selectors: string) : string option =
    let mutable quote : char option = None
    let mutable escaped = false
    let mutable stack : char list = []
    for i = 0 to selectors.Length - 1 do
        let ch = selectors.[i]
        if escaped then
            escaped <- false
        elif ch = '\\' then
            escaped <- true
        else
            match quote with
            | Some q ->
                if ch = q then quote <- None
            | None ->
                if ch = '"' || ch = '\'' then
                    quote <- Some ch
                elif ch = '[' then
                    stack <- ']' :: stack
                elif ch = '(' then
                    stack <- ')' :: stack
                elif ch = ']' || ch = ')' then
                    match stack with
                    | top :: rest when top = ch -> stack <- rest
                    | _ -> ()
    if escaped || (quote.IsNone && stack.IsEmpty) then None
    else
        let sb = System.Text.StringBuilder(selectors.Length + 4)
        sb.Append(selectors) |> ignore
        match quote with
        | Some q -> sb.Append(q) |> ignore
        | None -> ()
        for closeCh in stack do
            sb.Append(closeCh) |> ignore
        Some (sb.ToString())

/// Parse selectors with CSS Syntax Level 3 EOF closure fallback.
let tryParseSelectorList (selectors: string) : Query.Selector list =
    let direct = Query.parseListCached selectors
    if not direct.IsEmpty then direct
    else
        match closeUnclosedSelector selectors with
        | Some closed -> Query.parseListCached closed
        | None -> []

/// "Scope-match a selectors string": the selector list, or a SyntaxError.
let parseSelectorList (iface: string) (operation: string) (selectors: string) : Query.Selector list =
    let parsed = tryParseSelectorList selectors
    if parsed.IsEmpty then
        Binding.throwDomException<Query.Selector list> "SyntaxError"
            ("Failed to execute '" + operation + "' on '" + iface + "': '" + selectors + "' is not a valid selector.")
    else parsed

let querySelector (self: DomNode) (selectors: string) : DomNode option =
    Query.selectFirst self (parseSelectorList "Document" "querySelector" selectors)

let querySelectorAll (self: DomNode) (selectors: string) : JsValue =
    Collections.staticNodeListResize (Query.selectAllResize self (parseSelectorList "Document" "querySelectorAll" selectors))

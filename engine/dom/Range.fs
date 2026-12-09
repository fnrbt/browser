/// Range (DOM §5.5) and its HTML part (createContextualFragment, HTML §8.5). The boundary
/// points are not live (RangeState): a mutation does not move them.
module Browser.DomImpl.Range

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<RangeState> value

/// new Range(): collapsed at (the window's document, 0).
let construct (ctx: VmDom.Context) () : RangeState =
    { StartNode = ctx.Document; StartOffset = 0L; EndNode = ctx.Document; EndOffset = 0L }

// ---- boundary points (DOM §5.2) -----------------------------------------------------------------

let private same (a: DomNode) (b: DomNode) = a.id = b.id

let private isCharacterData (node: DomNode) =
    match node.kind with
    | TextNode _ | CommentNode _ -> true
    | _ -> false

let private isText (node: DomNode) =
    match node.kind with
    | TextNode _ -> true
    | _ -> false

/// A node's length: its data's for character data, 0 for a doctype, else its child count.
let private nodeLength (node: DomNode) : int64 =
    match node.kind with
    | TextNode text -> int64 text.Length
    | CommentNode text -> int64 text.Length
    | _ when nodeKind node = 10 -> 0L
    | _ -> int64 node.childCount

let private index (node: DomNode) : int64 =
    let mutable i = 0L
    let mutable sibling = node.previousSibling
    while sibling.IsSome do
        i <- i + 1L
        sibling <- sibling.Value.previousSibling
    i

let rec private rootOf (node: DomNode) =
    match treeParent node with
    | Some parent -> rootOf parent
    | None -> node

let private isInclusiveAncestor (ancestor: DomNode) (node: DomNode) =
    let mutable current = Some node
    let mutable found = false
    while not found && current.IsSome do
        if same current.Value ancestor then found <- true
        else current <- treeParent current.Value
    found

/// The inclusive ancestors of a node, its root first.
let private path (node: DomNode) =
    let rec up (n: DomNode) acc =
        match treeParent n with
        | Some parent -> up parent (n :: acc)
        | None -> n :: acc
    up node []

/// Tree order of two nodes of one tree: negative when `a` precedes `b`.
let private treeOrder (a: DomNode) (b: DomNode) =
    if same a b then 0
    else
        let rec diverge (xs: DomNode list) (ys: DomNode list) =
            match xs, ys with
            | x :: xt, y :: yt when same x y -> diverge xt yt
            | [], _ -> -1  // a is an ancestor of b
            | _, [] -> 1
            | x :: _, y :: _ -> compare (index x) (index y)
        diverge (path a) (path b)

/// The position of boundary point (a, offsetA) relative to (b, offsetB): -1 before, 0 equal,
/// 1 after.
let rec private comparePoints (a: DomNode) (offsetA: int64) (b: DomNode) (offsetB: int64) : int =
    if same a b then compare offsetA offsetB
    elif treeOrder a b > 0 then -(comparePoints b offsetB a offsetA)
    elif isInclusiveAncestor a b then
        let mutable child = b
        while not (match treeParent child with Some p -> same p a | None -> true) do
            child <- (treeParent child).Value
        if index child < offsetA then 1 else -1
    else -1

let private checkPoint (operation: string) (node: DomNode) (offset: int64) =
    if nodeKind node = 10 then
        Binding.throwDomException<unit> "InvalidNodeTypeError"
            ("Failed to execute '" + operation + "' on 'Range': The node provided is of type 'DocumentType'.")
    if offset > nodeLength node then
        Binding.throwDomException<unit> "IndexSizeError"
            ("Failed to execute '" + operation + "' on 'Range': The offset " + string offset + " is larger than the node's length (" + string (nodeLength node) + ").")

let private setStartPoint (self: RangeState) (node: DomNode) (offset: int64) =
    if not (same (rootOf self.StartNode) (rootOf node)) || comparePoints node offset self.EndNode self.EndOffset > 0 then
        self.EndNode <- node
        self.EndOffset <- offset
    self.StartNode <- node
    self.StartOffset <- offset

let private setEndPoint (self: RangeState) (node: DomNode) (offset: int64) =
    if not (same (rootOf self.StartNode) (rootOf node)) || comparePoints node offset self.StartNode self.StartOffset < 0 then
        self.StartNode <- node
        self.StartOffset <- offset
    self.EndNode <- node
    self.EndOffset <- offset

let private parentFor (operation: string) (node: DomNode) =
    match treeParent node with
    | Some parent -> parent
    | None ->
        Binding.throwDomException<DomNode> "InvalidNodeTypeError"
            ("Failed to execute '" + operation + "' on 'Range': the given Node has no parent.")

let setStart (self: RangeState) (node: DomNode) (offset: int64) =
    checkPoint "setStart" node offset
    setStartPoint self node offset

let setEnd (self: RangeState) (node: DomNode) (offset: int64) =
    checkPoint "setEnd" node offset
    setEndPoint self node offset

let setStartBefore (self: RangeState) (node: DomNode) =
    let parent = parentFor "setStartBefore" node
    setStartPoint self parent (index node)

let setStartAfter (self: RangeState) (node: DomNode) =
    let parent = parentFor "setStartAfter" node
    setStartPoint self parent (index node + 1L)

let setEndBefore (self: RangeState) (node: DomNode) =
    let parent = parentFor "setEndBefore" node
    setEndPoint self parent (index node)

let setEndAfter (self: RangeState) (node: DomNode) =
    let parent = parentFor "setEndAfter" node
    setEndPoint self parent (index node + 1L)

let collapse (self: RangeState) (toStart: bool) =
    if toStart then
        self.EndNode <- self.StartNode
        self.EndOffset <- self.StartOffset
    else
        self.StartNode <- self.EndNode
        self.StartOffset <- self.EndOffset

let selectNode (self: RangeState) (node: DomNode) =
    let parent = parentFor "selectNode" node
    let i = index node
    self.StartNode <- parent
    self.StartOffset <- i
    self.EndNode <- parent
    self.EndOffset <- i + 1L

let selectNodeContents (self: RangeState) (node: DomNode) =
    if nodeKind node = 10 then
        Binding.throwDomException<unit> "InvalidNodeTypeError"
            "Failed to execute 'selectNodeContents' on 'Range': The node provided is of type 'DocumentType'."
    self.StartNode <- node
    self.StartOffset <- 0L
    self.EndNode <- node
    self.EndOffset <- nodeLength node

let get_commonAncestorContainer (self: RangeState) =
    let mutable container = self.StartNode
    while not (isInclusiveAncestor container self.EndNode) do
        container <- (treeParent container).Value
    container

let private collapsed (self: RangeState) =
    same self.StartNode self.EndNode && self.StartOffset = self.EndOffset

let compareBoundaryPoints (self: RangeState) (how: int) (sourceValue: JsValue) : int =
    let source =
        match receiver sourceValue with
        | Some range -> range
        | None ->
            Binding.typeError<RangeState>
                "Failed to execute 'compareBoundaryPoints' on 'Range': parameter 2 is not of type 'Range'."
    if how < 0 || how > 3 then
        Binding.throwDomException<unit> "NotSupportedError"
            "Failed to execute 'compareBoundaryPoints' on 'Range': The comparison method provided must be one of 'START_TO_START', 'START_TO_END', 'END_TO_END', or 'END_TO_START'."
    if not (same (rootOf self.StartNode) (rootOf source.StartNode)) then
        Binding.throwDomException<unit> "WrongDocumentError"
            "Failed to execute 'compareBoundaryPoints' on 'Range': The source range is in a different document than this range."
    match how with
    | 0 -> comparePoints self.StartNode self.StartOffset source.StartNode source.StartOffset
    | 1 -> comparePoints self.EndNode self.EndOffset source.StartNode source.StartOffset
    | 2 -> comparePoints self.EndNode self.EndOffset source.EndNode source.EndOffset
    | _ -> comparePoints self.StartNode self.StartOffset source.EndNode source.EndOffset

let cloneRange (self: RangeState) : JsValue =
    let range = AbstractRange.newRange (documentOf self.StartNode)
    range.StartNode <- self.StartNode
    range.StartOffset <- self.StartOffset
    range.EndNode <- self.EndNode
    range.EndOffset <- self.EndOffset
    JsInterop.ofShared range

let detach (_self: RangeState) = ()

let isPointInRange (self: RangeState) (node: DomNode) (offset: int64) =
    if not (same (rootOf node) (rootOf self.StartNode)) then false
    else
        checkPoint "isPointInRange" node offset
        comparePoints node offset self.StartNode self.StartOffset >= 0
        && comparePoints node offset self.EndNode self.EndOffset <= 0

let comparePoint (self: RangeState) (node: DomNode) (offset: int64) : int =
    if not (same (rootOf node) (rootOf self.StartNode)) then
        Binding.throwDomException<unit> "WrongDocumentError"
            "Failed to execute 'comparePoint' on 'Range': The node provided and the Range are not in the same tree."
    checkPoint "comparePoint" node offset
    if comparePoints node offset self.StartNode self.StartOffset < 0 then -1
    elif comparePoints node offset self.EndNode self.EndOffset > 0 then 1
    else 0

let intersectsNode (self: RangeState) (node: DomNode) =
    if not (same (rootOf node) (rootOf self.StartNode)) then false
    else
        match treeParent node with
        | None -> true
        | Some parent ->
            let offset = index node
            comparePoints parent offset self.EndNode self.EndOffset < 0
            && comparePoints parent (offset + 1L) self.StartNode self.StartOffset > 0

// ---- contents (DOM §5.5: contained, partially contained, clone / extract / delete) -------------------

let private contained (self: RangeState) (node: DomNode) =
    same (rootOf node) (rootOf self.StartNode)
    && comparePoints node 0L self.StartNode self.StartOffset > 0
    && comparePoints node (nodeLength node) self.EndNode self.EndOffset < 0

let private partiallyContained (self: RangeState) (node: DomNode) =
    isInclusiveAncestor node self.StartNode <> isInclusiveAncestor node self.EndNode

let private dataOf (node: DomNode) =
    match node.kind with
    | TextNode text -> text
    | CommentNode text -> text
    | _ -> ""

let private substring (node: DomNode) (offset: int64) (count: int64) =
    let data = dataOf node
    let start = int (min offset (int64 data.Length))
    let count = int (max 0L (min count (int64 data.Length - int64 start)))
    data.Substring(start, count)

let private replaceData (ctx: VmDom.Context) (node: DomNode) (offset: int64) (count: int64) (data: string) =
    let length = nodeLength node
    let offset = min offset length
    CharacterData.replaceData ctx node offset (min count (length - offset)) data

/// A copy of a character data node holding `data`.
let private cloneWithData (ctx: VmDom.Context) (node: DomNode) (data: string) =
    let copy = Tree.clone ctx node (documentOf node) false
    CharacterData.set_data ctx copy data
    copy

let private childrenOf (node: DomNode) =
    let mutable result = []
    let mutable child = node.lastChild
    while child.IsSome do
        result <- child.Value :: result
        child <- child.Value.previousSibling
    result

/// The boundary point a range collapses to after its contents are removed: (start node, start
/// offset) when the start node is an inclusive ancestor of the end node, otherwise just after
/// the start node's ancestor that is not one.
let private pointAfterRemoval (self: RangeState) =
    if isInclusiveAncestor self.StartNode self.EndNode then self.StartNode, self.StartOffset
    else
        let mutable reference = self.StartNode
        while (match treeParent reference with
               | Some parent -> not (isInclusiveAncestor parent self.EndNode)
               | None -> false) do
            reference <- (treeParent reference).Value
        (treeParent reference).Value, index reference + 1L

/// "Clone the contents" (move = false) or "extract" them (move = true) of a range.
let rec private contents (ctx: VmDom.Context) (self: RangeState) (move: bool) : DomNode =
    let document = documentOf self.StartNode
    let fragment = VmDom.withOwner ctx document (fun () -> createElement ctx.Factory "#fragment" [])
    if collapsed self then fragment else
    let startNode, startOffset, endNode, endOffset = self.StartNode, self.StartOffset, self.EndNode, self.EndOffset
    if same startNode endNode && isCharacterData startNode then
        let copy = cloneWithData ctx startNode (substring startNode startOffset (endOffset - startOffset))
        Tree.append ctx copy fragment |> ignore
        if move then replaceData ctx startNode startOffset (endOffset - startOffset) ""
        fragment else
    let common = get_commonAncestorContainer self
    let children = childrenOf common
    let firstPartial =
        if isInclusiveAncestor startNode endNode then None
        else children |> List.tryFind (fun c -> partiallyContained self c)
    let lastPartial =
        if isInclusiveAncestor endNode startNode then None
        else children |> List.rev |> List.tryFind (fun c -> partiallyContained self c)
    let containedChildren = children |> List.filter (fun c -> contained self c)
    if containedChildren |> List.exists (fun c -> nodeKind c = 10) then
        Binding.throwDomException<unit> "HierarchyRequestError"
            "Failed to execute 'extractContents' on 'Range': The Range contains a doctype node."
    let newNode, newOffset = if move then pointAfterRemoval self else startNode, startOffset
    match firstPartial with
    | Some first when isCharacterData first ->
        let length = nodeLength startNode
        Tree.append ctx (cloneWithData ctx startNode (substring startNode startOffset (length - startOffset))) fragment |> ignore
        if move then replaceData ctx startNode startOffset (length - startOffset) ""
    | Some first ->
        let copy = Tree.clone ctx first document false
        Tree.append ctx copy fragment |> ignore
        let sub = { StartNode = startNode; StartOffset = startOffset; EndNode = first; EndOffset = nodeLength first }
        Tree.append ctx (contents ctx sub move) copy |> ignore
    | None -> ()
    for child in containedChildren do
        let node = if move then child else Tree.clone ctx child document true
        Tree.append ctx node fragment |> ignore
    match lastPartial with
    | Some last when isCharacterData last ->
        Tree.append ctx (cloneWithData ctx endNode (substring endNode 0L endOffset)) fragment |> ignore
        if move then replaceData ctx endNode 0L endOffset ""
    | Some last ->
        let copy = Tree.clone ctx last document false
        Tree.append ctx copy fragment |> ignore
        let sub = { StartNode = last; StartOffset = 0L; EndNode = endNode; EndOffset = endOffset }
        Tree.append ctx (contents ctx sub move) copy |> ignore
    | None -> ()
    if move then
        self.StartNode <- newNode
        self.StartOffset <- newOffset
        self.EndNode <- newNode
        self.EndOffset <- newOffset
    fragment

let cloneContents (ctx: VmDom.Context) (self: RangeState) = contents ctx self false

let extractContents (ctx: VmDom.Context) (self: RangeState) = contents ctx self true

let deleteContents (ctx: VmDom.Context) (self: RangeState) =
    if not (collapsed self) then
        let startNode, startOffset, endNode, endOffset = self.StartNode, self.StartOffset, self.EndNode, self.EndOffset
        if same startNode endNode && isCharacterData startNode then
            replaceData ctx startNode startOffset (endOffset - startOffset) ""
        else
            // Contained nodes in tree order, without those whose parent is contained too.
            let removals = ResizeArray<DomNode>()
            let rec collect (node: DomNode) =
                for child in childrenOf node do
                    if contained self child then removals.Add child
                    elif partiallyContained self child then collect child
            collect (get_commonAncestorContainer self)
            let newNode, newOffset = pointAfterRemoval self
            if isCharacterData startNode then
                replaceData ctx startNode startOffset (nodeLength startNode - startOffset) ""
            for node in removals do
                match treeParent node with
                | Some _ -> Tree.remove node false
                | None -> ()
            if isCharacterData endNode then replaceData ctx endNode 0L endOffset ""
            self.StartNode <- newNode
            self.StartOffset <- newOffset
            self.EndNode <- newNode
            self.EndOffset <- newOffset

/// Splits a text node at `offset` (Text.splitText without its range updates): the new node, after it.
let private splitText (ctx: VmDom.Context) (node: DomNode) (offset: int64) =
    let length = nodeLength node
    let tail = VmDom.withOwner ctx (documentOf node) (fun () -> createText ctx.Factory (substring node offset (length - offset)))
    match treeParent node with
    | Some parent -> Tree.insert ctx tail parent node.nextSibling false
    | None -> ()
    replaceData ctx node offset (length - offset) ""
    tail

let insertNode (ctx: VmDom.Context) (self: RangeState) (node: DomNode) =
    let start = self.StartNode
    if nodeKind start = 8 || (isText start && (treeParent start).IsNone) || same start node then
        Binding.throwDomException<unit> "HierarchyRequestError"
            "Failed to execute 'insertNode' on 'Range': The node to be inserted cannot be inserted at the start of this range."
    let reference =
        if isText start then Some start
        else
            let mutable child = start.firstChild
            let mutable i = 0L
            while child.IsSome && i < self.StartOffset do
                child <- child.Value.nextSibling
                i <- i + 1L
            child
    let parent =
        match reference with
        | Some r -> (treeParent r).Value
        | None -> start
    Tree.ensurePreInsertionValidity "insertNode" node parent reference
    let reference = if isText start then Some (splitText ctx start self.StartOffset) else reference
    let reference =
        match reference with
        | Some r when same r node -> node.nextSibling
        | other -> other
    if (treeParent node).IsSome then Tree.remove node false
    let newOffset =
        (match reference with Some r -> index r | None -> nodeLength parent)
        + (if nodeKind node = 11 then nodeLength node else 1L)
    Tree.preInsert ctx "insertNode" node parent reference |> ignore
    if collapsed self then
        self.EndNode <- parent
        self.EndOffset <- newOffset

let surroundContents (ctx: VmDom.Context) (self: RangeState) (newParent: DomNode) =
    let rec partialNonText (node: DomNode) =
        childrenOf node |> List.exists (fun c -> (partiallyContained self c && not (isText c)) || partialNonText c)
    if partialNonText (rootOf self.StartNode) then
        Binding.throwDomException<unit> "InvalidStateError"
            "Failed to execute 'surroundContents' on 'Range': The Range has partially selected a non-Text node."
    let kind = nodeKind newParent
    if kind = 9 || kind = 10 || kind = 11 then
        Binding.throwDomException<unit> "InvalidNodeTypeError"
            "Failed to execute 'surroundContents' on 'Range': The node provided is of a type that cannot be used to surround the Range."
    let fragment = extractContents ctx self
    if newParent.firstChild.IsSome then Tree.replaceAll ctx None newParent
    insertNode ctx self newParent
    Tree.append ctx fragment newParent |> ignore
    selectNode self newParent

/// The stringifier: the text of the Text nodes in the range.
let toString (self: RangeState) =
    let startNode, endNode = self.StartNode, self.EndNode
    if same startNode endNode && isText startNode then
        substring startNode self.StartOffset (self.EndOffset - self.StartOffset)
    else
        let text = System.Text.StringBuilder()
        if isText startNode then
            text.Append(substring startNode self.StartOffset (nodeLength startNode - self.StartOffset)) |> ignore
        let rec walk (node: DomNode) =
            for child in childrenOf node do
                if isText child then
                    if contained self child then text.Append(dataOf child) |> ignore
                else walk child
        walk (get_commonAncestorContainer self)
        if isText endNode then text.Append(substring endNode 0L self.EndOffset) |> ignore
        text.ToString()

/// createContextualFragment (HTML §8.5): the markup parsed as a fragment in the context of the
/// start node's element (a document, or an html element, takes a body). Its scripts are inert here
/// (HTML lets them run when the fragment is inserted).
let createContextualFragment (ctx: VmDom.Context) (self: RangeState) (markup: JsValue) =
    let markup = JsInterop.toString markup
    let document = documentOf self.StartNode
    let nodes = VmDom.parseFragment ctx document markup
    let fragment = VmDom.withOwner ctx document (fun () -> createElement ctx.Factory "#fragment" [])
    suppressed (fun () -> for n in nodes do appendChild fragment n)
    for n in nodes do
        if not (isConnected n) then Reactions.tryUpgradeTree n
    fragment

/// Text selection state and operations
module Browser.Selection

open Browser.MutableDom

/// A position within a text node
type TextPosition = { NodeId: NodeId; CharOffset: int }

/// Selection range with anchor (where drag started) and focus (where drag ended)
type SelectionRange = { Anchor: TextPosition; Focus: TextPosition }

/// Normalized selection with Start before End in document order
type NormalizedSelection = { Start: TextPosition; End: TextPosition }

// Module-level mutable state (same pattern as Interactive.fs)
let mutable currentSelection: SelectionRange option = None
let mutable isSelecting: bool = false
let mutable domRoot: DomNode option = None

// Caret blink state
let mutable caretVisible: bool = true
let mutable caretBlinkCounter: int = 0

// Contenteditable focus tracking
let mutable focusedEditableId: NodeId option = None

/// Set the DOM root (call before paint so paint can access it)
let setDomRoot (root: DomNode) = domRoot <- Some root

/// Get the DOM root
let getDomRoot () = domRoot

/// Reset caret blink (call after every edit/move to keep caret visible)
let resetCaretBlink () =
    caretVisible <- true
    caretBlinkCounter <- 0

/// Start a new selection at the given text position
let startSelection (pos: TextPosition) =
    currentSelection <- Some { Anchor = pos; Focus = pos }
    isSelecting <- true
    resetCaretBlink()

/// Update the focus (end point) of the current selection
let updateSelection (pos: TextPosition) =
    match currentSelection with
    | Some sel -> currentSelection <- Some { sel with Focus = pos }
    | None -> ()

/// End the selection (stop tracking mouse)
let endSelection () =
    isSelecting <- false

/// Clear the current selection
let clearSelection () =
    currentSelection <- None
    isSelecting <- false

/// Get the current selection
let getSelection () = currentSelection

/// Check if user is actively dragging a selection
let isActivelySelecting () = isSelecting

/// Compute document order index for each node via DFS walk
/// Returns a map from NodeId to DFS index
let private buildDocumentOrder (root: DomNode) : Map<NodeId, int> =
    let mutable index = 0
    let mutable orderMap = Map.empty
    let rec walk (node: DomNode) =
        orderMap <- Map.add node.id index orderMap
        index <- index + 1
        for child in node.children do
            walk child
    walk root
    orderMap

/// Compare two node IDs by document order (-1, 0, or 1)
let documentOrder (root: DomNode) (aId: NodeId) (bId: NodeId) : int =
    if aId = bId then 0
    else
        let order = buildDocumentOrder root
        match Map.tryFind aId order, Map.tryFind bId order with
        | Some a, Some b -> compare a b
        | _ -> 0

/// Normalize a selection so Start comes before End in document order
let normalize (root: DomNode) (sel: SelectionRange) : NormalizedSelection =
    let cmp = documentOrder root sel.Anchor.NodeId sel.Focus.NodeId
    if cmp < 0 then
        { Start = sel.Anchor; End = sel.Focus }
    elif cmp > 0 then
        { Start = sel.Focus; End = sel.Anchor }
    else
        // Same node: order by char offset
        if sel.Anchor.CharOffset <= sel.Focus.CharOffset then
            { Start = sel.Anchor; End = sel.Focus }
        else
            { Start = sel.Focus; End = sel.Anchor }

/// Get the selected character range for a given text node, or None if not selected
/// Returns (startChar, endChar) where the range is [startChar, endChar)
let getSelectionForNode (norm: NormalizedSelection) (nodeId: NodeId) (textLen: int) (root: DomNode) : (int * int) option =
    if textLen = 0 then None
    else
        let order = buildDocumentOrder root
        match Map.tryFind nodeId order, Map.tryFind norm.Start.NodeId order, Map.tryFind norm.End.NodeId order with
        | Some nodeOrd, Some startOrd, Some endOrd ->
            if nodeOrd < startOrd || nodeOrd > endOrd then
                None  // Node is outside the selection
            elif nodeOrd = startOrd && nodeOrd = endOrd then
                // Selection is within this single node
                let s = max 0 norm.Start.CharOffset
                let e = min textLen norm.End.CharOffset
                if s < e then Some (s, e) else None
            elif nodeOrd = startOrd then
                // Start of selection is in this node
                let s = max 0 norm.Start.CharOffset
                if s < textLen then Some (s, textLen) else None
            elif nodeOrd = endOrd then
                // End of selection is in this node
                let e = min textLen norm.End.CharOffset
                if e > 0 then Some (0, e) else None
            else
                // Node is fully within the selection
                Some (0, textLen)
        | _ -> None

/// Extract selected text by DFS walk from start to end
let extractText (root: DomNode) (norm: NormalizedSelection) : string =
    let order = buildDocumentOrder root
    let startOrd = Map.tryFind norm.Start.NodeId order |> Option.defaultValue -1
    let endOrd = Map.tryFind norm.End.NodeId order |> Option.defaultValue -1
    let sb = System.Text.StringBuilder()
    let rec walk (node: DomNode) =
        match Map.tryFind node.id order with
        | Some nodeOrd when nodeOrd >= startOrd && nodeOrd <= endOrd ->
            match node.kind with
            | TextNode text ->
                if node.id = norm.Start.NodeId && node.id = norm.End.NodeId then
                    let s = max 0 norm.Start.CharOffset
                    let e = min text.Length norm.End.CharOffset
                    if s < e then sb.Append(text.[s..e-1]) |> ignore
                elif node.id = norm.Start.NodeId then
                    let s = max 0 norm.Start.CharOffset
                    if s < text.Length then sb.Append(text.[s..]) |> ignore
                elif node.id = norm.End.NodeId then
                    let e = min text.Length norm.End.CharOffset
                    if e > 0 then sb.Append(text.[..e-1]) |> ignore
                else
                    sb.Append(text) |> ignore
            | ElementNode _ ->
                for child in node.children do
                    walk child
            | CommentNode _ -> ()
        | _ -> ()
    walk root
    sb.ToString()

// --- Caret blink ---

let tickCaretBlink () : bool =
    caretBlinkCounter <- caretBlinkCounter + 1
    if caretBlinkCounter >= 30 then
        caretBlinkCounter <- 0
        caretVisible <- not caretVisible
        true
    else
        false

// --- Caret query ---

let isCollapsed () =
    match currentSelection with
    | Some sel -> sel.Anchor.NodeId = sel.Focus.NodeId && sel.Anchor.CharOffset = sel.Focus.CharOffset
    | None -> false

let getCaretPosition () : TextPosition option =
    match currentSelection with
    | Some sel when sel.Anchor.NodeId = sel.Focus.NodeId && sel.Anchor.CharOffset = sel.Focus.CharOffset ->
        Some sel.Anchor
    | _ -> None

let getCaretForNode (nodeId: NodeId) (textLen: int) : int option =
    if focusedEditableId.IsNone then None
    else
        match getCaretPosition() with
        | Some pos when pos.NodeId = nodeId ->
            Some (min (max 0 pos.CharOffset) textLen)
        | _ -> None

// --- Editability ---

let private findEditableAncestor (nodeId: NodeId) : NodeId option =
    match Browser.Interactive.getNodeById nodeId with
    | Some startNode ->
        let rec walkUp (n: DomNode) =
            let isEditableNode =
                match n.kind with
                | ElementNode (tag, attrs, _, _) ->
                    match tag.ToLowerInvariant() with
                    | "input" ->
                        let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                        inputType = "text" || inputType = "password" || inputType = ""
                    | "textarea" -> true
                    | _ ->
                        match getAttribute n "contenteditable" with
                        | Some "true" -> true
                        | _ -> false
                | _ ->
                    match getAttribute n "contenteditable" with
                    | Some "true" -> true
                    | _ -> false
            if isEditableNode then Some n.id
            else
                match n.parent with
                | Some p -> walkUp p
                | None -> None
        walkUp startNode
    | None -> None

let isNodeEditable (nodeId: NodeId) : bool =
    (findEditableAncestor nodeId).IsSome

let setEditFocus (nodeId: NodeId) =
    focusedEditableId <- findEditableAncestor nodeId

let clearEditFocus () =
    focusedEditableId <- None

let hasEditFocus () : bool =
    focusedEditableId.IsSome

let private getNodeText (nodeId: NodeId) : string option =
    match Browser.Interactive.getNodeById nodeId with
    | Some n ->
        match n.kind with
        | TextNode t -> Some t
        | _ -> None
    | None -> None

// --- Text mutation ---

let deleteSelection () : bool =
    match currentSelection, domRoot with
    | Some sel, Some root ->
        let norm = normalize root sel
        if norm.Start.NodeId = norm.End.NodeId && norm.Start.CharOffset = norm.End.CharOffset then
            false
        else
            match focusedEditableId with
            | None -> false
            | Some _ ->
                if norm.Start.NodeId = norm.End.NodeId then
                    match Browser.Interactive.getNodeById norm.Start.NodeId with
                    | Some textNode ->
                        match textNode.kind with
                        | TextNode txt ->
                            let s = max 0 norm.Start.CharOffset
                            let e = min txt.Length norm.End.CharOffset
                            let before = if s > 0 then txt.[..s-1] else ""
                            let after = if e < txt.Length then txt.[e..] else ""
                            setText textNode (before + after)
                            currentSelection <- Some { Anchor = norm.Start; Focus = norm.Start }
                            resetCaretBlink()
                            true
                        | _ -> false
                    | None -> false
                else
                    let order = buildDocumentOrder root
                    let startOrd = Map.tryFind norm.Start.NodeId order |> Option.defaultValue -1
                    let endOrd = Map.tryFind norm.End.NodeId order |> Option.defaultValue -1
                    let mutable edited = false
                    let rec walkDelete (nd: DomNode) =
                        match Map.tryFind nd.id order with
                        | Some nodeOrd when nodeOrd >= startOrd && nodeOrd <= endOrd ->
                            match nd.kind with
                            | TextNode txt ->
                                if nd.id = norm.Start.NodeId then
                                    let s = max 0 norm.Start.CharOffset
                                    let newTxt = if s > 0 then txt.[..s-1] else ""
                                    setText nd newTxt
                                    edited <- true
                                elif nd.id = norm.End.NodeId then
                                    let e = min txt.Length norm.End.CharOffset
                                    let newTxt = if e < txt.Length then txt.[e..] else ""
                                    setText nd newTxt
                                    edited <- true
                                else
                                    setText nd ""
                                    edited <- true
                            | ElementNode _ ->
                                for child in nd.children do
                                    walkDelete child
                            | CommentNode _ -> ()
                        | _ -> ()
                    walkDelete root
                    if edited then
                        currentSelection <- Some { Anchor = norm.Start; Focus = norm.Start }
                        resetCaretBlink()
                    edited
    | _ -> false

let insertText (newText: string) : bool =
    match focusedEditableId with
    | None -> false
    | Some _ ->
        if not (isCollapsed()) then
            deleteSelection() |> ignore
        match currentSelection with
        | Some sel ->
            match Browser.Interactive.getNodeById sel.Anchor.NodeId with
            | Some textNode ->
                match textNode.kind with
                | TextNode currentTxt ->
                    let offset = min (max 0 sel.Anchor.CharOffset) currentTxt.Length
                    let before = if offset > 0 then currentTxt.[..offset-1] else ""
                    let after = if offset < currentTxt.Length then currentTxt.[offset..] else ""
                    setText textNode (before + newText + after)
                    let newOffset = offset + newText.Length
                    let newPos = { NodeId = sel.Anchor.NodeId; CharOffset = newOffset }
                    currentSelection <- Some { Anchor = newPos; Focus = newPos }
                    resetCaretBlink()
                    true
                | _ -> false
            | None -> false
        | None -> false

let deleteBackward () : bool =
    match focusedEditableId with
    | None -> false
    | Some _ ->
        if not (isCollapsed()) then
            deleteSelection()
        else
            match currentSelection with
            | Some sel ->
                if sel.Anchor.CharOffset > 0 then
                    match Browser.Interactive.getNodeById sel.Anchor.NodeId with
                    | Some textNode ->
                        match textNode.kind with
                        | TextNode txt ->
                            let offset = min sel.Anchor.CharOffset txt.Length
                            let before = if offset > 1 then txt.[..offset-2] else ""
                            let after = if offset < txt.Length then txt.[offset..] else ""
                            setText textNode (before + after)
                            let newPos = { NodeId = sel.Anchor.NodeId; CharOffset = offset - 1 }
                            currentSelection <- Some { Anchor = newPos; Focus = newPos }
                            resetCaretBlink()
                            true
                        | _ -> false
                    | None -> false
                else false
            | None -> false

let deleteForward () : bool =
    match focusedEditableId with
    | None -> false
    | Some _ ->
        if not (isCollapsed()) then
            deleteSelection()
        else
            match currentSelection with
            | Some sel ->
                match Browser.Interactive.getNodeById sel.Anchor.NodeId with
                | Some textNode ->
                    match textNode.kind with
                    | TextNode txt ->
                        if sel.Anchor.CharOffset < txt.Length then
                            let offset = sel.Anchor.CharOffset
                            let before = if offset > 0 then txt.[..offset-1] else ""
                            let after = if offset + 1 < txt.Length then txt.[offset+1..] else ""
                            setText textNode (before + after)
                            resetCaretBlink()
                            true
                        else false
                    | _ -> false
                | None -> false
            | None -> false

// --- Caret movement ---

let moveCaretLeft () =
    match currentSelection, domRoot with
    | Some sel, Some root ->
        if not (isCollapsed()) then
            let norm = normalize root sel
            currentSelection <- Some { Anchor = norm.Start; Focus = norm.Start }
        else
            if sel.Anchor.CharOffset > 0 then
                let newPos = { sel.Anchor with CharOffset = sel.Anchor.CharOffset - 1 }
                currentSelection <- Some { Anchor = newPos; Focus = newPos }
        resetCaretBlink()
    | _ -> ()

let moveCaretRight () =
    match currentSelection, domRoot with
    | Some sel, Some root ->
        if not (isCollapsed()) then
            let norm = normalize root sel
            currentSelection <- Some { Anchor = norm.End; Focus = norm.End }
        else
            match getNodeText sel.Anchor.NodeId with
            | Some txt ->
                if sel.Anchor.CharOffset < txt.Length then
                    let newPos = { sel.Anchor with CharOffset = sel.Anchor.CharOffset + 1 }
                    currentSelection <- Some { Anchor = newPos; Focus = newPos }
            | None -> ()
        resetCaretBlink()
    | _ -> ()

let moveCaretHome () =
    match currentSelection with
    | Some sel ->
        let newPos = { sel.Anchor with CharOffset = 0 }
        currentSelection <- Some { Anchor = newPos; Focus = newPos }
        resetCaretBlink()
    | None -> ()

let moveCaretEnd () =
    match currentSelection with
    | Some sel ->
        match getNodeText sel.Anchor.NodeId with
        | Some txt ->
            let newPos = { sel.Anchor with CharOffset = txt.Length }
            currentSelection <- Some { Anchor = newPos; Focus = newPos }
            resetCaretBlink()
        | None -> ()
    | None -> ()

// --- Clipboard helpers ---

let cutSelection () : string option =
    match currentSelection, domRoot with
    | Some sel, Some root ->
        if isCollapsed() then None
        else
            let norm = normalize root sel
            let txt = extractText root norm
            if txt.Length > 0 then
                deleteSelection() |> ignore
                Some txt
            else None
    | _ -> None

let pasteText (txt: string) : bool =
    insertText txt

/// Interactive state management - hit testing and pseudo-class state updates
module Browser.Interactive

open Browser.MutableDom
open Browser.IncrementalLayout

/// Registry to look up nodes by ID
let mutable private nodeRegistry: Map<NodeId, DomNode> = Map.empty

/// Track currently hovered node for change detection
let mutable private currentHoveredNodeId: NodeId option = None

/// Register a node in the registry
let rec registerNode (node: DomNode) : unit =
    nodeRegistry <- Map.add node.id node nodeRegistry
    for child in node.children do
        registerNode child

/// Clear the registry (call before re-registering)
let clearRegistry () =
    nodeRegistry <- Map.empty
    currentHoveredNodeId <- None

/// Get a node by ID from the registry
let getNodeById (nodeId: NodeId) : DomNode option =
    Map.tryFind nodeId nodeRegistry

/// Hit test to find which box is under a point (x, y)
/// Returns the nodeId of the deepest (most specific) box containing the point
/// Skips boxes with nodeId <= 0 (text runs, pseudo-elements) and returns parent instead
let rec hitTest (x: float) (y: float) (box: MLayoutBox) (absX: float) (absY: float) : NodeId option =
    let boxX = absX + box.x
    let boxY = absY + box.y

    // Check if point is within this box
    if x >= boxX && x < boxX + box.width && y >= boxY && y < boxY + box.height then
        // Check children first (front-to-back, last child painted last = on top)
        let hitChild =
            box.children
            |> List.rev  // Reverse to check last (topmost) child first
            |> List.tryPick (fun child -> hitTest x y child boxX boxY)

        match hitChild with
        | Some nodeId when nodeId > 0 -> Some nodeId  // Valid node ID
        | _ ->
            // No valid child hit, return this box's nodeId (if valid)
            if box.nodeId > 0 then Some box.nodeId else None
    else
        None

/// Hit test to find which text node and character offset is under a point
/// Returns Some (nodeId, charOffset) for the deepest text node at the given position
let rec hitTestText (x: float) (y: float) (box: MLayoutBox) (absX: float) (absY: float) : (MutableDom.NodeId * int) option =
    let boxX = absX + box.x
    let boxY = absY + box.y

    // Check if point is within this box
    if x >= boxX && x < boxX + box.width && y >= boxY && y < boxY + box.height then
        // Check children first (front-to-back, last child painted last = on top)
        let hitChild =
            box.children
            |> List.rev
            |> List.tryPick (fun child -> hitTestText x y child boxX boxY)

        match hitChild with
        | Some _ as result -> result
        | None ->
            // This box itself - check if it's a text node
            if box.tag = "text" && box.nodeId > 0 then
                match box.text with
                | Some text ->
                    let relativeX = x - boxX
                    let glyphs : Browser.PaintHost.GlyphPosition[] = Browser.PaintHost.glyphsForStyle box.style text
                    let letterSpacing = box.style.LetterSpacing |> Option.defaultValue 0.0
                    // Find which character the click falls on using glyph positions
                    let mutable charOffset = text.Length
                    for i = 0 to glyphs.Length - 1 do
                        let glyphX = glyphs.[i].XOffset + float glyphs.[i].Cluster * letterSpacing
                        let midpoint = glyphX + (glyphs.[i].Advance + letterSpacing) / 2.0
                        if relativeX < midpoint && glyphs.[i].Cluster < charOffset then
                            charOffset <- glyphs.[i].Cluster
                    let clamped = max 0 (min charOffset text.Length)
                    Some (box.nodeId, clamped)
                | None -> None
            else
                None
    else
        None

/// Check if a point is over text (for cursor changes)
let isOverText (x: float) (y: float) (box: MLayoutBox) : bool =
    hitTestText x y box 0.0 0.0 |> Option.isSome

/// Update hover state based on mouse position
/// Clears hover on all nodes, then sets hover on the hit node AND all its ancestors
/// (In CSS, hovering over a child also triggers :hover on all ancestor elements)
/// Returns true if hover state changed (for efficient re-rendering)
let updateHoverState (x: float) (y: float) (layoutRoot: MLayoutBox) (rootNode: DomNode) : bool =
    // Find which node is under cursor
    let newHoveredNodeId = hitTest x y layoutRoot 0.0 0.0

    // Check if hover target changed
    if newHoveredNodeId = currentHoveredNodeId then
        false  // No change
    else
        // Hover changed - update state
        currentHoveredNodeId <- newHoveredNodeId

        // Clear all hover states
        clearAllHover rootNode

        // Find node under cursor and set hover on it and all ancestors
        match newHoveredNodeId with
        | Some nodeId ->
            match getNodeById nodeId with
            | Some node ->
                // Set hover on target node and walk up parent chain
                let rec setHoverAncestors (n: DomNode) =
                    setHovered n true
                    match n.parent with
                    | Some parent -> setHoverAncestors parent
                    | None -> ()
                setHoverAncestors node
            | None -> ()
        | None -> ()

        true  // Changed

/// Handle mouse down - set active state
let handleMouseDown (x: float) (y: float) (layoutRoot: MLayoutBox) : unit =
    match hitTest x y layoutRoot 0.0 0.0 with
    | Some nodeId ->
        match getNodeById nodeId with
        | Some node -> setActive node true
        | None -> ()
    | None -> ()

/// Handle mouse up - clear active state
let handleMouseUp (x: float) (y: float) (layoutRoot: MLayoutBox) : unit =
    match hitTest x y layoutRoot 0.0 0.0 with
    | Some nodeId ->
        match getNodeById nodeId with
        | Some node -> setActive node false
        | None -> ()
    | None -> ()

/// Handle focus event - set focus on target, clear others
let handleFocus (targetNode: DomNode) (rootNode: DomNode) : unit =
    // Clear all focus states
    let rec clearFocus (node: DomNode) =
        setFocused node false
        for child in node.children do
            clearFocus child

    clearFocus rootNode

    // Set focus on target
    setFocused targetNode true

/// Handle blur event - clear focus on target
let handleBlur (targetNode: DomNode) : unit =
    setFocused targetNode false

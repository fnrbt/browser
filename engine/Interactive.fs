/// Interactive state management - hit testing and pseudo-class state updates
module Browser.Interactive

open Browser.MutableDom
open Browser.IncrementalLayout

/// Registry to look up nodes by ID
let mutable private nodeRegistry: Map<NodeId, DomNode> = Map.empty

/// Track currently hovered node for change detection
let mutable private currentHoveredNodeId: NodeId option = None

// Pointer moves typically stay over the same icon. Key by the immutable layout
// box, not its node ID: a new layout can change its viewport, style or paths.
let mutable private lastSvgScene: (MLayoutBox * SvgLayout.Scene) option = None

/// The root last registered whole: a lookup that misses re-registers from it.
let mutable private registryRoot: DomNode option = None

let rec private registerTree (node: DomNode) : unit =
    nodeRegistry <- Map.add node.id node nodeRegistry
    for child in node.children do
        registerTree child

/// Register a node in the registry
let registerNode (node: DomNode) : unit =
    // The first parentless node after clearRegistry is the page root; later parentless ones are
    // fragments registered before their insertion (NativeBridge InsertAdjacentHTML).
    if node.parent.IsNone && registryRoot.IsNone then registryRoot <- Some node
    registerTree node

/// Clear the registry (call before re-registering)
let clearRegistry () =
    nodeRegistry <- Map.empty
    registryRoot <- None
    currentHoveredNodeId <- None
    lastSvgScene <- None

/// Get a node by ID from the registry. Nodes a script inserted after the page was registered
/// (every element React renders) are not in it: a miss registers the tree again and retries,
/// or hit testing found the box and clicks, focus and hover silently did nothing.
let getNodeById (nodeId: NodeId) : DomNode option =
    match Map.tryFind nodeId nodeRegistry with
    | Some node -> Some node
    | None ->
        match registryRoot with
        | Some root ->
            nodeRegistry <- Map.empty
            registerTree root
            Map.tryFind nodeId nodeRegistry
        | None -> None

/// Match the painter's overflow clipping; visible overflow remains hittable.
let private permitsChildHit x y boxX boxY (box: MLayoutBox) =
    let clips =
        match box.style.OverflowX, box.style.OverflowY with
        | Some Browser.Style.Hidden, _ | _, Some Browser.Style.Hidden
        | Some Browser.Style.Scroll, _ | _, Some Browser.Style.Scroll
        | Some Browser.Style.Auto, _ | _, Some Browser.Style.Auto
        | Some Browser.Style.Clip, _ | _, Some Browser.Style.Clip -> true
        | _ -> false
    if not clips then true
    else
        let border = box.style.BoxModel.Border
        let padding = box.style.BoxModel.Padding
        let isClip = box.style.OverflowX = Some Browser.Style.Clip || box.style.OverflowY = Some Browser.Style.Clip
        let clipBox = if isClip then box.style.OverflowClipBox |> Option.defaultValue Browser.Style.ClipPaddingBox else Browser.Style.ClipPaddingBox
        let margin = if isClip then box.style.OverflowClipMargin |> Option.defaultValue 0.0 else 0.0
        let struct (left, top, right, bottom) =
            match clipBox with
            | Browser.Style.ClipBorderBox -> struct (0.0, 0.0, 0.0, 0.0)
            | Browser.Style.ClipPaddingBox | Browser.Style.ClipText -> struct (border.Left.Width, border.Top.Width, border.Right.Width, border.Bottom.Width)
            | Browser.Style.ClipContentBox ->
                struct (border.Left.Width + padding.Left, border.Top.Width + padding.Top,
                        border.Right.Width + padding.Right, border.Bottom.Width + padding.Bottom)
        x >= boxX + left - margin && x < boxX + box.width - right + margin
        && y >= boxY + top - margin && y < boxY + box.height - bottom + margin

/// Hit test to find which box is under a point (x, y)
/// Returns the nodeId of the deepest (most specific) box containing the point
/// Skips boxes with nodeId <= 0 (text runs, pseudo-elements) and returns parent instead
let rec private hitStacked (stacking: StackingPlan) (x: float) (y: float) (box: MLayoutBox) (absX: float) (absY: float) : NodeId option =
    let boxX = absX + box.x
    let boxY = absY + box.y
    match SvgLayout.outerMatrix box with
    | None when Browser.Style.insidePositionedClip box.style box.width box.height (x-boxX) (y-boxY) ->
        hitInBox stacking x y box boxX boxY
    | None -> None
    | Some m ->
        match Browser.Svg.Geometry.invertPoint m (x - boxX, y - boxY) with
        | Some (lx, ly) when Browser.Style.insidePositionedClip box.style box.width box.height lx ly ->
            hitInBox stacking (lx + boxX) (ly + boxY) box boxX boxY
        | _ -> None

and private hitInBox (stacking: StackingPlan) x y (box: MLayoutBox) boxX boxY =

    let inside = x >= boxX && x < boxX + box.width && y >= boxY && y < boxY + box.height
    let hitChild =
        if box.tag = "svg" then
            if not inside then None
            else
                let scene =
                    match lastSvgScene with
                    | Some (previous, scene) when obj.ReferenceEquals(previous, box) -> scene
                    | _ ->
                        let scene = SvgLayout.build box
                        lastSvgScene <- Some (box, scene)
                        scene
                SvgLayout.hit scene (x - boxX) (y - boxY) |> Option.map (fun shape -> shape.nodeId)
        elif permitsChildHit x y boxX boxY box then
            let mutable best = None
            match stacking.TryGetValue(box :> obj) with
            | true, children ->
                for child in children do
                    match hitStacked stacking x y child.Box (boxX + child.OffsetX) (boxY + child.OffsetY) with
                    | Some nodeId when nodeId > 0 -> best <- Some nodeId
                    | _ -> ()
            | false, _ ->
                let mutable bestLayer = struct (System.Int32.MinValue, 0)
                for child in box.children do
                    match hitStacked stacking x y child boxX boxY with
                    | Some nodeId when nodeId > 0 ->
                        let l = childStackLayer box child
                        let struct (r, z) = l
                        let struct (br, bz) = bestLayer
                        if r > br || (r = br && z >= bz) then
                            best <- Some nodeId
                            bestLayer <- l
                    | _ -> ()
            best
        else None
    match hitChild with
    | Some _ -> hitChild
    | None when inside && box.nodeId > 0 && box.style.PointerEvents <> Some "none" &&
                box.style.Visibility <> Some Browser.Style.VisibilityHidden &&
                box.style.Visibility <> Some Browser.Style.VisibilityCollapse -> Some box.nodeId
    | None -> None

let hitTest x y box absX absY =
    hitStacked (stackingPlan box) x y box absX absY

/// Hit test to find which text node and character offset is under a point
/// Returns Some (nodeId, charOffset) for the deepest text node at the given position
let rec hitTestText (x: float) (y: float) (box: MLayoutBox) (absX: float) (absY: float) : (MutableDom.NodeId * int) option =
    let boxX = absX + box.x
    let boxY = absY + box.y

    // Check if point is within this box
    if x >= boxX && x < boxX + box.width && y >= boxY && y < boxY + box.height &&
       Browser.Style.insidePositionedClip box.style box.width box.height (x-boxX) (y-boxY) then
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
                    let glyphs : Browser.TextMetrics.GlyphPosition[] = Browser.TextMetrics.glyphsForStyle box.style text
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

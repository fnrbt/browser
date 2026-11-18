/// Interactive browser window with event loop
module Browser.InteractiveWindow

open System
open System.Drawing
open System.Windows.Forms
open SkiaSharp
open Browser
open Browser.MutableDom
open Browser.IncrementalLayout

/// Event types for the event queue
type BrowserEvent =
    | MouseMove of x: int * y: int * modifiers: Keys
    | MouseDown of x: int * y: int * button: MouseButtons * modifiers: Keys
    | MouseUp of x: int * y: int * button: MouseButtons * modifiers: Keys
    | MouseWheel of x: int * y: int * delta: int
    | KeyDown of key: Keys * modifiers: Keys
    | KeyUp of key: Keys * modifiers: Keys
    | KeyPress of char: char * modifiers: Keys
    | Resize of width: int * height: int
    | TimerTick
    | Render

/// Timer entry for setTimeout/setInterval
type TimerEntry = {
    FireTime: float
    CallbackId: int
    IsInterval: bool
    IntervalMs: int
}

/// Active CSS transition for a node
type ActiveTransition = {
    NodeId: MutableDom.NodeId
    StartStyle: Style.Style
    EndStyle: Style.Style
    StartTime: float  // ms from Stopwatch
}

/// Active CSS animation for a node
type ActiveAnimation = {
    NodeId: MutableDom.NodeId
    AnimationName: string
    Keyframes: (float * Style.Style) list  // (percentage, resolved style) — sorted
    BaseStyle: Style.Style
    Duration: float
    Delay: float
    Timing: Style.TransitionTiming
    IterationCount: float option   // None = infinite
    Direction: Style.AnimationDirection
    FillMode: Style.AnimationFillMode
    StartTime: float
}

/// Browser state
type BrowserState = {
    mutable DomRoot: DomNode
    mutable LayoutRoot: MLayoutBox
    mutable LayoutCache: LayoutCache
    mutable Stylesheet: CssParser.StyleSheet
    mutable DrawOps: DrawOp.DrawOp list
    mutable Width: int
    mutable Height: int
    mutable NeedsRender: bool
    mutable MouseX: int
    mutable MouseY: int
    mutable ShowDebugBoxes: bool
    Factory: NodeFactory
    Stats: LayoutStats
    mutable SharedRegion: SharedMemory.SharedRegion option
    mutable Handles: NativeBridge.HandleTable option
    // Batch B: Event model
    mutable NextEventId: int
    mutable PendingDefaults: Map<int, unit -> unit>
    mutable StoppedEvents: Set<int>
    // Batch C: Scroll
    mutable ScrollState: Map<MutableDom.NodeId, float * float>
    mutable LayoutBoxMap: Map<MutableDom.NodeId, MLayoutBox>
    // Batch D: Timers & stylesheets
    mutable TimerQueue: TimerEntry list
    mutable RafCallbacks: int list
    Stopwatch: System.Diagnostics.Stopwatch
    mutable DynamicStylesheets: CssParser.StyleSheet list
    // Batch E: Forms
    mutable FormValues: Map<MutableDom.NodeId, string>
    // Batch I: Double-click detection
    mutable LastClickTime: float
    mutable LastClickPos: int * int
    // Document properties
    mutable DocumentTitle: string
    // CSS Transitions
    ActiveTransitions: ResizeArray<ActiveTransition>
    // CSS Animations
    ActiveAnimations: ResizeArray<ActiveAnimation>
    mutable KeyframeMap: Map<string, (float * CssParser.Declaration list) list>
    // Dirty-rect tracking
    mutable PrevLayoutRoot: MLayoutBox option
    mutable LastJsDoorbell: int64
}

/// Generate debug draw ops showing layout box boundaries
let rec debugBoxOps (box: MLayoutBox) (absX: float) (absY: float) : DrawOp.DrawOp list =
    let boxX = absX + box.x
    let boxY = absY + box.y
    // Only draw boxes for elements with valid nodeId (skip text runs)
    let thisBox =
        if box.nodeId > 0 then
            [ DrawOp.SetStrokeColor(DrawOp.Color.rgba 255uy 0uy 0uy 128uy); DrawOp.StrokeRect(boxX, boxY, box.width, box.height) ]
        else
            []
    let childBoxes = box.children |> List.collect (fun child -> debugBoxOps child boxX boxY)
    thisBox @ childBoxes

/// Create initial browser state from HTML/CSS
let createState (html: string) (css: string) (width: int) (height: int) =
    let dom = HtmlParser.parse html
    let stylesheet = CssParser.parse css
    let factory = createFactory()
    let mutableRoot = fromDomNode factory dom
    let ctx = Units.Context.defaults
    let stats = createStats()
    let (layoutBox, cache) = layoutRoot mutableRoot (float width) (float height) stylesheet ctx Map.empty stats
    let drawOps = Paint.paint layoutBox

    // Register all nodes once for hit testing
    Interactive.clearRegistry()
    Interactive.registerNode mutableRoot

    {
        DomRoot = mutableRoot
        LayoutRoot = layoutBox
        LayoutCache = cache
        Stylesheet = stylesheet
        DrawOps = drawOps
        Width = width
        Height = height
        NeedsRender = false
        MouseX = 0
        MouseY = 0
        ShowDebugBoxes = false
        Factory = factory
        Stats = stats
        SharedRegion = None
        Handles = None
        NextEventId = 1
        PendingDefaults = Map.empty
        StoppedEvents = Set.empty
        ScrollState = Map.empty
        LayoutBoxMap = Map.empty
        TimerQueue = []
        RafCallbacks = []
        Stopwatch = System.Diagnostics.Stopwatch.StartNew()
        DynamicStylesheets = []
        FormValues = Map.empty
        LastClickTime = 0.0
        LastClickPos = (0, 0)
        DocumentTitle = ""
        ActiveTransitions = ResizeArray<ActiveTransition>()
        ActiveAnimations = ResizeArray<ActiveAnimation>()
        KeyframeMap = Cascade.extractKeyframes stylesheet
        PrevLayoutRoot = None
        LastJsDoorbell = 0L
    }

/// Find bounding keyframes for a given percentage
let findBoundingKeyframes (pct: float) (kfs: (float * Style.Style) list) =
    let mutable before = List.head kfs
    let mutable after = List.last kfs
    for kf in kfs do
        if fst kf <= pct then before <- kf
    for kf in List.rev kfs do
        if fst kf >= pct then after <- kf
    (before, after)

/// Calculate the animated style at the current time
let animateStyle (anim: ActiveAnimation) (now: float) : Style.Style option =
    let elapsed = now - anim.StartTime - anim.Delay
    if elapsed < 0.0 then
        match anim.FillMode with
        | Style.AnimationBackwards | Style.AnimationBoth ->
            Some (snd anim.Keyframes.[0])
        | _ -> None
    elif anim.Duration <= 0.0 then None
    else
        let totalIter = elapsed / anim.Duration
        let maxIter = anim.IterationCount |> Option.defaultValue infinity
        if totalIter >= maxIter then
            match anim.FillMode with
            | Style.AnimationForwards | Style.AnimationBoth ->
                Some (snd (List.last anim.Keyframes))
            | _ -> None
        else
            let frac = totalIter - floor totalIter
            let pct =
                match anim.Direction with
                | Style.AnimationNormal -> frac * 100.0
                | Style.AnimationReverse -> (1.0 - frac) * 100.0
                | Style.AnimationAlternate ->
                    if int (floor totalIter) % 2 = 0 then frac * 100.0
                    else (1.0 - frac) * 100.0
                | Style.AnimationAlternateReverse ->
                    if int (floor totalIter) % 2 = 0 then (1.0 - frac) * 100.0
                    else frac * 100.0
            let (bPct, bStyle), (aPct, aStyle) = findBoundingKeyframes pct anim.Keyframes
            let local = if aPct = bPct then 1.0
                        else (pct - bPct) / (aPct - bPct)
            let eased = Transition.applyEasing anim.Timing local
            Some (Transition.interpolateStyle bStyle aStyle "all" eased Style.Linear)

/// Detect style changes between previous and current layout, starting transitions
let detectTransitions (state: BrowserState) (prevStyles: Map<MutableDom.NodeId, Style.Style>) =
    let now = state.Stopwatch.Elapsed.TotalMilliseconds
    for KeyValue(nodeId, oldStyle) in prevStyles do
        match Map.tryFind nodeId state.LayoutBoxMap with
        | Some newBox when newBox.style <> oldStyle ->
            match newBox.style.Transition with
            | Some transitions when not transitions.IsEmpty ->
                state.ActiveTransitions.RemoveAll(fun t -> t.NodeId = nodeId) |> ignore
                state.ActiveTransitions.Add({
                    NodeId = nodeId; StartStyle = oldStyle
                    EndStyle = newBox.style; StartTime = now })
            | _ -> ()
        | _ -> ()

/// Build a map from nodeId to MLayoutBox by walking the layout tree
let rec private buildLayoutBoxMap (box: MLayoutBox) (acc: Map<MutableDom.NodeId, MLayoutBox>) : Map<MutableDom.NodeId, MLayoutBox> =
    let acc = if box.nodeId > 0 then Map.add box.nodeId box acc else acc
    box.children |> List.fold (fun a child -> buildLayoutBoxMap child a) acc

/// Get scroll position for a node
let getScrollPosition (state: BrowserState) (nodeId: MutableDom.NodeId) =
    state.ScrollState |> Map.tryFind nodeId |> Option.defaultValue (0.0, 0.0)

/// Set scroll position for a node
let setScrollPosition (state: BrowserState) (nodeId: MutableDom.NodeId) (sx: float) (sy: float) =
    state.ScrollState <- Map.add nodeId (max 0.0 sx, max 0.0 sy) state.ScrollState

/// Re-layout and paint
let updateLayout (state: BrowserState) =
    Browser.Selection.setDomRoot state.DomRoot
    let ctx = Units.Context.defaults
    // Merge base stylesheet with dynamic stylesheets
    let mergedStylesheet = state.Stylesheet @ (state.DynamicStylesheets |> List.concat)
    state.KeyframeMap <- Cascade.extractKeyframes mergedStylesheet
    // Images and iframes that arrived since the last frame (engine/ResourceStore.fs).
    Browser.EngineResources.settle () |> ignore
    let (layoutBox, newCache) = layoutRoot state.DomRoot (float state.Width) (float state.Height) mergedStylesheet ctx state.LayoutCache state.Stats
    state.LayoutRoot <- layoutBox
    state.LayoutCache <- newCache
    state.LayoutBoxMap <- buildLayoutBoxMap layoutBox Map.empty
    // Track previous layout for dirty-rect optimization
    state.PrevLayoutRoot <- Some state.LayoutRoot
    Paint.setScrollState state.ScrollState
    Paint.setFormValues state.FormValues
    Browser.ImageHandles.setCanvasFramebuffers (Some (App.BrowserDomBridge.getCanvasFramebuffers()))

    // Scan for new CSS animations
    let now = state.Stopwatch.Elapsed.TotalMilliseconds
    for KeyValue(nodeId, box) in state.LayoutBoxMap do
        match box.style.Animation with
        | Some anims ->
            for anim in anims do
                if anim.Name <> "" && anim.PlayState = Style.AnimationRunning &&
                   not (state.ActiveAnimations |> Seq.exists (fun a ->
                       a.NodeId = nodeId && a.AnimationName = anim.Name)) then
                    match Map.tryFind anim.Name state.KeyframeMap with
                    | Some frames when not frames.IsEmpty ->
                        let resolved = frames |> List.map (fun (pct, decls) ->
                            let kfComputed = decls |> List.fold (fun acc d ->
                                Map.add d.Property d.Value acc) Map.empty
                            (pct, Cascade.valueToStyle ctx kfComputed))
                        state.ActiveAnimations.Add({
                            NodeId = nodeId; AnimationName = anim.Name
                            Keyframes = resolved; BaseStyle = box.style
                            Duration = anim.Duration; Delay = anim.Delay
                            Timing = anim.Timing
                            IterationCount = anim.IterationCount
                            Direction = anim.Direction
                            FillMode = anim.FillMode
                            StartTime = now })
                    | _ -> ()
        | None -> ()

    // Build style overrides: animation overrides first, then transition overrides win
    let mutable overrides = Map.empty
    for anim in state.ActiveAnimations do
        match animateStyle anim now with
        | Some s -> overrides <- Map.add anim.NodeId s overrides
        | None -> ()
    for t in state.ActiveTransitions do
        let elapsed = now - t.StartTime
        let interpolated = Transition.interpolateAtTime t.StartStyle t.EndStyle elapsed
        overrides <- Map.add t.NodeId interpolated overrides
    Paint.setStyleOverrides overrides
    state.DrawOps <- Paint.paint layoutBox

/// Get a computed style property value as a string for a given node
let getComputedStyleValue (state: BrowserState) (nodeId: MutableDom.NodeId) (property: string) : string option =
    match Map.tryFind nodeId state.LayoutBoxMap with
    | None -> None
    | Some box ->
        let s = box.style
        let bm = s.BoxModel
        match property.ToLowerInvariant() with
        | "color" ->
            let c = s.Color
            Some (sprintf "rgb(%d, %d, %d)" c.R c.G c.B)
        | "background-color" ->
            match s.BackgroundColor with
            | Some c -> Some (sprintf "rgb(%d, %d, %d)" c.R c.G c.B)
            | None -> Some "transparent"
        | "font-size" -> Some (sprintf "%.0fpx" s.FontSize)
        | "font-family" ->
            match s.FontFamily with
            | [] -> Some "serif"
            | families -> Some (families |> String.concat ", ")
        | "font-weight" ->
            match s.FontWeight with
            | Style.Normal -> Some "400"
            | Style.Bold -> Some "700"
            | Style.Weight w -> Some (string w)
        | "font-style" ->
            match s.FontStyle with
            | Style.NormalStyle -> Some "normal"
            | Style.Italic -> Some "italic"
            | Style.Oblique -> Some "oblique"
        | "display" ->
            match s.Display with
            | Style.Block -> Some "block"
            | Style.Inline -> Some "inline"
            | Style.InlineBlock -> Some "inline-block"
            | Style.Flex -> Some "flex"
            | Style.InlineFlex -> Some "inline-flex"
            | Style.Grid -> Some "grid"
            | Style.Table -> Some "table"
            | Style.InlineTable -> Some "inline-table"
            | Style.TableRow -> Some "table-row"
            | Style.TableCell -> Some "table-cell"
            | Style.TableRowGroup -> Some "table-row-group"
            | Style.TableColumn -> Some "table-column"
            | Style.TableColumnGroup -> Some "table-column-group"
            | Style.TableCaption -> Some "table-caption"
            | Style.ListItem -> Some "list-item"
            | Style.RunIn -> Some "run-in"
            | Style.FlowRoot -> Some "flow-root"
            | Style.Contents -> Some "contents"
            | Style.DisplayNone -> Some "none"
        | "width" -> Some (sprintf "%.0fpx" box.width)
        | "height" -> Some (sprintf "%.0fpx" box.height)
        | "position" ->
            match s.Position with
            | Style.Static -> Some "static"
            | Style.Relative -> Some "relative"
            | Style.Absolute -> Some "absolute"
            | Style.Fixed -> Some "fixed"
            | Style.Sticky -> Some "sticky"
        | "overflow-x" ->
            match s.OverflowX with
            | Some Style.Visible -> Some "visible"
            | Some Style.Hidden -> Some "hidden"
            | Some Style.Scroll -> Some "scroll"
            | Some Style.Auto -> Some "auto"
            | Some Style.Clip -> Some "clip"
            | None -> Some "visible"
        | "overflow-y" ->
            match s.OverflowY with
            | Some Style.Visible -> Some "visible"
            | Some Style.Hidden -> Some "hidden"
            | Some Style.Scroll -> Some "scroll"
            | Some Style.Auto -> Some "auto"
            | Some Style.Clip -> Some "clip"
            | None -> Some "visible"
        | "overflow-clip-margin" ->
            let visualBox =
                match s.OverflowClipBox with
                | Some Style.ClipBorderBox -> Some "border-box"
                | Some Style.ClipContentBox -> Some "content-box"
                | Some Style.ClipPaddingBox | None -> None
            let length = s.OverflowClipMargin |> Option.defaultValue 0.0
            match visualBox with
            | Some box -> Some (sprintf "%s %.0fpx" box length)
            | None -> Some (sprintf "%.0fpx" length)
        | "opacity" ->
            match s.Opacity with
            | Some o -> Some (sprintf "%g" o)
            | None -> Some "1"
        | "margin-top" -> Some (sprintf "%.0fpx" bm.Margin.Top)
        | "margin-right" -> Some (sprintf "%.0fpx" bm.Margin.Right)
        | "margin-bottom" -> Some (sprintf "%.0fpx" bm.Margin.Bottom)
        | "margin-left" -> Some (sprintf "%.0fpx" bm.Margin.Left)
        | "padding-top" -> Some (sprintf "%.0fpx" bm.Padding.Top)
        | "padding-right" -> Some (sprintf "%.0fpx" bm.Padding.Right)
        | "padding-bottom" -> Some (sprintf "%.0fpx" bm.Padding.Bottom)
        | "padding-left" -> Some (sprintf "%.0fpx" bm.Padding.Left)
        | "z-index" ->
            match s.ZIndex with
            | Some z -> Some (string z)
            | None -> Some "auto"
        | "visibility" ->
            match s.Visibility with
            | Some Style.VisibilityVisible -> Some "visible"
            | Some Style.VisibilityHidden -> Some "hidden"
            | Some Style.VisibilityCollapse -> Some "collapse"
            | None -> Some "visible"
        | "line-height" ->
            match s.LineHeight with
            | Some lh -> Some (sprintf "%.0fpx" lh)
            | None -> Some "normal"
        | "text-align" ->
            match s.TextAlign with
            | Some ta -> Some ta
            | None -> Some "start"
        | _ -> None

/// Allocate a unique event ID
let allocEventId (state: BrowserState) =
    let id = state.NextEventId
    state.NextEventId <- id + 1
    id

/// Enqueue a default action for an event (can be cancelled by JS)
let enqueueDefault (state: BrowserState) (eventId: int) (action: unit -> unit) =
    state.PendingDefaults <- Map.add eventId action state.PendingDefaults

/// Execute all pending default actions (call after processing JS messages)
let executeDefaults (state: BrowserState) =
    for KeyValue(eid, action) in state.PendingDefaults do
        if not (state.StoppedEvents.Contains(eid)) then
            action()
    state.PendingDefaults <- Map.empty
    state.StoppedEvents <- Set.empty

/// Dispatch a DOM event to JS listeners. Walks target→root for bubbling.
/// sendFn receives targetHandle and currentTargetHandle.
/// Returns true if any listener was notified.
let dispatchDomEvent
    (state: BrowserState)
    (targetNodeId: MutableDom.NodeId)
    (eventName: string)
    (eventId: int)
    (sendFn: int -> int -> bool)
    : bool =
    match state.SharedRegion, state.Handles with
    | Some _region, Some handles ->
        let targetHandle =
            match Interactive.getNodeById targetNodeId with
            | Some n -> handles.TryGetHandle(n) |> Option.defaultValue 0
            | None -> 0
        let mutable dispatched = false
        let rec bubble (nodeId: MutableDom.NodeId) =
            if state.StoppedEvents.Contains(eventId) then ()
            else
                match Interactive.getNodeById nodeId with
                | Some node ->
                    let listeners = MutableDom.getEventListeners node eventName
                    if not listeners.IsEmpty then
                        match handles.TryGetHandle(node) with
                        | Some ctHandle ->
                            sendFn targetHandle ctHandle |> ignore
                            dispatched <- true
                        | None -> ()
                    match node.parent with
                    | Some parent -> bubble parent.id
                    | None -> ()
                | None -> ()
        bubble targetNodeId
        dispatched
    | _ -> false

/// Check if a node is a text-like input element
let private isTextInput (nodeId: MutableDom.NodeId) : bool =
    match Interactive.getNodeById nodeId with
    | Some node ->
        match node.kind with
        | ElementNode (tag, attrs, _, _) when tag = "input" ->
            let inputType = match Map.tryFind "type" attrs with Some t -> t.ToLowerInvariant() | None -> "text"
            inputType = "text" || inputType = "password" || inputType = ""
        | _ -> false
    | None -> false

/// Convert WinForms Keys modifiers to NativeBridge modifier flags
let getModifiers (keys: Keys) : uint16 =
    let mutable flags = 0us
    if keys.HasFlag(Keys.Control) then flags <- flags ||| NativeBridge.ModifierFlags.Ctrl
    if keys.HasFlag(Keys.Shift) then flags <- flags ||| NativeBridge.ModifierFlags.Shift
    if keys.HasFlag(Keys.Alt) then flags <- flags ||| NativeBridge.ModifierFlags.Alt
    flags

/// Get the current form value for a node, falling back to the "value" attribute
let private getFormValue (state: BrowserState) (nodeId: MutableDom.NodeId) : string =
    match Map.tryFind nodeId state.FormValues with
    | Some v -> v
    | None ->
        match Interactive.getNodeById nodeId with
        | Some node -> MutableDom.getAttribute node "value" |> Option.defaultValue ""
        | None -> ""

/// Process a browser event
let processEvent (state: BrowserState) (event: BrowserEvent) =
    match event with
    | MouseMove (x, y, mods) ->
        state.MouseX <- x
        state.MouseY <- y
        let modFlags = getModifiers mods

        // Dispatch mousemove to JS listeners
        let eid = allocEventId state
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mousemove" eid (fun tH ctH ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseMove eid tH ctH (float32 x) (float32 y) 0us modFlags)
            |> ignore
        | None -> ()

        // Update selection if dragging
        if Browser.Selection.isActivelySelecting() then
            match Interactive.hitTestText (float x) (float y) state.LayoutRoot 0.0 0.0 with
            | Some (nodeId, charOffset) ->
                Browser.Selection.updateSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
                state.NeedsRender <- true
            | None -> ()

        // Snapshot styles before hover change (for transition detection)
        let prevStyles =
            state.LayoutBoxMap
            |> Map.filter (fun _ box -> box.style.Transition.IsSome)
            |> Map.map (fun _ box -> box.style)

        // Update hover state - only re-render if hover target changed
        let hoverChanged = Interactive.updateHoverState (float x) (float y) state.LayoutRoot state.DomRoot
        if hoverChanged then
            updateLayout state  // recomputes styles
            detectTransitions state prevStyles
            state.NeedsRender <- true

    | MouseDown (x, y, button, mods) ->
        let modFlags = getModifiers mods
        // Dispatch mousedown to JS listeners
        let eid = allocEventId state
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mousedown" eid (fun tH ctH ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseDown eid tH ctH (float32 x) (float32 y) (uint16 button) modFlags)
            |> ignore
        | None -> ()

        // Double-click detection
        let now = state.Stopwatch.Elapsed.TotalMilliseconds
        let (lx, ly) = state.LastClickPos
        if now - state.LastClickTime < 300.0 && abs (x - lx) < 5 && abs (y - ly) < 5 then
            // Double-click — dispatch dblclick event
            let dblEid = allocEventId state
            match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
            | Some nodeId ->
                dispatchDomEvent state nodeId "dblclick" dblEid (fun tH ctH ->
                    NativeBridge.sendMouseEvent state.SharedRegion.Value
                        NativeBridge.MouseSubType.DblClick dblEid tH ctH (float32 x) (float32 y) (uint16 button) modFlags)
                |> ignore
                // Select word at cursor on double-click
                match Interactive.hitTestText (float x) (float y) state.LayoutRoot 0.0 0.0 with
                | Some (textNodeId, charOffset) ->
                    match Interactive.getNodeById textNodeId with
                    | Some node ->
                        match node.kind with
                        | TextNode text ->
                            let isWordChar c = System.Char.IsLetterOrDigit(c) || c = '_'
                            let mutable s = charOffset
                            while s > 0 && isWordChar text.[s - 1] do s <- s - 1
                            let mutable e = charOffset
                            while e < text.Length && isWordChar text.[e] do e <- e + 1
                            if s < e then
                                Browser.Selection.startSelection { Browser.Selection.NodeId = textNodeId; Browser.Selection.CharOffset = s }
                                Browser.Selection.updateSelection { Browser.Selection.NodeId = textNodeId; Browser.Selection.CharOffset = e }
                                Browser.Selection.endSelection()
                        | _ -> ()
                    | None -> ()
                | None -> ()
            | None -> ()
            state.LastClickTime <- 0.0
            state.LastClickPos <- (x, y)
        else
            state.LastClickTime <- now
            state.LastClickPos <- (x, y)

        // Track focus changes for blur/focus dispatch
        let oldFocus = Browser.Selection.focusedEditableId

        // Check if clicked on an input element
        let hitNodeId = Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0
        match hitNodeId with
        | Some nodeId when isTextInput nodeId ->
            // Focus on input element
            Browser.Selection.clearSelection ()
            Browser.Selection.setEditFocus nodeId
            // Position caret based on click position
            match Map.tryFind nodeId state.LayoutBoxMap with
            | Some box ->
                let relX = float x - (box.x + 4.0)
                let charWidth = box.style.FontSize * 0.6
                let value = getFormValue state nodeId
                let caretPos = min value.Length (max 0 (int (relX / charWidth)))
                Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = caretPos }
            | None ->
                Browser.Selection.setEditFocus nodeId
        | _ ->
            // Start text selection (contenteditable or plain text)
            match Interactive.hitTestText (float x) (float y) state.LayoutRoot 0.0 0.0 with
            | Some (nodeId, charOffset) ->
                Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
                Browser.Selection.setEditFocus nodeId
            | None ->
                Browser.Selection.clearSelection ()
                Browser.Selection.clearEditFocus ()

        // Dispatch blur/focus if focus changed
        let newFocus = Browser.Selection.focusedEditableId
        if oldFocus <> newFocus then
            match oldFocus with
            | Some oldId ->
                let blurEid = allocEventId state
                dispatchDomEvent state oldId "blur" blurEid (fun tH ctH ->
                    NativeBridge.sendFocusEvent state.SharedRegion.Value NativeBridge.FocusSubType.Blur blurEid tH ctH)
                |> ignore
            | None -> ()
            match newFocus with
            | Some newId ->
                let focusEid = allocEventId state
                dispatchDomEvent state newId "focus" focusEid (fun tH ctH ->
                    NativeBridge.sendFocusEvent state.SharedRegion.Value NativeBridge.FocusSubType.Focus focusEid tH ctH)
                |> ignore
            | None -> ()

        Interactive.handleMouseDown (float x) (float y) state.LayoutRoot
        state.NeedsRender <- true

    | MouseUp (x, y, button, mods) ->
        let modFlags = getModifiers mods
        // Dispatch mouseup to JS listeners
        let eid = allocEventId state
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mouseup" eid (fun tH ctH ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseUp eid tH ctH (float32 x) (float32 y) (uint16 button) modFlags)
            |> ignore
        | None -> ()

        Browser.Selection.endSelection ()
        Interactive.handleMouseUp (float x) (float y) state.LayoutRoot
        state.NeedsRender <- true

    | MouseWheel (x, y, delta) ->
        // Dispatch wheel event to JS listeners
        let eid = allocEventId state
        let deltaY = float32 (-delta) / 120.0f  // Normalize: WinForms delta is 120 per notch
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "wheel" eid (fun tH ctH ->
                NativeBridge.sendWheelEvent state.SharedRegion.Value eid tH ctH 0.0f deltaY 0.0f)
            |> ignore
            // Handle scroll: find nearest scrollable ancestor and update scroll position
            let scrollAmount = float delta * 0.5  // pixels per scroll notch
            let rec findScrollable (nid: MutableDom.NodeId) =
                match Map.tryFind nid state.LayoutBoxMap with
                | Some box when box.style.OverflowY = Some Style.Scroll || box.style.OverflowY = Some Style.Auto ->
                    // Check if content overflows
                    let contentHeight = box.children |> List.sumBy (fun c -> c.height)
                    if contentHeight > box.height then Some nid else
                        match Interactive.getNodeById nid with
                        | Some node -> match node.parent with Some p -> findScrollable p.id | None -> None
                        | None -> None
                | Some _ ->
                    match Interactive.getNodeById nid with
                    | Some node -> match node.parent with Some p -> findScrollable p.id | None -> None
                    | None -> None
                | None ->
                    match Interactive.getNodeById nid with
                    | Some node -> match node.parent with Some p -> findScrollable p.id | None -> None
                    | None -> None
            match findScrollable nodeId with
            | Some scrollNodeId ->
                let (sx, sy) = getScrollPosition state scrollNodeId
                setScrollPosition state scrollNodeId sx (sy - scrollAmount)
                state.NeedsRender <- true
                // Dispatch scroll event
                let scrollEid = allocEventId state
                let (newSx, newSy) = getScrollPosition state scrollNodeId
                dispatchDomEvent state scrollNodeId "scroll" scrollEid (fun tH ctH ->
                    NativeBridge.sendScrollEvent state.SharedRegion.Value scrollEid tH ctH (float32 newSx) (float32 newSy))
                |> ignore
            | None -> ()
        | None -> ()

    | Resize (w, h) ->
        state.Width <- w
        state.Height <- h
        updateLayout state
        state.NeedsRender <- true
        // Dispatch resize event to JS
        let eid = allocEventId state
        match state.SharedRegion with
        | Some region ->
            NativeBridge.sendResizeEvent region eid w h |> ignore
        | None -> ()

    | Render ->
        if state.NeedsRender then
            updateLayout state
            state.NeedsRender <- false

    | KeyDown (key, modifiers) ->
        let modFlags = getModifiers modifiers
        // Dispatch keydown to JS listeners
        let eid = allocEventId state
        let keyTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keyTargetId "keydown" eid (fun tH ctH ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyDown eid tH ctH (uint16 key) modFlags (key.ToString()))
        |> ignore

        // Ctrl+C to copy selected text
        if key = Keys.C && modifiers.HasFlag(Keys.Control) then
            match Browser.Selection.getSelection() with
            | Some sel ->
                let norm = Browser.Selection.normalize state.DomRoot sel
                let text = Browser.Selection.extractText state.DomRoot norm
                if text.Length > 0 then
                    Clipboard.SetText(text)
            | None -> ()
        elif key = Keys.X && modifiers.HasFlag(Keys.Control) then
            // Cut
            match Browser.Selection.cutSelection() with
            | Some text ->
                Clipboard.SetText(text)
                updateLayout state
                state.NeedsRender <- true
            | None -> ()
        elif key = Keys.V && modifiers.HasFlag(Keys.Control) then
            // Paste
            if Clipboard.ContainsText() then
                let text = Clipboard.GetText()
                match Browser.Selection.focusedEditableId with
                | Some fid when isTextInput fid ->
                    let value = getFormValue state fid
                    let caretPos = match Browser.Selection.getCaretPosition() with Some p -> min p.CharOffset value.Length | None -> value.Length
                    let newValue = value.[..caretPos-1] + text + value.[caretPos..]
                    state.FormValues <- Map.add fid newValue state.FormValues
                    Browser.Selection.startSelection { Browser.Selection.NodeId = fid; Browser.Selection.CharOffset = caretPos + text.Length }
                    updateLayout state
                    state.NeedsRender <- true
                | _ ->
                    if Browser.Selection.pasteText text then
                        updateLayout state
                        state.NeedsRender <- true
        elif key = Keys.Back then
            match Browser.Selection.focusedEditableId with
            | Some fid when isTextInput fid ->
                let value = getFormValue state fid
                let caretPos = match Browser.Selection.getCaretPosition() with Some p -> min p.CharOffset value.Length | None -> value.Length
                if caretPos > 0 then
                    let newValue = value.[..caretPos-2] + value.[caretPos..]
                    state.FormValues <- Map.add fid newValue state.FormValues
                    Browser.Selection.startSelection { Browser.Selection.NodeId = fid; Browser.Selection.CharOffset = caretPos - 1 }
                    updateLayout state
                    state.NeedsRender <- true
            | _ ->
                if Browser.Selection.deleteBackward() then
                    updateLayout state
                    state.NeedsRender <- true
        elif key = Keys.Delete then
            match Browser.Selection.focusedEditableId with
            | Some fid when isTextInput fid ->
                let value = getFormValue state fid
                let caretPos = match Browser.Selection.getCaretPosition() with Some p -> min p.CharOffset value.Length | None -> value.Length
                if caretPos < value.Length then
                    let newValue = value.[..caretPos-1] + value.[caretPos+1..]
                    state.FormValues <- Map.add fid newValue state.FormValues
                    updateLayout state
                    state.NeedsRender <- true
            | _ ->
                if Browser.Selection.deleteForward() then
                    updateLayout state
                    state.NeedsRender <- true
        elif key = Keys.Left then
            Browser.Selection.moveCaretLeft()
            state.NeedsRender <- true
        elif key = Keys.Right then
            Browser.Selection.moveCaretRight()
            state.NeedsRender <- true
        elif key = Keys.Home then
            match Browser.Selection.focusedEditableId with
            | Some fid when isTextInput fid ->
                Browser.Selection.startSelection { Browser.Selection.NodeId = fid; Browser.Selection.CharOffset = 0 }
                state.NeedsRender <- true
            | _ ->
                Browser.Selection.moveCaretHome()
                state.NeedsRender <- true
        elif key = Keys.End then
            match Browser.Selection.focusedEditableId with
            | Some fid when isTextInput fid ->
                let value = getFormValue state fid
                Browser.Selection.startSelection { Browser.Selection.NodeId = fid; Browser.Selection.CharOffset = value.Length }
                state.NeedsRender <- true
            | _ ->
                Browser.Selection.moveCaretEnd()
                state.NeedsRender <- true
        // Press D to toggle debug boxes (only when not editing)
        elif key = Keys.D && not (Browser.Selection.hasEditFocus()) then
            state.ShowDebugBoxes <- not state.ShowDebugBoxes
            state.NeedsRender <- true

    | KeyUp (key, modifiers) ->
        let modFlags = getModifiers modifiers
        // Dispatch keyup to JS listeners
        let eid = allocEventId state
        let keyUpTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keyUpTargetId "keyup" eid (fun tH ctH ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyUp eid tH ctH (uint16 key) modFlags (key.ToString()))
        |> ignore

    | KeyPress (ch, modifiers) ->
        let modFlags = getModifiers modifiers
        // Dispatch keypress to JS listeners
        let eid = allocEventId state
        let keypressTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keypressTargetId "keypress" eid (fun tH ctH ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyPress eid tH ctH (uint16 ch) modFlags (string ch))
        |> ignore

        // Enqueue default action (text insertion) - can be cancelled by JS
        enqueueDefault state eid (fun () ->
            match Browser.Selection.focusedEditableId with
            | Some fid when isTextInput fid ->
                // Insert into form value
                let value = getFormValue state fid
                let caretPos = match Browser.Selection.getCaretPosition() with Some p -> min p.CharOffset value.Length | None -> value.Length
                let newValue = value.[..caretPos-1] + string ch + value.[caretPos..]
                state.FormValues <- Map.add fid newValue state.FormValues
                Browser.Selection.startSelection { Browser.Selection.NodeId = fid; Browser.Selection.CharOffset = caretPos + 1 }
                updateLayout state
                state.NeedsRender <- true
                // Dispatch input event
                let inputEid = allocEventId state
                dispatchDomEvent state keypressTargetId "input" inputEid (fun tH ctH ->
                    NativeBridge.sendInputEvent state.SharedRegion.Value inputEid tH ctH (string ch))
                |> ignore
            | _ ->
                let edited =
                    if Browser.Selection.hasEditFocus() then
                        Browser.Selection.insertText (string ch)
                    else
                        false
                if edited then
                    let inputEid = allocEventId state
                    updateLayout state
                    state.NeedsRender <- true
                    // Dispatch input event after successful text mutation
                    dispatchDomEvent state keypressTargetId "input" inputEid (fun tH ctH ->
                        NativeBridge.sendInputEvent state.SharedRegion.Value inputEid tH ctH (string ch))
                    |> ignore)

    | _ -> ()

/// Render to a SkiaSharp surface
let render (state: BrowserState) (width: int) (height: int) : SKBitmap =
    let bitmap = new SKBitmap(width, height)
    use canvas = new SKCanvas(bitmap)
    canvas.Clear(SKColors.White)

    use typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal)
    use font = new SKFont(typeface, 16.0f)
    use paint = new SKPaint(IsAntialias = true, Color = SKColors.Black)

    let ctx = {
        SkiaBackend.Canvas = canvas
        SkiaBackend.Paint = paint
        SkiaBackend.Font = font
        SkiaBackend.Typeface = typeface
        SkiaBackend.FontCache = System.Collections.Generic.Dictionary<_,_>()
    }

    for op in state.DrawOps do
        SkiaBackend.execute ctx op

    // Draw debug boxes if enabled
    if state.ShowDebugBoxes then
        let debugOps = debugBoxOps state.LayoutRoot 0.0 0.0
        for op in debugOps do
            SkiaBackend.execute ctx op

    bitmap

/// Windows Forms browser window
type BrowserForm(html: string, css: string) as this =
    inherit Form()

    let mutable state = createState html css 800 600
    let mutable currentBitmap: Bitmap option = None
    let eventQueue = System.Collections.Concurrent.ConcurrentQueue<BrowserEvent>()
    let pictureBox = new PictureBox(Dock = DockStyle.Fill)

    // Timer for render loop (60 FPS)
    let timer = new Timer(Interval = 16)

    do
        this.Text <- "Browser Engine"
        this.Width <- 800
        this.Height <- 600
        this.DoubleBuffered <- true
        this.Controls.Add(pictureBox)

        // Wire up events (capture modifier keys at enqueue time)
        pictureBox.MouseMove.Add(fun e ->
            eventQueue.Enqueue(MouseMove(e.X, e.Y, Control.ModifierKeys)))
        pictureBox.MouseDown.Add(fun e ->
            eventQueue.Enqueue(MouseDown(e.X, e.Y, e.Button, Control.ModifierKeys)))
        pictureBox.MouseUp.Add(fun e ->
            eventQueue.Enqueue(MouseUp(e.X, e.Y, e.Button, Control.ModifierKeys)))
        pictureBox.MouseWheel.Add(fun e ->
            eventQueue.Enqueue(MouseWheel(e.X, e.Y, e.Delta)))
        this.Resize.Add(fun _ ->
            eventQueue.Enqueue(Resize(this.ClientSize.Width, this.ClientSize.Height)))
        this.KeyDown.Add(fun e ->
            eventQueue.Enqueue(KeyDown(e.KeyCode, e.Modifiers)))
        this.KeyUp.Add(fun e ->
            eventQueue.Enqueue(KeyUp(e.KeyCode, e.Modifiers)))
        this.KeyPress.Add(fun e ->
            eventQueue.Enqueue(KeyPress(e.KeyChar, Control.ModifierKeys)))

        // Timer tick = process events and render
        timer.Tick.Add(fun _ -> this.ProcessFrame())
        timer.Start()

        // Initial render
        this.RenderFrame()

    /// Process JS ring buffer messages, intercepting those needing BrowserState
    member this.ProcessJsMessages() =
        match state.SharedRegion, state.Handles with
        | Some region, Some handles ->
            while SharedMemory.hasDataFromJs region do
                match SharedMemory.peekMessageHeader region with
                | Some (msgType, payloadLen) ->
                    let totalLen = SharedMemory.MSG_HEADER_SIZE + int payloadLen
                    match SharedMemory.readFromJs region totalLen with
                    | Some msgData ->
                        let payload =
                            if payloadLen > 0u then
                                let p = Array.zeroCreate<byte> (int payloadLen)
                                Array.Copy(msgData, SharedMemory.MSG_HEADER_SIZE, p, 0, int payloadLen)
                                p
                            else [||]
                        let msgType, payload =
                            if msgType = NativeBridge.MsgType.BlobRef && payload.Length >= 16 then
                                let innerMsgType = System.Runtime.InteropServices.MemoryMarshal.Read<uint16>(System.ReadOnlySpan(payload, 0, 2))
                                let inlineLen = int (System.Runtime.InteropServices.MemoryMarshal.Read<uint32>(System.ReadOnlySpan(payload, 4, 4)))
                                let blobOffset = int (System.Runtime.InteropServices.MemoryMarshal.Read<uint32>(System.ReadOnlySpan(payload, 8, 4)))
                                let blobLen = int (System.Runtime.InteropServices.MemoryMarshal.Read<uint32>(System.ReadOnlySpan(payload, 12, 4)))
                                if payload.Length >= 16 + inlineLen then
                                    match SharedMemory.readBlobFromJs region blobOffset blobLen with
                                    | Some blobBytes ->
                                        let expanded = Array.zeroCreate<byte> (inlineLen + blobBytes.Length)
                                        Array.Copy(payload, 16, expanded, 0, inlineLen)
                                        Array.Copy(blobBytes, 0, expanded, inlineLen, blobBytes.Length)
                                        innerMsgType, expanded
                                    | None ->
                                        msgType, payload
                                else
                                    msgType, payload
                            else
                                msgType, payload
                        match msgType with
                        | NativeBridge.MsgType.CancelDefault ->
                            let eventId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            state.PendingDefaults <- Map.remove eventId state.PendingDefaults
                        | NativeBridge.MsgType.StopPropagation ->
                            let eventId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            state.StoppedEvents <- Set.add eventId state.StoppedEvents
                        | NativeBridge.MsgType.SetScrollPosition ->
                            let nodeHandle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            let sx = float (System.Runtime.InteropServices.MemoryMarshal.Read<float32>(System.ReadOnlySpan(payload, 4, 4)))
                            let sy = float (System.Runtime.InteropServices.MemoryMarshal.Read<float32>(System.ReadOnlySpan(payload, 8, 4)))
                            match handles.TryGetNode(nodeHandle) with
                            | Some node ->
                                state.ScrollState <- Map.add node.id (max 0.0 sx, max 0.0 sy) state.ScrollState
                                state.NeedsRender <- true
                            | None -> ()
                        | NativeBridge.MsgType.SetTimeout ->
                            let callbackId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            let delayMs = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 4, 4))
                            let now = state.Stopwatch.Elapsed.TotalMilliseconds
                            state.TimerQueue <- { FireTime = now + float delayMs; CallbackId = callbackId; IsInterval = false; IntervalMs = 0 } :: state.TimerQueue
                        | NativeBridge.MsgType.SetInterval ->
                            let callbackId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            let intervalMs = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 4, 4))
                            let now = state.Stopwatch.Elapsed.TotalMilliseconds
                            state.TimerQueue <- { FireTime = now + float intervalMs; CallbackId = callbackId; IsInterval = true; IntervalMs = intervalMs } :: state.TimerQueue
                        | NativeBridge.MsgType.ClearTimer ->
                            let callbackId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            state.TimerQueue <- state.TimerQueue |> List.filter (fun t -> t.CallbackId <> callbackId)
                            state.RafCallbacks <- state.RafCallbacks |> List.filter (fun id -> id <> callbackId)
                        | NativeBridge.MsgType.RequestAnimationFrame ->
                            let callbackId = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            state.RafCallbacks <- callbackId :: state.RafCallbacks
                        | NativeBridge.MsgType.AddStylesheet ->
                            let css, _ = NativeBridge.readString payload 0
                            let sheet = CssParser.parse css
                            state.DynamicStylesheets <- state.DynamicStylesheets @ [sheet]
                            MutableDom.markDirty state.DomRoot
                            state.NeedsRender <- true
                        | NativeBridge.MsgType.RemoveStylesheet ->
                            let index = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            if index >= 0 && index < state.DynamicStylesheets.Length then
                                state.DynamicStylesheets <- state.DynamicStylesheets |> List.mapi (fun i s -> (i, s)) |> List.filter (fun (i, _) -> i <> index) |> List.map snd
                                MutableDom.markDirty state.DomRoot
                                state.NeedsRender <- true
                        | NativeBridge.MsgType.CloneNode ->
                            // Payload: [handle:i32][deep:i32]
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            let deep = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 4, 4)) <> 0
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                let clone = MutableDom.cloneNode handles.Factory node deep
                                let cloneHandle = handles.Allocate(clone)
                                if deep then
                                    // Allocate handles for all children in the cloned subtree
                                    let rec allocChildren (n: MutableDom.DomNode) =
                                        for c in n.children do
                                            handles.Allocate(c) |> ignore
                                            allocChildren c
                                    allocChildren clone
                                // CloneNode is fire-and-forget; JS tracks the next handle
                                ()
                            | None -> ()
                        | NativeBridge.MsgType.Focus ->
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                Browser.Selection.setEditFocus node.id
                                Interactive.handleFocus node state.DomRoot
                                state.NeedsRender <- true
                            | None -> ()
                        | NativeBridge.MsgType.Blur ->
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                Interactive.handleBlur node
                                Browser.Selection.clearEditFocus ()
                                state.NeedsRender <- true
                            | None -> ()
                        | NativeBridge.MsgType.ScrollIntoView ->
                            // Payload: [handle:i32]
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                // Find the layout box for this node and scroll its parent overflow container
                                match Map.tryFind node.id state.LayoutBoxMap with
                                | Some layoutBox ->
                                    // Walk up to find scrollable ancestor
                                    let rec findScrollParent (n: MutableDom.DomNode) =
                                        match n.parent with
                                        | Some p ->
                                            match Map.tryFind p.id state.LayoutBoxMap with
                                            | Some parentBox when parentBox.height > 0.0 ->
                                                // Simple: set scroll so node top is visible
                                                let offsetY = layoutBox.y
                                                setScrollPosition state p.id 0.0 (max 0.0 offsetY)
                                                state.NeedsRender <- true
                                            | _ -> findScrollParent p
                                        | None -> ()
                                    findScrollParent node
                                | None -> ()
                            | None -> ()
                        | NativeBridge.MsgType.ClickElement ->
                            // Payload: [handle:i32]
                            // Programmatic element.click() — dispatch click event
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                let eid = allocEventId state
                                dispatchDomEvent state node.id "click" eid (fun tH ctH ->
                                    NativeBridge.sendMouseEvent state.SharedRegion.Value
                                        NativeBridge.MouseSubType.Click eid tH ctH 0.0f 0.0f 0us 0us)
                                |> ignore
                            | None -> ()
                        | NativeBridge.MsgType.SetDocumentTitle ->
                            // Payload: [title:string]
                            let title, _ = NativeBridge.readString payload 0
                            state.DocumentTitle <- title
                        | NativeBridge.MsgType.DispatchEvent ->
                            // Payload: [handle:i32][eventName:string][detail:string]
                            let handle = System.Runtime.InteropServices.MemoryMarshal.Read<int>(System.ReadOnlySpan(payload, 0, 4))
                            let eventName, offset1 = NativeBridge.readString payload 4
                            let detail, _ = NativeBridge.readString payload offset1
                            match handles.TryGetNode(handle) with
                            | Some node ->
                                let eid = allocEventId state
                                dispatchDomEvent state node.id eventName eid (fun tH ctH ->
                                    NativeBridge.sendCustomEvent state.SharedRegion.Value eid tH ctH true true eventName detail)
                                |> ignore
                            | None -> ()
                        | _ ->
                            // Snapshot styles of transition-enabled nodes before mutation
                            let prevStyles =
                                state.LayoutBoxMap
                                |> Map.filter (fun _ box -> box.style.Transition.IsSome)
                                |> Map.map (fun _ box -> box.style)
                            // Delegate to standard NativeBridge processing
                            NativeBridge.processMessage handles msgType payload
                            // DOM mutations mark nodes dirty — trigger re-layout/paint
                            if state.DomRoot.dirty || state.DomRoot.subtreeDirty then
                                updateLayout state
                                detectTransitions state prevStyles
                                state.NeedsRender <- true
                    | None -> ()
                | None -> ()
        | _ -> ()

    /// Process timers and requestAnimationFrame callbacks
    member this.ProcessTimers() =
        match state.SharedRegion with
        | Some region ->
            let now = state.Stopwatch.Elapsed.TotalMilliseconds
            // Fire elapsed timers
            let (ready, remaining) = state.TimerQueue |> List.partition (fun t -> t.FireTime <= now)
            state.TimerQueue <- remaining
            for timer in ready do
                NativeBridge.sendTimerFired region timer.CallbackId now |> ignore
                // Re-enqueue intervals
                if timer.IsInterval then
                    state.TimerQueue <- { timer with FireTime = now + float timer.IntervalMs } :: state.TimerQueue
            // Fire all rAF callbacks once per frame
            let rafs = state.RafCallbacks
            state.RafCallbacks <- []
            for callbackId in rafs do
                NativeBridge.sendTimerFired region callbackId now |> ignore
        | None -> ()

    /// Process one frame: drain event queue, render if needed
    member this.ProcessFrame() =
        // Process all pending events
        let mutable event = Unchecked.defaultof<BrowserEvent>
        while eventQueue.TryDequeue(&event) do
            processEvent state event

        // Drain JS messages only when the shared-memory doorbell advances.
        match state.SharedRegion with
        | Some region ->
            let doorbell = SharedMemory.getJsToBrowserDoorbell region
            if doorbell <> state.LastJsDoorbell || SharedMemory.hasDataFromJs region then
                state.LastJsDoorbell <- doorbell
                this.ProcessJsMessages()
        | None -> ()

        // Execute pending default actions (those not cancelled by JS)
        executeDefaults state

        // Process timers
        this.ProcessTimers()

        // Tick CSS transitions — fire transitionend for completed ones
        let now = state.Stopwatch.Elapsed.TotalMilliseconds
        let completedTransitions = state.ActiveTransitions |> Seq.filter (fun t ->
            let maxDur =
                t.EndStyle.Transition |> Option.defaultValue []
                |> List.map (fun tr -> tr.Duration + tr.Delay)
                |> (fun ds -> if ds.IsEmpty then 0.0 else List.max ds)
            now - t.StartTime >= maxDur) |> Seq.toList
        for t in completedTransitions do
            let eid = allocEventId state
            dispatchDomEvent state t.NodeId "transitionend" eid (fun tH ctH ->
                NativeBridge.sendCustomEvent state.SharedRegion.Value eid tH ctH true false "transitionend" "")
            |> ignore
        state.ActiveTransitions.RemoveAll(fun t ->
            completedTransitions |> List.exists (fun c -> c.NodeId = t.NodeId && c.StartTime = t.StartTime)) |> ignore
        if state.ActiveTransitions.Count > 0 then
            state.NeedsRender <- true

        // Tick CSS animations — fire animationend for completed finite ones
        let isAnimComplete (a: ActiveAnimation) =
            match a.IterationCount with
            | Some count ->
                let totalDur = a.Duration * count + a.Delay
                now - a.StartTime >= totalDur
            | None -> false
        let completedAnimations = state.ActiveAnimations |> Seq.filter isAnimComplete |> Seq.toList
        for a in completedAnimations do
            let eid = allocEventId state
            dispatchDomEvent state a.NodeId "animationend" eid (fun tH ctH ->
                NativeBridge.sendCustomEvent state.SharedRegion.Value eid tH ctH true false "animationend" "")
            |> ignore
        state.ActiveAnimations.RemoveAll(fun a ->
            completedAnimations |> List.exists (fun c -> c.NodeId = a.NodeId && c.AnimationName = a.AnimationName && c.StartTime = a.StartTime)) |> ignore
        if state.ActiveAnimations.Count > 0 then
            state.NeedsRender <- true

        // Tick caret blink
        if Browser.Selection.tickCaretBlink() && Browser.Selection.hasEditFocus() then
            state.NeedsRender <- true

        // Update cursor based on whether mouse is over text
        if Interactive.isOverText (float state.MouseX) (float state.MouseY) state.LayoutRoot then
            pictureBox.Cursor <- Cursors.IBeam
        else
            pictureBox.Cursor <- Cursors.Default

        // Update title with mouse position
        this.Text <- sprintf "Browser Engine - (%d, %d)" state.MouseX state.MouseY

        // Render if needed
        if state.NeedsRender then
            this.RenderFrame()
            state.NeedsRender <- false

    /// Render the current state to the picture box
    member this.RenderFrame() =
        let width = max 1 this.ClientSize.Width
        let height = max 1 this.ClientSize.Height

        // Update layout for current size
        state.Width <- width
        state.Height <- height
        updateLayout state

        // Render to SkiaSharp
        use skBitmap = render state width height

        // Convert to System.Drawing.Bitmap
        use skImage = SKImage.FromBitmap(skBitmap)
        use data = skImage.Encode(SKEncodedImageFormat.Png, 100)
        use stream = new IO.MemoryStream(data.ToArray())
        let newBitmap = new Bitmap(stream)

        // Swap bitmaps
        currentBitmap |> Option.iter (fun b -> b.Dispose())
        currentBitmap <- Some newBitmap
        pictureBox.Image <- newBitmap

    override this.Dispose(disposing) =
        if disposing then
            timer.Stop()
            timer.Dispose()
            currentBitmap |> Option.iter (fun b -> b.Dispose())
        base.Dispose(disposing)

/// Run the browser with given HTML and CSS
let run (html: string) (css: string) =
    Application.EnableVisualStyles()
    Application.SetCompatibleTextRenderingDefault(false)
    use form = new BrowserForm(html, css)
    Application.Run(form)

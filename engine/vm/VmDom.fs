module Browser.VmDom

open Browser
open Browser.MutableDom

/// One DOM world. All returned nodes are the actual mutable rendering-tree nodes.
type Context = {
    Document: DomNode
    Factory: NodeFactory
    CurrentScript: unit -> DomNode option
    ReadyState: unit -> string
    Write: string -> unit
    UrlChanged: string -> string
    LocationComponent: int -> string
    ViewportWidth: unit -> int
    ViewportHeight: unit -> int
    MatchMedia: string -> bool
    ResolveUrl: string -> string
    InvalidateLayout: DomNode -> unit
    ImageCreated: DomNode -> unit
    Layout: DomNode -> float * float * float * float
    IntersectionBoxes: Set<int> -> (float * float) * Map<int, VmDocument.ClientBox list>
    ComputedStyle: DomNode -> string -> string
    ImageState: DomNode -> int64
    ScriptAttached: DomNode -> unit
    ScriptReadyState: DomNode -> string
    MediaLoadSrc: DomNode -> string -> unit
    MediaPlay: DomNode -> unit
    MediaPause: DomNode -> unit
    MediaMseAttach: DomNode -> int -> unit
}

let private jsNode (node: DomNode) = JsInterop.ofShared node
let private jsOptional (node: DomNode option) =
    match node with Some n -> jsNode n | None -> JsInterop.nullValue ()

let private jsArray (nodes: DomNode list) =
    let result = JsInterop.newArray nodes.Length
    nodes |> List.iteri (fun i n -> JsInterop.setIndex result i (jsNode n))
    result

let private jsStringOption value =
    match value with Some s -> JsInterop.ofString s | None -> JsInterop.nullValue ()

let private htmlNamespace = "http://www.w3.org/1999/xhtml"

let private attributeName (node: DomNode) (name: string) =
    if node.namespaceUri = Some htmlNamespace then name.ToLowerInvariant() else name

let isHtmlTag (tag: string) (node: DomNode) =
    node.namespaceUri = Some htmlNamespace
    && (match node.kind with ElementNode (name, _, _, _) -> name = tag | _ -> false)

let private requireNode (ctx: Context) (value: JsValue) =
    match JsInterop.tryShared<DomNode> value with
    | Some node when obj.ReferenceEquals(node.hooks, ctx.Factory.hooks) -> node
    | _ -> JsInterop.typeError<DomNode> "Expected a node belonging to this DOM world"

let private requireDocument (ctx: Context) (value: JsValue) =
    let node = requireNode ctx value
    if nodeKind node <> 9 then JsInterop.typeError<DomNode> "Expected a Document node"
    else node

let private requireElement (ctx: Context) value =
    let node = requireNode ctx value
    if nodeKind node <> 1 then JsInterop.typeError<DomNode> "Expected an Element node"
    else node

let private arg arguments index =
    if index < JsInterop.arrayLength arguments then JsInterop.getIndex arguments index
    else JsInterop.undefined ()

let private str arguments index = JsInterop.toString (arg arguments index)
let private node ctx arguments index = requireNode ctx (arg arguments index)
let private element ctx arguments index = requireElement ctx (arg arguments index)
let private document ctx arguments index = requireDocument ctx (arg arguments index)
let private doneValue () = JsInterop.undefined ()

let private isAncestor (ancestor: DomNode) (node: DomNode) =
    let mutable current = Some node
    let mutable found = false
    while current.IsSome && not found do
        let n = current.Value
        found <- obj.ReferenceEquals(ancestor, n)
        current <- n.parent
    found

let checkedParent (parent: DomNode) (child: DomNode) =
    if nodeKind parent <> 1 && nodeKind parent <> 9 && nodeKind parent <> 11 then
        JsInterop.typeError<unit> "This node cannot contain children"
    if nodeKind child = 9 || (match child.kind with ElementNode ("#shadow-root", _, _, _) -> true | _ -> false) then
        JsInterop.typeError<unit> "Cannot insert a Document or ShadowRoot"
    if obj.ReferenceEquals(parent, child) then
        JsInterop.typeError<unit> "A node cannot contain itself"
    if isAncestor child parent then
        JsInterop.typeError<unit> "Cannot insert a node into its own descendant"
    if nodeKind parent = 9 then
        let additionalElements =
            match child.kind with
            | ElementNode ("#fragment", _, _, _) ->
                if child.children |> List.exists (fun n -> nodeKind n = 3) then
                    JsInterop.typeError<unit> "Document cannot contain a text child"
                child.elementChildCount
            | TextNode _ -> JsInterop.typeError<int> "Document cannot contain a text child"
            | _ -> if nodeKind child = 1 && not (MutableDom.isChildOf parent child) then 1 else 0
        if parent.elementChildCount + additionalElements > 1 then
            JsInterop.typeError<unit> "Document already has a document element"

let withOwner (ctx: Context) (owner: DomNode) (create: unit -> 'T) : 'T =
    let previous = ctx.Factory.ownerDocument
    ctx.Factory.ownerDocument <- Some owner
    try create ()
    finally ctx.Factory.ownerDocument <- previous

let rec adopt (owner: DomNode) (child: DomNode) =
    child.ownerDocument <- Some owner
    for descendant in child.children do adopt owner descendant
    match child.shadowRoot with Some shadow -> adopt owner shadow | None -> ()
    match child.templateContent with Some fragment -> adopt owner fragment | None -> ()

let private isConnectedTree (node: DomNode) =
    let mutable current = Some node
    let mutable document = false
    while current.IsSome && not document do
        let n = current.Value
        document <- nodeKind n = 9
        current <- n.parent
    document

let isInLiveDocument (ctx: Context) (node: DomNode) =
    let mutable current = node
    while current.parent.IsSome do current <- current.parent.Value
    obj.ReferenceEquals(current, ctx.Document)

let rec notifyScripts (ctx: Context) (node: DomNode) =
    if isHtmlTag "template" node then ()
    elif isHtmlTag "script" node then
        if not node.inertScript then ctx.ScriptAttached node
    else for child in node.children do notifyScripts ctx child

let notifyScriptMutation (ctx: Context) (node: DomNode) =
    // ScriptAttached itself checks live-document membership. Ordinary attribute writes
    // shouldn't walk ancestors just to decide this isn't a script mutation.
    if isHtmlTag "script" node then
        if not node.inertScript then ctx.ScriptAttached node
    else
        match node.kind, node.parent with
        | TextNode _, Some script when isHtmlTag "script" script && not script.inertScript ->
            ctx.ScriptAttached script
        | _ -> ()

let insertionContainer (node: DomNode) =
    node.templateContent |> Option.defaultValue node

let private append ctx parent child =
    let container = insertionContainer parent
    checkedParent container child
    let inserted = match child.kind with ElementNode ("#fragment", _, _, _) -> child.children | _ -> [child]
    MutableDom.appendChild container child
    let owner = if nodeKind container = 9 then container else container.ownerDocument.Value
    for n in inserted do adopt owner n
    if isInLiveDocument ctx container then
        for n in inserted do notifyScripts ctx n
        notifyScriptMutation ctx container
    child

let rec private markScriptsInert (node: DomNode) =
    if isHtmlTag "script" node then node.inertScript <- true
    for child in node.children do markScriptsInert child
    match node.templateContent with
    | Some content -> for child in content.children do markScriptsInert child
    | None -> ()

/// The nodes of `html` parsed as a fragment, owned by `owner`; their scripts never run.
let parseFragment (ctx: Context) (owner: DomNode) (html: string) =
    let parsed = HtmlParser.parseFragmentPreservingScripts html
    withOwner ctx owner (fun () ->
        parsed |> List.map (fun tree ->
            let node = MutableDom.fromDomNode ctx.Factory tree
            markScriptsInert node
            node))

let private replaceContent (ctx: Context) (target: DomNode) (html: string) =
    let owner = if nodeKind target = 9 then target else target.ownerDocument.Value
    let children =
        match target.kind with
        | ElementNode (("script" | "style"), _, _, _) ->
            if html = "" then [] else [withOwner ctx owner (fun () -> MutableDom.createText ctx.Factory html)]
        | _ -> parseFragment ctx owner html
    MutableDom.clearChildren target
    children |> List.iter (fun child -> MutableDom.appendChild target child)

let private parseDocument (ctx: Context) (html: string) =
    // DOMParser owns a distinct, inert document; never graft its nodes into the live document.
    let parsed = MutableDom.createDocument ctx.Factory
    withOwner ctx parsed (fun () ->
        let root, _ = HtmlParser.parseStaticVmDocument html
        let element = MutableDom.fromDomNode ctx.Factory root
        markScriptsInert element
        MutableDom.appendChild parsed element
        parsed)

let private insertAdjacent (ctx: Context) (target: DomNode) (position: string) (html: string) =
    let owner = target.ownerDocument.Value
    let parent, reference =
        match position.ToLowerInvariant() with
        | "beforebegin" ->
            match target.parent with
            | Some parent -> parent, Some target
            | None -> JsInterop.typeError<DomNode * DomNode option> "The element has no parent"
        | "afterbegin" ->
            let container = insertionContainer target
            container, container.firstChild
        | "beforeend" -> insertionContainer target, None
        | "afterend" ->
            match target.parent with
            | Some parent -> parent, MutableDom.getNextSibling target
            | None -> JsInterop.typeError<DomNode * DomNode option> "The element has no parent"
        | _ -> JsInterop.typeError<DomNode * DomNode option> "Invalid insertAdjacentHTML position"
    let children = parseFragment ctx owner html
    children |> List.iter (fun child -> MutableDom.insertBeforeOption parent child reference)

let private jsRect (r: DamageTracker.Rect) =
    let result = JsInterop.newObject ()
    JsInterop.set result "x" (JsInterop.ofNumber r.x)
    JsInterop.set result "y" (JsInterop.ofNumber r.y)
    JsInterop.set result "width" (JsInterop.ofNumber r.width)
    JsInterop.set result "height" (JsInterop.ofNumber r.height)
    JsInterop.set result "left" (JsInterop.ofNumber (min r.x (r.x + r.width)))
    JsInterop.set result "top" (JsInterop.ofNumber (min r.y (r.y + r.height)))
    JsInterop.set result "right" (JsInterop.ofNumber (max r.x (r.x + r.width)))
    JsInterop.set result "bottom" (JsInterop.ofNumber (max r.y (r.y + r.height)))
    result

type private IntersectionTarget = {
    Node: DomNode
    mutable ThresholdIndex: int
    mutable Intersecting: bool
}

[<SharedJsObject>]
type private IntersectionState = {
    Observer: JsValue
    Root: DomNode option
    Margins: (float * bool) list
    Thresholds: float list
    mutable Targets: IntersectionTarget list
    mutable Records: JsValue list
    mutable Queued: bool
}

let private parseRootMargin (text: string) =
    let tokens = text.Split([|' '; '\t'; '\r'; '\n'; '\012'|], System.StringSplitOptions.RemoveEmptyEntries)
    let parse (token: string) =
        match token.ToLowerInvariant() |> CssParser.tokenize |> CssParser.parseComponentValues |> CssParser.parseValueFromComponents with
        | CssParser.Length (v, "%") -> Some (v, true)
        | CssParser.Length (v, ("px" | "cm" | "mm" | "q" | "in" | "pc" | "pt" as unit)) ->
            Units.lengthToPixelsWithPercentageBase None Units.Context.defaults v unit |> Option.map (fun px -> px, false)
        | _ -> None
    match tokens |> Array.map parse |> Array.toList with
    | [] -> Some [0.0,false; 0.0,false; 0.0,false; 0.0,false]
    | [Some a] -> Some [a; a; a; a]
    | [Some a; Some b] -> Some [a; b; a; b]
    | [Some a; Some b; Some c] -> Some [a; b; c; b]
    | [Some a; Some b; Some c; Some d] -> Some [a; b; c; d]
    | _ -> None

let private intersect (a: DamageTracker.Rect) (b: DamageTracker.Rect) =
    let x, y = max a.x b.x, max a.y b.y
    let w = min (a.x + a.width) (b.x + b.width) - x
    let h = min (a.y + a.height) (b.y + b.height) - y
    // Edge-adjacent boxes intersect even when their common area is zero.
    if w < 0.0 || h < 0.0 then None
    else Some { a with x = x; y = y; width = w; height = h }

let private installIntersections (ctx: Context) table add =
    let mutable active: IntersectionState list = []
    let mutable pending: IntersectionState list = []
    let mutable requestedIds: Set<int> option = None
    let state args =
        match JsInterop.tryShared<IntersectionState> (arg args 0) with
        | Some obs -> obs
        | None -> JsInterop.typeError<IntersectionState> "Invalid IntersectionObserver receiver"
    let changed () =
        requestedIds <- None
        JsInterop.set table "observingIntersections" (JsInterop.ofBoolean (not active.IsEmpty))
    let removeIfEmpty obs =
        if obs.Targets.IsEmpty then active <- active |> List.filter (fun item -> not (obj.ReferenceEquals(item, obs)))
        changed ()
    add "newIntersectionObserver" 3 (fun args ->
        let options = arg args 1
        let get name = if JsInterop.isNullOrUndefined options then JsInterop.undefined () else JsInterop.get options name
        let root = get "root"
        let rootNode =
            if JsInterop.isNullOrUndefined root then None
            else
                let node = requireNode ctx root
                if nodeKind node <> 1 && nodeKind node <> 9 then JsInterop.typeError<unit> "Expected Element or Document root"
                Some node
        let rawMargin = get "rootMargin"
        let thresholdArray = arg args 2
        let thresholds =
            if JsInterop.arrayLength thresholdArray = 0 then [0.0]
            else List.init (JsInterop.arrayLength thresholdArray) (fun i -> JsInterop.toNumber (JsInterop.getIndex thresholdArray i)) |> List.sort
        match parseRootMargin (if JsInterop.strictEquals rawMargin (JsInterop.undefined ()) then "0px" else JsInterop.toString rawMargin) with
        | None -> JsInterop.nullValue ()
        | Some _ when thresholds |> List.exists (fun n -> not (n >= 0.0 && n <= 1.0)) -> JsInterop.undefined ()
        | Some margins ->
            let obs = { Observer = arg args 0; Root = rootNode; Margins = margins; Thresholds = thresholds
                        Targets = []; Records = []; Queued = false }
            let result = JsInterop.newObject ()
            let values = JsInterop.newArray thresholds.Length
            thresholds |> List.iteri (fun i n -> JsInterop.setIndex values i (JsInterop.ofNumber n))
            let text = margins |> List.map (fun (n, pct) -> JsInterop.toString (JsInterop.ofNumber n) + (if pct then "%" else "px"))
            JsInterop.set result "rootMargin" (JsInterop.ofString (String.concat " " text))
            JsInterop.set result "root" (jsOptional rootNode)
            JsInterop.set result "thresholds" values
            JsInterop.set result "state" (JsInterop.ofShared obs)
            result)
    add "observeIntersection" 2 (fun args ->
        let obs, target = state args, element ctx args 1
        if not (obs.Targets |> List.exists (fun entry -> entry.Node.id = target.id)) then
            if obs.Targets.IsEmpty then active <- active @ [obs]
            obs.Targets <- obs.Targets @ [{ Node = target; ThresholdIndex = -1; Intersecting = false }]
            changed ()
        doneValue ())
    add "unobserveIntersection" 2 (fun args ->
        let obs, target = state args, element ctx args 1
        obs.Targets <- obs.Targets |> List.filter (fun entry -> entry.Node.id <> target.id)
        removeIfEmpty obs
        doneValue ())
    add "disconnectIntersection" 1 (fun args ->
        let obs = state args
        obs.Targets <- []
        removeIfEmpty obs
        doneValue ())
    add "takeIntersectionRecords" 1 (fun args ->
        let obs = state args
        let result = JsInterop.newArray obs.Records.Length
        obs.Records |> List.rev |> List.iteri (fun i entry -> JsInterop.setIndex result i entry)
        obs.Records <- []
        result)
    add "takeIntersectionObservers" 0 (fun _ ->
        let result = JsInterop.newArray pending.Length
        pending |> List.rev |> List.iteri (fun i obs ->
            obs.Queued <- false
            JsInterop.setIndex result i obs.Observer)
        pending <- []
        result)
    add "sampleIntersectionRecords" 1 (fun args ->
        let ids =
            match requestedIds with
            | Some ids -> ids
            | None ->
                let mutable ids = Set.empty
                for obs in active do
                    match obs.Root with Some n -> ids <- Set.add n.id ids | None -> ()
                    for t in obs.Targets do ids <- Set.add t.Node.id ids
                requestedIds <- Some ids
                ids
        let ((width, height), boxes) = ctx.IntersectionBoxes ids
        let empty: DamageTracker.Rect = { x = 0.0; y = 0.0; width = 0.0; height = 0.0 }
        let viewport = { empty with width = width; height = height }
        let wasEmpty = pending.IsEmpty
        let time = arg args 0
        for obs in active do
            let rootBox, depth, validRoot =
                match obs.Root with
                | None -> viewport, -1, true
                | Some root when obj.ReferenceEquals(root, ctx.Document) -> viewport, -1, true
                | Some root ->
                    match Map.tryFind root.id boxes with
                    | Some (b :: _) -> b.RootBounds, b.Depth, true
                    | _ -> empty, -1, false
            let resolve (v, pct) = if pct then rootBox.width * v / 100.0 else v
            let rootBounds =
                match obs.Margins with
                | [t; r; b; l] ->
                    { rootBox with x = rootBox.x - resolve l; y = rootBox.y - resolve t
                                   width = rootBox.width + resolve l + resolve r; height = rootBox.height + resolve t + resolve b }
                | _ -> failwith "Invalid normalized root margin"
            for target in obs.Targets do
                let fragments = Map.tryFind target.Node.id boxes |> Option.defaultValue []
                let bounds =
                    match fragments with
                    | head :: tail -> tail |> List.fold (fun rect (b: VmDocument.ClientBox) -> DamageTracker.unionRect rect b.Bounds) head.Bounds
                    | [] -> empty
                let eligible =
                    validRoot && not fragments.IsEmpty &&
                    (match obs.Root with None -> true | Some root -> root.id <> target.Node.id && isAncestor root target.Node)
                let intersecting = eligible && (intersect bounds rootBounds).IsSome
                let mutable visible = None
                if eligible then
                    for box in fragments do
                        let mutable portion = intersect box.Bounds rootBounds
                        for clipDepth, clip in box.Clips do
                            if clipDepth > depth then portion <- portion |> Option.bind (intersect clip)
                        match portion, visible with
                        | Some r, Some prior -> visible <- Some (DamageTracker.unionRect prior r)
                        | Some r, None -> visible <- Some r
                        | _ -> ()
                let common = visible |> Option.defaultValue empty
                let area = bounds.width * bounds.height
                let ratio = if area > 0.0 then common.width * common.height / area elif intersecting then 1.0 else 0.0
                let index = obs.Thresholds |> List.fold (fun count threshold -> if threshold <= ratio then count + 1 else count) 0
                if target.ThresholdIndex <> index || target.Intersecting <> intersecting then
                    target.ThresholdIndex <- index
                    target.Intersecting <- intersecting
                    let entry = JsInterop.newObject ()
                    JsInterop.set entry "time" time
                    JsInterop.set entry "target" (jsNode target.Node)
                    JsInterop.set entry "rootBounds" (jsRect rootBounds)
                    JsInterop.set entry "boundingClientRect" (jsRect bounds)
                    JsInterop.set entry "intersectionRect" (jsRect common)
                    JsInterop.set entry "isIntersecting" (JsInterop.ofBoolean intersecting)
                    JsInterop.set entry "intersectionRatio" (JsInterop.ofNumber ratio)
                    obs.Records <- entry :: obs.Records
                    if not obs.Queued then
                        pending <- obs :: pending
                        obs.Queued <- true
        JsInterop.ofBoolean (wasEmpty && not pending.IsEmpty))

/// Export ordinary F# callbacks as VM JavaScript functions. The same table is
/// retained by the world so callbacks and observer records share node identity.
let createOperations (ctx: Context) : JsValue =
    let table = JsInterop.newObject ()
    let add name arity callback =
        JsInterop.set table name (JsInterop.export name arity (fun _ arguments -> callback arguments))
    installIntersections ctx table add
    add "newIntersectionEntry" 1 (fun args ->
        let init = arg args 0
        let required name =
            let v = JsInterop.get init name
            if JsInterop.strictEquals v (JsInterop.undefined ()) then JsInterop.typeError<JsValue> ("Missing entry field " + name)
            else v
        let rect value =
            let coordinate name =
                let field = if JsInterop.isNullOrUndefined value then JsInterop.undefined () else JsInterop.get value name
                if JsInterop.strictEquals field (JsInterop.undefined ()) then 0.0 else JsInterop.toNumber field
            jsRect { x = coordinate "x"; y = coordinate "y"; width = coordinate "width"; height = coordinate "height" }
        let data = JsInterop.newObject ()
        JsInterop.set data "target" (jsNode (requireElement ctx (required "target")))
        JsInterop.set data "time" (JsInterop.ofNumber (JsInterop.toNumber (required "time")))
        JsInterop.set data "intersectionRatio" (JsInterop.ofNumber (JsInterop.toNumber (required "intersectionRatio")))
        JsInterop.set data "isIntersecting" (JsInterop.ofBoolean (JsInterop.toBoolean (required "isIntersecting")))
        JsInterop.set data "boundingClientRect" (rect (required "boundingClientRect"))
        JsInterop.set data "intersectionRect" (rect (required "intersectionRect"))
        let root = required "rootBounds"
        JsInterop.set data "rootBounds" (if JsInterop.isNullOrUndefined root then JsInterop.nullValue () else rect root)
        data)
    JsInterop.set table "document" (jsNode ctx.Document)
    add "createElement" 3 (fun args ->
        let owner = document ctx args 0
        let tag = str args 1
        if tag = "" || tag.[0] = '#' ||
           (tag |> Seq.exists (fun c ->
               System.Char.IsWhiteSpace c || c = '<' || c = '>' || c = '/' || c = '\000')) then
            JsInterop.typeError<unit> "Invalid element name"
        let nsArg = arg args 2
        let namespaceUri =
            if JsInterop.isNullOrUndefined nsArg then None
            else
                let uri = JsInterop.toString nsArg
                if uri = "" then None else Some uri
        if namespaceUri.IsNone && tag.Contains ":" then
            JsInterop.typeError<unit> "An element prefix requires a namespace"
        let ns = match namespaceUri with
                 | Some "http://www.w3.org/2000/svg" -> Dom.SVG
                 | Some "http://www.w3.org/1998/Math/MathML" -> Dom.MathML
                 | _ -> Dom.HTML
        let name = if namespaceUri = Some htmlNamespace then tag.ToLowerInvariant() else tag
        jsNode (withOwner ctx owner (fun () -> MutableDom.createElementWithNamespace ctx.Factory name ns namespaceUri [])))
    add "createTextNode" 2 (fun args -> jsNode (withOwner ctx (document ctx args 0) (fun () -> MutableDom.createText ctx.Factory (str args 1))))
    add "createComment" 2 (fun args -> jsNode (withOwner ctx (document ctx args 0) (fun () -> MutableDom.createComment ctx.Factory (str args 1))))
    add "createFragment" 1 (fun args -> jsNode (withOwner ctx (document ctx args 0) (fun () -> MutableDom.createElement ctx.Factory "#fragment" [])))
    add "parent" 1 (fun args ->
        let n = node ctx args 0
        match n.kind with
        | ElementNode ("#shadow-root", _, _, _) -> JsInterop.nullValue ()
        | _ -> jsOptional n.parent)
    add "childAt" 2 (fun args ->
        let index = JsInterop.toInt (arg args 1)
        jsOptional (MutableDom.tryChildAt (node ctx args 0) index))
    add "childCount" 1 (fun args -> JsInterop.ofInt (node ctx args 0).childCount)
    add "sibling" 3 (fun args ->
        let forward = JsInterop.toInt (arg args 1) > 0
        let elementsOnly = JsInterop.toBoolean (arg args 2)
        let adjacent n = if forward then MutableDom.getNextSibling n else MutableDom.getPreviousSibling n
        let mutable candidate = adjacent (node ctx args 0)
        while elementsOnly && candidate.IsSome && nodeKind candidate.Value <> 1 do
            candidate <- adjacent candidate.Value
        jsOptional candidate)
    add "childSnapshot" 2 (fun args ->
        let parent = node ctx args 0
        let children = parent.children
        if not (JsInterop.toBoolean (arg args 1)) then jsArray children
        else
            let result = JsInterop.newArray parent.elementChildCount
            let mutable index = 0
            for child in children do
                if nodeKind child = 1 then
                    JsInterop.setIndex result index (jsNode child)
                    index <- index + 1
            result)
    add "nodeType" 1 (fun args -> JsInterop.ofInt (nodeKind (node ctx args 0)))
    add "tagName" 1 (fun args ->
        let n = node ctx args 0
        let name = match n.kind with TextNode _ -> "#text" | CommentNode _ -> "#comment" | ElementNode (tag, _, _, _) -> tag
        JsInterop.ofString (if nodeKind n = 1 && n.namespaceUri = Some htmlNamespace then name.ToUpperInvariant() else name))
    add "ownerDocument" 1 (fun args -> jsOptional (node ctx args 0).ownerDocument)
    add "namespace" 1 (fun args ->
        let n = node ctx args 0
        jsStringOption (if nodeKind n = 1 then n.namespaceUri else None))
    add "getAttribute" 2 (fun args ->
        let n = element ctx args 0
        jsStringOption (MutableDom.getAttribute n (attributeName n (str args 1))))
    add "setAttribute" 3 (fun args ->
        let n = element ctx args 0
        MutableDom.setAttribute n (attributeName n (str args 1)) (str args 2)
        notifyScriptMutation ctx n
        doneValue ())
    add "removeAttribute" 2 (fun args ->
        let n = element ctx args 0
        MutableDom.removeAttribute n (attributeName n (str args 1))
        notifyScriptMutation ctx n
        doneValue ())
    add "attributeNames" 1 (fun args ->
        let names = match (element ctx args 0).kind with ElementNode (_, attrs, _, _) -> attrs |> Map.toList |> List.map fst | _ -> []
        let result = JsInterop.newArray names.Length
        names |> List.iteri (fun i name -> JsInterop.setIndex result i (JsInterop.ofString name))
        result)
    add "textContent" 1 (fun args ->
        let n = node ctx args 0
        if nodeKind n = 9 then JsInterop.nullValue ()
        else JsInterop.ofString (MutableDom.getTextContent n))
    add "setTextContent" 2 (fun args ->
        let n = node ctx args 0
        let value = str args 1
        match n.kind with
        | TextNode _ | CommentNode _ -> MutableDom.setCharacterData n value
        | _ when nodeKind n = 9 -> ()
        | _ ->
            let target = n.templateContent |> Option.defaultValue n
            MutableDom.clearChildren target
            if value <> "" then
                let owner = n.ownerDocument.Value
                MutableDom.appendChild target (withOwner ctx owner (fun () -> MutableDom.createText ctx.Factory value))
        notifyScriptMutation ctx n
        doneValue ())
    add "appendChild" 2 (fun args -> jsNode (append ctx (node ctx args 0) (node ctx args 1)))
    add "insertBefore" 3 (fun args ->
        let parent = node ctx args 0
        let container = insertionContainer parent
        let child = node ctx args 1
        checkedParent container child
        let refValue = arg args 2
        let reference = if JsInterop.isNullOrUndefined refValue then None else Some (requireNode ctx refValue)
        if reference |> Option.exists (fun n -> not (MutableDom.isChildOf container n)) then
            JsInterop.typeError<unit> "Reference node is not a child of this parent"
        let inserted = match child.kind with ElementNode ("#fragment", _, _, _) -> child.children | _ -> [child]
        MutableDom.insertBeforeOption container child reference
        let owner = if nodeKind container = 9 then container else container.ownerDocument.Value
        for n in inserted do adopt owner n
        if isInLiveDocument ctx container then
            for n in inserted do notifyScripts ctx n
            notifyScriptMutation ctx container
        jsNode child)
    add "removeChild" 2 (fun args ->
        let parent = node ctx args 0
        let child = node ctx args 1
        if not (MutableDom.isChildOf parent child) then
            JsInterop.typeError<unit> "Node is not a child of this parent"
        MutableDom.removeChild parent child
        jsNode child)
    add "cloneNode" 2 (fun args ->
        let n = node ctx args 0
        let deep = JsInterop.toBoolean (arg args 1)
        if nodeKind n = 9 then
            let copied = MutableDom.createDocument ctx.Factory
            if deep then
                withOwner ctx copied (fun () ->
                    for child in n.children do
                        MutableDom.appendChild copied (MutableDom.cloneNode ctx.Factory child true)
                    copied) |> ignore
            jsNode copied
        else
            match n.kind with
            | ElementNode ("#shadow-root", _, _, _) -> JsInterop.typeError<JsValue> "ShadowRoot cannot be cloned"
            | _ ->
                let owner = n.ownerDocument.Value
                jsNode (withOwner ctx owner (fun () -> MutableDom.cloneNode ctx.Factory n deep)))
    add "getElementById" 2 (fun args ->
        let root = node ctx args 0
        let id = str args 1
        jsOptional (if id = "" then None else MutableDom.getElementById root id))
    add "querySelector" 2 (fun args ->
        let root = node ctx args 0
        let selectors = Query.parseList (str args 1)
        let rec search (n: DomNode) =
            if nodeKind n = 1 && Query.matchesSelectorList n selectors then Some n
            else n.children |> List.tryPick search
        jsOptional (root.children |> List.tryPick search))
    add "querySelectorAll" 2 (fun args ->
        let root = node ctx args 0
        let results = Query.querySelectorAll root (str args 1)
        let descendants =
            match results with
            | first :: rest when obj.ReferenceEquals(first, root) -> rest
            | _ -> results
        jsArray descendants)
    add "matches" 2 (fun args -> JsInterop.ofBoolean (Query.matches (element ctx args 0) (str args 1)))
    add "innerHTML" 1 (fun args ->
        let n = node ctx args 0
        JsInterop.ofString (MutableDom.serializeInnerHTML (n.templateContent |> Option.defaultValue n)))
    add "setInnerHTML" 2 (fun args ->
        let n = node ctx args 0
        replaceContent ctx (n.templateContent |> Option.defaultValue n) (str args 1)
        notifyScriptMutation ctx n
        doneValue ())
    add "insertAdjacentHTML" 3 (fun args ->
        insertAdjacent ctx (element ctx args 0) (str args 1) (str args 2)
        doneValue ())
    add "styleGet" 2 (fun args -> JsInterop.ofString (MutableDom.getStyle (element ctx args 0) (str args 1) |> Option.defaultValue ""))
    add "styleSet" 3 (fun args ->
        let n = element ctx args 0
        MutableDom.setStyle n (str args 1) (str args 2)
        doneValue ())
    add "isConnected" 1 (fun args -> JsInterop.ofBoolean (isConnectedTree (node ctx args 0)))
    add "contains" 2 (fun args ->
        let parent = node ctx args 0
        let other = arg args 1
        JsInterop.ofBoolean (match JsInterop.tryShared<DomNode> other with
                             | Some child -> MutableDom.contains parent child
                             | None -> false))
    add "attachShadow" 2 (fun args ->
        let host = element ctx args 0
        if host.shadowRoot.IsSome then JsInterop.typeError<unit> "Shadow root already attached"
        let mode = str args 1
        if mode <> "open" && mode <> "closed" then JsInterop.typeError<unit> "Invalid shadow root mode"
        let shadow = MutableDom.createShadowRoot ctx.Factory host mode
        ctx.InvalidateLayout host
        jsNode shadow)
    add "templateContent" 1 (fun args ->
        let template = element ctx args 0
        match template.kind with
        | ElementNode ("template", _, _, _) -> ()
        | _ -> JsInterop.typeError<unit> "Expected a template element"
        match template.templateContent with
        | Some fragment -> jsNode fragment
        | None ->
            let owner = template.ownerDocument.Value
            let fragment = withOwner ctx owner (fun () -> MutableDom.createElement ctx.Factory "#fragment" [])
            template.templateContent <- Some fragment
            let children = template.children
            children |> List.iter (fun child -> MutableDom.appendChild fragment child)
            jsNode fragment)
    add "currentScript" 1 (fun args ->
        let doc = document ctx args 0
        if obj.ReferenceEquals(doc, ctx.Document) then jsOptional (ctx.CurrentScript ())
        else JsInterop.nullValue ())
    add "parseHtml" 2 (fun args -> let _ = document ctx args 0 in jsNode (parseDocument ctx (str args 1)))
    add "readyState" 1 (fun args ->
        let doc = document ctx args 0
        JsInterop.ofString (if obj.ReferenceEquals(doc, ctx.Document) then ctx.ReadyState () else "complete"))
    add "getComputedStyle" 2 (fun args -> JsInterop.ofString (ctx.ComputedStyle (element ctx args 0) (str args 1)))
    add "layout" 1 (fun args ->
        let x, y, width, height = ctx.Layout (element ctx args 0)
        jsRect { x = x; y = y; width = width; height = height })
    add "documentWrite" 2 (fun args ->
        let doc = document ctx args 0
        if not (obj.ReferenceEquals(doc, ctx.Document)) then
            JsInterop.typeError<unit> "Cannot write to an inert parsed document"
        ctx.Write (str args 1)
        doneValue ())
    add "historyUrlChanged" 1 (fun args -> JsInterop.ofString (ctx.UrlChanged (str args 0)))
    add "locationComponent" 1 (fun args -> JsInterop.ofString (ctx.LocationComponent (JsInterop.toInt (arg args 0))))
    add "viewportWidth" 0 (fun _ -> JsInterop.ofInt (ctx.ViewportWidth ()))
    add "viewportHeight" 0 (fun _ -> JsInterop.ofInt (ctx.ViewportHeight ()))
    add "matchMedia" 1 (fun args -> JsInterop.ofBoolean (ctx.MatchMedia (str args 0)))
    add "resolveUrl" 1 (fun args -> JsInterop.ofString (ctx.ResolveUrl (str args 0)))
    add "imageState" 1 (fun args -> JsInterop.ofNumber (float (ctx.ImageState (element ctx args 0))))
    add "imageCurrentSrc" 1 (fun args ->
        JsInterop.ofString ((element ctx args 0).imageSource |> Option.defaultValue ""))
    add "scriptReadyState" 1 (fun args -> JsInterop.ofString (ctx.ScriptReadyState (element ctx args 0)))
    add "mediaLoadSrc" 2 (fun args -> ctx.MediaLoadSrc (element ctx args 0) (str args 1); doneValue ())
    add "mediaPlay" 1 (fun args -> ctx.MediaPlay (element ctx args 0); doneValue ())
    add "mediaPause" 1 (fun args -> ctx.MediaPause (element ctx args 0); doneValue ())
    add "mediaMseAttach" 2 (fun args -> ctx.MediaMseAttach (element ctx args 0) (JsInterop.toInt (arg args 1)); doneValue ())
    table

/// Install hooks after the runtime surface has supplied initializeNode and record.
/// No registry of detached nodes is kept; each node refers only to its world's hook cell.
let finishInstall (ctx: Context) (table: JsValue) =
    let initializer = JsInterop.get table "initializeNode"
    let recorder = JsInterop.get table "record"
    let attributeChanged = JsInterop.get table "attributeChanged"
    if not (JsInterop.isCallable initializer && JsInterop.isCallable recorder && JsInterop.isCallable attributeChanged) then
        JsInterop.typeError<unit> "DOM surface must install initializeNode, record, and attributeChanged callbacks"
    let call fn argument =
        let args = JsInterop.newArray 1
        JsInterop.setIndex args 0 argument
        JsInterop.invoke fn table args |> ignore
    ctx.Factory.created <- Some (fun n ->
        call initializer (jsNode n)
        ctx.ImageCreated n)
    let recordMutation kind target attr oldValue added removed previous next =
        let record = JsInterop.newObject ()
        JsInterop.set record "type" (JsInterop.ofString kind)
        JsInterop.set record "target" (jsNode target)
        JsInterop.set record "attributeName" (jsStringOption attr)
        JsInterop.set record "oldValue" (jsStringOption oldValue)
        JsInterop.set record "addedNodes" (jsArray added)
        JsInterop.set record "removedNodes" (jsArray removed)
        JsInterop.set record "previousSibling" (jsOptional previous)
        JsInterop.set record "nextSibling" (jsOptional next)
        call recorder record
    ctx.Factory.hooks.record <- None
    JsInterop.set table "setMutationRecording"
        (JsInterop.export "setMutationRecording" 1 (fun _ arguments ->
            ctx.Factory.hooks.record <-
                if ctx.Factory.created.IsSome && JsInterop.toBoolean (arg arguments 0) then Some recordMutation
                else None
            doneValue ()))
    ctx.Factory.hooks.attributeChanged <- Some (fun target name value ->
        let args = JsInterop.newArray 3
        JsInterop.setIndex args 0 (jsNode target)
        JsInterop.setIndex args 1 (JsInterop.ofString name)
        JsInterop.setIndex args 2 (jsStringOption value)
        JsInterop.invoke attributeChanged table args |> ignore)
    let rec initialize n =
        call initializer (jsNode n)
        ctx.ImageCreated n
        for child in n.children do initialize child
        match n.shadowRoot with Some root -> initialize root | None -> ()
        match n.templateContent with Some fragment -> initialize fragment | None -> ()
    initialize ctx.Document

/// Called during world teardown, before releasing the retained JS operations table.
let detach (ctx: Context) =
    ctx.Factory.created <- None
    ctx.Factory.hooks.record <- None
    ctx.Factory.hooks.attributeChanged <- None

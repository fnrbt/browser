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
    Invalidate: DomNode -> unit
    Layout: DomNode -> float * float * float * float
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

let private isHtmlTag (tag: string) (node: DomNode) =
    node.namespaceUri = Some htmlNamespace
    && (match node.kind with ElementNode (name, _, _, _) -> name = tag | _ -> false)

let private nodeKind (node: DomNode) =
    match node.kind with
    | TextNode _ -> 3
    | CommentNode _ -> 8
    | ElementNode ("#document", _, _, _) -> 9
    | ElementNode (("#fragment" | "#shadow-root"), _, _, _) -> 11
    | ElementNode _ -> 1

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

let private checkedParent (parent: DomNode) (child: DomNode) =
    if nodeKind parent <> 1 && nodeKind parent <> 9 && nodeKind parent <> 11 then
        JsInterop.typeError<unit> "This node cannot contain children"
    if nodeKind child = 9 || (match child.kind with ElementNode ("#shadow-root", _, _, _) -> true | _ -> false) then
        JsInterop.typeError<unit> "Cannot insert a Document or ShadowRoot"
    if obj.ReferenceEquals(parent, child) then
        JsInterop.typeError<unit> "A node cannot contain itself"
    let nodes = match child.kind with ElementNode ("#fragment", _, _, _) -> child.children | _ -> [child]
    if nodes |> List.exists (fun n -> isAncestor n parent) then
        JsInterop.typeError<unit> "Cannot insert a node into its own descendant"
    if nodeKind parent = 9 then
        if nodes |> List.exists (fun n -> nodeKind n = 3) then
            JsInterop.typeError<unit> "Document cannot contain a text child"
        let isMoved n = nodes |> List.exists (fun candidate -> obj.ReferenceEquals(n, candidate))
        let existing = parent.children |> List.filter (fun n -> not (isMoved n) && nodeKind n = 1) |> List.length
        let incoming = nodes |> List.filter (fun n -> nodeKind n = 1) |> List.length
        if existing + incoming > 1 then
            JsInterop.typeError<unit> "Document already has a document element"

let private withOwner (ctx: Context) (owner: DomNode) (create: unit -> 'T) : 'T =
    let previous = ctx.Factory.ownerDocument
    ctx.Factory.ownerDocument <- Some owner
    try create ()
    finally ctx.Factory.ownerDocument <- previous

let rec private adopt (owner: DomNode) (child: DomNode) =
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

let private isInLiveDocument (ctx: Context) (node: DomNode) =
    let mutable current = node
    while current.parent.IsSome do current <- current.parent.Value
    obj.ReferenceEquals(current, ctx.Document)

let rec private notifyScripts (ctx: Context) (node: DomNode) =
    if isHtmlTag "template" node then ()
    elif isHtmlTag "script" node then
        if not node.inertScript then ctx.ScriptAttached node
    else for child in node.children do notifyScripts ctx child

let private notifyScriptMutation (ctx: Context) (node: DomNode) =
    if isInLiveDocument ctx node then
        if isHtmlTag "script" node then
            if not node.inertScript then ctx.ScriptAttached node
        else
            match node.kind, node.parent with
            | TextNode _, Some script when isHtmlTag "script" script && not script.inertScript ->
                ctx.ScriptAttached script
            | _ -> ()

let private insertionContainer (node: DomNode) =
    node.templateContent |> Option.defaultValue node

let private append ctx parent child =
    let container = insertionContainer parent
    checkedParent container child
    let inserted = match child.kind with ElementNode ("#fragment", _, _, _) -> child.children | _ -> [child]
    MutableDom.appendChild container child
    let owner = if nodeKind container = 9 then container else container.ownerDocument.Value
    for n in inserted do adopt owner n
    ctx.Invalidate parent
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

let private parseFragment (ctx: Context) (owner: DomNode) (html: string) =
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
    ctx.Invalidate target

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
            container, List.tryHead container.children
        | "beforeend" -> insertionContainer target, None
        | "afterend" ->
            match target.parent with
            | Some parent -> parent, MutableDom.getNextSibling target
            | None -> JsInterop.typeError<DomNode * DomNode option> "The element has no parent"
        | _ -> JsInterop.typeError<DomNode * DomNode option> "Invalid insertAdjacentHTML position"
    let children = parseFragment ctx owner html
    children |> List.iter (fun child -> MutableDom.insertBeforeOption parent child reference)
    ctx.Invalidate parent

/// Export ordinary F# callbacks as VM JavaScript functions. The same table is
/// retained by the world so callbacks and observer records share node identity.
let createOperations (ctx: Context) : JsValue =
    let table = JsInterop.newObject ()
    let add name arity callback =
        JsInterop.set table name (JsInterop.export name arity (fun _ arguments -> callback arguments))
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
        jsOptional (if index < 0 then None else List.tryItem index (node ctx args 0).children))
    add "childCount" 1 (fun args -> JsInterop.ofInt (node ctx args 0).children.Length)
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
        ctx.Invalidate n
        notifyScriptMutation ctx n
        doneValue ())
    add "removeAttribute" 2 (fun args ->
        let n = element ctx args 0
        MutableDom.removeAttribute n (attributeName n (str args 1))
        ctx.Invalidate n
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
        ctx.Invalidate n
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
        if reference |> Option.exists (fun n -> not (n.parent |> Option.exists (fun p -> obj.ReferenceEquals(p, container)))) then
            JsInterop.typeError<unit> "Reference node is not a child of this parent"
        let inserted = match child.kind with ElementNode ("#fragment", _, _, _) -> child.children | _ -> [child]
        MutableDom.insertBeforeOption container child reference
        let owner = if nodeKind container = 9 then container else container.ownerDocument.Value
        for n in inserted do adopt owner n
        ctx.Invalidate parent
        if isInLiveDocument ctx container then
            for n in inserted do notifyScripts ctx n
            notifyScriptMutation ctx container
        jsNode child)
    add "removeChild" 2 (fun args ->
        let parent = node ctx args 0
        let child = node ctx args 1
        if not (child.parent |> Option.exists (fun p -> obj.ReferenceEquals(p, parent))) then
            JsInterop.typeError<unit> "Node is not a child of this parent"
        MutableDom.removeChild parent child
        ctx.Invalidate parent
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
        ctx.Invalidate n
        doneValue ())
    add "isConnected" 1 (fun args -> JsInterop.ofBoolean (isConnectedTree (node ctx args 0)))
    add "contains" 2 (fun args ->
        let parent = node ctx args 0
        let other = arg args 1
        JsInterop.ofBoolean (match JsInterop.tryShared<DomNode> other with
                             | Some child -> obj.ReferenceEquals(parent, child) || MutableDom.contains parent child
                             | None -> false))
    add "attachShadow" 2 (fun args ->
        let host = element ctx args 0
        if host.shadowRoot.IsSome then JsInterop.typeError<unit> "Shadow root already attached"
        let mode = str args 1
        if mode <> "open" && mode <> "closed" then JsInterop.typeError<unit> "Invalid shadow root mode"
        let shadow = MutableDom.createShadowRoot ctx.Factory host mode
        ctx.Invalidate host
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
        let rect = JsInterop.newObject ()
        JsInterop.set rect "x" (JsInterop.ofNumber x)
        JsInterop.set rect "y" (JsInterop.ofNumber y)
        JsInterop.set rect "width" (JsInterop.ofNumber width)
        JsInterop.set rect "height" (JsInterop.ofNumber height)
        JsInterop.set rect "left" (JsInterop.ofNumber x)
        JsInterop.set rect "top" (JsInterop.ofNumber y)
        JsInterop.set rect "right" (JsInterop.ofNumber (x + width))
        JsInterop.set rect "bottom" (JsInterop.ofNumber (y + height))
        rect)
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
        ctx.Invalidate n)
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
        ctx.Invalidate n
        for child in n.children do initialize child
        match n.shadowRoot with Some root -> initialize root | None -> ()
        match n.templateContent with Some fragment -> initialize fragment | None -> ()
    initialize ctx.Document

/// Called during world teardown, before releasing the retained JS operations table.
let detach (ctx: Context) =
    ctx.Factory.created <- None
    ctx.Factory.hooks.record <- None
    ctx.Factory.hooks.attributeChanged <- None

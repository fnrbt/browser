/// Window (HTML §7.2): the global object and its child navigables.
module Browser.DomImpl.Window

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = if Events.isWindow value then Some value else None

/// window.event (DOM §2.4, legacy): the event whose listener runs, undefined outside one and
/// in a listener of a shadow tree.
let get_event (_self: JsValue) = Events.currentEvent ()

let private isFrame node =
    isHtmlElement node && (let tag = localNameOf node in tag = "iframe" || tag = "frame")

let private frameOf node = tryNodeState node |> Option.bind (fun state -> state.Frame)

/// The light-tree children in tree order. A frame in a shadow tree still has a contentWindow,
/// but is not a supported property of the Window owning the host's document.
let rec private framesUnder node tail =
    let tail =
        if node.elementChildCount = 0 then tail
        else
            let mutable child = node.lastChild
            let mutable rest = tail
            while child.IsSome do
                rest <- framesUnder child.Value rest
                child <- child.Value.previousSibling
            rest
    if isFrame node then node :: tail else tail

let private reflect name args =
    let intrinsic = JsInterop.get (world ()).Realm.Global "Reflect"
    Binding.callWith (JsInterop.get intrinsic name) intrinsic args

let private hasOpaqueSandbox node =
    match getAttribute node "sandbox" with
    | None -> false
    | Some value ->
        let tokens = value.Split([| ' '; '\t'; '\n'; '\r'; '\012' |], System.StringSplitOptions.RemoveEmptyEntries)
        not (Array.exists (fun (token: string) -> token.Equals("allow-same-origin", System.StringComparison.OrdinalIgnoreCase)) tokens)

let private makeContext node parent =
    let w = world ()
    let frame =
        { Element = node; Parent = parent; Name = getAttribute node "name" |> Option.defaultValue ""
          OpaqueSandbox = hasOpaqueSandbox node; Proxy = JsInterop.undefined (); Document = None; Closed = false }
    let handler = JsInterop.ofShared frame
    Binding.setPrototype w.Realm handler w.FrameTraps
    let target = JsInterop.newObject ()
    Binding.setPrototype w.Realm target w.FramePrototype
    frame.Proxy <- Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]
    (nodeState node).Frame <- Some frame
    frame

let private contextFor parent node =
    match frameOf node with
    | Some frame -> frame
    | None -> makeContext node parent

let private browsingDocument (ctx: VmDom.Context) node =
    let mutable root = node
    while root.parent.IsSome do root <- root.parent.Value
    if obj.ReferenceEquals(root, ctx.Document) then Some None
    elif nodeKind root = 9 then
        match frameOf root with
        | Some frame when not frame.Closed && (match frame.Document with Some (_, doc) -> obj.ReferenceEquals(doc, root) | None -> false) -> Some (Some frame)
        | _ -> None
    else None

let private frameForElement (node: DomNode) =
    if not (isFrame node) then None
    else browsingDocument (world ()).Ctx node |> Option.map (fun owner -> contextFor owner node)

let private topOrigin (ctx: VmDom.Context) = ctx.LocationComponent 9

let private isSameOrigin (ctx: VmDom.Context) url =
    match WhatwgUrl.parse url None with
    | Some record ->
        let top = topOrigin ctx
        top <> "null" && top <> "" && WhatwgUrl.origin record = top
    | None -> false

let rec private baseUrl (ctx: VmDom.Context) parent url =
    match parent with
    | None -> ctx.ResolveUrl url
    | Some frame ->
        match frame.Document with
        | Some (source, _) when not (source.StartsWith("about:blank", System.StringComparison.Ordinal)) ->
            WhatwgUrl.resolveOrKeep source url
        | _ -> baseUrl ctx frame.Parent url

/// Only the initial empty document and already-prepared static documents are exposed. The
/// resource loader rejects scripted frame documents; neither their source nor a placeholder
/// Document from our own realm may be passed off as their active document.
let private accessibleSource frame =
    let ctx = (world ()).Ctx
    if frame.Closed || (frame.Parent |> Option.exists (fun parent -> parent.Closed)) || frame.OpaqueSandbox then None
    else
        match getAttribute frame.Element "srcdoc" with
        | Some srcdoc ->
            let (root, _) = HtmlParser.parseStaticVmDocument srcdoc
            Some ("about:srcdoc", Some root)
        | None ->
            let src = getAttribute frame.Element "src" |> Option.defaultValue "" |> fun value -> value.Trim()
            if src = "" then Some ("about:blank", None)
            else
                let url = baseUrl ctx frame.Parent src
                if url = "about:blank" || url.StartsWith("about:blank#", System.StringComparison.Ordinal) then Some (url, None)
                else
                    match ctx.FrameResource url with
                    | Some frameResource when isSameOrigin ctx frameResource.EffectiveUrl -> Some (frameResource.EffectiveUrl, Some frameResource.Dom)
                    | _ -> None

let rec private discard frame =
    frame.Closed <- true
    (nodeState frame.Element).Frame <- None
    match frame.Document with
    | Some (_, document) -> discardUnder document |> ignore
    | None -> ()

and private discardUnder node =
    let mutable found = isFrame node
    if found then
        match frameOf node with Some frame -> discard frame | None -> ()
    if node.elementChildCount > 0 then
        let mutable child = node.firstChild
        while child.IsSome do
            if discardUnder child.Value then found <- true
            child <- child.Value.nextSibling
    match node.shadowRoot with
    | Some shadow -> if discardUnder shadow then found <- true
    | None -> ()
    found

let private content frame (url, dom) =
    match frame.Document with
    | Some (previous, document) when previous = url -> document
    | previous ->
        match previous with Some (_, document) -> discardUnder document |> ignore | None -> ()
        let w = world ()
        let document = MutableDom.createDocument w.Ctx.Factory
        let root =
            VmDom.withOwner w.Ctx document (fun () ->
                match dom with
                | Some source -> MutableDom.fromDomNode w.Ctx.Factory source
                | None ->
                    let html = MutableDom.createElement w.Ctx.Factory "html" []
                    MutableDom.appendChild html (MutableDom.createElement w.Ctx.Factory "head" [])
                    MutableDom.appendChild html (MutableDom.createElement w.Ctx.Factory "body" [])
                    html)
        MutableDom.appendChild document root
        (nodeState document).Frame <- Some frame
        frame.Document <- Some (url, document)
        let value = Binding.ofNode document
        Binding.defineValue w.Realm value "defaultView" frame.Proxy false false true
        Binding.defineValue w.Realm value "URL" (JsInterop.ofString url) false false true
        Binding.defineValue w.Realm value "documentURI" (JsInterop.ofString url) false false true
        Binding.defineValue w.Realm value "referrer" (JsInterop.ofString "") false false true
        document

let private indexKey key = Collections.indexOfKey key

let private childFrames frame source =
    if frame.Closed then []
    else
        match source with
        | Some doc -> framesUnder (content frame doc) []
        | None -> []

let private indexed frame source index =
    childFrames frame source |> List.tryItem index |> Option.map (fun element -> (contextFor (Some frame) element).Proxy)

let private named frame source name =
    if name = "" then None
    else
        childFrames frame source
        |> List.tryPick (fun element ->
            let child = contextFor (Some frame) element
            if child.Name = name then Some child.Proxy else None)

let private securityError () =
    Binding.throwDomException<JsValue> "SecurityError" "Blocked access to a cross-origin frame."

let private crossOriginNoop name =
    JsInterop.export0 name 0 (fun _ _ -> JsInterop.undefined ())

let private framePostMessage =
    JsInterop.export "postMessage" 2 (fun _ args ->
        Binding.requireArguments "Window" "postMessage" 1 args
        JsInterop.undefined ())

let private crossOriginLocation (frame: FrameContext) =
    let w = world ()
    let target = JsInterop.newObject ()
    let handler = JsInterop.newObject ()
    let replaceFn =
        JsInterop.export1 "replace" 1 (fun _ argc urlVal ->
            Binding.requireArgumentCount "Location" "replace" 1 argc
            let url = Binding.toUSVString urlVal
            Attributes.set w.Ctx frame.Element "src" url None
            JsInterop.undefined ())
    JsInterop.set handler "get" (JsInterop.export3 "get" 3 (fun _ _ _ key _ ->
        if JsInterop.valueKind key = 5 then
            match JsInterop.toString key with
            | "replace" -> replaceFn
            | "then" -> JsInterop.undefined ()
            | _ -> securityError ()
        elif JsInterop.valueKind key = 9 then JsInterop.undefined ()
        else securityError ()))
    JsInterop.set handler "set" (JsInterop.export4 "set" 4 (fun _ _ _ key value _ ->
        if JsInterop.valueKind key = 5 && JsInterop.toString key = "href" then
            let url = Binding.toUSVString value
            Attributes.set w.Ctx frame.Element "src" url None
            JsInterop.ofBoolean true
        else securityError ()))
    JsInterop.set handler "has" (JsInterop.export2 "has" 2 (fun _ _ _ key ->
        if JsInterop.valueKind key = 5 then
            match JsInterop.toString key with
            | "href" | "replace" -> JsInterop.ofBoolean true
            | _ -> securityError ()
        else JsInterop.ofBoolean false))
    Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]

let private sameOriginLocation (frame: FrameContext) =
    let w = world ()
    let urlStr = frame.Document |> Option.map fst |> Option.defaultValue "about:blank"
    let loc = JsInterop.newObject ()
    let setStr k v = JsInterop.set loc k (JsInterop.ofString v)
    match WhatwgUrl.parse urlStr None with
    | Some r ->
        setStr "href" (WhatwgUrl.href r)
        setStr "origin" (WhatwgUrl.origin r)
        setStr "protocol" (WhatwgUrl.getProtocol r)
        setStr "host" (WhatwgUrl.getHost r)
        setStr "hostname" (WhatwgUrl.getHostname r)
        setStr "port" (WhatwgUrl.getPort r)
        setStr "pathname" (WhatwgUrl.getPathname r)
        setStr "search" (WhatwgUrl.getSearch r)
        setStr "hash" (WhatwgUrl.getHash r)
    | None ->
        setStr "href" urlStr
        setStr "origin" "null"
        setStr "protocol" "about:"
        setStr "host" ""
        setStr "hostname" ""
        setStr "port" ""
        setStr "pathname" (if urlStr.StartsWith("about:", System.StringComparison.Ordinal) then urlStr.Substring 6 else "")
        setStr "search" ""
        setStr "hash" ""
    JsInterop.set loc "toString" (JsInterop.export0 "toString" 0 (fun _ _ -> JsInterop.ofString urlStr))
    let nav name =
        JsInterop.export1 name 1 (fun _ argc urlVal ->
            Binding.requireArgumentCount "Location" name 1 argc
            let url = Binding.toUSVString urlVal
            Attributes.set w.Ctx frame.Element "src" url None
            JsInterop.undefined ())
    JsInterop.set loc "replace" (nav "replace")
    JsInterop.set loc "assign" (nav "assign")
    let locCtor = JsInterop.get w.Realm.Global "Location"
    if JsInterop.isCallable locCtor then
        Binding.setPrototype w.Realm loc (JsInterop.get locCtor "prototype")
    loc

let private proxyHandler (handler: JsValue) = (JsInterop.tryShared<FrameContext> handler).Value

let private namedTarget target key =
    JsInterop.valueKind key = 5 && not (JsInterop.toBoolean (reflect "has" [ target; key ]))

let private getProperty frame target key receiver =
    let source = accessibleSource frame
    let own = JsInterop.valueKind key = 5
    let name = if own then JsInterop.toString key else ""
    let history = if frame.Closed then frame.Document |> Option.map snd else None
    let cross = source.IsNone && history.IsNone
    let index = indexKey key
    let window = (world ()).Realm.Global
    match name with
    | "window" | "self" | "frames" -> frame.Proxy
    | "parent" -> if frame.Closed then JsInterop.nullValue () else (frame.Parent |> Option.map (fun parent -> parent.Proxy) |> Option.defaultValue window)
    | "top" -> if frame.Closed then JsInterop.nullValue () else window
    | "closed" -> JsInterop.ofBoolean frame.Closed
    | "opener" -> JsInterop.nullValue ()
    | "length" -> JsInterop.ofInt (List.length (childFrames frame source))
    | "postMessage" -> framePostMessage
    | "focus" -> crossOriginNoop "focus"
    | "blur" -> crossOriginNoop "blur"
    | "close" -> crossOriginNoop "close"
    | "location" -> if cross then crossOriginLocation frame else sameOriginLocation frame
    | "then" when cross -> JsInterop.undefined ()
    | _ ->
        let child = if index < 0 then None else indexed frame source index
        match child with
        | Some value -> value
        | None when cross -> if own then securityError () else JsInterop.undefined ()
        | None ->
            match name with
            | "frameElement" -> if frame.Closed then JsInterop.nullValue () else Binding.ofNode frame.Element
            | "name" -> JsInterop.ofString frame.Name
            | "document" ->
                match history, source with
                | Some document, _ -> Binding.ofNode document
                | None, Some doc -> Binding.ofNode (content frame doc)
                | _ -> JsInterop.undefined ()
            | _ ->
                let found = if namedTarget target key then named frame source name else None
                match found with
                | Some value -> value
                | None -> reflect "get" [ target; key; receiver ]

let private descriptor value =
    let d = JsInterop.newObject ()
    JsInterop.set d "value" value
    JsInterop.set d "writable" (JsInterop.ofBoolean false)
    JsInterop.set d "enumerable" (JsInterop.ofBoolean true)
    JsInterop.set d "configurable" (JsInterop.ofBoolean true)
    d

/// Publish indices on the Window and unenumerable names on its named-properties object. This
/// engine does not dispatch proxy traps inherited from a prototype, so keep both in sync at the
/// DOM's synchronous attach/detach hook, not at a rendering or mutation-observer checkpoint.
let syncRoot () =
    let w = world ()
    let mutable names = Set.empty
    let mutable index = 0
    let basePrototype = reflect "getPrototypeOf" [ w.WindowNames ]
    for node in framesUnder w.Ctx.Document [] do
        let frame = contextFor None node
        Binding.defineValue w.Realm w.Realm.Global (string index) frame.Proxy false true true
        index <- index + 1
        if frame.Name <> "" && not (names.Contains frame.Name)
           && not (JsInterop.toBoolean (reflect "has" [ basePrototype; JsInterop.ofString frame.Name ])) then
            Binding.defineValue w.Realm w.WindowNames frame.Name frame.Proxy true false true
            names <- names.Add frame.Name
    for i in index .. w.PublishedFrameCount - 1 do JsInterop.delete w.Realm.Global (string i) |> ignore
    for name in Set.difference w.PublishedFrameNames names do JsInterop.delete w.WindowNames name |> ignore
    w.PublishedFrameCount <- index
    w.PublishedFrameNames <- names

let private traps () =
    let handler = JsInterop.newObject ()
    let allows frame = (accessibleSource frame).IsSome || (frame.Closed && frame.Document.IsSome)
    let blocked () = JsInterop.ofBoolean false
    JsInterop.set handler "get" (JsInterop.export3 "get" 3 (fun this _ target key receiver ->
        getProperty (proxyHandler this) target key receiver))
    JsInterop.set handler "has" (JsInterop.export2 "has" 2 (fun this _ target key ->
        let frame = proxyHandler this
        if allows frame then
            let source = accessibleSource frame
            let index = indexKey key
            let name = if JsInterop.valueKind key = 5 then JsInterop.toString key else ""
            match name with
            | "window" | "self" | "frames" | "parent" | "top" | "closed" | "opener" | "length" | "document" | "name" | "frameElement" | "postMessage" | "focus" | "blur" | "close" | "location" -> JsInterop.ofBoolean true
            | _ ->
                if index >= 0 && (indexed frame source index).IsSome then JsInterop.ofBoolean true
                elif namedTarget target key && (named frame source name).IsSome then JsInterop.ofBoolean true
                else reflect "has" [ target; key ]
        else
            match JsInterop.valueKind key with
            | 5 ->
                match JsInterop.toString key with
                | "window" | "self" | "frames" | "parent" | "top" | "closed" | "opener" | "length" | "postMessage" | "focus" | "blur" | "close" | "location" -> JsInterop.ofBoolean true
                | _ -> securityError ()
            | _ -> blocked ()))
    JsInterop.set handler "set" (JsInterop.export4 "set" 4 (fun this _ target key value receiver ->
        let frame = proxyHandler this
        if not (allows frame) then securityError ()
        elif indexKey key >= 0 then blocked ()
        elif JsInterop.valueKind key = 5 && JsInterop.toString key = "name" then
            frame.Name <- Binding.toDOMString value
            // The names of children of the top-level global are materialized on its prototype.
            if frame.Parent.IsNone && not frame.Closed then syncRoot ()
            JsInterop.ofBoolean true
        else reflect "set" [ target; key; value; receiver ]))
    JsInterop.set handler "getPrototypeOf" (JsInterop.export1 "getPrototypeOf" 1 (fun this _ target ->
        if allows (proxyHandler this) then reflect "getPrototypeOf" [ target ] else JsInterop.nullValue ()))
    JsInterop.set handler "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun this _ target key ->
        let frame = proxyHandler this
        let index = indexKey key
        let found = if index >= 0 then indexed frame (accessibleSource frame) index else None
        match found with
        | Some value -> descriptor value
        | None ->
            if allows frame then reflect "getOwnPropertyDescriptor" [ target; key ]
            elif JsInterop.valueKind key = 5 then
                match JsInterop.toString key with
                | "window" | "self" | "frames" | "parent" | "top" | "closed" | "opener" | "length" | "postMessage" | "focus" | "blur" | "close" | "location" ->
                    descriptor (getProperty frame target key frame.Proxy)
                | _ -> securityError ()
            elif JsInterop.valueKind key = 9 then JsInterop.undefined ()
            else securityError ()))
    JsInterop.set handler "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun this _ target ->
        let frame = proxyHandler this
        if not (allows frame) then JsInterop.newArray 0
        else
            let count = List.length (childFrames frame (accessibleSource frame))
            let own = reflect "ownKeys" [ target ]
            let keys = JsInterop.newArray (count + JsInterop.arrayLength own)
            for i in 0 .. count - 1 do JsInterop.setIndex keys i (JsInterop.ofString (string i))
            for i in 0 .. JsInterop.arrayLength own - 1 do JsInterop.setIndex keys (count + i) (JsInterop.getIndex own i)
            keys))
    JsInterop.set handler "defineProperty" (JsInterop.export3 "defineProperty" 3 (fun this _ target key desc ->
        if not (allows (proxyHandler this)) then securityError ()
        elif indexKey key >= 0 then blocked ()
        else reflect "defineProperty" [ target; key; desc ]))
    JsInterop.set handler "deleteProperty" (JsInterop.export2 "deleteProperty" 2 (fun this _ target key ->
        if not (allows (proxyHandler this)) then securityError ()
        elif indexKey key >= 0 then blocked ()
        else reflect "deleteProperty" [ target; key ]))
    JsInterop.set handler "setPrototypeOf" (JsInterop.export2 "setPrototypeOf" 2 (fun _ _ _ _ -> blocked ()))
    JsInterop.set handler "preventExtensions" (JsInterop.export1 "preventExtensions" 1 (fun _ _ _ -> blocked ()))
    handler

let childrenChanged parent added removed =
    let mutable changed = false
    for tree in removed do if discardUnder tree then changed <- true
    let ctx = (world ()).Ctx
    // The indices of nested windows are queried directly; only the root needs publication.
    let rec lightRoot node = match treeParent node with Some p -> lightRoot p | None -> node
    if (changed || List.exists (fun node -> not (List.isEmpty (framesUnder node []))) added)
       && obj.ReferenceEquals(lightRoot parent, ctx.Document) then
        syncRoot ()

let attributeChanged node name =
    if (name = "src" || name = "srcdoc") && isFrame node then
        match frameOf node with
        | Some frame ->
            frame.OpaqueSandbox <- hasOpaqueSandbox node
            match frame.Document with
            | Some (_, document) -> discardUnder document |> ignore; frame.Document <- None
            | None -> ()
        | None -> ()

let install (realm: Binding.Realm) =
    let w = world ()
    let prototype = Binding.prototypeOf realm "Window"
    let names = JsInterop.newObject ()
    Binding.setPrototype realm names (reflect "getPrototypeOf" [ prototype ])
    Binding.setPrototype realm prototype names
    w.WindowNames <- names
    let framePrototype = JsInterop.newObject ()
    Binding.setPrototype realm framePrototype w.EventTargetPrototype
    Binding.defineValueKey realm framePrototype realm.ToStringTag (JsInterop.ofString "Window") false false true
    w.FramePrototype <- framePrototype
    w.FrameTraps <- traps ()
    let globalWindow = realm.Global
    let replace name = Some (fun this value -> Binding.defineValue realm this name value true true true)
    // CSSOM View: the aliases are independently replaceable, but report the
    // same live CSS-pixel position until shadowed.
    let scrollAttribute name horizontal =
        Binding.attribute realm globalWindow name (fun this ->
            Binding.receiverOf "Window" receiver this |> ignore
            let x, y = w.Ctx.ViewportScroll ()
            JsInterop.ofNumber (if horizontal then x else y)) (replace name)
    scrollAttribute "scrollX" true
    scrollAttribute "pageXOffset" true
    scrollAttribute "scrollY" false
    scrollAttribute "pageYOffset" false
    let rec findFrameByProxy node proxy =
        match frameOf node with
        | Some frame when JsInterop.strictEquals frame.Proxy proxy -> Some frame
        | _ ->
            let mutable found = None
            let mutable child = node.firstChild
            while found.IsNone && child.IsSome do
                found <- findFrameByProxy child.Value proxy
                child <- child.Value.nextSibling
            if found.IsNone then
                match node.shadowRoot with
                | Some shadow -> found <- findFrameByProxy shadow proxy
                | None -> ()
            found
    Binding.attribute realm globalWindow "document" (fun this ->
        if JsInterop.strictEquals this globalWindow then Binding.ofNode w.Ctx.Document
        else
            match findFrameByProxy w.Ctx.Document this with
            | Some frame ->
                match accessibleSource frame with
                | Some doc -> Binding.ofNode (content frame doc)
                | None when frame.Closed ->
                    frame.Document |> Option.map (snd >> Binding.ofNode) |> Option.defaultValue (JsInterop.undefined ())
                | None -> securityError ()
            | None -> Binding.typeError<JsValue> "Illegal invocation") None
    Binding.attribute realm globalWindow "frames" (fun this -> Binding.receiverOf "Window" receiver this) (replace "frames")
    Binding.attribute realm globalWindow "length" (fun this -> ignore (Binding.receiverOf "Window" receiver this); JsInterop.ofInt w.PublishedFrameCount) (replace "length")
    Binding.attribute realm globalWindow "frameElement" (fun this -> ignore (Binding.receiverOf "Window" receiver this); JsInterop.nullValue ()) None
    Binding.attribute realm globalWindow "closed" (fun this -> ignore (Binding.receiverOf "Window" receiver this); JsInterop.ofBoolean false) None
    let isSecureContext () =
        let proto = w.Ctx.LocationComponent 2
        let host = w.Ctx.LocationComponent 4
        proto = "https:" || proto = "file:" || host = "localhost" || host = "127.0.0.1" || host = "[::1]"
    Binding.attribute realm globalWindow "isSecureContext" (fun _this -> JsInterop.ofBoolean (isSecureContext ())) None
    Binding.attribute realm globalWindow "crossOriginIsolated" (fun _this ->
        JsInterop.ofBoolean (isSecureContext () && JsInterop.isCallable (JsInterop.get globalWindow "SharedArrayBuffer"))) None
    let iframe = Binding.prototypeOf realm "HTMLIFrameElement"
    Binding.attribute realm iframe "contentWindow"
        (fun this ->
            let node = Binding.receiver "HTMLIFrameElement" (fun node -> isHtmlElement node && localNameOf node = "iframe") this
            match frameForElement node with Some frame -> frame.Proxy | None -> JsInterop.nullValue ()) None
    Binding.attribute realm iframe "contentDocument"
        (fun this ->
            let node = Binding.receiver "HTMLIFrameElement" (fun node -> isHtmlElement node && localNameOf node = "iframe") this
            match frameForElement node with
            | Some frame ->
                match accessibleSource frame with
                | Some doc -> Binding.ofNode (content frame doc)
                | None -> JsInterop.nullValue ()
            | None -> JsInterop.nullValue ()) None

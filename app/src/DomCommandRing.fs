/// DOM batched-boundary command ring (P1).
///
/// A fixed shared arena that JS (JIT/QuoteLang native code) writes mutation
/// commands into without crossing to managed, and that managed code drains in a
/// single crossing (`__dom_flush`) by applying each command to the managed DOM
/// model (`Browser.MutableDom`). See docs/DOM-BATCHED-BOUNDARY-DESIGN.md.
///
/// This module owns the managed half: the arena, the id->DomNode registry, and
/// the applier. The JS-side enqueue + DOM shell land on top of these addresses
/// in a later step. Single-threaded (JS thread only) — no locking.
module Browser.DomCommandRing

open System.Runtime.InteropServices
open Browser.MutableDom

/// Addresses, header slots, and opcodes are owned by the shared layout module so
/// this applier and the QuoteLang DOM shell cannot diverge.
module L = Js.QuoteLang.DomRingLayout

// ---- Fixed shared arena ---------------------------------------------------
// The fixed regions (header, command ring, weak table, drop ring) are allocated
// in Js.Runtime.Builtins, beside the collector and enqueue builtins that bake
// their addresses; this module only reads/writes them through the layout.
let private writeCursorAddr = L.writeCursorAddr
let private readCursorAddr  = L.readCursorAddr
let private jsIdCounterAddr = L.jsIdCounterAddr
let private dirtyAddr       = L.dirtyAddr
let private bodyIdAddr      = L.bodyIdAddr
let private docElemIdAddr   = L.docElemIdAddr
let private headIdAddr      = L.headIdAddr
let private dropWriteAddr   = L.dropWriteAddr
let private dropReadAddr    = L.dropReadAddr
let private weakActiveAddr  = L.weakActiveAddr
let private ringBaseAddr    = L.ringBaseAddr

/// JS-minted id partition bit (re-exported from the shared layout).
let JsIdBit = L.JsIdBit

// The mmaps must land exactly at the literal bases the JIT bakes; warn loudly
// if a MAP_FIXED_NOREPLACE fallback diverged them (thin DOM would be broken).
do
    if not (Js.Runtime.Builtins.domRingMemoryOk ()) then
        eprintfn "[dom-ring] WARNING: fixed arena mmap fell back from the baked addresses — thin DOM disabled"

// ---- Registry: id -> DomNode ----------------------------------------------
// `reverse` (node.id -> registry id) keeps ids STABLE per node: a node created
// from a JS-minted CREATE and later found by a managed query must yield the
// SAME id, or wrapper identity (el === el) breaks on the JS side.
let private registry = System.Collections.Generic.Dictionary<int64, DomNode>()
let private reverse = System.Collections.Generic.Dictionary<int, int64>()
let mutable private managedIdCounter = 1L

// Lifecycle (GC cleaner + reclaim; design doc §6): jsDropped = ids whose JS
// wrapper the collector reclaimed (via the drop ring). A registry entry is freed
// only when BOTH detached-from-tree AND JS-dropped. pinned = ids managed hands
// to JS without a crossing (body etc.) — never freed.
let private jsDropped = System.Collections.Generic.HashSet<int64>()
let private pinned = System.Collections.Generic.HashSet<int64>()
// template id -> content-fragment id (fragments pinned; this map is their root).
let private templateContentMap = System.Collections.Generic.Dictionary<int64, int64>()

/// Register an existing (managed-origin) node, returning its fresh managed id.
let registerManaged (node: DomNode) : int64 =
    let id = managedIdCounter
    managedIdCounter <- id + 1L
    registry.[id] <- node
    reverse.[node.id] <- id
    id

/// Bind a specific id to a node (used by the applier for JS-minted CREATE ids).
let register (id: int64) (node: DomNode) =
    registry.[id] <- node
    reverse.[node.id] <- id

/// The registry id for a node — its existing id if registered, else a fresh
/// managed id. Used by sync reads to hand query results to JS. Handing an id
/// back revives it: a new wrapper is about to exist, so any pending drop for
/// the previous wrapper no longer marks the id reclaimable.
let idForNode (node: DomNode) : int64 =
    match reverse.TryGetValue node.id with
    | true, id ->
        jsDropped.Remove id |> ignore
        id
    | _ -> registerManaged node

let tryGet (id: int64) : DomNode option =
    match registry.TryGetValue id with
    | true, n -> Some n
    | _ -> None

let registryCount () = registry.Count

// ---- Arena word access ----------------------------------------------------
let private rd (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let private wr (addr: int64) (v: int64) : unit = Marshal.WriteInt64(nativeint addr, v)
let private rdRing (off: int64) : int64 = Marshal.ReadInt64(nativeint (ringBaseAddr + off))
let private wrRing (off: int64) (v: int64) : unit = Marshal.WriteInt64(nativeint (ringBaseAddr + off), v)

/// Read + release a shared-buffer chain as a UTF-8 string (single consumption).
let private takeChainString (chainId: int64) : string =
    let id = int chainId
    if id <= 0 then ""
    else
        let s =
            Browser.SharedMemory.readImmutableBufferChain id
            |> Option.map System.Text.Encoding.UTF8.GetString
            |> Option.defaultValue ""
        Browser.SharedMemory.releaseImmutableBufferChain id |> ignore
        s

/// Build a shared-buffer chain from a string (for managed-side enqueue / tests).
let chainOfString (value: string) : int64 =
    let bytes = System.Text.Encoding.UTF8.GetBytes(value)
    let seg = Browser.SharedMemory.createOwnedImmutableBuffer bytes
    int64 (Browser.SharedMemory.createImmutableBufferChain [ seg ])

/// camelCase -> kebab-case for CSS property names (style.backgroundColor etc.).
let private kebabCss (name: string) =
    let sb = System.Text.StringBuilder(name.Length + 4)
    for c in name do
        if System.Char.IsUpper c then
            sb.Append('-').Append(System.Char.ToLowerInvariant c) |> ignore
        else
            sb.Append c |> ignore
    sb.ToString()

// ---- Reset (call at page start) -------------------------------------------
let reset () =
    registry.Clear()
    reverse.Clear()
    jsDropped.Clear()
    pinned.Clear()
    templateContentMap.Clear()
    managedIdCounter <- 1L
    wr writeCursorAddr 0L
    wr readCursorAddr 0L
    wr jsIdCounterAddr 0L
    wr dirtyAddr 0L
    wr bodyIdAddr 0L
    wr docElemIdAddr 0L
    wr headIdAddr 0L
    wr dropWriteAddr 0L
    wr dropReadAddr 0L
    wr weakActiveAddr 0L
    wr L.overflowAddr 0L
    // Zero the weak wrapper table (stale entries would alias new ids).
    let mutable off = 0L
    while off < L.WeakTableCapacity * 16L do
        Marshal.WriteInt64(nativeint (L.WeakTableBase + off), 0L)
        off <- off + 8L

/// Enable the collector's weak-table cleaner pass (thin DOM installed).
let activate () = wr weakActiveAddr 1L

let isDirty () = rd dirtyAddr <> 0L

// ---- Managed-side enqueue (mirrors what the JS shell will do natively) -----
let private pushWord (v: int64) =
    let w = rd writeCursorAddr
    wrRing w v
    wr writeCursorAddr (w + 8L)

let private markDirty () = wr dirtyAddr 1L

let enqueueCreateElement (id: int64) (tagChain: int64) =
    pushWord L.OP_CREATE_ELEMENT; pushWord id; pushWord tagChain; markDirty ()
let enqueueCreateText (id: int64) (textChain: int64) =
    pushWord L.OP_CREATE_TEXT; pushWord id; pushWord textChain; markDirty ()
let enqueueAppendChild (parent: int64) (child: int64) =
    pushWord L.OP_APPEND_CHILD; pushWord parent; pushWord child; markDirty ()
let enqueueSetAttr (node: int64) (nameChain: int64) (valChain: int64) =
    pushWord L.OP_SET_ATTR; pushWord node; pushWord nameChain; pushWord valChain; markDirty ()
let enqueueSetText (node: int64) (textChain: int64) =
    pushWord L.OP_SET_TEXT; pushWord node; pushWord textChain; markDirty ()

// ---- Applier: drain the ring into Browser.MutableDom (one crossing) --------

/// Invoked when a <script> element is attached via the ring, so the bridge can
/// queue it for dynamic execution (the applier bypasses the legacy
/// modernDomAppendChild path that normally does this).
let mutable private scriptAttachedHook : (DomNode -> unit) option = None
let setScriptAttachedHook (hook: DomNode -> unit) = scriptAttachedHook <- Some hook

let private notifyIfScript (node: DomNode) =
    match scriptAttachedHook, node.kind with
    | Some hook, ElementNode("script", _, _, _) -> hook node
    | _ -> ()

/// Invoked when an <img> element's src attribute is set or removed through the
/// ring, and for every <img> in a subtree that innerHTML inserted or cloneNode
/// made, so the bridge can start (or re-arm) the element's image load.
let mutable private imageSourceHook : (DomNode -> unit) option = None
let setImageSourceHook (hook: DomNode -> unit) = imageSourceHook <- Some hook

let private notifyIfImageSource (node: DomNode) (attrName: string) =
    match imageSourceHook, node.kind with
    | Some hook, ElementNode("img", _, _, _) when attrName = "src" || attrName = "srcset" || attrName = "sizes" -> hook node
    | _ -> ()

let private notifyImagesIn (node: DomNode) =
    match imageSourceHook with
    | Some hook ->
        let rec walk (n: DomNode) =
            match n.kind with
            | ElementNode("img", _, _, _) -> hook n
            | _ -> ()
            for child in n.children do walk child
        walk node
    | None -> ()

/// The bridge's image state of an <img> (packed; see imageStateFlush).
let mutable private imageStateQuery : (DomNode -> int64) option = None
let setImageStateQuery (query: DomNode -> int64) = imageStateQuery <- Some query

/// JS_DOM_RING_TRACE=1: log every applied command and every flush.
let private traceEnabled =
    System.Environment.GetEnvironmentVariable("JS_DOM_RING_TRACE") = "1"

/// Returns the number of commands applied.
let drain (factory: NodeFactory) : int =
    let w = rd writeCursorAddr
    let mutable r = rd readCursorAddr
    let mutable applied = 0
    let mutable stop = false
    while r < w && not stop do
        let op = rdRing r
        if traceEnabled then
            eprintfn "[dom-ring] cmd@%d op=%d a=0x%X b=0x%X c=0x%X" r op (rdRing (r + 8L)) (rdRing (r + 16L)) (rdRing (r + 24L))
        match op with
        | L.OP_CREATE_ELEMENT ->
            let id = rdRing (r + 8L)
            let tag = takeChainString (rdRing (r + 16L))
            register id (createElement factory tag [])
            r <- r + 24L
        | L.OP_CREATE_TEXT ->
            let id = rdRing (r + 8L)
            let text = takeChainString (rdRing (r + 16L))
            register id (createText factory text)
            r <- r + 24L
        | L.OP_CREATE_COMMENT ->
            let id = rdRing (r + 8L)
            let text = takeChainString (rdRing (r + 16L))
            register id (createComment factory text)
            r <- r + 24L
        | L.OP_CREATE_FRAGMENT ->
            // "#fragment" elements get move-children semantics in appendChild.
            let id = rdRing (r + 8L)
            register id (createElement factory "#fragment" [])
            r <- r + 24L
        | L.OP_APPEND_CHILD ->
            (match tryGet (rdRing (r + 8L)), tryGet (rdRing (r + 16L)) with
             | Some p, Some c ->
                 appendChild p c
                 notifyIfScript c
             | _ -> ())
            r <- r + 24L
        | L.OP_INSERT_BEFORE ->
            (match tryGet (rdRing (r + 8L)), tryGet (rdRing (r + 16L)), tryGet (rdRing (r + 24L)) with
             | Some p, Some nc, Some rc ->
                 insertBefore p nc rc
                 notifyIfScript nc
             | Some p, Some nc, None ->
                 appendChild p nc
                 notifyIfScript nc
             | _ -> ())
            r <- r + 32L
        | L.OP_REMOVE ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n -> (match n.parent with Some p -> removeChild p n | None -> ())
             | None -> ())
            r <- r + 16L
        | L.OP_SET_ATTR ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n ->
                 let name = takeChainString (rdRing (r + 16L))
                 setAttribute n name (takeChainString (rdRing (r + 24L)))
                 notifyIfImageSource n name
             | None -> ())
            r <- r + 32L
        | L.OP_REMOVE_ATTR ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n ->
                 let name = takeChainString (rdRing (r + 16L))
                 removeAttribute n name
                 notifyIfImageSource n name
             | None -> ())
            r <- r + 24L
        | L.OP_SET_TEXT ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n ->
                 let text = takeChainString (rdRing (r + 16L))
                 (match n.kind with
                  | TextNode _ | CommentNode _ -> setText n text
                  | ElementNode _ ->
                      // textContent semantics: replace children with one text node.
                      clearChildren n
                      appendChild n (createText factory text))
             | None -> ())
            r <- r + 24L
        | L.OP_SET_STYLE ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n -> setStyle n (kebabCss (takeChainString (rdRing (r + 16L)))) (takeChainString (rdRing (r + 24L)))
             | None -> ())
            r <- r + 32L
        | L.OP_ADD_CLASS ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n -> addClass n (takeChainString (rdRing (r + 16L)))
             | None -> ())
            r <- r + 24L
        | L.OP_REMOVE_CLASS ->
            (match tryGet (rdRing (r + 8L)) with
             | Some n -> removeClass n (takeChainString (rdRing (r + 16L)))
             | None -> ())
            r <- r + 24L
        | _ ->
            // Unknown opcode: stop to avoid desync rather than misread the stream.
            stop <- true
        if not stop then applied <- applied + 1
    if not stop then wr readCursorAddr w
    wr dirtyAddr 0L
    applied

// ---- Root seeding + factory-bound flush (JS-driven path) ------------------
let mutable private applierFactory : NodeFactory option = None

/// Bind the factory the applier uses to create nodes from CREATE_* commands.
let setFactory (f: NodeFactory) = applierFactory <- Some f

/// Register a root node (e.g. document.body) and publish its id to the header
/// slot the shell reads via DomRing.read. Pinned: JS can re-wrap a header id at
/// any time without a crossing, so it must never be reclaimed.
let seedBody (node: DomNode) : int64 =
    let id = registerManaged node
    pinned.Add id |> ignore
    wr bodyIdAddr id
    id

let seedDocumentElement (node: DomNode) : int64 =
    let id = registerManaged node
    pinned.Add id |> ignore
    wr docElemIdAddr id
    id

let seedHead (node: DomNode) : int64 =
    let id = registerManaged node
    pinned.Add id |> ignore
    wr headIdAddr id
    id

let mutable private rootNode : DomNode option = None

/// Bind the document root the sync reads query against.
let setRoot (node: DomNode) = rootNode <- Some node

// ---- Drop processing + reclaim (detached AND dropped; design doc §6) -------
let private isAttached (node: DomNode) =
    match rootNode with
    | None -> true   // no root bound: never reclaim
    | Some root ->
        let mutable cur = node
        let mutable guard = 0
        while cur.parent.IsSome && guard < 100000 do
            cur <- cur.parent.Value
            guard <- guard + 1
        System.Object.ReferenceEquals(cur, root)

/// Drain the collector's drop ring into jsDropped, then reclaim every id that
/// is both JS-dropped and detached from the live tree. Runs after the mutation
/// drain so drops referencing same-batch CREATEs see their nodes.
let private processDrops () =
    let dw = rd dropWriteAddr
    let mutable dr = rd dropReadAddr
    while dr < dw do
        jsDropped.Add (Marshal.ReadInt64(nativeint (L.DropRingBase + dr * 8L))) |> ignore
        dr <- dr + 1L
    wr dropReadAddr dw
    // Both cursors drained: rewind so the ring never hits its capacity stop.
    if rd dropWriteAddr = dr then
        wr dropWriteAddr 0L
        wr dropReadAddr 0L
    if jsDropped.Count > 0 then
        for id in System.Linq.Enumerable.ToArray jsDropped do
            if pinned.Contains id then
                jsDropped.Remove id |> ignore
            else
                match registry.TryGetValue id with
                | true, node ->
                    if not (isAttached node) then
                        registry.Remove id |> ignore
                        reverse.Remove node.id |> ignore
                        jsDropped.Remove id |> ignore
                | _ ->
                    jsDropped.Remove id |> ignore

/// Drain using the bound factory — invoked from managed observation points
/// (sync reads, turn end, pre-layout). Dirty-gated by callers where it matters.
let flush () : int =
    let pending = rd writeCursorAddr - rd readCursorAddr
    let applied =
        match applierFactory with
        | Some f -> drain f
        | None -> -1
    processDrops ()
    let overflowed = rd L.overflowAddr
    if overflowed > 0L then
        eprintfn "[dom-ring] WARNING: %d commands dropped on ring overflow" overflowed
        wr L.overflowAddr 0L
    if traceEnabled then
        eprintfn "[dom-ring] flush pendingBytes=%d applied=%d registry=%d dropped=%d" pending applied registry.Count jsDropped.Count
    applied

/// Flush only when there's pending work (mutations or drops). The cheap gate
/// (two header reads) makes this safe to call from hot managed paths — the
/// event-pump turn end, per-script completion, and pre-layout.
let flushIfPending () =
    if isDirty () || rd dropWriteAddr > rd dropReadAddr then flush () |> ignore

// ---- Sync reads (managed handlers; flush-if-dirty then query) -------------

let private flushIfDirty () =
    if isDirty () then flush () |> ignore

/// getElementById: consumes the id-string chain, returns a registry id (0 = none).
let getElementByIdFlush (idChain: int64) : int64 =
    flushIfDirty ()
    match rootNode with
    | Some root ->
        match getElementById root (takeChainString idChain) with
        | Some node -> idForNode node
        | None -> 0L
    | None -> 0L

/// querySelector from the document root: consumes the selector chain, returns a
/// registry id (0 = none).
let querySelectorFlush (selectorChain: int64) : int64 =
    flushIfDirty ()
    match rootNode with
    | Some root ->
        match Browser.QueryService.querySelector root (takeChainString selectorChain) with
        | Some node -> idForNode node
        | None -> 0L
    | None -> 0L

let private nodeOf (id: int64) : DomNode option =
    match registry.TryGetValue id with
    | true, n -> Some n
    | _ -> None

/// getAttribute: consumes the name chain; returns a fresh value chain (0 = absent).
let getAttributeFlush (nodeId: int64) (nameChain: int64) : int64 =
    flushIfDirty ()
    let name = takeChainString nameChain
    match nodeOf nodeId with
    | Some n ->
        match getAttribute n name with
        | Some v -> chainOfString v
        | None -> 0L
    | None -> 0L

/// textContent: returns a fresh text chain (0 = empty).
let textContentFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        let text = getTextContent n
        if text = "" then 0L else chainOfString text
    | None -> 0L

/// parentNode: returns the parent's registry id (0 = none/detached).
let parentFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n -> (match n.parent with Some p -> idForNode p | None -> 0L)
    | None -> 0L

let childCountFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n -> int64 n.children.Length
    | None -> 0L

/// childAt: returns (nodeKind <<< 32) ||| childId so the shell picks the right
/// prototype without a second crossing. Kinds: 1=element, 3=text, 8=comment.
let childAtFlush (nodeId: int64) (index: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        if index >= 0L && index < int64 n.children.Length then
            let child = n.children.[int index]
            let kind =
                match child.kind with
                | ElementNode _ -> 1L
                | TextNode _ -> 3L
                | CommentNode _ -> 8L
            (kind <<< 32) ||| idForNode child
        else 0L
    | None -> 0L

/// Scoped querySelector (root = the given node).
let queryScopedFlush (nodeId: int64) (selectorChain: int64) : int64 =
    flushIfDirty ()
    let selector = takeChainString selectorChain
    match nodeOf nodeId with
    | Some n ->
        match Browser.QueryService.querySelector n selector with
        | Some found -> idForNode found
        | None -> 0L
    | None -> 0L

/// Element.matches (1/0); consumes the selector chain.
let matchesFlush (nodeId: int64) (selectorChain: int64) : int64 =
    flushIfDirty ()
    let selector = takeChainString selectorChain
    match nodeOf nodeId with
    | Some n when Browser.QueryService.matches n selector -> 1L
    | _ -> 0L

// Multi-result queries: the count call runs the query and parks the result;
// the nth calls read from it. Single-threaded and consumed immediately by the
// shell, so a single slot suffices. Modes: 0=querySelectorAll,
// 1=getElementsByTagName, 2=getElementsByClassName.
let mutable private lastQueryResult : DomNode list = []

let queryAllCountFlush (nodeId: int64) (mode: int64) (argChain: int64) : int64 =
    flushIfDirty ()
    let arg = takeChainString argChain
    match nodeOf nodeId with
    | Some n ->
        lastQueryResult <-
            match mode with
            | 1L -> Browser.QueryService.getElementsByTagName n arg
            | 2L -> Browser.QueryService.getElementsByClassName n arg
            | _ -> Browser.QueryService.querySelectorAll n arg
        int64 lastQueryResult.Length
    | None ->
        lastQueryResult <- []
        0L

let queryAllNthFlush (index: int64) : int64 =
    if index >= 0L && index < int64 lastQueryResult.Length then
        idForNode lastQueryResult.[int index]
    else 0L

/// innerHTML getter: serialize the node's children to a fresh chain (0 = empty).
let innerHtmlGetFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        let html = serializeInnerHTML n
        if html = "" then 0L else chainOfString html
    | None -> 0L

/// style read: returns the inline style value as a chain (0 = unset).
let styleGetFlush (nodeId: int64) (nameChain: int64) : int64 =
    flushIfDirty ()
    let name = kebabCss (takeChainString nameChain)
    match nodeOf nodeId with
    | Some n ->
        match getStyle n name with
        | Some v -> chainOfString v
        | None -> 0L
    | None -> 0L

/// nodeType: 1=element, 3=text, 8=comment, 11=fragment (0 = unknown id).
let nodeKindFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        match n.kind with
        | ElementNode("#fragment", _, _, _) -> 11L
        | ElementNode("#shadow-root", _, _, _) -> 11L
        | ElementNode _ -> 1L
        | TextNode _ -> 3L
        | CommentNode _ -> 8L
    | None -> 0L

/// tagName/nodeName text as a chain (elements UPPERCASE; #text/#comment).
let tagNameFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        let text =
            match n.kind with
            | ElementNode(tag, _, _, _) -> tag.ToUpperInvariant()
            | TextNode _ -> "#text"
            | CommentNode _ -> "#comment"
        chainOfString text
    | None -> 0L

/// nextSibling: packed (kind <<< 32) ||| id, or 0.
let nextSiblingFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        match n.parent with
        | Some p ->
            let idx = p.children |> List.tryFindIndex (fun c -> c.id = n.id)
            match idx with
            | Some i when i + 1 < p.children.Length ->
                let sib = p.children.[i + 1]
                let kind =
                    match sib.kind with
                    | ElementNode _ -> 1L
                    | TextNode _ -> 3L
                    | CommentNode _ -> 8L
                (kind <<< 32) ||| idForNode sib
            | _ -> 0L
        | None -> 0L
    | None -> 0L

/// previousSibling: packed (kind <<< 32) ||| id, or 0.
let prevSiblingFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n ->
        match n.parent with
        | Some p ->
            let idx = p.children |> List.tryFindIndex (fun c -> c.id = n.id)
            match idx with
            | Some i when i > 0 ->
                let sib = p.children.[i - 1]
                let kind =
                    match sib.kind with
                    | ElementNode _ -> 1L
                    | TextNode _ -> 3L
                    | CommentNode _ -> 8L
                (kind <<< 32) ||| idForNode sib
            | _ -> 0L
        | None -> 0L
    | None -> 0L

/// cloneNode: clones the subtree managed-side; returns packed (kind <<< 32) ||| id.
let cloneNodeFlush (nodeId: int64) (deep: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId, applierFactory with
    | Some n, Some factory ->
        let clone = cloneNode factory n (deep <> 0L)
        notifyImagesIn clone
        let kind =
            match clone.kind with
            | ElementNode _ -> 1L
            | TextNode _ -> 3L
            | CommentNode _ -> 8L
        (kind <<< 32) ||| idForNode clone
    | _ -> 0L

// template.content: per-template cached fragment. Children the parser/innerHTML
// placed on the TEMPLATE node are MOVED into the fragment on access (covers the
// set-innerHTML-then-read-content stamping flow).
let templateContentFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId, applierFactory with
    | Some tpl, Some factory ->
        let isTemplate =
            match tpl.kind with
            | ElementNode("template", _, _, _) -> true
            | _ -> false
        if not isTemplate then 0L
        else
            let fragId =
                match templateContentMap.TryGetValue nodeId with
                | true, f when registry.ContainsKey f -> f
                | _ ->
                    let frag = createElement factory "#fragment" []
                    let id = registerManaged frag
                    pinned.Add id |> ignore
                    templateContentMap.[nodeId] <- id
                    id
            (match nodeOf fragId with
             | Some frag ->
                 for child in List.ofSeq tpl.children do
                     appendChild frag child
                 clearChildren tpl
             | None -> ())
            fragId
    | _ -> 0L

/// hasAttribute (1/0); consumes the name chain.
let hasAttributeFlush (nodeId: int64) (nameChain: int64) : int64 =
    flushIfDirty ()
    let name = takeChainString nameChain
    match nodeOf nodeId with
    | Some n -> (match getAttribute n name with Some _ -> 1L | None -> 0L)
    | None -> 0L

/// Node.contains (1/0): is other inside (or equal to) node?
let containsFlush (nodeId: int64) (otherId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId, nodeOf otherId with
    | Some a, Some b -> if a.id = b.id || contains a b then 1L else 0L
    | _ -> 0L

/// isConnected (1/0): attached to the live document tree.
let isConnectedFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId with
    | Some n -> if isAttached n then 1L else 0L
    | None -> 0L

/// classList.contains (1/0).
let hasClassFlush (nodeId: int64) (classChain: int64) : int64 =
    flushIfDirty ()
    let cls = takeChainString classChain
    match nodeOf nodeId with
    | Some n -> if hasClass n cls then 1L else 0L
    | None -> 0L

/// classList.toggle: flushes (sync point), toggles managed-side, returns new state (1/0).
let toggleClassFlush (nodeId: int64) (classChain: int64) : int64 =
    flushIfDirty ()
    let cls = takeChainString classChain
    match nodeOf nodeId with
    | Some n -> if toggleClass n cls then 1L else 0L
    | None -> 0L

/// innerHTML setter: replace the node's children with the parsed fragment.
let innerHtmlSetFlush (nodeId: int64) (htmlChain: int64) : int64 =
    flushIfDirty ()
    let html = takeChainString htmlChain
    match nodeOf nodeId, applierFactory with
    | Some n, Some factory ->
        clearChildren n
        for parsed in Browser.HtmlParser.parseFragment html do
            let child = fromDomNode factory parsed
            appendChild n child
            notifyImagesIn child
        1L
    | _ -> 0L

/// <img> load state for complete / naturalWidth / naturalHeight / decode():
/// (status <<< 40) ||| (naturalWidth <<< 20) ||| naturalHeight, status 0 = no src,
/// 1 = loading, 2 = loaded, 3 = broken. Flushes first, so a src just set from
/// script reads as loading.
let imageStateFlush (nodeId: int64) : int64 =
    flushIfDirty ()
    match nodeOf nodeId, imageStateQuery with
    | Some n, Some query -> query n
    | _ -> 0L

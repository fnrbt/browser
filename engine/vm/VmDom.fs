module Browser.VmDom

open Browser
open Browser.MutableDom

/// One DOM world. All returned nodes are the actual mutable rendering-tree nodes.
type Context = {
    Document: DomNode
    Factory: NodeFactory
    CurrentScript: unit -> DomNode option
    FocusedElement: unit -> DomNode option
    SetFocus: DomNode -> bool -> unit
    ReadyState: unit -> string
    Write: string -> unit
    UrlChanged: string -> string
    LocationComponent: int -> string
    ViewportWidth: unit -> int
    ViewportHeight: unit -> int
    DevicePixelRatio: unit -> float
    MatchMedia: string -> bool
    ResolveUrl: string -> string
    ModuleResolution: unit -> string
    FrameResource: string -> ResourceStore.IframeDocument option
    InvalidateLayout: DomNode -> unit
    ElementCreated: DomNode -> unit
    Layout: DomNode -> float * float * float * float
    ElementMetrics: DomNode -> VmDocument.ElementMetrics option
    /// document.cookie: the host's cookie jar for the document's URL.
    Cookie: unit -> string
    SetCookie: string -> unit
    SetElementScroll: DomNode -> float option -> float option -> unit
    DocumentScrollSize: unit -> float * float
    ViewportScroll: unit -> float * float
    ElementFromPoint: float -> float -> DomNode option
    IntersectionBoxes: Set<int> -> (float * float) * Map<int, VmDocument.ClientBox list>
    ComputedStyle: DomNode -> string -> string
    ImageState: DomNode -> int64
    ScriptAttached: DomNode -> unit
    ScriptReadyState: DomNode -> string
    ExtendedMedia: bool
    MediaLoadSrc: DomNode -> string -> bool -> unit
    MediaUnload: DomNode -> unit
    MediaPlay: DomNode -> unit
    MediaPause: DomNode -> unit
    MediaMseAttach: DomNode -> int -> unit
    MediaLoop: DomNode -> bool -> unit
    MediaBindSrcObject: DomNode -> bool -> unit
    ReadCanvasPixels: DomNode -> int -> int -> int -> int -> int -> int -> byte[]
    CanvasToDataUrl: DomNode -> int -> int -> string -> string
    /// An IndexedDB storage request (IdbWire): writes the operation after the tag, reads the reply.
    IdbQuery: (VmWire.Writer -> unit) -> (VmWire.Reader -> unit) -> unit
}

let mutable private nodeToJsHook : (DomNode -> JsValue) option = None
let mutable private initNodeHook : (DomNode -> unit) option = None

let setNodeToJs (fn: DomNode -> JsValue) = nodeToJsHook <- Some fn

let initializeNode (node: DomNode) =
    match initNodeHook with
    | Some fn -> fn node
    | None -> ()

let private jsNode (node: DomNode) =
    match nodeToJsHook with
    | Some fn -> fn node
    | None -> JsInterop.ofShared node
let private jsOptional (node: DomNode option) =
    match node with Some n -> jsNode n | None -> JsInterop.nullValue ()

let private htmlNamespace = "http://www.w3.org/1999/xhtml"

let private parseNonNegInt64 (text: string) =
    if text.Length = 0 then -1L
    else
        let mutable value = 0L
        let mutable ok = true
        let mutable i = 0
        while i < text.Length && ok do
            let c = text.[i]
            if c >= '0' && c <= '9' && value <= 9000000000000L then
                value <- value * 10L + int64 (int c - int '0')
            else
                ok <- false
            i <- i + 1
        if ok then value else -1L

let private isHexDigit (c: char) =
    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

let private isValidVp9Codec (value: string) =
    if value = "vp9" then true
    else
        let parts = value.Split([| '.' |])
        let validLevel =
            parts.Length >= 4 &&
            (match parts.[2] with
             | "10" | "11" | "20" | "21" | "30" | "31" | "40" | "41"
             | "50" | "51" | "52" | "60" | "61" | "62" -> true
             | _ -> false)
        if (parts.Length = 4 || parts.Length = 9) && parts.[0] = "vp09" && parts.[1] = "00" && parts.[3] = "08" && validLevel then true
        elif parts.Length = 9 && parts.[0] = "vp09" && parts.[1] = "02" && parts.[3] = "10" && validLevel then
            match parts.[8] with
            | "00" | "01" | "08" | "09" | "10" -> true
            | _ -> false
        else false

let private isValidAvcCodec (value: string) =
    if value = "avc1" || value = "avc3" then true
    elif (value.StartsWith("avc1.", System.StringComparison.Ordinal) || value.StartsWith("avc3.", System.StringComparison.Ordinal))
         && value.Length = 11 then
        let mutable hexOk = true
        for i = 5 to 10 do
            if not (isHexDigit value.[i]) then hexOk <- false
        if not hexOk then false
        else
            match value.Substring(5, 2) with
            | "42" | "4d" | "58" | "64" | "6e" | "7a" | "f4" | "2c" -> true
            | _ -> false
    else false

let private isValidAv1Codec (value: string) =
    let parts = value.Split([| '.' |])
    if parts.Length >= 4 && parts.[0] = "av01" && parts.[1] = "0" && (parts.[3] = "08" || parts.[3] = "10") then
        let lvl = parts.[2]
        lvl.Length = 3
        && (lvl.[0] = '0' || lvl.[0] = '1')
        && (lvl.[1] >= '0' && lvl.[1] <= '9')
        && (lvl.[2] = 'm' || lvl.[2] = 'h')
    else false

let private parseMediaParameters (mediaType: string) =
    let parameters = mediaType.Split([| ';' |])
    let baseType = parameters.[0].Trim().ToLowerInvariant()
    let mutable codecs = None
    let mutable paramsOk = true
    for i = 1 to parameters.Length - 1 do
        let parameter = parameters.[i]
        let equal = parameter.IndexOf('=')
        if equal >= 0 then
            let key = parameter.Substring(0, equal).Trim().ToLowerInvariant()
            let rawVal = parameter.Substring(equal + 1).Trim()
            let unquoted =
                if rawVal.Length >= 2 && rawVal.[0] = '"' && rawVal.[rawVal.Length - 1] = '"' then
                    rawVal.Substring(1, rawVal.Length - 2)
                else rawVal
            let value = unquoted.Trim().ToLowerInvariant()
            if key = "codecs" then codecs <- Some value
            elif key = "width" then
                let w = parseNonNegInt64 value
                if w <= 0L || w > 4096L then paramsOk <- false
            elif key = "height" then
                let h = parseNonNegInt64 value
                if h <= 0L || h > 4096L then paramsOk <- false
            elif key = "bitrate" then
                let b = parseNonNegInt64 value
                if b <= 0L || b > 16000000L then paramsOk <- false
    baseType, codecs, paramsOk

let private classifyCodec (codec: string) =
    if isValidVp9Codec codec then 1 // VP9
    elif codec = "vp8" then 2 // VP8
    elif isValidAvcCodec codec then 3 // AVC
    elif isValidAv1Codec codec then 4 // AV1
    elif codec = "mp4a.40.2" || codec = "mp4a.40.5" || codec = "mp4a.40.29" || codec = "mp4a.40.34" then 10 // AAC
    elif codec = "opus" then 11 // Opus
    elif codec = "vorbis" then 12 // Vorbis
    elif codec = "mp3" then 13 // MP3
    else 0

let private codecsAllowed (codecsText: string) (allowMask: int) (requireVideo: bool) =
    let items = codecsText.Split([| ',' |])
    let mutable ok = false
    let mutable hasVideo = false
    for i = 0 to items.Length - 1 do
        let token = items.[i].Trim()
        if token.Length > 0 then
            let kind = classifyCodec token
            if kind > 0 && ((1 <<< kind) &&& allowMask) <> 0 then
                ok <- true
                if kind < 10 then hasVideo <- true
            else
                ok <- false
                i |> ignore
    if not ok then false
    else
        // Re-check every non-empty token is valid so an invalid token after a valid one fails.
        let mutable allValid = true
        for i = 0 to items.Length - 1 do
            let token = items.[i].Trim()
            if token.Length > 0 then
                let kind = classifyCodec token
                if kind = 0 || ((1 <<< kind) &&& allowMask) = 0 then allValid <- false
        allValid && (not requireVideo || hasVideo)

let private directMediaSupport extended (mediaType: string) =
    let baseType, codecs, paramsOk = parseMediaParameters mediaType
    if not paramsOk then ""
    else
        let webmMask = (1 <<< 1) ||| (1 <<< 2) ||| (1 <<< 4) ||| (1 <<< 11) ||| (1 <<< 12)
        let mp4Mask = (1 <<< 3) ||| (1 <<< 4) ||| (1 <<< 1) ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 13)
        let hlsMask = (1 <<< 3) ||| (1 <<< 4) ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 13)
        let maskOpt =
            match baseType with
            | "video/webm" -> Some webmMask
            | "video/mp4" -> Some mp4Mask
            | "audio/mp4" when extended -> Some ((1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 13))
            | "audio/webm" | "audio/ogg" when extended -> Some ((1 <<< 11) ||| (1 <<< 12))
            | "audio/mpeg" when extended -> Some (1 <<< 13)
            | "audio/aac" when extended -> Some (1 <<< 10)
            | "audio/wav" | "audio/x-wav" | "audio/flac" when extended -> Some 0
            | "application/vnd.apple.mpegurl" | "application/x-mpegurl" -> Some hlsMask
            | _ -> None
        match maskOpt, codecs with
        | None, _ -> ""
        | Some _, None -> "maybe"
        | Some _, Some "" -> ""
        | Some mask, Some c ->
            if codecsAllowed c mask (not (baseType.StartsWith("audio/"))) then "probably" else ""

let private mseMediaSupport (mediaType: string) =
    let baseType, codecs, paramsOk = parseMediaParameters mediaType
    if not paramsOk then false
    else
        match baseType, codecs with
        | "video/mp4", Some c when c.Length > 0 ->
            codecsAllowed c ((1 <<< 3) ||| (1 <<< 4) ||| (1 <<< 1) ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 13)) false
        | "video/webm", Some c when c.Length > 0 ->
            codecsAllowed c ((1 <<< 1) ||| (1 <<< 2) ||| (1 <<< 4) ||| (1 <<< 11) ||| (1 <<< 12)) false
        | "audio/mp4", Some c when c.Length > 0 ->
            codecsAllowed c ((1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 13)) false
        | "audio/webm", Some c when c.Length > 0 ->
            codecsAllowed c ((1 <<< 11) ||| (1 <<< 12)) false
        | _ -> false

let private canTryMediaUrl extended (url: string) =
    if url.StartsWith("data:", System.StringComparison.OrdinalIgnoreCase) then
        let comma = url.IndexOf(',')
        comma > 5 && directMediaSupport extended (url.Substring(5, comma - 5)) <> ""
    else
        let mutable pathEnd = url.Length
        let query = url.IndexOf('?')
        let fragment = url.IndexOf('#')
        if query >= 0 then pathEnd <- min pathEnd query
        if fragment >= 0 then pathEnd <- min pathEnd fragment
        let path = if pathEnd = url.Length then url else url.Substring(0, pathEnd)
        if path.EndsWith(".webm", System.StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".mp4", System.StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".m4v", System.StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".mov", System.StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".m3u8", System.StringComparison.OrdinalIgnoreCase)
           || (extended &&
               (path.EndsWith(".mp3", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".m4a", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".aac", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".ogg", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".oga", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".opus", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".wav", System.StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".flac", System.StringComparison.OrdinalIgnoreCase)))
           || path.EndsWith(".ts", System.StringComparison.OrdinalIgnoreCase) then true
        else
            let mutable i = path.Length - 1
            while i >= 0 && path.[i] <> '/' && path.[i] <> '.' do i <- i - 1
            i < 0 || path.[i] = '/'

let private selectMediaSource (ctx: Context) (media: DomNode) =
    let canPlay =
        match media.kind with
        | ElementNode ("video", _, _, _) -> true
        | ElementNode ("audio", _, _, _) -> ctx.ExtendedMedia
        | _ -> false
    match MutableDom.getAttribute media "src" with
    | Some src ->
        let url = if src.Trim() = "" then "" else ctx.ResolveUrl src
        Some (url, canPlay && url <> "" && canTryMediaUrl ctx.ExtendedMedia url)
    | None ->
        let mutable hasSources = false
        let selected =
            media.children |> List.tryPick (fun child ->
                match child.kind with
                | ElementNode ("source", attrs, _, _) when child.namespaceUri = Some htmlNamespace ->
                    hasSources <- true
                    let mediaQuery = Map.tryFind "media" attrs |> Option.defaultValue ""
                    let contentType = Map.tryFind "type" attrs |> Option.defaultValue ""
                    match Map.tryFind "src" attrs with
                    | Some src when canPlay && src.Trim() <> ""
                                    && (mediaQuery.Trim() = "" || ctx.MatchMedia mediaQuery)
                                    && (contentType.Trim() = "" || directMediaSupport ctx.ExtendedMedia contentType <> "") ->
                        let url = ctx.ResolveUrl src
                        if canTryMediaUrl ctx.ExtendedMedia url then Some (url, true) else None
                    | _ -> None
                | _ -> None)
        if selected.IsSome then selected
        elif hasSources then Some ("", false)
        else None

let private jsArray (nodes: DomNode list) =
    let result = JsInterop.newArray nodes.Length
    nodes |> List.iteri (fun i n -> JsInterop.setIndex result i (jsNode n))
    result

let private jsStringOption value =
    match value with Some s -> JsInterop.ofString s | None -> JsInterop.nullValue ()

let private attributeName (node: DomNode) (name: string) =
    if node.namespaceUri = Some htmlNamespace then name.ToLowerInvariant() else name

let isHtmlTag (tag: string) (node: DomNode) =
    node.namespaceUri = Some htmlNamespace
    && (match node.kind with ElementNode (name, _, _, _) -> name = tag | _ -> false)

/// The DOM operation running (its table name), for the message of a wrong argument.
let mutable private currentOperation = ""

let private requireNode (ctx: Context) (value: JsValue) =
    match JsInterop.tryShared<DomNode> value with
    | Some node when obj.ReferenceEquals(node.hooks, ctx.Factory.hooks) -> node
    | Some _ -> JsInterop.typeError<DomNode> ("Expected a node belonging to this DOM world (" + currentOperation + ": a node of another document)")
    | None -> JsInterop.typeError<DomNode> ("Expected a node belonging to this DOM world (" + currentOperation + ": not a node)")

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

let withOwner (ctx: Context) (owner: DomNode) (create: unit -> 'T) : 'T =
    let previous = ctx.Factory.ownerDocument
    ctx.Factory.ownerDocument <- Some owner
    try create ()
    finally ctx.Factory.ownerDocument <- previous

/// `child` and its shadow-including descendants now belong to `owner`; a template's content to
/// `owner`'s inert template document.
let adopt (ctx: Context) (owner: DomNode) (child: DomNode) =
    MutableDom.adoptInto ctx.Factory owner child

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

let private decodeXmlEntities (text: string) : string =
    if not (text.Contains("&")) then text
    else
        let sb = System.Text.StringBuilder()
        let mutable i = 0
        while i < text.Length do
            if text.[i] = '&' then
                let semi = text.IndexOf(';', i + 1)
                if semi > i + 1 && semi - i <= 12 then
                    let ent = text.Substring(i + 1, semi - i - 1)
                    let mutable decoded = -1
                    let appendCodePoint (cp: int) =
                        if cp <= 0xFFFF then sb.Append(char cp) |> ignore
                        else
                            let u = cp - 0x10000
                            sb.Append(char (0xD800 + (u >>> 10))) |> ignore
                            sb.Append(char (0xDC00 + (u &&& 0x3FF))) |> ignore
                    if ent = "lt" then sb.Append('<') |> ignore; i <- semi + 1
                    elif ent = "gt" then sb.Append('>') |> ignore; i <- semi + 1
                    elif ent = "amp" then sb.Append('&') |> ignore; i <- semi + 1
                    elif ent = "quot" then sb.Append('"') |> ignore; i <- semi + 1
                    elif ent = "apos" then sb.Append('\'') |> ignore; i <- semi + 1
                    elif ent.StartsWith("#x") || ent.StartsWith("#X") then
                        let mutable v = 0
                        let mutable ok = ent.Length > 2
                        for k = 2 to ent.Length - 1 do
                            let c = ent.[k]
                            let d =
                                if c >= '0' && c <= '9' then int c - int '0'
                                elif c >= 'a' && c <= 'f' then 10 + int c - int 'a'
                                elif c >= 'A' && c <= 'F' then 10 + int c - int 'A'
                                else -1
                            if d < 0 then ok <- false
                            elif v <= 0x10FFFF then v <- v * 16 + d
                        if ok && v > 0 && v <= 0x10FFFF then decoded <- v
                        if decoded >= 0 then
                            appendCodePoint decoded
                            i <- semi + 1
                        else
                            sb.Append('&') |> ignore
                            i <- i + 1
                    elif ent.StartsWith("#") then
                        let mutable v = 0
                        let mutable ok = ent.Length > 1
                        for k = 1 to ent.Length - 1 do
                            let c = ent.[k]
                            if c >= '0' && c <= '9' then
                                if v <= 0x10FFFF then v <- v * 10 + (int c - int '0')
                            else ok <- false
                        if ok && v > 0 && v <= 0x10FFFF then decoded <- v
                        if decoded >= 0 then
                            appendCodePoint decoded
                            i <- semi + 1
                        else
                            sb.Append('&') |> ignore
                            i <- i + 1
                    else
                        sb.Append('&') |> ignore
                        i <- i + 1
                else
                    sb.Append('&') |> ignore
                    i <- i + 1
            else
                sb.Append(text.[i]) |> ignore
                i <- i + 1
        sb.ToString()

let private parseXmlNodes (defaultNs: Dom.Namespace) (xml: string) : Dom.Node list =
    let len = xml.Length
    let mutable i = if len > 0 && xml.[0] = '\uFEFF' then 1 else 0
    let isWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'
    let skipWs () =
        while i < len && isWs xml.[i] do i <- i + 1
    let startsWithAt (prefix: string) =
        if i + prefix.Length > len then false
        else
            let mutable matched = true
            let mutable k = 0
            while matched && k < prefix.Length do
                let a = xml.[i + k]
                let b = prefix.[k]
                let la = if a >= 'A' && a <= 'Z' then char (int a + 32) else a
                let lb = if b >= 'A' && b <= 'Z' then char (int b + 32) else b
                if la <> lb then matched <- false
                k <- k + 1
            matched
    let isNameChar (c: char) =
        not (isWs c) && c <> '>' && c <> '/' && c <> '=' && c <> '<'
    let readName () =
        let start = i
        while i < len && isNameChar xml.[i] do i <- i + 1
        xml.Substring(start, i - start)
    let readAttrs () =
        let attrs = ResizeArray<string * string>()
        let mutable stop = false
        while i < len && not stop do
            skipWs ()
            if i >= len || xml.[i] = '>' || startsWithAt "/>" then
                stop <- true
            else
                let name = readName ()
                if name.Length = 0 then
                    i <- i + 1
                else
                    skipWs ()
                    let value =
                        if i < len && xml.[i] = '=' then
                            i <- i + 1
                            skipWs ()
                            if i < len && (xml.[i] = '"' || xml.[i] = '\'') then
                                let quote = xml.[i]
                                i <- i + 1
                                let vStart = i
                                while i < len && xml.[i] <> quote do i <- i + 1
                                let raw = xml.Substring(vStart, i - vStart)
                                if i < len then i <- i + 1
                                decodeXmlEntities raw
                            else
                                let vStart = i
                                while i < len && not (isWs xml.[i]) && xml.[i] <> '>' && not (startsWithAt "/>") do i <- i + 1
                                decodeXmlEntities (xml.Substring(vStart, i - vStart))
                        else ""
                    attrs.Add(name, value)
        attrs |> List.ofSeq
    let rec parseChildren (stopTag: string option) (parentNs: Dom.Namespace) (acc: ResizeArray<Dom.Node>) =
        let mutable doneChildren = false
        while i < len && not doneChildren do
            if xml.[i] = '<' then
                if startsWithAt "<!--" then
                    let endIdx = xml.IndexOf("-->", i + 4, System.StringComparison.Ordinal)
                    let text = if endIdx >= 0 then xml.Substring(i + 4, endIdx - i - 4) else xml.Substring(i + 4)
                    acc.Add(Dom.Comment text)
                    i <- if endIdx >= 0 then endIdx + 3 else len
                elif startsWithAt "<![CDATA[" then
                    let endIdx = xml.IndexOf("]]>", i + 9, System.StringComparison.Ordinal)
                    let text = if endIdx >= 0 then xml.Substring(i + 9, endIdx - i - 9) else xml.Substring(i + 9)
                    acc.Add(Dom.Text text)
                    i <- if endIdx >= 0 then endIdx + 3 else len
                elif startsWithAt "<?" then
                    let endIdx = xml.IndexOf("?>", i + 2, System.StringComparison.Ordinal)
                    i <- if endIdx >= 0 then endIdx + 2 else len
                elif startsWithAt "<!" then
                    let endIdx = xml.IndexOf('>', i + 2)
                    i <- if endIdx >= 0 then endIdx + 1 else len
                elif i + 1 < len && xml.[i + 1] = '/' then
                    let closeStart = i
                    i <- i + 2
                    let closeName = readName ()
                    let gt = xml.IndexOf('>', i)
                    i <- if gt >= 0 then gt + 1 else len
                    match stopTag with
                    | Some t when t = closeName -> doneChildren <- true
                    | Some _ -> ()
                    | None -> ignore closeStart
                else
                    i <- i + 1
                    let tag = readName ()
                    if tag.Length = 0 then
                        i <- min len (i + 1)
                    else
                        let attrs = readAttrs ()
                        let selfClosing = startsWithAt "/>"
                        if selfClosing then i <- i + 2
                        elif i < len && xml.[i] = '>' then i <- i + 1
                        let elemNs =
                            match attrs |> List.tryFind (fun (k, _) -> k = "xmlns") with
                            | Some (_, nsVal) when nsVal = "http://www.w3.org/2000/svg" -> Dom.SVG
                            | Some (_, nsVal) when nsVal = "http://www.w3.org/1998/Math/MathML" -> Dom.MathML
                            | Some (_, nsVal) when nsVal = "http://www.w3.org/1999/xhtml" -> Dom.HTML
                            | _ -> parentNs
                        let children = ResizeArray<Dom.Node>()
                        if not selfClosing then
                            parseChildren (Some tag) elemNs children
                        acc.Add(Dom.Element (tag, elemNs, attrs, children |> List.ofSeq))
            else
                let tStart = i
                while i < len && xml.[i] <> '<' do i <- i + 1
                let raw = xml.Substring(tStart, i - tStart)
                let decoded = decodeXmlEntities raw
                if stopTag.IsSome then
                    acc.Add(Dom.Text decoded)
                elif decoded.Trim().Length > 0 then
                    acc.Add(Dom.Text decoded)
    let rootNodes = ResizeArray<Dom.Node>()
    parseChildren None defaultNs rootNodes
    rootNodes |> List.ofSeq

let private parseDocument (ctx: Context) (html: string) (mimeType: string) =
    // DOMParser owns a distinct, inert document; never graft its nodes into the live document.
    let parsed = MutableDom.createDocument ctx.Factory
    let lowerMime = mimeType.Trim().ToLowerInvariant()
    let trees =
        if lowerMime = "application/xml" || lowerMime = "text/xml" || lowerMime = "application/xhtml+xml" then
            parseXmlNodes Dom.HTML html
        elif lowerMime = "image/svg+xml" then
            parseXmlNodes Dom.SVG html
        else
            HtmlParser.parseInertHtmlDocument html
    withOwner ctx parsed (fun () ->
        for tree in trees do
            let child = MutableDom.fromDomNode ctx.Factory tree
            markScriptsInert child
            MutableDom.appendChild parsed child
        parsed)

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
    // DOMRectReadOnly.toJSON (Geometry 1 §2.1): its attributes as a plain object.
    JsInterop.set result "toJSON" (JsInterop.export "toJSON" 0 (fun this _ ->
        let copy = JsInterop.newObject ()
        for name in [ "x"; "y"; "width"; "height"; "top"; "right"; "bottom"; "left" ] do
            JsInterop.set copy name (JsInterop.get this name)
        copy))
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
    let existing = JsInterop.get (JsInterop.globalThis()) "__browserVmDomOperations"
    let table =
        if JsInterop.valueKind existing >= 6 then existing
        else JsInterop.newObject ()
    let add name arity callback =
        JsInterop.set table name (JsInterop.export name arity (fun _ arguments ->
            currentOperation <- name
            callback arguments))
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
    let docObj = jsNode ctx.Document
    let docCtor = JsInterop.get (JsInterop.globalThis()) "Document"
    if JsInterop.isCallable docCtor then
        let docProto = JsInterop.get docCtor "prototype"
        let objCtor = JsInterop.get (JsInterop.globalThis()) "Object"
        let setProto = JsInterop.get objCtor "setPrototypeOf"
        if JsInterop.isCallable setProto then
            let args = JsInterop.newArray 2
            JsInterop.setIndex args 0 docObj
            JsInterop.setIndex args 1 docProto
            JsInterop.invoke setProto objCtor args |> ignore
    JsInterop.set table "document" docObj
    JsInterop.set (JsInterop.globalThis()) "document" docObj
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
            MutableDom.clearChildren n
            if value <> "" then
                let owner = n.ownerDocument.Value
                MutableDom.appendChild n (withOwner ctx owner (fun () -> MutableDom.createText ctx.Factory value))
        notifyScriptMutation ctx n
        doneValue ())
    add "querySelector" 2 (fun args ->
        Query.querySelector (node ctx args 0) (str args 1) |> jsOptional)
    add "querySelectorAll" 2 (fun args ->
        Query.querySelectorAll (node ctx args 0) (str args 1) |> jsArray)
    add "matches" 2 (fun args -> JsInterop.ofBoolean (Query.matches (element ctx args 0) (str args 1)))
    add "htmlTitleElement" 1 (fun args ->
        Query.querySelectorAll (node ctx args 0) "title"
        |> List.tryFind (fun n -> n.namespaceKind = Browser.Dom.HTML)
        |> jsOptional)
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
        let mode = str args 1
        if mode <> "open" && mode <> "closed" then JsInterop.typeError<unit> "Invalid shadow root mode"
        match host.shadowRoot with
        | Some existing when MutableDom.isDeclarativeShadowRoot existing
                             && MutableDom.getAttribute existing "mode" = Some mode ->
            MutableDom.takeOverDeclarativeShadowRoot existing
            ctx.InvalidateLayout host
            jsNode existing
        | Some _ -> JsInterop.typeError "Shadow root already attached"
        | None ->
            let shadow = MutableDom.createShadowRoot ctx.Factory host mode
            ctx.InvalidateLayout host
            jsNode shadow)
    // A shadow root the parser made (declarative shadow DOM) is not in the JS layer's slot yet.
    add "shadowRootOf" 1 (fun args ->
        match (element ctx args 0).shadowRoot with
        | Some root -> jsNode root
        | None -> JsInterop.nullValue ())
    add "shadowRootMode" 1 (fun args ->
        JsInterop.ofString (MutableDom.getAttribute (node ctx args 0) "mode" |> Option.defaultValue "open"))
    add "takeOverDeclarativeShadow" 1 (fun args ->
        let host = element ctx args 0
        match host.shadowRoot with
        | Some existing when MutableDom.isDeclarativeShadowRoot existing ->
            MutableDom.takeOverDeclarativeShadowRoot existing
            ctx.InvalidateLayout host
        | _ -> ()
        doneValue ())
    add "templateContent" 1 (fun args ->
        let template = element ctx args 0
        match template.kind with
        | ElementNode ("template", _, _, _) when template.namespaceUri = Some htmlNamespace -> ()
        | _ -> JsInterop.typeError<unit> "Expected a template element"
        match template.templateContent with
        | Some fragment -> jsNode fragment
        | None ->
            let owner = MutableDom.templateContentsOwner ctx.Factory template.ownerDocument.Value
            let fragment = withOwner ctx owner (fun () -> MutableDom.createElement ctx.Factory "#fragment" [])
            template.templateContent <- Some fragment
            let children = template.children
            children |> List.iter (fun child -> MutableDom.appendChild fragment child)
            jsNode fragment)
    add "currentScript" 1 (fun args ->
        let doc = document ctx args 0
        if obj.ReferenceEquals(doc, ctx.Document) then jsOptional (ctx.CurrentScript ())
        else JsInterop.nullValue ())
    add "parseHtml" 3 (fun args ->
        let _ = document ctx args 0
        let mimeArg = arg args 2
        let mimeType =
            if JsInterop.isNullOrUndefined mimeArg then "text/html"
            else JsInterop.toString mimeArg
        jsNode (parseDocument ctx (str args 1) mimeType))
    add "readyState" 1 (fun args ->
        let doc = document ctx args 0
        JsInterop.ofString (if obj.ReferenceEquals(doc, ctx.Document) then ctx.ReadyState () else "complete"))
    add "getComputedStyle" 2 (fun args -> JsInterop.ofString (ctx.ComputedStyle (element ctx args 0) (str args 1)))
    add "layout" 1 (fun args ->
        let x, y, width, height = ctx.Layout (element ctx args 0)
        jsRect { x = x; y = y; width = width; height = height })
    add "elementFromPoint" 2 (fun args ->
        jsOptional (ctx.ElementFromPoint (JsInterop.toNumber (arg args 0)) (JsInterop.toNumber (arg args 1))))
    let mutable childWriteBuffers : Map<int, string> = Map.empty
    add "documentOpen" 1 (fun args ->
        let doc = document ctx args 0
        if not (obj.ReferenceEquals(doc, ctx.Document)) then
            childWriteBuffers <- Map.add doc.id "" childWriteBuffers
            while doc.firstChild.IsSome do
                MutableDom.removeChild doc doc.firstChild.Value
        doneValue ())
    add "documentWrite" 2 (fun args ->
        let doc = document ctx args 0
        if obj.ReferenceEquals(doc, ctx.Document) then
            ctx.Write (str args 1)
        else
            let prev = Map.tryFind doc.id childWriteBuffers |> Option.defaultValue ""
            let combined = prev + str args 1
            childWriteBuffers <- Map.add doc.id combined childWriteBuffers
            while doc.firstChild.IsSome do
                MutableDom.removeChild doc doc.firstChild.Value
            withOwner ctx doc (fun () ->
                for tree in HtmlParser.parseInertHtmlDocument combined do
                    let child = MutableDom.fromDomNode ctx.Factory tree
                    markScriptsInert child
                    MutableDom.appendChild doc child)
        doneValue ())
    add "documentClose" 1 (fun args ->
        let doc = document ctx args 0
        if not (obj.ReferenceEquals(doc, ctx.Document)) then
            childWriteBuffers <- Map.remove doc.id childWriteBuffers
        doneValue ())
    add "historyUrlChanged" 1 (fun args -> JsInterop.ofString (ctx.UrlChanged (str args 0)))
    add "locationComponent" 1 (fun args -> JsInterop.ofString (ctx.LocationComponent (JsInterop.toInt (arg args 0))))
    add "viewportWidth" 0 (fun _ -> JsInterop.ofInt (ctx.ViewportWidth ()))
    add "viewportHeight" 0 (fun _ -> JsInterop.ofInt (ctx.ViewportHeight ()))
    add "devicePixelRatio" 0 (fun _ -> JsInterop.ofNumber (ctx.DevicePixelRatio ()))
    add "matchMedia" 1 (fun args -> JsInterop.ofBoolean (ctx.MatchMedia (str args 0)))
    add "resolveUrl" 1 (fun args -> JsInterop.ofString (ctx.ResolveUrl (str args 0)))
    add "moduleResolution" 0 (fun _ -> JsInterop.ofString (ctx.ModuleResolution ()))
    add "imageState" 1 (fun args -> JsInterop.ofNumber (float (ctx.ImageState (element ctx args 0))))
    add "imageCurrentSrc" 1 (fun args ->
        JsInterop.ofString ((element ctx args 0).imageSource |> Option.defaultValue ""))
    add "scriptReadyState" 1 (fun args -> JsInterop.ofString (ctx.ScriptReadyState (element ctx args 0)))
    add "mediaCanPlayType" 1 (fun args -> JsInterop.ofString (directMediaSupport ctx.ExtendedMedia (str args 0)))
    add "mediaMseTypeSupported" 1 (fun args -> JsInterop.ofBoolean (mseMediaSupport (str args 0)))
    add "mediaSelectSource" 1 (fun args ->
        match selectMediaSource ctx (element ctx args 0) with
        | Some (url, supported) ->
            let result = JsInterop.newArray 2
            JsInterop.setIndex result 0 (JsInterop.ofString url)
            JsInterop.setIndex result 1 (JsInterop.ofBoolean supported)
            result
        | None -> doneValue ())
    add "mediaLoadSrc" 3 (fun args -> ctx.MediaLoadSrc (element ctx args 0) (str args 1) (JsInterop.toBoolean (arg args 2)); doneValue ())
    add "mediaUnload" 1 (fun args -> ctx.MediaUnload (element ctx args 0); doneValue ())
    add "mediaPlay" 1 (fun args -> ctx.MediaPlay (element ctx args 0); doneValue ())
    add "mediaPause" 1 (fun args -> ctx.MediaPause (element ctx args 0); doneValue ())
    add "mediaMseAttach" 2 (fun args -> ctx.MediaMseAttach (element ctx args 0) (JsInterop.toInt (arg args 1)); doneValue ())
    add "mediaLoop" 2 (fun args -> ctx.MediaLoop (element ctx args 0) (JsInterop.toBoolean (arg args 1)); doneValue ())
    add "mediaNodeId" 1 (fun args -> JsInterop.ofNumber (float (element ctx args 0).id))
    add "mediaBindSrcObject" 2 (fun args -> ctx.MediaBindSrcObject (element ctx args 0) (JsInterop.toBoolean (arg args 1)); doneValue ())
    table

/// Install hooks after the runtime surface has supplied initializeNode and record. Attribute
/// changes reach the DOM bindings (event handler content attributes), installed after this.
/// No registry of detached nodes is kept; each node refers only to its world's hook cell.
let finishInstall (ctx: Context) (table: JsValue) =
    let initializer = JsInterop.get table "initializeNode"
    let recorder = JsInterop.get table "record"
    if not (JsInterop.isCallable initializer && JsInterop.isCallable recorder) then
        JsInterop.typeError<unit> "DOM surface must install initializeNode and record callbacks"
    let tagCache = System.Collections.Generic.Dictionary<string, JsValue>()
    let nsCache = System.Collections.Generic.Dictionary<string, JsValue>()
    let jsUndefined = JsInterop.undefined ()
    let jsNull = JsInterop.nullValue ()
    let jsHtmlNs = JsInterop.ofString htmlNamespace
    let jsSvgNs = JsInterop.ofString "http://www.w3.org/2000/svg"
    let jsShadowRootTag = JsInterop.ofString "#shadow-root"
    let jsFragmentTag = JsInterop.ofString "#fragment"
    let jsKind1 = JsInterop.ofInt 1
    let jsKind3 = JsInterop.ofInt 3
    let jsKind8 = JsInterop.ofInt 8
    let jsKind9 = JsInterop.ofInt 9
    let jsKind10 = JsInterop.ofInt 10
    let jsKind11 = JsInterop.ofInt 11
    let cachedString (cache: System.Collections.Generic.Dictionary<string, JsValue>) (text: string) : JsValue =
        match cache.TryGetValue text with
        | true, cached -> cached
        | false, _ ->
            let value = JsInterop.ofString text
            cache.[text] <- value
            value
    let initArgs = JsInterop.newArray 4
    let inInit = [| false |]
    let callInit (n: DomNode) =
        let kind = nodeKind n
        let jsKind =
            match kind with
            | 1 -> jsKind1
            | 3 -> jsKind3
            | 8 -> jsKind8
            | 9 -> jsKind9
            | 10 -> jsKind10
            | 11 -> jsKind11
            | _ -> JsInterop.ofInt kind
        let jsNs =
            if kind = 1 then
                match n.namespaceUri with
                | Some ns when ns = htmlNamespace -> jsHtmlNs
                | Some ns when ns = "http://www.w3.org/2000/svg" -> jsSvgNs
                | Some ns -> cachedString nsCache ns
                | None -> jsNull
            else jsNull
        let jsTag =
            if kind = 1 || kind = 11 then
                match n.kind with
                | ElementNode ("#shadow-root", _, _, _) -> jsShadowRootTag
                | ElementNode ("#fragment", _, _, _) -> jsFragmentTag
                | ElementNode (tag, _, _, _) -> cachedString tagCache tag
                | _ -> jsUndefined
            else jsUndefined
        let wasInInit = inInit.[0]
        let args = if wasInInit then JsInterop.newArray 4 else initArgs
        inInit.[0] <- true
        try
            JsInterop.setIndex args 0 (JsInterop.ofShared n)
            JsInterop.setIndex args 1 jsKind
            JsInterop.setIndex args 2 jsNs
            JsInterop.setIndex args 3 jsTag
            JsInterop.invoke initializer table args |> ignore
        finally
            if not wasInInit then
                JsInterop.setIndex args 0 jsUndefined
                JsInterop.setIndex args 3 jsUndefined
            inInit.[0] <- wasInInit
    initNodeHook <- Some callInit
    let call fn argument =
        let args = JsInterop.newArray 1
        JsInterop.setIndex args 0 argument
        JsInterop.invoke fn table args |> ignore
    ctx.Factory.created <- Some (fun n ->
        ctx.ElementCreated n)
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
    let rec initialize n =
        ctx.ElementCreated n
        for child in n.children do initialize child
        match n.shadowRoot with Some root -> initialize root | None -> ()
        match n.templateContent with Some fragment -> initialize fragment | None -> ()
    initialize ctx.Document

/// Called during world teardown, before releasing the retained JS operations table.
let detach (ctx: Context) =
    ctx.Factory.created <- None
    ctx.Factory.hooks.record <- None
    ctx.Factory.hooks.attributeChanged <- None
    initNodeHook <- None
    nodeToJsHook <- None

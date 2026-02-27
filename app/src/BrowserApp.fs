/// Main browser application entry point
module App.BrowserApp

open System
open Renderer
open Platform
open App.Chrome

// =============================================================================
// Display server detection
// =============================================================================

let private createWindow (title: string) (width: int) (height: int) : IWindow =
    // Try Wayland first
    let waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")
    if waylandDisplay <> null && waylandDisplay <> "" then
        try
            let w = WaylandWindow.WaylandWindow.Create(title, width, height)
            eprintfn "[backend] Wayland (WAYLAND_DISPLAY=%s)" waylandDisplay
            w
        with ex ->
            eprintfn "[backend] Wayland failed (%s), falling back to X11" ex.Message
            X11Window.X11Window.Create(title, width, height)
    else
        eprintfn "[backend] X11 (no WAYLAND_DISPLAY)"
        X11Window.X11Window.Create(title, width, height)

// =============================================================================
// Navigation history
// =============================================================================

type NavigationHistory = {
    BackStack: string list
    ForwardStack: string list
    Current: string
}

type PageJsBridge = {
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
}

module NavigationHistory =
    let empty = { BackStack = []; ForwardStack = []; Current = "" }

    let push (url: string) (h: NavigationHistory) : NavigationHistory =
        if h.Current = "" then
            { h with Current = url; ForwardStack = [] }
        else
            { BackStack = h.Current :: h.BackStack; ForwardStack = []; Current = url }

    let goBack (h: NavigationHistory) : NavigationHistory option =
        match h.BackStack with
        | prev :: rest ->
            Some { BackStack = rest; ForwardStack = h.Current :: h.ForwardStack; Current = prev }
        | [] -> None

    let goForward (h: NavigationHistory) : NavigationHistory option =
        match h.ForwardStack with
        | next :: rest ->
            Some { BackStack = h.Current :: h.BackStack; ForwardStack = rest; Current = next }
        | [] -> None

    let canGoBack (h: NavigationHistory) : bool = not h.BackStack.IsEmpty
    let canGoForward (h: NavigationHistory) : bool = not h.ForwardStack.IsEmpty

// =============================================================================
// Browser state
// =============================================================================

type BrowserState = {
    Chrome: ChromeState
    mutable Width: int
    mutable Height: int
    mutable UILayout: App.Ui.Layout.LayoutNode option
    ContentScroll: App.Ui.Widget.ScrollState
    mutable LastMouse: float * float
    // Live content pipeline state
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ContentDirty: bool
    mutable CurrentHtml: string
    mutable CurrentCss: string
    mutable History: NavigationHistory
    mutable PageJsBridge: PageJsBridge option
    mutable FocusedHandle: int option
    mutable Callbacks: ChromeCallbacks
    // Keyboard modifier state
    mutable ShiftDown: bool
    mutable CtrlDown: bool
    // Zoom
    mutable ZoomLevel: float
    // Status bar
    HoveredLink: App.Ui.Reactive.Signal<string>
    // Adblock engine
    mutable Adblock: Browser.AdblockEngine.AdblockState option
    // Storage engine
    mutable Storage: Storage.StorageEngine.StorageEngine option
}

let private createBrowserState width height = {
    Chrome = createChromeState()
    Width = width
    Height = height
    UILayout = None
    ContentScroll = App.Ui.Widget.createScrollState()
    LastMouse = (0.0, 0.0)
    DomRoot = None
    Stylesheet = Browser.CssParser.parse ""
    LayoutRoot = None
    LayoutCache = Map.empty
    ContentCmds = []
    ContentHeight = 0.0
    ContentDirty = true
    CurrentHtml = ""
    CurrentCss = ""
    History = NavigationHistory.empty
    PageJsBridge = None
    FocusedHandle = None
    Callbacks = defaultCallbacks
    ShiftDown = false
    CtrlDown = false
    ZoomLevel = 1.0
    HoveredLink = App.Ui.Reactive.signal ""
    Adblock = None
    Storage = None
}

// =============================================================================
// Helpers
// =============================================================================

/// Resolve @import url("...") directives by fetching and inlining the imported CSS.
/// Returns CSS with @import lines replaced by fetched content. Max 3 levels of nesting.
/// Skips imports with media queries requiring dark mode or high contrast.
let rec private resolveImports (cssText: string) (baseUrl: string) (depth: int) : string =
    if depth > 3 then cssText
    else
        let importRe = System.Text.RegularExpressions.Regex("""@import\s+url\(["']?([^"')]+)["']?\)([^;]*);""")
        let mutable result = cssText
        let mutable m = importRe.Match(result)
        while m.Success do
            let url = m.Groups.[1].Value.Trim()
            let mediaQuery = m.Groups.[2].Value.Trim().ToLower()
            // Skip imports with dark-mode or high-contrast media queries
            let shouldSkip =
                mediaQuery.Contains("prefers-color-scheme: dark") ||
                mediaQuery.Contains("prefers-contrast: more")
            let imported =
                if shouldSkip then ""
                else
                    let resolvedUrl =
                        if Browser.UrlResolver.isAbsoluteUrl url then url
                        else Browser.UrlResolver.resolve baseUrl url
                    try
                        let css = Browser.HttpFetch.fetchString resolvedUrl
                        resolveImports css resolvedUrl (depth + 1)
                    with _ -> ""
            result <- result.Substring(0, m.Index) + imported + result.Substring(m.Index + m.Length)
            m <- importRe.Match(result, m.Index + imported.Length)
        result

/// Extract <title> text from HTML string, fallback to URL
let private pageTitle (html: string) (url: string) : string =
    let lower = html.AsSpan()
    let mutable i = 0
    let mutable found = false
    let mutable startIdx = -1
    let mutable endIdx = -1
    // Simple scan for <title>...</title>
    while i < lower.Length - 7 && not found do
        if lower.[i] = '<' &&
           (lower.[i+1] = 't' || lower.[i+1] = 'T') &&
           (lower.[i+2] = 'i' || lower.[i+2] = 'I') &&
           (lower.[i+3] = 't' || lower.[i+3] = 'T') &&
           (lower.[i+4] = 'l' || lower.[i+4] = 'L') &&
           (lower.[i+5] = 'e' || lower.[i+5] = 'E') &&
           lower.[i+6] = '>' then
            startIdx <- i + 7
            // Find closing </title>
            let mutable j = startIdx
            while j < lower.Length - 8 && not found do
                if lower.[j] = '<' && lower.[j+1] = '/' &&
                   (lower.[j+2] = 't' || lower.[j+2] = 'T') &&
                   (lower.[j+3] = 'i' || lower.[j+3] = 'I') &&
                   (lower.[j+4] = 't' || lower.[j+4] = 'T') &&
                   (lower.[j+5] = 'l' || lower.[j+5] = 'L') &&
                   (lower.[j+6] = 'e' || lower.[j+6] = 'E') &&
                   lower.[j+7] = '>' then
                    endIdx <- j
                    found <- true
                j <- j + 1
        i <- i + 1
    if found && startIdx >= 0 && endIdx > startIdx then
        html.Substring(startIdx, endIdx - startIdx).Trim()
    else
        // Fallback to URL
        if url.Length > 0 then url else "Untitled"

// =============================================================================
// Content pipeline (parse, layout, paint)
// =============================================================================

let private defaultCss = Browser.UserAgentCss.css

/// Walk MutableDom tree rewriting relative URLs to absolute
let resolveUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
    let rec walk (n: Browser.MutableDom.DomNode) =
        match n.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, styles, listeners) ->
            let mutable changed = false
            let mutable newAttrs = attrs
            if tag = "img" then
                match Map.tryFind "src" attrs with
                | Some src when not (Browser.UrlResolver.isAbsoluteUrl src) ->
                    newAttrs <- Map.add "src" (Browser.UrlResolver.resolve baseUrl src) newAttrs
                    changed <- true
                | _ -> ()
            if tag = "a" then
                match Map.tryFind "href" attrs with
                | Some href when not (Browser.UrlResolver.isAbsoluteUrl href) && not (href.StartsWith("#")) ->
                    newAttrs <- Map.add "href" (Browser.UrlResolver.resolve baseUrl href) newAttrs
                    changed <- true
                | _ -> ()
            if changed then
                n.kind <- Browser.MutableDom.ElementNode(tag, newAttrs, styles, listeners)
            for child in n.children do
                walk child
        | _ -> ()
    walk node

/// Resolve relative url() references in CSS text against a base URL
let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let re = System.Text.RegularExpressions.Regex("""url\(\s*["']?([^"')]+)["']?\s*\)""")
        re.Replace(cssText, fun m ->
            let url = m.Groups.[1].Value.Trim()
            if Browser.UrlResolver.isAbsoluteUrl url || url.StartsWith("data:") then
                m.Value
            else
                let resolved = Browser.UrlResolver.resolve cssBaseUrl url
                sprintf "url(\"%s\")" resolved)

/// Extract inline <script> contents from raw HTML.
/// Note: HtmlParser discards script nodes, so we scan the source text directly.
let private extractInlineScripts (html: string) : string list =
    let re = System.Text.RegularExpressions.Regex(
        @"<script\b([^>]*)>([\s\S]*?)</script>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    re.Matches(html)
    |> Seq.cast<System.Text.RegularExpressions.Match>
    |> Seq.choose (fun m ->
        let attrs = m.Groups.[1].Value
        let code = m.Groups.[2].Value
        // Skip external scripts for now (src=...).
        if attrs.IndexOf("src", StringComparison.OrdinalIgnoreCase) >= 0 then None
        elif String.IsNullOrWhiteSpace(code) then None
        else Some code)
    |> Seq.toList

let private clearDomBridgeHandlers () =
    Js.Compile.Compile.setDomSetAttrByIdHandler None
    Js.Compile.Compile.setDomGetElementByIdHandler None
    Js.Compile.Compile.setDomGetBodyHandler None
    Js.Compile.Compile.setDomCreateElementHandler None
    Js.Compile.Compile.setDomCreateTextNodeHandler None
    Js.Compile.Compile.setDomCreateCommentHandler None
    Js.Compile.Compile.setDomCreateDocumentFragmentHandler None
    Js.Compile.Compile.setDomAppendChildHandler None
    Js.Compile.Compile.setDomRemoveChildHandler None
    Js.Compile.Compile.setDomInsertBeforeHandler None
    Js.Compile.Compile.setDomReplaceChildHandler None
    Js.Compile.Compile.setDomContainsHandler None
    Js.Compile.Compile.setDomGetNextSiblingHandler None
    Js.Compile.Compile.setDomGetPreviousSiblingHandler None
    Js.Compile.Compile.setDomGetParentNodeHandler None
    Js.Compile.Compile.setDomGetFirstChildHandler None
    Js.Compile.Compile.setDomGetLastChildHandler None
    Js.Compile.Compile.setDomIsElementHandler None
    Js.Compile.Compile.setDomGetNodeTypeHandler None
    Js.Compile.Compile.setDomGetTagNameHandler None
    Js.Compile.Compile.setDomSetAttributeHandler None
    Js.Compile.Compile.setDomGetAttributeHandler None
    Js.Compile.Compile.setDomHasAttributeHandler None
    Js.Compile.Compile.setDomRemoveAttributeHandler None
    Js.Compile.Compile.setDomAddClassHandler None
    Js.Compile.Compile.setDomHasClassHandler None
    Js.Compile.Compile.setDomRemoveClassHandler None
    Js.Compile.Compile.setDomToggleClassHandler None
    Js.Compile.Compile.setDomSetClassNameHandler None
    Js.Compile.Compile.setDomGetClassNameHandler None
    Js.Compile.Compile.setDomGetTextContentHandler None
    Js.Compile.Compile.setDomSetStyleHandler None
    Js.Compile.Compile.setDomSetTextContentHandler None
    Js.Compile.Compile.setDomSetInnerHtmlHandler None
    Js.Compile.Compile.setDomQuerySelectorHandler None
    Js.Compile.Compile.setDomMatchesHandler None
    Js.Compile.Compile.setDomQuerySelectorAllNthHandler None

/// Execute inline page scripts through JS JIT, bridging DOM writes via
/// SharedMemory (async mutations) + host-side id lookup (sync query).
let private applyInlineScripts (mutableRoot: Browser.MutableDom.DomNode) (scripts: string list) : PageJsBridge option =
    if scripts.IsEmpty then None
    else
        let region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
        let handles = Browser.NativeBridge.HandleTable()
        handles.AllocateTree mutableRoot
        let rec maxNodeId (node: Browser.MutableDom.DomNode) =
            node.children |> List.fold (fun acc child -> max acc (maxNodeId child)) node.id
        let maxExistingId = maxNodeId mutableRoot
        if handles.Factory.nextId <= maxExistingId then
            handles.Factory.nextId <- maxExistingId + 1

        let writeString (value: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(value)
            let payload = Array.zeroCreate<byte> (2 + bytes.Length)
            let mutable len = uint16 bytes.Length
            System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 0, 2), &len)
            Array.Copy(bytes, 0, payload, 2, bytes.Length)
            payload

        let sendMutationMessageRaw (msgType: uint16) (payload: byte[]) =
            let msg = Array.zeroCreate<byte> (Browser.SharedMemory.MSG_HEADER_SIZE + payload.Length)
            let mutable mutableMsgType = msgType
            let mutable zero = 0us
            let mutable plen = uint32 payload.Length
            System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 0, 2), &mutableMsgType)
            System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 2, 2), &zero)
            System.Runtime.InteropServices.MemoryMarshal.Write(Span(msg, 4, 4), &plen)
            Array.Copy(payload, 0, msg, Browser.SharedMemory.MSG_HEADER_SIZE, payload.Length)
            let wrote =
                Browser.SharedMemory.ringWrite
                    region region.JsToBrowserHeaderOffset region.JsToBrowserDataOffset msg
            if wrote then
                Browser.NativeBridge.processMessages region handles |> ignore
            wrote

        let sendBlobMutationMessage (innerMsgType: uint16) (inlinePayload: byte[]) (blobPayload: byte[]) =
            match Browser.SharedMemory.writeBlobFromJs region blobPayload with
            | Some blobOffset ->
                let payload = Array.zeroCreate<byte> (16 + inlinePayload.Length)
                let mutable msgTypeField = innerMsgType
                let mutable zero = 0us
                let mutable inlineLen = uint32 inlinePayload.Length
                let mutable blobOffsetField = uint32 blobOffset
                let mutable blobLen = uint32 blobPayload.Length
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 0, 2), &msgTypeField)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 2, 2), &zero)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 4, 4), &inlineLen)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 8, 4), &blobOffsetField)
                System.Runtime.InteropServices.MemoryMarshal.Write(Span(payload, 12, 4), &blobLen)
                Array.Copy(inlinePayload, 0, payload, 16, inlinePayload.Length)
                sendMutationMessageRaw Browser.NativeBridge.MsgType.BlobRef payload
            | None -> false

        let sendMutationMessage (msgType: uint16) (payload: byte[]) =
            sendMutationMessageRaw msgType payload

        let tryFindBodyNode (root: Browser.MutableDom.DomNode) =
            let rec walk (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("body", StringComparison.OrdinalIgnoreCase) -> Some n
                | _ -> n.children |> List.tryPick walk
            walk root

        let getHandleById (idValue: string) : int =
            match Browser.MutableDom.getElementById mutableRoot idValue with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let getBodyHandle () : int =
            match tryFindBodyNode mutableRoot with
            | Some node -> handles.GetOrAllocate(node)
            | None -> handles.GetOrAllocate(mutableRoot)

        let createElementHandle (tagName: string) : int =
            let node = Browser.MutableDom.createElement handles.Factory tagName []
            handles.Allocate(node)

        let createTextNodeHandle (text: string) : int =
            let node = Browser.MutableDom.createText handles.Factory text
            handles.Allocate(node)

        let createCommentHandle (text: string) : int =
            let node = Browser.MutableDom.createComment handles.Factory text
            handles.Allocate(node)

        let createDocumentFragmentHandle () : int =
            let node = Browser.MutableDom.createElement handles.Factory "#fragment" []
            handles.Allocate(node)

        let appendChildByHandle (parentHandle: int) (childHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 8
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
            sendMutationMessage Browser.NativeBridge.MsgType.AppendChild payload

        let removeChildByHandle (parentHandle: int) (childHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 8
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(childHandle).CopyTo(payload, 4)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveChild payload

        let insertBeforeByHandle (parentHandle: int) (newChildHandle: int) (refChildHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 12
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
            System.BitConverter.GetBytes(refChildHandle).CopyTo(payload, 8)
            sendMutationMessage Browser.NativeBridge.MsgType.InsertBefore payload

        let replaceChildByHandle (parentHandle: int) (newChildHandle: int) (oldChildHandle: int) : bool =
            let payload = Array.zeroCreate<byte> 12
            System.BitConverter.GetBytes(parentHandle).CopyTo(payload, 0)
            System.BitConverter.GetBytes(newChildHandle).CopyTo(payload, 4)
            System.BitConverter.GetBytes(oldChildHandle).CopyTo(payload, 8)
            sendMutationMessage Browser.NativeBridge.MsgType.ReplaceChild payload

        let containsByHandle (parentHandle: int) (childHandle: int) : bool =
            match handles.TryGetNode(parentHandle), handles.TryGetNode(childHandle) with
            | Some parent, Some child ->
                parent.id = child.id || Browser.MutableDom.contains parent child
            | _ -> false

        let nextSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDom.getNextSibling node with
                | Some sib -> handles.GetOrAllocate(sib)
                | None -> 0
            | None -> 0

        let previousSiblingHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match Browser.MutableDom.getPreviousSibling node with
                | Some sib -> handles.GetOrAllocate(sib)
                | None -> 0
            | None -> 0

        let parentNodeHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.parent with
                | Some parent -> handles.GetOrAllocate(parent)
                | None -> 0
            | None -> 0

        let firstChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.children with
                | first :: _ -> handles.GetOrAllocate(first)
                | [] -> 0
            | None -> 0

        let lastChildHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match List.tryLast node.children with
                | Some last -> handles.GetOrAllocate(last)
                | None -> 0
            | None -> 0

        let isElementHandle (handle: int) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode _ -> true
                | _ -> false
            | None -> false

        let nodeTypeHandle (handle: int) : int =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode _ -> 1
                | Browser.MutableDom.TextNode _ -> 3
                | Browser.MutableDom.CommentNode _ -> 8
            | None -> 0

        let tagNameHandle (handle: int) : string option =
            match handles.TryGetNode(handle) with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _) -> Some (tag.ToUpperInvariant())
                | _ -> None
            | None -> None

        let setAttributeByHandle (handle: int) (attrName: string) (attrValue: string) : bool =
            let namePayload = writeString attrName
            let valuePayload = writeString attrValue
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length + valuePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            Array.Copy(valuePayload, 0, payload, 4 + namePayload.Length, valuePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.SetAttribute payload

        let getAttributeByHandle (handle: int) (attrName: string) : string option =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getAttribute node attrName
            | None -> None

        let hasAttributeByHandle (handle: int) (attrName: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getAttribute node attrName |> Option.isSome
            | None -> false

        let removeAttributeByHandle (handle: int) (attrName: string) : bool =
            let namePayload = writeString attrName
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveAttribute payload

        let addClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.AddClass payload

        let hasClassByHandle (handle: int) (className: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.hasClass node className
            | None -> false

        let removeClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.RemoveClass payload

        let toggleClassByHandle (handle: int) (className: string) : bool =
            let classPayload = writeString className
            let payload = Array.zeroCreate<byte> (4 + classPayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(classPayload, 0, payload, 4, classPayload.Length)
            if sendMutationMessage Browser.NativeBridge.MsgType.ToggleClass payload then
                match handles.TryGetNode(handle) with
                | Some node -> Browser.MutableDom.hasClass node className
                | None -> false
            else false

        let setClassNameByHandle (handle: int) (className: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node ->
                Browser.MutableDom.setAttribute node "class" className
                true
            | None -> false

        let getClassNameByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> defaultArg (Browser.MutableDom.getAttribute node "class") ""
            | None -> ""

        let getTextContentByHandle (handle: int) : string =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.MutableDom.getTextContent node
            | None -> ""

        let setStyleByHandle (handle: int) (styleName: string) (styleValue: string) : bool =
            let namePayload = writeString styleName
            let valuePayload = writeString styleValue
            let payload = Array.zeroCreate<byte> (4 + namePayload.Length + valuePayload.Length)
            System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
            Array.Copy(namePayload, 0, payload, 4, namePayload.Length)
            Array.Copy(valuePayload, 0, payload, 4 + namePayload.Length, valuePayload.Length)
            sendMutationMessage Browser.NativeBridge.MsgType.SetStyle payload

        let setTextContentByHandle (handle: int) (text: string) : bool =
            let textPayload = writeString text
            if textPayload.Length > 4096 then
                let inlinePayload = Array.zeroCreate<byte> 4
                System.BitConverter.GetBytes(handle).CopyTo(inlinePayload, 0)
                sendBlobMutationMessage Browser.NativeBridge.MsgType.SetTextContent inlinePayload textPayload
            else
                let payload = Array.zeroCreate<byte> (4 + textPayload.Length)
                System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
                Array.Copy(textPayload, 0, payload, 4, textPayload.Length)
                sendMutationMessage Browser.NativeBridge.MsgType.SetTextContent payload

        let setInnerHtmlByHandle (handle: int) (html: string) : bool =
            let htmlPayload = writeString html
            if htmlPayload.Length > 4096 then
                let inlinePayload = Array.zeroCreate<byte> 4
                System.BitConverter.GetBytes(handle).CopyTo(inlinePayload, 0)
                sendBlobMutationMessage Browser.NativeBridge.MsgType.SetInnerHTML inlinePayload htmlPayload
            else
                let payload = Array.zeroCreate<byte> (4 + htmlPayload.Length)
                System.BitConverter.GetBytes(handle).CopyTo(payload, 0)
                Array.Copy(htmlPayload, 0, payload, 4, htmlPayload.Length)
                sendMutationMessage Browser.NativeBridge.MsgType.SetInnerHTML payload

        let querySelectorHandle (selector: string) : int =
            match Browser.Query.querySelector mutableRoot selector with
            | Some node -> handles.GetOrAllocate(node)
            | None -> 0

        let querySelectorAllNthHandle (rootHandle: int) (selector: string) (index: int) : int =
            let rootNodeOpt =
                if rootHandle <= 0 then Some mutableRoot
                else handles.TryGetNode(rootHandle)
            match rootNodeOpt with
            | Some rootNode ->
                let results = Browser.Query.querySelectorAll rootNode selector
                if index >= 0 && index < results.Length then
                    handles.GetOrAllocate(results.[index])
                else 0
            | None -> 0

        let matchesHandle (handle: int) (selector: string) : bool =
            match handles.TryGetNode(handle) with
            | Some node -> Browser.Query.matches node selector
            | None -> false

        let setAttrByIdViaBridge (idValue: string) (attrName: string) (attrValue: string) : bool =
            let handle = getHandleById idValue
            if handle <= 0 then false
            else setAttributeByHandle handle attrName attrValue

        Js.Compile.Compile.setDomSetAttrByIdHandler (Some setAttrByIdViaBridge)
        Js.Compile.Compile.setDomGetElementByIdHandler (Some getHandleById)
        Js.Compile.Compile.setDomGetBodyHandler (Some getBodyHandle)
        Js.Compile.Compile.setDomCreateElementHandler (Some createElementHandle)
        Js.Compile.Compile.setDomCreateTextNodeHandler (Some createTextNodeHandle)
        Js.Compile.Compile.setDomCreateCommentHandler (Some createCommentHandle)
        Js.Compile.Compile.setDomCreateDocumentFragmentHandler (Some createDocumentFragmentHandle)
        Js.Compile.Compile.setDomAppendChildHandler (Some appendChildByHandle)
        Js.Compile.Compile.setDomRemoveChildHandler (Some removeChildByHandle)
        Js.Compile.Compile.setDomInsertBeforeHandler (Some insertBeforeByHandle)
        Js.Compile.Compile.setDomReplaceChildHandler (Some replaceChildByHandle)
        Js.Compile.Compile.setDomContainsHandler (Some containsByHandle)
        Js.Compile.Compile.setDomGetNextSiblingHandler (Some nextSiblingHandle)
        Js.Compile.Compile.setDomGetPreviousSiblingHandler (Some previousSiblingHandle)
        Js.Compile.Compile.setDomGetParentNodeHandler (Some parentNodeHandle)
        Js.Compile.Compile.setDomGetFirstChildHandler (Some firstChildHandle)
        Js.Compile.Compile.setDomGetLastChildHandler (Some lastChildHandle)
        Js.Compile.Compile.setDomIsElementHandler (Some isElementHandle)
        Js.Compile.Compile.setDomGetNodeTypeHandler (Some nodeTypeHandle)
        Js.Compile.Compile.setDomGetTagNameHandler (Some tagNameHandle)
        Js.Compile.Compile.setDomSetAttributeHandler (Some setAttributeByHandle)
        Js.Compile.Compile.setDomGetAttributeHandler (Some getAttributeByHandle)
        Js.Compile.Compile.setDomHasAttributeHandler (Some hasAttributeByHandle)
        Js.Compile.Compile.setDomRemoveAttributeHandler (Some removeAttributeByHandle)
        Js.Compile.Compile.setDomAddClassHandler (Some addClassByHandle)
        Js.Compile.Compile.setDomHasClassHandler (Some hasClassByHandle)
        Js.Compile.Compile.setDomRemoveClassHandler (Some removeClassByHandle)
        Js.Compile.Compile.setDomToggleClassHandler (Some toggleClassByHandle)
        Js.Compile.Compile.setDomSetClassNameHandler (Some setClassNameByHandle)
        Js.Compile.Compile.setDomGetClassNameHandler (Some getClassNameByHandle)
        Js.Compile.Compile.setDomGetTextContentHandler (Some getTextContentByHandle)
        Js.Compile.Compile.setDomSetStyleHandler (Some setStyleByHandle)
        Js.Compile.Compile.setDomSetTextContentHandler (Some setTextContentByHandle)
        Js.Compile.Compile.setDomSetInnerHtmlHandler (Some setInnerHtmlByHandle)
        Js.Compile.Compile.setDomQuerySelectorHandler (Some querySelectorHandle)
        Js.Compile.Compile.setDomMatchesHandler (Some matchesHandle)
        Js.Compile.Compile.setDomQuerySelectorAllNthHandler (Some querySelectorAllNthHandle)
        try
            let bridgePrelude = $"""
var __bridgeEventTargetProto = {{}};
var __bridgeEventProto = {{
  preventDefault: function() {{
    if (this.cancelable && !this.__inPassive) this.defaultPrevented = true;
  }},
  stopPropagation: function() {{
    this.__stopped = true;
  }},
  stopImmediatePropagation: function() {{
    this.__stopped = true;
    this.__stopImmediate = true;
  }},
  composedPath: function() {{
    if (!this.target) return [];
    var out = [];
    var n = this.target;
    while (n) {{
      bridgeArrayPush(out, n);
      n = bridgeEventParent(n);
    }}
    return out;
  }}
}};
Object.defineProperty(__bridgeEventProto, "cancelBubble", {{
  get: function() {{ return !!this.__stopped; }},
  set: function(v) {{ if (v) this.stopPropagation(); }}
}});
Object.defineProperty(__bridgeEventProto, "returnValue", {{
  get: function() {{ return !this.defaultPrevented; }},
  set: function(v) {{ if (!v) this.preventDefault(); }}
}});
function Event(type, options) {{
  this.type = type || "";
  this.bubbles = !!(options && options.bubbles);
  this.cancelable = !!(options && options.cancelable);
  this.defaultPrevented = false;
  this.target = null;
  this.currentTarget = null;
  this.eventPhase = 0;
  this.__stopped = false;
  this.__stopImmediate = false;
  this.__inPassive = false;
  this.__path = null;
  // Some runtime paths do not reliably attach constructor prototypes;
  // install methods directly on each event instance for robustness.
  this.preventDefault = __bridgeEventProto.preventDefault;
  this.stopPropagation = __bridgeEventProto.stopPropagation;
  this.stopImmediatePropagation = __bridgeEventProto.stopImmediatePropagation;
  this.composedPath = __bridgeEventProto.composedPath;
  try {{
    Object.defineProperty(this, "cancelBubble", {{
      get: function() {{ return !!this.__stopped; }},
      set: function(v) {{ if (v) this.stopPropagation(); }}
    }});
    Object.defineProperty(this, "returnValue", {{
      get: function() {{ return !this.defaultPrevented; }},
      set: function(v) {{ if (!v) this.preventDefault(); }}
    }});
  }} catch (_eventPropErr) {{}}
}}
Event.prototype = __bridgeEventProto;
Event.NONE = 0;
Event.CAPTURING_PHASE = 1;
Event.AT_TARGET = 2;
Event.BUBBLING_PHASE = 3;
function CustomEvent(type, options) {{
  Event.call(this, type, options);
  this.detail = (options && options.detail !== undefined) ? options.detail : null;
}}
CustomEvent.prototype = {{}};
CustomEvent.prototype.__proto__ = __bridgeEventProto;
function KeyboardEvent(type, options) {{
  Event.call(this, type, options);
  this.key = (options && options.key !== undefined) ? ("" + options.key) : "";
  this.code = (options && options.code !== undefined) ? ("" + options.code) : "";
  this.ctrlKey = !!(options && options.ctrlKey);
  this.shiftKey = !!(options && options.shiftKey);
  this.altKey = !!(options && options.altKey);
  this.metaKey = !!(options && options.metaKey);
  this.repeat = !!(options && options.repeat);
}}
KeyboardEvent.prototype = {{}};
KeyboardEvent.prototype.__proto__ = __bridgeEventProto;
function evNormalizeListenerOptions(opts) {{
  var capture = false;
  var once = false;
  var passive = false;
  if (opts === true || opts === false) {{
    capture = !!opts;
  }} else if (opts) {{
    capture = !!opts.capture;
    once = !!opts.once;
    passive = !!opts.passive;
  }}
  return {{ capture: capture, once: once, passive: passive }};
}}
function bridgeArrayPush(arr, value) {{
  arr[arr.length] = value;
}}
var __bridgeEventTargetId = 1;
var __bridgeEventCallbackId = 1;
var __bridgeHasEventListeners = false;
function evCallbackId(listener) {{
  if (!listener.__bridgeEventCallbackId) {{
    listener.__bridgeEventCallbackId = __bridgeEventCallbackId;
    __bridgeEventCallbackId = __bridgeEventCallbackId + 1;
  }}
  return listener.__bridgeEventCallbackId;
}}
function evCallbackLookup(target, callbackId) {{
  var callbacks = target.__listenerCallbacks;
  if (!callbacks) return null;
  return callbacks["" + callbackId] || null;
}}
function evListenerList(target, create) {{
  var list = target.__listenerMeta;
  if (!list && create) {{
    list = [];
    target.__listenerMeta = list;
  }}
  return list || null;
}}
function evListenerCallbacks(target, create) {{
  var callbacks = target.__listenerCallbacks;
  if (!callbacks && create) {{
    callbacks = {{}};
    target.__listenerCallbacks = callbacks;
  }}
  return callbacks || null;
}}
function evListenerEqualsAt(list, index, type, callbackId, capture) {{
  return !!list &&
         list[index] === type &&
         list[index + 1] === callbackId &&
         !!list[index + 2] === !!capture;
}}
function evInvokeListener(currentTarget, listener, ev) {{
  if (!listener) return;
  if (typeof listener === "function") {{
    currentTarget.__bridgeInvokeListener = listener;
    currentTarget.__bridgeInvokeListener(ev);
    currentTarget.__bridgeInvokeListener = null;
    return;
  }}
  if (listener.handleEvent) listener.handleEvent(ev);
}}
function evListenerPresent(list, type, callbackId, capture) {{
  if (!list) return false;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, callbackId, capture)) return true;
    i = i + 5;
  }}
  return false;
}}
function evRemoveListenerRecord(target, type, callbackId, capture) {{
  var list = evListenerList(target, false);
  if (!list) return;
  var i = 0;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, type, callbackId, capture)) {{
      list[i] = null;
      list[i + 1] = 0;
      list[i + 2] = false;
      list[i + 3] = false;
      list[i + 4] = false;
      return;
    }}
    i = i + 5;
  }}
}}
function evDispatchListenersForTarget(currentTarget, ev, capturePhase) {{
  var list = evListenerList(currentTarget, false);
  if (!list) {{
    if (!capturePhase) {{
      if (typeof currentTarget["on" + ev.type] === "function" && !ev.__stopImmediate) currentTarget["on" + ev.type](ev);
    }}
    return;
  }}
  var snapshot = [];
  var i = 0;
  while (i + 4 < list.length) {{
    if (list[i] === ev.type && !!list[i + 2] === !!capturePhase) {{
      bridgeArrayPush(snapshot, list[i]);
      bridgeArrayPush(snapshot, list[i + 1]);
      bridgeArrayPush(snapshot, list[i + 2]);
      bridgeArrayPush(snapshot, list[i + 3]);
      bridgeArrayPush(snapshot, list[i + 4]);
    }}
    i = i + 5;
  }}
  i = 0;
  while (i + 4 < snapshot.length) {{
    if (ev.__stopImmediate) return;
    var snapType = snapshot[i];
    var snapCallbackId = snapshot[i + 1];
    var snapCapture = !!snapshot[i + 2];
    var snapOnce = !!snapshot[i + 3];
    var snapPassive = !!snapshot[i + 4];
    if (evListenerPresent(list, snapType, snapCallbackId, snapCapture)) {{
      var snapListener = evCallbackLookup(currentTarget, snapCallbackId);
      if (!snapListener) {{
        i = i + 5;
        continue;
      }}
      ev.__inPassive = snapPassive;
      if (snapOnce) evRemoveListenerRecord(currentTarget, snapType, snapCallbackId, snapCapture);
      evInvokeListener(currentTarget, snapListener, ev);
      ev.__inPassive = false;
    }}
    i = i + 5;
  }}
  if (!capturePhase) {{
    if (typeof currentTarget["on" + ev.type] === "function" && !ev.__stopImmediate) currentTarget["on" + ev.type](ev);
  }}
}}
function evDispatchCapture(node, target, ev) {{
  if (!node) return;
  var parent = bridgeEventParent(node);
  if (parent) evDispatchCapture(parent, target, ev);
  if (node !== target && !ev.__stopped) {{
    ev.eventPhase = Event.CAPTURING_PHASE;
    ev.currentTarget = node;
    ev.__stopImmediate = false;
    evDispatchListenersForTarget(node, ev, true);
  }}
}}
function bridgeAddEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  __bridgeHasEventListeners = true;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, true);
  var callbacks = evListenerCallbacks(target, true);
  var callbackId = evCallbackId(listener);
  callbacks["" + callbackId] = listener;
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, callbackId, opts.capture)) return;
    i = i + 5;
  }}
  bridgeArrayPush(list, normalizedType);
  bridgeArrayPush(list, callbackId);
  bridgeArrayPush(list, !!opts.capture);
  bridgeArrayPush(list, !!opts.once);
  bridgeArrayPush(list, !!opts.passive);
}}
function bridgeRemoveEventListener(target, type, listener, options) {{
  if (!type || !listener) return;
  var opts = evNormalizeListenerOptions(options);
  var list = evListenerList(target, false);
  if (!list) return;
  var callbackId = listener.__bridgeEventCallbackId || 0;
  if (!callbackId) return;
  var i = 0;
  var normalizedType = "" + type;
  while (i + 4 < list.length) {{
    if (evListenerEqualsAt(list, i, normalizedType, callbackId, opts.capture)) {{
      list[i] = null;
      list[i + 1] = 0;
      list[i + 2] = false;
      list[i + 3] = false;
      list[i + 4] = false;
      return;
    }}
    i = i + 5;
  }}
}}
__bridgeEventTargetProto.addEventListener = function(type, listener) {{
  return bridgeAddEventListener(this, type, listener, arguments.length > 2 ? arguments[2] : null);
}};
__bridgeEventTargetProto.removeEventListener = function(type, listener) {{
  return bridgeRemoveEventListener(this, type, listener, arguments.length > 2 ? arguments[2] : null);
}};
function bridgeDispatchEvent(target, ev) {{
  if (!ev || !ev.type) return true;
  ev.target = target;
  ev.currentTarget = null;
  ev.defaultPrevented = false;
  ev.__stopped = false;
  ev.__stopImmediate = false;
  ev.__inPassive = false;
  ev.__path = null;
  evDispatchCapture(target, target, ev);

  if (!ev.__stopped) {{
    ev.eventPhase = Event.AT_TARGET;
    ev.currentTarget = target;
    ev.__stopImmediate = false;
    evDispatchListenersForTarget(target, ev, true);
    if (!ev.__stopImmediate) {{
      ev.__stopImmediate = false;
      evDispatchListenersForTarget(target, ev, false);
    }}
  }}

  if (ev.bubbles && !ev.__stopped) {{
    var bubbleTarget = bridgeEventParent(target);
    while (bubbleTarget) {{
      if (ev.__stopped) break;
      ev.eventPhase = Event.BUBBLING_PHASE;
      ev.currentTarget = bubbleTarget;
      ev.__stopImmediate = false;
      evDispatchListenersForTarget(bubbleTarget, ev, false);
      bubbleTarget = bridgeEventParent(bubbleTarget);
    }}
  }}

  ev.eventPhase = Event.NONE;
  ev.currentTarget = null;
  return !ev.defaultPrevented;
}}
function bridgeBindDispatchEvent(target) {{
  return function(ev) {{
    return bridgeDispatchEvent(target, ev);
  }};
}}
function bridgeBindAddEventListener(target) {{
  return function(type, listener, options) {{
    return bridgeAddEventListener(target, type, listener, options);
  }};
}}
function bridgeBindRemoveEventListener(target) {{
  return function(type, listener, options) {{
    return bridgeRemoveEventListener(target, type, listener, options);
  }};
}}
__bridgeEventTargetProto.dispatchEvent = function(ev) {{
  return bridgeDispatchEvent(this, ev);
}};

var __bridgeNodeProto = {{
  appendChild: function(child) {{
    if (!child || !child.__h) return child;
    $bridge_appendChild(this.__h, child.__h);
    return child;
  }},
  removeChild: function(child) {{
    if (!child || !child.__h) return child;
    $bridge_removeChild(this.__h, child.__h);
    return child;
  }},
  insertBefore: function(newChild, refChild) {{
    if (!newChild || !newChild.__h || !refChild || !refChild.__h) return newChild;
    $bridge_insertBefore(this.__h, newChild.__h, refChild.__h);
    return newChild;
  }},
  replaceChild: function(newChild, oldChild) {{
    if (!newChild || !newChild.__h || !oldChild || !oldChild.__h) return oldChild;
    $bridge_replaceChild(this.__h, newChild.__h, oldChild.__h);
    return oldChild;
  }},
  contains: function(other) {{
    if (!other || !other.__h) return false;
    return $bridge_contains(this.__h, other.__h);
  }},
  getNextSibling: function() {{
    return bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto);
  }},
  getPreviousSibling: function() {{
    return this.previousSibling;
  }},
  getParentNode: function() {{
    return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto);
  }},
  getNodeType: function() {{
    return $bridge_getNodeType(this.__h);
  }},
  getFirstChild: function() {{
    return bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
  }},
  getLastChild: function() {{
    return bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto);
  }},
  getChildNodes: function() {{
    var arr = [];
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      bridgeArrayPush(arr, n);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return arr;
  }},
  hasChildNodes: function() {{
    return this.getFirstChild() !== null;
  }},
  remove: function() {{
    var p = bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto);
    if (p) p.removeChild(this);
  }},
  append: function() {{
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) this.appendChild(n);
      i = i + 1;
    }}
  }},
  prepend: function() {{
    var first = this.getFirstChild();
    var i = arguments.length - 1;
    while (i >= 0) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (first) this.insertBefore(n, first);
        else this.appendChild(n);
      }}
      i = i - 1;
    }}
  }},
  before: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) p.insertBefore(n, this);
      i = i + 1;
    }}
  }},
  after: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var ref = this.getNextSibling();
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (ref) p.insertBefore(n, ref);
        else p.appendChild(n);
      }}
      i = i + 1;
    }}
  }},
  replaceWith: function() {{
    var p = this.getParentNode();
    if (!p) return;
    var ref = this.getNextSibling();
    p.removeChild(this);
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) {{
        if (ref) p.insertBefore(n, ref);
        else p.appendChild(n);
      }}
      i = i + 1;
    }}
  }},
  replaceChildren: function() {{
    var c = this.getFirstChild();
    while (c) {{
      var next = c.getNextSibling();
      this.removeChild(c);
      c = next;
    }}
    var i = 0;
    while (i < arguments.length) {{
      var n = bridgeNodeFromArg(arguments[i]);
      if (n && n.__h) this.appendChild(n);
      i = i + 1;
    }}
  }},
  getTextContent: function() {{
    return $bridge_getTextContent(this.__h);
  }},
  setTextContent: function(value) {{
    return $bridge_setTextContent(this.__h, value);
  }},
  setInnerHTML: function(value) {{
    return $bridge_setInnerHTML(this.__h, value);
  }}
}};
__bridgeNodeProto.__proto__ = __bridgeEventTargetProto;
Object.defineProperty(__bridgeNodeProto, "__proto__", {{
  get: function() {{ return this.__bridgeProto || null; }},
  set: function(v) {{
    this.__bridgeProto = v;
  }}
}});
Object.defineProperty(__bridgeNodeProto, "textContent", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value); }}
}});
Object.defineProperty(__bridgeNodeProto, "innerHTML", {{
  get: function() {{ return ""; }},
  set: function(value) {{ $bridge_setInnerHTML(this.__h, value); }}
}});
Object.defineProperty(__bridgeNodeProto, "nextSibling", {{
  get: function() {{ return bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "previousSibling", {{
  get: function() {{ return bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "parentNode", {{
  get: function() {{ return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "parentElement", {{
  get: function() {{ return bridgeWrapNode($bridge_parentNode(this.__h), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "firstChild", {{
  get: function() {{ return bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "lastChild", {{
  get: function() {{ return bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto); }}
}});
Object.defineProperty(__bridgeNodeProto, "childNodes", {{
  get: function() {{ return this.getChildNodes(); }}
}});
Object.defineProperty(__bridgeNodeProto, "nodeType", {{
  get: function() {{ return this.getNodeType(); }}
}});

var __bridgeElementProto = {{
  setAttribute: function(name, value) {{
    return $bridge_setAttribute(this.__h, name, value);
  }},
  getAttribute: function(name) {{
    return $bridge_getAttribute(this.__h, name);
  }},
  hasAttribute: function(name) {{
    return $bridge_hasAttribute(this.__h, name);
  }},
  setClassName: function(value) {{
    return $bridge_setClassName(this.__h, value);
  }},
  getClassName: function() {{
    return $bridge_getClassName(this.__h);
  }},
  removeAttribute: function(name) {{
    return $bridge_removeAttribute(this.__h, name);
  }},
  addClass: function(name) {{
    return $bridge_addClass(this.__h, name);
  }},
  hasClass: function(name) {{
    return $bridge_hasClass(this.__h, name);
  }},
  removeClass: function(name) {{
    return $bridge_removeClass(this.__h, name);
  }},
  toggleClass: function(name) {{
    return $bridge_toggleClass(this.__h, name);
  }},
  setStyle: function(name, value) {{
    return $bridge_setStyle(this.__h, name, value);
  }},
  toggleAttribute: function(name, force) {{
    if (force === true) {{
      this.setAttribute(name, "");
      return true;
    }}
    if (force === false) {{
      this.removeAttribute(name);
      return false;
    }}
    if (this.hasAttribute(name)) {{
      this.removeAttribute(name);
      return false;
    }}
    this.setAttribute(name, "");
    return true;
  }},
  getData: function(name) {{
    return this.getAttribute("data-" + name);
  }},
  setData: function(name, value) {{
    this.setAttribute("data-" + name, value);
  }},
  removeData: function(name) {{
    this.removeAttribute("data-" + name);
  }},
  getTagName: function() {{
    var v = $bridge_getTagName(this.__h);
    return v === null ? "" : v;
  }},
  getChildren: function() {{
    var arr = [];
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) bridgeArrayPush(arr, bridgeWrapNode(n.__h, __bridgeElementProto));
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return arr;
  }},
  getFirstElementChild: function() {{
    var n = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getLastElementChild: function() {{
    var n = bridgeWrapNode($bridge_lastChild(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_previousSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getNextElementSibling: function() {{
    var n = bridgeWrapNode($bridge_nextSibling(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_nextSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  getPreviousElementSibling: function() {{
    var n = bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto);
    while (n) {{
      if ($bridge_isElement(n.__h)) return bridgeWrapNode(n.__h, __bridgeElementProto);
      n = bridgeWrapNode($bridge_previousSibling(n.__h), __bridgeNodeProto);
    }}
    return null;
  }},
  matches: function(selector) {{
    return $bridge_matches(this.__h, selector);
  }},
  closest: function(selector) {{
    var n = this;
    while (n) {{
      if ($bridge_isElement(n.__h) && $bridge_matches(n.__h, selector)) return n;
      n = n.parentElement;
    }}
    return null;
  }},
  querySelectorAll: function(selector) {{
    return bridgeCollectMatches(this, selector, false);
  }},
  querySelector: function(selector) {{
    var arr = bridgeCollectMatches(this, selector, false);
    return arr.length > 0 ? arr[0] : null;
  }},
  getElementsByClassName: function(className) {{
    return bridgeCollectMatches(this, "." + className, false);
  }},
  getElementsByTagName: function(tagName) {{
    return bridgeCollectMatches(this, tagName, false);
  }},
  insertAdjacentElement: function(position, element) {{
    var pos = (position || "").toLowerCase();
    var el = bridgeNodeFromArg(element);
    if (!el || !el.__h) return null;
    if (pos === "beforebegin") this.before(el);
    else if (pos === "afterbegin") this.prepend(el);
    else if (pos === "beforeend") this.append(el);
    else if (pos === "afterend") this.after(el);
    else return null;
    return el;
  }},
  insertAdjacentText: function(position, text) {{
    var pos = (position || "").toLowerCase();
    var t = bridgeNodeFromArg(text);
    if (!t || !t.__h) return;
    if (pos === "beforebegin") this.before(t);
    else if (pos === "afterbegin") this.prepend(t);
    else if (pos === "beforeend") this.append(t);
    else if (pos === "afterend") this.after(t);
  }},
  insertAdjacentHTML: function(position, html) {{
    // Minimal bridge path: treat HTML payload as text content for now.
    this.insertAdjacentText(position, html);
  }}
}};
__bridgeElementProto.__proto__ = __bridgeNodeProto;
Object.defineProperty(__bridgeElementProto, "id", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "id");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "id", value); }}
}});
Object.defineProperty(__bridgeElementProto, "className", {{
  get: function() {{ return $bridge_getClassName(this.__h); }},
  set: function(value) {{ $bridge_setClassName(this.__h, value); }}
}});
Object.defineProperty(__bridgeElementProto, "classList", {{
  get: function() {{
    var self = this;
    return {{
      add: function(name) {{ return self.addClass(name); }},
      remove: function(name) {{ return self.removeClass(name); }},
      toggle: function(name) {{ return self.toggleClass(name); }},
      contains: function(name) {{ return self.hasClass(name); }},
      toString: function() {{ return self.getClassName(); }}
    }};
  }}
}});
Object.defineProperty(__bridgeElementProto, "tagName", {{
  get: function() {{ return this.getTagName(); }}
}});
Object.defineProperty(__bridgeElementProto, "nodeName", {{
  get: function() {{ return this.getTagName(); }}
}});
Object.defineProperty(__bridgeElementProto, "children", {{
  get: function() {{ return this.getChildren(); }}
}});
Object.defineProperty(__bridgeElementProto, "firstElementChild", {{
  get: function() {{ return this.getFirstElementChild(); }}
}});
Object.defineProperty(__bridgeElementProto, "lastElementChild", {{
  get: function() {{ return this.getLastElementChild(); }}
}});
Object.defineProperty(__bridgeElementProto, "nextElementSibling", {{
  get: function() {{ return this.getNextElementSibling(); }}
}});
Object.defineProperty(__bridgeElementProto, "previousElementSibling", {{
  get: function() {{ return this.getPreviousElementSibling(); }}
}});
Object.defineProperty(__bridgeElementProto, "dataset", {{
  get: function() {{
    var self = this;
    return {{
      get: function(name) {{ return self.getData(name); }},
      set: function(name, value) {{ self.setData(name, value); }},
      remove: function(name) {{ self.removeData(name); }}
    }};
  }}
}});

var __bridgeHTMLElementProto = {{}};
__bridgeHTMLElementProto.__proto__ = __bridgeElementProto;
var __bridgeHTMLDivElementProto = {{}};
__bridgeHTMLDivElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLSpanElementProto = {{}};
__bridgeHTMLSpanElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLAnchorElementProto = {{}};
__bridgeHTMLAnchorElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLBodyElementProto = {{}};
__bridgeHTMLBodyElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLInputElementProto = {{}};
__bridgeHTMLInputElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLCanvasElementProto = {{}};
__bridgeHTMLCanvasElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLImageElementProto = {{}};
__bridgeHTMLImageElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLButtonElementProto = {{}};
__bridgeHTMLButtonElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLFormElementProto = {{}};
__bridgeHTMLFormElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeDocumentFragmentProto = {{}};
__bridgeDocumentFragmentProto.__proto__ = __bridgeNodeProto;
var __bridgeTextProto = {{}};
__bridgeTextProto.__proto__ = __bridgeNodeProto;
var __bridgeCommentProto = {{}};
__bridgeCommentProto.__proto__ = __bridgeNodeProto;

function bridgeProtoForTag(tag) {{
  var t = (tag || "").toLowerCase();
  if (t === "div") return __bridgeHTMLDivElementProto;
  if (t === "span") return __bridgeHTMLSpanElementProto;
  if (t === "a") return __bridgeHTMLAnchorElementProto;
  if (t === "body") return __bridgeHTMLBodyElementProto;
  if (t === "input") return __bridgeHTMLInputElementProto;
  if (t === "canvas") return __bridgeHTMLCanvasElementProto;
  if (t === "img") return __bridgeHTMLImageElementProto;
  if (t === "button") return __bridgeHTMLButtonElementProto;
  if (t === "form") return __bridgeHTMLFormElementProto;
  return __bridgeHTMLElementProto;
}}

function bridgeNodeFromArg(arg) {{
  if (arg === null || arg === undefined) return null;
  if (arg.__h) return arg;
  if (typeof arg === "string") return bridgeWrapNode($bridge_createTextNode(arg), __bridgeTextProto);
  return bridgeWrapNode($bridge_createTextNode("" + arg), __bridgeTextProto);
}}

function bridgeCollectMatches(rootNode, selector, includeRoot) {{
  var arr = [];
  if (!rootNode || !rootNode.__h) return arr;
  var stack = [rootNode];
  var rootHandle = rootNode.__h;
  while (stack.length) {{
    var node = stack.pop();
    if (!node || !node.__h) continue;
    var isRoot = (node.__h === rootHandle);
    if ((includeRoot || !isRoot) && $bridge_isElement(node.__h) && $bridge_matches(node.__h, selector)) {{
      bridgeArrayPush(arr, bridgeWrapNode(node.__h, __bridgeElementProto));
    }}
    var child = bridgeWrapNode($bridge_firstChild(node.__h), __bridgeNodeProto);
    var revChildren = [];
    while (child) {{
      bridgeArrayPush(revChildren, child);
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    var i = revChildren.length - 1;
    while (i >= 0) {{
      bridgeArrayPush(stack, revChildren[i]);
      i = i - 1;
    }}
  }}
  return arr;
}}

function bridgeFirstMatch(rootNode, selector, includeRoot) {{
  var arr = bridgeCollectMatches(rootNode, selector, includeRoot);
  return arr.length > 0 ? arr[0] : null;
}}

function bridgeEventParent(node) {{
  if (!node) return null;
  if (node === document) return null;
  if (!node.__h) return null;
  var parent = node.parentNode;
  if (parent) return parent;
  if (node.__h) return document;
  return null;
}}

function bridgeDocumentRoot(docObj) {{
  if (docObj && docObj.body && docObj.body.__h) return docObj.body;
  var html = bridgeWrapNode($bridge_querySelector("html"), __bridgeElementProto);
  if (html && html.__h) return html;
  return null;
}}

// Maintain stable wrapper identity per host node handle so expando properties
// survive across repeated bridgeWrapNode(...) calls.
var __bridgeNodeCache = {{}};

function bridgeWrapNode(handle, protoObj) {{
  if (!handle || handle <= 0) return null;
  var key = "" + handle;
  var node = __bridgeNodeCache[key];
  if (!node) {{
    node = {{ __h: handle }};
    node.__bridgeProto = protoObj || __bridgeElementProto;
    node.addEventListener = bridgeBindAddEventListener(node);
    node.removeEventListener = bridgeBindRemoveEventListener(node);
    node.dispatchEvent = bridgeBindDispatchEvent(node);
    node.__proto__ = protoObj || __bridgeElementProto;
    try {{
      Object.defineProperty(node, "__proto__", {{
        value: node.__bridgeProto,
        writable: true,
        configurable: true
      }});
    }} catch (_e) {{}}
    __bridgeNodeCache[key] = node;
  }} else if (protoObj && node.__bridgeProto !== protoObj) {{
    node.__bridgeProto = protoObj;
    node.__proto__ = protoObj;
    try {{ node.__proto__ = protoObj; }} catch (_e2) {{}}
  }}
  if (!node.addEventListener) node.addEventListener = bridgeBindAddEventListener(node);
  if (!node.removeEventListener) node.removeEventListener = bridgeBindRemoveEventListener(node);
  if (!node.dispatchEvent) node.dispatchEvent = bridgeBindDispatchEvent(node);
  return node;
}}

var __bridgeDocumentProto = {{
  getElementById: function(id) {{
    return bridgeWrapNode($bridge_getElementById(id), __bridgeElementProto);
  }},
  querySelector: function(selector) {{
    return bridgeWrapNode($bridge_querySelector(selector), __bridgeElementProto);
  }},
  querySelectorAll: function(selector) {{
    var root = bridgeDocumentRoot(this);
    if (!root) return [];
    return bridgeCollectMatches(root, selector, true);
  }},
  getElementsByClassName: function(className) {{
    var root = bridgeDocumentRoot(this);
    if (!root) return [];
    return bridgeCollectMatches(root, "." + className, true);
  }},
  getElementsByTagName: function(tagName) {{
    var root = bridgeDocumentRoot(this);
    if (!root) return [];
    return bridgeCollectMatches(root, tagName, true);
  }},
  createElement: function(tag) {{
    return bridgeWrapNode($bridge_createElement(tag), bridgeProtoForTag(tag));
  }},
  createElementNS: function(namespaceUri, qualifiedName) {{
    return this.createElement(qualifiedName);
  }},
  createTextNode: function(text) {{
    return bridgeWrapNode($bridge_createTextNode(text), __bridgeTextProto);
  }},
  createComment: function(text) {{
    return bridgeWrapNode($bridge_createComment(text), __bridgeCommentProto);
  }},
  createDocumentFragment: function() {{
    return bridgeWrapNode($bridge_createDocumentFragment(), __bridgeDocumentFragmentProto);
  }}
}};
__bridgeDocumentProto.__proto__ = __bridgeNodeProto;

Object.defineProperty(__bridgeDocumentProto, "body", {{
  get: function() {{ return bridgeWrapNode($bridge_getBody(), __bridgeHTMLBodyElementProto); }}
}});
Object.defineProperty(__bridgeDocumentProto, "documentElement", {{
  get: function() {{ return bridgeWrapNode($bridge_querySelector("html"), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeDocumentProto, "head", {{
  get: function() {{ return bridgeWrapNode($bridge_querySelector("head"), __bridgeElementProto); }}
}});
Object.defineProperty(__bridgeDocumentProto, "activeElement", {{
  get: function() {{ return __bridgeActiveElement || this.body || null; }}
}});

var EventTarget = function EventTarget() {{
  this.addEventListener = bridgeBindAddEventListener(this);
  this.removeEventListener = bridgeBindRemoveEventListener(this);
  this.dispatchEvent = bridgeBindDispatchEvent(this);
}};
EventTarget.prototype = __bridgeEventTargetProto;
var Node = function Node() {{}};
Node.prototype = __bridgeNodeProto;
var Element = function Element() {{}};
Element.prototype = __bridgeElementProto;
var HTMLElement = function HTMLElement() {{}};
HTMLElement.prototype = __bridgeHTMLElementProto;
var Document = function Document() {{}};
Document.prototype = __bridgeDocumentProto;
var HTMLDivElement = function HTMLDivElement() {{}};
HTMLDivElement.prototype = __bridgeHTMLDivElementProto;
var HTMLSpanElement = function HTMLSpanElement() {{}};
HTMLSpanElement.prototype = __bridgeHTMLSpanElementProto;
var HTMLAnchorElement = function HTMLAnchorElement() {{}};
HTMLAnchorElement.prototype = __bridgeHTMLAnchorElementProto;
var HTMLBodyElement = function HTMLBodyElement() {{}};
HTMLBodyElement.prototype = __bridgeHTMLBodyElementProto;
var HTMLInputElement = function HTMLInputElement() {{}};
HTMLInputElement.prototype = __bridgeHTMLInputElementProto;
var HTMLCanvasElement = function HTMLCanvasElement() {{}};
HTMLCanvasElement.prototype = __bridgeHTMLCanvasElementProto;
var HTMLImageElement = function HTMLImageElement() {{}};
HTMLImageElement.prototype = __bridgeHTMLImageElementProto;
var HTMLButtonElement = function HTMLButtonElement() {{}};
HTMLButtonElement.prototype = __bridgeHTMLButtonElementProto;
var HTMLFormElement = function HTMLFormElement() {{}};
HTMLFormElement.prototype = __bridgeHTMLFormElementProto;
var DocumentFragment = function DocumentFragment() {{}};
DocumentFragment.prototype = __bridgeDocumentFragmentProto;
var Text = function Text() {{}};
Text.prototype = __bridgeTextProto;
var Comment = function Comment() {{}};
Comment.prototype = __bridgeCommentProto;
var KeyboardEventCtor = function KeyboardEventCtor() {{}};
KeyboardEventCtor.prototype = KeyboardEvent.prototype;
var __bridgeActiveElement = null;

var document = {{}};
document.__bridgeProto = __bridgeDocumentProto;
document.addEventListener = bridgeBindAddEventListener(document);
document.removeEventListener = bridgeBindRemoveEventListener(document);
document.dispatchEvent = bridgeBindDispatchEvent(document);
document.__proto__ = __bridgeDocumentProto;
try {{
  Object.defineProperty(document, "__proto__", {{
    value: __bridgeDocumentProto,
    writable: true,
    configurable: true
  }});
}} catch (_e3) {{}}

function __bridgeDispatchHostEvent(handle, type, bubbles, cancelable) {{
  var proto = __bridgeNodeProto;
  if ($bridge_isElement(handle)) {{
    proto = bridgeProtoForTag($bridge_getTagName(handle));
  }} else {{
    var nodeType = $bridge_getNodeType(handle);
    if (nodeType === 3) proto = __bridgeTextProto;
    else if (nodeType === 8) proto = __bridgeCommentProto;
  }}
  var target = bridgeWrapNode(handle, proto);
  if (!target) return true;
  var ev = new Event(type || "", {{ bubbles: !!bubbles, cancelable: !!cancelable }});
  return bridgeDispatchEvent(target, ev);
}}

function __bridgeShouldDispatchHostEvents() {{
  return !!__bridgeHasEventListeners;
}}

function __bridgeDispatchHostKeyboardEvent(type, key, ctrlKey, shiftKey, altKey, metaKey) {{
  var ev = new KeyboardEvent(type || "", {{
    bubbles: true,
    cancelable: true,
    key: key || "",
    code: key || "",
    ctrlKey: !!ctrlKey,
    shiftKey: !!shiftKey,
    altKey: !!altKey,
    metaKey: !!metaKey
  }});
  return bridgeDispatchEvent(document, ev);
}}

function __bridgeDispatchHostFocusEvent(handle, type) {{
  var proto = __bridgeNodeProto;
  if ($bridge_isElement(handle)) {{
    proto = bridgeProtoForTag($bridge_getTagName(handle));
  }} else {{
    var nodeType = $bridge_getNodeType(handle);
    if (nodeType === 3) proto = __bridgeTextProto;
    else if (nodeType === 8) proto = __bridgeCommentProto;
  }}
  var target = bridgeWrapNode(handle, proto);
  if (!target) return true;
  if (type === "focus") __bridgeActiveElement = target;
  else if (type === "blur" && __bridgeActiveElement && __bridgeActiveElement.__h === handle) __bridgeActiveElement = null;
  var ev = new Event(type || "", {{ bubbles: false, cancelable: false }});
  return bridgeDispatchEvent(target, ev);
}}
"""
            Js.Program.runWithBuiltinAccess bridgePrelude |> ignore
            for script in scripts do
                try
                    Js.Program.runWithBuiltinAccess script |> ignore
                    Browser.NativeBridge.processMessages region handles |> ignore
                with ex ->
                    eprintfn "[js-bridge] inline script error: %s" ex.Message
            Some { Region = region; Handles = handles }
        with ex ->
            clearDomBridgeHandlers ()
            eprintfn "[js-bridge] setup error: %s" ex.Message
            None

/// Parse HTML and set up live DOM + stylesheet
let private loadContent (state: BrowserState) (baseUrl: string) (html: string) =
    try
        clearDomBridgeHandlers ()
        state.PageJsBridge <- None
        state.FocusedHandle <- None
        let inlineScripts = extractInlineScripts html
        if System.Environment.GetEnvironmentVariable("JS_BRIDGE_DEBUG") = "1" then
            eprintfn "[js-bridge] inline scripts found: %d" inlineScripts.Length
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        if not inlineScripts.IsEmpty then
            state.PageJsBridge <- applyInlineScripts mutableRoot inlineScripts

        // Resolve relative URLs in the DOM
        if baseUrl <> "" then
            resolveUrls baseUrl mutableRoot

        // Inline CSS from <style> elements (resolve url() against page URL)
        let inlineCss =
            Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            |> resolveCssUrls baseUrl

        // External CSS from <link rel="stylesheet">
        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom
        let externalCss =
            linkedHrefs
            |> List.map (fun href ->
                let resolvedHref =
                    if Browser.UrlResolver.isAbsoluteUrl href then href
                    else Browser.UrlResolver.resolve baseUrl href
                try
                    let css = Browser.HttpFetch.fetchString resolvedHref
                    let css = resolveImports css resolvedHref 0
                    // Resolve relative url() in CSS against the stylesheet's URL
                    resolveCssUrls resolvedHref css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    "")
            |> String.concat "\n"

        // Cascade: default < external < inline
        let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
        state.CurrentCss <- externalCss + "\n" + inlineCss
        let stylesheet = Browser.CssParser.parse combinedCss

        // Register nodes for hit testing
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        state.DomRoot <- Some mutableRoot
        state.Stylesheet <- stylesheet
        state.LayoutCache <- Map.empty
        state.LayoutRoot <- None
        state.ContentScroll.Offset.Value <- 0.0f
        state.ContentDirty <- true
        state.CurrentHtml <- html
    with ex ->
        clearDomBridgeHandlers ()
        state.PageJsBridge <- None
        state.FocusedHandle <- None
        eprintfn "HTML parse error: %s" ex.Message

/// Re-layout and re-paint content
let private updateContent (state: BrowserState) (width: int) (height: int) =
    match state.DomRoot with
    | None -> ()
    | Some domRoot ->
        // Clear dirty flag BEFORE rendering so events arriving during paint re-set it
        state.ContentDirty <- false
        try
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let layoutWidth = float width / state.ZoomLevel
            let (layoutBox, newCache) =
                Browser.IncrementalLayout.layoutRoot
                    domRoot layoutWidth (float height) state.Stylesheet ctx state.LayoutCache stats
            state.LayoutRoot <- Some layoutBox
            state.LayoutCache <- newCache
            state.ContentHeight <- layoutBox.height

            let ops = Browser.Paint.paint layoutBox
            state.ContentCmds <- Browser.RendererBackend.translate ops
        with ex ->
            eprintfn "HTML render error: %s" ex.Message
            let font = App.Ui.Layout.getDefaultFont()
            state.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

/// Render simple HTML content to DrawOps, then translate to Cmds (for --render)
let private renderHtmlContent (html: string) (width: int) (height: int) : Cmd list =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutRoot
                mutableRoot (float width) (float height) stylesheet ctx Map.empty stats
        let ops = Browser.Paint.paint layoutBox
        Browser.RendererBackend.translate ops
    with ex ->
        eprintfn "HTML render error: %s" ex.Message
        let font = App.Ui.Layout.getDefaultFont()
        [ Clear (Color.rgb 30uy 30uy 40uy)
          DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

// =============================================================================
// Page fetching and navigation
// =============================================================================

/// Walk up from a DOM node to find an <a> ancestor with href
let private findLinkHrefInNode (node: Browser.MutableDom.DomNode) : string option =
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag = "a" ->
            Map.tryFind "href" attrs
        | _ ->
            match node.parent with
            | Some parent -> walk parent
            | None -> None
    walk node

let private findLinkHref (nodeId: Browser.MutableDom.NodeId) : string option =
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> findLinkHrefInNode node
    | None -> None

/// Fetch HTML content from a URL (HTTP) or file path (local)
let private fetchPage (url: string) : string =
    Browser.HttpFetch.fetchString url

let private refreshInteractiveTree (state: BrowserState) =
    match state.DomRoot with
    | Some domRoot ->
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode domRoot
    | None -> ()

let rec private clickEventTargetNode (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode =
    match node.kind with
    | Browser.MutableDom.ElementNode _ -> node
    | _ ->
        match node.parent with
        | Some parent -> clickEventTargetNode parent
        | None -> node

let private shouldDispatchClickToJs (state: BrowserState) : bool =
    match state.PageJsBridge with
    | None -> false
    | Some _ ->
        try
            let result = Js.Program.runWithBuiltinAccess "__bridgeShouldDispatchHostEvents()"
            result.IsBool && result.ToBool()
        with ex ->
            eprintfn "[js-bridge] host event dispatch probe error: %s" ex.Message
            true

let private dispatchClickToJs (state: BrowserState) (targetNode: Browser.MutableDom.DomNode) : bool option =
    match state.PageJsBridge with
    | None -> None
    | Some _ when not (shouldDispatchClickToJs state) -> None
    | Some bridge ->
        let eventTarget = clickEventTargetNode targetNode
        let handle = bridge.Handles.GetOrAllocate(eventTarget)
        try
            let result =
                Js.Program.runWithBuiltinAccess (sprintf "__bridgeDispatchHostEvent(%d, \"click\", true, true)" handle)
            Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
            refreshInteractiveTree state
            state.LayoutCache <- Map.empty
            state.ContentDirty <- true
            if result.IsBool then Some (result.ToBool()) else Some true
        with ex ->
            eprintfn "[js-bridge] host click dispatch error: %s" ex.Message
            Some true

let private dispatchKeyToJs (state: BrowserState) (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) : bool option =
    match state.PageJsBridge with
    | None -> None
    | Some _ when not (shouldDispatchClickToJs state) -> None
    | Some _ ->
        try
            let jsKey =
                key.Replace("\\", "\\\\").Replace("\"", "\\\"")
            let result =
                Js.Program.runWithBuiltinAccess (
                    sprintf "__bridgeDispatchHostKeyboardEvent(\"%s\", \"%s\", %s, %s, false, false)"
                        eventType
                        jsKey
                        (if ctrlDown then "true" else "false")
                        (if shiftDown then "true" else "false"))
            state.LayoutCache <- Map.empty
            state.ContentDirty <- true
            if result.IsBool then Some (result.ToBool()) else Some true
        with ex ->
            eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
            Some true

let private pressKeyInPage (state: BrowserState) (key: string) : bool =
    let keyDownAllowed = defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
    ignore (dispatchKeyToJs state "keyup" key state.CtrlDown state.ShiftDown)
    keyDownAllowed || state.PageJsBridge.IsSome

let private isFocusableNode (node: Browser.MutableDom.DomNode) : bool =
    match node.kind with
    | Browser.MutableDom.ElementNode (tag, attrs, _, _) ->
        tag.Equals("input", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("button", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("textarea", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("select", StringComparison.OrdinalIgnoreCase)
        || attrs.ContainsKey("tabindex")
    | _ -> false

let private dispatchFocusChangeToJs (state: BrowserState) (nextFocus: Browser.MutableDom.DomNode option) =
    match state.PageJsBridge with
    | None -> ()
    | Some bridge ->
        let prevHandle = state.FocusedHandle
        let nextHandle =
            nextFocus
            |> Option.map bridge.Handles.GetOrAllocate
        if prevHandle <> nextHandle then
            match prevHandle with
            | Some handle ->
                try
                    Js.Program.runWithBuiltinAccess (sprintf "__bridgeDispatchHostFocusEvent(%d, \"blur\")" handle) |> ignore
                with ex ->
                    eprintfn "[js-bridge] host blur dispatch error: %s" ex.Message
            | None -> ()
            match nextHandle with
            | Some handle ->
                try
                    Js.Program.runWithBuiltinAccess (sprintf "__bridgeDispatchHostFocusEvent(%d, \"focus\")" handle) |> ignore
                with ex ->
                    eprintfn "[js-bridge] host focus dispatch error: %s" ex.Message
            | None -> ()
            state.FocusedHandle <- nextHandle
            state.LayoutCache <- Map.empty
            state.ContentDirty <- true

/// Update chrome state to reflect current navigation
let private updateChromeState (state: BrowserState) (url: string) (html: string) =
    let title = pageTitle html url
    state.Chrome.Url.Value <- url
    state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack state.History
    state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward state.History
    state.Chrome.Tabs.Value <- [ { Id = 0; Title = title; Url = url } ]

/// Navigate to a URL: fetch, push history, load content
let private navigate (state: BrowserState) (url: string) =
    // Resolve relative URL against current page
    let resolvedUrl =
        if Browser.UrlResolver.isAbsoluteUrl url then url
        elif state.History.Current <> "" then
            Browser.UrlResolver.resolve state.History.Current url
        else url
    try
        let html = fetchPage resolvedUrl
        state.History <- NavigationHistory.push resolvedUrl state.History
        updateChromeState state resolvedUrl html
        loadContent state resolvedUrl html
    with ex ->
        eprintfn "Navigation failed: %s - %s" resolvedUrl ex.Message

/// Click content at viewport coordinates (x, y). Returns true if a link was followed.
let private clickContentAt (state: BrowserState) (x: float) (y: float) : bool =
    let scrollY = float (state.ContentScroll.Offset.Peek())
    match state.LayoutRoot with
    | Some layoutRoot ->
        match Browser.Interactive.hitTest x (y + scrollY) layoutRoot 0.0 0.0 with
        | Some nodeId ->
            match Browser.Interactive.getNodeById nodeId with
            | Some targetNode ->
                let focusTarget =
                    if isFocusableNode targetNode then Some targetNode else None
                dispatchFocusChangeToJs state focusTarget
                let defaultAllowed = defaultArg (dispatchClickToJs state targetNode) true
                let href = findLinkHrefInNode targetNode
                if defaultAllowed then
                    match href with
                    | Some nextHref ->
                        navigate state nextHref
                        true
                    | None -> state.PageJsBridge.IsSome
                else
                    true
            | None -> false
        | None -> false
    | None -> false

/// Go back in history
let private goBack (state: BrowserState) () =
    match NavigationHistory.goBack state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = fetchPage newHistory.Current
            updateChromeState state newHistory.Current html
            loadContent state newHistory.Current html
        with ex ->
            eprintfn "Back navigation failed: %s" ex.Message
    | None -> ()

/// Go forward in history
let private goForward (state: BrowserState) () =
    match NavigationHistory.goForward state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = fetchPage newHistory.Current
            updateChromeState state newHistory.Current html
            loadContent state newHistory.Current html
        with ex ->
            eprintfn "Forward navigation failed: %s" ex.Message
    | None -> ()

/// Reload current page
let private reload (state: BrowserState) () =
    if state.History.Current <> "" then
        try
            let html = fetchPage state.History.Current
            updateChromeState state state.History.Current html
            loadContent state state.History.Current html
        with ex ->
            eprintfn "Reload failed: %s" ex.Message

/// Create ChromeCallbacks wired to navigation functions
let private makeChromeCallbacks (state: BrowserState) : ChromeCallbacks = {
    OnNavigate = navigate state
    OnBack = goBack state
    OnForward = goForward state
    OnReload = reload state
    OnNewTab = fun () -> ()
    OnCloseTab = fun _ -> ()
    OnSelectTab = fun _ -> ()
}

// =============================================================================
// Main render loop
// =============================================================================

let private sw = System.Diagnostics.Stopwatch()
let mutable private frameCount = 0
let mutable private lastFrameLog = 0L

let private render (state: BrowserState) (width: int) (height: int) : Cmd list =
    sw.Restart()
    let chromeH = int Chrome.chromeHeight

    // Re-render content if dirty
    let wasDirty = state.ContentDirty
    if state.ContentDirty then
        updateContent state width (height - chromeH)

    // Build widget tree: chrome + scrollable content canvas + status bar
    let zoom = state.ZoomLevel
    let zoomedCmds =
        if zoom <> 1.0 then
            [ Group(Matrix3x2.scale zoom zoom, 1.0, state.ContentCmds) ]
        else state.ContentCmds
    let contentCanvas = App.Ui.Widget.Canvas(zoomedCmds, float32 width, float32 (state.ContentHeight * zoom))
    let statusBar =
        App.Ui.Widget.Dynamic(fun () ->
            let url = state.HoveredLink.Value
            if url = "" then App.Ui.Widget.Empty
            else
                App.Ui.Widget.Box(Color.rgb 240uy 240uy 240uy, 0.0f,
                    App.Ui.Widget.Padding(App.Ui.Widget.EdgeInsets.xy 8.0f 3.0f,
                        App.Ui.Widget.Text(url, 12.0f, Color.rgb 80uy 80uy 80uy, false))))
    let ui = App.Ui.Widget.Column(App.Ui.Widget.MStart, App.Ui.Widget.CStretch, 0.0f, [
        Chrome.chromeWidget state.Chrome state.Callbacks
        App.Ui.Widget.Expanded(1, App.Ui.Widget.Scrollable(state.ContentScroll, contentCanvas))
        statusBar
    ])
    let bounds : App.Ui.Widget.WRect = { X = 0.0f; Y = 0.0f; Width = float32 width; Height = float32 height }
    let uiLayout = App.Ui.Layout.layout ui bounds
    state.UILayout <- Some uiLayout
    let result = [ Clear Color.white ] @ App.Ui.Render.paint uiLayout
    let totalMs = sw.Elapsed.TotalMilliseconds

    // Log timing every ~1 second
    frameCount <- frameCount + 1
    let now = System.Diagnostics.Stopwatch.GetTimestamp()
    let sinceLast = float (now - lastFrameLog) / float System.Diagnostics.Stopwatch.Frequency * 1000.0
    if sinceLast > 1000.0 || lastFrameLog = 0L then
        eprintfn "[render] frame=%d dirty=%b total=%.1fms cmds=%d fps=%d"
            frameCount wasDirty totalMs result.Length
            (if sinceLast > 0.0 then int (float frameCount / sinceLast * 1000.0) else 0)
        frameCount <- 0
        lastFrameLog <- now

    result

let private domKeyName (keycode: int) (shift: bool) : string option =
    match keycode with
    | 50 | 62 -> Some "Shift"
    | 37 | 105 -> Some "Control"
    | 64 | 108 -> Some "Alt"
    | 133 | 134 -> Some "Meta"
    | _ -> App.KeyMap.translate keycode shift

// =============================================================================
// Input handling
// =============================================================================

let private handleInput (state: BrowserState) (window: IWindow) (ev: InputEvent) =
    let chromeH = float Chrome.chromeHeight
    let inContent (_x: float) (y: float) = y > chromeH

    // Scroll the content by a pixel delta, clamping to valid range
    let scrollBy (delta: float) =
        let contentH = state.ContentScroll.ContentHeight.Peek()
        let viewportH = state.ContentScroll.ViewportHeight.Peek()
        let maxOffset = max 0.0f (contentH - viewportH)
        let newOffset = state.ContentScroll.Offset.Peek() + float32 delta
        state.ContentScroll.Offset.Value <- max 0.0f (min maxOffset newOffset)

    // Scrollbar geometry: returns (trackX, trackY, trackW, trackH, thumbY, thumbH) option
    let scrollbarGeometry () =
        let contentH = state.ContentScroll.ContentHeight.Peek()
        let viewportH = state.ContentScroll.ViewportHeight.Peek()
        if contentH > viewportH then
            let trackW = 8.0
            let trackX = float state.Width - trackW
            let trackY = chromeH
            let trackH = float state.Height - chromeH
            let thumbH = max 20.0 (trackH * float viewportH / float contentH)
            let scrollRange = trackH - thumbH
            let maxOffset = max 1.0f (contentH - viewportH)
            let thumbY = trackY + scrollRange * float (state.ContentScroll.Offset.Peek()) / float maxOffset
            Some (trackX, trackY, trackW, trackH, thumbY, thumbH)
        else None

    match ev with
    | Resize(w, h) ->
        state.Width <- w
        state.Height <- h
        state.ContentDirty <- true
        window.RequestRedraw()

    | MouseButton(0, true, x, y) ->
        state.LastMouse <- (x, y)
        // Clicking content area dismisses URL bar editing
        if inContent x y && state.Chrome.IsEditing.Value then
            state.Chrome.IsEditing.Value <- false
        // Check scrollbar click first
        let mutable handledByScrollbar = false
        match scrollbarGeometry () with
        | Some (trackX, trackY, _trackW, trackH, thumbY, thumbH) when x >= trackX && y >= trackY && y <= trackY + trackH ->
            handledByScrollbar <- true
            if y >= thumbY && y <= thumbY + thumbH then
                // Click on thumb — start drag
                state.ContentScroll.DragStartY <- Some (float32 y)
                state.ContentScroll.DragStartOffset <- state.ContentScroll.Offset.Peek()
            else
                // Click on track — jump scroll position
                let contentH = state.ContentScroll.ContentHeight.Peek()
                let viewportH = state.ContentScroll.ViewportHeight.Peek()
                let maxOffset = max 1.0f (contentH - viewportH)
                // Map click position to scroll offset, centering thumb on click
                let scrollRange = trackH - thumbH
                let clickRatio = (y - trackY - thumbH / 2.0) / scrollRange
                let newOffset = float32 (max 0.0 (min 1.0 clickRatio)) * maxOffset
                state.ContentScroll.Offset.Value <- max 0.0f (min maxOffset newOffset)
        | _ -> ()
        if not handledByScrollbar && inContent x y then
            ignore (clickContentAt state x (y - chromeH))
        else
            // Chrome click — use unified UI layout
            match state.UILayout with
            | Some layoutNode ->
                let (onClick, _, _) = App.Ui.Layout.hitTest layoutNode (float32 x) (float32 y)
                match onClick with
                | Some action -> action()
                | None -> ()
            | None -> ()
        window.RequestRedraw()

    | MouseButton(0, false, _x, _y) ->
        // End scrollbar drag
        state.ContentScroll.DragStartY <- None

    | MouseMove(x, y) ->
        state.LastMouse <- (x, y)
        // Handle scrollbar drag
        match state.ContentScroll.DragStartY with
        | Some startY ->
            let contentH = state.ContentScroll.ContentHeight.Peek()
            let viewportH = state.ContentScroll.ViewportHeight.Peek()
            let maxOffset = max 1.0f (contentH - viewportH)
            let trackH = float state.Height - chromeH
            let thumbH = max 20.0 (trackH * float viewportH / float contentH)
            let scrollRange = trackH - thumbH
            if scrollRange > 0.0 then
                let dy = float32 y - startY
                let offsetDelta = dy * maxOffset / float32 scrollRange
                let newOffset = state.ContentScroll.DragStartOffset + offsetDelta
                state.ContentScroll.Offset.Value <- max 0.0f (min maxOffset newOffset)
            window.RequestRedraw()
        | None ->
        if inContent x y then
            let scrollY = float (state.ContentScroll.Offset.Peek())
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let contentX = x
                let contentY = y - chromeH + scrollY
                let changed = Browser.Interactive.updateHoverState contentX contentY layoutRoot domRoot
                if changed then
                    state.LayoutCache <- Map.empty
                    state.ContentDirty <- true
                // Update hovered link URL
                match Browser.Interactive.hitTest contentX contentY layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href -> state.HoveredLink.Value <- href
                    | None -> state.HoveredLink.Value <- ""
                | None -> state.HoveredLink.Value <- ""
            | _ -> state.HoveredLink.Value <- ""
        else
            // Mouse left content area — clear content hover
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    state.ContentDirty <- true
            | _ -> ()
            // Chrome hover — use unified UI layout
            match state.UILayout with
            | Some layoutNode ->
                let (_, onHover, _) = App.Ui.Layout.hitTest layoutNode (float32 x) (float32 y)
                match onHover with
                | Some action -> action true
                | None -> ()
            | None -> ()
            state.HoveredLink.Value <- ""
        // Always redraw on mouse move — render function re-validates hover
        window.RequestRedraw()

    | MouseLeave ->
        // Mouse left window — clear all content hover
        state.HoveredLink.Value <- ""
        match state.LayoutRoot, state.DomRoot with
        | Some layoutRoot, Some domRoot ->
            let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
            if changed then
                state.ContentDirty <- true
                window.RequestRedraw()
        | _ -> ()

    | MouseScroll(_dx, dy) ->
        // Route scroll through widget hit test
        let (mx, my) = state.LastMouse
        match state.UILayout with
        | Some layoutNode ->
            let (_, _, onScroll) = App.Ui.Layout.hitTest layoutNode (float32 mx) (float32 my)
            match onScroll with
            | Some handler -> handler (0.0, dy)
            | None -> ()
        | None -> ()
        window.RequestRedraw()

    | Close ->
        window.Close()

    | KeyDown(keycode, _keysym) ->
        // Track modifier state
        match keycode with
        | 50 | 62 -> state.ShiftDown <- true   // Shift
        | 37 | 105 -> state.CtrlDown <- true   // Ctrl
        | _ -> ()

        let keyDefaultAllowed =
            if state.Chrome.IsEditing.Value then
                true
            else
                match domKeyName keycode state.ShiftDown with
                | Some key -> defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
                | None -> true

        if state.Chrome.IsEditing.Value then
            // URL bar is being edited - route keys there
            match App.KeyMap.translate keycode state.ShiftDown with
            | Some "Enter" ->
                let url = state.Chrome.EditText.Value.Trim()
                state.Chrome.IsEditing.Value <- false
                if url <> "" then
                    // Auto-prefix with https:// if no scheme
                    let finalUrl =
                        if url.StartsWith("http://") || url.StartsWith("https://") then url
                        elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
                        else url
                    navigate state finalUrl
            | Some "Escape" ->
                state.Chrome.IsEditing.Value <- false
            | Some "Backspace" ->
                let t = state.Chrome.EditText.Value
                if t.Length > 0 then
                    state.Chrome.EditText.Value <- t.[..t.Length - 2]
            | Some key when key.Length = 1 ->
                // Printable character - append to edit text
                state.Chrome.EditText.Value <- state.Chrome.EditText.Value + key
            | _ -> ()
            window.RequestRedraw()
        else if not keyDefaultAllowed then
            window.RequestRedraw()
        else if state.CtrlDown then
            match keycode with
            | 21 -> // Ctrl+=: zoom in
                state.ZoomLevel <- min 5.0 (state.ZoomLevel * 1.25)
                state.LayoutCache <- Map.empty
                state.ContentDirty <- true
                window.RequestRedraw()
            | 20 -> // Ctrl+-: zoom out
                state.ZoomLevel <- max 0.2 (state.ZoomLevel / 1.25)
                state.LayoutCache <- Map.empty
                state.ContentDirty <- true
                window.RequestRedraw()
            | 19 -> // Ctrl+0: reset zoom
                state.ZoomLevel <- 1.0
                state.LayoutCache <- Map.empty
                state.ContentDirty <- true
                window.RequestRedraw()
            | _ -> window.RequestRedraw()
        else
            // Not editing URL bar
            let viewportH = float state.Height - chromeH
            match keycode with
            | 9 -> window.Close()  // Escape
            | 68 -> // F2: save screenshot
                let cmds = render state state.Width state.Height
                let sim = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
                let fb = sim.RenderSingle(fun _ _ -> cmds)
                let path = "/tmp/browser-live-screenshot.png"
                App.Sim.ImageCompare.writePng path fb
                printfn "Screenshot saved: %s (%dx%d)" path state.Width state.Height
            // Scroll keys
            | 111 -> scrollBy -40.0    // Up arrow
            | 116 -> scrollBy 40.0     // Down arrow
            | 112 -> scrollBy (-viewportH * 0.9)  // Page Up
            | 117 -> scrollBy (viewportH * 0.9)   // Page Down
            | 65 ->  // Space: page down (Shift+Space: page up)
                if state.ShiftDown then scrollBy (-viewportH * 0.9)
                else scrollBy (viewportH * 0.9)
            | 110 -> // Home: scroll to top
                state.ContentScroll.Offset.Value <- 0.0f
            | 115 -> // End: scroll to bottom
                let contentH = state.ContentScroll.ContentHeight.Peek()
                let vpH = state.ContentScroll.ViewportHeight.Peek()
                state.ContentScroll.Offset.Value <- max 0.0f (contentH - vpH)
            | _ -> ()
            window.RequestRedraw()

    | KeyUp(keycode, _keysym) ->
        let releasedShift =
            match keycode with
            | 50 | 62 -> true
            | _ -> false
        let releasedCtrl =
            match keycode with
            | 37 | 105 -> true
            | _ -> false
        let keyUpShift = state.ShiftDown && not releasedShift
        let keyUpCtrl = state.CtrlDown && not releasedCtrl
        if not state.Chrome.IsEditing.Value then
            match domKeyName keycode keyUpShift with
            | Some key ->
                let _ = dispatchKeyToJs state "keyup" key keyUpCtrl keyUpShift
                ()
            | None -> ()
        match keycode with
        | 50 | 62 -> state.ShiftDown <- false
        | 37 | 105 -> state.CtrlDown <- false
        | _ -> ()

    | _ -> ()

// =============================================================================
// Entry point
// =============================================================================

[<EntryPoint>]
let main argv =
    // Run simulation tests if --test flag is passed
    if argv.Length > 0 && argv.[0] = "--test" then
        let allPassed = App.Sim.SimTests.runAll()
        if allPassed then 0 else 1

    // Run web page rendering tests
    elif argv.Length > 0 && argv.[0] = "--webtest" then
        App.Sim.WebTest.runAll()
        0

    // Headless browse: --browse URL [--out dir] [--scroll N] [--click X,Y]
    // Fetches URL using the browser's full pipeline (HTTP, external CSS, URL rewriting),
    // renders to PNG, optionally scrolls and captures additional frames
    elif argv.Length > 1 && argv.[0] = "--browse" then
        let url = argv.[1]
        let outDir =
            argv |> Array.tryFindIndex (fun a -> a = "--out")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
            |> Option.defaultValue "renders"
        try IO.Directory.CreateDirectory(outDir) |> ignore with _ -> ()

        let width = 1920
        let height = 1080

        // Init image decoder for browse mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
        Browser.ImageLoader.syncMode <- true

        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state

        let controlMode = argv |> Array.exists (fun a -> a = "--control")
        let window = App.Sim.SimWindow.SimWindow(width, height)
        let mutable pendingNavigate : string option = None
        let performNavigate (nextUrl: string) =
            navigate state nextUrl
            updateContent state width height
        let renderFrame label =
            let scrollY = float (state.ContentScroll.Offset.Peek())
            let zoom = state.ZoomLevel
            let fb = window.RenderSingle(fun w h ->
                let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                [ Clear Color.white; Group(m, 1.0, state.ContentCmds) ])
            let path = IO.Path.Combine(outDir, sprintf "browse-%s.png" label)
            App.Sim.ImageCompare.writePng path fb
            printfn "Wrote %s (%dx%d, content height=%.0f)" path width height state.ContentHeight
            fb

        // Control server for headless automation
        let controlServer = new App.ControlServer.ControlServer()
        controlServer.ScreenshotProvider <- Some (fun _viewportOnly ->
            // Headless mode has no chrome, so both modes are the same
            updateContent state width height
            let scrollY = float (state.ContentScroll.Offset.Peek())
            let zoom = state.ZoomLevel
            let fb = window.RenderSingle(fun _ _ ->
                let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                [ Clear Color.white; Group(m, 1.0, state.ContentCmds) ])
            App.Sim.ImageCompare.writePngToBytes fb)
        // Ack navigate quickly; perform expensive page load in the control loop.
        controlServer.NavigateHandler <- Some (fun nextUrl ->
            pendingNavigate <- Some nextUrl)
        controlServer.GetUrlHandler <- Some (fun () -> state.History.Current)
        controlServer.GetHtmlHandler <- Some (fun () -> state.CurrentHtml)
        controlServer.GetCssHandler <- Some (fun () -> state.CurrentCss)
        controlServer.SetZoomHandler <- Some (fun level ->
            state.ZoomLevel <- max 0.2 (min 5.0 level)
            state.LayoutCache <- Map.empty
            state.ContentDirty <- true)
        controlServer.GetZoomHandler <- Some (fun () -> state.ZoomLevel)
        controlServer.SetScrollHandler <- Some (fun offset ->
            state.ContentScroll.Offset.Value <- float32 offset)
        controlServer.GetScrollHandler <- Some (fun () -> float (state.ContentScroll.Offset.Peek()))
        controlServer.GetViewportHandler <- Some (fun () -> (width, height))
        controlServer.ClickHandler <- Some (fun (x, y) ->
            updateContent state width height
            let clicked = clickContentAt state x y
            if clicked then updateContent state width height
            clicked)
        controlServer.KeyPressHandler <- Some (fun key ->
            let handled = pressKeyInPage state key
            if state.ContentDirty then updateContent state width height
            handled)
        let mutable controlRunning = true
        controlServer.ExitHandler <- Some (fun () -> controlRunning <- false)
        // Start control FIFOs before expensive compile/layout work.
        controlServer.Start()

        if controlMode then
            eprintfn "[browse-control] active at %s / %s" controlServer.InPath (controlServer.InPath + "-resp")
            pendingNavigate <- Some url
            while controlRunning do
                match pendingNavigate with
                | Some nextUrl ->
                    pendingNavigate <- None
                    performNavigate nextUrl
                | None -> ()
                controlServer.ProcessCommands()
                match pendingNavigate with
                | Some nextUrl ->
                    pendingNavigate <- None
                    performNavigate nextUrl
                | None -> ()
                Threading.Thread.Sleep(10)
        else
            performNavigate url
            // Render (sync mode ensures images are loaded during paint)
            let _fb0 = renderFrame "initial"

            // Process optional scroll commands
            let mutable scrollSteps = 0
            match argv |> Array.tryFindIndex (fun a -> a = "--scroll") with
            | Some i when i + 1 < argv.Length ->
                scrollSteps <- int argv.[i + 1]
            | _ -> ()

            for step = 1 to scrollSteps do
                let curOffset = state.ContentScroll.Offset.Peek()
                let newOffset = curOffset + 200.0f
                let maxScroll = max 0.0f (float32 (state.ContentHeight * state.ZoomLevel) - float32 height)
                state.ContentScroll.Offset.Value <- min newOffset maxScroll
                renderFrame (sprintf "scroll%d" step) |> ignore

            // Process optional click commands
            let clicks =
                argv |> Array.toList
                |> List.choose (fun a ->
                    if a.Contains(",") then
                        let parts = a.Split(',')
                        match System.Double.TryParse(parts.[0]), System.Double.TryParse(parts.[1]) with
                        | (true, x), (true, y) -> Some (x, y)
                        | _ -> None
                    else None)

            for (cx, cy) in clicks do
                eprintfn "[browse] Click at (%.0f, %.0f)" cx cy
                if clickContentAt state cx cy then
                    updateContent state width height
                    renderFrame (sprintf "click-%.0f-%.0f" cx cy) |> ignore
                else
                    eprintfn "[browse] No link at click position"

        (controlServer :> System.IDisposable).Dispose()
        0

    // Smoke-test the Zig decoder: --decode-test image.png
    elif argv.Length > 1 && argv.[0] = "--decode-test" then
        let path = argv.[1]
        eprintfn "[decode-test] Initializing decoder..."
        Platform.ImageDecode.init ignore
        eprintfn "[decode-test] Decoding %s..." path
        let result = Platform.ImageDecode.decodeToFramebuffer path
        match result with
        | Ok fb ->
            printfn "OK %dx%d (%d pixels)" fb.W fb.H (fb.W * fb.H)
            // Check that pixels aren't all zero
            let mutable nonZero = 0
            let span = fb.Px.Span
            for i in 0 .. span.Length - 1 do
                if span.[i] <> 0u then nonZero <- nonZero + 1
            printfn "non-zero pixels: %d / %d" nonZero span.Length
            if nonZero > 0 then 0 else 1
        | Error e ->
            eprintfn "FAIL: %s" e
            1

    // Render HTML files to PNG: --render file1.html file2.html ...
    elif argv.Length > 1 && argv.[0] = "--render" then
        // Init image decoder for render mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
        Browser.ImageLoader.syncMode <- true

        for i = 1 to argv.Length - 1 do
            let arg = argv.[i]
            let isHttp = Browser.UrlResolver.isHttpUrl arg
            let name =
                if isHttp then
                    try System.Uri(arg).Host with _ -> "page"
                else System.IO.Path.GetFileNameWithoutExtension(arg)
            let outPath = sprintf "/tmp/browser-%s.png" name
            try
                let baseUrl, html =
                    if isHttp then
                        arg, Browser.HttpFetch.fetchString arg
                    else
                        let fullPath = System.IO.Path.GetFullPath(arg)
                        System.Uri(fullPath).AbsoluteUri, System.IO.File.ReadAllText(fullPath)
                // First pass: triggers async image decodes
                App.Sim.SimRunner.renderOnceWithBase html 1920 1080 baseUrl |> ignore
                // Wait for decodes to complete
                Threading.Thread.Sleep(2000)
                // Second pass: images are now in cache
                let fb = App.Sim.SimRunner.renderOnceWithBase html 1920 1080 baseUrl
                App.Sim.ImageCompare.writePng outPath fb
                printfn "Wrote %s (%dx%d)" outPath 1920 1080
            with ex ->
                eprintfn "Error rendering %s: %s" arg ex.Message
        0

    // Run JS file: --run <file.js>
    elif argv.Length > 1 && argv.[0] = "--run" then
        Js.Program.main argv

    // Run JS level tests: --level N
    elif argv.Length > 1 && argv.[0] = "--level" then
        Js.Program.main argv

    else

    let width = 1024
    let height = 768

    let state = createBrowserState width height

    // Determine initial URL and content
    let initialUrl =
        if argv.Length > 0 then argv.[0] else ""

    if initialUrl <> "" then
        try
            let html = fetchPage initialUrl
            state.History <- NavigationHistory.push initialUrl state.History
            updateChromeState state initialUrl html
            loadContent state initialUrl html
        with ex ->
            eprintfn "Failed to load initial URL: %s - %s" initialUrl ex.Message
            let fallback = "<html><body><h1>Failed to load</h1><p>" + ex.Message + "</p></body></html>"
            loadContent state "" fallback
    else
        let defaultHtml = "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser.</p></body></html>"
        loadContent state "" defaultHtml

    // Create window
    let window = createWindow "Browser" width height

    // Wire up chrome callbacks now that we have the state
    state.Callbacks <- makeChromeCallbacks state

    // Start persistent image decoder worker
    try Platform.ImageDecode.init (fun () ->
            state.ContentDirty <- true
            window.RequestRedraw())
    with ex -> eprintfn "[img-decoder] init failed: %s (image decode disabled)" ex.Message

    // Control server for programmatic automation
    let controlServer = new App.ControlServer.ControlServer()
    controlServer.ScreenshotProvider <- Some (fun viewportOnly ->
        if viewportOnly then
            // Content only, no chrome
            let contentH = state.Height - int Chrome.chromeHeight
            if state.ContentDirty then updateContent state state.Width contentH
            let scrollY = float (state.ContentScroll.Offset.Peek())
            let zoom = state.ZoomLevel
            let sim = App.Sim.SimWindow.SimWindow(state.Width, contentH)
            let fb = sim.RenderSingle(fun _ _ ->
                let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                [ Clear Color.white; Group(m, 1.0, state.ContentCmds) ])
            App.Sim.ImageCompare.writePngToBytes fb
        else
            // Full window with chrome
            let cmds = render state state.Width state.Height
            let sim = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
            let fb = sim.RenderSingle(fun _ _ -> cmds)
            App.Sim.ImageCompare.writePngToBytes fb)
    controlServer.NavigateHandler <- Some (navigate state)
    controlServer.GetUrlHandler <- Some (fun () -> state.History.Current)
    controlServer.GetHtmlHandler <- Some (fun () -> state.CurrentHtml)
    controlServer.GetCssHandler <- Some (fun () -> state.CurrentCss)
    controlServer.SetZoomHandler <- Some (fun level ->
        state.ZoomLevel <- max 0.2 (min 5.0 level)
        state.LayoutCache <- Map.empty
        state.ContentDirty <- true)
    controlServer.GetZoomHandler <- Some (fun () -> state.ZoomLevel)
    controlServer.SetScrollHandler <- Some (fun offset ->
        state.ContentScroll.Offset.Value <- float32 offset)
    controlServer.GetScrollHandler <- Some (fun () -> float (state.ContentScroll.Offset.Peek()))
    controlServer.GetViewportHandler <- Some (fun () ->
        let contentH = state.Height - int Chrome.chromeHeight
        (state.Width, contentH))
    controlServer.ClickHandler <- Some (fun (x, y) ->
        let contentH = state.Height - int Chrome.chromeHeight
        if state.ContentDirty then updateContent state state.Width contentH
        let clicked = clickContentAt state x y
        if clicked then
            if state.ContentDirty then updateContent state state.Width contentH
            window.RequestRedraw()
        clicked)
    controlServer.KeyPressHandler <- Some (fun key ->
        let contentH = state.Height - int Chrome.chromeHeight
        let handled = pressKeyInPage state key
        if state.ContentDirty then updateContent state state.Width contentH
        window.RequestRedraw()
        handled)
    controlServer.OnCommandReceived <- Some (fun () -> window.RequestRedraw())
    controlServer.Start()

    // Run
    printfn "Starting browser (%dx%d)" width height
    window.Run(
        (fun ev -> handleInput state window ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            controlServer.ProcessCommands()
            render state w h))

    (controlServer :> System.IDisposable).Dispose()
    0

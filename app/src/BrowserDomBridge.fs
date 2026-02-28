module App.BrowserDomBridge

open System
open System.Globalization

// Live JS bridge state for the current page.
type PageJsBridge = {
    Region: Browser.SharedMemory.SharedRegion
    Handles: Browser.NativeBridge.HandleTable
}

let extractInlineScripts (html: string) : string list =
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

let clearDomBridgeHandlers () =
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
let applyInlineScripts (mutableRoot: Browser.MutableDom.DomNode) (scripts: string list) : PageJsBridge option =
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
Object.defineProperty(__bridgeEventProto, "srcElement", {{
  get: function() {{ return this.target || null; }}
}});
function Event(type, options) {{
  this.type = type || "";
  this.bubbles = !!(options && options.bubbles);
  this.cancelable = !!(options && options.cancelable);
  this.isTrusted = !!(options && options.isTrusted);
  this.timeStamp = 0;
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
function MouseEvent(type, options) {{
  Event.call(this, type, options);
  this.clientX = (options && options.clientX !== undefined) ? (+options.clientX) : 0;
  this.clientY = (options && options.clientY !== undefined) ? (+options.clientY) : 0;
  this.button = (options && options.button !== undefined) ? (options.button | 0) : 0;
  this.buttons = (options && options.buttons !== undefined) ? (options.buttons | 0) : ((this.type === "mouseup") ? 0 : 1);
}}
MouseEvent.prototype = {{}};
MouseEvent.prototype.__proto__ = __bridgeEventProto;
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
    return bridgeWrapNode($bridge_previousSibling(this.__h), __bridgeNodeProto);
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
  cloneNode: function(deep) {{
    var nt = this.getNodeType();
    if (nt === 3) {{
      var t = bridgeWrapNode($bridge_createTextNode(this.textContent || ""), __bridgeTextProto);
      return t;
    }}
    if (nt === 8) {{
      var c = bridgeWrapNode($bridge_createComment(this.textContent || ""), __bridgeCommentProto);
      return c;
    }}
    var tag = $bridge_getTagName(this.__h);
    if (!tag) return null;
    var clone = bridgeWrapNode($bridge_createElement(tag), bridgeProtoForTag(tag));
    if (!clone) return null;
    // Copy attributes via className and id (approximation)
    var cn = $bridge_getClassName(this.__h);
    if (cn) $bridge_setClassName(clone.__h, cn);
    var id = $bridge_getAttribute(this.__h, "id");
    if (id !== null) $bridge_setAttribute(clone.__h, "id", id);
    var st = $bridge_getAttribute(this.__h, "style");
    if (st !== null) $bridge_setAttribute(clone.__h, "style", st);
    if (deep) {{
      var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
      while (child) {{
        var childClone = child.cloneNode(true);
        if (childClone && childClone.__h) clone.appendChild(childClone);
        child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
      }}
    }}
    return clone;
  }},
  normalize: function() {{}},
  isSameNode: function(other) {{
    if (!other) return false;
    return this.__h === other.__h;
  }},
  isEqualNode: function(other) {{
    if (!other) return false;
    return this.__h === other.__h;
  }},
  compareDocumentPosition: function(_other) {{ return 0; }},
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
    return this.textContent;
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
  get: function() {{
    var out = "";
    var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (child) {{
      var nt = child.getNodeType();
      if (nt === 3) {{
        out = out + ($bridge_getTextContent(child.__h) || "");
      }} else if (nt === 1) {{
        var tag = ($bridge_getTagName(child.__h) || "").toLowerCase();
        out = out + "<" + tag + ">" + (child.innerHTML || "") + "</" + tag + ">";
      }}
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    return out;
  }},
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
Object.defineProperty(__bridgeNodeProto, "isConnected", {{
  get: function() {{ return bridgeIsConnected(this); }}
}});
Object.defineProperty(__bridgeNodeProto, "ownerDocument", {{
  get: function() {{ return document; }}
}});
Object.defineProperty(__bridgeNodeProto, "nodeName", {{
  get: function() {{
    var nt = this.getNodeType();
    if (nt === 3) return "#text";
    if (nt === 8) return "#comment";
    var t = $bridge_getTagName(this.__h);
    return t === null ? "" : t;
  }}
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
  }},
  click: function() {{
    var ev = new MouseEvent("click", {{
      bubbles: true,
      cancelable: true,
      isTrusted: false,
      clientX: 0,
      clientY: 0,
      button: 0,
      buttons: 1
    }});
    return bridgeDispatchEvent(this, ev);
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
Object.defineProperty(__bridgeElementProto, "childElementCount", {{
  get: function() {{ return this.getChildren().length; }}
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
Object.defineProperty(__bridgeElementProto, "outerHTML", {{
  get: function() {{
    var tag = (this.getTagName() || "").toLowerCase();
    if (!tag) return "";
    var cn = $bridge_getClassName(this.__h);
    var idAttr = $bridge_getAttribute(this.__h, "id");
    var open = "<" + tag;
    if (idAttr !== null) open = open + " id=\"" + idAttr + "\"";
    if (cn) open = open + " class=\"" + cn + "\"";
    open = open + ">";
    return open + (this.innerHTML || this.textContent || "") + "</" + tag + ">";
  }}
}});
Object.defineProperty(__bridgeElementProto, "innerText", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
Object.defineProperty(__bridgeElementProto, "style", {{
  get: function() {{
    var self = this;
    var styleObj = {{
      setProperty: function(name, value) {{ return $bridge_setStyle(self.__h, name, value == null ? "" : "" + value); }},
      getPropertyValue: function(name) {{
        var styleText = $bridge_getAttribute(self.__h, "style");
        if (styleText === null) return "";
        var text = ("" + styleText).toLowerCase();
        var needle = ("" + name).toLowerCase();
        var parts = text.split(";");
        var i = 0;
        while (i < parts.length) {{
          var p = parts[i];
          var k = p.indexOf(":");
          if (k > 0) {{
            var key = p.slice(0, k).trim();
            if (key === needle) return p.slice(k + 1).trim();
          }}
          i = i + 1;
        }}
        return "";
      }},
      removeProperty: function(name) {{
        var prev = this.getPropertyValue(name);
        $bridge_setStyle(self.__h, name, "");
        return prev;
      }}
    }};
    try {{
      Object.defineProperty(styleObj, "cssText", {{
        get: function() {{
          var v = $bridge_getAttribute(self.__h, "style");
          return v === null ? "" : ("" + v);
        }},
        set: function(value) {{
          $bridge_setAttribute(self.__h, "style", value == null ? "" : "" + value);
        }}
      }});
    }} catch (_styleErr) {{}}
    return styleObj;
  }}
}});

var __bridgeHTMLElementProto = {{}};
__bridgeHTMLElementProto.__proto__ = __bridgeElementProto;
__bridgeHTMLElementProto.focus = function() {{
  __bridgeActiveElement = this;
  return bridgeDispatchEvent(this, new Event("focus", {{ bubbles: false, cancelable: false, isTrusted: false }}));
}};
__bridgeHTMLElementProto.blur = function() {{
  if (__bridgeActiveElement && __bridgeActiveElement.__h === this.__h) __bridgeActiveElement = null;
  return bridgeDispatchEvent(this, new Event("blur", {{ bubbles: false, cancelable: false, isTrusted: false }}));
}};
__bridgeHTMLElementProto.getBoundingClientRect = function() {{
  return {{ top: 0, right: 0, bottom: 0, left: 0, width: 0, height: 0, x: 0, y: 0 }};
}};
Object.defineProperty(__bridgeHTMLElementProto, "hidden", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "hidden"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "hidden", "");
    else $bridge_removeAttribute(this.__h, "hidden");
  }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "tabIndex", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "tabindex");
    return v === null ? -1 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "tabindex", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "title", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "title");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "title", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "dir", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "dir");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "dir", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "lang", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "lang");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "lang", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetWidth", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetHeight", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetLeft", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetTop", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "offsetParent", {{
  get: function() {{ return null; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollWidth", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollHeight", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollLeft", {{
  get: function() {{ return 0; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLElementProto, "scrollTop", {{
  get: function() {{ return 0; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLElementProto, "clientWidth", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLElementProto, "clientHeight", {{
  get: function() {{ return 0; }}
}});
var __bridgeHTMLDivElementProto = {{}};
__bridgeHTMLDivElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLSpanElementProto = {{}};
__bridgeHTMLSpanElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLAnchorElementProto = {{}};
__bridgeHTMLAnchorElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLAnchorElementProto, "href", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "href");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "href", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "target", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "target");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "target", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "rel", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rel");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rel", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "textContent", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "protocol", {{
  get: function() {{
    try {{ var u = this.href; var i = u.indexOf("://"); return i > 0 ? u.slice(0, i + 1) : ""; }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "hostname", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("://");
      if (i < 0) return "";
      var rest = u.slice(i + 3);
      var j = rest.indexOf("/"); var k = rest.indexOf(":");
      if (k > 0 && (j < 0 || k < j)) return rest.slice(0, k);
      return j > 0 ? rest.slice(0, j) : rest;
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "pathname", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("://");
      if (i < 0) return u;
      var rest = u.slice(i + 3);
      var j = rest.indexOf("/");
      if (j < 0) return "/";
      var k = rest.indexOf("?", j);
      var l = rest.indexOf("#", j);
      var end = rest.length;
      if (k > 0 && k < end) end = k;
      if (l > 0 && l < end) end = l;
      return rest.slice(j, end);
    }} catch(_e) {{ return "/"; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "search", {{
  get: function() {{
    try {{
      var u = this.href; var i = u.indexOf("?");
      if (i < 0) return "";
      var j = u.indexOf("#", i);
      return j > 0 ? u.slice(i, j) : u.slice(i);
    }} catch(_e) {{ return ""; }}
  }}
}});
Object.defineProperty(__bridgeHTMLAnchorElementProto, "hash", {{
  get: function() {{
    try {{ var u = this.href; var i = u.indexOf("#"); return i >= 0 ? u.slice(i) : ""; }} catch(_e) {{ return ""; }}
  }}
}});
var __bridgeHTMLBodyElementProto = {{}};
__bridgeHTMLBodyElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLInputElementProto = {{}};
__bridgeHTMLInputElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLInputElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "placeholder", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "placeholder");
    return v === null ? "" : v;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "placeholder", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "type", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "type");
    return v === null ? "text" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "type", value == null ? "text" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "checked", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "checked"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "checked", "");
    else $bridge_removeAttribute(this.__h, "checked");
  }}
}});
Object.defineProperty(__bridgeHTMLInputElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
var __bridgeHTMLCanvasElementProto = {{}};
__bridgeHTMLCanvasElementProto.__proto__ = __bridgeHTMLElementProto;
var __bridgeHTMLImageElementProto = {{}};
__bridgeHTMLImageElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLImageElementProto, "src", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "src");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "src", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "alt", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "alt");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "alt", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "width", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "width");
    return v === null ? 0 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "width", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "height", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "height");
    return v === null ? 0 : (+v || 0);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "height", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "naturalWidth", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "naturalHeight", {{
  get: function() {{ return 0; }}
}});
Object.defineProperty(__bridgeHTMLImageElementProto, "complete", {{
  get: function() {{ return true; }}
}});
var __bridgeHTMLButtonElementProto = {{}};
__bridgeHTMLButtonElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLButtonElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLButtonElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLFormElementProto = {{}};
__bridgeHTMLFormElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLFormElementProto, "action", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "action");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "action", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "method", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "method");
    return v === null ? "get" : ("" + v).toLowerCase();
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "method", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLFormElementProto, "elements", {{
  get: function() {{
    var arr = [];
    var stack = [this];
    var rootH = this.__h;
    while (stack.length) {{
      var node = stack.pop();
      if (!node || !node.__h) continue;
      if (node.__h !== rootH && $bridge_isElement(node.__h)) {{
        var t = ($bridge_getTagName(node.__h) || "").toLowerCase();
        if (t === "input" || t === "select" || t === "textarea" || t === "button") {{
          bridgeArrayPush(arr, bridgeWrapNode(node.__h, __bridgeElementProto));
        }}
      }}
      var child = bridgeWrapNode($bridge_firstChild(node.__h), __bridgeNodeProto);
      var rev = [];
      while (child) {{ bridgeArrayPush(rev, child); child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto); }}
      var i = rev.length - 1;
      while (i >= 0) {{ bridgeArrayPush(stack, rev[i]); i = i - 1; }}
    }}
    return arr;
  }}
}});
__bridgeHTMLFormElementProto.submit = function() {{}};
__bridgeHTMLFormElementProto.reset = function() {{}};
var __bridgeHTMLSelectElementProto = {{}};
__bridgeHTMLSelectElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLSelectElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "selectedIndex", {{
  get: function() {{ return -1; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "options", {{
  get: function() {{ return bridgeCollectMatches(this, "option", false); }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLSelectElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLOptionElementProto = {{}};
__bridgeHTMLOptionElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLOptionElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    return v === null ? this.textContent : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "selected", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "selected"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "selected", "");
    else $bridge_removeAttribute(this.__h, "selected");
  }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "text", {{
  get: function() {{ return this.textContent; }},
  set: function(value) {{ this.textContent = value == null ? "" : "" + value; }}
}});
Object.defineProperty(__bridgeHTMLOptionElementProto, "label", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "label");
    return v === null ? this.textContent : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "label", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLTextAreaElementProto = {{}};
__bridgeHTMLTextAreaElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "value", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "value");
    if (v !== null) return "" + v;
    return this.textContent;
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "value", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "placeholder", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "placeholder");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "placeholder", value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "rows", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rows");
    return v === null ? 2 : (+v || 2);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rows", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "cols", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "cols");
    return v === null ? 20 : (+v || 20);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "cols", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "disabled", {{
  get: function() {{ return $bridge_hasAttribute(this.__h, "disabled"); }},
  set: function(value) {{
    if (value) $bridge_setAttribute(this.__h, "disabled", "");
    else $bridge_removeAttribute(this.__h, "disabled");
  }}
}});
Object.defineProperty(__bridgeHTMLTextAreaElementProto, "name", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "name");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "name", value == null ? "" : "" + value); }}
}});
var __bridgeHTMLTableElementProto = {{}};
__bridgeHTMLTableElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableElementProto, "rows", {{
  get: function() {{ return bridgeCollectMatches(this, "tr", false); }}
}});
var __bridgeHTMLTableRowElementProto = {{}};
__bridgeHTMLTableRowElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableRowElementProto, "cells", {{
  get: function() {{
    var arr = [];
    var child = bridgeWrapNode($bridge_firstChild(this.__h), __bridgeNodeProto);
    while (child) {{
      if ($bridge_isElement(child.__h)) {{
        var t = ($bridge_getTagName(child.__h) || "").toLowerCase();
        if (t === "td" || t === "th") bridgeArrayPush(arr, bridgeWrapNode(child.__h, __bridgeElementProto));
      }}
      child = bridgeWrapNode($bridge_nextSibling(child.__h), __bridgeNodeProto);
    }}
    return arr;
  }}
}});
Object.defineProperty(__bridgeHTMLTableRowElementProto, "rowIndex", {{
  get: function() {{ return -1; }}
}});
var __bridgeHTMLTableCellElementProto = {{}};
__bridgeHTMLTableCellElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLTableCellElementProto, "colSpan", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "colspan");
    return v === null ? 1 : (+v || 1);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "colspan", "" + (value | 0)); }}
}});
Object.defineProperty(__bridgeHTMLTableCellElementProto, "rowSpan", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "rowspan");
    return v === null ? 1 : (+v || 1);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "rowspan", "" + (value | 0)); }}
}});
var __bridgeHTMLLabelElementProto = {{}};
__bridgeHTMLLabelElementProto.__proto__ = __bridgeHTMLElementProto;
Object.defineProperty(__bridgeHTMLLabelElementProto, "htmlFor", {{
  get: function() {{
    var v = $bridge_getAttribute(this.__h, "for");
    return v === null ? "" : ("" + v);
  }},
  set: function(value) {{ $bridge_setAttribute(this.__h, "for", value == null ? "" : "" + value); }}
}});
var __bridgeDocumentFragmentProto = {{}};
__bridgeDocumentFragmentProto.__proto__ = __bridgeNodeProto;
var __bridgeTextProto = {{}};
__bridgeTextProto.__proto__ = __bridgeNodeProto;
Object.defineProperty(__bridgeTextProto, "data", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});
Object.defineProperty(__bridgeTextProto, "length", {{
  get: function() {{ return ($bridge_getTextContent(this.__h) || "").length; }}
}});
Object.defineProperty(__bridgeTextProto, "wholeText", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }}
}});
var __bridgeCommentProto = {{}};
__bridgeCommentProto.__proto__ = __bridgeNodeProto;
Object.defineProperty(__bridgeCommentProto, "data", {{
  get: function() {{ return $bridge_getTextContent(this.__h); }},
  set: function(value) {{ $bridge_setTextContent(this.__h, value == null ? "" : "" + value); }}
}});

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
  if (t === "select") return __bridgeHTMLSelectElementProto;
  if (t === "option") return __bridgeHTMLOptionElementProto;
  if (t === "textarea") return __bridgeHTMLTextAreaElementProto;
  if (t === "table") return __bridgeHTMLTableElementProto;
  if (t === "tr") return __bridgeHTMLTableRowElementProto;
  if (t === "td" || t === "th") return __bridgeHTMLTableCellElementProto;
  if (t === "label") return __bridgeHTMLLabelElementProto;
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
  if (node === window) return null;
  if (node === document) return window;
  if (!node.__h) return null;
  var parent = node.parentNode;
  if (parent) return parent;
  if (bridgeIsConnected(node)) return document;
  return null;
}}

function bridgeIsConnected(node) {{
  if (!node) return false;
  if (node === document || node === window) return true;
  if (!node.__h) return false;
  var html = $bridge_querySelector("html");
  if (!html || html <= 0) return false;
  if (node.__h === html) return true;
  return $bridge_contains(html, node.__h);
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
  // Auto-resolve tag-specific prototype for elements wrapped with a generic proto
  if ((protoObj === __bridgeElementProto || protoObj === __bridgeHTMLElementProto) && $bridge_isElement(handle)) {{
    var __tag = $bridge_getTagName(handle);
    if (__tag) protoObj = bridgeProtoForTag(__tag);
  }}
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
Object.defineProperty(__bridgeDocumentProto, "defaultView", {{
  get: function() {{ return window; }}
}});
Object.defineProperty(__bridgeDocumentProto, "readyState", {{
  get: function() {{ return "complete"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "hidden", {{
  get: function() {{ return false; }}
}});
Object.defineProperty(__bridgeDocumentProto, "visibilityState", {{
  get: function() {{ return "visible"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "scrollingElement", {{
  get: function() {{ return this.documentElement || this.body || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "title", {{
  get: function() {{
    var t = bridgeWrapNode($bridge_querySelector("title"), __bridgeElementProto);
    return t ? t.textContent : "";
  }},
  set: function(value) {{
    var t = bridgeWrapNode($bridge_querySelector("title"), __bridgeElementProto);
    if (!t) {{
      var head = bridgeWrapNode($bridge_querySelector("head"), __bridgeElementProto);
      if (!head) return;
      t = bridgeWrapNode($bridge_createElement("title"), __bridgeElementProto);
      if (!t) return;
      head.appendChild(t);
    }}
    t.textContent = value == null ? "" : "" + value;
  }}
}});
__bridgeDocumentProto.hasFocus = function() {{
  return !!__bridgeActiveElement;
}};
__bridgeDocumentProto.createEvent = function(type) {{
  return new Event("", {{ bubbles: false, cancelable: false }});
}};
__bridgeDocumentProto.createRange = function() {{
  return {{
    setStart: function() {{}},
    setEnd: function() {{}},
    collapse: function() {{}},
    cloneRange: function() {{ return this; }},
    getBoundingClientRect: function() {{
      return {{ top: 0, right: 0, bottom: 0, left: 0, width: 0, height: 0 }};
    }},
    getClientRects: function() {{ return []; }},
    selectNode: function() {{}},
    selectNodeContents: function() {{}},
    deleteContents: function() {{}},
    extractContents: function() {{ return document.createDocumentFragment(); }},
    insertNode: function() {{}},
    surroundContents: function() {{}},
    toString: function() {{ return ""; }}
  }};
}};
Object.defineProperty(__bridgeDocumentProto, "cookie", {{
  get: function() {{ return ""; }},
  set: function(_v) {{}}
}});
Object.defineProperty(__bridgeDocumentProto, "characterSet", {{
  get: function() {{ return "UTF-8"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "contentType", {{
  get: function() {{ return "text/html"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "compatMode", {{
  get: function() {{ return "CSS1Compat"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "nodeType", {{
  get: function() {{ return 9; }}
}});
Object.defineProperty(__bridgeDocumentProto, "nodeName", {{
  get: function() {{ return "#document"; }}
}});
Object.defineProperty(__bridgeDocumentProto, "childNodes", {{
  get: function() {{
    var de = this.documentElement;
    return de ? [de] : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "children", {{
  get: function() {{
    var de = this.documentElement;
    return de ? [de] : [];
  }}
}});
Object.defineProperty(__bridgeDocumentProto, "firstChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "lastChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "firstElementChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "lastElementChild", {{
  get: function() {{ return this.documentElement || null; }}
}});
Object.defineProperty(__bridgeDocumentProto, "childElementCount", {{
  get: function() {{ return this.documentElement ? 1 : 0; }}
}});
Object.defineProperty(__bridgeDocumentProto, "ownerDocument", {{
  get: function() {{ return null; }}
}});
__bridgeDocumentProto.contains = function(other) {{
  if (!other) return false;
  if (other === this) return true;
  var de = this.documentElement;
  if (!de) return false;
  if (other === de) return true;
  if (de.contains) return de.contains(other);
  return false;
}};
__bridgeDocumentProto.implementation = {{
  createHTMLDocument: function(title) {{
    return document;
  }}
}};

var EventTarget = function EventTarget() {{
  this.addEventListener = bridgeBindAddEventListener(this);
  this.removeEventListener = bridgeBindRemoveEventListener(this);
  this.dispatchEvent = bridgeBindDispatchEvent(this);
}};
EventTarget.prototype = __bridgeEventTargetProto;
var Node = function Node() {{}};
Node.prototype = __bridgeNodeProto;
Node.ELEMENT_NODE = 1;
Node.TEXT_NODE = 3;
Node.COMMENT_NODE = 8;
Node.DOCUMENT_NODE = 9;
Node.DOCUMENT_FRAGMENT_NODE = 11;
__bridgeNodeProto.ELEMENT_NODE = 1;
__bridgeNodeProto.TEXT_NODE = 3;
__bridgeNodeProto.COMMENT_NODE = 8;
__bridgeNodeProto.DOCUMENT_NODE = 9;
__bridgeNodeProto.DOCUMENT_FRAGMENT_NODE = 11;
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
var HTMLSelectElement = function HTMLSelectElement() {{}};
HTMLSelectElement.prototype = __bridgeHTMLSelectElementProto;
var HTMLOptionElement = function HTMLOptionElement() {{}};
HTMLOptionElement.prototype = __bridgeHTMLOptionElementProto;
var HTMLTextAreaElement = function HTMLTextAreaElement() {{}};
HTMLTextAreaElement.prototype = __bridgeHTMLTextAreaElementProto;
var HTMLTableElement = function HTMLTableElement() {{}};
HTMLTableElement.prototype = __bridgeHTMLTableElementProto;
var HTMLTableRowElement = function HTMLTableRowElement() {{}};
HTMLTableRowElement.prototype = __bridgeHTMLTableRowElementProto;
var HTMLTableCellElement = function HTMLTableCellElement() {{}};
HTMLTableCellElement.prototype = __bridgeHTMLTableCellElementProto;
var HTMLLabelElement = function HTMLLabelElement() {{}};
HTMLLabelElement.prototype = __bridgeHTMLLabelElementProto;
function FocusEvent(type, options) {{
  Event.call(this, type, options);
  this.relatedTarget = (options && options.relatedTarget) ? options.relatedTarget : null;
}}
FocusEvent.prototype = {{}};
FocusEvent.prototype.__proto__ = __bridgeEventProto;
function UIEvent(type, options) {{
  Event.call(this, type, options);
  this.detail = (options && options.detail !== undefined) ? options.detail : 0;
  this.view = (options && options.view) ? options.view : null;
}}
UIEvent.prototype = {{}};
UIEvent.prototype.__proto__ = __bridgeEventProto;
function InputEvent(type, options) {{
  Event.call(this, type, options);
  this.data = (options && options.data !== undefined) ? options.data : null;
  this.inputType = (options && options.inputType !== undefined) ? ("" + options.inputType) : "";
  this.isComposing = !!(options && options.isComposing);
}}
InputEvent.prototype = {{}};
InputEvent.prototype.__proto__ = __bridgeEventProto;
var KeyboardEventCtor = function KeyboardEventCtor() {{}};
KeyboardEventCtor.prototype = KeyboardEvent.prototype;
var MouseEventCtor = function MouseEventCtor() {{}};
MouseEventCtor.prototype = MouseEvent.prototype;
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

var window = {{}};
window.__bridgeProto = __bridgeEventTargetProto;
window.addEventListener = bridgeBindAddEventListener(window);
window.removeEventListener = bridgeBindRemoveEventListener(window);
window.dispatchEvent = bridgeBindDispatchEvent(window);
window.__proto__ = __bridgeEventTargetProto;
window.window = window;
window.self = window;
window.document = document;
window.Event = Event;
window.CustomEvent = CustomEvent;
window.KeyboardEvent = KeyboardEvent;
window.MouseEvent = MouseEvent;
window.EventTarget = EventTarget;
window.Node = Node;
window.Element = Element;
window.HTMLElement = HTMLElement;
window.Document = Document;
window.HTMLDivElement = HTMLDivElement;
window.HTMLSpanElement = HTMLSpanElement;
window.HTMLAnchorElement = HTMLAnchorElement;
window.HTMLBodyElement = HTMLBodyElement;
window.HTMLInputElement = HTMLInputElement;
window.HTMLCanvasElement = HTMLCanvasElement;
window.HTMLImageElement = HTMLImageElement;
window.HTMLButtonElement = HTMLButtonElement;
window.HTMLFormElement = HTMLFormElement;
window.DocumentFragment = DocumentFragment;
window.Text = Text;
window.Comment = Comment;
window.HTMLSelectElement = HTMLSelectElement;
window.HTMLOptionElement = HTMLOptionElement;
window.HTMLTextAreaElement = HTMLTextAreaElement;
window.HTMLTableElement = HTMLTableElement;
window.HTMLTableRowElement = HTMLTableRowElement;
window.HTMLTableCellElement = HTMLTableCellElement;
window.HTMLLabelElement = HTMLLabelElement;
window.FocusEvent = FocusEvent;
window.UIEvent = UIEvent;
window.InputEvent = InputEvent;
window.innerWidth = 1280;
window.innerHeight = 800;
window.navigator = {{
  userAgent: "BrowserBridge/0.1",
  platform: "BridgeOS",
  language: "en-US",
  languages: ["en-US", "en"]
}};
var __bridgeTimerId = 1;
window.setTimeout = function(callback, _delay) {{
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  if (typeof callback === "function") callback();
  return id;
}};
window.clearTimeout = function(_id) {{}};
window.setInterval = function(callback, _delay) {{
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  if (typeof callback === "function") callback();
  return id;
}};
window.clearInterval = function(_id) {{}};
window.requestAnimationFrame = function(callback) {{
  var id = __bridgeTimerId;
  __bridgeTimerId = __bridgeTimerId + 1;
  if (typeof callback === "function") callback(0);
  return id;
}};
window.cancelAnimationFrame = function(_id) {{}};
window.location = {{
  href: "",
  protocol: "",
  host: "",
  hostname: "",
  port: "",
  pathname: "/",
  search: "",
  hash: "",
  origin: "",
  assign: function(_url) {{}},
  replace: function(_url) {{}},
  reload: function() {{}},
  toString: function() {{ return this.href; }}
}};
window.history = {{
  length: 1,
  state: null,
  pushState: function(_state, _title, _url) {{}},
  replaceState: function(_state, _title, _url) {{}},
  back: function() {{}},
  forward: function() {{}},
  go: function(_delta) {{}}
}};
window.screen = {{
  width: 1280,
  height: 800,
  availWidth: 1280,
  availHeight: 800,
  colorDepth: 24,
  pixelDepth: 24
}};
window.devicePixelRatio = 1;
window.scrollX = 0;
window.scrollY = 0;
window.pageXOffset = 0;
window.pageYOffset = 0;
window.scrollTo = function(_x, _y) {{}};
window.scrollBy = function(_x, _y) {{}};
window.scroll = function(_x, _y) {{}};
window.alert = function(_msg) {{}};
window.confirm = function(_msg) {{ return true; }};
window.prompt = function(_msg, _default) {{ return null; }};
window.atob = function(encoded) {{
  // Minimal base64 decode (ASCII subset only)
  var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  var str = ("" + encoded).replace(/[=]/g, "");
  var out = "";
  var bits = 0;
  var collected = 0;
  var i = 0;
  while (i < str.length) {{
    var idx = chars.indexOf(str[i]);
    if (idx >= 0) {{
      bits = (bits * 64) + idx;
      collected = collected + 6;
      if (collected >= 8) {{
        collected = collected - 8;
        var code = (bits >> collected) & 255;
        out = out + String.fromCharCode(code);
        bits = bits & ((1 << collected) - 1);
      }}
    }}
    i = i + 1;
  }}
  return out;
}};
window.btoa = function(str) {{
  var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  var s = "" + str;
  var out = "";
  var i = 0;
  while (i < s.length) {{
    var a = s.charCodeAt(i);
    var b = (i + 1 < s.length) ? s.charCodeAt(i + 1) : 0;
    var c = (i + 2 < s.length) ? s.charCodeAt(i + 2) : 0;
    var triple = (a << 16) | (b << 8) | c;
    out = out + chars[(triple >> 18) & 63];
    out = out + chars[(triple >> 12) & 63];
    out = out + ((i + 1 < s.length) ? chars[(triple >> 6) & 63] : "=");
    out = out + ((i + 2 < s.length) ? chars[triple & 63] : "=");
    i = i + 3;
  }}
  return out;
}};
window.performance = {{
  now: function() {{ return 0; }},
  timing: {{ navigationStart: 0 }}
}};
window.matchMedia = function(_query) {{
  return {{
    matches: false,
    media: _query || "",
    addListener: function(_cb) {{}},
    removeListener: function(_cb) {{}},
    addEventListener: function(_type, _cb) {{}},
    removeEventListener: function(_type, _cb) {{}}
  }};
}};
window.MutationObserver = function MutationObserver(_callback) {{
  this.observe = function(_target, _options) {{}};
  this.disconnect = function() {{}};
  this.takeRecords = function() {{ return []; }};
}};
window.ResizeObserver = function ResizeObserver(_callback) {{
  this.observe = function(_target) {{}};
  this.unobserve = function(_target) {{}};
  this.disconnect = function() {{}};
}};
window.IntersectionObserver = function IntersectionObserver(_callback, _options) {{
  this.observe = function(_target) {{}};
  this.unobserve = function(_target) {{}};
  this.disconnect = function() {{}};
}};
window.getComputedStyle = function(el) {{
  if (!el || !el.__h) return {{ getPropertyValue: function(_n) {{ return ""; }} }};
  return {{
    getPropertyValue: function(name) {{
      var styleText = $bridge_getAttribute(el.__h, "style");
      if (styleText === null) return "";
      var text = ("" + styleText).toLowerCase();
      var needle = ("" + name).toLowerCase();
      var parts = text.split(";");
      var i = 0;
      while (i < parts.length) {{
        var p = parts[i];
        var k = p.indexOf(":");
        if (k > 0) {{
          var key = p.slice(0, k).trim();
          if (key === needle) return p.slice(k + 1).trim();
        }}
        i = i + 1;
      }}
      return "";
    }}
  }};
}};
try {{
  Object.defineProperty(window, "__proto__", {{
    value: __bridgeEventTargetProto,
    writable: true,
    configurable: true
  }});
}} catch (_e4) {{}}
var self = window;
var globalThis = window;
var setTimeout = window.setTimeout;
var clearTimeout = window.clearTimeout;
var setInterval = window.setInterval;
var clearInterval = window.clearInterval;
var requestAnimationFrame = window.requestAnimationFrame;
var cancelAnimationFrame = window.cancelAnimationFrame;
var location = window.location;
var history = window.history;
var navigator = window.navigator;
var screen = window.screen;
var alert = window.alert;
var confirm = window.confirm;
var prompt = window.prompt;
var atob = window.atob;
var btoa = window.btoa;
var MutationObserver = window.MutationObserver;
var ResizeObserver = window.ResizeObserver;
var IntersectionObserver = window.IntersectionObserver;
var performance = window.performance;
var console = {{
  log: function() {{}},
  warn: function() {{}},
  error: function() {{}},
  info: function() {{}},
  debug: function() {{}},
  dir: function() {{}},
  table: function() {{}},
  time: function() {{}},
  timeEnd: function() {{}},
  timeLog: function() {{}},
  assert: function() {{}},
  count: function() {{}},
  countReset: function() {{}},
  group: function() {{}},
  groupCollapsed: function() {{}},
  groupEnd: function() {{}},
  clear: function() {{}},
  trace: function() {{}}
}};
window.console = console;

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
  var ev = new Event(type || "", {{ bubbles: !!bubbles, cancelable: !!cancelable, isTrusted: true }});
  return bridgeDispatchEvent(target, ev);
}}

function __bridgeDispatchHostMouseEvent(handle, type, clientX, clientY, button, bubbles, cancelable) {{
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
  var ev = new MouseEvent(type || "", {{
    bubbles: !!bubbles,
    cancelable: !!cancelable,
    isTrusted: true,
    clientX: +clientX,
    clientY: +clientY,
    button: (button | 0),
    buttons: (type === "mouseup") ? 0 : 1
  }});
  return bridgeDispatchEvent(target, ev);
}}

function __bridgeShouldDispatchHostEvents() {{
  return !!__bridgeHasEventListeners;
}}

function __bridgeDispatchHostKeyboardEvent(type, key, ctrlKey, shiftKey, altKey, metaKey) {{
  var ev = new KeyboardEvent(type || "", {{
    bubbles: true,
    cancelable: true,
    isTrusted: true,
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
  var ev = new Event(type || "", {{ bubbles: false, cancelable: false, isTrusted: true }});
  return bridgeDispatchEvent(target, ev);
}}

// Fire DOMContentLoaded on document
try {{
  bridgeDispatchEvent(document, new Event("DOMContentLoaded", {{ bubbles: true, cancelable: false }}));
}} catch (_eDcl) {{}}
// Fire load on window
try {{
  bridgeDispatchEvent(window, new Event("load", {{ bubbles: false, cancelable: false }}));
}} catch (_eLoad) {{}}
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

let private clickEventTargetNode (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode =
    let rec walk (current: Browser.MutableDom.DomNode) =
        match current.kind with
        | Browser.MutableDom.ElementNode _ -> current
        | _ ->
            match current.parent with
            | Some parent -> walk parent
            | None -> current
    walk node

let shouldDispatchHostEvents () : bool =
    try
        let result = Js.Program.runWithBuiltinAccess "__bridgeShouldDispatchHostEvents()"
        result.IsBool && result.ToBool()
    with ex ->
        eprintfn "[js-bridge] host event dispatch probe error: %s" ex.Message
        true

let dispatchClickToJs
    (bridge: PageJsBridge)
    (targetNode: Browser.MutableDom.DomNode)
    (x: float)
    (y: float)
    (onMutated: unit -> unit)
    : bool option =
    if not (shouldDispatchHostEvents ()) then None
    else
        let eventTarget = clickEventTargetNode targetNode
        let handle = bridge.Handles.GetOrAllocate(eventTarget)
        try
            let xJs = x.ToString("0.###", CultureInfo.InvariantCulture)
            let yJs = y.ToString("0.###", CultureInfo.InvariantCulture)
            let result =
                Js.Program.runWithBuiltinAccess (
                    sprintf "__bridgeDispatchHostMouseEvent(%d, \"click\", %s, %s, 0, true, true)" handle xJs yJs)
            Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
            onMutated ()
            if result.IsBool then Some (result.ToBool()) else Some true
        with ex ->
            eprintfn "[js-bridge] host click dispatch error: %s" ex.Message
            Some true

let dispatchKeyToJs (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) (onMutated: unit -> unit) : bool option =
    if not (shouldDispatchHostEvents ()) then None
    else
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
            onMutated ()
            if result.IsBool then Some (result.ToBool()) else Some true
        with ex ->
            eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
            Some true

let dispatchFocusChangeToJs (bridge: PageJsBridge) (prevHandle: int option) (nextFocus: Browser.MutableDom.DomNode option) (onMutated: unit -> unit) : int option =
    let nextHandle = nextFocus |> Option.map bridge.Handles.GetOrAllocate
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
        onMutated ()
    nextHandle

let dispatchHostEventToJs
    (bridge: PageJsBridge)
    (targetNode: Browser.MutableDom.DomNode)
    (eventType: string)
    (bubbles: bool)
    (cancelable: bool)
    (onMutated: unit -> unit)
    : bool option =
    if not (shouldDispatchHostEvents()) then None
    else
        let handle = bridge.Handles.GetOrAllocate(targetNode)
        try
            let result =
                Js.Program.runWithBuiltinAccess(
                    sprintf "__bridgeDispatchHostEvent(%d, \"%s\", %s, %s)"
                        handle
                        eventType
                        (if bubbles then "true" else "false")
                        (if cancelable then "true" else "false"))
            Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
            onMutated ()
            if result.IsBool then Some (result.ToBool()) else Some true
        with ex ->
            eprintfn "[js-bridge] host %s dispatch error: %s" eventType ex.Message
            Some true

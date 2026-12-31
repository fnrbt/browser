namespace Browser

module DomService =
    let parseHtml = Browser.HtmlParser.parse
    let parseHtmlWithQuirks = Browser.HtmlParser.parseDocumentWithQuirks
    let serializeNode = Browser.MutableDom.serializeNode
    let serializeInnerHtml = Browser.MutableDom.serializeInnerHTML
    let serializeOuterHtml = Browser.MutableDom.serializeOuterHTML
    let parseFragment = Browser.HtmlParser.parseFragment

module ResourceDomService =
    let extractStyleText = Browser.IframeLoader.extractStyleText
    let extractLinkedStylesheets = Browser.IframeLoader.extractLinkedStylesheets

module PageResourceService =
    let resolveDomUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
        let rec walk (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, styles, listeners) ->
                let mutable changed = false
                let mutable newAttrs = attrs
                if tag = "img" then
                    match Map.tryFind "src" attrs with
                    | Some src when Browser.UrlResolver.resolve baseUrl src <> src ->
                        newAttrs <- Map.add "src" (Browser.UrlResolver.resolve baseUrl src) newAttrs
                        changed <- true
                    | _ -> ()
                if tag = "img" || tag = "source" then
                    match Map.tryFind "srcset" newAttrs with
                    | Some ss ->
                        let resolved = Browser.ImageSource.mapSrcsetUrls (Browser.UrlResolver.resolve baseUrl) ss
                        if resolved <> ss then
                            newAttrs <- Map.add "srcset" resolved newAttrs
                            changed <- true
                    | None -> ()
                if tag = "a" then
                    match Map.tryFind "href" attrs with
                    | Some href when not (href.StartsWith("#")) && Browser.UrlResolver.resolve baseUrl href <> href ->
                        newAttrs <- Map.add "href" (Browser.UrlResolver.resolve baseUrl href) newAttrs
                        changed <- true
                    | _ -> ()
                if changed then
                    n.kind <- Browser.MutableDom.ElementNode(tag, newAttrs, styles, listeners)
                for child in n.children do
                    walk child
            | _ -> ()
        walk node

    let resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
        if cssBaseUrl = "" then cssText
        else
            // Token-aware: a url() inside a string (an SVG data URI's url(#id)) is not rewritten;
            // the regex this replaces put quotes inside such a string and ended it early.
            cssText
            |> Browser.CssParser.CssScan.rewriteUrls (Browser.UrlResolver.resolve cssBaseUrl)

    let private isWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\f'

    let parseImportPrelude (prelude: string) : Browser.CssParser.ImportLayer option * string option =
        let text = prelude.Trim()
        if text = "" then
            None, None
        else
            let layer, media =
                if text.StartsWith("layer", System.StringComparison.Ordinal)
                   && (text.Length = 5 || isWs text.[5] || text.[5] = '(') then
                    let mutable i = 5
                    while i < text.Length && isWs text.[i] do i <- i + 1
                    if i < text.Length && text.[i] = '(' then
                        let closeIdx = text.IndexOf(')', i + 1)
                        if closeIdx > i then
                            let name = text.Substring(i + 1, closeIdx - i - 1).Trim()
                            let layer =
                                if name = "" then Browser.CssParser.AnonymousImportLayer
                                else Browser.CssParser.NamedImportLayer name
                            Some layer, text.Substring(closeIdx + 1).Trim()
                        else
                            None, text
                    else
                        Some Browser.CssParser.AnonymousImportLayer, text.Substring(i).Trim()
                else
                    None, text
            layer, if media = "" then None else Some media

    let wrapImportedCss (layer: Browser.CssParser.ImportLayer option) (mediaQuery: string option) (css: string) : string =
        let layered =
            match layer with
            | Some (Browser.CssParser.NamedImportLayer name) -> sprintf "@layer %s {\n%s\n}" name css
            | Some Browser.CssParser.AnonymousImportLayer -> sprintf "@layer {\n%s\n}" css
            | None -> css
        match mediaQuery with
        | Some media when media.Trim() <> "" -> sprintf "@media %s {\n%s\n}" (media.Trim()) layered
        | _ -> layered

    /// Scan for `@import (url(...) | "..." | '...') <prelude>;` without Regex.
    let private tryMatchImport (text: string) (startFrom: int) : (int * int * string * string) option =
        let mutable search = startFrom
        let mutable found : (int * int * string * string) option = None
        while found.IsNone && search < text.Length do
            let idx = text.IndexOf("@import", search, System.StringComparison.Ordinal)
            if idx < 0 then
                search <- text.Length
            else
                let mutable i = idx + 7
                if i < text.Length && isWs text.[i] then
                    while i < text.Length && isWs text.[i] do i <- i + 1
                    let urlOpt =
                        if i + 4 <= text.Length && text.Substring(i, 4) = "url(" then
                            let mutable p = i + 4
                            while p < text.Length && isWs text.[p] do p <- p + 1
                            let mutable quote = '\000'
                            if p < text.Length && (text.[p] = '"' || text.[p] = '\'') then
                                quote <- text.[p]
                                p <- p + 1
                            let uStart = p
                            let mutable ok = true
                            while p < text.Length && ok do
                                let ch = text.[p]
                                if quote <> '\000' then
                                    if ch = quote then ok <- false
                                    else p <- p + 1
                                elif ch = ')' || ch = '"' || ch = '\'' then ok <- false
                                else p <- p + 1
                            let uEnd = p
                            let url = text.Substring(uStart, uEnd - uStart).Trim()
                            if quote <> '\000' && p < text.Length && text.[p] = quote then p <- p + 1
                            while p < text.Length && isWs text.[p] do p <- p + 1
                            if url <> "" && p < text.Length && text.[p] = ')' then Some (url, p + 1) else None
                        elif i < text.Length && (text.[i] = '"' || text.[i] = '\'') then
                            let quote = text.[i]
                            let uStart = i + 1
                            let qEnd = text.IndexOf(quote, uStart)
                            if qEnd > uStart then
                                Some (text.Substring(uStart, qEnd - uStart).Trim(), qEnd + 1)
                            else None
                        else None
                    match urlOpt with
                    | Some (url, afterUrl) ->
                        let mutable p = afterUrl
                        while p < text.Length && isWs text.[p] do p <- p + 1
                        let semi = text.IndexOf(';', p)
                        if semi >= p then
                            let prelude = text.Substring(p, semi - p)
                            found <- Some (idx, semi + 1 - idx, url, prelude)
                        else
                            search <- idx + 7
                    | None ->
                        search <- idx + 7
                else
                    search <- idx + 7
        found

    let inlineCssImports (fetchString: string -> string) (cssText: string) (baseUrl: string) : string =
        let rec resolveImports (text: string) (currentBaseUrl: string) (depth: int) =
            if depth > 3 then text
            else
                let mutable result = text
                let mutable pos = 0
                let mutable next = tryMatchImport result pos
                while next.IsSome do
                    let idx, len, url, prelude = next.Value
                    // CSS Cascade §3.1: an @import with a media query applies the
                    // imported sheet only when the query matches. Wrap the inlined
                    // CSS in @media <query> { … } and let the existing media-rule
                    // evaluation gate it (so `print`, `(prefers-color-scheme: dark)`,
                    // width conditions, etc. are all honored rather than always-on).
                    let importLayer, mediaQuery = parseImportPrelude prelude
                    let imported =
                        let resolvedUrl = Browser.UrlResolver.resolve currentBaseUrl url
                        let css =
                            try
                                let css = fetchString resolvedUrl
                                resolveImports css resolvedUrl (depth + 1)
                            with _ -> ""
                        if css = "" then css
                        else wrapImportedCss importLayer mediaQuery css
                    result <- result.Substring(0, idx) + imported + result.Substring(idx + len)
                    pos <- idx + imported.Length
                    next <- tryMatchImport result pos
                result
        resolveImports cssText baseUrl 0

module MutableDomService =
    let createFactory = Browser.MutableDom.createFactory
    let getElementById = Browser.MutableDom.getElementById
    let createElement = Browser.MutableDom.createElement
    let createText = Browser.MutableDom.createText
    let createComment = Browser.MutableDom.createComment
    let createShadowRoot = Browser.MutableDom.createShadowRoot
    let contains = Browser.MutableDom.contains
    let getNextSibling = Browser.MutableDom.getNextSibling
    let getPreviousSibling = Browser.MutableDom.getPreviousSibling
    let setAttribute = Browser.MutableDom.setAttribute
    let removeAttribute = Browser.MutableDom.removeAttribute
    let getAttribute = Browser.MutableDom.getAttribute
    let hasClass = Browser.MutableDom.hasClass
    let getTextContent = Browser.MutableDom.getTextContent
    let fromDomNode = Browser.MutableDom.fromDomNode
    let appendChild = Browser.MutableDom.appendChild
    let insertBefore = Browser.MutableDom.insertBefore
    let cloneNode = Browser.MutableDom.cloneNode

module FormDomService =
    let isFocusableNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) ->
            tag.Equals("input", System.StringComparison.OrdinalIgnoreCase)
            || tag.Equals("button", System.StringComparison.OrdinalIgnoreCase)
            || tag.Equals("textarea", System.StringComparison.OrdinalIgnoreCase)
            || tag.Equals("select", System.StringComparison.OrdinalIgnoreCase)
            || attrs.ContainsKey("tabindex")
        | _ -> false

    let isTextInputNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("input", System.StringComparison.OrdinalIgnoreCase) ->
            let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
            inputType = "text" || inputType = "password" || inputType = ""
        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("textarea", System.StringComparison.OrdinalIgnoreCase) ->
            true
        | _ -> false

    let isCheckboxNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("input", System.StringComparison.OrdinalIgnoreCase) ->
            let inputType = attrs.TryFind "type" |> Option.defaultValue "" |> fun t -> t.ToLowerInvariant()
            inputType = "checkbox"
        | _ -> false

    let isRadioNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("input", System.StringComparison.OrdinalIgnoreCase) ->
            let inputType = attrs.TryFind "type" |> Option.defaultValue "" |> fun t -> t.ToLowerInvariant()
            inputType = "radio"
        | _ -> false

    let isSubmitButtonNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("input", System.StringComparison.OrdinalIgnoreCase) ->
            let inputType = attrs.TryFind "type" |> Option.defaultValue "" |> fun t -> t.ToLowerInvariant()
            inputType = "submit"
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("button", System.StringComparison.OrdinalIgnoreCase) ->
            let btnType = attrs.TryFind "type" |> Option.defaultValue "submit" |> fun t -> t.ToLowerInvariant()
            btnType = "submit" || btnType = ""
        | _ -> false

    let isSelectNode (node: Browser.MutableDom.DomNode) : bool =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, _, _, _) -> tag.Equals("select", System.StringComparison.OrdinalIgnoreCase)
        | _ -> false

    let isDisabledNode (node: Browser.MutableDom.DomNode) : bool =
        Browser.MutableDom.getAttribute node "disabled" |> Option.isSome

    let isReadonlyNode (node: Browser.MutableDom.DomNode) : bool =
        Browser.MutableDom.getAttribute node "readonly" |> Option.isSome

    let collectFocusableNodes (root: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode list =
        let results = ResizeArray<Browser.MutableDom.DomNode>()
        let rec walk (node: Browser.MutableDom.DomNode) =
            if isFocusableNode node && not (isDisabledNode node) then
                results.Add(node)
            for child in node.children do walk child
        walk root
        results |> Seq.toList

    let rec findParentForm (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("form", System.StringComparison.OrdinalIgnoreCase) ->
            Some node
        | _ ->
            match node.parent with
            | Some p -> findParentForm p
            | None -> None

    let rec findLabelForAttr (node: Browser.MutableDom.DomNode) : string option =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("label", System.StringComparison.OrdinalIgnoreCase) ->
            attrs.TryFind "for"
        | _ ->
            match node.parent with
            | Some p -> findLabelForAttr p
            | None -> None

    let getSelectOptions (node: Browser.MutableDom.DomNode) : (string * string * bool) list =
        let results = ResizeArray<string * string * bool>()
        let rec walk (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("option", System.StringComparison.OrdinalIgnoreCase) ->
                let value = attrs.TryFind "value" |> Option.defaultValue (Browser.MutableDom.getTextContent n)
                let text = Browser.MutableDom.getTextContent n
                let selected = attrs.ContainsKey "selected"
                results.Add(value, text, selected)
            | _ -> ()
            for child in n.children do walk child
        walk node
        results |> Seq.toList

    let collectFormData (formValues: Map<Browser.MutableDom.NodeId, string>) (formNode: Browser.MutableDom.DomNode) : (string * string) list =
        let results = ResizeArray<string * string>()
        let rec walk (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode (tag, attrs, _, _) ->
                let tagL = tag.ToLowerInvariant()
                match attrs.TryFind "name" with
                | Some name when name.Length > 0 ->
                    if tagL = "input" then
                        let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                        if inputType = "checkbox" || inputType = "radio" then
                            let isChecked =
                                match Map.tryFind node.id formValues with
                                | Some v -> v = "true"
                                | None -> attrs.ContainsKey "checked"
                            if isChecked then
                                let value = attrs.TryFind "value" |> Option.defaultValue "on"
                                results.Add(name, value)
                        elif inputType = "hidden" || inputType = "text" || inputType = "password" || inputType = "" || inputType = "email" || inputType = "number" || inputType = "tel" || inputType = "url" || inputType = "search" then
                            let value =
                                match Map.tryFind node.id formValues with
                                | Some v -> v
                                | None -> attrs.TryFind "value" |> Option.defaultValue ""
                            results.Add(name, value)
                    elif tagL = "textarea" then
                        let value =
                            match Map.tryFind node.id formValues with
                            | Some v -> v
                            | None -> attrs.TryFind "value" |> Option.defaultValue ""
                        results.Add(name, value)
                    elif tagL = "select" then
                        let value =
                            match Map.tryFind node.id formValues with
                            | Some v -> v
                            | None -> attrs.TryFind "value" |> Option.defaultValue ""
                        results.Add(name, value)
                | _ -> ()
            | _ -> ()
            for child in node.children do walk child
        walk formNode
        results |> Seq.toList

    let collectRadioGroupPeerIds (root: Browser.MutableDom.DomNode) (clickedNode: Browser.MutableDom.DomNode) : Browser.MutableDom.NodeId list =
        let nameOpt =
            match clickedNode.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) -> attrs.TryFind "name"
            | _ -> None
        match nameOpt with
        | None -> []
        | Some name ->
            let results = ResizeArray<Browser.MutableDom.NodeId>()
            let rec walk (node: Browser.MutableDom.DomNode) =
                if isRadioNode node then
                    let attrs =
                        match node.kind with
                        | Browser.MutableDom.ElementNode (_, attrs, _, _) -> attrs
                        | _ -> Map.empty
                    if attrs.TryFind "name" = Some name && node.id <> clickedNode.id then
                        results.Add(node.id)
                for child in node.children do walk child
            walk root
            results |> Seq.toList

module FormStateService =
    type Submission =
        { Method: string
          ResolvedAction: string
          EncodedBody: string
          NavigateUrl: string option
          Headers: (string * string) list
          Body: string option }

    let getFormValue
        (formValues: Map<Browser.MutableDom.NodeId, string>)
        (getNodeById: Browser.MutableDom.NodeId -> Browser.MutableDom.DomNode option)
        (nodeId: Browser.MutableDom.NodeId)
        : string =
        match Map.tryFind nodeId formValues with
        | Some value -> value
        | None ->
            match getNodeById nodeId with
            | Some node -> Browser.MutableDom.getAttribute node "value" |> Option.defaultValue ""
            | None -> ""

    let setFormValue (formValues: Map<Browser.MutableDom.NodeId, string>) (nodeId: Browser.MutableDom.NodeId) (value: string) =
        Map.add nodeId value formValues

    let setCheckboxValue (formValues: Map<Browser.MutableDom.NodeId, string>) (nodeId: Browser.MutableDom.NodeId) (checked': bool) =
        Map.add nodeId (if checked' then "true" else "false") formValues

    let getCheckboxChecked (formValues: Map<Browser.MutableDom.NodeId, string>) (node: Browser.MutableDom.DomNode) : bool =
        match Map.tryFind node.id formValues with
        | Some v -> v = "true"
        | None -> Browser.MutableDom.getAttribute node "checked" |> Option.isSome

    let resetFormValues (formValues: Map<Browser.MutableDom.NodeId, string>) (formNode: Browser.MutableDom.DomNode) =
        let mutable next = formValues
        let rec walk (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode (tag, _, _, _) ->
                let tagL = tag.ToLowerInvariant()
                if tagL = "input" || tagL = "textarea" || tagL = "select" then
                    next <- Map.remove node.id next
            | _ -> ()
            for child in node.children do walk child
        walk formNode
        next

    let buildSubmission
        (formValues: Map<Browser.MutableDom.NodeId, string>)
        (currentUrl: string)
        (formNode: Browser.MutableDom.DomNode)
        : Submission =
        let data = FormDomService.collectFormData formValues formNode
        let action =
            match Browser.MutableDom.getAttribute formNode "action" with
            | Some a -> a
            | None -> currentUrl
        let httpMethod =
            (Browser.MutableDom.getAttribute formNode "method" |> Option.defaultValue "GET").ToUpperInvariant()
        let resolvedAction = Browser.UrlResolver.resolve currentUrl action
        let encoded =
            data
            |> List.map (fun (k, v) -> System.Uri.EscapeDataString(k) + "=" + System.Uri.EscapeDataString(v))
            |> String.concat "&"
        if httpMethod = "POST" then
            { Method = "POST"
              ResolvedAction = resolvedAction
              EncodedBody = encoded
              NavigateUrl = None
              Headers = [ ("Content-Type", "application/x-www-form-urlencoded") ]
              Body = Some encoded }
        else
            let sep = if resolvedAction.Contains("?") then "&" else "?"
            let url = if encoded.Length > 0 then resolvedAction + sep + encoded else resolvedAction
            { Method = "GET"
              ResolvedAction = resolvedAction
              EncodedBody = encoded
              NavigateUrl = Some url
              Headers = []
              Body = None }

module InteractionService =
    type TextEditAction =
        | NoEdit
        | MoveCaret of int
        | ReplaceValue of string * int
        | Submit

    let nearestCaretIndex (displayText: string) (relativeX: float) (measurePrefix: string -> float) : int =
        let mutable best = 0
        let mutable bestDist = System.Double.MaxValue
        for i = 0 to displayText.Length do
            let prefix = displayText.Substring(0, i)
            let px = measurePrefix prefix
            let dist = abs (px - relativeX)
            if dist < bestDist then
                best <- i
                bestDist <- dist
        best

    let applyTextEdit (key: string) (isReadonly: bool) (value: string) (caretPos: int) (ctrlDown: bool) : TextEditAction =
        match key with
        | "Backspace" when caretPos > 0 && not isReadonly ->
            ReplaceValue (value.Substring(0, caretPos - 1) + value.Substring(caretPos), caretPos - 1)
        | "Delete" when caretPos < value.Length && not isReadonly ->
            ReplaceValue (value.Substring(0, caretPos) + value.Substring(caretPos + 1), caretPos)
        | "ArrowLeft" ->
            MoveCaret (max 0 (caretPos - 1))
        | "ArrowRight" ->
            MoveCaret (min value.Length (caretPos + 1))
        | "Home" ->
            MoveCaret 0
        | "End" ->
            MoveCaret value.Length
        | "Enter" when not isReadonly ->
            Submit
        | _ when key.Length = 1 && not ctrlDown && not isReadonly ->
            ReplaceValue (value.Substring(0, caretPos) + key + value.Substring(caretPos), caretPos + key.Length)
        | _ ->
            NoEdit

    let nextFocusTarget
        (shiftDown: bool)
        (currentId: Browser.MutableDom.NodeId option)
        (focusables: Browser.MutableDom.DomNode list)
        : Browser.MutableDom.DomNode option =
        if focusables.IsEmpty then None
        else
            let currentIdx =
                currentId
                |> Option.bind (fun id -> focusables |> List.tryFindIndex (fun n -> n.id = id))
            let nextIdx =
                if shiftDown then
                    match currentIdx with
                    | Some i -> (i - 1 + focusables.Length) % focusables.Length
                    | None -> focusables.Length - 1
                else
                    match currentIdx with
                    | Some i -> (i + 1) % focusables.Length
                    | None -> 0
            Some focusables.[nextIdx]

    let nextSelectOption
        (currentValue: string option)
        (options: (string * string * bool) list)
        : (string * string) option =
        if options.IsEmpty then None
        else
            let currentIdx =
                match currentValue with
                | Some value -> options |> List.tryFindIndex (fun (v, _, _) -> v = value) |> Option.defaultValue -1
                | None -> -1
            let nextIdx = (currentIdx + 1) % options.Length
            let (nextValue, nextText, _) = options.[nextIdx]
            Some (nextValue, nextText)

module QueryService =
    let querySelector = Browser.Query.querySelector
    let querySelectorAll = Browser.Query.querySelectorAll
    let getElementsByClassName = Browser.Query.getElementsByClassName
    let getElementsByTagName = Browser.Query.getElementsByTagName
    let matches = Browser.Query.matches

module StyleService =
    let userAgentCss = Browser.UserAgentCss.css
    let parseColorValue = Browser.CssParser.parseColorValue
    let parseStylesheet = Browser.CssParser.parse
    let defaultsContext = Browser.Units.Context.defaults
    let computeElementStyle ctx stylesheet elem parentComputed interactiveState =
        Browser.Cascade.computeElementStyle ctx stylesheet elem parentComputed interactiveState None None
    let valueToString = Browser.Cascade.valueToString
    let valueToStyle = Browser.Cascade.valueToStyle
    let evaluateMediaQuery = Browser.Cascade.evaluateMediaQuery
    let extractImports = Browser.Cascade.extractImports
    let extractImportRules = Browser.Cascade.extractImportRules
    let extractFontFaces = Browser.Cascade.extractFontFaces
    let extractFontUrl = Browser.Cascade.extractFontUrl
    let extractKeyframes = Browser.Cascade.extractKeyframes
    let flattenRules = Browser.Cascade.flattenRules
    let indexStylesheet = Browser.Cascade.indexStylesheet

module AdblockService =
    let inferResourceType = Browser.AdblockEngine.inferResourceType
    let shouldBlock = Browser.AdblockEngine.shouldBlock
    let cosmeticStylesheet = Browser.AdblockEngine.cosmeticStylesheet
    let loadDefault = Browser.AdblockEngine.loadDefault
    let loadFromString = Browser.AdblockEngine.loadFromString

module SelectionService =
    let setDomRoot = Browser.Selection.setDomRoot
    let focusedEditableId () = Browser.Selection.focusedEditableId
    let getCaretPosition () = Browser.Selection.getCaretPosition()
    let setEditFocus = Browser.Selection.setEditFocus
    let makeTextPosition nodeId charOffset : Browser.Selection.TextPosition =
        { Browser.Selection.NodeId = nodeId; CharOffset = charOffset }
    let startSelection = Browser.Selection.startSelection
    let endSelection () = Browser.Selection.endSelection ()
    let clearSelection () = Browser.Selection.clearSelection ()
    let clearEditFocus () = Browser.Selection.clearEditFocus ()
    let hasEditFocus () = Browser.Selection.hasEditFocus ()

module UrlService =
    let isAbsoluteUrl = Browser.UrlResolver.isAbsoluteUrl
    let resolve = Browser.UrlResolver.resolve
    let isHttpUrl = Browser.UrlResolver.isHttpUrl

module InteractiveService =
    let registerNode = Browser.Interactive.registerNode
    let clearRegistry () = Browser.Interactive.clearRegistry ()
    let getNodeById = Browser.Interactive.getNodeById
    let hitTest = Browser.Interactive.hitTest
    let updateHoverState = Browser.Interactive.updateHoverState

module NetworkService =
    let fetchString = Browser.HttpFetch.fetchString
    let fetchBytesWithContentType = Browser.HttpFetch.fetchBytesWithContentType
    let fetchBytesWithContentTypeAndEffectiveUrl = Browser.HttpFetch.fetchBytesWithContentTypeAndEffectiveUrl
    let fetchDocument = Browser.HttpFetch.fetchDocument
    let fetchBytesWithOptions = Browser.HttpFetch.fetchBytesWithOptions
    let fetchBytesWithBinaryBody = Browser.HttpFetch.fetchBytesWithBinaryBody
    let fetchByteSegmentsWithOptions = Browser.HttpFetch.fetchByteSegmentsWithOptions
    let fetchByteSegmentsWithAbstractMessage = Browser.HttpFetch.fetchByteSegmentsWithAbstractMessage
    let fetchByteSegmentsWithAbstractMessageResolved = Browser.HttpFetch.fetchByteSegmentsWithAbstractMessageResolved
    let fetchByteSegmentsWithContentType = Browser.HttpFetch.fetchByteSegmentsWithContentType
    let fetchByteSegmentsWithEffectiveUrl = Browser.HttpFetch.fetchByteSegmentsWithEffectiveUrl
    let fetchWithOptions = Browser.HttpFetch.fetchWithOptions
    let setCookieJar jar = Browser.HttpFetch.setCookieJar jar
    let documentCookies url = Browser.HttpFetch.documentCookies url
    let setDocumentCookie url text = Browser.HttpFetch.setDocumentCookie url text
    let getProxyConfig () = Browser.HttpFetch.proxyConfig
    let setProxyConfig cfg = Browser.HttpFetch.proxyConfig <- cfg
    let resetHttpClient () = Browser.HttpFetch.resetHttpClient()

module LayoutService =
    let createStats = Browser.IncrementalLayout.createStats
    let setAnimStyleOverrides = Browser.IncrementalLayout.setAnimStyleOverrides
    let layoutRoot = Browser.IncrementalLayout.layoutRoot
    let layoutRootOptimized = Browser.IncrementalLayout.layoutRootOptimized
    let layoutIncremental = Browser.IncrementalLayout.layoutIncremental

module RenderService =
    let setStyleOverrides = Browser.Paint.setStyleOverrides
    let setFormValues = Browser.Paint.setFormValues
    let setCanvasFramebuffers = Browser.ImageHandles.setCanvasFramebuffers
    let setVideoFramebuffers = Browser.ImageHandles.setVideoFramebuffers
    let setViewportPaintContext = Browser.Paint.setViewportPaintContext
    let paint = Browser.Paint.paint
    let translate = Browser.RendererBackend.translate
    let translateAt = Browser.RendererBackend.translateAt
    let translateScrollable = Browser.RendererBackend.translateScrollable
    let translateScrollableWithPrev = Browser.RendererBackend.translateScrollableWithPrev
    let translateScrollableFromCmdBuf = Browser.RendererBackend.translateScrollableFromCmdBuf
    let translateScrollableFromCmdBufWithPrev = Browser.RendererBackend.translateScrollableFromCmdBufWithPrev
    let scrollableStats = Browser.RendererBackend.scrollableStats
    let resolveScroll = Browser.RendererBackend.resolveScroll
    let resolveForComposition = Browser.RendererBackend.resolveForComposition
    let prepareRasterImages = Browser.RendererBackend.prepareRasterImages
    /// A web font loaded on a background thread: registered at the next settle.
    let registerWebFont = Browser.FontCache.queueWebFont
    let measureTextForStyle = Browser.TextMetrics.measureTextForStyle

module FontService =
    let clearCache () = Browser.FontCache.clearCache()
    let registerWebFont = Browser.FontCache.registerWebFont
    let getFontForRendering = Browser.FontCache.getFontForRendering

module TransitionService =
    let buildStyleOverrides = Browser.Transition.buildStyleOverrides
    let buildStyleOverridesWithScroll = Browser.Transition.buildStyleOverridesWithScroll
    /// Construct a scroll context from scroll offsets and content/viewport sizes.
    let scrollCtx scrollY contentHeight viewportH scrollX contentWidth viewportW : Browser.Transition.ScrollProgressCtx =
        { ScrollY = scrollY
          MaxScrollY = max 0.0 (contentHeight - viewportH)
          ScrollX = scrollX
          MaxScrollX = max 0.0 (contentWidth - viewportW)
          ViewportH = viewportH }

module ImageService =
    let setImageFilter filter = Browser.ImageLoader.imageFilter <- filter
    let setSyncMode sync = Browser.ImageLoader.syncMode <- sync

module VideoService =
    let getFramebuffers = Platform.VideoDecode.getFramebuffers
    let hasDecodedFrame = Platform.VideoDecode.hasDecodedFrame

module SelectionUiService =
    let startSelectionAt nodeId charOffset =
        Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = charOffset }

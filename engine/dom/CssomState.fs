/// Shared state and indexed access for CSSOM sheets and their live lists.
module Browser.DomBindings.CssomState

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

[<SharedJsObject>]
type RuleList = { Sheet: InlineCssSheet }

[<SharedJsObject>]
type StyleSheetListState = { Document: DomNode }

[<SharedJsObject>]
type RuleState = {
    mutable Current: InlineCssRule
    mutable StyleProxy: JsValue
}

let sheetValue (sheet: InlineCssSheet) = JsInterop.ofShared sheet

let private reflect (realm: Binding.Realm) (name: string) (args: JsValue list) =
    Binding.callMethod (JsInterop.get realm.Global "Reflect") name args

let private ruleValue (rule: InlineCssRule) =
    match rule.Value with
    | Some value -> unbox<JsValue> value
    | None ->
        let value = JsInterop.ofShared rule
        let protoName = if rule.Kind = 1 then "CSSStyleRule" else "CSSRule"
        Binding.setPrototype (world ()).Realm value (prototypeNamed protoName)
        rule.Value <- Some (box value)
        value

let private tryRuleState (rule: InlineCssRule) : RuleState option =
    match rule.Value with
    | None -> None
    | Some value ->
        let w = world ()
        JsInterop.tryShared<RuleState> (reflect w.Realm "get" [ unbox<JsValue> value; w.RuleStateKey ])

let currentRule (rule: InlineCssRule) : InlineCssRule =
    match tryRuleState rule with
    | Some state -> state.Current
    | None -> rule

let private ensureRuleState (rule: InlineCssRule) : RuleState =
    match tryRuleState rule with
    | Some state -> state
    | None ->
        let value = ruleValue rule
        let w = world ()
        let state = { Current = rule; StyleProxy = JsInterop.undefined () }
        Binding.defineValueKey w.Realm value w.RuleStateKey (JsInterop.ofShared state) false false true
        state

let private updateRuleSource (state: RuleState) (newSource: string) =
    let prev = state.Current
    if prev.Source <> newSource then
        let updated = { prev with Source = newSource }
        state.Current <- updated
        match updated.Sheet with
        | Some sheet ->
            let rules = sheet.Rules
            let mutable i = 0
            let mutable replaced = false
            while not replaced && i < rules.Count do
                if obj.ReferenceEquals(rules.[i], prev) then
                    rules.[i] <- updated
                    replaced <- true
                i <- i + 1
            sheet.Text <- None
            inlineSheetChanged sheet
        | None -> ()

let ruleAt (state: RuleList) (index: int64) =
    let rules = state.Sheet.Rules
    if index < int64 rules.Count then ruleValue rules.[int index] else JsInterop.nullValue ()

let private indexOf (key: JsValue) =
    if JsInterop.valueKind key = 4 then
        let number = JsInterop.toNumber key
        if number >= 0.0 && number < 4294967295.0 && System.Math.Floor number = number then int64 number else -1L
    elif JsInterop.valueKind key <> 5 then -1L
    else
        let text = JsInterop.toString key
        match System.Int64.TryParse text with
        | true, index when index >= 0L && index < 4294967295L && string index = text -> index
        | _ -> -1L

let private makeIndexedListTraps (realm: Binding.Realm) (key: JsValue) (countOf: JsValue -> int) (itemAt: JsValue -> int64 -> JsValue) =
    let traps = JsInterop.newObject ()
    JsInterop.set traps "get" (JsInterop.export3 "get" 3 (fun handler _ target property receiver ->
        if JsInterop.strictEquals property key then handler
        else
            let index = indexOf property
            if index < 0L then reflect realm "get" [ target; property; receiver ]
            else
                let count = countOf handler
                if index < int64 count then itemAt handler index else JsInterop.undefined ()))
    JsInterop.set traps "has" (JsInterop.export2 "has" 2 (fun handler _ target property ->
        let index = indexOf property
        if index < 0L then reflect realm "has" [ target; property ]
        else JsInterop.ofBoolean (index < int64 (countOf handler))))
    JsInterop.set traps "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun handler _ target property ->
        let index = indexOf property
        if index < 0L then reflect realm "getOwnPropertyDescriptor" [ target; property ]
        else
            let count = countOf handler
            if index >= int64 count then JsInterop.undefined ()
            else
                let descriptor = JsInterop.newObject ()
                JsInterop.set descriptor "value" (itemAt handler index)
                JsInterop.set descriptor "writable" (JsInterop.ofBoolean false)
                JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
                JsInterop.set descriptor "configurable" (JsInterop.ofBoolean true)
                descriptor))
    JsInterop.set traps "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun handler _ target ->
        let count = countOf handler
        let own = reflect realm "ownKeys" [ target ]
        let ownCount = JsInterop.arrayLength own
        let keys = JsInterop.newArray (count + ownCount)
        for i in 0 .. count - 1 do JsInterop.setIndex keys i (JsInterop.ofString (string i))
        for i in 0 .. ownCount - 1 do JsInterop.setIndex keys (count + i) (JsInterop.getIndex own i)
        keys))
    JsInterop.set traps "set" (JsInterop.export4 "set" 4 (fun _ _ target property value receiver ->
        if indexOf property >= 0L then JsInterop.ofBoolean false
        else reflect realm "set" [ target; property; value; receiver ]))
    JsInterop.set traps "defineProperty" (JsInterop.export3 "defineProperty" 3 (fun _ _ target property descriptor ->
        if indexOf property >= 0L then JsInterop.ofBoolean false
        else reflect realm "defineProperty" [ target; property; descriptor ]))
    JsInterop.set traps "deleteProperty" (JsInterop.export2 "deleteProperty" 2 (fun handler _ target property ->
        let index = indexOf property
        if index < 0L then reflect realm "deleteProperty" [ target; property ]
        else JsInterop.ofBoolean (index >= int64 (countOf handler))))
    JsInterop.set traps "preventExtensions" (JsInterop.export0 "preventExtensions" 1 (fun _ _ -> JsInterop.ofBoolean false))
    traps

let private ruleHandlerState handler = (JsInterop.tryShared<RuleList> handler).Value

let listState (value: JsValue) =
    if JsInterop.valueKind value < 6 then None
    else
        let w = world ()
        JsInterop.tryShared<RuleList> (reflect w.Realm "get" [ value; w.CollectionKey ])

let ruleList (sheet: InlineCssSheet) =
    match sheet.RuleList with
    | Some value -> unbox<JsValue> value
    | None ->
        let w = world ()
        if Binding.isUndefined w.CssRuleListTraps then
            w.CssRuleListTraps <-
                makeIndexedListTraps w.Realm w.CollectionKey
                    (fun h -> (ruleHandlerState h).Sheet.Rules.Count)
                    (fun h idx -> ruleAt (ruleHandlerState h) idx)
        let handler = JsInterop.ofShared ({ Sheet = sheet }: RuleList)
        Binding.setPrototype w.Realm handler w.CssRuleListTraps
        let target = Binding.callMethod w.Realm.ObjectCtor "create" [ prototypeNamed "CSSRuleList" ]
        let proxy = Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]
        sheet.RuleList <- Some (box proxy)
        proxy

let inlineSheet (node: DomNode) =
    if not (isConnected node) || not (isCssStyleElement node) then JsInterop.nullValue ()
    else
        match node.inlineSheet with
        | Some sheet -> sheetValue sheet
        | None ->
            let source = styleElementSource node
            let sheet =
                { Owner = Some node; ConstructorDocument = None; Media = None; Adopters = Map.empty
                  Rules = ResizeArray<InlineCssRule>(); RuleList = None; Text = Some source; Disabled = false }
            if source <> "" then
                let owner = Some sheet
                for text, kind in CssParser.cssomRuleSources source do
                    sheet.Rules.Add { Source = text; Kind = kind; Sheet = owner; Value = None }
            let value = sheetValue sheet
            Binding.setPrototype (world ()).Realm value (prototypeNamed "CSSStyleSheet")
            attachInlineSheet node sheet
            value

let private collectSheets (doc: DomNode) : ResizeArray<JsValue> =
    let sheets = ResizeArray<JsValue>()
    let rec walk (node: DomNode) =
        if nodeKind node = 1 && isHtmlElement node && localNameOf node = "template" then ()
        else
            if isCssStyleElement node then
                let s = inlineSheet node
                if not (JsInterop.isNullOrUndefined s) then sheets.Add s
            for child in node.children do walk child
    walk doc
    sheets

let private sheetListHandlerState handler = (JsInterop.tryShared<StyleSheetListState> handler).Value

let styleSheetListState (value: JsValue) =
    if JsInterop.valueKind value < 6 then None
    else
        let w = world ()
        JsInterop.tryShared<StyleSheetListState> (reflect w.Realm "get" [ value; w.CollectionKey ])

let styleSheetListLength (state: StyleSheetListState) : int64 =
    int64 (collectSheets state.Document).Count

let styleSheetListItem (state: StyleSheetListState) (index: int64) : JsValue =
    let sheets = collectSheets state.Document
    if index >= 0L && index < int64 sheets.Count then sheets.[int index]
    else JsInterop.nullValue ()

let styleSheetList (doc: DomNode) : JsValue =
    let state = nodeState doc
    match state.StyleSheetList with
    | Some list -> list
    | None ->
        let w = world ()
        if Binding.isUndefined w.StyleSheetListTraps then
            w.StyleSheetListTraps <-
                makeIndexedListTraps w.Realm w.CollectionKey
                    (fun h -> (collectSheets (sheetListHandlerState h).Document).Count)
                    (fun h idx ->
                        let sheets = collectSheets (sheetListHandlerState h).Document
                        if idx >= 0L && idx < int64 sheets.Count then sheets.[int idx] else JsInterop.nullValue ())
        let handler = JsInterop.ofShared ({ Document = doc }: StyleSheetListState)
        Binding.setPrototype w.Realm handler w.StyleSheetListTraps
        let target = Binding.callMethod w.Realm.ObjectCtor "create" [ prototypeNamed "StyleSheetList" ]
        let proxy = Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]
        state.StyleSheetList <- Some proxy
        proxy

// WebIDL ObservableArray<CSSStyleSheet>. A real Array target supplies ordinary
// reads, iteration, descriptors and enumeration. The mutation traps maintain
// the dense, ordered rendering list, including repeated occurrences.
let private sheetArgument value =
    match JsInterop.tryShared<InlineCssSheet> value with
    | Some sheet -> sheet
    | None -> Binding.typeError<InlineCssSheet> "The value is not a CSSStyleSheet."

let private checkAdoption (root: DomNode) (sheet: InlineCssSheet) =
    match sheet.ConstructorDocument with
    | Some document when obj.ReferenceEquals(document, documentOf root) -> ()
    | _ -> Binding.throwDomException<unit> "NotAllowedError" "The stylesheet must be constructed in this document."

let private truncateSheets (state: AdoptedSheets) count =
    if count < state.Sheets.Count then
        changingAdoptedSheets state
        while state.Sheets.Count > count do state.Sheets.RemoveAt(state.Sheets.Count - 1)
        JsInterop.set (unbox<JsValue> state.Target) "length" (JsInterop.ofInt count)

let private setSheetProperty (state: AdoptedSheets) index value =
    if index < 0L then
        let length = Binding.toUnsignedLong value
        if float length <> JsInterop.toNumber value then
            let realm = (world ()).Realm
            JsInterop.throwValue<unit> (Binding.construct realm (JsInterop.get realm.Global "RangeError")
                                            [ JsInterop.ofString "Invalid array length" ])
        if length > int64 state.Sheets.Count then false
        else
            truncateSheets state (int length)
            true
    elif index > int64 state.Sheets.Count then false
    else
        let sheet = sheetArgument value
        checkAdoption state.Root sheet
        let i = int index
        if i = state.Sheets.Count || not (obj.ReferenceEquals(state.Sheets.[i], sheet)) then
            changingAdoptedSheets state
            if i = state.Sheets.Count then state.Sheets.Add sheet
            else state.Sheets.[i] <- sheet
            JsInterop.setIndex (unbox<JsValue> state.Target) i value
        true

let private adoptedSheetTraps (realm: Binding.Realm) =
    let traps = JsInterop.newObject ()
    let length = JsInterop.ofString "length"
    let stateOf handler = (JsInterop.tryShared<AdoptedSheets> handler).Value
    JsInterop.set traps "set" (JsInterop.export4 "set" 4 (fun handler _ target key value _ ->
        let index = indexOf key
        if index >= 0L || JsInterop.strictEquals key length then
            JsInterop.ofBoolean (setSheetProperty (stateOf handler) index value)
        else reflect realm "set" [ target; key; value ]))
    JsInterop.set traps "deleteProperty" (JsInterop.export2 "deleteProperty" 2 (fun handler _ target key ->
        let index = indexOf key
        if index >= 0L then
            let state = stateOf handler
            let last = state.Sheets.Count - 1
            let allowed = index = int64 last
            if allowed then truncateSheets state last
            JsInterop.ofBoolean allowed
        elif JsInterop.strictEquals key length then JsInterop.ofBoolean false
        else reflect realm "deleteProperty" [ target; key ]))
    JsInterop.set traps "defineProperty" (JsInterop.export3 "defineProperty" 3 (fun handler _ target key descriptor ->
        let index = indexOf key
        if index < 0L && not (JsInterop.strictEquals key length) then
            reflect realm "defineProperty" [ target; key; descriptor ]
        else
            let accepts name flag =
                not (JsInterop.has descriptor name) || JsInterop.toBoolean (JsInterop.get descriptor name) = flag
            let allowed =
                not (JsInterop.has descriptor "get" || JsInterop.has descriptor "set")
                && accepts "configurable" (index >= 0L) && accepts "enumerable" (index >= 0L)
                && accepts "writable" true
            JsInterop.ofBoolean (allowed && (not (JsInterop.has descriptor "value")
                || setSheetProperty (stateOf handler) index (JsInterop.get descriptor "value")))))
    JsInterop.set traps "preventExtensions" (JsInterop.export0 "preventExtensions" 1 (fun _ _ -> JsInterop.ofBoolean false))
    traps

let private adoption (root: DomNode) =
    match root.adoptedSheets with
    | Some state -> state
    | None ->
        let w = world ()
        if Binding.isUndefined w.AdoptedSheetTraps then w.AdoptedSheetTraps <- adoptedSheetTraps w.Realm
        let target = JsInterop.newArray 0
        let state =
            { Root = root; Sheets = ResizeArray<InlineCssSheet>(); Observing = false
              Target = box target; Proxy = box (JsInterop.undefined ())
              ClearTarget = fun () -> JsInterop.set target "length" (JsInterop.ofInt 0) }
        let handler = JsInterop.ofShared state
        Binding.setPrototype w.Realm handler w.AdoptedSheetTraps
        state.Proxy <- box (Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ])
        root.adoptedSheets <- Some state
        state

let getAdoptedSheets root = unbox<JsValue> (adoption root).Proxy

let setAdoptedSheets root value =
    // Convert the whole sequence first (including assignment of the list to
    // itself). The CSSOM adoption steps then run in order, after clearing it.
    let realm = (world ()).Realm
    let iterator = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
    if JsInterop.valueKind value < 6 then Binding.typeError<unit> "The provided value is not iterable."
    let sheets = ResizeArray<InlineCssSheet>()
    Binding.forEachSequence value (reflect realm "get" [ value; iterator ]) (fun item -> sheets.Add(sheetArgument item))
    let state = adoption root
    if state.Sheets.Count > 0 then truncateSheets state 0
    elif sheets.Count > 0 then changingAdoptedSheets state
    for sheet in sheets do
        checkAdoption root sheet
        JsInterop.setIndex (unbox<JsValue> state.Target) state.Sheets.Count (sheetValue sheet)
        state.Sheets.Add sheet

// ---- CSSStyleRule.style (CSSStyleDeclaration) and selectorText mutation -------------------

let splitStyleRuleSource (source: string) : string * string =
    let len = source.Length
    let mutable i = 0
    let mutable quote = '\000'
    let mutable parenDepth = 0
    let mutable bracketDepth = 0
    let mutable openBrace = -1
    while openBrace < 0 && i < len do
        let c = source.[i]
        if quote <> '\000' then
            if c = '\\' && i + 1 < len then i <- i + 2
            else
                if c = quote then quote <- '\000'
                i <- i + 1
        elif c = '/' && i + 1 < len && source.[i + 1] = '*' then
            let closeIdx = source.IndexOf("*/", i + 2, System.StringComparison.Ordinal)
            i <- if closeIdx >= 0 then closeIdx + 2 else len
        elif c = '"' || c = '\'' then
            quote <- c
            i <- i + 1
        elif c = '(' then
            parenDepth <- parenDepth + 1
            i <- i + 1
        elif c = ')' then
            if parenDepth > 0 then parenDepth <- parenDepth - 1
            i <- i + 1
        elif c = '[' then
            bracketDepth <- bracketDepth + 1
            i <- i + 1
        elif c = ']' then
            if bracketDepth > 0 then bracketDepth <- bracketDepth - 1
            i <- i + 1
        elif c = '{' && parenDepth = 0 && bracketDepth = 0 then
            openBrace <- i
        else
            i <- i + 1
    if openBrace < 0 then
        source.Trim(), ""
    else
        let selector = source.Substring(0, openBrace).Trim()
        let mutable closeBrace = len - 1
        while closeBrace > openBrace && source.[closeBrace] <> '}' do
            closeBrace <- closeBrace - 1
        let body =
            if closeBrace > openBrace then source.Substring(openBrace + 1, closeBrace - openBrace - 1)
            else source.Substring(openBrace + 1)
        selector, body

let private normalizePropertyName (name: string) =
    let trimmed = name.Trim()
    if trimmed.StartsWith("--", System.StringComparison.Ordinal) then trimmed
    else trimmed.ToLowerInvariant()

let private camelToCssProperty (name: string) =
    if name = "cssFloat" then "float"
    elif name.StartsWith("--", System.StringComparison.Ordinal) then name
    else
        let sb = System.Text.StringBuilder()
        for i in 0 .. name.Length - 1 do
            let c = name.[i]
            if c >= 'A' && c <= 'Z' then
                if i > 0 then sb.Append('-') |> ignore
                sb.Append(char (int c + 32)) |> ignore
            else
                sb.Append(c) |> ignore
        let res = sb.ToString()
        if res.StartsWith("webkit-", System.StringComparison.Ordinal)
           || res.StartsWith("moz-", System.StringComparison.Ordinal)
           || res.StartsWith("ms-", System.StringComparison.Ordinal) then
            "-" + res
        else res

let private splitValueAndPriority (raw: string) : string * bool =
    let trimmed = raw.Trim()
    if trimmed.Length >= 9 && trimmed.EndsWith("important", System.StringComparison.OrdinalIgnoreCase) then
        let prefix = trimmed.Substring(0, trimmed.Length - 9).TrimEnd()
        if prefix.EndsWith("!", System.StringComparison.Ordinal) then
            prefix.Substring(0, prefix.Length - 1).Trim(), true
        else
            trimmed, false
    else
        trimmed, false

let private upsertDecl (decls: ResizeArray<string * string * bool>) (prop: string) (value: string) (important: bool) =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < decls.Count do
        let existing, _, _ = decls.[i]
        if existing = prop then found <- i
        i <- i + 1
    if found >= 0 then decls.[found] <- (prop, value, important)
    else decls.Add((prop, value, important))

let private parseDeclarations (body: string) : ResizeArray<string * string * bool> =
    let decls = ResizeArray<string * string * bool>()
    if System.String.IsNullOrWhiteSpace body then decls
    else
        let len = body.Length
        let mutable i = 0
        let mutable declStart = 0
        let mutable colonIdx = -1
        let mutable quote = '\000'
        let mutable parenDepth = 0
        let mutable bracketDepth = 0
        let mutable braceDepth = 0
        let record finish =
            if colonIdx > declStart && colonIdx < finish then
                let prop = normalizePropertyName (body.Substring(declStart, colonIdx - declStart))
                let value, important = splitValueAndPriority (body.Substring(colonIdx + 1, finish - colonIdx - 1))
                if prop <> "" && value <> "" then
                    upsertDecl decls prop value important
        while i < len do
            let c = body.[i]
            if quote <> '\000' then
                if c = '\\' && i + 1 < len then i <- i + 2
                else
                    if c = quote then quote <- '\000'
                    i <- i + 1
            elif c = '/' && i + 1 < len && body.[i + 1] = '*' then
                let closeIdx = body.IndexOf("*/", i + 2, System.StringComparison.Ordinal)
                i <- if closeIdx >= 0 then closeIdx + 2 else len
            elif c = '"' || c = '\'' then
                quote <- c
                i <- i + 1
            elif c = '(' then
                parenDepth <- parenDepth + 1
                i <- i + 1
            elif c = ')' then
                if parenDepth > 0 then parenDepth <- parenDepth - 1
                i <- i + 1
            elif c = '[' then
                bracketDepth <- bracketDepth + 1
                i <- i + 1
            elif c = ']' then
                if bracketDepth > 0 then bracketDepth <- bracketDepth - 1
                i <- i + 1
            elif c = '{' then
                braceDepth <- braceDepth + 1
                i <- i + 1
            elif c = '}' then
                if braceDepth > 0 then braceDepth <- braceDepth - 1
                i <- i + 1
            elif parenDepth = 0 && bracketDepth = 0 && braceDepth = 0 then
                if c = ':' && colonIdx < declStart then
                    colonIdx <- i
                    i <- i + 1
                elif c = ';' then
                    record i
                    declStart <- i + 1
                    colonIdx <- -1
                    i <- i + 1
                else
                    i <- i + 1
            else
                i <- i + 1
        record len
        decls

let private formatDeclarations (decls: ResizeArray<string * string * bool>) : string =
    if decls.Count = 0 then ""
    else
        let sb = System.Text.StringBuilder()
        for i in 0 .. decls.Count - 1 do
            if i > 0 then sb.Append(' ') |> ignore
            let name, value, important = decls.[i]
            sb.Append(name).Append(": ").Append(value) |> ignore
            if important then sb.Append(" !important") |> ignore
            sb.Append(';') |> ignore
        sb.ToString()

let private ruleDeclarations (state: RuleState) =
    let selector, body = splitStyleRuleSource state.Current.Source
    selector, parseDeclarations body

let private writeRuleDeclarations (state: RuleState) (selector: string) (decls: ResizeArray<string * string * bool>) =
    let body = formatDeclarations decls
    let nextSource = if body = "" then selector + " {}" else selector + " { " + body + " }"
    updateRuleSource state nextSource

let private findDecl (decls: ResizeArray<string * string * bool>) (prop: string) =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < decls.Count do
        let name, _, _ = decls.[i]
        if name = prop then found <- i
        i <- i + 1
    found

let private styleSetProperty (state: RuleState) (propName: string) (valueText: string) (priorityText: string) =
    let prop = normalizePropertyName propName
    if prop <> "" then
        let value = valueText.Trim()
        let prio = priorityText.Trim()
        if prio = "" || prio.Equals("important", System.StringComparison.OrdinalIgnoreCase) then
            let selector, decls = ruleDeclarations state
            if value = "" then
                let idx = findDecl decls prop
                if idx >= 0 then
                    decls.RemoveAt idx
                    writeRuleDeclarations state selector decls
            else
                upsertDecl decls prop value (prio <> "")
                writeRuleDeclarations state selector decls

let private styleGetPropertyValue (state: RuleState) (propName: string) =
    let prop = normalizePropertyName propName
    let _, decls = ruleDeclarations state
    let idx = findDecl decls prop
    if idx >= 0 then
        let _, value, _ = decls.[idx]
        value
    else ""

let private styleGetPropertyPriority (state: RuleState) (propName: string) =
    let prop = normalizePropertyName propName
    let _, decls = ruleDeclarations state
    let idx = findDecl decls prop
    if idx >= 0 then
        let _, _, important = decls.[idx]
        if important then "important" else ""
    else ""

let private styleRemoveProperty (state: RuleState) (propName: string) =
    let prop = normalizePropertyName propName
    let selector, decls = ruleDeclarations state
    let idx = findDecl decls prop
    if idx >= 0 then
        let _, prev, _ = decls.[idx]
        decls.RemoveAt idx
        writeRuleDeclarations state selector decls
        prev
    else ""

let private styleCssText (state: RuleState) =
    let _, decls = ruleDeclarations state
    formatDeclarations decls

let private setStyleCssText (state: RuleState) (text: string) =
    let selector, _ = splitStyleRuleSource state.Current.Source
    let decls = parseDeclarations text
    writeRuleDeclarations state selector decls

let private ruleStyleHandler (value: JsValue) : RuleState =
    let w = world ()
    let found = reflect w.Realm "get" [ value; w.RuleStyleKey ]
    match JsInterop.tryShared<RuleState> found with
    | Some s -> s
    | None -> Binding.typeError<RuleState> "Illegal invocation"

let private isStyleOwnOrSpecialName (name: string) =
    name = "cssText" || name = "length" || name = "parentRule"
    || name = "setProperty" || name = "getPropertyValue" || name = "getPropertyPriority"
    || name = "removeProperty" || name = "item"

let private makeRuleStyleTraps (realm: Binding.Realm) (key: JsValue) =
    let traps = JsInterop.newObject ()
    let stateOf handler = (JsInterop.tryShared<RuleState> handler).Value
    JsInterop.set traps "get" (JsInterop.export3 "get" 3 (fun handler _ target property receiver ->
        if JsInterop.strictEquals property key then handler
        else
            let idx = indexOf property
            if idx >= 0L then
                let _, decls = ruleDeclarations (stateOf handler)
                if idx < int64 decls.Count then
                    let name, _, _ = decls.[int idx]
                    JsInterop.ofString name
                else JsInterop.undefined ()
            elif JsInterop.valueKind property <> 5 then
                reflect realm "get" [ target; property; receiver ]
            else
                let p = JsInterop.toString property
                if isStyleOwnOrSpecialName p || JsInterop.toBoolean (reflect realm "has" [ target; property ]) then
                    reflect realm "get" [ target; property; receiver ]
                elif p = "then" then
                    JsInterop.undefined ()
                else
                    JsInterop.ofString (styleGetPropertyValue (stateOf handler) (camelToCssProperty p))))
    JsInterop.set traps "set" (JsInterop.export4 "set" 4 (fun handler _ target property value receiver ->
        if JsInterop.valueKind property <> 5 then
            reflect realm "set" [ target; property; value; receiver ]
        else
            let p = JsInterop.toString property
            if p = "cssText" then
                setStyleCssText (stateOf handler) (if JsInterop.isNullOrUndefined value then "" else Binding.toDOMString value)
                JsInterop.ofBoolean true
            elif isStyleOwnOrSpecialName p then
                reflect realm "set" [ target; property; value; receiver ]
            else
                let v = if JsInterop.isNullOrUndefined value then "" else Binding.toDOMString value
                styleSetProperty (stateOf handler) (camelToCssProperty p) v ""
                JsInterop.ofBoolean true))
    JsInterop.set traps "has" (JsInterop.export2 "has" 2 (fun handler _ target property ->
        let idx = indexOf property
        if idx >= 0L then
            let _, decls = ruleDeclarations (stateOf handler)
            JsInterop.ofBoolean (idx < int64 decls.Count)
        elif JsInterop.valueKind property = 5 then
            let p = JsInterop.toString property
            if p = "then" then reflect realm "has" [ target; property ]
            else JsInterop.ofBoolean true
        else
            reflect realm "has" [ target; property ]))
    JsInterop.set traps "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun handler _ target property ->
        let idx = indexOf property
        if idx < 0L then reflect realm "getOwnPropertyDescriptor" [ target; property ]
        else
            let _, decls = ruleDeclarations (stateOf handler)
            if idx >= int64 decls.Count then JsInterop.undefined ()
            else
                let name, _, _ = decls.[int idx]
                let descriptor = JsInterop.newObject ()
                JsInterop.set descriptor "value" (JsInterop.ofString name)
                JsInterop.set descriptor "writable" (JsInterop.ofBoolean false)
                JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
                JsInterop.set descriptor "configurable" (JsInterop.ofBoolean true)
                descriptor))
    JsInterop.set traps "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun handler _ target ->
        let _, decls = ruleDeclarations (stateOf handler)
        let own = reflect realm "ownKeys" [ target ]
        let ownCount = JsInterop.arrayLength own
        let keys = JsInterop.newArray (decls.Count + ownCount)
        for i in 0 .. decls.Count - 1 do JsInterop.setIndex keys i (JsInterop.ofString (string i))
        for i in 0 .. ownCount - 1 do JsInterop.setIndex keys (decls.Count + i) (JsInterop.getIndex own i)
        keys))
    traps

let ruleStyle (rule: InlineCssRule) : JsValue =
    let current = currentRule rule
    if current.Kind <> 1 then JsInterop.undefined ()
    else
        let state = ensureRuleState rule
        if not (Binding.isUndefined state.StyleProxy) then state.StyleProxy
        else
            let w = world ()
            let realm = w.Realm
            if Binding.isUndefined w.RuleStyleTraps then
                w.RuleStyleTraps <- makeRuleStyleTraps realm w.RuleStyleKey
            let target = Binding.callMethod realm.ObjectCtor "create" [ prototypeNamed "CSSStyleDeclaration" ]
            Binding.attribute realm target "cssText"
                (fun this -> JsInterop.ofString (styleCssText (ruleStyleHandler this)))
                (Some (fun this value ->
                    let s = ruleStyleHandler this
                    let text = if JsInterop.isNullOrUndefined value then "" else Binding.toDOMString value
                    setStyleCssText s text))
            Binding.attribute realm target "length"
                (fun this ->
                    let _, decls = ruleDeclarations (ruleStyleHandler this)
                    JsInterop.ofInt decls.Count)
                None
            Binding.attribute realm target "parentRule"
                (fun this -> ruleValue (ruleStyleHandler this).Current)
                None
            Binding.operation3 realm target "setProperty" 2 (fun this argc a0 a1 a2 ->
                Binding.requireArgumentCount "CSSStyleDeclaration" "setProperty" 2 argc
                let s = ruleStyleHandler this
                let prop = Binding.toDOMString a0
                let v = if Binding.isUndefined a1 || JsInterop.isNullOrUndefined a1 then "" else Binding.toDOMString a1
                let prio = if Binding.isUndefined a2 || JsInterop.isNullOrUndefined a2 then "" else Binding.toDOMString a2
                styleSetProperty s prop v prio
                JsInterop.undefined ())
            Binding.operation1 realm target "getPropertyValue" 1 (fun this argc a0 ->
                Binding.requireArgumentCount "CSSStyleDeclaration" "getPropertyValue" 1 argc
                JsInterop.ofString (styleGetPropertyValue (ruleStyleHandler this) (Binding.toDOMString a0)))
            Binding.operation1 realm target "getPropertyPriority" 1 (fun this argc a0 ->
                Binding.requireArgumentCount "CSSStyleDeclaration" "getPropertyPriority" 1 argc
                JsInterop.ofString (styleGetPropertyPriority (ruleStyleHandler this) (Binding.toDOMString a0)))
            Binding.operation1 realm target "removeProperty" 1 (fun this argc a0 ->
                Binding.requireArgumentCount "CSSStyleDeclaration" "removeProperty" 1 argc
                JsInterop.ofString (styleRemoveProperty (ruleStyleHandler this) (Binding.toDOMString a0)))
            Binding.operation1 realm target "item" 1 (fun this argc a0 ->
                Binding.requireArgumentCount "CSSStyleDeclaration" "item" 1 argc
                let idx = Binding.toUnsignedLong a0
                let _, decls = ruleDeclarations (ruleStyleHandler this)
                if idx >= 0L && idx < int64 decls.Count then
                    let name, _, _ = decls.[int idx]
                    JsInterop.ofString name
                else JsInterop.ofString "")
            let handler = JsInterop.ofShared state
            Binding.setPrototype realm handler w.RuleStyleTraps
            let proxy = Binding.construct realm (JsInterop.get realm.Global "Proxy") [ target; handler ]
            state.StyleProxy <- proxy
            proxy

let updateRuleSelector (rule: InlineCssRule) (newSelector: string) =
    let current = currentRule rule
    if current.Kind = 1 then
        let trimmed = newSelector.Trim()
        if trimmed <> "" && CssParser.tryCssomRule (trimmed + " {}") = Some 1 then
            let state = ensureRuleState rule
            let _, decls = ruleDeclarations state
            writeRuleDeclarations state trimmed decls

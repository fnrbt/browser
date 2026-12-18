/// Shared state and indexed access for CSSOM sheets and their live lists.
module Browser.DomBindings.CssomState

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

[<SharedJsObject>]
type RuleList = { Sheet: InlineCssSheet }

[<SharedJsObject>]
type StyleSheetListState = { Document: DomNode }

let sheetValue (sheet: InlineCssSheet) = JsInterop.ofShared sheet

let private ruleValue (rule: InlineCssRule) =
    match rule.Value with
    | Some value -> unbox<JsValue> value
    | None ->
        let value = JsInterop.ofShared rule
        let protoName = if rule.Kind = 1 then "CSSStyleRule" else "CSSRule"
        Binding.setPrototype (world ()).Realm value (prototypeNamed protoName)
        rule.Value <- Some (box value)
        value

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

let private reflect (realm: Binding.Realm) (name: string) (args: JsValue list) =
    Binding.callMethod (JsInterop.get realm.Global "Reflect") name args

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

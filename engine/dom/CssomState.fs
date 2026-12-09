/// Shared state and indexed access for the CSSOM bindings of inline style sheets.
module Browser.DomBindings.CssomState

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

[<SharedJsObject>]
type RuleList = { Sheet: InlineCssSheet }

let sheetValue (sheet: InlineCssSheet) = JsInterop.ofShared sheet

let private ruleValue (rule: InlineCssRule) =
    match rule.Value with
    | Some value -> value
    | None ->
        let value = JsInterop.ofShared rule
        Binding.setPrototype (world ()).Realm value (prototypeNamed "CSSRule")
        rule.Value <- Some value
        value

let ruleAt (state: RuleList) (index: int64) =
    let rules = state.Sheet.Rules
    if index < int64 rules.Count then ruleValue rules.[int index] else JsInterop.nullValue ()

let private indexOf (key: JsValue) =
    if JsInterop.valueKind key <> 5 then -1L
    else
        let text = JsInterop.toString key
        match System.Int64.TryParse text with
        | true, index when index >= 0L && index < 4294967295L && string index = text -> index
        | _ -> -1L

let private reflect (realm: Binding.Realm) (name: string) (args: JsValue list) =
    Binding.callMethod (JsInterop.get realm.Global "Reflect") name args

let private handlerState handler = (JsInterop.tryShared<RuleList> handler).Value

let private makeTraps (realm: Binding.Realm) (key: JsValue) =
    let traps = JsInterop.newObject ()
    JsInterop.set traps "get" (JsInterop.export3 "get" 3 (fun handler _ target property receiver ->
        if JsInterop.strictEquals property key then handler
        else
            let index = indexOf property
            if index < 0L then reflect realm "get" [ target; property; receiver ]
            else
                let state = handlerState handler
                if index < int64 state.Sheet.Rules.Count then ruleAt state index else JsInterop.undefined ()))
    JsInterop.set traps "has" (JsInterop.export2 "has" 2 (fun handler _ target property ->
        let index = indexOf property
        if index < 0L then reflect realm "has" [ target; property ]
        else JsInterop.ofBoolean (index < int64 (handlerState handler).Sheet.Rules.Count)))
    JsInterop.set traps "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun handler _ target property ->
        let index = indexOf property
        if index < 0L then reflect realm "getOwnPropertyDescriptor" [ target; property ]
        else
            let state = handlerState handler
            if index >= int64 state.Sheet.Rules.Count then JsInterop.undefined ()
            else
                let descriptor = JsInterop.newObject ()
                JsInterop.set descriptor "value" (ruleAt state index)
                JsInterop.set descriptor "writable" (JsInterop.ofBoolean false)
                JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
                JsInterop.set descriptor "configurable" (JsInterop.ofBoolean true)
                descriptor))
    JsInterop.set traps "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun handler _ target ->
        let count = (handlerState handler).Sheet.Rules.Count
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
        else JsInterop.ofBoolean (index >= int64 (handlerState handler).Sheet.Rules.Count)))
    JsInterop.set traps "preventExtensions" (JsInterop.export0 "preventExtensions" 1 (fun _ _ -> JsInterop.ofBoolean false))
    traps

let listState (value: JsValue) =
    if JsInterop.valueKind value < 6 then None
    else
        let w = world ()
        JsInterop.tryShared<RuleList> (reflect w.Realm "get" [ value; w.CollectionKey ])

let ruleList (sheet: InlineCssSheet) =
    match sheet.RuleList with
    | Some value -> value
    | None ->
        let w = world ()
        if Binding.isUndefined w.CssRuleListTraps then w.CssRuleListTraps <- makeTraps w.Realm w.CollectionKey
        let handler = JsInterop.ofShared ({ Sheet = sheet }: RuleList)
        Binding.setPrototype w.Realm handler w.CssRuleListTraps
        let target = Binding.callMethod w.Realm.ObjectCtor "create" [ prototypeNamed "CSSRuleList" ]
        let proxy = Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]
        sheet.RuleList <- Some proxy
        proxy

let inlineSheet (node: DomNode) =
    if not (isConnected node) || not (isCssStyleElement node) then JsInterop.nullValue ()
    else
        match node.inlineSheet with
        | Some sheet -> sheetValue sheet
        | None ->
            let source = styleElementSource node
            let sheet = { Owner = Some node; Rules = ResizeArray<InlineCssRule>(); RuleList = None; Text = Some source; Disabled = false }
            if source <> "" then
                let owner = Some sheet
                for text, kind in CssParser.cssomRuleSources source do
                    sheet.Rules.Add { Source = text; Kind = kind; Sheet = owner; Value = None }
            let value = sheetValue sheet
            Binding.setPrototype (world ()).Realm value (prototypeNamed "CSSStyleSheet")
            attachInlineSheet node sheet
            value

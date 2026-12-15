/// The top-level CSS rule list of an inline or constructed style sheet (CSSOM §6.1.2).
module Browser.DomImpl.CSSStyleSheet

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<InlineCssSheet> value

let construct (options: JsValue) : InlineCssSheet =
    let dict = Binding.dictionary "CSSStyleSheet" options
    let disabledVal = Binding.dictionaryValue dict "disabled"
    let disabled = if Binding.isUndefined disabledVal then false else JsInterop.toBoolean disabledVal
    let mediaValue = Binding.dictionaryValue dict "media"
    let media =
        if Binding.isUndefined mediaValue then None
        else
            let query = Binding.toDOMString mediaValue
            if query = "" || query.ToLowerInvariant() = "all" then None else Some query
    { Owner = None; ConstructorDocument = Some (world ()).Ctx.Document; Adopters = Map.empty; Media = media
      Rules = ResizeArray<InlineCssRule>(); RuleList = None; Text = Some ""; Disabled = disabled }

let get_cssRules (self: InlineCssSheet) = CssomState.ruleList self
let get_rules (self: InlineCssSheet) = get_cssRules self
let get_ownerRule (_self: InlineCssSheet) = JsInterop.nullValue ()

let private changed (self: InlineCssSheet) =
    self.Text <- None
    inlineSheetChanged self

let private replaceRules (self: InlineCssSheet) (text: string) =
    for r in self.Rules do
        r.Sheet <- None
    self.Rules.Clear()
    let mutable hasImport = false
    if text <> "" then
        let owner = Some self
        for ruleText, kind in CssParser.cssomRuleSources text do
            if kind = 3 then hasImport <- true
            else self.Rules.Add { Source = ruleText; Kind = kind; Sheet = owner; Value = None }
    // Keep the original string unless layout would fetch an ignored @import.
    self.Text <- if hasImport then None else Some text
    inlineSheetChanged self

let private notConstructed = "Only a constructed stylesheet can be replaced."

let replaceSync (self: InlineCssSheet) (text: string) =
    if self.ConstructorDocument.IsNone then Binding.throwDomException<unit> "NotAllowedError" notConstructed
    replaceRules self text

let replace (self: InlineCssSheet) (text: string) : JsValue =
    let realm = (world ()).Realm
    let promiseCtor = JsInterop.get realm.Global "Promise"
    if self.ConstructorDocument.IsNone then
        let error = Binding.construct realm (JsInterop.get realm.Global "DOMException")
                        [ JsInterop.ofString notConstructed; JsInterop.ofString "NotAllowedError" ]
        Binding.callMethod promiseCtor "reject" [ error ]
    else
        replaceRules self text
        Binding.callMethod promiseCtor "resolve" [ CssomState.sheetValue self ]

let insertRule (self: InlineCssSheet) (rule: string) (index: int64) =
    let kind =
        match CssParser.tryCssomRule rule with
        | Some kind -> kind
        | None -> Binding.throwDomException<int> "SyntaxError" "The text is not exactly one valid CSS rule."
    let rules = self.Rules
    if index > int64 rules.Count then
        Binding.throwDomException<unit> "IndexSizeError" "The index is beyond the end of the rule list."
    let i = int index
    if kind = 3 then
        if self.ConstructorDocument.IsSome then
            Binding.throwDomException<unit> "SyntaxError" "Constructed stylesheets cannot contain @import rules."
        let mutable previous = 0
        while previous < i do
            let k = rules.[previous].Kind
            if k <> 3 && k <> -1 then
                Binding.throwDomException<unit> "HierarchyRequestError" "@import must precede other rules."
            previous <- previous + 1
    elif kind <> -1 then
        let mutable next = i
        while next < rules.Count && rules.[next].Kind = -1 do next <- next + 1
        if next < rules.Count && rules.[next].Kind = 3 then
            Binding.throwDomException<unit> "HierarchyRequestError" "A style rule cannot precede an @import rule."
    rules.Insert(i, { Source = rule.Trim(); Kind = kind; Sheet = Some self; Value = None })
    changed self
    index

let deleteRule (self: InlineCssSheet) (index: int64) =
    let rules = self.Rules
    if index >= int64 rules.Count then
        Binding.throwDomException<unit> "IndexSizeError" "The rule list has no item at this index."
    let i = int index
    rules.[i].Sheet <- None
    rules.RemoveAt i
    changed self

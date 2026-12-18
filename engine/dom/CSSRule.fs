/// Top-level CSS rule identity and its containing stylesheet (CSSOM §6.4).
module Browser.DomImpl.CSSRule

open Browser
open Browser.MutableDom
open Browser.DomBindings

let receiver (value: JsValue) = JsInterop.tryShared<InlineCssRule> value
let get_cssText (self: InlineCssRule) = (CssomState.currentRule self).Source
// CSSOM specifies that assigning CSSRule.cssText does nothing.
let set_cssText (_self: InlineCssRule) (_value: string) = ()
let get_parentRule (_self: InlineCssRule) = JsInterop.nullValue ()
let get_parentStyleSheet (self: InlineCssRule) =
    match (CssomState.currentRule self).Sheet with
    | Some sheet -> CssomState.sheetValue sheet
    | None -> JsInterop.nullValue ()
let get_type (self: InlineCssRule) = max 0 (CssomState.currentRule self).Kind

let get_selectorText (self: InlineCssRule) =
    let cur = CssomState.currentRule self
    if cur.Kind <> 1 then ""
    else fst (CssomState.splitStyleRuleSource cur.Source)

let set_selectorText (self: InlineCssRule) (value: string) =
    CssomState.updateRuleSelector self value

let get_style (self: InlineCssRule) =
    CssomState.ruleStyle self

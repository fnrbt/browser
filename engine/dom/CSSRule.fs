/// Top-level CSS rule identity and its containing stylesheet (CSSOM §6.4).
module Browser.DomImpl.CSSRule

open Browser
open Browser.MutableDom
open Browser.DomBindings

let receiver (value: JsValue) = JsInterop.tryShared<InlineCssRule> value
let get_cssText (self: InlineCssRule) = self.Source
// CSSOM specifies that assigning CSSRule.cssText does nothing.
let set_cssText (_self: InlineCssRule) (_value: string) = ()
let get_parentRule (_self: InlineCssRule) = JsInterop.nullValue ()
let get_parentStyleSheet (self: InlineCssRule) =
    match self.Sheet with Some sheet -> CssomState.sheetValue sheet | None -> JsInterop.nullValue ()
let get_type (self: InlineCssRule) = max 0 self.Kind

let get_selectorText (self: InlineCssRule) =
    if self.Kind <> 1 then ""
    else
        let brace = self.Source.IndexOf('{')
        if brace >= 0 then self.Source.Substring(0, brace).Trim()
        else self.Source.Trim()

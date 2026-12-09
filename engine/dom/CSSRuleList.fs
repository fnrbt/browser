/// The live CSSRuleList returned by CSSStyleSheet.cssRules.
module Browser.DomImpl.CSSRuleList

open Browser
open Browser.DomBindings.CssomState

let receiver (value: JsValue) = listState value
let get_length (self: RuleList) = int64 self.Sheet.Rules.Count
let item (self: RuleList) (index: int64) = ruleAt self index

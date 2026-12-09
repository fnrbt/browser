/// StyleSheet members for an HTML style element's associated sheet.
module Browser.DomImpl.StyleSheet

open Browser
open Browser.MutableDom
open Browser.DomBindings

let receiver (value: JsValue) = JsInterop.tryShared<InlineCssSheet> value

let get_type (_self: InlineCssSheet) = "text/css"
let get_href (_self: InlineCssSheet) : string option = None
let get_ownerNode (self: InlineCssSheet) = Binding.ofNodeOption self.Owner
let get_parentStyleSheet (_self: InlineCssSheet) = JsInterop.nullValue ()
let get_title (self: InlineCssSheet) = self.Owner |> Option.bind (fun node -> getAttribute node "title")
let get_disabled (self: InlineCssSheet) = self.Disabled

let set_disabled (self: InlineCssSheet) (value: bool) =
    if self.Disabled <> value then
        self.Disabled <- value
        inlineSheetChanged self

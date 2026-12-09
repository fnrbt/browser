/// NodeRange (DOM §5.3): the containers of a Range's boundary points.
module Browser.DomImpl.NodeRange

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<RangeState> value

let get_startContainer (self: RangeState) = self.StartNode
let get_endContainer (self: RangeState) = self.EndNode

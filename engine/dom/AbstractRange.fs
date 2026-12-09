/// AbstractRange (DOM §5.3): the offsets of a Range's boundary points (RangeState, Types.fs).
module Browser.DomImpl.AbstractRange

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<RangeState> value

/// A new Range collapsed at (document, 0), with Range.prototype (document.createRange).
let newRange (document: DomNode) : RangeState =
    let range = { StartNode = document; StartOffset = 0L; EndNode = document; EndOffset = 0L }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared range) (prototypeNamed "Range")
    range

let get_startOffset (self: RangeState) = self.StartOffset
let get_endOffset (self: RangeState) = self.EndOffset

let get_collapsed (self: RangeState) =
    self.StartNode.id = self.EndNode.id && self.StartOffset = self.EndOffset

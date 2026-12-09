/// IDBKeyRange (IndexedDB §4.7).
module Browser.DomImpl.IDBKeyRange

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

module W = Browser.IdbWire

let receiver (value: JsValue) = JsInterop.tryShared<KeyRangeState> value

let private bound (k: W.Key option) = match k with Some k -> ofKey k | None -> JsInterop.undefined ()

let get_lower (self: KeyRangeState) = bound self.Range.Lower
let get_upper (self: KeyRangeState) = bound self.Range.Upper
let get_lowerOpen (self: KeyRangeState) = self.Range.LowerOpen
let get_upperOpen (self: KeyRangeState) = self.Range.UpperOpen

let static_only (value: JsValue) = JsInterop.ofShared (newKeyRange (W.only (requireKey value)))

let static_lowerBound (lower: JsValue) (isOpen: bool) =
    JsInterop.ofShared (newKeyRange { W.unbounded with Lower = Some (requireKey lower); LowerOpen = isOpen })

let static_upperBound (upper: JsValue) (isOpen: bool) =
    JsInterop.ofShared (newKeyRange { W.unbounded with Upper = Some (requireKey upper); UpperOpen = isOpen })

let static_bound (lower: JsValue) (upper: JsValue) (lowerOpen: bool) (upperOpen: bool) =
    let l = requireKey lower
    let u = requireKey upper
    let c = W.compareKeys l u
    if c > 0 || (c = 0 && (lowerOpen || upperOpen)) then
        throwError ("DataError", "The lower key is greater than the upper key, or they are equal and one is open.")
    JsInterop.ofShared (newKeyRange { Lower = Some l; Upper = Some u; LowerOpen = lowerOpen; UpperOpen = upperOpen })

let includes (self: KeyRangeState) (key: JsValue) = W.rangeIncludes self.Range (requireKey key)

/// URLSearchParams (URL Standard §6.2). Its iteration (entries, keys, values, forEach,
/// @@iterator) is installed by engine/dom/Install.fs.
module Browser.DomImpl.URLSearchParams

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<UrlSearchParamsState> value

let private update (self: UrlSearchParamsState) =
    match self.Update with
    | Some steps -> steps ()
    | None -> ()

let private realmCall (target: string) (name: string) (values: JsValue list) =
    let g = (world ()).Realm.Global
    let owner = JsInterop.get g target
    Binding.callWith (JsInterop.get owner name) owner values

/// The elements of an iterable (Array.from).
let private elementsOf (value: JsValue) =
    let array = realmCall "Array" "from" [ value ]
    [ for i in 0 .. JsInterop.arrayLength array - 1 -> JsInterop.getIndex array i ]

/// The constructor's init: (sequence<sequence<USVString>> or record<USVString, USVString> or
/// USVString), "" by default.
let construct (init: JsValue) =
    let list =
        if Binding.isUndefined init then []
        elif JsInterop.valueKind init >= 6 then
            let iterator = JsInterop.get (JsInterop.get (world ()).Realm.Global "Symbol") "iterator"
            let reflect = JsInterop.get (world ()).Realm.Global "Reflect"
            let method = Binding.callWith (JsInterop.get reflect "get") reflect [ init; iterator ]
            if not (JsInterop.isNullOrUndefined method) then
                [ for pair in elementsOf init do
                    let items = if JsInterop.valueKind pair >= 6 then elementsOf pair else Binding.typeError<JsValue list> "Failed to construct 'URLSearchParams': The provided value cannot be converted to a sequence."
                    if items.Length <> 2 then
                        Binding.typeError<unit> "Failed to construct 'URLSearchParams': Sequence initializer must only contain pair elements"
                    yield Binding.toUSVString items.[0], Binding.toUSVString items.[1] ]
            else
                let keys = realmCall "Object" "keys" [ init ]
                [ for i in 0 .. JsInterop.arrayLength keys - 1 do
                    let key = JsInterop.getIndex keys i
                    let name = JsInterop.toString key
                    yield WhatwgUrl.toScalarValues name, Binding.toUSVString (JsInterop.get init name) ]
        else
            let text = Binding.toUSVString init
            WhatwgUrl.parseUrlencoded (if text.StartsWith "?" then text.Substring 1 else text)
    newUrlSearchParams list

let get_size (self: UrlSearchParamsState) = int64 self.List.Count

let append (self: UrlSearchParamsState) (name: string) (value: string) =
    self.List.Add((name, value))
    update self

let private matches (name: string) (value: string option) (n: string, v: string) =
    n = name && (match value with Some x -> v = x | None -> true)

let private indexOf (self: UrlSearchParamsState) (name: string) (value: string option) =
    let mutable i = 0
    while i < self.List.Count && not (matches name value self.List.[i]) do i <- i + 1
    if i < self.List.Count then i else -1

/// Compact once, preserving order even when many duplicate keys are removed.
let private removeMatches (self: UrlSearchParamsState) (start: int) (name: string) (value: string option) =
    let mutable dst = start
    for i in start .. self.List.Count - 1 do
        let pair = self.List.[i]
        if not (matches name value pair) then
            if dst <> i then self.List.[dst] <- pair
            dst <- dst + 1
    while self.List.Count > dst do self.List.RemoveAt(self.List.Count - 1)

let delete (self: UrlSearchParamsState) (name: string) (value: string option) =
    removeMatches self 0 name value
    update self

let get (self: UrlSearchParamsState) (name: string) : string option =
    let i = indexOf self name None
    if i < 0 then None else Some (snd self.List.[i])

let getAll (self: UrlSearchParamsState) (name: string) : JsValue =
    let mutable count = 0
    for i in 0 .. self.List.Count - 1 do
        if fst self.List.[i] = name then count <- count + 1
    let array = JsInterop.newArray count
    let mutable dst = 0
    for i in 0 .. self.List.Count - 1 do
        let n, v = self.List.[i]
        if n = name then
            JsInterop.setIndex array dst (JsInterop.ofString v)
            dst <- dst + 1
    array

let has (self: UrlSearchParamsState) (name: string) (value: string option) =
    indexOf self name value >= 0

let set (self: UrlSearchParamsState) (name: string) (value: string) =
    let i = indexOf self name None
    if i < 0 then self.List.Add((name, value))
    else
        self.List.[i] <- (name, value)
        removeMatches self (i + 1) name None
    update self

/// Code-unit order of two strings.
let private compareCodeUnits (a: string) (b: string) =
    let n = min a.Length b.Length
    let mutable i = 0
    while i < n && a.[i] = b.[i] do i <- i + 1
    if i < n then compare (int a.[i]) (int b.[i]) else compare a.Length b.Length

let sort (self: UrlSearchParamsState) =
    // A stable sort by name.
    urlSearchParamsList self
    |> List.sortWith (fun (a, _) (b, _) -> compareCodeUnits a b)
    |> replaceUrlSearchParams self
    update self

let toString (self: UrlSearchParamsState) = WhatwgUrl.serializeUrlencoded (urlSearchParamsList self)

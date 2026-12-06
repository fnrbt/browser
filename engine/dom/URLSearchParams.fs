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

let get_size (self: UrlSearchParamsState) = int64 self.List.Length

let append (self: UrlSearchParamsState) (name: string) (value: string) =
    self.List <- self.List @ [ name, value ]
    update self

let delete (self: UrlSearchParamsState) (name: string) (value: string option) =
    self.List <-
        self.List |> List.filter (fun (n, v) -> not (n = name && (match value with Some x -> v = x | None -> true)))
    update self

let get (self: UrlSearchParamsState) (name: string) : string option =
    self.List |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd

let getAll (self: UrlSearchParamsState) (name: string) : JsValue =
    let values = self.List |> List.filter (fun (n, _) -> n = name) |> List.map snd
    let array = JsInterop.newArray values.Length
    values |> List.iteri (fun i v -> JsInterop.setIndex array i (JsInterop.ofString v))
    array

let has (self: UrlSearchParamsState) (name: string) (value: string option) =
    self.List |> List.exists (fun (n, v) -> n = name && (match value with Some x -> v = x | None -> true))

let set (self: UrlSearchParamsState) (name: string) (value: string) =
    // The first pair of the name gets the value; the others go.
    let rec replace (seen: bool) (pairs: (string * string) list) =
        match pairs with
        | [] -> if seen then [] else [ name, value ]
        | (n, _) :: rest when n = name -> if seen then replace true rest else (n, value) :: replace true rest
        | pair :: rest -> pair :: replace seen rest
    self.List <- replace false self.List
    update self

/// Code-unit order of two strings.
let private compareCodeUnits (a: string) (b: string) =
    let n = min a.Length b.Length
    let mutable i = 0
    while i < n && a.[i] = b.[i] do i <- i + 1
    if i < n then compare (int a.[i]) (int b.[i]) else compare a.Length b.Length

let sort (self: UrlSearchParamsState) =
    // A stable sort by name.
    self.List <- self.List |> List.sortWith (fun (a, _) (b, _) -> compareCodeUnits a b)
    update self

let toString (self: UrlSearchParamsState) = WhatwgUrl.serializeUrlencoded self.List

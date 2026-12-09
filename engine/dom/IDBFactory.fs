/// IDBFactory (IndexedDB §4.1).
module Browser.DomImpl.IDBFactory

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.IndexedDb

module W = Browser.IdbWire

let receiver (value: JsValue) = JsInterop.tryShared<FactoryState> value

let ``open`` (_self: FactoryState) (name: string) (version: int64 option) : JsValue =
    let v =
        match version with
        | Some v when v < 1L || v > 9007199254740991L ->
            Binding.typeError<float> "Failed to execute 'open' on 'IDBFactory': The version provided must not be 0 or out of range."
        | Some v -> float v
        | None -> 0.0
    JsInterop.ofShared (openRequest name v false)

let deleteDatabase (_self: FactoryState) (name: string) : JsValue =
    JsInterop.ofShared (openRequest name 0.0 true)

let databases (_self: FactoryState) : JsValue =
    let promise = JsInterop.get (JsInterop.globalThis ()) "Promise"
    match IndexedDb.databases () with
    | Ok list ->
        let array = JsInterop.newArray 0
        list |> List.iteri (fun i (name, version) ->
            let info = JsInterop.newObject ()
            JsInterop.set info "name" (JsInterop.ofString name)
            JsInterop.set info "version" (JsInterop.ofNumber version)
            JsInterop.setIndex array i info)
        Binding.callWith (JsInterop.get promise "resolve") promise [ array ]
    | Error (name, message) ->
        let error =
            Binding.construct (world ()).Realm (JsInterop.get (JsInterop.globalThis ()) "DOMException")
                [ JsInterop.ofString message; JsInterop.ofString name ]
        Binding.callWith (JsInterop.get promise "reject") promise [ error ]

let cmp (_self: FactoryState) (first: JsValue) (second: JsValue) : int =
    W.compareKeys (requireKey first) (requireKey second)

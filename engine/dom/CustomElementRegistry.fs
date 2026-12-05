/// CustomElementRegistry (HTML §4.13.4); Reactions.fs has the definitions, upgrades and
/// reactions.
module Browser.DomImpl.CustomElementRegistry

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

/// The window's registry (window.customElements).
[<SharedJsObject>]
type RegistryState = { Global: JsValue }

let receiver (value: JsValue) = JsInterop.tryShared<RegistryState> value

let private notSupported<'T> (message: string) : 'T =
    Binding.throwDomException<'T> "NotSupportedError" ("Failed to execute 'define' on 'CustomElementRegistry': " + message)

/// A lifecycle callback of the prototype: undefined or a function.
let private callback (prototype: JsValue) (name: string) =
    let value = JsInterop.get prototype name
    if Binding.isUndefined value || JsInterop.isCallable value then value
    else Binding.typeError<JsValue> ("Failed to execute 'define' on 'CustomElementRegistry': The '" + name + "' property of the prototype is not a function.")

/// Shadow-including descendant elements of `root` in tree order (and `root` when `inclusive`).
let private elements (root: DomNode) (inclusive: bool) (visit: DomNode -> unit) =
    let rec walk (node: DomNode) (self: bool) =
        if self && nodeKind node = 1 then visit node
        match node.shadowRoot with
        | Some shadow -> walk shadow true
        | None -> ()
        let mutable child = node.firstChild
        while child.IsSome do
            let c = child.Value
            walk c true
            child <- c.nextSibling
    walk root inclusive

let define (ctx: VmDom.Context) (self: RegistryState) (name: string) (ctor: JsValue) (options: JsValue) =
    ignore self
    let w = world ()
    if not (JsInterop.isCallable ctor) then
        Binding.typeError<unit> "Failed to execute 'define' on 'CustomElementRegistry': The provided value is not of type 'CustomElementConstructor'."
    if not (Reactions.isValidCustomElementName name) then
        Binding.throwDomException<unit> "SyntaxError"
            ("Failed to execute 'define' on 'CustomElementRegistry': \"" + name + "\" is not a valid custom element name")
    if w.Definitions |> List.exists (fun d -> d.Name = name) then
        notSupported<unit> ("the name \"" + name + "\" has already been used with this registry")
    if w.Definitions |> List.exists (fun d -> JsInterop.strictEquals d.Constructor ctor) then
        notSupported<unit> "this constructor has already been used with this registry"
    let extends =
        if JsInterop.valueKind options >= 6 then
            let value = JsInterop.get options "extends"
            if Binding.isUndefined value then None else Some (JsInterop.toString value)
        else None
    let localName =
        match extends with
        | Some e ->
            if Reactions.isValidCustomElementName e then
                notSupported<string> ("\"" + e + "\" is a valid custom element name and cannot be extended")
            else e
        | None -> name
    if w.DefinitionRunning then notSupported<unit> "a definition is already running"
    w.DefinitionRunning <- true
    let definition =
        try
            let prototype = JsInterop.get ctor "prototype"
            if JsInterop.valueKind prototype < 6 then
                Binding.typeError<unit> "Failed to execute 'define' on 'CustomElementRegistry': The 'prototype' property of the constructor is not an object."
            let connected = callback prototype "connectedCallback"
            let disconnected = callback prototype "disconnectedCallback"
            let adopted = callback prototype "adoptedCallback"
            let attributeChanged = callback prototype "attributeChangedCallback"
            let observed =
                if Binding.isUndefined attributeChanged then []
                else
                    let value = JsInterop.get ctor "observedAttributes"
                    if Binding.isUndefined value then [] else Observers.stringSequence value
            { Name = name; LocalName = localName; Constructor = ctor; Prototype = prototype
              ObservedAttributes = observed
              ConnectedCallback = connected; DisconnectedCallback = disconnected
              AdoptedCallback = adopted; AttributeChangedCallback = attributeChanged
              ConstructionStack = [] }
        finally
            w.DefinitionRunning <- false
    w.Definitions <- w.Definitions @ [ definition ]
    // Upgrade candidates: the document's elements of the definition, in shadow-including tree order.
    elements ctx.Document false (fun element ->
        if element.namespaceUri = Some htmlNamespace && localNameOf element = localName then
            let isValue = match tryNodeState element with Some s -> s.IsValue | None -> None
            let matches = if extends.IsSome then isValue = Some name else true
            if matches && Reactions.stateOf element = CeState.undefinedState then Reactions.enqueueUpgrade element definition)
    let resolved, pending = w.WhenDefined |> List.partition (fun (n, _, _) -> n = name)
    w.WhenDefined <- pending
    for _, _, resolve in resolved do Binding.callWith resolve (JsInterop.undefined ()) [ ctor ] |> ignore

let get (self: RegistryState) (name: string) : JsValue =
    ignore self
    match (world ()).Definitions |> List.tryFind (fun d -> d.Name = name) with
    | Some d -> d.Constructor
    | None -> JsInterop.undefined ()

let getName (self: RegistryState) (ctor: JsValue) : string option =
    ignore self
    match (world ()).Definitions |> List.tryFind (fun d -> JsInterop.strictEquals d.Constructor ctor) with
    | Some d -> Some d.Name
    | None -> None

let whenDefined (self: RegistryState) (name: string) : JsValue =
    ignore self
    let w = world ()
    let promiseCtor = JsInterop.get w.Realm.Global "Promise"
    if not (Reactions.isValidCustomElementName name) then
        let error =
            Binding.construct w.Realm (JsInterop.get w.Realm.Global "DOMException")
                [ JsInterop.ofString ("Failed to execute 'whenDefined' on 'CustomElementRegistry': \"" + name + "\" is not a valid custom element name")
                  JsInterop.ofString "SyntaxError" ]
        Binding.callWith (JsInterop.get promiseCtor "reject") promiseCtor [ error ]
    else
        match w.Definitions |> List.tryFind (fun d -> d.Name = name) with
        | Some d -> Binding.callWith (JsInterop.get promiseCtor "resolve") promiseCtor [ d.Constructor ]
        | None ->
            match w.WhenDefined |> List.tryFind (fun (n, _, _) -> n = name) with
            | Some (_, promise, _) -> promise
            | None ->
                let holder = JsInterop.newObject ()
                let executor =
                    JsInterop.export2 "executor" 2 (fun _ _ resolve _ ->
                        JsInterop.set holder "resolve" resolve
                        JsInterop.undefined ())
                let promise = Binding.construct w.Realm promiseCtor [ executor ]
                w.WhenDefined <- (name, promise, JsInterop.get holder "resolve") :: w.WhenDefined
                promise

let upgrade (self: RegistryState) (root: DomNode) =
    ignore self
    elements root true Reactions.tryUpgrade

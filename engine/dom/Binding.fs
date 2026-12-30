/// What the generated DOM bindings (engine/dom/Generated) are made of: defining interface
/// objects, prototypes and properties, and the WebIDL conversions of arguments and results.
/// Compiled by the typed front-end into the VM only (like engine/vm/VmDom.fs); see
/// docs/DOM-BINDINGS-DESIGN.md.
module Browser.DomBindings.Binding

open Browser
open Browser.MutableDom

/// The intrinsics the definitions use, read once per world.
type Realm = {
    Global: JsValue
    ObjectCtor: JsValue
    DefineProperty: JsValue
    SetPrototypeOf: JsValue
    ToStringTag: JsValue
    /// Interfaces whose interface object and prototype F# creates even when a global of the
    /// name exists (the QuoteLang surface publishes one class under several names).
    Owned: string list
    /// [LegacyUnforgeable] attributes (WebIDL §3.7.6): interface, name, accessor descriptor;
    /// defined on every instance (`applyUnforgeable`), not on the prototype.
    Unforgeable: ResizeArray<string * string * JsValue>
}

let private call (fn: JsValue) (receiver: JsValue) (values: JsValue list) =
    let array = JsInterop.newArray values.Length
    values |> List.iteri (fun i v -> JsInterop.setIndex array i v)
    JsInterop.invoke fn receiver array

// ---- exceptions ---------------------------------------------------------------------------

/// Throws `new TypeError(message)` of the page's realm. (`JsInterop.typeError` builds its error
/// from a runtime context slot, and in the engine's world that error has no `name`.)
let typeError<'T> (message: string) : 'T =
    let globalObject = JsInterop.globalThis ()
    let reflect = JsInterop.get globalObject "Reflect"
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 (JsInterop.ofString message)
    JsInterop.throwValue<'T> (call (JsInterop.get reflect "construct") reflect [ JsInterop.get globalObject "TypeError"; args ])

/// The legacy code of a DOMException name (WebIDL §3.14.1), 0 for the newer names.
let domExceptionCode (name: string) =
    match name with
    | "IndexSizeError" -> 1 | "HierarchyRequestError" -> 3 | "WrongDocumentError" -> 4
    | "InvalidCharacterError" -> 5 | "NoModificationAllowedError" -> 7 | "NotFoundError" -> 8
    | "NotSupportedError" -> 9 | "InUseAttributeError" -> 10 | "InvalidStateError" -> 11
    | "SyntaxError" -> 12 | "InvalidModificationError" -> 13 | "NamespaceError" -> 14
    | "InvalidAccessError" -> 15 | "TypeMismatchError" -> 17 | "SecurityError" -> 18
    | "NetworkError" -> 19 | "AbortError" -> 20 | "URLMismatchError" -> 21
    | "QuotaExceededError" -> 22 | "TimeoutError" -> 23 | "InvalidNodeTypeError" -> 24
    | "DataCloneError" -> 25
    | _ -> 0

/// Throws a DOMException of the given name (IndexSizeError, HierarchyRequestError, ...).
let throwDomException<'T> (name: string) (message: string) : 'T =
    let globalObject = JsInterop.globalThis ()
    let reflect = JsInterop.get globalObject "Reflect"
    let args = JsInterop.newArray 2
    JsInterop.setIndex args 0 (JsInterop.ofString message)
    JsInterop.setIndex args 1 (JsInterop.ofString name)
    JsInterop.throwValue<'T> (call (JsInterop.get reflect "construct") reflect [ JsInterop.get globalObject "DOMException"; args ])

let createRealm (owned: string list) : Realm =
    let globalObject = JsInterop.globalThis ()
    let objectCtor = JsInterop.get globalObject "Object"
    { Global = globalObject
      ObjectCtor = objectCtor
      DefineProperty = JsInterop.get objectCtor "defineProperty"
      SetPrototypeOf = JsInterop.get objectCtor "setPrototypeOf"
      ToStringTag = JsInterop.get (JsInterop.get globalObject "Symbol") "toStringTag"
      Owned = owned
      Unforgeable = ResizeArray<string * string * JsValue>() }

let setPrototype (realm: Realm) (target: JsValue) (prototype: JsValue) =
    call realm.SetPrototypeOf realm.ObjectCtor [ target; prototype ] |> ignore

let defineValueKey (realm: Realm) (target: JsValue) (key: JsValue) (value: JsValue) writable enumerable configurable =
    let descriptor = JsInterop.newObject ()
    JsInterop.set descriptor "value" value
    JsInterop.set descriptor "writable" (JsInterop.ofBoolean writable)
    JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean enumerable)
    JsInterop.set descriptor "configurable" (JsInterop.ofBoolean configurable)
    call realm.DefineProperty realm.ObjectCtor [ target; key; descriptor ] |> ignore

let defineValue realm target (name: string) value writable enumerable configurable =
    defineValueKey realm target (JsInterop.ofString name) value writable enumerable configurable

let private isObject (value: JsValue) =
    let kind = JsInterop.valueKind value
    kind = 6 || kind = 7 || kind = 8

let private getPrototypeOf (realm: Realm) (value: JsValue) =
    call (JsInterop.get realm.ObjectCtor "getPrototypeOf") realm.ObjectCtor [ value ]

let private hasOwnKey (realm: Realm) (target: JsValue) (key: JsValue) =
    isObject (call (JsInterop.get realm.ObjectCtor "getOwnPropertyDescriptor") realm.ObjectCtor [ target; key ])

/// Sets `[Symbol.toStringTag] = name` (non-writable, non-enumerable, configurable) on
/// `prototype` when it is an object (other than Object.prototype) without its own tag.
let ensureToStringTag (realm: Realm) (prototype: JsValue) (name: string) =
    if isObject prototype then
        let objectProto = JsInterop.get realm.ObjectCtor "prototype"
        if not (JsInterop.strictEquals prototype objectProto) && not (hasOwnKey realm prototype realm.ToStringTag) then
            defineValueKey realm prototype realm.ToStringTag (JsInterop.ofString name) false false true

/// The interface object and prototype of an interface; returns the prototype. An existing
/// global of the name (an interface the QuoteLang surface still defines) is reused unless the
/// realm owns the name, so prototype chains and identities the rest of that surface relies on
/// stay as they are while the interface moves member by member; when F# has the constructor,
/// a new interface object takes the existing one's place, with the existing prototype.
/// `construct` gets the constructor's `this` (the object `new` made, whose prototype is that of
/// the new target) and the arguments array.
let defineInterface (realm: Realm) (name: string) (parent: string option) (length: int)
                    (construct: (JsValue -> JsValue -> JsValue) option) : JsValue =
    let makeCtor () =
        JsInterop.exportConstructor name length (fun this args ->
            match construct with
            | Some make -> make this args
            | None -> typeError<JsValue> "Illegal constructor")
    let existingOpt =
        if List.contains name realm.Owned then None
        else
            let existing = JsInterop.get realm.Global name
            if JsInterop.isCallable existing then Some existing else None
    match existingOpt with
    | Some existing ->
        let prototype = JsInterop.get existing "prototype"
        if construct.IsSome then
            let ctor = makeCtor ()
            setPrototype realm ctor (getPrototypeOf realm existing)
            defineValue realm ctor "prototype" prototype false false false
            defineValue realm prototype "constructor" ctor true false true
            defineValue realm realm.Global name ctor true false true
        ensureToStringTag realm prototype name
        prototype
    | None ->
        let ctor = makeCtor ()
        let prototype = JsInterop.newObject ()
        match parent with
        | Some parentName ->
            let parentCtor = JsInterop.get realm.Global parentName
            if JsInterop.isCallable parentCtor then
                setPrototype realm prototype (JsInterop.get parentCtor "prototype")
                setPrototype realm ctor parentCtor
        | None -> ()
        defineValue realm ctor "prototype" prototype false false false
        defineValue realm prototype "constructor" ctor true false true
        defineValueKey realm prototype realm.ToStringTag (JsInterop.ofString name) false false true
        defineValue realm realm.Global name ctor true false true
        prototype

/// What a constructor returns: the object its implementation made, with the prototype of the
/// new target (a subclass's, for `class X extends Event`). Called without `new`, a TypeError.
let constructed (realm: Realm) (this: JsValue) (value: JsValue) : JsValue =
    if not (isObject this) || JsInterop.strictEquals this realm.Global then
        typeError<JsValue> "Please use the 'new' operator, this DOM object constructor cannot be called as a function."
    else
        let prototype = getPrototypeOf realm this
        if not (JsInterop.strictEquals (getPrototypeOf realm value) prototype) then setPrototype realm value prototype
        value

/// A dictionary argument (WebIDL §3.2.18): undefined, null or an object.
let dictionary (iface: string) (value: JsValue) : JsValue =
    let kind = JsInterop.valueKind value
    if kind <= 1 || isObject value then value
    else typeError<JsValue> ("Failed to construct '" + iface + "': The provided value is not of type '" + iface + "Init'.")

/// A member of a dictionary argument; undefined when absent.
let dictionaryValue (init: JsValue) (name: string) : JsValue =
    if isObject init then JsInterop.get init name else JsInterop.undefined ()

/// The prototype of an installed interface.
let prototypeOf (realm: Realm) (name: string) =
    JsInterop.get (JsInterop.get realm.Global name) "prototype"

/// A constant, on the interface object and on the prototype.
let constant (realm: Realm) (prototype: JsValue) (name: string) (value: JsValue) =
    let ctor = JsInterop.get prototype "constructor"
    for target in [ ctor; prototype ] do
        if not (JsInterop.has target name) then
            defineValue realm target name value false true false

/// An operation with a variadic argument: the callback gets the receiver and the arguments array.
let operation (realm: Realm) (prototype: JsValue) (name: string) (length: int) (body: JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export name length body) true true true

// Operations of 0 to 6 arguments: the callback gets the receiver, the number of arguments
// given and the arguments themselves (undefined when absent); no arguments array.
let operation0 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export0 name length body) true true true
let operation1 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export1 name length body) true true true
let operation2 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export2 name length body) true true true
let operation3 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export3 name length body) true true true
let operation4 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export4 name length body) true true true
let operation5 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export5 name length body) true true true
let operation6 (realm: Realm) prototype name length (body: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) =
    defineValue realm prototype name (JsInterop.export6 name length body) true true true

let attribute (realm: Realm) (prototype: JsValue) (name: string)
              (getter: JsValue -> JsValue) (setter: (JsValue -> JsValue -> unit) option) =
    let descriptor = JsInterop.newObject ()
    JsInterop.set descriptor "get" (JsInterop.export0 ("get " + name) 0 (fun this _ -> getter this))
    match setter with
    | Some set ->
        JsInterop.set descriptor "set"
            (JsInterop.export1 ("set " + name) 1 (fun this _ value ->
                set this value
                JsInterop.undefined ()))
    | None -> ()
    JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
    JsInterop.set descriptor "configurable" (JsInterop.ofBoolean true)
    call realm.DefineProperty realm.ObjectCtor [ prototype; JsInterop.ofString name; descriptor ] |> ignore

/// A [LegacyUnforgeable] attribute of `iface`: an accessor (enumerable, not configurable) each
/// instance gets as an own property when it is made (`applyUnforgeable`); one getter for all.
let unforgeableAttribute (realm: Realm) (iface: string) (name: string) (getter: JsValue -> JsValue) =
    let descriptor = JsInterop.newObject ()
    JsInterop.set descriptor "get" (JsInterop.export0 ("get " + name) 0 (fun this _ -> getter this))
    JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
    JsInterop.set descriptor "configurable" (JsInterop.ofBoolean false)
    realm.Unforgeable.Add((iface, name, descriptor))

/// Defines the [LegacyUnforgeable] attributes of the interfaces an instance implements on it.
let applyUnforgeable (realm: Realm) (interfaces: string list) (instance: JsValue) =
    for (iface, name, descriptor) in realm.Unforgeable do
        if List.contains iface interfaces then
            call realm.DefineProperty realm.ObjectCtor [ instance; JsInterop.ofString name; descriptor ] |> ignore

// ---- arguments ----------------------------------------------------------------------------

let arg (args: JsValue) (index: int) =
    if index < JsInterop.arrayLength args then JsInterop.getIndex args index else JsInterop.undefined ()

/// The arguments from `index` on (a variadic argument).
let rest (args: JsValue) (index: int) : JsValue list =
    let count = JsInterop.arrayLength args
    let mutable values = []
    let mutable i = count - 1
    while i >= index do
        values <- JsInterop.getIndex args i :: values
        i <- i - 1
    values

let isUndefined (value: JsValue) = JsInterop.strictEquals value (JsInterop.undefined ())

let private tooFewArguments (iface: string) (operation: string) (required: int) (present: int) =
    typeError<unit> (
        "Failed to execute '" + operation + "' on '" + iface + "': " + string required
        + (if required = 1 then " argument" else " arguments") + " required, but only "
        + string present + " present.")

/// WebIDL: fewer arguments than the operation requires is a TypeError. `args` is the array.
let requireArguments (iface: string) (operation: string) (required: int) (args: JsValue) =
    let present = JsInterop.arrayLength args
    if present < required then tooFewArguments iface operation required present

/// The same for a fixed-arity operation, from the count its callback receives.
let requireArgumentCount (iface: string) (operation: string) (required: int) (given: JsValue) =
    let present = JsInterop.toInt given
    if present < required then tooFewArguments iface operation required present

// ---- receivers and node arguments ---------------------------------------------------------

let anyNode (_: DomNode) = true

let receiver (_iface: string) (is: DomNode -> bool) (this: JsValue) : DomNode =
    match JsInterop.tryShared<DomNode> this with
    | Some node when is node -> node
    | _ -> typeError<DomNode> "Illegal invocation"

/// The receiver of a member of an interface whose objects are not nodes: `self` gives the
/// implementation's value for a JS value of the interface, if it is one.
let receiverOf (_iface: string) (self: JsValue -> 'T option) (this: JsValue) : 'T =
    match self this with
    | Some value -> value
    | None -> typeError<'T> "Illegal invocation"

let toNode (iface: string) (is: DomNode -> bool) (value: JsValue) : DomNode =
    match JsInterop.tryShared<DomNode> value with
    | Some node when is node -> node
    | _ -> typeError<DomNode> ("parameter is not of type '" + iface + "'")

let toNullableNode (iface: string) (is: DomNode -> bool) (value: JsValue) : DomNode option =
    if JsInterop.isNullOrUndefined value then None else Some (toNode iface is value)

let private initializedIds = System.Collections.Generic.HashSet<int>()
let mutable private nodeInitHook : (DomNode -> unit) option = None

let setNodeInitializer (fn: DomNode -> unit) =
    initializedIds.Clear()
    nodeInitHook <- Some fn

let resetNodeInitializer () =
    initializedIds.Clear()
    nodeInitHook <- None

let isNodeInitialized (node: DomNode) =
    initializedIds.Contains node.id

let ofNode (node: DomNode) : JsValue =
    match nodeInitHook with
    | Some fn ->
        if initializedIds.Add node.id then
            fn node
    | None -> ()
    JsInterop.ofShared node

let ofNodeOption (node: DomNode option) =
    match node with
    | Some n -> ofNode n
    | None -> JsInterop.nullValue ()

// ---- WebIDL conversions ---------------------------------------------------------------------

let toDOMString (value: JsValue) = JsInterop.toString value

/// USVString (WebIDL §3.2.11): ToString, then every lone surrogate becomes U+FFFD.
let toUSVString (value: JsValue) = Browser.WhatwgUrl.toScalarValues (JsInterop.toString value)

let toDOMStringLegacyNull (value: JsValue) =
    if JsInterop.strictEquals value (JsInterop.nullValue ()) then "" else JsInterop.toString value

let toNullableString (value: JsValue) : string option =
    if JsInterop.isNullOrUndefined value then None else Some (JsInterop.toString value)

let ofStringOption (value: string option) =
    match value with
    | Some s -> JsInterop.ofString s
    | None -> JsInterop.nullValue ()

let nullable (convert: JsValue -> 'T) (value: JsValue) : 'T option =
    if JsInterop.isNullOrUndefined value then None else Some (convert value)

let ofOption (convert: 'T -> JsValue) (value: 'T option) =
    match value with
    | Some v -> convert v
    | None -> JsInterop.nullValue ()

let ofInt64 (value: int64) = JsInterop.ofNumber (float value)

/// ToNumber, then NaN and the infinities to 0, then truncated (the integer part, as a float).
let private integerPart (value: JsValue) =
    let n = JsInterop.toNumber value
    if System.Double.IsNaN n || System.Double.IsInfinity n then 0.0
    elif n >= 0.0 then System.Math.Floor n
    else -(System.Math.Floor(-n))

/// n modulo 2^bits, in [0, 2^bits).
let private modulo (n: float) (bits: float) =
    let r = n - bits * System.Math.Floor(n / bits)
    if r >= bits then 0.0 else r

let toUnsignedLong (value: JsValue) : int64 = int64 (modulo (integerPart value) 4294967296.0)
let toLong (value: JsValue) : int = JsInterop.toInt value
let toUnsignedShort (value: JsValue) : int = int (modulo (integerPart value) 65536.0)
let toShort (value: JsValue) : int =
    let n = modulo (integerPart value) 65536.0
    int (if n >= 32768.0 then n - 65536.0 else n)
let toOctet (value: JsValue) : int = int (modulo (integerPart value) 256.0)
let toByte (value: JsValue) : int =
    let n = modulo (integerPart value) 256.0
    int (if n >= 128.0 then n - 256.0 else n)
let toLongLong (value: JsValue) : int64 = int64 (integerPart value)
let toUnsignedLongLong (value: JsValue) : int64 = int64 (integerPart value)

let toFiniteDouble (value: JsValue) : float =
    let n = JsInterop.toNumber value
    if System.Double.IsNaN n || System.Double.IsInfinity n then
        typeError<float> "The provided double value is non-finite."
    else n

// ---- calls into members not yet moved to F# --------------------------------------------------

/// Calls a method of a node through its prototype chain. For members that still live in the
/// QuoteLang surface (insertion and removal, which run custom element reactions there); goes
/// away as those members move here.
/// Calls `fn` with `this` and the arguments.
let callWith (fn: JsValue) (thisArg: JsValue) (values: JsValue list) : JsValue = call fn thisArg values

/// `Reflect.construct(ctor, values)`.
let construct (realm: Realm) (ctor: JsValue) (values: JsValue list) : JsValue =
    let reflect = JsInterop.get realm.Global "Reflect"
    let array = JsInterop.newArray values.Length
    values |> List.iteri (fun i v -> JsInterop.setIndex array i v)
    call (JsInterop.get reflect "construct") reflect [ ctor; array ]

let callMethod (target: JsValue) (name: string) (values: JsValue list) : JsValue =
    call (JsInterop.get target name) target values

/// WebIDL sequence conversion: read @@iterator once and visit each value in order.
let forEachSequence value method' (visit: JsValue -> unit) =
    if not (isObject value && JsInterop.isCallable method') then typeError<unit> "The provided value is not iterable."
    let empty = JsInterop.newArray 0
    let iterator = JsInterop.invoke method' value empty
    if not (isObject iterator) then typeError<unit> "The iterator is not an object."
    let next = JsInterop.get iterator "next"
    let mutable done' = false
    while not done' do
        let result = JsInterop.invoke next iterator empty
        if not (isObject result) then typeError<unit> "The iterator result is not an object."
        done' <- JsInterop.toBoolean (JsInterop.get result "done")
        if not done' then visit (JsInterop.get result "value")

/// Whether a `(Node or DOMString)...` argument list contains the node.
let nodesContain (values: JsValue list) (node: DomNode) =
    values |> List.exists (fun value ->
        match JsInterop.tryShared<DomNode> value with
        | Some n -> obj.ReferenceEquals(n, node)
        | None -> false)

/// The document that owns nodes created for this node.
let ownerOf (node: DomNode) =
    if nodeKind node = 9 then node else node.ownerDocument.Value

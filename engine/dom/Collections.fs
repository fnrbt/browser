/// NodeList, HTMLCollection, NamedNodeMap and DOMTokenList objects (DOM §4.2.10, §4.2.10.2,
/// §4.9.1, §7.1). Each is a Proxy whose handler is the collection's state: the traps answer
/// indices, `length` and (HTMLCollection, NamedNodeMap) supported names from the items, which
/// are recomputed when the tree changed since they were last computed (`Types.changed` advances
/// a world counter on every tree, attribute and text change). Everything else reaches the
/// target, an empty object whose prototype is the interface's, so the prototype's members and
/// `instanceof` work as usual. A static NodeList (querySelectorAll) has fixed items.
module Browser.DomBindings.Collections

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

[<RequireQualifiedAccess>]
module Kind =
    let staticList = 0
    let childNodes = 1
    let children = 2
    let byTagName = 3
    let byTagNameNS = 4
    let byClassName = 5
    let byName = 6
    let attributes = 7
    let tokens = 8
    /// HTMLOptionsCollection (a select's options) and a select's selectedOptions.
    let options = 9
    let selectedOptions = 10
    /// A form's elements (HTMLFormControlsCollection).
    let formControls = 11

[<SharedJsObject>]
type CollectionState = {
    Kind: int
    Root: DomNode
    /// The tag, class names, name or (DOMTokenList) attribute the collection is about.
    Key: string
    Namespace: string option
    mutable Version: int
    mutable Items: ResizeArray<DomNode>
    /// DOMTokenList: the token set.
    mutable Tokens: ResizeArray<string>
    mutable Proxy: JsValue
}

let private isElement (node: DomNode) = nodeKind node = 1

/// Descendant elements of `root` in tree order that satisfy `test`.
let private descendants (root: DomNode) (test: DomNode -> bool) (into: ResizeArray<DomNode>) =
    let rec walk (node: DomNode) =
        let mutable child = node.firstChild
        while child.IsSome do
            let c = child.Value
            if isElement c then
                if test c then into.Add c
                walk c
            elif nodeKind c = 11 then walk c
            child <- c.nextSibling
    walk root

let private isAsciiWhitespace (c: char) = c = ' ' || c = '\t' || c = '\n' || c = '\012' || c = '\r'

/// The ordered set parser (DOM §2.3, "ordered set parser").
let orderedSet (value: string) : ResizeArray<string> =
    let tokens = ResizeArray<string>()
    let mutable i = 0
    while i < value.Length do
        while i < value.Length && isAsciiWhitespace value.[i] do i <- i + 1
        let start = i
        while i < value.Length && not (isAsciiWhitespace value.[i]) do i <- i + 1
        if i > start then
            let token = value.Substring(start, i - start)
            if not (tokens.Contains token) then tokens.Add token
    tokens

let private attributeOf (element: DomNode) (name: string) = getAttribute element name

let private refresh (state: CollectionState) =
    let w = world ()
    // selectedOptions follows the options' selectedness, which no tree version counts.
    if (state.Version <> w.Version || state.Kind = Kind.selectedOptions) && state.Kind <> Kind.staticList then
        state.Version <- w.Version
        let items = ResizeArray<DomNode>()
        let root = state.Root
        let kind = state.Kind
        if kind = Kind.childNodes then
            let mutable child = root.firstChild
            while child.IsSome do
                items.Add child.Value
                child <- child.Value.nextSibling
        elif kind = Kind.children then
            let mutable child = root.firstChild
            while child.IsSome do
                if isElement child.Value then items.Add child.Value
                child <- child.Value.nextSibling
        elif kind = Kind.byTagName then
            let key = state.Key
            if key = "*" then descendants root (fun _ -> true) items
            else
                let lower = key.ToLowerInvariant()
                descendants root (fun e ->
                    if isHtmlElementInHtmlDocument e then qualifiedNameOf e = lower else qualifiedNameOf e = key) items
        elif kind = Kind.byTagNameNS then
            let key = state.Key
            descendants root (fun e ->
                (state.Namespace = Some "*" || e.namespaceUri = state.Namespace)
                && (key = "*" || localNameOf e = key)) items
        elif kind = Kind.byClassName then
            let classes = orderedSet state.Key
            if classes.Count > 0 then
                descendants root (fun e ->
                    match attributeOf e "class" with
                    | Some value ->
                        let own = orderedSet value
                        classes |> Seq.forall (fun c -> own.Contains c)
                    | None -> false) items
        elif kind = Kind.byName then
            let key = state.Key
            descendants root (fun e -> isHtmlElement e && attributeOf e "name" = Some key) items
        elif kind = Kind.tokens then
            state.Tokens <- orderedSet (attributeOf root state.Key |> Option.defaultValue "")
        elif kind = Kind.options then
            for o in Selects.optionsOf root do items.Add o
        elif kind = Kind.selectedOptions then
            for o in Selects.selectedOptions root do items.Add o
        elif kind = Kind.formControls then
            for c in FormOwner.elementsOf root do items.Add c
        state.Items <- items

let length (state: CollectionState) =
    refresh state
    if state.Kind = Kind.attributes then (Attributes.names state.Root).Length
    elif state.Kind = Kind.tokens then state.Tokens.Count
    else state.Items.Count

let itemAt (state: CollectionState) (index: int) : DomNode option =
    refresh state
    if index >= 0 && index < state.Items.Count then Some state.Items.[index] else None

let tokenAt (state: CollectionState) (index: int) : string option =
    refresh state
    if index >= 0 && index < state.Tokens.Count then Some state.Tokens.[index] else None

/// HTMLCollection's named items: the first element whose id is `name`, or, for an HTML
/// element, whose name attribute is.
let namedItem (state: CollectionState) (name: string) : DomNode option =
    if name = "" then None
    else
        refresh state
        state.Items |> Seq.tryFind (fun e ->
            attributeOf e "id" = Some name || (isHtmlElement e && attributeOf e "name" = Some name))

/// The supported property names of an HTMLCollection, in order.
let private supportedNames (state: CollectionState) : string list =
    refresh state
    let names = ResizeArray<string>()
    for e in state.Items do
        match attributeOf e "id" with
        | Some id when id <> "" && not (names.Contains id) -> names.Add id
        | _ -> ()
        if isHtmlElement e then
            match attributeOf e "name" with
            | Some n when n <> "" && not (names.Contains n) -> names.Add n
            | _ -> ()
    List.ofSeq names

// ---- the traps ---------------------------------------------------------------------------------

/// The array index a property key stands for, or -1.
let internal indexOfKey (key: JsValue) : int =
    let kind = JsInterop.valueKind key
    if kind = 4 then
        let n = JsInterop.toNumber key
        if n >= 0.0 && n < 2147483647.0 && n = float (int n) then int n else -1
    elif kind = 5 then
        let s = JsInterop.toString key
        if s.Length = 0 || s.Length > 10 || (s.Length > 1 && s.[0] = '0') then -1
        elif s |> Seq.forall (fun c -> c >= '0' && c <= '9') then
            let mutable n = 0L
            for c in s do n <- n * 10L + int64 (int c - int '0')
            if n < 2147483647L then int n else -1
        else -1
    else -1

/// The value an index of the collection has, or undefined.
let private indexed (state: CollectionState) (index: int) : JsValue =
    if state.Kind = Kind.attributes then
        let names = Attributes.names state.Root
        if index < names.Length then Attributes.attrNode state.Root (List.item index names) else JsInterop.undefined ()
    elif state.Kind = Kind.tokens then
        match tokenAt state index with
        | Some token -> JsInterop.ofString token
        | None -> JsInterop.undefined ()
    else
        match itemAt state index with
        | Some node -> Binding.ofNode node
        | None -> JsInterop.undefined ()

/// An HTMLCollection (or HTMLOptionsCollection).
let isHtmlCollection (state: CollectionState) =
    state.Kind = Kind.children || state.Kind = Kind.byTagName || state.Kind = Kind.byTagNameNS
    || state.Kind = Kind.byClassName || state.Kind = Kind.options || state.Kind = Kind.selectedOptions
    || state.Kind = Kind.formControls

/// The value a (non-index) name of the collection has, or undefined: HTMLCollection's named
/// items, NamedNodeMap's attributes by qualified name.
let private named (state: CollectionState) (target: JsValue) (key: JsValue) : JsValue =
    if JsInterop.valueKind key <> 5 then JsInterop.undefined ()
    elif state.Kind = Kind.attributes then
        let name = JsInterop.toString key
        if List.contains name (Attributes.names state.Root) && not (JsInterop.has target name) then
            Attributes.attrNode state.Root name
        else JsInterop.undefined ()
    elif isHtmlCollection state then
        let name = JsInterop.toString key
        if JsInterop.has target name then JsInterop.undefined ()
        else
            match namedItem state name with
            | Some node -> Binding.ofNode node
            | None -> JsInterop.undefined ()
    else JsInterop.undefined ()

let private reflect name = JsInterop.get (JsInterop.get (world ()).Realm.Global "Reflect") name

let private stateOfHandler (handler: JsValue) =
    match JsInterop.tryShared<CollectionState> handler with
    | Some state -> state
    | None -> Binding.typeError<CollectionState> "Illegal invocation"

let private descriptor (value: JsValue) (enumerable: bool) =
    let d = JsInterop.newObject ()
    JsInterop.set d "value" value
    JsInterop.set d "writable" (JsInterop.ofBoolean false)
    JsInterop.set d "enumerable" (JsInterop.ofBoolean enumerable)
    JsInterop.set d "configurable" (JsInterop.ofBoolean true)
    d

/// The select of an HTMLOptionsCollection gets `count` new option elements, at its end.
let appendNewOptions (state: CollectionState) (count: int) =
    let w = world ()
    let ctx = w.Ctx
    let document = documentOf state.Root
    for _ in 1 .. count do
        let option = Reactions.createElement ctx document "option" (Some htmlNamespace) None true
        Tree.insert ctx option state.Root None false

/// Removes the option at the index (if any) from its parent.
let removeOptionAt (state: CollectionState) (index: int) =
    match itemAt state index with
    | Some option -> Tree.remove option false
    | None -> ()

/// HTMLOptionsCollection's indexed setter (HTML §2.6.4.2): null removes the option at the
/// index; an option past the end is appended after new empty options filling the gap; one
/// within replaces the option there.
let private setOption (state: CollectionState) (index: int) (value: JsValue) =
    if JsInterop.isNullOrUndefined value then removeOptionAt state index
    else
        match JsInterop.tryShared<DomNode> value with
        | Some option when isHtmlElement option && localNameOf option = "option" ->
            let count = length state
            let n = index - count
            if n > 0 then appendNewOptions state n
            if n >= 0 then Tree.preInsert (world ()).Ctx "appendChild" option state.Root None |> ignore
            else
                match itemAt state index with
                | Some existing ->
                    match treeParent existing with
                    | Some parent -> Tree.replace (world ()).Ctx existing option parent |> ignore
                    | None -> ()
                | None -> ()
        | _ ->
            Binding.typeError<unit>
                "Failed to set an indexed property on 'HTMLOptionsCollection': parameter 2 is not of type 'HTMLOptionElement'."

/// The handler prototype: get, has, ownKeys, getOwnPropertyDescriptor, set, defineProperty,
/// deleteProperty.
let createTraps () : JsValue =
    let traps = JsInterop.newObject ()
    JsInterop.set traps "get" (JsInterop.export3 "get" 3 (fun handler _ target key receiver ->
        let state = stateOfHandler handler
        if JsInterop.strictEquals key (world ()).CollectionKey then handler
        else
            let index = indexOfKey key
            if index >= 0 then indexed state index
            elif JsInterop.valueKind key = 5 && JsInterop.toString key = "length" then JsInterop.ofInt (length state)
            else
                let value = named state target key
                if Binding.isUndefined value then
                    Binding.callWith (reflect "get") (JsInterop.undefined ()) [ target; key; receiver ]
                else value))
    JsInterop.set traps "has" (JsInterop.export2 "has" 2 (fun handler _ target key ->
        let state = stateOfHandler handler
        let index = indexOfKey key
        if index >= 0 then JsInterop.ofBoolean (index < length state)
        elif not (Binding.isUndefined (named state target key)) then JsInterop.ofBoolean true
        else Binding.callWith (reflect "has") (JsInterop.undefined ()) [ target; key ]))
    JsInterop.set traps "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun handler _ target key ->
        let state = stateOfHandler handler
        let index = indexOfKey key
        if index >= 0 then
            let value = indexed state index
            if Binding.isUndefined value then JsInterop.undefined () else descriptor value true
        else
            let value = named state target key
            if Binding.isUndefined value then
                Binding.callWith (reflect "getOwnPropertyDescriptor") (JsInterop.undefined ()) [ target; key ]
            else descriptor value false))
    JsInterop.set traps "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun handler _ target ->
        let state = stateOfHandler handler
        let count = length state
        let names =
            if state.Kind = Kind.attributes then Attributes.names state.Root
            elif isHtmlCollection state then supportedNames state
            else []
        let own = Binding.callWith (reflect "ownKeys") (JsInterop.undefined ()) [ target ]
        let ownCount = JsInterop.arrayLength own
        let keys = JsInterop.newArray (count + names.Length + ownCount)
        let mutable n = 0
        for i in 0 .. count - 1 do
            JsInterop.setIndex keys n (JsInterop.ofString (string i))
            n <- n + 1
        for name in names do
            JsInterop.setIndex keys n (JsInterop.ofString name)
            n <- n + 1
        for i in 0 .. ownCount - 1 do
            JsInterop.setIndex keys n (JsInterop.getIndex own i)
            n <- n + 1
        keys))
    // Indices and names are read-only: assigning one does nothing (a TypeError in strict code);
    // an HTMLOptionsCollection's indices have a setter.
    JsInterop.set traps "set" (JsInterop.export4 "set" 4 (fun handler _ target key value receiver ->
        let state = stateOfHandler handler
        let index = indexOfKey key
        if index >= 0 && state.Kind = Kind.options then
            Reactions.scope (fun () -> setOption state index value)
            JsInterop.ofBoolean true
        elif index >= 0 || not (Binding.isUndefined (named state target key)) then JsInterop.ofBoolean false
        else Binding.callWith (reflect "set") (JsInterop.undefined ()) [ target; key; value; receiver ]))
    JsInterop.set traps "defineProperty" (JsInterop.export3 "defineProperty" 3 (fun handler _ target key desc ->
        let state = stateOfHandler handler
        if indexOfKey key >= 0 then JsInterop.ofBoolean false
        else
            ignore state
            Binding.callWith (reflect "defineProperty") (JsInterop.undefined ()) [ target; key; desc ]))
    JsInterop.set traps "deleteProperty" (JsInterop.export2 "deleteProperty" 2 (fun handler _ target key ->
        let state = stateOfHandler handler
        let index = indexOfKey key
        if index >= 0 then JsInterop.ofBoolean (index >= length state)
        else Binding.callWith (reflect "deleteProperty") (JsInterop.undefined ()) [ target; key ]))
    traps

/// A new collection object of the interface `iface`.
let private create (iface: string) (kind: int) (root: DomNode) (key: string) (ns: string option) (items: ResizeArray<DomNode>) =
    let w = world ()
    let state =
        { Kind = kind; Root = root; Key = key; Namespace = ns; Version = -1; Items = items
          Tokens = ResizeArray<string>(); Proxy = JsInterop.undefined () }
    let handler = JsInterop.ofShared state
    Binding.setPrototype w.Realm handler w.CollectionTraps
    let target =
        Binding.callWith (JsInterop.get w.Realm.ObjectCtor "create") w.Realm.ObjectCtor [ prototypeNamed iface ]
    let proxy = Binding.construct w.Realm (JsInterop.get w.Realm.Global "Proxy") [ target; handler ]
    state.Proxy <- proxy
    proxy

/// The collection's state behind a collection object, if it is one.
let stateOf (value: JsValue) : CollectionState option =
    if JsInterop.valueKind value < 6 then None
    else
        let w = world ()
        let found = Binding.callWith (reflect "get") (JsInterop.undefined ()) [ value; w.CollectionKey ]
        JsInterop.tryShared<CollectionState> found

let staticNodeListResize (items: ResizeArray<DomNode>) : JsValue =
    let w = world ()
    let list =
        Binding.callWith (JsInterop.get w.Realm.ObjectCtor "create") w.Realm.ObjectCtor [ prototypeNamed "NodeList" ]
    for i = 0 to items.Count - 1 do
        JsInterop.setIndex list i (Binding.ofNode items.[i])
    Binding.defineValue w.Realm list "length" (JsInterop.ofInt items.Count) false false true
    let state =
        { Kind = Kind.staticList; Root = w.Ctx.Document; Key = ""; Namespace = None; Version = -1
          Items = items; Tokens = ResizeArray<string>(); Proxy = list }
    Binding.defineValueKey w.Realm list w.CollectionKey (JsInterop.ofShared state) false false false
    list

let staticNodeList (nodes: DomNode list) : JsValue =
    let items = ResizeArray<DomNode>()
    for n in nodes do items.Add n
    staticNodeListResize items

/// childNodes ([SameObject]).
let childNodes (node: DomNode) : JsValue =
    let state = nodeState node
    match state.ChildNodes with
    | Some list -> list
    | None ->
        let list = create "NodeList" Kind.childNodes node "" None (ResizeArray<DomNode>())
        state.ChildNodes <- Some list
        list

/// children ([SameObject]).
let children (node: DomNode) : JsValue =
    let state = nodeState node
    match state.Children with
    | Some list -> list
    | None ->
        let list = create "HTMLCollection" Kind.children node "" None (ResizeArray<DomNode>())
        state.Children <- Some list
        list

let byTagName (root: DomNode) (qualifiedName: string) =
    create "HTMLCollection" Kind.byTagName root qualifiedName None (ResizeArray<DomNode>())

let byTagNameNS (root: DomNode) (ns: string option) (localName: string) =
    create "HTMLCollection" Kind.byTagNameNS root localName ns (ResizeArray<DomNode>())

let byClassName (root: DomNode) (classNames: string) =
    create "HTMLCollection" Kind.byClassName root classNames None (ResizeArray<DomNode>())

let byName (root: DomNode) (name: string) =
    create "NodeList" Kind.byName root name None (ResizeArray<DomNode>())

/// A select's options ([SameObject]: an HTMLOptionsCollection).
let options (select: DomNode) : JsValue =
    let state = nodeState select
    match state.Options with
    | Some list -> list
    | None ->
        let list = create "HTMLOptionsCollection" Kind.options select "" None (ResizeArray<DomNode>())
        state.Options <- Some list
        list

/// The index properties of a select (WebIDL indexed getter and setter of HTMLSelectElement):
/// own accessors 0 .. length - 1 on the element, kept in step with its options by
/// `syncSelectIndices` (the JS engine has no Proxy in a prototype chain, and the element is
/// the node itself), so `i in select` holds exactly for the indices. Setting `select[length]`
/// therefore makes an ordinary property instead of appending. The getter and setter of an
/// index are shared by every select and find theirs through `this`.
let private selectIndexAccessor (index: int) : JsValue * JsValue =
    let w = world ()
    while w.SelectIndexAccessors.Count <= index do
        let i = w.SelectIndexAccessors.Count
        let getter =
            JsInterop.export0 "get" 0 (fun this _ ->
                match JsInterop.tryShared<DomNode> this with
                | Some select ->
                    match stateOf (options select) with
                    | Some state -> indexed state i
                    | None -> JsInterop.undefined ()
                | None -> JsInterop.undefined ())
        let setter =
            JsInterop.export1 "set" 1 (fun this _ value ->
                match JsInterop.tryShared<DomNode> this with
                | Some select ->
                    match stateOf (options select) with
                    | Some state -> Reactions.scope (fun () -> setOption state i value)
                    | None -> ()
                | None -> ()
                JsInterop.undefined ())
        w.SelectIndexAccessors.Add((getter, setter))
    w.SelectIndexAccessors.[index]

let syncSelectIndices (select: DomNode) =
    let w = world ()
    let state = nodeState select
    let target = Binding.ofNode select
    let count = Selects.optionsOf select |> List.length
    for i in state.SelectIndexCount .. count - 1 do
        let (getter, setter) = selectIndexAccessor i
        let descriptor = JsInterop.newObject ()
        JsInterop.set descriptor "get" getter
        JsInterop.set descriptor "set" setter
        JsInterop.set descriptor "enumerable" (JsInterop.ofBoolean true)
        JsInterop.set descriptor "configurable" (JsInterop.ofBoolean true)
        Binding.callWith w.Realm.DefineProperty w.Realm.ObjectCtor [ target; JsInterop.ofString (string i); descriptor ] |> ignore
    for i in count .. state.SelectIndexCount - 1 do
        JsInterop.delete target (string i) |> ignore
    state.SelectIndexCount <- count

/// A select's selectedOptions ([SameObject]).
let selectedOptions (select: DomNode) : JsValue =
    let state = nodeState select
    match state.SelectedOptions with
    | Some list -> list
    | None ->
        let list = create "HTMLCollection" Kind.selectedOptions select "" None (ResizeArray<DomNode>())
        state.SelectedOptions <- Some list
        list

/// A form's elements ([SameObject]: an HTMLFormControlsCollection).
let formElements (form: DomNode) : JsValue =
    let state = nodeState form
    match state.FormElements with
    | Some list -> list
    | None ->
        let list = create "HTMLFormControlsCollection" Kind.formControls form "" None (ResizeArray<DomNode>())
        state.FormElements <- Some list
        list

/// attributes ([SameObject]).
let attributes (element: DomNode) : JsValue =
    let state = nodeState element
    match state.Attributes with
    | Some map -> map
    | None ->
        let map = create "NamedNodeMap" Kind.attributes element "" None (ResizeArray<DomNode>())
        state.Attributes <- Some map
        map

/// classList / part ([SameObject]) and other DOMTokenLists of an attribute.
let tokenList (element: DomNode) (attribute: string) : JsValue =
    let state = nodeState element
    if attribute = "class" then
        match state.ClassList with
        | Some list -> list
        | None ->
            let list = create "DOMTokenList" Kind.tokens element attribute None (ResizeArray<DomNode>())
            state.ClassList <- Some list
            list
    elif attribute = "part" then
        match state.Part with
        | Some list -> list
        | None ->
            let list = create "DOMTokenList" Kind.tokens element attribute None (ResizeArray<DomNode>())
            state.Part <- Some list
            list
    else
        create "DOMTokenList" Kind.tokens element attribute None (ResizeArray<DomNode>())

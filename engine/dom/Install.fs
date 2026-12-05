/// Installs the generated DOM bindings in a world, after the QuoteLang surface (whose
/// interfaces the bindings extend until they move here), and gives the node kinds whose
/// interfaces F# owns their prototypes.
module Browser.DomBindings.Install

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

/// Event and the subclasses generated from their init dictionaries (tools/dom-bindgen
/// `dictionaryEvents`): the constructors of the events the host fires.
let private eventInterfaces =
    [ "Event"; "CustomEvent"; "UIEvent"; "MouseEvent"; "PointerEvent"; "WheelEvent"; "KeyboardEvent"; "FocusEvent"
      "InputEvent"; "CompositionEvent"; "ErrorEvent"; "PromiseRejectionEvent"; "MessageEvent"; "HashChangeEvent"
      "PopStateEvent"; "PageTransitionEvent"; "ProgressEvent"; "AnimationEvent"; "TransitionEvent"; "SubmitEvent"; "CloseEvent" ]

/// Interfaces F# creates even though the QuoteLang surface publishes a global of the name
/// (it publishes one class as Text, CharacterData and Comment; its MutationObserver and
/// CustomElementRegistry are replaced whole).
let private owned =
    [ "CharacterData"; "Text"; "Comment"; "MutationObserver"; "MutationRecord"; "CustomElementRegistry"
      "NodeList"; "HTMLCollection"; "NamedNodeMap"; "DOMTokenList"; "Attr"
      "AbortController"; "AbortSignal"; "SVGElement"; "HTMLFormElement" ] @ eventInterfaces

/// Own properties the QuoteLang surface puts on the document node that would hide the
/// Document, Node and ParentNode members F# now defines on the prototypes.
let private shadowedDocumentMembers =
    [ "createElement"; "createElementNS"; "createTextNode"; "createComment"; "createDocumentFragment"
      "getElementById"; "getElementsByTagName"; "getElementsByClassName"; "querySelector"; "querySelectorAll"
      "importNode"; "contains"; "documentElement"; "head"; "body"; "nodeType"; "nodeName"
      "ownerDocument"; "parentNode"; "parentElement" ]

/// DOMException (WebIDL §3.14.1), when the world has none: an Error with a name and a code.
let private installDomException (realm: Binding.Realm) =
    if not (JsInterop.isCallable (JsInterop.get realm.Global "DOMException")) then
        let prototype = JsInterop.newObject ()
        Binding.setPrototype realm prototype (JsInterop.get (JsInterop.get realm.Global "Error") "prototype")
        let ctor =
            JsInterop.export "DOMException" 0 (fun _ args ->
                let message = Binding.arg args 0
                let name = Binding.arg args 1
                let name = if Binding.isUndefined name then "Error" else JsInterop.toString name
                let error = JsInterop.newObject ()
                Binding.setPrototype realm error prototype
                Binding.defineValue realm error "message"
                    (JsInterop.ofString (if Binding.isUndefined message then "" else JsInterop.toString message)) true false true
                Binding.defineValue realm error "name" (JsInterop.ofString name) true false true
                Binding.defineValue realm error "code" (JsInterop.ofInt (Binding.domExceptionCode name)) true false true
                error)
        Binding.defineValue realm ctor "prototype" prototype false false false
        Binding.defineValue realm prototype "constructor" ctor true false true
        Binding.defineValue realm prototype "name" (JsInterop.ofString "Error") true false true
        Binding.defineValue realm prototype "message" (JsInterop.ofString "") true false true
        for name, code in [ "INDEX_SIZE_ERR", 1; "DOMSTRING_SIZE_ERR", 2; "HIERARCHY_REQUEST_ERR", 3
                            "WRONG_DOCUMENT_ERR", 4; "INVALID_CHARACTER_ERR", 5; "NO_DATA_ALLOWED_ERR", 6
                            "NO_MODIFICATION_ALLOWED_ERR", 7; "NOT_FOUND_ERR", 8; "NOT_SUPPORTED_ERR", 9
                            "INUSE_ATTRIBUTE_ERR", 10; "INVALID_STATE_ERR", 11; "SYNTAX_ERR", 12
                            "INVALID_MODIFICATION_ERR", 13; "NAMESPACE_ERR", 14; "INVALID_ACCESS_ERR", 15
                            "VALIDATION_ERR", 16; "TYPE_MISMATCH_ERR", 17; "SECURITY_ERR", 18; "NETWORK_ERR", 19
                            "ABORT_ERR", 20; "URL_MISMATCH_ERR", 21; "QUOTA_EXCEEDED_ERR", 22; "TIMEOUT_ERR", 23
                            "INVALID_NODE_TYPE_ERR", 24; "DATA_CLONE_ERR", 25 ] do
            Binding.constant realm prototype name (JsInterop.ofInt code)
        Binding.defineValue realm realm.Global "DOMException" ctor true false true

/// The world's state, the per-world JS functions it calls, and the tree's hooks.
let private createWorld (ctx: VmDom.Context) (realm: Binding.Realm) =
    let failedMarker = JsInterop.newObject ()
    let reportAndFail =
        JsInterop.export1 "reportException" 1 (fun _ _ error ->
            let w = world ()
            w.PendingErrors <- error :: w.PendingErrors
            failedMarker)
    let symbolCtor = JsInterop.get realm.Global "Symbol"
    let world =
        { Ctx = ctx; Realm = realm
          MutationObservers = []; NextObserver = 0; MutationMicrotaskQueued = false; Suppress = 0
          NotifyTask = JsInterop.undefined ()
          Definitions = []; WhenDefined = []; DefinitionRunning = false
          ReactionStack = []; Backup = ResizeArray<DomNode>(); BackupQueued = false; BackupTask = JsInterop.undefined ()
          Version = 0; Prototypes = []; CollectionTraps = JsInterop.undefined ()
          CollectionKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "collection" ]
          Failed = failedMarker; ReportAndFail = reportAndFail
          Window = newTargetState realm.Global false
          TargetKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "eventTarget" ]
          EventTargetPrototype = JsInterop.undefined (); EventConstructors = []
          Performance = JsInterop.get realm.Global "performance"
          ReportingError = false
          Swallow = JsInterop.export1 "swallow" 1 (fun _ _ _ -> JsInterop.undefined ())
          PendingErrors = []; Reporter = Events.reportError
          CurrentEvent = JsInterop.undefined (); HostTask = false; CallbackDepth = 0
          FollowHyperlink = ignore; MicrotaskCheckpoint = ignore; ClickInProgress = []
          SubmitForm = (fun _ _ _ _ -> ()); FiringSubmission = []; EditingControls = false
          FormDefaults = System.Collections.Generic.Dictionary<int, string option * bool>() }
    setWorld world
    world.NotifyTask <- Observers.createNotifyTask ()
    world.BackupTask <- Reactions.createBackupTask ()
    world.CollectionTraps <- Collections.createTraps ()

/// The tree's hooks: every change invalidates the collections; a removal adds transient
/// observers; insertions and removals queue custom element reactions; a mutation made outside
/// the tree algorithms (the parser, innerHTML) queues its record; an attribute change queues the
/// attributeChangedCallback.
let private installHooks (ctx: VmDom.Context) =
    let hooks = ctx.Factory.hooks
    let previousChildren = hooks.childrenChanged
    hooks.childrenChanged <- Some (fun parent added removed ->
        match previousChildren with
        | Some f -> f parent added removed
        | None -> ()
        changed ()
        if not removed.IsEmpty then
            Observers.addTransientObservers parent removed
            Reactions.removed parent removed
        if not added.IsEmpty then Reactions.inserted parent added)
    let previousValue = hooks.valueChanged
    hooks.valueChanged <- Some (fun node attribute ->
        match previousValue with
        | Some f -> f node attribute
        | None -> ()
        changed ())
    hooks.attributeChanged <- Some (fun node name value -> Events.attributeChanged node name value)
    hooks.record <- Some (fun kind target attr oldValue added removed previous next ->
        Observers.fromPrimitive kind target attr oldValue added removed previous next
        match attr with
        | Some qualified when kind = "attributes" && Reactions.isCustom target ->
            let name = Attributes.identity target qualified
            Reactions.attributeChanged target name.Local oldValue (getAttribute target qualified) name.Namespace
        | _ -> ())

/// What WebIDL gives interfaces with an indexed getter or a value iterator: the iteration
/// methods of %Array.prototype%; and the members the generator does not make (the stringifier
/// of DOMTokenList, classList's [PutForwards=value], the Node members an Attr answers).
let private installExtras (realm: Binding.Realm) =
    let arrayPrototype = JsInterop.get (JsInterop.get realm.Global "Array") "prototype"
    let iterator = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
    let values = JsInterop.get arrayPrototype "values"
    for name in [ "NodeList"; "HTMLCollection"; "NamedNodeMap"; "DOMTokenList" ] do
        let prototype = Binding.prototypeOf realm name
        Binding.defineValueKey realm prototype iterator values true false true
        if name = "NodeList" || name = "DOMTokenList" then
            for method in [ "entries"; "keys"; "values"; "forEach" ] do
                Binding.defineValue realm prototype method (JsInterop.get arrayPrototype method) true true true
    let tokenList = Binding.prototypeOf realm "DOMTokenList"
    Binding.defineValue realm tokenList "toString"
        (JsInterop.export0 "toString" 0 (fun this _ ->
            JsInterop.ofString (Browser.DomImpl.DOMTokenList.get_value (Binding.receiverOf "DOMTokenList" Browser.DomImpl.DOMTokenList.receiver this))))
        true true true
    Binding.attribute realm (Binding.prototypeOf realm "Element") "classList"
        (fun this -> Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class")
        (Some (fun this value ->
            let list = Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class"
            JsInterop.set list "value" value))
    let attr = Binding.prototypeOf realm "Attr"
    let self this = Binding.receiverOf "Attr" Browser.DomImpl.Attr.receiver this
    Binding.attribute realm attr "nodeType" (fun _ -> JsInterop.ofInt 2) None
    Binding.attribute realm attr "nodeName" (fun this -> JsInterop.ofString (Browser.DomImpl.Attr.get_name (self this))) None
    for name in [ "nodeValue"; "textContent" ] do
        Binding.attribute realm attr name
            (fun this -> JsInterop.ofString (Browser.DomImpl.Attr.get_value (self this)))
            (Some (fun this value ->
                Reactions.scope (fun () ->
                    Browser.DomImpl.Attr.set_value (world ()).Ctx (self this) (Binding.toDOMString value))))
    Binding.attribute realm attr "ownerDocument" (fun this -> JsInterop.ofShared (self this).Document) None
    Binding.attribute realm attr "parentNode" (fun this -> ignore (self this); JsInterop.nullValue ()) None

/// The HTML element interface objects (HTMLElement, HTMLParagraphElement, ...) become the HTML
/// element constructors (HTML §3.2.3) that custom element constructors reach through `super()`,
/// keeping the prototypes HTML elements have; window.customElements becomes the F# registry.
let private installCustomElements (realm: Binding.Realm) =
    let replace (name: string) (htmlElement: bool) (parent: JsValue) =
        let existing = JsInterop.get realm.Global name
        let prototype = JsInterop.get existing "prototype"
        let ctor = JsInterop.export name 0 (fun this _ -> Reactions.htmlElementConstructor htmlElement this)
        Binding.defineValue realm ctor "prototype" prototype false false false
        Binding.defineValue realm prototype "constructor" ctor true false true
        Binding.setPrototype realm ctor parent
        Binding.defineValue realm realm.Global name ctor true false true
        ctor
    let htmlElement = replace "HTMLElement" true (JsInterop.get realm.Global "Element")
    let names = Binding.callWith (JsInterop.get realm.ObjectCtor "getOwnPropertyNames") realm.ObjectCtor [ realm.Global ]
    for i in 0 .. JsInterop.arrayLength names - 1 do
        let name = JsInterop.toString (JsInterop.getIndex names i)
        if name.StartsWith "HTML" && name.EndsWith "Element" && name <> "HTMLElement"
           && JsInterop.isCallable (JsInterop.get realm.Global name)
           && JsInterop.valueKind (JsInterop.get (JsInterop.get realm.Global name) "prototype") >= 6 then
            replace name false htmlElement |> ignore
    let registry = JsInterop.ofShared ({ Global = realm.Global } : Browser.DomImpl.CustomElementRegistry.RegistryState)
    Binding.setPrototype realm registry (Binding.prototypeOf realm "CustomElementRegistry")
    Binding.defineValue realm realm.Global "customElements" registry true false true

/// The window is an event target (Window.prototype, under EventTarget.prototype, on the global
/// object's prototype chain; addEventListener and co. also as its own properties, which ShadyDOM
/// saves as the "native" ones, also under __shady_native_*); reportError reports through the
/// window's error event; the host's events are made with the event constructors.
let private installEvents (realm: Binding.Realm) =
    let w = world ()
    w.EventTargetPrototype <- Binding.prototypeOf realm "EventTarget"
    w.EventConstructors <- eventInterfaces |> List.map (fun name -> name, JsInterop.get realm.Global name)
    let objectPrototype = JsInterop.get realm.ObjectCtor "prototype"
    let getPrototypeOf = JsInterop.get realm.ObjectCtor "getPrototypeOf"
    if JsInterop.strictEquals (Binding.callWith getPrototypeOf realm.ObjectCtor [ realm.Global ]) objectPrototype then
        Binding.setPrototype realm realm.Global (Binding.prototypeOf realm "Window")
    for name in [ "addEventListener"; "removeEventListener"; "dispatchEvent" ] do
        let fn = JsInterop.get w.EventTargetPrototype name
        Binding.defineValue realm realm.Global name fn true true true
        Binding.defineValue realm realm.Global ("__shady_native_" + name) fn true false true
    Binding.defineValue realm realm.Global "reportError"
        (JsInterop.export1 "reportError" 1 (fun _ argc error ->
            Binding.requireArgumentCount "Window" "reportError" 1 argc
            Events.reportError error
            JsInterop.undefined ()))
        true true true

let install (ctx: VmDom.Context) =
    let realm = Binding.createRealm owned
    installDomException realm
    createWorld ctx realm
    All.install realm ctx
    installExtras realm
    installCustomElements realm
    installEvents realm
    installHooks ctx
    let document = JsInterop.ofShared ctx.Document
    for name in shadowedDocumentMembers do JsInterop.delete document name |> ignore
    let textPrototype = Binding.prototypeOf realm "Text"
    let commentPrototype = Binding.prototypeOf realm "Comment"
    // Elements whose interface F# defines and the QuoteLang surface does not give them.
    let svgPrototype = Binding.prototypeOf realm "SVGElement"
    let framesetPrototype = Binding.prototypeOf realm "HTMLFrameSetElement"
    let formPrototype = Binding.prototypeOf realm "HTMLFormElement"
    let assign (node: DomNode) =
        match node.kind with
        | TextNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) textPrototype
        | CommentNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) commentPrototype
        | ElementNode _ ->
            if node.namespaceUri = Some svgNamespace then Binding.setPrototype realm (JsInterop.ofShared node) svgPrototype
            elif isHtmlElement node && localNameOf node = "frameset" then
                Binding.setPrototype realm (JsInterop.ofShared node) framesetPrototype
            elif isHtmlElement node && localNameOf node = "form" then
                Binding.setPrototype realm (JsInterop.ofShared node) formPrototype
            Events.elementCreated node
        | _ -> ()
    let previous = ctx.Factory.created
    ctx.Factory.created <- Some (fun node ->
        match previous with
        | Some created -> created node
        | None -> ()
        assign node)
    let rec walk (node: DomNode) =
        assign node
        for child in node.children do walk child
        match node.shadowRoot with Some root -> walk root | None -> ()
        match node.templateContent with Some fragment -> walk fragment | None -> ()
    walk ctx.Document

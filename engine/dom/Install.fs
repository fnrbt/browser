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
      "PopStateEvent"; "PageTransitionEvent"; "ProgressEvent"; "AnimationEvent"; "TransitionEvent"; "SubmitEvent"; "CloseEvent"; "FormDataEvent"
      "DragEvent"; "ClipboardEvent" ]

/// HTML element interfaces F# defines, by local name: an element of the name gets the prototype.
let private htmlElements =
    [ "form", "HTMLFormElement"; "input", "HTMLInputElement"; "textarea", "HTMLTextAreaElement"
      "select", "HTMLSelectElement"; "option", "HTMLOptionElement"; "button", "HTMLButtonElement"
      "dialog", "HTMLDialogElement"; "frameset", "HTMLFrameSetElement" ]

let private htmlElementInterfaces = htmlElements |> List.map snd

/// Interfaces F# creates even though the QuoteLang surface publishes a global of the name
/// (it publishes one class as Text, CharacterData and Comment; its MutationObserver and
/// CustomElementRegistry are replaced whole).
let private owned =
    [ "CharacterData"; "Text"; "Comment"; "MutationObserver"; "MutationRecord"; "CustomElementRegistry"
      "NodeList"; "HTMLCollection"; "NamedNodeMap"; "DOMTokenList"; "Attr"; "URL"; "URLSearchParams"
      "AbortController"; "AbortSignal"; "SVGElement"; "FormData"; "ValidityState"
      "Blob"; "File"; "FileList"; "FileReader"; "HTMLOptionsCollection"; "TextDecoder"
      "DataTransfer"; "DataTransferItemList"; "DataTransferItem" ] @ htmlElementInterfaces @ eventInterfaces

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
          ReportToConsole = (fun error _ -> Events.consoleError error)
          CurrentEvent = JsInterop.undefined (); HostTask = false; CallbackDepth = 0
          FollowHyperlink = ignore; MicrotaskCheckpoint = ignore; ClickInProgress = []
          SubmitForm = (fun _ _ _ _ -> ()); FiringSubmission = []; ConstructingEntryList = []
          BlobUrls = []; BlobUrlSerial = 0; SelectIndexAccessors = ResizeArray<JsValue * JsValue>(); SurfaceCreateObjectUrl = JsInterop.undefined (); SurfaceRevokeObjectUrl = JsInterop.undefined () }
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
        if not added.IsEmpty then Reactions.inserted parent added
        Events.childrenChanged parent added removed)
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

/// FormData's overloaded append and set (a string, or a Blob with an optional file name) and
/// its pair iterator methods (entries, keys, values, forEach, @@iterator), over a snapshot of
/// its entries.
let private installFormData (realm: Binding.Realm) =
    let prototype = Binding.prototypeOf realm "FormData"
    let self this = Binding.receiverOf "FormData" Browser.DomImpl.FormData.receiver this
    let entryOf (operation: string) (args: JsValue) : Forms.FormDataEntry =
        let value = Binding.arg args 1
        let isBlob = (Files.tryBlob value).IsSome
        if JsInterop.arrayLength args > 2 && not isBlob then
            Binding.typeError<unit>
                ("Failed to execute '" + operation + "' on 'FormData': parameter 2 is not of type 'Blob'.")
        let filename =
            if isBlob && JsInterop.arrayLength args > 2 && not (Binding.isUndefined (Binding.arg args 2)) then
                Some (Binding.toDOMString (Binding.arg args 2))
            else None
        Forms.createEntry (Binding.toDOMString (Binding.arg args 0)) value filename
    Binding.defineValue realm prototype "append"
        (JsInterop.export "append" 2 (fun this args ->
            let state = self this
            Binding.requireArguments "FormData" "append" 2 args
            state.Entries <- state.Entries @ [ entryOf "append" args ]
            JsInterop.undefined ()))
        true true true
    Binding.defineValue realm prototype "set"
        (JsInterop.export "set" 2 (fun this args ->
            let state = self this
            Binding.requireArguments "FormData" "set" 2 args
            let entry = entryOf "set" args
            match state.Entries |> List.tryFindIndex (fun e -> e.Key = entry.Key) with
            | Some first ->
                state.Entries <-
                    state.Entries |> List.mapi (fun i e -> i, e) |> List.choose (fun (i, e) ->
                        if i = first then Some entry elif e.Key = entry.Key then None else Some e)
            | None -> state.Entries <- state.Entries @ [ entry ]
            JsInterop.undefined ()))
        true true true
    let arrayValues = JsInterop.get (JsInterop.get (JsInterop.get realm.Global "Array") "prototype") "values"
    let iterate (project: Forms.FormDataEntry -> JsValue) (this: JsValue) =
        let entries = (self this).Entries
        let array = JsInterop.newArray entries.Length
        entries |> List.iteri (fun i e -> JsInterop.setIndex array i (project e))
        Binding.callWith arrayValues array []
    let pair (e: Forms.FormDataEntry) =
        let p = JsInterop.newArray 2
        JsInterop.setIndex p 0 (JsInterop.ofString e.Key)
        JsInterop.setIndex p 1 e.Item
        p
    let entries = JsInterop.export0 "entries" 0 (fun this _ -> iterate pair this)
    Binding.defineValue realm prototype "entries" entries true true true
    Binding.defineValue realm prototype "keys"
        (JsInterop.export0 "keys" 0 (fun this _ -> iterate (fun e -> JsInterop.ofString e.Key) this)) true true true
    Binding.defineValue realm prototype "values"
        (JsInterop.export0 "values" 0 (fun this _ -> iterate (fun e -> e.Item) this)) true true true
    Binding.defineValue realm prototype "forEach"
        (JsInterop.export "forEach" 1 (fun this args ->
            let state = self this
            let callback = Binding.arg args 0
            if not (JsInterop.isCallable callback) then
                Binding.typeError<unit> "Failed to execute 'forEach' on 'FormData': The callback provided as parameter 1 is not a function."
            let thisArg = Binding.arg args 1
            for e in state.Entries do
                Binding.callWith callback thisArg [ e.Item; JsInterop.ofString e.Key; this ] |> ignore
            JsInterop.undefined ()))
        true true true
    Binding.defineValueKey realm prototype (JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator") entries true false true

/// HTMLSelectElement's overloaded remove (no argument: ChildNode's; an index: the option's) and
/// the Option legacy factory function (HTML §4.10.10).
let private installSelect (realm: Binding.Realm) =
    let prototype = Binding.prototypeOf realm "HTMLSelectElement"
    Binding.defineValue realm prototype "remove"
        (JsInterop.export "remove" 0 (fun this args ->
            let self = Binding.receiver "HTMLSelectElement" Browser.DomImpl.HTMLSelectElement.is this
            Reactions.scope (fun () ->
                if JsInterop.arrayLength args = 0 then Browser.DomImpl.ChildNode.remove self
                else Browser.DomImpl.HTMLSelectElement.removeOption self (Binding.toLong (Binding.arg args 0)))
            JsInterop.undefined ()))
        true true true
    let optionPrototype = Binding.prototypeOf realm "HTMLOptionElement"
    let option =
        JsInterop.export "Option" 0 (fun this args ->
            if JsInterop.valueKind this < 6 || JsInterop.strictEquals this realm.Global then
                Binding.typeError<unit> "Failed to construct 'Option': Please use the 'new' operator, this DOM object constructor cannot be called as a function."
            let w = world ()
            Reactions.scope (fun () ->
                let document = w.Ctx.Document
                let element = Reactions.createElement w.Ctx document "option" (Some htmlNamespace) None true
                let text = Binding.arg args 0
                let text = if Binding.isUndefined text then "" else Binding.toDOMString text
                if text <> "" then Tree.stringReplaceAll w.Ctx text element
                let value = Binding.arg args 1
                if not (Binding.isUndefined value) then Attributes.set w.Ctx element "value" (Binding.toDOMString value) None
                if JsInterop.toBoolean (Binding.arg args 2) then Attributes.set w.Ctx element "selected" "" None
                MutableDom.setSelectedness element (JsInterop.toBoolean (Binding.arg args 3)) false
                JsInterop.ofShared element))
    Binding.defineValue realm option "prototype" optionPrototype false false false
    Binding.defineValue realm realm.Global "Option" option true false true

/// What WebIDL gives interfaces with an indexed getter or a value iterator: the iteration
/// methods of %Array.prototype%; and the members the generator does not make (classList's
/// [PutForwards=value], the Node members an Attr answers).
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
    Binding.attribute realm (Binding.prototypeOf realm "Element") "classList"
        (fun this -> Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class")
        (Some (fun this value ->
            let list = Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class"
            JsInterop.set list "value" value))
    installFormData realm
    installSelect realm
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

/// The pair iterator of URLSearchParams (WebIDL §3.7.9, iterable<USVString, USVString>):
/// entries, keys, values, forEach and @@iterator, and its iterator prototype ("URLSearchParams
/// Iterator", inheriting %IteratorPrototype%); and webkitURL, URL's legacy window alias.
/// fetch of a blob: URL (Fetch, "scheme fetch" for blob): the URL's Blob or File answers as
/// a 200 Response with its type and size; a blob: URL that names nothing (revoked) rejects
/// with a TypeError. Every other URL goes to the surface's fetch. The Response body is the
/// blob's bytes as UTF-8 text (the surface's Response holds text): text() and json() are
/// exact, arrayBuffer() of bytes that are not UTF-8 is not.
let private installBlobFetch (realm: Binding.Realm) =
    let original = JsInterop.get realm.Global "fetch"
    if JsInterop.isCallable original then
        let promise = JsInterop.get realm.Global "Promise"
        let wrapped =
            JsInterop.export "fetch" 1 (fun this args ->
                let input = if JsInterop.arrayLength args > 0 then JsInterop.getIndex args 0 else JsInterop.undefined ()
                let url =
                    match JsInterop.valueKind input with
                    | 5 -> JsInterop.toString input
                    | 7 when not (JsInterop.isNullOrUndefined (JsInterop.get input "url")) -> JsInterop.toString (JsInterop.get input "url")
                    | 7 -> JsInterop.toString input
                    | _ -> ""
                if url.StartsWith("blob:", System.StringComparison.OrdinalIgnoreCase) then
                    let target = match url.IndexOf('#') with -1 -> url | i -> url.Substring(0, i)
                    match Browser.DomImpl.URL.resolveBlobUrl target |> Option.bind Files.tryBlob with
                    | Some blob ->
                        let headers = JsInterop.newObject ()
                        if blob.Type <> "" then JsInterop.set headers "Content-Type" (JsInterop.ofString blob.Type)
                        JsInterop.set headers "Content-Length" (JsInterop.ofString (string blob.Bytes.Length))
                        let init = JsInterop.newObject ()
                        JsInterop.set init "status" (JsInterop.ofInt 200)
                        JsInterop.set init "statusText" (JsInterop.ofString "OK")
                        JsInterop.set init "url" (JsInterop.ofString target)
                        JsInterop.set init "headers" headers
                        let response =
                            Binding.construct realm (JsInterop.get realm.Global "Response")
                                [ JsInterop.ofString (Files.utf8Decode blob.Bytes); init ]
                        Binding.callMethod promise "resolve" [ response ]
                    | None ->
                        let error =
                            Binding.construct realm (JsInterop.get realm.Global "TypeError") [ JsInterop.ofString "Failed to fetch" ]
                        Binding.callMethod promise "reject" [ error ]
                else JsInterop.invoke original this args)
        JsInterop.set realm.Global "fetch" wrapped

let private installUrlExtras (realm: Binding.Realm) =
    let symbol = JsInterop.get realm.Global "Symbol"
    let iteratorKey = JsInterop.get symbol "iterator"
    let reflect = JsInterop.get realm.Global "Reflect"
    let getPrototypeOf = JsInterop.get realm.ObjectCtor "getPrototypeOf"
    let arrayIterator =
        let arrayPrototype = JsInterop.get (JsInterop.get realm.Global "Array") "prototype"
        let values = Binding.callWith (JsInterop.get reflect "get") reflect [ arrayPrototype; iteratorKey ]
        Binding.callWith values (JsInterop.newArray 0) []
    let iteratorPrototype =
        Binding.callWith getPrototypeOf realm.ObjectCtor [ Binding.callWith getPrototypeOf realm.ObjectCtor [ arrayIterator ] ]
    let prototype = JsInterop.newObject ()
    Binding.setPrototype realm prototype iteratorPrototype
    Binding.defineValueKey realm prototype realm.ToStringTag (JsInterop.ofString "URLSearchParams Iterator") false false true
    Binding.defineValue realm prototype "next"
        (JsInterop.export0 "next" 0 (fun this _ ->
            match JsInterop.tryShared<UrlSearchParamsIteratorState> this with
            | None -> Binding.typeError<JsValue> "Illegal invocation"
            | Some it ->
                let result = JsInterop.newObject ()
                let list = it.Target.List
                if it.Index >= list.Length then
                    JsInterop.set result "value" (JsInterop.undefined ())
                    JsInterop.set result "done" (JsInterop.ofBoolean true)
                else
                    let name, value = List.item it.Index list
                    it.Index <- it.Index + 1
                    let v =
                        match it.Kind with
                        | 1 -> JsInterop.ofString name
                        | 2 -> JsInterop.ofString value
                        | _ ->
                            let pair = JsInterop.newArray 2
                            JsInterop.setIndex pair 0 (JsInterop.ofString name)
                            JsInterop.setIndex pair 1 (JsInterop.ofString value)
                            pair
                    JsInterop.set result "value" v
                    JsInterop.set result "done" (JsInterop.ofBoolean false)
                result))
        true true true
    let paramsPrototype = Binding.prototypeOf realm "URLSearchParams"
    let self this = Binding.receiverOf "URLSearchParams" Browser.DomImpl.URLSearchParams.receiver this
    let iterate (name: string) (kind: int) =
        JsInterop.export0 name 0 (fun this _ ->
            let it = { Target = self this; Kind = kind; Index = 0 }
            let value = JsInterop.ofShared it
            Binding.setPrototype realm value prototype
            value)
    let entries = iterate "entries" 0
    Binding.defineValue realm paramsPrototype "entries" entries true true true
    Binding.defineValue realm paramsPrototype "keys" (iterate "keys" 1) true true true
    Binding.defineValue realm paramsPrototype "values" (iterate "values" 2) true true true
    Binding.defineValueKey realm paramsPrototype iteratorKey entries true false true
    Binding.defineValue realm paramsPrototype "forEach"
        (JsInterop.export2 "forEach" 1 (fun this argc callback thisArg ->
            let target = self this
            if argc |> JsInterop.toInt < 1 || not (JsInterop.isCallable callback) then
                Binding.typeError<unit> "Failed to execute 'forEach' on 'URLSearchParams': parameter 1 is not of type 'Function'."
            let mutable i = 0
            while i < target.List.Length do
                let name, value = List.item i target.List
                Binding.callWith callback thisArg [ JsInterop.ofString value; JsInterop.ofString name; this ] |> ignore
                i <- i + 1
            JsInterop.undefined ()))
        true true true
    Binding.defineValue realm realm.Global "webkitURL" (JsInterop.get realm.Global "URL") true false true

/// DOMImplementation.createDocument (DOM §4.5.1) on document.implementation: an XML document
/// (type "xml", content type application/xml), with the document element when the qualified name
/// is not empty and the doctype when one is given.
let private installCreateDocument (realm: Binding.Realm) (ctx: VmDom.Context) =
    let implementation = JsInterop.get (JsInterop.ofShared ctx.Document) "implementation"
    if JsInterop.valueKind implementation >= 6 then
        Binding.defineValue realm implementation "createDocument"
            (JsInterop.export3 "createDocument" 2 (fun _ argc ns qualifiedName doctype ->
                Binding.requireArgumentCount "DOMImplementation" "createDocument" 2 argc
                let document = createDocument ctx.Factory
                document.xmlDocument <- true
                let ns = Binding.toNullableString ns
                let name = Binding.toDOMStringLegacyNull qualifiedName
                let element =
                    if name = "" then None
                    else Some (Browser.DomImpl.Document.createElementNS ctx document ns name (JsInterop.undefined ()))
                match Binding.toNullableNode "DocumentType" Binding.anyNode doctype with
                | Some node -> Tree.append ctx node document |> ignore
                | None -> ()
                match element with
                | Some e -> Tree.append ctx e document |> ignore
                | None -> ()
                JsInterop.ofShared document))
            true true true

let install (ctx: VmDom.Context) =
    let realm = Binding.createRealm owned
    installDomException realm
    createWorld ctx realm
    // The File API's static members of URL (createObjectURL, revokeObjectURL) are F#'s for a
    // Blob or File; the surface keeps the object URLs of anything else (a MediaSource).
    let previousUrl = JsInterop.get realm.Global "URL"
    if JsInterop.isCallable previousUrl then
        let w = world ()
        w.SurfaceCreateObjectUrl <- JsInterop.get previousUrl "createObjectURL"
        w.SurfaceRevokeObjectUrl <- JsInterop.get previousUrl "revokeObjectURL"
    All.install realm ctx
    installExtras realm
    installCustomElements realm
    installEvents realm
    installHooks ctx
    installCreateDocument realm ctx
    installUrlExtras realm
    installBlobFetch realm
    let document = JsInterop.ofShared ctx.Document
    for name in shadowedDocumentMembers do JsInterop.delete document name |> ignore
    let textPrototype = Binding.prototypeOf realm "Text"
    let commentPrototype = Binding.prototypeOf realm "Comment"
    // Elements whose interface F# defines and the QuoteLang surface does not give them.
    let svgPrototype = Binding.prototypeOf realm "SVGElement"
    let elementPrototypes = htmlElements |> List.map (fun (local, iface) -> local, Binding.prototypeOf realm iface)
    let assign (node: DomNode) =
        match node.kind with
        | TextNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) textPrototype
        | CommentNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) commentPrototype
        | ElementNode _ ->
            if node.namespaceUri = Some svgNamespace then Binding.setPrototype realm (JsInterop.ofShared node) svgPrototype
            elif isHtmlElement node then
                let local = localNameOf node
                match elementPrototypes |> List.tryFind (fun (name, _) -> name = local) with
                | Some (_, prototype) -> Binding.setPrototype realm (JsInterop.ofShared node) prototype
                | None -> ()
            Events.elementCreated node
            // A select's index properties (a select parsed before the bindings has options).
            if isHtmlElement node && localNameOf node = "select" then Collections.syncSelectIndices node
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

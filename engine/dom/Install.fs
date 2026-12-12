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
      "dialog", "HTMLDialogElement"; "frameset", "HTMLFrameSetElement"; "style", "HTMLStyleElement"
      "slot", "HTMLSlotElement" ]

let private htmlElementInterfaces = htmlElements |> List.map snd

/// Interfaces F# creates even though the QuoteLang surface publishes a global of the name
/// (it publishes one class as Text, CharacterData and Comment; its MutationObserver and
/// CustomElementRegistry are replaced whole).
let private owned =
    [ "CharacterData"; "Text"; "Comment"; "MutationObserver"; "MutationRecord"; "CustomElementRegistry"
      "NodeList"; "HTMLCollection"; "NamedNodeMap"; "DOMTokenList"; "Attr"; "URL"; "URLSearchParams"
      "AbortController"; "AbortSignal"; "SVGElement"; "FormData"; "ValidityState"
      "Blob"; "File"; "FileList"; "FileReader"; "HTMLOptionsCollection"; "TextDecoder"
      "DataTransfer"; "DataTransferItemList"; "DataTransferItem"; "MessageChannel"; "MessagePort" ] @ htmlElementInterfaces @ eventInterfaces
        @ [ "CanvasRenderingContext2D"; "TextMetrics"; "Path2D" ]

/// Own properties the QuoteLang surface puts on the document node that would hide the
/// Document, Node and ParentNode members F# now defines on the prototypes.
let private shadowedDocumentMembers =
    [ "createElement"; "createElementNS"; "createTextNode"; "createComment"; "createDocumentFragment"
      "getElementById"; "getElementsByTagName"; "getElementsByClassName"; "querySelector"; "querySelectorAll"
      "importNode"; "contains"; "documentElement"; "head"; "body"; "nodeType"; "nodeName"
      "ownerDocument"; "parentNode"; "parentElement"; "cookie" ]

/// CSS.escape (CSSOM §8.1 "serialize an identifier").
let private cssEscape (ident: string) =
    let sb = System.Text.StringBuilder()
    let first = if ident.Length > 0 then ident.[0] else ' '
    for i in 0 .. ident.Length - 1 do
        let c = ident.[i]
        let code = int c
        if code = 0 then sb.Append('\uFFFD') |> ignore
        elif (code >= 0x1 && code <= 0x1F) || code = 0x7F
             || (i = 0 && c >= '0' && c <= '9')
             || (i = 1 && c >= '0' && c <= '9' && first = '-') then
            let hex = "0123456789abcdef"
            sb.Append('\\') |> ignore
            if code >= 16 then sb.Append(hex.[code / 16]) |> ignore
            sb.Append(hex.[code % 16]).Append(' ') |> ignore
        elif i = 0 && c = '-' && ident.Length = 1 then sb.Append("\\-") |> ignore
        elif code >= 0x80 || c = '-' || c = '_' || (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') then
            sb.Append(c) |> ignore
        else sb.Append('\\').Append(c) |> ignore
    sb.ToString()

/// The CSS namespace (CSSOM §8.1, CSS Conditional §8.1): supports(property, value) and
/// supports(conditionText), as @supports evaluates them, and escape.
let private installCssNamespace (realm: Binding.Realm) =
    if JsInterop.isNullOrUndefined (JsInterop.get realm.Global "CSS") then
        let css = JsInterop.newObject ()
        let supports =
            JsInterop.export "supports" 1 (fun _ args ->
                let a0 = Binding.arg args 0
                let a1 = Binding.arg args 1
                let condition =
                    if Binding.isUndefined a1 then JsInterop.toString a0
                    else "(" + JsInterop.toString a0 + ": " + JsInterop.toString a1 + ")"
                JsInterop.ofBoolean (Cascade.evaluateSupportsCondition condition))
        let escape =
            JsInterop.export "escape" 1 (fun _ args ->
                JsInterop.ofString (cssEscape (JsInterop.toString (Binding.arg args 0))))
        Binding.defineValue realm css "supports" supports true false true
        Binding.defineValue realm css "escape" escape true false true
        Binding.defineValue realm realm.Global "CSS" css true false true

/// PerformanceObserver (Performance Timeline §6) with no supported entry types: the page can
/// construct, observe and disconnect one, and supportedEntryTypes tells it nothing is delivered.
/// (reddit's bootstrap module used it unguarded and stopped at the ReferenceError.)
let private installPerformanceObserver (realm: Binding.Realm) =
    if JsInterop.isNullOrUndefined (JsInterop.get realm.Global "PerformanceObserver") then
        let prototype =
            Binding.defineInterface realm "PerformanceObserver" None 1
                (Some (fun this args ->
                    let callback = Binding.arg args 0
                    if not (JsInterop.isCallable callback) then
                        Binding.typeError<JsValue> "Failed to construct 'PerformanceObserver': The callback provided as parameter 1 is not a function."
                    else Binding.constructed realm this callback))
        Binding.operation1 realm prototype "observe" 0 (fun _ _ options ->
            let init = Binding.dictionary "PerformanceObserver" options
            let entryTypes = Binding.dictionaryValue init "entryTypes"
            let typ = Binding.dictionaryValue init "type"
            if Binding.isUndefined entryTypes && Binding.isUndefined typ then
                Binding.typeError<JsValue> "Failed to execute 'observe' on 'PerformanceObserver': An observe() call must include either entryTypes or type arguments."
            elif not (Binding.isUndefined entryTypes) && not (Binding.isUndefined typ) then
                Binding.typeError<JsValue> "Failed to execute 'observe' on 'PerformanceObserver': An observe() call must not include both entryTypes and type arguments."
            else JsInterop.undefined ())
        Binding.operation0 realm prototype "disconnect" 0 (fun _ _ -> JsInterop.undefined ())
        Binding.operation0 realm prototype "takeRecords" 0 (fun _ _ -> JsInterop.newArray 0)
        let ctor = JsInterop.get prototype "constructor"
        let types = JsInterop.newArray 0
        Binding.defineValue realm ctor "supportedEntryTypes" types false true true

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
          ResizeObservers = []; NextResizeObserver = 0; ResizeSample = None
          RequestResizeFrame = ignore
          Definitions = []; WhenDefined = []; DefinitionRunning = false
          ReactionStack = []; Backup = ResizeArray<DomNode>(); BackupQueued = false; BackupTask = JsInterop.undefined ()
          Version = 0; Prototypes = []; CollectionTraps = JsInterop.undefined ()
          CssRuleListTraps = JsInterop.undefined ()
          CollectionKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "collection" ]
          Failed = failedMarker; ReportAndFail = reportAndFail
          Window = newTargetState realm.Global false
          FrameTraps = JsInterop.undefined (); FramePrototype = JsInterop.undefined (); WindowNames = JsInterop.undefined ()
          PublishedFrameNames = Set.empty; PublishedFrameCount = 0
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

let private isCanvas node = isHtmlElement node && localNameOf node = "canvas"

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
        Browser.DomImpl.Window.childrenChanged parent added removed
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
    hooks.attributeChanged <- Some (fun node name value ->
        if (name = "width" || name = "height") && isCanvas node then CanvasBacking.resize node
        Browser.DomImpl.Window.attributeChanged node name
        Events.attributeChanged node name value)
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
    Binding.defineInterface realm "CDATASection" (Some "Text") 0 None |> ignore
    Binding.defineInterface realm "ProcessingInstruction" (Some "CharacterData") 0 None |> ignore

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
        Binding.operation3 realm implementation "createDocumentType" 3 (fun _ argc qualifiedName publicId systemId ->
            Binding.requireArgumentCount "DOMImplementation" "createDocumentType" 3 argc
            let name = Binding.toDOMString qualifiedName
            let colon = name.IndexOf ':'
            if not (validName true name)
               || (colon >= 0 && (colon = 0 || not (validName true (name.Substring(colon + 1))) || name.IndexOf(':', colon + 1) >= 0)) then
                invalidName<unit> name
            let publicId = Binding.toDOMString publicId
            let systemId = Binding.toDOMString systemId
            VmDom.withOwner ctx ctx.Document (fun () -> createDocumentType ctx.Factory name publicId systemId)
            |> JsInterop.ofShared)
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
                match Binding.toNullableNode "DocumentType" Browser.DomImpl.DocumentType.is doctype with
                | Some node -> Tree.append ctx node document |> ignore
                | None -> ()
                match element with
                | Some e -> Tree.append ctx e document |> ignore
                | None -> ()
                JsInterop.ofShared document))
            true true true

type private CanvasTarget =
    | CanvasNode of DomNode
    | PathGeometry of CanvasBacking.Path2D

[<SharedJsObject>]
type private CanvasTargetState = { Target: CanvasTarget }

[<SharedJsObject>]
type private CanvasTextMetrics = { Width: float; Ascent: float; Descent: float }

[<SharedJsObject>]
type private CanvasTransform = { Components: float[] }

let private executeCanvasTarget target command =
    match target with
    | CanvasNode node -> CanvasBacking.execute node command
    | PathGeometry path -> CanvasBacking.executePath path command

let private canvasOperations realm prototype iface (receiver: JsValue -> CanvasTarget) =
    let run target command =
        executeCanvasTarget target command
        JsInterop.undefined ()
    let number value = JsInterop.toNumber value
    let require name length count = Binding.requireArgumentCount iface name length count
    let noArgs name command =
        Binding.operation0 realm prototype name 0 (fun this _ -> run (receiver this) command)
    let twoArgs name (command: float * float -> CanvasBacking.Command) =
        Binding.operation2 realm prototype name 2 (fun this count a b ->
            let target = receiver this
            require name 2 count
            run target (command (number a, number b)))
    let fourArgs name (command: float * float * float * float -> CanvasBacking.Command) =
        Binding.operation4 realm prototype name 4 (fun this count a b c d ->
            let target = receiver this
            require name 4 count
            run target (command (number a, number b, number c, number d)))
    let sixArgs name (command: float * float * float * float * float * float -> CanvasBacking.Command) =
        Binding.operation6 realm prototype name 6 (fun this count a b c d e f ->
            let target = receiver this
            require name 6 count
            run target (command (number a, number b, number c, number d, number e, number f)))
    noArgs, twoArgs, fourArgs, sixArgs

let private installCanvas (ctx: VmDom.Context) (realm: Binding.Realm) =
    let elementPrototype = Binding.prototypeOf realm "HTMLCanvasElement"
    let contextName = "CanvasRenderingContext2D"
    let prototype = Binding.defineInterface realm contextName None 0 None
    let metricsPrototype = Binding.defineInterface realm "TextMetrics" None 0 None
    let canvas this = Binding.receiver "HTMLCanvasElement" isCanvas this
    let tryTarget value = JsInterop.tryShared<CanvasTargetState> value
    let context value =
        match tryTarget value with
        | Some { Target = CanvasNode node } -> node
        | _ -> Binding.typeError<DomNode> "Illegal invocation"
    let contextTarget value =
        match tryTarget value with
        | Some { Target = CanvasNode _ as target } -> target
        | _ -> Binding.typeError<CanvasTarget> "Illegal invocation"
    let pathTarget value =
        match tryTarget value with
        | Some { Target = PathGeometry _ as target } -> target
        | _ -> Binding.typeError<CanvasTarget> "Illegal invocation"
    let path value =
        match tryTarget value with
        | Some { Target = PathGeometry geometry } -> geometry
        | _ -> Binding.typeError<CanvasBacking.Path2D> "Illegal invocation"
    let pathArgument value =
        match tryTarget value with
        | Some { Target = PathGeometry geometry } -> geometry
        | _ -> Binding.typeError<CanvasBacking.Path2D> "The provided value is not a Path2D."
    let metric value = Binding.receiverOf "TextMetrics" JsInterop.tryShared<CanvasTextMetrics> value
    let pathPrototype =
        Binding.defineInterface realm "Path2D" None 0 (Some (fun this args ->
            if JsInterop.valueKind this < 6 || JsInterop.strictEquals this realm.Global then
                Binding.typeError<unit> "Failed to construct 'Path2D': Please use the 'new' operator."
            let arg = Binding.arg args 0
            let geometry =
                match tryTarget arg with
                | Some { Target = PathGeometry path } -> CanvasBacking.copyPath path
                | _ when Binding.isUndefined arg -> CanvasBacking.createPath ()
                | _ -> CanvasBacking.parsePath (Binding.toDOMString arg)
            Binding.constructed realm this (JsInterop.ofShared { Target = PathGeometry geometry })))
    let noArgs, twoArgs, fourArgs, sixArgs = canvasOperations realm prototype contextName contextTarget
    let run node command =
        CanvasBacking.execute node command
        JsInterop.undefined ()
    let number value = JsInterop.toNumber value
    let finite n = not (System.Double.IsNaN n || System.Double.IsInfinity n)
    let isObject value =
        let kind = JsInterop.valueKind value
        kind >= 6 && kind <= 8
    let require name length count = Binding.requireArgumentCount contextName name length count

    for name, defaultSize in [ "width", 300L; "height", 150L ] do
        Binding.attribute realm elementPrototype name
            (fun this -> getAttribute (canvas this) name |> CanvasBacking.parseDimension defaultSize |> Binding.ofInt64)
            (Some (fun this value ->
                let node = canvas this
                let size = Binding.toUnsignedLong value
                let size = if size <= 2147483647L then size else defaultSize
                Reactions.scope (fun () -> Attributes.set (world ()).Ctx node name (string size) None)))
    Binding.operation1 realm elementPrototype "getContext" 1 (fun this argc contextId ->
        let node = canvas this
        Binding.requireArgumentCount "HTMLCanvasElement" "getContext" 1 argc
        if Binding.toDOMString contextId <> "2d" then JsInterop.nullValue ()
        else
            let state = nodeState node
            match state.CanvasContext with
            | Some value -> value
            | None ->
                CanvasBacking.init node
                let value = JsInterop.ofShared { Target = CanvasNode node }
                Binding.setPrototype realm value prototype
                state.CanvasContext <- Some value
                value)
    Binding.attribute realm prototype "canvas" (fun this -> JsInterop.ofShared (context this)) None

    for name, key, set in
        [ "fillStyle", 0, CanvasBacking.Command.SetFillStyle; "strokeStyle", 1, CanvasBacking.Command.SetStrokeStyle
          "lineCap", 2, CanvasBacking.Command.SetLineCap; "lineJoin", 3, CanvasBacking.Command.SetLineJoin
          "font", 4, CanvasBacking.Command.SetFont; "textAlign", 5, CanvasBacking.Command.SetTextAlign
          "textBaseline", 6, CanvasBacking.Command.SetTextBaseline ] do
        Binding.attribute realm prototype name
            (fun this -> JsInterop.ofString (CanvasBacking.getString (context this) key))
            (Some (fun this value ->
                let node = context this
                CanvasBacking.execute node (set (Binding.toDOMString value))))
    for name, key, set in
        [ "lineWidth", 0, CanvasBacking.Command.SetLineWidth; "globalAlpha", 1, CanvasBacking.Command.SetGlobalAlpha
          "miterLimit", 2, CanvasBacking.Command.SetMiterLimit; "lineDashOffset", 3, CanvasBacking.Command.SetLineDashOffset ] do
        Binding.attribute realm prototype name
            (fun this -> JsInterop.ofNumber (CanvasBacking.getNumber (context this) key))
            (Some (fun this value ->
                let node = context this
                CanvasBacking.execute node (set (number value))))
    Binding.attribute realm prototype "imageSmoothingEnabled"
        (fun this -> JsInterop.ofBoolean (CanvasBacking.getImageSmoothingEnabled (context this)))
        (Some (fun this value ->
            let node = context this
            CanvasBacking.execute node (CanvasBacking.Command.SetImageSmoothingEnabled (JsInterop.toBoolean value))))

    noArgs "save" CanvasBacking.Command.Save
    noArgs "restore" CanvasBacking.Command.Restore
    noArgs "reset" CanvasBacking.Command.Reset
    fourArgs "clearRect" CanvasBacking.Command.ClearRect
    fourArgs "fillRect" CanvasBacking.Command.FillRect
    fourArgs "strokeRect" CanvasBacking.Command.StrokeRect

    let fillRule value =
        let rule = if Binding.isUndefined value then "nonzero" else Binding.toDOMString value
        if rule <> "nonzero" && rule <> "evenodd" then
            Binding.typeError<unit> ("The provided value '" + rule + "' is not a valid CanvasFillRule.")
        rule = "evenodd"
    for name, current, retained in
        [ "fill", CanvasBacking.Command.Fill, CanvasBacking.Command.FillPath
          "clip", CanvasBacking.Command.Clip, CanvasBacking.Command.ClipPath ] do
        Binding.operation2 realm prototype name 0 (fun this count first second ->
            let node = context this
            if JsInterop.toInt count >= 2 then run node (retained (pathArgument first, fillRule second))
            else
                match tryTarget first with
                | Some { Target = PathGeometry path } -> run node (retained (path, false))
                | _ -> run node (current (fillRule first)))
    Binding.operation1 realm prototype "stroke" 0 (fun this count value ->
        let node = context this
        if JsInterop.toInt count = 0 then run node CanvasBacking.Command.Stroke
        else run node (CanvasBacking.Command.StrokePath (pathArgument value)))

    let iteratorKey = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
    let reflect = JsInterop.get realm.Global "Reflect"
    let reflectGet = JsInterop.get reflect "get"
    let iteratorMethod value = Binding.callWith reflectGet reflect [ value; iteratorKey ]
    let forEachSequence value method' (visit: JsValue -> unit) =
        if not (JsInterop.isCallable method') then Binding.typeError<unit> "The provided value is not iterable."
        let empty = JsInterop.newArray 0
        let iterator = JsInterop.invoke method' value empty
        if not (isObject iterator) then Binding.typeError<unit> "The iterator is not an object."
        let next = JsInterop.get iterator "next"
        let mutable done' = false
        while not done' do
            let result = JsInterop.invoke next iterator empty
            if not (isObject result) then Binding.typeError<unit> "The iterator result is not an object."
            done' <- JsInterop.toBoolean (JsInterop.get result "done")
            if not done' then visit (JsInterop.get result "value")
    Binding.operation1 realm prototype "setLineDash" 1 (fun this count value ->
        let node = context this
        require "setLineDash" 1 count
        if not (isObject value) then Binding.typeError<unit> "The provided value is not iterable."
        let dash = ResizeArray<float>()
        forEachSequence value (iteratorMethod value) (fun item -> dash.Add(number item))
        run node (CanvasBacking.Command.SetLineDash(dash.ToArray())))
    Binding.operation0 realm prototype "getLineDash" 0 (fun this _ ->
        let dash = CanvasBacking.getLineDash (context this)
        let array = JsInterop.newArray dash.Length
        for i in 0 .. dash.Length - 1 do JsInterop.setIndex array i (JsInterop.ofNumber dash.[i])
        array)

    let installPathMethods targetPrototype iface (receiver: JsValue -> CanvasTarget) =
        let zero, two, four, six = canvasOperations realm targetPrototype iface receiver
        let require name count args = Binding.requireArgumentCount iface name count args
        zero "closePath" CanvasBacking.Command.ClosePath
        two "moveTo" CanvasBacking.Command.MoveTo
        two "lineTo" CanvasBacking.Command.LineTo
        four "quadraticCurveTo" CanvasBacking.Command.QuadraticCurveTo
        six "bezierCurveTo" CanvasBacking.Command.BezierCurveTo
        four "rect" CanvasBacking.Command.Rect
        let ellipse target x y rx ry rotation start finish counterclockwise =
            if finite x && finite y && finite rx && finite ry && finite rotation && finite start && finite finish then
                if rx < 0.0 || ry < 0.0 then
                    Binding.throwDomException<unit> "IndexSizeError" "The radius provided is negative."
                executeCanvasTarget target (CanvasBacking.Command.Ellipse(x, y, rx, ry, rotation, start, finish, counterclockwise))
            JsInterop.undefined ()
        Binding.operation6 realm targetPrototype "arc" 5 (fun this count x y radius start finish ccw ->
            let target = receiver this
            require "arc" 5 count
            let x, y, r, start, finish = number x, number y, number radius, number start, number finish
            ellipse target x y r r 0.0 start finish (JsInterop.toBoolean ccw))
        Binding.operation5 realm targetPrototype "arcTo" 5 (fun this count x1 y1 x2 y2 radius ->
            let target = receiver this
            require "arcTo" 5 count
            let x1, y1, x2, y2, r = number x1, number y1, number x2, number y2, number radius
            if finite x1 && finite y1 && finite x2 && finite y2 && finite r then
                if r < 0.0 then Binding.throwDomException<unit> "IndexSizeError" "The radius provided is negative."
                executeCanvasTarget target (CanvasBacking.Command.ArcTo(x1, y1, x2, y2, r))
            JsInterop.undefined ())
        Binding.operation realm targetPrototype "ellipse" 7 (fun this args ->
            let target = receiver this
            Binding.requireArguments iface "ellipse" 7 args
            let at i = number (Binding.arg args i)
            ellipse target (at 0) (at 1) (at 2) (at 3) (at 4) (at 5) (at 6) (JsInterop.toBoolean (Binding.arg args 7)))
        Binding.operation5 realm targetPrototype "roundRect" 4 (fun this count x y w h radii ->
            let target = receiver this
            require "roundRect" 4 count
            let x, y, w, h = number x, number y, number w, number h
            let points = Array.zeroCreate<float> 8
            let mutable length = 0
            let addRadius value =
                let rx, ry =
                    if isObject value then
                        let component name =
                            let memberValue = JsInterop.get value name
                            if Binding.isUndefined memberValue then 0.0 else number memberValue
                        component "x", component "y"
                    else
                        let n = if Binding.isUndefined value then 0.0 else number value
                        n, n
                if length < 4 then
                    points.[length * 2] <- rx
                    points.[length * 2 + 1] <- ry
                length <- length + 1
            if isObject radii then
                let method' = iteratorMethod radii
                if JsInterop.isNullOrUndefined method' then addRadius radii
                else forEachSequence radii method' addRadius
            else addRadius radii
            if finite x && finite y && finite w && finite h then
                let rangeError message =
                    Binding.construct realm (JsInterop.get realm.Global "RangeError") [ JsInterop.ofString message ]
                    |> JsInterop.throwValue<unit>
                if length = 0 || length > 4 then rangeError "roundRect requires one to four radii."
                let mutable valid = true
                let mutable negative = false
                for i in 0 .. length * 2 - 1 do
                    let r = points.[i]
                    if not (finite r) then valid <- false
                    elif r < 0.0 then negative <- true
                if valid then
                    if negative then rangeError "The radius provided is negative."
                    if length < 2 then
                        points.[2] <- points.[0]
                        points.[3] <- points.[1]
                    if length < 3 then
                        points.[4] <- points.[0]
                        points.[5] <- points.[1]
                    if length < 4 then
                        points.[6] <- points.[2]
                        points.[7] <- points.[3]
                    executeCanvasTarget target (CanvasBacking.Command.RoundRect(x, y, w, h, points))
            JsInterop.undefined ())
    installPathMethods prototype contextName contextTarget
    installPathMethods pathPrototype "Path2D" pathTarget
    noArgs "beginPath" CanvasBacking.Command.BeginPath

    let identity = CanvasBacking.Command.SetTransform(1.0, 0.0, 0.0, 1.0, 0.0, 0.0)
    noArgs "resetTransform" identity
    twoArgs "scale" (fun (x, y) -> CanvasBacking.Command.Transform(x, 0.0, 0.0, y, 0.0, 0.0))
    twoArgs "translate" (fun (x, y) -> CanvasBacking.Command.Transform(1.0, 0.0, 0.0, 1.0, x, y))
    Binding.operation1 realm prototype "rotate" 1 (fun this count angle ->
        let node = context this
        require "rotate" 1 count
        let angle = number angle
        if finite angle then
            let cos, sin = System.Math.Cos angle, System.Math.Sin angle
            CanvasBacking.execute node (CanvasBacking.Command.Transform(cos, sin, -sin, cos, 0.0, 0.0))
        JsInterop.undefined ())
    sixArgs "transform" CanvasBacking.Command.Transform
    let aliases = [| "a", "m11", 1.0; "b", "m12", 0.0; "c", "m21", 0.0
                     "d", "m22", 1.0; "e", "m41", 0.0; "f", "m42", 0.0 |]
    // A transform is a mutable snapshot; writing either spelling of a component must
    // affect the other spelling, but never the context the snapshot came from.
    let matrixPrototype = JsInterop.newObject ()
    let components value = (Binding.receiverOf "DOMMatrix" JsInterop.tryShared<CanvasTransform> value).Components
    let matrixComponent i name =
        Binding.attribute realm matrixPrototype name
            (fun this -> JsInterop.ofNumber (components this).[i])
            (Some (fun this value ->
                let matrix = components this
                matrix.[i] <- number value))
    aliases |> Array.iteri (fun i (name, alias, _) ->
        matrixComponent i name
        matrixComponent i alias)
    Binding.attribute realm matrixPrototype "is2D"
        (fun this -> components this |> ignore; JsInterop.ofBoolean true) None
    Binding.attribute realm matrixPrototype "isIdentity"
        (fun this ->
            let m = components this
            JsInterop.ofBoolean (m.[0] = 1.0 && m.[1] = 0.0 && m.[2] = 0.0 && m.[3] = 1.0 && m.[4] = 0.0 && m.[5] = 0.0)) None
    let matrixInit value =
        if JsInterop.isNullOrUndefined value then 1.0, 0.0, 0.0, 1.0, 0.0, 0.0
        else
            if not (isObject value) then Binding.typeError<unit> "The provided value is not a DOMMatrix2DInit dictionary."
            let read key =
                let property = JsInterop.get value key
                if Binding.isUndefined property then None else Some (number property)
            // WebIDL converts dictionary properties in name order before validating aliases.
            let first = Array.init aliases.Length (fun i -> let name, _, _ = aliases.[i] in read name)
            let second = Array.init aliases.Length (fun i -> let _, alias, _ = aliases.[i] in read alias)
            let component i =
                let name, alias, fallback = aliases.[i]
                match first.[i], second.[i] with
                | Some n, Some m when n <> m && not (System.Double.IsNaN n && System.Double.IsNaN m) ->
                    Binding.typeError<float> ("Conflicting matrix entries '" + name + "' and '" + alias + "'.")
                | Some n, _ | _, Some n -> n
                | None, None -> fallback
            component 0, component 1, component 2, component 3, component 4, component 5
    Binding.operation6 realm prototype "setTransform" 0 (fun this count a b c d e f ->
        let node = context this
        let argc = JsInterop.toInt count
        if argc = 0 then run node identity
        elif argc = 1 then
            let a, b, c, d, e, f = matrixInit a
            run node (CanvasBacking.Command.SetTransform(a, b, c, d, e, f))
        else
            require "setTransform" 6 count
            run node (CanvasBacking.Command.SetTransform(number a, number b, number c, number d, number e, number f)))
    Binding.operation2 realm pathPrototype "addPath" 1 (fun this count other transform ->
        let destination = path this
        Binding.requireArgumentCount "Path2D" "addPath" 1 count
        let source = pathArgument other
        CanvasBacking.addPath destination source (matrixInit transform)
        JsInterop.undefined ())
    Binding.operation0 realm prototype "getTransform" 0 (fun this _ ->
        let snapshot = JsInterop.ofShared { Components = CanvasBacking.getTransform (context this) }
        Binding.setPrototype realm snapshot matrixPrototype
        snapshot)

    Binding.attribute realm metricsPrototype "width" (fun this -> JsInterop.ofNumber (metric this).Width) None
    Binding.attribute realm metricsPrototype "actualBoundingBoxAscent" (fun this -> JsInterop.ofNumber (metric this).Ascent) None
    Binding.attribute realm metricsPrototype "actualBoundingBoxDescent" (fun this -> JsInterop.ofNumber (metric this).Descent) None
    Binding.operation1 realm prototype "measureText" 1 (fun this count text ->
        let node = context this
        require "measureText" 1 count
        let width, ascent, descent = CanvasBacking.measureText node (Binding.toDOMString text)
        let value = JsInterop.ofShared { Width = width; Ascent = ascent; Descent = descent }
        Binding.setPrototype realm value metricsPrototype
        value)
    for name, command in [ "fillText", CanvasBacking.Command.FillText; "strokeText", CanvasBacking.Command.StrokeText ] do
        Binding.operation4 realm prototype name 3 (fun this count text x y maxWidth ->
            let node = context this
            require name 3 count
            let text, x, y = Binding.toDOMString text, number x, number y
            let limit = if Binding.isUndefined maxWidth then None else Some (number maxWidth)
            run node (command (text, x, y, limit)))

    Binding.operation realm prototype "drawImage" 3 (fun this args ->
        let dest = context this
        Binding.requireArguments contextName "drawImage" 3 args
        let count = JsInterop.arrayLength args
        if count <> 3 && count <> 5 && count < 9 then
            Binding.typeError<unit> "drawImage requires 3, 5, or 9 arguments."
        let source = Binding.toNode "HTMLCanvasElement" isCanvas (Binding.arg args 0)
        let coordinates = Array.init (min 8 (count - 1)) (fun i -> number (Binding.arg args (i + 1)))
        let width, height = CanvasBacking.dimensions source
        if width = 0L || height = 0L then
            Binding.throwDomException<unit> "InvalidStateError" "The source canvas has no pixels."
        run dest (CanvasBacking.Command.DrawImage(source, coordinates)))

    let imageDataCtor () = JsInterop.get realm.Global "ImageData"
    let toLong value =
        let n = number value
        if not (finite n) then 0 else int n
    Binding.operation realm prototype "createImageData" 2 (fun this args ->
        context this |> ignore
        Binding.requireArguments contextName "createImageData" 1 args
        let count = JsInterop.arrayLength args
        let w, h =
            if count = 1 then
                let other = Binding.arg args 0
                if not (isObject other) then
                    Binding.typeError<unit> "Failed to execute 'createImageData': parameter 1 is not of type 'ImageData'."
                abs (toLong (JsInterop.get other "width")), abs (toLong (JsInterop.get other "height"))
            else
                abs (toLong (Binding.arg args 0)), abs (toLong (Binding.arg args 1))
        if w <= 0 || h <= 0 then
            Binding.throwDomException<unit> "IndexSizeError" "The source width or height is zero."
        Binding.construct realm (imageDataCtor ()) [ JsInterop.ofInt w; JsInterop.ofInt h ])

    Binding.operation realm prototype "putImageData" 3 (fun this args ->
        let node = context this
        Binding.requireArguments contextName "putImageData" 3 args
        let count = JsInterop.arrayLength args
        if count >= 4 && count < 7 then
            Binding.typeError<unit> "putImageData requires 3 or 7 arguments."
        let imageData = Binding.arg args 0
        if not (isObject imageData) then
            Binding.typeError<unit> "Failed to execute 'putImageData': parameter 1 is not of type 'ImageData'."
        let sw = toLong (JsInterop.get imageData "width")
        let sh = toLong (JsInterop.get imageData "height")
        let data = JsInterop.get imageData "data"
        if sw <= 0 || sh <= 0 || int64 sw * int64 sh * 4L > 67108864L then
            Binding.typeError<unit> "Invalid ImageData dimensions."
        let dx = toLong (Binding.arg args 1)
        let dy = toLong (Binding.arg args 2)
        let dirtyX, dirtyY, dirtyW, dirtyH =
            if count >= 7 then
                toLong (Binding.arg args 3), toLong (Binding.arg args 4), toLong (Binding.arg args 5), toLong (Binding.arg args 6)
            else 0, 0, sw, sh
        let expected = sw * sh * 4
        let shmOffset = JsInterop.stageViewToCanvasShm data expected
        if shmOffset >= 0 then
            run node (CanvasBacking.Command.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, expected))
        else
            let pixels = Array.zeroCreate<byte> expected
            let copied = JsInterop.copyViewToBytes data pixels
            if copied <> expected then
                Binding.typeError<unit> "Failed to read ImageData pixel buffer."
            run node (CanvasBacking.Command.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, pixels)))

    Binding.operation4 realm prototype "getImageData" 4 (fun this count sxVal syVal swVal shVal ->
        let node = context this
        require "getImageData" 4 count
        let mutable sx = toLong sxVal
        let mutable sy = toLong syVal
        let mutable sw = toLong swVal
        let mutable sh = toLong shVal
        if sw = 0 || sh = 0 then
            Binding.throwDomException<unit> "IndexSizeError" "The source width or height is zero."
        if sw < 0 then sx <- sx + sw; sw <- -sw
        if sh < 0 then sy <- sy + sh; sh <- -sh
        if int64 sw * int64 sh * 4L > 67108864L then
            Binding.typeError<unit> "ImageData exceeds maximum size."
        let cw, ch = CanvasBacking.dimensions node
        let rgba = ctx.ReadCanvasPixels node (int cw) (int ch) sx sy sw sh
        let img = Binding.construct realm (imageDataCtor ()) [ JsInterop.ofInt sw; JsInterop.ofInt sh ]
        let copied = JsInterop.copyBytesToView (JsInterop.get img "data") rgba
        if copied <> rgba.Length then
            Binding.typeError<unit> "Failed to populate ImageData buffer."
        img)

    Binding.operation2 realm elementPrototype "toDataURL" 0 (fun this _argc mimeType _quality ->
        let node = canvas this
        let cw, ch = CanvasBacking.dimensions node
        let mime = if Binding.isUndefined mimeType then "image/png" else Binding.toDOMString mimeType
        JsInterop.ofString (ctx.CanvasToDataUrl node (int cw) (int ch) mime))

let private installTextEditing (ctx: VmDom.Context) (realm: Binding.Realm) =
    let htmlPrototype = Binding.prototypeOf realm "HTMLElement"
    for name, focus in [ "focus", true; "blur", false ] do
        Binding.operation0 realm htmlPrototype name 0 (fun this _ ->
            let node = Binding.receiver "HTMLElement" isHtmlElement this
            if not focus || not (Forms.isDisabled node) then ctx.SetFocus node focus
            JsInterop.undefined ())
    for name, isControl, hasSelection in
        [ "HTMLInputElement", Browser.DomImpl.HTMLInputElement.is,
            (fun node -> List.contains (Forms.inputType node) [ "text"; "search"; "tel"; "url"; "password" ])
          "HTMLTextAreaElement", Browser.DomImpl.HTMLTextAreaElement.is, (fun _ -> true) ] do
        let prototype = Binding.prototypeOf realm name
        let control this = Binding.receiver name isControl this
        let check node =
            if not (hasSelection node) then Binding.throwDomException<unit> "InvalidStateError" "This control does not support text selection."
        let index value = int (min (int64 System.Int32.MaxValue) (Binding.toUnsignedLong value))
        Binding.operation0 realm prototype "select" 0 (fun this _ ->
            let node = control this
            if hasSelection node then setControlSelection node 0 (controlEditText node).Length "none"
            JsInterop.undefined ())
        Binding.operation realm prototype "setSelectionRange" 2 (fun this args ->
            let node = control this
            let count = JsInterop.arrayLength args
            Binding.requireArgumentCount name "setSelectionRange" 2 (JsInterop.ofInt count)
            check node
            let start = index (Binding.arg args 0)
            let finish = index (Binding.arg args 1)
            let direction = Binding.arg args 2
            let direction = if Binding.isUndefined direction then "none" else Binding.toDOMString direction
            setControlSelection node start finish direction
            JsInterop.undefined ())
        for attributeName, isStart in [ "selectionStart", true; "selectionEnd", false ] do
            Binding.attribute realm prototype attributeName
                (fun this ->
                    let node = control this
                    if hasSelection node then
                        let start, finish, _ = controlSelection node
                        JsInterop.ofInt (if isStart then start else finish)
                    else JsInterop.nullValue ())
                (Some (fun this value ->
                    let node = control this
                    check node
                    let start, finish, direction = controlSelection node
                    let next = index value
                    if isStart then setControlSelection node next (max next finish) direction
                    else setControlSelection node start next direction))
        Binding.attribute realm prototype "selectionDirection"
            (fun this ->
                let node = control this
                if hasSelection node then
                    let _, _, direction = controlSelection node
                    JsInterop.ofString direction
                else JsInterop.nullValue ())
            (Some (fun this value ->
                let node = control this
                check node
                let start, finish, _ = controlSelection node
                setControlSelection node start finish (Binding.toDOMString value)))

/// Expose the same selection that pointer dragging, copying and painting use.
let installSelection (realm: Binding.Realm) (doc: VmDocument.Document) =
    let prototype = Binding.defineInterface realm "Selection" None 0 None
    let selection = JsInterop.newObject ()
    Binding.setPrototype realm selection prototype
    let self this =
        if not (JsInterop.strictEquals this selection) then JsInterop.typeError<unit> "Illegal invocation"
        doc
    let current this = (self this).Selection
    let collapsed (range: Browser.Selection.SelectionRange option) =
        match range with None -> true | Some value -> value.Anchor = value.Focus
    for name, endpoint in [ "anchor", (fun (range: Browser.Selection.SelectionRange) -> range.Anchor); "focus", (fun range -> range.Focus) ] do
        Binding.attribute realm prototype (name + "Node") (fun this ->
            let doc = self this
            match doc.Selection with
            | Some range -> Binding.ofNodeOption (Map.tryFind (endpoint range).NodeId doc.Nodes)
            | None -> JsInterop.nullValue ()) None
        Binding.attribute realm prototype (name + "Offset") (fun this ->
            JsInterop.ofInt (match current this with Some range -> (endpoint range).CharOffset | None -> 0)) None
    Binding.attribute realm prototype "rangeCount" (fun this -> JsInterop.ofInt (if (current this).IsSome then 1 else 0)) None
    Binding.attribute realm prototype "isCollapsed" (fun this -> JsInterop.ofBoolean (collapsed (current this))) None
    Binding.attribute realm prototype "type" (fun this ->
        let range = current this
        JsInterop.ofString (if range.IsNone then "None" elif collapsed range then "Caret" else "Range")) None
    let clear this _ =
        let doc = self this
        doc.Selection <- None
        doc.Selecting <- false
        JsInterop.undefined ()
    Binding.operation0 realm prototype "removeAllRanges" 0 clear
    Binding.operation0 realm prototype "empty" 0 clear
    Binding.operation0 realm prototype "toString" 0 (fun this _ ->
        let doc = self this
        JsInterop.ofString (match doc.Selection with
                            | None -> ""
                            | Some range -> Browser.Selection.extractText doc.Root (Browser.Selection.normalize doc.Root range)))
    Binding.operation0 realm (Binding.prototypeOf realm "Document") "getSelection" 0 (fun this _ ->
        let node = Binding.receiver "Document" Browser.DomImpl.Document.is this
        if obj.ReferenceEquals(node, doc.DocumentNode) then selection else JsInterop.nullValue ())
    Binding.operation0 realm (Binding.prototypeOf realm "Window") "getSelection" 0 (fun this _ ->
        Binding.receiverOf "Window" Browser.DomImpl.Window.receiver this |> ignore
        selection)

/// ShadowRoot.innerHTML: the ShadowRoot interface object comes from the runtime's DOM surface.
let private installShadowRootInnerHtml (ctx: VmDom.Context) (realm: Binding.Realm) =
    if JsInterop.isCallable (JsInterop.get realm.Global "ShadowRoot") then
        let shadowRoot (this: JsValue) =
            match JsInterop.tryShared<DomNode> this with
            | Some node when isShadowRoot node -> node
            | _ -> Binding.typeError<DomNode> "Illegal invocation"
        Binding.attribute realm (Binding.prototypeOf realm "ShadowRoot") "innerHTML"
            (fun this -> Browser.DomImpl.Element.get_shadowRootInnerHTML (shadowRoot this))
            (Some (fun this value ->
                Reactions.scope (fun () -> Browser.DomImpl.Element.set_shadowRootInnerHTML ctx (shadowRoot this) value)))

let install (ctx: VmDom.Context) =
    let realm = Binding.createRealm owned
    installDomException realm
    installCssNamespace realm
    installPerformanceObserver realm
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
    installCanvas ctx realm
    Observers.Resize.install realm
    installCustomElements realm
    installTextEditing ctx realm
    installEvents realm
    Browser.DomImpl.Window.install realm
    installHooks ctx
    installCreateDocument realm ctx
    installUrlExtras realm
    installBlobFetch realm
    let document = JsInterop.ofShared ctx.Document
    for name in shadowedDocumentMembers do JsInterop.delete document name |> ignore
    let textPrototype = Binding.prototypeOf realm "Text"
    let commentPrototype = Binding.prototypeOf realm "Comment"
    let doctypePrototype = Binding.prototypeOf realm "DocumentType"
    Binding.constant realm (JsInterop.get realm.Global "Node") "DOCUMENT_TYPE_NODE" (JsInterop.ofInt 10)
    // Elements whose interface F# defines and the QuoteLang surface does not give them.
    let svgPrototype = Binding.prototypeOf realm "SVGElement"
    let elementPrototypes = htmlElements |> List.map (fun (local, iface) -> local, Binding.prototypeOf realm iface)
    let assign (node: DomNode) =
        match node.kind with
        | TextNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) textPrototype
        | CommentNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) commentPrototype
        | ElementNode ("#doctype", _, _, _) -> Binding.setPrototype realm (JsInterop.ofShared node) doctypePrototype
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
    Browser.DomImpl.Window.syncRoot ()
    installShadowRootInnerHtml ctx realm

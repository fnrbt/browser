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
      "DragEvent"; "ClipboardEvent"; "StorageEvent"; "SecurityPolicyViolationEvent" ]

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
      "AbortController"; "AbortSignal"; "SVGElement"; "SVGGraphicsElement"; "SVGSVGElement"; "SVGAElement"; "FormData"; "ValidityState"
      "Blob"; "File"; "FileList"; "FileReader"; "HTMLOptionsCollection"; "TextDecoder"
      "DataTransfer"; "DataTransferItemList"; "DataTransferItem"; "MessageChannel"; "MessagePort" ] @ htmlElementInterfaces @ eventInterfaces
        @ [ "CanvasRenderingContext2D"; "TextMetrics"; "Path2D"; "CanvasGradient" ]

/// Own properties the QuoteLang surface puts on the document node that would hide the
/// Document, Node and ParentNode members F# now defines on the prototypes.
let private shadowedDocumentMembers =
    [ "createElement"; "createElementNS"; "createTextNode"; "createComment"; "createDocumentFragment"
      "getElementById"; "getElementsByTagName"; "getElementsByClassName"; "querySelector"; "querySelectorAll"
      "importNode"; "contains"; "documentElement"; "head"; "body"; "nodeType"; "nodeName"
      "ownerDocument"; "parentNode"; "parentElement"; "cookie"; "implementation" ]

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
        let setCtor = JsInterop.get realm.Global "Set"
        let mapCtor = JsInterop.get realm.Global "Map"
        let iterSym = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
        let highlightProto =
            Binding.defineInterface realm "Highlight" None 0 (Some (fun this args ->
                let obj = Binding.constructed realm this (JsInterop.newObject ())
                let backing = Binding.construct realm setCtor []
                let n = JsInterop.arrayLength args
                for i in 0 .. n - 1 do
                    Binding.callMethod backing "add" [ JsInterop.getIndex args i ] |> ignore
                JsInterop.set obj "__ranges" backing
                JsInterop.set obj "__priority" (JsInterop.ofInt 0)
                JsInterop.set obj "__type" (JsInterop.ofString "highlight")
                obj))
        let requireHighlightRanges this =
            let backing = JsInterop.get this "__ranges"
            if Binding.isUndefined backing then Binding.typeError<JsValue> "Illegal invocation"
            else backing
        Binding.attribute realm highlightProto "priority"
            (fun this -> requireHighlightRanges this |> ignore; JsInterop.get this "__priority")
            (Some (fun this v -> requireHighlightRanges this |> ignore; JsInterop.set this "__priority" (JsInterop.ofNumber (JsInterop.toNumber v))))
        Binding.attribute realm highlightProto "type"
            (fun this -> requireHighlightRanges this |> ignore; JsInterop.get this "__type")
            (Some (fun this v -> requireHighlightRanges this |> ignore; JsInterop.set this "__type" (JsInterop.ofString (Binding.toDOMString v))))
        Binding.attribute realm highlightProto "size"
            (fun this -> JsInterop.get (requireHighlightRanges this) "size") None
        Binding.operation1 realm highlightProto "add" 1 (fun this argc v ->
            Binding.requireArgumentCount "Highlight" "add" 1 argc
            Binding.callMethod (requireHighlightRanges this) "add" [ v ] |> ignore
            this)
        Binding.operation1 realm highlightProto "delete" 1 (fun this argc v ->
            Binding.requireArgumentCount "Highlight" "delete" 1 argc
            Binding.callMethod (requireHighlightRanges this) "delete" [ v ])
        Binding.operation1 realm highlightProto "has" 1 (fun this argc v ->
            Binding.requireArgumentCount "Highlight" "has" 1 argc
            Binding.callMethod (requireHighlightRanges this) "has" [ v ])
        Binding.operation0 realm highlightProto "clear" 0 (fun this _ ->
            Binding.callMethod (requireHighlightRanges this) "clear" [])
        Binding.operation2 realm highlightProto "forEach" 1 (fun this argc cb thisArg ->
            Binding.requireArgumentCount "Highlight" "forEach" 1 argc
            let b = requireHighlightRanges this
            Binding.callMethod b "forEach" (if not (Binding.isUndefined thisArg) then [ cb; thisArg ] else [ cb ]))
        for m in [ "entries"; "keys"; "values" ] do
            Binding.operation0 realm highlightProto m 0 (fun this _ ->
                Binding.callMethod (requireHighlightRanges this) m [])
        Binding.defineValueKey realm highlightProto iterSym
            (JsInterop.export0 "[Symbol.iterator]" 0 (fun this _ ->
                Binding.callMethod (requireHighlightRanges this) "values" []))
            true false true
        let registryProto = Binding.defineInterface realm "HighlightRegistry" None 0 None
        let requireRegistryMap this =
            let backing = JsInterop.get this "__map"
            if Binding.isUndefined backing then Binding.typeError<JsValue> "Illegal invocation"
            else backing
        Binding.attribute realm registryProto "size"
            (fun this -> JsInterop.get (requireRegistryMap this) "size") None
        Binding.operation1 realm registryProto "get" 1 (fun this argc k ->
            Binding.requireArgumentCount "HighlightRegistry" "get" 1 argc
            Binding.callMethod (requireRegistryMap this) "get" [ k ])
        Binding.operation2 realm registryProto "set" 2 (fun this argc k v ->
            Binding.requireArgumentCount "HighlightRegistry" "set" 2 argc
            Binding.callMethod (requireRegistryMap this) "set" [ k; v ] |> ignore
            this)
        Binding.operation1 realm registryProto "has" 1 (fun this argc k ->
            Binding.requireArgumentCount "HighlightRegistry" "has" 1 argc
            Binding.callMethod (requireRegistryMap this) "has" [ k ])
        Binding.operation1 realm registryProto "delete" 1 (fun this argc k ->
            Binding.requireArgumentCount "HighlightRegistry" "delete" 1 argc
            Binding.callMethod (requireRegistryMap this) "delete" [ k ])
        Binding.operation0 realm registryProto "clear" 0 (fun this _ ->
            Binding.callMethod (requireRegistryMap this) "clear" [])
        Binding.operation2 realm registryProto "forEach" 1 (fun this argc cb thisArg ->
            Binding.requireArgumentCount "HighlightRegistry" "forEach" 1 argc
            let b = requireRegistryMap this
            Binding.callMethod b "forEach" (if not (Binding.isUndefined thisArg) then [ cb; thisArg ] else [ cb ]))
        for m in [ "entries"; "keys"; "values" ] do
            Binding.operation0 realm registryProto m 0 (fun this _ ->
                Binding.callMethod (requireRegistryMap this) m [])
        Binding.defineValueKey realm registryProto iterSym
            (JsInterop.export0 "[Symbol.iterator]" 0 (fun this _ ->
                Binding.callMethod (requireRegistryMap this) "entries" []))
            true false true
        let highlightsRegistry = JsInterop.newObject ()
        Binding.setPrototype realm highlightsRegistry registryProto
        JsInterop.set highlightsRegistry "__map" (Binding.construct realm mapCtor [])
        Binding.defineValue realm css "highlights" highlightsRegistry true false true
        Binding.defineValue realm css "supports" supports true false true
        Binding.defineValue realm css "escape" escape true false true
        Binding.defineValue realm realm.Global "CSS" css true false true

/// Legacy Navigation Timing. A same-document history change does not replace this object.
let private installPerformanceNavigation (realm: Binding.Realm) =
    let prototype = Binding.defineInterface realm "PerformanceNavigation" None 0 None
    let navigation = JsInterop.newObject ()
    Binding.setPrototype realm navigation prototype
    for name, code in [ "TYPE_NAVIGATE", 0; "TYPE_RELOAD", 1; "TYPE_BACK_FORWARD", 2; "TYPE_RESERVED", 255 ] do
        Binding.constant realm prototype name (JsInterop.ofInt code)
    let check this =
        if not (JsInterop.strictEquals this navigation) then Binding.typeError<unit> "Illegal invocation"
    // The network layer exposes only the final URL, not a verified same-origin redirect chain.
    let redirectCount = JsInterop.ofInt 0
    Binding.attribute realm prototype "type" (fun this -> check this; JsInterop.ofInt (world ()).NavigationType) None
    Binding.attribute realm prototype "redirectCount" (fun this -> check this; redirectCount) None
    Binding.operation0 realm prototype "toJSON" 0 (fun this _ ->
        check this
        let result = JsInterop.newObject ()
        JsInterop.set result "type" (JsInterop.ofInt (world ()).NavigationType)
        JsInterop.set result "redirectCount" redirectCount
        result)
    let performance = JsInterop.get realm.Global "performance"
    Binding.attribute realm performance "navigation" (fun this ->
        if not (JsInterop.strictEquals this performance) then Binding.typeError<JsValue> "Illegal invocation"
        else navigation) None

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
    if JsInterop.isNullOrUndefined (JsInterop.get realm.Global "PerformanceEntry") then
        let entryProto = Binding.defineInterface realm "PerformanceEntry" None 0 None
        let illegal _ = Binding.typeError<JsValue> "Illegal invocation"
        for prop in [ "name"; "entryType"; "startTime"; "duration" ] do
            Binding.attribute realm entryProto prop illegal None
        Binding.operation0 realm entryProto "toJSON" 0 (fun _ _ -> illegal ())
        Binding.defineInterface realm "PerformanceResourceTiming" (Some "PerformanceEntry") 0 None |> ignore
        Binding.defineInterface realm "PerformanceNavigationTiming" (Some "PerformanceResourceTiming") 0 None |> ignore
    if JsInterop.isNullOrUndefined (JsInterop.get realm.Global "PerformanceObserverEntryList") then
        let listProto = Binding.defineInterface realm "PerformanceObserverEntryList" None 0 None
        Binding.operation0 realm listProto "getEntries" 0 (fun _ _ -> JsInterop.newArray 0)
        Binding.operation1 realm listProto "getEntriesByType" 1 (fun _ _ _ -> JsInterop.newArray 0)
        Binding.operation1 realm listProto "getEntriesByName" 1 (fun _ _ _ -> JsInterop.newArray 0)

/// DOMException (WebIDL §3.14.1), when the world has none: an Error with a name and a code.
let private installDomException (realm: Binding.Realm) =
    if not (JsInterop.isCallable (JsInterop.get realm.Global "DOMException")) then
        let prototype = JsInterop.newObject ()
        Binding.setPrototype realm prototype (JsInterop.get (JsInterop.get realm.Global "Error") "prototype")
        let ctor =
            JsInterop.exportConstructor "DOMException" 0 (fun _ args ->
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
        { Ctx = ctx; NavigationType = 0; Realm = realm
          PendingMutationObservers = []; NextObserver = 0; MutationObserverCount = 0; SubtreeObserverCount = 0
          MutationRecordPrototype = JsInterop.undefined (); Suppress = 0
          QueueMutationTask = Observers.createMutationScheduler realm
          ResizeObservers = []; NextResizeObserver = 0; ResizeSample = None
          RequestResizeFrame = ignore
          Definitions = []; WhenDefined = []; DefinitionRunning = false
          ReactionStack = []; Backup = ResizeArray<DomNode>(); BackupQueued = false; BackupTask = JsInterop.undefined ()
          Version = 0; Prototypes = []; CollectionTraps = JsInterop.undefined ()
          CssRuleListTraps = JsInterop.undefined ()
          StyleSheetListTraps = JsInterop.undefined ()
          AdoptedSheetTraps = JsInterop.undefined ()
          RuleStyleTraps = JsInterop.undefined ()
          CollectionKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "collection" ]
          RuleStateKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "cssRuleState" ]
          RuleStyleKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "cssRuleStyle" ]
          Failed = failedMarker; ReportAndFail = reportAndFail
          Window = newTargetState realm.Global false
          FrameTraps = JsInterop.undefined (); FramePrototype = JsInterop.undefined (); WindowNames = JsInterop.undefined ()
          PublishedFrameNames = Set.empty; PublishedFrameCount = 0
          TargetKey = Binding.callWith symbolCtor (JsInterop.undefined ()) [ JsInterop.ofString "eventTarget" ]
          EventTargetPrototype = JsInterop.undefined (); EventConstructors = []
          InvokeObjectListener = Events.createObjectListenerInvoker ()
          Performance = JsInterop.get realm.Global "performance"
          NavigationTimingEntry = JsInterop.undefined ()
          ReportingError = false
          Swallow = JsInterop.export1 "swallow" 1 (fun _ _ _ -> JsInterop.undefined ())
          PendingErrors = []; Reporter = Events.reportError
          ReportToConsole = (fun error _ -> Events.consoleError error)
          CurrentEvent = JsInterop.undefined (); HostTask = false; CallbackDepth = 0
          FollowHyperlink = ignore; MicrotaskCheckpoint = ignore; ClickInProgress = []
          SubmitForm = (fun _ _ _ _ -> ()); FiringSubmission = []; ConstructingEntryList = []
          BlobUrls = []; BlobUrlSerial = 0; SelectIndexAccessors = ResizeArray<JsValue * JsValue>(); SurfaceCreateObjectUrl = JsInterop.undefined (); SurfaceRevokeObjectUrl = JsInterop.undefined () }
    setWorld world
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
        JsInterop.exportConstructor "Option" 0 (fun this args ->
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
                Binding.ofNode element))
    Binding.defineValue realm option "prototype" optionPrototype false false false
    Binding.defineValue realm realm.Global "Option" option true false true

/// What WebIDL gives interfaces with an indexed getter or a value iterator: the iteration
/// methods of %Array.prototype%; and the members the generator does not make (classList's
/// [PutForwards=value], the Node members an Attr answers).
let private installExtras (realm: Binding.Realm) =
    let arrayPrototype = JsInterop.get (JsInterop.get realm.Global "Array") "prototype"
    let iterator = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
    let values = JsInterop.get arrayPrototype "values"
    for name in [ "NodeList"; "HTMLCollection"; "NamedNodeMap"; "DOMTokenList"; "DOMStringList"; "FileList"; "CSSRuleList"; "DataTransferItemList" ] do
        let prototype = Binding.prototypeOf realm name
        Binding.defineValueKey realm prototype iterator values true false true
        if name = "NodeList" || name = "DOMTokenList" then
            for method in [ "entries"; "keys"; "values"; "forEach" ] do
                Binding.defineValue realm prototype method (JsInterop.get arrayPrototype method) true true true
    let perfCtor = JsInterop.get realm.Global "Performance"
    if JsInterop.isCallable perfCtor then
        let perfProto = JsInterop.get perfCtor "prototype"
        if JsInterop.valueKind perfProto >= 6 then
            Binding.setPrototype realm perfProto (Binding.prototypeOf realm "EventTarget")
    let elementProto = Binding.prototypeOf realm "Element"
    Binding.attribute realm elementProto "classList"
        (fun this -> Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class")
        (Some (fun this value ->
            let list = Collections.tokenList (Binding.receiver "Element" Browser.DomImpl.Element.is this) "class"
            JsInterop.set list "value" value))
    Binding.attribute realm elementProto "part"
        (fun this -> Browser.DomImpl.Element.get_part (Binding.receiver "Element" Browser.DomImpl.Element.is this))
        (Some (fun this value ->
            let list = Browser.DomImpl.Element.get_part (Binding.receiver "Element" Browser.DomImpl.Element.is this)
            JsInterop.set list "value" value))
    let cssStyleRuleProto = Binding.defineInterface realm "CSSStyleRule" (Some "CSSRule") 0 None
    Binding.attribute realm cssStyleRuleProto "selectorText"
        (fun this -> JsInterop.ofString (Browser.DomImpl.CSSRule.get_selectorText (Binding.receiverOf "CSSStyleRule" Browser.DomImpl.CSSRule.receiver this)))
        (Some (fun this value -> Browser.DomImpl.CSSRule.set_selectorText (Binding.receiverOf "CSSStyleRule" Browser.DomImpl.CSSRule.receiver this) (Binding.toDOMString value)))
    Binding.attribute realm cssStyleRuleProto "style"
        (fun this -> Browser.DomImpl.CSSRule.get_style (Binding.receiverOf "CSSStyleRule" Browser.DomImpl.CSSRule.receiver this))
        (Some (fun this value ->
            let styleObj = Browser.DomImpl.CSSRule.get_style (Binding.receiverOf "CSSStyleRule" Browser.DomImpl.CSSRule.receiver this)
            if not (JsInterop.isNullOrUndefined styleObj) then
                JsInterop.set styleObj "cssText" (JsInterop.ofString (Binding.toDOMString value))))
    let styleSheetListProto = Binding.defineInterface realm "StyleSheetList" None 0 None
    Binding.operation1 realm styleSheetListProto "item" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "StyleSheetList" "item" 1 argc
        Browser.DomBindings.CssomState.styleSheetListItem
            (Binding.receiverOf "StyleSheetList" Browser.DomBindings.CssomState.styleSheetListState this)
            (Binding.toUnsignedLong a0))
    Binding.attribute realm styleSheetListProto "length"
        (fun this ->
            Binding.ofInt64
                (Browser.DomBindings.CssomState.styleSheetListLength
                    (Binding.receiverOf "StyleSheetList" Browser.DomBindings.CssomState.styleSheetListState this)))
        None
    Binding.defineValueKey realm styleSheetListProto iterator values true false true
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
    Binding.attribute realm attr "ownerDocument" (fun this -> Binding.ofNode (self this).Document) None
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
        let ctor = JsInterop.exportConstructor name 0 (fun this _ -> Reactions.htmlElementConstructor htmlElement this)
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
    Events.installLegacy realm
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

/// ES2025 Iterator.prototype helper consumer methods (ECMA-262 §27.1.4).
/// Only installs each method if absent so native runtime implementations take precedence.
let private installIteratorHelpers (realm: Binding.Realm) (iteratorPrototype: JsValue) =
    if JsInterop.valueKind iteratorPrototype >= 6 then
        let closeIterator (it: JsValue) =
            let ret = JsInterop.get it "return"
            if not (Binding.isUndefined ret) && not (JsInterop.strictEquals ret (JsInterop.nullValue ())) then
                if not (JsInterop.isCallable ret) then
                    Binding.typeError<unit> "Iterator return is not a function"
                Binding.callWith ret it [] |> ignore
        let requireIterDirect (this: JsValue) =
            if JsInterop.valueKind this < 6 then
                Binding.typeError<JsValue> "Iterator method called on non-object"
            else
                let nextMethod = JsInterop.get this "next"
                if not (JsInterop.isCallable nextMethod) then
                    Binding.typeError<JsValue> "Iterator next is not a function"
                else nextMethod
        let requireCallable (it: JsValue) (fn: JsValue) (name: string) =
            if not (JsInterop.isCallable fn) then
                closeIterator it
                Binding.typeError<unit> (name + " is not a function")
        let defineIfMissing (name: string) (fn: JsValue) =
            if Binding.isUndefined (JsInterop.get iteratorPrototype name) then
                Binding.defineValue realm iteratorPrototype name fn true false true
        let runFind (mode: int) =
            let name =
                if mode = 0 then "find"
                elif mode = 1 then "some"
                else "every"
            JsInterop.export1 name 1 (fun this _ predicate ->
                let nextMethod = requireIterDirect this
                requireCallable this predicate name
                let mutable shouldClose = false
                let mutable doneFlag = false
                let mutable counter = 0
                let mutable result =
                    if mode = 0 then JsInterop.undefined ()
                    elif mode = 1 then JsInterop.ofBoolean false
                    else JsInterop.ofBoolean true
                try
                    while not doneFlag do
                        let step = Binding.callWith nextMethod this []
                        if JsInterop.valueKind step < 6 then
                            Binding.typeError<unit> "Iterator result is not an object"
                        elif JsInterop.toBoolean (JsInterop.get step "done") then
                            doneFlag <- true
                        else
                            let value = JsInterop.get step "value"
                            shouldClose <- true
                            let matched = JsInterop.toBoolean (Binding.callWith predicate (JsInterop.undefined ()) [ value; JsInterop.ofInt counter ])
                            if mode = 0 && matched then
                                result <- value
                                doneFlag <- true
                            elif mode = 1 && matched then
                                result <- JsInterop.ofBoolean true
                                doneFlag <- true
                            elif mode = 2 && not matched then
                                result <- JsInterop.ofBoolean false
                                doneFlag <- true
                            else
                                shouldClose <- false
                                counter <- counter + 1
                finally
                    if shouldClose then closeIterator this
                result)
        defineIfMissing "find" (runFind 0)
        defineIfMissing "some" (runFind 1)
        defineIfMissing "every" (runFind 2)
        defineIfMissing "forEach"
            (JsInterop.export1 "forEach" 1 (fun this _ fn ->
                let nextMethod = requireIterDirect this
                requireCallable this fn "forEach"
                let mutable shouldClose = false
                let mutable doneFlag = false
                let mutable counter = 0
                try
                    while not doneFlag do
                        let step = Binding.callWith nextMethod this []
                        if JsInterop.valueKind step < 6 then
                            Binding.typeError<unit> "Iterator result is not an object"
                        elif JsInterop.toBoolean (JsInterop.get step "done") then
                            doneFlag <- true
                        else
                            let value = JsInterop.get step "value"
                            shouldClose <- true
                            Binding.callWith fn (JsInterop.undefined ()) [ value; JsInterop.ofInt counter ] |> ignore
                            shouldClose <- false
                            counter <- counter + 1
                finally
                    if shouldClose then closeIterator this
                JsInterop.undefined ()))
        defineIfMissing "toArray"
            (JsInterop.export0 "toArray" 0 (fun this _ ->
                let nextMethod = requireIterDirect this
                let items = ResizeArray<JsValue>()
                let mutable doneFlag = false
                while not doneFlag do
                    let step = Binding.callWith nextMethod this []
                    if JsInterop.valueKind step < 6 then
                        Binding.typeError<unit> "Iterator result is not an object"
                    elif JsInterop.toBoolean (JsInterop.get step "done") then
                        doneFlag <- true
                    else
                        items.Add (JsInterop.get step "value")
                let arr = JsInterop.newArray items.Count
                let mutable i = 0
                while i < items.Count do
                    JsInterop.setIndex arr i items.[i]
                    i <- i + 1
                arr))
        defineIfMissing "reduce"
            (JsInterop.export "reduce" 1 (fun this args ->
                let nextMethod = requireIterDirect this
                let argc = JsInterop.arrayLength args
                let reducer = Binding.arg args 0
                requireCallable this reducer "reduce"
                let mutable hasAcc = argc >= 2
                let mutable acc = if hasAcc then Binding.arg args 1 else JsInterop.undefined ()
                let mutable counter = 0
                if not hasAcc then
                    let first = Binding.callWith nextMethod this []
                    if JsInterop.valueKind first < 6 then
                        Binding.typeError<unit> "Iterator result is not an object"
                    elif JsInterop.toBoolean (JsInterop.get first "done") then
                        Binding.typeError<unit> "Reduce of empty iterator with no initial value"
                    else
                        acc <- JsInterop.get first "value"
                        hasAcc <- true
                        counter <- 1
                let mutable shouldClose = false
                let mutable doneFlag = false
                try
                    while not doneFlag do
                        let step = Binding.callWith nextMethod this []
                        if JsInterop.valueKind step < 6 then
                            Binding.typeError<unit> "Iterator result is not an object"
                        elif JsInterop.toBoolean (JsInterop.get step "done") then
                            doneFlag <- true
                        else
                            let value = JsInterop.get step "value"
                            shouldClose <- true
                            acc <- Binding.callWith reducer (JsInterop.undefined ()) [ acc; value; JsInterop.ofInt counter ]
                            shouldClose <- false
                            counter <- counter + 1
                finally
                    if shouldClose then closeIterator this
                acc))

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
    installIteratorHelpers realm iteratorPrototype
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
                if it.Index >= list.Count then
                    JsInterop.set result "value" (JsInterop.undefined ())
                    JsInterop.set result "done" (JsInterop.ofBoolean true)
                else
                    let name, value = list.[it.Index]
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
            while i < target.List.Count do
                let name, value = target.List.[i]
                Binding.callWith callback thisArg [ JsInterop.ofString value; JsInterop.ofString name; this ] |> ignore
                i <- i + 1
            JsInterop.undefined ()))
        true true true
    Binding.defineValue realm realm.Global "webkitURL" (JsInterop.get realm.Global "URL") true false true

/// DOMImplementation (DOM §4.5.1): interface, prototype operations, and Document.prototype.implementation.
let private installDomImplementation (realm: Binding.Realm) =
    let implementation = JsInterop.newObject ()
    let proto = Binding.defineInterface realm "DOMImplementation" None 0 None
    Binding.setPrototype realm implementation proto
    JsInterop.delete implementation "createHTMLDocument" |> ignore
    let checkImplReceiver (this: JsValue) =
        if not (JsInterop.strictEquals this implementation) then
            Binding.typeError<unit> "Illegal invocation"
    Binding.operation3 realm proto "createDocumentType" 3 (fun this argc qualifiedName publicId systemId ->
        checkImplReceiver this
        Binding.requireArgumentCount "DOMImplementation" "createDocumentType" 3 argc
        let name = Binding.toDOMString qualifiedName
        let colon = name.IndexOf ':'
        if not (validName true name)
           || (colon >= 0 && (colon = 0 || not (validName true (name.Substring(colon + 1))) || name.IndexOf(':', colon + 1) >= 0)) then
            invalidName<unit> name
        let publicId = Binding.toDOMString publicId
        let systemId = Binding.toDOMString systemId
        let ctx = (world ()).Ctx
        VmDom.withOwner ctx ctx.Document (fun () -> createDocumentType ctx.Factory name publicId systemId)
        |> Binding.ofNode)
    Binding.operation3 realm proto "createDocument" 2 (fun this argc ns qualifiedName doctype ->
        checkImplReceiver this
        Binding.requireArgumentCount "DOMImplementation" "createDocument" 2 argc
        let ctx = (world ()).Ctx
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
        Binding.ofNode document)
    Binding.operation1 realm proto "createHTMLDocument" 0 (fun this argc title ->
        checkImplReceiver this
        let ctx = (world ()).Ctx
        let doc = createDocument ctx.Factory
        VmDom.withOwner ctx doc (fun () ->
            let doctype = createDocumentType ctx.Factory "html" "" ""
            let html = Browser.DomImpl.Document.createElement ctx doc "html" (JsInterop.undefined ())
            let head = Browser.DomImpl.Document.createElement ctx doc "head" (JsInterop.undefined ())
            let body = Browser.DomImpl.Document.createElement ctx doc "body" (JsInterop.undefined ())
            Tree.append ctx doctype doc |> ignore
            Tree.append ctx html doc |> ignore
            Tree.append ctx head html |> ignore
            if JsInterop.toInt argc >= 1 && not (Binding.isUndefined title) then
                let titleEl = Browser.DomImpl.Document.createElement ctx doc "title" (JsInterop.undefined ())
                let text = Browser.DomImpl.Document.createTextNode ctx doc (Binding.toDOMString title)
                Tree.append ctx text titleEl |> ignore
                Tree.append ctx titleEl head |> ignore
            Tree.append ctx body html |> ignore)
        Binding.ofNode doc)
    Binding.operation0 realm proto "hasFeature" 0 (fun this _ ->
        checkImplReceiver this
        JsInterop.ofBoolean true)
    let docProto = Binding.prototypeOf realm "Document"
    if JsInterop.valueKind docProto >= 6 then
        Binding.attribute realm docProto "implementation"
            (fun this ->
                Binding.receiver "Document" Browser.DomImpl.Document.is this |> ignore
                implementation)
            None

[<SharedJsObject>]
type private XmlSerializerState = { Brand: bool }

let private xmlEscapeText (text: string) =
    text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")

let private xmlEscapeAttr (text: string) =
    text.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;")

let private xmlVoidHtml =
    set [ "area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"; "link"; "meta"; "param"; "source"; "track"; "wbr" ]

let rec private serializeXmlNode (inheritedNs: string option) (node: DomNode) : string =
    let kind = nodeKind node
    if kind = 9 || kind = 11 then
        node.children |> List.map (serializeXmlNode None) |> String.concat ""
    else
        match node.kind with
        | ElementNode ("#doctype", attrs, _, _) ->
            let name = Map.tryFind "name" attrs |> Option.defaultValue "html"
            let publicId = Map.tryFind "publicId" attrs |> Option.defaultValue ""
            let systemId = Map.tryFind "systemId" attrs |> Option.defaultValue ""
            if publicId <> "" then sprintf "<!DOCTYPE %s PUBLIC \"%s\" \"%s\">" name publicId systemId
            elif systemId <> "" then sprintf "<!DOCTYPE %s SYSTEM \"%s\">" name systemId
            else sprintf "<!DOCTYPE %s>" name
        | TextNode text -> xmlEscapeText text
        | CommentNode text -> sprintf "<!--%s-->" text
        | ElementNode (tag, attrs, _, _) ->
            let nsDecl =
                match node.namespaceUri with
                | Some ns when Some ns <> inheritedNs && not (Map.containsKey "xmlns" attrs) && not (tag.Contains(":")) ->
                    sprintf " xmlns=\"%s\"" (xmlEscapeAttr ns)
                | _ -> ""
            let attrStr =
                attributeNamesInOrder node
                |> List.map (fun k -> sprintf " %s=\"%s\"" k (xmlEscapeAttr (Map.find k attrs)))
                |> String.concat ""
            let nextNs = if node.namespaceUri.IsSome then node.namespaceUri else inheritedNs
            if node.children.IsEmpty && (node.namespaceUri <> Some htmlNamespace || Set.contains tag xmlVoidHtml) then
                sprintf "<%s%s%s/>" tag nsDecl attrStr
            else
                let inner = node.children |> List.map (serializeXmlNode nextNs) |> String.concat ""
                sprintf "<%s%s%s>%s</%s>" tag nsDecl attrStr inner tag

/// XMLSerializer (DOM Parsing §3.2): constructor + serializeToString(root).
let private installXmlSerializer (realm: Binding.Realm) =
    let proto =
        Binding.defineInterface realm "XMLSerializer" None 0
            (Some (fun this _ -> Binding.constructed realm this (JsInterop.ofShared { Brand = true })))
    Binding.operation1 realm proto "serializeToString" 1 (fun this argc root ->
        Binding.receiverOf "XMLSerializer" JsInterop.tryShared<XmlSerializerState> this |> ignore
        Binding.requireArgumentCount "XMLSerializer" "serializeToString" 1 argc
        let node = Binding.toNode "Node" Binding.anyNode root
        JsInterop.ofString (serializeXmlNode None node))

type private CanvasTarget =
    | CanvasNode of DomNode
    | PathGeometry of CanvasBacking.Path2D

[<SharedJsObject>]
type private CanvasTargetState = { Target: CanvasTarget }

[<SharedJsObject>]
type private CanvasTextMetrics = { Width: float; Ascent: float; Descent: float }

[<SharedJsObject>]
type private CanvasTransform = { Components: float[] }

[<SharedJsObject>]
type private CanvasGradientState = { Stops: ResizeArray<float * string> }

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

let private installCanvas (realm: Binding.Realm) =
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
    Binding.operation2 realm elementPrototype "getContext" 1 (fun this argc contextId options ->
        let node = canvas this
        Binding.requireArgumentCount "HTMLCanvasElement" "getContext" 1 argc
        let kind = Binding.toDOMString contextId
        let state = nodeState node
        if kind = "2d" then
            match state.CanvasContext with
            | Some value ->
                if (JsInterop.tryShared<CanvasTargetState> value).IsSome then value
                else JsInterop.nullValue ()
            | None ->
                CanvasBacking.init node
                let value = JsInterop.ofShared { Target = CanvasNode node }
                Binding.setPrototype realm value prototype
                state.CanvasContext <- Some value
                value
        elif kind = "webgl2" || kind = "webgl" || kind = "experimental-webgl" then
            match state.CanvasContext with
            | Some value ->
                if (JsInterop.tryShared<CanvasTargetState> value).IsSome then JsInterop.nullValue ()
                else value
            | None ->
                let factory = JsInterop.get realm.Global "__browserCreateWebGlContext"
                if JsInterop.isCallable factory then
                    CanvasBacking.init node
                    let args = JsInterop.newArray 3
                    JsInterop.setIndex args 0 this
                    JsInterop.setIndex args 1 (JsInterop.ofString kind)
                    JsInterop.setIndex args 2 options
                    let res = JsInterop.invoke factory (JsInterop.undefined ()) args
                    if JsInterop.isNullOrUndefined res then JsInterop.nullValue ()
                    else
                        state.CanvasContext <- Some res
                        res
                else JsInterop.nullValue ()
        elif kind = "webgpu" then
            match state.CanvasContext with
            | Some value ->
                if (JsInterop.tryShared<CanvasTargetState> value).IsSome then JsInterop.nullValue ()
                else value
            | None ->
                let factory = JsInterop.get realm.Global "__browserCreateWebGpuContext"
                if JsInterop.isCallable factory then
                    CanvasBacking.init node
                    let args = JsInterop.newArray 2
                    JsInterop.setIndex args 0 this
                    JsInterop.setIndex args 1 options
                    let res = JsInterop.invoke factory (JsInterop.undefined ()) args
                    if JsInterop.isNullOrUndefined res then JsInterop.nullValue ()
                    else
                        state.CanvasContext <- Some res
                        res
                else JsInterop.nullValue ()
        else JsInterop.nullValue ())
    Binding.operation5 realm realm.Global "__browserCanvasPresentShm" 5 (fun _this _argc canvasEl wVal hVal offVal lenVal ->
        let node = canvas canvasEl
        let w = Binding.toLong wVal
        let h = Binding.toLong hVal
        let shmOffset = Binding.toLong offVal
        let byteLen = Binding.toLong lenVal
        if w > 0 && h > 0 && shmOffset >= 0 && byteLen >= w * h * 4 then
            CanvasBacking.execute node (CanvasBacking.Command.PutImageDataShm(w, h, 0, 0, 0, 0, w, h, shmOffset, byteLen))
        JsInterop.undefined ())
    Binding.attribute realm prototype "canvas" (fun this -> Binding.ofNode (context this)) None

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
    Binding.operation1 realm prototype "setLineDash" 1 (fun this count value ->
        let node = context this
        require "setLineDash" 1 count
        if not (isObject value) then Binding.typeError<unit> "The provided value is not iterable."
        let dash = ResizeArray<float>()
        Binding.forEachSequence value (iteratorMethod value) (fun item -> dash.Add(number item))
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
                else Binding.forEachSequence radii method' addRadius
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

    let isCanvasImageSource node =
        isCanvas node
        || (isHtmlElement node && (localNameOf node = "img" || localNameOf node = "video"))
        || (node.namespaceUri = Some svgNamespace && localNameOf node = "image")

    Binding.operation realm prototype "drawImage" 3 (fun this args ->
        let dest = context this
        Binding.requireArguments contextName "drawImage" 3 args
        let count = JsInterop.arrayLength args
        if count <> 3 && count <> 5 && count < 9 then
            Binding.typeError<unit> "drawImage requires 3, 5, or 9 arguments."
        let source = Binding.toNode "CanvasImageSource" isCanvasImageSource (Binding.arg args 0)
        let coordinates = Array.init (min 8 (count - 1)) (fun i -> number (Binding.arg args (i + 1)))
        if isCanvas source then
            let width, height = CanvasBacking.dimensions source
            if width = 0L || height = 0L then
                Binding.throwDomException<unit> "InvalidStateError" "The source canvas has no pixels."
            run dest (CanvasBacking.Command.DrawImage(source, coordinates))
        else
            JsInterop.undefined ())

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
        let rgba = (world ()).Ctx.ReadCanvasPixels node (int cw) (int ch) sx sy sw sh
        let img = Binding.construct realm (imageDataCtor ()) [ JsInterop.ofInt sw; JsInterop.ofInt sh ]
        let copied = JsInterop.copyBytesToView (JsInterop.get img "data") rgba
        if copied <> rgba.Length then
            Binding.typeError<unit> "Failed to populate ImageData buffer."
        img)

    Binding.operation2 realm elementPrototype "toDataURL" 0 (fun this _argc mimeType _quality ->
        let node = canvas this
        let cw, ch = CanvasBacking.dimensions node
        let mime = if Binding.isUndefined mimeType then "image/png" else Binding.toDOMString mimeType
        JsInterop.ofString ((world ()).Ctx.CanvasToDataUrl node (int cw) (int ch) mime))

    let gradientPrototype = Binding.defineInterface realm "CanvasGradient" None 0 None
    let gradientOf value = Binding.receiverOf "CanvasGradient" JsInterop.tryShared<CanvasGradientState> value
    Binding.operation2 realm gradientPrototype "addColorStop" 2 (fun this argc offset color ->
        let g = gradientOf this
        Binding.requireArgumentCount "CanvasGradient" "addColorStop" 2 argc
        let off = number offset
        if not (finite off) || off < 0.0 || off > 1.0 then
            Binding.throwDomException<unit> "IndexSizeError" "The provided value is outside the range [0.0, 1.0]."
        g.Stops.Add((off, Binding.toDOMString color))
        JsInterop.undefined ())
    let newGradient () =
        let grad = JsInterop.ofShared { Stops = ResizeArray<float * string>() }
        Binding.setPrototype realm grad gradientPrototype
        grad
    Binding.operation4 realm prototype "createLinearGradient" 4 (fun this count x0 y0 x1 y1 ->
        context this |> ignore
        require "createLinearGradient" 4 count
        ignore (number x0, number y0, number x1, number y1)
        newGradient ())
    Binding.operation6 realm prototype "createRadialGradient" 6 (fun this count x0 y0 r0 x1 y1 r1 ->
        context this |> ignore
        require "createRadialGradient" 6 count
        ignore (number x0, number y0, number x1, number y1)
        let r0 = number r0
        let r1 = number r1
        if (finite r0 && r0 < 0.0) || (finite r1 && r1 < 0.0) then
            Binding.throwDomException<unit> "IndexSizeError" "The radius provided is negative."
        newGradient ())
    for name in [ "isPointInPath"; "isPointInStroke" ] do
        Binding.operation3 realm prototype name 2 (fun this _ _ _ _ ->
            context this |> ignore
            JsInterop.ofBoolean false)
    let compositeOps = System.Collections.Generic.Dictionary<int, string>()
    Binding.attribute realm prototype "globalCompositeOperation"
        (fun this ->
            let node = context this
            match compositeOps.TryGetValue node.id with
            | true, op -> JsInterop.ofString op
            | false, _ -> JsInterop.ofString "source-over")
        (Some (fun this value ->
            let node = context this
            compositeOps.[node.id] <- Binding.toDOMString value))

let private installTextEditing (realm: Binding.Realm) =
    let htmlPrototype = Binding.prototypeOf realm "HTMLElement"
    for name, focus in [ "focus", true; "blur", false ] do
        Binding.operation0 realm htmlPrototype name 0 (fun this _ ->
            let node = Binding.receiver "HTMLElement" isHtmlElement this
            if not focus || not (Forms.isDisabled node) then (world ()).Ctx.SetFocus node focus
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
            | Some range ->
                Binding.ofNodeOption (
                    match doc.Nodes.TryGetValue (endpoint range).NodeId with
                    | true, n -> Some n
                    | _ -> None)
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

/// The ShadowRoot interface object comes from the runtime's DOM surface.
let private installDocumentAndShadowRoot (realm: Binding.Realm) =
    let adoptedSheets iface receiver =
        Binding.attribute realm (Binding.prototypeOf realm iface) "adoptedStyleSheets"
            (fun this -> CssomState.getAdoptedSheets (receiver this))
            (Some (fun this value -> CssomState.setAdoptedSheets (receiver this) value))
    Binding.attribute realm (Binding.prototypeOf realm "Document") "styleSheets"
        (fun this -> CssomState.styleSheetList (Binding.receiver "Document" Browser.DomImpl.Document.is this))
        None
    adoptedSheets "Document" (Binding.receiver "Document" Browser.DomImpl.Document.is)
    if JsInterop.isCallable (JsInterop.get realm.Global "ShadowRoot") then
        let shadowRoot this = Binding.receiver "ShadowRoot" isShadowRoot this
        adoptedSheets "ShadowRoot" shadowRoot
        Binding.attribute realm (Binding.prototypeOf realm "ShadowRoot") "innerHTML"
            (fun this -> Browser.DomImpl.Element.get_shadowRootInnerHTML (shadowRoot this))
            (Some (fun this value ->
                Reactions.scope (fun () -> Browser.DomImpl.Element.set_shadowRootInnerHTML (world ()).Ctx (shadowRoot this) value)))

[<SharedJsObject>]
type private AnimState = {
    Target: DomNode
    mutable Id: string
    mutable PlayState: string
    Duration: float
    Delay: float
    Iterations: float
    Fill: string
    FinalStyles: (string * string) list
    mutable CurrentTime: float option
    mutable StartTime: float option
    mutable PlaybackRate: float
    mutable TimerId: JsValue option
    mutable FinishedPromise: (JsValue * JsValue * JsValue) option
    mutable FinishDeadlinePerfMs: float option
    mutable ScheduledTotalMs: float
}

let mutable private webAnimRemainingHook : unit -> float = fun () -> 0.0

/// Remaining time (ms) of the longest active finite Web Animation (total duration <= 2000ms), or 0.0.
let finiteAnimationRemainingMs () : float = webAnimRemainingHook ()

/// Reset the module-level WAAPI hook when tearing down the document world.
let detachWebAnimations () : unit = webAnimRemainingHook <- fun () -> 0.0

/// Web Animations subset (`Animation`, `Element.prototype.animate`, `getAnimations`):
/// drives lifecycle (`running` -> `finished`, or `idle` via `cancel()`), `onfinish` /
/// `oncancel` handlers, `EventTarget` listeners, and a lazily-allocated `.finished`
/// Promise so unused canceled animations never emit unhandled rejections.
let private installWebAnimations (realm: Binding.Realm) (_ctx: VmDom.Context) =
    let animProto = Binding.defineInterface realm "Animation" (Some "EventTarget") 0 None
    let activeByNode = System.Collections.Generic.Dictionary<int, ResizeArray<JsValue>>()
    let setTimeoutFn = JsInterop.get realm.Global "setTimeout"
    let clearTimeoutFn = JsInterop.get realm.Global "clearTimeout"
    let emptyPerfArgs = JsInterop.newArray 0

    let perfNowMs () : float =
        let perf = JsInterop.get realm.Global "performance"
        if JsInterop.isNullOrUndefined perf then 0.0
        else
            let nowFn = JsInterop.get perf "now"
            if JsInterop.isCallable nowFn then
                JsInterop.toNumber (JsInterop.invoke nowFn perf emptyPerfArgs)
            else 0.0

    let animState this =
        match JsInterop.tryShared<AnimState> this with
        | Some s -> s
        | None -> Binding.typeError<AnimState> "Illegal invocation"

    let addActive (nodeId: int) (animObj: JsValue) =
        let list =
            match activeByNode.TryGetValue nodeId with
            | true, existing -> existing
            | false, _ ->
                let created = ResizeArray<JsValue>()
                activeByNode.[nodeId] <- created
                created
        if not (list |> Seq.exists (fun item -> JsInterop.strictEquals item animObj)) then
            list.Add animObj

    let removeActive (nodeId: int) (animObj: JsValue) =
        match activeByNode.TryGetValue nodeId with
        | true, list ->
            for i in list.Count - 1 .. -1 .. 0 do
                if JsInterop.strictEquals list.[i] animObj then list.RemoveAt i
            if list.Count = 0 then activeByNode.Remove nodeId |> ignore
        | false, _ -> ()

    let clearAnimTimer (s: AnimState) =
        match s.TimerId with
        | Some tid ->
            Binding.callWith clearTimeoutFn realm.Global [ tid ] |> ignore
            s.TimerId <- None
        | None -> ()
        s.FinishDeadlinePerfMs <- None
        s.ScheduledTotalMs <- 0.0

    let createCapability () =
        let callbacks = JsInterop.newArray 2
        let executor = JsInterop.export2 "animPromiseExecutor" 2 (fun _ _ resolve reject ->
            JsInterop.setIndex callbacks 0 resolve
            JsInterop.setIndex callbacks 1 reject
            JsInterop.undefined ())
        let promise = Binding.construct realm (JsInterop.get realm.Global "Promise") [ executor ]
        promise, JsInterop.getIndex callbacks 0, JsInterop.getIndex callbacks 1

    let abortError () =
        Binding.construct realm (JsInterop.get realm.Global "DOMException")
            [ JsInterop.ofString "The user aborted a request."; JsInterop.ofString "AbortError" ]

    let dispatchAnimEvent (animObj: JsValue) (eventType: string) (currentTime: float option) =
        let event = Events.create [ "Event" ] eventType (JsInterop.newObject ())
        let evObj = JsInterop.ofShared event
        Binding.setPrototype realm evObj (Binding.prototypeOf realm "Event")
        event.Trusted <- true
        JsInterop.set evObj "currentTime"
            (match currentTime with Some t -> JsInterop.ofNumber t | None -> JsInterop.nullValue ())
        JsInterop.set evObj "timelineTime" (JsInterop.ofNumber 0.0)
        match Events.targetOf animObj with
        | Some target -> Events.dispatch event target |> ignore
        | None -> ()

    let finite (n: float) = not (System.Double.IsNaN n || System.Double.IsInfinity n)

    let toKebab (name: string) =
        if name.StartsWith("--", System.StringComparison.Ordinal) then name
        else
            let sb = System.Text.StringBuilder(name.Length + 4)
            for i in 0 .. name.Length - 1 do
                let c = name.[i]
                if c >= 'A' && c <= 'Z' then
                    sb.Append('-') |> ignore
                    sb.Append(char (int c + 32)) |> ignore
                else
                    sb.Append(c) |> ignore
            sb.ToString()

    let isArrayVal (v: JsValue) =
        JsInterop.toBoolean (Binding.callMethod (JsInterop.get realm.Global "Array") "isArray" [ v ])

    let extractFinalStyles (keyframes: JsValue) : (string * string) list =
        let isMetaKey (k: string) = k = "offset" || k = "easing" || k = "composite"
        if isArrayVal keyframes then
            let len = JsInterop.arrayLength keyframes
            if len <= 0 then []
            else
                let last = JsInterop.getIndex keyframes (len - 1)
                if JsInterop.valueKind last < 6 then []
                else
                    let keys = Binding.callMethod realm.ObjectCtor "keys" [ last ]
                    let kLen = JsInterop.arrayLength keys
                    [ for i in 0 .. kLen - 1 do
                        let k = JsInterop.toString (JsInterop.getIndex keys i)
                        if not (isMetaKey k) then
                            let v = JsInterop.get last k
                            if not (JsInterop.isNullOrUndefined v) then
                                yield toKebab k, JsInterop.toString v ]
        elif JsInterop.valueKind keyframes >= 6 then
            let keys = Binding.callMethod realm.ObjectCtor "keys" [ keyframes ]
            let kLen = JsInterop.arrayLength keys
            [ for i in 0 .. kLen - 1 do
                let k = JsInterop.toString (JsInterop.getIndex keys i)
                if not (isMetaKey k) then
                    let v = JsInterop.get keyframes k
                    let finalVal =
                        if isArrayVal v then
                            let vLen = JsInterop.arrayLength v
                            if vLen > 0 then JsInterop.getIndex v (vLen - 1) else JsInterop.undefined ()
                        else v
                    if not (JsInterop.isNullOrUndefined finalVal) then
                        yield toKebab k, JsInterop.toString finalVal ]
        else []

    let applyFinalStyles (s: AnimState) =
        if not s.FinalStyles.IsEmpty then
            let styleObj = JsInterop.get (Binding.ofNode s.Target) "style"
            if JsInterop.valueKind styleObj >= 6 then
                for prop, value in s.FinalStyles do
                    Binding.callMethod styleObj "setProperty" [ JsInterop.ofString prop; JsInterop.ofString value ] |> ignore

    let finishAnimation (animObj: JsValue) (s: AnimState) =
        if s.PlayState <> "finished" then
            clearAnimTimer s
            s.PlayState <- "finished"
            s.CurrentTime <-
                Some (if finite s.Iterations && finite s.Duration then s.Duration * max 1.0 s.Iterations else s.Duration)
            if s.Fill = "forwards" || s.Fill = "both" then
                applyFinalStyles s
            else
                removeActive s.Target.id animObj
            match s.FinishedPromise with
            | Some (_, resolve, _) -> Binding.callWith resolve (JsInterop.undefined ()) [ animObj ] |> ignore
            | None -> ()
            dispatchAnimEvent animObj "finish" s.CurrentTime

    let cancelAnimation (animObj: JsValue) (s: AnimState) =
        if s.PlayState <> "idle" then
            clearAnimTimer s
            s.PlayState <- "idle"
            s.CurrentTime <- None
            s.StartTime <- None
            removeActive s.Target.id animObj
            match s.FinishedPromise with
            | Some (_, _, reject) -> Binding.callWith reject (JsInterop.undefined ()) [ abortError () ] |> ignore
            | None -> ()
            dispatchAnimEvent animObj "cancel" None

    let scheduleFinish (animObj: JsValue) (s: AnimState) =
        clearAnimTimer s
        if finite s.Iterations && finite s.Duration && finite s.Delay && finite s.PlaybackRate && s.PlaybackRate > 0.0 then
            let totalMs = max 0.0 (s.Delay + s.Duration * max 0.0 s.Iterations) / s.PlaybackRate
            let onDone = JsInterop.export0 "animationFinishTimer" 0 (fun _ _ ->
                if s.PlayState = "running" then finishAnimation animObj s
                JsInterop.undefined ())
            let tid = Binding.callWith setTimeoutFn realm.Global [ onDone; JsInterop.ofNumber totalMs ]
            s.TimerId <- Some tid
            s.ScheduledTotalMs <- totalMs
            s.FinishDeadlinePerfMs <- Some (perfNowMs () + totalMs)

    Binding.attribute realm animProto "id"
        (fun this -> JsInterop.ofString (animState this).Id)
        (Some (fun this v -> (animState this).Id <- Binding.toDOMString v))
    Binding.attribute realm animProto "playState"
        (fun this -> JsInterop.ofString (animState this).PlayState) None
    Binding.attribute realm animProto "pending"
        (fun this -> ignore (animState this); JsInterop.ofBoolean false) None
    Binding.attribute realm animProto "playbackRate"
        (fun this -> JsInterop.ofNumber (animState this).PlaybackRate)
        (Some (fun this v -> (animState this).PlaybackRate <- JsInterop.toNumber v))
    Binding.attribute realm animProto "currentTime"
        (fun this -> match (animState this).CurrentTime with Some t -> JsInterop.ofNumber t | None -> JsInterop.nullValue ())
        (Some (fun this v ->
            let s = animState this
            s.CurrentTime <- if JsInterop.isNullOrUndefined v then None else Some (JsInterop.toNumber v)))
    Binding.attribute realm animProto "startTime"
        (fun this -> match (animState this).StartTime with Some t -> JsInterop.ofNumber t | None -> JsInterop.nullValue ())
        (Some (fun this v ->
            let s = animState this
            s.StartTime <- if JsInterop.isNullOrUndefined v then None else Some (JsInterop.toNumber v)))
    for eventAttr, eventName in [ "onfinish", "finish"; "oncancel", "cancel"; "onremove", "remove" ] do
        Binding.attribute realm animProto eventAttr
            (fun this -> ignore (animState this); Events.getHandler this eventName)
            (Some (fun this v -> ignore (animState this); Events.setHandler this eventName v))
    Binding.attribute realm animProto "effect" (fun this ->
        let s = animState this
        let eff = JsInterop.newObject ()
        JsInterop.set eff "target" (Binding.ofNode s.Target)
        let mkTiming () =
            let timing = JsInterop.newObject ()
            JsInterop.set timing "duration" (JsInterop.ofNumber s.Duration)
            JsInterop.set timing "delay" (JsInterop.ofNumber s.Delay)
            JsInterop.set timing "iterations" (JsInterop.ofNumber s.Iterations)
            JsInterop.set timing "fill" (JsInterop.ofString s.Fill)
            timing
        JsInterop.set eff "getTiming" (JsInterop.export0 "getTiming" 0 (fun _ _ -> mkTiming ()))
        JsInterop.set eff "getComputedTiming" (JsInterop.export0 "getComputedTiming" 0 (fun _ _ -> mkTiming ()))
        eff) None
    Binding.attribute realm animProto "ready" (fun this ->
        ignore (animState this)
        Binding.callMethod (JsInterop.get realm.Global "Promise") "resolve" [ this ]) None
    Binding.attribute realm animProto "finished" (fun this ->
        let s = animState this
        match s.FinishedPromise with
        | Some (p, _, _) -> p
        | None ->
            let p, resolve, reject as cap = createCapability ()
            s.FinishedPromise <- Some cap
            if s.PlayState = "finished" then
                Binding.callWith resolve (JsInterop.undefined ()) [ this ] |> ignore
            elif s.PlayState = "idle" then
                Binding.callWith reject (JsInterop.undefined ()) [ abortError () ] |> ignore
            p) None

    Binding.operation0 realm animProto "finish" 0 (fun this _ ->
        finishAnimation this (animState this)
        JsInterop.undefined ())
    Binding.operation0 realm animProto "cancel" 0 (fun this _ ->
        cancelAnimation this (animState this)
        JsInterop.undefined ())
    Binding.operation0 realm animProto "pause" 0 (fun this _ ->
        let s = animState this
        clearAnimTimer s
        s.PlayState <- "paused"
        JsInterop.undefined ())
    Binding.operation0 realm animProto "play" 0 (fun this _ ->
        let s = animState this
        if s.PlayState <> "running" then
            s.PlayState <- "running"
            if s.CurrentTime.IsNone then s.CurrentTime <- Some 0.0
            if s.StartTime.IsNone then s.StartTime <- Some 0.0
            addActive s.Target.id this
            scheduleFinish this s
        JsInterop.undefined ())
    Binding.operation0 realm animProto "reverse" 0 (fun this _ ->
        let s = animState this
        s.PlaybackRate <- -s.PlaybackRate
        JsInterop.undefined ())
    Binding.operation1 realm animProto "updatePlaybackRate" 1 (fun this _ rate ->
        (animState this).PlaybackRate <- JsInterop.toNumber rate
        JsInterop.undefined ())
    Binding.operation0 realm animProto "commitStyles" 0 (fun this _ ->
        applyFinalStyles (animState this)
        JsInterop.undefined ())
    Binding.operation0 realm animProto "persist" 0 (fun this _ -> ignore (animState this); JsInterop.undefined ())

    let elemProto = Binding.prototypeOf realm "Element"
    Binding.operation2 realm elemProto "animate" 1 (fun this _ keyframes options ->
        let target = Binding.receiver "Element" Browser.DomImpl.Element.is this
        let mutable duration = 0.0
        let mutable delay = 0.0
        let mutable iterations = 1.0
        let mutable id = ""
        let mutable fill = "none"
        let kind = JsInterop.valueKind options
        if kind = 4 then
            duration <- max 0.0 (JsInterop.toNumber options)
        elif kind >= 6 then
            let d = JsInterop.get options "duration"
            if JsInterop.valueKind d = 4 then
                let n = JsInterop.toNumber d
                if not (System.Double.IsNaN n) then duration <- max 0.0 n
            let dl = JsInterop.get options "delay"
            if JsInterop.valueKind dl = 4 then
                let n = JsInterop.toNumber dl
                if not (System.Double.IsNaN n) then delay <- n
            let it = JsInterop.get options "iterations"
            if JsInterop.valueKind it = 4 then
                let n = JsInterop.toNumber it
                if not (System.Double.IsNaN n) then iterations <- max 0.0 n
            let rawId = JsInterop.get options "id"
            if not (Binding.isUndefined rawId) then id <- Binding.toDOMString rawId
            let rawFill = JsInterop.get options "fill"
            if not (JsInterop.isNullOrUndefined rawFill) then fill <- Binding.toDOMString rawFill
        let finalStyles = extractFinalStyles keyframes
        let state = {
            Target = target; Id = id; PlayState = "running"
            Duration = duration; Delay = delay; Iterations = iterations
            Fill = fill; FinalStyles = finalStyles
            CurrentTime = Some 0.0; StartTime = Some 0.0; PlaybackRate = 1.0
            TimerId = None; FinishedPromise = None
            FinishDeadlinePerfMs = None; ScheduledTotalMs = 0.0
        }
        let animObj = JsInterop.ofShared state
        Binding.setPrototype realm animObj animProto
        addActive target.id animObj
        if duration = 0.0 && delay <= 0.0 && (fill = "forwards" || fill = "both") then
            applyFinalStyles state
        scheduleFinish animObj state
        animObj)

    Binding.operation0 realm elemProto "getAnimations" 0 (fun this _ ->
        let target = Binding.receiver "Element" Browser.DomImpl.Element.is this
        match activeByNode.TryGetValue target.id with
        | true, list ->
            let arr = JsInterop.newArray list.Count
            for i in 0 .. list.Count - 1 do JsInterop.setIndex arr i list.[i]
            arr
        | false, _ -> JsInterop.newArray 0)

    Binding.operation0 realm (Binding.prototypeOf realm "Document") "getAnimations" 0 (fun this _ ->
        ignore (Binding.receiver "Document" Browser.DomImpl.Document.is this)
        let all = ResizeArray<JsValue>()
        for KeyValue(_, list) in activeByNode do
            for a in list do all.Add a
        let arr = JsInterop.newArray all.Count
        for i in 0 .. all.Count - 1 do JsInterop.setIndex arr i all.[i]
        arr)

    webAnimRemainingHook <- fun () ->
        if activeByNode.Count = 0 then 0.0
        else
            let now = perfNowMs ()
            let mutable maxRem = 0.0
            for KeyValue(_, list) in activeByNode do
                for i in 0 .. list.Count - 1 do
                    match JsInterop.tryShared<AnimState> list.[i] with
                    | Some s when s.PlayState = "running"
                                  && finite s.PlaybackRate && s.PlaybackRate > 0.0
                                  && finite s.Duration && finite s.Iterations && finite s.Delay
                                  && s.ScheduledTotalMs > 0.0 && s.ScheduledTotalMs <= 2000.0 ->
                        match s.FinishDeadlinePerfMs with
                        | Some deadline ->
                            let rem = deadline - now
                            if rem > maxRem then maxRem <- rem
                        | None -> ()
                    | _ -> ()
            maxRem

/// Missing WebIDL reflected prototype descriptors, `Navigator`, `dataset` on HTML/SVG,
/// and `XMLHttpRequest.prototype` accessors expected by DOM wrappers such as airgap.js.
let private installAirgapAndReflectedDescriptors (realm: Binding.Realm) =
    let getOwnPropDesc (target: JsValue) (prop: string) =
        Binding.callMethod realm.ObjectCtor "getOwnPropertyDescriptor" [ target; JsInterop.ofString prop ]
    let hasOwnProp (target: JsValue) (prop: string) =
        JsInterop.valueKind (getOwnPropDesc target prop) >= 6
    let tryProto (name: string) =
        let ctor = JsInterop.get realm.Global name
        if JsInterop.isCallable ctor then
            let proto = JsInterop.get ctor "prototype"
            if JsInterop.valueKind proto >= 6 then Some proto else None
        else None

    let reflectString (protoName: string) (propName: string) (attrName: string) =
        match tryProto protoName with
        | Some proto when not (hasOwnProp proto propName) ->
            Binding.attribute realm proto propName
                (fun this ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    JsInterop.ofString (Browser.DomImpl.Element.getAttribute node attrName |> Option.defaultValue ""))
                (Some (fun this v ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    Browser.DomImpl.Element.setAttribute (world ()).Ctx node attrName v))
        | _ -> ()

    let reflectUrl (protoName: string) (propName: string) (attrName: string) (fallbackDocUrl: bool) =
        match tryProto protoName with
        | Some proto when not (hasOwnProp proto propName) ->
            Binding.attribute realm proto propName
                (fun this ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    let ctx = (world ()).Ctx
                    match Browser.DomImpl.Element.getAttribute node attrName with
                    | Some v when v <> "" -> JsInterop.ofString (ctx.ResolveUrl v)
                    | Some _ -> JsInterop.ofString (ctx.ResolveUrl "")
                    | None -> JsInterop.ofString (if fallbackDocUrl then ctx.ResolveUrl "" else ""))
                (Some (fun this v ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    Browser.DomImpl.Element.setAttribute (world ()).Ctx node attrName v))
        | _ -> ()

    let reflectBool (protoName: string) (propName: string) (attrName: string) =
        match tryProto protoName with
        | Some proto when not (hasOwnProp proto propName) ->
            Binding.attribute realm proto propName
                (fun this ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    JsInterop.ofBoolean (Browser.DomImpl.Element.hasAttribute node attrName))
                (Some (fun this v ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    let ctx = (world ()).Ctx
                    if JsInterop.toBoolean v then Browser.DomImpl.Element.setAttribute ctx node attrName (JsInterop.ofString "")
                    else Browser.DomImpl.Element.removeAttribute ctx node attrName))
        | _ -> ()

    match tryProto "HTMLElement" with
    | Some htmlProto when not (hasOwnProp htmlProto "hidden") ->
        Binding.attribute realm htmlProto "hidden"
            (fun this ->
                let node = Binding.receiver "HTMLElement" isHtmlElement this
                match Browser.DomImpl.Element.getAttribute node "hidden" with
                | Some v when v.Equals("until-found", System.StringComparison.OrdinalIgnoreCase) -> JsInterop.ofString "until-found"
                | Some _ -> JsInterop.ofBoolean true
                | None -> JsInterop.ofBoolean false)
            (Some (fun this v ->
                let node = Binding.receiver "HTMLElement" isHtmlElement this
                let ctx = (world ()).Ctx
                if JsInterop.valueKind v = 5 && (Binding.toDOMString v).Equals("until-found", System.StringComparison.OrdinalIgnoreCase) then
                    Browser.DomImpl.Element.setAttribute ctx node "hidden" (JsInterop.ofString "until-found")
                elif JsInterop.toBoolean v then
                    Browser.DomImpl.Element.setAttribute ctx node "hidden" (JsInterop.ofString "")
                else
                    Browser.DomImpl.Element.removeAttribute ctx node "hidden"))
    | _ -> ()
    reflectString "HTMLElement" "title" "title"
    reflectUrl "HTMLBaseElement" "href" "href" false
    reflectString "HTMLBaseElement" "target" "target"
    reflectString "HTMLMetaElement" "name" "name"
    reflectString "HTMLMetaElement" "httpEquiv" "http-equiv"
    reflectString "HTMLMetaElement" "content" "content"
    reflectString "HTMLMetaElement" "media" "media"
    reflectString "HTMLMetaElement" "scheme" "scheme"
    reflectUrl "HTMLAnchorElement" "href" "href" false
    reflectString "HTMLAnchorElement" "download" "download"
    reflectString "HTMLAnchorElement" "ping" "ping"
    reflectString "HTMLAnchorElement" "target" "target"
    reflectString "HTMLAnchorElement" "rel" "rel"
    reflectUrl "HTMLAreaElement" "href" "href" false
    reflectString "HTMLAreaElement" "download" "download"
    reflectString "HTMLAreaElement" "ping" "ping"
    reflectString "HTMLAreaElement" "target" "target"
    reflectString "HTMLAreaElement" "rel" "rel"
    let installHyperlinkUrlUtils (protoName: string) =
        match tryProto protoName with
        | Some proto ->
            let parseHref (node: DomNode) : WhatwgUrl.UrlRecord option =
                match Browser.DomImpl.Element.getAttribute node "href" with
                | None -> None
                | Some raw ->
                    let baseUrl = WhatwgUrl.parse ((world ()).Ctx.ResolveUrl "") None
                    WhatwgUrl.parse raw baseUrl
            let urlPart (propName: string) (getPart: WhatwgUrl.UrlRecord -> string) (setPart: (WhatwgUrl.UrlRecord -> string -> unit) option) =
                if not (hasOwnProp proto propName) then
                    let setterOpt =
                        setPart |> Option.map (fun setter ->
                            fun this v ->
                                let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                                match parseHref node with
                                | Some url ->
                                    setter url (Binding.toUSVString v)
                                    Browser.DomImpl.Element.setAttribute (world ()).Ctx node "href" (JsInterop.ofString (WhatwgUrl.href url))
                                | None -> ())
                    Binding.attribute realm proto propName
                        (fun this ->
                            let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                            parseHref node |> Option.map getPart |> Option.defaultValue "" |> JsInterop.ofString)
                        setterOpt
            urlPart "origin" WhatwgUrl.origin None
            urlPart "protocol" WhatwgUrl.getProtocol (Some WhatwgUrl.setProtocol)
            urlPart "username" (fun u -> u.Username) (Some WhatwgUrl.setUsername)
            urlPart "password" (fun u -> u.Password) (Some WhatwgUrl.setPassword)
            urlPart "host" WhatwgUrl.getHost (Some WhatwgUrl.setHost)
            urlPart "hostname" WhatwgUrl.getHostname (Some WhatwgUrl.setHostname)
            urlPart "port" WhatwgUrl.getPort (Some WhatwgUrl.setPort)
            urlPart "pathname" WhatwgUrl.getPathname (Some WhatwgUrl.setPathname)
            urlPart "search" WhatwgUrl.getSearch (Some WhatwgUrl.setSearch)
            urlPart "hash" WhatwgUrl.getHash (Some WhatwgUrl.setHash)
            if not (hasOwnProp proto "toString") then
                Binding.operation0 realm proto "toString" 0 (fun this _ ->
                    let node = Binding.receiver protoName Browser.DomImpl.Element.is this
                    match Browser.DomImpl.Element.getAttribute node "href" with
                    | Some v -> JsInterop.ofString ((world ()).Ctx.ResolveUrl v)
                    | None -> JsInterop.ofString "")
        | None -> ()
    installHyperlinkUrlUtils "HTMLAnchorElement"
    installHyperlinkUrlUtils "HTMLAreaElement"
    reflectUrl "HTMLScriptElement" "src" "src" false
    reflectString "HTMLScriptElement" "type" "type"
    reflectString "HTMLScriptElement" "crossOrigin" "crossorigin"
    reflectString "HTMLScriptElement" "integrity" "integrity"
    reflectString "HTMLScriptElement" "referrerPolicy" "referrerpolicy"
    match tryProto "HTMLScriptElement" with
    | Some scriptProto when not (hasOwnProp scriptProto "text") ->
        Binding.attribute realm scriptProto "text"
            (fun this ->
                let node = Binding.receiver "HTMLScriptElement" Browser.DomImpl.Element.is this
                let sb = System.Text.StringBuilder()
                let mutable child = node.firstChild
                while child.IsSome do
                    match child.Value.kind with
                    | TextNode data -> sb.Append(data) |> ignore
                    | _ -> ()
                    child <- child.Value.nextSibling
                JsInterop.ofString (sb.ToString()))
            (Some (fun this v ->
                let node = Binding.receiver "HTMLScriptElement" Browser.DomImpl.Element.is this
                Reactions.scope (fun () ->
                    Browser.DomImpl.Node.set_textContent (world ()).Ctx node (Binding.toNullableString v))))
    | _ -> ()
    match tryProto "Range" with
    | Some rangeProto ->
        let makeDomRect x y w h =
            let r = JsInterop.newObject ()
            JsInterop.set r "x" (JsInterop.ofNumber x)
            JsInterop.set r "y" (JsInterop.ofNumber y)
            JsInterop.set r "width" (JsInterop.ofNumber w)
            JsInterop.set r "height" (JsInterop.ofNumber h)
            JsInterop.set r "top" (JsInterop.ofNumber y)
            JsInterop.set r "left" (JsInterop.ofNumber x)
            JsInterop.set r "right" (JsInterop.ofNumber (x + w))
            JsInterop.set r "bottom" (JsInterop.ofNumber (y + h))
            Binding.operation0 realm r "toJSON" 0 (fun this _ ->
                let out = JsInterop.newObject ()
                for k in [ "x"; "y"; "width"; "height"; "top"; "left"; "right"; "bottom" ] do
                    JsInterop.set out k (JsInterop.get this k)
                out)
            r
        let computeRangeRect (range: RangeState) =
            if range.StartNode.id = range.EndNode.id && range.StartOffset = range.EndOffset then None
            else
                let rec findElem (n: DomNode option) =
                    match n with
                    | None -> None
                    | Some cur ->
                        match cur.kind with
                        | ElementNode _ -> Some cur
                        | _ -> findElem (treeParent cur)
                match findElem (Some range.StartNode) with
                | None -> None
                | Some elem ->
                    let x, y, w, h = (world ()).Ctx.Layout elem
                    match range.StartNode.kind with
                    | TextNode text when range.StartNode.id = range.EndNode.id && text.Length > 0 ->
                        let s = max 0L (min (int64 text.Length) range.StartOffset)
                        let e = max s (min (int64 text.Length) range.EndOffset)
                        let span = e - s
                        if span < int64 text.Length && w > 0.0 then
                            let x' = x + w * (float s / float text.Length)
                            let w' = w * (float span / float text.Length)
                            Some (makeDomRect x' y w' h)
                        else Some (makeDomRect x y w h)
                    | _ -> Some (makeDomRect x y w h)
        if not (hasOwnProp rangeProto "getClientRects") then
            Binding.operation0 realm rangeProto "getClientRects" 0 (fun this _ ->
                let range = Binding.receiverOf "Range" Browser.DomImpl.Range.receiver this
                let arr =
                    match computeRangeRect range with
                    | Some rect ->
                        let a = JsInterop.newArray 1
                        JsInterop.setIndex a 0 rect
                        a
                    | None -> JsInterop.newArray 0
                Binding.operation1 realm arr "item" 1 (fun this argc a0 ->
                    Binding.requireArgumentCount "DOMRectList" "item" 1 argc
                    let i = JsInterop.toInt a0
                    let len = JsInterop.arrayLength this
                    if i >= 0 && i < len then JsInterop.getIndex this i else JsInterop.nullValue ())
                arr)
        if not (hasOwnProp rangeProto "getBoundingClientRect") then
            Binding.operation0 realm rangeProto "getBoundingClientRect" 0 (fun this _ ->
                let range = Binding.receiverOf "Range" Browser.DomImpl.Range.receiver this
                match computeRangeRect range with
                | Some rect -> rect
                | None -> makeDomRect 0.0 0.0 0.0 0.0)
    | None -> ()
    reflectUrl "HTMLIFrameElement" "src" "src" false
    reflectString "HTMLIFrameElement" "srcdoc" "srcdoc"
    reflectString "HTMLIFrameElement" "name" "name"
    reflectString "HTMLIFrameElement" "allow" "allow"
    reflectString "HTMLIFrameElement" "width" "width"
    reflectString "HTMLIFrameElement" "height" "height"
    reflectBool "HTMLIFrameElement" "credentialless" "credentialless"
    match tryProto "HTMLIFrameElement" with
    | Some iframeProto when not (hasOwnProp iframeProto "sandbox") ->
        Binding.attribute realm iframeProto "sandbox"
            (fun this ->
                let node = Binding.receiver "HTMLIFrameElement" (fun n -> isHtmlElement n && localNameOf n = "iframe") this
                Collections.tokenList node "sandbox")
            (Some (fun this value ->
                let node = Binding.receiver "HTMLIFrameElement" (fun n -> isHtmlElement n && localNameOf n = "iframe") this
                Browser.DomImpl.Element.setAttribute (world ()).Ctx node "sandbox" (JsInterop.ofString (Binding.toDOMString value))))
    | _ -> ()
    reflectUrl "HTMLFrameElement" "src" "src" false
    reflectString "HTMLFrameElement" "name" "name"
    reflectUrl "HTMLImageElement" "src" "src" false
    reflectString "HTMLImageElement" "srcset" "srcset"
    reflectString "HTMLImageElement" "alt" "alt"
    reflectString "HTMLImageElement" "sizes" "sizes"
    reflectString "HTMLImageElement" "crossOrigin" "crossorigin"
    reflectString "HTMLImageElement" "referrerPolicy" "referrerpolicy"
    reflectString "HTMLImageElement" "loading" "loading"
    reflectString "HTMLImageElement" "decoding" "decoding"
    reflectUrl "HTMLMediaElement" "src" "src" false
    match tryProto "HTMLMediaElement" with
    | Some mediaProto when not (hasOwnProp mediaProto "currentSrc") ->
        Binding.attribute realm mediaProto "currentSrc"
            (fun this ->
                let node = Binding.receiver "HTMLMediaElement" Browser.DomImpl.Element.is this
                let stored = JsInterop.get this "__browserMediaCurrentSrc"
                if JsInterop.valueKind stored = 5 then stored
                else
                    match Browser.DomImpl.Element.getAttribute node "src" with
                    | Some v when v <> "" -> JsInterop.ofString ((world ()).Ctx.ResolveUrl v)
                    | _ -> JsInterop.ofString "")
            None
    | _ -> ()
    reflectUrl "HTMLVideoElement" "poster" "poster" false
    reflectUrl "HTMLSourceElement" "src" "src" false
    reflectString "HTMLSourceElement" "srcset" "srcset"
    reflectString "HTMLSourceElement" "type" "type"
    reflectString "HTMLSourceElement" "media" "media"
    reflectString "HTMLSourceElement" "sizes" "sizes"
    reflectUrl "HTMLTrackElement" "src" "src" false
    reflectString "HTMLTrackElement" "kind" "kind"
    reflectString "HTMLTrackElement" "srclang" "srclang"
    reflectString "HTMLTrackElement" "label" "label"
    reflectUrl "HTMLObjectElement" "data" "data" false
    reflectString "HTMLObjectElement" "type" "type"
    reflectString "HTMLObjectElement" "name" "name"
    reflectUrl "HTMLEmbedElement" "src" "src" false
    reflectString "HTMLEmbedElement" "type" "type"
    reflectUrl "HTMLLinkElement" "href" "href" false
    reflectString "HTMLLinkElement" "rel" "rel"
    reflectString "HTMLLinkElement" "as" "as"
    reflectString "HTMLLinkElement" "type" "type"
    reflectString "HTMLLinkElement" "media" "media"
    reflectString "HTMLLinkElement" "crossOrigin" "crossorigin"
    reflectString "HTMLLinkElement" "integrity" "integrity"
    reflectString "HTMLLinkElement" "referrerPolicy" "referrerpolicy"
    for protoName, tagName in [ "HTMLLinkElement", "link"; "HTMLAnchorElement", "a"; "HTMLAreaElement", "area"; "HTMLFormElement", "form" ] do
        match tryProto protoName with
        | Some proto when not (hasOwnProp proto "relList") ->
            Binding.attribute realm proto "relList"
                (fun this ->
                    let node = Binding.receiver protoName (fun n -> isHtmlElement n && localNameOf n = tagName) this
                    Collections.tokenList node "rel")
                (Some (fun this value ->
                    let node = Binding.receiver protoName (fun n -> isHtmlElement n && localNameOf n = tagName) this
                    Browser.DomImpl.Element.setAttribute (world ()).Ctx node "rel" (JsInterop.ofString (Binding.toDOMString value))))
        | _ -> ()
    reflectUrl "HTMLInputElement" "formAction" "formaction" true
    reflectUrl "HTMLButtonElement" "formAction" "formaction" true

    match tryProto "Document" with
    | Some docProto when not (hasOwnProp docProto "xmlVersion") ->
        Binding.attribute realm docProto "xmlVersion"
            (fun this -> ignore (Binding.receiver "Document" Browser.DomImpl.Document.is this); JsInterop.nullValue ())
            (Some (fun this _ -> ignore (Binding.receiver "Document" Browser.DomImpl.Document.is this)))
    | _ -> ()

    match tryProto "Element" with
    | Some elemProto ->
        let datasetDesc = getOwnPropDesc elemProto "dataset"
        if JsInterop.valueKind datasetDesc >= 6 then
            for targetName in [ "HTMLElement"; "SVGElement" ] do
                match tryProto targetName with
                | Some proto when not (hasOwnProp proto "dataset") ->
                    Binding.callWith realm.DefineProperty realm.ObjectCtor [ proto; JsInterop.ofString "dataset"; datasetDesc ] |> ignore
                | _ -> ()
    | None -> ()

    let navProto = Binding.defineInterface realm "Navigator" None 0 None
    let nav = JsInterop.get realm.Global "navigator"
    if JsInterop.valueKind nav >= 6 then
        let langs = JsInterop.get nav "languages"
        Binding.setPrototype realm nav navProto
        if not (hasOwnProp navProto "languages") then
            Binding.attribute realm navProto "languages"
                (fun this ->
                    if JsInterop.valueKind this < 6 then Binding.typeError<JsValue> "Illegal invocation"
                    else
                        let d = getOwnPropDesc this "languages"
                        if JsInterop.valueKind d >= 6 then JsInterop.get d "value" else langs)
                None
        JsInterop.delete nav "languages" |> ignore
        let iterKey = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
        let arrayValues = JsInterop.get (JsInterop.get (JsInterop.get realm.Global "Array") "prototype") "values"
        let makeNavArray (ifaceName: string) (withRefresh: bool) =
            let proto = Binding.defineInterface realm ifaceName None 0 None
            Binding.attribute realm proto "length" (fun _ -> JsInterop.ofInt 0) None
            Binding.operation1 realm proto "item" 1 (fun _ _ _ -> JsInterop.nullValue ())
            Binding.operation1 realm proto "namedItem" 1 (fun _ _ _ -> JsInterop.nullValue ())
            if withRefresh then
                Binding.operation0 realm proto "refresh" 0 (fun _ _ -> JsInterop.undefined ())
            Binding.defineValueKey realm proto iterKey
                (JsInterop.export0 "values" 0 (fun _ _ -> Binding.callWith arrayValues (JsInterop.newArray 0) []))
                true false true
            let instance = JsInterop.newObject ()
            Binding.setPrototype realm instance proto
            instance
        let pluginsObj = makeNavArray "PluginArray" true
        let mimeTypesObj = makeNavArray "MimeTypeArray" false
        for prop, cached in [ "plugins", pluginsObj; "mimeTypes", mimeTypesObj ] do
            if not (hasOwnProp navProto prop) then
                Binding.attribute realm navProto prop
                    (fun this ->
                        if JsInterop.valueKind this < 6 then Binding.typeError<JsValue> "Illegal invocation"
                        else cached)
                    None

    match tryProto "XMLHttpRequest" with
    | Some xhrProto ->
        let defaults : (string * JsValue) list =
            [ "readyState", JsInterop.ofInt 0
              "status", JsInterop.ofInt 0
              "statusText", JsInterop.ofString ""
              "response", JsInterop.ofString ""
              "responseText", JsInterop.ofString ""
              "responseType", JsInterop.ofString ""
              "responseURL", JsInterop.ofString ""
              "withCredentials", JsInterop.ofBoolean false ]
        for prop, defVal in defaults do
            if not (hasOwnProp xhrProto prop) then
                Binding.attribute realm xhrProto prop
                    (fun this ->
                        if JsInterop.valueKind this < 6 then Binding.typeError<JsValue> "Illegal invocation"
                        else
                            let d = getOwnPropDesc this prop
                            if JsInterop.valueKind d >= 6 then JsInterop.get d "value" else defVal)
                    (Some (fun this value ->
                        if JsInterop.valueKind this < 6 then Binding.typeError<unit> "Illegal invocation"
                        Binding.defineValue realm this prop value true true true))
    | None -> ()

/// The Audio legacy factory function (HTML §4.8.10.1): new Audio(src) creates a detached
/// <audio> element backed by a real F# DomNode rather than a QuoteLang wrapper object.
let private installAudioConstructor (realm: Binding.Realm) =
    let audioPrototype = Binding.prototypeOf realm "HTMLAudioElement"
    let audio =
        JsInterop.exportConstructor "Audio" 0 (fun this args ->
            if JsInterop.valueKind this < 6 || JsInterop.strictEquals this realm.Global then
                Binding.typeError<JsValue> "Failed to construct 'Audio': Please use the 'new' operator, this DOM object constructor cannot be called as a function."
            else
                let w = world ()
                Reactions.scope (fun () ->
                    let element = Reactions.createElement w.Ctx w.Ctx.Document "audio" (Some htmlNamespace) None true
                    Attributes.set w.Ctx element "preload" "auto" None
                    let src = Binding.arg args 0
                    if not (Binding.isUndefined src) then
                        Attributes.set w.Ctx element "src" (Binding.toDOMString src) None
                    Binding.constructed realm this (Binding.ofNode element)))
    Binding.defineValue realm audio "prototype" audioPrototype false false false
    Binding.defineValue realm realm.Global "Audio" audio true false true

[<SharedJsObject>]
type private CustomStateSetState = { Backing: JsValue }

[<SharedJsObject>]
type private ElementInternalsState = {
    Element: DomNode
    States: JsValue
    mutable Aria: Map<string, string>
}

/// ElementInternals + CustomStateSet + HTMLElement.prototype.attachInternals (HTML §4.13.5).
let private installElementInternals (realm: Binding.Realm) =
    let customStateSetProto = Binding.defineInterface realm "CustomStateSet" None 0 None
    let stateSetOf value = Binding.receiverOf "CustomStateSet" JsInterop.tryShared<CustomStateSetState> value
    Binding.operation1 realm customStateSetProto "add" 1 (fun this argc value ->
        Binding.requireArgumentCount "CustomStateSet" "add" 1 argc
        let s = stateSetOf this
        Binding.callMethod s.Backing "add" [ JsInterop.ofString (Binding.toDOMString value) ] |> ignore
        this)
    Binding.operation1 realm customStateSetProto "delete" 1 (fun this argc value ->
        Binding.requireArgumentCount "CustomStateSet" "delete" 1 argc
        let s = stateSetOf this
        Binding.callMethod s.Backing "delete" [ JsInterop.ofString (Binding.toDOMString value) ])
    Binding.operation1 realm customStateSetProto "has" 1 (fun this argc value ->
        Binding.requireArgumentCount "CustomStateSet" "has" 1 argc
        let s = stateSetOf this
        Binding.callMethod s.Backing "has" [ JsInterop.ofString (Binding.toDOMString value) ])
    Binding.operation0 realm customStateSetProto "clear" 0 (fun this _ ->
        let s = stateSetOf this
        Binding.callMethod s.Backing "clear" [] |> ignore
        JsInterop.undefined ())
    Binding.attribute realm customStateSetProto "size" (fun this -> JsInterop.get (stateSetOf this).Backing "size") None
    Binding.operation2 realm customStateSetProto "forEach" 1 (fun this argc callback thisArg ->
        Binding.requireArgumentCount "CustomStateSet" "forEach" 1 argc
        if not (JsInterop.isCallable callback) then
            Binding.typeError<unit> "Failed to execute 'forEach' on 'CustomStateSet': parameter 1 is not of type 'Function'."
        let s = stateSetOf this
        let wrapper = JsInterop.export3 "forEach" 3 (fun _ _ v k _ -> Binding.callWith callback thisArg [ v; k; this ])
        Binding.callMethod s.Backing "forEach" [ wrapper ] |> ignore
        JsInterop.undefined ())
    let iterKey = JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator"
    let valuesFn = JsInterop.export0 "values" 0 (fun this _ -> Binding.callMethod (stateSetOf this).Backing "values" [])
    Binding.defineValue realm customStateSetProto "values" valuesFn true true true
    Binding.defineValue realm customStateSetProto "keys" valuesFn true true true
    Binding.defineValue realm customStateSetProto "entries"
        (JsInterop.export0 "entries" 0 (fun this _ -> Binding.callMethod (stateSetOf this).Backing "entries" []))
        true true true
    Binding.defineValueKey realm customStateSetProto iterKey valuesFn true false true

    let proto = Binding.defineInterface realm "ElementInternals" None 0 None
    let internalsOf value = Binding.receiverOf "ElementInternals" JsInterop.tryShared<ElementInternalsState> value
    let rec closestForm (node: DomNode option) =
        match node with
        | None -> None
        | Some n when isHtmlElement n && localNameOf n = "form" -> Some n
        | Some n -> closestForm (treeParent n)
    Binding.attribute realm proto "shadowRoot" (fun this -> Binding.ofNodeOption (internalsOf this).Element.shadowRoot) None
    Binding.attribute realm proto "states" (fun this -> (internalsOf this).States) None
    Binding.attribute realm proto "form" (fun this -> Binding.ofNodeOption (closestForm (treeParent (internalsOf this).Element))) None
    Binding.attribute realm proto "validity" (fun this -> Forms.validityObject (internalsOf this).Element) None
    Binding.attribute realm proto "validationMessage" (fun this -> ignore (internalsOf this); JsInterop.ofString "") None
    Binding.attribute realm proto "willValidate" (fun this -> ignore (internalsOf this); JsInterop.ofBoolean false) None
    Binding.operation0 realm proto "checkValidity" 0 (fun this _ -> ignore (internalsOf this); JsInterop.ofBoolean true)
    Binding.operation0 realm proto "reportValidity" 0 (fun this _ -> ignore (internalsOf this); JsInterop.ofBoolean true)
    Binding.operation2 realm proto "setFormValue" 1 (fun this _ _ _ -> ignore (internalsOf this); JsInterop.undefined ())
    Binding.operation3 realm proto "setValidity" 0 (fun this _ _ _ _ -> ignore (internalsOf this); JsInterop.undefined ())
    let ariaProps =
        [ "role"; "ariaAtomic"; "ariaAutoComplete"; "ariaBusy"; "ariaChecked"
          "ariaColCount"; "ariaColIndex"; "ariaColSpan"; "ariaCurrent"; "ariaDescription"
          "ariaDisabled"; "ariaExpanded"; "ariaHasPopup"; "ariaHidden"; "ariaInvalid"
          "ariaKeyShortcuts"; "ariaLabel"; "ariaLevel"; "ariaLive"; "ariaModal"
          "ariaMultiLine"; "ariaMultiSelectable"; "ariaOrientation"; "ariaPlaceholder"
          "ariaPosInSet"; "ariaPressed"; "ariaReadOnly"; "ariaRequired"
          "ariaRoleDescription"; "ariaRowCount"; "ariaRowIndex"; "ariaRowSpan"
          "ariaSelected"; "ariaSetSize"; "ariaSort"; "ariaValueMax"
          "ariaValueMin"; "ariaValueNow"; "ariaValueText" ]
    for prop in ariaProps do
        Binding.attribute realm proto prop
            (fun this ->
                match Map.tryFind prop (internalsOf this).Aria with
                | Some v -> JsInterop.ofString v
                | None -> JsInterop.nullValue ())
            (Some (fun this value ->
                let state = internalsOf this
                match Binding.toNullableString value with
                | Some v -> state.Aria <- Map.add prop v state.Aria
                | None -> state.Aria <- Map.remove prop state.Aria))

    let internalsByNode = System.Collections.Generic.Dictionary<int, JsValue>()
    let setCtor = JsInterop.get realm.Global "Set"
    Binding.operation0 realm (Binding.prototypeOf realm "HTMLElement") "attachInternals" 0 (fun this _ ->
        let node = Binding.receiver "HTMLElement" isHtmlElement this
        if internalsByNode.ContainsKey node.id then
            Binding.throwDomException<JsValue> "NotSupportedError"
                "ElementInternals for the specified element was already attached."
        else
            let backing = Binding.construct realm setCtor []
            let states = JsInterop.ofShared { Backing = backing }
            Binding.setPrototype realm states customStateSetProto
            let internals = JsInterop.ofShared { Element = node; States = states; Aria = Map.empty }
            Binding.setPrototype realm internals proto
            internalsByNode.[node.id] <- internals
            internals)

/// Popover API on HTMLElement.prototype (HTML §6.12).
let private installPopover (realm: Binding.Realm) =
    let htmlProto = Binding.prototypeOf realm "HTMLElement"
    let htmlReceiver this = Binding.receiver "HTMLElement" isHtmlElement this
    let isPopoverOpen (node: DomNode) = (getAttribute node " popover-open").IsSome
    let setPopoverOpen (node: DomNode) (targetOpen: bool) =
        if (getAttribute node "popover").IsNone then
            Binding.throwDomException<unit> "NotSupportedError"
                "Not supported on elements that do not have a valid value for the 'popover' attribute."
        let wasOpen = isPopoverOpen node
        if wasOpen <> targetOpen then
            suppressed (fun () ->
                if targetOpen then MutableDom.setAttribute node " popover-open" "1"
                else MutableDom.removeAttribute node " popover-open")
            let init = JsInterop.newObject ()
            JsInterop.set init "bubbles" (JsInterop.ofBoolean false)
            JsInterop.set init "cancelable" (JsInterop.ofBoolean false)
            let ev = Events.construct "Event" "toggle" init
            ev.Trusted <- true
            let evJs = JsInterop.ofShared ev
            JsInterop.set evJs "oldState" (JsInterop.ofString (if targetOpen then "closed" else "open"))
            JsInterop.set evJs "newState" (JsInterop.ofString (if targetOpen then "open" else "closed"))
            Events.dispatch ev (NodeTarget node) |> ignore
        targetOpen
    Binding.attribute realm htmlProto "popover"
        (fun this ->
            let node = htmlReceiver this
            match getAttribute node "popover" with
            | None -> JsInterop.nullValue ()
            | Some v ->
                if v = "" || v.Equals("auto", System.StringComparison.OrdinalIgnoreCase) then JsInterop.ofString "auto"
                else JsInterop.ofString "manual")
        (Some (fun this value ->
            let node = htmlReceiver this
            Reactions.scope (fun () ->
                match Binding.toNullableString value with
                | Some v -> Attributes.set (world ()).Ctx node "popover" v None
                | None -> Attributes.remove (world ()).Ctx node "popover")))
    Binding.operation0 realm htmlProto "showPopover" 0 (fun this _ ->
        setPopoverOpen (htmlReceiver this) true |> ignore
        JsInterop.undefined ())
    Binding.operation0 realm htmlProto "hidePopover" 0 (fun this _ ->
        setPopoverOpen (htmlReceiver this) false |> ignore
        JsInterop.undefined ())
    Binding.operation1 realm htmlProto "togglePopover" 0 (fun this _ force ->
        let node = htmlReceiver this
        let targetOpen =
            if Binding.isUndefined force then not (isPopoverOpen node)
            else JsInterop.toBoolean force
        JsInterop.ofBoolean (setPopoverOpen node targetOpen))

/// Top-level window.name accessor (HTML §7.2.2), distinct from iframe proxy name in Window.fs.
let private installWindowName (realm: Binding.Realm) =
    let mutable windowName = ""
    Binding.attribute realm realm.Global "name"
        (fun this ->
            ignore (Binding.receiverOf "Window" Browser.DomImpl.Window.receiver this)
            JsInterop.ofString windowName)
        (Some (fun this value ->
            ignore (Binding.receiverOf "Window" Browser.DomImpl.Window.receiver this)
            windowName <- Binding.toDOMString value))

/// StorageEvent interface (HTML §12.2.4) inheriting from Event.
let private installStorageEvent (realm: Binding.Realm) =
    let optStr (v: JsValue) =
        if JsInterop.isNullOrUndefined v then JsInterop.nullValue ()
        else JsInterop.ofString (Binding.toDOMString v)
    let optBool (v: JsValue) =
        if Binding.isUndefined v then JsInterop.ofBoolean false
        else JsInterop.ofBoolean (JsInterop.toBoolean v)
    let optUrl (v: JsValue) =
        if Binding.isUndefined v then JsInterop.ofString ""
        else JsInterop.ofString (Binding.toUSVString v)
    let optArea (v: JsValue) =
        if JsInterop.isNullOrUndefined v then JsInterop.nullValue ()
        elif JsInterop.valueKind v >= 6 then v
        else Binding.typeError<JsValue> "Failed to construct 'StorageEvent': member storageArea is not of type Storage."
    let target = Binding.defineInterface realm "StorageEvent" (Some "Event") 1 (Some (fun this args ->
        Binding.requireArguments "StorageEvent" "constructor" 1 args
        let init = Binding.dictionary "StorageEvent" (Binding.arg args 1)
        let fields = JsInterop.newObject ()
        JsInterop.set fields "bubbles" (optBool (Binding.dictionaryValue init "bubbles"))
        JsInterop.set fields "cancelable" (optBool (Binding.dictionaryValue init "cancelable"))
        JsInterop.set fields "composed" (optBool (Binding.dictionaryValue init "composed"))
        JsInterop.set fields "key" (optStr (Binding.dictionaryValue init "key"))
        JsInterop.set fields "oldValue" (optStr (Binding.dictionaryValue init "oldValue"))
        JsInterop.set fields "newValue" (optStr (Binding.dictionaryValue init "newValue"))
        JsInterop.set fields "url" (optUrl (Binding.dictionaryValue init "url"))
        JsInterop.set fields "storageArea" (optArea (Binding.dictionaryValue init "storageArea"))
        Binding.constructed realm this (JsInterop.ofShared (Events.create [ "StorageEvent"; "Event" ] (Binding.toDOMString (Binding.arg args 0)) fields))))
    for prop in [ "key"; "oldValue"; "newValue"; "url"; "storageArea" ] do
        Binding.attribute realm target prop (fun this -> Events.field "StorageEvent" this prop) None
    Binding.operation realm target "initStorageEvent" 1 (fun this args ->
        match Events.eventOf "StorageEvent" this with
        | None -> Binding.typeError<JsValue> "Illegal invocation"
        | Some event ->
            Binding.requireArguments "StorageEvent" "initStorageEvent" 1 args
            if not event.Dispatching then
                let eventType = Binding.toDOMString (Binding.arg args 0)
                let bubbles = JsInterop.toBoolean (Binding.arg args 1)
                let cancelable = JsInterop.toBoolean (Binding.arg args 2)
                Events.initialize event eventType bubbles cancelable
                JsInterop.set event.Fields "key" (optStr (Binding.arg args 3))
                JsInterop.set event.Fields "oldValue" (optStr (Binding.arg args 4))
                JsInterop.set event.Fields "newValue" (optStr (Binding.arg args 5))
                JsInterop.set event.Fields "url" (optUrl (Binding.arg args 6))
                JsInterop.set event.Fields "storageArea" (optArea (Binding.arg args 7))
            JsInterop.undefined ())

/// SecurityPolicyViolationEvent interface (CSP3 §4.2) inheriting from Event.
let private installSecurityPolicyViolationEvent (realm: Binding.Realm) =
    let optBool (v: JsValue) =
        if Binding.isUndefined v then JsInterop.ofBoolean false
        else JsInterop.ofBoolean (JsInterop.toBoolean v)
    let optStr (defaultVal: string) (v: JsValue) =
        if Binding.isUndefined v then JsInterop.ofString defaultVal
        else JsInterop.ofString (Binding.toUSVString v)
    let optInt (v: JsValue) =
        if Binding.isUndefined v then JsInterop.ofInt 0
        else JsInterop.ofInt (int (Binding.toUnsignedLong v))
    let target = Binding.defineInterface realm "SecurityPolicyViolationEvent" (Some "Event") 1 (Some (fun this args ->
        Binding.requireArguments "SecurityPolicyViolationEvent" "constructor" 1 args
        let init = Binding.dictionary "SecurityPolicyViolationEvent" (Binding.arg args 1)
        let fields = JsInterop.newObject ()
        JsInterop.set fields "bubbles" (optBool (Binding.dictionaryValue init "bubbles"))
        JsInterop.set fields "cancelable" (optBool (Binding.dictionaryValue init "cancelable"))
        JsInterop.set fields "composed" (optBool (Binding.dictionaryValue init "composed"))
        for prop in [ "documentURI"; "referrer"; "blockedURI"; "effectiveDirective"; "violatedDirective"; "originalPolicy"; "sourceFile"; "sample" ] do
            JsInterop.set fields prop (optStr "" (Binding.dictionaryValue init prop))
        JsInterop.set fields "disposition" (optStr "enforce" (Binding.dictionaryValue init "disposition"))
        for prop in [ "statusCode"; "lineNumber"; "columnNumber" ] do
            JsInterop.set fields prop (optInt (Binding.dictionaryValue init prop))
        Binding.constructed realm this (JsInterop.ofShared (Events.create [ "SecurityPolicyViolationEvent"; "Event" ] (Binding.toDOMString (Binding.arg args 0)) fields))))
    for prop in [ "documentURI"; "referrer"; "blockedURI"; "effectiveDirective"; "violatedDirective"; "originalPolicy"; "sourceFile"; "sample"; "disposition"; "statusCode"; "lineNumber"; "columnNumber" ] do
        Binding.attribute realm target prop (fun this -> Events.field "SecurityPolicyViolationEvent" this prop) None

/// IDBIndex interface/prototype (IndexedDB §4.6) and IDBObjectStore index methods.
let private installIdbIndex (realm: Binding.Realm) =
    let receiver this = Binding.receiverOf "IDBIndex" (JsInterop.tryShared<IndexedDb.IndexState>) this
    let target = Binding.defineInterface realm "IDBIndex" None 0 None
    Binding.attribute realm target "name" (fun this -> JsInterop.ofString (receiver this).Schema.Name) None
    Binding.attribute realm target "objectStore" (fun this -> JsInterop.ofShared (receiver this).Store) None
    Binding.attribute realm target "keyPath" (fun this -> IndexedDb.keyPathValue (receiver this).Schema.KeyPath) None
    Binding.attribute realm target "multiEntry" (fun this -> JsInterop.ofBoolean (receiver this).Schema.MultiEntry) None
    Binding.attribute realm target "unique" (fun this -> JsInterop.ofBoolean (receiver this).Schema.Unique) None
    Binding.operation1 realm target "get" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "IDBIndex" "get" 1 argc
        IndexedDb.indexGet (receiver this) a0 false)
    Binding.operation1 realm target "getKey" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "IDBIndex" "getKey" 1 argc
        IndexedDb.indexGet (receiver this) a0 true)
    Binding.operation2 realm target "getAll" 0 (fun this _ a0 a1 ->
        let count = if Binding.isUndefined a1 then None else Some (Binding.toUnsignedLong a1)
        IndexedDb.indexGetAll (receiver this) a0 count false)
    Binding.operation2 realm target "getAllKeys" 0 (fun this _ a0 a1 ->
        let count = if Binding.isUndefined a1 then None else Some (Binding.toUnsignedLong a1)
        IndexedDb.indexGetAll (receiver this) a0 count true)
    Binding.operation1 realm target "count" 0 (fun this _ a0 ->
        IndexedDb.indexCount (receiver this) a0)
    Binding.operation2 realm target "openCursor" 0 (fun this _ a0 a1 ->
        IndexedDb.indexOpenCursor (receiver this) a0 a1 false)
    Binding.operation2 realm target "openKeyCursor" 0 (fun this _ a0 a1 ->
        IndexedDb.indexOpenCursor (receiver this) a0 a1 true)
    let storeProto = Binding.prototypeOf realm "IDBObjectStore"
    let storeReceiver this = Binding.receiverOf "IDBObjectStore" Browser.DomImpl.IDBObjectStore.receiver this
    Binding.operation3 realm storeProto "createIndex" 2 (fun this argc a0 a1 a2 ->
        Binding.requireArgumentCount "IDBObjectStore" "createIndex" 2 argc
        Browser.DomImpl.IDBObjectStore.createIndex (storeReceiver this) (Binding.toDOMString a0) a1 a2)
    Binding.operation1 realm storeProto "deleteIndex" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "IDBObjectStore" "deleteIndex" 1 argc
        Browser.DomImpl.IDBObjectStore.deleteIndex (storeReceiver this) (Binding.toDOMString a0)
        JsInterop.undefined ())
    Binding.operation1 realm storeProto "index" 1 (fun this argc a0 ->
        Binding.requireArgumentCount "IDBObjectStore" "index" 1 argc
        Browser.DomImpl.IDBObjectStore.index (storeReceiver this) (Binding.toDOMString a0))

/// SVG interface hierarchy additions (SVG 2): SVGGraphicsElement -> SVGElement, and
/// SVGSVGElement / SVGAElement -> SVGGraphicsElement so `instanceof` checks work for SVG tags.
let private installSvgSubclasses (realm: Binding.Realm) =
    Binding.defineInterface realm "SVGGraphicsElement" (Some "SVGElement") 0 None |> ignore
    let svgSvgProto = Binding.defineInterface realm "SVGSVGElement" (Some "SVGGraphicsElement") 0 None
    Binding.operation0 realm svgSvgProto "createSVGRect" 0 (fun _ _ ->
        let r = JsInterop.newObject ()
        JsInterop.set r "x" (JsInterop.ofNumber 0.0)
        JsInterop.set r "y" (JsInterop.ofNumber 0.0)
        JsInterop.set r "width" (JsInterop.ofNumber 0.0)
        JsInterop.set r "height" (JsInterop.ofNumber 0.0)
        r)
    Binding.operation0 realm svgSvgProto "createSVGPoint" 0 (fun _ _ ->
        let p = JsInterop.newObject ()
        JsInterop.set p "x" (JsInterop.ofNumber 0.0)
        JsInterop.set p "y" (JsInterop.ofNumber 0.0)
        p)
    Binding.operation0 realm svgSvgProto "createSVGMatrix" 0 (fun _ _ ->
        let m = JsInterop.newObject ()
        JsInterop.set m "a" (JsInterop.ofNumber 1.0)
        JsInterop.set m "b" (JsInterop.ofNumber 0.0)
        JsInterop.set m "c" (JsInterop.ofNumber 0.0)
        JsInterop.set m "d" (JsInterop.ofNumber 1.0)
        JsInterop.set m "e" (JsInterop.ofNumber 0.0)
        JsInterop.set m "f" (JsInterop.ofNumber 0.0)
        m)
    Binding.operation0 realm svgSvgProto "createSVGNumber" 0 (fun _ _ ->
        let n = JsInterop.newObject ()
        JsInterop.set n "value" (JsInterop.ofNumber 0.0)
        n)
    Binding.defineInterface realm "SVGAElement" (Some "SVGGraphicsElement") 0 None |> ignore
    let svgAnimStrProto = Binding.defineInterface realm "SVGAnimatedString" None 0 None
    Binding.attribute realm svgAnimStrProto "baseVal"
        (fun this -> let v = JsInterop.get this "__val" in if JsInterop.valueKind v = 5 then v else JsInterop.ofString "")
        (Some (fun this value -> JsInterop.set this "__val" (JsInterop.ofString (Binding.toDOMString value))))
    Binding.attribute realm svgAnimStrProto "animVal"
        (fun this -> let v = JsInterop.get this "__val" in if JsInterop.valueKind v = 5 then v else JsInterop.ofString "")
        None

/// Live PerformanceNavigationTiming entry returned by `performance.getEntriesByType("navigation")`.
let private installNavigationTimingEntry (ctx: VmDom.Context) (realm: Binding.Realm) (navigationType: int) =
    let navTimingCtor = JsInterop.get realm.Global "PerformanceNavigationTiming"
    let perfCtor = JsInterop.get realm.Global "Performance"
    if JsInterop.isCallable navTimingCtor && JsInterop.isCallable perfCtor then
        let navProto = JsInterop.get navTimingCtor "prototype"
        let navEntry = JsInterop.newObject ()
        Binding.setPrototype realm navEntry navProto
        let navUrl = ctx.ResolveUrl ""
        let navKind =
            match navigationType with
            | 1 -> "reload"
            | 2 -> "back_forward"
            | _ -> "navigate"
        let numberFields =
            [ "startTime"; "duration"
              "unloadEventStart"; "unloadEventEnd"; "redirectStart"; "redirectEnd"; "fetchStart"
              "domainLookupStart"; "domainLookupEnd"; "connectStart"; "connectEnd"; "secureConnectionStart"
              "requestStart"; "responseStart"; "responseEnd"
              "domInteractive"; "domContentLoadedEventStart"; "domContentLoadedEventEnd"
              "domComplete"; "loadEventStart"; "loadEventEnd"; "activationStart"
              "transferSize"; "encodedBodySize"; "decodedBodySize"; "workerStart" ]
        let def name value = Binding.defineValue realm navEntry name value true true true
        def "name" (JsInterop.ofString navUrl)
        def "entryType" (JsInterop.ofString "navigation")
        def "initiatorType" (JsInterop.ofString "navigation")
        def "deliveryType" (JsInterop.ofString "")
        def "nextHopProtocol" (JsInterop.ofString "")
        def "renderBlockingStatus" (JsInterop.ofString "non-blocking")
        def "type" (JsInterop.ofString navKind)
        def "redirectCount" (JsInterop.ofInt 0)
        for field in numberFields do
            def field (JsInterop.ofNumber 0.0)
        let copyKeys =
            [ "name"; "entryType"; "startTime"; "duration"; "initiatorType"; "deliveryType"
              "nextHopProtocol"; "renderBlockingStatus"; "type"; "redirectCount" ] @ numberFields
        Binding.operation0 realm navProto "toJSON" 0 (fun this _ ->
            if not (JsInterop.strictEquals this (world ()).NavigationTimingEntry) then
                Binding.typeError<JsValue> "Illegal invocation"
            else
                let out = JsInterop.newObject ()
                for k in copyKeys do JsInterop.set out k (JsInterop.get this k)
                out)
        (world ()).NavigationTimingEntry <- navEntry
        let perfProto = JsInterop.get perfCtor "prototype"
        let requirePerf this =
            if not (JsInterop.strictEquals this (world ()).Performance) then
                Binding.typeError<unit> "Illegal invocation"
        let singleEntry () =
            let arr = JsInterop.newArray 1
            JsInterop.setIndex arr 0 (world ()).NavigationTimingEntry
            arr
        Binding.operation0 realm perfProto "getEntries" 0 (fun this _ ->
            requirePerf this
            singleEntry ())
        Binding.operation1 realm perfProto "getEntriesByType" 1 (fun this argc a0 ->
            requirePerf this
            Binding.requireArgumentCount "Performance" "getEntriesByType" 1 argc
            if Binding.toDOMString a0 = "navigation" then singleEntry () else JsInterop.newArray 0)
        Binding.operation2 realm perfProto "getEntriesByName" 1 (fun this argc a0 a1 ->
            requirePerf this
            Binding.requireArgumentCount "Performance" "getEntriesByName" 1 argc
            let targetName = Binding.toDOMString a0
            let matchesType = Binding.isUndefined a1 || Binding.toDOMString a1 = "navigation"
            let entry = (world ()).NavigationTimingEntry
            if matchesType && targetName = JsInterop.toString (JsInterop.get entry "name") then singleEntry ()
            else JsInterop.newArray 0)

/// Element.prototype.checkVisibility (CSSOM View / HTML): returns false when disconnected,
/// any shadow-including ancestor has display:none, or requested visibility/opacity checks fail.
let private installElementCheckVisibility (realm: Binding.Realm) =
    let elementProto = Binding.prototypeOf realm "Element"
    let hasOwn =
        JsInterop.valueKind (Binding.callMethod realm.ObjectCtor "getOwnPropertyDescriptor" [ elementProto; JsInterop.ofString "checkVisibility" ]) >= 6
    if not hasOwn then
        Binding.operation1 realm elementProto "checkVisibility" 0 (fun this _ options ->
            let elem = Binding.receiver "Element" Browser.DomImpl.Element.is this
            if not (isConnected elem) then JsInterop.ofBoolean false
            else
                let opts = Binding.dictionary "CheckVisibilityOptions" options
                let optBool name =
                    let v = Binding.dictionaryValue opts name
                    not (Binding.isUndefined v) && JsInterop.toBoolean v
                let checkVis = optBool "visibilityProperty" || optBool "checkVisibilityCSS"
                let checkOpacity = optBool "opacityProperty" || optBool "checkOpacity"
                let isZeroOpacity (s: string) =
                    s <> "" && JsInterop.toNumber (JsInterop.ofString s) = 0.0
                let ctx = (world ()).Ctx
                let rec hiddenInTree (curOpt: DomNode option) =
                    match curOpt with
                    | None -> false
                    | Some cur ->
                        if nodeKind cur = 1
                           && (ctx.ComputedStyle cur "display" = "none"
                               || (checkOpacity && isZeroOpacity (ctx.ComputedStyle cur "opacity"))) then
                            true
                        else
                            hiddenInTree cur.parent
                if hiddenInTree (Some elem) then JsInterop.ofBoolean false
                elif checkVis then
                    let vis = ctx.ComputedStyle elem "visibility"
                    JsInterop.ofBoolean (vis <> "hidden" && vis <> "collapse")
                else
                    JsInterop.ofBoolean true)

/// Web Locks API (https://w3c.github.io/web-locks/): Lock, LockManager, and Navigator.prototype.locks.
let private installLocks (realm: Binding.Realm) =
    let lockProto = Binding.defineInterface realm "Lock" None 0 None
    Binding.attribute realm lockProto "name"
        (fun this -> JsInterop.ofString (Binding.receiverOf "Lock" Locks.tryLock this).Name) None
    Binding.attribute realm lockProto "mode"
        (fun this -> JsInterop.ofString (Binding.receiverOf "Lock" Locks.tryLock this).Mode) None

    let mgrProto = Binding.defineInterface realm "LockManager" None 0 None
    let promiseCtor = JsInterop.get realm.Global "Promise"
    let reflectObj = JsInterop.get realm.Global "Reflect"
    let rt : Locks.LockRuntime =
        { LockPrototype = lockProto
          LockManagerPrototype = mgrProto
          PromiseCtor = promiseCtor
          PromiseResolve = JsInterop.get promiseCtor "resolve"
          PromiseReject = JsInterop.get promiseCtor "reject"
          PromiseThen = JsInterop.get (JsInterop.get promiseCtor "prototype") "then"
          ReflectObj = reflectObj
          ReflectConstruct = JsInterop.get reflectObj "construct"
          TypeErrorCtor = JsInterop.get realm.Global "TypeError"
          DomExceptionCtor = JsInterop.get realm.Global "DOMException"
          QueueMicrotask = JsInterop.get realm.Global "queueMicrotask"
          ObjectCtor = realm.ObjectCtor
          SetPrototypeOf = realm.SetPrototypeOf
          Global = realm.Global
          IsSignal = (fun v -> (Browser.DomImpl.AbortSignal.receiver v).IsSome)
          IsAborted = (fun v -> match Browser.DomImpl.AbortSignal.receiver v with Some s -> s.Aborted | None -> false)
          SignalReason = (fun v -> match Browser.DomImpl.AbortSignal.receiver v with Some s -> s.Reason | None -> JsInterop.undefined ())
          AddAbortAlgorithm = (fun v fn ->
              match Browser.DomImpl.AbortSignal.receiver v with
              | Some s -> s.AbortAlgorithms <- s.AbortAlgorithms @ [ fn ]
              | None -> ()) }

    Binding.operation realm mgrProto "request" 2 (fun this args -> Locks.request rt this args)
    Binding.operation0 realm mgrProto "query" 0 (fun this _ -> Locks.query rt this)

    let navProto = Binding.defineInterface realm "Navigator" None 0 None
    let nav = JsInterop.get realm.Global "navigator"
    if JsInterop.valueKind nav >= 6 then
        let hasOwnLocks =
            JsInterop.valueKind (Binding.callMethod realm.ObjectCtor "getOwnPropertyDescriptor" [ navProto; JsInterop.ofString "locks" ]) >= 6
        JsInterop.delete nav "locks" |> ignore
        if not hasOwnLocks then
            let manager = Locks.createManager rt
            Binding.attribute realm navProto "locks"
                (fun this ->
                    if not (JsInterop.strictEquals this nav) then
                        Binding.typeError<JsValue> "Illegal invocation"
                    else
                        manager)
                None

let private toStringTagInterfaces =
    [ "Window"; "Document"; "HTMLDocument"; "Node"; "Element"; "HTMLElement"
      "DocumentFragment"; "ShadowRoot"; "EventTarget"; "CSSStyleDeclaration"
      "StyleSheetList"; "CSSStyleSheet"; "CSSStyleRule"; "Location"; "History"; "Screen"; "Navigator"
      "IntersectionObserver"; "IntersectionObserverEntry"; "ResizeObserver"
      "MediaQueryList"; "DOMRect"; "DOMRectReadOnly"
      "XMLHttpRequest"; "Headers"; "Request"; "Response"
      "Performance"; "Storage"; "Crypto"; "DOMException"; "DOMParser"; "ImageData"
      "XPathEvaluator"; "XPathExpression"; "XPathResult"
      "MediaError"; "MediaSource"; "SourceBuffer"; "TreeWalker"
      "WebSocket"; "RTCPeerConnection"
      "ReadableStream"; "ReadableStreamDefaultController"; "ReadableStreamDefaultReader"
      "WritableStream"; "WritableStreamDefaultWriter"
      "TransformStream"; "TransformStreamDefaultController"
      "TextEncoder"; "TextEncoderStream"; "TextDecoderStream"; "DecompressionStream"
      "HTMLAnchorElement"; "HTMLAreaElement"; "HTMLAudioElement"; "HTMLBRElement"; "HTMLBaseElement"
      "HTMLBodyElement"; "HTMLButtonElement"; "HTMLCanvasElement"; "HTMLDListElement"; "HTMLDataElement"
      "HTMLDataListElement"; "HTMLDetailsElement"; "HTMLDialogElement"; "HTMLDirectoryElement"; "HTMLDivElement"
      "HTMLEmbedElement"; "HTMLFieldSetElement"; "HTMLFontElement"; "HTMLFormElement"; "HTMLFrameElement"
      "HTMLFrameSetElement"; "HTMLHRElement"; "HTMLHeadElement"; "HTMLHeadingElement"; "HTMLHtmlElement"
      "HTMLIFrameElement"; "HTMLImageElement"; "HTMLInputElement"; "HTMLLIElement"; "HTMLLabelElement"
      "HTMLLegendElement"; "HTMLLinkElement"; "HTMLMapElement"; "HTMLMediaElement"; "HTMLMenuElement"
      "HTMLMetaElement"; "HTMLMeterElement"; "HTMLModElement"; "HTMLOListElement"; "HTMLObjectElement"
      "HTMLOptGroupElement"; "HTMLOptionElement"; "HTMLOutputElement"; "HTMLParagraphElement"; "HTMLParamElement"
      "HTMLPictureElement"; "HTMLPreElement"; "HTMLProgressElement"; "HTMLQuoteElement"; "HTMLScriptElement"
      "HTMLSelectElement"; "HTMLSlotElement"; "HTMLSourceElement"; "HTMLSpanElement"; "HTMLStyleElement"
      "HTMLTableCaptionElement"; "HTMLTableCellElement"; "HTMLTableColElement"; "HTMLTableElement"
      "HTMLTableRowElement"; "HTMLTableSectionElement"; "HTMLTemplateElement"; "HTMLTextAreaElement"
      "HTMLTimeElement"; "HTMLTitleElement"; "HTMLTrackElement"; "HTMLUListElement"; "HTMLUnknownElement"
      "HTMLVideoElement"; "SVGAElement"; "SVGElement"; "SVGSVGElement" ]

/// Ensures every existing global DOM interface prototype (plus all HTML*/SVG* element prototypes
/// and location's prototype) has `[Symbol.toStringTag] = ifaceName` if missing.
let private installToStringTags (realm: Binding.Realm) =
    let getOwnPropDesc = JsInterop.get realm.ObjectCtor "getOwnPropertyDescriptor"
    let tagGlobal name =
        let desc = Binding.callWith getOwnPropDesc realm.ObjectCtor [ realm.Global; JsInterop.ofString name ]
        if JsInterop.valueKind desc >= 6 && not (JsInterop.isCallable (JsInterop.get desc "get")) then
            let ctor = JsInterop.get desc "value"
            if JsInterop.isCallable ctor then
                Binding.ensureToStringTag realm (JsInterop.get ctor "prototype") name
    for name in toStringTagInterfaces do
        tagGlobal name
    let loc = JsInterop.get realm.Global "location"
    if JsInterop.valueKind loc >= 6 then
        let locProto = Binding.callMethod realm.ObjectCtor "getPrototypeOf" [ loc ]
        Binding.ensureToStringTag realm locProto "Location"

/// Annex B Date.prototype.getYear / setYear (ECMAScript B.2.4.1-2).
let private installDateLegacy (realm: Binding.Realm) =
    let dateCtor = JsInterop.get realm.Global "Date"
    if JsInterop.isCallable dateCtor then
        let dateProto = JsInterop.get dateCtor "prototype"
        if JsInterop.isNullOrUndefined (JsInterop.get dateProto "getYear") then
            let getFullYearFn = JsInterop.get dateProto "getFullYear"
            Binding.defineValue realm dateProto "getYear"
                (JsInterop.export0 "getYear" 0 (fun this _ ->
                    let y = JsInterop.toNumber (Binding.callWith getFullYearFn this [])
                    if System.Double.IsNaN y then JsInterop.ofNumber System.Double.NaN
                    else JsInterop.ofNumber (y - 1900.0)))
                true false true
        if JsInterop.isNullOrUndefined (JsInterop.get dateProto "setYear") then
            let setFullYearFn = JsInterop.get dateProto "setFullYear"
            let setTimeFn = JsInterop.get dateProto "setTime"
            let getTimeFn = JsInterop.get dateProto "getTime"
            Binding.defineValue realm dateProto "setYear"
                (JsInterop.export1 "setYear" 1 (fun this _ year ->
                    Binding.callWith getTimeFn this [] |> ignore
                    let y = JsInterop.toNumber year
                    if System.Double.IsNaN y || System.Double.IsInfinity y then
                        Binding.callWith setTimeFn this [ JsInterop.ofNumber System.Double.NaN ]
                    else
                        let truncated = if y >= 0.0 then System.Math.Floor y else -(System.Math.Floor(-y))
                        let full = if truncated >= 0.0 && truncated <= 99.0 then 1900.0 + truncated else truncated
                        Binding.callWith setFullYearFn this [ JsInterop.ofNumber full ]))
                true false true

let prebake () =
    let dummyCtx = Unchecked.defaultof<VmDom.Context>
    let realm = Binding.createRealm owned
    installDateLegacy realm
    installDomException realm
    installCssNamespace realm
    installPerformanceObserver realm
    createWorld dummyCtx realm
    installPerformanceNavigation realm
    StructuredClone.install realm
    WebStorage.install realm
    // The File API's static members of URL (createObjectURL, revokeObjectURL) are F#'s for a
    // Blob or File; the surface keeps the object URLs of anything else (a MediaSource).
    let previousUrl = JsInterop.get realm.Global "URL"
    if JsInterop.isCallable previousUrl then
        let w = world ()
        w.SurfaceCreateObjectUrl <- JsInterop.get previousUrl "createObjectURL"
        w.SurfaceRevokeObjectUrl <- JsInterop.get previousUrl "revokeObjectURL"
    All.install realm dummyCtx
    installSvgSubclasses realm
    installStorageEvent realm
    installSecurityPolicyViolationEvent realm
    installIdbIndex realm
    installExtras realm
    installCanvas realm
    Observers.Resize.install realm
    installCustomElements realm
    installTextEditing realm
    installElementInternals realm
    installPopover realm
    installEvents realm
    Browser.DomImpl.Window.install realm
    installWindowName realm
    let textPrototype = Binding.prototypeOf realm "Text"
    let commentPrototype = Binding.prototypeOf realm "Comment"
    let doctypePrototype = Binding.prototypeOf realm "DocumentType"
    Binding.constant realm (JsInterop.get realm.Global "Node") "DOCUMENT_TYPE_NODE" (JsInterop.ofInt 10)
    // Elements whose interface F# defines and the QuoteLang surface does not give them.
    let svgPrototype = Binding.prototypeOf realm "SVGElement"
    let svgSvgPrototype = Binding.prototypeOf realm "SVGSVGElement"
    let svgAPrototype = Binding.prototypeOf realm "SVGAElement"
    let elementPrototypes = htmlElements |> List.map (fun (local, iface) -> local, Binding.prototypeOf realm iface)
    let assign (node: DomNode) =
        match node.kind with
        | TextNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) textPrototype
        | CommentNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) commentPrototype
        | ElementNode ("#doctype", _, _, _) -> Binding.setPrototype realm (JsInterop.ofShared node) doctypePrototype
        | ElementNode _ ->
            if not (Reactions.isCustom node) then
                if node.namespaceUri = Some svgNamespace then
                    let proto =
                        match localNameOf node with
                        | "svg" -> svgSvgPrototype
                        | "a" -> svgAPrototype
                        | _ -> svgPrototype
                    Binding.setPrototype realm (JsInterop.ofShared node) proto
                elif isHtmlElement node then
                    let local = localNameOf node
                    match elementPrototypes |> List.tryFind (fun (name, _) -> name = local) with
                    | Some (_, prototype) -> Binding.setPrototype realm (JsInterop.ofShared node) prototype
                    | None -> ()
            // A select's index properties (a select parsed before the bindings has options).
            if isHtmlElement node && localNameOf node = "select" then Collections.syncSelectIndices node
        | _ -> ()
    Binding.setNodeInitializer (fun node ->
        VmDom.initializeNode node
        assign node)
    VmDom.setNodeToJs Binding.ofNode
    installDomImplementation realm
    installXmlSerializer realm
    installUrlExtras realm
    installBlobFetch realm
    installDocumentAndShadowRoot realm
    installWebAnimations realm dummyCtx
    installAirgapAndReflectedDescriptors realm
    installLocks realm
    installAudioConstructor realm
    installElementCheckVisibility realm
    XPath.install dummyCtx realm
    installToStringTags realm

let attachDocument (ctx: VmDom.Context) navigationType =
    let w = world ()
    w.Ctx <- ctx
    w.NavigationType <- navigationType
    installNavigationTimingEntry ctx w.Realm navigationType
    installHooks ctx
    let document = Binding.ofNode ctx.Document
    for name in shadowedDocumentMembers do JsInterop.delete document name |> ignore
    let previous = ctx.Factory.created
    ctx.Factory.created <- Some (fun node ->
        match previous with
        | Some created -> created node
        | None -> ()
        Events.elementCreated node)
    let rec walk (node: DomNode) =
        Events.elementCreated node
        for child in node.children do walk child
        match node.shadowRoot with Some root -> walk root | None -> ()
        match node.templateContent with Some fragment -> walk fragment | None -> ()
    walk ctx.Document
    Browser.DomImpl.Window.syncRoot ()

let install (ctx: VmDom.Context) navigationType =
    prebake ()
    attachDocument ctx navigationType

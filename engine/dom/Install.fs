/// Installs the generated DOM bindings in a world, after the QuoteLang surface (whose
/// interfaces the bindings extend until they move here), and gives the node kinds whose
/// interfaces F# owns their prototypes.
module Browser.DomBindings.Install

open Browser
open Browser.MutableDom

/// Interfaces F# creates even though the QuoteLang surface publishes a global of the name
/// (it publishes one class as Text, CharacterData and Comment).
let private owned = [ "CharacterData"; "Text"; "Comment" ]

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

let install (ctx: VmDom.Context) =
    let realm = Binding.createRealm owned
    installDomException realm
    All.install realm ctx
    let textPrototype = Binding.prototypeOf realm "Text"
    let commentPrototype = Binding.prototypeOf realm "Comment"
    let assign (node: DomNode) =
        match node.kind with
        | TextNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) textPrototype
        | CommentNode _ -> Binding.setPrototype realm (JsInterop.ofShared node) commentPrototype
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

/// Web Storage (HTML §12). The Storage objects live in the document world; each
/// operation goes to the host so other workers' writes are visible synchronously.
module Browser.DomBindings.WebStorage

open Browser
open Browser.DomBindings.Types

module W = Browser.IdbWire

type private Area = {
    Session: bool
    Origin: string
    mutable Proxy: JsValue
}

let private origin () =
    let ctx = (world ()).Ctx
    let value = ctx.LocationComponent 9
    if value <> "" && value <> "null" then value
    // File URLs have no tuple origin. Give each local file its own area, never
    // a common bucket for all files (or for all opaque origins).
    elif ctx.LocationComponent 2 = "file:" then "file://" + ctx.LocationComponent 3 + ctx.LocationComponent 6
    else Binding.throwDomException<string> "SecurityError" "Storage is unavailable for an opaque origin."

let private query (area: Area) op write read =
    let request (w: VmWire.Writer) =
        w.Byte op
        VmWire.writeBool w area.Session
        VmWire.writeString w area.Origin
        write w
    match IndexedDb.host request read with
    | Ok value -> value
    | Error error -> IndexedDb.throwError error

let private readItem (r: VmWire.Reader) =
    if VmWire.readBool r then JsInterop.ofString (VmWire.readString r) else JsInterop.nullValue ()

let private get area (key: string) =
    if key.Length > W.StorageQuota then JsInterop.nullValue ()
    else query area W.OpStorageGet (fun w -> VmWire.writeString w key) readItem

let private text value =
    if JsInterop.valueKind value = 9 then Binding.typeError<string> "Cannot convert a Symbol value to a string"
    else Binding.toDOMString value

let private set area (key: string) value =
    // Finish both conversions before entering the wire query: they can run script.
    let s = text value
    // Reject oversized writes before constructing an oversized broker message.
    if s.Length > W.StorageQuota - key.Length then
        Binding.throwDomException<unit> "QuotaExceededError" "The storage quota was exceeded."
    query area W.OpStorageSet (fun w -> VmWire.writeString w key; VmWire.writeString w s) ignore

let private remove area (key: string) =
    if key.Length <= W.StorageQuota then
        query area W.OpStorageRemove (fun w -> VmWire.writeString w key) ignore

/// WebIDL named properties: members of the prototype hide entries of the same
/// name, but those entries still participate in getItem(), key() and length.
let private createProxy (realm: Binding.Realm) prototype proxyCtor reflect (area: Area) =
    let target = JsInterop.newObject ()
    Binding.setPrototype realm target prototype
    let traps = JsInterop.newObject ()
    let forward name args = Binding.callWith (JsInterop.get reflect name) reflect args
    let isSymbol key = JsInterop.valueKind key = 9
    let visible name = not (JsInterop.has target name)
    let named key =
        if isSymbol key then JsInterop.undefined ()
        else
            let name = JsInterop.toString key
            if not (visible name) then JsInterop.undefined ()
            else
                let value = get area name
                if JsInterop.isNullOrUndefined value then JsInterop.undefined () else value
    JsInterop.set traps "get" (JsInterop.export3 "get" 3 (fun _ _ obj key receiver ->
        let value = named key
        if Binding.isUndefined value then forward "get" [ obj; key; receiver ] else value))
    JsInterop.set traps "has" (JsInterop.export2 "has" 2 (fun _ _ obj key ->
        if isSymbol key then forward "has" [ obj; key ]
        else
            let name = JsInterop.toString key
            JsInterop.ofBoolean (not (visible name) || not (JsInterop.isNullOrUndefined (get area name)))))
    JsInterop.set traps "set" (JsInterop.export4 "set" 4 (fun _ _ obj key value receiver ->
        if isSymbol key || not (JsInterop.strictEquals receiver area.Proxy) then forward "set" [ obj; key; value; receiver ]
        else
            set area (JsInterop.toString key) value
            JsInterop.ofBoolean true))
    JsInterop.set traps "defineProperty" (JsInterop.export3 "defineProperty" 3 (fun _ _ obj key desc ->
        if isSymbol key then forward "defineProperty" [ obj; key; desc ]
        elif JsInterop.has desc "get" || JsInterop.has desc "set" then JsInterop.ofBoolean false
        else
            set area (JsInterop.toString key) (JsInterop.get desc "value")
            JsInterop.ofBoolean true))
    JsInterop.set traps "deleteProperty" (JsInterop.export2 "deleteProperty" 2 (fun _ _ obj key ->
        if isSymbol key then forward "deleteProperty" [ obj; key ]
        else
            let name = JsInterop.toString key
            if visible name then remove area name
            JsInterop.ofBoolean true))
    JsInterop.set traps "getOwnPropertyDescriptor" (JsInterop.export2 "getOwnPropertyDescriptor" 2 (fun _ _ obj key ->
        if isSymbol key then forward "getOwnPropertyDescriptor" [ obj; key ]
        else
            let value = named key
            if Binding.isUndefined value then value
            else
                let d = JsInterop.newObject ()
                JsInterop.set d "value" value
                JsInterop.set d "writable" (JsInterop.ofBoolean true)
                JsInterop.set d "enumerable" (JsInterop.ofBoolean true)
                JsInterop.set d "configurable" (JsInterop.ofBoolean true)
                d))
    JsInterop.set traps "ownKeys" (JsInterop.export1 "ownKeys" 1 (fun _ _ obj ->
        let keys = query area W.OpStorageKeys ignore (fun r ->
            let count = VmWire.readInt r
            let result = JsInterop.newArray 0
            let mutable n = 0
            for _ in 1 .. count do
                let key = VmWire.readString r
                if visible key then
                    JsInterop.setIndex result n (JsInterop.ofString key)
                    n <- n + 1
            result)
        let symbols = forward "ownKeys" [ obj ]
        let length = JsInterop.arrayLength keys
        for i in 0 .. JsInterop.arrayLength symbols - 1 do
            JsInterop.setIndex keys (length + i) (JsInterop.getIndex symbols i)
        keys))
    JsInterop.set traps "preventExtensions" (JsInterop.export0 "preventExtensions" 1 (fun _ _ -> JsInterop.ofBoolean false))
    Binding.construct realm proxyCtor [ target; traps ]

let install (realm: Binding.Realm) =
    let prototype = Binding.defineInterface realm "Storage" None 0 None
    let proxyCtor = JsInterop.get realm.Global "Proxy"
    let reflect = JsInterop.get realm.Global "Reflect"
    let local = ref None
    let session = ref None
    let expose name transient (current: Area option ref) =
        Binding.attribute realm realm.Global name (fun _ ->
            match current.Value with
            | Some area -> area.Proxy
            | None ->
                let area = { Session = transient; Origin = origin (); Proxy = JsInterop.undefined () }
                area.Proxy <- createProxy realm prototype proxyCtor reflect area
                current.Value <- Some area
                area.Proxy) None
    expose "localStorage" false local
    expose "sessionStorage" true session
    let receiver this =
        match local.Value, session.Value with
        | Some area, _ when JsInterop.strictEquals area.Proxy this -> area
        | _, Some area when JsInterop.strictEquals area.Proxy this -> area
        | _ -> Binding.typeError<Area> "Illegal invocation"
    Binding.attribute realm prototype "length" (fun this ->
        JsInterop.ofInt (query (receiver this) W.OpStorageLength ignore VmWire.readInt)) None
    Binding.operation1 realm prototype "key" 1 (fun this argc index ->
        let area = receiver this
        Binding.requireArgumentCount "Storage" "key" 1 argc
        let i = Binding.toUnsignedLong index
        if i > 2147483647L then JsInterop.nullValue ()
        else query area W.OpStorageKey (fun w -> VmWire.writeInt w (int i)) readItem)
    Binding.operation1 realm prototype "getItem" 1 (fun this argc key ->
        let area = receiver this
        Binding.requireArgumentCount "Storage" "getItem" 1 argc
        get area (text key))
    Binding.operation2 realm prototype "setItem" 2 (fun this argc key value ->
        let area = receiver this
        Binding.requireArgumentCount "Storage" "setItem" 2 argc
        set area (text key) value
        JsInterop.undefined ())
    Binding.operation1 realm prototype "removeItem" 1 (fun this argc key ->
        let area = receiver this
        Binding.requireArgumentCount "Storage" "removeItem" 1 argc
        remove area (text key)
        JsInterop.undefined ())
    Binding.operation0 realm prototype "clear" 0 (fun this _ ->
        query (receiver this) W.OpStorageClear ignore ignore
        JsInterop.undefined ())

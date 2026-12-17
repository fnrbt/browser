/// Web Storage (HTML §12). The Storage objects live in the document world; reads are
/// served from a turn-scoped snapshot/version-validated cache while writes go through to
/// the host synchronously so quota checks and cross-worker write visibility are preserved.
module Browser.DomBindings.WebStorage

open Browser
open Browser.DomBindings.Types

module W = Browser.IdbWire

[<Literal>]
let private OpStorageSync = 24

type private Area = {
    Session: bool
    Origin: string
    mutable Proxy: JsValue
    Entries: System.Collections.Generic.Dictionary<string, string>
    Keys: ResizeArray<string>
    mutable KeysValid: bool
    mutable Version: int64
    mutable FreshInTurn: bool
    mutable MicrotaskPending: bool
    EnqueueMicrotask: JsValue
    MicrotaskReceiver: JsValue
    InvalidateArgs: JsValue
}

let private origin () =
    let ctx = (world ()).Ctx
    let value = ctx.LocationComponent 9
    if value <> "" && value <> "null" then value
    // File URLs have no tuple origin. Give each local file its own area, never
    // a common bucket for all files (or for all opaque origins).
    elif ctx.LocationComponent 2 = "file:" then "file://" + ctx.LocationComponent 3 + ctx.LocationComponent 6
    else Binding.throwDomException<string> "SecurityError" "Storage is unavailable for an opaque origin."

let private markFresh (area: Area) : unit =
    if JsInterop.isCallable area.EnqueueMicrotask then
        area.FreshInTurn <- true
        if not area.MicrotaskPending then
            area.MicrotaskPending <- true
            JsInterop.invoke area.EnqueueMicrotask area.MicrotaskReceiver area.InvalidateArgs |> ignore

let private invalidateCache (area: Area) : unit =
    area.Entries.Clear()
    area.Keys.Clear()
    area.KeysValid <- false
    area.Version <- -1L
    area.FreshInTurn <- false

let private syncArea (area: Area) : unit =
    let request (w: VmWire.Writer) =
        w.Byte OpStorageSync
        VmWire.writeBool w area.Session
        VmWire.writeString w area.Origin
        VmWire.writeFloat w (float area.Version)
    let read (r: VmWire.Reader) : unit =
        let upToDate = VmWire.readBool r
        let version = int64 (VmWire.readFloat r)
        if upToDate then
            area.Version <- version
            markFresh area
        else
            let count = VmWire.readInt r
            area.Entries.Clear()
            area.Keys.Clear()
            for _ in 1 .. count do
                let key = VmWire.readString r
                let value = VmWire.readString r
                area.Entries.[key] <- value
                area.Keys.Add(key)
            area.KeysValid <- true
            area.Version <- version
            markFresh area
    match IndexedDb.host request read with
    | Ok () -> ()
    | Error error -> IndexedDb.throwError error

let private ensureFresh (area: Area) : unit =
    if not area.FreshInTurn || area.Version < 0L then
        syncArea area

let private ensureKeys (area: Area) : unit =
    ensureFresh area
    if not area.KeysValid then
        area.Version <- -1L
        area.FreshInTurn <- false
        syncArea area

let private get (area: Area) (key: string) : JsValue =
    if key.Length > W.StorageQuota then JsInterop.nullValue ()
    else
        ensureFresh area
        match area.Entries.TryGetValue key with
        | true, value -> JsInterop.ofString value
        | _ -> JsInterop.nullValue ()

let private text (value: JsValue) : string =
    if JsInterop.valueKind value = 9 then Binding.typeError<string> "Cannot convert a Symbol value to a string"
    else Binding.toDOMString value

let private set (area: Area) (key: string) (value: JsValue) : unit =
    // Finish both conversions before entering the wire query: they can run script.
    let s = text value
    // Reject oversized writes before constructing an oversized broker message.
    if s.Length > W.StorageQuota - key.Length then
        Binding.throwDomException<unit> "QuotaExceededError" "The storage quota was exceeded."
    let request (w: VmWire.Writer) =
        w.Byte W.OpStorageSet
        VmWire.writeBool w area.Session
        VmWire.writeString w area.Origin
        VmWire.writeString w key
        VmWire.writeString w s
    let newVersion =
        match IndexedDb.host request (fun r -> int64 (VmWire.readFloat r)) with
        | Ok v -> v
        | Error error -> IndexedDb.throwError error
    if area.Version >= 0L && (newVersion = area.Version || newVersion = area.Version + 1L) then
        if not (area.Entries.ContainsKey key) then
            area.KeysValid <- false
        area.Entries.[key] <- s
        area.Version <- newVersion
        markFresh area
    else
        invalidateCache area

let private remove (area: Area) (key: string) : unit =
    if key.Length <= W.StorageQuota then
        let request (w: VmWire.Writer) =
            w.Byte W.OpStorageRemove
            VmWire.writeBool w area.Session
            VmWire.writeString w area.Origin
            VmWire.writeString w key
        let newVersion =
            match IndexedDb.host request (fun r -> int64 (VmWire.readFloat r)) with
            | Ok v -> v
            | Error error -> IndexedDb.throwError error
        if area.Version >= 0L && (newVersion = area.Version || newVersion = area.Version + 1L) then
            if area.Entries.Remove key then
                area.KeysValid <- false
            area.Version <- newVersion
            markFresh area
        else
            invalidateCache area

let private clear (area: Area) : unit =
    let request (w: VmWire.Writer) =
        w.Byte W.OpStorageClear
        VmWire.writeBool w area.Session
        VmWire.writeString w area.Origin
    let newVersion =
        match IndexedDb.host request (fun r -> int64 (VmWire.readFloat r)) with
        | Ok v -> v
        | Error error -> IndexedDb.throwError error
    area.Entries.Clear()
    area.Keys.Clear()
    area.KeysValid <- true
    area.Version <- newVersion
    markFresh area

/// WebIDL named properties: members of the prototype hide entries of the same
/// name, but those entries still participate in getItem(), key() and length.
let private createProxy (realm: Binding.Realm) (prototype: JsValue) (proxyCtor: JsValue) (reflect: JsValue) (area: Area) =
    let target = JsInterop.newObject ()
    Binding.setPrototype realm target prototype
    let traps = JsInterop.newObject ()
    let forward (name: string) (args: JsValue list) = Binding.callWith (JsInterop.get reflect name) reflect args
    let isSymbol (key: JsValue) = JsInterop.valueKind key = 9
    let visible (name: string) = not (JsInterop.has target name)
    let named (key: JsValue) =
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
        ensureKeys area
        let keys = JsInterop.newArray 0
        let mutable n = 0
        for i in 0 .. area.Keys.Count - 1 do
            let key = area.Keys.[i]
            if visible key then
                JsInterop.setIndex keys n (JsInterop.ofString key)
                n <- n + 1
        let symbols = forward "ownKeys" [ obj ]
        let length = JsInterop.arrayLength keys
        for i in 0 .. JsInterop.arrayLength symbols - 1 do
            JsInterop.setIndex keys (length + i) (JsInterop.getIndex symbols i)
        keys))
    JsInterop.set traps "preventExtensions" (JsInterop.export0 "preventExtensions" 1 (fun _ _ -> JsInterop.ofBoolean false))
    Binding.construct realm proxyCtor [ target; traps ]

let private createArea (realm: Binding.Realm) (transient: bool) (originValue: string) : Area =
    let enqueue = JsInterop.get realm.Global "queueMicrotask"
    let args = JsInterop.newArray 1
    let area = {
        Session = transient
        Origin = originValue
        Proxy = JsInterop.undefined ()
        Entries = System.Collections.Generic.Dictionary<string, string>()
        Keys = ResizeArray<string>()
        KeysValid = false
        Version = -1L
        FreshInTurn = false
        MicrotaskPending = false
        EnqueueMicrotask = enqueue
        MicrotaskReceiver = realm.Global
        InvalidateArgs = args
    }
    let cb = JsInterop.export0 "webStorageEndOfTurn" 0 (fun _ _ ->
        area.MicrotaskPending <- false
        area.FreshInTurn <- false
        JsInterop.undefined ())
    JsInterop.setIndex args 0 cb
    area

let install (realm: Binding.Realm) =
    let prototype = Binding.defineInterface realm "Storage" None 0 None
    let proxyCtor = JsInterop.get realm.Global "Proxy"
    let reflect = JsInterop.get realm.Global "Reflect"
    let local = ref None
    let session = ref None
    let expose (name: string) (transient: bool) (current: Area option ref) =
        Binding.attribute realm realm.Global name (fun _ ->
            match current.Value with
            | Some area -> area.Proxy
            | None ->
                let area = createArea realm transient (origin ())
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
        let area = receiver this
        ensureFresh area
        JsInterop.ofInt area.Entries.Count) None
    Binding.operation1 realm prototype "key" 1 (fun this argc index ->
        let area = receiver this
        Binding.requireArgumentCount "Storage" "key" 1 argc
        let i = Binding.toUnsignedLong index
        if i > 2147483647L then JsInterop.nullValue ()
        else
            ensureKeys area
            let idx = int i
            if idx < 0 || idx >= area.Keys.Count then JsInterop.nullValue ()
            else JsInterop.ofString area.Keys.[idx])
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
        clear (receiver this)
        JsInterop.undefined ())

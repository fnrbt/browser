/// IndexedDB (Indexed Database API 3.0) in the VM: the factory, connections, transactions,
/// requests, object stores, cursors and key ranges behind the generated IDB* interfaces, over the
/// host's durable databases (IdbWire requests through VmDom.Context.IdbQuery; the host side is
/// app/src/IndexedDbHost.fs).
///
/// The VM keeps what script sees: the request queue of each transaction and the order its
/// requests run in, the events (in tasks), structured serialization of values and the
/// evaluation of key paths. The host orders keys and keeps the data. Transactions of one
/// database run one after another in the order they were created (one at a time is a valid
/// schedule; it makes every transaction see the commits of those before it). A transaction is
/// active in the task that made it and while its requests' events are dispatched; it commits
/// once it is inactive and has no request left.
///
/// Not implemented: renaming an object store or index, getAllRecords.
module Browser.DomBindings.IndexedDb

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

module W = Browser.IdbWire

type Outcome = Result<JsValue, string * string>

[<SharedJsObject>]
type FactoryState = {
    /// Open connections (closed ones leave).
    mutable Connections: DatabaseState list
    /// Every unfinished transaction of every connection, oldest first.
    mutable Transactions: TxState list
    /// open() and deleteDatabase() requests not yet run, oldest first; one runs at a time.
    mutable OpenQueue: RequestState list
    mutable OpenRunning: bool
    /// What a running open or delete waits for: other connections to close.
    mutable Waiting: (unit -> bool) option
    VersionChangeEvent: JsValue
}

and [<SharedJsObject>] DatabaseState = {
    Factory: FactoryState
    Name: string
    Connection: int
    mutable Version: float
    mutable Stores: W.StoreSchema list
    mutable ClosePending: bool
    mutable Closed: bool
    mutable Upgrade: TxState option
}

and [<SharedJsObject>] IndexState = {
    Store: StoreState
    Schema: W.IndexSchema
}

and [<SharedJsObject>] TxState = {
    Db: DatabaseState
    /// W.ModeReadOnly / ModeReadWrite / ModeVersionChange.
    Mode: int
    Scope: string list
    mutable HostId: int
    /// 0 waiting to start, 1 started, 2 finished.
    mutable Phase: int
    mutable Active: bool
    mutable CommitRequested: bool
    /// Front in execution order, back newest first. Schema operations have no request.
    mutable Pending: (RequestState option * (unit -> Outcome)) list
    mutable Back: (RequestState option * (unit -> Outcome)) list
    mutable PumpQueued: bool
    mutable Error: JsValue
    mutable StoreObjects: (string * StoreState) list
    /// The upgrade's open request, the version, stores, and indexes before it.
    OpenRequest: RequestState option
    OldVersion: float
    OldStores: W.StoreSchema list
}

and [<SharedJsObject>] RequestState = {
    mutable Source: JsValue
    mutable Transaction: TxState option
    mutable Done: bool
    mutable Result: JsValue
    mutable Error: JsValue
    IsOpenRequest: bool
    /// open() / deleteDatabase(): the database name, the version asked for (0: none), delete.
    OpenName: string
    OpenVersion: float
    IsDelete: bool
}

and [<SharedJsObject>] StoreState = {
    Tx: TxState
    mutable Schema: W.StoreSchema
    Original: W.StoreSchema
    mutable IndexObjects: IndexState list
    mutable Deleted: bool
}

[<SharedJsObject>]
type CursorState = {
    Request: RequestState
    Store: StoreState
    Direction: string
    Range: W.Range
    KeyOnly: bool
    mutable Key: W.Key option
    Index: IndexState option
    mutable PrimaryKey: W.Key option
    mutable Value: JsValue
    mutable GotValue: bool
}

[<SharedJsObject>]
type KeyRangeState = { Range: W.Range }

[<SharedJsObject>]
type StringListState = { Items: string list }

// ---- the world's factory ------------------------------------------------------------------------

let private realm () = (world ()).Realm
let private globalNamed (name: string) = JsInterop.get (realm ()).Global name
let private isObject (value: JsValue) = JsInterop.valueKind value >= 6
let private undefinedValue () = JsInterop.undefined ()

let private domException (name: string) (message: string) =
    Binding.construct (realm ()) (globalNamed "DOMException") [ JsInterop.ofString message; JsInterop.ofString name ]

let mutable private current: (World * FactoryState) option = None

/// Queues a task (a timer of 0 ms) that runs like a host task: a microtask checkpoint follows
/// each listener it calls, so promise reactions to a request's event still find its
/// transaction active.
let private queueTask (task: unit -> unit) =
    let r = realm ()
    let callback =
        JsInterop.export0 "indexedDbTask" 0 (fun _ _ ->
            let saved = Events.enterHostTask ()
            try task ()
            finally Events.leaveHostTask saved
            JsInterop.undefined ())
    Binding.callWith (JsInterop.get r.Global "setTimeout") r.Global [ callback; JsInterop.ofInt 0 ] |> ignore

/// The event target state of an IDB object (its prototype chain reaches EventTarget.prototype).
let private targetOf (value: JsValue) : Target = (Events.targetOf value).Value

/// "Get the parent": a request's transaction, a transaction's connection.
let private parentOf (state: TargetState) : Target option =
    let owner = state.Owner
    match JsInterop.tryShared<RequestState> owner with
    | Some request ->
        match request.Transaction with
        | Some tx when not request.IsOpenRequest -> Some (targetOf (JsInterop.ofShared tx))
        | _ -> None
    | None ->
        match JsInterop.tryShared<TxState> owner with
        | Some tx -> Some (targetOf (JsInterop.ofShared tx.Db))
        | None -> None

let factory () : FactoryState =
    let w = world ()
    match current with
    | Some (cw, f) when obj.ReferenceEquals(cw, w) -> f
    | _ ->
        let f = { Connections = []; Transactions = []; OpenQueue = []; OpenRunning = false; Waiting = None
                  VersionChangeEvent = globalNamed "IDBVersionChangeEvent" }
        Binding.setPrototype w.Realm (JsInterop.ofShared f) (prototypeNamed "IDBFactory")
        Events.objectTargetParent <- parentOf
        current <- Some (w, f)
        f

// ---- events ---------------------------------------------------------------------------------------

/// Fires a trusted Event; true when it was not canceled.
let private fire (target: JsValue) (eventType: string) (bubbles: bool) (cancelable: bool) : bool =
    let init = JsInterop.newObject ()
    JsInterop.set init "bubbles" (JsInterop.ofBoolean bubbles)
    JsInterop.set init "cancelable" (JsInterop.ofBoolean cancelable)
    let e = Events.construct "Event" eventType init
    e.Trusted <- true
    Events.dispatchWith e (targetOf target) None

/// Fires a trusted IDBVersionChangeEvent (newVersion None: null).
let private fireVersionChange (target: JsValue) (eventType: string) (oldVersion: float) (newVersion: float option) =
    let f = factory ()
    let init = JsInterop.newObject ()
    JsInterop.set init "oldVersion" (JsInterop.ofNumber oldVersion)
    JsInterop.set init "newVersion" (match newVersion with Some v -> JsInterop.ofNumber v | None -> JsInterop.nullValue ())
    let value = Binding.construct (realm ()) f.VersionChangeEvent [ JsInterop.ofString eventType; init ]
    match JsInterop.tryShared<EventState> value with
    | Some e ->
        e.Trusted <- true
        Events.dispatchWith e (targetOf target) None |> ignore
    | None -> ()

// ---- host requests -----------------------------------------------------------------------------------

/// One IdbWire request: Ok with what `read` makes of the reply, or the DOMException name and
/// message the host answered.
let host (write: VmWire.Writer -> unit) (read: VmWire.Reader -> 'T) : Result<'T, string * string> =
    let outcome = ref (Error ("UnknownError", "The storage did not answer."))
    (world ()).Ctx.IdbQuery write (fun r ->
        let tag = r.Byte ()
        if tag = W.ReplyOk then outcome.Value <- Ok (read r)
        elif tag = W.ReplyError then
            let name = VmWire.readString r
            let message = VmWire.readString r
            outcome.Value <- Error (name, message)
        elif tag = 2 then outcome.Value <- Error ("UnknownError", VmWire.readString r)
        else failwith "Invalid IndexedDB reply")
    outcome.Value

let private hostUnit write = host write ignore

let private mapOk (f: 'T -> 'U) (result: Result<'T, string * string>) : Result<'U, string * string> =
    match result with
    | Ok value -> Ok (f value)
    | Error e -> Error e

let throwError<'T> (name: string, message: string) : 'T = Binding.throwDomException<'T> name message

let private origin () = (world ()).Ctx.LocationComponent 9

// ---- keys (IndexedDB §2.7, §7.1) -------------------------------------------------------------------------

let private isNaN (n: float) = n <> n

/// "Convert a value to a key"; None when the value is not a valid key.
let rec private toKeyWith (value: JsValue) (seen: JsValue list) : W.Key option =
    match JsInterop.valueKind value with
    | 4 ->
        let n = JsInterop.toNumber value
        if isNaN n then None else Some (W.KNumber n)
    | 5 -> Some (W.KString (JsInterop.toString value))
    | 6 ->
        if seen |> List.exists (fun s -> JsInterop.strictEquals s value) then None
        else
            let length = JsInterop.arrayLength value
            let hasOwn = JsInterop.get (JsInterop.get (realm ()).ObjectCtor "prototype") "hasOwnProperty"
            let mutable items = []
            let mutable ok = true
            let mutable i = 0
            while ok && i < length do
                if not (JsInterop.toBoolean (Binding.callWith hasOwn value [ JsInterop.ofInt i ])) then ok <- false
                else
                    match toKeyWith (JsInterop.getIndex value i) (value :: seen) with
                    | Some k -> items <- k :: items
                    | None -> ok <- false
                i <- i + 1
            if ok then Some (W.KArray (List.rev items)) else None
    | 7 ->
        let tag = StructuredClone.objectTag value
        if tag = "Date" then
            let t = JsInterop.toNumber (Binding.callMethod value "getTime" [])
            if isNaN t then None else Some (W.KDate t)
        elif tag = "ArrayBuffer" || List.contains tag StructuredClone.viewTags then
            Files.bufferSourceBytes value |> Option.map W.KBinary
        else None
    | _ -> None

let toKey (value: JsValue) = toKeyWith value []

/// "Convert a key to a value".
let rec ofKey (key: W.Key) : JsValue =
    match key with
    | W.KNumber n -> JsInterop.ofNumber n
    | W.KString s -> JsInterop.ofString s
    | W.KDate t -> Binding.construct (realm ()) (globalNamed "Date") [ JsInterop.ofNumber t ]
    | W.KBinary b -> Files.toArrayBuffer b
    | W.KArray items ->
        let array = JsInterop.newArray 0
        items |> List.iteri (fun i k -> JsInterop.setIndex array i (ofKey k))
        array

let private dataError () = ("DataError", "The parameter is not a valid key.")

let requireKey (value: JsValue) : W.Key =
    match toKey value with
    | Some k -> k
    | None -> throwError (dataError ())

/// "Convert a value to a key range": a range as is, a key as the range of only it; null and
/// undefined the unbounded range unless `nullDisallowed`.
let toRange (value: JsValue) (nullDisallowed: bool) : W.Range =
    match JsInterop.tryShared<KeyRangeState> value with
    | Some r -> r.Range
    | None ->
        if JsInterop.isNullOrUndefined value then
            if nullDisallowed then throwError ("DataError", "No key or key range was given.")
            else W.unbounded
        else W.only (requireKey value)

let newKeyRange (range: W.Range) : KeyRangeState =
    let r = { Range = range }
    Binding.setPrototype (realm ()) (JsInterop.ofShared r) (prototypeNamed "IDBKeyRange")
    r

// ---- key paths (IndexedDB §2.5) -----------------------------------------------------------------------------

/// An identifier character (ASCII letters, `_`, `$`, and every non-ASCII character: ECMAScript
/// IdentifierName, approximated above U+007F).
let private isIdentifierStart (c: char) =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_' || c = '$' || int c > 127
let private isIdentifierPart (c: char) = isIdentifierStart c || (c >= '0' && c <= '9')

let private isIdentifier (id: string) =
    let mutable ok = id.Length > 0 && isIdentifierStart id.[0]
    for i in 1 .. id.Length - 1 do
        if not (isIdentifierPart id.[i]) then ok <- false
    ok

let private validPathString (path: string) =
    path = "" || path.Split([| '.' |]) |> Array.forall isIdentifier

let validKeyPath (path: W.KeyPath) =
    match path with
    | W.NoKeyPath -> true
    | W.PathString s -> validPathString s
    | W.PathList items -> items |> List.forall validPathString

/// A key path as script gives it: null / undefined none, an array a list, anything else a string.
let keyPathOf (value: JsValue) : W.KeyPath =
    if JsInterop.isNullOrUndefined value then W.NoKeyPath
    elif JsInterop.valueKind value = 6 then
        W.PathList [ for i in 0 .. JsInterop.arrayLength value - 1 -> JsInterop.toString (JsInterop.getIndex value i) ]
    else W.PathString (JsInterop.toString value)

let keyPathValue (path: W.KeyPath) : JsValue =
    match path with
    | W.NoKeyPath -> JsInterop.nullValue ()
    | W.PathString s -> JsInterop.ofString s
    | W.PathList items ->
        let array = JsInterop.newArray 0
        items |> List.iteri (fun i s -> JsInterop.setIndex array i (JsInterop.ofString s))
        array

let private hasOwn (value: JsValue) (name: string) =
    let fn = JsInterop.get (JsInterop.get (realm ()).ObjectCtor "prototype") "hasOwnProperty"
    JsInterop.toBoolean (Binding.callWith fn value [ JsInterop.ofString name ])

/// "Evaluate a key path on a value" for one string path; None on failure.
let private evaluatePathString (value: JsValue) (path: string) : JsValue option =
    if path = "" then Some value
    else
        let mutable cursor = Some value
        for id in path.Split([| '.' |]) do
            match cursor with
            | None -> ()
            | Some v ->
                let kind = JsInterop.valueKind v
                if kind = 5 && id = "length" then cursor <- Some (JsInterop.ofInt (JsInterop.toString v).Length)
                elif kind = 6 && id = "length" then cursor <- Some (JsInterop.ofInt (JsInterop.arrayLength v))
                elif kind < 6 then cursor <- None
                else
                    match Files.tryBlob v with
                    | Some blob when id = "size" -> cursor <- Some (JsInterop.ofInt blob.Bytes.Length)
                    | Some blob when id = "type" -> cursor <- Some (JsInterop.ofString blob.Type)
                    | Some blob when blob.IsFile && id = "name" -> cursor <- Some (JsInterop.ofString blob.Name)
                    | Some blob when blob.IsFile && id = "lastModified" -> cursor <- Some (JsInterop.ofNumber (float blob.LastModified))
                    | _ -> cursor <- if hasOwn v id then Some (JsInterop.get v id) else None
        cursor

/// "Extract a key from a value using a key path": Ok None when the path finds nothing, Error
/// when it finds something that is not a key.
let private extractKey (value: JsValue) (path: W.KeyPath) : Result<W.Key option, unit> =
    match path with
    | W.NoKeyPath -> Ok None
    | W.PathString s ->
        match evaluatePathString value s with
        | None -> Ok None
        | Some v -> match toKey v with Some k -> Ok (Some k) | None -> Error ()
    | W.PathList items ->
        let parts = items |> List.map (evaluatePathString value)
        if parts |> List.exists Option.isNone then Ok None
        else
            let keys = parts |> List.map (fun p -> toKey p.Value)
            if keys |> List.exists Option.isNone then Error ()
            else Ok (Some (W.KArray (keys |> List.map Option.get)))

/// "Check that a key could be injected into a value".
let private canInject (value: JsValue) (path: string) =
    let ids = path.Split([| '.' |])
    let mutable cursor = value
    let mutable ok = true
    let mutable i = 0
    while ok && i < ids.Length do
        if JsInterop.valueKind cursor < 6 then ok <- false
        elif i < ids.Length - 1 && hasOwn cursor ids.[i] then cursor <- JsInterop.get cursor ids.[i]
        elif i < ids.Length - 1 then i <- ids.Length
        i <- i + 1
    ok

/// "Inject a key into a value using a key path".
let private inject (value: JsValue) (path: string) (key: W.Key) =
    let ids = path.Split([| '.' |])
    let mutable cursor = value
    for i in 0 .. ids.Length - 2 do
        if not (hasOwn cursor ids.[i]) then JsInterop.set cursor ids.[i] (JsInterop.newObject ())
        cursor <- JsInterop.get cursor ids.[i]
    JsInterop.set cursor ids.[ids.Length - 1] (ofKey key)

// ---- string lists ----------------------------------------------------------------------------------------------

/// A DOMStringList of the names, sorted (a snapshot: it does not change).
let stringList (items: string list) : JsValue =
    let state = { Items = items }
    let value = JsInterop.ofShared state
    Binding.setPrototype (realm ()) value (prototypeNamed "DOMStringList")
    items |> List.iteri (fun i s -> Binding.defineValue (realm ()) value (i.ToString()) (JsInterop.ofString s) false true false)
    value

let private sortedNames (stores: W.StoreSchema list) =
    stores |> List.map (fun s -> s.Name) |> List.sortWith (fun a b -> W.compareKeys (W.KString a) (W.KString b))

// ---- requests and transactions ------------------------------------------------------------------------------

let private newRequest (source: JsValue) (tx: TxState option) : RequestState =
    let request = { Source = source; Transaction = tx; Done = false; Result = undefinedValue (); Error = undefinedValue ()
                    IsOpenRequest = false; OpenName = ""; OpenVersion = 0.0; IsDelete = false }
    Binding.setPrototype (realm ()) (JsInterop.ofShared request) (prototypeNamed "IDBRequest")
    request

let isActive (tx: TxState) = tx.Active && tx.Phase < 2 && not tx.CommitRequested

let private removeTransaction (tx: TxState) =
    let f = tx.Db.Factory
    f.Transactions <- f.Transactions |> List.filter (fun t -> not (obj.ReferenceEquals(t, tx)))

let private hasUnfinished (db: DatabaseState) =
    db.Factory.Transactions |> List.exists (fun t -> obj.ReferenceEquals(t.Db, db))

let rec schedulePump (tx: TxState) =
    if not tx.PumpQueued && tx.Phase < 2 then
        tx.PumpQueued <- true
        queueTask (fun () ->
            tx.PumpQueued <- false
            pump tx)

/// Starts every waiting transaction no earlier unfinished transaction of its database holds back.
and private startTransactions (f: FactoryState) =
    let mutable busy = []
    for tx in f.Transactions do
        let name = tx.Db.Name
        if not (List.contains name busy) then
            if tx.Phase = 0 then
                let started =
                    host (fun w ->
                        w.Byte W.OpBegin
                        VmWire.writeInt w tx.Db.Connection
                        w.Byte tx.Mode
                        VmWire.writeInt w (List.length tx.Scope)
                        for s in tx.Scope do VmWire.writeString w s
                        VmWire.writeFloat w 0.0) VmWire.readInt
                match started with
                | Ok id ->
                    tx.HostId <- id
                    tx.Phase <- 1
                    schedulePump tx
                | Error e -> abortTransaction tx (domException (fst e) (snd e))
        busy <- name :: busy

/// Runs the transaction's next request, or commits it when it is inactive with none left.
and private pump (tx: TxState) =
    if tx.Phase = 1 then
        if tx.Active then schedulePump tx
        else
            if tx.Pending.IsEmpty then
                tx.Pending <- List.rev tx.Back
                tx.Back <- []
            let run (operation: unit -> Outcome) =
                try operation ()
                with ex -> Error ("UnknownError", ex.Message)
            match tx.Pending with
            | (None, operation) :: rest ->
                tx.Pending <- rest
                match run operation with
                | Ok _ -> schedulePump tx
                | Error (name, message) -> abortTransaction tx (domException name message)
            | (Some request, operation) :: rest ->
                tx.Pending <- rest
                let outcome = run operation
                request.Done <- true
                match outcome with
                | Ok result ->
                    request.Result <- result
                    request.Error <- undefinedValue ()
                    tx.Active <- true
                    fire (JsInterop.ofShared request) "success" false false |> ignore
                    tx.Active <- false
                | Error (name, message) ->
                    request.Result <- undefinedValue ()
                    request.Error <- domException name message
                    tx.Active <- true
                    let notCanceled = fire (JsInterop.ofShared request) "error" true true
                    tx.Active <- false
                    if notCanceled && tx.Phase = 1 then abortTransaction tx request.Error
                schedulePump tx
            | [] -> commitTransaction tx

and private commitTransaction (tx: TxState) =
    match hostUnit (fun w -> w.Byte W.OpCommit; VmWire.writeInt w tx.HostId) with
    | Error (name, message) ->
        tx.HostId <- 0
        abortTransaction tx (domException name message)
    | Ok () ->
        tx.Phase <- 2
        tx.Active <- false
        removeTransaction tx
        fire (JsInterop.ofShared tx) "complete" false false |> ignore
        match tx.OpenRequest with
        | Some request -> upgradeFinished tx request
        | None -> ()
        afterTransaction tx.Db

/// "Abort a transaction" with the error (null for an abort script asked for).
and abortTransaction (tx: TxState) (error: JsValue) =
    if tx.Phase < 2 then
        if tx.Phase = 1 && tx.HostId > 0 then
            hostUnit (fun w -> w.Byte W.OpAbort; VmWire.writeInt w tx.HostId) |> ignore
        tx.Phase <- 2
        tx.Active <- false
        tx.Error <- error
        let db = tx.Db
        if tx.Mode = W.ModeVersionChange then
            db.Version <- tx.OldVersion
            db.Stores <- tx.OldStores
            for (_, store) in tx.StoreObjects do
                store.Schema <- store.Original
                store.Deleted <- not (tx.OldStores |> List.exists (fun s -> obj.ReferenceEquals(s, store.Original)))
        let pending = (tx.Pending @ List.rev tx.Back) |> List.choose fst
        tx.Pending <- []
        tx.Back <- []
        removeTransaction tx
        queueTask (fun () ->
            for request in pending do
                request.Done <- true
                request.Result <- undefinedValue ()
                request.Error <- domException "AbortError" "The transaction was aborted."
                fire (JsInterop.ofShared request) "error" true true |> ignore
            fire (JsInterop.ofShared tx) "abort" true false |> ignore
            match tx.OpenRequest with
            | Some request -> upgradeAborted tx request
            | None -> ()
            afterTransaction db)

and private afterTransaction (db: DatabaseState) =
    closeIfDone db
    startTransactions db.Factory

/// A connection whose close is pending closes once its transactions have finished.
and closeIfDone (db: DatabaseState) =
    if db.ClosePending && not db.Closed && not (hasUnfinished db) then
        db.Closed <- true
        hostUnit (fun w -> w.Byte W.OpClose; VmWire.writeInt w db.Connection) |> ignore
        let f = db.Factory
        f.Connections <- f.Connections |> List.filter (fun c -> not (obj.ReferenceEquals(c, db)))
        resumeWaiting f

/// A running open or delete waiting for connections to close tries again.
and private resumeWaiting (f: FactoryState) =
    match f.Waiting with
    | Some proceed ->
        if proceed () then f.Waiting <- None
    | None -> ()

and private upgradeFinished (tx: TxState) (request: RequestState) =
    let db = tx.Db
    db.Upgrade <- None
    request.Transaction <- None
    if db.ClosePending then
        request.Result <- undefinedValue ()
        request.Error <- domException "AbortError" "The connection was closed before the upgrade finished."
        fire (JsInterop.ofShared request) "error" true true |> ignore
    else
        fire (JsInterop.ofShared request) "success" false false |> ignore
    openFinished db.Factory

and private upgradeAborted (tx: TxState) (request: RequestState) =
    let db = tx.Db
    db.Upgrade <- None
    request.Transaction <- None
    db.ClosePending <- true
    closeIfDone db
    request.Result <- undefinedValue ()
    request.Error <- domException "AbortError" "The upgrade transaction was aborted."
    fire (JsInterop.ofShared request) "error" true true |> ignore
    openFinished db.Factory

and private openFinished (f: FactoryState) =
    f.OpenRunning <- false
    runOpenQueue f

and runOpenQueue (f: FactoryState) =
    if not f.OpenRunning then
        match f.OpenQueue with
        | request :: rest ->
            f.OpenQueue <- rest
            f.OpenRunning <- true
            queueTask (fun () -> if request.IsDelete then runDelete f request else runOpen f request)
        | [] -> ()

/// Fires versionchange at the other connections of the database, then runs `proceed` once they
/// have all closed (firing blocked at the request while some remain).
and private whenOthersClosed (f: FactoryState) (request: RequestState) (name: string) (except: DatabaseState option)
                             (oldVersion: float) (newVersion: float option) (proceed: unit -> unit) =
    let others () =
        f.Connections |> List.filter (fun c ->
            c.Name = name && not c.Closed && (match except with Some e -> not (obj.ReferenceEquals(c, e)) | None -> true))
    for other in others () do
        if not other.ClosePending then fireVersionChange (JsInterop.ofShared other) "versionchange" other.Version newVersion
    if (others ()).IsEmpty then proceed ()
    else
        fireVersionChange (JsInterop.ofShared request) "blocked" oldVersion newVersion
        f.Waiting <- Some (fun () ->
            if (others ()).IsEmpty then
                queueTask proceed
                true
            else false)

and private requestFailed (f: FactoryState) (request: RequestState) (name: string) (message: string) =
    request.Done <- true
    request.Result <- undefinedValue ()
    request.Error <- domException name message
    fire (JsInterop.ofShared request) "error" true true |> ignore
    openFinished f

and private runOpen (f: FactoryState) (request: RequestState) =
    let origin = origin ()
    let opened =
        host (fun w -> w.Byte W.OpOpen; VmWire.writeString w origin; VmWire.writeString w request.OpenName) (fun r ->
            let connection = VmWire.readInt r
            let version = VmWire.readFloat r
            let n = VmWire.readInt r
            let stores = [ for _ in 1 .. n -> W.readSchema r ]
            connection, version, stores)
    match opened with
    | Error (name, message) -> requestFailed f request name message
    | Ok (connection, version, stores) ->
        let requested =
            if request.OpenVersion > 0.0 then request.OpenVersion
            elif version = 0.0 then 1.0
            else version
        if requested < version then
            hostUnit (fun w -> w.Byte W.OpClose; VmWire.writeInt w connection) |> ignore
            requestFailed f request "VersionError"
                ("The requested version (" + string requested + ") is less than the existing version (" + string version + ").")
        else
            let db = { Factory = f; Name = request.OpenName; Connection = connection; Version = version; Stores = stores
                       ClosePending = false; Closed = false; Upgrade = None }
            Binding.setPrototype (realm ()) (JsInterop.ofShared db) (prototypeNamed "IDBDatabase")
            f.Connections <- f.Connections @ [ db ]
            if requested = version then
                request.Done <- true
                request.Result <- JsInterop.ofShared db
                fire (JsInterop.ofShared request) "success" false false |> ignore
                openFinished f
            else
                whenOthersClosed f request db.Name (Some db) version (Some requested) (fun () ->
                    if db.ClosePending then
                        db.Closed <- true
                        hostUnit (fun w -> w.Byte W.OpClose; VmWire.writeInt w connection) |> ignore
                        f.Connections <- f.Connections |> List.filter (fun c -> not (obj.ReferenceEquals(c, db)))
                        requestFailed f request "AbortError" "The connection was closed."
                    else runUpgrade f request db version requested)

and private runUpgrade (f: FactoryState) (request: RequestState) (db: DatabaseState) (oldVersion: float) (newVersion: float) =
    let begun =
        host (fun w ->
            w.Byte W.OpBegin
            VmWire.writeInt w db.Connection
            w.Byte W.ModeVersionChange
            VmWire.writeInt w 0
            VmWire.writeFloat w newVersion) VmWire.readInt
    match begun with
    | Error (name, message) ->
        db.ClosePending <- true
        closeIfDone db
        requestFailed f request name message
    | Ok id ->
        let tx = { Db = db; Mode = W.ModeVersionChange; Scope = []; HostId = id; Phase = 1; Active = false
                   CommitRequested = false; Pending = []; Back = []; PumpQueued = false; Error = JsInterop.nullValue ()
                   StoreObjects = []; OpenRequest = Some request; OldVersion = oldVersion; OldStores = db.Stores }
        Binding.setPrototype (realm ()) (JsInterop.ofShared tx) (prototypeNamed "IDBTransaction")
        f.Transactions <- f.Transactions @ [ tx ]
        db.Version <- newVersion
        db.Upgrade <- Some tx
        request.Done <- true
        request.Result <- JsInterop.ofShared db
        request.Transaction <- Some tx
        tx.Active <- true
        fireVersionChange (JsInterop.ofShared request) "upgradeneeded" oldVersion (Some newVersion)
        tx.Active <- false
        schedulePump tx

and private runDelete (f: FactoryState) (request: RequestState) =
    let origin = origin ()
    let version =
        f.Connections |> List.tryFind (fun c -> c.Name = request.OpenName && not c.Closed)
        |> Option.map (fun c -> c.Version) |> Option.defaultValue 0.0
    whenOthersClosed f request request.OpenName None version None (fun () ->
        let deleted =
            host (fun w -> w.Byte W.OpDeleteDatabase; VmWire.writeString w origin; VmWire.writeString w request.OpenName)
                VmWire.readFloat
        match deleted with
        | Error (name, message) -> requestFailed f request name message
        | Ok oldVersion ->
            request.Done <- true
            request.Result <- undefinedValue ()
            fireVersionChange (JsInterop.ofShared request) "success" oldVersion None
            openFinished f)

/// Schema changes are visible to script synchronously but apply to the host
/// snapshot in request order, including writes queued before createIndex.
let private queueSchema (tx: TxState) (operation: unit -> Result<unit, string * string>) =
    tx.Back <- (None, (fun () -> operation () |> mapOk undefinedValue)) :: tx.Back
    schedulePump tx

/// Queues a request of the transaction: `operation` runs in a later task, in order.
let queueRequest (tx: TxState) (source: JsValue) (operation: unit -> Outcome) : JsValue =
    let request = newRequest source (Some tx)
    tx.Back <- (Some request, operation) :: tx.Back
    schedulePump tx
    JsInterop.ofShared request

/// Queues a request again (a cursor's continue / advance): the same request object.
let requeue (tx: TxState) (request: RequestState) (operation: unit -> Outcome) =
    request.Done <- false
    tx.Back <- (Some request, operation) :: tx.Back
    schedulePump tx

/// A new transaction: active until the task that made it ends.
let newTransaction (db: DatabaseState) (scope: string list) (mode: int) : TxState =
    let tx = { Db = db; Mode = mode; Scope = scope; HostId = 0; Phase = 0; Active = true; CommitRequested = false
               Pending = []; Back = []; PumpQueued = false; Error = JsInterop.nullValue (); StoreObjects = []
               OpenRequest = None; OldVersion = 0.0; OldStores = [] }
    Binding.setPrototype (realm ()) (JsInterop.ofShared tx) (prototypeNamed "IDBTransaction")
    let f = db.Factory
    f.Transactions <- f.Transactions @ [ tx ]
    queueTask (fun () -> tx.Active <- false)
    startTransactions f
    tx

/// The transaction's IDBObjectStore for the store ([SameObject] per transaction).
let storeObject (tx: TxState) (schema: W.StoreSchema) : StoreState =
    match tx.StoreObjects |> List.tryFind (fun (n, s) -> n = schema.Name && not s.Deleted) with
    | Some (_, s) -> s
    | None ->
        let s = { Tx = tx; Schema = schema; Original = schema; Deleted = false; IndexObjects = [] }
        Binding.setPrototype (realm ()) (JsInterop.ofShared s) (prototypeNamed "IDBObjectStore")
        tx.StoreObjects <- tx.StoreObjects @ [ (schema.Name, s) ]
        s

/// Opens a connection (IDBFactory.open) or deletes a database (deleteDatabase): the request.
let openRequest (name: string) (version: float) (isDelete: bool) : RequestState =
    let f = factory ()
    let request = { Source = JsInterop.nullValue (); Transaction = None; Done = false; Result = undefinedValue ()
                    Error = undefinedValue (); IsOpenRequest = true; OpenName = name; OpenVersion = version; IsDelete = isDelete }
    Binding.setPrototype (realm ()) (JsInterop.ofShared request) (prototypeNamed "IDBOpenDBRequest")
    let o = origin ()
    if o = "" || o = "null" then
        throwError ("SecurityError", "Access to IndexedDB is denied for an opaque origin.")
    f.OpenQueue <- f.OpenQueue @ [ request ]
    runOpenQueue f
    request

/// IDBFactory.databases(): the names and versions of the origin's databases.
let databases () : Result<(string * float) list, string * string> =
    let o = origin ()
    host (fun w -> w.Byte W.OpDatabases; VmWire.writeString w o) (fun r ->
        let n = VmWire.readInt r
        [ for _ in 1 .. n -> (let name = VmWire.readString r in name, VmWire.readFloat r) ])

let sortedStoreNames (stores: W.StoreSchema list) = sortedNames stores

// ---- object store operations ---------------------------------------------------------------------------------

/// The checks every object store method makes first.
let checkStore (store: StoreState) (write: bool) =
    if store.Deleted then throwError ("InvalidStateError", "The object store has been deleted.")
    if not (isActive store.Tx) then throwError ("TransactionInactiveError", "The transaction is not active.")
    if write && store.Tx.Mode = W.ModeReadOnly then throwError ("ReadOnlyError", "The transaction is read-only.")

let private storeName (store: StoreState) = store.Schema.Name

/// The host deduplicates multiEntry keys using the same ordering as its tree.
let private extractIndexKeys (value: JsValue) (schema: W.IndexSchema) : W.Key list =
    match schema.KeyPath with
    | W.PathString path when schema.MultiEntry ->
        match evaluatePathString value path with
        | Some arr when JsInterop.valueKind arr = 6 ->
            let mutable keys = []
            for i in 0 .. JsInterop.arrayLength arr - 1 do
                match toKey (JsInterop.getIndex arr i) with
                | Some k -> keys <- k :: keys
                | None -> ()
            keys
        | Some v -> match toKey v with Some k -> [ k ] | None -> []
        | None -> []
    | path ->
        match extractKey value path with
        | Ok (Some k) -> [ k ]
        | _ -> []

let private writeKeys (w: VmWire.Writer) (keys: W.Key list) =
    VmWire.writeInt w (List.length keys)
    for k in keys do W.writeKey w k

/// Capture the schema at enqueue time. A later createIndex backfills this write.
let private putFrom (store: StoreState) (source: JsValue) (value: JsValue) (keyValue: JsValue)
                    (noOverwrite: bool) (cursorKey: W.Key option) : JsValue =
    checkStore store true
    let schema = store.Schema
    let explicitKey = not (Binding.isUndefined keyValue)
    if explicitKey && schema.KeyPath <> W.NoKeyPath then
        throwError ("DataError", "The object store uses in-line keys and the key parameter was provided.")
    if not explicitKey && schema.KeyPath = W.NoKeyPath && not schema.AutoIncrement then
        throwError ("DataError", "The object store uses out-of-line keys and has no key generator and the key parameter was not provided.")
    let key = if explicitKey then Some (requireKey keyValue) else None
    // The clone is made now, while the transaction is (as far as script can see) inactive.
    let tx = store.Tx
    tx.Active <- false
    let bytes =
        try StructuredClone.serializeForStorage value
        finally tx.Active <- true
    let clone =
        if schema.KeyPath = W.NoKeyPath && schema.Indexes.IsEmpty then undefinedValue ()
        else StructuredClone.deserialize bytes
    let inlineKey, needsGenerated =
        match schema.KeyPath with
        | W.NoKeyPath -> key, false
        | path ->
            match extractKey clone path with
            | Ok (Some k) when cursorKey.IsSome && W.compareKeys k cursorKey.Value <> 0 ->
                throwError ("DataError", "The value's key differs from the cursor's primary key.")
            | Ok None when cursorKey.IsSome -> throwError ("DataError", "The value has no primary key.")
            | Error () -> throwError ("DataError", "Evaluating the object store's key path yielded a value that is not a valid key.")
            | Ok (Some k) -> Some k, false
            | Ok None ->
                if not schema.AutoIncrement then
                    throwError ("DataError", "Evaluating the object store's key path did not yield a value.")
                match path with
                | W.PathString s when canInject clone s -> None, true
                | _ -> throwError ("DataError", "A generated key could not be inserted into the value.")
    let name = storeName store
    queueRequest tx source (fun () ->
        let finalKey, finalBytes =
            if needsGenerated then
                match host (fun w -> w.Byte W.OpGenerateKey; VmWire.writeInt w tx.HostId; VmWire.writeString w name) W.readKey with
                | Error e -> None, Error e
                | Ok generated ->
                    match schema.KeyPath with
                    | W.PathString s -> inject clone s generated
                    | _ -> ()
                    Some generated, Ok (StructuredClone.serializeForStorage clone)
            else inlineKey, Ok bytes
        match finalBytes with
        | Error e -> Error e
        | Ok valueBytes ->
            let indexes = schema.Indexes |> List.map (fun i -> i.Name, extractIndexKeys clone i)
            host (fun w ->
                w.Byte W.OpPut
                VmWire.writeInt w tx.HostId
                VmWire.writeString w name
                W.writeKeyOption w finalKey
                W.writeByteArray w valueBytes
                VmWire.writeBool w noOverwrite
                VmWire.writeInt w (List.length indexes)
                for name, keys in indexes do
                    VmWire.writeString w name
                    writeKeys w keys) W.readKey
            |> mapOk ofKey)

let putValue (store: StoreState) (value: JsValue) (keyValue: JsValue) (noOverwrite: bool) : JsValue =
    putFrom store (JsInterop.ofShared store) value keyValue noOverwrite None

let private readRecords (r: VmWire.Reader) (what: int) =
    let n = VmWire.readInt r
    [ for _ in 1 .. n ->
        let key = if what <> W.WhatValues then Some (W.readKey r) else None
        let value = if what <> W.WhatKeys then Some (W.readByteArray r) else None
        key, value ]

let private getAllHost (store: StoreState) (range: W.Range) (count: int) (what: int) =
    let tx = store.Tx
    host (fun w ->
        w.Byte W.OpGetAll
        VmWire.writeInt w tx.HostId
        VmWire.writeString w (storeName store)
        W.writeRange w range
        VmWire.writeInt w count
        w.Byte what) (fun r -> readRecords r what)

/// get() / getKey().
let getOne (store: StoreState) (query: JsValue) (keyOnly: bool) : JsValue =
    checkStore store false
    let range = toRange query true
    queueRequest store.Tx (JsInterop.ofShared store) (fun () ->
        getAllHost store range 1 (if keyOnly then W.WhatKeys else W.WhatValues)
        |> mapOk (fun records ->
            match records with
            | (key, value) :: _ ->
                if keyOnly then ofKey key.Value else StructuredClone.deserialize value.Value
            | [] -> undefinedValue ()))

/// getAll() / getAllKeys(); queryOrOptions may be an IDBGetAllOptions dictionary.
let getMany (store: StoreState) (queryOrOptions: JsValue) (count: int64 option) (keyOnly: bool) : JsValue =
    checkStore store false
    let isOptions =
        JsInterop.valueKind queryOrOptions = 7
        && (JsInterop.tryShared<KeyRangeState> queryOrOptions).IsNone
        && (toKey queryOrOptions).IsNone
    let query, count =
        if isOptions then
            let c = JsInterop.get queryOrOptions "count"
            JsInterop.get queryOrOptions "query",
            (if Binding.isUndefined c then None else Some (Binding.toUnsignedLong c))
        else queryOrOptions, count
    let range = toRange query false
    let limit = match count with Some c when c > 0L && c < 2147483647L -> int c | _ -> 0
    queueRequest store.Tx (JsInterop.ofShared store) (fun () ->
        getAllHost store range limit (if keyOnly then W.WhatKeys else W.WhatValues)
        |> mapOk (fun records ->
            let array = JsInterop.newArray 0
            records |> List.iteri (fun i (key, value) ->
                JsInterop.setIndex array i (if keyOnly then ofKey key.Value else StructuredClone.deserialize value.Value))
            array))

let countRecords (store: StoreState) (query: JsValue) : JsValue =
    checkStore store false
    let range = toRange query false
    let tx = store.Tx
    queueRequest tx (JsInterop.ofShared store) (fun () ->
        host (fun w ->
            w.Byte W.OpCount
            VmWire.writeInt w tx.HostId
            VmWire.writeString w (storeName store)
            W.writeRange w range) VmWire.readInt
        |> mapOk JsInterop.ofInt)

let private deleteFrom (store: StoreState) (source: JsValue) (range: W.Range) =
    let tx = store.Tx
    queueRequest tx source (fun () ->
        hostUnit (fun w ->
            w.Byte W.OpDelete
            VmWire.writeInt w tx.HostId
            VmWire.writeString w (storeName store)
            W.writeRange w range)
        |> mapOk (fun () -> undefinedValue ()))

let deleteRecords (store: StoreState) (query: JsValue) : JsValue =
    checkStore store true
    deleteFrom store (JsInterop.ofShared store) (toRange query true)

let clearStore (store: StoreState) : JsValue =
    checkStore store true
    let tx = store.Tx
    queueRequest tx (JsInterop.ofShared store) (fun () ->
        hostUnit (fun w -> w.Byte W.OpClear; VmWire.writeInt w tx.HostId; VmWire.writeString w (storeName store))
        |> mapOk (fun () -> undefinedValue ()))

// ---- cursors -------------------------------------------------------------------------------------------------

let private indexDeleted (idx: IndexState) =
    not (idx.Store.Schema.Indexes |> List.exists (fun i -> obj.ReferenceEquals(i, idx.Schema)))

let private writeDirection (w: VmWire.Writer) (direction: string) =
    w.Byte (if direction = "prev" || direction = "prevunique" then W.DirPrev else W.DirNext)
    VmWire.writeBool w (direction = "nextunique" || direction = "prevunique")

/// Seek afresh on each request so intervening writes are visible. Advance
/// skips on the host, returning just the destination record.
let private cursorStep (cursor: CursorState) (target: W.Key option) (primary: W.Key option) (steps: int) : Outcome =
    let store = cursor.Store
    host (fun w ->
        w.Byte W.OpCursor
        VmWire.writeInt w store.Tx.HostId
        VmWire.writeString w (storeName store)
        VmWire.writeBool w cursor.Index.IsSome
        match cursor.Index with Some i -> VmWire.writeString w i.Schema.Name | None -> ()
        W.writeRange w cursor.Range
        writeDirection w cursor.Direction
        VmWire.writeBool w cursor.KeyOnly
        VmWire.writeInt w steps
        W.writeKeyOption w cursor.Key
        W.writeKeyOption w (if cursor.Index.IsSome then cursor.PrimaryKey else None)
        W.writeKeyOption w target
        W.writeKeyOption w primary) (fun r ->
        cursor.GotValue <- VmWire.readBool r
        if cursor.GotValue then
            cursor.Key <- Some (W.readKey r)
            cursor.PrimaryKey <- if cursor.Index.IsSome then Some (W.readKey r) else cursor.Key
            cursor.Value <- if cursor.KeyOnly then undefinedValue () else StructuredClone.deserialize (W.readByteArray r)
            JsInterop.ofShared cursor
        else
            cursor.Key <- None
            cursor.PrimaryKey <- None
            cursor.Value <- undefinedValue ()
            JsInterop.nullValue ())

let private directionOf (value: JsValue) =
    let d = if Binding.isUndefined value then "next" else JsInterop.toString value
    if d = "next" || d = "nextunique" || d = "prev" || d = "prevunique" then d
    else Binding.typeError<string> ("The provided value '" + d + "' is not a valid enum value of type IDBCursorDirection.")

/// openCursor() / openKeyCursor().
let private openCursorFrom (store: StoreState) (index: IndexState option) (query: JsValue) (direction: JsValue) (keyOnly: bool) =
    let direction = directionOf direction
    let range = toRange query false
    let tx = store.Tx
    let source = match index with Some i -> JsInterop.ofShared i | None -> JsInterop.ofShared store
    let request = newRequest source (Some tx)
    let cursor = { Request = request; Store = store; Direction = direction; Range = range; KeyOnly = keyOnly
                   Index = index; Key = None; PrimaryKey = None; Value = undefinedValue (); GotValue = false }
    Binding.setPrototype (realm ()) (JsInterop.ofShared cursor)
        (prototypeNamed (if keyOnly then "IDBCursor" else "IDBCursorWithValue"))
    requeue tx request (fun () -> cursorStep cursor None None 1)
    JsInterop.ofShared request

let openCursor (store: StoreState) (query: JsValue) (direction: JsValue) (keyOnly: bool) : JsValue =
    checkStore store false
    openCursorFrom store None query direction keyOnly

let private checkCursor (cursor: CursorState) =
    let tx = cursor.Store.Tx
    if not (isActive tx) then throwError ("TransactionInactiveError", "The transaction is not active.")
    if cursor.Store.Deleted || (cursor.Index.IsSome && indexDeleted cursor.Index.Value) then
        throwError ("InvalidStateError", "The cursor's source has been deleted.")
    if not cursor.GotValue then throwError ("InvalidStateError", "The cursor is being iterated or has iterated past its end.")

let cursorContinue (cursor: CursorState) (key: JsValue) =
    checkCursor cursor
    let target =
        if Binding.isUndefined key then None
        else
            let k = requireKey key
            let c = W.compareKeys k cursor.Key.Value
            let forward = not (cursor.Direction.StartsWith("prev", System.StringComparison.Ordinal))
            if (forward && c <= 0) || (not forward && c >= 0) then
                throwError ("DataError", "The key is not past the cursor's position in its direction.")
            Some k
    cursor.GotValue <- false
    requeue cursor.Store.Tx cursor.Request (fun () -> cursorStep cursor target None 1)

let cursorContinuePrimaryKey (cursor: CursorState) (key: JsValue) (primary: JsValue) =
    checkCursor cursor
    if cursor.Index.IsNone || (cursor.Direction <> "next" && cursor.Direction <> "prev") then
        throwError ("InvalidAccessError", "Expected a non-unique index cursor.")
    let k = requireKey key
    let pk = requireKey primary
    let c = W.compareKeys k cursor.Key.Value
    let order = if c = 0 then W.compareKeys pk cursor.PrimaryKey.Value else c
    if (if cursor.Direction = "next" then order <= 0 else order >= 0) then
        throwError ("DataError", "The key pair is not past the cursor's position.")
    cursor.GotValue <- false
    requeue cursor.Store.Tx cursor.Request (fun () -> cursorStep cursor (Some k) (Some pk) 1)

let cursorAdvance (cursor: CursorState) (count: int64) =
    if count <= 0L then Binding.typeError<unit> "The count must be greater than zero."
    checkCursor cursor
    cursor.GotValue <- false
    requeue cursor.Store.Tx cursor.Request (fun () -> cursorStep cursor None None (int (min count 2147483647L)))

let cursorUpdate (cursor: CursorState) (value: JsValue) : JsValue =
    checkCursor cursor
    let store = cursor.Store
    if store.Tx.Mode = W.ModeReadOnly then throwError ("ReadOnlyError", "The transaction is read-only.")
    if cursor.KeyOnly then throwError ("InvalidStateError", "The cursor is a key cursor.")
    let key = if store.Schema.KeyPath = W.NoKeyPath then ofKey cursor.PrimaryKey.Value else undefinedValue ()
    putFrom store (JsInterop.ofShared cursor) value key false cursor.PrimaryKey

let cursorDelete (cursor: CursorState) : JsValue =
    checkCursor cursor
    let store = cursor.Store
    if store.Tx.Mode = W.ModeReadOnly then throwError ("ReadOnlyError", "The transaction is read-only.")
    if cursor.KeyOnly then throwError ("InvalidStateError", "The cursor is a key cursor.")
    deleteFrom store (JsInterop.ofShared cursor) (W.only cursor.PrimaryKey.Value)

// ---- indexes (IndexedDB §4.6) ---------------------------------------------------------------------------------

let private setIndexes (store: StoreState) (indexes: W.IndexSchema list) =
    let db = store.Tx.Db
    store.Schema <- { store.Schema with Indexes = indexes }
    db.Stores <- db.Stores |> List.map (fun s -> if s.Name = store.Schema.Name then store.Schema else s)

let private makeIndexObject (store: StoreState) (schema: W.IndexSchema) : IndexState =
    match store.IndexObjects |> List.tryFind (fun i -> obj.ReferenceEquals(i.Schema, schema)) with
    | Some idx -> idx
    | None ->
        let idx = { Store = store; Schema = schema }
        Binding.setPrototype (realm ()) (JsInterop.ofShared idx) (prototypeNamed "IDBIndex")
        store.IndexObjects <- idx :: store.IndexObjects
        idx

let storeIndexNames (store: StoreState) : string list =
    store.Schema.Indexes
    |> List.map (fun idx -> idx.Name)
    |> List.sortWith (fun a b -> W.compareKeys (W.KString a) (W.KString b))

let createIndex (store: StoreState) (name: string) (keyPathVal: JsValue) (options: JsValue) : IndexState =
    let tx = store.Tx
    if tx.Mode <> W.ModeVersionChange then
        throwError ("InvalidStateError", "Indexes can only be created during a version change transaction.")
    if store.Deleted then throwError ("InvalidStateError", "The object store has been deleted.")
    if not (isActive tx) then throwError ("TransactionInactiveError", "The transaction is not active.")
    let existing = store.Schema.Indexes
    if existing |> List.exists (fun i -> i.Name = name) then
        throwError ("ConstraintError", "An index with the specified name already exists.")
    let path =
        if JsInterop.valueKind keyPathVal = 6 then keyPathOf keyPathVal
        else W.PathString (Binding.toDOMString keyPathVal)
    if not (validKeyPath path) then
        throwError ("SyntaxError", "The keyPath parameter is not a valid key path.")
    let multiEntry, unique =
        if isObject options then
            JsInterop.toBoolean (JsInterop.get options "multiEntry"),
            JsInterop.toBoolean (JsInterop.get options "unique")
        else false, false
    if multiEntry then
        match path with
        | W.PathList _ -> throwError ("InvalidAccessError", "The multiEntry option cannot be set when keyPath is an array.")
        | _ -> ()
    let schema : W.IndexSchema = { Name = name; KeyPath = path; MultiEntry = multiEntry; Unique = unique }
    setIndexes store (schema :: existing)
    // Values are opaque to storage. Extract once during the upgrade; subsequent
    // writes supply their own keys, and reads never have to deserialize a scan.
    queueSchema tx (fun () ->
        match getAllHost store W.unbounded 0 W.WhatRecords with
        | Error e -> Error e
        | Ok records ->
            let mutable rows = []
            for pk, bytes in records do
                let keys = extractIndexKeys (StructuredClone.deserialize bytes.Value) schema
                if not keys.IsEmpty then rows <- (pk.Value, keys) :: rows
            hostUnit (fun w ->
                w.Byte W.OpCreateIndex
                VmWire.writeInt w tx.HostId
                VmWire.writeString w (storeName store)
                W.writeIndex w schema
                VmWire.writeInt w (List.length rows)
                for pk, keys in rows do
                    W.writeKey w pk
                    writeKeys w keys))
    makeIndexObject store schema

let deleteIndex (store: StoreState) (name: string) =
    let tx = store.Tx
    if tx.Mode <> W.ModeVersionChange then
        throwError ("InvalidStateError", "Indexes can only be deleted during a version change transaction.")
    if store.Deleted then throwError ("InvalidStateError", "The object store has been deleted.")
    if not (isActive tx) then throwError ("TransactionInactiveError", "The transaction is not active.")
    let existing = store.Schema.Indexes
    if not (existing |> List.exists (fun i -> i.Name = name)) then
        throwError ("NotFoundError", "The specified index was not found.")
    setIndexes store (existing |> List.filter (fun i -> i.Name <> name))
    queueSchema tx (fun () ->
        hostUnit (fun w ->
            w.Byte W.OpDeleteIndex
            VmWire.writeInt w tx.HostId
            VmWire.writeString w (storeName store)
            VmWire.writeString w name))

let openIndex (store: StoreState) (name: string) : IndexState =
    if store.Deleted then throwError ("InvalidStateError", "The object store has been deleted.")
    if store.Tx.Phase = 2 then throwError ("InvalidStateError", "The transaction has finished.")
    match store.Schema.Indexes |> List.tryFind (fun i -> i.Name = name) with
    | Some schema -> makeIndexObject store schema
    | None -> throwError ("NotFoundError", "The specified index was not found.")

let private checkIndex (idx: IndexState) =
    if indexDeleted idx then throwError ("InvalidStateError", "The index has been deleted.")
    checkStore idx.Store false

let private indexQuery (idx: IndexState) (range: W.Range) (direction: string) (limit: int) (what: int) read =
    let tx = idx.Store.Tx
    queueRequest tx (JsInterop.ofShared idx) (fun () ->
        host (fun w ->
            w.Byte W.OpIndexQuery
            VmWire.writeInt w tx.HostId
            VmWire.writeString w (storeName idx.Store)
            VmWire.writeString w idx.Schema.Name
            W.writeRange w range
            writeDirection w direction
            VmWire.writeInt w limit
            w.Byte what) read)

let private readIndexItem (r: VmWire.Reader) (keyOnly: bool) =
    if keyOnly then ofKey (W.readKey r) else StructuredClone.deserialize (W.readByteArray r)

let indexGet (idx: IndexState) (query: JsValue) (keyOnly: bool) : JsValue =
    checkIndex idx
    let range = toRange query true
    indexQuery idx range "next" 1 (if keyOnly then W.WhatKeys else W.WhatValues) (fun r ->
        if VmWire.readInt r = 0 then undefinedValue () else readIndexItem r keyOnly)

let indexGetAll (idx: IndexState) (queryOrOptions: JsValue) (count: int64 option) (keyOnly: bool) : JsValue =
    checkIndex idx
    let isOptions =
        JsInterop.valueKind queryOrOptions = 7
        && (JsInterop.tryShared<KeyRangeState> queryOrOptions).IsNone
        && (toKey queryOrOptions).IsNone
    let query, count, direction =
        if isOptions then
            let c = JsInterop.get queryOrOptions "count"
            let d = directionOf (JsInterop.get queryOrOptions "direction")
            JsInterop.get queryOrOptions "query", (if Binding.isUndefined c then None else Some (Binding.toUnsignedLong c)), d
        else queryOrOptions, count, "next"
    let range = toRange query false
    let limit = match count with Some c when c > 0L && c < 2147483647L -> int c | _ -> 0
    indexQuery idx range direction limit (if keyOnly then W.WhatKeys else W.WhatValues) (fun r ->
        let n = VmWire.readInt r
        let array = JsInterop.newArray 0
        for i in 0 .. n - 1 do JsInterop.setIndex array i (readIndexItem r keyOnly)
        array)

let indexCount (idx: IndexState) (query: JsValue) : JsValue =
    checkIndex idx
    indexQuery idx (toRange query false) "next" 0 W.WhatCount (fun r -> JsInterop.ofInt (VmWire.readInt r))

let indexOpenCursor (idx: IndexState) (query: JsValue) (direction: JsValue) (keyOnly: bool) : JsValue =
    checkIndex idx
    openCursorFrom idx.Store (Some idx) query direction keyOnly

// ---- connections and transactions as script sees them -----------------------------------------------------------

/// IDBDatabase.transaction().
let transaction (db: DatabaseState) (storeNames: JsValue) (mode: JsValue) : TxState =
    if db.ClosePending || db.Closed then throwError ("InvalidStateError", "The database connection is closing.")
    if db.Upgrade.IsSome then throwError ("InvalidStateError", "A version change transaction is running.")
    let names =
        if JsInterop.valueKind storeNames = 6 then
            [ for i in 0 .. JsInterop.arrayLength storeNames - 1 -> JsInterop.toString (JsInterop.getIndex storeNames i) ]
        else [ JsInterop.toString storeNames ]
    let names = names |> List.distinct |> List.sortWith (fun a b -> W.compareKeys (W.KString a) (W.KString b))
    for name in names do
        if not (db.Stores |> List.exists (fun s -> s.Name = name)) then
            throwError ("NotFoundError", "One of the specified object stores was not found.")
    if names.IsEmpty then throwError ("InvalidAccessError", "The storeNames parameter was empty.")
    let modeName = if Binding.isUndefined mode then "readonly" else JsInterop.toString mode
    let m =
        if modeName = "readonly" then W.ModeReadOnly
        elif modeName = "readwrite" then W.ModeReadWrite
        else Binding.typeError<int> ("The provided value '" + modeName + "' is not a valid enum value of type IDBTransactionMode.")
    newTransaction db names m

let private activeUpgrade (db: DatabaseState) : TxState =
    match db.Upgrade with
    | None -> throwError ("InvalidStateError", "The database is not running a version change transaction.")
    | Some tx ->
        if not (isActive tx) then throwError ("TransactionInactiveError", "The version change transaction is not active.")
        tx

/// IDBDatabase.createObjectStore().
let createStore (db: DatabaseState) (name: string) (options: JsValue) : StoreState =
    let tx = activeUpgrade db
    let path, autoIncrement =
        if isObject options then keyPathOf (JsInterop.get options "keyPath"), JsInterop.toBoolean (JsInterop.get options "autoIncrement")
        else W.NoKeyPath, false
    if not (validKeyPath path) then throwError ("SyntaxError", "The keyPath option is not a valid key path.")
    if db.Stores |> List.exists (fun s -> s.Name = name) then
        throwError ("ConstraintError", "An object store with the specified name already exists.")
    match path with
    | W.PathString "" | W.PathList _ when autoIncrement ->
        throwError ("InvalidAccessError", "The autoIncrement option was set but the keyPath option was empty or an array.")
    | _ -> ()
    queueSchema tx (fun () ->
        hostUnit (fun w ->
            w.Byte W.OpCreateStore
            VmWire.writeInt w tx.HostId
            VmWire.writeString w name
            W.writeKeyPath w path
            VmWire.writeBool w autoIncrement))
    let schema : W.StoreSchema = { Name = name; KeyPath = path; AutoIncrement = autoIncrement; Indexes = [] }
    db.Stores <- db.Stores @ [ schema ]
    storeObject tx schema

/// IDBDatabase.deleteObjectStore().
let deleteStore (db: DatabaseState) (name: string) =
    let tx = activeUpgrade db
    if not (db.Stores |> List.exists (fun s -> s.Name = name)) then
        throwError ("NotFoundError", "The specified object store was not found.")
    queueSchema tx (fun () ->
        hostUnit (fun w -> w.Byte W.OpDeleteStore; VmWire.writeInt w tx.HostId; VmWire.writeString w name))
    db.Stores <- db.Stores |> List.filter (fun s -> s.Name <> name)
    for (n, store) in tx.StoreObjects do
        if n = name then store.Deleted <- true

/// IDBDatabase.close().
let closeConnection (db: DatabaseState) =
    db.ClosePending <- true
    closeIfDone db

/// IDBTransaction.objectStore().
let transactionStore (tx: TxState) (name: string) : StoreState =
    if tx.Phase = 2 then throwError ("InvalidStateError", "The transaction has finished.")
    let inScope = tx.Mode = W.ModeVersionChange || List.contains name tx.Scope
    match tx.Db.Stores |> List.tryFind (fun s -> s.Name = name) with
    | Some schema when inScope -> storeObject tx schema
    | _ -> throwError ("NotFoundError", "The specified object store was not found.")

/// IDBTransaction.objectStoreNames.
let transactionStoreNames (tx: TxState) =
    if tx.Mode = W.ModeVersionChange then sortedStoreNames tx.Db.Stores else tx.Scope

/// IDBTransaction.commit().
let requestCommit (tx: TxState) =
    if not (isActive tx) then throwError ("InvalidStateError", "The transaction is not active.")
    tx.CommitRequested <- true
    tx.Active <- false
    if tx.Phase = 1 then schedulePump tx

/// IDBTransaction.abort().
let requestAbort (tx: TxState) =
    if tx.Phase = 2 || tx.CommitRequested then throwError ("InvalidStateError", "The transaction has finished or is committing.")
    abortTransaction tx (JsInterop.nullValue ())

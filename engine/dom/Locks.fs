/// Web Locks API (https://w3c.github.io/web-locks/): Lock and LockManager (`navigator.locks`).
module Browser.DomBindings.Locks

open System
open Browser

type LockRuntime = {
    LockPrototype: JsValue
    LockManagerPrototype: JsValue
    PromiseCtor: JsValue
    PromiseResolve: JsValue
    PromiseReject: JsValue
    PromiseThen: JsValue
    ReflectObj: JsValue
    ReflectConstruct: JsValue
    TypeErrorCtor: JsValue
    DomExceptionCtor: JsValue
    QueueMicrotask: JsValue
    ObjectCtor: JsValue
    SetPrototypeOf: JsValue
    Global: JsValue
    IsSignal: JsValue -> bool
    IsAborted: JsValue -> bool
    SignalReason: JsValue -> JsValue
    AddAbortAlgorithm: JsValue -> (unit -> unit) -> unit
}

[<SharedJsObject>]
type LockState = {
    Name: string
    Mode: string
}

[<SharedJsObject>]
type HeldLock = {
    Lock: LockState
    mutable Released: bool
}

[<SharedJsObject>]
type LockRequest = {
    Name: string
    Mode: string
    IfAvailable: bool
    Steal: bool
    Callback: JsValue
    Promise: JsValue
    Resolve: JsValue
    Reject: JsValue
    /// 0 = Enqueued (microtask not yet run), 1 = Pending (waiting in queue),
    /// 2 = Granted, 3 = Aborted / Completed without holding.
    mutable State: int
}

[<SharedJsObject>]
type LockManagerState = {
    Held: ResizeArray<HeldLock>
    Pending: ResizeArray<LockRequest>
}

[<SharedJsObject>]
type private InvokeErrorBox = {
    mutable Thrown: bool
    mutable Error: JsValue
}

let private call1 (fn: JsValue) (receiver: JsValue) (a0: JsValue) : JsValue =
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 a0
    JsInterop.invoke fn receiver args

let private call2 (fn: JsValue) (receiver: JsValue) (a0: JsValue) (a1: JsValue) : JsValue =
    let args = JsInterop.newArray 2
    JsInterop.setIndex args 0 a0
    JsInterop.setIndex args 1 a1
    JsInterop.invoke fn receiver args

let private construct1 (rt: LockRuntime) (ctor: JsValue) (a0: JsValue) : JsValue =
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 a0
    call2 rt.ReflectConstruct rt.ReflectObj ctor args

let private construct2 (rt: LockRuntime) (ctor: JsValue) (a0: JsValue) (a1: JsValue) : JsValue =
    let args = JsInterop.newArray 2
    JsInterop.setIndex args 0 a0
    JsInterop.setIndex args 1 a1
    call2 rt.ReflectConstruct rt.ReflectObj ctor args

let private newTypeError (rt: LockRuntime) (message: string) : JsValue =
    construct1 rt rt.TypeErrorCtor (JsInterop.ofString message)

let private newDomException (rt: LockRuntime) (name: string) (message: string) : JsValue =
    construct2 rt rt.DomExceptionCtor (JsInterop.ofString message) (JsInterop.ofString name)

let private resolvePromise (rt: LockRuntime) (value: JsValue) : JsValue =
    call1 rt.PromiseResolve rt.PromiseCtor value

let private rejectPromise (rt: LockRuntime) (reason: JsValue) : JsValue =
    call1 rt.PromiseReject rt.PromiseCtor reason

let private createCapability (rt: LockRuntime) : JsValue * JsValue * JsValue =
    let box = JsInterop.newArray 2
    let executor =
        JsInterop.export2 "lockPromiseExecutor" 2 (fun _ _ resolve reject ->
            JsInterop.setIndex box 0 resolve
            JsInterop.setIndex box 1 reject
            JsInterop.undefined ())
    let promise = construct1 rt rt.PromiseCtor executor
    promise, JsInterop.getIndex box 0, JsInterop.getIndex box 1

let private enqueueMicrotask (rt: LockRuntime) (name: string) (fn: unit -> unit) : unit =
    let cb =
        JsInterop.export1 name 1 (fun _ _ _ ->
            fn ()
            JsInterop.undefined ())
    call2 rt.PromiseThen (resolvePromise rt (JsInterop.undefined ())) cb (JsInterop.undefined ()) |> ignore

let private signalAbortReason (rt: LockRuntime) (abortSig: JsValue) : JsValue =
    let r = rt.SignalReason abortSig
    if JsInterop.valueKind r = 0 then
        newDomException rt "AbortError" "The request was aborted."
    else
        r

let tryLock (value: JsValue) : LockState option =
    JsInterop.tryShared<LockState> value

let tryManager (value: JsValue) : LockManagerState option =
    JsInterop.tryShared<LockManagerState> value

let createManager (rt: LockRuntime) : JsValue =
    let mgr : LockManagerState =
        { Held = ResizeArray<HeldLock>()
          Pending = ResizeArray<LockRequest>() }
    let obj = JsInterop.ofShared mgr
    call2 rt.SetPrototypeOf rt.ObjectCtor obj rt.LockManagerPrototype |> ignore
    obj

let private hasAnyHeld (mgr: LockManagerState) (name: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < mgr.Held.Count do
        if mgr.Held.[i].Lock.Name = name then
            found <- true
        i <- i + 1
    found

let private hasExclusiveHeld (mgr: LockManagerState) (name: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < mgr.Held.Count do
        let lock = mgr.Held.[i].Lock
        if lock.Name = name && lock.Mode = "exclusive" then
            found <- true
        i <- i + 1
    found

let private isGrantable (mgr: LockManagerState) (name: string) (mode: string) : bool =
    if mode = "exclusive" then not (hasAnyHeld mgr name)
    else not (hasExclusiveHeld mgr name)

let private hasPendingForName (mgr: LockManagerState) (name: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < mgr.Pending.Count do
        if mgr.Pending.[i].Name = name then
            found <- true
        i <- i + 1
    found

let private removeHeld (mgr: LockManagerState) (held: HeldLock) : unit =
    let mutable removed = false
    let mutable i = 0
    while not removed && i < mgr.Held.Count do
        if obj.ReferenceEquals(mgr.Held.[i], held) then
            mgr.Held.RemoveAt i
            removed <- true
        else
            i <- i + 1

let private removePending (mgr: LockManagerState) (req: LockRequest) : unit =
    let mutable removed = false
    let mutable i = 0
    while not removed && i < mgr.Pending.Count do
        if obj.ReferenceEquals(mgr.Pending.[i], req) then
            mgr.Pending.RemoveAt i
            removed <- true
        else
            i <- i + 1

/// Breaks all currently held locks for `name` (used by `steal: true`).
/// Marking `Released = true` prevents the displaced owner's later settlement from
/// releasing the new owner's lock.
let private breakHeldLocks (mgr: LockManagerState) (name: string) : unit =
    let mutable i = mgr.Held.Count - 1
    while i >= 0 do
        let held = mgr.Held.[i]
        if held.Lock.Name = name then
            held.Released <- true
            mgr.Held.RemoveAt i
        i <- i - 1

let private invokeCallback (callback: JsValue) (arg: JsValue) : bool * JsValue =
    let errBox = { Thrown = false; Error = JsInterop.undefined () }
    let onThrow =
        JsInterop.export1 "lockCallbackThrow" 1 (fun _ _ err ->
            errBox.Thrown <- true
            errBox.Error <- err
            JsInterop.undefined ())
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 arg
    let result = JsInterop.invokeCatching callback (JsInterop.undefined ()) args onThrow
    errBox.Thrown, (if errBox.Thrown then errBox.Error else result)

let private invokeUnavailableCallback (rt: LockRuntime) (req: LockRequest) : unit =
    let thrown, result = invokeCallback req.Callback (JsInterop.nullValue ())
    if thrown then
        call1 req.Reject (JsInterop.undefined ()) result |> ignore
    else
        let settled = resolvePromise rt result
        let onFulfilled =
            JsInterop.export1 "lockUnavailableFulfilled" 1 (fun _ _ v ->
                call1 req.Resolve (JsInterop.undefined ()) v |> ignore
                JsInterop.undefined ())
        let onRejected =
            JsInterop.export1 "lockUnavailableRejected" 1 (fun _ _ err ->
                call1 req.Reject (JsInterop.undefined ()) err |> ignore
                JsInterop.undefined ())
        call2 rt.PromiseThen settled onFulfilled onRejected |> ignore

let rec private releaseAndPump (rt: LockRuntime) (mgr: LockManagerState) (held: HeldLock) (settle: unit -> unit) : unit =
    if not held.Released then
        held.Released <- true
        removeHeld mgr held
        pumpQueue rt mgr held.Lock.Name
        settle ()
    else
        settle ()

and private runGrantedCallback (rt: LockRuntime) (mgr: LockManagerState) (held: HeldLock) (req: LockRequest) (lockJs: JsValue) : unit =
    let thrown, result = invokeCallback req.Callback lockJs
    if thrown then
        releaseAndPump rt mgr held (fun () ->
            call1 req.Reject (JsInterop.undefined ()) result |> ignore)
    else
        let settled = resolvePromise rt result
        let onFulfilled =
            JsInterop.export1 "lockOnFulfilled" 1 (fun _ _ v ->
                releaseAndPump rt mgr held (fun () ->
                    call1 req.Resolve (JsInterop.undefined ()) v |> ignore)
                JsInterop.undefined ())
        let onRejected =
            JsInterop.export1 "lockOnRejected" 1 (fun _ _ err ->
                releaseAndPump rt mgr held (fun () ->
                    call1 req.Reject (JsInterop.undefined ()) err |> ignore)
                JsInterop.undefined ())
        call2 rt.PromiseThen settled onFulfilled onRejected |> ignore

and private acquireAndRun (rt: LockRuntime) (mgr: LockManagerState) (req: LockRequest) (asyncInvoke: bool) : unit =
    req.State <- 2
    let lockState = { Name = req.Name; Mode = req.Mode }
    let lockJs = JsInterop.ofShared lockState
    call2 rt.SetPrototypeOf rt.ObjectCtor lockJs rt.LockPrototype |> ignore
    let held = { Lock = lockState; Released = false }
    mgr.Held.Add held
    if asyncInvoke then
        enqueueMicrotask rt "lockGrantCallback" (fun () ->
            runGrantedCallback rt mgr held req lockJs)
    else
        runGrantedCallback rt mgr held req lockJs

and private pumpQueue (rt: LockRuntime) (mgr: LockManagerState) (name: string) : unit =
    let mutable i = 0
    let mutable blocked = false
    while not blocked && i < mgr.Pending.Count do
        let req = mgr.Pending.[i]
        if req.Name <> name then
            i <- i + 1
        elif isGrantable mgr name req.Mode then
            mgr.Pending.RemoveAt i
            acquireAndRun rt mgr req true
            if req.Mode = "exclusive" then
                blocked <- true
        else
            blocked <- true

let private processEnqueued (rt: LockRuntime) (mgr: LockManagerState) (req: LockRequest) : unit =
    if req.State = 0 then
        if req.Steal then
            breakHeldLocks mgr req.Name
            acquireAndRun rt mgr req false
        elif req.IfAvailable then
            if isGrantable mgr req.Name req.Mode && not (hasPendingForName mgr req.Name) then
                acquireAndRun rt mgr req false
            else
                req.State <- 3
                invokeUnavailableCallback rt req
        else
            if isGrantable mgr req.Name req.Mode && not (hasPendingForName mgr req.Name) then
                acquireAndRun rt mgr req false
            else
                req.State <- 1
                mgr.Pending.Add req

let private requestBody (rt: LockRuntime) (this: JsValue) (args: JsValue) : JsValue =
    match tryManager this with
    | None -> rejectPromise rt (newTypeError rt "Illegal invocation")
    | Some mgr ->
        let argc = JsInterop.arrayLength args
        if argc < 2 then
            rejectPromise rt (newTypeError rt (
                "Failed to execute 'request' on 'LockManager': 2 arguments required, but only "
                + string argc + " present."))
        else
            let name = JsInterop.toString (JsInterop.getIndex args 0)
            let hasOptions = argc >= 3
            let optionsRaw = if hasOptions then JsInterop.getIndex args 1 else JsInterop.undefined ()
            let callback = if hasOptions then JsInterop.getIndex args 2 else JsInterop.getIndex args 1
            let optionsKind = JsInterop.valueKind optionsRaw
            if hasOptions && optionsKind > 1 && optionsKind < 6 then
                rejectPromise rt (newTypeError rt "Failed to execute 'request' on 'LockManager': parameter 2 is not of type 'LockOptions'.")
            else
                let hasOptsObj = hasOptions && optionsKind >= 6
                let ifAvailable =
                    if hasOptsObj then
                        let v = JsInterop.get optionsRaw "ifAvailable"
                        if JsInterop.valueKind v = 0 then false else JsInterop.toBoolean v
                    else false
                let mode =
                    if hasOptsObj then
                        let v = JsInterop.get optionsRaw "mode"
                        if JsInterop.valueKind v = 0 then "exclusive" else JsInterop.toString v
                    else "exclusive"
                if mode <> "exclusive" && mode <> "shared" then
                    rejectPromise rt (newTypeError rt (
                        "Failed to execute 'request' on 'LockManager': The provided value '"
                        + mode + "' is not a valid enum value of type LockMode."))
                else
                    let signalOpt, signalErr =
                        if hasOptsObj then
                            let v = JsInterop.get optionsRaw "signal"
                            if JsInterop.isNullOrUndefined v then None, None
                            elif rt.IsSignal v then Some v, None
                            else
                                None, Some (newTypeError rt "Failed to execute 'request' on 'LockManager': Failed to read the 'signal' property from 'LockOptions': Failed to convert value to 'AbortSignal'.")
                        else None, None
                    match signalErr with
                    | Some err -> rejectPromise rt err
                    | None ->
                        let steal =
                            if hasOptsObj then
                                let v = JsInterop.get optionsRaw "steal"
                                if JsInterop.valueKind v = 0 then false else JsInterop.toBoolean v
                            else false
                        if not (JsInterop.isCallable callback) then
                            let cbParam = if hasOptions then "3" else "2"
                            rejectPromise rt (newTypeError rt (
                                "Failed to execute 'request' on 'LockManager': parameter "
                                + cbParam + " is not of type 'Function'."))
                        elif name.Length > 0 && name.[0] = '-' then
                            rejectPromise rt (newDomException rt "NotSupportedError" "Names cannot start with '-'.")
                        elif steal && ifAvailable then
                            rejectPromise rt (newDomException rt "NotSupportedError" "The 'steal' and 'ifAvailable' options cannot be used together.")
                        elif steal && mode <> "exclusive" then
                            rejectPromise rt (newDomException rt "NotSupportedError" "The 'steal' option may only be used with 'exclusive' locks.")
                        elif signalOpt.IsSome && steal then
                            rejectPromise rt (newDomException rt "NotSupportedError" "The 'signal' and 'steal' options cannot be used together.")
                        elif signalOpt.IsSome && ifAvailable then
                            rejectPromise rt (newDomException rt "NotSupportedError" "The 'signal' and 'ifAvailable' options cannot be used together.")
                        else
                            match signalOpt with
                            | Some abortSig when rt.IsAborted abortSig ->
                                rejectPromise rt (signalAbortReason rt abortSig)
                            | _ ->
                                let promise, resolve, reject = createCapability rt
                                let req =
                                    { Name = name
                                      Mode = mode
                                      IfAvailable = ifAvailable
                                      Steal = steal
                                      Callback = callback
                                      Promise = promise
                                      Resolve = resolve
                                      Reject = reject
                                      State = 0 }
                                match signalOpt with
                                | Some abortSig ->
                                    rt.AddAbortAlgorithm abortSig (fun () ->
                                        if req.State = 0 then
                                            req.State <- 3
                                            call1 req.Reject (JsInterop.undefined ()) (signalAbortReason rt abortSig) |> ignore
                                        elif req.State = 1 then
                                            req.State <- 3
                                            removePending mgr req
                                            call1 req.Reject (JsInterop.undefined ()) (signalAbortReason rt abortSig) |> ignore
                                            pumpQueue rt mgr req.Name)
                                | None -> ()
                                enqueueMicrotask rt "lockProcessRequest" (fun () ->
                                    processEnqueued rt mgr req)
                                promise

let request (rt: LockRuntime) (this: JsValue) (args: JsValue) : JsValue =
    let body =
        JsInterop.export0 "lockRequestBody" 0 (fun _ _ ->
            requestBody rt this args)
    let onThrow =
        JsInterop.export1 "lockRequestThrow" 1 (fun _ _ err ->
            rejectPromise rt err)
    JsInterop.invokeCatching body (JsInterop.undefined ()) (JsInterop.newArray 0) onThrow

let query (rt: LockRuntime) (this: JsValue) : JsValue =
    match tryManager this with
    | None -> rejectPromise rt (newTypeError rt "Illegal invocation")
    | Some mgr ->
        let promise, resolve, _ = createCapability rt
        enqueueMicrotask rt "lockQuery" (fun () ->
            let heldArr = JsInterop.newArray mgr.Held.Count
            for i in 0 .. mgr.Held.Count - 1 do
                let h = mgr.Held.[i].Lock
                let info = JsInterop.newObject ()
                JsInterop.set info "name" (JsInterop.ofString h.Name)
                JsInterop.set info "mode" (JsInterop.ofString h.Mode)
                JsInterop.setIndex heldArr i info
            let pendingArr = JsInterop.newArray mgr.Pending.Count
            for i in 0 .. mgr.Pending.Count - 1 do
                let p = mgr.Pending.[i]
                let info = JsInterop.newObject ()
                JsInterop.set info "name" (JsInterop.ofString p.Name)
                JsInterop.set info "mode" (JsInterop.ofString p.Mode)
                JsInterop.setIndex pendingArr i info
            let snapshot = JsInterop.newObject ()
            JsInterop.set snapshot "held" heldArr
            JsInterop.set snapshot "pending" pendingArr
            call1 resolve (JsInterop.undefined ()) snapshot |> ignore)
        promise

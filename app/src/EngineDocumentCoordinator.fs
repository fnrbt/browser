module App.EngineDocumentCoordinator

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading.Tasks

/// The owner is driven only by the browser's driver thread. Background callbacks
/// merely post completions; in particular they never touch tabs or rendering.
type private WheelState =
    { Px: float
      Py: float
      mutable Dx: float
      mutable Dy: float
      mutable SentDx: float
      mutable SentDy: float }

type private Operation =
    { Run: App.EngineDocumentSession.Session -> Task<obj>
      Complete: obj -> unit
      Fail: exn -> unit
      JoinedComplete: obj -> unit
      JoinedFail: exn -> unit
      CoalesceKey: string option
      Motion: bool
      Wheel: WheelState option
      Supersede: unit -> unit
      Joiners: ResizeArray<(obj -> unit) * (exn -> unit)> }

type Ownership =
    | Opening
    | Live of App.EngineDocumentSession.Session
    | Failed of exn
    | Closing

type Coordinator(start: unit -> Task<App.EngineDocumentSession.Session>, wake: unit -> unit,
                 onLive: App.EngineDocumentSession.Session -> unit,
                 onFailure: exn -> unit, onWork: unit -> unit) as self =
    let completions = ConcurrentQueue<unit -> unit>()
    let operations = LinkedList<Operation>()
    let lifetime = new System.Threading.CancellationTokenSource()
    let lifecycleGate = obj()
    let mutable closed = false
    let mutable openingSession: App.EngineDocumentSession.Session option = None
    let mutable currentOperation: Operation option = None
    let mutable ownership = Opening
    let mutable running = false
    let mutable epoch = 0L
    let mutable lastWork = false
    let mutable workVersion = 0L
    /// Operations started so far (driver thread; read by an operation as it runs).
    let mutable started = 0L
    /// Attribution: when the document last became free to run an operation (Live, or the
    /// previous operation completed). Queue time behind a running operation is not counted.
    let mutable idleSince = 0L
    let post f =
        completions.Enqueue f
        wake()
    let rejectAll ex =
        currentOperation |> Option.iter (fun op -> op.Fail ex)
        currentOperation <- None
        while operations.Count > 0 do
            let op = operations.First.Value
            operations.RemoveFirst()
            op.Fail ex
    let fail ex =
        match ownership with
        | Closing | Failed _ -> ()
        | previous ->
            ownership <- Failed ex
            lifetime.Cancel()
            epoch <- epoch + 1L
            running <- false
            match previous with
            | Live session -> (session :> IDisposable).Dispose()
            | _ -> ()
            rejectAll ex
            onFailure ex
    let rec dispatch () =
        match ownership with
        | Live session when not running && operations.Count > 0 ->
            running <- true
            let op = operations.First.Value
            operations.RemoveFirst()
            currentOperation <- Some op
            started <- started + 1L
            let current = epoch
            Task.Run(Func<Task>(fun () -> (task {
                try
                    let! value = op.Run session
                    post (fun () ->
                        if epoch = current then
                            running <- false
                            currentOperation <- None
                            idleSince <- App.EngineAttribution.now ()
                            try op.Complete value
                            with ex -> op.Fail ex; fail ex
                            idleSince <- App.EngineAttribution.now ()
                            dispatch())
                with ex ->
                    post (fun () ->
                        if epoch = current then
                            running <- false
                            currentOperation <- None
                            op.Fail ex
                            fail ex)
            } :> Task))) |> ignore
        | _ -> ()
    do
        Task.Run(Func<Task>(fun () -> (task {
            try
                let! session = start()
                let accepted =
                    lock lifecycleGate (fun () ->
                        if closed then false
                        else openingSession <- Some session; true)
                if not accepted then (session :> IDisposable).Dispose()
                else post (fun () ->
                    lock lifecycleGate (fun () -> openingSession <- None)
                    match ownership with
                    | Opening ->
                        ownership <- Live session
                        idleSince <- App.EngineAttribution.now ()
                        session.WorkAvailable.Add(fun () ->
                            post (fun () ->
                                match ownership with
                                | Live current when obj.ReferenceEquals(current, session) ->
                                    workVersion <- workVersion + 1L
                                    lastWork <- true
                                    onWork()
                                | _ -> ()))
                        session.Completion.ContinueWith(Action<Task<Result<unit,string>>>(fun completed ->
                            let ex =
                                if completed.IsFaulted then completed.Exception.GetBaseException()
                                elif completed.IsCanceled then OperationCanceledException("Document worker stopped") :> exn
                                else
                                    match completed.Result with
                                    | Error reason -> InvalidOperationException(reason) :> exn
                                    | Ok () -> InvalidOperationException("Document worker exited") :> exn
                            post (fun () ->
                                match ownership with
                                | Live current when obj.ReferenceEquals(current, session) -> fail ex
                                | _ -> ())), TaskScheduler.Default) |> ignore
                        try onLive session
                        with ex -> fail ex
                        dispatch()
                    | _ -> (session :> IDisposable).Dispose())
            with ex -> post (fun () -> fail ex)
        } :> Task))) |> ignore

    member _.Ownership = ownership
    member _.Started = started
    member _.CancellationToken = lifetime.Token
    member _.IsBusy = running || operations.Count > 0 || (match ownership with Opening -> true | _ -> false)
    member _.HasCompletions = not completions.IsEmpty
    member _.WorkVersion = workVersion
    member _.PeekWork() = lastWork
    member _.TakeWork() = let value = lastWork in lastWork <- false; value

    member _.HasQueuedTail(key: string) =
        operations.Count > 0 && operations.Last.Value.CoalesceKey = Some key

    /// Completion handlers run synchronously in Drain on the driver thread.
    member private _.EnqueueCore<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit,
                                     superseded: 'T option, coalesceKey: string option, replacePrevious: bool,
                                     onSuperseded: ('T -> unit) option) : Task<'T> =
        let result = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        let joiners = ResizeArray<(obj -> unit) * (exn -> unit)>()
        let joinedComplete (value: obj) =
            let typed = unbox<'T> value
            onSuperseded |> Option.iter (fun fn -> fn typed)
            result.TrySetResult typed |> ignore
        let joinedFail (ex: exn) = result.TrySetException ex |> ignore
        match ownership with
        | Failed ex ->
            joinedFail ex
            result.Task
        | Closing ->
            joinedFail (ObjectDisposedException("Document coordinator"))
            result.Task
        | _ ->
            match coalesceKey with
            | Some key when not replacePrevious && operations.Count > 0 && operations.Last.Value.CoalesceKey = Some key ->
                operations.Last.Value.Joiners.Add(joinedComplete, joinedFail)
                result.Task
            | _ ->
                // Attribution (App.EngineAttribution): enqueue -> run start, run end -> completion on the driver.
                let enqueued = App.EngineAttribution.now ()
                let ran = ref 0L
                let op =
                    { Run = fun session -> task {
                          let idle = idleSince
                          let ready = max enqueued idle
                          if idle > enqueued then App.EngineAttribution.parent.Interval("detail.coord.queued-behind", enqueued, idle)
                          App.EngineAttribution.parent.Interval("coord.dispatch", ready, App.EngineAttribution.now ())
                          let! value = run session
                          ran.Value <- App.EngineAttribution.now ()
                          return box value
                      }
                      Complete = fun value ->
                          let started = App.EngineAttribution.now ()
                          if ran.Value <> 0L then App.EngineAttribution.parent.Interval("coord.completion-wait", ran.Value, started)
                          let typed = unbox<'T> value
                          try
                              complete typed
                              for onJoin, _ in joiners do onJoin value
                          finally App.EngineAttribution.parent.Interval("ui.complete", started, App.EngineAttribution.now ())
                          result.TrySetResult typed |> ignore
                      Fail = fun ex ->
                          joinedFail ex
                          for _, onFail in joiners do onFail ex
                      JoinedComplete = joinedComplete
                      JoinedFail = joinedFail
                      CoalesceKey = coalesceKey
                      Motion = superseded.IsSome
                      Wheel = None
                      Supersede = fun () -> superseded |> Option.iter (fun value -> result.TrySetResult value |> ignore)
                      Joiners = joiners }
                if op.Motion && operations.Count > 0 && operations.Last.Value.Motion then
                    let previous = operations.Last.Value
                    operations.RemoveLast()
                    previous.Supersede()
                else
                    match coalesceKey with
                    | Some key when replacePrevious && operations.Count > 0 && operations.Last.Value.CoalesceKey = Some key ->
                        let previous = operations.Last.Value
                        operations.RemoveLast()
                        for joiner in previous.Joiners do joiners.Add joiner
                        joiners.Add(previous.JoinedComplete, previous.JoinedFail)
                    | _ -> ()
                if operations.Count >= 512 then
                    let ex = InvalidOperationException("Document operation queue is full")
                    op.Fail ex
                    fail ex
                else
                    operations.AddLast op |> ignore
                    dispatch()
                result.Task

    member this.Enqueue<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit) =
        this.EnqueueCore(run, complete, None, None, false, None)

    /// Coalesce adjacent queued operations sharing `key`. When `replacePrevious` is true,
    /// the newer operation replaces the trailing queued operation and forwards completion
    /// and failure to all superseded callers; otherwise the caller attaches to the queued one.
    member this.EnqueueCoalesced<'T>(key: string, replacePrevious: bool,
                                     run: App.EngineDocumentSession.Session -> Task<'T>,
                                     complete: 'T -> unit, ?onSuperseded: 'T -> unit) =
        this.EnqueueCore(run, complete, None, Some key, replacePrevious, onSuperseded)

    /// Only adjacent queued pointer moves can replace one another. The
    /// superseded waiter is completed without running its UI side effects.
    member this.EnqueueMotion<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit, superseded: 'T) =
        this.EnqueueCore(run, complete, Some superseded, None, false, None)

    /// Coalesce adjacent queued wheel events at the same `(px, py)` by summing `(dx, dy)`.
    /// Both `run` and `complete` receive the effective summed deltas once dispatched.
    member _.EnqueueWheel<'T>(px: float, py: float, dx: float, dy: float,
                              run: float -> float -> App.EngineDocumentSession.Session -> Task<'T>,
                              complete: float -> float -> 'T -> unit) : Task<'T> =
        let result = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        let joiners = ResizeArray<(obj -> unit) * (exn -> unit)>()
        let joinedComplete (value: obj) =
            result.TrySetResult (unbox<'T> value) |> ignore
        let joinedFail (ex: exn) = result.TrySetException ex |> ignore
        match ownership with
        | Failed ex ->
            joinedFail ex
            result.Task
        | Closing ->
            joinedFail (ObjectDisposedException("Document coordinator"))
            result.Task
        | _ ->
            match (if operations.Count > 0 then operations.Last.Value.Wheel else None) with
            | Some w when w.Px = px && w.Py = py ->
                w.Dx <- w.Dx + dx
                w.Dy <- w.Dy + dy
                operations.Last.Value.Joiners.Add(joinedComplete, joinedFail)
                result.Task
            | _ ->
                let w = { Px = px; Py = py; Dx = dx; Dy = dy; SentDx = dx; SentDy = dy }
                let enqueued = App.EngineAttribution.now ()
                let ran = ref 0L
                let op =
                    { Run = fun session -> task {
                          let idle = idleSince
                          let ready = max enqueued idle
                          if idle > enqueued then App.EngineAttribution.parent.Interval("detail.coord.queued-behind", enqueued, idle)
                          App.EngineAttribution.parent.Interval("coord.dispatch", ready, App.EngineAttribution.now ())
                          w.SentDx <- w.Dx
                          w.SentDy <- w.Dy
                          let! value = run w.SentDx w.SentDy session
                          ran.Value <- App.EngineAttribution.now ()
                          return box value
                      }
                      Complete = fun value ->
                          let started = App.EngineAttribution.now ()
                          if ran.Value <> 0L then App.EngineAttribution.parent.Interval("coord.completion-wait", ran.Value, started)
                          let typed = unbox<'T> value
                          try
                              complete w.SentDx w.SentDy typed
                              for onJoin, _ in joiners do onJoin value
                          finally App.EngineAttribution.parent.Interval("ui.complete", started, App.EngineAttribution.now ())
                          result.TrySetResult typed |> ignore
                      Fail = fun ex ->
                          joinedFail ex
                          for _, onFail in joiners do onFail ex
                      JoinedComplete = joinedComplete
                      JoinedFail = joinedFail
                      CoalesceKey = None
                      Motion = false
                      Wheel = Some w
                      Supersede = ignore
                      Joiners = joiners }
                if operations.Count >= 512 then
                    let ex = InvalidOperationException("Document operation queue is full")
                    op.Fail ex
                    fail ex
                else
                    operations.AddLast op |> ignore
                    dispatch()
                result.Task

    /// Used by a queued operation to publish an intermediate frame without
    /// releasing its place in the document operation order.
    member _.OnDriverAsync(action: unit -> unit) : Task =
        let result = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let registration = lifetime.Token.Register(fun () -> result.TrySetCanceled() |> ignore)
        let posted = App.EngineAttribution.now ()
        post (fun () ->
            if not result.Task.IsCompleted then
                let started = App.EngineAttribution.now ()
                App.EngineAttribution.parent.Interval("coord.driver-wait", posted, started)
                try
                    try
                        action()
                    finally App.EngineAttribution.parent.Interval("ui.driver-action", started, App.EngineAttribution.now ())
                    result.TrySetResult(()) |> ignore
                with ex -> result.TrySetException(ex) |> ignore
            registration.Dispose())
        result.Task :> Task

    member _.Drain() =
        let mutable action = Unchecked.defaultof<unit -> unit>
        while completions.TryDequeue(&action) do action()

    member _.Close() =
        match ownership with
        | Closing -> ()
        | previous ->
            ownership <- Closing
            lifetime.Cancel()
            let pending =
                lock lifecycleGate (fun () ->
                    closed <- true
                    let pending = openingSession
                    openingSession <- None
                    pending)
            pending |> Option.iter (fun session -> (session :> IDisposable).Dispose())
            epoch <- epoch + 1L
            rejectAll (ObjectDisposedException("Document coordinator"))
            match previous with
            | Live session -> (session :> IDisposable).Dispose()
            | _ -> ()
    member _.Dispose() = self.Close()

    interface IDisposable with member _.Dispose() = self.Close()

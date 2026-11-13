module App.EngineDocumentCoordinator

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading.Tasks

/// The owner is driven only by the browser's driver thread. Background callbacks
/// merely post completions; in particular they never touch tabs or rendering.
type private Operation =
    { Run: App.EngineDocumentSession.Session -> Task<obj>
      Complete: obj -> unit
      Fail: exn -> unit
      Motion: bool
      Supersede: unit -> unit }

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
            let current = epoch
            Task.Run(Func<Task>(fun () -> (task {
                try
                    let! value = op.Run session
                    post (fun () ->
                        if epoch = current then
                            running <- false
                            currentOperation <- None
                            try op.Complete value
                            with ex -> op.Fail ex; fail ex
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
                        session.WorkAvailable.Add(fun () ->
                            post (fun () ->
                                match ownership with
                                | Live current when obj.ReferenceEquals(current, session) ->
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
    member _.CancellationToken = lifetime.Token
    member _.IsBusy = running || operations.Count > 0 || (match ownership with Opening -> true | _ -> false)
    member _.HasCompletions = not completions.IsEmpty
    member _.TakeWork() = let value = lastWork in lastWork <- false; value

    /// Completion handlers run synchronously in Drain on the driver thread.
    member private _.EnqueueCore<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit,
                                     superseded: 'T option) : Task<'T> =
        let result = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        let op =
            { Run = fun session -> task {
                  let! value = run session
                  return box value
              }
              Complete = fun value ->
                  let value = unbox<'T> value
                  complete value
                  result.TrySetResult value |> ignore
              Fail = fun ex -> result.TrySetException ex |> ignore
              Motion = superseded.IsSome
              Supersede = fun () -> superseded |> Option.iter (fun value -> result.TrySetResult value |> ignore) }
        match ownership with
        | Failed ex -> op.Fail ex
        | Closing -> op.Fail (ObjectDisposedException("Document coordinator"))
        | _ ->
            if op.Motion && operations.Count > 0 && operations.Last.Value.Motion then
                let previous = operations.Last.Value
                operations.RemoveLast()
                previous.Supersede()
            if operations.Count >= 512 then
                let ex = InvalidOperationException("Document operation queue is full")
                op.Fail ex
                fail ex
            else
                operations.AddLast op |> ignore
                dispatch()
        result.Task

    member this.Enqueue<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit) =
        this.EnqueueCore(run, complete, None)

    /// Only adjacent queued pointer moves can replace one another. The
    /// superseded waiter is completed without running its UI side effects.
    member this.EnqueueMotion<'T>(run: App.EngineDocumentSession.Session -> Task<'T>, complete: 'T -> unit, superseded: 'T) =
        this.EnqueueCore(run, complete, Some superseded)

    /// Used by a queued operation to publish an intermediate frame without
    /// releasing its place in the document operation order.
    member _.OnDriverAsync(action: unit -> unit) : Task =
        let result = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let registration = lifetime.Token.Register(fun () -> result.TrySetCanceled() |> ignore)
        post (fun () ->
            if not result.Task.IsCompleted then
                try
                    action()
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

/// Explicit native inputs for a single document replay. VM scheduling remains in the driver.
module App.EngineVmInputs

open System
open System.Collections.Generic
open System.Threading.Tasks

type ResourceRequest =
    | Url of string
    | Fetch of baseUrl: string * request: Browser.HttpFetch.HttpRequest

type ResourceResponse =
    { Status: int
      Bytes: byte[]
      ContentType: string option
      EffectiveUrl: string }

type PendingResource = { Id: int; Request: ResourceRequest }

type ReplayInputs(initialTimeMs: int64, resources: seq<string * ResourceResponse>) =
    let gate = obj()
    let recordings = Dictionary<string, ResourceResponse>(StringComparer.Ordinal)
    let pending = Dictionary<int, ResourceRequest * TaskCompletionSource<ResourceResponse> * (unit -> unit)>()
    let mutable now = initialTimeMs
    let mutable nextId = 0
    let mutable onRequest: unit -> unit = ignore

    do
        if initialTimeMs < 0L then invalidArg "initialTimeMs" "Replay time must be nonnegative"
        for url, response in resources do recordings.Add(url, response)

    member _.NowMs = lock gate (fun () -> now)

    /// Called after every new request (a driver waiting for requests to complete wakes up).
    member _.OnRequest
        with get () = onRequest
        and set value = onRequest <- value

    member _.AdvanceTo(timeMs: int64) =
        lock gate (fun () ->
            if timeMs < 0L || timeMs < now then invalidArg "timeMs" "Replay time cannot move backwards"
            now <- timeMs)

    member _.PendingResources =
        lock gate (fun () ->
            pending
            |> Seq.map (fun entry ->
                let request, _, _ = entry.Value
                { Id = entry.Key; Request = request })
            |> Seq.sortBy (fun entry -> entry.Id)
            |> Seq.toArray)

    member _.TryComplete(id: int, result: Result<ResourceResponse, string>) =
        let source =
            lock gate (fun () ->
                match pending.TryGetValue id with
                | true, (_, source, notify) ->
                    pending.Remove id |> ignore
                    Some (source, notify)
                | _ -> None)
        match source with
        | None -> false
        | Some (source, notify) ->
            match result with
            | Ok response -> source.SetResult response
            | Error message -> source.SetException(Exception(message))
            // ExecuteSynchronously is only a Task scheduling hint; readiness
            // publication itself must finish before the recorded event returns.
            notify()
            true

    member _.CancelPending() =
        let sources =
            lock gate (fun () ->
                let sources = pending.Values |> Seq.toArray
                pending.Clear()
                sources)
        for _, source, notify in sources do
            source.SetCanceled()
            notify()

    member _.Request(request: ResourceRequest, ?onComplete: (unit -> unit)) : Task<ResourceResponse> =
        let task =
            lock gate (fun () ->
                if nextId = Int32.MaxValue then failwith "Replay request ID space exhausted"
                nextId <- nextId + 1
                let source = TaskCompletionSource<ResourceResponse>()
                pending.Add(nextId, (request, source, defaultArg onComplete ignore))
                source.Task)
        onRequest ()
        task

    member _.ReadResource(url: string) =
        match recordings.TryGetValue url with
        | true, response -> response
        | _ -> failwithf "No recorded resource for %s" url

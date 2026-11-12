/// Native media ownership for one document. The current decoder reports unsupported
/// formats; this owner preserves that behavior without retaining appended media bytes.
module App.DocumentMediaServices

open System
open System.Collections.Generic

type Session() =
    let gate = obj()
    let videoSessions = Dictionary<int, int>()
    let appendedBytes = Dictionary<int, int64>()
    let mseSessions = Dictionary<int, int>()
    let opened = HashSet<int>()
    let mutable nextMseId = 0
    let mutable disposed = false

    let ensureOpen () =
        if disposed then raise (ObjectDisposedException("DocumentMediaServices.Session"))

    let trigger mseId decoderId =
        if opened.Add mseId then Platform.VideoDecode.triggerDeferredOpen decoderId

    // Managed DOM adapters use opaque handles; the worker broker uses resource IDs.
    member _.VideoSessions = videoSessions
    member _.Contains(mseId: int) = lock gate (fun () -> not disposed && appendedBytes.ContainsKey mseId)
    member _.IsSharedDecoder(decoderId: int) = lock gate (fun () -> mseSessions.ContainsValue decoderId)
    member _.Bytes(mseId: int) =
        lock gate (fun () ->
            match appendedBytes.TryGetValue mseId with
            | true, count -> count
            | _ -> 0L)

    member _.Create() =
        lock gate (fun () ->
            ensureOpen()
            if nextMseId = Int32.MaxValue then invalidOp "MediaSource IDs exhausted"
            nextMseId <- nextMseId + 1
            appendedBytes.Add(nextMseId, 0L)
            nextMseId)

    member _.Attach(mseId: int, targetId: int) =
        lock gate (fun () ->
            ensureOpen()
            match appendedBytes.TryGetValue mseId with
            | false, _ -> invalidArg "mseId" "MediaSource does not belong to this document"
            | true, count ->
                match mseSessions.TryGetValue mseId with
                | true, decoderId -> decoderId
                | _ ->
                    let decoderId = Platform.VideoDecode.allocateSessionId()
                    Platform.VideoDecode.openVideoDeferred decoderId targetId
                    mseSessions.Add(mseId, decoderId)
                    if count > 0L then
                        Platform.VideoDecode.appendStreamBytes decoderId count
                        trigger mseId decoderId
                    decoderId)

    member _.Append(mseId: int, segments: ArraySegment<byte> list) =
        lock gate (fun () ->
            ensureOpen()
            match appendedBytes.TryGetValue mseId with
            | false, _ -> false
            | true, total ->
                let mutable count = 0L
                for segment in segments do
                    if int64 segment.Count > Int64.MaxValue - count then invalidArg "segments" "Media payload length overflow"
                    count <- count + int64 segment.Count
                if count > Int64.MaxValue - total then invalidArg "segments" "MediaSource byte count overflow"
                appendedBytes.[mseId] <- total + count
                match mseSessions.TryGetValue mseId with
                | true, decoderId ->
                    Platform.VideoDecode.appendStreamBytes decoderId count
                    trigger mseId decoderId
                | _ -> ()
                true)

    member _.End(mseId: int) =
        lock gate (fun () ->
            ensureOpen()
            if not (appendedBytes.ContainsKey mseId) then false
            else
                match mseSessions.TryGetValue mseId with
                | true, decoderId ->
                    Platform.VideoDecode.endStream decoderId
                    trigger mseId decoderId
                | _ -> ()
                true)

    member _.ReleaseDecoder(decoderId: int) =
        lock gate (fun () ->
            if decoderId > 0 then
                let sources =
                    mseSessions |> Seq.choose (fun pair -> if pair.Value = decoderId then Some pair.Key else None) |> Seq.toArray
                let targets =
                    videoSessions |> Seq.choose (fun pair -> if pair.Value = decoderId then Some pair.Key else None) |> Seq.toArray
                for id in sources do
                    mseSessions.Remove id |> ignore
                    appendedBytes.Remove id |> ignore
                    opened.Remove id |> ignore
                for id in targets do videoSessions.Remove id |> ignore
                if sources.Length <> 0 || targets.Length <> 0 then
                    Platform.VideoDecode.closeSession decoderId)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                if not disposed then
                    disposed <- true
                    let decoders = HashSet<int>(mseSessions.Values)
                    for id in videoSessions.Values do decoders.Add id |> ignore
                    videoSessions.Clear()
                    appendedBytes.Clear()
                    mseSessions.Clear()
                    opened.Clear()
                    for id in decoders do Platform.VideoDecode.closeSession id)

/// Document-scoped MediaSource bookkeeping and live ISO-BMFF/WebM buffer timeline tracking.
module App.DocumentMediaServices

open System
open System.Collections.Generic

type private TrackTimeline = {
    mutable Timescale: uint32
    mutable DefaultSampleDuration: uint32
    mutable WebmTimecodeScaleNs: int64
    mutable BufferedStartSec: float
    mutable BufferedEndSec: float
    mutable HasRange: bool
}

type private MseState = {
    Video: TrackTimeline
    Audio: TrackTimeline
    PendingVideoChunks: ResizeArray<byte[]>
    mutable Ended: bool
}

let private newTimeline () =
    { Timescale = 0u; DefaultSampleDuration = 0u; WebmTimecodeScaleNs = 1_000_000L
      BufferedStartSec = 0.0; BufferedEndSec = 0.0; HasRange = false }

let private readU32BE (b: byte[]) off =
    (uint32 b.[off] <<< 24) ||| (uint32 b.[off + 1] <<< 16) ||| (uint32 b.[off + 2] <<< 8) ||| uint32 b.[off + 3]

let private readU64BE (b: byte[]) off =
    (uint64 (readU32BE b off) <<< 32) ||| uint64 (readU32BE b (off + 4))

let private tagIs (b: byte[]) off (tag: string) =
    b.[off] = byte tag.[0] && b.[off + 1] = byte tag.[1] && b.[off + 2] = byte tag.[2] && b.[off + 3] = byte tag.[3]

let private boxBounds (b: byte[]) off limit =
    if off + 8 > limit then ValueNone
    else
        let sz32 = readU32BE b off
        if sz32 = 1u then
            if off + 16 > limit then ValueNone
            else
                let sz64 = readU64BE b (off + 8)
                if sz64 < 16UL || sz64 > uint64 (limit - off) then ValueNone
                else ValueSome (off + 16, off + int sz64)
        elif sz32 = 0u then ValueSome (off + 8, limit)
        elif sz32 >= 8u && int64 sz32 <= int64 (limit - off) then ValueSome (off + 8, off + int sz32)
        else ValueNone

let private parseMoovContainers (tl: TrackTimeline) (b: byte[]) startPos endPos =
    let rec walkContainers p stop =
        let mutable off = p
        while off + 8 <= stop do
            match boxBounds b off stop with
            | ValueNone -> off <- stop
            | ValueSome (payload, boxEnd) ->
                if tagIs b (off + 4) "trak" || tagIs b (off + 4) "mdia" || tagIs b (off + 4) "mvex" then
                    walkContainers payload boxEnd
                elif tagIs b (off + 4) "mdhd" && payload + 20 <= boxEnd then
                    let ver = b.[payload]
                    let ts =
                        if ver = 0uy && payload + 20 <= boxEnd then readU32BE b (payload + 12)
                        elif ver = 1uy && payload + 28 <= boxEnd then readU32BE b (payload + 20)
                        else 0u
                    if ts > 0u then tl.Timescale <- ts
                elif tagIs b (off + 4) "trex" && payload + 16 <= boxEnd then
                    let defDur = readU32BE b (payload + 12)
                    if defDur > 0u then tl.DefaultSampleDuration <- defDur
                off <- boxEnd
    walkContainers startPos endPos

let private parseMoofTimeline (tl: TrackTimeline) (b: byte[]) startPos endPos =
    let mutable tfhdDefault = 0u
    let mutable tfdtTime = 0UL
    let mutable hasTfdt = false
    let mutable totalSampleDur = 0L
    let rec walkMoof p stop =
        let mutable off = p
        while off + 8 <= stop do
            match boxBounds b off stop with
            | ValueNone -> off <- stop
            | ValueSome (payload, boxEnd) ->
                if tagIs b (off + 4) "traf" then
                    walkMoof payload boxEnd
                elif tagIs b (off + 4) "tfhd" && payload + 8 <= boxEnd then
                    let flags = (int b.[payload + 1] <<< 16) ||| (int b.[payload + 2] <<< 8) ||| int b.[payload + 3]
                    let mutable q = payload + 8
                    if flags &&& 0x000001 <> 0 then q <- q + 8
                    if flags &&& 0x000002 <> 0 then q <- q + 4
                    if flags &&& 0x000008 <> 0 && q + 4 <= boxEnd then
                        tfhdDefault <- readU32BE b q
                elif tagIs b (off + 4) "tfdt" && payload + 8 <= boxEnd then
                    let ver = b.[payload]
                    if ver = 0uy && payload + 8 <= boxEnd then
                        tfdtTime <- uint64 (readU32BE b (payload + 4))
                        hasTfdt <- true
                    elif ver = 1uy && payload + 12 <= boxEnd then
                        tfdtTime <- readU64BE b (payload + 4)
                        hasTfdt <- true
                elif tagIs b (off + 4) "trun" && payload + 8 <= boxEnd then
                    let flags = (int b.[payload + 1] <<< 16) ||| (int b.[payload + 2] <<< 8) ||| int b.[payload + 3]
                    let sampleCount = int (readU32BE b (payload + 4))
                    let mutable q = payload + 8
                    if flags &&& 0x000001 <> 0 then q <- q + 4
                    if flags &&& 0x000004 <> 0 then q <- q + 4
                    let defDur = if tfhdDefault > 0u then tfhdDefault else tl.DefaultSampleDuration
                    if flags &&& 0x000100 <> 0 then
                        let stride =
                            4
                            + (if flags &&& 0x000200 <> 0 then 4 else 0)
                            + (if flags &&& 0x000400 <> 0 then 4 else 0)
                            + (if flags &&& 0x000800 <> 0 then 4 else 0)
                        let mutable i = 0
                        while i < sampleCount && q + 4 <= boxEnd do
                            totalSampleDur <- totalSampleDur + int64 (readU32BE b q)
                            q <- q + stride
                            i <- i + 1
                    elif sampleCount > 0 && defDur > 0u then
                        totalSampleDur <- totalSampleDur + int64 sampleCount * int64 defDur
                off <- boxEnd
    walkMoof startPos endPos
    if hasTfdt && tl.Timescale > 0u then
        let startSec = float tfdtTime / float tl.Timescale
        let durSec = if totalSampleDur > 0L then float totalSampleDur / float tl.Timescale else 0.0
        let endSec = max (startSec + durSec) (startSec + 0.04)
        tl.BufferedStartSec <- if tl.HasRange then min tl.BufferedStartSec startSec else startSec
        tl.BufferedEndSec <- max tl.BufferedEndSec endSec
        tl.HasRange <- true

let private updateWebmTimeline (tl: TrackTimeline) (b: byte[]) =
    let mutable i = 0
    while i + 8 <= b.Length do
        // Cluster element ID: 0x1F 0x43 0xB6 0x75, followed by Timecode ID 0xE7.
        if b.[i] = 0x1Fuy && b.[i + 1] = 0x43uy && b.[i + 2] = 0xB6uy && b.[i + 3] = 0x75uy then
            let mutable j = i + 4
            if j < b.Length && b.[j] <> 0uy then
                let mutable m = 0x80uy
                let mutable l = 1
                while m <> 0uy && (b.[j] &&& m) = 0uy do
                    m <- m >>> 1
                    l <- l + 1
                j <- j + l
                if j + 2 <= b.Length && b.[j] = 0xE7uy then
                    let szByte = b.[j + 1]
                    let sz = int (szByte &&& 0x7Fuy)
                    if sz >= 1 && sz <= 8 && j + 2 + sz <= b.Length then
                        let mutable tc = 0UL
                        for k in 0 .. sz - 1 do
                            tc <- (tc <<< 8) ||| uint64 b.[j + 2 + k]
                        let sec = float tc * float tl.WebmTimecodeScaleNs / 1_000_000_000.0
                        tl.BufferedEndSec <- max tl.BufferedEndSec (sec + 0.1)
                        tl.HasRange <- true
        i <- i + 1

let private updateTimeline (tl: TrackTimeline) (chunk: byte[]) =
    let mutable off = 0
    let mutable sawIso = false
    while off + 8 <= chunk.Length do
        match boxBounds chunk off chunk.Length with
        | ValueNone -> off <- chunk.Length
        | ValueSome (payload, boxEnd) ->
            if tagIs chunk (off + 4) "moov" then
                sawIso <- true
                parseMoovContainers tl chunk payload boxEnd
            elif tagIs chunk (off + 4) "moof" then
                sawIso <- true
                parseMoofTimeline tl chunk payload boxEnd
            elif tagIs chunk (off + 4) "ftyp" || tagIs chunk (off + 4) "styp" || tagIs chunk (off + 4) "mdat" then
                sawIso <- true
            off <- boxEnd
    if not sawIso then
        updateWebmTimeline tl chunk

type Session() =
    let gate = obj()
    let videoSessions = Dictionary<int, int>()
    let appendedBytes = Dictionary<int, int64>()
    let mseStates = Dictionary<int, MseState>()
    let mseSessions = Dictionary<int, int>()
    let mutable nextMseId = 0
    let mutable disposed = false

    let ensureOpen () =
        if disposed then raise (ObjectDisposedException("DocumentMediaServices.Session"))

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
            mseStates.Add(nextMseId, { Video = newTimeline(); Audio = newTimeline(); PendingVideoChunks = ResizeArray(); Ended = false })
            nextMseId)

    member _.Attach(mseId: int, targetId: int, ?onChanged: unit -> unit) =
        lock gate (fun () ->
            ensureOpen()
            match mseStates.TryGetValue mseId with
            | false, _ -> invalidArg "mseId" "MediaSource does not belong to this document"
            | true, state ->
                match mseSessions.TryGetValue mseId with
                | true, decoderId -> decoderId
                | _ ->
                    let decoderId = Platform.VideoDecode.allocateSessionId()
                    Platform.VideoDecode.openVideoStream decoderId targetId (defaultArg onChanged ignore)
                    mseSessions.Add(mseId, decoderId)
                    for chunk in state.PendingVideoChunks do
                        Platform.VideoDecode.appendStreamChunk decoderId chunk
                    state.PendingVideoChunks.Clear()
                    if state.Ended then
                        Platform.VideoDecode.endStream decoderId
                    decoderId)

    /// Positive rawMseId appends to the video buffer; negative rawMseId tracks audio timeline only.
    /// Returns 0 on failure, 1 when accepted without known timestamps, or 1 + max(1, ms) when buffered.
    member _.Append(rawMseId: int, segments: ArraySegment<byte> list) : int =
        lock gate (fun () ->
            ensureOpen()
            let mseId = if rawMseId = Int32.MinValue then 0 else abs rawMseId
            if mseId <= 0 then 0
            else
                match appendedBytes.TryGetValue mseId, mseStates.TryGetValue mseId with
                | (true, total), (true, state) ->
                    let mutable count = 0L
                    for segment in segments do
                        if int64 segment.Count > Int64.MaxValue - count then invalidArg "segments" "Media payload length overflow"
                        count <- count + int64 segment.Count
                    if count > int64 Platform.VideoDecode.maxDirectSourceBytes then 0
                    elif count = 0L then 1
                    else
                        if count > Int64.MaxValue - total then invalidArg "segments" "MediaSource byte count overflow"
                        let chunk = Array.zeroCreate<byte> (int count)
                        let mutable off = 0
                        for segment in segments do
                            if segment.Count > 0 then
                                Array.Copy(segment.Array, segment.Offset, chunk, off, segment.Count)
                                off <- off + segment.Count
                        if rawMseId > 0 then
                            appendedBytes.[mseId] <- total + count
                            updateTimeline state.Video chunk
                            match mseSessions.TryGetValue mseId with
                            | true, decoderId -> Platform.VideoDecode.appendStreamChunk decoderId chunk
                            | _ -> state.PendingVideoChunks.Add(chunk)
                            if state.Video.HasRange then
                                1 + max 1 (int (min 2_000_000_000.0 (state.Video.BufferedEndSec * 1000.0)))
                            else 1
                        else
                            updateTimeline state.Audio chunk
                            if state.Audio.HasRange then
                                1 + max 1 (int (min 2_000_000_000.0 (state.Audio.BufferedEndSec * 1000.0)))
                            else 1
                | _ -> 0)

    member _.End(mseId: int) =
        lock gate (fun () ->
            ensureOpen()
            match mseStates.TryGetValue mseId with
            | false, _ -> false
            | true, state ->
                state.Ended <- true
                match mseSessions.TryGetValue mseId with
                | true, decoderId -> Platform.VideoDecode.endStream decoderId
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
                    mseStates.Remove id |> ignore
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
                    mseStates.Clear()
                    mseSessions.Clear()
                    for id in decoders do Platform.VideoDecode.closeSession id)

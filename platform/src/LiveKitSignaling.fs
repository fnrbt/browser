/// Minimal LiveKit signaling protocol — protobuf over WebSocket.
/// Only implements the subset needed for joining as a subscriber (receive-only).
module Platform.LiveKitSignaling

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Security.Cryptography
open Rbt.Http.WebSocket

// ============================================================================
// Minimal protobuf wire format (byte[] based, no Span)
// ============================================================================

module Protobuf =
    let writeVarint (ms: MemoryStream) (v: uint64) =
        let mutable v = v
        while v >= 128UL do
            ms.WriteByte(byte (v ||| 128UL))
            v <- v >>> 7
        ms.WriteByte(byte v)

    let writeTag (ms: MemoryStream) (field: int) (wireType: int) =
        writeVarint ms (uint64 ((field <<< 3) ||| wireType))

    let writeString (ms: MemoryStream) (field: int) (s: string) =
        if not (String.IsNullOrEmpty s) then
            let bytes = Encoding.UTF8.GetBytes(s)
            writeTag ms field 2
            writeVarint ms (uint64 bytes.Length)
            ms.Write(bytes, 0, bytes.Length)

    let writeSubMessage (ms: MemoryStream) (field: int) (builder: MemoryStream -> unit) =
        let sub = new MemoryStream()
        builder sub
        let data = sub.ToArray()
        writeTag ms field 2
        writeVarint ms (uint64 data.Length)
        ms.Write(data, 0, data.Length)

    let readVarint (data: byte[]) (offset: byref<int>) : uint64 =
        let mutable result = 0UL
        let mutable shift = 0
        while offset < data.Length && data.[offset] >= 128uy do
            result <- result ||| (uint64 (data.[offset] &&& 0x7Fuy) <<< shift)
            shift <- shift + 7
            offset <- offset + 1
        if offset < data.Length then
            result <- result ||| (uint64 data.[offset] <<< shift)
            offset <- offset + 1
        result

    let skipField (data: byte[]) (offset: byref<int>) (wireType: int) =
        match wireType with
        | 0 -> readVarint data &offset |> ignore
        | 1 -> offset <- offset + 8
        | 2 -> let len = int (readVarint data &offset) in offset <- offset + len
        | 5 -> offset <- offset + 4
        | _ -> ()

    /// Iterate fields in a protobuf message. Returns list of (fieldNum, wireType, dataOffset, dataLen).
    let iterFields (data: byte[]) (startOff: int) (endOff: int) : (int * int * int) list =
        let mutable off = startOff
        let mutable fields = []
        while off < endOff do
            let tag = readVarint data &off
            let field = int (tag >>> 3)
            let wireType = int (tag &&& 7UL)
            let valueOff = off
            skipField data &off wireType
            fields <- (field, wireType, valueOff) :: fields
        List.rev fields

    let readLenPrefixed (data: byte[]) (off: int) : (int * int) =
        let mutable o = off
        let len = int (readVarint data &o)
        (o, len)

    let readStringAt (data: byte[]) (off: int) : string =
        let (start, len) = readLenPrefixed data off
        Encoding.UTF8.GetString(data, start, len)

    let readVarintAt (data: byte[]) (off: int) : uint64 =
        let mutable o = off
        readVarint data &o

// ============================================================================
// LiveKit message types
// ============================================================================

type LkSessionDescription = { Type: string; Sdp: string }
type LkTrickleRequest = { CandidateInit: string; Target: int }

type LkSignalResponse =
    | Join
    | Offer of LkSessionDescription
    | Answer of LkSessionDescription
    | Trickle of LkTrickleRequest
    | Update
    | Ping of timestamp: int64
    | Leave
    | Other of fieldNum: int

// ============================================================================
// Decoders
// ============================================================================

let private parseSessionDescription (data: byte[]) (off: int) (len: int) : LkSessionDescription =
    let mutable sdpType = ""
    let mutable sdp = ""
    let fields = Protobuf.iterFields data off (off + len)
    for (field, wt, voff) in fields do
        if field = 1 && wt = 2 then sdpType <- Protobuf.readStringAt data voff
        elif field = 2 && wt = 2 then sdp <- Protobuf.readStringAt data voff
    { Type = sdpType; Sdp = sdp }

let private parseTrickle (data: byte[]) (off: int) (len: int) : LkTrickleRequest =
    let mutable candidate = ""
    let mutable target = 0
    let fields = Protobuf.iterFields data off (off + len)
    for (field, wt, voff) in fields do
        if field = 1 && wt = 2 then candidate <- Protobuf.readStringAt data voff
        elif field = 2 && wt = 0 then target <- int (Protobuf.readVarintAt data voff)
    { CandidateInit = candidate; Target = target }

let parseSignalResponse (data: byte[]) : LkSignalResponse =
    let fields = Protobuf.iterFields data 0 data.Length
    let mutable result = Other 0
    for (field, wt, voff) in fields do
        if wt = 2 then
            let (start, len) = Protobuf.readLenPrefixed data voff
            match field with
            | 1 -> result <- Join
            | 2 -> result <- Answer (parseSessionDescription data start len)
            | 3 -> result <- Offer (parseSessionDescription data start len)
            | 4 -> result <- Trickle (parseTrickle data start len)
            | 5 -> result <- Update
            | 8 -> result <- Leave
            | 16 ->
                // ping_req: Ping message (submessage with timestamp field 1)
                let mutable ts = 0L
                let subFields = Protobuf.iterFields data start (start + len)
                for (sf, sw, sv) in subFields do
                    if sf = 1 && sw = 0 then ts <- int64 (Protobuf.readVarintAt data sv)
                result <- Ping ts
            | _ -> result <- Other field
        elif wt = 0 then
            match field with
            | 18 -> () // deprecated pong (varint)
            | _ -> ()
    result

// ============================================================================
// Encoders
// ============================================================================

let encodeAnswer (sdpType: string) (sdp: string) : byte[] =
    use ms = new MemoryStream()
    Protobuf.writeSubMessage ms 2 (fun sub ->
        Protobuf.writeString sub 1 sdpType
        Protobuf.writeString sub 2 sdp)
    ms.ToArray()

/// Encode SignalRequest.offer (field 1 = SessionDescription) for publisher PC
let encodeOffer (sdpType: string) (sdp: string) : byte[] =
    use ms = new MemoryStream()
    Protobuf.writeSubMessage ms 1 (fun sub ->
        Protobuf.writeString sub 1 sdpType
        Protobuf.writeString sub 2 sdp)
    ms.ToArray()

/// Encode SignalRequest.sync_state (field 12) — empty sync state
let encodeSyncState (subscriberAnswer: string) : byte[] =
    use ms = new MemoryStream()
    Protobuf.writeSubMessage ms 12 (fun sub ->
        // SyncState: field 1 = answer (SessionDescription), field 2 = subscription (empty)
        Protobuf.writeSubMessage sub 1 (fun sd ->
            Protobuf.writeString sd 1 "answer"
            Protobuf.writeString sd 2 subscriberAnswer)
        // field 4 = publish_tracks (empty), field 5 = data_channels (empty)
    )
    ms.ToArray()

/// Encode SignalRequest.ping_req (field 16) with Pong response
let encodePong (lastPingTimestamp: int64) : byte[] =
    use ms = new MemoryStream()
    // SignalRequest field 16 = ping_req... actually we need to send pong_resp which is field 20
    Protobuf.writeSubMessage ms 20 (fun sub ->
        // Pong message: field 1 = last_ping_timestamp, field 2 = timestamp
        Protobuf.writeTag sub 1 0
        Protobuf.writeVarint sub (uint64 lastPingTimestamp)
        Protobuf.writeTag sub 2 0
        Protobuf.writeVarint sub (uint64 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())))
    ms.ToArray()

let encodeTrickle (candidateInit: string) (target: int) : byte[] =
    use ms = new MemoryStream()
    Protobuf.writeSubMessage ms 3 (fun sub ->
        Protobuf.writeString sub 1 candidateInit
        if target <> 0 then
            Protobuf.writeTag sub 2 0
            Protobuf.writeVarint sub (uint64 target))
    ms.ToArray()

// ============================================================================
// JWT token generation (HS256)
// ============================================================================

let generateToken (apiKey: string) (apiSecret: string) (room: string) (identity: string) : string =
    let b64url (d: byte[]) = Convert.ToBase64String(d).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    let header = """{"alg":"HS256","typ":"JWT"}"""
    let now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    let payload = sprintf """{"exp":%d,"iss":"%s","sub":"%s","identity":"%s","name":"%s","nbf":%d,"video":{"room":"%s","roomJoin":true}}"""
                    (now + 3600L) apiKey identity identity identity now room
    let hb = b64url (Encoding.UTF8.GetBytes(header))
    let pb = b64url (Encoding.UTF8.GetBytes(payload))
    let toSign = hb + "." + pb
    use hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret))
    let signature = hmac.ComputeHash(Encoding.UTF8.GetBytes(toSign))
    hb + "." + pb + "." + b64url signature

// ============================================================================
// WebSocket connection
// ============================================================================

let connectWs (url: string) (token: string) (ct: CancellationToken) : Task<WsClient> =
    task {
        let uri = Uri($"{url}/rtc?access_token={token}&auto_subscribe=1&protocol=9")
        match! Platform.BrowserHttp.connectWebSocket uri [] [] ct with
        | Ok ws -> return ws
        | Error err -> return raise (Rbt.Http.FetchException err)
    }

let receiveMsg (ws: WsClient) (ct: CancellationToken) : Task<LkSignalResponse option> =
    task {
        try
            let chunks = ResizeArray<byte[]>()
            let mutable total = 0
            let mutable doneMsg = false
            let mutable valid = true
            while not doneMsg && valid do
                match! ws.ReceiveFrameAsync(ct) with
                | Ok (WsFrame.Data(WsOpcode.Binary, payload, fin)) ->
                    if payload.Length > 0 then
                        chunks.Add(payload.ToArray())
                        total <- total + payload.Length
                    if fin then doneMsg <- true
                | _ ->
                    valid <- false
            if valid && total > 0 then
                let data =
                    if chunks.Count = 1 then chunks.[0]
                    else
                        let joined = Array.zeroCreate<byte> total
                        let mutable off = 0
                        for c in chunks do
                            Array.Copy(c, 0, joined, off, c.Length)
                            off <- off + c.Length
                        joined
                let parsed = parseSignalResponse data
                let fields = Protobuf.iterFields data 0 data.Length
                let fieldNums = fields |> List.map (fun (f,_,_) -> string f) |> String.concat ","
                eprintfn "[LK-raw] %d bytes fields=[%s] → %A" data.Length fieldNums parsed
                return Some parsed
            else return None
        with _ -> return None
    }

let sendMsg (ws: WsClient) (data: byte[]) (ct: CancellationToken) : Task =
    task {
        match! ws.SendAsync(WsOpcode.Binary, ReadOnlyMemory<byte>(data), true, ct) with
        | Ok () -> ()
        | Error err -> return raise (Rbt.Http.FetchException err)
    }

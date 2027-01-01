/// Native rbt-os browser host target built on pure F#.
///
/// Wires together:
///   - Platform.BrowserPlatform (IBrowserEnvironment, IBrowserWindow, BlockDeviceOps)
///   - Storage.BlockDevice / Storage.StorageEngine / Storage.WebStorage (zero System.IO)
///   - Rbt.Tls (Fsssl.Connection / Fsssl.X509) for verified TLS 1.2 / 1.3 HTTPS
///   - Rbt.Http.SyncClient (synchronous HTTP/1.1 + redirects + decompression)
///   - Platform.SnapshotLoader (BLV4SNAP boot, relocation, trampoline & syscall dispatch)
///
/// Contains ZERO System.IO, ZERO task { }, ZERO Linux Rbt.Platform, ZERO Rbt.EventLoop.
module Platform.RbtOsBrowserHost

open Fsssl
open Fsssl.Constants
open Fsssl.Crypto
open Fsssl.Connection
open Platform.BrowserPlatform
open Platform.SnapshotLoader
open Rbt.Http.SyncClient
open Rbt.Platform.Caps
open Storage.BlockDevice
open Storage.WebStorage
open Storage.StorageEngine

// =========================================================================
// Pure-F# helpers
// =========================================================================

let private toLowerAscii (s: string) : string =
    let chars = Array.zeroCreate<char> s.Length
    for i = 0 to s.Length - 1 do
        let c = s.[i]
        chars.[i] <- if c >= 'A' && c <= 'Z' then char (int c + 32) else c
    System.String(chars)

let private eqIgnoreCaseAscii (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            let ca = a.[i]
            let cb = b.[i]
            let la = if ca >= 'A' && ca <= 'Z' then int ca + 32 else int ca
            let lb = if cb >= 'A' && cb <= 'Z' then int cb + 32 else int cb
            if la <> lb then eq <- false
            i <- i + 1
        eq

let private defaultCookiePath (pathAndQuery: string) : string =
    let q = pathAndQuery.IndexOf('?')
    let path = if q >= 0 then pathAndQuery.Substring(0, q) else pathAndQuery
    if path.Length = 0 || path.[0] <> '/' then "/"
    else
        let mutable lastSlash = 0
        for i = 0 to path.Length - 1 do
            if path.[i] = '/' then lastSlash <- i
        if lastSlash = 0 then "/" else path.Substring(0, lastSlash)

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable i = 0
        let mutable ok = true
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private fmtInt (n: int) : string =
    if n = 0 then "0"
    else
        let neg = n < 0
        let mutable v = if neg then -int64 n else int64 n
        let tmp = Array.zeroCreate<char> 16
        let mutable len = 0
        while v > 0L do
            tmp.[len] <- char (int '0' + int (v % 10L))
            v <- v / 10L
            len <- len + 1
        let total = if neg then len + 1 else len
        let out = Array.zeroCreate<char> total
        let mutable d = 0
        if neg then
            out.[0] <- '-'
            d <- 1
        for i = 0 to len - 1 do
            out.[d + i] <- tmp.[len - 1 - i]
        System.String(out)

let private copyBytesSlice (src: byte[]) (off: int) (len: int) : byte[] =
    if len <= 0 then Array.empty<byte>
    else
        let dst = Array.zeroCreate<byte> len
        for i = 0 to len - 1 do
            dst.[i] <- src.[off + i]
        dst

let private bytesEq (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            if a.[i] <> b.[i] then eq <- false
            i <- i + 1
        eq

// =========================================================================
// Pure-F# Rbt.Tls (v0.3.0) SyncConnector (verified TLS 1.2 / 1.3)
// =========================================================================

type RawTcpTransport = {
    Send: byte[] -> int -> int -> Result<int, string>
    Recv: byte[] -> int -> int -> Result<int, string>
    Close: unit -> unit
}

type RawTcpConnector = string -> int -> int -> Result<RawTcpTransport, string>

let private tlsSupportedSuites =
    [ CipherSuite.TLS_AES_128_GCM_SHA256
      CipherSuite.TLS_AES_256_GCM_SHA384
      CipherSuite.TLS_CHACHA20_POLY1305_SHA256 ] @ tls12CipherSuites

let private tlsSupportedGroups =
    [ NamedGroup.x25519
      NamedGroup.secp256r1
      NamedGroup.secp384r1 ]

let private tlsSupportedSchemes =
    [ SignatureScheme.ecdsa_secp256r1_sha256
      SignatureScheme.ecdsa_secp384r1_sha384
      SignatureScheme.ecdsa_secp521r1_sha512
      SignatureScheme.rsa_pss_rsae_sha256
      SignatureScheme.rsa_pss_rsae_sha384
      SignatureScheme.rsa_pss_rsae_sha512
      SignatureScheme.rsa_pkcs1_sha256
      SignatureScheme.rsa_pkcs1_sha384
      SignatureScheme.rsa_pkcs1_sha512 ]

let private pubKeyEq (a: X509.PublicKey) (b: X509.PublicKey) : bool =
    match a, b with
    | X509.Rsa (ma, ea), X509.Rsa (mb, eb) -> ea = eb && bytesEq ma mb
    | X509.Ec (oa, pa), X509.Ec (ob, pb) -> oa = ob && bytesEq pa pb
    | _ -> false

let private sigAlgToScheme (pub: X509.PublicKey) (alg: X509.SigAlg) : int option =
    match pub, alg with
    | X509.Rsa _, X509.RsaPkcs1Sha256 -> Some SignatureScheme.rsa_pkcs1_sha256
    | X509.Rsa _, X509.RsaPkcs1Sha384 -> Some SignatureScheme.rsa_pkcs1_sha384
    | X509.Rsa _, X509.RsaPkcs1Sha512 -> Some SignatureScheme.rsa_pkcs1_sha512
    | X509.Rsa _, X509.RsaPssSha256 -> Some SignatureScheme.rsa_pss_rsae_sha256
    | X509.Rsa _, X509.RsaPssSha384 -> Some SignatureScheme.rsa_pss_rsae_sha384
    | X509.Rsa _, X509.RsaPssSha512 -> Some SignatureScheme.rsa_pss_rsae_sha512
    | X509.Ec (oid, _), X509.EcdsaSha256 when oid = X509.oidP256 -> Some SignatureScheme.ecdsa_secp256r1_sha256
    | X509.Ec (oid, _), X509.EcdsaSha384 when oid = X509.oidP384 -> Some SignatureScheme.ecdsa_secp384r1_sha384
    | X509.Ec (oid, _), X509.EcdsaSha512 when oid = X509.oidP521 -> Some SignatureScheme.ecdsa_secp521r1_sha512
    | _ -> None

let private loadTrustAnchors (pemBytes: byte[]) : Result<X509.Certificate list, string> =
    if pemBytes.Length = 0 then
        Error "TLS: empty trust anchor bundle"
    else
        match X509.parsePemBundle pemBytes with
        | Error err -> Error ("TLS: trust anchor PEM parse failed: " + err)
        | Ok ders ->
            if List.isEmpty ders then
                Error "TLS: no certificates in trust anchor bundle"
            else
                let rec parseAll (remaining: byte[] list) (acc: X509.Certificate list) =
                    match remaining with
                    | [] -> Ok (List.rev acc)
                    | der :: rest ->
                        match X509.parseCertificate der with
                        | Error err -> Error ("TLS: trust anchor cert parse failed: " + err)
                        | Ok cert ->
                            match cert.BasicConstraints with
                            | Some { IsCa = true } -> parseAll rest (cert :: acc)
                            | _ -> Error "TLS: trust anchor bundle contains non-CA certificate"
                parseAll ders []

let private verifyCertChainWithCrypto
    (crypto: CryptoProvider)
    (anchors: X509.Certificate list)
    (nowUnixSec: int64)
    (host: string)
    (derChain: byte[] list)
    : Result<int64, string> =
    // Collect (PublicKey, DER) pairs for all trust anchors and chain certs so
    // X509.verifyChain's signature callback can delegate directly to
    // crypto.VerifySignature (no ambient trust store, no bypassed signatures).
    let mutable keyDers : (X509.PublicKey * byte[]) list = []
    for a in anchors do
        keyDers <- (a.PublicKey, a.Raw) :: keyDers
    for der in derChain do
        match X509.parseCertificate der with
        | Ok cert -> keyDers <- (cert.PublicKey, der) :: keyDers
        | Error _ -> ()
    let findDer (pub: X509.PublicKey) : byte[] option =
        let rec loop xs =
            match xs with
            | [] -> None
            | (k, d) :: rest -> if pubKeyEq k pub then Some d else loop rest
        loop keyDers
    let verifySig (pub: X509.PublicKey) (alg: X509.SigAlg) (tbs: byte[]) (signature: byte[]) : bool =
        match findDer pub, sigAlgToScheme pub alg with
        | Some certDer, Some scheme -> crypto.VerifySignature certDer scheme tbs signature
        | _ -> false
    X509.verifyChain verifySig anchors nowUnixSec (Some host) derChain

type private TlsConnState = {
    Raw: RawTcpTransport
    Tls: TlsConnection
    RecvBuf: byte[]
    mutable PendingFront: byte[] list
    mutable PendingBack: byte[] list
    mutable PendingOff: int
    mutable Connected: bool
    mutable PeerClosed: bool
    mutable Failed: bool
    mutable LastError: string
}

let private rawSendAll (raw: RawTcpTransport) (data: byte[]) : Result<unit, string> =
    let mutable off = 0
    let mutable err : string option = None
    while err.IsNone && off < data.Length do
        match raw.Send data off (data.Length - off) with
        | Ok n when n > 0 -> off <- off + n
        | Ok _ -> err <- Some "TLS: transport send returned 0 bytes"
        | Error e -> err <- Some e
    match err with
    | Some e -> Error e
    | None -> Ok ()

let private enqueuePending (st: TlsConnState) (chunk: byte[]) =
    if chunk.Length > 0 then
        st.PendingBack <- chunk :: st.PendingBack

let private drainPending (st: TlsConnState) (dst: byte[]) (off: int) (len: int) : int =
    let mutable copied = 0
    let mutable go = true
    while go && copied < len do
        match st.PendingFront with
        | [] ->
            match st.PendingBack with
            | [] -> go <- false
            | back ->
                st.PendingFront <- List.rev back
                st.PendingBack <- []
                st.PendingOff <- 0
        | head :: rest ->
            let avail = head.Length - st.PendingOff
            let n = if avail < len - copied then avail else len - copied
            for i = 0 to n - 1 do
                dst.[off + copied + i] <- head.[st.PendingOff + i]
            copied <- copied + n
            st.PendingOff <- st.PendingOff + n
            if st.PendingOff >= head.Length then
                st.PendingFront <- rest
                st.PendingOff <- 0
    copied

let private processTlsEvents (st: TlsConnState) (res: IoResult) =
    if res.Send.Length > 0 then
        match rawSendAll st.Raw res.Send with
        | Ok () -> ()
        | Error e ->
            st.Failed <- true
            if st.LastError.Length = 0 then st.LastError <- e
    for ev in res.Events do
        match ev with
        | HandshakeComplete -> st.Connected <- true
        | ApplicationData d -> enqueuePending st d
        | PeerClosed -> st.PeerClosed <- true
        | LocalFatalAlert code ->
            st.Failed <- true
            if st.LastError.Length = 0 then
                st.LastError <- "TLS local fatal alert " + fmtInt code
        | PeerAlert (level, code) ->
            if level = AlertLevel.fatal || code <> Alert.userCanceled then
                st.Failed <- true
                if st.LastError.Length = 0 then
                    st.LastError <- "TLS peer alert " + fmtInt level + "/" + fmtInt code
        | _ -> ()

let private makeTlsTransport (st: TlsConnState) : SyncTransport =
    { Send = fun buf off len ->
          if st.Failed || not st.Connected then
              Error (if st.LastError.Length > 0 then st.LastError else "TLS connection not open")
          elif len < 0 || off < 0 || off > buf.Length - len then
              Error "TLS send buffer range out of bounds"
          elif len = 0 then
              Ok 0
          else
              let mutable sent = 0
              let mutable err : string option = None
              while err.IsNone && sent < len do
                  let rem = len - sent
                  let n = if rem > 16384 then 16384 else rem
                  let chunk = copyBytesSlice buf (off + sent) n
                  let wire = st.Tls.Send chunk
                  match rawSendAll st.Raw wire with
                  | Ok () -> sent <- sent + n
                  | Error e ->
                      st.Failed <- true
                      st.LastError <- e
                      err <- Some e
              match err with
              | Some e -> Error e
              | None -> Ok sent
      Recv = fun buf off len ->
          if len < 0 || off < 0 || off > buf.Length - len then
              Error "TLS recv buffer range out of bounds"
          elif len = 0 then
              Ok 0
          else
              let first = drainPending st buf off len
              if first > 0 then Ok first
              elif st.PeerClosed then Ok 0
              elif st.Failed then
                  Error (if st.LastError.Length > 0 then st.LastError else "TLS connection failed")
              else
                  let mutable result : Result<int, string> option = None
                  while result.IsNone do
                      match st.Raw.Recv st.RecvBuf 0 st.RecvBuf.Length with
                      | Error e ->
                          st.Failed <- true
                          st.LastError <- e
                          result <- Some (Error e)
                      | Ok 0 ->
                          // TCP EOF without authenticated TLS close_notify must fail closed.
                          st.Failed <- true
                          let msg = "TLS connection closed without close_notify"
                          st.LastError <- msg
                          result <- Some (Error msg)
                      | Ok n ->
                          let chunk = copyBytesSlice st.RecvBuf 0 n
                          let res = st.Tls.Receive chunk
                          processTlsEvents st res
                          let got = drainPending st buf off len
                          if got > 0 then result <- Some (Ok got)
                          elif st.PeerClosed then result <- Some (Ok 0)
                          elif st.Failed then
                              result <- Some (Error (if st.LastError.Length > 0 then st.LastError else "TLS receive failed"))
                  match result with
                  | Some r -> r
                  | None -> Error "TLS receive aborted"
      Close = fun () ->
          if st.Connected && not st.Failed then
              let wire = st.Tls.Close()
              if wire.Length > 0 then
                  match rawSendAll st.Raw wire with
                  | Ok () -> ()
                  | Error _ -> ()
          st.Failed <- true
          st.Raw.Close () }

/// Build a pure-F# `Rbt.Http.SyncClient.SyncConnector` backed by `RawTcpConnector`
/// and `Rbt.Tls` (`Fsssl.Connection`).
///   - For `useTls = false`: wraps `RawTcpTransport` directly.
///   - For `useTls = true`: performs a full TLS 1.2 / 1.3 client handshake with
///     SNI and strict X.509 certificate verification against `trustAnchorsPem ()`
///     and `nowSec ()`. Fails closed on any error — never falls back to plaintext.
let makeTlsSyncConnector
    (tcp: RawTcpConnector)
    (crypto: CryptoProvider)
    (trustAnchorsPem: unit -> byte[])
    (nowSec: unit -> int64)
    : SyncConnector =
    fun (host: string) (port: int) (useTls: bool) (timeoutMs: int) ->
        match tcp host port timeoutMs with
        | Error e -> Error e
        | Ok raw ->
            if not useTls then
                Ok { Send = raw.Send; Recv = raw.Recv; Close = raw.Close }
            elif host.Length = 0 || host.Length > 253 then
                raw.Close ()
                Error "TLS: invalid server hostname"
            else
                let now = nowSec ()
                if now <= 0L then
                    raw.Close ()
                    Error "TLS: invalid wall-clock timestamp"
                else
                    match loadTrustAnchors (trustAnchorsPem ()) with
                    | Error e ->
                        raw.Close ()
                        Error e
                    | Ok anchors ->
                        let mutable verifyErr = ""
                        let cfg : ClientConfig = {
                            ServerName = Some host
                            CipherSuites = tlsSupportedSuites
                            SupportedGroups = tlsSupportedGroups
                            SupportedSignatureSchemes = tlsSupportedSchemes
                            VerifyCertificate = fun chain ->
                                match verifyCertChainWithCrypto crypto anchors now host chain with
                                | Ok _ -> true
                                | Error msg ->
                                    verifyErr <- msg
                                    false
                            ClientCertificate = None
                            KeyShareGroups = Some [ NamedGroup.x25519 ]
                            Resume = None
                            EarlyData = None
                        }
                        let tls = TlsConnection.CreateClient(crypto, cfg, applicationProtocols = [ "http/1.1" ])
                        let st : TlsConnState = {
                            Raw = raw
                            Tls = tls
                            RecvBuf = Array.zeroCreate<byte> 16384
                            PendingFront = []
                            PendingBack = []
                            PendingOff = 0
                            Connected = false
                            PeerClosed = false
                            Failed = false
                            LastError = ""
                        }
                        let hello = tls.Start()
                        match rawSendAll raw hello with
                        | Error e ->
                            raw.Close ()
                            Error e
                        | Ok () ->
                            while not st.Connected && not st.Failed && not st.PeerClosed do
                                match raw.Recv st.RecvBuf 0 st.RecvBuf.Length with
                                | Error e ->
                                    st.Failed <- true
                                    if st.LastError.Length = 0 then st.LastError <- e
                                | Ok 0 ->
                                    st.Failed <- true
                                    if st.LastError.Length = 0 then
                                        st.LastError <- "TLS: connection closed during handshake"
                                | Ok n ->
                                    let chunk = copyBytesSlice st.RecvBuf 0 n
                                    let res = tls.Receive chunk
                                    processTlsEvents st res
                            if st.Connected && not st.Failed then
                                Ok (makeTlsTransport st)
                            else
                                raw.Close ()
                                let err =
                                    if verifyErr.Length > 0 then "TLS: certificate rejected: " + verifyErr
                                    elif st.LastError.Length > 0 then st.LastError
                                    else "TLS handshake failed"
                                Error err

// =========================================================================
// BlockDeviceOps <-> IBlockDevice adapter (RAM fallback for Private Browser)
// =========================================================================

type private OpsBlockDevice(ops: BlockDeviceOps) =
    interface IBlockDevice with
        member _.BlockSize = ops.BlockSize
        member _.BlockCount = ops.BlockCount
        member _.ReadBlock blockId dst dstOff = ops.ReadBlock blockId dst dstOff
        member _.WriteBlock blockId src srcOff = ops.WriteBlock blockId src srcOff
        member _.Resize newBlockCount = ops.Resize newBlockCount
        member _.Flush () = ops.Flush ()
        member _.Dispose () = ops.Dispose ()

/// Adapt a pure-F# BlockDeviceOps record into Storage.BlockDevice.IBlockDevice.
let blockDeviceFromOps (ops: BlockDeviceOps) : IBlockDevice =
    OpsBlockDevice(ops) :> IBlockDevice

/// Adapt a Storage.BlockDevice.IBlockDevice into a pure-F# BlockDeviceOps record.
let blockDeviceToOps (dev: IBlockDevice) : BlockDeviceOps =
    { BlockSize = dev.BlockSize
      BlockCount = dev.BlockCount
      ReadBlock = fun blockId dst dstOff -> dev.ReadBlock blockId dst dstOff
      WriteBlock = fun blockId src srcOff -> dev.WriteBlock blockId src srcOff
      Resize = fun newBlockCount -> dev.Resize newBlockCount
      Flush = fun () -> dev.Flush ()
      Dispose = fun () -> dev.Dispose () }

/// Open profile storage backed by env.ProfileBlocks(), or an ephemeral
/// in-memory block device (Private Browser) when no persistent device is supplied.
let openStorage (env: IBrowserEnvironment) : StorageEngine =
    let dev : IBlockDevice =
        match env.ProfileBlocks () with
        | Some ops -> blockDeviceFromOps ops
        | None -> MemoryBlockDevice(0) :> IBlockDevice
    initWithDeviceAndClock dev env.NowMs

// =========================================================================
// Ref-counted fetch body table (browser_fetch_body_retain / release)
// =========================================================================

type FetchBodyEntry = {
    Data: byte[]
    mutable RefCount: int
}

type FetchBodyTable = {
    mutable Slots: FetchBodyEntry option[]
    mutable NextId: int
}

let createFetchBodyTable () : FetchBodyTable =
    { Slots = Array.create 32 None; NextId = 1 }

let private ensureFetchSlot (t: FetchBodyTable) (id: int) =
    if id >= t.Slots.Length then
        let mutable nextCap = if t.Slots.Length < 32 then 32 else t.Slots.Length * 2
        while nextCap <= id do nextCap <- nextCap * 2
        let grown = Array.create nextCap None
        for i = 0 to t.Slots.Length - 1 do grown.[i] <- t.Slots.[i]
        t.Slots <- grown

let fetchBodyAlloc (t: FetchBodyTable) (data: byte[]) : int64 =
    let id = t.NextId
    t.NextId <- id + 1
    ensureFetchSlot t id
    t.Slots.[id] <- Some { Data = data; RefCount = 1 }
    int64 id

let fetchBodyRetain (t: FetchBodyTable) (id: int64) : int64 =
    let idx = int id
    if idx <= 0 || idx >= t.Slots.Length then 0L
    else
        match t.Slots.[idx] with
        | Some e when e.RefCount > 0 ->
            e.RefCount <- e.RefCount + 1
            1L
        | _ -> 0L

let fetchBodyRelease (t: FetchBodyTable) (id: int64) : int64 =
    let idx = int id
    if idx <= 0 || idx >= t.Slots.Length then 0L
    else
        match t.Slots.[idx] with
        | Some e when e.RefCount > 0 ->
            e.RefCount <- e.RefCount - 1
            if e.RefCount = 0 then t.Slots.[idx] <- None
            1L
        | _ -> 0L

let fetchBodyTryGet (t: FetchBodyTable) (id: int64) : byte[] option =
    let idx = int id
    if idx <= 0 || idx >= t.Slots.Length then None
    else
        match t.Slots.[idx] with
        | Some e when e.RefCount > 0 -> Some e.Data
        | _ -> None

let fetchBodyClear (t: FetchBodyTable) =
    for i = 0 to t.Slots.Length - 1 do t.Slots.[i] <- None

// =========================================================================
// Host configuration, tabs, and lifecycle
// =========================================================================

type HostConfig = {
    SyncConnector: SyncConnector
    VmOps: VmHostOps
    PreferredTrampolineVa: int64
    ReadGuestString: int64 -> byte[] option
    EngineQuery: int64 -> int64 -> int64 -> int64 -> int64
    FetchMessageChain: FetchBodyTable -> int64 -> int64 -> int64 -> int64 -> int64
    OnUnimplemented: int -> string -> unit
    MaxResponseBytes: int
    MaxRedirects: int
    TimeoutMs: int
}

/// Default HostConfig using caller-supplied SyncConnector and VmHostOps.
let defaultConfig (connector: SyncConnector) (vmOps: VmHostOps) : HostConfig =
    { SyncConnector = connector
      VmOps = vmOps
      PreferredTrampolineVa = importSlotsTableBase - int64 pageSize
      ReadGuestString = fun _ -> None
      EngineQuery = fun _ _ _ _ -> 0L
      FetchMessageChain = fun _ _ _ _ _ -> 0L
      OnUnimplemented = fun _ _ -> ()
      MaxResponseBytes = 8 * 1024 * 1024
      MaxRedirects = 10
      TimeoutMs = 15000 }

type BrowserTab = {
    Id: int
    Env: IBrowserEnvironment
    Window: IBrowserWindow
    Storage: StorageEngine
    FetchBodies: FetchBodyTable
    mutable CurrentUrl: string
    mutable Title: string
    mutable LastStatus: int
    mutable LastResponseHeaders: (string * string) list
    mutable LastBody: byte[]
    mutable Booted: BootedVm option
    mutable Dispatcher: VmDispatcher option
    mutable FrameWidth: int
    mutable FrameHeight: int
    mutable FrameBuffer: byte[]
    mutable Closed: bool
}

type BrowserHost = {
    Env: IBrowserEnvironment
    Window: IBrowserWindow
    Storage: StorageEngine
    Config: HostConfig
    mutable NextTabId: int
    mutable Tabs: BrowserTab list
}

/// Create a native rbt-os browser host bound to an environment, window, and config.
let createHost (env: IBrowserEnvironment) (window: IBrowserWindow) (config: HostConfig) : BrowserHost =
    { Env = env
      Window = window
      Storage = openStorage env
      Config = config
      NextTabId = 1
      Tabs = [] }

/// Open a new tab with an empty RGBA framebuffer sized to the host window.
let openTab (host: BrowserHost) : BrowserTab =
    let id = host.NextTabId
    host.NextTabId <- id + 1
    let w = if host.Window.Width > 0 then host.Window.Width else 1
    let h = if host.Window.Height > 0 then host.Window.Height else 1
    let tab = {
        Id = id
        Env = host.Env
        Window = host.Window
        Storage = host.Storage
        FetchBodies = createFetchBodyTable ()
        CurrentUrl = ""
        Title = ""
        LastStatus = 0
        LastResponseHeaders = []
        LastBody = Array.empty<byte>
        Booted = None
        Dispatcher = None
        FrameWidth = w
        FrameHeight = h
        FrameBuffer = Array.zeroCreate<byte> (w * h * 4)
        Closed = false
    }
    host.Tabs <- tab :: host.Tabs
    tab

/// Build VmHostHooks wired to this tab's fetch body store, environment clock,
/// and caller-supplied engine query / string bridge callbacks.
let makeVmHooks (tab: BrowserTab) (config: HostConfig) : VmHostHooks =
    { EngineQuery = config.EngineQuery
      ReadGuestString = config.ReadGuestString
      NowMs = tab.Env.NowMs
      FetchMessageChain = fun a0 a1 a2 a3 -> config.FetchMessageChain tab.FetchBodies a0 a1 a2 a3
      FetchBodyRetain = fun bodyId -> fetchBodyRetain tab.FetchBodies bodyId
      FetchBodyRelease = fun bodyId -> fetchBodyRelease tab.FetchBodies bodyId
      OnUnimplemented = config.OnUnimplemented }

let private teardownVm (tab: BrowserTab) =
    match tab.Booted with
    | Some vm ->
        tab.Env.VmHost.Kill vm
        tab.Booted <- None
    | None -> ()
    tab.Dispatcher <- None

/// Boot a BLV4SNAP document snapshot into the tab, replacing any previously
/// booted VM and installing a VmDispatcher wired to browser_* and libm:* slots.
let bootDocumentSnapshot (host: BrowserHost) (tab: BrowserTab) (snapBytes: byte[]) : Result<BootedVm, string> =
    if tab.Closed then
        Error "tab is closed"
    else
        teardownVm tab
        match bootWithOps host.Config.VmOps snapBytes host.Config.PreferredTrampolineVa with
        | SnapErr err -> Error err
        | SnapOk vm ->
            let hooks = makeVmHooks tab host.Config
            let dispatcher = createDispatcher hooks vm.Image.ImportSlots
            tab.Booted <- Some vm
            tab.Dispatcher <- Some dispatcher
            Ok vm

/// Dispatch a ring-3 ImportSlots syscall for the tab's booted document VM.
let dispatchTabSyscall (tab: BrowserTab) (slotId: int) (a0: int64) (a1: int64) (a2: int64) (a3: int64) : int64 =
    match tab.Dispatcher with
    | Some d -> dispatchSyscall d slotId a0 a1 a2 a3
    | None -> -1L

let private buildRequestHeaders (host: BrowserHost) (url: string) (extraHeaders: (string * string) list) : (string * string) list =
    let nowMs = host.Env.NowMs ()
    let secure = strStartsWith (toLowerAscii url) "https://"
    let liveJar = expireStale (getCookieJar host.Storage) nowMs
    let matching = getCookies liveJar url secure true
    match matching with
    | [] -> extraHeaders
    | cookies -> ("Cookie", formatCookieHeader cookies) :: extraHeaders

let private storeResponseCookies (host: BrowserHost) (finalUrl: string) (headers: (string * string) list) =
    match parseUrl finalUrl with
    | Error _ -> ()
    | Ok parsed ->
        let nowMs = host.Env.NowMs ()
        let defaultPath = defaultCookiePath parsed.PathAndQuery
        let mutable jar = getCookieJar host.Storage
        let mutable changed = false
        for (name, value) in headers do
            if eqIgnoreCaseAscii name "set-cookie" then
                match parseSetCookieAt nowMs value parsed.Host defaultPath with
                | Some cookie ->
                    jar <- setCookie jar cookie
                    changed <- true
                | None -> ()
        if changed then
            setCookieJar host.Storage (expireStale jar nowMs)

/// Navigate a tab synchronously via Rbt.Http.SyncClient.fetchWith, persist
/// cookies & history into StorageEngine, and optionally boot a BLV4SNAP image.
let navigate
    (host: BrowserHost)
    (tab: BrowserTab)
    (url: string)
    (snapshotBytes: byte[] option)
    : Result<SyncResponse, string> =
    if tab.Closed then
        Error "tab is closed"
    else
        let req : SyncRequest = {
            Method = "GET"
            Url = url
            Headers = buildRequestHeaders host url []
            Body = None
            MaxResponseBytes = host.Config.MaxResponseBytes
            MaxRedirects = host.Config.MaxRedirects
            TimeoutMs = host.Config.TimeoutMs
        }
        match fetchWith host.Config.SyncConnector req with
        | Error err -> Error err
        | Ok resp ->
            storeResponseCookies host resp.FinalUrl resp.Headers
            tab.CurrentUrl <- resp.FinalUrl
            tab.LastStatus <- resp.Status
            tab.LastResponseHeaders <- resp.Headers
            tab.LastBody <- resp.Body
            tab.Title <- resp.FinalUrl
            tab.Window.SetTitle tab.Title
            addHistoryEntry host.Storage resp.FinalUrl tab.Title
            match snapshotBytes with
            | Some bytes ->
                match bootDocumentSnapshot host tab bytes with
                | Ok _ -> Ok resp
                | Error err -> Error err
            | None -> Ok resp

/// Update the tab's RGBA8888 backing buffer for presentation.
let setFrameBuffer (tab: BrowserTab) (width: int) (height: int) (rgba: byte[]) =
    if not tab.Closed && width > 0 && height > 0 then
        tab.FrameWidth <- width
        tab.FrameHeight <- height
        tab.FrameBuffer <- rgba

/// Present the tab's current RGBA framebuffer to the host window.
let renderFrame (tab: BrowserTab) =
    if not tab.Closed && tab.FrameWidth > 0 && tab.FrameHeight > 0 && tab.FrameBuffer.Length >= tab.FrameWidth * tab.FrameHeight * 4 then
        tab.Window.PresentRgba tab.FrameBuffer tab.FrameWidth tab.FrameHeight (tab.FrameWidth * 4)

/// Tear down the tab's booted VM, release fetch bodies, and remove it from the host.
let closeTab (host: BrowserHost) (tab: BrowserTab) =
    if not tab.Closed then
        teardownVm tab
        fetchBodyClear tab.FetchBodies
        tab.Closed <- true
        host.Tabs <- host.Tabs |> List.filter (fun t -> t.Id <> tab.Id)

// =========================================================================
// Rbt.Platform.Caps adapters (zero System.IO, shared across Linux & RBT-OS)
// =========================================================================

let private capErrorToString (err: CapError) : string =
    match err with
    | Denied -> "capability denied"
    | Revoked -> "capability revoked"
    | Closed -> "capability closed"
    | NotAvailable -> "capability not available"
    | WouldBlock -> "would block"
    | InvalidArg msg -> "invalid argument: " + msg
    | PolicyViolation msg -> "policy violation: " + msg
    | Timeout -> "timeout"
    | NotFound -> "not found"
    | GestureRequired -> "user gesture required"
    | IoError code -> "I/O error " + fmtInt code
    | ProtocolError msg -> "protocol error: " + msg

/// Build a pure-F# RawTcpConnector backed by Rbt.Platform.Caps.INetCap.
let rawTcpConnectorFromNetCap (net: INetCap) : RawTcpConnector =
    fun (host: string) (port: int) (_timeoutMs: int) ->
        match net.ConnectTcp(host, port) with
        | Error err -> Error (capErrorToString err)
        | Ok stream ->
            Ok { Send = fun buf off len ->
                     match stream.WriteFrom(buf, off, len) with
                     | Ok n -> Ok n
                     | Error err -> Error (capErrorToString err)
                 Recv = fun buf off len ->
                     match stream.ReadInto(buf, off, len) with
                     | Ok n -> Ok n
                     | Error err -> Error (capErrorToString err)
                 Close = fun () -> stream.Close() }

/// Adapt an Rbt.Platform.Caps.IGpuSurfaceCap into Platform.BrowserPlatform.IBrowserWindow.
let browserWindowFromGpuSurface (surface: IGpuSurfaceCap) (onSetTitle: string -> unit) : IBrowserWindow =
    { new IBrowserWindow with
        member _.Width = surface.Width
        member _.Height = surface.Height
        member _.PresentRgba (rgba: byte[]) (width: int) (height: int) (stride: int) =
            if width > 0 && height > 0 && stride > 0 then
                match surface.AcquireBackBuffer() with
                | Error _ -> ()
                | Ok buf ->
                    let copyW = if width < buf.Width then width else buf.Width
                    let copyH = if height < buf.Height then height else buf.Height
                    let rowBytes = copyW * 4
                    for y = 0 to copyH - 1 do
                        let srcOff = y * stride
                        let dstOff = buf.Offset + y * buf.Stride
                        if srcOff >= 0 && srcOff + rowBytes <= rgba.Length && dstOff >= 0 && dstOff + rowBytes <= buf.Buffer.Length then
                            for x = 0 to rowBytes - 1 do
                                buf.Buffer.[dstOff + x] <- rgba.[srcOff + x]
                    surface.PresentDamage(0, 0, copyW, copyH) |> ignore
        member _.PollEvent() = 0
        member _.SetTitle(title) = onSetTitle title }

/// Adapt an Rbt.Platform.Caps.IPlatformEnv into Platform.BrowserPlatform.IBrowserEnvironment.
let browserEnvFromPlatformEnv
    (env: IPlatformEnv)
#if !RBT
    (httpNet: Rbt.Http.INetCapability)
#endif
    (vmHost: IDocumentVmHost)
    (profileBlocks: unit -> BlockDeviceOps option)
    (cacheBlocks: unit -> BlockDeviceOps option)
    : IBrowserEnvironment =
    { new IBrowserEnvironment with
#if !RBT
        member _.Net = httpNet
#endif
        member _.ProfileBlocks () = profileBlocks ()
        member _.CacheBlocks () = cacheBlocks ()
        member _.VmHost = vmHost
        member _.Fonts () =
            match env.Fonts with
            | None -> [||]
            | Some fonts ->
                match fonts.ListFaces() with
                | Error _ -> [||]
                | Ok faces ->
                    let out = ResizeArray<string * byte[]>(faces.Length)
                    for info in faces do
                        match fonts.OpenFaceSlice info.Handle with
                        | Ok slice when slice.Length > 0 ->
                            let data =
                                if slice.Offset = 0 && slice.Length = slice.Buffer.Length then slice.Buffer
                                else copyBytesSlice slice.Buffer slice.Offset slice.Length
                            out.Add((info.Family, data))
                        | _ -> ()
                    out.ToArray()
        member _.TrustAnchorsPem () = [||]
        member _.NowMs () =
            match env.ClockEntropy with
            | Some ce -> ce.WallUnixNs() / 1_000_000L
            | None -> 0L }

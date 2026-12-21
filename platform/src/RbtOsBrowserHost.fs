/// Native rbt-os browser host target built on pure F#.
///
/// Wires together:
///   - Platform.BrowserPlatform (IBrowserEnvironment, IBrowserWindow, BlockDeviceOps)
///   - Storage.BlockDevice / Storage.StorageEngine / Storage.WebStorage (zero System.IO)
///   - Rbt.Http.SyncClient (synchronous HTTP/1.1 + redirects + decompression)
///   - Platform.SnapshotLoader (BLV4SNAP boot, relocation, trampoline & syscall dispatch)
///
/// Contains ZERO System.IO, ZERO task { }, ZERO Linux Rbt.Platform, ZERO Rbt.EventLoop.
module Platform.RbtOsBrowserHost

open Platform.BrowserPlatform
open Platform.SnapshotLoader
open Rbt.Http.SyncClient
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

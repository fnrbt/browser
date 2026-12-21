/// Pure-F# platform capability interfaces shared between the .NET desktop host
/// and bare-metal rbt-os.
///
/// Zero System.IO, zero C shims, zero task { }.
/// On .NET builds (`!RBT`), IBrowserEnvironment exposes Rbt.Http.INetCapability directly.
module Platform.BrowserPlatform

/// Pure-F# record mirroring a 4 KiB block device so Platform stays decoupled
/// from Storage.fsproj and compiles standalone under rbtc --define RBT.
type BlockDeviceOps = {
    BlockSize: int
    BlockCount: int
    ReadBlock: int -> byte[] -> int -> unit
    WriteBlock: int -> byte[] -> int -> unit
    Resize: int -> unit
    Flush: unit -> unit
    Dispose: unit -> unit
}

/// Abstract RGBA window / surface and polled input event sink.
type IBrowserWindow =
    abstract Width: int
    abstract Height: int
    abstract PresentRgba: byte[] -> int -> int -> int -> unit
    abstract PollEvent: unit -> int
    abstract SetTitle: string -> unit

/// Abstract host for booting, resuming, and tearing down isolated BLV4SNAP document VMs.
type IDocumentVmHost =
    abstract Boot: byte[] -> SnapshotLoader.VmHostHooks -> Result<SnapshotLoader.BootedVm, string>
    abstract Resume: SnapshotLoader.BootedVm -> int64
    abstract Kill: SnapshotLoader.BootedVm -> unit

/// Ambient environment capabilities injected into a browser instance.
type IBrowserEnvironment =
#if !RBT
    abstract Net: Rbt.Http.INetCapability
#endif
    abstract ProfileBlocks: unit -> BlockDeviceOps option
    abstract CacheBlocks: unit -> BlockDeviceOps option
    abstract VmHost: IDocumentVmHost
    abstract Fonts: unit -> (string * byte[])[]
    abstract TrustAnchorsPem: unit -> byte[]
    abstract NowMs: unit -> int64

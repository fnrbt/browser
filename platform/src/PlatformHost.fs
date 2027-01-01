/// Host-side bridge over Rbt.Platform.Caps.IPlatformEnv (Linux today; macOS/Windows hooks).
///
/// Each capability is initialized lazily on first use so headless page loads and
/// benchmarks incur zero startup overhead for unused OS subsystems.
module Platform.PlatformHost

open System
open System.Diagnostics
open System.Threading
open Rbt.Platform.Caps

type private LazyHostPlatformEnv(useSystemClipboard: bool) =
    let net = lazy (Some (LinuxNetCap() :> INetCap))
    let trust = lazy (Some (LinuxTrustCap.LoadSystem() :> ITrustCap))
    let fonts = lazy (Some (LinuxFontsCap.Discover() :> IFontsCap))
    let powerbox = lazy (Some (LinuxPowerboxCap() :> IPowerboxCap))
    let clipboard = lazy (Some (LinuxClipboardCap(useSystemClipboard) :> IClipboardCap))
    let videoCodec = lazy (Some (LinuxVideoCodecCap() :> IVideoCodecCap))
    let audioOut = lazy (Some (LinuxAudioOutCap(AudioDrainMode.Manual) :> IAudioOutCap))
    let mediaCapture = lazy (Some (LinuxMediaCaptureCap() :> IMediaCaptureCap))
    let screenCapture = lazy (Some (LinuxScreenCaptureCap() :> IScreenCaptureCap))
    let gpuSurface =
        lazy (
            let cap = new LinuxGpuSurfaceCap(1280, 720, initialScaleFactor = 1.0, useShmPool = false)
            Some (cap :> IGpuSurfaceCap))
    let clockEntropy = lazy (Some (LinuxClockEntropyCap() :> IClockEntropyCap))
    let portal = lazy (Some (LinuxPortalCap() :> IPortalCap))

    interface IPlatformEnv with
        member _.Net = net.Value
        member _.Trust = trust.Value
        member _.Fonts = fonts.Value
        member _.Powerbox = powerbox.Value
        member _.Clipboard = clipboard.Value
        member _.VideoCodec = videoCodec.Value
        member _.AudioOut = audioOut.Value
        member _.MediaCapture = mediaCapture.Value
        member _.ScreenCapture = screenCapture.Value
        member _.GpuSurface = gpuSurface.Value
        member _.ClockEntropy = clockEntropy.Value
        member _.Portal = portal.Value

let private envGate = obj()
let mutable private currentEnv : IPlatformEnv option = None
let mutable private systemClipboardEnabled = false
let mutable private gestureSeq = 0L

/// Configures whether the default Linux clipboard capability talks to wl-copy/wl-paste
/// (enabled only in headful Wayland sessions; disabled in headless tests for isolation).
let setSystemClipboardEnabled (enabled: bool) =
    lock envGate (fun () ->
        if systemClipboardEnabled <> enabled then
            systemClipboardEnabled <- enabled
            currentEnv <- None)

/// Overrides the active IPlatformEnv (useful for tests, RBT-OS hosts, or attenuated tabs).
let setEnv (env: IPlatformEnv) =
    lock envGate (fun () -> currentEnv <- Some env)

/// Resets the active IPlatformEnv back to the lazy host default.
let resetEnv () =
    lock envGate (fun () -> currentEnv <- None)

/// Returns the active IPlatformEnv, creating the lazy host bundle on first access.
let current () : IPlatformEnv =
    match Volatile.Read(&currentEnv) with
    | Some env -> env
    | None ->
        lock envGate (fun () ->
            match currentEnv with
            | Some env -> env
            | None ->
                let env = LazyHostPlatformEnv(systemClipboardEnabled) :> IPlatformEnv
                currentEnv <- Some env
                env)

/// Monotonic timestamp in nanoseconds via IClockEntropyCap (zero-syscall RO clock on RBT-OS).
let monotonicNs () : int64 =
    match (current ()).ClockEntropy with
    | Some ce -> ce.MonotonicNs()
    | None ->
        let ticks = Stopwatch.GetTimestamp()
        let ns = (Int128.op_Implicit ticks * Int128.op_Implicit 1_000_000_000L) / Int128.op_Implicit Stopwatch.Frequency
        int64 ns

/// Wall-clock Unix epoch timestamp in milliseconds via IClockEntropyCap.
let wallUnixMs () : int64 =
    match (current ()).ClockEntropy with
    | Some ce -> ce.WallUnixNs() / 1_000_000L
    | None -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

/// Fills buf.[off .. off + len - 1] directly with CSPRNG bytes via IClockEntropyCap.
let fillRandom (buf: byte[]) (off: int) (len: int) : unit =
    if len > 0 then
        match (current ()).ClockEntropy with
        | Some ce ->
            match ce.FillRandom(buf, off, len) with
            | Ok () -> ()
            | Error _ -> System.Security.Cryptography.RandomNumberGenerator.Fill(Span<byte>(buf, off, len))
        | None ->
            System.Security.Cryptography.RandomNumberGenerator.Fill(Span<byte>(buf, off, len))

/// Mint a monotonic UserGestureToken for Paste/1 clipboard operations.
let nextUserGesture () : UserGestureToken =
    let id = Interlocked.Increment(&gestureSeq)
    UserGesture.create id (monotonicNs ())

/// Reads UTF-8 text from the platform clipboard capability under a user gesture.
let tryReadClipboard () : string option =
    match (current ()).Clipboard with
    | Some clip ->
        match clip.TryReadText(nextUserGesture ()) with
        | Ok v -> v
        | Error _ -> None
    | None -> None

/// Writes UTF-8 text to the platform clipboard capability under a user gesture.
let writeClipboard (text: string) : unit =
    match (current ()).Clipboard with
    | Some clip -> clip.WriteText(nextUserGesture (), text) |> ignore
    | None -> ()

/// Opens a user-mediated Powerbox file picker (returns None if cancelled or unavailable).
let pickOpenFile (title: string) (filters: FileFilter[]) : IFileCap option =
    match (current ()).Powerbox with
    | Some pb ->
        match pb.PickOpenFile { Title = title; Filters = filters; SuggestedName = None } with
        | Ok v -> v
        | Error _ -> None
    | None -> None

/// Opens an external URI through the platform Portal capability (scheme-validated).
let openExternalUri (uri: string) : Result<unit, CapError> =
    match (current ()).Portal with
    | Some portal -> portal.OpenUri uri
    | None -> Error NotAvailable

/// Shows a desktop notification through the platform Portal capability.
let notify (title: string) (body: string) (urgency: NotificationUrgency) : Result<int, CapError> =
    match (current ()).Portal with
    | Some portal -> portal.Notify { Title = title; Body = body; Urgency = urgency }
    | None -> Error NotAvailable

/// A file's MIME type from its extension, as browsers give dropped and picked files.
let mimeTypeOf (name: string) : string =
    match IO.Path.GetExtension(name).ToLowerInvariant() with
    | ".txt" | ".text" -> "text/plain" | ".html" | ".htm" -> "text/html" | ".css" -> "text/css"
    | ".js" | ".mjs" -> "text/javascript" | ".json" -> "application/json" | ".xml" -> "application/xml"
    | ".csv" -> "text/csv" | ".md" -> "text/markdown" | ".pdf" -> "application/pdf" | ".zip" -> "application/zip"
    | ".gz" -> "application/gzip" | ".png" -> "image/png" | ".jpg" | ".jpeg" -> "image/jpeg" | ".gif" -> "image/gif"
    | ".webp" -> "image/webp" | ".svg" -> "image/svg+xml" | ".ico" -> "image/x-icon" | ".bmp" -> "image/bmp"
    | ".avif" -> "image/avif" | ".mp3" -> "audio/mpeg" | ".wav" -> "audio/wav" | ".ogg" -> "audio/ogg"
    | ".mp4" -> "video/mp4" | ".webm" -> "video/webm" | ".wasm" -> "application/wasm"
    | _ -> ""

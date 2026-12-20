// Linux: dotnet run --project tests/repro/media-worker

open System
open System.Diagnostics
open System.IO
open System.Threading
open Platform.VideoDecode

let check condition message = if not condition then failwith message
let await message test =
    if not (SpinWait.SpinUntil(Func<bool>(test), 5000)) then failwith message

let image data =
    match Platform.ImageDecode.decodeBytesToFramebuffer data with
    | Ok fb -> fb
    | Error msg -> failwith msg

let halfRed (fb: Rbt.Renderer.Types.Framebuffer) =
    check (fb.W = 16 && fb.H = 16) "wrong frame size"
    let pixel = fb.Px.Span.[0]
    let alpha, red = int (pixel >>> 24), int ((pixel >>> 16) &&& 255u)
    check (abs (alpha - 128) <= 2 && abs (red - alpha) <= 3 && pixel &&& 0xfcfcu = 0u)
          (sprintf "expected premultiplied half-red, got %08x" pixel)

let avif = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "kimono.avif"))
check (Result.isError (Platform.ImageDecode.decodeBytesToFramebuffer avif.[0..31])) "truncated AVIF accepted"
let kimono = image avif
check (kimono.W = 722 && kimono.H = 1024 && kimono.Px.Span.[0] >>> 24 = 255u) "AVIF after failed request"
// 16x16 AVIF with an auxiliary monochrome AV1 item. Dropping it paints opaque red.
image (Convert.FromBase64String "AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAAGobWV0YQAAAAAAAAAvaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAFBpY3R1cmVIYW5kbGVyAAAAAA5waXRtAAAAAAABAAAALGlsb2MAAAAARAAAAgABAAAAAQAAAdAAAAAdAAIAAAABAAAB7QAAAA0AAABCaWluZgAAAAAAAgAAABppbmZlAgAAAAABAABhdjAxQ29sb3IAAAAAGmluZmUCAAAAAAIAAGF2MDFBbHBoYQAAAAAaaXJlZgAAAAAAAAAOYXV4bAACAAEAAQAAANdpcHJwAAAAsWlwY28AAAAUaXNwZQAAAAAAAAAQAAAAEAAAABBwaXhpAAAAAAMICAgAAAAMYXYxQ4EADAAAAAATY29scm5jbHgAAgACAAIAAAAAFGlzcGUAAAAAAAAAEAAAABAAAAAOcGl4aQAAAAABCAAAAAxhdjFDgQAcAAAAADhhdXhDAAAAAHVybjptcGVnOm1wZWdCOmNpY3A6c3lzdGVtczphdXhpbGlhcnk6YWxwaGEAAAAAHmlwbWEAAAAAAAAAAgABBAECgwQAAgQFBocIAAAAMm1kYXQKBhgM/9sAgDITEAAAABS5uaxuTRRekTa66bxkoAoFGAz/21QyBBAAO6A=") |> halfRed
// Lossless 16x16 RGBA JPEG XL and three 25 Hz VP9 frames with BlockAdditional alpha.
image (Convert.FromBase64String "/wpDwEoIEBAAVABLGIsVANQTYzBmDiC+3wkj8Ar5+wE=") |> halfRed
let webm = Convert.FromBase64String "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwH/////////EU2bdKtNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHLTbuMU6uEElTDZ1OsggEc7AEAAAAAAABoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmpSrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDAWVK5rzK4BAAAAAAAAQ9eBAXPFiLfji8U/PEs+nIEAIrWcg3VuZIiBAIaFVl9WUDmDgQEj44OEAmJaAOCUsIEQuoEQmoECU8CBAVWwhFW5gQESVMNn23Nzn2PAgGfImUWjh0VOQ09ERVJEh4xMYXZmNjIuMy4xMDBzc7ZjwItjxYi344vFPzxLPmfIpUWjh0VOQ09ERVJEh5hMYXZjNjIuMTEuMTAwIGxpYnZweC12cDkfQ7Z1QLjngQCg0aGugQAAAIJJg0IAAPAA9gA4JBwYAAAAIAAAEL///8jXgDH////s/IcP////bIwAAHWhnqac7oEBpZeCSYNCAADwAPYAOCQcGAAAACAAAEJwAKCvoZKBACgAhgBAkpwAQAAAAgAAQkB1oZWmk+6BAaWOhgBAkpwAQAAAAgAAQkD7gdigr6GSgQBQAIYAQJKcAEAAAAIAAEJAdaGVppPugQGljoYAQJKcAEAAAAIAAEJA+4HY"

let sid = allocateSessionId()
let state () = getSessionState sid |> Option.map fst
let openClip () = openVideoDirect sid 7 webm webm.Length ignore
let capture index pts =
    await "capture frame not published" (fun () ->
        match stepCaptureFrame sid index with
        | Waiting -> false
        | Unavailable msg -> failwith msg
        | Current frame ->
            check ((frame.Frame, frame.PtsUs, frame.FpsNum, frame.FpsDen) = (index, pts, 25, 1)) "capture cadence"
            halfRed frame.Pixels
            true)

// Scope fault injection strictly to this test process, even with parallel runs.
let workers () =
    [| for p in Process.GetProcessesByName("rbt-media") do
           use child = p
           try
               if File.ReadLines($"/proc/{p.Id}/status") |> Seq.contains $"PPid:\t{Environment.ProcessId}" then yield p.Id
           with :? IOException -> () |]
let awaitStopped () = await "decoder survived session teardown" (fun () -> (workers()).Length = 0)

try
    setExternalClock true
    openClip()
    setLoop sid true
    play sid
    capture 0L 0L
    capture 1L 40000L
    capture 2L 80000L
    capture 3L 0L
    let pid = workers() |> Array.exactlyOne
    use child = Process.GetProcessById pid
    child.Kill()
    // One upcoming frame may already be resident. The next pull must fail,
    // clear stale pixels, and leave the handle reusable by the next load.
    await "worker death not reported" (fun () ->
        stepCaptureFrame sid 4L |> ignore
        state() = Some ErrorState)
    check ((tryGetFrame sid).IsNone && getReadyState sid = 0) "stale frame after worker death"
    setExternalClock false
    openClip()
    await "could not preload after worker death" (fun () -> state() = Some Paused)
    play sid
    await "normal playback never ended" (fun () -> state() = Some Ended)
    check (getDuration sid >= 0.12 && getVideoWidth sid = 16) "normal playback timing or intrinsic size"
    closeSession sid
    awaitStopped()
    // Let OPEN suspend on a partial header, then continue using the same map.
    openVideoStream sid 7 ignore
    appendStreamChunk sid webm.[0..63]
    await "stream worker did not start" (fun () -> (workers()).Length = 1)
    appendStreamChunk sid webm.[64..]
    appendStreamChunk sid webm
    endStream sid
    play sid
    await "segmented playback never ended" (fun () -> state() = Some Ended)
    check (getDuration sid >= 0.24) "second stream initialization lost"
    tryGetFrame sid |> Option.get |> snd |> halfRed
    openVideoStream sid 7 ignore
    appendStreamChunk sid webm.[0..63]
    await "incremental worker did not start" (fun () -> (workers()).Length = 1)
    closeSession sid
    awaitStopped()
    check ((getSessionState sid).IsNone) "closed stream remained visible"
finally
    closeSession sid
    setExternalClock false
printfn "PASS media worker: AVIF, JPEG XL, VP9 alpha/cadence, restart, segmented playback and cancellation"

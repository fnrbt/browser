/// The .NET host's side of DrawOp.ImageBitmap: the renderer framebuffer behind an image the
/// display list names. Paint (VM side) only sees the size.
module Browser.ImageHandles

type Framebuffer = Rbt.Renderer.Types.Framebuffer

let ofFramebuffer (fb: Framebuffer) : DrawOp.ImageBitmap = { W = fb.W; H = fb.H; Pixels = box fb }

let framebufferOf (bitmap: DrawOp.ImageBitmap) : Framebuffer = bitmap.Pixels :?> Framebuffer

/// True when the framebuffer is backed by an active native memfd lease.
let isNative (fb: Framebuffer) : bool = Platform.ImageDecode.isNativeFramebuffer fb

/// Retain a native lease reference for fb while held outside GC-tracked caches (None for managed bitmaps).
let tryRetainLease (fb: Framebuffer) : System.IDisposable option = Platform.ImageDecode.tryRetainLease fb

/// Release an explicit caller lease reference on fb. Only call when no live DrawImage or frame
/// can reference fb after this release.
let tryReleaseLease (fb: Framebuffer) : bool = Platform.ImageDecode.tryReleaseFramebuffer fb

let private framesOf (frames: System.Collections.Generic.Dictionary<int, Framebuffer> option) =
    match frames with
    | Some fbs -> [ for KeyValue(node, fb) in fbs -> node, ofFramebuffer fb ]
    | None -> []

/// The current canvas framebuffers per node, set by the app before painting: delivered into the
/// engine's resource store as the canvases' current frames, which paint references.
let setCanvasFramebuffers (frames: System.Collections.Generic.Dictionary<int, Framebuffer> option) =
    Browser.ResourceStore.setCanvasFrames (Browser.ResourceStore.installed ()) (framesOf frames)

/// The latest decoded video frames per node, set by the app before painting (as canvas frames).
let setVideoFramebuffers (frames: System.Collections.Generic.Dictionary<int, Framebuffer> option) =
    Browser.ResourceStore.setVideoFrames (Browser.ResourceStore.installed ()) (framesOf frames)

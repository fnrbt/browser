/// The .NET host's side of DrawOp.ImageBitmap: the renderer framebuffer behind an image the
/// display list names. Paint (VM side) only sees the size.
module Browser.ImageHandles

type Framebuffer = Rbt.Renderer.Types.Framebuffer

let ofFramebuffer (fb: Framebuffer) : DrawOp.ImageBitmap = { W = fb.W; H = fb.H; Pixels = box fb }

let framebufferOf (bitmap: DrawOp.ImageBitmap) : Framebuffer = bitmap.Pixels :?> Framebuffer

/// Canvas framebuffers per node (set by the app before painting); paint reads them through
/// PaintHost.canvasFrame.
let mutable canvasFramebuffers: System.Collections.Generic.Dictionary<int, Framebuffer> option = None
let setCanvasFramebuffers v = canvasFramebuffers <- v

/// Video framebuffers per node (set by the app before painting): PaintHost.videoFrame.
let mutable videoFramebuffers: System.Collections.Generic.Dictionary<int, Framebuffer> option = None
let setVideoFramebuffers v = videoFramebuffers <- v

let private frameOf (frames: System.Collections.Generic.Dictionary<int, Framebuffer> option) (node: int) =
    match frames with
    | Some fbs ->
        match fbs.TryGetValue node with
        | true, fb -> Some (ofFramebuffer fb)
        | _ -> None
    | None -> None

let canvasFrame (node: int) = frameOf canvasFramebuffers node
let videoFrame (node: int) = frameOf videoFramebuffers node

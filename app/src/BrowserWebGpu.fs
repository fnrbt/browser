module App.BrowserWebGpu

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open Js.Compile.Compile
open Js.Value.Tagged
open Gpu.Ir
open Gpu.Wgsl
open Rbt.Gpu.Device
open Rbt.Gpu.Vulkan

type internal GpuBufferState = {
    Handle: GpuBuffer
    Size: uint64
    Usage: BufferUsage
    Shadow: byte[]
}

type internal GpuTextureState = {
    Handle: GpuTexture
    Width: uint32
    Height: uint32
    Format: TextureFormat
    Usage: TextureUsage
}

type internal GpuTextureViewState = {
    Handle: GpuTextureView
    TextureId: int
    Format: TextureFormat
    Width: uint32
    Height: uint32
}

type internal GpuShaderState = {
    Compiled: CompiledModule
    Modules: Dictionary<string, GpuShaderModule * WgslEntryPoint>
}

type internal GpuBindGroupLayoutState = {
    Handle: GpuBindGroupLayout
    Entries: BindGroupLayoutEntry[]
}

type internal GpuRenderPipeState = {
    Handle: GpuRenderPipeline
    AutoBgl: int option
}

type internal GpuComputePipeState = {
    Handle: GpuComputePipeline
    AutoBgl: int option
}

type internal CmdRecord =
    | CmdBeginRender of colorViewId: int * loadClear: bool * clear: Color4 * depthViewId: int * depthClear: float32
    | CmdRenderPipe of pipeId: int
    | CmdRenderBindGroup of slot: uint32 * bgId: int
    | CmdRenderVertexBuf of slot: uint32 * bufId: int * off: uint64
    | CmdRenderIndexBuf of bufId: int * isU16: bool * off: uint64
    | CmdRenderDraw of vc: uint32 * ic: uint32 * fv: uint32 * fi: uint32
    | CmdRenderDrawIdx of idxC: uint32 * instC: uint32 * fIdx: uint32 * baseV: int32 * fInst: uint32
    | CmdEndRender
    | CmdBeginCompute
    | CmdComputePipe of pipeId: int
    | CmdComputeBindGroup of slot: uint32 * bgId: int
    | CmdComputeDispatch of gx: uint32 * gy: uint32 * gz: uint32
    | CmdEndCompute
    | CmdCopyBufToBuf of srcId: int * srcOff: uint64 * dstId: int * dstOff: uint64 * sz: uint64
    | CmdCopyTexToBuf of texId: int * dstId: int * dstOff: uint64 * bytesPerRow: uint32 * w: uint32 * h: uint32

[<Literal>]
let private MaxCanvasShmBytes = 67108864L // 64 MiB sparse cap (matches CanvasBacking/CanvasRaster 16M px)

[<Literal>]
let private StagingRingCount = 3

type internal StagingSlot = {
    mutable Buffer: GpuBuffer option
    mutable Size: uint64
    mutable Fence: GpuFence option
}

let mutable private deviceFactory : unit -> Result<IGpuDevice, string> =
    fun () -> VulkanDevice.create ()

/// Injects the IGpuDevice provider used by WebGPU realms (e.g. native RBT-OS backend).
let setDeviceFactory (factory: unit -> Result<IGpuDevice, string>) : unit =
    deviceFactory <- factory

/// Restores the default VulkanDevice.create() IGpuDevice provider.
let resetDeviceFactory () : unit =
    deviceFactory <- fun () -> VulkanDevice.create ()

type Realm() =
    let mutable devOpt : IGpuDevice option = Option.None
    let mutable nextId = 1
    let allocId () = let i = nextId in nextId <- nextId + 1; i
    let buffers = Dictionary<int, GpuBufferState>()
    let textures = Dictionary<int, GpuTextureState>()
    let views = Dictionary<int, GpuTextureViewState>()
    let samplers = Dictionary<int, GpuSampler>()
    let shaders = Dictionary<int, GpuShaderState>()
    let bgls = Dictionary<int, GpuBindGroupLayoutState>()
    let bindGroups = Dictionary<int, GpuBindGroup>()
    let renderPipes = Dictionary<int, GpuRenderPipeState>()
    let computePipes = Dictionary<int, GpuComputePipeState>()
    let encoders = Dictionary<int, List<CmdRecord>>()
    let cmdBufs = Dictionary<int, CmdRecord list>()
    let stagingRing = Array.init StagingRingCount (fun _ -> { Buffer = Option.None; Size = 0UL; Fence = Option.None })
    let mutable stagingNext = 0
    let mutable presentScratch : byte[] = [||]
    let mutable f64Scratch : float[] = Array.zeroCreate<float> 32
    let mutable submitIdsScratch : int[] = Array.zeroCreate<int> 16
    let mutable presentOverflowLogged = false
    let mutable stagedBytes : byte[] = [||]
    let mutable disposed = false

    let ensureDevice () =
        match devOpt with
        | Some d -> Ok d
        | Option.None ->
            match deviceFactory () with
            | Error e -> Error e
            | Ok d -> devOpt <- Some d; Ok d

    member _.Init() : bool =
        match ensureDevice () with Ok _ -> true | Error _ -> false

    member _.Device = ensureDevice ()
    member _.SetStaged(bs: byte[]) = stagedBytes <- bs
    member _.GetStaged() = stagedBytes
    member _.GetPresentScratch(total: int) : byte[] =
        if presentScratch.Length <> total then
            presentScratch <- GC.AllocateUninitializedArray<byte> total
        presentScratch
    member _.GetStagedExact(total: int) : byte[] =
        if stagedBytes.Length <> total then
            stagedBytes <- GC.AllocateUninitializedArray<byte> total
        stagedBytes
    member _.ReadF64Scratch(raw: int64, count: int) : float[] =
        if f64Scratch.Length < count then
            f64Scratch <- Array.zeroCreate<float> (max count (f64Scratch.Length * 2))
        if count > 0 then
            let byteLen = count * 8
            use p = fixed &f64Scratch.[0]
            let copied = App.BrowserWasm.copyTypedArrayToNative (int32 raw) (NativePtr.toNativeInt p) byteLen
            if copied < byteLen then
                let startByte = max 0 copied
                Span<byte>(NativePtr.toVoidPtr p, byteLen).Slice(startByte).Clear()
        f64Scratch
    member _.GetSubmitIdsScratch(count: int) : int[] =
        if submitIdsScratch.Length < count then
            submitIdsScratch <- Array.zeroCreate<int> (max count (submitIdsScratch.Length * 2))
        submitIdsScratch
    member _.LogPresentOverflowOnce(msg: string) =
        if not presentOverflowLogged then
            presentOverflowLogged <- true
            eprintfn "[webgpu] %s" msg
    member internal _.AcquireStagingBuffer(dev: IGpuDevice, requiredBytes: uint64) : StagingSlot * GpuBuffer =
        let slot = stagingRing.[stagingNext]
        stagingNext <- (stagingNext + 1) % StagingRingCount
        match slot.Fence with
        | Some f ->
            dev.WaitFence(f, UInt64.MaxValue) |> ignore
            slot.Fence <- Option.None
        | Option.None -> ()
        match slot.Buffer with
        | Some existing when slot.Size >= requiredBytes -> slot, existing
        | oldOpt ->
            oldOpt |> Option.iter dev.DestroyBuffer
            let fresh = dev.CreateBuffer { Size = requiredBytes; Usage = BufferUsage.CopyDst; Label = "webgpu_present_ring" }
            slot.Buffer <- Some fresh
            slot.Size <- requiredBytes
            slot, fresh
    member _.AllocId() = allocId ()
    member internal _.Buffers = buffers
    member internal _.Textures = textures
    member internal _.Views = views
    member internal _.Samplers = samplers
    member internal _.Shaders = shaders
    member internal _.Bgls = bgls
    member internal _.BindGroups = bindGroups
    member internal _.RenderPipes = renderPipes
    member internal _.ComputePipes = computePipes
    member internal _.Encoders = encoders
    member internal _.CmdBufs = cmdBufs

    member this.Submit(ids: int[]) =
        this.SubmitSlice(ids, ids.Length)

    member _.SubmitSlice(ids: int[], count: int) =
        match ensureDevice () with
        | Error _ -> ()
        | Ok dev ->
            for i in 0 .. count - 1 do
                let id = ids.[i]
                match cmdBufs.TryGetValue id with
                | false, _ -> ()
                | true, recs ->
                    cmdBufs.Remove id |> ignore
                    let enc = dev.CreateCommandEncoder()
                    let mutable rPass : IGpuRenderPass option = Option.None
                    let mutable cPass : IGpuComputePass option = Option.None
                    for r in recs do
                        match r with
                        | CmdBeginRender(cvId, loadClear, cl, dvId, dClear) ->
                            let cv = views.[cvId]
                            let da =
                                if dvId > 0 && views.ContainsKey dvId then
                                    Some {
                                        View = views.[dvId].Handle
                                        DepthLoadOp = LoadOp.Clear; DepthStoreOp = StoreOp.Store; DepthClearValue = dClear
                                        StencilLoadOp = LoadOp.Load; StencilStoreOp = StoreOp.Discard; StencilClearValue = 0u
                                    }
                                else Option.None
                            let pass =
                                enc.BeginRenderPass {
                                    Label = "webgpu_rp"
                                    ColorAttachments = [| {
                                        View = cv.Handle
                                        LoadOp = if loadClear then LoadOp.Clear else LoadOp.Load
                                        StoreOp = StoreOp.Store
                                        ClearValue = cl
                                    } |]
                                    DepthStencilAttachment = da
                                }
                            // WebGPU NDC is Y-up; Vulkan 1.1+ negative viewport height flips to Y-up.
                            pass.SetViewport(0.0f, float32 cv.Height, float32 cv.Width, -float32 cv.Height, 0.0f, 1.0f)
                            rPass <- Some pass
                        | CmdRenderPipe pid -> rPass |> Option.iter (fun p -> p.SetPipeline renderPipes.[pid].Handle)
                        | CmdRenderBindGroup(slot, bgId) -> rPass |> Option.iter (fun p -> p.SetBindGroup(slot, bindGroups.[bgId]))
                        | CmdRenderVertexBuf(slot, bId, off) -> rPass |> Option.iter (fun p -> p.SetVertexBuffer(slot, buffers.[bId].Handle, off))
                        | CmdRenderIndexBuf(bId, isU16, off) -> rPass |> Option.iter (fun p -> p.SetIndexBuffer(buffers.[bId].Handle, (if isU16 then IndexFormat.Uint16 else IndexFormat.Uint32), off))
                        | CmdRenderDraw(vc, ic, fv, fi) -> rPass |> Option.iter (fun p -> p.Draw(vc, ic, fv, fi))
                        | CmdRenderDrawIdx(ic, instC, fIdx, baseV, fInst) -> rPass |> Option.iter (fun p -> p.DrawIndexed(ic, instC, fIdx, baseV, fInst))
                        | CmdEndRender -> rPass |> Option.iter (fun p -> p.End()); rPass <- Option.None
                        | CmdBeginCompute -> cPass <- Some (enc.BeginComputePass("webgpu_cp"))
                        | CmdComputePipe pid -> cPass |> Option.iter (fun p -> p.SetPipeline computePipes.[pid].Handle)
                        | CmdComputeBindGroup(slot, bgId) -> cPass |> Option.iter (fun p -> p.SetBindGroup(slot, bindGroups.[bgId]))
                        | CmdComputeDispatch(gx, gy, gz) -> cPass |> Option.iter (fun p -> p.DispatchWorkgroups(gx, gy, gz))
                        | CmdEndCompute -> cPass |> Option.iter (fun p -> p.End()); cPass <- Option.None
                        | CmdCopyBufToBuf(sId, sOff, dId, dOff, sz) -> enc.CopyBufferToBuffer(buffers.[sId].Handle, sOff, buffers.[dId].Handle, dOff, sz)
                        | CmdCopyTexToBuf(tId, dId, dOff, bpr, w, h) -> enc.CopyTextureToBuffer(textures.[tId].Handle, 0u, 0u, w, h, buffers.[dId].Handle, dOff, bpr)
                    let f = dev.Submit [| enc.Finish() |]
                    dev.WaitFence(f, UInt64.MaxValue) |> ignore

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                devOpt |> Option.iter (fun dev ->
                    for kv in renderPipes do dev.DestroyRenderPipeline kv.Value.Handle
                    for kv in computePipes do dev.DestroyComputePipeline kv.Value.Handle
                    for kv in bgls do dev.DestroyBindGroupLayout kv.Value.Handle
                    for kv in shaders do
                        for mkv in kv.Value.Modules do dev.DestroyShaderModule (fst mkv.Value)
                    for kv in samplers do dev.DestroySampler kv.Value
                    for kv in views do dev.DestroyTextureView kv.Value.Handle
                    for kv in textures do dev.DestroyTexture kv.Value.Handle
                    for kv in buffers do dev.DestroyBuffer kv.Value.Handle
                    for slot in stagingRing do
                        slot.Fence |> Option.iter (fun f -> dev.WaitFence(f, UInt64.MaxValue) |> ignore)
                        slot.Fence <- Option.None
                        slot.Buffer |> Option.iter dev.DestroyBuffer
                        slot.Buffer <- Option.None
                        slot.Size <- 0UL
                    presentScratch <- [||]
                    stagedBytes <- [||]
                    dev.Dispose())
                devOpt <- Option.None

let mutable private active : Realm option = Option.None
let mutable private registeredJit : Js.Asm.Jit.JitCompiler option = Option.None
let mutable private stageCanvasShmFn : (byte[] -> int) = fun _ -> -1
let mutable private beginCanvasShmFn : (int -> struct (nativeint * int)) = fun _ -> struct (0n, -1)
let mutable private commitCanvasShmFn : (int -> int -> int) = fun _ _ -> -1

let setCanvasShmDirect (beginStage: int -> struct (nativeint * int)) (commitStage: int -> int -> int) =
    beginCanvasShmFn <- beginStage
    commitCanvasShmFn <- commitStage

let capture () : Realm option = active
let restore (r: Realm option) = active <- r
let dispose (r: Realm option) =
    r |> Option.iter (fun x -> (x :> IDisposable).Dispose())
    if active = r then active <- Option.None

let private argInt (raw: int64) : int =
    let v = int32 raw
    if isSmi v then smiValue v else 0

let private readBytes (raw: int64) (byteLen: int) : byte[] =
    if byteLen <= 0 then [||]
    else
        let bytes = GC.AllocateUninitializedArray<byte> byteLen
        use p = fixed &bytes.[0]
        let copied = App.BrowserWasm.copyTypedArrayToNative (int32 raw) (NativePtr.toNativeInt p) byteLen
        if copied = byteLen then bytes elif copied > 0 then bytes.[0 .. copied - 1] else [||]

let private writeBytes (raw: int64) (src: byte[]) : int =
    if src.Length = 0 then 0
    else
        use p = fixed &src.[0]
        App.BrowserWasm.copyNativeToTypedArray (int32 raw) (NativePtr.toNativeInt p) src.Length

let private readStr (raw: int64) : string =
    match Js.Runtime.Builtins.tryDecodeTaggedString raw with
    | Some s -> s
    | Option.None -> ""

let private mapBufUsage (u: uint32) =
    let mutable f = BufferUsage.None
    if (u &&& 0x04u) <> 0u then f <- f ||| BufferUsage.CopySrc
    if (u &&& 0x08u) <> 0u then f <- f ||| BufferUsage.CopyDst
    if (u &&& 0x10u) <> 0u then f <- f ||| BufferUsage.Index
    if (u &&& 0x20u) <> 0u then f <- f ||| BufferUsage.Vertex
    if (u &&& 0x40u) <> 0u then f <- f ||| BufferUsage.Uniform
    if (u &&& 0x80u) <> 0u then f <- f ||| BufferUsage.Storage
    f ||| BufferUsage.CopySrc ||| BufferUsage.CopyDst

let private mapTexUsage (u: uint32) =
    let mutable f = TextureUsage.None
    if (u &&& 0x01u) <> 0u then f <- f ||| TextureUsage.CopySrc
    if (u &&& 0x02u) <> 0u then f <- f ||| TextureUsage.CopyDst
    if (u &&& 0x04u) <> 0u then f <- f ||| TextureUsage.TextureBinding
    if (u &&& 0x08u) <> 0u then f <- f ||| TextureUsage.StorageBinding
    if (u &&& 0x10u) <> 0u then f <- f ||| TextureUsage.RenderAttachment
    f ||| TextureUsage.CopySrc ||| TextureUsage.CopyDst

let private mapTexFmt (code: int) =
    match code with
    | 1 -> TextureFormat.BGRA8Unorm
    | 2 -> TextureFormat.Depth32Float
    | 3 -> TextureFormat.Depth24Plus
    | 4 -> TextureFormat.Depth24PlusStencil8
    | 5 -> TextureFormat.RGBA8UnormSrgb
    | 6 -> TextureFormat.RGBA16Float
    | 7 -> TextureFormat.RGBA32Float
    | 8 -> TextureFormat.R8Unorm
    | _ -> TextureFormat.RGBA8Unorm

let private mapVtxFmt (code: int) =
    match code with
    | 1 -> VertexFormat.Float32
    | 2 -> VertexFormat.Float32x2
    | 3 -> VertexFormat.Float32x3
    | 4 -> VertexFormat.Float32x4
    | 5 -> VertexFormat.Uint32
    | 6 -> VertexFormat.Int32
    | 7 -> VertexFormat.Unorm8x4
    | _ -> VertexFormat.Float32x3

let private gpuStage (r: int64) (rawView: int64) (byteLen: int64) : int64 =
    let _ = r
    match active with
    | Option.None -> -1L
    | Some realm ->
        let bs = readBytes rawView (int byteLen)
        realm.SetStaged bs
        int64 bs.Length

let private ensureShaderMod (realm: Realm) (dev: IGpuDevice) (shId: int) (entryName: string) (wantStage: Stage option) =
    let sh = realm.Shaders.[shId]
    match sh.Modules.TryGetValue entryName with
    | true, pair -> Ok pair
    | _ ->
        let epOpt =
            sh.Compiled.EntryPoints
            |> List.tryFind (fun e ->
                (entryName = "" || e.Name = entryName) &&
                (match wantStage with
                 | Option.None -> true
                 | Some Stage.Vertex -> e.Stage = Stage.Vertex
                 | Some Stage.Fragment -> e.Stage = Stage.Fragment
                 | Some (Stage.Compute _) -> match e.Stage with Stage.Compute _ -> true | _ -> false))
        match epOpt with
        | Option.None -> Error (sprintf "WGSL entry point '%s' not found" entryName)
        | Some ep ->
            match dev.CreateShaderModule { Source = IrKernel ep.Kernel; Label = ep.Name } with
            | Error e -> Error e
            | Ok sm ->
                sh.Modules.[entryName] <- (sm, ep)
                Ok (sm, ep)

let private makeAutoBgl (realm: Realm) (dev: IGpuDevice) (eps: WgslEntryPoint list) : int =
    let map = Dictionary<int, ShaderStage * BindingType>()
    for ep in eps do
        let stFlag =
            match ep.Stage with
            | Stage.Vertex -> ShaderStage.Vertex
            | Stage.Fragment -> ShaderStage.Fragment
            | Stage.Compute _ -> ShaderStage.Compute
        for bd in ep.Bindings do
            let bt =
                match bd.Kind with
                | WgslBindingKind.UniformBuffer -> BindingType.UniformBuffer
                | WgslBindingKind.StorageBuffer ro -> BindingType.StorageBuffer ro
                | WgslBindingKind.SampledTexture2D -> BindingType.SampledTexture
                | WgslBindingKind.Sampler -> BindingType.Sampler
            match map.TryGetValue bd.Binding with
            | true, (prevSt, _) -> map.[bd.Binding] <- (prevSt ||| stFlag, bt)
            | _ -> map.[bd.Binding] <- (stFlag, bt)
    let entries = map |> Seq.map (fun kv -> { Binding = uint32 kv.Key; Visibility = fst kv.Value; Type = snd kv.Value }) |> Seq.toArray
    let id = realm.AllocId()
    realm.Bgls.[id] <- { Handle = dev.CreateBindGroupLayout { Entries = entries; Label = "webgpu_auto_bgl" }; Entries = entries }
    id

let private gpuCall (op: int64) (arg: int64) (extra: int64) : int64 =
    try
        match active with
        | Option.None -> -1L
        | Some realm ->
            let opcode = int op
            if opcode = 1 then
                if realm.Init() then 1L else 0L
            else
            match realm.Device with
            | Error _ -> -1L
            | Ok dev ->
                let inline readF64 raw count = realm.ReadF64Scratch(raw, count)
                match opcode with
                | 2 ->
                    // stage string
                    realm.SetStaged(Encoding.UTF8.GetBytes(readStr arg)); 0L
                | 3 ->
                    // readback staged bytes into TypedArray
                    int64 (writeBytes arg (realm.GetStaged()))

                // Buffers
                | 10 ->
                    // createBuffer(size, usage)
                    let a = readF64 arg 2
                    let sz = uint64 (max 1.0 a.[0])
                    let usage = mapBufUsage (uint32 a.[1])
                    let h = dev.CreateBuffer { Size = sz; Usage = usage; Label = "webgpu_buf" }
                    let id = realm.AllocId()
                    realm.Buffers.[id] <- { Handle = h; Size = sz; Usage = usage; Shadow = [||] }
                    int64 id
                | 11 ->
                    let id = argInt arg
                    match realm.Buffers.TryGetValue id with
                    | true, b -> realm.Buffers.Remove id |> ignore; dev.DestroyBuffer b.Handle
                    | _ -> ()
                    0L
                | 12 ->
                    // writeBuffer(bufId, offset) using staged bytes
                    let a = readF64 arg 2
                    let b = realm.Buffers.[int a.[0]]
                    let bs = realm.GetStaged()
                    if bs.Length > 0 then dev.WriteBuffer(b.Handle, uint64 a.[1], bs)
                    0L
                | 13 ->
                    // readBuffer(bufId, offset, size) -> staged bytes
                    let a = readF64 arg 3
                    let b = realm.Buffers.[int a.[0]]
                    let sz64 = int64 a.[2]
                    if sz64 <= 0L then
                        realm.SetStaged [||]
                        0L
                    elif sz64 > MaxCanvasShmBytes then
                        realm.LogPresentOverflowOnce(sprintf "readBuffer exceeds 64 MiB cap (%d bytes)" sz64)
                        -1L
                    else
                        let sz = int sz64
                        let dst = realm.GetStagedExact sz
                        dev.ReadBuffer(b.Handle, uint64 a.[1], dst)
                        int64 sz

                // Textures & Views & Samplers
                | 20 ->
                    // createTexture(w, h, formatCode, usage)
                    let a = readF64 arg 4
                    let w, h = uint32 (max 1.0 a.[0]), uint32 (max 1.0 a.[1])
                    let fmt = mapTexFmt (int a.[2])
                    let usage = mapTexUsage (uint32 a.[3])
                    let t = dev.CreateTexture { Width = w; Height = h; DepthOrArrayLayers = 1u; MipLevelCount = 1u; Dimension = TextureDimension.D2; Format = fmt; Usage = usage; Label = "webgpu_tex" }
                    let id = realm.AllocId()
                    realm.Textures.[id] <- { Handle = t; Width = w; Height = h; Format = fmt; Usage = usage }
                    int64 id
                | 21 ->
                    let tid = argInt arg
                    let t = realm.Textures.[tid]
                    let tv = dev.CreateTextureView(t.Handle, { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
                    let id = realm.AllocId()
                    realm.Views.[id] <- { Handle = tv; TextureId = tid; Format = t.Format; Width = t.Width; Height = t.Height }
                    int64 id
                | 22 ->
                    // writeTexture(texId, bytesPerRow, w, h) using staged bytes
                    let a = readF64 arg 4
                    let t = realm.Textures.[int a.[0]]
                    dev.WriteTexture(t.Handle, realm.GetStaged(), uint32 a.[1], uint32 a.[2], uint32 a.[3])
                    0L
                | 23 ->
                    let tid = argInt arg
                    match realm.Textures.TryGetValue tid with
                    | true, t -> realm.Textures.Remove tid |> ignore; dev.DestroyTexture t.Handle
                    | _ -> ()
                    0L
                | 24 ->
                    // createSampler(magLinear, minLinear, addrU, addrV)
                    let a = readF64 arg 4
                    let addr m = if m = 1 then AddressMode.Repeat elif m = 2 then AddressMode.MirrorRepeat else AddressMode.ClampToEdge
                    let s = dev.CreateSampler {
                        MagFilter = if a.[0] <> 0.0 then FilterMode.Linear else FilterMode.Nearest
                        MinFilter = if a.[1] <> 0.0 then FilterMode.Linear else FilterMode.Nearest
                        MipmapFilter = FilterMode.Nearest
                        AddressModeU = addr (int a.[2]); AddressModeV = addr (int a.[3]); AddressModeW = AddressMode.ClampToEdge
                        MaxAnisotropy = 1.0f; Compare = Option.None
                    }
                    let id = realm.AllocId()
                    realm.Samplers.[id] <- s
                    int64 id

                // Shader module (WGSL)
                | 30 ->
                    let wgsl = Encoding.UTF8.GetString(realm.GetStaged())
                    match Gpu.Wgsl.compileModule wgsl with
                    | Error e ->
                        if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then
                            eprintfn "[webgpu] WGSL compile error: %s" e
                        realm.SetStaged(Encoding.UTF8.GetBytes e)
                        0L
                    | Ok compiled ->
                        let id = realm.AllocId()
                        realm.Shaders.[id] <- { Compiled = compiled; Modules = Dictionary() }
                        int64 id

                // BindGroupLayout & BindGroup
                | 40 ->
                    // createBindGroupLayout(count, [binding, visibility, typeCode]...)
                    let a = readF64 arg (1 + 3 * (argInt extra))
                    let cnt = int a.[0]
                    let entries =
                        Array.init cnt (fun i ->
                            let b = uint32 a.[1 + i * 3]
                            let vis = uint32 a.[2 + i * 3]
                            let tc = int a.[3 + i * 3]
                            let bt =
                                match tc with
                                | 0 -> BindingType.UniformBuffer
                                | 1 -> BindingType.StorageBuffer true
                                | 2 -> BindingType.StorageBuffer false
                                | 3 -> BindingType.SampledTexture
                                | 4 -> BindingType.Sampler
                                | _ -> BindingType.UniformBuffer
                            { Binding = b; Visibility = LanguagePrimitives.EnumOfValue<uint32, ShaderStage> vis; Type = bt })
                    let id = realm.AllocId()
                    realm.Bgls.[id] <- { Handle = dev.CreateBindGroupLayout { Entries = entries; Label = "webgpu_bgl" }; Entries = entries }
                    int64 id
                | 41 ->
                    // createBindGroup(bglId, count, [binding, kindCode, resId, off, sz]...)
                    let n = argInt extra
                    let a = readF64 arg (2 + 5 * n)
                    let bglId = int a.[0]
                    let cnt = int a.[1]
                    let entries =
                        Array.init cnt (fun i ->
                            let bind = uint32 a.[2 + i * 5]
                            let kind = int a.[3 + i * 5]
                            let rid = int a.[4 + i * 5]
                            let off = uint64 a.[5 + i * 5]
                            let sz = uint64 a.[6 + i * 5]
                            let res =
                                match kind with
                                | 0 -> BufferBinding(realm.Buffers.[rid].Handle, off, sz)
                                | 1 -> TextureViewBinding realm.Views.[rid].Handle
                                | 2 -> SamplerBinding realm.Samplers.[rid]
                                | _ -> BufferBinding(realm.Buffers.[rid].Handle, off, sz)
                            { Binding = bind; Resource = res })
                    let bg = dev.CreateBindGroup { Layout = realm.Bgls.[bglId].Handle; Entries = entries; Label = "webgpu_bg" }
                    let id = realm.AllocId()
                    realm.BindGroups.[id] <- bg
                    int64 id

                // Compute Pipeline: (bglIdOr0, shaderId) + staged entryPoint
                | 50 ->
                    let a = readF64 arg 2
                    let bglIn = int a.[0]
                    let shId = int a.[1]
                    let epName = Encoding.UTF8.GetString(realm.GetStaged())
                    match ensureShaderMod realm dev shId epName (Some (Stage.Compute(1,1,1))) with
                    | Error e ->
                        if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then eprintfn "[webgpu] cs: %s" e
                        0L
                    | Ok (sm, ep) ->
                        let bglId, autoOpt =
                            if bglIn > 0 then bglIn, Option.None
                            else let aid = makeAutoBgl realm dev [ ep ] in aid, Some aid
                        match dev.CreateComputePipeline { BindGroupLayouts = [| realm.Bgls.[bglId].Handle |]; Shader = sm; EntryPoint = "main"; Label = "webgpu_cp" } with
                        | Error e ->
                            if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then eprintfn "[webgpu] cp: %s" e
                            0L
                        | Ok pipe ->
                            let id = realm.AllocId()
                            realm.ComputePipes.[id] <- { Handle = pipe; AutoBgl = autoOpt }
                            int64 id
                | 51 ->
                    // getBindGroupLayout(pipeId, isCompute)
                    let a = readF64 arg 2
                    let pid = int a.[0]
                    let isComp = a.[1] <> 0.0
                    let res =
                        if isComp then realm.ComputePipes.[pid].AutoBgl |> Option.defaultValue 0
                        else realm.RenderPipes.[pid].AutoBgl |> Option.defaultValue 0
                    int64 res

                // Render Pipeline: packed f64 + staged "vsEntry\nfsEntry"
                | 52 ->
                    let total = argInt extra
                    let a = readF64 arg total
                    let bglIn = int a.[0]
                    let vsId = int a.[1]
                    let fsId = int a.[2]
                    let targetFmt = mapTexFmt (int a.[3])
                    let hasDepth = a.[4] <> 0.0
                    let depthFmt = mapTexFmt (int a.[5])
                    let depthWrite = a.[6] <> 0.0
                    let topo = match int a.[7] with 1 -> PrimitiveTopology.LineList | 2 -> PrimitiveTopology.LineStrip | 3 -> PrimitiveTopology.TriangleStrip | 4 -> PrimitiveTopology.PointList | _ -> PrimitiveTopology.TriangleList
                    let cull = match int a.[8] with 1 -> CullMode.Front | 2 -> CullMode.Back | _ -> CullMode.None
                    let vbCount = int a.[9]
                    let mutable cur = 10
                    let vbs = List<VertexBufferLayout>()
                    for _ in 0 .. vbCount - 1 do
                        let stride = uint64 a.[cur]
                        let step = if int a.[cur + 1] = 1 then VertexStepMode.Instance else VertexStepMode.Vertex
                        let ac = int a.[cur + 2]
                        cur <- cur + 3
                        let attrs =
                            Array.init ac (fun _ ->
                                let fmt = mapVtxFmt (int a.[cur])
                                let off = uint64 a.[cur + 1]
                                let loc = uint32 a.[cur + 2]
                                cur <- cur + 3
                                { Format = fmt; Offset = off; ShaderLocation = loc })
                        vbs.Add { ArrayStride = stride; StepMode = step; Attributes = attrs }
                    let names = Encoding.UTF8.GetString(realm.GetStaged()).Split('\n')
                    let vsName = if names.Length > 0 then names.[0] else ""
                    let fsName = if names.Length > 1 then names.[1] else ""
                    match ensureShaderMod realm dev vsId vsName (Some Stage.Vertex) with
                    | Error e ->
                        if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then eprintfn "[webgpu] vs: %s" e
                        0L
                    | Ok (vsMod, vsEp) ->
                    let fsRes =
                        if fsId > 0 then ensureShaderMod realm dev fsId fsName (Some Stage.Fragment) |> Result.map Some
                        else Ok Option.None
                    match fsRes with
                    | Error e ->
                        if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then eprintfn "[webgpu] fs: %s" e
                        0L
                    | Ok fsOpt ->
                        let eps = vsEp :: (match fsOpt with Some (_, f) -> [ f ] | Option.None -> [])
                        let bglId, autoOpt =
                            if bglIn > 0 then bglIn, Option.None
                            else let aid = makeAutoBgl realm dev eps in aid, Some aid
                        let ds = if hasDepth then Some { Format = depthFmt; DepthWriteEnabled = depthWrite; DepthCompare = CompareFunction.Less } else Option.None
                        match dev.CreateRenderPipeline {
                            Label = "webgpu_rp"
                            BindGroupLayouts = [| realm.Bgls.[bglId].Handle |]
                            VertexShader = vsMod; VertexEntryPoint = "main"
                            FragmentShader = fsOpt |> Option.map fst; FragmentEntryPoint = "main"
                            VertexBuffers = vbs.ToArray()
                            Targets = [| { Format = targetFmt; Blend = Option.None; WriteMask = ColorWriteMask.All } |]
                            Primitive = { Topology = topo; FrontFace = FrontFace.CCW; CullMode = cull }
                            DepthStencil = ds
                        } with
                        | Error e ->
                            if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then eprintfn "[webgpu] rp: %s" e
                            0L
                        | Ok pipe ->
                            let id = realm.AllocId()
                            realm.RenderPipes.[id] <- { Handle = pipe; AutoBgl = autoOpt }
                            int64 id

                // Command Encoder
                | 60 ->
                    let id = realm.AllocId()
                    realm.Encoders.[id] <- List<CmdRecord>()
                    int64 id
                | 61 ->
                    let a = readF64 arg 9
                    realm.Encoders.[int a.[0]].Add(CmdBeginRender(int a.[1], a.[2] <> 0.0, { R = float32 a.[3]; G = float32 a.[4]; B = float32 a.[5]; A = float32 a.[6] }, int a.[7], float32 a.[8]))
                    0L
                | 62 ->
                    let a = readF64 arg 2
                    realm.Encoders.[int a.[0]].Add(CmdRenderPipe(int a.[1])); 0L
                | 63 ->
                    let a = readF64 arg 3
                    realm.Encoders.[int a.[0]].Add(CmdRenderBindGroup(uint32 a.[1], int a.[2])); 0L
                | 64 ->
                    let a = readF64 arg 4
                    realm.Encoders.[int a.[0]].Add(CmdRenderVertexBuf(uint32 a.[1], int a.[2], uint64 a.[3])); 0L
                | 65 ->
                    let a = readF64 arg 4
                    realm.Encoders.[int a.[0]].Add(CmdRenderIndexBuf(int a.[1], a.[2] <> 0.0, uint64 a.[3])); 0L
                | 66 ->
                    let a = readF64 arg 5
                    realm.Encoders.[int a.[0]].Add(CmdRenderDraw(uint32 a.[1], uint32 a.[2], uint32 a.[3], uint32 a.[4])); 0L
                | 67 ->
                    let a = readF64 arg 6
                    realm.Encoders.[int a.[0]].Add(CmdRenderDrawIdx(uint32 a.[1], uint32 a.[2], uint32 a.[3], int32 a.[4], uint32 a.[5])); 0L
                | 68 ->
                    realm.Encoders.[argInt arg].Add(CmdEndRender); 0L
                | 70 ->
                    realm.Encoders.[argInt arg].Add(CmdBeginCompute); 0L
                | 71 ->
                    let a = readF64 arg 2
                    realm.Encoders.[int a.[0]].Add(CmdComputePipe(int a.[1])); 0L
                | 72 ->
                    let a = readF64 arg 3
                    realm.Encoders.[int a.[0]].Add(CmdComputeBindGroup(uint32 a.[1], int a.[2])); 0L
                | 73 ->
                    let a = readF64 arg 4
                    realm.Encoders.[int a.[0]].Add(CmdComputeDispatch(uint32 a.[1], uint32 a.[2], uint32 a.[3])); 0L
                | 74 ->
                    realm.Encoders.[argInt arg].Add(CmdEndCompute); 0L
                | 75 ->
                    let a = readF64 arg 6
                    realm.Encoders.[int a.[0]].Add(CmdCopyBufToBuf(int a.[1], uint64 a.[2], int a.[3], uint64 a.[4], uint64 a.[5])); 0L
                | 76 ->
                    let a = readF64 arg 7
                    realm.Encoders.[int a.[0]].Add(CmdCopyTexToBuf(int a.[1], int a.[2], uint64 a.[3], uint32 a.[4], uint32 a.[5], uint32 a.[6])); 0L
                | 77 ->
                    // finish(encId) -> cmdBufId
                    let encId = argInt arg
                    let recs = List.ofSeq realm.Encoders.[encId]
                    realm.Encoders.Remove encId |> ignore
                    let cid = realm.AllocId()
                    realm.CmdBufs.[cid] <- recs
                    int64 cid
                | 78 ->
                    // submit([cmdBufIds...])
                    let n = argInt extra
                    if n > 0 then
                        let a = readF64 arg n
                        let ids = realm.GetSubmitIdsScratch n
                        for i in 0 .. n - 1 do ids.[i] <- int a.[i]
                        realm.SubmitSlice(ids, n)
                    0L
                | 80 ->
                    // presentTextureToShm(texId) -> uses persistent 3-slot staging buffer ring + direct ReadBufferSpan into canvas SHM Span<byte>.
                    // Returns shmOffset (>= 0), -2L when staged in realm (SHM full / unavailable), or -1L on invalid dimensions.
                    let t = realm.Textures.[argInt arg]
                    let rowBytes64 = uint64 t.Width * 4UL
                    let maxBytes64 = uint64 MaxCanvasShmBytes
                    if t.Width = 0u || t.Height = 0u || rowBytes64 > maxBytes64 || uint64 t.Height > maxBytes64 / rowBytes64 then
                        realm.LogPresentOverflowOnce(sprintf "presentTextureToShm exceeds 64 MiB cap (%ux%u)" t.Width t.Height)
                        -1L
                    else
                        let total64 = rowBytes64 * uint64 t.Height
                        let total = int total64
                        let slot, rb = realm.AcquireStagingBuffer(dev, total64)
                        let enc = dev.CreateCommandEncoder()
                        enc.CopyTextureToBuffer(t.Handle, 0u, 0u, t.Width, t.Height, rb, 0UL, uint32 rowBytes64)
                        let f = dev.Submit [| enc.Finish() |]
                        slot.Fence <- Some f
                        dev.WaitFence(f, UInt64.MaxValue) |> ignore
                        slot.Fence <- Option.None
                        let struct (shmPtr, shmOff) = beginCanvasShmFn total
                        if shmPtr <> 0n && shmOff >= 0 then
                            dev.ReadBufferSpan(rb, 0UL, Span<byte>(shmPtr.ToPointer(), total))
                            let offset = commitCanvasShmFn shmOff total
                            if offset >= 0 then int64 offset
                            else
                                let fallback = GC.AllocateUninitializedArray<byte> total
                                dev.ReadBuffer(rb, 0UL, fallback)
                                realm.SetStaged fallback
                                realm.LogPresentOverflowOnce(sprintf "presentTextureToShm SHM commit failed for %ux%u (%d bytes); staged in realm (sentinel -2)" t.Width t.Height total)
                                -2L
                        else
                            let px = realm.GetPresentScratch total
                            dev.ReadBuffer(rb, 0UL, px)
                            let offset = stageCanvasShmFn px
                            if offset >= 0 then int64 offset
                            else
                                realm.SetStaged(Array.copy px)
                                realm.LogPresentOverflowOnce(sprintf "presentTextureToShm SHM unavailable/full for %ux%u (%d bytes); staged in realm (sentinel -2)" t.Width t.Height total)
                                -2L
                | _ -> -1L
    with ex ->
        if Environment.GetEnvironmentVariable("WEBGPU_TRACE") = "1" then
            eprintfn "[webgpu] op=%d failed: %s" (int op) ex.Message
        -1L

let private source = lazy Browser.EmbeddedScripts.webGpu

let resetForNewWorld (stageShm: byte[] -> int) =
    stageCanvasShmFn <- stageShm
    active |> Option.iter (fun r -> (r :> IDisposable).Dispose())
    active <- Option.None

let compileAndPrepare (jit: Js.Asm.Jit.JitCompiler) (stageShm: byte[] -> int) : nativeint =
    stageCanvasShmFn <- stageShm
    active |> Option.iter (fun r -> (r :> IDisposable).Dispose())
    active <- Some (new Realm())
    if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
        registerManagedHostBuiltin jit "browser_webgpu_call" [ HostArg.Smi; HostArg.Raw; HostArg.Raw ] HostResult.Smi (DomTernaryDelegate gpuCall)
        registerManagedHostBuiltin jit "browser_webgpu_stage" [ HostArg.Smi; HostArg.Raw; HostArg.Smi ] HostResult.Smi (DomTernaryDelegate gpuStage)
        registeredJit <- Some jit
    compileWithBuiltinAccessNative true jit source.Value

let install (jit: Js.Asm.Jit.JitCompiler) (stageShm: byte[] -> int) =
    let addr = compileAndPrepare jit stageShm
    let entry = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(addr)
    runWithHeapNamed "browser-webgpu-install" entry |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

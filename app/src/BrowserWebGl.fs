module App.BrowserWebGl

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open Js.Compile.Compile
open Js.Value.Tagged
open Rbt.Gpu.Device
open Rbt.Gpu.Vulkan
type private GlCtx = Rbt.Gpu.Gles3.Gles3Context.Gles3Context

type Realm() =
    let contexts = Dictionary<int, GlCtx>()
    let staged = Dictionary<int, byte[]>()
    let mutable nextCtxId = 1
    let mutable sharedDev : IGpuDevice option = Option.None
    let mutable disposed = false

    let ensureDevice () : Result<IGpuDevice, string> =
        match sharedDev with
        | Some d -> Ok d
        | Option.None ->
            match VulkanDevice.create () with
            | Error e -> Error e
            | Ok d ->
                sharedDev <- Some d
                Ok d

    member _.CreateContext(w: int, h: int) : int =
        if disposed then 0
        else
            match ensureDevice () with
            | Error e ->
                if Environment.GetEnvironmentVariable("WEBGL_TRACE") = "1" then
                    eprintfn "[webgl] VulkanDevice.create failed: %s" e
                0
            | Ok dev ->
                try
                    let id = nextCtxId
                    nextCtxId <- nextCtxId + 1
                    contexts.[id] <- new GlCtx(dev, max 1 w, max 1 h)
                    staged.[id] <- [||]
                    id
                with ex ->
                    if Environment.GetEnvironmentVariable("WEBGL_TRACE") = "1" then
                        eprintfn "[webgl] Gles3Context create failed: %s" ex.Message
                    0

    member _.TryGet(id: int) =
        match contexts.TryGetValue id with
        | true, c -> Some c
        | _ -> Option.None

    member _.SetStaged(id: int, bs: byte[]) = staged.[id] <- bs
    member _.GetStaged(id: int) =
        match staged.TryGetValue id with true, b -> b | _ -> [||]

    member _.DestroyContext(id: int) =
        match contexts.TryGetValue id with
        | true, c ->
            contexts.Remove id |> ignore
            staged.Remove id |> ignore
            (c :> IDisposable).Dispose()
        | _ -> ()

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                for kv in contexts do (kv.Value :> IDisposable).Dispose()
                contexts.Clear()
                staged.Clear()
                sharedDev |> Option.iter (fun d -> d.Dispose())
                sharedDev <- Option.None

let mutable private active : Realm option = Option.None
let mutable private registeredJit : Js.Asm.Jit.JitCompiler option = Option.None
let mutable private stageCanvasShmFn : (byte[] -> int) = fun _ -> -1

let capture () : Realm option = active
let restore (realm: Realm option) = active <- realm
let dispose (realm: Realm option) =
    realm |> Option.iter (fun r -> (r :> IDisposable).Dispose())
    if active = realm then active <- Option.None

let private readF64Args (raw: int64) (count: int) : float[] =
    let out = Array.zeroCreate<float> count
    let byteLen = count * 8
    let bytes = Array.zeroCreate<byte> byteLen
    let h = GCHandle.Alloc(bytes, GCHandleType.Pinned)
    try
        let copied = App.BrowserWasm.copyTypedArrayToNative (int32 raw) (h.AddrOfPinnedObject()) byteLen
        if copied > 0 then
            Buffer.BlockCopy(bytes, 0, out, 0, min copied byteLen)
    finally
        h.Free()
    out

let private readBytes (raw: int64) (byteLen: int) : byte[] =
    if byteLen <= 0 then [||]
    else
        let bytes = Array.zeroCreate<byte> byteLen
        let h = GCHandle.Alloc(bytes, GCHandleType.Pinned)
        try
            let copied = App.BrowserWasm.copyTypedArrayToNative (int32 raw) (h.AddrOfPinnedObject()) byteLen
            if copied = byteLen then bytes
            elif copied > 0 then bytes.[0 .. copied - 1]
            else [||]
        finally
            h.Free()

let private writeBytes (raw: int64) (src: byte[]) : int =
    if src.Length = 0 then 0
    else
        let h = GCHandle.Alloc(src, GCHandleType.Pinned)
        try
            App.BrowserWasm.copyNativeToTypedArray (int32 raw) (h.AddrOfPinnedObject()) src.Length
        finally
            h.Free()

let private readStr (raw: int64) : string =
    match Js.Runtime.Builtins.tryDecodeTaggedString raw with
    | Some s -> s
    | Option.None -> ""

let private argInt (raw: int64) : int =
    let v = int32 raw
    if isSmi v then smiValue v else 0

let private glCreate (w: int64) (h: int64) : int64 =
    match active with
    | Option.None -> 0L
    | Some r -> int64 (r.CreateContext(int w, int h))

let private glCall (ctxId: int64) (op: int64) (arg: int64) : int64 =
    try
        match active with
        | Option.None -> -1L
        | Some realm ->
            let cid = int ctxId
            let opcode = int op
            if opcode = 999 then
                realm.DestroyContext cid
                0L
            else
            match realm.TryGet cid with
            | Option.None -> -1L
            | Some gl ->
                match opcode with
                // Stage / readback raw bytes for zero-ambiguity TypedArray transfer
                | 100 ->
                    // Read full byteLength from a separate staging op using length encoded? Better: op 100 reads stagedLen set via op 99
                    let len = int (realm.GetStaged cid |> fun _ -> 0)
                    let _ = len
                    -1L
                | 101 ->
                    let data = realm.GetStaged cid
                    int64 (writeBytes arg data)
                | 102 ->
                    // Set string staged (e.g. shaderSource, uniform/attrib names)
                    realm.SetStaged(cid, Encoding.UTF8.GetBytes(readStr arg))
                    0L
                | 103 ->
                    // Stage N bytes from TypedArray (stored via op 104 setting byte count? No — read with arg packed in f64?)
                    // Handled by browser_webgl_stage below!
                    -1L

                // --- Queries / State ---
                | 1 -> int64 (gl.GetError())
                | 2 ->
                    let a = readF64Args arg 1
                    int64 (gl.GetParameterInt(uint32 a.[0]))
                | 3 ->
                    let a = readF64Args arg 1
                    let s = gl.GetString(uint32 a.[0])
                    let bs = Encoding.UTF8.GetBytes s
                    realm.SetStaged(cid, bs)
                    int64 bs.Length
                | 4 ->
                    let a = readF64Args arg 2
                    gl.Resize(int a.[0], int a.[1]); 0L
                | 5 ->
                    let a = readF64Args arg 4
                    gl.Viewport(int a.[0], int a.[1], int a.[2], int a.[3]); 0L
                | 6 ->
                    let a = readF64Args arg 4
                    gl.Scissor(int a.[0], int a.[1], int a.[2], int a.[3]); 0L
                | 7 ->
                    let a = readF64Args arg 4
                    gl.ClearColor(float32 a.[0], float32 a.[1], float32 a.[2], float32 a.[3]); 0L
                | 8 ->
                    let a = readF64Args arg 1
                    gl.ClearDepth(float32 a.[0]); 0L
                | 9 ->
                    let a = readF64Args arg 1
                    gl.ClearStencil(int a.[0]); 0L
                | 10 ->
                    let a = readF64Args arg 1
                    gl.Clear(uint32 a.[0]); 0L
                | 11 ->
                    let a = readF64Args arg 1
                    gl.Enable(uint32 a.[0]); 0L
                | 12 ->
                    let a = readF64Args arg 1
                    gl.Disable(uint32 a.[0]); 0L
                | 13 ->
                    let a = readF64Args arg 1
                    gl.DepthFunc(uint32 a.[0]); 0L
                | 14 ->
                    let a = readF64Args arg 1
                    gl.DepthMask(a.[0] <> 0.0); 0L
                | 15 ->
                    let a = readF64Args arg 4
                    gl.ColorMask(a.[0] <> 0.0, a.[1] <> 0.0, a.[2] <> 0.0, a.[3] <> 0.0); 0L
                | 16 ->
                    let a = readF64Args arg 2
                    gl.BlendFunc(uint32 a.[0], uint32 a.[1]); 0L
                | 17 ->
                    let a = readF64Args arg 4
                    gl.BlendFuncSeparate(uint32 a.[0], uint32 a.[1], uint32 a.[2], uint32 a.[3]); 0L
                | 18 ->
                    let a = readF64Args arg 1
                    gl.BlendEquation(uint32 a.[0]); 0L
                | 19 ->
                    let a = readF64Args arg 2
                    gl.BlendEquationSeparate(uint32 a.[0], uint32 a.[1]); 0L
                | 20 ->
                    let a = readF64Args arg 4
                    gl.BlendColor(float32 a.[0], float32 a.[1], float32 a.[2], float32 a.[3]); 0L
                | 21 ->
                    let a = readF64Args arg 1
                    gl.CullFace(uint32 a.[0]); 0L
                | 22 ->
                    let a = readF64Args arg 1
                    gl.FrontFace(uint32 a.[0]); 0L
                | 23 ->
                    let a = readF64Args arg 2
                    gl.PixelStorei(uint32 a.[0], int a.[1]); 0L
                | 24 -> gl.Finish(); 0L
                | 25 -> gl.Flush(); 0L
                | 26 ->
                    let a = readF64Args arg 2
                    gl.DepthRangef(float32 a.[0], float32 a.[1]); 0L
                | 27 ->
                    let a = readF64Args arg 2
                    gl.PolygonOffset(float32 a.[0], float32 a.[1]); 0L
                | 28 ->
                    let a = readF64Args arg 3
                    gl.StencilFunc(uint32 a.[0], int a.[1], uint32 a.[2]); 0L
                | 29 ->
                    let a = readF64Args arg 3
                    gl.StencilOp(uint32 a.[0], uint32 a.[1], uint32 a.[2]); 0L
                | 130 ->
                    let a = readF64Args arg 1
                    gl.StencilMask(uint32 a.[0]); 0L
                | 131 ->
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let fs = Array.zeroCreate<float32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, fs, 0, fs.Length * 4)
                    gl.ClearBufferfv(uint32 a.[0], int a.[1], fs); 0L
                | 132 ->
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let vs = Array.zeroCreate<int> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, vs, 0, vs.Length * 4)
                    gl.ClearBufferiv(uint32 a.[0], int a.[1], vs); 0L
                | 133 ->
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let vs = Array.zeroCreate<uint32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, vs, 0, vs.Length * 4)
                    gl.ClearBufferuiv(uint32 a.[0], int a.[1], vs); 0L
                | 134 ->
                    let a = readF64Args arg 4
                    gl.ClearBufferfi(uint32 a.[0], int a.[1], float32 a.[2], int a.[3]); 0L
                | 135 ->
                    let a = readF64Args arg 5
                    gl.TexStorage2D(uint32 a.[0], int a.[1], uint32 a.[2], int a.[3], int a.[4]); 0L
                | 136 ->
                    let a = readF64Args arg 10
                    gl.BlitFramebuffer(int a.[0], int a.[1], int a.[2], int a.[3],
                                       int a.[4], int a.[5], int a.[6], int a.[7],
                                       uint32 a.[8], uint32 a.[9]); 0L
                | 137 ->
                    let a = readF64Args arg 2
                    int64 (gl.GetProgramiv(uint32 a.[0], uint32 a.[1]))
                | 138 ->
                    let a = readF64Args arg 2
                    match gl.GetActiveUniform(uint32 a.[0], int a.[1]) with
                    | Some info ->
                        let bs = Encoding.UTF8.GetBytes(sprintf "%s\n%d\n%u" info.Name info.Size info.GlType)
                        realm.SetStaged(cid, bs)
                        int64 bs.Length
                    | Option.None -> 0L
                | 139 ->
                    let a = readF64Args arg 2
                    match gl.GetActiveAttrib(uint32 a.[0], int a.[1]) with
                    | Some info ->
                        let bs = Encoding.UTF8.GetBytes(sprintf "%s\n%d\n%u" info.Name info.Size info.GlType)
                        realm.SetStaged(cid, bs)
                        int64 bs.Length
                    | Option.None -> 0L
                | 140 ->
                    let bs = realm.GetStaged cid
                    let vs = Array.zeroCreate<int> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, vs, 0, vs.Length * 4)
                    gl.Uniform1iv(argInt arg, vs); 0L
                | 141 ->
                    let bs = realm.GetStaged cid
                    let vs = Array.zeroCreate<uint32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, vs, 0, vs.Length * 4)
                    gl.Uniform1uiv(argInt arg, vs); 0L

                // --- Buffers ---
                | 30 -> int64 (gl.CreateBuffer())
                | 31 -> gl.DeleteBuffer(uint32 (argInt arg)); 0L
                | 32 ->
                    let a = readF64Args arg 2
                    gl.BindBuffer(uint32 a.[0], uint32 a.[1]); 0L
                | 33 ->
                    // bufferData(target, size, usage, hasData) using staged bytes
                    let a = readF64Args arg 4
                    let data = if a.[3] <> 0.0 then Some (realm.GetStaged cid) else Option.None
                    gl.BufferData(uint32 a.[0], uint64 a.[1], data, uint32 a.[2]); 0L
                | 34 ->
                    // bufferSubData(target, offset) using staged bytes
                    let a = readF64Args arg 2
                    gl.BufferSubData(uint32 a.[0], uint64 a.[1], realm.GetStaged cid); 0L
                | 35 ->
                    let a = readF64Args arg 3
                    gl.BindBufferBase(uint32 a.[0], uint32 a.[1], uint32 a.[2]); 0L
                | 36 ->
                    let a = readF64Args arg 5
                    gl.BindBufferRange(uint32 a.[0], uint32 a.[1], uint32 a.[2], uint64 a.[3], uint64 a.[4]); 0L

                // --- VAOs ---
                | 40 -> int64 (gl.CreateVertexArray())
                | 41 -> gl.DeleteVertexArray(uint32 (argInt arg)); 0L
                | 42 -> gl.BindVertexArray(uint32 (argInt arg)); 0L
                | 43 -> gl.EnableVertexAttribArray(uint32 (argInt arg)); 0L
                | 44 -> gl.DisableVertexAttribArray(uint32 (argInt arg)); 0L
                | 45 ->
                    let a = readF64Args arg 6
                    gl.VertexAttribPointer(uint32 a.[0], int a.[1], uint32 a.[2], a.[3] <> 0.0, int a.[4], uint64 a.[5]); 0L
                | 46 ->
                    let a = readF64Args arg 5
                    gl.VertexAttribIPointer(uint32 a.[0], int a.[1], uint32 a.[2], int a.[3], uint64 a.[4]); 0L
                | 47 ->
                    let a = readF64Args arg 2
                    gl.VertexAttribDivisor(uint32 a.[0], uint32 a.[1]); 0L
                | 146 ->
                    let a = readF64Args arg 5
                    gl.VertexAttrib4f(uint32 a.[0], float32 a.[1], float32 a.[2], float32 a.[3], float32 a.[4]); 0L
                | 147 ->
                    let a = readF64Args arg 5
                    gl.VertexAttribI4i(uint32 a.[0], int a.[1], int a.[2], int a.[3], int a.[4]); 0L
                | 148 ->
                    let a = readF64Args arg 5
                    gl.VertexAttribI4ui(uint32 a.[0], uint32 a.[1], uint32 a.[2], uint32 a.[3], uint32 a.[4]); 0L

                // --- Shaders & Programs ---
                | 50 -> int64 (gl.CreateShader(uint32 (argInt arg)))
                | 51 -> gl.DeleteShader(uint32 (argInt arg)); 0L
                | 52 ->
                    // shaderSource(shaderId) using staged UTF-8 string
                    gl.ShaderSource(uint32 (argInt arg), Encoding.UTF8.GetString(realm.GetStaged cid)); 0L
                | 53 -> gl.CompileShader(uint32 (argInt arg)); 0L
                | 54 -> if gl.GetShaderCompileStatus(uint32 (argInt arg)) then 1L else 0L
                | 55 ->
                    let bs = Encoding.UTF8.GetBytes(gl.GetShaderInfoLog(uint32 (argInt arg)))
                    realm.SetStaged(cid, bs)
                    int64 bs.Length
                | 56 -> int64 (gl.CreateProgram())
                | 57 -> gl.DeleteProgram(uint32 (argInt arg)); 0L
                | 58 ->
                    let a = readF64Args arg 2
                    gl.AttachShader(uint32 a.[0], uint32 a.[1]); 0L
                | 59 ->
                    let a = readF64Args arg 2
                    gl.BindAttribLocation(uint32 a.[0], uint32 a.[1], Encoding.UTF8.GetString(realm.GetStaged cid)); 0L
                | 60 -> gl.LinkProgram(uint32 (argInt arg)); 0L
                | 61 -> if gl.GetProgramLinkStatus(uint32 (argInt arg)) then 1L else 0L
                | 62 ->
                    let bs = Encoding.UTF8.GetBytes(gl.GetProgramInfoLog(uint32 (argInt arg)))
                    realm.SetStaged(cid, bs)
                    int64 bs.Length
                | 63 -> gl.UseProgram(uint32 (argInt arg)); 0L
                | 64 -> int64 (gl.GetAttribLocation(uint32 (argInt arg), Encoding.UTF8.GetString(realm.GetStaged cid)))
                | 65 -> int64 (gl.GetUniformLocation(uint32 (argInt arg), Encoding.UTF8.GetString(realm.GetStaged cid)))
                | 66 ->
                    let idx = gl.GetUniformBlockIndex(uint32 (argInt arg), Encoding.UTF8.GetString(realm.GetStaged cid))
                    if idx = 0xFFFFFFFFu then -1L else int64 idx
                | 67 ->
                    let a = readF64Args arg 3
                    gl.UniformBlockBinding(uint32 a.[0], uint32 a.[1], uint32 a.[2]); 0L

                // --- Uniforms ---
                | 70 ->
                    let a = readF64Args arg 2
                    gl.Uniform1f(int a.[0], float32 a.[1]); 0L
                | 71 ->
                    let a = readF64Args arg 3
                    gl.Uniform2f(int a.[0], float32 a.[1], float32 a.[2]); 0L
                | 72 ->
                    let a = readF64Args arg 4
                    gl.Uniform3f(int a.[0], float32 a.[1], float32 a.[2], float32 a.[3]); 0L
                | 73 ->
                    let a = readF64Args arg 5
                    gl.Uniform4f(int a.[0], float32 a.[1], float32 a.[2], float32 a.[3], float32 a.[4]); 0L
                | 74 ->
                    let a = readF64Args arg 2
                    gl.Uniform1i(int a.[0], int a.[1]); 0L
                | 75 ->
                    // uniform1fv / uniform4fv using staged float32 bytes
                    let bs = realm.GetStaged cid
                    let fs = Array.zeroCreate<float32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, fs, 0, fs.Length * 4)
                    gl.Uniform1fv(argInt arg, fs); 0L
                | 76 ->
                    // uniformMatrix4fv(loc, transpose) using staged float32 bytes
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let fs = Array.zeroCreate<float32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, fs, 0, fs.Length * 4)
                    gl.UniformMatrix4fv(int a.[0], a.[1] <> 0.0, fs); 0L
                | 77 ->
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let fs = Array.zeroCreate<float32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, fs, 0, fs.Length * 4)
                    gl.UniformMatrix3fv(int a.[0], a.[1] <> 0.0, fs); 0L
                | 78 ->
                    let a = readF64Args arg 2
                    let bs = realm.GetStaged cid
                    let fs = Array.zeroCreate<float32> (bs.Length / 4)
                    Buffer.BlockCopy(bs, 0, fs, 0, fs.Length * 4)
                    gl.UniformMatrix2fv(int a.[0], a.[1] <> 0.0, fs); 0L

                // --- Textures & Samplers ---
                | 80 -> gl.ActiveTexture(uint32 (argInt arg)); 0L
                | 81 -> int64 (gl.CreateTexture())
                | 82 -> gl.DeleteTexture(uint32 (argInt arg)); 0L
                | 83 ->
                    let a = readF64Args arg 2
                    gl.BindTexture(uint32 a.[0], uint32 a.[1]); 0L
                | 84 ->
                    let a = readF64Args arg 3
                    gl.TexParameteri(uint32 a.[0], uint32 a.[1], uint32 a.[2]); 0L
                | 85 ->
                    // texImage2D(target, level, internalFmt, w, h, format, type, hasData)
                    let a = readF64Args arg 8
                    let px = if a.[7] <> 0.0 then Some (realm.GetStaged cid) else Option.None
                    gl.TexImage2D(uint32 a.[0], int a.[1], uint32 a.[2], int a.[3], int a.[4], uint32 a.[5], uint32 a.[6], px); 0L
                | 86 ->
                    // texSubImage2D(target, level, x, y, w, h, format, type)
                    let a = readF64Args arg 8
                    gl.TexSubImage2D(uint32 a.[0], int a.[1], int a.[2], int a.[3], int a.[4], int a.[5], uint32 a.[6], uint32 a.[7], realm.GetStaged cid); 0L
                | 87 -> gl.GenerateMipmap(uint32 (argInt arg)); 0L
                | 88 -> int64 (gl.CreateSampler())
                | 89 -> gl.DeleteSampler(uint32 (argInt arg)); 0L
                | 90 ->
                    let a = readF64Args arg 2
                    gl.BindSampler(uint32 a.[0], uint32 a.[1]); 0L
                | 91 ->
                    let a = readF64Args arg 3
                    gl.SamplerParameteri(uint32 a.[0], uint32 a.[1], uint32 a.[2]); 0L

                // --- Framebuffers & Renderbuffers ---
                | 110 -> int64 (gl.CreateFramebuffer())
                | 111 -> gl.DeleteFramebuffer(uint32 (argInt arg)); 0L
                | 112 ->
                    let a = readF64Args arg 2
                    gl.BindFramebuffer(uint32 a.[0], uint32 a.[1]); 0L
                | 113 ->
                    let a = readF64Args arg 5
                    gl.FramebufferTexture2D(uint32 a.[0], uint32 a.[1], uint32 a.[2], uint32 a.[3], int a.[4]); 0L
                | 114 -> int64 (gl.CreateRenderbuffer())
                | 115 -> gl.DeleteRenderbuffer(uint32 (argInt arg)); 0L
                | 116 ->
                    let a = readF64Args arg 2
                    gl.BindRenderbuffer(uint32 a.[0], uint32 a.[1]); 0L
                | 117 ->
                    let a = readF64Args arg 4
                    gl.RenderbufferStorage(uint32 a.[0], uint32 a.[1], int a.[2], int a.[3]); 0L
                | 118 ->
                    let a = readF64Args arg 4
                    gl.FramebufferRenderbuffer(uint32 a.[0], uint32 a.[1], uint32 a.[2], uint32 a.[3]); 0L
                | 119 -> int64 (gl.CheckFramebufferStatus(uint32 (argInt arg)))

                // --- Draw / ReadPixels / Present ---
                | 120 ->
                    let a = readF64Args arg 3
                    gl.DrawArrays(uint32 a.[0], int a.[1], int a.[2]); 0L
                | 121 ->
                    let a = readF64Args arg 4
                    gl.DrawArraysInstanced(uint32 a.[0], int a.[1], int a.[2], int a.[3]); 0L
                | 122 ->
                    let a = readF64Args arg 4
                    gl.DrawElements(uint32 a.[0], int a.[1], uint32 a.[2], uint64 a.[3]); 0L
                | 123 ->
                    let a = readF64Args arg 5
                    gl.DrawElementsInstanced(uint32 a.[0], int a.[1], uint32 a.[2], uint64 a.[3], int a.[4]); 0L
                | 124 ->
                    // readPixels(x, y, w, h, format, type) -> stages RGBA bytes
                    let a = readF64Args arg 6
                    let rw, rh = int a.[2], int a.[3]
                    let dst = Array.zeroCreate<byte> (max 0 (rw * rh * 4))
                    gl.ReadPixels(int a.[0], int a.[1], rw, rh, uint32 a.[4], uint32 a.[5], dst)
                    realm.SetStaged(cid, dst)
                    int64 dst.Length
                | 125 ->
                    // present() -> renders top-down RGBA directly into canvas SHM; returns shmOffset or -1
                    let total = gl.Width * gl.Height * 4
                    let dst = Array.zeroCreate<byte> total
                    gl.PresentRgbaTopDown dst
                    int64 (stageCanvasShmFn dst)
                | _ -> -1L
    with ex ->
        if Environment.GetEnvironmentVariable("WEBGL_TRACE") = "1" then
            eprintfn "[webgl] call op=%d failed: %s" (int op) ex.Message
        -1L

let private glStage (ctxId: int64) (rawView: int64) (byteLen: int64) : int64 =
    match active with
    | Option.None -> -1L
    | Some realm ->
        let n = int byteLen
        let bs = readBytes rawView n
        realm.SetStaged(int ctxId, bs)
        int64 bs.Length

let private source = lazy Browser.EmbeddedScripts.webGl2

let resetForNewWorld (stageShm: byte[] -> int) =
    stageCanvasShmFn <- stageShm
    active |> Option.iter (fun r -> (r :> IDisposable).Dispose())
    active <- Option.None

let compileAndPrepare (jit: Js.Asm.Jit.JitCompiler) (stageShm: byte[] -> int) : nativeint =
    stageCanvasShmFn <- stageShm
    active |> Option.iter (fun r -> (r :> IDisposable).Dispose())
    active <- Some (new Realm())
    if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
        registerManagedHostBuiltin jit "browser_webgl_create" [ HostArg.Smi; HostArg.Smi ] HostResult.Smi (DomBinaryDelegate glCreate)
        registerManagedHostBuiltin jit "browser_webgl_call" [ HostArg.Smi; HostArg.Smi; HostArg.Raw ] HostResult.Smi (DomTernaryDelegate glCall)
        registerManagedHostBuiltin jit "browser_webgl_stage" [ HostArg.Smi; HostArg.Raw; HostArg.Smi ] HostResult.Smi (DomTernaryDelegate glStage)
        registeredJit <- Some jit
    compileWithBuiltinAccessNative true jit source.Value

let install (jit: Js.Asm.Jit.JitCompiler) (stageShm: byte[] -> int) =
    let addr = compileAndPrepare jit stageShm
    let entry = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(addr)
    runWithHeapNamed "browser-webgl-install" entry |> ignore
    Js.Compile.BridgeClass.syncAllocPtr()

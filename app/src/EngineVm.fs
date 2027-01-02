/// The rendering engine in the VM (docs/ARCHITECTURE-BOUNDARY.md, plan for item 5), step 1: the
/// engine compiled at build time into the runtime snapshot, and the oracle that compares it with
/// the .NET build of the engine.
///
/// The VM engine lives in its own snapshot, under both language packs (JS and F#), next to the
/// binaries: `js-runtime-blv4.fsharp+javascript.snap`. It holds the JS runtime, the browser's
/// QuoteLang installers and the engine's entry point (engine/vm/VmEntry.fs). The default
/// launch, JS only, keeps its own snapshot. The F# compiler (FCS) only runs in the build step,
/// loaded from its own directory; the app never references it.
module App.EngineVm

open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices

let private documentDispatchLabel = "engine-document-dispatch"

let private requiredThunkLabels () =
    Array.append App.BrowserDomBridge.browserRuntimeThunkLabels
        [| documentDispatchLabel; Js.Program.ProgramStringCompletionThunkLabel |]

let private encodeRequest (writeRequest: Browser.VmWire.Writer -> unit) =
    use stream = new MemoryStream()
    let writer =
        Browser.VmWire.createWriter 4096 Int32.MaxValue (fun buffer count -> stream.Write(buffer, 0, count))
    writeRequest writer
    Browser.VmWire.flushWriter writer
    stream.ToArray()

/// Host-only fast encoder for op 1 (open document): avoids the byte-by-byte UTF-16 loop and
/// intermediate MemoryStream when running on little-endian hosts.
let private encodeOpenDocumentRequest (url: string) (html: string) (width: float) (height: float) (scale: float) : byte[] =
    if not BitConverter.IsLittleEndian then
        encodeRequest (fun w ->
            w.Byte 1
            Browser.VmWire.writeString w url
            Browser.VmWire.writeString w html
            Browser.VmWire.writeFloat w width
            Browser.VmWire.writeFloat w height
            Browser.VmWire.writeFloat w scale)
    else
        let urlBytes = url.Length * 2
        let htmlBytes = html.Length * 2
        let total = 1 + 4 + urlBytes + 4 + htmlBytes + 24
        let buf = GC.AllocateUninitializedArray<byte>(total)
        let span = buf.AsSpan()
        span.[0] <- 1uy
        let mutable pos = 1
        Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), url.Length)
        pos <- pos + 4
        if urlBytes > 0 then
            MemoryMarshal.AsBytes(url.AsSpan()).CopyTo(span.Slice(pos, urlBytes))
            pos <- pos + urlBytes
        Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), html.Length)
        pos <- pos + 4
        if htmlBytes > 0 then
            MemoryMarshal.AsBytes(html.AsSpan()).CopyTo(span.Slice(pos, htmlBytes))
            pos <- pos + htmlBytes
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos, 8), width)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos + 8, 8), height)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos + 16, 8), scale)
        buf

/// Host-only encoder for OpOpenEncoded (14uy) from already-encoded wire bytes:
/// htmlEncoding = 1uy -> UTF-8 (htmlByteLen bytes), htmlEncoding = 0uy -> raw UTF-16LE.
/// Avoids transcoding or allocating a worker-side string/char[] for the HTML payload.
let private encodeOpenDocumentRequestFromBytes
    (url: string) (htmlBytes: byte[]) (htmlOffset: int) (htmlEncoding: byte) (htmlByteLen: int)
    (width: float) (height: float) (scale: float) : byte[] =
    if isNull htmlBytes then invalidArg (nameof htmlBytes) "htmlBytes cannot be null"
    if htmlOffset < 0 || htmlByteLen < 0 || htmlOffset > htmlBytes.Length - htmlByteLen then
        invalidArg (nameof htmlByteLen) "Invalid HTML byte range"
    if htmlEncoding <> 0uy && htmlEncoding <> 1uy then
        invalidArg (nameof htmlEncoding) (sprintf "Unknown HTML encoding %d" htmlEncoding)
    if htmlEncoding = 0uy && (htmlByteLen &&& 1) <> 0 then
        invalidArg (nameof htmlByteLen) "Odd UTF-16LE HTML byte length"
    if not BitConverter.IsLittleEndian then
        encodeRequest (fun w ->
            w.Byte (int Browser.VmWire.OpOpenEncoded)
            Browser.VmWire.writeString w url
            w.Byte (int htmlEncoding)
            Browser.VmWire.writeInt w htmlByteLen
            if htmlByteLen > 0 then Browser.VmWire.writeBytes w htmlBytes htmlOffset htmlByteLen
            Browser.VmWire.writeFloat w width
            Browser.VmWire.writeFloat w height
            Browser.VmWire.writeFloat w scale)
    else
        let urlBytes = url.Length * 2
        let total = 1 + 4 + urlBytes + 1 + 4 + htmlByteLen + 24
        let buf = GC.AllocateUninitializedArray<byte>(total)
        let span = buf.AsSpan()
        let mutable pos = 0
        span.[pos] <- Browser.VmWire.OpOpenEncoded
        pos <- pos + 1
        Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), url.Length)
        pos <- pos + 4
        if urlBytes > 0 then
            MemoryMarshal.AsBytes(url.AsSpan()).CopyTo(span.Slice(pos, urlBytes))
            pos <- pos + urlBytes
        span.[pos] <- htmlEncoding
        pos <- pos + 1
        Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), htmlByteLen)
        pos <- pos + 4
        if htmlByteLen > 0 then
            htmlBytes.AsSpan(htmlOffset, htmlByteLen).CopyTo(span.Slice(pos, htmlByteLen))
            pos <- pos + htmlByteLen
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos, 8), width)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos + 8, 8), height)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(pos + 16, 8), scale)
        buf

/// Host-only encoder for OpOpenEncoded (14uy) from a borrowed UTF-8 ArraySegment<byte>.
let private encodeOpenDocumentRequestUtf8
    (url: string) (htmlUtf8: ArraySegment<byte>) (width: float) (height: float) (scale: float) : byte[] =
    encodeOpenDocumentRequestFromBytes url htmlUtf8.Array htmlUtf8.Offset 1uy htmlUtf8.Count width height scale

/// Host-only fast encoder for op 2 (tick frame): exact 41-byte request without MemoryStream.
let private encodeTickRequest (width: float) (height: float) (scale: float) (scrollX: float) (scrollY: float) : byte[] =
    if not BitConverter.IsLittleEndian then
        encodeRequest (fun w ->
            w.Byte 2
            Browser.VmWire.writeFloat w width
            Browser.VmWire.writeFloat w height
            Browser.VmWire.writeFloat w scale
            Browser.VmWire.writeFloat w scrollX
            Browser.VmWire.writeFloat w scrollY)
    else
        let buf = GC.AllocateUninitializedArray<byte>(41)
        let span = buf.AsSpan()
        span.[0] <- 2uy
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(1, 8), width)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(9, 8), height)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(17, 8), scale)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(25, 8), scrollX)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(33, 8), scrollY)
        buf

/// Host-only fast encoder for OpTickCmdBuf (16uy): exact 41-byte request without MemoryStream.
let encodeTickCmdBufRequest (width: float) (height: float) (scale: float) (scrollX: float) (scrollY: float) : byte[] =
    if not BitConverter.IsLittleEndian then
        encodeRequest (fun w ->
            w.Byte (int Browser.VmWire.OpTickCmdBuf)
            Browser.VmWire.writeFloat w width
            Browser.VmWire.writeFloat w height
            Browser.VmWire.writeFloat w scale
            Browser.VmWire.writeFloat w scrollX
            Browser.VmWire.writeFloat w scrollY)
    else
        let buf = GC.AllocateUninitializedArray<byte>(41)
        let span = buf.AsSpan()
        span.[0] <- Browser.VmWire.OpTickCmdBuf
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(1, 8), width)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(9, 8), height)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(17, 8), scale)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(25, 8), scrollX)
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(33, 8), scrollY)
        buf

/// The caller supplies a fresh renderer world. The build step exercises the same
/// operation after capture, before the staged image is published.
let private runStaticOracle thunk html css width height =
    let request =
        encodeRequest (fun w ->
            w.Byte Browser.VmWire.StaticOracleRequest
            Browser.VmWire.writeInt w width
            Browser.VmWire.writeInt w height
            Browser.VmWire.writeString w html
            Browser.VmWire.writeString w css)
    Browser.SharedMemory.setEngineInput request
    let sw = Diagnostics.Stopwatch.StartNew()
    let chain =
        try Js.Compile.Compile.runWithHeapNamed documentDispatchLabel thunk
        finally Browser.SharedMemory.setEngineInput [||]
    let ms = sw.Elapsed.TotalMilliseconds
    if chain < 0L then Error "the VM engine threw an exception that nothing caught"
    // An empty display list has no chain.
    elif chain = 0L then Ok ("", ms)
    else
        match Browser.SharedMemory.readImmutableBufferChain (int chain) with
        | Some bytes ->
            Browser.SharedMemory.releaseImmutableBufferChain (int chain) |> ignore
            Ok (Text.Encoding.UTF8.GetString bytes, ms)
        | None -> Error (sprintf "the VM engine's display list (chain %d) is missing" chain)

/// The VM engine's sources, relative to the repository: the corpus, the DOM world, the DOM
/// bindings (engine/dom, in the order tools/dom-bindgen lists them), then the entry point.
let private engineSources (repoRoot: string) =
    let domDir = Path.Combine(repoRoot, "engine", "dom")
    let domSources =
        File.ReadAllLines(Path.Combine(domDir, "Generated", "sources.txt"))
        |> Array.filter (fun line -> line.Trim() <> "")
        |> Array.map (fun line -> Path.Combine(domDir, line.Trim()))
    let textSourcePackages =
        [| "package:Rbt.Unicode.Core"
           "package:Rbt.OpenType.Core"
           "package:Rbt.Bidi.Core"
           "package:Rbt.Shaper.Core"
           "package:Rbt.Text.Engine" |]
    let htmlEngineInput =
        match Environment.GetEnvironmentVariable("RbtHtmlEngineDir") with
        | dir when not (String.IsNullOrWhiteSpace dir) ->
            Path.Combine(dir, "Rbt.Html.Engine.fsproj")
        | _ ->
            "package:Rbt.Html.Engine"
    Array.concat [
        textSourcePackages
        [| htmlEngineInput
           Path.Combine(repoRoot, "engine", "Engine.fsproj")
           Path.Combine(repoRoot, "engine", "vm", "VmDom.fs") |]
        domSources
        [| Path.Combine(repoRoot, "engine", "vm", "JsFallbackInterp.fs")
           Path.Combine(repoRoot, "engine", "vm", "VmEntry.fs") |] ]

/// Both packs, before the runtime is initialized: the VM engine's snapshot is keyed on them (the
/// JS pack is otherwise installed by the runtime's initialization, after the snapshot is chosen).
let private installPacks () =
    Js.Runtime.FSharpRuntimeBuiltins.install ()
    Js.IR.Backend.installLazy "javascript" (fun () -> Js.JavaScriptBackend.Pack.pack)

/// Thin registration for JS_SNAPSHOT_REQUIRED=1 document workers: preserves the
/// "fsharp+javascript" snapshot name without loading Js.FSharpRuntime.dll or Compiler.FSharp.dll.
let private installPacksThin () =
    Js.IR.Backend.registerPackName "fsharp"
    Js.IR.Backend.installLazy "javascript" (fun () -> Js.JavaScriptBackend.Pack.pack)

let private withTemporaryEnvVars (vars: (string * string option) list) (f: unit -> 'T) : 'T =
    let saved =
        vars
        |> List.map (fun (name, value) ->
            let prev = Environment.GetEnvironmentVariable name
            Environment.SetEnvironmentVariable(name, defaultArg value null)
            name, prev)
    try
        f ()
    finally
        for name, prev in saved do
            Environment.SetEnvironmentVariable(name, prev)

/// Build step (app/App.fsproj, target EngineSnapshot): the runtime and the browser installers under
/// both packs, then the engine's entry point compiled by the FCS front-end loaded from
/// `compilerDll`, all saved in the VM engine's snapshot.
let buildEngineSnapshot (compilerDll: string) (repoRoot: string) : int =
    let sw = Diagnostics.Stopwatch.StartNew()
    // Geometry has its own snapshot filename/key; keep explicit small-heap settings.
    // Only collection stress and snapshot overrides must be absent during capture.
    for var in [ "JS_GC_STRESS"; "JS_GC_STRESS_FULL"; "JS_GC_POISON"
                 "JS_SNAPSHOT_LOAD"; "JS_SNAPSHOT_SAVE"; "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_ALLOW_STALE"; "JS_SNAPSHOT_REQUIRED" ] do
        Environment.SetEnvironmentVariable(var, null)
    // Pin x86-64 ISA extensions off unless explicitly overridden by the user so saved snapshots stay portable.
    let portabilityEnvVars =
        [ "RBT_X64_BMI1"; "RBT_X64_BMI2"; "RBT_X64_LZCNT" ]
        |> List.choose (fun name ->
            if String.IsNullOrEmpty(Environment.GetEnvironmentVariable name) then
                Some (name, Some "0")
            else
                None)
    withTemporaryEnvVars portabilityEnvVars (fun () ->
        installPacks ()
        let snapPath, (installerThunks, addr, tRuntime, tEngine) =
            Js.Program.buildRuntimeSnapshotAtomically (requiredThunkLabels ()) (fun () ->
                let _, installerThunks = App.BrowserDomBridge.prepareRuntimeSnapshot ()
                App.EngineVmHost.install ()
                Js.Compile.Compile.compileCurriedCallbackExport (Js.Program.ensureJitInitialized()) "fsharp_js_export"
                for count in 0 .. 6 do
                    Js.Compile.Compile.compileFixedArityCallbackExport (Js.Program.ensureJitInitialized()) (sprintf "fsharp_js_export%d" count) count
                // The VM uses the same immutable-chain builder as the browser's runtime,
                // but never creates a managed DOM to service document queries.
                App.BrowserDomBridge.registerSharedBufferPrimitiveBuiltins (Js.Program.ensureJitInitialized())
                let tRuntime = sw.ElapsedMilliseconds
                // Resolve the compiler's own dependencies from its directory; shared assemblies
                // are the app's, already loaded.
                let compilerDir = Path.GetDirectoryName(Path.GetFullPath compilerDll)
                AppDomain.CurrentDomain.add_AssemblyResolve(ResolveEventHandler(fun _ args ->
                    let candidate = Path.Combine(compilerDir, AssemblyName(args.Name).Name + ".dll")
                    if File.Exists candidate then Assembly.LoadFrom candidate else null))
                let compiler = Assembly.LoadFrom(Path.GetFullPath compilerDll)
                let compileEntry = compiler.GetType("Browser.EngineCompiler").GetMethod("compileEntryForSnapshot")
                let documentAddr = compileEntry.Invoke(null, [| box (engineSources repoRoot); box "documentMain" |]) :?> int64
                let tEngine = sw.ElapsedMilliseconds - tRuntime
                let jit = Js.Program.ensureJitInitialized ()
                let strCompletionEntry = Js.Program.prepareProgramStringCompletionThunkForSnapshot jit
                Js.Program.recaptureRuntimeImageForCurrentWorld ()
                let thunks =
                    let existing = Js.Program.tryGetLoadedRuntimeThunkAddresses () |> Option.defaultValue [||]
                    Array.append existing [| documentDispatchLabel, documentAddr; strCompletionEntry |]
                // Keep RuntimeImage clean for the static oracle self-test, and separately
                // pre-bake the full browser QuoteLang runtime world + DOM bindings into BrowserRuntimeImage.
                Js.Program.newWorldFromRuntimeImage ()
                App.BrowserDomBridge.captureBrowserRuntimeGlobalsIntoCurrentWorld jit
                let prebakeThunk = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint documentAddr)
                let prebakeReq = encodeRequest (fun w -> w.Byte 9)
                Browser.SharedMemory.setEngineInput prebakeReq
                let prebakeChain =
                    try Js.Compile.Compile.runWithHeapNamed documentDispatchLabel prebakeThunk
                    finally Browser.SharedMemory.setEngineInput [||]
                if prebakeChain <= 0L || prebakeChain > int64 Int32.MaxValue then
                    failwithf "engine snapshot prebake (op 9) returned invalid chain %d" prebakeChain
                let prebakeResp =
                    try
                        match Browser.SharedMemory.readImmutableBufferChain (int prebakeChain) with
                        | Some bytes -> bytes
                        | None -> failwithf "engine snapshot prebake (op 9) chain %d disappeared" prebakeChain
                    finally
                        Browser.SharedMemory.releaseImmutableBufferChain (int prebakeChain) |> ignore
                if prebakeResp.Length = 0 || prebakeResp.[0] <> 0uy then
                    let detail =
                        if prebakeResp.Length > 1 && prebakeResp.[0] = 2uy then
                            let mutable pos = 1
                            let r : Browser.VmWire.Reader =
                                { Byte = fun () ->
                                    let v = int prebakeResp.[pos]
                                    pos <- pos + 1
                                    v
                                  Remaining = fun () -> prebakeResp.Length - pos
                                  ReadBytes = fun count ->
                                    let s = Array.zeroCreate<byte> count
                                    if count > 0 then
                                        Array.Copy(prebakeResp, pos, s, 0, count)
                                        pos <- pos + count
                                    s
                                  ReadString = fun count ->
                                    let s = Browser.VmWire.readUtf16FromBytes prebakeResp pos count
                                    pos <- pos + count * 2
                                    s }
                            Browser.VmWire.readString r
                        else sprintf "status=%s" (if prebakeResp.Length = 0 then "<empty>" else string prebakeResp.[0])
                    failwithf "engine snapshot prebake (op 9) failed: %s" detail
                Js.Program.captureBrowserRuntimeImage ()
                Js.Program.newWorldFromRuntimeImage ()
                // Save before running the entry: the self-test must not change the image being published.
                Js.Program.saveRuntimeSnapshotWithQuoteLangExtension jit thunks
                let html = "<p>self test</p>"
                let css = "p { color: red; margin: 10vh 10vw }"
                Browser.StaticRender.installOracleHost ()
                let expected = Browser.StaticRender.toText (Browser.StaticRender.renderDocument html css 200.0 100.0)
                if String.IsNullOrWhiteSpace expected || expected.StartsWith("!exception", StringComparison.Ordinal) then
                    failwithf "engine snapshot self-test: invalid .NET oracle output: %s" expected
                let thunk = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint documentAddr)
                let text =
                    match runStaticOracle thunk html css 200 100 with
                    | Ok (displayList, _) -> displayList
                    | Error why -> failwithf "engine snapshot self-test: %s" why
                if String.IsNullOrWhiteSpace text || text.StartsWith("!exception", StringComparison.Ordinal) then
                    failwithf "engine snapshot self-test: invalid VM output: %s" text
                if text <> expected then
                    failwithf "engine snapshot self-test: VM output differs from .NET oracle\nVM: %s\n.NET: %s" text expected
                printfn "[engine-snapshot] self-test matched .NET oracle (%d ops)" (text.Split('\n').Length)
                installerThunks, documentAddr, tRuntime, tEngine)
        printfn "[engine-snapshot] ready %s: %d installer thunks, engine dispatch 0x%X; runtime+installers %d ms, engine (FCS) %d ms"
            snapPath installerThunks addr tRuntime tEngine
        0)
// A VM document owns a full, checkpointed JIT world. Native callbacks see only
// this document's host resource session, never DOM/layout objects or VM pointers.
type Frame =
    { Ops: Browser.DrawOp.DrawOp list
      OpsUnchanged: bool
      ScrollX: float
      ScrollY: float
      ContentWidth: float
      ContentHeight: float
      Title: string
      Background: Browser.DrawOp.Color
      ScrollbarWidth: float
      ScrollbarColor: (Browser.DrawOp.Color * Browser.DrawOp.Color) option
      Ready: bool
      FiniteAnimationRemainingMs: int
      CmdBuf: Browser.VmWire.CmdBufSlice option
      CmdBufOpCount: int }

/// Phase 2/3 zero-DrawOp frame metadata backed by a validated "DSL1" CmdBufSlice.
type FrameMetadata =
    { CmdBuf: Browser.VmWire.CmdBufSlice
      OpsUnchanged: bool
      ScrollX: float
      ScrollY: float
      ContentWidth: float
      ContentHeight: float
      Title: string
      Background: Browser.DrawOp.Color
      ScrollbarWidth: float
      ScrollbarColor: (Browser.DrawOp.Color * Browser.DrawOp.Color) option
      Ready: bool
      FiniteAnimationRemainingMs: int }

/// Decodes scalar FrameMetadata from a "DSL1" flat command buffer slot without allocating DrawOp.
let decodeCmdBufFrameSlice (scrollX: float) (scrollY: float) (bytes: byte[]) (offset: int) (length: int) : Result<FrameMetadata, string> =
    match Browser.VmWire.tryCreateCmdBufSlice bytes offset length with
    | None -> Error "Invalid DSL1 CmdBuf slot header or section bounds"
    | Some slice ->
        let flags = slice.Flags
        let scrollbarColor =
            if (flags &&& Browser.VmWire.CmdBufFlagHasScrollbarColor) <> 0 then
                Some (slice.ScrollbarThumb, slice.ScrollbarTrack)
            else None
        Ok {
            CmdBuf = slice
            OpsUnchanged = (flags &&& Browser.VmWire.CmdBufFlagOpsUnchanged) <> 0
            ScrollX = scrollX
            ScrollY = scrollY
            ContentWidth = slice.ContentWidth
            ContentHeight = slice.ContentHeight
            Title = Browser.VmWire.cmdBufReadTitle slice
            Background = slice.Background
            ScrollbarWidth = slice.ScrollbarWidth
            ScrollbarColor = scrollbarColor
            Ready = (flags &&& Browser.VmWire.CmdBufFlagReady) <> 0
            FiniteAnimationRemainingMs = slice.FiniteAnimRemainingMs
        }

let private readEnvelopeSlice (bytes: byte[]) (offset: int) (length: int) (readSuccess: Browser.VmWire.Reader -> 'T) : Result<'T, bool * string> =
    let endPos = offset + length
    let mutable position = offset
    let reader: Browser.VmWire.Reader =
        { Byte = fun () ->
            if position >= endPos then failwith "Truncated VM document response"
            let value = int bytes.[position]
            position <- position + 1
            value
          Remaining = fun () -> endPos - position
          ReadBytes = fun count ->
            if count < 0 || count > endPos - position then failwith "Truncated VM document response"
            let slice = Array.zeroCreate<byte> count
            if count > 0 then
                Array.Copy(bytes, position, slice, 0, count)
                position <- position + count
            slice
          ReadString = fun count ->
            if count < 0 || count * 2 > endPos - position then failwith "Truncated VM document response"
            let s = Browser.VmWire.readUtf16FromBytes bytes position count
            position <- position + count * 2
            s }
    let result =
        match reader.Byte() with
        | 0 -> Ok (readSuccess reader)
        | 1 -> Error (true, Browser.VmWire.readString reader)
        | 2 -> Error (false, Browser.VmWire.readString reader)
        | tag -> failwithf "Unknown VM document response tag %d" tag
    if position <> endPos then failwith "Trailing VM document response bytes"
    result

let private readEnvelope (bytes: byte[]) (readSuccess: Browser.VmWire.Reader -> 'T) : Result<'T, bool * string> =
    readEnvelopeSlice bytes 0 bytes.Length readSuccess

let internal decodeFrameSliceWithCache (scrollX: float) (scrollY: float) (previousOps: Browser.DrawOp.DrawOp list) (bytes: byte[]) (offset: int) (length: int) (resolveImage: int -> obj) : Frame =
    let mutable r = Browser.VmWire.SliceReader(bytes, offset, length)
    let frame =
        match r.ReadByte() with
        | 0 ->
            let w = r.ReadFloat()
            let h = r.ReadFloat()
            let title = r.ReadString()
            let color = r.ReadColor()
            let scrollbarWidth = r.ReadFloat()
            let scrollbarColor =
                if r.ReadBool() then
                    let track = r.ReadColor()
                    let thumb = r.ReadColor()
                    Some (track, thumb)
                else None
            let ready = r.ReadBool()
            let finiteAnimRemainingMs = r.ReadInt()
            let opsUnchanged = r.ReadBool()
            let ops =
                if opsUnchanged then previousOps
                else Browser.VmWire.readDrawOpsFromSlice &r resolveImage
            { Ops = ops; OpsUnchanged = opsUnchanged; ScrollX = scrollX; ScrollY = scrollY
              ContentWidth = w; ContentHeight = h
              Title = title; Background = color; ScrollbarWidth = scrollbarWidth; ScrollbarColor = scrollbarColor; Ready = ready
              FiniteAnimationRemainingMs = finiteAnimRemainingMs
              CmdBuf = None; CmdBufOpCount = 0 }
        | 1 | 2 ->
            let why = r.ReadString()
            if r.Pos <> r.End then failwith "Trailing VM document response bytes"
            failwithf "VM document tick failed: %s" why
        | tag -> failwithf "Unknown VM document response tag %d" tag
    if r.Pos <> r.End then failwith "Trailing VM document response bytes"
    frame

let decodeFrameWithCache (scrollX: float) (scrollY: float) (previousOps: Browser.DrawOp.DrawOp list) (bytes: byte[]) (resolveImage: int -> obj) : Frame =
    decodeFrameSliceWithCache scrollX scrollY previousOps bytes 0 bytes.Length resolveImage

let decodeFrame (bytes: byte[]) (resolveImage: int -> obj) : Frame =
    decodeFrameWithCache 0.0 0.0 [] bytes resolveImage

let mutable private unavailable: string option = None

/// A browser run (headed or --browse) keeps a spare document worker (EngineProcessSupervisor.Spare):
/// `startSpareWorker` at process entry, or configureVm before it validates the engine image.
let mutable keepSpareWorker = false

/// Keep a spare document worker from now on and start the first one (process entry of a browser
/// run). configureVm discards it if the engine image turns out unusable.
let startSpareWorker () =
    keepSpareWorker <- true
    App.EngineProcessSupervisor.Spare.enable ()

/// `validate`: check the whole image file (the browser, before any path that could initialize
/// the JS runtime and compile a missing engine). A document worker does not: loading the image
/// checks its key and runtime extension (JS_SNAPSHOT_REQUIRED), and the entry its bindings.
let private configure (validate: bool) =
    if keepSpareWorker then App.EngineProcessSupervisor.Spare.enable ()
    let configuredPath =
        match Environment.GetEnvironmentVariable("JS_SNAPSHOT_LOAD") with
        | null | "" ->
            let suffix =
                [ "JS_HEAP_SIZE_MB", "heap"; "JS_GC_NURSERY_KB", "nursery" ]
                |> List.choose (fun (key, label) ->
                    match Environment.GetEnvironmentVariable(key) with
                    | null | "" -> None
                    | value -> Some (sprintf ".%s%s" label (value |> String.filter Char.IsLetterOrDigit)))
                |> String.concat ""
            Path.Combine(AppContext.BaseDirectory, sprintf "js-runtime-blv4.fsharp+javascript%s.snap" suffix)
        | path -> path
    let reason =
        if Environment.GetEnvironmentVariable("JS_SNAPSHOT_AUTO") = "0"
           && String.IsNullOrEmpty(Environment.GetEnvironmentVariable("JS_SNAPSHOT_LOAD")) then
            Some "snapshot loading is disabled (JS_SNAPSHOT_AUTO=0)"
        elif not (File.Exists configuredPath) then
            Some (sprintf "engine image missing: %s (build with -p:EngineSnapshot=true)" configuredPath)
        else
            if not validate && Environment.GetEnvironmentVariable "JS_SNAPSHOT_REQUIRED" = "1" then
                installPacksThin ()
            else
                installPacks ()
            App.EngineAttribution.StartLog.mark "vm" "packs"
            try
                if validate then
                    Js.Runtime.Snapshot.validateForPublication configuredPath
                        (requiredThunkLabels ())
                    match Js.Runtime.Snapshot.tryGetValidatedKeyHex () with
                    | Some hex -> Environment.SetEnvironmentVariable("JS_SNAPSHOT_VERIFIED_KEY", hex)
                    | None -> ()
                None
            with ex ->
                Some (sprintf "engine image unusable: %s (%s)" configuredPath ex.Message)
    unavailable <- reason
    App.EngineAttribution.StartLog.mark "vm" "validated"
    if reason.IsSome then App.EngineProcessSupervisor.Spare.disable ()
    match reason with
    | Some why -> eprintfn "[engine-vm] engine image unavailable: %s" why
    | None -> eprintfn "[engine-vm] ready: %s" configuredPath

/// Validate the build-time engine image before any path that could initialize the JS runtime
/// and compile a missing engine. The VM is the page engine: without a usable image a browser
/// run stops (there is no .NET fallback).
let configureVm () =
    configure true
    match unavailable with
    | Some why ->
        eprintfn "[engine-vm] ERROR: %s" why
        exit 3
    | None -> ()

/// The page console lines of a VM document, as the host shows them. The VM writes an exception
/// no script caught as one line `\u0001uncaught <script URL>\u0001<error>` (ThinDomRuntime /
/// BrowserVmTurnRuntime noteUncaught); every other line is the page's own output.
[<RequireQualifiedAccess>]
type PageConsoleLine =
    | Output of string
    | Uncaught of url: string * message: string
    /// The first line of an uncaught error's stack (`\u0001stack <stack>`); its "    at" lines follow.
    | Stack of string

let private uncaughtMarker = "\u0001uncaught "
let private stackMarker = "\u0001stack "

let classifyConsoleLine (line: string) =
    if line.StartsWith(stackMarker, StringComparison.Ordinal) then
        PageConsoleLine.Stack (line.Substring stackMarker.Length)
    elif line.StartsWith(uncaughtMarker, StringComparison.Ordinal) then
        let rest = line.Substring uncaughtMarker.Length
        match rest.IndexOf '\u0001' with
        | -1 -> PageConsoleLine.Uncaught ("", rest)
        | split -> PageConsoleLine.Uncaught (rest.Substring(0, split), rest.Substring(split + 1))
    else PageConsoleLine.Output line

/// What the host does with a batch of a VM page's console lines: an uncaught error is reported on
/// stderr (as the .NET engine reports a failing script) and shown in the console as `Uncaught
/// <error>`; the console.error line reportError writes for the same error right after it is
/// dropped. BROWSER_PAGE_CONSOLE=1 also puts every console line on stderr. Returns the lines
/// for the page's console.
let presentConsoleLines (pageConsoleTrace: bool) (lines: string list) : string list =
    let shown = ResizeArray<string>()
    let mutable lastUncaught: string option = None
    let mutable inStack = false
    for line in lines do
        let kind = classifyConsoleLine line
        match kind with
        | PageConsoleLine.Output text when inStack && text.StartsWith("    at ", StringComparison.Ordinal) ->
            if pageConsoleTrace then eprintfn "[page-console]   %s" (text.Trim())
        | _ ->
        inStack <- false
        match kind with
        | PageConsoleLine.Stack first ->
            inStack <- true
            if pageConsoleTrace && first.Trim() <> "" then eprintfn "[page-console]   stack: %s" first
        | PageConsoleLine.Uncaught (source, message) ->
            eprintfn "[engine-vm] script error (url=%s): Uncaught %s"
                (if source = "" then "<task>" else source) message
            let text = "Uncaught " + message
            if pageConsoleTrace then eprintfn "[page-console] %s" text
            shown.Add text
            lastUncaught <- Some message
        | PageConsoleLine.Output text when lastUncaught = Some text -> lastUncaught <- None
        | PageConsoleLine.Output text ->
            lastUncaught <- None
            if pageConsoleTrace then eprintfn "[page-console] %s" text
            shown.Add text
    List.ofSeq shown

type Document private (initialUrl: string, initialWidth: float, initialHeight: float, initialScale: float,
                       inputs: App.EngineVmInputs.ReplayInputs option,
                       nativeServices: App.EngineNativeProtocol.Services option) as this =
    static let mutable active: Document option = None
    // No document owns host callbacks after disposal. Reuse one empty bridge rather
    // than copying a dying JS world or retaining its network and timer state.
    static let inactiveBridge = lazy (App.BrowserDomBridge.freshBridgeState())
    static let mutable entryThunk: Js.Compile.Compile.CompiledFuncWithHeap option = None
    static let mutable replayDateAnchor : (string * int64 * int64) option = None
    static let refreshReplayDateAnchor () =
        match Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS") with
        | null | "" -> replayDateAnchor <- None
        | raw ->
            match replayDateAnchor with
            | Some (cachedRaw, _, _) when cachedRaw = raw -> ()
            | _ ->
                match Int64.TryParse(raw) with
                | true, ms when ms >= 0L ->
                    replayDateAnchor <- Some (raw, ms, System.Diagnostics.Stopwatch.GetTimestamp())
                | _ -> replayDateAnchor <- None
    let mutable checkpoint: Js.Program.WorldCheckpoint option = None
    let mutable disposed = false
    let mutable url = initialUrl
    let mutable region = Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
    let mutable viewport = initialWidth, initialHeight, initialScale
    let mutable bridge =
        let fresh =
            match inputs with
            | Some replay -> App.BrowserDomBridge.freshBridgeStateWithReplay replay
            | None -> App.BrowserDomBridge.freshBridgeState()
        { fresh with NativeServices = nativeServices }
    let makeSession (state: App.BrowserDomBridge.BridgeTabState) =
        let query =
            nativeServices |> Option.map (fun services -> fun bytes ->
                let payload, body = services.Query bytes
                ({ Payload = payload; Body = body }: App.EngineVmHost.QueryResponse))
        new App.EngineVmHost.Session(state.MediaSession.Value, ?inputs = inputs, ?query = query, documentUrl = url)
    let mutable session = makeSession bridge
    let mutable lastOps : Browser.DrawOp.DrawOp list = []
    let mutable refresh: (float * string) option = None
    let mutable scriptContinuation = false
    let carriedCommands = System.Collections.Generic.Queue<App.BrowserDomBridge.VmWindowCommand>()
    let carriedConsole = System.Collections.Generic.Queue<string>()
    let carriedNetwork = System.Collections.Generic.Queue<App.BrowserDomBridge.NetworkRecord>()
    /// BROWSER_PAGE_CONSOLE=1: the page's console output also goes to stderr.
    let pageConsoleTrace = Environment.GetEnvironmentVariable "BROWSER_PAGE_CONSOLE" = "1"
    let captureDiagnostics () =
        App.BrowserDomBridge.flushAndCollectConsole() |> ignore
        for line in App.BrowserDomBridge.takeConsoleOutput() do
            Js.Compile.Compile.traceTypeErrorDiag line
            if pageConsoleTrace then
                match classifyConsoleLine line with
                | PageConsoleLine.Output text -> eprintfn "[page-console] %s" text
                | PageConsoleLine.Uncaught (source, message) ->
                    if source = "" then eprintfn "[page-console] Uncaught %s" message
                    else eprintfn "[page-console] Uncaught %s (%s)" message source
                | PageConsoleLine.Stack first -> eprintfn "[page-console]   stack: %s" first
            if carriedConsole.Count = 128 then carriedConsole.Dequeue() |> ignore
            carriedConsole.Enqueue(if line.Length > 8192 then line.Substring(0, 8192) else line)
        for entry in App.BrowserDomBridge.takeNetworkLogUpdates() do
            if carriedNetwork.Count = 128 then carriedNetwork.Dequeue() |> ignore
            carriedNetwork.Enqueue entry

    static member private EnsureEntry() =
        match entryThunk with
        | Some thunk -> thunk
        | None ->
            App.EngineAttribution.StartLog.mark "vm" "entry-start"
            let jit = Js.Program.ensureJitInitialized()
            App.EngineAttribution.StartLog.mark "vm" "jit-initialized"
            refreshReplayDateAnchor ()
            Js.Compile.Compile.registerManagedPrimitiveI64ResultBuiltin0 jit "runtime_host_date_now_ms"
                (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                    match replayDateAnchor with
                    | Some (_, replayBaseMs, baseTicks) ->
                        let elapsedMs =
                            (System.Diagnostics.Stopwatch.GetTimestamp() - baseTicks) * 1000L
                            / System.Diagnostics.Stopwatch.Frequency
                        replayBaseMs + elapsedMs
                    | None -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            let loaded =
                Js.Program.tryGetLoadedRuntimeThunkAddresses()
                |> Option.defaultWith (fun () -> failwith "Validated engine image has no runtime bindings")
            for label in requiredThunkLabels () do
                if not (loaded |> Array.exists (fun (name, address) -> name = label && address <> 0L)) then
                    failwithf "Validated engine image lacks binding %s" label
            App.BrowserDomBridge.registerBrowserPrimitiveBuiltins jit
            App.EngineAttribution.StartLog.mark "vm" "shared-buffer-builtins"
            App.EngineVmHost.install()
            App.EngineAttribution.StartLog.mark "vm" "vm-host"
            Js.Compile.Compile.compileCurriedCallbackExport jit "fsharp_js_export"
            for count in 0 .. 6 do
                Js.Compile.Compile.compileFixedArityCallbackExport jit (sprintf "fsharp_js_export%d" count) count
            App.EngineAttribution.StartLog.mark "vm" "callback-export"
            let addr =
                loaded
                |> Array.tryFind (fun (label, _) -> label = documentDispatchLabel)
                |> Option.map snd
                |> Option.defaultWith (fun () -> failwith "Validated engine image lacks document entry")
            let thunk =
                Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
            entryThunk <- Some thunk
            thunk

    static member InitializeWorker() =
        Js.Compile.Compile.registerDocumentEntryThread System.Threading.Thread.CurrentThread
        Environment.SetEnvironmentVariable("JS_SNAPSHOT_REQUIRED", "1")
        configure false
        match unavailable with
        | Some reason -> failwith reason
        | None -> Document.EnsureEntry() |> ignore

    static member private SuspendActive() =
        match active with
        | Some owner ->
            owner.Checkpoint <- Some (Js.Program.captureWorldCheckpoint())
            owner.Bridge <- App.BrowserDomBridge.saveBridgeState()
            active <- None
        | None -> ()

    member private _.Checkpoint
        with get () = checkpoint
        and set value = checkpoint <- value

    member private _.Bridge
        with get () = bridge
        and set value = bridge <- value
    member private _.Region = region

    static member private Activate(owner: Document) =
        if owner.Disposed then invalidOp "VM document is disposed"
        if not (active |> Option.exists (fun current -> Object.ReferenceEquals(current, owner))) then
            Document.SuspendActive()
            match owner.Checkpoint with
            | Some saved ->
                Js.Program.restoreWorldCheckpoint saved
                owner.Checkpoint <- None
            | None -> Js.Program.newWorldFromBrowserRuntimeImage()
            App.BrowserDomBridge.restoreBridgeState owner.Bridge
            App.BrowserDomBridge.setCurrentRegion owner.Region
            active <- Some owner

    member private _.Disposed = disposed
    member _.Refresh = refresh
    member internal _.HasScriptContinuation = scriptContinuation

    static member private CallRawChain(owner: Document, request: byte[]) : int =
        let thunk = Document.EnsureEntry()
        Document.Activate owner
        App.EngineAttribution.Child.mark (App.EngineAttribution.Child.VmEntry + int request.[0])
        App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
            App.EngineVmHost.withSession owner.Session (fun () ->
                let prevCanBlock = Js.Runtime.SharedBuffer.getAgentCanBlock ()
                Js.Runtime.SharedBuffer.setAgentCanBlock false
                Browser.SharedMemory.setEngineInputOwned request
                let chain =
                    try Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint documentDispatchLabel thunk
                    finally
                        Browser.SharedMemory.setEngineInput [||]
                        Js.Runtime.SharedBuffer.setAgentCanBlock prevCanBlock
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmReturned
                if chain <= 0L || chain > int64 Int32.MaxValue then
                    failwithf "VM document entry returned invalid chain %d" chain
                int chain))

    static member private Call(owner: Document, writeRequest: Browser.VmWire.Writer -> unit) =
        let request = encodeRequest writeRequest
        let chain = Document.CallRawChain(owner, request)
        try
            match Browser.SharedMemory.readImmutableBufferChainSegment chain with
            | Some seg ->
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                if seg.Offset = 0 && seg.Count = seg.Array.Length then seg.Array
                else
                    let copy = Array.zeroCreate<byte> seg.Count
                    Buffer.BlockCopy(seg.Array, seg.Offset, copy, 0, seg.Count)
                    copy
            | None -> failwithf "VM document response chain %d disappeared" chain
        finally
            Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore

    member private _.Session = session

    static member private ReadEnvelope(_owner: Document, bytes: byte[], readSuccess: Browser.VmWire.Reader -> 'T) =
        readEnvelope bytes readSuccess

    member private _.InitializeWithRequest(request: byte[], navigationType: int) : Result<unit, string> =
        Document.Activate this
        let response =
            try
                App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
                    let chain = Document.CallRawChain(this, request)
                    let seg =
                        try
                            match Browser.SharedMemory.readImmutableBufferChainSegment chain with
                            | Some s ->
                                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                                s
                            | None -> failwithf "VM document response chain %d disappeared" chain
                        finally
                            Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore
                    readEnvelopeSlice seg.Array seg.Offset seg.Count (fun r ->
                        if Browser.VmWire.readBool r then
                            Some (Browser.VmWire.readFloat r, Browser.VmWire.readString r)
                        else None))
            with _ ->
                this.Dispose()
                reraise()
        match response with
        | Ok refreshDirective ->
            try
                App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
                    App.EngineVmHost.withSession session (fun () ->
                        App.BrowserDomBridge.installVmBrowserRuntime region url)
                    let installed = Document.Call(this, fun w -> w.Byte 5; w.Byte navigationType)
                    match Document.ReadEnvelope(this, installed, Browser.VmWire.readBool) with
                    | Ok more -> scriptContinuation <- more
                    | Error (_, why) -> failwithf "VM document installation failed: %s" why)
            with _ ->
                this.Dispose()
                reraise()
            refresh <- refreshDirective
            Ok ()
        | Error (true, why) ->
            this.Dispose()
            Error why
        | Error (false, why) ->
            this.Dispose()
            failwithf "VM document open failed: %s" why

    member private _.Initialize(html: string, navigationType: int) : Result<unit, string> =
        let width, height, scale = viewport
        let request = encodeOpenDocumentRequest url html width height scale
        this.InitializeWithRequest(request, navigationType)

    static member TryCreate(url: string, html: string, width: float, height: float, scale: float,
                            ?inputs: App.EngineVmInputs.ReplayInputs,
                            ?nativeServices: App.EngineNativeProtocol.Services, ?navigationType: int) : Result<Document, string> =
        match unavailable with
        | Some reason -> Error reason
        | None ->
            Document.EnsureEntry() |> ignore
            refreshReplayDateAnchor ()
            let owner = Document(url, width, height, scale, inputs, nativeServices)
            match owner.Initialize(html, defaultArg navigationType 0) with
            | Ok () -> Ok owner
            | Error why -> Error why

    static member TryCreateFromEncoded(url: string, htmlBytes: byte[], htmlOffset: int, htmlEncoding: byte, htmlByteLen: int,
                                       width: float, height: float, scale: float,
                                       ?inputs: App.EngineVmInputs.ReplayInputs,
                                       ?nativeServices: App.EngineNativeProtocol.Services, ?navigationType: int) : Result<Document, string> =
        match unavailable with
        | Some reason -> Error reason
        | None ->
            Document.EnsureEntry() |> ignore
            refreshReplayDateAnchor ()
            let owner = Document(url, width, height, scale, inputs, nativeServices)
            let request = encodeOpenDocumentRequestFromBytes url htmlBytes htmlOffset htmlEncoding htmlByteLen width height scale
            match owner.InitializeWithRequest(request, defaultArg navigationType 0) with
            | Ok () -> Ok owner
            | Error why -> Error why

    static member TryCreateFromUtf8(url: string, htmlUtf8: ArraySegment<byte>,
                                    width: float, height: float, scale: float,
                                    ?inputs: App.EngineVmInputs.ReplayInputs,
                                    ?nativeServices: App.EngineNativeProtocol.Services, ?navigationType: int) : Result<Document, string> =
        match unavailable with
        | Some reason -> Error reason
        | None ->
            Document.EnsureEntry() |> ignore
            refreshReplayDateAnchor ()
            let owner = Document(url, width, height, scale, inputs, nativeServices)
            let request = encodeOpenDocumentRequestUtf8 url htmlUtf8 width height scale
            match owner.InitializeWithRequest(request, defaultArg navigationType 0) with
            | Ok () -> Ok owner
            | Error why -> Error why

    member private _.Request<'T>(tag: int, decode: Browser.VmWire.Reader -> 'T) : 'T =
        let response = Document.Call(this, fun w -> w.Byte tag)
        match Document.ReadEnvelope(this, response, decode) with
        | Ok result -> result
        | Error (_, why) -> failwithf "VM document request %d failed: %s" tag why


    member _.Pump() =
        Document.Activate this
        scriptContinuation <-
            App.BrowserDomBridge.withExecutionClockCap 16L (fun () ->
                this.Request(6, Browser.VmWire.readBool))

    member _.WithExecutionClockCap(capMs: int64, f: unit -> 'T) : 'T =
        Document.Activate this
        App.BrowserDomBridge.withExecutionClockCap capMs f

    /// Runs `f` in this document's world (its JS globals and DOM), as a javascript: URL runs:
    /// the test suites read globals and run probe scripts here.
    member _.InWorld(f: unit -> 'T) : 'T =
        Document.Activate this
        App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
            App.EngineVmHost.withSession session f)

    member _.HasWindowCommands =
        not disposed
        && (carriedCommands.Count > 0
            || (Document.Activate this; App.BrowserDomBridge.hasVmWindowCommands()))

    member _.TakeWindowCommands() =
        let current =
            if disposed then []
            else
                Document.Activate this
                App.BrowserDomBridge.takeVmWindowCommands()
        let prior = carriedCommands |> Seq.toList
        carriedCommands.Clear()
        prior @ current

    /// Diagnostics from the owning world, including a world just replaced or closed.
    member _.TakeDiagnostics() =
        if not disposed then
            Document.Activate this
            captureDiagnostics ()
        let console = carriedConsole |> Seq.toList
        let network = carriedNetwork |> Seq.toList
        carriedConsole.Clear()
        carriedNetwork.Clear()
        console, network
    /// The VM's next scheduled wake, measured against this document's clock.
    member _.NextWakeDelayMs =
        Document.Activate this
        App.BrowserDomBridge.nextTimerDueInMs()

    /// Runs a tick and passes the response chain's raw segments to `consume` before releasing
    /// the chain, avoiding flattening multi-segment chains into a temporary contiguous array.
    member _.TickWithSegments(width: float, height: float, scale: float, scrollX: float, scrollY: float, consume: ArraySegment<byte>[] -> int -> 'T) : 'T =
        viewport <- width, height, scale
        Document.Activate this
        let request = encodeTickRequest width height scale scrollX scrollY
        let chain = Document.CallRawChain(this, request)
        try
            match Browser.SharedMemory.withImmutableBufferChainSegments chain consume with
            | Some result ->
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                result
            | None -> failwithf "VM document response chain %d disappeared" chain
        finally
            Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore

    /// Runs an OpTickCmdBuf (16uy) tick and passes the response chain's raw segments to `consume`
    /// before releasing the chain, avoiding flattening multi-segment chains into a temporary array.
    member _.TickCmdBufWithSegments(width: float, height: float, scale: float, scrollX: float, scrollY: float, consume: ArraySegment<byte>[] -> int -> 'T) : 'T =
        viewport <- width, height, scale
        Document.Activate this
        let request = encodeTickCmdBufRequest width height scale scrollX scrollY
        let chain = Document.CallRawChain(this, request)
        try
            match Browser.SharedMemory.withImmutableBufferChainSegments chain consume with
            | Some result ->
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                result
            | None -> failwithf "VM document response chain %d disappeared" chain
        finally
            Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore

    member _.TickBytes(width: float, height: float, scale: float, scrollX: float, scrollY: float) : byte[] =
        viewport <- width, height, scale
        Document.Activate this
        let request = encodeTickRequest width height scale scrollX scrollY
        let chain = Document.CallRawChain(this, request)
        try
            match Browser.SharedMemory.readImmutableBufferChainSegment chain with
            | Some seg ->
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                if seg.Offset = 0 && seg.Count = seg.Array.Length then seg.Array
                else
                    let copy = Array.zeroCreate<byte> seg.Count
                    Buffer.BlockCopy(seg.Array, seg.Offset, copy, 0, seg.Count)
                    copy
            | None -> failwithf "VM document response chain %d disappeared" chain
        finally
            Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore

    member _.Tick(width: float, height: float, scale: float, scrollX: float, scrollY: float) : Frame =
        viewport <- width, height, scale
        Document.Activate this
        let request = encodeTickRequest width height scale scrollX scrollY
        let chain = Document.CallRawChain(this, request)
        let seg =
            try
                match Browser.SharedMemory.readImmutableBufferChainSegment chain with
                | Some s ->
                    App.EngineAttribution.Child.mark App.EngineAttribution.Child.VmChainRead
                    s
                | None -> failwithf "VM document response chain %d disappeared" chain
            finally
                Browser.SharedMemory.releaseImmutableBufferChain chain |> ignore
        let frame =
            decodeFrameSliceWithCache scrollX scrollY lastOps seg.Array seg.Offset seg.Count session.ResolveImage
        lastOps <- frame.Ops
        frame

    /// Runs `source` in the page and returns its completion value when that is a string ("" otherwise),
    /// without the javascript: URL's navigation (`--browse --dump-dom`).
    member _.EvaluateString(source: string) : string =
        Document.Activate this
        try
            App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
                App.EngineVmHost.withSession session (fun () -> Js.Program.runPageScriptStringCompletion source)
                |> Option.defaultValue "")
        with ex -> sprintf "evaluation failed: %s" ex.Message

    member _.NavigateJavascript(scriptUrl: string) =
        Document.Activate this
        let source = Uri.UnescapeDataString(scriptUrl.Substring("javascript:".Length))
        let completion =
            try
                App.BrowserDomBridge.withExecutionClockCap 0L (fun () ->
                    App.EngineVmHost.withSession session (fun () ->
                        Js.Program.runPageScriptStringCompletion source))
            with ex ->
                eprintfn "[engine-vm] javascript URL failed: %O" ex
                None
        match completion with
        | Some html ->
            let response = Document.Call(this, fun w -> w.Byte 8)
            url <-
                match Document.ReadEnvelope(this, response, Browser.VmWire.readString) with
                | Ok currentUrl -> currentUrl
                | Error (_, why) -> failwithf "VM document URL query failed: %s" why
            for command in App.BrowserDomBridge.takeVmWindowCommands() do carriedCommands.Enqueue command
            this.Dispose()
            nativeServices |> Option.iter (fun services -> services.ResetWorld())
            region <- Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
            let fresh =
                match inputs with
                | Some replay -> App.BrowserDomBridge.freshBridgeStateWithReplay replay
                | None -> App.BrowserDomBridge.freshBridgeState()
            bridge <- { fresh with NativeServices = nativeServices }
            session <- makeSession bridge
            lastOps <- []
            refresh <- None
            disposed <- false
            match this.Initialize(html, 0) with
            | Ok () -> ()
            | Error why -> failwithf "VM javascript URL replacement failed: %s" why
        | None -> this.Request(7, ignore)

    member _.Input(input: Browser.VmWire.InputEvent) : Browser.VmWire.InputResult =
        let response =
            Document.Call(this, fun w ->
                w.Byte 4
                Browser.VmWire.writeInputEvent w input)
        match Document.ReadEnvelope(this, response, Browser.VmWire.readInputResult) with
        | Ok result ->
            match result.Navigate with
            | Some url when url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ->
                this.NavigateJavascript url
                { result with Navigate = None; Handled = true; LayoutDirty = true }
            | _ -> result
        | Error (_, why) -> failwithf "VM document input failed: %s" why

    /// Warm-resets this document world via OpReset (15uy): clears per-document DOM/web-font/
    /// paint/host state while keeping the active VM world and `DocumentRuntime.systemFaceCache` warm.
    member _.Reset() : unit =
        if disposed then invalidOp "VM document is disposed"
        Document.Activate this
        let response = Document.Call(this, fun w -> w.Byte (int Browser.VmWire.OpReset))
        match Document.ReadEnvelope(this, response, ignore) with
        | Ok () -> ()
        | Error (_, why) -> failwithf "VM document reset failed: %s" why
        for command in App.BrowserDomBridge.takeVmWindowCommands() do carriedCommands.Enqueue command
        if nativeServices.IsSome then captureDiagnostics ()
        let oldSession = session
        let oldBridge = bridge
        (oldSession :> IDisposable).Dispose()
        nativeServices |> Option.iter (fun services -> services.ResetWorld())
        region <- Browser.SharedMemory.create Browser.SharedMemory.DEFAULT_RING_SIZE
        let fresh =
            match inputs with
            | Some replay -> App.BrowserDomBridge.freshBridgeStateWithReplay replay
            | None -> App.BrowserDomBridge.freshBridgeState()
        bridge <- { fresh with NativeServices = nativeServices }
        session <- makeSession bridge
        App.BrowserDomBridge.clearCurrentRegion()
        App.BrowserDomBridge.restoreBridgeState bridge
        App.BrowserDomBridge.setCurrentRegion region
        App.BrowserDomBridge.disposeBridgeState oldBridge
        active <- Some this
        lastOps <- []
        refresh <- None
        scriptContinuation <- false
        carriedCommands.Clear()
        carriedConsole.Clear()
        carriedNetwork.Clear()

    /// Warm-resets via OpReset (15uy) and opens a new HTML string document in the same VM world.
    member this.ResetAndOpen(newUrl: string, html: string, width: float, height: float, scale: float, ?navigationType: int) : Result<unit, string> =
        url <- newUrl
        viewport <- width, height, scale
        this.Reset()
        let request = encodeOpenDocumentRequest url html width height scale
        this.InitializeWithRequest(request, defaultArg navigationType 0)

    /// Warm-resets via OpReset (15uy) and opens an encoded HTML document (OpOpenEncoded = 14uy)
    /// in the same VM world, preserving `DocumentRuntime.systemFaceCache`.
    member this.ResetAndOpenEncoded(newUrl: string, htmlBytes: byte[], htmlOffset: int, htmlEncoding: byte, htmlByteLen: int,
                                    width: float, height: float, scale: float, ?navigationType: int) : Result<unit, string> =
        url <- newUrl
        viewport <- width, height, scale
        this.Reset()
        let request = encodeOpenDocumentRequestFromBytes url htmlBytes htmlOffset htmlEncoding htmlByteLen width height scale
        this.InitializeWithRequest(request, defaultArg navigationType 0)

    member _.Dispose() =
        if not disposed then
            try
                try
                    let response = Document.Call(this, fun w -> w.Byte 3)
                    match Document.ReadEnvelope(this, response, fun _ -> ()) with
                    | Ok () -> ()
                    | Error (_, why) -> failwithf "VM document dispose failed: %s" why
                    for command in App.BrowserDomBridge.takeVmWindowCommands() do carriedCommands.Enqueue command
                    if nativeServices.IsSome then captureDiagnostics ()
                finally
                    try (session :> IDisposable).Dispose()
                    finally
                        if active |> Option.exists (fun owner -> Object.ReferenceEquals(owner, this)) then
                            bridge <- App.BrowserDomBridge.saveBridgeState()
                            active <- None
                            App.BrowserDomBridge.clearCurrentRegion()
                            App.BrowserDomBridge.restoreBridgeState inactiveBridge.Value
            finally
                lastOps <- []
                checkpoint <- None
                App.BrowserDomBridge.disposeBridgeState bridge
                disposed <- true

let tryOpenDocument (url: string, html: string) : Result<Document, string> =
    Document.TryCreate(url, html, 800.0, 600.0, 1.0)

let tryOpenDocumentWithViewport (url: string, html: string, width: float, height: float, scale: float) =
    Document.TryCreate(url, html, width, height, scale)


// ---------------------------------------------------------------------------
// The oracle: documents through both engines, display lists compared.
//
// A case is a directory: page.html, optional page.css (the text of its linked stylesheets, in
// order), optional viewport ("width height"), optional source.url. The recorder writes cases from
// live pages (`--engine-record`); the sim suite writes its documents as cases (`--sim-test` with
// ENGINE_DIFF_DUMP=<dir>).
// ---------------------------------------------------------------------------

type private Case = { Name: string; Html: string; Css: string; Width: int; Height: int }

let private loadCase (dir: string) (defaultWidth: int) (defaultHeight: int) : Case =
    let file name = Path.Combine(dir, name)
    let width, height =
        if File.Exists(file "viewport") then
            match File.ReadAllText(file "viewport").Split([| ' '; '\n' |], StringSplitOptions.RemoveEmptyEntries) with
            | [| w; h |] -> int w, int h
            | _ -> defaultWidth, defaultHeight
        else defaultWidth, defaultHeight
    { Name = Path.GetFileName(Path.GetFullPath(dir).TrimEnd('/'))
      Html = File.ReadAllText(file "page.html")
      Css = if File.Exists(file "page.css") then File.ReadAllText(file "page.css") else ""
      Width = width
      Height = height }

let private userAgent = "Mozilla/5.0 (X11; Linux x86_64) browser-engine-oracle"

let private fetchText (client: Rbt.Http.FetchClient) (url: string) : string =
    match (client.SendAsync(Rbt.Http.Request.get (Uri url), Threading.CancellationToken.None)).GetAwaiter().GetResult() with
    | Error err -> raise (Rbt.Http.FetchException err)
    | Ok resp ->
        use resp = resp
        if not resp.IsSuccess then
            raise (Rbt.Http.HttpStatusException(resp.Status, resp.Reason.ToAsciiString(), resp.EffectiveUrl.AbsoluteUri))
        let ct = resp.Headers.TryGetFirst(Rbt.Http.HeaderNames.ContentType())
        match (Rbt.Http.Body.readTextAsync url Int64.MaxValue ct resp.Body Threading.CancellationToken.None).GetAwaiter().GetResult() with
        | Ok text -> text
        | Error err -> raise (Rbt.Http.FetchException err)

let private renderDotNet (case: Case) : string * float =
    Browser.StaticRender.installOracleHost ()
    let sw = Diagnostics.Stopwatch.StartNew()
    let text =
        try Browser.StaticRender.toText (Browser.StaticRender.renderDocument case.Html case.Css (float case.Width) (float case.Height))
        with ex -> "!exception " + ex.Message
    text, sw.Elapsed.TotalMilliseconds

let mutable private vmReady = false

/// The VM engine's static render, from the snapshot. Never compiles the engine: without the
/// snapshot's entry it fails and says why. The document goes in through the engine's input chain
/// and the display list comes back as a host buffer (UTF-8), whose chain the entry returns.
let private renderVm (case: Case) : Result<string * float, string> =
    if not vmReady then
        installPacks ()
        // The host primitives the entry calls (and the browser installers, from the snapshot).
        App.BrowserDomBridge.prepareRuntimeSnapshot () |> ignore
        vmReady <- true
    match Js.Program.tryGetLoadedRuntimeThunkAddresses () |> Option.bind (Array.tryFind (fun (l, _) -> l = documentDispatchLabel)) with
    | None ->
        Error (sprintf "the VM engine's snapshot (%s) has no %s entry: build the app with -p:EngineSnapshot=true"
                   (Js.Program.runtimeSnapshotPath ()) documentDispatchLabel)
    | Some (_, addr) ->
        Js.Program.newWorldFromRuntimeImage ()
        let thunk = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
        runStaticOracle thunk case.Html case.Css case.Width case.Height

type private Outcome =
    { Name: string
      NetOps: int
      VmOps: int
      Differing: int
      NetMs: float
      VmMs: float
      Samples: (int * string * string) list
      NetText: string
      VmText: string }

let private compareCase (case: Case) : Result<Outcome, string> =
    let netText, netMs = renderDotNet case
    match renderVm case with
    | Error why -> Error why
    | Ok (vmText, vmMs) ->
        let a = netText.Split('\n')
        let b = vmText.Split('\n')
        let n = min a.Length b.Length
        let differing = [ for i in 0 .. n - 1 do if a.[i] <> b.[i] then yield i ]
        Ok { Name = case.Name
             NetOps = a.Length
             VmOps = b.Length
             Differing = differing.Length + abs (a.Length - b.Length)
             NetMs = netMs
             VmMs = vmMs
             Samples = differing |> List.truncate 20 |> List.map (fun i -> i, a.[i], b.[i])
             NetText = netText
             VmText = vmText }

let private printOutcome (o: Outcome) (detail: bool) =
    printfn "[engine-diff] %s: .NET %d ops in %.1f ms, VM %d ops in %.1f ms, %d differing"
        o.Name o.NetOps o.NetMs o.VmOps o.VmMs o.Differing
    if detail then
        for (i, a, b) in o.Samples do
            printfn "  op %d" i
            printfn "    .NET %s" a
            printfn "    VM   %s" b
        if o.NetOps <> o.VmOps then
            printfn "  lengths differ: .NET %d ops, VM %d ops" o.NetOps o.VmOps

let private writeOutcome (dir: string) (o: Outcome) =
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, o.Name + ".dotnet.displaylist"), o.NetText)
    File.WriteAllText(Path.Combine(dir, o.Name + ".vm.displaylist"), o.VmText)

let private splitOptions (args: string list) =
    let rec go (positional: string list) (options: Map<string, string>) (rest: string list) =
        match rest with
        | ("--out" | "--allowlist") as k :: v :: tail -> go positional (Map.add k v options) tail
        | ("--update-allowlist" | "--summary") as k :: tail -> go positional (Map.add k "" options) tail
        | x :: tail -> go (positional @ [ x ]) options tail
        | [] -> positional, options
    go [] Map.empty args

/// `App --engine-diff <case dir|file|url> [width height] [--out dir]`: one document through the
/// .NET engine and the VM engine (from the snapshot) under the same host
/// (StaticRender.installOracleHost), the canonical display lists compared. Exit 0 when equal.
let engineDiff (args: string list) : int =
    let positional, options = splitOptions args
    match positional with
    | [] ->
        eprintfn "usage: App --engine-diff <case dir|file|url> [width height] [--out dir]"
        2
    | source :: rest ->
        let width, height =
            match rest with
            | w :: h :: _ -> int w, int h
            | _ -> 1024, 768
        let case =
            if Directory.Exists source then loadCase source width height
            elif source.StartsWith("http://") || source.StartsWith("https://") then
                use client = Platform.BrowserHttp.createSimpleClient Rbt.Http.SystemEnvironment false [ "User-Agent", userAgent ]
                { Name = source; Html = fetchText client source; Css = ""; Width = width; Height = height }
            else { Name = source; Html = File.ReadAllText source; Css = ""; Width = width; Height = height }
        match compareCase case with
        | Error why ->
            eprintfn "[engine-diff] VM engine: %s" why
            if options.ContainsKey "--summary" then printfn "[engine-diff-summary] error %s" why
            2
        | Ok o ->
            options |> Map.tryFind "--out" |> Option.iter (fun dir ->
                writeOutcome dir (if Directory.Exists source then o else { o with Name = "case" }))
            printOutcome o true
            if options.ContainsKey "--summary" then
                printfn "[engine-diff-summary] ok %d %d %d %.1f %.1f" o.Differing o.NetOps o.VmOps o.NetMs o.VmMs
            if o.Differing = 0 then 0 else 1

/// The allowlist: one line per case, `name differing-ops`; a case not listed may differ in none.
let private readAllowlist (path: string) : Map<string, int> =
    if File.Exists path then
        File.ReadAllLines path
        |> Array.choose (fun line ->
            let line = line.Trim()
            if line = "" || line.StartsWith "#" then None
            else
                match line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) with
                | [| name; count |] -> Some (name, int count)
                | _ -> failwithf "allowlist %s: bad line '%s'" path line)
        |> Map.ofArray
    else Map.empty

/// `App --engine-diff-batch <dir> [--allowlist file] [--update-allowlist] [--out dir]`: every case
/// directory under <dir> (a directory with page.html), each compared as --engine-diff does. A case
/// may differ in as many ops as its allowlist line says and no more; one that differs in fewer
/// fails until its line is lowered (`--update-allowlist` lowers lines; it never raises one, and
/// never adds one). Exit 0 when every case is within its allowance and none can be lowered.
let engineDiffBatch (args: string list) : int =
    let positional, options = splitOptions args
    match positional with
    | [ root ] when Directory.Exists root ->
        let allowlistPath = options |> Map.tryFind "--allowlist"
        let allow = allowlistPath |> Option.map readAllowlist |> Option.defaultValue Map.empty
        let cases =
            Directory.GetDirectories root
            |> Array.filter (fun d -> File.Exists(Path.Combine(d, "page.html")))
            |> Array.sort
        let mutable failures = 0
        let lowered = Collections.Generic.Dictionary<string, int>()
        // Each case in its own process: a case that ends the process (a stack overflow in the VM
        // engine cannot be caught) fails that case only.
        let self = Path.Combine(AppContext.BaseDirectory, "App.dll")
        for dir in cases do
            let name = Path.GetFileName dir
            let psi = Diagnostics.ProcessStartInfo("dotnet")
            for a in [ self; "--engine-diff"; dir; "--summary" ] @ (match options.TryFind "--out" with Some o -> [ "--out"; o ] | None -> []) do
                psi.ArgumentList.Add a
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            use proc = Diagnostics.Process.Start psi
            let stderrTask = proc.StandardError.ReadToEndAsync()
            let stdout = proc.StandardOutput.ReadToEnd()
            proc.WaitForExit()
            let stderr = stderrTask.Result
            let summary =
                stdout.Split('\n') |> Array.tryFind (fun l -> l.StartsWith "[engine-diff-summary]")
            let detail () =
                stdout.Split('\n') |> Array.filter (fun l -> l.StartsWith "  ") |> Array.truncate 24 |> Array.iter (printfn "%s")
            let allowed = allow |> Map.tryFind name |> Option.defaultValue 0
            match summary |> Option.map (fun l -> l.Split(' ', StringSplitOptions.RemoveEmptyEntries)) with
            | Some [| _; "ok"; differing; netOps; vmOps; netMs; vmMs |] ->
                let differing = int differing
                printfn "[engine-diff] %s: .NET %s ops in %s ms, VM %s ops in %s ms, %d differing" name netOps netMs vmOps vmMs differing
                if differing > allowed then
                    failures <- failures + 1
                    detail ()
                    printfn "  FAIL: %d differing, allowed %d" differing allowed
                elif differing < allowed then
                    printfn "  the allowlist can be lowered: %s %d (was %d)" name differing allowed
                    lowered.[name] <- differing
                    if not (options.ContainsKey "--update-allowlist") then failures <- failures + 1
            | Some parts ->
                failures <- failures + 1
                printfn "[engine-diff] %s: FAIL: %s" name (String.concat " " parts.[1..])
            | None ->
                failures <- failures + 1
                let lastErr = stderr.Split('\n') |> Array.filter (fun l -> l.Trim() <> "") |> Array.truncate 3 |> String.concat " | "
                printfn "[engine-diff] %s: FAIL: the case's process ended with exit code %d (%s)" name proc.ExitCode lastErr
        match allowlistPath with
        | Some path when options.ContainsKey "--update-allowlist" && lowered.Count > 0 ->
            // Lines are rewritten in place, so the reasons (comments) above them stay; a line
            // lowered to 0 goes.
            let lines =
                File.ReadAllLines path
                |> Array.choose (fun line ->
                    let trimmed = line.Trim()
                    if trimmed = "" || trimmed.StartsWith "#" then Some line
                    else
                        match trimmed.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) with
                        | [| name; _ |] ->
                            match lowered.TryGetValue name with
                            | true, 0 -> None
                            | true, n -> Some (sprintf "%s %d" name n)
                            | _ -> Some line
                        | _ -> Some line)
            File.WriteAllLines(path, lines)
            printfn "[engine-diff] allowlist %s lowered for %d case(s)" path lowered.Count
        | _ -> ()
        printfn "[engine-diff] %d case(s), %d failing" cases.Length failures
        if failures = 0 then 0 else 1
    | _ ->
        eprintfn "usage: App --engine-diff-batch <dir> [--allowlist file] [--update-allowlist] [--out dir]"
        2

/// `App --engine-record <url> <case dir> [width height]`: records a page as a case: its HTML and
/// the text of its linked stylesheets (fetched now, in document order), so the oracle runs on it
/// offline and the same every time. Prints the files' SHA-256.
let engineRecord (args: string list) : int =
    match args with
    | url :: dir :: rest ->
        let width, height =
            match rest with
            | w :: h :: _ -> int w, int h
            | _ -> 1024, 768
        use client = Platform.BrowserHttp.createSimpleClient Rbt.Http.SystemEnvironment false [ "User-Agent", userAgent ]
        let html = fetchText client url
        let baseUri = Uri url
        let sheets =
            Browser.IframeLoader.extractLinkedStylesheets (Browser.HtmlParser.parse html)
            |> List.choose (fun href ->
                let resolved = Uri(baseUri, href).ToString()
                try Some (fetchText client resolved)
                with ex ->
                    eprintfn "[engine-record] stylesheet %s: %s (left out)" resolved ex.Message
                    None)
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(Path.Combine(dir, "page.html"), html)
        File.WriteAllText(Path.Combine(dir, "page.css"), String.concat "\n" sheets)
        File.WriteAllText(Path.Combine(dir, "viewport"), sprintf "%d %d" width height)
        File.WriteAllText(Path.Combine(dir, "source.url"), url)
        for name in [ "page.html"; "page.css" ] do
            let bytes = File.ReadAllBytes(Path.Combine(dir, name))
            printfn "%s  %s/%s" (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant()) (Path.GetFileName(dir.TrimEnd('/'))) name
        printfn "[engine-record] %s: %d chars of HTML, %d stylesheet(s), %d chars of CSS" url html.Length sheets.Length (sheets |> List.sumBy (fun s -> s.Length))
        0
    | _ ->
        eprintfn "usage: App --engine-record <url> <case dir> [width height]"
        2

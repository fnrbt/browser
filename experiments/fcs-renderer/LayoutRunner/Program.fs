module LayoutRunner.Program

open System
open System.IO
open System.Runtime.InteropServices
open Rbt.Renderer
open Js.Asm
open Js.Asm.Backend
open Js.Asm.BackendInterface
open Js.Asm.Jit
open Js.IR
open Js.IR.Types
open Js.IR.SemanticDomains
module HL = Js.IR.HighLang

type LayoutArtifact = {
    DisplayBase: int64
    DisplayBytes: int64
    Code: byte[]
}

module Artifact =
    let magic = [| byte 'F'; byte 'S'; byte 'H'; byte 'R'; byte 'N'; byte 'D'; byte '3'; 0uy |]

    let read path =
        use fs = File.OpenRead(path)
        use br = new BinaryReader(fs)
        let actualMagic = br.ReadBytes(magic.Length)
        if actualMagic <> magic then
            failwithf "Bad artifact magic in %s" path
        let displayBase = br.ReadInt64()
        let displayBytes = br.ReadInt64()
        let codeLength = br.ReadInt64()
        if codeLength < 0L || codeLength > int64 Int32.MaxValue then
            failwithf "Invalid code length: %d" codeLength
        let code = br.ReadBytes(int codeLength)
        if code.Length <> int codeLength then
            failwithf "Truncated artifact: expected %d code bytes, got %d" codeLength code.Length
        { DisplayBase = displayBase; DisplayBytes = displayBytes; Code = code }

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type RenderEntry = delegate of nativeint -> int64

type Rect = {
    X: int64
    Y: int64
    W: int64
    H: int64
    R: int64
    G: int64
    B: int64
}

module DualRep =
    let private fsCaseTagSlot = 9001L
    let private fsLocalNameSlot = 9002L
    let private fsLayoutWidthSlot = 9003L
    let private fsLayoutHeightSlot = 9004L

    let private smi (value: int64) =
        (value <<< 3) ||| Js.Value.Tagged.Tag.Smi

    let private id name =
        Ident.src name

    let private v name =
        HL.Var(id name)

    let private intLit value =
        HL.Lit(HL.LInt value)

    let private stringLit value =
        HL.Lit(HL.LString value)

    let private call name args =
        match HL.builtinSemanticDomain name with
        | domain when domain = UnknownSemantics ->
            failwithf "LayoutRunner helper '%s' has no semantic-domain classification" name
        | domain ->
            HL.SemanticBuiltin(HL.semanticBuiltinRef domain name, args)

    let private bind name value body =
        HL.Let([id name], value, body)

    let private ignoreCall index name args body =
        bind (sprintf "__ignored%d" index) (call name args) body

    let private compileHl (jit: JitCompiler) (expr: HL.Expr) =
        let backend = X64Backend() :> IBackend
        let addr = Js.Compile.Compile.compileIRToMachineCode backend jit expr
        Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)

    let private buildAttachMetadataIR () =
        let node = v "node"
        let tagValue = v "tagValue"
        let localNameValue = v "localNameValue"
        let widthValue = v "widthValue"
        let heightValue = v "heightValue"
        let okTag = v "okTag"
        let okLocalName = v "okLocalName"
        let okWidth = v "okWidth"
        let okHeight = v "okHeight"
        let okPublic = v "okPublic"

        bind "globalThis" (call "load_global_this" []) (
        bind "node" (call "obj_get_by_val" [v "globalThis"; stringLit "__dualNode"]) (
        ignoreCall 0 "hidden_slot_set" [node; intLit fsCaseTagSlot; intLit (smi 2L)] (
        ignoreCall 1 "hidden_slot_set" [node; intLit fsLocalNameSlot; stringLit "div"] (
        ignoreCall 2 "hidden_slot_set" [node; intLit fsLayoutWidthSlot; intLit (smi 640L)] (
        ignoreCall 3 "hidden_slot_set" [node; intLit fsLayoutHeightSlot; intLit (smi 360L)] (
        ignoreCall 4 "obj_set_by_val" [node; stringLit "layoutWidth"; intLit (smi 640L)] (
        ignoreCall 5 "obj_set_by_val" [node; stringLit "layoutHeight"; intLit (smi 360L)] (
        bind "tagValue" (call "hidden_slot_get" [node; intLit fsCaseTagSlot]) (
        bind "localNameValue" (call "hidden_slot_get" [node; intLit fsLocalNameSlot]) (
        bind "widthValue" (call "hidden_slot_get" [node; intLit fsLayoutWidthSlot]) (
        bind "heightValue" (call "hidden_slot_get" [node; intLit fsLayoutHeightSlot]) (
        bind "publicWidthValue" (call "obj_get_by_val" [node; stringLit "layoutWidth"]) (
        bind "okTag" (HL.Op(ICmp(W64, Eq), [tagValue; intLit (smi 2L)])) (
        bind "okLocalName" (HL.Op(ICmp(W64, Ne), [localNameValue; intLit Js.Value.Tagged.Tag.Undefined])) (
        bind "okWidth" (HL.Op(ICmp(W64, Eq), [widthValue; intLit (smi 640L)])) (
        bind "okHeight" (HL.Op(ICmp(W64, Eq), [heightValue; intLit (smi 360L)])) (
        bind "okPublic" (HL.Op(ICmp(W64, Eq), [v "publicWidthValue"; intLit (smi 640L)])) (
            HL.Op(IAdd W64, [
                okTag
                HL.Op(IAdd W64, [
                    okLocalName
                    HL.Op(IAdd W64, [
                        okWidth
                        HL.Op(IAdd W64, [okHeight; okPublic])
                    ])
                ])
            ])
        ))))))))))))))))))

    let private setupSource =
        """
var node = { localName: "div", publicMark: 11 };
globalThis.__dualNode = node;
globalThis.__dualSame = node;
1;
"""

    let private verifyIdentitySource =
        """
globalThis.__dualNode === globalThis.__dualSame ? 1 : 0;
"""

    let private verifyPublicMarkSource =
        """
globalThis.__dualNode.publicMark;
"""

    let private verifyWidthSource =
        """
globalThis.__dualNode.layoutWidth;
"""

    let private verifyHeightSource =
        """
globalThis.__dualNode.layoutHeight;
"""

    let private compileAndRunJs jit label source =
        let compiled = Js.Compile.Compile.compileWithBuiltinAccess false jit source
        Js.Compile.Compile.runWithHeapNamed label compiled

    let run () =
        let jit = Js.Program.ensureJitInitialized()

        let setupResult = compileAndRunJs jit "dual-rep-js-setup" setupSource

        let hlFunc = compileHl jit (buildAttachMetadataIR ())
        let hlResult = Js.Compile.Compile.runWithHeapNamed "dual-rep-hl-attach" hlFunc

        let identityResult = compileAndRunJs jit "dual-rep-js-verify-identity" verifyIdentitySource
        let publicMarkResult = compileAndRunJs jit "dual-rep-js-verify-public-mark" verifyPublicMarkSource
        let widthResult = compileAndRunJs jit "dual-rep-js-verify-width" verifyWidthSource
        let heightResult = compileAndRunJs jit "dual-rep-js-verify-height" verifyHeightSource

        let expectedJsOne = smi 1L
        let expectedPublicMark = smi 11L
        let expectedWidth = smi 640L
        let expectedHeight = smi 360L
        printfn "dual-rep setupResult=0x%X expectedJsOne=0x%X" setupResult expectedJsOne
        printfn "dual-rep hlChecks=%d expected=5" hlResult
        printfn "dual-rep jsIdentity=0x%X expected=0x%X" identityResult expectedJsOne
        printfn "dual-rep jsPublicMark=0x%X expected=0x%X" publicMarkResult expectedPublicMark
        printfn "dual-rep jsWidth=0x%X expected=0x%X" widthResult expectedWidth
        printfn "dual-rep jsHeight=0x%X expected=0x%X" heightResult expectedHeight

        if setupResult = expectedJsOne
           && hlResult = 5L
           && identityResult = expectedJsOne
           && publicMarkResult = expectedPublicMark
           && widthResult = expectedWidth
           && heightResult = expectedHeight then
            printfn "dual-rep=ok node=single-js-heap-object hiddenSlots=[%d,%d,%d,%d] publicProps=[layoutWidth,layoutHeight]"
                fsCaseTagSlot fsLocalNameSlot fsLayoutWidthSlot fsLayoutHeightSlot
            0
        else
            eprintfn "dual-rep=failed"
            1

let private writeZeroes (ptr: nativeint) (byteCount: int) =
    let zeroes = Array.zeroCreate<byte> byteCount
    Marshal.Copy(zeroes, 0, ptr, byteCount)

let private allocFixed (addr: int64) (byteCount: int64) =
    if byteCount <= 0L || byteCount > int64 Int32.MaxValue then
        failwithf "Unsupported display buffer size: %d" byteCount

    let requested = nativeint addr
    let size = unativeint byteCount
    if Memory.isWindows then
        let ptr =
            Memory.Windows.VirtualAlloc(
                requested,
                size,
                Memory.Windows.MEM_COMMIT ||| Memory.Windows.MEM_RESERVE,
                Memory.Windows.PAGE_READWRITE)
        if ptr = nativeint 0 then
            failwithf "VirtualAlloc display buffer at 0x%X failed: %d" addr (Marshal.GetLastWin32Error())
        ptr
    else
        let fixedFlag =
            if Memory.isLinux then Memory.Unix.MAP_FIXED_NOREPLACE
            else Memory.Unix.MAP_FIXED
        let ptr =
            Memory.Unix.mmap(
                requested,
                size,
                Memory.Unix.PROT_READ ||| Memory.Unix.PROT_WRITE,
                Memory.Unix.MAP_PRIVATE ||| Memory.Unix.MAP_ANON_FLAG ||| fixedFlag,
                -1,
                0L)
        if ptr = nativeint -1 || ptr <> requested then
            failwithf "mmap display buffer at 0x%X failed: %d" addr (Marshal.GetLastWin32Error())
        ptr

let private allocFakeContext () =
    let contextSize = RuntimeContextLayout.ContextSize
    let heapBytes = 4096
    let ctx = Marshal.AllocHGlobal(contextSize + heapBytes)
    writeZeroes ctx (contextSize + heapBytes)
    let heapBase = ctx + nativeint contextSize
    Marshal.WriteInt64(ctx + nativeint 0, int64 heapBase)
    Marshal.WriteInt64(ctx + nativeint 8, int64 (heapBase + nativeint heapBytes))
    Marshal.WriteInt64(ctx + nativeint 48, int64 heapBase)
    ctx

let private readRects (displayPtr: nativeint) opCount =
    let readQword index slot =
        Marshal.ReadInt64(displayPtr + nativeint (index * 64 + slot * 8))

    [0 .. opCount - 1]
    |> List.choose (fun i ->
        match readQword i 0 with
        | 1L ->
            Some {
                X = readQword i 1
                Y = readQword i 2
                W = readQword i 3
                H = readQword i 4
                R = readQword i 5
                G = readQword i 6
                B = readQword i 7
            }
        | _ -> None)

let private writeSvg path (rects: Rect list) =
    let width =
        rects
        |> List.map (fun r -> r.X + r.W)
        |> List.fold max 1L
    let height =
        rects
        |> List.map (fun r -> r.Y + r.H)
        |> List.fold max 1L

    use sw = new StreamWriter(path, false)
    sw.WriteLine(sprintf "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"%d\" height=\"%d\" viewBox=\"0 0 %d %d\">" width height width height)
    for rect in rects do
        sw.WriteLine(
            sprintf
                "  <rect x=\"%d\" y=\"%d\" width=\"%d\" height=\"%d\" fill=\"rgb(%d,%d,%d)\" />"
                rect.X rect.Y rect.W rect.H rect.R rect.G rect.B)
    sw.WriteLine("</svg>")

let private rectOutputSize (rects: Rect list) =
    let toDimension value =
        if value <= 0L then 1
        elif value > int64 Int32.MaxValue then
            failwithf "Display output dimension is too large: %d" value
        else int value

    let width =
        rects
        |> List.map (fun r -> r.X + r.W)
        |> List.fold max 1L
        |> toDimension
    let height =
        rects
        |> List.map (fun r -> r.Y + r.H)
        |> List.fold max 1L
        |> toDimension
    width, height

let private colorByte value =
    byte (min 255L (max 0L value))

let private displayRectsToRendererCommands (rects: Rect list) =
    Cmd.Clear Color.white
    :: (rects
        |> List.map (fun r ->
            Cmd.FillRect(
                rect (float r.X) (float r.Y) (float r.W) (float r.H),
                Color.rgb (colorByte r.R) (colorByte r.G) (colorByte r.B))))

let private renderRectsWithRenderer (rects: Rect list) =
    let width, height = rectOutputSize rects
    let backend = Raster.create()
    backend.Init width height
    backend.Submit (displayRectsToRendererCommands rects)
    backend.Finish()

let private writePpm path (fb: Framebuffer) =
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))) |> ignore
    use fs = File.Create(path)
    let header = System.Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" fb.W fb.H)
    fs.Write(header, 0, header.Length)
    let pixels = fb.Px.Span
    let row = Array.zeroCreate<byte> (fb.W * 3)
    for y in 0 .. fb.H - 1 do
        for x in 0 .. fb.W - 1 do
            let pixel = pixels.[y * fb.W + x]
            let offset = x * 3
            row.[offset] <- Pixel.r pixel
            row.[offset + 1] <- Pixel.g pixel
            row.[offset + 2] <- Pixel.b pixel
        fs.Write(row, 0, row.Length)

let private usage () =
    eprintfn "usage: LayoutRunner <input.mc> [output.svg]"
    eprintfn "       LayoutRunner --dual-rep"
    2

[<EntryPoint>]
let main argv =
    try
        match argv with
        | [| "--dual-rep" |] ->
            DualRep.run ()
        | [| artifactPath |]
        | [| artifactPath; _ |] ->
            let svgPath = if argv.Length = 2 then argv.[1] else Path.ChangeExtension(artifactPath, ".svg")
            let artifact = Artifact.read artifactPath
            let displayPtr = allocFixed artifact.DisplayBase artifact.DisplayBytes
            writeZeroes displayPtr (int artifact.DisplayBytes)

            use jit = new JitCompiler(max (1024 * 1024) (artifact.Code.Length * 2))
            let entryPtr = jit.WriteCode artifact.Code
            let render = Marshal.GetDelegateForFunctionPointer<RenderEntry>(entryPtr)
            let ctx = allocFakeContext ()
            let opCount = render.Invoke(ctx)
            let rects = readRects displayPtr (int opCount)
            writeSvg svgPath rects
            let rendererPath = Path.ChangeExtension(svgPath, ".renderer.ppm")
            let rendererFramebuffer = renderRectsWithRenderer rects
            writePpm rendererPath rendererFramebuffer
            printfn "loaded %s" artifactPath
            printfn "entry=0x%X display=0x%X ops=%d rects=%d svg=%s rendererPpm=%s size=%dx%d"
                entryPtr
                artifact.DisplayBase
                opCount
                rects.Length
                svgPath
                rendererPath
                rendererFramebuffer.W
                rendererFramebuffer.H
            0
        | _ -> usage ()
    with ex ->
        eprintfn "LayoutRunner failed: %s" ex.Message
        1

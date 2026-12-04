module FSharpLayoutCompiler.Program

open System
open System.Collections
open System.IO
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Xml.Linq
open Rbt.Renderer
open Js.Asm.Backend
open Js.Asm.BackendInterface
open Js.IR
open Js.IR.Types
open Js.IR.SemanticDomains
open FSharpLayoutCompiler.LayoutShapes
open FSharpLayoutCompiler.LayoutEmit
open FSharpLayoutCompiler.LayoutIntrinsics

module HL = Js.IR.HighLang
module Ops = Js.FSharpBackend.Ops

module Artifact =
    let magic = [| byte 'F'; byte 'S'; byte 'H'; byte 'R'; byte 'N'; byte 'D'; byte '3'; 0uy |]

    let write (path: string) (displayBase: int64) (displayBytes: int64) (code: byte[]) =
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))) |> ignore
        use fs = File.Create(path)
        use bw = new BinaryWriter(fs)
        bw.Write(magic)
        bw.Write(displayBase)
        bw.Write(displayBytes)
        bw.Write(int64 code.Length)
        bw.Write(code)

type Rect = {
    X: int64
    Y: int64
    W: int64
    H: int64
    R: int64
    G: int64
    B: int64
}

let private writeZeroes (ptr: nativeint) (byteCount: int) =
    let zeroes = Array.zeroCreate<byte> byteCount
    Marshal.Copy(zeroes, 0, ptr, byteCount)

let private allocFixed (addr: int64) (byteCount: int64) =
    if byteCount <= 0L || byteCount > int64 Int32.MaxValue then
        failwithf "Unsupported display buffer size: %d" byteCount

    let requested = nativeint addr
    let size = unativeint byteCount
    if Js.Asm.Memory.isWindows then
        let ptr =
            Js.Asm.Memory.Windows.VirtualAlloc(
                requested,
                size,
                Js.Asm.Memory.Windows.MEM_COMMIT ||| Js.Asm.Memory.Windows.MEM_RESERVE,
                Js.Asm.Memory.Windows.PAGE_READWRITE)
        if ptr = nativeint 0 then
            failwithf "VirtualAlloc display buffer at 0x%X failed: %d" addr (Marshal.GetLastWin32Error())
        ptr
    else
        let fixedFlag =
            if Js.Asm.Memory.isLinux then Js.Asm.Memory.Unix.MAP_FIXED_NOREPLACE
            else Js.Asm.Memory.Unix.MAP_FIXED
        let ptr =
            Js.Asm.Memory.Unix.mmap(
                requested,
                size,
                Js.Asm.Memory.Unix.PROT_READ ||| Js.Asm.Memory.Unix.PROT_WRITE,
                Js.Asm.Memory.Unix.MAP_PRIVATE ||| Js.Asm.Memory.Unix.MAP_ANON_FLAG ||| fixedFlag,
                -1,
                0L)
        if ptr = nativeint -1 || ptr <> requested then
            failwithf "mmap display buffer at 0x%X failed: %d" addr (Marshal.GetLastWin32Error())
        ptr

let private readRects (displayPtr: nativeint) displayBytes opCount =
    let opCount = max 0 (min opCount (int (displayBytes / 64L)))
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
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))) |> ignore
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

let private rendererPixelEquals (fb: Framebuffer) x y r g b =
    if x >= 0 && y >= 0 && x < fb.W && y < fb.H then
        let pixel = fb.Px.Span.[y * fb.W + x]
        Pixel.r pixel = byte r && Pixel.g pixel = byte g && Pixel.b pixel = byte b
    else
        false

let private verifyDocumentWorldRendererPixels (fb: Framebuffer) =
    fb.W >= 320 && fb.H >= 204 &&
    rendererPixelEquals fb 2 2 241 245 249 &&
    rendererPixelEquals fb 25 25 63 131 248 &&
    rendererPixelEquals fb 25 69 16 185 129 &&
    rendererPixelEquals fb 33 113 234 179 8

let private verifyTraceDocumentWorldRendererPixels (fb: Framebuffer) =
    fb.W >= 320 && fb.H >= 204 &&
    rendererPixelEquals fb 2 2 241 245 249 &&
    rendererPixelEquals fb 33 25 234 179 8 &&
    rendererPixelEquals fb 25 57 16 185 129 &&
    rendererPixelEquals fb 25 101 16 185 129 &&
    rendererPixelEquals fb 33 145 234 179 8

let private verifyCssTraceDocumentWorldRendererPixels (fb: Framebuffer) =
    fb.W >= 320 && fb.H >= 204 &&
    rendererPixelEquals fb 2 2 241 245 249 &&
    rendererPixelEquals fb 33 25 234 179 8 &&
    rendererPixelEquals fb 25 57 16 185 129 &&
    rendererPixelEquals fb 25 101 16 185 129 &&
    rendererPixelEquals fb 25 145 20 120 220 &&
    rendererPixelEquals fb 182 181 20 120 220

type TraceHtmlParts = {
    BodyText: string
    Script: string
}

let private createTraceHostChain id (text: string) =
    let bytes = System.Text.Encoding.UTF8.GetBytes(text)
    let firstLength = max 1 (bytes.Length / 2)
    let first = Array.zeroCreate<byte> firstLength
    Array.Copy(bytes, 0, first, 0, firstLength)
    let secondLength = bytes.Length - firstLength
    let segments =
        if secondLength = 0 then
            [| first |]
        else
            let second = Array.zeroCreate<byte> secondLength
            Array.Copy(bytes, firstLength, second, 0, secondLength)
            [| first; second |]
    { Id = id; Segments = segments; Length = bytes.Length }

let private readTraceHostChainUtf8 (chain: TraceHostChain) =
    use ms = new MemoryStream(chain.Length)
    for segment in chain.Segments do
        ms.Write(segment, 0, segment.Length)
    System.Text.Encoding.UTF8.GetString(ms.ToArray())

let private jsQuote (value: string) =
    let sb = System.Text.StringBuilder(value.Length + 2)
    let append (text: string) = sb.Append(text) |> ignore
    sb.Append('"') |> ignore
    for ch in value do
        match ch with
        | '\\' -> append "\\\\"
        | '"' -> append "\\\""
        | '\n' -> append "\\n"
        | '\r' -> append "\\r"
        | '\t' -> append "\\t"
        | c when int c < 32 -> append (sprintf "\\u%04x" (int c))
        | c -> sb.Append(c) |> ignore
    sb.Append('"') |> ignore
    sb.ToString()

let private stripHtmlTags (html: string) =
    let sb = System.Text.StringBuilder(html.Length)
    let mutable inTag = false
    for ch in html do
        match ch with
        | '<' -> inTag <- true
        | '>' -> inTag <- false
        | _ when not inTag -> sb.Append(ch) |> ignore
        | _ -> ()
    sb.ToString().Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    |> String.concat " "

let private betweenTags (openTag: string) (closeTag: string) (html: string) =
    let start = html.IndexOf(openTag, StringComparison.OrdinalIgnoreCase)
    if start < 0 then
        failwithf "Trace HTML is missing %s" openTag
    let contentStart = start + openTag.Length
    let finish = html.IndexOf(closeTag, contentStart, StringComparison.OrdinalIgnoreCase)
    if finish < 0 then
        failwithf "Trace HTML is missing %s" closeTag
    html.Substring(contentStart, finish - contentStart)

let private extractTraceHtmlParts (html: string) =
    let body = betweenTags "<body>" "</body>" html
    let scriptOpen = "<script>"
    let scriptClose = "</script>"
    let scriptStart = body.IndexOf(scriptOpen, StringComparison.OrdinalIgnoreCase)
    if scriptStart < 0 then
        failwith "Trace HTML is missing <script>"
    let scriptContentStart = scriptStart + scriptOpen.Length
    let scriptEnd = body.IndexOf(scriptClose, scriptContentStart, StringComparison.OrdinalIgnoreCase)
    if scriptEnd < 0 then
        failwith "Trace HTML is missing </script>"
    let script = body.Substring(scriptContentStart, scriptEnd - scriptContentStart).Trim()
    let beforeScript = body.Substring(0, scriptStart)
    let afterScript = body.Substring(scriptEnd + scriptClose.Length)
    {
        BodyText = stripHtmlTags (beforeScript + afterScript)
        Script = script
    }

let private traceHtmlFixture =
    String.concat
        ""
        [ "<!doctype html><html><body>"
          "Trace HTML text"
          "<script>"
          sprintf
              "var scriptBox = document.createElement(\"article\");scriptBox.textContent = \"script text\";globalThis.%s = scriptBox;document.body.appendChild(scriptBox);"
              DomSchema.Globals.traceScriptElement
          sprintf
              "var scriptText = document.createTextNode(\"js text\");globalThis.%s = scriptText;document.body.appendChild(scriptText);"
              DomSchema.Globals.traceScriptTextNode
          sprintf "globalThis.%s = 1;" DomSchema.Globals.traceScriptRan
          "</script></body></html>" ]

let private traceCssScriptFixture =
    String.concat
        ""
        [ sprintf "var scriptBox = document.createElement(\"article\");scriptBox.classList.add(\"card\");scriptBox.textContent = \"script text\";globalThis.%s = scriptBox;document.body.appendChild(scriptBox);scriptBox.style.width = \"160px\";scriptBox.style.height = \"40px\";scriptBox.style.backgroundColor = \"rgb(20, 120, 220)\";"
              DomSchema.Globals.traceScriptElement
          sprintf "globalThis.%s = 1;" DomSchema.Globals.traceScriptRan ]

let private documentWorldNeedScriptStatus = 7001L

let private traceCssStyleFixture =
    ".card { width: 144px; height: 36px; background: rgb(203, 70, 93); }"

let private traceCssHtmlFixture =
    String.concat
        ""
        [ "<!doctype html><html><head><style>"
          traceCssStyleFixture
          "</style></head><body>"
          "Trace CSS text"
          "<script>"
          traceCssScriptFixture
          "</script></body></html>" ]

let private sharedObjectAllocDefault () =
    sharedAbiBuiltin "obj_alloc_default" [intLit 0L]

let private isBuiltinNamed expected expr =
    builtinName expr = Some expected

let private requireFSharpSemanticBoundary context expr =
    HL.requireSemantics HL.strictFSharpSemanticValidationOptions context expr

let private requireFSharpHighLangModule context (module': HL.Module) =
    { module' with Main = requireFSharpSemanticBoundary context module'.Main }

let private requireFSharpFrontendBoundary condition message =
    if not condition then
        failwithf "F# frontend boundary check failed: %s" message

let private checkFSharpFrontendBoundary () =
    let throws f =
        try
            f() |> ignore
            false
        with _ ->
            true
    let arr = HL.Var(sourceIdent "__fsharp_frontend_boundary_arr")
    let value = HL.Var(sourceIdent "__fsharp_frontend_boundary_value")
    let sourceHelper = call "fsharp_array_len_smi" [arr]
    let sharedHelper = sharedAbiBuiltin "hidden_slot_get" [arr; intLit 0L]
    let runtimeHelper = runtimeBuiltin "heap_abs_from_ref" [value]
    let jsInteropHelper = javaScriptInteropBuiltin "regex_compile" [stringLit "x"; stringLit ""]
    let sharedObjectHelper = sharedObjectAllocDefault ()

    requireFSharpFrontendBoundary
        (HL.exprNodeSemanticDomain sourceHelper = FSharpSemantics)
        "local F# helper constructor must stamp F# semantics"
    requireFSharpFrontendBoundary
        (HL.exprNodeSemanticDomain sharedHelper = SharedAbiSemantics)
        "local shared ABI helper constructor must stamp shared ABI semantics"
    requireFSharpFrontendBoundary
        (HL.exprNodeSemanticDomain sharedObjectHelper = SharedAbiSemantics)
        "shared object allocation helper constructor must stamp shared ABI semantics"
    requireFSharpFrontendBoundary
        (HL.exprNodeSemanticDomain runtimeHelper = RuntimeSemantics)
        "local runtime helper constructor must stamp runtime semantics"
    requireFSharpFrontendBoundary
        (HL.exprNodeSemanticDomain jsInteropHelper = JavaScriptSemantics)
        "local JS interop helper constructor must stamp JavaScript semantics"

    requireFSharpFrontendBoundary
        (match sourceHelper, sharedHelper, runtimeHelper, jsInteropHelper with
         | HL.SemanticBuiltin({ Domain = FSharpSemantics; Name = "fsharp_array_len_smi" }, _),
           HL.SemanticBuiltin({ Domain = SharedAbiSemantics; Name = "hidden_slot_get" }, _),
           HL.SemanticBuiltin({ Domain = RuntimeSemantics; Name = "heap_abs_from_ref" }, _),
           HL.SemanticBuiltin({ Domain = JavaScriptSemantics; Name = "regex_compile" }, _) -> true
         | _ -> false)
        "frontend helper constructors must emit explicit SemanticBuiltin nodes"

    let fsharpCall =
        HL.PlainClosureCall(HL.Var(sourceIdent "__fsharp_frontend_boundary_fn"), [value])

    requireFSharpFrontendBoundary
        (HL.validateSemantics HL.strictFSharpSemanticValidationOptions fsharpCall |> List.isEmpty)
        "F# call sites must pass strict validation when emitted as PlainClosureCall"

    requireFSharpFrontendBoundary
        (HL.validateSemantics HL.strictFSharpSemanticValidationOptions sourceHelper |> List.isEmpty)
        "F# helpers must pass strict F# semantic validation"
    requireFSharpFrontendBoundary
        (HL.validateSemantics HL.strictFSharpSemanticValidationOptions sharedHelper |> List.isEmpty)
        "shared ABI helpers must pass strict F# semantic validation"
    requireFSharpFrontendBoundary
        (HL.validateSemantics HL.strictFSharpSemanticValidationOptions runtimeHelper |> List.isEmpty)
        "runtime helpers must pass strict F# semantic validation"

    let jsInteropWarnings =
        HL.validateSemantics HL.strictFSharpSemanticValidationOptions jsInteropHelper
    requireFSharpFrontendBoundary
        (jsInteropWarnings
         |> List.exists (fun warning ->
             warning.Kind = HL.DisallowedSemanticDomain
             && warning.Domain = Some JavaScriptSemantics))
        "JS interop helpers must stay visible as crossing the strict F# semantic boundary"

    requireFSharpFrontendBoundary
        (throws (fun () -> call "regex_compile" [stringLit "x"; stringLit ""]))
        "F# helper constructor must reject JS helper names"
    requireFSharpFrontendBoundary
        (throws (fun () -> javaScriptInteropBuiltin "fsharp_array_len_smi" [arr]))
        "JS interop constructor must reject F# helper names"
    requireFSharpFrontendBoundary
        (throws (fun () -> call "unknown_frontend_helper" []))
        "F# helper constructor must reject unknown helper names"
    requireFSharpFrontendBoundary
        (throws (fun () -> javaScriptInteropBuiltin "unknown_frontend_helper" []))
        "JS interop constructor must reject unknown helper names"

    printfn "fsharp-frontend-boundary=ok"
    0

let private expandFSharpInputPaths paths =
    let visitedProjects = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let seenSources = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let expanded = ResizeArray<string>()
    let expandProjectReferences =
        match Environment.GetEnvironmentVariable("JS_FSHARP_EXPAND_PROJECT_REFERENCES") with
        | "1" | "true" | "TRUE" -> true
        | _ -> false
    let xname name = XName.Get name
    let attr name (element: XElement) =
        let value = element.Attribute(xname name)
        if isNull value then None else Some value.Value
    let msbuildPath (path: string) =
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)
    let addSource path =
        let fullPath = Path.GetFullPath path
        if seenSources.Add fullPath then
            expanded.Add fullPath
    let addSourcePackages (pkgs: ProjectResolve.SourcePackage list) =
        ProjectResolve.recordSourcePackages pkgs
        for pkg in pkgs do
            for source in pkg.Sources do
                addSource source
    // A project contributes its own files only after all referenced projects.
    let work = System.Collections.Generic.Stack<Choice<string, string, string>>()
    for path in List.rev paths do work.Push(Choice1Of3 path)
    while work.Count <> 0 do
        match work.Pop() with
        | Choice3Of3 path ->
            let resolved = ProjectResolve.resolve path
            ProjectResolve.recordInputProject resolved
            addSourcePackages resolved.SourcePackages
            for source in resolved.Sources do addSource source
        | Choice1Of3 path when path.StartsWith("package:", StringComparison.Ordinal) ->
            addSourcePackages (ProjectResolve.sourcePackagesOf (path.Substring 8))
        | Choice1Of3 path ->
            let fullPath = Path.GetFullPath path
            if fullPath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) then work.Push(Choice2Of3 fullPath)
            else addSource fullPath
        | Choice2Of3 projectPath ->
            let fullPath = Path.GetFullPath projectPath
            if visitedProjects.Add fullPath then
                work.Push(Choice3Of3 fullPath)
                if expandProjectReferences then
                    let projectDir = Path.GetDirectoryName fullPath |> Option.ofObj |> Option.defaultValue "."
                    let doc = XDocument.Load fullPath
                    let references =
                        doc.Descendants()
                        |> Seq.filter (fun element -> element.Name.LocalName = "ProjectReference")
                        |> Seq.choose (attr "Include")
                        |> Seq.filter (String.IsNullOrWhiteSpace >> not)
                        |> Seq.toArray
                    for i = references.Length - 1 downto 0 do
                        work.Push(Choice2Of3(Path.Combine(projectDir, msbuildPath references[i])))
    expanded |> Seq.toList

/// Records the corpus (source files, or projects expanded to their sources) that the typed
/// front-end checks and lowers.
let private setFSharpSources paths =
    TypedLower.setSourcePaths (expandFSharpInputPaths paths)

/// The entry-based front door: `entryName args` over the corpus `setFSharpSources` recorded.
let private buildHighLangEntryWith persistentModule entryName args =
    let module': HL.Module = { Main = TypedLower.buildEntryMainWith persistentModule entryName args }
    let module' = HighLangOptimize.optimizeModule module'
    let context = sprintf "entry:%s" entryName
    if TypedLower.usedJsInterop () then
        let options =
            { HL.fsharpSemanticValidationOptions with
                AllowedDomains = Set.add Js.IR.SemanticDomains.JavaScriptSemantics HL.fsharpSemanticValidationOptions.AllowedDomains }
        { module' with Main = HL.requireSemantics options context module'.Main }
    else requireFSharpHighLangModule context module'

let private buildHighLangEntry entryName args = buildHighLangEntryWith false entryName args

let private initDomRootIR () =
    let rootId = sourceIdent "__dom_root"
    let globalId = sourceIdent "__dom_global"
    let stores =
        [ sharedAbiValue "hidden_slot_set" [ HL.Var rootId; intLit DomSchema.NodeKind.fieldSlot; DomLowering.kindValue DomSchema.NodeKind.elementTag DomSchema.NodeKind.elementCase (stringLit "div") ]
          sharedAbiValue "hidden_slot_set" [ HL.Var rootId; intLit DomSchema.DomNode.widthSlot; intLit (smi 0L) ]
          sharedAbiValue "hidden_slot_set" [ HL.Var rootId; intLit DomSchema.DomNode.heightSlot; intLit (smi 0L) ] ]
    HL.Let(
        [globalId],
        javaScriptValueBuiltin "load_global_this" [],
        HL.Let(
            [rootId],
            javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
            List.foldBack emitIgnored stores (HL.Var rootId)))

// ---------------------------------------------------------------------------
// WHOLE-FILE PATHS (render artifacts, the shared-DOM and document-world smokes). Each compiles
// one input file through one entry: `render ()`, `layout node`, `documentTick body`. On the typed
// front-end that is `TypedLower.buildEntryMain` with the entry's argument built here: unit, or
// the DOM root object the smoke created in the JS heap. The DOM-facing entries call the JS DOM
// surface (`Native.*`, see TypedLower DOCUMENT-WORLD INTRINSICS), so they are validated as F#
// plus the JavaScript domain those calls lower to.
// ---------------------------------------------------------------------------

let private documentWorldSemanticValidationOptions : HL.SemanticValidationOptions =
    { HL.fsharpSemanticValidationOptions with
        AllowedDomains = Set.add Js.IR.SemanticDomains.JavaScriptSemantics HL.fsharpSemanticValidationOptions.AllowedDomains }

let private standaloneSourcePaths (input: string) =
    [ Path.GetFullPath "engine/SharedJsObject.fs"
      Path.GetFullPath "engine/JsInterop.fs"
      Path.GetFullPath input ]

let private buildTypedWholeFile (input: string) (entryName: string) (args: HL.Expr list) (allowJavaScript: bool) : HL.Module =
    TypedLower.setSourcePaths (standaloneSourcePaths input)
    let module' = HighLangOptimize.optimizeModule { Main = TypedLower.buildEntryMain entryName args }
    let context = sprintf "entry:%s" entryName
    if allowJavaScript || TypedLower.usedJsInterop () then { module' with Main = HL.requireSemantics documentWorldSemanticValidationOptions context module'.Main }
    else requireFSharpHighLangModule context module'

let private displayConstants () =
    TypedLower.topLevelInt64Constant "displayBase" |> Option.defaultValue 0x560000000000L,
    TypedLower.topLevelInt64Constant "displayBytes" |> Option.defaultValue 65536L

/// `render ()` of a whole file, and the display list it writes to.
let private buildWholeFileRender (input: string) =
    TypedFrontend.withCachedProjects (fun () ->
        let module' = buildTypedWholeFile input "render" [ intLit 0L ] false
        let displayBase, displayBytes = displayConstants ()
        module', displayBase, displayBytes)

/// `layout node` over the object the shared-DOM-API smoke created as `globalThis.__domRoot`.
let private buildWholeFileSharedDomApi (input: string) =
    buildTypedWholeFile input "layout" [ initDomRootIR () ] true

let private compileMachineCode (m: HL.Module) =
    let backend = X64Backend() :> IBackend
    let cps = Pipeline.compile m
    let linear = Linearity.linearizeProgram cps
    let low = LowerToLowIR.lowerProgram linear false false
    LowCodeGen.compileProgramToBytes backend BuiltinRegistry.empty low false

type CpsBenchRow = {
    Mode: string
    CpsMs: int64
    LinearityMs: int64
    LowerMs: int64
    CodegenMs: int64
    TotalMs: int64
    CpsNodes: int64
    CpsConts: int64
    LinearNodes: int64
    LowNodes: int64
    CodeBytes: int
}

let private countLinearExpr (expr: Linearity.LExpr) =
    let work = System.Collections.Generic.Stack<Linearity.LExpr>()
    let mutable count = 0L
    work.Push expr
    while work.Count > 0 do
        count <- count + 1L
        match work.Pop() with
        | Linearity.LLetCont(_, _, _, contBody, body) ->
            work.Push body
            work.Push contBody
        | Linearity.LLetVal(_, _, body)
        | Linearity.LLetPrim(_, _, _, body)
        | Linearity.LLetLoad(_, _, _, _, body)
        | Linearity.LStore(_, _, _, body)
        | Linearity.LLetAllocBox(_, _, body)
        | Linearity.LLetLoadBox(_, _, body)
        | Linearity.LStoreBox(_, _, body)
        | Linearity.LLetMakeClosure(_, _, _, body)
        | Linearity.LLetEnvGet(_, _, _, body)
        | Linearity.LLetJsPropGet(_, _, _, body)
        | Linearity.LJsPropSet(_, _, _, body)
        | Linearity.LLetJsPropGetDyn(_, _, _, body)
        | Linearity.LJsPropSetDyn(_, _, _, body)
        | Linearity.LLetJsNewArray(_, _, body)
        | Linearity.LLetFuncAddr(_, _, body)
        | Linearity.LLetICGet(_, _, _, _, body)
        | Linearity.LCall(_, _, _, body)
        | Linearity.LCallIndirect(_, _, _, body)
        | Linearity.LJsCall(_, _, _, body)
        | Linearity.LJsCallIndirect(_, _, _, body)
        | Linearity.LJsClosureCall(_, _, _, body)
        | Linearity.LInternalClosureCall(_, _, _, body)
        | Linearity.LPushCatch(_, body)
        | Linearity.LPopCatch body ->
            work.Push body
        | Linearity.LIfTaggedBool(_, thn, els)
        | Linearity.LIfRawBool(_, thn, els) ->
            work.Push thn
            work.Push els
        | Linearity.LTry(body, catches, catchAll) ->
            work.Push body
            catches |> List.iter (fun (_, _, h) -> work.Push h)
            catchAll |> Option.iter work.Push
        | Linearity.LAppCont _
        | Linearity.LThrow _
        | Linearity.LHalt _ ->
            ()
    count

let private countLinearProgram (program: Linearity.LProgram) =
    let funNodes = program.Functions |> List.sumBy (fun f -> countLinearExpr f.Body)
    funNodes + countLinearExpr program.Main

let private countLowExpr (expr: LowIR.Expr) =
    let work = System.Collections.Generic.Stack<LowIR.Expr>()
    let mutable count = 0L
    work.Push expr
    while work.Count > 0 do
        count <- count + 1L
        match work.Pop() with
        | LowIR.LetAtom(_, _, body)
        | LowIR.LetPrim(_, _, _, body)
        | LowIR.Label(_, body)
        | LowIR.Call(_, _, _, body)
        | LowIR.CallIndirect(_, _, _, body)
        | LowIR.CallDirect(_, _, _, body)
        | LowIR.JsCall(_, _, _, _, body)
        | LowIR.JsCallIndirect(_, _, _, _, body)
        | LowIR.LetAllocPtr(_, body)
        | LowIR.SetAllocPtr(_, body)
        | LowIR.LetLoad(_, _, _, body)
        | LowIR.Store(_, _, _, body)
        | LowIR.LetPtrAdd(_, _, _, body)
        | LowIR.LetHeapLoad(_, _, _, _, body)
        | LowIR.HeapStore(_, _, _, _, body)
        | LowIR.LetICGet(_, _, _, _, body)
        | LowIR.LetFuncAddr(_, _, body)
        | LowIR.LetArgCount(_, body)
        | LowIR.LetArgsBase(_, body)
        | LowIR.PushCatch(_, body)
        | LowIR.PopCatch body
        | LowIR.LetJsNewArray(_, _, body)
        | LowIR.LetHeapRecord(_, _, _, body) ->
            work.Push body
        | LowIR.CaseTaggedBool(_, thn, els)
        | LowIR.CaseRawBool(_, thn, els) ->
            work.Push thn
            work.Push els
        | LowIR.MultiLabel blocks ->
            blocks |> List.iter (fun (_, _, body) -> work.Push body)
        | LowIR.Loop(_, _, _, body, after) ->
            work.Push body
            work.Push after
        | LowIR.PushCatchFrame(_, _, body, afterBody) ->
            work.Push body
            work.Push afterBody
        | LowIR.Return _
        | LowIR.Goto _
        | LowIR.GotoArgs _
        | LowIR.Throw _
        | LowIR.ThrowWithUnwind _ ->
            ()
    count

let private countLowProgram (program: LowIR.Program) =
    let funNodes = program.Functions |> List.sumBy (fun f -> countLowExpr f.Body)
    funNodes + countLowExpr program.Main

let private incrementCount (counts: System.Collections.Generic.Dictionary<string, int64>) key =
    match counts.TryGetValue key with
    | true, value -> counts.[key] <- value + 1L
    | false, _ -> counts.[key] <- 1L

let private mergeCounts
    (target: System.Collections.Generic.Dictionary<string, int64>)
    (source: System.Collections.Generic.Dictionary<string, int64>)
    =
    for kv in source do
        match target.TryGetValue kv.Key with
        | true, value -> target.[kv.Key] <- value + kv.Value
        | false, _ -> target.[kv.Key] <- kv.Value

let private countDictionaryTotal (counts: System.Collections.Generic.Dictionary<string, int64>) =
    counts.Values |> Seq.sum

let private privateAggregateTrafficNames =
    set [
        "fsharp_private_immutable_field_get"
        "fsharp_private_immutable_field_get_unchecked"
        "fsharp_private_immutable_field_get_raw"
        "fsharp_private_immutable_field_get_smi"
        "fsharp_private_field_get_smi"
        "fsharp_private_field_get_smi_unchecked"
        "fsharp_compact_field_get_smi"
        "fsharp_private_union_tag"
    ]

let private countSelectedDictionaryTotal selected (counts: System.Collections.Generic.Dictionary<string, int64>) =
    counts
    |> Seq.sumBy (fun kv ->
        if Set.contains kv.Key selected then kv.Value else 0L)

let private countLinearBuiltinsAndCallsExpr (expr: Linearity.LExpr) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let work = System.Collections.Generic.Stack<Linearity.LExpr>()
    let pushExpr expr = work.Push expr
    pushExpr expr
    while work.Count > 0 do
        match work.Pop() with
        | Linearity.LLetPrim(_, Linearity.LBuiltin name, _, body) ->
            incrementCount builtins name
            pushExpr body
        | Linearity.LLetPrim(_, _, _, body)
        | Linearity.LLetVal(_, _, body)
        | Linearity.LLetLoad(_, _, _, _, body)
        | Linearity.LStore(_, _, _, body)
        | Linearity.LLetAllocBox(_, _, body)
        | Linearity.LLetLoadBox(_, _, body)
        | Linearity.LStoreBox(_, _, body)
        | Linearity.LLetMakeClosure(_, _, _, body)
        | Linearity.LLetEnvGet(_, _, _, body)
        | Linearity.LLetJsPropGet(_, _, _, body)
        | Linearity.LJsPropSet(_, _, _, body)
        | Linearity.LLetJsPropGetDyn(_, _, _, body)
        | Linearity.LJsPropSetDyn(_, _, _, body)
        | Linearity.LLetJsNewArray(_, _, body)
        | Linearity.LLetFuncAddr(_, _, body)
        | Linearity.LLetICGet(_, _, _, _, body)
        | Linearity.LCallIndirect(_, _, _, body)
        | Linearity.LJsCallIndirect(_, _, _, body)
        | Linearity.LJsClosureCall(_, _, _, body)
        | Linearity.LInternalClosureCall(_, _, _, body)
        | Linearity.LPushCatch(_, body)
        | Linearity.LPopCatch body ->
            pushExpr body
        | Linearity.LCall(_, func, _, body) ->
            incrementCount calls (Js.IR.Ident.toLabel func)
            pushExpr body
        | Linearity.LJsCall(_, func, _, body) ->
            incrementCount calls (Js.IR.Ident.toLabel func)
            pushExpr body
        | Linearity.LLetCont(_, _, _, contBody, body) ->
            pushExpr body
            pushExpr contBody
        | Linearity.LIfTaggedBool(_, thn, els)
        | Linearity.LIfRawBool(_, thn, els) ->
            pushExpr thn
            pushExpr els
        | Linearity.LTry(body, catches, catchAll) ->
            pushExpr body
            catches |> List.iter (fun (_, _, handler) -> pushExpr handler)
            catchAll |> Option.iter pushExpr
        | Linearity.LAppCont _
        | Linearity.LThrow _
        | Linearity.LHalt _ ->
            ()
    builtins, calls

let private countLinearBuiltinsAndCalls (program: Linearity.LProgram) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let addExpr expr =
        let exprBuiltins, exprCalls = countLinearBuiltinsAndCallsExpr expr
        mergeCounts builtins exprBuiltins
        mergeCounts calls exprCalls
    program.Functions |> List.iter (fun f -> addExpr f.Body)
    addExpr program.Main
    builtins, calls

let private countLowBuiltinsAndCallsExpr (expr: LowIR.Expr) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let work = System.Collections.Generic.Stack<LowIR.Expr>()
    let pushExpr expr = work.Push expr
    pushExpr expr
    while work.Count > 0 do
        match work.Pop() with
        | LowIR.LetPrim(_, LowIR.LowBuiltin name, _, body) ->
            incrementCount builtins name
            pushExpr body
        | LowIR.LetPrim(_, _, _, body)
        | LowIR.LetAtom(_, _, body)
        | LowIR.Label(_, body)
        | LowIR.CallIndirect(_, _, _, body)
        | LowIR.CallDirect(_, _, _, body)
        | LowIR.JsCallIndirect(_, _, _, _, body)
        | LowIR.LetAllocPtr(_, body)
        | LowIR.SetAllocPtr(_, body)
        | LowIR.LetLoad(_, _, _, body)
        | LowIR.Store(_, _, _, body)
        | LowIR.LetPtrAdd(_, _, _, body)
        | LowIR.LetHeapLoad(_, _, _, _, body)
        | LowIR.HeapStore(_, _, _, _, body)
        | LowIR.LetICGet(_, _, _, _, body)
        | LowIR.LetFuncAddr(_, _, body)
        | LowIR.LetArgCount(_, body)
        | LowIR.LetArgsBase(_, body)
        | LowIR.PushCatch(_, body)
        | LowIR.PopCatch body
        | LowIR.LetJsNewArray(_, _, body)
        | LowIR.LetHeapRecord(_, _, _, body) ->
            pushExpr body
        | LowIR.Call(_, func, _, body)
        | LowIR.JsCall(_, func, _, _, body) ->
            incrementCount calls func
            pushExpr body
        | LowIR.CaseTaggedBool(_, thn, els)
        | LowIR.CaseRawBool(_, thn, els) ->
            pushExpr thn
            pushExpr els
        | LowIR.MultiLabel blocks ->
            blocks |> List.iter (fun (_, _, body) -> pushExpr body)
        | LowIR.Loop(_, _, _, body, after) ->
            pushExpr body
            pushExpr after
        | LowIR.PushCatchFrame(_, _, body, afterBody) ->
            pushExpr body
            pushExpr afterBody
        | LowIR.Return _
        | LowIR.Goto _
        | LowIR.GotoArgs _
        | LowIR.Throw _
        | LowIR.ThrowWithUnwind _ ->
            ()
    builtins, calls

let private countLowBuiltinsAndCalls (program: LowIR.Program) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let addExpr expr =
        let exprBuiltins, exprCalls = countLowBuiltinsAndCallsExpr expr
        mergeCounts builtins exprBuiltins
        mergeCounts calls exprCalls
    program.Functions |> List.iter (fun f -> addExpr f.Body)
    addExpr program.Main
    builtins, calls

let private printTopCounts title limit (counts: System.Collections.Generic.Dictionary<string, int64>) =
    let total = counts.Values |> Seq.sum
    printfn "%s total=%d distinct=%d" title total counts.Count
    counts
    |> Seq.map (fun kv -> kv.Key, kv.Value)
    |> Seq.sortByDescending snd
    |> Seq.truncate limit
    |> Seq.iter (fun (name, count) -> printfn "  %s %d" name count)

let private topCountPairs limit (counts: System.Collections.Generic.Dictionary<string, int64>) =
    counts
    |> Seq.map (fun kv -> kv.Key, kv.Value)
    |> Seq.sortByDescending snd
    |> Seq.truncate limit
    |> Seq.toList

let private printTopFunctionNodes title limit rows =
    printfn "%s" title
    rows
    |> Seq.sortByDescending snd
    |> Seq.truncate limit
    |> Seq.iter (fun (name, nodes) -> printfn "  %s nodes=%d" name nodes)

let private printTopFunctionTraffic title limit rows =
    printfn "%s" title
    rows
    |> Seq.filter (fun (_, totalBuiltins, aggregateTraffic, _) -> totalBuiltins > 0L || aggregateTraffic > 0L)
    |> Seq.sortByDescending (fun (_, totalBuiltins, aggregateTraffic, nodes) -> aggregateTraffic, totalBuiltins, nodes)
    |> Seq.truncate limit
    |> Seq.iter (fun (name, totalBuiltins, aggregateTraffic, nodes) ->
        printfn "  %s aggregate=%d builtins=%d nodes=%d" name aggregateTraffic totalBuiltins nodes)

let private printFunctionBuiltinDetails title functionLimit builtinLimit callLimit rows =
    printfn "%s" title
    rows
    |> Seq.map (fun (name, builtins: System.Collections.Generic.Dictionary<string, int64>, calls: System.Collections.Generic.Dictionary<string, int64>, nodes) ->
        name,
        builtins,
        calls,
        countDictionaryTotal builtins,
        countSelectedDictionaryTotal privateAggregateTrafficNames builtins,
        countDictionaryTotal calls,
        nodes)
    |> Seq.filter (fun (_, _, _, totalBuiltins, aggregateTraffic, totalCalls, _) ->
        totalBuiltins > 0L || aggregateTraffic > 0L || totalCalls > 0L)
    |> Seq.sortByDescending (fun (_, _, _, totalBuiltins, aggregateTraffic, totalCalls, nodes) ->
        aggregateTraffic, totalBuiltins, totalCalls, nodes)
    |> Seq.truncate functionLimit
    |> Seq.iter (fun (name, builtins, calls, totalBuiltins, aggregateTraffic, totalCalls, nodes) ->
        printfn
            "  %s aggregate=%d builtins=%d calls=%d nodes=%d"
            name
            aggregateTraffic
            totalBuiltins
            totalCalls
            nodes
        topCountPairs builtinLimit builtins
        |> List.iter (fun (builtin, count) -> printfn "    builtin %s %d" builtin count)
        topCountPairs callLimit calls
        |> List.iter (fun (call, count) -> printfn "    call %s %d" call count))

let private linearFunctionBuiltinDiagnosticRows (program: Linearity.LProgram) =
    let row name body =
        let builtins, calls = countLinearBuiltinsAndCallsExpr body
        name, builtins, calls, countLinearExpr body
    [ yield! program.Functions |> List.map (fun f -> row (Js.IR.Ident.toLabel f.Name) f.Body)
      yield row "<main>" program.Main ]

let private summarizeFunctionBuiltinDiagnosticRows rows =
    rows
    |> List.map (fun (name, builtins: System.Collections.Generic.Dictionary<string, int64>, _, nodes) ->
        name,
        countDictionaryTotal builtins,
        countSelectedDictionaryTotal privateAggregateTrafficNames builtins,
        nodes)

let private lowFunctionBuiltinDiagnosticRows (program: LowIR.Program) =
    let row name body =
        let builtins, calls = countLowBuiltinsAndCallsExpr body
        name, builtins, calls, countLowExpr body
    [ yield! program.Functions |> List.map (fun f -> row f.Name f.Body)
      yield row "<main>" program.Main ]

type CpsOptimizationMode = {
    Name: string
    WholeProgram: bool
    Optimize: bool
    AdminContinuations: bool
    ForwardContinuations: bool
    InlineSingleUseContinuations: bool
    InlineSmallMultiUseContinuations: bool
    PruneContinuationParams: bool
    Cleanup: bool
    FoldConstantBranches: bool
    PurePrimitiveDce: bool
    RemoveUnusedContinuations: bool
    LowIRInlineSingleUseContinuations: bool
    LowIROptimizations: bool
    MaxIterations: int
}

let private withCpsOptimizeSettings mode f =
    let boolText value = if value then "1" else "0"
    let settings = [
        "JS_CPS_WHOLE_PROGRAM", boolText mode.WholeProgram
        "JS_CPS_OPTIMIZE", boolText mode.Optimize
        "JS_CPS_OPT_ADMIN", boolText mode.AdminContinuations
        "JS_CPS_OPT_FORWARD", boolText mode.ForwardContinuations
        "JS_CPS_OPT_INLINE", boolText mode.InlineSingleUseContinuations
        "JS_CPS_OPT_MULTI_INLINE", boolText mode.InlineSmallMultiUseContinuations
        "JS_CPS_OPT_PRUNE_PARAMS", boolText mode.PruneContinuationParams
        "JS_CPS_OPT_CLEANUP", boolText mode.Cleanup
        "JS_CPS_OPT_FOLD_BRANCHES", boolText mode.FoldConstantBranches
        "JS_CPS_OPT_PRIM_DCE", boolText mode.PurePrimitiveDce
        "JS_CPS_OPT_UNUSED_CONTS", boolText mode.RemoveUnusedContinuations
        "JS_CPS_OPT_MAX_ITERATIONS", string mode.MaxIterations
        "JS_LOWIR_INLINE_ONESHOT", boolText mode.LowIRInlineSingleUseContinuations
        "JS_LOWIR_OPTIMIZE", boolText mode.LowIROptimizations
        "JS_LOWIR_OPT_FOLD_BRANCHES", boolText mode.LowIROptimizations
        "JS_LOWIR_OPT_PRIM_DCE", boolText mode.LowIROptimizations
        "JS_LOWIR_OPT_CSE", boolText mode.LowIROptimizations
    ]
    let oldValues =
        settings
        |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)
    try
        settings
        |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))
        f()
    finally
        oldValues
        |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

let private envFlagEnabled name =
    match Environment.GetEnvironmentVariable name with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private fsharpOptimizationContract wholeProgram =
    { Js.IR.Types.ProgramOptimizationContract.openWorld with
        WholeProgram = wholeProgram
        IsPinnedRuntimeContract = Js.Runtime.BuiltinRegistry.isPinnedRuntimeContract }

let private withFSharpWholeProgramGate f =
    let name = "JS_CPS_WHOLE_PROGRAM"
    let oldValue = Environment.GetEnvironmentVariable name
    let enabled = envFlagEnabled name
    try
        Environment.SetEnvironmentVariable(name, if enabled then "1" else "0")
        f enabled
    finally
        Environment.SetEnvironmentVariable(name, oldValue)


let private withLowIROptimizationDisabled (work: unit -> 'T) : 'T =
    let name = "JS_LOWIR_OPTIMIZE"
    let oldValue = Environment.GetEnvironmentVariable name
    try
        Environment.SetEnvironmentVariable(name, "0")
        work()
    finally
        Environment.SetEnvironmentVariable(name, oldValue)

let private benchmarkPipelineFromCfg label registry jsCallConvention forceOneShotLabels iterations (cfg: CfgIR.CoreModule) =
    let backend = X64Backend() :> IBackend
    let runOne mode =
        withCpsOptimizeSettings mode (fun () ->
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let cps = Pipeline.compileCfg cfg
            let tCps = sw.ElapsedMilliseconds
            let cpsMetrics = CpsOptimize.measureProgram cps
            let optimizationContract = fsharpOptimizationContract mode.WholeProgram
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let tLinear = sw.ElapsedMilliseconds
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear jsCallConvention forceOneShotLabels
            let tLower = sw.ElapsedMilliseconds
            let code = LowCodeGen.compileProgramToBytes backend registry low jsCallConvention
            let tCodegen = sw.ElapsedMilliseconds
            {
                Mode = mode.Name
                CpsMs = tCps
                LinearityMs = tLinear - tCps
                LowerMs = tLower - tLinear
                CodegenMs = tCodegen - tLower
                TotalMs = tCodegen
                CpsNodes = cpsMetrics.Nodes
                CpsConts = cpsMetrics.Continuations
                LinearNodes = countLinearProgram linear
                LowNodes = countLowProgram low
                CodeBytes = code.Length
            })
    let average mode =
        let rows = [ for _ in 1 .. iterations -> runOne mode ]
        let avg64 selector = rows |> List.averageBy (selector >> float) |> int64
        let avgInt selector = rows |> List.averageBy (selector >> float) |> int
        {
            Mode = mode.Name
            CpsMs = avg64 (fun row -> row.CpsMs)
            LinearityMs = avg64 (fun row -> row.LinearityMs)
            LowerMs = avg64 (fun row -> row.LowerMs)
            CodegenMs = avg64 (fun row -> row.CodegenMs)
            TotalMs = avg64 (fun row -> row.TotalMs)
            CpsNodes = avg64 (fun row -> row.CpsNodes)
            CpsConts = avg64 (fun row -> row.CpsConts)
            LinearNodes = avg64 (fun row -> row.LinearNodes)
            LowNodes = avg64 (fun row -> row.LowNodes)
            CodeBytes = avgInt (fun row -> row.CodeBytes)
        }
    let requestedWholeProgram = envFlagEnabled "JS_CPS_WHOLE_PROGRAM"
    let mkMode name admin forward inlineCont multiInline cleanup prune lowirInline lowir =
        { Name = name
          WholeProgram = requestedWholeProgram
          Optimize = true
          AdminContinuations = admin
          ForwardContinuations = forward
          InlineSingleUseContinuations = inlineCont
          InlineSmallMultiUseContinuations = multiInline
          PruneContinuationParams = prune
          Cleanup = cleanup
          FoldConstantBranches = cleanup
          PurePrimitiveDce = cleanup
          RemoveUnusedContinuations = cleanup
          LowIRInlineSingleUseContinuations = lowirInline
          LowIROptimizations = lowir
          MaxIterations = 6 }
    let modes = [
        { Name = "off"
          WholeProgram = false
          Optimize = false
          AdminContinuations = false
          ForwardContinuations = false
          InlineSingleUseContinuations = false
          InlineSmallMultiUseContinuations = false
          PruneContinuationParams = false
          Cleanup = false
          FoldConstantBranches = false
          PurePrimitiveDce = false
          RemoveUnusedContinuations = false
          LowIRInlineSingleUseContinuations = false
          LowIROptimizations = false
          MaxIterations = 1 }
        mkMode "admin" true false false false false false false false
        mkMode "forward" false true false false false false false false
        mkMode "inline" false false true false false false false false
        mkMode "multi-inline" false false false true false false false false
        mkMode "cleanup" false false false false true false false false
        mkMode "prune" false false false false false true false false
        mkMode "structural" true true true true true false false false
        mkMode "cps-all" true true true true true true false false
        mkMode "lowir-inline" false false false false false false true false
        mkMode "lowir-cleanup" false false false false false false false true
        mkMode "all" true true true true true true false true
    ]
    let rows = modes |> List.map average
    printfn "cps-benchmark label=%s iterations=%d" label iterations
    printfn "mode cpsMs linearMs lowerMs codegenMs totalMs cpsNodes cpsConts linearNodes lowNodes codeBytes"
    for row in rows do
        printfn
            "%s %d %d %d %d %d %d %d %d %d %d"
            row.Mode
            row.CpsMs
            row.LinearityMs
            row.LowerMs
            row.CodegenMs
            row.TotalMs
            row.CpsNodes
            row.CpsConts
            row.LinearNodes
            row.LowNodes
            row.CodeBytes
    let pct oldValue newValue =
        if oldValue = 0.0 then 0.0 else ((newValue - oldValue) / oldValue) * 100.0
    match rows with
    | before :: rest ->
        printfn "delta-vs-off mode cpsNodes cpsConts linearNodes lowNodes codeBytes totalMs"
        for after in rest do
            printfn
                "delta %s %.1f%% %.1f%% %.1f%% %.1f%% %.1f%% %.1f%%"
                after.Mode
                (pct (float before.CpsNodes) (float after.CpsNodes))
                (pct (float before.CpsConts) (float after.CpsConts))
                (pct (float before.LinearNodes) (float after.LinearNodes))
                (pct (float before.LowNodes) (float after.LowNodes))
                (pct (float before.CodeBytes) (float after.CodeBytes))
                (pct (float before.TotalMs) (float after.TotalMs))
        match rest |> List.tryFind (fun row -> row.Mode = "all") with
        | Some after ->
            printfn
                "cumulative cpsNodes=%.1f%% cpsConts=%.1f%% linearNodes=%.1f%% lowNodes=%.1f%% codeBytes=%.1f%% totalMs=%.1f%%"
                (pct (float before.CpsNodes) (float after.CpsNodes))
                (pct (float before.CpsConts) (float after.CpsConts))
                (pct (float before.LinearNodes) (float after.LinearNodes))
                (pct (float before.LowNodes) (float after.LowNodes))
                (pct (float before.CodeBytes) (float after.CodeBytes))
                (pct (float before.TotalMs) (float after.TotalMs))
        | None -> ()
    | _ -> ()
    rows

let private parseIterations (text: string) =
    match Int32.TryParse text with
    | true, n when n > 0 -> n
    | _ -> failwithf "Invalid iteration count: %s" text

let private managedHtmlFixtureCount sectionCount includeScript =
    let sb = System.Text.StringBuilder()
    sb.Append("<!doctype html><html><head><title>yardstick</title></head><body>") |> ignore
    for i in 1 .. sectionCount do
        sb.Append("<section class=\"card\" data-index=\"") |> ignore
        sb.Append(i) |> ignore
        sb.Append("\"><h2>Item ") |> ignore
        sb.Append(i) |> ignore
        sb.Append("</h2><p>Layout parser benchmark text ") |> ignore
        sb.Append(i) |> ignore
        sb.Append("</p><img src=\"/asset") |> ignore
        sb.Append(i) |> ignore
        sb.Append(".png\"/><ul><li>A</li><li>B</li><li>C</li></ul></section>") |> ignore
    if includeScript then
        sb.Append("<script>globalThis.documentWorldYardstick = 1;</script>") |> ignore
    sb.Append("</body></html>") |> ignore
    sb.ToString()

let private managedHtmlFixture () =
    managedHtmlFixtureCount 180 true

let private managedHtmlTinyFixture () =
    "<div class=\"a\">x</div>"

let private managedHtmlSmallFixture () =
    "<!doctype html><html><head><title>small</title></head><body><section class=\"card\" data-index=\"1\"><h2>Item 1</h2><p>Layout parser benchmark text 1</p><img src=\"/asset1.png\"/><ul><li>A</li><li>B</li><li>C</li></ul></section></body></html>"

let private managedHtmlScriptFixture () =
    "<script>globalThis.documentWorldYardstick = 1;</script>"

let private managedCssFixtureCount ruleCount =
    let sb = System.Text.StringBuilder()
    sb.Append("@media screen and (min-width: 600px) { .shell { display: grid; grid-template-columns: 1fr 2fr; } }") |> ignore
    sb.Append("@keyframes fade { from { opacity: 0; } 50% { opacity: .5; } to { opacity: 1; } }") |> ignore
    for i in 1 .. ruleCount do
        sb.Append(".card-") |> ignore
        sb.Append(i) |> ignore
        sb.Append(" > .title, article[data-kind=\"") |> ignore
        sb.Append(i % 17) |> ignore
        sb.Append("\"] .title:hover { margin: ") |> ignore
        sb.Append(i % 9) |> ignore
        sb.Append("px ") |> ignore
        sb.Append(i % 13) |> ignore
        sb.Append("px; padding: calc(1rem + ") |> ignore
        sb.Append(i % 5) |> ignore
        sb.Append("px); color: rgb(") |> ignore
        sb.Append((i * 17) % 255) |> ignore
        sb.Append(", ") |> ignore
        sb.Append((i * 29) % 255) |> ignore
        sb.Append(", ") |> ignore
        sb.Append((i * 43) % 255) |> ignore
        sb.Append("); background: linear-gradient(to right, red 0%, blue 100%); }") |> ignore
    sb.ToString()

let private managedCssFixture () =
    managedCssFixtureCount 260

let private managedCssSmallFixture () =
    ".card > .title, article[data-kind=\"3\"] .title:hover { margin: 4px 7px; padding: calc(1rem + 2px); color: rgb(17, 29, 43); background: linear-gradient(to right, red 0%, blue 100%); }"

let private managedCssAtRuleFixture () =
    "@media screen and (min-width: 600px) { .shell { display: grid; } }"

let rec private countManagedDomNodes node =
    match node with
    | Browser.Dom.Element(_, _, attrs, children) ->
        1 + attrs.Length + (children |> List.sumBy countManagedDomNodes)
    | Browser.Dom.Text text ->
        1 + text.Length
    | Browser.Dom.Comment text ->
        1 + text.Length

let private countManagedImportLayer value =
    match value with
    | Some (Browser.CssParser.NamedImportLayer name) -> name.Length
    | Some Browser.CssParser.AnonymousImportLayer -> 1
    | None -> 0

let rec private countManagedCssItem item =
    match item with
    | Browser.CssParser.NormalRule rule ->
        1 + rule.Selectors.Length + rule.Declarations.Length
    | Browser.CssParser.KeyframesRule rule ->
        1 + rule.Keyframes.Length + (rule.Keyframes |> List.sumBy (fun frame -> frame.Selectors.Length + frame.Declarations.Length))
    | Browser.CssParser.MediaRule rule ->
        1 + rule.Query.Length + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.FontFaceRule rule ->
        1 + rule.Declarations.Length
    | Browser.CssParser.ImportRule rule ->
        1 + rule.Url.Length + countManagedImportLayer rule.Layer + (rule.MediaQuery |> Option.map _.Length |> Option.defaultValue 0)
    | Browser.CssParser.SupportsRule rule ->
        1 + rule.Condition.Length + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.PageRule rule ->
        1 + (rule.Selector |> Option.map _.Length |> Option.defaultValue 0) + rule.Declarations.Length
    | Browser.CssParser.LayerRule rule ->
        1 + (rule.Name |> Option.map _.Length |> Option.defaultValue 0) + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.LayerStatement names ->
        1 + (names |> List.sumBy _.Length)
    | Browser.CssParser.ContainerRule rule ->
        1 + rule.Query.Length + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.PropertyRule rule ->
        1 + rule.Name.Length + rule.Declarations.Length
    | Browser.CssParser.NestedSelectorRule (selectorText, declarations) ->
        1 + selectorText.Length + declarations.Length
    | Browser.CssParser.ScopeRule rule ->
        1
        + (rule.Root |> Option.map _.Length |> Option.defaultValue 0)
        + (rule.Limit |> Option.map _.Length |> Option.defaultValue 0)
        + (rule.Items |> List.sumBy countManagedCssItem)

let rec private countManagedNormalRules items =
    items
    |> List.sumBy (fun item ->
        match item with
        | Browser.CssParser.NormalRule _ -> 1
        | Browser.CssParser.MediaRule rule -> countManagedNormalRules rule.Items
        | Browser.CssParser.SupportsRule rule -> countManagedNormalRules rule.Items
        | Browser.CssParser.LayerRule rule -> countManagedNormalRules rule.Items
        | Browser.CssParser.ContainerRule rule -> countManagedNormalRules rule.Items
        | Browser.CssParser.ScopeRule rule -> countManagedNormalRules rule.Items
        | _ -> 0)

let rec private countManagedNormalSelectors items =
    items
    |> List.sumBy (fun item ->
        match item with
        | Browser.CssParser.NormalRule rule -> rule.Selectors.Length
        | Browser.CssParser.MediaRule rule -> countManagedNormalSelectors rule.Items
        | Browser.CssParser.SupportsRule rule -> countManagedNormalSelectors rule.Items
        | Browser.CssParser.LayerRule rule -> countManagedNormalSelectors rule.Items
        | Browser.CssParser.ContainerRule rule -> countManagedNormalSelectors rule.Items
        | Browser.CssParser.ScopeRule rule -> countManagedNormalSelectors rule.Items
        | _ -> 0)

let rec private countManagedNormalDeclarations items =
    items
    |> List.sumBy (fun item ->
        match item with
        | Browser.CssParser.NormalRule rule -> rule.Declarations.Length
        | Browser.CssParser.MediaRule rule -> countManagedNormalDeclarations rule.Items
        | Browser.CssParser.SupportsRule rule -> countManagedNormalDeclarations rule.Items
        | Browser.CssParser.LayerRule rule -> countManagedNormalDeclarations rule.Items
        | Browser.CssParser.ContainerRule rule -> countManagedNormalDeclarations rule.Items
        | Browser.CssParser.ScopeRule rule -> countManagedNormalDeclarations rule.Items
        | _ -> 0)

let private countManagedKeyframeShape items =
    items
    |> List.sumBy (fun item ->
        match item with
        | Browser.CssParser.KeyframesRule rule ->
            rule.Keyframes.Length
            + (rule.Keyframes |> List.sumBy (fun frame -> frame.Selectors.Length + frame.Declarations.Length))
        | _ -> 0)

let private cssFixtureByName fixtureName =
    match fixtureName with
    | "css" -> managedCssFixture()
    | "css-1" -> managedCssFixtureCount 1
    | "css-10" -> managedCssFixtureCount 10
    | "css-100" -> managedCssFixtureCount 100
    | "css-small" -> managedCssSmallFixture()
    | "css-atrule" -> managedCssAtRuleFixture()
    | _ -> failwithf "Unknown CSS fixture '%s'" fixtureName

let private printDotnetCssDetails fixtureName =
    let input = cssFixtureByName fixtureName
    let stylesheet = Browser.CssParser.parse input
    let totalShape = stylesheet |> List.sumBy countManagedCssItem
    let normalRules = countManagedNormalRules stylesheet
    let normalSelectors = countManagedNormalSelectors stylesheet
    let normalDeclarations = countManagedNormalDeclarations stylesheet
    let keyframeShape = countManagedKeyframeShape stylesheet
    let normalShape = normalRules + normalSelectors + normalDeclarations
    printfn
        "dotnet-css-detail fixture=%s inputBytes=%d items=%d normalRules=%d normalSelectors=%d normalDeclarations=%d keyframeShape=%d otherShape=%d totalShape=%d tokens=%d"
        fixtureName
        (System.Text.Encoding.UTF8.GetByteCount input)
        stylesheet.Length
        normalRules
        normalSelectors
        normalDeclarations
        keyframeShape
        (totalShape - normalShape - keyframeShape)
        totalShape
        (Browser.CssParser.tokenize input).Length

let private benchmarkManagedParser name iterations (input: string) parse count =
    let inputBytes = System.Text.Encoding.UTF8.GetByteCount input
    parse input |> count |> ignore
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let mutable checksum = 0
    for _ in 1 .. iterations do
        checksum <- checksum + (parse input |> count)
    sw.Stop()
    let parsesPerSec =
        if sw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / sw.Elapsed.TotalSeconds
    printfn
        "dotnet-parser-benchmark parser=%s iterations=%d inputBytes=%d elapsedMs=%.3f parsesPerSec=%.2f checksum=%d"
        name
        iterations
        inputBytes
        sw.Elapsed.TotalMilliseconds
        parsesPerSec
        checksum

let private benchmarkDotnetParsers iterations =
    let html = managedHtmlFixture()
    let htmlTiny = managedHtmlTinyFixture()
    let htmlSmall = managedHtmlSmallFixture()
    let htmlScript = managedHtmlScriptFixture()
    let html1 = managedHtmlFixtureCount 1 false
    let html10 = managedHtmlFixtureCount 10 false
    let html100 = managedHtmlFixtureCount 100 false
    let html180NoScript = managedHtmlFixtureCount 180 false
    let css = managedCssFixture()
    let cssSmall = managedCssSmallFixture()
    let cssAtRule = managedCssAtRuleFixture()
    benchmarkManagedParser "html" iterations html Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-tiny" iterations htmlTiny Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-small" iterations htmlSmall Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-script" iterations htmlScript Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-1" iterations html1 Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-10" iterations html10 Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-100" iterations html100 Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-180-noscript" iterations html180NoScript Browser.HtmlParser.parse countManagedDomNodes
    benchmarkManagedParser "html-tokenize" iterations html Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-tiny-tokenize" iterations htmlTiny Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-small-tokenize" iterations htmlSmall Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-script-tokenize" iterations htmlScript Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-1-tokenize" iterations html1 Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-10-tokenize" iterations html10 Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-100-tokenize" iterations html100 Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-180-noscript-tokenize" iterations html180NoScript Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "html-lex-progress" iterations html (fun input -> Browser.HtmlParser.htmlLexerProgressShape input input.Length) id
    benchmarkManagedParser "html-token-prefix" iterations html (fun input -> Browser.HtmlParser.tokenizePrefixShape input 32) id
    benchmarkManagedParser "css" iterations css Browser.CssParser.parse (List.sumBy countManagedCssItem)
    benchmarkManagedParser "css-small" iterations cssSmall Browser.CssParser.parse (List.sumBy countManagedCssItem)
    benchmarkManagedParser "css-atrule" iterations cssAtRule Browser.CssParser.parse (List.sumBy countManagedCssItem)
    benchmarkManagedParser "css-tokenize" iterations css Browser.CssParser.tokenize List.length
    benchmarkManagedParser "css-small-tokenize" iterations cssSmall Browser.CssParser.tokenize List.length
    benchmarkManagedParser "css-atrule-tokenize" iterations cssAtRule Browser.CssParser.tokenize List.length
    benchmarkManagedParser "css-next-token-window" iterations css Browser.CssParser.nextTokenWindowBenchmarkShape id
    benchmarkManagedParser "css-next-token-pos" iterations css Browser.CssParser.nextTokenWindowPosBenchmarkShape id
    benchmarkManagedParser "css-next-token-char-code-12" iterations css Browser.CssParser.nextTokenCharCode12BenchmarkShape id
    0

/// The two rows `throughput.sh` compares against the compiled tokenizer benches, without the
/// other 26 parser fixtures.
let private benchmarkDotnetTokenizers iterations =
    benchmarkManagedParser "html-tokenize" iterations (managedHtmlFixture()) Browser.HtmlParser.tokenize List.length
    benchmarkManagedParser "css-tokenize" iterations (managedCssFixture()) Browser.CssParser.tokenize List.length
    0

let private boxModelChecksum iterations =
    let scaled value =
        int64 (value * 10.0)

    let scoreBox (box: Browser.BoxModel.BoxModel) width height =
        let outer = Browser.BoxModel.BoxModel.contentToOuter box width
        let content = Browser.BoxModel.BoxModel.outerToContent box outer
        let constrainedWidth = Browser.BoxModel.BoxModel.constrainWidth box outer
        let constrainedHeight = Browser.BoxModel.BoxModel.constrainHeight box height
        scaled outer
        + scaled content
        + scaled constrainedWidth
        + scaled constrainedHeight
        + scaled (Browser.BoxModel.BoxModel.paddingWidth box)
        + scaled (Browser.BoxModel.BoxModel.paddingHeight box)
        + scaled (Browser.BoxModel.BoxModel.borderWidth box)
        + scaled (Browser.BoxModel.BoxModel.borderHeight box)
        + (if box.MarginLeftAuto then 17L else 0L)
        + (if box.MarginRightAuto then 31L else 0L)

    let solidBorder = { Browser.BoxModel.Border.none with Width = 2.0; Style = Browser.BoxModel.Solid }
    let dashedBorder = { Browser.BoxModel.Border.none with Width = 1.5; Style = Browser.BoxModel.Dashed }
    let contentBox =
        {
            Browser.BoxModel.BoxModel.defaults with
                Padding = { Top = 3.0; Right = 5.0; Bottom = 7.0; Left = 11.0 }
                Border = { Top = solidBorder; Right = solidBorder; Bottom = solidBorder; Left = solidBorder }
                Margin = { Top = 13.0; Right = 17.0; Bottom = 19.0; Left = 23.0 }
                MinWidth = Some 96.0
                MaxWidth = Some 260.0
                MinHeight = Some 24.0
                MaxHeight = Some 120.0
        }
    let borderBox =
        {
            Browser.BoxModel.BoxModel.defaults with
                Padding = { Top = 2.0; Right = 4.0; Bottom = 6.0; Left = 8.0 }
                Border = { Top = dashedBorder; Right = solidBorder; Bottom = dashedBorder; Left = solidBorder }
                Margin = { Top = 0.0; Right = 0.0; Bottom = 10.0; Left = 10.0 }
                MarginLeftAuto = true
                MarginRightAuto = true
                BoxSizing = Browser.BoxModel.BorderBox
                MinWidth = Some 80.0
                MaxWidth = Some 180.0
                MinHeight = Some 20.0
                MaxHeight = Some 90.0
        }

    let mutable checksum = 0L
    let mutable i = 0
    let mutable width = 72.0
    let mutable height = 18.0
    let mutable useContent = true
    while i < iterations do
        let box = if useContent then contentBox else borderBox
        checksum <- checksum + scoreBox box width height
        width <- width + 7.25
        height <- height + 3.5
        if width > 275.0 then
            width <- 72.0
        if height > 130.0 then
            height <- 18.0
        useContent <- if useContent then false else true
        i <- i + 1
    checksum

let private unitsChecksum iterations =
    let scaled value =
        int64 (value * 100.0)

    let scoreOption value =
        match value with
        | Some px -> scaled px
        | None -> -97L

    let unitScore (ctx: Browser.Units.Context) iteration =
        let ctx =
            if iteration % 3 = 0 then
                { ctx with ContainingWidth = None; ContainingHeight = None }
            elif iteration % 3 = 1 then
                Browser.Units.Context.withContainingWidth (240.0 + float (iteration % 11) * 8.0) ctx
            else
                ctx
                |> Browser.Units.Context.withContainingWidth (320.0 + float (iteration % 17) * 5.0)
                |> Browser.Units.Context.withContainingHeight (180.0 + float (iteration % 13) * 4.0)

        let baseLen = 5.0 + float (iteration % 9)
        let calc =
            Browser.CssParser.CalcAdd(
                Browser.CssParser.CalcLength(baseLen, "em"),
                Browser.CssParser.CalcClamp(
                    Browser.CssParser.CalcLength(8.0, "px"),
                    Browser.CssParser.CalcSub(Browser.CssParser.CalcLength(50.0, "%"), Browser.CssParser.CalcLength(1.5, "rem")),
                    Browser.CssParser.CalcMax [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]))

        scoreOption (Browser.Units.lengthToPixels ctx baseLen "px")
        + scoreOption (Browser.Units.lengthToPixels ctx 2.0 "em")
        + scoreOption (Browser.Units.lengthToPixels ctx 1.25 "rem")
        + scoreOption (Browser.Units.lengthToPixels ctx 50.0 "%")
        + scoreOption (Browser.Units.lengthToPixels ctx 10.0 "vw")
        + scoreOption (Browser.Units.lengthToPixels ctx 10.0 "vh")
        + scoreOption (Browser.Units.evalCalc ctx calc)
        + scaled (Browser.Units.resolveOr ctx (Browser.CssParser.Length(42.0, "px")) -1.0)
        + scaled (Browser.Units.resolveOr ctx (Browser.CssParser.Keyword "auto") 7.0)

    let baseCtx =
        {
            Browser.Units.Context.defaults with
                RootFontSize = 18.0
                FontSize = 14.0
                ViewportWidth = 1024.0
                ViewportHeight = 768.0
                ChRatio = 0.55
                ExRatio = 0.48
        }

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + unitScore baseCtx i
        i <- i + 1
    checksum

let private unitsProbeChecksum probeName iterations =
    let scaled value =
        int64 (value * 100.0)

    let scoreOption value =
        match value with
        | Some px -> scaled px
        | None -> -97L

    let baseContext () =
        {
            Browser.Units.Context.defaults with
                RootFontSize = 18.0
                FontSize = 14.0
                ViewportWidth = 1024.0
                ViewportHeight = 768.0
                ChRatio = 0.55
                ExRatio = 0.48
        }

    let contextFor iteration =
        let ctx = baseContext ()
        if iteration % 3 = 0 then
            { ctx with ContainingWidth = None; ContainingHeight = None }
        elif iteration % 3 = 1 then
            Browser.Units.Context.withContainingWidth (240.0 + float (iteration % 11) * 8.0) ctx
        else
            ctx
            |> Browser.Units.Context.withContainingWidth (320.0 + float (iteration % 17) * 5.0)
            |> Browser.Units.Context.withContainingHeight (180.0 + float (iteration % 13) * 4.0)

    let calcFor iteration =
        let baseLen = 5.0 + float (iteration % 9)
        Browser.CssParser.CalcAdd(
            Browser.CssParser.CalcLength(baseLen, "em"),
            Browser.CssParser.CalcClamp(
                Browser.CssParser.CalcLength(8.0, "px"),
                Browser.CssParser.CalcSub(Browser.CssParser.CalcLength(50.0, "%"), Browser.CssParser.CalcLength(1.5, "rem")),
                Browser.CssParser.CalcMax [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]))

    let calcBaseLengthFor iteration =
        Browser.CssParser.CalcLength(5.0 + float (iteration % 9), "em")

    let calcSubFor _ =
        Browser.CssParser.CalcSub(Browser.CssParser.CalcLength(50.0, "%"), Browser.CssParser.CalcLength(1.5, "rem"))

    let calcMaxFor _ =
        Browser.CssParser.CalcMax [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]

    let calcClampFor _ =
        Browser.CssParser.CalcClamp(
            Browser.CssParser.CalcLength(8.0, "px"),
            Browser.CssParser.CalcSub(Browser.CssParser.CalcLength(50.0, "%"), Browser.CssParser.CalcLength(1.5, "rem")),
            Browser.CssParser.CalcMax [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")])

    let probe i =
        let ctx = contextFor i
        let scoreTyped value =
            match value with
            | Some (px, _) -> scaled px
            | None -> -97L
        match probeName with
        | "length-px" -> scoreOption (Browser.Units.lengthToPixels ctx (5.0 + float (i % 9)) "px")
        | "length-em" -> scoreOption (Browser.Units.lengthToPixels ctx 2.0 "em")
        | "length-rem" -> scoreOption (Browser.Units.lengthToPixels ctx 1.25 "rem")
        | "length-percent" -> scoreOption (Browser.Units.lengthToPixels ctx 50.0 "%")
        | "length-vw" -> scoreOption (Browser.Units.lengthToPixels ctx 10.0 "vw")
        | "length-vh" -> scoreOption (Browser.Units.lengthToPixels ctx 10.0 "vh")
        | "eval-calc" -> scoreOption (Browser.Units.evalCalc ctx (calcFor i))
        | "eval-calc-base-length" -> scoreOption (Browser.Units.evalCalc ctx (calcBaseLengthFor i))
        | "eval-calc-sub" -> scoreOption (Browser.Units.evalCalc ctx (calcSubFor i))
        | "eval-calc-max" -> scoreOption (Browser.Units.evalCalc ctx (calcMaxFor i))
        | "eval-calc-max-internals" ->
            let args = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let values = args |> List.choose (Browser.Units.evalCalcTyped ctx)
            let propertyLength = int64 values.Length
            let sameKind =
                match values with
                | (_, k0) :: _ when values |> List.forall (fun (_, k) -> k = k0) -> 1L
                | _ -> 0L
            let maxValue =
                match values with
                | [] -> -97L
                | _ -> scaled (values |> List.map fst |> List.max)
            propertyLength * 100000000L + sameKind * 10000L + maxValue
        | "eval-calc-max-arg0" -> scoreOption (Browser.Units.evalCalc ctx (Browser.CssParser.CalcLength(32.0, "px")))
        | "eval-calc-max-arg1" -> scoreOption (Browser.Units.evalCalc ctx (Browser.CssParser.CalcLength(12.0, "vw")))
        | "choose-const-direct" ->
            let chooseConst _ctx _expr = Some 1L
            match chooseConst ctx (Browser.CssParser.CalcLength(32.0, "px")) with
            | Some value -> value
            | None -> -97L
        | "partial-choose-const-length" ->
            let chooseConst _ctx _expr = Some 1L
            let args = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let values = args |> List.choose (chooseConst ctx)
            int64 values.Length
        | "bound-partial-choose-const-length" ->
            let chooseConst _ctx _expr = Some 1L
            let f = chooseConst ctx
            let args = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let values = args |> List.choose f
            int64 values.Length
        | "bound-partial-choose-const-manual-loop" ->
            let chooseConst _ctx _expr = Some 1L
            let f = chooseConst ctx
            let mutable rest = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let mutable count = 0L
            while not rest.IsEmpty do
                match f rest.Head with
                | Some _ -> count <- count + 1L
                | None -> ()
                rest <- rest.Tail
            count
        | "eval-calc-typed-direct-arg0" ->
            scoreTyped (Browser.Units.evalCalcTyped ctx (Browser.CssParser.CalcLength(32.0, "px")))
        | "eval-calc-typed-direct-arg1" ->
            scoreTyped (Browser.Units.evalCalcTyped ctx (Browser.CssParser.CalcLength(12.0, "vw")))
        | "eval-calc-typed-partial-arg0" ->
            let f = Browser.Units.evalCalcTyped ctx
            scoreTyped (f (Browser.CssParser.CalcLength(32.0, "px")))
        | "eval-calc-typed-apply-local" ->
            let apply f value = f value
            scoreTyped (apply (Browser.Units.evalCalcTyped ctx) (Browser.CssParser.CalcLength(32.0, "px")))
        | "eval-calc-max-choose-lambda-length" ->
            let args = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let values = args |> List.choose (fun expr -> Browser.Units.evalCalcTyped ctx expr)
            int64 values.Length
        | "eval-calc-max-choose-length" ->
            let args = [Browser.CssParser.CalcLength(32.0, "px"); Browser.CssParser.CalcLength(12.0, "vw")]
            let values = args |> List.choose (Browser.Units.evalCalcTyped ctx)
            int64 values.Length
        | "option-choose-length" ->
            let values = [Some 1L; Some 2L] |> List.choose id
            int64 values.Length
        | "eval-calc-clamp" -> scoreOption (Browser.Units.evalCalc ctx (calcClampFor i))
        | "resolve-length" -> scaled (Browser.Units.resolveOr ctx (Browser.CssParser.Length(42.0, "px")) -1.0)
        | "resolve-auto" -> scaled (Browser.Units.resolveOr ctx (Browser.CssParser.Keyword "auto") 7.0)
        | other -> failwithf "Unknown units probe '%s'" other

    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + probe i
        i <- i + 1
    checksum

let private benchmarkDotnetLayoutComponent componentName iterations =
    let run =
        match componentName with
        | "boxmodel" -> boxModelChecksum
        | "units" -> unitsChecksum
        | "units-length-px" -> unitsProbeChecksum "length-px"
        | "units-length-em" -> unitsProbeChecksum "length-em"
        | "units-length-rem" -> unitsProbeChecksum "length-rem"
        | "units-length-percent" -> unitsProbeChecksum "length-percent"
        | "units-length-vw" -> unitsProbeChecksum "length-vw"
        | "units-length-vh" -> unitsProbeChecksum "length-vh"
        | "units-eval-calc" -> unitsProbeChecksum "eval-calc"
        | "units-eval-calc-base-length" -> unitsProbeChecksum "eval-calc-base-length"
        | "units-eval-calc-sub" -> unitsProbeChecksum "eval-calc-sub"
        | "units-eval-calc-max" -> unitsProbeChecksum "eval-calc-max"
        | "units-eval-calc-max-internals" -> unitsProbeChecksum "eval-calc-max-internals"
        | "units-eval-calc-max-arg0" -> unitsProbeChecksum "eval-calc-max-arg0"
        | "units-eval-calc-max-arg1" -> unitsProbeChecksum "eval-calc-max-arg1"
        | "units-choose-const-direct" -> unitsProbeChecksum "choose-const-direct"
        | "units-partial-choose-const-length" -> unitsProbeChecksum "partial-choose-const-length"
        | "units-bound-partial-choose-const-length" -> unitsProbeChecksum "bound-partial-choose-const-length"
        | "units-bound-partial-choose-const-manual-loop" -> unitsProbeChecksum "bound-partial-choose-const-manual-loop"
        | "units-eval-calc-typed-direct-arg0" -> unitsProbeChecksum "eval-calc-typed-direct-arg0"
        | "units-eval-calc-typed-direct-arg1" -> unitsProbeChecksum "eval-calc-typed-direct-arg1"
        | "units-eval-calc-typed-partial-arg0" -> unitsProbeChecksum "eval-calc-typed-partial-arg0"
        | "units-eval-calc-typed-apply-local" -> unitsProbeChecksum "eval-calc-typed-apply-local"
        | "units-eval-calc-max-choose-lambda-length" -> unitsProbeChecksum "eval-calc-max-choose-lambda-length"
        | "units-eval-calc-max-choose-length" -> unitsProbeChecksum "eval-calc-max-choose-length"
        | "units-option-choose-length" -> unitsProbeChecksum "option-choose-length"
        | "units-eval-calc-clamp" -> unitsProbeChecksum "eval-calc-clamp"
        | "units-resolve-length" -> unitsProbeChecksum "resolve-length"
        | "units-resolve-auto" -> unitsProbeChecksum "resolve-auto"
        | "cascade-value-style" -> Browser.FSharpCascadeValueStyleBench.cascadeValueStyleBench
        | "cascade-resolve-no-progress" -> Browser.FSharpCascadeValueStyleBench.cascadeResolveNoProgressBench
        | "cascade-value-style-group" -> Browser.FSharpCascadeValueStyleBench.cascadeValueStyleGroupBench
        | "textlayout" -> Browser.FSharpTextLayoutBench.textLayoutBench
        | "textlayout-score-word" -> Browser.FSharpTextLayoutBench.textLayoutScoreWordBench
        | "textlayout-score-line" -> Browser.FSharpTextLayoutBench.textLayoutScoreLineBench
        | "textlayout-transform" -> Browser.FSharpTextLayoutBench.textLayoutTransformBench
        | "textlayout-parser" -> Browser.FSharpTextLayoutBench.textLayoutParserBench
        | "textlayout-breakwords" -> Browser.FSharpTextLayoutBench.textLayoutBreakWordsBench
        | "textlayout-wrap-before-newline" -> Browser.FSharpTextLayoutBench.textLayoutWrapBeforeNewlineBench
        | "textlayout-wrap-before-newline-word-count-code" -> Browser.FSharpTextLayoutBench.textLayoutWrapBeforeNewlineWordCountCodeBench
        | "textlayout-html-like" -> Browser.FSharpTextLayoutBench.textLayoutHtmlLikeBench
        | "textlayout-html-like-word-count-code" -> Browser.FSharpTextLayoutBench.textLayoutHtmlLikeWordCountCodeBench
        | "textlayout-option-equality" -> Browser.FSharpTextLayoutBench.textLayoutOptionEqualityBench
        | "textlayout-broken-segments0" -> Browser.FSharpTextLayoutBench.textLayoutBrokenSegments0Bench
        | "textlayout-broken-segments0-count" -> Browser.FSharpTextLayoutBench.textLayoutBrokenSegments0CountBench
        | "textlayout-breakwords-lines0-count" -> Browser.FSharpTextLayoutBench.textLayoutBreakWordsLines0CountBench
        | "textlayout-case0" -> Browser.FSharpTextLayoutBench.textLayoutCase0Bench
        | "textlayout-case1" -> Browser.FSharpTextLayoutBench.textLayoutCase1Bench
        | "textlayout-case2" -> Browser.FSharpTextLayoutBench.textLayoutCase2Bench
        | "textlayout-case3" -> Browser.FSharpTextLayoutBench.textLayoutCase3Bench
        | "textlayout-segments0" -> Browser.FSharpTextLayoutBench.textLayoutSegments0Bench
        | "textlayout-segments0-count" -> Browser.FSharpTextLayoutBench.textLayoutSegments0CountBench
        | "textlayout-legacy0" -> Browser.FSharpTextLayoutBench.textLayoutLegacy0Bench
        | "textlayout-legacy0-count" -> Browser.FSharpTextLayoutBench.textLayoutLegacy0CountBench
        | "textlayout-spacewidth0" -> Browser.FSharpTextLayoutBench.textLayoutSpaceWidth0Bench
        | "textlayout-spacewidth-param0" -> Browser.FSharpTextLayoutBench.textLayoutSpaceWidthParam0Bench
        | "textengine-range" -> Text.FSharpTextEngineBench.textEngineRangeBench
        | "textengine-metrics" -> Text.FSharpTextEngineBench.textEngineMetricsBench
        | "textengine-full-stack-smoke" -> Text.FSharpTextEngineBench.textEngineFullStackSmokeBench
        | "textengine-full-stack-smoke-prefix7" -> Text.FSharpTextEngineBench.textEngineFullStackSmokePrefix7Bench
        | "textengine-full-stack-smoke-prefix8" -> Text.FSharpTextEngineBench.textEngineFullStackSmokePrefix8Bench
        | "textengine-full-stack-smoke-prefix8-const-prefix" -> Text.FSharpTextEngineBench.textEngineFullStackSmokePrefix8ConstPrefixBench
        | "textengine-full-stack-smoke-run-detail-at8" -> Text.FSharpTextEngineBench.textEngineFullStackSmokeRunDetailAt8Bench
        | "textengine-full-stack-smoke-run-detail-mod-at8" -> Text.FSharpTextEngineBench.textEngineFullStackSmokeRunDetailModAt8Bench
        | "textengine-full-stack-smoke-prefix-check" -> Text.FSharpTextEngineBench.textEngineFullStackSmokePrefixCheckBench
        | "textengine-clear-caches-probe" -> Text.FSharpTextEngineBench.textEngineClearCachesProbeBench
        | "textengine-font-metrics-probe" -> Text.FSharpTextEngineBench.textEngineFontMetricsProbeBench
        | "shaper-shape-ascii" -> Text.FSharpTextEngineBench.shaperShapeAsciiBench
        | "shaper-parse-tiny-truetype-smoke" -> Text.FSharpShaperPublicBench.shaperParseTinyTrueTypeSmokeBench
        | "shaper-parse-tiny-truetype-detail" -> Text.FSharpShaperPublicBench.shaperParseTinyTrueTypeDetailBench
        | "shaper-parse-tiny-truetype-smoke-failures" -> Text.FSharpShaperPublicBench.shaperParseTinyTrueTypeSmokeFailuresBench
        | "shaper-parse-tiny-truetype-smoke-failure-mask" -> Text.FSharpShaperPublicBench.shaperParseTinyTrueTypeSmokeFailureMaskBench
        | "shaper-loose-parse-tiny-truetype-smoke" -> Text.FSharpShaperLooseBench.shaperLooseParseTinyTrueTypeSmokeBench
        | "shaper-loose-parse-tiny-truetype-smoke-failures" -> Text.FSharpShaperLooseBench.shaperLooseParseTinyTrueTypeSmokeFailuresBench
        | "shaper-loose-api-probe" -> Text.FSharpShaperLooseBench.shaperLooseApiProbeBench
        | "textengine-shape-ascii" -> Text.FSharpTextEngineBench.textEngineShapeAsciiBench
        | "textengine-shape-only-ascii" -> Text.FSharpTextEngineBench.textEngineShapeOnlyAsciiBench
        | "textengine-measure-ascii" -> Text.FSharpTextEngineBench.textEngineMeasureAsciiBench
        | "textengine-float-scale-probe" -> Text.FSharpTextEngineBench.textEngineFloatScaleProbeBench
        | "textengine-shape-ascii-last-score" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastScoreBench
        | "textengine-shape-ascii-last-run-score" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastRunScoreBench
        | "textengine-shape-ascii-last-total" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastTotalBench
        | "textengine-shape-ascii-last-prefix-checksum" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastPrefixChecksumBench
        | "textengine-shape-ascii-last-glyph5-xadv" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyph5XAdvBench
        | "textengine-shape-ascii-last-glyph5-x" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyph5XBench
        | "textengine-shape-ascii-last-glyph-xadv-first3" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyphXAdvFirst3Bench
        | "textengine-shape-ascii-last-glyph-xadv-last3" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyphXAdvLast3Bench
        | "textengine-shape-ascii-last-glyph-x-first3" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyphXFirst3Bench
        | "textengine-shape-ascii-last-glyph-x-last3" -> Text.FSharpTextEngineBench.textEngineShapeAsciiLastGlyphXLast3Bench
        | "textengine-shape-mixed-bidi" -> Text.FSharpTextEngineBench.textEngineShapeMixedBidiBench
        | "textengine-mixed-bidi-summary" -> Text.FSharpTextEngineBench.textEngineMixedBidiSummaryBench
        | "textengine-mixed-bidi-header" -> Text.FSharpTextEngineBench.textEngineMixedBidiHeaderBench
        | "textengine-list-length-probe" -> Text.FSharpTextEngineBench.textEngineListLengthProbeBench
        | "textengine-mixed-bidi-run-count-length" -> Text.FSharpTextEngineBench.textEngineMixedBidiRunCountLengthProbeBench
        | "textengine-mixed-bidi-run-count-manual" -> Text.FSharpTextEngineBench.textEngineMixedBidiRunCountManualProbeBench
        | "textengine-mixed-bidi-total" -> Text.FSharpTextEngineBench.textEngineMixedBidiTotalProbeBench
        | "textengine-mixed-bidi-prefix" -> Text.FSharpTextEngineBench.textEngineMixedBidiPrefixBench
        | "textengine-mixed-bidi-prefix-at" -> Text.FSharpTextEngineBench.textEngineMixedBidiPrefixAtBench
        | "textengine-mixed-bidi-prefix-first4" -> Text.FSharpTextEngineBench.textEngineMixedBidiPrefixFirst4Bench
        | "textengine-float-array-max-probe" -> Text.FSharpTextEngineBench.textEngineFloatArrayMaxProbeBench
        | "textengine-float-record-probe" -> Text.FSharpTextEngineBench.textEngineFloatRecordProbeBench
        | "textengine-positioned-glyph-float-probe" -> Text.FSharpTextEngineBench.textEnginePositionedGlyphFloatProbeBench
        | "textengine-float-accum-probe" -> Text.FSharpTextEngineBench.textEngineFloatAccumProbeBench
        | "textengine-float-accum-loop-probe" -> Text.FSharpTextEngineBench.textEngineFloatAccumLoopProbeBench
        | "textengine-synthetic-prefix-first4" -> Text.FSharpTextEngineBench.textEngineSyntheticPrefixFirst4Bench
        | "textengine-mixed-bidi-prefix-first-bad" -> Text.FSharpTextEngineBench.textEngineMixedBidiPrefixFirstBadBench
        | "textengine-mixed-bidi-run-detail" -> Text.FSharpTextEngineBench.textEngineMixedBidiRunDetailBench
        | "textengine-mixed-bidi-run-detail-after-warm" -> Text.FSharpTextEngineBench.textEngineMixedBidiRunDetailAfterWarmBench
        | "textengine-mixed-bidi-run-detail-after-full-warm-clear-shaper" -> Text.FSharpTextEngineBench.textEngineMixedBidiRunDetailAfterFullWarmClearShaperBench
        | "textengine-mixed-bidi-clusters" -> Text.FSharpTextEngineBench.textEngineMixedBidiClustersBench
        | "textengine-shaper-rtl-clusters" -> Text.FSharpTextEngineBench.textEngineShaperRtlClustersBench
        | "textengine-shaper-ltr-mixed-total" -> Text.FSharpTextEngineBench.textEngineShaperLtrMixedTotalBench
        | "textengine-shaper-digits-total" -> Text.FSharpTextEngineBench.textEngineShaperDigitsTotalBench
        | "textengine-shaper-rtl-mixed-total" -> Text.FSharpTextEngineBench.textEngineShaperRtlMixedTotalBench
        | "textengine-shaper-hebrew-ltr-mixed-total" -> Text.FSharpTextEngineBench.textEngineShaperHebrewLtrMixedTotalBench
        | "textengine-shaper-space-total" -> Text.FSharpTextEngineBench.textEngineShaperSpaceTotalBench
        | "textengine-shaper-hebrew-single-total" -> Text.FSharpTextEngineBench.textEngineShaperHebrewSingleTotalBench
        | "textengine-shaper-space-hebrew-total" -> Text.FSharpTextEngineBench.textEngineShaperSpaceHebrewTotalBench
        | "textengine-fsharp-constructs-probe" -> Text.FSharpTextEngineBench.textEngineFSharpConstructsProbeBench
        | "textengine-shaper-script-probe" -> Text.FSharpTextEngineBench.textEngineShaperScriptProbeBench
        | "textengine-shaper-script-scalar-probe" -> Text.FSharpTextEngineBench.textEngineShaperScriptScalarProbeBench
        | "textengine-unicode-ccc-probe" -> Text.FSharpTextEngineBench.textEngineUnicodeCccProbeBench
        | "textengine-unicode-decomposition-probe" -> Text.FSharpTextEngineBench.textEngineUnicodeDecompositionProbeBench
        | "textengine-unicode-public-api-probe" -> Text.FSharpTextEngineBench.textEngineUnicodePublicApiProbeBench
        | "textengine-unicode-public-api-group-probe" -> Text.FSharpTextEngineBench.textEngineUnicodePublicApiGroupProbeBench
        | "textengine-unicode-public-api-scalar-probe" -> Text.FSharpTextEngineBench.textEngineUnicodePublicApiScalarProbeBench
        | "textengine-unicode-mini-conformance" -> Text.FSharpTextEngineBench.textEngineUnicodeMiniConformanceBench
        | "textengine-unicode-mini-conformance-failures" -> Text.FSharpTextEngineBench.textEngineUnicodeMiniConformanceFailuresBench
        | "textengine-bidi-class-probe" -> Text.FSharpTextEngineBench.textEngineBidiClassProbeBench
        | "textengine-bidi-public-helpers-probe" -> Text.FSharpTextEngineBench.textEngineBidiPublicHelpersProbeBench
        | "textengine-bidi-mini-conformance" -> Text.FSharpTextEngineBench.textEngineBidiMiniConformanceBench
        | "textengine-bidi-mini-conformance-failures" -> Text.FSharpTextEngineBench.textEngineBidiMiniConformanceFailuresBench
        | "textengine-bidi-ucd-sample-conformance" -> Text.FSharpTextEngineBench.textEngineBidiUcdSampleConformanceBench
        | "textengine-bidi-ucd-sample-conformance-failures" -> Text.FSharpTextEngineBench.textEngineBidiUcdSampleConformanceFailuresBench
        | "textengine-bidi-ucd-sample-first-failure" -> Text.FSharpTextEngineBench.textEngineBidiUcdSampleFirstFailureBench
        | "textengine-bidi-ucd-sample-case1-detail" -> Text.FSharpTextEngineBench.textEngineBidiUcdSampleCase1DetailBench
        | "textengine-string-probe" -> Text.FSharpTextEngineBench.textEngineStringProbeBench
        | "textengine-decode-probe" -> Text.FSharpTextEngineBench.textEngineDecodeProbeBench
        | "textengine-resolve-levels-probe" -> Text.FSharpTextEngineBench.textEngineResolveLevelsProbeBench
        | "textengine-resolve-levels-detail" -> Text.FSharpTextEngineBench.textEngineResolveLevelsDetailBench
        | "textengine-neutral-class-detail" -> Text.FSharpTextEngineBench.textEngineNeutralClassDetailBench
        | "textengine-mutable-class-field-probe" -> Text.FSharpTextEngineBench.textEngineMutableClassFieldProbeBench
        | "textengine-sequence-indices-detail" -> Text.FSharpTextEngineBench.textEngineSequenceIndicesDetailBench
        | "textengine-sequence-indices-packed" -> Text.FSharpTextEngineBench.textEngineSequenceIndicesPackedBench
        | "textengine-bidi-paragraph-probe" -> Text.FSharpTextEngineBench.textEngineBidiParagraphProbeBench
        | "textengine-bidi-raw-probe" -> Text.FSharpTextEngineBench.textEngineBidiRawProbeBench
        | "textengine-reorder-line-synthetic" -> Text.FSharpTextEngineBench.textEngineReorderLineSyntheticBench
        | "textengine-downto-array-loop-probe" -> Text.FSharpTextEngineBench.textEngineDowntoArrayLoopProbeBench
        | "textengine-bidi-visual-runs-probe" -> Text.FSharpTextEngineBench.textEngineBidiVisualRunsProbeBench
        | "textengine-visual-runs-packed" -> Text.FSharpTextEngineBench.textEngineVisualRunsPackedBench
        | "textengine-visual-run-headers-packed" -> Text.FSharpTextEngineBench.textEngineVisualRunHeadersPackedBench
        | "textengine-resolve-core-raw-probe" -> Text.FSharpTextEngineBench.textEngineResolveCoreRawProbeBench
        | "textengine-synthetic-visual-runs-headers" -> Text.FSharpTextEngineBench.textEngineSyntheticVisualRunsHeadersBench
        | "textengine-visual-run-header-at" -> Text.FSharpTextEngineBench.textEngineVisualRunHeaderAtBench
        | "textengine-ascii-cache-scaled-score" -> Text.FSharpTextEngineBench.textEngineAsciiCacheScaledScoreBench
        | "textengine-ascii-cache-scaled-total" -> Text.FSharpTextEngineBench.textEngineAsciiCacheScaledTotalBench
        | "textengine-ascii-cache-scaled-measured" -> Text.FSharpTextEngineBench.textEngineAsciiCacheScaledMeasuredBench
        | "textengine-ascii-cache-scaled-prefix6" -> Text.FSharpTextEngineBench.textEngineAsciiCacheScaledPrefix6Bench
        | "bidi-loose-first-codepoints" -> Text.FSharpBidiLooseBench.bidiLooseFirstCodepointsBench
        | "bidi-loose-first-classes-packed" -> Text.FSharpBidiLooseBench.bidiLooseFirstClassesPackedBench
        | "bidi-loose-first-levels-packed" -> Text.FSharpBidiLooseBench.bidiLooseFirstLevelsPackedBench
        | "bidi-loose-first-reorder-packed" -> Text.FSharpBidiLooseBench.bidiLooseFirstReorderPackedBench
        | "bidi-loose-first-force-rtl-levels-packed" -> Text.FSharpBidiLooseBench.bidiLooseFirstForceRtlLevelsPackedBench
        | "bidi-loose-first-force-rtl-reorder-packed" -> Text.FSharpBidiLooseBench.bidiLooseFirstForceRtlReorderPackedBench
        | "bidi-loose-first-levels-checksum" -> Text.FSharpBidiLooseBench.bidiLooseFirstLevelsChecksumBench
        | "bidi-loose-first-reorder-checksum" -> Text.FSharpBidiLooseBench.bidiLooseFirstReorderChecksumBench
        | "bidi-loose-first-force-rtl-levels-checksum" -> Text.FSharpBidiLooseBench.bidiLooseFirstForceRtlLevelsChecksumBench
        | "bidi-loose-first-force-rtl-reorder-checksum" -> Text.FSharpBidiLooseBench.bidiLooseFirstForceRtlReorderChecksumBench
        | "bidi-loose-first-result-before-after-forced" -> Text.FSharpBidiLooseBench.bidiLooseFirstResultBeforeAfterForcedBench
        | "bidi-loose-first-result-before-after-paragraph" -> Text.FSharpBidiLooseBench.bidiLooseFirstResultBeforeAfterParagraphBench
        | "bidi-loose-first-result-before-after-reorder-string" -> Text.FSharpBidiLooseBench.bidiLooseFirstResultBeforeAfterReorderStringBench
        | "bidi-loose-resolve-probe" -> Text.FSharpBidiLooseBench.bidiLooseResolveProbeBench
        | "bidi-loose-resolve-first-step" -> Text.FSharpBidiLooseBench.bidiLooseResolveFirstStepBench
        | "bidi-loose-reorder-string-probe" -> Text.FSharpBidiLooseBench.bidiLooseReorderStringProbeBench
        | "bidi-loose-paragraph-probe" -> Text.FSharpBidiLooseBench.bidiLooseParagraphProbeBench
        | "bidi-loose-api-probe" -> Text.FSharpBidiLooseBench.bidiLooseApiProbeBench
        | "opentype-cmap-format12" -> Text.FSharpOpenTypeCoreBench.openTypeCmapFormat12Bench
        | "opentype-cmap-format12-header" -> Text.FSharpOpenTypeCoreBench.openTypeCmapFormat12HeaderBench
        | "opentype-cmap-format12-pairs" -> Text.FSharpOpenTypeCoreBench.openTypeCmapFormat12PairsProbeBench
        | "opentype-cmap-format12-direct" -> Text.FSharpOpenTypeCoreBench.openTypeCmapFormat12DirectProbeBench
        | "opentype-tables-core" -> Text.FSharpOpenTypeCoreBench.openTypeTablesCoreBench
        | "opentype-tables-directory" -> Text.FSharpOpenTypeCoreBench.openTypeTablesDirectoryProbeBench
        | "opentype-tables-metrics" -> Text.FSharpOpenTypeCoreBench.openTypeTablesMetricsProbeBench
        | "opentype-tables-name-os2-post" -> Text.FSharpOpenTypeCoreBench.openTypeTablesNameOs2PostProbeBench
        | "opentype-tables-kern-vertical" -> Text.FSharpOpenTypeCoreBench.openTypeTablesKernVerticalProbeBench
        | "opentype-float-sentinel-compare" -> Text.FSharpOpenTypeCoreBench.openTypeFloatSentinelCompareProbeBench
        | "opentype-direct-path-bbox-packed" -> Text.FSharpOpenTypeCoreBench.openTypeDirectPathBBoxPackedProbeBench
        | "opentype-variation-normalize" -> Text.FSharpOpenTypeCoreBench.openTypeVariationNormalizeBench
        | "opentype-variation-normalize-details" -> Text.FSharpOpenTypeCoreBench.openTypeVariationNormalizeDetailsBench
        | "opentype-variation-normalize-raw-wdth" -> Text.FSharpOpenTypeCoreBench.openTypeVariationNormalizeRawWdthBench
        | "opentype-variation-fvar-wdth-raw" -> Text.FSharpOpenTypeCoreBench.openTypeVariationFvarWdthRawBench
        | "opentype-variation-fvar-wdth-axis" -> Text.FSharpOpenTypeCoreBench.openTypeVariationFvarWdthAxisBench
        | "opentype-variation-normalize-avar-wdth" -> Text.FSharpOpenTypeCoreBench.openTypeVariationNormalizeAvarWdthBench
        | "opentype-variation-normalize-full-wdth" -> Text.FSharpOpenTypeCoreBench.openTypeVariationNormalizeFullWdthBench
        | "opentype-variation-delta" -> Text.FSharpOpenTypeCoreBench.openTypeVariationDeltaBench
        | "opentype-color-tables-color0" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesColor0Bench
        | "opentype-color-tables-color1" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesColor1Bench
        | "opentype-color-tables-layer" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesLayerBench
        | "opentype-color-tables-layer-details" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesLayerDetailsBench
        | "opentype-color-tables-paint" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesPaintBench
        | "opentype-color-tables" -> Text.FSharpOpenTypeCoreBench.openTypeColorTablesBench
        | "opentype-woff-decode" -> Text.FSharpOpenTypeCoreBench.openTypeWoffDecodeBench
        | "opentype-simple-path-first-command-packed" -> Text.FSharpOpenTypeCoreBench.openTypeSimplePathFirstCommandPackedProbeBench
        | "opentype-simple-path-first-command-compare" -> Text.FSharpOpenTypeCoreBench.openTypeSimplePathFirstCommandCompareProbeBench
        | "opentype-glyf-outline-simple" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimpleProbeBench
        | "opentype-glyf-outline-simple-parsed-bbox" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxProbeBench
        | "opentype-glyf-outline-simple-parsed-bbox-outline" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxOutlineProbeBench
        | "opentype-glyf-outline-simple-path" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimplePathProbeBench
        | "opentype-glyf-outline-simple-path-bbox" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxProbeBench
        | "opentype-glyf-outline-simple-path-bbox-packed" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxPackedProbeBench
        | "opentype-glyf-outline-compound" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineCompoundProbeBench
        | "opentype-glyf-outline-compound-path" -> Text.FSharpOpenTypeCoreBench.openTypeGlyfOutlineCompoundPathProbeBench
        | "opentype-font-load-tiny-truetype" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadTinyTrueTypeBench
        | "opentype-font-load-tiny-header" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadTinyHeaderProbeBench
        | "opentype-font-load-sfnt-core-tiny-header" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderBench
        | "opentype-font-load-sfnt-core-tiny-truetype" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyTrueTypeBench
        | "opentype-cff-charstring-stack" -> Text.FSharpOpenTypeCharStringBench.openTypeCffCharStringStackBench
        | "opentype-cff2-region-scalar-probe" -> Text.FSharpOpenTypeCharStringBench.openTypeCff2RegionScalarProbeBench
        | "opentype-cff2-blend-path-length" -> Text.FSharpOpenTypeCharStringBench.openTypeCff2BlendPathLengthBench
        | "opentype-cff2-blend-first-move-x" -> Text.FSharpOpenTypeCharStringBench.openTypeCff2BlendFirstMoveXBench
        | "opentype-cff2-blend-first-move-y" -> Text.FSharpOpenTypeCharStringBench.openTypeCff2BlendFirstMoveYBench
        | "opentype-cff2-blend-stack" -> Text.FSharpOpenTypeCharStringBench.openTypeCff2BlendStackBench
        | "opentype-full-smoke" -> Text.FSharpOpenTypeCharStringBench.openTypeFullSmokeBench
        | "opentype-smoke-core-a" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreABench
        | "opentype-smoke-core-a1" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreA1Bench
        | "opentype-smoke-core-a2" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreA2Bench
        | "opentype-smoke-core-a3" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreA3Bench
        | "opentype-smoke-core-b" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreBBench
        | "opentype-smoke-core-c" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreCBench
        | "opentype-smoke-core-d" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreDBench
        | "opentype-smoke-core-e" -> Text.FSharpOpenTypeCharStringBench.openTypeSmokeCoreEBench
        | "opentype-tiny-font-directory-pack" -> Text.FSharpOpenTypeCoreBench.openTypeTinyFontDirectoryPackBench
        | "opentype-simple-glyph-bytes-length" -> Text.FSharpOpenTypeCoreBench.openTypeSimpleGlyphBytesLengthBench
        | "opentype-tiny-font-data-length" -> Text.FSharpOpenTypeCoreBench.openTypeTinyFontDataLengthBench
        | "opentype-tiny-font-byte-at" -> Text.FSharpOpenTypeCoreBench.openTypeTinyFontByteAtBench
        | "opentype-font-load-sfnt-core-tiny-header-pack" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderPackBench
        | "opentype-font-load-sfnt-core-tiny-field" -> Text.FSharpOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench
        | "opentype-binary-reader" -> Text.FSharpOpenTypeCoreBench.openTypeBinaryReaderBench
        | "opentype-byte-array-index-sum" -> Text.FSharpOpenTypeCoreBench.openTypeByteArrayIndexSumBench
        | "opentype-byte-array-u16" -> Text.FSharpOpenTypeCoreBench.openTypeByteArrayU16Bench
        | "opentype-binary-reader-u16-only" -> Text.FSharpOpenTypeCoreBench.openTypeBinaryReaderU16OnlyBench
        | "opentype-binary-reader-dynamic-u16-only" -> Text.FSharpOpenTypeCoreBench.openTypeBinaryReaderDynamicU16OnlyBench
        | "opentype-binary-reader-tag-only" -> Text.FSharpOpenTypeCoreBench.openTypeBinaryReaderTagOnlyBench
        | "html-textlayout" -> Browser.FSharpHtmlTextLayoutBench.htmlTextLayoutBench
        | "html-dom-shape" -> Browser.FSharpHtmlTextLayoutBench.htmlDomShapeBench
        | "html-textsegments" -> Browser.FSharpHtmlTextLayoutBench.htmlTextSegmentsBench
        | "html-textsegments-ordered" -> Browser.FSharpHtmlTextLayoutBench.htmlTextSegmentsOrderedBench
        | "html-textsegment-newline-bits" -> Browser.FSharpHtmlTextLayoutBench.htmlTextSegmentNewlineBitsBench
        | "html-measuredsegments" -> Browser.FSharpHtmlTextLayoutBench.htmlMeasuredSegmentsBench
        | "html-measuredsegment-newline-bits" -> Browser.FSharpHtmlTextLayoutBench.htmlMeasuredSegmentNewlineBitsBench
        | "html-lines" -> Browser.FSharpHtmlTextLayoutBench.htmlLinesBench
        | "html-line-count" -> Browser.FSharpHtmlTextLayoutBench.htmlLineCountBench
        | "html-line-metrics" -> Browser.FSharpHtmlTextLayoutBench.htmlLineMetricsBench
        | "html-line-words" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordsBench
        | "html-line-widths" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWidthsBench
        | "html-line-heights" -> Browser.FSharpHtmlTextLayoutBench.htmlLineHeightsBench
        | "html-line-heights-weighted" -> Browser.FSharpHtmlTextLayoutBench.htmlLineHeightsWeightedBench
        | "html-line-height-code" -> Browser.FSharpHtmlTextLayoutBench.htmlLineHeightCodeBench
        | "html-line-word-count-code" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordCountCodeBench
        | "html-line-width-code" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWidthCodeBench
        | "html-line-ys" -> Browser.FSharpHtmlTextLayoutBench.htmlLineYsBench
        | "html-line-word-positions" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordPositionsBench
        | "html-line2-details" -> Browser.FSharpHtmlTextLayoutBench.htmlLine2DetailsBench
        | "html-line-word-positions-weighted" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordPositionsWeightedBench
        | "html-line-word-positions-weighted2" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordPositionsWeighted2Bench
        | "html-line-word-counts" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordCountsBench
        | "html-line-word-texts" -> Browser.FSharpHtmlTextLayoutBench.htmlLineWordTextsBench
        | "direct-mutable-dom-tree-summary" -> Browser.FSharpDirectDomBench.directMutableDomTreeSummaryBench
        | "direct-mutable-dom-list-length" -> Browser.FSharpDirectDomBench.directMutableDomListLengthBench
        | "direct-mutable-dom-append-child" -> Browser.FSharpDirectDomBench.directMutableDomAppendChildBench
        | "direct-mutable-dom-append-wrapper" -> Browser.FSharpDirectDomBench.directMutableDomAppendWrapperBench
        | "direct-inline-style-size" -> Browser.FSharpDirectStyleBench.directInlineStyleSizeBench
        | "direct-inline-style-height-clamp" -> Browser.FSharpDirectStyleBench.directInlineStyleHeightClampBench
        | "direct-style-cache-defaults-set" -> Browser.FSharpDirectStyleBench.directStyleCacheDefaultsSetBench
        | "direct-style-cache-defaults-get-after-set" -> Browser.FSharpDirectStyleBench.directStyleCacheDefaultsGetAfterSetBench
        | "direct-block-root-geometry" -> Browser.FSharpDirectLayoutBench.directBlockRootGeometryBench
        | "direct-block-root-child-count" -> Browser.FSharpDirectLayoutBench.directBlockRootChildCountBench
        | "direct-block-root-first-child-geometry" -> Browser.FSharpDirectLayoutBench.directBlockRootFirstChildGeometryBench
        | "direct-block-root-second-child-geometry" -> Browser.FSharpDirectLayoutBench.directBlockRootSecondChildGeometryBench
        | "direct-block-tree-summary" -> Browser.FSharpDirectLayoutBench.directBlockTreeSummaryBench
        | "direct-block-vertical-metrics" -> Browser.FSharpDirectLayoutBench.directBlockVerticalMetricsBench
        | "direct-block-vertical-metrics-no-style-cache" -> Browser.FSharpDirectLayoutBench.directBlockVerticalMetricsNoStyleCacheBench
        | "direct-block-diagnostic-metrics" -> Browser.FSharpDirectLayoutBench.directBlockDiagnosticMetricsBench
        | "direct-block-vertical-parity-flags" -> Browser.FSharpDirectLayoutBench.directBlockVerticalParityFlagsBench
        | "direct-block-detailed-parity-flags" -> Browser.FSharpDirectLayoutBench.directBlockDetailedParityFlagsBench
        | "html-layout-dom" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomBench
        | "html-layout-dom-root" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootBench
        | "html-layout-dom-root-direct" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootDirectBench
        | "html-layout-dom-root-length-only" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootLengthOnlyBench
        | "html-layout-dom-parse-discard" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomParseDiscardBench
        | "html-layout-dom-root-case-only" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootCaseOnlyBench
        | "html-layout-dom-root-tag-length-only" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootTagLengthOnlyBench
        | "html-layout-dom-constructed-root-length-only" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomConstructedRootLengthOnlyBench
        | "html-layout-dom-root-list-presence" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomRootListPresenceBench
        | "html-layout-dom-attr-length" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomAttrLengthBench
        | "html-layout-dom-attr-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDomAttrCountBench
        | "html-layout-mutable-dom" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomBench
        | "html-layout-mutable-dom-root-only" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomRootOnlyBench
        | "html-layout-mutable-dom-root-id" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomRootIdBench
        | "html-layout-mutable-dom-root-child-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomRootChildCountBench
        | "html-layout-mutable-dom-root-kind" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomRootKindBench
        | "html-layout-mutable-dom-factory-next-id" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomFactoryNextIdBench
        | "html-layout-mutable-dom-create-element-ids" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomCreateElementIdsBench
        | "html-layout-mutable-dom-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomShapeBench
        | "html-layout-mutable-dom-first-grandchild-direct-childid-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomFirstGrandchildDirectChildIdPackBench
        | "html-layout-mutable-dom-attrs" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomAttrsBench
        | "html-layout-mutable-dom-styles" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMutableDomStylesBench
        | "html-layout-query" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryBench
        | "html-layout-query-first" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryFirstBench
        | "html-layout-query-all" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllBench
        | "html-layout-query-all-tile" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllTileBench
        | "html-layout-query-all-tile-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllTileCountBench
        | "html-layout-query-all-tile-id-sum" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllTileIdSumBench
        | "html-layout-query-all-tile-id-fold" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllTileIdFoldBench
        | "html-layout-query-all-grid-wide" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllGridWideBench
        | "html-layout-query-all-adjacent" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllAdjacentBench
        | "html-layout-query-all-nth" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryAllNthBench
        | "html-layout-query-tags" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryTagsBench
        | "html-layout-query-matches" -> Browser.FSharpHtmlLayoutBench.htmlLayoutQueryMatchesBench
        | "html-layout-css" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssBench
        | "html-layout-css-details" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDetailsBench
        | "html-layout-direct-matched-decl-value" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDirectMatchedDeclValueBench
        | "html-layout-direct-matched-decl-full" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDirectMatchedDeclFullBench
        | "html-layout-mapped-matched-decl-value" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMappedMatchedDeclValueBench
        | "html-layout-indexed-main-rule-decl-value" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedMainRuleDeclValueBench
        | "html-layout-indexed-main-rule-decl-value-after-resize-array" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedMainRuleDeclValueAfterResizeArrayBench
        | "html-layout-indexed-main-rule-decl-value-after-allocation" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedMainRuleDeclValueAfterAllocationBench
        | "html-layout-indexed-main-rule-decl-value-after-seq-collect" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedMainRuleDeclValueAfterSeqCollectBench
        | "html-layout-double-tryparse-360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDoubleTryParse360Bench
        | "html-layout-css-parse-value-360px" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseValue360PxBench
        | "html-layout-css-parse-value-1px" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseValueOnePxBench
        | "html-layout-css-parse-value-0" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseValueZeroBench
        | "html-layout-css-parse-value-border" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseValueBorderBench
        | "html-layout-css-parse-value-calc" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseValueCalcBench
        | "html-layout-css-tokenize-360px" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssTokenize360PxBench
        | "html-layout-css-serialize-360px" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssSerialize360PxBench
        | "html-layout-css-serialize-12px" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssSerialize12PxBench
        | "html-layout-css-direct-token-360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectToken360Bench
        | "html-layout-css-direct-serialized-dimension-360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectSerializedDimension360Bench
        | "html-layout-css-direct-parsed-component-360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponent360Bench
        | "html-layout-css-direct-parsed-component-value-360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValue360Bench
        | "html-layout-css-direct-parsed-component-value-calc" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueCalcBench
        | "html-layout-css-direct-parsed-component-value-linear-gradient" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueLinearGradientBench
        | "html-layout-css-split-gradient-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssSplitGradientPartsBench
        | "html-layout-css-split-radial-gradient-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssSplitRadialGradientPartsBench
        | "html-layout-css-parse-color-value-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseColorValueShapeBench
        | "html-layout-css-parse-radial-gradient-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseRadialGradientShapeBench
        | "html-layout-css-parse-radial-gradient-status-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseRadialGradientStatusShapeBench
        | "html-layout-css-parse-gradient-stops-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseGradientStopsShapeBench
        | "html-layout-css-parse-gradient-stop-color-count-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseGradientStopColorCountShapeBench
        | "html-layout-css-parse-radial-gradient-value-shape" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParseRadialGradientValueShapeBench
        | "html-layout-css-parsed-value-radial-gradient-string" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssParsedValueRadialGradientStringBench
        | "html-layout-css-direct-parsed-component-value-radial-percent-gradient" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueRadialPercentGradientBench
        | "html-layout-css-direct-parsed-component-value-radial-gradient" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueRadialGradientBench
        | "html-layout-css-direct-parsed-component-value-conic-gradient" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueConicGradientBench
        | "html-layout-css-direct-parsed-component-value-radial-conic-gradient" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueRadialConicGradientBench
        | "html-layout-css-direct-parsed-component-value-color-functions" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectParsedComponentValueColorFunctionsBench
        | "html-layout-css-direct-raw-number-preservation" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssDirectRawNumberPreservationBench
        | "html-layout-css-first-selector" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstSelectorBench
        | "html-layout-css-first-declaration-names" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationNamesBench
        | "html-layout-css-first-declaration-value-0" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationValue0Bench
        | "html-layout-css-first-declaration-value-1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationValue1Bench
        | "html-layout-css-first-declaration-value-2" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationValue2Bench
        | "html-layout-css-first-declaration-value-3" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationValue3Bench
        | "html-layout-css-first-declaration-value-4" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCssFirstDeclarationValue4Bench
        | "html-layout-indexed-stylesheet" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedStylesheetBench
        | "html-layout-indexed-stylesheet-keys" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedStylesheetKeysBench
        | "html-layout-indexed-stylesheet-rule-buckets" -> Browser.FSharpHtmlLayoutBench.htmlLayoutIndexedStylesheetRuleBucketsBench
        | "html-layout-root-element" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootElementBench
        | "html-layout-root-matched-decls" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootMatchedDeclsBench
        | "html-layout-root-computed-map" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootComputedMapBench
        | "html-layout-root-value-to-style-key-lookups-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootValueToStyleKeyLookupsB360Bench
        | "html-layout-root-value-to-style-subset-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootValueToStyleSubsetB360Bench
        | "html-layout-root-cascade-then-tiny-value-to-style-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootCascadeThenTinyValueToStyleB360Bench
        | "html-layout-tiny-value-to-style-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutTinyValueToStyleB360Bench
        | "html-layout-root-cascade-then-tiny-width-only-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootCascadeThenTinyWidthOnlyB360Bench
        | "html-layout-tiny-then-root-cascade-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutTinyThenRootCascadeB360Bench
        | "html-layout-root-cascade-twice-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootCascadeTwiceB360Bench
        | "html-layout-tiny-value-to-style-with-cascade-branch-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutTinyValueToStyleWithCascadeBranchB360Bench
        | "html-layout-root-cascade-with-tiny-style-branch-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootCascadeWithTinyStyleBranchB360Bench
        | "html-layout-shallow" -> Browser.FSharpHtmlLayoutBench.htmlLayoutShallowBench
        | "html-layout-shallow-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutShallowPartsBench
        | "html-layout-root-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootGeometryBench
        | "html-layout-root-geometry-components" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootGeometryComponentsBench
        | "html-layout-root-unoptimized-geometry-components" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootUnoptimizedGeometryComponentsBench
        | "html-layout-flow-geometry-components" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowGeometryComponentsBench
        | "html-layout-flow-children-summary" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowChildrenSummaryBench
        | "html-layout-flow-first-child-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowFirstChildGeometryBench
        | "html-layout-flow-second-child-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildGeometryBench
        | "html-layout-flow-second-child-child-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildChildCountBench
        | "html-layout-flow-second-child-first-grandchild-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildFirstGrandchildGeometryBench
        | "html-layout-flow-second-child-grandchild-summary" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildGrandchildSummaryBench
        | "html-layout-flow-second-child-first-grandchild-child-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildFirstGrandchildChildCountBench
        | "html-layout-flow-second-child-first-grandchild-first-child-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildFirstGrandchildFirstChildGeometryBench
        | "html-layout-flow-second-child-first-grandchild-second-child-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildFirstGrandchildSecondChildGeometryBench
        | "html-layout-flow-second-child-second-grandchild-geometry" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondChildSecondGrandchildGeometryBench
        | "html-layout-flow-then-abs-geometry-components" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowThenAbsGeometryComponentsBench
        | "html-layout-viewport-geometry-params" -> Browser.FSharpHtmlLayoutBench.htmlLayoutViewportGeometryParamsBench
        | "float-pipeline-minmax-probe" -> Browser.FSharpHtmlLayoutBench.floatPipelineMinMaxProbeBench
        | "block-auto-width-probe" -> Browser.FSharpHtmlLayoutBench.blockAutoWidthProbeBench
        | "style-defaults-margin-probe" -> Browser.FSharpHtmlLayoutBench.styleDefaultsMarginProbeBench
        | "sides-zero-probe" -> Browser.FSharpHtmlLayoutBench.sidesZeroProbeBench
        | "boxmodel-defaults-margin-probe" -> Browser.FSharpHtmlLayoutBench.boxModelDefaultsMarginProbeBench
        | "style-defaults-branch-probe" -> Browser.FSharpHtmlLayoutBench.styleDefaultsBranchProbeBench
        | "block-auto-raw-width-probe" -> Browser.FSharpHtmlLayoutBench.blockAutoRawWidthProbeBench
        | "mlayoutbox-geometry-record-probe" -> Browser.FSharpHtmlLayoutBench.mLayoutBoxGeometryRecordProbeBench
        | "mlayoutbox-positioned-children-record-update-probe" -> Browser.FSharpHtmlLayoutBench.mLayoutBoxPositionedChildrenRecordUpdateProbeBench
        | "html-layout-root-style-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStylePartsBench
        | "html-layout-root-style-parts-a360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStylePartsA360Bench
        | "html-layout-root-style-parts-a420" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStylePartsA420Bench
        | "html-layout-root-style-parts-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStylePartsB360Bench
        | "html-layout-root-style-cache-try-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStyleCacheTryB360Bench
        | "html-layout-root-style-cache-set-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStyleCacheSetB360Bench
        | "html-layout-root-style-parts-direct" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootStylePartsDirectBench
        | "html-layout-root-value-to-style-only-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootValueToStyleOnlyB360Bench
        | "html-layout-root-value-to-style-display-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutRootValueToStyleDisplayB360Bench
        | "html-layout-main-style-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainStylePartsBench
        | "html-layout-main-matched-decls" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclsBench
        | "html-layout-main-matched-decl-names" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclNamesBench
        | "html-layout-main-matched-decl-count" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclCountBench
        | "html-layout-main-matched-decl-name0" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName0Bench
        | "html-layout-main-matched-decl-name1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName1Bench
        | "html-layout-main-matched-decl-name2" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName2Bench
        | "html-layout-main-matched-decl-name3" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName3Bench
        | "html-layout-main-matched-decl-name4" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName4Bench
        | "html-layout-main-matched-decl-name5" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName5Bench
        | "html-layout-main-matched-decl-name6" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName6Bench
        | "html-layout-main-matched-decl-name7" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclName7Bench
        | "html-layout-main-matched-decl-name-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclNamePackBench
        | "html-layout-main-matched-decl-value0" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValue0Bench
        | "html-layout-main-matched-decl-value1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValue1Bench
        | "html-layout-main-matched-decl-value2" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValue2Bench
        | "html-layout-main-matched-decl-value3" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValue3Bench
        | "html-layout-main-matched-decl-value4" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValue4Bench
        | "html-layout-main-root-input-indexed-value1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValue1Bench
        | "html-layout-main-root-input-indexed-value-before-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueBeforeMatch1Bench
        | "html-layout-main-root-input-indexed-value-after-empty-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterEmptyMatch1Bench
        | "html-layout-main-slot-after-empty-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSlotAfterEmptyMatch1Bench
        | "html-layout-main-second-decl-after-empty-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterEmptyMatch1Bench
        | "html-layout-main-second-decl-after-match-closure-alloc1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterMatchClosureAlloc1Bench
        | "html-layout-main-second-decl-after-match-property1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterMatchProperty1Bench
        | "html-layout-main-second-decl-after-match-property-and-value1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterMatchPropertyAndValue1Bench
        | "html-layout-main-second-decl-after-media-env1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterMediaEnv1Bench
        | "html-layout-main-second-decl-after-supports-display1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterSupportsDisplay1Bench
        | "html-layout-main-second-decl-after-supports-border1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclAfterSupportsBorder1Bench
        | "html-layout-main-second-decl-value-case1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclValueCase1Bench
        | "html-layout-main-second-decl-pattern-value-then-property1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclPatternValueThenProperty1Bench
        | "html-layout-main-second-decl-pattern-capture-value-then-property1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclPatternCaptureValueThenProperty1Bench
        | "html-layout-main-second-decl-value-case-then-score1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclValueCaseThenScore1Bench
        | "html-layout-main-second-decl-score-then-score1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclScoreThenScore1Bench
        | "html-layout-main-second-decl-forward-score1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainSecondDeclForwardScore1Bench
        | "html-layout-main-root-input-indexed-value-after-noop-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterNoOpMatch1Bench
        | "html-layout-main-root-input-indexed-value-after-attr-probe1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterAttrProbe1Bench
        | "html-layout-main-root-input-indexed-value-after-bucket-probe1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterBucketProbe1Bench
        | "html-layout-main-root-input-indexed-value-after-empty-seq-collect-probe1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterEmptySeqCollectProbe1Bench
        | "html-layout-main-root-input-indexed-value-after-layered-probe1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterLayeredProbe1Bench
        | "html-layout-main-root-input-indexed-value-after-layered-const-probe1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterLayeredConstProbe1Bench
        | "html-layout-main-root-input-indexed-value-after-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRootInputIndexedValueAfterMatch1Bench
        | "html-layout-main-matched-decl-value-string1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValueString1Bench
        | "html-layout-main-matched-decl-value-case1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclValueCase1Bench
        | "html-layout-main-rule-decl-value-after-selector-match1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRuleDeclValueAfterSelectorMatch1Bench
        | "html-layout-main-rule-decl-value-after-selector-match-append1" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainRuleDeclValueAfterSelectorMatchAppend1Bench
        | "html-layout-main-matched-decl-order-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclOrderPackBench
        | "html-layout-main-matched-decl-specificity-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainMatchedDeclSpecificityPackBench
        | "html-layout-main-computed-map" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainComputedMapBench
        | "html-layout-main-computed-length-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainComputedLengthPartsBench
        | "html-layout-main-resolved-length-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainResolvedLengthPartsBench
        | "html-layout-main-cascaded-length-parts" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainCascadedLengthPartsBench
        | "html-layout-main-cascaded-length-presence" -> Browser.FSharpHtmlLayoutBench.htmlLayoutMainCascadedLengthPresenceBench
        | "html-layout-first-child-shallow" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFirstChildShallowBench
        | "html-layout-direct-children-shallow" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDirectChildrenShallowBench
        | "html-layout-optimized-child-depth-delta-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutOptimizedChildDepthDeltaPackBench
        | "html-layout-optimized-second-child-grandchild-score-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutOptimizedSecondChildGrandchildScorePackBench
        | "html-layout-optimized-child-shallow-depth-score-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutOptimizedChildShallowDepthScorePackBench
        | "html-layout-depth2" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth2Bench
        | "html-layout-depth3" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth3Bench
        | "html-layout-depth4-frontier-identity-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierIdentityPackBench
        | "html-layout-depth4-frontier-nodeid-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierNodeIdPackBench
        | "html-layout-depth4-frontier-root-child-nodeid-pair-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierRootChildNodeIdPairPackBench
        | "html-layout-depth4-frontier-second-root-child-split-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierSecondRootChildSplitPackBench
        | "html-layout-depth4-frontier-second-root-first-child-split-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierSecondRootFirstChildSplitPackBench
        | "html-layout-depth4-frontier-second-root-first-child-direct-childid-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierSecondRootFirstChildDirectChildIdPackBench
        | "html-layout-depth4-frontier-second-root-first-child-first-grandchild-direct-childid-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4FrontierSecondRootFirstChildFirstGrandchildDirectChildIdPackBench
        | "html-layout-flow-second-root-first-child-first-grandchild-direct-childid-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutFlowSecondRootFirstChildFirstGrandchildDirectChildIdPackBench
        | "html-layout-depth4" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepth4Bench
        | "html-layout-depth-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutDepthPackBench
        | "html-layout-case-a360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseA360Bench
        | "html-layout-case-a420" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseA420Bench
        | "html-layout-case-a-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseAPackBench
        | "html-layout-case-b360" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseB360Bench
        | "html-layout-case-b420" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseB420Bench
        | "html-layout-case-b-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseBPackBench
        | "html-layout-case-b-depth-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseBDepthPackBench
        | "html-layout-case-b-main-compact-length-pack" -> Browser.FSharpHtmlLayoutBench.htmlLayoutCaseBMainCompactLengthPackBench
        | "html-layout" -> Browser.FSharpHtmlLayoutBench.htmlLayoutBench
        | "html-layout-with-ua" -> Browser.FSharpHtmlLayoutBench.htmlLayoutWithUaBench
        | "set-constructor" -> Browser.FSharpSetConstructorBench.setConstructorBench
        | "environment-default" -> Browser.FSharpSetConstructorBench.environmentDefaultBench
        | "mutual-rec-index" -> Browser.FSharpSetConstructorBench.mutualRecIndexBench
        | "two-cons-list-pattern" -> Browser.FSharpSetConstructorBench.twoConsListPatternBench
        | "empty-list-sortby-two-cons-pattern" -> Browser.FSharpSetConstructorBench.emptyListSortByThenTwoConsPatternBench
        | "empty-mini-layered-two-cons-pattern" -> Browser.FSharpSetConstructorBench.emptyMiniLayeredThenTwoConsPatternBench
        | "empty-resizearray-record-tolist-two-cons-pattern" -> Browser.FSharpSetConstructorBench.emptyResizeArrayRecordToListThenTwoConsPatternBench
        | "large-closure-two-cons-pattern" -> Browser.FSharpSetConstructorBench.largeClosureThenTwoConsPatternBench
        | "large-closure33-two-cons-pattern" -> Browser.FSharpSetConstructorBench.largeClosure33ThenTwoConsPatternBench
        | "large-root-closure33-two-cons-pattern" -> Browser.FSharpSetConstructorBench.largeRootClosure33ThenTwoConsPatternBench
        | "tri-param-rec-index" -> Browser.FSharpSetConstructorBench.triParamRecIndexBench
        | "recursive-depth-score-pack" -> Browser.FSharpSetConstructorBench.recursiveDepthScorePackBench
        | "option-isnone" -> Browser.FSharpSetConstructorBench.optionIsNoneBench
        | "option-isnone-chain" -> Browser.FSharpSetConstructorBench.optionIsNoneBooleanChainBench
        | "option-isnone-qualified-tuple" -> Browser.FSharpSetConstructorBench.optionIsNoneQualifiedTupleBench
        | "char-upper-lower" -> Browser.FSharpSetConstructorBench.charUpperLowerBench
        | "string-join" -> Browser.FSharpSetConstructorBench.stringJoinBench
        | "option-value-length" -> Browser.FSharpSetConstructorBench.optionValueLengthBench
        | "float-array-option-slice" -> Browser.FSharpSetConstructorBench.floatArrayOptionSliceBench
        | "regex-replace" -> Browser.FSharpSetConstructorBench.regexReplaceBench
        | "nested-generic-record-field-chain" -> Browser.FSharpSetConstructorBench.nestedGenericRecordFieldChainBench
        | "list-append-option-to-list" -> Browser.FSharpSetConstructorBench.listAppendOptionToListBench
        | "option-bind-map-tryfind" -> Browser.FSharpSetConstructorBench.optionBindMapTryFindBench
        | "string-byte-tuple-map-tryfind" -> Browser.FSharpSetConstructorBench.stringByteTupleMapTryFindBench
        | "array-to-list-pipe" -> Browser.FSharpSetConstructorBench.arrayToListPipeBench
        | "local-qualified-max-fold" -> Browser.FSharpSetConstructorBench.localQualifiedMaxFoldBench
        | "partial-record-field" -> Browser.FSharpSetConstructorBench.partialRecordFieldBench
        | "physical-arity-record-field" -> Browser.FSharpSetConstructorBench.physicalArityRecordFieldBench
        | "twelve-arg-record-field" -> Browser.FSharpSetConstructorBench.twelveArgRecordFieldBench
        | "resize-array-to-array" -> Browser.FSharpSetConstructorBench.resizeArrayToArrayBench
        | "box-option-cast" -> Browser.FSharpSetConstructorBench.boxOptionCastBench
        | "map-change-update-remove" -> Browser.FSharpSetConstructorBench.mapChangeUpdateRemoveBench
        | "list-concat" -> Browser.FSharpSetConstructorBench.listConcatBench
        | "list-trylast" -> Browser.FSharpSetConstructorBench.listTryLastBench
        | "map-contains-key" -> Browser.FSharpSetConstructorBench.mapContainsKeyBench
        | "unit-callback-int" -> Browser.FSharpSetConstructorBench.unitCallbackIntBench
        | "unit-callback-record" -> Browser.FSharpSetConstructorBench.unitCallbackRecordBench
        | "mutable-counter-field" -> Browser.FSharpSetConstructorBench.mutableCounterFieldBench
        | "mutable-counter-with-root-field" -> Browser.FSharpSetConstructorBench.mutableCounterWithRootFieldBench
        | "resize-array-empty-count" -> Browser.FSharpSetConstructorBench.resizeArrayEmptyCountBench
        | "dictionary-counter-field" -> Browser.FSharpSetConstructorBench.dictionaryCounterFieldBench
        | "dictionary-counter-field-before-set" -> Browser.FSharpSetConstructorBench.dictionaryCounterFieldBeforeSetBench
        | "dictionary-tuple-record-try-compute-no-set" -> Browser.FSharpSetConstructorBench.dictionaryTupleRecordTryComputeNoSetBench
        | "dictionary-tuple-record-compute-set" -> Browser.FSharpSetConstructorBench.dictionaryTupleRecordComputeSetBench
        | "dictionary-tuple-record-cache" -> Browser.FSharpSetConstructorBench.dictionaryTupleRecordCacheBench
        | "dictionary-tryget-bool-pattern" -> Browser.FSharpSetConstructorBench.dictionaryTryGetBoolPatternBench
        | "dictionary-tryget-param-bool-pattern" -> Browser.FSharpSetConstructorBench.dictionaryTryGetParamBoolPatternBench
        | "dictionary-record-field-tryget" -> Browser.FSharpSetConstructorBench.dictionaryRecordFieldTryGetBench
        | "dictionary-tuple-key-record-field-tryget" -> Browser.FSharpSetConstructorBench.dictionaryTupleKeyRecordFieldTryGetBench
        | "dictionary-map-tuple-key-record-field-tryget" -> Browser.FSharpSetConstructorBench.dictionaryMapTupleKeyRecordFieldTryGetBench
        | "dictionary-map-tuple-key-empty-tryget" -> Browser.FSharpSetConstructorBench.dictionaryMapTupleKeyEmptyTryGetBench
        | "dictionary-unparenthesized-map-tuple-key-empty-tryget" -> Browser.FSharpSetConstructorBench.dictionaryUnparenthesizedMapTupleKeyEmptyTryGetBench
        | "defaultof" -> Browser.FSharpSetConstructorBench.defaultOfBench
        | "floor-float" -> Browser.FSharpSetConstructorBench.floorFloatBench
        | "list-fold" -> Browser.FSharpSetConstructorBench.listFoldBench
        | "recursive-string-record-list" -> Browser.FSharpSetConstructorBench.recursiveStringRecordListBench
        | "map-fold" -> Browser.FSharpSetConstructorBench.mapFoldBench
        | "int-map-record-tryfind" -> Browser.FSharpSetConstructorBench.intMapRecordTryFindBench
        | "option-predicate-unqualified" -> Browser.FSharpSetConstructorBench.optionPredicateUnqualifiedBench
        | "list-iteri" -> Browser.FSharpSetConstructorBench.listIteriBench
        | "list-indexed" -> Browser.FSharpSetConstructorBench.listIndexedBench
        | "list-indexed-record" -> Browser.FSharpSetConstructorBench.listIndexedRecordBench
        | "resize-array-nested-record-list-ofseq" -> Browser.FSharpSetConstructorBench.resizeArrayNestedRecordListOfSeqBench
        | "list-map2" -> Browser.FSharpSetConstructorBench.listMap2Bench
        | "collection-minmaxby" -> Browser.FSharpSetConstructorBench.collectionMinMaxByBench
        | "option-orelsewith-lazy" -> Browser.FSharpSetConstructorBench.optionOrElseWithLazyBench
        | "input-pos-record-inference" -> Browser.FSharpSetConstructorBench.inputPosRecordInferenceBench
        | "collection-sortwith" -> Browser.FSharpSetConstructorBench.collectionSortWithBench
        | "collection-sumby" -> Browser.FSharpSetConstructorBench.collectionSumByBench
        | "local-rec-function-value-sumby" -> Browser.FSharpSetConstructorBench.localRecFunctionValueSumByBench
        | "function-arg-root-preservation" -> Browser.FSharpSetConstructorBench.functionArgRootPreservationBench
        | "function-arg-list-before-read" -> Browser.FSharpSetConstructorBench.functionArgListBeforeReadBench
        | "function-arg-record-field-after-helper" -> Browser.FSharpSetConstructorBench.functionArgRecordFieldAfterHelperBench
        | "function-arg-escaped-local-direct-call" -> Browser.FSharpSetConstructorBench.functionArgEscapedLocalDirectCallBench
        | "dead-cons-head-count" -> Browser.FSharpSetConstructorBench.deadConsHeadCountBench
        | "live-cons-head-sum" -> Browser.FSharpSetConstructorBench.liveConsHeadSumBench
        | "try-with-failwith" -> Browser.FSharpTypedConstructsBench.tryWithFailwithBench
        | "try-with-float-state" -> Browser.FSharpTypedConstructsBench.tryWithFloatStateBench
        | "try-with-message-rethrow" -> Browser.FSharpTypedConstructsBench.tryWithMessageRethrowBench
        | "try-with-unwind" -> Browser.FSharpTypedConstructsBench.tryWithUnwindBench
        | "try-finally" -> Browser.FSharpTypedConstructsBench.tryFinallyBench
        | "class-cursor" -> Browser.FSharpTypedConstructsBench.classCursorBench
        | "class-float-field" -> Browser.FSharpTypedConstructsBench.classFloatFieldBench
        | "lazy-once" -> Browser.FSharpTypedConstructsBench.lazyOnceBench
        | "collection-init" -> Browser.FSharpTypedConstructsBench.collectionInitBench
        | "top-level-init-order" -> Browser.FSharpTypedConstructsBench.topLevelInitOrderBench
        | "module-do-init" -> Browser.FSharpTypedConstructsBench.moduleDoInitBench
        | "string-of-chars" -> Browser.FSharpTypedConstructsBench.stringOfCharsBench
        | "string-case" -> Browser.FSharpTypedConstructsBench.stringCaseBench
        | "array-bounds" -> Browser.FSharpTypedConstructsBench.arrayBoundsBench
        | "string-bounds" -> Browser.FSharpTypedConstructsBench.stringBoundsBench
        | "list-empty-head-tail" -> Browser.FSharpTypedConstructsBench.listEmptyHeadTailBench
        | "recursive-capture-self-call" -> Browser.FSharpTypedConstructsBench.recursiveCaptureSelfCallBench
        | "shared-object" -> Browser.FSharpSharedObjectBench.sharedObjectBench
        | "repr-record" -> Browser.FSharpReprBench.reprRecordBench
        | "repr-union" -> Browser.FSharpReprBench.reprUnionBench
        | "repr-class" -> Browser.FSharpReprBench.reprClassBench
        | "repr-tuple" -> Browser.FSharpReprBench.reprTupleBench
        | "repr-list" -> Browser.FSharpReprBench.reprListBench
        | "repr-array" -> Browser.FSharpReprBench.reprArrayBench
        | "repr-option" -> Browser.FSharpReprBench.reprOptionBench
        | "repr-voption" -> Browser.FSharpReprBench.reprVOptionBench
        | "repr-result" -> Browser.FSharpReprBench.reprResultBench
        | "repr-closure" -> Browser.FSharpReprBench.reprClosureBench
        | "repr-refcell" -> Browser.FSharpReprBench.reprRefCellBench
        | "repr-toplevel" -> Browser.FSharpReprBench.reprTopLevelBench
        | "repr-funarg" -> Browser.FSharpReprBench.reprFunArgBench
        | "repr-mapkey" -> Browser.FSharpReprBench.reprMapKeyBench
        | "repr-mapval" -> Browser.FSharpReprBench.reprMapValBench
        | "repr-maporder" -> Browser.FSharpReprBench.reprMapOrderBench
        | "repr-set" -> Browser.FSharpReprBench.reprSetBench
        | "repr-setorder" -> Browser.FSharpReprBench.reprSetOrderBench
        | "repr-dictkey" -> Browser.FSharpReprBench.reprDictKeyBench
        | "repr-dictval" -> Browser.FSharpReprBench.reprDictValBench
        | "repr-resizearray" -> Browser.FSharpReprBench.reprResizeArrayBench
        | "repr-hashset" -> Browser.FSharpReprBench.reprHashSetBench
        | "repr-stack" -> Browser.FSharpReprBench.reprStackBench
        | "repr-anonrec" -> Browser.FSharpReprBench.reprAnonRecBench
        | "repr-generic" -> Browser.FSharpReprBench.reprGenericBench
        | "repr-lazy" -> Browser.FSharpReprBench.reprLazyBench
        | "repr-trywith" -> Browser.FSharpReprBench.reprTryWithBench
        | "repr-nested" -> Browser.FSharpReprBench.reprNestedBench
        | "repr-arith" -> Browser.FSharpReprBench.reprArithBench
        | "repr-bits" -> Browser.FSharpReprBench.reprBitsBench
        | "repr-compare" -> Browser.FSharpReprBench.reprCompareBench
        | "repr-convert" -> Browser.FSharpReprBench.reprConvertBench
        | "repr-tofloat" -> Browser.FSharpReprBench.reprToFloatBench
        | "repr-tostring" -> Browser.FSharpReprBench.reprToStringBench
        | "repr-hash" -> Browser.FSharpReprBench.reprHashBench
        | "repr-sort" -> Browser.FSharpReprBench.reprSortBench
        | "repr-listeq" -> Browser.FSharpReprBench.reprListEqBench
        | "repr-matchconst" -> Browser.FSharpReprBench.reprMatchConstBench
        | "dictionary-order" -> Browser.FSharpCollectionsBench.dictionaryOrderBench
        | "hashset-order" -> Browser.FSharpCollectionsBench.hashSetOrderBench
        | "dictionary-keys-values" -> Browser.FSharpCollectionsBench.dictionaryKeysValuesBench
        | "dictionary-exceptions" -> Browser.FSharpCollectionsBench.dictionaryExceptionsBench
        | "dictionary-patterned-keys" -> Browser.FSharpCollectionsBench.dictionaryPatternedKeysBench
        | "dictionary-float-keys" -> Browser.FSharpCollectionsBench.dictionaryFloatKeysBench
        | "dictionary-big" -> Browser.FSharpCollectionsBench.dictionaryBigBench
        | "physical-hash" -> Browser.FSharpCollectionsBench.physicalHashBench
        | "physical-hash-transient" -> Browser.FSharpCollectionsBench.physicalHashTransientBench
        | "dictionary-class-keys" -> Browser.FSharpCollectionsBench.dictionaryClassKeysBench
        | "set-big" -> Browser.FSharpCollectionsBench.setBigBench
        | "set-ops" -> Browser.FSharpCollectionsBench.setOpsBench
        | "set-as-seq" -> Browser.FSharpCollectionsBench.setAsSeqBench
        | "map-big" -> Browser.FSharpCollectionsBench.mapBigBench
        | "map-ops" -> Browser.FSharpCollectionsBench.mapOpsBench
        | "stopwatch" -> Browser.FSharpCollectionsBench.stopwatchBench
        | "record-named-domnode" -> Browser.FSharpCollectionsBench.recordNamedDomNodeBench
        | "render-surface" -> Browser.FSharpCollectionsBench.renderSurfaceBench
        | "string-overloads" -> Browser.FSharpCollectionsBench.stringOverloadsBench
        | "array-large-late-nursery" -> Browser.FSharpCollectionsBench.arrayLargeLateNurseryBench
        | "array-boundary" -> Browser.FSharpCollectionsBench.arrayBoundaryBench
        | "array-larger-than-nursery" -> Browser.FSharpCollectionsBench.arrayLargerThanNurseryBench
        | "array-old-to-young-stores" -> Browser.FSharpCollectionsBench.arrayOldToYoungStoresBench
        | "unicode-char-class" -> Browser.FSharpUnicodeBench.charClassBench
        | "unicode-char-case" -> Browser.FSharpUnicodeBench.charCaseBench
        | "unicode-string-case" -> Browser.FSharpUnicodeBench.stringCaseBench
        | "unicode-string-trim" -> Browser.FSharpUnicodeBench.stringTrimBench
        | "unicode-ignore-case" -> Browser.FSharpUnicodeBench.ignoreCaseBench
        | "eq-record" -> Browser.FSharpExactBench.eqRecordBench
        | "eq-union" -> Browser.FSharpExactBench.eqUnionBench
        | "eq-collections" -> Browser.FSharpExactBench.eqCollectionsBench
        | "eq-list-ops" -> Browser.FSharpExactBench.eqListOpsBench
        | "compare-structural" -> Browser.FSharpExactBench.compareStructuralBench
        | "sort-structural" -> Browser.FSharpExactBench.sortStructuralBench
        | "set-structural" -> Browser.FSharpExactBench.setStructuralBench
        | "map-structural" -> Browser.FSharpExactBench.mapStructuralBench
        | "dict-structural" -> Browser.FSharpExactBench.dictStructuralBench
        | "hash-structural" -> Browser.FSharpExactBench.hashStructuralBench
        | "wide-record" -> Browser.FSharpExactBench.wideRecordBench
        | "very-wide-record" -> Browser.FSharpExactBench.veryWideRecordBench
        | "gc-integer-slots" -> Browser.FSharpExactBench.gcIntegerSlotsBench
        | "capture-scalars" -> Browser.FSharpExactBench.captureBench
        | "mutable-fields" -> Browser.FSharpExactBench.mutableFieldBench
        | "box-scalars" -> Browser.FSharpExactBench.boxScalarsBench
        | "operand-order" -> Browser.FSharpExactBench.operandOrderBench
        | "printf-format" -> Browser.FSharpExactBench.printfBench
        | "exception-values" -> Browser.FSharpExactBench.exceptionValuesBench
        | "ops-strings" -> Browser.FSharpLibraryOpsBench.stringOpsBench
        | "ops-parse-convert" -> Browser.FSharpLibraryOpsBench.parseConvertBench
        | "ops-char" -> Browser.FSharpLibraryOpsBench.charOpsBench
        | "ops-list" -> Browser.FSharpLibraryOpsBench.listOpsBench
        | "ops-array" -> Browser.FSharpLibraryOpsBench.arrayOpsBench
        | "ops-set-map" -> Browser.FSharpLibraryOpsBench.setMapOpsBench
        | "ops-option" -> Browser.FSharpLibraryOpsBench.optionOpsBench
        | "ops-scalar" -> Browser.FSharpLibraryOpsBench.scalarOpsBench
        | "ops-float" -> Browser.FSharpLibraryOpsBench.floatOpsBench
        | "ops-shadow" -> Browser.FSharpLibraryOpsBench.shadowBench
        | "ops-html-decode" -> Browser.FSharpLibraryOpsBench.htmlDecodeBench
        | "ops-loop-closure-dict" -> Browser.FSharpLibraryOpsBench.loopClosureDictBench
        | "ops-string-join" -> Browser.FSharpLibraryOpsBench.stringJoinBench
        | "ops-string-join-large" -> Browser.FSharpLibraryOpsBench.stringJoinLargeBench
        | "ops-resize-array-large" -> Browser.FSharpLibraryOpsBench.resizeArrayLargeBench
        // One (integer type x container) cell of FSharpReprBench, by function name: the entries
        // behind experiments/fcs-renderer/repr-table.sh. Looked up by reflection so the table
        // needs no dispatch line per cell.
        | name when name.StartsWith "repr-cell:" ->
            let fnName = name.Substring "repr-cell:".Length
            let moduleType = typeof<Browser.FSharpReprBench.ReprModuleMarker>.DeclaringType
            let m = moduleType.GetMethod(fnName, System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.Static)
            if isNull m then failwithf "Unknown repr cell '%s'" fnName
            fun (iterations: int) -> m.Invoke(null, [| box iterations |]) :?> int64
        // Rendering-fix rows (group `render`), by function name, so a new row needs no line here.
        | name when name.StartsWith "render:" ->
            let fnName = name.Substring "render:".Length
            let moduleType = typeof<Browser.FSharpRenderFixesBench.RenderModuleMarker>.DeclaringType
            let m = moduleType.GetMethod(fnName, System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.Static)
            if isNull m then failwithf "Unknown render row '%s'" fnName
            fun (iterations: int) -> m.Invoke(null, [| box iterations |]) :?> int64
        | _ -> failwithf "Unknown layout component '%s'; expected boxmodel, units, cascade-value-style, cascade-value-style-group, textlayout, textengine, or diagnostics" componentName
    run iterations |> ignore
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let checksum = run iterations
    sw.Stop()
    let runsPerSec =
        if sw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / sw.Elapsed.TotalSeconds
    printfn
        "dotnet-layout-benchmark component=%s iterations=%d elapsedMs=%.3f runsPerSec=%.2f checksum=%d"
        componentName
        iterations
        sw.Elapsed.TotalMilliseconds
        runsPerSec
        checksum
    0

let private parserFixtureByName fixtureName =
    match fixtureName with
    | "html" -> managedHtmlFixture()
    | "html-tiny" -> managedHtmlTinyFixture()
    | "html-small" -> managedHtmlSmallFixture()
    | "html-script" -> managedHtmlScriptFixture()
    | "html-1" -> managedHtmlFixtureCount 1 false
    | "html-10" -> managedHtmlFixtureCount 10 false
    | "html-100" -> managedHtmlFixtureCount 100 false
    | "html-180-noscript" -> managedHtmlFixtureCount 180 false
    | "css" -> managedCssFixture()
    | "css-1" -> managedCssFixtureCount 1
    | "css-10" -> managedCssFixtureCount 10
    | "css-100" -> managedCssFixtureCount 100
    | "css-small" -> managedCssSmallFixture()
    | "css-atrule" -> managedCssAtRuleFixture()
    | _ -> failwithf "Unknown parser fixture '%s'; expected html, html-tiny, html-small, html-script, html-1, html-10, html-100, html-180-noscript, css, css-1, css-10, css-100, css-small, or css-atrule" fixtureName

// ---------------------------------------------------------------------------
// UNCAUGHT EXCEPTIONS ARE NOT A CHECKSUM.
//
// A compiled entry returns one machine word. An exception that nothing catches unwinds out of
// the entry and leaves the THROWN VALUE in that word, which the harness then printed as
// `checksum=...` - a wrong number where the .NET leg would have crashed. (Seen as
// checksum=1073763552, a string address, on two text-matrix rows.) The entry is therefore run
// inside one outermost handler that records "something escaped" in a cell the harness owns, and
// the harness refuses to report a checksum when it is set.
// ---------------------------------------------------------------------------
let private uncaughtExceptionCell = lazy (Marshal.AllocHGlobal 8)

let private guardUncaughtException (hl: HL.Module) : HL.Module =
    let cell = uncaughtExceptionCell.Value
    Marshal.WriteInt64(cell, 0L)
    // What is thrown is a tagged value.
    let exnId = Js.IR.Ident.src "__uncaught_exception" |> Js.IR.Ident.withKind Js.IR.Types.ValueKind.Value
    let resultId = Js.IR.Ident.src "__entry_result"
    // The result is carried by a variable, not by the Try node: a 64-bit value that comes out
    // of HL.Try used as an expression keeps only its low 32 bits.
    { Main =
        HL.Let(
            [ resultId ],
            intLit 0L,
            HL.Seq(
                HL.Try(
                    HL.Seq(HL.Set(resultId, hl.Main), intLit 0L),
                    [ 0, [ exnId ], HL.Seq(HL.Store(W64, intLit (int64 cell), intLit 1L), intLit 0L) ],
                    None),
                HL.Var resultId)) }

let private failIfUncaughtException (entryName: string) =
    if uncaughtExceptionCell.IsValueCreated && Marshal.ReadInt64 uncaughtExceptionCell.Value <> 0L then
        failwithf "entry '%s' threw an exception that nothing caught (no checksum: the .NET leg would have crashed here)" entryName

/// JS_FSHARP_SYMBOLS=<file>: after compilation, write `<hex address> <hex size> <name>` for every
/// label of the compiled code blocks and every registered runtime builtin (`B_<name>`), so a
/// sampling profiler's instruction pointers can be attributed. Sizes of builtins are unknown (0):
/// a consumer takes the distance to the next symbol.
let private dumpCodeSymbolsIfRequested () =
    match System.Environment.GetEnvironmentVariable "JS_FSHARP_SYMBOLS" with
    | null | "" -> ()
    | path ->
        use w = new System.IO.StreamWriter(path)
        for (codeBase, codeSize, labels) in Js.Compile.Compile.allCodeBlocks.ToArray() do
            let sorted = labels |> Map.toArray |> Array.sortBy snd
            w.WriteLine(sprintf "%x %x %s" codeBase 0 (sprintf "BLOCK_%x_len%d" codeBase codeSize))
            for i in 0 .. sorted.Length - 1 do
                let label, off = sorted.[i]
                let next = if i + 1 < sorted.Length then snd sorted.[i + 1] else codeSize
                w.WriteLine(sprintf "%x %x %s" (codeBase + int64 off) (max 0 (next - off)) label)
            w.WriteLine(sprintf "%x %x %s" (codeBase + int64 codeSize) 0 "BLOCK_END")
        for name in Js.Runtime.BuiltinRegistry.getAllNames () do
            match Js.Runtime.BuiltinRegistry.tryGet name with
            | Some b when b.Address > 0L -> w.WriteLine(sprintf "%x %x B_%s" b.Address 0 name)
            | _ -> ()

/// With JS_FSHARP_SYMBOLS set: the monotonic-clock window (ns) of the compiled entry's run, in
/// `<file>.run`, so a profiler can drop the samples taken while lowering and compiling.
let private recordRunWindowIfRequested (startTicks: int64) (endTicks: int64) =
    match System.Environment.GetEnvironmentVariable "JS_FSHARP_SYMBOLS" with
    | null | "" -> ()
    | path ->
        let toNs (t: int64) = int64 (float t * 1e9 / float System.Diagnostics.Stopwatch.Frequency)
        System.IO.File.WriteAllText(path + ".run", sprintf "%d %d\n" (toNs startTicks) (toNs endTicks))

let private benchmarkFSharpParserEntrySources inputs entryName fixtureName iterations =
    let fixture = parserFixtureByName fixtureName
    let inputBytes = System.Text.Encoding.UTF8.GetByteCount fixture
    setFSharpSources inputs
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl =
        buildHighLangEntry
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
        |> guardUncaughtException
    let lowerMs = sw.ElapsedMilliseconds
    let jit = Js.Program.ensureJitInitialized()
    let backend = X64Backend() :> IBackend
    let compileSw = System.Diagnostics.Stopwatch.StartNew()
    let addr, wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContractAndConvention optimizationContract backend jit true hl.Main, wholeProgram)
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    compileSw.Stop()
    dumpCodeSymbolsIfRequested ()
    let runStartTicks = System.Diagnostics.Stopwatch.GetTimestamp()
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let checksum = Js.Compile.Compile.runWithHeapNamed "fsharp-parser-entry-benchmark" func
    runSw.Stop()
    recordRunWindowIfRequested runStartTicks (System.Diagnostics.Stopwatch.GetTimestamp())
    failIfUncaughtException entryName
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    let mbPerSec =
        runsPerSec * float inputBytes / (1024.0 * 1024.0)
    printfn
        "fsharp-parser-entry-benchmark fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d inputBytes=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f mbPerSec=%.3f checksum=%d"
        fixtureName
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        inputBytes
        lowerMs
        compileSw.Elapsed.TotalMilliseconds
        runSw.Elapsed.TotalMilliseconds
        runsPerSec
        mbPerSec
        checksum
    0

let private benchmarkFSharpParserEntry input entryName fixtureName iterations =
    benchmarkFSharpParserEntrySources [input] entryName fixtureName iterations

let private benchmarkFSharpLayoutEntrySources inputs entryName iterations =
    let trace = envFlagEnabled "JS_FSHARP_LAYOUT_BENCH_TRACE"
    let stageSw = System.Diagnostics.Stopwatch.StartNew()
    let logStage name =
        if trace then
            eprintfn "[fsharp-layout-bench] %s at %dms" name stageSw.ElapsedMilliseconds
    logStage "parse-start"
    setFSharpSources inputs
    logStage "parse-done"
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
        |> guardUncaughtException
    let lowerMs = sw.ElapsedMilliseconds
    logStage (sprintf "highlang-done lowerMs=%d" lowerMs)
    let jit = Js.Program.ensureJitInitialized()
    logStage "jit-init-done"
    let backend = X64Backend() :> IBackend
    let compileSw = System.Diagnostics.Stopwatch.StartNew()
    let addr, wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContractAndConvention optimizationContract backend jit true hl.Main, wholeProgram)
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    compileSw.Stop()
    logStage (sprintf "compile-done compileMs=%.3f" compileSw.Elapsed.TotalMilliseconds)
    dumpCodeSymbolsIfRequested ()
    let runStartTicks = System.Diagnostics.Stopwatch.GetTimestamp()
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let checksum = Js.Compile.Compile.runWithHeapNamed "fsharp-layout-entry-benchmark" func
    runSw.Stop()
    recordRunWindowIfRequested runStartTicks (System.Diagnostics.Stopwatch.GetTimestamp())
    failIfUncaughtException entryName
    logStage (sprintf "run-done runMs=%.3f" runSw.Elapsed.TotalMilliseconds)
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    printfn
        "fsharp-layout-entry-benchmark inputs=%s entry=%s wholeProgram=%b iterations=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f checksum=%d"
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        lowerMs
        compileSw.Elapsed.TotalMilliseconds
        runSw.Elapsed.TotalMilliseconds
        runsPerSec
        checksum
    0

/// The app's build step (App --build-engine-snapshot, app/App.fsproj target EngineSnapshot): an
/// entry of the corpus compiled into the running process's JIT, to be saved in the runtime
/// snapshot and called by the app with no compiler present. The entry gets 1 as its argument. An
/// exception nothing caught makes the thunk return -1; the harness's guard writes to a native cell
/// instead, whose address would not survive the snapshot.
let compileEntryForSnapshot (inputs: string[]) (entryName: string) : int64 =
    setFSharpSources (List.ofArray inputs)
    // The module's values live in the world, as in .NET for the process: initialised at the
    // world's first call, not at every call (TypedLower, PERSISTENT MODULE STATE).
    let hl = buildHighLangEntryWith true entryName [ intLit 1L ]
    // What is thrown is a tagged value.
    let exnId = Js.IR.Ident.src "__uncaught_exception" |> Js.IR.Ident.withKind Js.IR.Types.ValueKind.Value
    let resultId = Js.IR.Ident.src "__entry_result"
    let guarded =
        HL.Let(
            [ resultId ],
            intLit 0L,
            HL.Seq(
                HL.Try(
                    HL.Seq(HL.Set(resultId, hl.Main), intLit 0L),
                    [ 0, [ exnId ], HL.Seq(HL.Set(resultId, intLit -1L), intLit 0L) ],
                    None),
                HL.Var resultId))
    let jit = Js.Program.ensureJitInitialized()
    let backend = X64Backend() :> IBackend
    let addr =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContractAndConvention optimizationContract backend jit true guarded)
    int64 addr

let private timeFSharpLayoutEntryLower inputs entryName iterations =
    let swTotal = System.Diagnostics.Stopwatch.StartNew()
    let swParse = System.Diagnostics.Stopwatch.StartNew()
    setFSharpSources inputs
    swParse.Stop()
    let swBuild = System.Diagnostics.Stopwatch.StartNew()
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
    swBuild.Stop()
    swTotal.Stop()
    let mainFreeVarNames =
        HL.freeVars hl.Main
        |> Set.map Js.IR.Ident.name
    let mainFreeVars = mainFreeVarNames.Count
    if mainFreeVars <> 0 then
        eprintfn
            "[fsharp-entry-free-vars] entry=%s names=[%s]"
            entryName
            (mainFreeVarNames |> Set.toList |> String.concat ",")
    printfn
        "fsharp-layout-entry-lower-timing inputs=%s entry=%s iterations=%d parseMs=%d buildMs=%d totalMs=%d mainFreeVars=%d"
        (String.concat "," inputs)
        entryName
        iterations
        swParse.ElapsedMilliseconds
        swBuild.ElapsedMilliseconds
        swTotal.ElapsedMilliseconds
        mainFreeVars
    0

let private diagnoseFSharpParserEntrySources inputs entryName fixtureName iterations =
    let fixture = parserFixtureByName fixtureName
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, cpsMetrics, linear, low), wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let cpsMetrics = CpsOptimize.measureProgram cps
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, cpsMetrics, linear, low), wholeProgram)
    let linearBuiltins, linearCalls = countLinearBuiltinsAndCalls linear
    let lowBuiltins, lowCalls = countLowBuiltinsAndCalls low
    printfn
        "fsharp-parser-entry-diagnostics fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d cpsNodes=%d cpsConts=%d linearNodes=%d lowNodes=%d functions=%d"
        fixtureName
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        cpsMetrics.Nodes
        cpsMetrics.Continuations
        (countLinearProgram linear)
        (countLowProgram low)
        low.Functions.Length
    printTopCounts "linear-builtins" 40 linearBuiltins
    printTopCounts "linear-direct-calls" 30 linearCalls
    printTopCounts "low-builtins" 40 lowBuiltins
    printTopCounts "low-direct-calls" 30 lowCalls
    let linearDetailRows = linearFunctionBuiltinDiagnosticRows linear
    let lowDetailRows = lowFunctionBuiltinDiagnosticRows low
    let linearRows = summarizeFunctionBuiltinDiagnosticRows linearDetailRows
    let lowRows = summarizeFunctionBuiltinDiagnosticRows lowDetailRows
    printTopFunctionNodes
        "linear-functions-by-nodes"
        20
        (linearRows |> List.map (fun (name, _, _, nodes) -> name, nodes))
    printTopFunctionTraffic "linear-functions-by-private-aggregate-traffic" 20 linearRows
    printFunctionBuiltinDetails "linear-function-builtin-detail" 10 8 5 linearDetailRows
    printTopFunctionNodes
        "low-functions-by-nodes"
        20
        (lowRows |> List.map (fun (name, _, _, nodes) -> name, nodes))
    printTopFunctionTraffic "low-functions-by-private-aggregate-traffic" 20 lowRows
    printFunctionBuiltinDetails "low-function-builtin-detail" 10 8 5 lowDetailRows
    0

let private compileLayoutDiagnosticStages hl =
    withFSharpWholeProgramGate (fun wholeProgram ->
        let optimizationContract = fsharpOptimizationContract wholeProgram
        let cfg = Pipeline.compileToCfg hl
        let cps = Pipeline.compileCfg cfg
        let cpsMetrics = CpsOptimize.measureProgram cps
        let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
        let low =
            withLowIROptimizationDisabled (fun () ->
                LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false)
        (cfg, cps, cpsMetrics, linear, low), wholeProgram, Environment.CurrentManagedThreadId)

let private diagnoseFSharpLayoutEntrySources inputs entryName iterations =
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
    let (cfg, cps, cpsMetrics, linear, low), wholeProgram, _ = compileLayoutDiagnosticStages hl
    let linearBuiltins, linearCalls = countLinearBuiltinsAndCalls linear
    let lowBuiltins, lowCalls = countLowBuiltinsAndCalls low
    printfn
        "fsharp-layout-entry-diagnostics inputs=%s entry=%s wholeProgram=%b iterations=%d lowirOptimized=false cpsNodes=%d cpsConts=%d linearNodes=%d lowNodes=%d functions=%d"
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        cpsMetrics.Nodes
        cpsMetrics.Continuations
        (countLinearProgram linear)
        (countLowProgram low)
        low.Functions.Length
    printTopCounts "linear-builtins" 40 linearBuiltins
    printTopCounts "linear-direct-calls" 30 linearCalls
    printTopCounts "low-builtins" 40 lowBuiltins
    printTopCounts "low-direct-calls" 30 lowCalls
    let linearDetailRows = linearFunctionBuiltinDiagnosticRows linear
    let lowDetailRows = lowFunctionBuiltinDiagnosticRows low
    let linearRows = summarizeFunctionBuiltinDiagnosticRows linearDetailRows
    let lowRows = summarizeFunctionBuiltinDiagnosticRows lowDetailRows
    printTopFunctionNodes
        "linear-functions-by-nodes"
        20
        (linearRows |> List.map (fun (name, _, _, nodes) -> name, nodes))
    printTopFunctionTraffic "linear-functions-by-private-aggregate-traffic" 20 linearRows
    printFunctionBuiltinDetails "linear-function-builtin-detail" 10 8 5 linearDetailRows
    printTopFunctionNodes
        "low-functions-by-nodes"
        20
        (lowRows |> List.map (fun (name, _, _, nodes) -> name, nodes))
    printTopFunctionTraffic "low-functions-by-private-aggregate-traffic" 20 lowRows
    printFunctionBuiltinDetails "low-function-builtin-detail" 10 8 5 lowDetailRows
    0

let private printLinearBody body =
    Js.IR.Linearity.writePrettyExpr System.Console.Out "" body
    System.Console.Out.WriteLine()

let private dumpLinearFSharpParserEntrySources inputs entryName fixtureName iterations filter =
    let fixture = parserFixtureByName fixtureName
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, linear), wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            (cfg, cps, linear), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fsharp-parser-entry-linear-dump fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
        fixtureName
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        filter
        linear.Functions.Length
    for f in linear.Functions do
        let label = Js.IR.Ident.toLabel f.Name
        if labelContains label then
            printfn "linear-function %s params=%s" label (f.Params |> List.map Js.IR.Ident.toLabel |> String.concat ",")
            printLinearBody f.Body
    if labelContains "main" then
        printfn "linear-main"
        printLinearBody linear.Main
    0

let private dumpLinearFSharpLayoutEntrySources inputs entryName iterations filter =
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
    let (cfg, cps, linear), wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            (cfg, cps, linear), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fsharp-layout-entry-linear-dump inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        filter
        linear.Functions.Length
    for f in linear.Functions do
        let label = Js.IR.Ident.toLabel f.Name
        if labelContains label then
            printfn "linear-function %s params=%s" label (f.Params |> List.map Js.IR.Ident.toLabel |> String.concat ",")
            printLinearBody f.Body
    if labelContains "main" then
        printfn "linear-main"
        printLinearBody linear.Main
    0

let private listLinearFSharpLayoutEntrySources inputs entryName iterations =
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
    let linear, wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            linear, wholeProgram)
    printfn
        "fsharp-layout-entry-linear-functions inputs=%s entry=%s wholeProgram=%b iterations=%d functions=%d"
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        linear.Functions.Length
    for f in linear.Functions do
        printfn "linear-function %s params=%d" (Js.IR.Ident.toLabel f.Name) f.Params.Length
    0

let private dumpLowFSharpParserEntrySources inputs entryName fixtureName iterations filter =
    let fixture = parserFixtureByName fixtureName
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, linear, low), wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, linear, low), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fsharp-parser-entry-low-dump fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
        fixtureName
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        filter
        low.Functions.Length
    for f in low.Functions do
        if labelContains f.Name then
            printfn
                "low-function %s params=%d this=%b env=%b direct=%b"
                f.Name
                f.Params.Length
                f.ThisParam
                f.EnvParam
                f.DirectCallAbi
            printfn "%A" f.Body
    if labelContains "main" then
        printfn "low-main"
        printfn "%A" low.Main
    0

let private dumpLowFSharpLayoutEntrySources inputs entryName iterations filter =
    setFSharpSources inputs
    let hl =
        buildHighLangEntry
            entryName
            [ intLit (int64 iterations) ]
    let (cfg, cps, linear, low), wholeProgram =
        withFSharpWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fsharpOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, linear, low), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fsharp-layout-entry-low-dump inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
        (String.concat "," inputs)
        entryName
        wholeProgram
        iterations
        filter
        low.Functions.Length
    for f in low.Functions do
        if labelContains f.Name then
            printfn
                "low-function %s params=%d this=%b env=%b direct=%b"
                f.Name
                f.Params.Length
                f.ThisParam
                f.EnvParam
                f.DirectCallAbi
            printfn "%A" f.Body
    if labelContains "main" then
        printfn "low-main"
        printfn "%A" low.Main
    0

let private benchmarkRender input iterations =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl, _, _ = buildWholeFileRender input
    let lowerMs = sw.ElapsedMilliseconds
    let cfg = Pipeline.compileToCfg hl
    let cfgMs = sw.ElapsedMilliseconds - lowerMs
    printfn "fsharp-benchmark input=%s lowerMs=%d cfgMs=%d mode=render" input lowerMs cfgMs
    Js.Program.ensureJitInitialized() |> ignore
    benchmarkPipelineFromCfg "fsharp-render" (Js.Compile.Compile.getBuiltinRegistry()) false false iterations cfg |> ignore
    0

let private benchmarkFSharpRuntime input iterations =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl, displayBase, displayBytes = buildWholeFileRender input
    let lowerMs = sw.ElapsedMilliseconds
    let displayPtr =
        if displayBase > 0L && displayBytes > 0L then
            let ptr = allocFixed displayBase displayBytes
            writeZeroes ptr (int displayBytes)
            Some ptr
        else
            None
    let readDisplayChecksum () =
        match displayPtr with
        | Some ptr ->
            let slots = min 8 (int (displayBytes / 8L))
            let mutable sum = 0L
            for i in 0 .. slots - 1 do
                sum <- sum + Marshal.ReadInt64(ptr + nativeint (i * 8))
            sum
        | None -> 0L
    let jit = Js.Program.ensureJitInitialized()
    let backend = X64Backend() :> IBackend
    let compileSw = System.Diagnostics.Stopwatch.StartNew()
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit hl.Main
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    compileSw.Stop()
    Js.Compile.Compile.runWithHeapNamed "fsharp-runtime-warmup" func |> ignore
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        let result = Js.Compile.Compile.runWithHeapNamed "fsharp-runtime-benchmark" func
        let displayChecksum = readDisplayChecksum()
        checksum <- checksum + if displayChecksum <> 0L then displayChecksum else result
    runSw.Stop()
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    printfn
        "fsharp-runtime-benchmark input=%s iterations=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f checksum=%d"
        input
        iterations
        lowerMs
        compileSw.Elapsed.TotalMilliseconds
        runSw.Elapsed.TotalMilliseconds
        runsPerSec
        checksum
    0

let private runWithRealJsRuntime (label: string) (m: HL.Module) =
    let jit = Js.Program.ensureJitInitialized()
    Js.Compile.Compile.compileCurriedCallbackExport jit "fsharp_js_export"
    for count in 0 .. 6 do
        Js.Compile.Compile.compileFixedArityCallbackExport jit (sprintf "fsharp_js_export%d" count) count
    let backend = X64Backend() :> IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit m.Main
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    Js.Compile.Compile.runWithHeapNamed label func

let private compileDomHiddenSlotGetterMethod jit builtinName slot =
    let thisIdent = Js.IR.Ident.gen "thisObj"
    let builtin : Js.Runtime.Builtins.Builtin = {
        Name = builtinName
        NameId = Js.IR.Ident.genStated builtinName Js.IR.Types.ValueKind.Value
        Parameters = [Js.IR.Ident.genStated "thisObj" Js.IR.Types.ValueKind.Value]
        Body = hiddenSlotGet (HL.Var thisIdent) slot
        Mode = Some Js.QuoteLang.Compile.LowLevelNoGc
    }
    let builtinAddr = Js.Compile.Compile.compileBuiltinNative jit builtin 1
    let adapterAddr = Js.Compile.Compile.compileJsMethodBuiltinAdapter0 jit builtinAddr
    int64 (Js.Compile.BridgeClass.createFunction adapterAddr)

let private compileDomMethod1 jit builtinName body =
    let builtin : Js.Runtime.Builtins.Builtin = {
        Name = builtinName
        NameId = Js.IR.Ident.genStated builtinName Js.IR.Types.ValueKind.Value
        Parameters = [Js.IR.Ident.genStated "thisObj" Js.IR.Types.ValueKind.Value; Js.IR.Ident.genStated "arg0" Js.IR.Types.ValueKind.Value]
        Body = body
        Mode = None
    }
    let builtinAddr = Js.Compile.Compile.compileBuiltinNative jit builtin 2
    let adapterAddr = Js.Compile.Compile.compileJsMethodBuiltinAdapter1 jit builtinAddr
    int64 (Js.Compile.BridgeClass.createFunction adapterAddr)

let private compileDomThisGetterMethod jit builtinName =
    let thisIdent = Js.IR.Ident.gen "thisObj"
    let builtin : Js.Runtime.Builtins.Builtin = {
        Name = builtinName
        NameId = Js.IR.Ident.genStated builtinName Js.IR.Types.ValueKind.Value
        Parameters = [Js.IR.Ident.genStated "thisObj" Js.IR.Types.ValueKind.Value]
        Body = HL.Var thisIdent
        Mode = Some Js.QuoteLang.Compile.LowLevelNoGc
    }
    let builtinAddr = Js.Compile.Compile.compileBuiltinNative jit builtin 1
    let adapterAddr = Js.Compile.Compile.compileJsMethodBuiltinAdapter0 jit builtinAddr
    int64 (Js.Compile.BridgeClass.createFunction adapterAddr)

let private compileDomHiddenSlotSetterMethod jit builtinName slot =
    let thisIdent = Js.IR.Ident.gen "thisObj"
    let valueIdent = Js.IR.Ident.gen "arg0"
    compileDomMethod1
        jit
        builtinName
        (DomLowering.dwHiddenSet (HL.Var thisIdent) slot (HL.Var valueIdent))

let private generatedIdent name =
    Js.IR.Ident.gen name

let private seqEffects effects result =
    List.foldBack (fun effect body -> HL.Let([generatedIdent "__effect"], effect, body)) effects result

let private jsNullBits = int64 Js.Value.Tagged.jsNull

let private jsNullLit = intLit jsNullBits

let private jsUndefinedBits = int64 Js.Value.Tagged.jsUndefined

let private jsUndefinedLit = intLit jsUndefinedBits

let private readGlobalPropertyWithHighLang jit name =
    let backend = X64Backend() :> IBackend
    let globalId = sourceIdent "__read_global"
    let m : HL.Module = {
        Main =
            HL.Let(
                [globalId],
                javaScriptValueBuiltin "load_global_this" [],
                HL.Return [javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit name]])
    }
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit m.Main
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    Js.Compile.Compile.runWithHeapNamed (sprintf "fsharp-renderer-read-global:%s" name) func

let private installDomApiMethods jit rootBits =
    let install name builtinName slot =
        let methodBits = compileDomHiddenSlotGetterMethod jit builtinName slot
        Js.Runtime.ObjectDef.defineProperty
            rootBits
            {
                Name = name
                Value = methodBits
                Flags = Js.Runtime.ObjectDef.PropertyFlags.method_
            }

    install
        DomSchema.DomNode.getLayoutWidth
        "fsharp_dom_get_layout_width"
        DomSchema.DomNode.widthSlot
    install
        DomSchema.DomNode.getLayoutHeight
        "fsharp_dom_get_layout_height"
        DomSchema.DomNode.heightSlot
    install
        DomSchema.DomNode.getInputDispatchCount
        "fsharp_dom_get_input_dispatch_count"
        DomSchema.DomNode.inputDispatchCountSlot
    install
        DomSchema.DomNode.getFetchDispatchCount
        "fsharp_dom_get_fetch_dispatch_count"
        DomSchema.DomNode.fetchDispatchCountSlot

/// A node JS created gets the fixture record's fixed layout before its first hidden slot.
let private hiddenSet obj slot value =
    DomLowering.dwHiddenSet obj slot value

let private hiddenGet obj slot =
    hiddenSlotGet obj slot

let private objectGet obj name =
    javaScriptInteropBuiltin "obj_get_by_val" [obj; stringLit name]

let private eq left right =
    HL.Op(ICmp(W64, Eq), [left; right])

let private ne left right =
    HL.Op(ICmp(W64, Ne), [left; right])

let private jsTrueLit =
    intLit (int64 Js.Value.Tagged.jsTrue)

let private jsFalseLit =
    intLit (int64 Js.Value.Tagged.jsFalse)

let private smiLit value =
    intLit (smi value)

let private stringEq left right =
    eq (sharedAbiBuiltin "str_eq" [left; right]) jsTrueLit

let private markNodeAndParentDirtyIR node result =
    let parentId = generatedIdent "dirtyParent"
    let parent = HL.Var parentId
    let markParent =
        HL.IfRawBool(
            eq parent jsNullLit,
            intLit 0L,
            HL.IfRawBool(
                eq parent jsUndefinedLit,
                intLit 0L,
                HL.IfRawBool(
                    eq parent (intLit 0L),
                    intLit 0L,
                    hiddenSet parent DomSchema.DomNode.dirtySlot (smiLit 1L))))
    HL.Let(
        [parentId],
        hiddenGet node DomSchema.DomNode.parentSlot,
        seqEffects
            [ hiddenSet node DomSchema.DomNode.dirtySlot (smiLit 1L)
              markParent ]
            result)

let private compileClassNameSetterMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let valueIdent = generatedIdent "arg0"
    compileDomMethod1
        jit
        "fsharp_dom_class_name_set"
        (seqEffects
            [ hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (HL.Var valueIdent) ]
            (markNodeAndParentDirtyIR (HL.Var thisIdent) (HL.Var valueIdent)))

let private compileClassListAddMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let tokenIdent = generatedIdent "arg0"
    compileDomMethod1
        jit
        "fsharp_dom_class_list_add"
        (seqEffects
            [ hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (HL.Var tokenIdent) ]
            (markNodeAndParentDirtyIR (HL.Var thisIdent) jsUndefinedLit))

let private compileClassListRemoveMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let tokenIdent = generatedIdent "arg0"
    let currentIdent = generatedIdent "className"
    let clear =
        HL.IfRawBool(
            stringEq (HL.Var currentIdent) (HL.Var tokenIdent),
            hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (stringLit ""),
            intLit 0L)
    compileDomMethod1
        jit
        "fsharp_dom_class_list_remove"
        (HL.Let(
            [currentIdent],
            hiddenGet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot,
            seqEffects [ clear ] (markNodeAndParentDirtyIR (HL.Var thisIdent) jsUndefinedLit)))

let private compileClassListContainsMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let tokenIdent = generatedIdent "arg0"
    let currentIdent = generatedIdent "className"
    compileDomMethod1
        jit
        "fsharp_dom_class_list_contains"
        (HL.Let(
            [currentIdent],
            hiddenGet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot,
            sharedAbiBuiltin "str_eq" [HL.Var currentIdent; HL.Var tokenIdent]))

let private compileClassListToggleMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let tokenIdent = generatedIdent "arg0"
    let currentIdent = generatedIdent "className"
    let clear =
        seqEffects
            [ hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (stringLit "") ]
            (markNodeAndParentDirtyIR (HL.Var thisIdent) jsFalseLit)
    let add =
        seqEffects
            [ hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (HL.Var tokenIdent) ]
            (markNodeAndParentDirtyIR (HL.Var thisIdent) jsTrueLit)
    compileDomMethod1
        jit
        "fsharp_dom_class_list_toggle"
        (HL.Let(
            [currentIdent],
            hiddenGet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot,
            HL.IfRawBool(stringEq (HL.Var currentIdent) (HL.Var tokenIdent), clear, add)))

let private detachChildFromParentIR parent child result =
    let findPrev = generatedIdent "findPrev"
    let current = generatedIdent "current"
    let currentNext = generatedIdent "currentNext"
    let firstChild = generatedIdent "detachFirstChild"
    let nextChild = generatedIdent "detachNextChild"
    let prevChild = generatedIdent "detachPrevChild"
    let lastChild = generatedIdent "detachLastChild"
    let findPrevBody =
        HL.IfRawBool(
            eq (HL.Var current) jsNullLit,
            jsNullLit,
            HL.Let(
                [currentNext],
                hiddenGet (HL.Var current) DomSchema.DomNode.nextSiblingSlot,
                HL.IfRawBool(
                    eq (HL.Var currentNext) child,
                    HL.Var current,
                    HL.PlainClosureCall(HL.Var findPrev, [HL.Var currentNext]))))
    let unlinkEffects =
        [ HL.IfRawBool(
              eq (HL.Var firstChild) child,
              hiddenSet parent DomSchema.DomNode.firstChildSlot (HL.Var nextChild),
              HL.IfRawBool(
                  ne (HL.Var prevChild) jsNullLit,
                  hiddenSet (HL.Var prevChild) DomSchema.DomNode.nextSiblingSlot (HL.Var nextChild),
                  intLit 0L))
          HL.IfRawBool(
              eq (HL.Var lastChild) child,
              hiddenSet parent DomSchema.DomNode.lastChildSlot (HL.Var prevChild),
              intLit 0L)
          hiddenSet child DomSchema.DomNode.parentSlot jsNullLit
          hiddenSet child DomSchema.DomNode.nextSiblingSlot jsNullLit
          hiddenSet parent DomSchema.DomNode.dirtySlot (intLit (smi 1L)) ]
    let unlink =
        HL.Let(
            [nextChild],
            hiddenGet child DomSchema.DomNode.nextSiblingSlot,
            HL.Let(
                [firstChild],
                hiddenGet parent DomSchema.DomNode.firstChildSlot,
                HL.Let(
                    [prevChild],
                    HL.IfRawBool(
                        eq (HL.Var firstChild) child,
                        jsNullLit,
                        HL.PlainClosureCall(HL.Var findPrev, [HL.Var firstChild])),
                    HL.Let(
                        [lastChild],
                        hiddenGet parent DomSchema.DomNode.lastChildSlot,
                        seqEffects unlinkEffects result))))
    HL.IfRawBool(
        eq parent jsNullLit,
        result,
        HL.IfRawBool(
            eq parent jsUndefinedLit,
            result,
            HL.IfRawBool(
                eq parent (intLit 0L),
                result,
                HL.LetRec([findPrev, HL.Params.plain [current], None, findPrevBody], unlink))))

let private compileRemoveChildMethod jit =
    let parent = generatedIdent "thisObj"
    let child = generatedIdent "arg0"
    let actualParent = generatedIdent "actualParent"
    let body =
        HL.Let(
            [actualParent],
            hiddenGet (HL.Var child) DomSchema.DomNode.parentSlot,
            HL.IfRawBool(
                eq (HL.Var actualParent) (HL.Var parent),
                detachChildFromParentIR (HL.Var parent) (HL.Var child) (HL.Var child),
                HL.Var child))
    compileDomMethod1 jit "fsharp_dom_remove_child" body

let private compileAppendChildMethod jit =
    let parent = generatedIdent "thisObj"
    let child = generatedIdent "arg0"
    let nodeType = generatedIdent "nodeType"
    let tagName = generatedIdent "tagName"
    let text = generatedIdent "text"
    let oldParent = generatedIdent "oldParent"
    let firstChild = generatedIdent "firstChild"
    let lastChild = generatedIdent "lastChild"
    let linkChild =
        HL.IfRawBool(
            eq (HL.Var firstChild) jsNullLit,
            hiddenSet (HL.Var parent) DomSchema.DomNode.firstChildSlot (HL.Var child),
            hiddenSet (HL.Var lastChild) DomSchema.DomNode.nextSiblingSlot (HL.Var child))
    let initKind =
        HL.IfRawBool(
            eq (HL.Var nodeType) (intLit (smi 3L)),
            hiddenSet (HL.Var child) DomSchema.NodeKind.fieldSlot (DomLowering.kindValue DomSchema.NodeKind.textTag DomSchema.NodeKind.textCase (HL.Var text)),
            hiddenSet (HL.Var child) DomSchema.NodeKind.fieldSlot (DomLowering.kindValue DomSchema.NodeKind.elementTag DomSchema.NodeKind.elementCase (HL.Var tagName)))
    // JavaScript-created fixture nodes are initialized once, on first attachment.
    // A reparented node keeps its immutable kind, children, layout and style state.
    let initializeChild =
        HL.IfRawBool(
            eq (hiddenGet (HL.Var child) DomSchema.NodeKind.fieldSlot) jsUndefinedLit,
            seqEffects
                ([ hiddenSet (HL.Var child) DomSchema.DomNode.firstChildSlot jsNullLit
                   hiddenSet (HL.Var child) DomSchema.DomNode.lastChildSlot jsNullLit
                   hiddenSet (HL.Var child) DomSchema.DomNode.pendingScriptSlot (stringLit "")
                   initKind ]
                 @ DomLowering.numericDefaultEffects (HL.Var child))
                (intLit 0L),
            intLit 0L)
    let effects =
        [ initializeChild
          linkChild
          hiddenSet (HL.Var parent) DomSchema.DomNode.lastChildSlot (HL.Var child)
          hiddenSet (HL.Var parent) DomSchema.DomNode.dirtySlot (intLit (smi 1L))
          hiddenSet (HL.Var child) DomSchema.DomNode.parentSlot (HL.Var parent)
          hiddenSet (HL.Var child) DomSchema.DomNode.nextSiblingSlot jsNullLit ]
    let body =
        HL.Let(
            [nodeType],
            objectGet (HL.Var child) "nodeType",
            HL.Let(
                [tagName],
                objectGet (HL.Var child) DomSchema.DomNode.localName,
                HL.Let(
                    [text],
                    hiddenGet (HL.Var child) DomSchema.DomNode.textSlot,
                    HL.Let(
                        [oldParent],
                        hiddenGet (HL.Var child) DomSchema.DomNode.parentSlot,
                        detachChildFromParentIR
                            (HL.Var oldParent)
                            (HL.Var child)
                            (HL.Let(
                                [firstChild],
                                hiddenGet (HL.Var parent) DomSchema.DomNode.firstChildSlot,
                                HL.Let(
                                    [lastChild],
                                    hiddenGet (HL.Var parent) DomSchema.DomNode.lastChildSlot,
                                    seqEffects effects (HL.Var child))))))))
    compileDomMethod1 jit "fsharp_dom_append_child" body

type DocumentWorldSurface = {
    WindowPrototype: int64
    DocumentPrototype: int64
    NodePrototype: int64
    ElementPrototype: int64
    TextPrototype: int64
}

let private installDocumentWorldPrototypeSurface jit =
    let pendingScriptSlot = DomSchema.DomNode.pendingScriptSlot
    let objectProto =
        Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ObjectProtoAddr)
    let defineProto name proto =
        Js.Runtime.ObjectDef.definePrototypeRaw {
            DebugName = Some name
            Prototype = Some proto
            SlotCapacity = Some 64
            Properties = []
        }

    let nodeProto = defineProto "DocumentWorld.Node.prototype" objectProto
    let documentProto = defineProto "DocumentWorld.Document.prototype" nodeProto
    let elementProto = defineProto "DocumentWorld.Element.prototype" nodeProto
    let textProto = defineProto "DocumentWorld.Text.prototype" nodeProto
    let windowProto = defineProto "DocumentWorld.Window.prototype" objectProto

    let method targetBits name methodBits =
        Js.Runtime.ObjectDef.defineProperty
            targetBits
            {
                Name = name
                Value = methodBits
                Flags = Js.Runtime.ObjectDef.PropertyFlags.method_
            }
    let accessorAttrs =
        Js.Runtime.JsEntityDef.PropertyAttrs.create false true true
    let accessor targetBits name getter setter =
        Js.Runtime.ObjectDef.defineAccessorProperty targetBits name getter setter accessorAttrs

    method
        nodeProto
        DomSchema.DomNode.appendChild
        (compileAppendChildMethod jit)
    method
        nodeProto
        DomSchema.DomNode.removeChild
        (compileRemoveChildMethod jit)
    method
        nodeProto
        DomSchema.DomNode.getFirstChild
        (compileDomHiddenSlotGetterMethod jit "fsharp_dom_get_first_child" DomSchema.DomNode.firstChildSlot)
    method
        nodeProto
        DomSchema.DomNode.getTextContent
        (compileDomHiddenSlotGetterMethod jit "fsharp_dom_get_text_content" DomSchema.DomNode.textSlot)
    method
        nodeProto
        DomSchema.DomNode.getPendingScriptSource
        (compileDomHiddenSlotGetterMethod jit "fsharp_dom_get_pending_script_source" pendingScriptSlot)
    method
        nodeProto
        DomSchema.DomNode.setPendingScriptSource
        (compileDomHiddenSlotSetterMethod jit "fsharp_dom_set_pending_script_source" pendingScriptSlot)
    installDomApiMethods jit nodeProto

    accessor
        nodeProto
        DomSchema.DomNode.firstChild
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_first_child_get" DomSchema.DomNode.firstChildSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.lastChild
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_last_child_get" DomSchema.DomNode.lastChildSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.nextSibling
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_next_sibling_get" DomSchema.DomNode.nextSiblingSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.parentNode
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_parent_node_get" DomSchema.DomNode.parentSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.textContent
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_text_content_get" DomSchema.DomNode.textSlot))
        (Some (compileDomHiddenSlotSetterMethod jit "fsharp_dom_text_content_set" DomSchema.DomNode.textSlot))
    accessor
        nodeProto
        DomSchema.DomNode.className
        (Some (compileDomHiddenSlotGetterMethod jit "fsharp_dom_class_name_get" DomSchema.DomNode.classNameSlot))
        (Some (compileClassNameSetterMethod jit))
    accessor
        elementProto
        DomSchema.DomNode.style
        (Some (compileDomThisGetterMethod jit "fsharp_dom_style_get"))
        None
    accessor
        elementProto
        DomSchema.DomNode.classList
        (Some (compileDomThisGetterMethod jit "fsharp_dom_class_list_get"))
        None
    method
        elementProto
        DomSchema.DomNode.classListAdd
        (compileClassListAddMethod jit)
    method
        elementProto
        DomSchema.DomNode.classListRemove
        (compileClassListRemoveMethod jit)
    method
        elementProto
        DomSchema.DomNode.classListContains
        (compileClassListContainsMethod jit)
    method
        elementProto
        DomSchema.DomNode.classListToggle
        (compileClassListToggleMethod jit)

    Js.Runtime.ObjectDef.publishGlobal DomSchema.Globals.nodePrototype nodeProto
    Js.Runtime.ObjectDef.publishGlobal DomSchema.Globals.documentPrototype documentProto
    Js.Runtime.ObjectDef.publishGlobal DomSchema.Globals.elementPrototype elementProto
    Js.Runtime.ObjectDef.publishGlobal DomSchema.Globals.textPrototype textProto
    Js.Runtime.ObjectDef.publishGlobal DomSchema.Globals.windowPrototype windowProto

    {
        WindowPrototype = windowProto
        DocumentPrototype = documentProto
        NodePrototype = nodeProto
        ElementPrototype = elementProto
        TextPrototype = textProto
    }

let private initDocumentBodyIR () =
    let pendingScriptSlot = DomSchema.DomNode.pendingScriptSlot
    let rootId = sourceIdent "__document_body"
    let globalId = sourceIdent "__document_global"
    let stores =
        [ hiddenSet (HL.Var rootId) DomSchema.NodeKind.fieldSlot (DomLowering.kindValue DomSchema.NodeKind.elementTag DomSchema.NodeKind.elementCase (stringLit "body"))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.parentSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.firstChildSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.lastChildSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.nextSiblingSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.textSlot (stringLit "")
          hiddenSet (HL.Var rootId) DomSchema.DomNode.classNameSlot (stringLit "")
          hiddenSet (HL.Var rootId) pendingScriptSlot (stringLit "") ]
        @ DomLowering.numericDefaultEffects (HL.Var rootId)
        @ [ hiddenSet (HL.Var rootId) DomSchema.DomNode.pendingInputSlot (intLit (smi 1L))
            hiddenSet (HL.Var rootId) DomSchema.DomNode.pendingFetchSlot (intLit (smi 1L)) ]
    HL.Let(
        [globalId],
        javaScriptValueBuiltin "load_global_this" [],
        HL.Let(
            [rootId],
            javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
            seqEffects stores (HL.Var rootId)))

let private runHighLangMain jit label expr =
    let backend = X64Backend() :> IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit expr
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    Js.Compile.Compile.runWithHeapNamed label func

let private readDomRootHiddenSlotWithHighLang jit label slot =
    let globalId = generatedIdent "__read_dom_root_global"
    let rootId = generatedIdent "__read_dom_root"
    runHighLangMain
        jit
        label
        (HL.Let(
            [globalId],
            javaScriptValueBuiltin "load_global_this" [],
            HL.Let(
                [rootId],
                javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
                HL.Return [hiddenGet (HL.Var rootId) slot])))

let private readCssTraceParsedScriptTextWithHighLang jit label =
    let globalId = generatedIdent "__read_script_global"
    let rootId = generatedIdent "__read_script_root"
    let textNodeId = generatedIdent "__read_script_text_node"
    let styleNodeId = generatedIdent "__read_script_style_node"
    let scriptNodeId = generatedIdent "__read_script_node"
    runHighLangMain
        jit
        label
        (HL.Let(
            [globalId],
            javaScriptValueBuiltin "load_global_this" [],
            HL.Let(
                [rootId],
                javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
                HL.Let(
                    [textNodeId],
                    hiddenGet (HL.Var rootId) DomSchema.DomNode.firstChildSlot,
                    HL.Let(
                        [styleNodeId],
                        hiddenGet (HL.Var textNodeId) DomSchema.DomNode.nextSiblingSlot,
                        HL.Let(
                            [scriptNodeId],
                            hiddenGet (HL.Var styleNodeId) DomSchema.DomNode.nextSiblingSlot,
                            HL.Return [hiddenGet (HL.Var scriptNodeId) DomSchema.DomNode.textSlot]))))))

/// `documentTick body` (or `layout body`) over the document body the smoke created.
let private buildWholeFileDocumentWorld (input: string) =
    TypedFrontend.withCachedProjects (fun () ->
        TypedLower.setSourcePaths (standaloneSourcePaths input)
        let entryName = if TypedLower.hasTopLevelFunction "documentTick" then "documentTick" else "layout"
        let root =
            javaScriptInteropBuiltin "obj_get_by_val" [ javaScriptValueBuiltin "load_global_this" []; stringLit DomSchema.Globals.domRoot ]
        let module' = buildTypedWholeFile input entryName [ root ] true
        let displayBase, displayBytes = displayConstants ()
        module', displayBase, displayBytes)

let private benchmarkDocumentWorld input iterations =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl, _, _ = buildWholeFileDocumentWorld input
    let lowerMs = sw.ElapsedMilliseconds
    // Document-world code uses JS heap builtins; initialize the runtime enough
    // for codegen to see the same builtin registry as runtime compiles.
    Js.Program.ensureJitInitialized() |> ignore
    let cfg = Pipeline.compileToCfg hl
    let cfgMs = sw.ElapsedMilliseconds - lowerMs
    printfn "fsharp-benchmark input=%s lowerMs=%d cfgMs=%d mode=document-world" input lowerMs cfgMs
    benchmarkPipelineFromCfg "document-world" (Js.Compile.Compile.getBuiltinRegistry()) true false iterations cfg |> ignore
    0

let private runDocumentWorldSmoke input outputSvg =
    let hl, displayBase, displayBytes = buildWholeFileDocumentWorld input
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit

    let setupSource =
        sprintf """
var DocumentPrototype = globalThis.%s;
var ElementPrototype = globalThis.%s;
var TextPrototype = globalThis.%s;
var WindowPrototype = globalThis.%s;
DocumentPrototype.%s = function (tagName) {
  var node = Object.create(ElementPrototype);
  node.nodeType = 1;
  node.%s = tagName;
  node.%s = "";
  node.%s = "";
  return node;
};
DocumentPrototype.%s = function (data) {
  var node = Object.create(TextPrototype);
  node.nodeType = 3;
  node.%s = "#text";
  node.%s = data;
  node.%s = "";
  node.%s = data;
  return node;
};
DocumentPrototype.__drainDeterministicInput = function () {
  var ring = this.__inputRing;
  var event = ring.current;
  if (ring.head < ring.tail && event) {
    this.__lastInputTarget = event.target;
    this.__lastInputType = event.type;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
DocumentPrototype.__drainDeterministicFetch = function () {
  var ring = this.__fetchRing;
  var response = ring.current;
  if (ring.head < ring.tail && response) {
    this.__lastFetchResponse = response;
    this.__lastFetchBody = response.body;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
var body = Object.create(ElementPrototype);
body.nodeType = 1;
body.%s = "body";
var document = Object.create(DocumentPrototype);
document.%s = body;
var window = Object.create(WindowPrototype);
window.%s = document;
var inputEvent = { type: "click", target: body, clientX: 24, clientY: 40, sequence: 1 };
var inputRing = { head: 0, tail: 1, current: inputEvent };
var fetchBody = { kind: "host-buffer-chain-view", chainId: 42, offset: 0, byteLength: 5, immutable: true };
var fetchResponse = { requestId: 7, status: 200, body: fetchBody };
var fetchRing = { head: 0, tail: 1, current: fetchResponse };
document.__inputRing = inputRing;
document.__fetchRing = fetchRing;
globalThis.%s = window;
globalThis.%s = document;
globalThis.%s = body;
globalThis.%s = body;
globalThis.%s = inputEvent;
globalThis.%s = inputRing;
globalThis.%s = fetchResponse;
globalThis.%s = fetchBody;
globalThis.%s = fetchRing;
document.__drainDeterministicInput();
document.__drainDeterministicFetch();
1;
"""
            DomSchema.Globals.documentPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.textPrototype
            DomSchema.Globals.windowPrototype
            DomSchema.DomNode.createElement
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.createTextNode
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.data
            DomSchema.DomNode.localName
            DomSchema.DomNode.body
            DomSchema.Globals.document
            DomSchema.Globals.window
            DomSchema.Globals.document
            DomSchema.Globals.domRoot
            DomSchema.Globals.domSame
            DomSchema.Globals.fakeInput
            DomSchema.Globals.fakeInputRing
            DomSchema.Globals.fakeFetch
            DomSchema.Globals.fakeFetchBody
            DomSchema.Globals.fakeFetchRing
    let setupResult =
        Js.Compile.Compile.compileSource jit setupSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-js-setup"

    let bodyInit =
        runHighLangMain jit "document-world-body-init" (initDocumentBodyIR ())

    let mutateSource =
        sprintf """
var el = document.%s("div");
var text = "hello";
var second = document.%s("span");
var secondText = "world";
var textNode = document.%s("copy");
globalThis.%s = el;
globalThis.%s = text;
globalThis.%s = second;
globalThis.%s = secondText;
globalThis.%s = textNode;
el.%s = text;
second.%s = secondText;
document.%s.%s(el);
document.%s.%s(second);
document.%s.%s(textNode);
document.%s.%s(second);
document.%s.%s(second);
document.%s.%s(textNode);
1;
"""
            DomSchema.DomNode.createElement
            DomSchema.DomNode.createElement
            DomSchema.DomNode.createTextNode
            DomSchema.Globals.scriptElement
            DomSchema.Globals.scriptText
            DomSchema.Globals.scriptSecondElement
            DomSchema.Globals.scriptSecondText
            DomSchema.Globals.scriptTextNode
            DomSchema.DomNode.textContent
            DomSchema.DomNode.textContent
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
            DomSchema.DomNode.body
            DomSchema.DomNode.removeChild
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
    let mutateResult =
        Js.Compile.Compile.compileSource jit mutateSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-js-mutate"

    let layoutResult = runHighLangMain jit "document-world-fsharp-document-tick" hl.Main
    let cleanTickResult = runHighLangMain jit "document-world-fsharp-document-tick-clean" hl.Main
    let opCount = int layoutResult
    let rects =
        if opCount > 0 then readRects displayPtr displayBytes opCount
        else []
    writeSvg outputSvg rects
    let rendererOutput = Path.ChangeExtension(outputSvg, ".renderer.ppm")
    let rendererFramebuffer = renderRectsWithRenderer rects
    writePpm rendererOutput rendererFramebuffer
    let rendererVerify = verifyDocumentWorldRendererPixels rendererFramebuffer

    let verifySource =
        sprintf """
var child = document.%s.%s;
var second = child.%s;
var textNode = second.%s;
var input = globalThis.%s;
var inputRing = globalThis.%s;
var fetch = globalThis.%s;
var fetchBody = globalThis.%s;
var fetchRing = globalThis.%s;
(window.%s === document &&
 document === globalThis.%s &&
 document.%s === globalThis.%s &&
 child === globalThis.%s &&
 second === globalThis.%s &&
 textNode === globalThis.%s &&
 document.%s.%s === textNode &&
 second.%s === textNode &&
 textNode.%s === null &&
 child.%s === globalThis.%s &&
 second.%s === globalThis.%s &&
 textNode.%s === "copy" &&
 child.%s === document.%s &&
 second.%s === document.%s &&
 textNode.%s === document.%s &&
 Object.getPrototypeOf(document.%s) === globalThis.%s &&
 Object.getPrototypeOf(child) === globalThis.%s &&
 Object.getPrototypeOf(second) === globalThis.%s &&
 Object.getPrototypeOf(textNode) === globalThis.%s &&
 child.%s() === 96 &&
 child.%s() === 32 &&
 second.%s() === 88 &&
 second.%s() === 28 &&
 textNode.%s() === 72 &&
 textNode.%s() === 20 &&
 document.__lastInputTarget === document.%s &&
 document.__lastInputType === "click" &&
 input.target === document.%s &&
 inputRing.current === input &&
 inputRing.head === 1 &&
 inputRing.tail === 1 &&
 document.__lastFetchResponse === fetch &&
 document.__lastFetchBody === fetchBody &&
 fetch.body === fetchBody &&
 fetchBody.kind === "host-buffer-chain-view" &&
 fetchBody.chainId === 42 &&
 fetchBody.offset === 0 &&
 fetchBody.byteLength === 5 &&
 fetchBody.immutable === true &&
 fetchBody.bytes === undefined &&
 fetchBody.data === undefined &&
 fetchRing.current === fetch &&
 fetchRing.head === 1 &&
 fetchRing.tail === 1 &&
 document.%s.%s() === 320 &&
 document.%s.%s() === 204) ? 1 : 0;
"""
            DomSchema.DomNode.body
            DomSchema.DomNode.firstChild
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.Globals.fakeInput
            DomSchema.Globals.fakeInputRing
            DomSchema.Globals.fakeFetch
            DomSchema.Globals.fakeFetchBody
            DomSchema.Globals.fakeFetchRing
            DomSchema.Globals.document
            DomSchema.Globals.document
            DomSchema.DomNode.body
            DomSchema.Globals.domSame
            DomSchema.Globals.scriptElement
            DomSchema.Globals.scriptSecondElement
            DomSchema.Globals.scriptTextNode
            DomSchema.DomNode.body
            DomSchema.DomNode.lastChild
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.textContent
            DomSchema.Globals.scriptText
            DomSchema.DomNode.textContent
            DomSchema.Globals.scriptSecondText
            DomSchema.DomNode.textContent
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.body
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.textPrototype
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.body
            DomSchema.DomNode.body
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutHeight
    let verifyResult =
        Js.Compile.Compile.compileSource jit verifySource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-js-verify"

    if verifyResult <> jsOne then
        let runCheck label source =
            let result =
                Js.Compile.Compile.compileSource jit source
                |> Js.Compile.Compile.runWithHeapNamed (sprintf "document-world-debug-%s" label)
            printfn "document-world debug %s=0x%X" label result
        runCheck "window-document" "window.document === document ? 1 : 0;"
        runCheck "document-global" "document === globalThis.document ? 1 : 0;"
        runCheck "body-identity" "document.body === globalThis.__domSame ? 1 : 0;"
        runCheck "child-identity" "document.body.firstChild === globalThis.__documentWorldElement ? 1 : 0;"
        runCheck "second-identity" "document.body.firstChild.nextSibling === globalThis.__documentWorldSecondElement ? 1 : 0;"
        runCheck "text-node-identity" "document.body.firstChild.nextSibling.nextSibling === globalThis.__documentWorldTextNode ? 1 : 0;"
        runCheck "last-child" "document.body.lastChild === globalThis.__documentWorldTextNode ? 1 : 0;"
        runCheck "text-content" "globalThis.__documentWorldElement.textContent === \"hello\" ? 1 : 0;"
        runCheck "text-saved" "globalThis.__documentWorldElement.textContent === globalThis.__documentWorldText ? 1 : 0;"
        runCheck "second-text-saved" "globalThis.__documentWorldSecondElement.textContent === globalThis.__documentWorldSecondText ? 1 : 0;"
        runCheck "text-node-content" "globalThis.__documentWorldTextNode.textContent === \"copy\" ? 1 : 0;"
        runCheck "text-hidden-saved" "globalThis.__documentWorldElement.getTextContent() === globalThis.__documentWorldText ? 1 : 0;"
        runCheck "text-accessor-hidden" "globalThis.__documentWorldElement.textContent === globalThis.__documentWorldElement.getTextContent() ? 1 : 0;"
        runCheck "text-own" "globalThis.__documentWorldElement.hasOwnProperty(\"textContent\") ? 1 : 0;"
        runCheck "text-in" "(\"textContent\" in globalThis.__documentWorldElement) ? 1 : 0;"
        runCheck "text-raw" "globalThis.__documentWorldElement.textContent;"
        runCheck "text-hidden-raw" "globalThis.__documentWorldElement.getTextContent();"
        runCheck "text-saved-raw" "globalThis.__documentWorldText;"
        runCheck "text-len" "globalThis.__documentWorldElement.textContent.length === 5 ? 1 : 0;"
        runCheck "text-c0" "globalThis.__documentWorldElement.textContent.charCodeAt(0) === 104 ? 1 : 0;"
        runCheck "text-c4" "globalThis.__documentWorldElement.textContent.charCodeAt(4) === 111 ? 1 : 0;"
        runCheck "parent-node" "globalThis.__documentWorldElement.parentNode === document.body ? 1 : 0;"
        runCheck "second-parent-node" "globalThis.__documentWorldSecondElement.parentNode === document.body ? 1 : 0;"
        runCheck "text-node-parent" "globalThis.__documentWorldTextNode.parentNode === document.body ? 1 : 0;"
        runCheck "body-proto" "Object.getPrototypeOf(document.body) === globalThis.__documentWorldElementPrototype ? 1 : 0;"
        runCheck "child-proto" "Object.getPrototypeOf(globalThis.__documentWorldElement) === globalThis.__documentWorldElementPrototype ? 1 : 0;"
        runCheck "text-node-proto" "Object.getPrototypeOf(globalThis.__documentWorldTextNode) === globalThis.__documentWorldTextPrototype ? 1 : 0;"
        runCheck "child-width" "globalThis.__documentWorldElement.getLayoutWidth() === 96 ? 1 : 0;"
        runCheck "child-height" "globalThis.__documentWorldElement.getLayoutHeight() === 32 ? 1 : 0;"
        runCheck "second-width" "globalThis.__documentWorldSecondElement.getLayoutWidth() === 88 ? 1 : 0;"
        runCheck "second-height" "globalThis.__documentWorldSecondElement.getLayoutHeight() === 28 ? 1 : 0;"
        runCheck "text-node-width" "globalThis.__documentWorldTextNode.getLayoutWidth() === 72 ? 1 : 0;"
        runCheck "text-node-height" "globalThis.__documentWorldTextNode.getLayoutHeight() === 20 ? 1 : 0;"
        runCheck "input-target" "document.__lastInputTarget === document.body ? 1 : 0;"
        runCheck "input-ring" "globalThis.__documentWorldFakeInputRing.head === 1 ? 1 : 0;"
        runCheck "fetch-body" "document.__lastFetchBody === globalThis.__documentWorldFakeFetchBody ? 1 : 0;"
        runCheck "fetch-handle" "globalThis.__documentWorldFakeFetchBody.chainId === 42 ? 1 : 0;"
        runCheck "fetch-no-bytes" "globalThis.__documentWorldFakeFetchBody.bytes === undefined ? 1 : 0;"
        runCheck "body-width" "document.body.getLayoutWidth() === 320 ? 1 : 0;"
        runCheck "body-height" "document.body.getLayoutHeight() === 204 ? 1 : 0;"

    printfn "document-world setup=0x%X expected=0x%X" setupResult jsOne
    printfn "document-world bodyInit=0x%X object=globalThis.%s" bodyInit DomSchema.Globals.domRoot
    printfn "document-world mutate=0x%X expected=0x%X" mutateResult jsOne
    printfn "document-world layoutResult=%d expected=4 rects=%d" layoutResult rects.Length
    printfn "document-world cleanTickResult=%d expected=0" cleanTickResult
    printfn "document-world jsVerify=0x%X expected=0x%X" verifyResult jsOne
    printfn "document-world prototypes window=0x%X document=0x%X node=0x%X element=0x%X text=0x%X"
        surface.WindowPrototype
        surface.DocumentPrototype
        surface.NodePrototype
        surface.ElementPrototype
        surface.TextPrototype
    printfn "document-world displayBase=0x%X displayBytes=%d svg=%s" displayBase displayBytes outputSvg
    printfn "document-world rendererVerify=%b rendererPpm=%s size=%dx%d"
        rendererVerify
        rendererOutput
        rendererFramebuffer.W
        rendererFramebuffer.H

    if setupResult = jsOne && mutateResult = jsOne && layoutResult = 4L && cleanTickResult = 0L && verifyResult = jsOne && rects.Length = 4 && rendererVerify then
        printfn "document-world=ok input=%s" input
        0
    else
        eprintfn "document-world=failed input=%s" input
        1

let private runDocumentWorldTraceSmoke input outputSvg =
    let hl, displayBase, displayBytes = buildWholeFileDocumentWorld input
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit
    let traceChain = createTraceHostChain 73001 traceHtmlFixture
    let fetchedHtml = readTraceHostChainUtf8 traceChain
    let traceParts = extractTraceHtmlParts fetchedHtml

    let setupSource =
        sprintf """
var DocumentPrototype = globalThis.%s;
var ElementPrototype = globalThis.%s;
var TextPrototype = globalThis.%s;
var WindowPrototype = globalThis.%s;
DocumentPrototype.%s = function (tagName) {
  var node = Object.create(ElementPrototype);
  node.nodeType = 1;
  node.%s = tagName;
  node.%s = "";
  node.%s = "";
  return node;
};
DocumentPrototype.%s = function (data) {
  var node = Object.create(TextPrototype);
  node.nodeType = 3;
  node.%s = "#text";
  node.%s = data;
  node.%s = "";
  node.%s = data;
  return node;
};
DocumentPrototype.__drainDeterministicInput = function () {
  var ring = this.__inputRing;
  var event = ring.current;
  if (ring.head < ring.tail && event) {
    this.__lastInputTarget = event.target;
    this.__lastInputType = event.type;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
DocumentPrototype.__drainDeterministicFetch = function () {
  var ring = this.__fetchRing;
  var response = ring.current;
  if (ring.head < ring.tail && response) {
    this.__lastFetchResponse = response;
    this.__lastFetchBody = response.body;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
var body = Object.create(ElementPrototype);
body.nodeType = 1;
body.%s = "body";
var document = Object.create(DocumentPrototype);
document.%s = body;
var window = Object.create(WindowPrototype);
window.%s = document;
var inputEvent = { type: "load", target: body, sequence: 1 };
var inputRing = { head: 0, tail: 1, current: inputEvent };
var fetchBody = { kind: "host-buffer-chain-view", chainId: %d, offset: 0, byteLength: %d, immutable: true };
var fetchResponse = { requestId: 31, status: 200, url: "trace://document/index.html", contentType: "text/html", body: fetchBody };
var fetchRing = { head: 0, tail: 1, current: fetchResponse };
document.__inputRing = inputRing;
document.__fetchRing = fetchRing;
globalThis.%s = window;
globalThis.%s = document;
globalThis.%s = body;
globalThis.%s = body;
globalThis.%s = fetchResponse;
globalThis.%s = fetchBody;
globalThis.%s = fetchRing;
document.__drainDeterministicInput();
document.__drainDeterministicFetch();
1;
"""
            DomSchema.Globals.documentPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.textPrototype
            DomSchema.Globals.windowPrototype
            DomSchema.DomNode.createElement
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.createTextNode
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.data
            DomSchema.DomNode.localName
            DomSchema.DomNode.body
            DomSchema.Globals.document
            traceChain.Id
            traceChain.Length
            DomSchema.Globals.window
            DomSchema.Globals.document
            DomSchema.Globals.domRoot
            DomSchema.Globals.domSame
            DomSchema.Globals.traceFetch
            DomSchema.Globals.traceFetchBody
            DomSchema.Globals.traceFetchRing
    let setupResult =
        Js.Compile.Compile.compileSource jit setupSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-trace-js-setup"

    let bodyInit =
        runHighLangMain jit "document-world-trace-body-init" (initDocumentBodyIR ())

    let parserSource =
        sprintf """
var htmlTextNode = document.%s(%s);
globalThis.%s = htmlTextNode;
document.%s.%s(htmlTextNode);
var parsedScriptNode = document.%s("script");
parsedScriptNode.%s = %s;
globalThis.%s = parsedScriptNode;
document.%s.%s(parsedScriptNode);
1;
"""
            DomSchema.DomNode.createTextNode
            (jsQuote traceParts.BodyText)
            DomSchema.Globals.traceHtmlTextNode
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
            DomSchema.DomNode.createElement
            DomSchema.DomNode.textContent
            (jsQuote traceParts.Script)
            DomSchema.Globals.traceScriptNode
            DomSchema.DomNode.body
            DomSchema.DomNode.appendChild
    let parserResult =
        Js.Compile.Compile.compileSource jit parserSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-trace-html-parser"

    let scriptRunSource = traceParts.Script + "\n1;"
    let scriptRunResult =
        Js.Compile.Compile.compileSource jit scriptRunSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-trace-js-script"

    let layoutResult = runHighLangMain jit "document-world-trace-fsharp-document-tick" hl.Main
    let cleanTickResult = runHighLangMain jit "document-world-trace-fsharp-document-tick-clean" hl.Main
    let opCount = int layoutResult
    let rects =
        if opCount > 0 then readRects displayPtr displayBytes opCount
        else []
    writeSvg outputSvg rects
    let rendererOutput = Path.ChangeExtension(outputSvg, ".renderer.ppm")
    let rendererFramebuffer = renderRectsWithRenderer rects
    writePpm rendererOutput rendererFramebuffer
    let rendererVerify = verifyTraceDocumentWorldRendererPixels rendererFramebuffer

    let verifySource =
        sprintf """
var htmlTextNode = globalThis.%s;
var parsedScriptNode = globalThis.%s;
var scriptBox = globalThis.%s;
var scriptText = globalThis.%s;
var fetch = globalThis.%s;
var fetchBody = globalThis.%s;
var fetchRing = globalThis.%s;
(window.%s === document &&
 document === globalThis.%s &&
 document.%s === globalThis.%s &&
 document.%s.%s === htmlTextNode &&
 htmlTextNode.%s === parsedScriptNode &&
 parsedScriptNode.%s === scriptBox &&
 scriptBox.%s === scriptText &&
 document.%s.%s === scriptText &&
 htmlTextNode.%s === %s &&
 parsedScriptNode.%s === %s &&
 scriptBox.%s === "script text" &&
 scriptText.%s === "js text" &&
 globalThis.%s === 1 &&
 htmlTextNode.%s === document.%s &&
 parsedScriptNode.%s === document.%s &&
 scriptBox.%s === document.%s &&
 scriptText.%s === document.%s &&
 Object.getPrototypeOf(htmlTextNode) === globalThis.%s &&
 Object.getPrototypeOf(parsedScriptNode) === globalThis.%s &&
 Object.getPrototypeOf(scriptBox) === globalThis.%s &&
 Object.getPrototypeOf(scriptText) === globalThis.%s &&
 htmlTextNode.%s() === 72 &&
 htmlTextNode.%s() === 20 &&
 parsedScriptNode.%s() === 88 &&
 parsedScriptNode.%s() === 28 &&
 scriptBox.%s() === 88 &&
 scriptBox.%s() === 28 &&
 scriptText.%s() === 72 &&
 scriptText.%s() === 20 &&
 document.__lastInputTarget === document.%s &&
 document.__lastInputType === "load" &&
 document.__lastFetchResponse === fetch &&
 document.__lastFetchBody === fetchBody &&
 fetch.body === fetchBody &&
 fetch.url === "trace://document/index.html" &&
 fetch.contentType === "text/html" &&
 fetchBody.kind === "host-buffer-chain-view" &&
 fetchBody.chainId === %d &&
 fetchBody.offset === 0 &&
 fetchBody.byteLength === %d &&
 fetchBody.immutable === true &&
 fetchBody.bytes === undefined &&
 fetchBody.data === undefined &&
 fetchRing.current === fetch &&
 fetchRing.head === 1 &&
 fetchRing.tail === 1 &&
 document.%s.%s() === 320 &&
 document.%s.%s() === 204) ? 1 : 0;
"""
            DomSchema.Globals.traceHtmlTextNode
            DomSchema.Globals.traceScriptNode
            DomSchema.Globals.traceScriptElement
            DomSchema.Globals.traceScriptTextNode
            DomSchema.Globals.traceFetch
            DomSchema.Globals.traceFetchBody
            DomSchema.Globals.traceFetchRing
            DomSchema.Globals.document
            DomSchema.Globals.document
            DomSchema.DomNode.body
            DomSchema.Globals.domSame
            DomSchema.DomNode.body
            DomSchema.DomNode.firstChild
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.body
            DomSchema.DomNode.lastChild
            DomSchema.DomNode.textContent
            (jsQuote traceParts.BodyText)
            DomSchema.DomNode.textContent
            (jsQuote traceParts.Script)
            DomSchema.DomNode.textContent
            DomSchema.DomNode.textContent
            DomSchema.Globals.traceScriptRan
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.Globals.textPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.textPrototype
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.body
            traceChain.Id
            traceChain.Length
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutHeight
    let verifyResult =
        Js.Compile.Compile.compileSource jit verifySource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-trace-js-verify"

    if verifyResult <> jsOne then
        let runCheck label source =
            let result =
                Js.Compile.Compile.compileSource jit source
                |> Js.Compile.Compile.runWithHeapNamed (sprintf "document-world-trace-debug-%s" label)
            printfn "document-world-trace debug %s=0x%X" label result
        runCheck "script-ran" (sprintf "globalThis.%s === 1 ? 1 : 0;" DomSchema.Globals.traceScriptRan)
        runCheck "html-text" (sprintf "globalThis.%s.textContent === %s ? 1 : 0;" DomSchema.Globals.traceHtmlTextNode (jsQuote traceParts.BodyText))
        runCheck "script-element" (sprintf "globalThis.%s.textContent === \"script text\" ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-text-node" (sprintf "globalThis.%s.textContent === \"js text\" ? 1 : 0;" DomSchema.Globals.traceScriptTextNode)
        runCheck "fetch-handle" (sprintf "globalThis.%s.chainId === %d ? 1 : 0;" DomSchema.Globals.traceFetchBody traceChain.Id)
        runCheck "fetch-no-bytes" (sprintf "globalThis.%s.bytes === undefined ? 1 : 0;" DomSchema.Globals.traceFetchBody)
        runCheck "body-width" "document.body.getLayoutWidth() === 320 ? 1 : 0;"
        runCheck "body-height" "document.body.getLayoutHeight() === 204 ? 1 : 0;"

    printfn "document-world-trace setup=0x%X expected=0x%X" setupResult jsOne
    printfn "document-world-trace bodyInit=0x%X object=globalThis.%s" bodyInit DomSchema.Globals.domRoot
    printfn "document-world-trace parser=0x%X expected=0x%X htmlText=%s" parserResult jsOne traceParts.BodyText
    printfn "document-world-trace script=0x%X expected=0x%X scriptBytes=%d" scriptRunResult jsOne traceParts.Script.Length
    printfn "document-world-trace layoutResult=%d expected=5 rects=%d" layoutResult rects.Length
    printfn "document-world-trace cleanTickResult=%d expected=0" cleanTickResult
    printfn "document-world-trace jsVerify=0x%X expected=0x%X" verifyResult jsOne
    printfn "document-world-trace prototypes window=0x%X document=0x%X node=0x%X element=0x%X text=0x%X"
        surface.WindowPrototype
        surface.DocumentPrototype
        surface.NodePrototype
        surface.ElementPrototype
        surface.TextPrototype
    printfn "document-world-trace chainId=%d segments=%d byteLength=%d descriptorOnly=true"
        traceChain.Id
        traceChain.Segments.Length
        traceChain.Length
    printfn "document-world-trace displayBase=0x%X displayBytes=%d svg=%s" displayBase displayBytes outputSvg
    printfn "document-world-trace rendererVerify=%b rendererPpm=%s size=%dx%d"
        rendererVerify
        rendererOutput
        rendererFramebuffer.W
        rendererFramebuffer.H

    if
        setupResult = jsOne &&
        parserResult = jsOne &&
        scriptRunResult = jsOne &&
        layoutResult = 5L &&
        cleanTickResult = 0L &&
        verifyResult = jsOne &&
        rects.Length = 5 &&
        rendererVerify
    then
        printfn "document-world-trace=ok input=%s" input
        0
    else
        eprintfn "document-world-trace=failed input=%s" input
        1

let private runDocumentWorldCssTraceSmoke input outputSvg =
    let hl, displayBase, displayBytes = buildWholeFileDocumentWorld input
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit
    let traceChain = createTraceHostChain 73002 traceCssHtmlFixture
    let fetchedHtml = readTraceHostChainUtf8 traceChain

    let setupSource =
        sprintf """
var DocumentPrototype = globalThis.%s;
var ElementPrototype = globalThis.%s;
var TextPrototype = globalThis.%s;
var WindowPrototype = globalThis.%s;
DocumentPrototype.%s = function (tagName) {
  var node = Object.create(ElementPrototype);
  node.nodeType = 1;
  node.%s = tagName;
  node.%s = "";
  node.%s = "";
  return node;
};
DocumentPrototype.%s = function (data) {
  var node = Object.create(TextPrototype);
  node.nodeType = 3;
  node.%s = "#text";
  node.%s = data;
  node.%s = "";
  node.%s = data;
  return node;
};
DocumentPrototype.__drainDeterministicInput = function () {
  var ring = this.__inputRing;
  var event = ring.current;
  if (ring.head < ring.tail && event) {
    this.__lastInputTarget = event.target;
    this.__lastInputType = event.type;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
DocumentPrototype.__drainDeterministicFetch = function () {
  var ring = this.__fetchRing;
  var response = ring.current;
  if (ring.head < ring.tail && response) {
    this.__lastFetchResponse = response;
    this.__lastFetchBody = response.body;
    ring.head = ring.head + 1;
    return 1;
  }
  return 0;
};
var body = Object.create(ElementPrototype);
body.nodeType = 1;
body.%s = "body";
var document = Object.create(DocumentPrototype);
document.%s = body;
var window = Object.create(WindowPrototype);
window.%s = document;
var inputEvent = { type: "load", target: body, sequence: 1 };
var inputRing = { head: 0, tail: 1, current: inputEvent };
var fetchBody = { kind: "host-buffer-chain-view", chainId: %d, offset: 0, byteLength: %d, immutable: true };
var fetchResponse = { requestId: 41, status: 200, url: "trace://document/css.html", contentType: "text/html", body: fetchBody };
var fetchRing = { head: 0, tail: 1, current: fetchResponse };
document.__inputRing = inputRing;
document.__fetchRing = fetchRing;
globalThis.%s = window;
globalThis.%s = document;
globalThis.%s = body;
globalThis.%s = body;
globalThis.%s = fetchResponse;
globalThis.%s = fetchBody;
globalThis.%s = fetchRing;
document.__drainDeterministicInput();
document.__drainDeterministicFetch();
1;
"""
            DomSchema.Globals.documentPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.textPrototype
            DomSchema.Globals.windowPrototype
            DomSchema.DomNode.createElement
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.createTextNode
            DomSchema.DomNode.localName
            DomSchema.DomNode.textContent
            DomSchema.DomNode.className
            DomSchema.DomNode.data
            DomSchema.DomNode.localName
            DomSchema.DomNode.body
            DomSchema.Globals.document
            traceChain.Id
            traceChain.Length
            DomSchema.Globals.window
            DomSchema.Globals.document
            DomSchema.Globals.domRoot
            DomSchema.Globals.domSame
            DomSchema.Globals.traceFetch
            DomSchema.Globals.traceFetchBody
            DomSchema.Globals.traceFetchRing
    let setupResult =
        Js.Compile.Compile.compileSource jit setupSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-css-trace-js-setup"

    let bodyInit =
        runHighLangMain jit "document-world-css-trace-body-init" (initDocumentBodyIR ())

    let sourceInstall =
        sprintf """
document.%s.%s = %s;
1;
"""
            DomSchema.DomNode.body
            DomSchema.DomNode.textContent
            (jsQuote fetchedHtml)
    let sourceInstallResult =
        Js.Compile.Compile.compileSource jit sourceInstall
        |> Js.Compile.Compile.runWithHeapNamed "document-world-css-trace-source-install"

    let parseTickResult = runHighLangMain jit "document-world-css-trace-fsharp-parse" hl.Main

    let pendingScriptSlot =
        DomSchema.DomNode.pendingScriptSlot
    let pendingScriptBits =
        readDomRootHiddenSlotWithHighLang
            jit
            "document-world-css-trace-pending-script-read"
            pendingScriptSlot
    let pendingScriptOpt =
        Js.Runtime.Builtins.tryDecodeTaggedString pendingScriptBits
    let parsedScriptBits =
        readCssTraceParsedScriptTextWithHighLang
            jit
            "document-world-css-trace-parsed-script-read"
    let parsedScriptOpt =
        Js.Runtime.Builtins.tryDecodeTaggedString parsedScriptBits
    let scriptSourceKind =
        if pendingScriptOpt.IsSome then "pending-body-slot" else "parsed-script-node"
    let pendingScript =
        pendingScriptOpt
        |> Option.orElse parsedScriptOpt
        |> Option.defaultValue ""
    let scriptRunSource = pendingScript + "\n1;"
    let scriptRunResult =
        Js.Compile.Compile.compileSource jit scriptRunSource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-css-trace-js-script"

    let scriptClearResult =
        Js.Compile.Compile.compileSource jit (sprintf "document.body.%s(\"\"); 1;" DomSchema.DomNode.setPendingScriptSource)
        |> Js.Compile.Compile.runWithHeapNamed "document-world-css-trace-pending-script-clear"

    let layoutResult = runHighLangMain jit "document-world-css-trace-fsharp-layout" hl.Main
    let cleanTickResult = runHighLangMain jit "document-world-css-trace-fsharp-clean" hl.Main
    let opCount = int layoutResult
    let rects =
        if opCount > 0 then readRects displayPtr displayBytes opCount
        else []
    writeSvg outputSvg rects
    let rendererOutput = Path.ChangeExtension(outputSvg, ".renderer.ppm")
    let rendererFramebuffer = renderRectsWithRenderer rects
    writePpm rendererOutput rendererFramebuffer
    let rendererVerify = verifyCssTraceDocumentWorldRendererPixels rendererFramebuffer

    let verifySource =
        sprintf """
var htmlTextNode = document.%s.%s;
var styleNode = htmlTextNode.%s;
var parsedScriptNode = styleNode.%s;
var scriptBox = parsedScriptNode.%s;
var fetch = globalThis.%s;
var fetchBody = globalThis.%s;
var fetchRing = globalThis.%s;
var pendingScriptAfter = document.%s.%s();
(window.%s === document &&
 document === globalThis.%s &&
 document.%s === globalThis.%s &&
 htmlTextNode.%s === "Trace CSS text" &&
 styleNode.%s === %s &&
 parsedScriptNode.%s === %s &&
 scriptBox === globalThis.%s &&
 scriptBox.%s === "card" &&
 scriptBox.classList === scriptBox &&
 scriptBox.classList.contains("card") === true &&
 scriptBox.style === scriptBox &&
 scriptBox.style.width === "160px" &&
 scriptBox.style.height === "40px" &&
 scriptBox.style.backgroundColor === "rgb(20, 120, 220)" &&
 scriptBox.%s === "script text" &&
 (pendingScriptAfter === "" || pendingScriptAfter === undefined) &&
 globalThis.%s === 1 &&
 document.%s.%s === scriptBox &&
 htmlTextNode.%s === document.%s &&
 styleNode.%s === document.%s &&
 parsedScriptNode.%s === document.%s &&
 scriptBox.%s === document.%s &&
 Object.getPrototypeOf(htmlTextNode) === globalThis.%s &&
 Object.getPrototypeOf(styleNode) === globalThis.%s &&
 Object.getPrototypeOf(parsedScriptNode) === globalThis.%s &&
 Object.getPrototypeOf(scriptBox) === globalThis.%s &&
 htmlTextNode.%s() === 72 &&
 htmlTextNode.%s() === 20 &&
 styleNode.%s() === 88 &&
 styleNode.%s() === 28 &&
 parsedScriptNode.%s() === 88 &&
 parsedScriptNode.%s() === 28 &&
 scriptBox.%s() === 160 &&
 scriptBox.%s() === 40 &&
 document.__lastInputTarget === document.%s &&
 document.__lastInputType === "load" &&
 document.__lastFetchResponse === fetch &&
 document.__lastFetchBody === fetchBody &&
 fetch.body === fetchBody &&
 fetch.url === "trace://document/css.html" &&
 fetch.contentType === "text/html" &&
 fetchBody.kind === "host-buffer-chain-view" &&
 fetchBody.chainId === %d &&
 fetchBody.offset === 0 &&
 fetchBody.byteLength === %d &&
 fetchBody.immutable === true &&
 fetchBody.bytes === undefined &&
 fetchBody.data === undefined &&
 fetchRing.current === fetch &&
 fetchRing.head === 1 &&
 fetchRing.tail === 1 &&
 document.%s.%s() === 320 &&
 document.%s.%s() === 204) ? 1 : 0;
"""
            DomSchema.DomNode.body
            DomSchema.DomNode.firstChild
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.DomNode.nextSibling
            DomSchema.Globals.traceFetch
            DomSchema.Globals.traceFetchBody
            DomSchema.Globals.traceFetchRing
            DomSchema.DomNode.body
            DomSchema.DomNode.getPendingScriptSource
            DomSchema.Globals.document
            DomSchema.Globals.document
            DomSchema.DomNode.body
            DomSchema.Globals.domSame
            DomSchema.DomNode.textContent
            DomSchema.DomNode.textContent
            (jsQuote traceCssStyleFixture)
            DomSchema.DomNode.textContent
            (jsQuote traceCssScriptFixture)
            DomSchema.Globals.traceScriptElement
            DomSchema.DomNode.className
            DomSchema.DomNode.textContent
            DomSchema.Globals.traceScriptRan
            DomSchema.DomNode.body
            DomSchema.DomNode.lastChild
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.DomNode.parentNode
            DomSchema.DomNode.body
            DomSchema.Globals.textPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.Globals.elementPrototype
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
            DomSchema.DomNode.body
            traceChain.Id
            traceChain.Length
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.body
            DomSchema.DomNode.getLayoutHeight
    let verifyResult =
        Js.Compile.Compile.compileSource jit verifySource
        |> Js.Compile.Compile.runWithHeapNamed "document-world-css-trace-js-verify"

    if verifyResult <> jsOne then
        let runCheck label source =
            let result =
                Js.Compile.Compile.compileSource jit source
                |> Js.Compile.Compile.runWithHeapNamed (sprintf "document-world-css-trace-debug-%s" label)
            printfn "document-world-css-trace debug %s=0x%X" label result
        runCheck "script-ran" (sprintf "globalThis.%s === 1 ? 1 : 0;" DomSchema.Globals.traceScriptRan)
        runCheck "text-node" "document.body.firstChild.textContent === \"Trace CSS text\" ? 1 : 0;"
        runCheck "style-node" (sprintf "document.body.firstChild.nextSibling.textContent === %s ? 1 : 0;" (jsQuote traceCssStyleFixture))
        runCheck "script-node" (sprintf "document.body.firstChild.nextSibling.nextSibling.textContent === %s ? 1 : 0;" (jsQuote traceCssScriptFixture))
        runCheck "script-class" (sprintf "globalThis.%s.className === \"card\" ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-class-list" (sprintf "globalThis.%s.classList === globalThis.%s ? 1 : 0;" DomSchema.Globals.traceScriptElement DomSchema.Globals.traceScriptElement)
        runCheck "script-class-contains" (sprintf "globalThis.%s.classList.contains(\"card\") === true ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-style" (sprintf "globalThis.%s.style === globalThis.%s ? 1 : 0;" DomSchema.Globals.traceScriptElement DomSchema.Globals.traceScriptElement)
        runCheck "script-style-own-width" (sprintf "globalThis.%s.hasOwnProperty(\"width\") ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-style-width-in" (sprintf "(\"width\" in globalThis.%s) ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-style-width" (sprintf "globalThis.%s.style.width === \"160px\" ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-style-height" (sprintf "globalThis.%s.style.height === \"40px\" ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-style-background" (sprintf "globalThis.%s.style.backgroundColor === \"rgb(20, 120, 220)\" ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "pending-script-cleared" (sprintf "(document.body.%s() === \"\" || document.body.%s() === undefined) ? 1 : 0;" DomSchema.DomNode.getPendingScriptSource DomSchema.DomNode.getPendingScriptSource)
        runCheck "script-width" (sprintf "globalThis.%s.getLayoutWidth() === 160 ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "script-height" (sprintf "globalThis.%s.getLayoutHeight() === 40 ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "last-child" (sprintf "document.body.lastChild === globalThis.%s ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "text-parent" "document.body.firstChild.parentNode === document.body ? 1 : 0;"
        runCheck "style-parent" "document.body.firstChild.nextSibling.parentNode === document.body ? 1 : 0;"
        runCheck "script-node-parent" "document.body.firstChild.nextSibling.nextSibling.parentNode === document.body ? 1 : 0;"
        runCheck "script-parent" (sprintf "globalThis.%s.parentNode === document.body ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "text-proto" "Object.getPrototypeOf(document.body.firstChild) === globalThis.__documentWorldTextPrototype ? 1 : 0;"
        runCheck "style-proto" "Object.getPrototypeOf(document.body.firstChild.nextSibling) === globalThis.__documentWorldElementPrototype ? 1 : 0;"
        runCheck "script-node-proto" "Object.getPrototypeOf(document.body.firstChild.nextSibling.nextSibling) === globalThis.__documentWorldElementPrototype ? 1 : 0;"
        runCheck "script-proto" (sprintf "Object.getPrototypeOf(globalThis.%s) === globalThis.__documentWorldElementPrototype ? 1 : 0;" DomSchema.Globals.traceScriptElement)
        runCheck "body-width" "document.body.getLayoutWidth() === 320 ? 1 : 0;"
        runCheck "body-height" "document.body.getLayoutHeight() === 204 ? 1 : 0;"
        runCheck "fetch-handle" (sprintf "globalThis.%s.chainId === %d ? 1 : 0;" DomSchema.Globals.traceFetchBody traceChain.Id)
        runCheck "fetch-no-bytes" (sprintf "globalThis.%s.bytes === undefined ? 1 : 0;" DomSchema.Globals.traceFetchBody)

    printfn "document-world-css-trace setup=0x%X expected=0x%X" setupResult jsOne
    printfn "document-world-css-trace bodyInit=0x%X object=globalThis.%s" bodyInit DomSchema.Globals.domRoot
    printfn "document-world-css-trace sourceInstall=0x%X expected=0x%X" sourceInstallResult jsOne
    printfn "document-world-css-trace parseTickResult=%d expected=%d" parseTickResult documentWorldNeedScriptStatus
    printfn "document-world-css-trace pendingScript=0x%X decoded=%b parsedScript=0x%X parsedDecoded=%b source=%s bytes=%d expectedBytes=%d"
        pendingScriptBits
        pendingScriptOpt.IsSome
        parsedScriptBits
        parsedScriptOpt.IsSome
        scriptSourceKind
        pendingScript.Length
        traceCssScriptFixture.Length
    printfn "document-world-css-trace script=0x%X expected=0x%X" scriptRunResult jsOne
    printfn "document-world-css-trace scriptClear=0x%X expected=0x%X" scriptClearResult jsOne
    printfn "document-world-css-trace layoutResult=%d expected=5 rects=%d" layoutResult rects.Length
    printfn "document-world-css-trace cleanTickResult=%d expected=0" cleanTickResult
    printfn "document-world-css-trace jsVerify=0x%X expected=0x%X" verifyResult jsOne
    printfn "document-world-css-trace prototypes window=0x%X document=0x%X node=0x%X element=0x%X text=0x%X"
        surface.WindowPrototype
        surface.DocumentPrototype
        surface.NodePrototype
        surface.ElementPrototype
        surface.TextPrototype
    printfn "document-world-css-trace chainId=%d segments=%d byteLength=%d descriptorOnly=true"
        traceChain.Id
        traceChain.Segments.Length
        traceChain.Length
    printfn "document-world-css-trace displayBase=0x%X displayBytes=%d svg=%s" displayBase displayBytes outputSvg
    printfn "document-world-css-trace rendererVerify=%b rendererPpm=%s size=%dx%d"
        rendererVerify
        rendererOutput
        rendererFramebuffer.W
        rendererFramebuffer.H

    if
        setupResult = jsOne &&
        sourceInstallResult = jsOne &&
        parseTickResult = documentWorldNeedScriptStatus &&
        pendingScript = traceCssScriptFixture &&
        scriptRunResult = jsOne &&
        scriptClearResult = jsOne &&
        layoutResult = 5L &&
        cleanTickResult = 0L &&
        verifyResult = jsOne &&
        rects.Length = 5 &&
        rendererVerify
    then
        printfn "document-world-css-trace=ok input=%s" input
        0
    else
        eprintfn "document-world-css-trace=failed input=%s" input
        1

let private runSharedDomApiSmoke input =
    let hl = buildWholeFileSharedDomApi input
    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L

    let setupSource =
        sprintf """
function createElement(tagName) {
  var node = {
    nodeType: 1,
    localName: tagName
  };
  return node;
}
globalThis.%s = createElement("div");
globalThis.%s = globalThis.%s;
1;
"""
            DomSchema.Globals.domRoot
            DomSchema.Globals.domSame
            DomSchema.Globals.domRoot
    let setup = Js.Compile.Compile.compileSource jit setupSource
    let setupResult = Js.Compile.Compile.runWithHeapNamed "shared-dom-api-js-setup" setup
    let domRoot = readGlobalPropertyWithHighLang jit DomSchema.Globals.domRoot
    installDomApiMethods jit domRoot

    let backend = X64Backend() :> IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit hl.Main
    let layoutFunc = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    let layoutResult = Js.Compile.Compile.runWithHeapNamed "shared-dom-api-fsharp-layout" layoutFunc

    let verifySource =
        sprintf """
var node = globalThis.%s;
(node === globalThis.%s &&
 node.%s() === 641 &&
 node.%s() === 360) ? 1 : 0;
"""
            DomSchema.Globals.domRoot
            DomSchema.Globals.domSame
            DomSchema.DomNode.getLayoutWidth
            DomSchema.DomNode.getLayoutHeight
    let verify = Js.Compile.Compile.compileSource jit verifySource
    let verifyResult = Js.Compile.Compile.runWithHeapNamed "shared-dom-api-js-verify" verify
    if verifyResult <> jsOne then
        let methodWidthSource =
            sprintf "globalThis.%s.%s();"
                DomSchema.Globals.domRoot
                DomSchema.DomNode.getLayoutWidth
        let methodHeightSource =
            sprintf "globalThis.%s.%s();"
                DomSchema.Globals.domRoot
                DomSchema.DomNode.getLayoutHeight
        let identitySource =
            sprintf "globalThis.%s === globalThis.%s ? 1 : 0;"
                DomSchema.Globals.domRoot
                DomSchema.Globals.domSame
        let localNameSource =
            sprintf "globalThis.%s.localName === \"div\" ? 1 : 0;"
                DomSchema.Globals.domRoot
        let widthCompareSource =
            sprintf "globalThis.%s.%s() === 641 ? 1 : 0;"
                DomSchema.Globals.domRoot
                DomSchema.DomNode.getLayoutWidth
        let heightCompareSource =
            sprintf "globalThis.%s.%s() === 360 ? 1 : 0;"
                DomSchema.Globals.domRoot
                DomSchema.DomNode.getLayoutHeight
        let methodWidth =
            Js.Compile.Compile.compileSource jit methodWidthSource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-method-width"
        let methodHeight =
            Js.Compile.Compile.compileSource jit methodHeightSource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-method-height"
        let identity =
            Js.Compile.Compile.compileSource jit identitySource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-identity"
        let localName =
            Js.Compile.Compile.compileSource jit localNameSource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-local-name"
        let widthCompare =
            Js.Compile.Compile.compileSource jit widthCompareSource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-width-compare"
        let heightCompare =
            Js.Compile.Compile.compileSource jit heightCompareSource
            |> Js.Compile.Compile.runWithHeapNamed "shared-dom-api-debug-height-compare"
        let runRawHiddenRead label slot =
            let globalId = sourceIdent (sprintf "__debug_%s_global" label)
            let rootId = sourceIdent (sprintf "__debug_%s_root" label)
            let m : HL.Module = {
                Main =
                    HL.Let(
                        [globalId],
                        javaScriptValueBuiltin "load_global_this" [],
                        HL.Let(
                            [rootId],
                            javaScriptInteropBuiltin "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
                            HL.Return [hiddenSlotGet (HL.Var rootId) slot]))
            }
            let addr = Js.Compile.Compile.compileIRToMachineCode backend jit m.Main
            let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
            Js.Compile.Compile.runWithHeapNamed (sprintf "shared-dom-api-debug-raw-%s" label) func
        let rawWidth = runRawHiddenRead "width" DomSchema.DomNode.widthSlot
        let rawHeight = runRawHiddenRead "height" DomSchema.DomNode.heightSlot
        printfn "shared-dom-api debug methodWidth=0x%X methodHeight=0x%X rawWidth=0x%X rawHeight=0x%X identity=0x%X localName=0x%X widthCompare=0x%X heightCompare=0x%X"
            methodWidth
            methodHeight
            rawWidth
            rawHeight
            identity
            localName
            widthCompare
            heightCompare

    printfn "shared-dom-api setup=0x%X expected=0x%X" setupResult jsOne
    printfn "shared-dom-api layoutResult=%d expected=1" layoutResult
    printfn "shared-dom-api jsVerify=0x%X expected=0x%X" verifyResult jsOne
    if setupResult = jsOne && layoutResult = 1L && verifyResult = jsOne then
        printfn "shared-dom-api=ok input=%s object=globalThis.%s"
            input
            DomSchema.Globals.domRoot
        0
    else
        eprintfn "shared-dom-api=failed input=%s" input
        1

let private requirePinnedContract condition message =
    if not condition then
        failwithf "pinned contract check failed: %s" message

let private checkPinnedContracts () =
    let optimizationContract = fsharpOptimizationContract false

    Js.Program.ensureJitInitialized() |> ignore
    let builtinSamples =
        [ "str_eq"
          "arr_get_index"
          "hidden_slot_get"
          "hidden_slot_get_ic"
          "hidden_slot_set" ]
    builtinSamples
    |> List.iter (fun name ->
        requirePinnedContract
            (optimizationContract.IsPinnedRuntimeContract name)
            (sprintf "runtime builtin '%s' must be pinned" name))
    requirePinnedContract
        (not (optimizationContract.IsPinnedRuntimeContract "__private_parser_helper"))
        "private generated helpers must not look like pinned runtime builtins"

    printfn
        "pinned-contracts=ok builtinSamples=%d"
        builtinSamples.Length
    0

let private requireFSharpSignedness condition message =
    if not condition then
        failwithf "F# signedness check failed: %s" message

let private requireFSharpIntCompare expectedWidth expectedUnsigned expectedCmp expr message =
    match expr with
    | Ops.FSharpOp(Ops.FSharpIntCompare(actualWidth, actualUnsigned, actualCmp), _) ->
        requireFSharpSignedness
            ((actualWidth, actualUnsigned, actualCmp) = (expectedWidth, expectedUnsigned, expectedCmp))
            (sprintf
                "%s: expected F# int compare (%A,%b,%A), got (%A,%b,%A)"
                message
                expectedWidth
                expectedUnsigned
                expectedCmp
                actualWidth
                actualUnsigned
                actualCmp)
    | other ->
        requireFSharpSignedness false (sprintf "%s: expected F# int compare, got %A" message other)

let private requireFSharpIntBinary expectedWidth expectedUnsigned expectedOp expr message =
    match expr with
    | Ops.FSharpOp(Ops.FSharpIntBinary(actualWidth, actualUnsigned, actualOp), _) ->
        requireFSharpSignedness
            ((actualWidth, actualUnsigned, actualOp) = (expectedWidth, expectedUnsigned, expectedOp))
            (sprintf
                "%s: expected F# int binary (%A,%b,%A), got (%A,%b,%A)"
                message
                expectedWidth
                expectedUnsigned
                expectedOp
                actualWidth
                actualUnsigned
                actualOp)
    | other ->
        requireFSharpSignedness false (sprintf "%s: expected F# int binary, got %A" message other)

let private requireFSharpIntUnary expectedWidth expectedUnsigned expectedOp expr message =
    match expr with
    | Ops.FSharpOp(Ops.FSharpIntUnary(actualWidth, actualUnsigned, actualOp), _) ->
        requireFSharpSignedness
            ((actualWidth, actualUnsigned, actualOp) = (expectedWidth, expectedUnsigned, expectedOp))
            (sprintf
                "%s: expected F# int unary (%A,%b,%A), got (%A,%b,%A)"
                message
                expectedWidth
                expectedUnsigned
                expectedOp
                actualWidth
                actualUnsigned
                actualOp)
    | other ->
        requireFSharpSignedness false (sprintf "%s: expected F# int unary, got %A" message other)

let private requireFSharpIntMinMax expectedWidth expectedUnsigned expectedOp expr message =
    match expr with
    | Ops.FSharpOp(Ops.FSharpIntMinMax(actualWidth, actualUnsigned, actualOp), _) ->
        requireFSharpSignedness
            ((actualWidth, actualUnsigned, actualOp) = (expectedWidth, expectedUnsigned, expectedOp))
            (sprintf
                "%s: expected F# int min/max (%A,%b,%A), got (%A,%b,%A)"
                message
                expectedWidth
                expectedUnsigned
                expectedOp
                actualWidth
                actualUnsigned
                actualOp)
    | other ->
        requireFSharpSignedness false (sprintf "%s: expected F# int min/max, got %A" message other)

let private checkFSharpSignedness () =
    let signedValue n = { Expr = intLit n; Shape = signedInt32Shape }
    let unsignedValue n = { Expr = intLit n; Shape = unsignedInt32Shape }
    let signedA = signedValue -1L
    let signedB = signedValue 2L
    let unsignedA = unsignedValue 0xFFFFFFFFL
    let unsignedB = unsignedValue 2L

    requireFSharpIntCompare W32 false Lt (numericCompare (ICmp(W64, Lt)) 0L [signedA; signedB]).Expr "signed comparison"
    requireFSharpIntCompare W32 true Lt (numericCompare (ICmp(W64, Lt)) 0L [unsignedA; unsignedB]).Expr "unsigned comparison"
    requireFSharpIntBinary W32 true Ops.IntDiv (numericBinary (IDiv W64) 3L [unsignedA; unsignedB]).Expr "unsigned division"
    requireFSharpIntBinary W32 true Ops.IntRem (numericBinary (IRem W64) 4L [unsignedA; unsignedB]).Expr "unsigned remainder"
    requireFSharpIntUnary W32 false Ops.IntNeg (numericUnaryNeg signedA).Expr "signed unary negation"
    requireFSharpIntUnary W32 false Ops.IntAbs (numericAbs signedA).Expr "signed absolute value"
    requireFSharpIntMinMax W32 false Ops.IntMin (numericMinMax (ICmp(W64, Lt)) 0L [signedA; signedB]).Expr "signed minimum"
    requireFSharpIntMinMax W32 true Ops.IntMax (numericMinMax (ICmp(W64, Gt)) 2L [unsignedA; unsignedB]).Expr "unsigned maximum"
    match coerceIntExpr W64 signedA.Expr signedA.Shape with
    | HL.Op(IShr W64, [HL.Op(IShl W64, [_; HL.Lit(HL.LInt 32L)]); HL.Lit(HL.LInt 32L)]) -> ()
    | other -> failwithf "F# signedness check failed: signed int32 widening used %A" other

    match coerceIntExpr W64 unsignedA.Expr unsignedA.Shape with
    | HL.Op(IAnd W64, [_; HL.Lit(HL.LInt 0xFFFFFFFFL)]) -> ()
    | other -> failwithf "F# signedness check failed: unsigned int32 widening used %A" other

    let displayBaseLiteral = 0x560000000000L
    let displayBaseValue = { Expr = intLit displayBaseLiteral; Shape = shapeOfIntLiteral displayBaseLiteral }
    requireFSharpSignedness
        (shapeOfIntLiteral 42L = int32Shape)
        "small integer literals should keep compact int32 shape"
    requireFSharpSignedness
        (shapeOfIntLiteral displayBaseLiteral = int64Shape)
        "large integer literals must keep int64 shape"
    requireFSharpIntBinary W64 false Ops.IntAdd (numericBinary (IAdd W64) 0L [displayBaseValue; signedValue 64L]).Expr "large literal address arithmetic"

    printfn "fsharp-signedness=ok"
    0

let private requireFSharpEquality condition message =
    if not condition then
        failwithf "F# equality check failed: %s" message

/// Keep path components backwards; build text only for an emitted diagnostic.
let private displayPath path = String.concat "/" ("<main>" :: List.rev path)

let private inspectHighLang onFunction onLet predicate root =
    let work = System.Collections.Generic.Stack<_>()
    let visit path expr = work.Push(Choice1Of2(path, expr))
    visit [] root
    let mutable found = false
    while not found && work.Count <> 0 do
        match work.Pop() with
        | Choice2Of2(path, (name, parameters, rest, body)) ->
            onFunction path name parameters rest body
            visit (Js.IR.Ident.name name :: path) body
        | Choice1Of2(path, expr) ->
            found <- predicate expr
            if not found then
                let push child = visit path child
                let many children = for child in List.rev children do push child
                match expr with
                | HL.LetRec(bindings, body) ->
                    push body
                    for binding in List.rev bindings do work.Push(Choice2Of2(path, binding))
                | HL.Let(names, value, body) ->
                    onLet path names value
                    push body
                    visit ("let" :: path) value
                | HL.Seq(a, b) | HL.Store(_, a, b) | HL.JsPropGetDyn(a, b) | HL.JsPropSet(a, _, b) ->
                    push b; push a
                | HL.IfRawBool(a, b, c) | HL.IfTaggedBool(a, b, c) | HL.JsPropSetDyn(a, b, c) ->
                    push c; push b; push a
                | HL.Lambda(_, _, body) | HL.Block body | HL.Loop body | HL.Set(_, body)
                | HL.Load(_, _, body) | HL.JsPropGet(body, _) | HL.ICGet(body, _, _) -> push body
                | HL.Return xs | HL.Break(_, xs) | HL.Op(_, xs) | HL.JsOp(_, xs)
                | HL.SemanticBuiltin(_, xs) | HL.Intrinsic(_, xs) | HL.JsNewArray xs | HL.Throw(_, xs) -> many xs
                | HL.RuntimeCall(fn, xs) | HL.JsCall(fn, xs) | HL.PlainClosureCall(fn, xs) | HL.WasmCall(fn, xs) ->
                    many xs; push fn
                | HL.Try(body, catches, catchAll) ->
                    catchAll |> Option.iter push
                    for _, _, handler in List.rev catches do push handler
                    push body
                | HL.Lit _ | HL.Var _ | HL.Continue _ -> ()
    found

let private exprContains predicate expr =
    inspectHighLang (fun _ _ _ _ _ -> ()) (fun _ _ _ -> ()) predicate expr

/// Each case is a separate process: a checker or compiler stack overflow cannot
/// terminate the gate, and the boundary file survives a fatal child exit.
let private stackTestChild phase depth directory =
    let caller = Environment.CurrentManagedThreadId
    let sameThread () =
        if Environment.CurrentManagedThreadId <> caller then
            failwithf "%s changed compiler threads (%d -> %d)" phase caller Environment.CurrentManagedThreadId
    let boundary (step: string) =
        File.WriteAllText(Path.Combine(directory, "boundary"), step)
        printfn "compiler-stack case=%s depth=%d boundary=%s" phase depth step
    let require predicate message = if not predicate then failwith message
    boundary "fixture"
    match phase with
    | "appliers" ->
        let path = Path.Combine(directory, "StackAppliers.fs")
        File.WriteAllText(path, "module StackAppliers\nlet first (xs: int list) = List.map (fun (x: int) -> x + 711001) xs\nlet second (xs: int list) = List.map (fun (x: int) -> 711002 - x) xs\nlet composed (xs: int list) = List.map ((fun (x: int) -> x + 711001) >> (fun x -> 711002 - x)) xs\n")
        setFSharpSources [path]
        TypedFrontend.withCachedProjects (fun () ->
            boundary "upstream-closed-appliers"
            let checkedProject = TypedFrontend.parseAndCheckFSharpMany [path]
            let lambdas = System.Collections.Generic.Dictionary<string, FSharp.Compiler.Symbols.FSharpExpr>()
            for file in checkedProject.AssemblyContents.ImplementationFiles do
                TypedFrontend.iterLeafDeclarations (function
                    | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(m, _, body) when m.CompiledName = "first" || m.CompiledName = "second" ->
                        let work = System.Collections.Generic.Stack<FSharp.Compiler.Symbols.FSharpExpr>()
                        work.Push body
                        while not (lambdas.ContainsKey m.CompiledName) && work.Count <> 0 do
                            let node = TypedFrontend.stripDebugPoints (work.Pop())
                            match node with
                            | FSharp.Compiler.Symbols.FSharpExprPatterns.Lambda _ -> lambdas[m.CompiledName] <- node
                            | _ -> for child in node.ImmediateSubExpressions do work.Push child
                    | _ -> ()) file.Declarations
            let check expected body =
                let mutable count = 0
                inspectHighLang (fun _ _ _ _ _ -> sameThread ()) (fun _ _ _ -> ()) (fun node ->
                    match node with
                    | HL.Lit(HL.LInt ((711001L | 711002L) as value)) ->
                        require (value = (if count % 2 = 0 then 711001L else 711002L)) "composed appliers ran out of order"
                        count <- count + 1
                    | _ -> ()
                    false) body |> ignore
                require (count = expected) (sprintf "expected %d applications, found %d" expected count)
            boundary "typed-composition-recognition"
            TypedLower.buildEntryMain "composed" [intLit 0L] |> check 2
            boundary "typed-composed-applier-driver"
            TypedLower.checkComposedApplier depth lambdas["first"] lambdas["second"] |> check depth)
    | "structural" ->
        boundary "structural-helper-DFS"
        TypedLower.checkStructuralStack depth
    | "packages" ->
        boundary "package-dependency-closure"
        ProjectResolve.checkPackageStack depth directory
    | "shapes" ->
        let nested leaf =
            let mutable value = leaf
            for i = 1 to depth do
                value <- if i % 2 = 0 then ArrayValue value else OptionValue value
            value
        let expected = nested unsignedInt32Shape
        let unknown = nested UnknownValue
        let table = System.Collections.Generic.Dictionary<_, _>(shapeComparer)
        boundary "shape-merge"
        table[expected] <- 1
        for merge in [mergeValueShape; mergeBranchValueShape] do
            let actual = merge unknown (nested unsignedInt32Shape)
            require (equalValueShapes actual expected && table.ContainsKey actual) "shape merge/hash lost a layer or signedness"
        require (not (table.ContainsKey(nested signedInt32Shape))) "shape key conflated signed and unsigned leaves"
        // Linear-size DAGs with 2^depth paths, sharing within each side but
        // not between sides. A pair cache must still distinguish the last leaf.
        let shared leaf =
            let mutable s = leaf
            for _ = 1 to depth do s <- TupleValue [s; s]
            s
        boundary "independent-shape-DAGs"
        let leftDag = shared unsignedInt32Shape
        require (equalValueShapes leftDag (shared unsignedInt32Shape)) "independent shape DAGs differ"
        require (not (equalValueShapes leftDag (shared signedInt32Shape))) "different DAG leaves compare equal"
        let merged = mergeValueShape (shared UnknownValue) (shared unsignedInt32Shape)
        require (equalValueShapes merged leftDag) "merging equal subshapes changed the DAG"
        match merged with
        | TupleValue [a; b] -> require (obj.ReferenceEquals(a, b)) "merge duplicated a shared child"
        | _ -> failwith "missing DAG root"
        table[leftDag] <- 2
        require (table[shared unsignedInt32Shape] = 2) "shape DAG key could not be retrieved"
        let mutable arrow = StringValue
        for i = depth downto 1 do arrow <- FunctionValue([IntValue(W32, if i % 2 = 0 then Signed else Unsigned)], arrow)
        let ps, result = flattenCurriedFunctionShape arrow
        require (result = StringValue && ps.Length = depth) "curried result or arity changed"
        ps |> List.iteri (fun i s -> require (s = (if i % 2 = 0 then unsignedInt32Shape else signedInt32Shape)) "curried parameter order changed")
    | "types" ->
        // Build closed checker types using a checked template, not deeply nested
        // source syntax: this separates FCS parsing from our type/shape walk.
        let path = Path.Combine(directory, "ShapeTypes.fs")
        File.WriteAllText(path, "module ShapeTypes\nlet template (item: 'a option) (seed: uint32) = seed\nlet other () = 0\n")
        boundary "upstream-type-template"
        let project = TypedFrontend.parseAndCheckFSharpMany [path]
        let mutable template = None
        let mutable other = None
        for file in project.AssemblyContents.ImplementationFiles do
            TypedFrontend.iterLeafDeclarations (fun d ->
                match d with
                | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(m, [[item]; [seed]], _) when m.CompiledName = "template" ->
                    template <- Some(d, m.DeclaringEntity.Value, item.FullType.StripAbbreviations(), seed.FullType)
                | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(m, _, _) when m.CompiledName = "other" -> other <- Some d
                | _ -> ()) file.Declarations
        let decl, owner, wrapper, scalar = Option.get template
        let leaf = Option.get other
        let formal = wrapper.GenericArguments[0].GenericParameter
        boundary "upstream-type-instantiation"
        let mutable ty = scalar
        for _ = 1 to depth do ty <- wrapper.Instantiate [formal, ty]
        boundary "checker-shape"
        let mutable shape = TypedLower.shapeOfFSharpType ty
        for _ = 1 to depth do
            match shape with
            | OptionValue inner -> shape <- inner
            | _ -> failwith "missing option layer"
        require (shape = unsignedInt32Shape) "checker shape lost unsigned leaf"
        boundary "nested-declarations"
        let mutable declarations = [leaf]
        for _ = 1 to depth do declarations <- [FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.Entity(owner, decl :: declarations)]
        let mutable count = 0
        TypedFrontend.iterLeafDeclarations (function
            | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(m, _, _) ->
                require (m.CompiledName = (if count < depth then "template" else "other")) "declaration DFS order changed"
                count <- count + 1
            | _ -> failwith "unexpected declaration") declarations
        require (count = depth + 1) "declaration omitted"
    | "fields" ->
        let shape = TupleValue(List.init depth (fun i -> if i % 2 = 0 then unsignedInt32Shape else signedInt32Shape))
        let a, b = { Expr = HL.Var(sourceIdent "tupleA"); Shape = shape }, { Expr = HL.Var(sourceIdent "tupleB"); Shape = shape }
        boundary "fallback-equality"
        let mutable equality = eqExprShapeDriven a b
        for i = 0 to depth - 1 do
            match equality with
            | HL.IfRawBool(test, tail, HL.Lit(HL.LInt 0L)) ->
                requireFSharpIntCompare W32 (i % 2 = 0) Eq test "tuple field sequence"
                equality <- tail
            | _ -> failwithf "missing tuple equality field %d" i
        require (match equality with HL.Lit(HL.LInt 1L) -> true | _ -> false) "bad tuple equality suffix"
        boundary "fallback-comparison"
        let mutable cmp = (numericCompare3Way [a; b]).Expr
        for i = 0 to depth - 1 do
            match cmp with
            | HL.Let([id], HL.IfRawBool(lt, _, _), HL.IfRawBool(HL.Op(ICmp(W64, Ne), [HL.Var tested; _]), HL.Var selected, tail)) ->
                require (tested = id && selected = id) "comparison selected a different field"
                requireFSharpIntCompare W32 (i % 2 = 0) Lt lt "tuple comparison field sequence"
                cmp <- tail
            | _ -> failwithf "missing tuple comparison field %d" i
        require (match cmp with HL.Lit(HL.LInt 0L) -> true | _ -> false) "bad tuple comparison suffix"
    | "diagnostic" ->
        let sentinel = 3678721111L
        let mutable root = intLit sentinel
        for i = depth downto 1 do
            let id = Js.IR.Ident.src (sprintf "stack_%d" i) |> Js.IR.Ident.withKind ValueKind.Int
            root <- HL.Let([id], intLit (int64 i), root)
        boundary "diagnostic-scheduler"
        let (_, _, _, _, low), _, compilerThread = compileLayoutDiagnosticStages { HL.Main = root }
        require (compilerThread = caller) "diagnostic stages moved to a worker thread"
        boundary "diagnostic-LowIR"
        let work = System.Collections.Generic.Stack<LowIR.Expr>()
        let constants = System.Collections.Generic.Dictionary<LowIR.VReg, int64>()
        let constant = function
            | LowIR.Lit n -> Some n
            | LowIR.Vreg id -> match constants.TryGetValue id with true, n -> Some n | _ -> None
        let mutable returned = false
        work.Push low.Main
        while work.Count <> 0 do
            let node = work.Pop()
            match node with
            | LowIR.LetAtom(id, atom, _) -> constant atom |> Option.iter (fun n -> constants[id] <- n)
            | LowIR.Return atom when constant atom = Some sentinel -> returned <- true
            | _ -> ()
            let _, children = LowIR.exprStep node
            for child in List.rev children do work.Push child
        require returned "diagnostic LowIR lost the terminal value"
    | "bindings" | "cons" | "source-appliers" | "dependencies" | "targets" ->
        // Marker literals appear nowhere in compiler templates. Check the emitted
        // evaluation sequence, not just that a long program reached HighLang.
        let marker = 1000000
        let path = Path.Combine(directory, "StackFixture.fs")
        let source = System.Text.StringBuilder("module StackFixture\n")
        let line (s: string) = source.AppendLine(s) |> ignore
        match phase with
        | "bindings" ->
            line "let entry (initial: int) ="
            line "    let mutable value = initial"
            for i = 0 to depth - 1 do
                line (sprintf "    let value%d = value + %d" i (marker + i))
                line (sprintf "    value <- value%d" i)
            line "    value"
        | "dependencies" ->
            line (sprintf "let f0 (value: int) = value + %d" marker)
            for i = 1 to depth - 1 do
                line (sprintf "let f%d (value: int) = f%d value + %d" i (i - 1) (marker + i))
            line (sprintf "let entry value = f%d value" (depth - 1))
        | "cons" ->
            line "let entry (tail: int list) ="
            source.Append("    ") |> ignore
            for i = 0 to depth - 1 do source.Append(marker + i).Append(" :: ") |> ignore
            line "tail"
        | "source-appliers" ->
            line "let entry (xs: int list) ="
            // Give the checker a closed function type at each composition
            // edge; a single inferred generic chain hits FCS's FS0465
            // inference-iteration limit before typed lowering sees it.
            source.Append("    List.map (").Append('(', depth - 1) |> ignore
            for i = 0 to depth - 1 do
                if i <> 0 then source.Append(" >> ") |> ignore
                source.AppendFormat("(fun (x: int) -> x + {0})", marker + i) |> ignore
                if i <> 0 then source.Append(" : int -> int)") |> ignore
            line ") xs"
        | _ ->
            line "type Pick = Left of int | Right of int | Empty"
            line "let entry p ="
            line "    match p with"
            line "    | Left x | Right x ->"
            line "        let mutable value = x"
            for i = 0 to depth - 1 do line (sprintf "        value <- value + %d" (marker + i))
            line "        value"
            line "    | Empty -> -1"
        File.WriteAllText(path, source.ToString())
        setFSharpSources [path]
        TypedFrontend.withCachedProjects (fun () ->
            boundary "upstream-FCS"
            let checkedProject = TypedFrontend.parseAndCheckFSharpMany [path]
            // Also force FCS's lazy conversion of the entry body. If it fails,
            // the last checkpoint says so rather than blaming the typed lowerer.
            let mutable targetVisits = 0
            let mutable sawEntry = false
            for file in checkedProject.AssemblyContents.ImplementationFiles do
                TypedFrontend.iterLeafDeclarations (function
                    | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(m, _, body) when m.CompiledName = "entry" ->
                        sawEntry <- true
                        let work = System.Collections.Generic.Stack<FSharp.Compiler.Symbols.FSharpExpr>()
                        work.Push body
                        while work.Count <> 0 do
                            let expr = work.Pop()
                            match expr with
                            | FSharp.Compiler.Symbols.FSharpExprPatterns.DecisionTree(decision, targets) when phase = "targets" ->
                                let uses = Array.zeroCreate<int> targets.Length
                                let decisionWork = System.Collections.Generic.Stack<FSharp.Compiler.Symbols.FSharpExpr>()
                                decisionWork.Push decision
                                while decisionWork.Count <> 0 do
                                    let d = decisionWork.Pop()
                                    match d with
                                    | FSharp.Compiler.Symbols.FSharpExprPatterns.DecisionTreeSuccess(index, _) -> uses[index] <- uses[index] + 1
                                    | FSharp.Compiler.Symbols.FSharpExprPatterns.DecisionTree _ -> () // its own target namespace
                                    | _ -> for child in d.ImmediateSubExpressions do decisionWork.Push child
                                targets |> List.iteri (fun i (parameters, _) ->
                                    if not parameters.IsEmpty && uses[i] > 1 then targetVisits <- targetVisits + uses[i])
                            | _ -> ()
                            for child in expr.ImmediateSubExpressions do work.Push child
                    | _ -> ()) file.Declarations
            require sawEntry "FCS did not publish entry"
            if phase = "targets" then require (targetVisits >= 2) "fixture did not exercise a reused decision target"
            if phase = "bindings" then
                boundary "typed-census"
                TypedFrontend.runNodeCensus [path]
                TypedFrontend.dumpTypedTree "entry" [path]
            boundary "typed-lowering"
            let body = TypedLower.buildEntryMain "entry" [intLit 0L]
            boundary "ordered-HL-scan"
            let mutable count = 0
            inspectHighLang (fun _ _ _ _ _ -> sameThread ()) (fun _ _ _ -> ()) (fun expr ->
                match expr with
                | HL.Lit(HL.LInt n) when n >= int64 marker && n < int64 marker + int64 depth ->
                    // The specialization queue publishes entry then its callees:
                    // the dependency fixture was declared in the opposite order.
                    let index = if phase = "dependencies" then depth - count - 1 else count % depth
                    if n <> int64 marker + int64 index then failwithf "marker %d out of order at %d" n count
                    count <- count + 1
                | _ -> ()
                false) body |> ignore
            let copies = if phase = "targets" then targetVisits else 1
            require (int64 count = int64 depth * int64 copies) (sprintf "got %d markers, expected %d x %d" count depth copies))
    | _ -> invalidArg "phase" phase
    boundary "complete"
    0

let private stackTest depth phases =
    if depth <= 0 then invalidArg "depth" "expected a positive depth"
    let directory = Directory.CreateTempSubdirectory("fcs-stack-").FullName
    try
        let mutable passed = true
        for phase in phases do
            let checkpoint = Path.Combine(directory, "boundary")
            File.WriteAllText(checkpoint, "launch")
            let start = Diagnostics.ProcessStartInfo(Environment.ProcessPath, UseShellExecute = false)
            if Path.GetFileNameWithoutExtension(Environment.ProcessPath) = "dotnet" then
                start.ArgumentList.Add(Reflection.Assembly.GetExecutingAssembly().Location)
            for arg in ["--compiler-stack-child"; phase; string depth; directory] do start.ArgumentList.Add arg
            use child = Diagnostics.Process.Start start
            let timedOut = not (child.WaitForExit 180000)
            if timedOut then
                if not child.HasExited then child.Kill(true)
                child.WaitForExit()
            printfn "compiler-stack result=fcs-%s depth=%d exit=%d timeout=%b last=%s" phase depth child.ExitCode timedOut (File.ReadAllText checkpoint)
            passed <- passed && not timedOut && child.ExitCode = 0
        if passed then 0 else 1
    finally
        Directory.Delete(directory, true)

let private checkFSharpConditionSemantics () =
    let source = """
module FSharpConditionSemanticRegression

let sourceIf (value: int) =
    if value > 0 then 1 else 2

let sourceAnd (left: bool) (right: bool) =
    left && right

let sourceOr (left: bool) (right: bool) =
    left || right

let sourceNot (value: bool) =
    not value
"""
    let path =
        Path.Combine(
            Path.GetTempPath(),
            sprintf "fsharp-condition-semantic-regression-%s.fs" (Guid.NewGuid().ToString("N")))
    File.WriteAllText(path, source)
    try
        TypedFrontend.withCachedProjects (fun () ->
            setFSharpSources [path]
            let requireEntry entryName =
                let hl = buildHighLangEntry entryName []
                requireFSharpSemanticBoundary (sprintf "condition-entry:%s" entryName) hl.Main |> ignore
                if not (exprContains (function HL.IfRawBool _ -> true | _ -> false) hl.Main) then
                    failwithf "%s should branch on its F# bool condition with IfRawBool in HighLang" entryName
            requireEntry "sourceIf"
            requireEntry "sourceAnd"
            requireEntry "sourceOr"
            let notHl = buildHighLangEntry "sourceNot" []
            requireFSharpSemanticBoundary "condition-entry:sourceNot" notHl.Main |> ignore
            if not (exprContains (function | Ops.FSharpOp(Ops.FSharpBoolUnary Ops.BoolNot, _) -> true | _ -> false) notHl.Main) then
                failwith "sourceNot should preserve F# bool unary semantics in HighLang")
    finally
        try File.Delete(path) with _ -> ()
    printfn "fsharp-condition-semantics=ok"
    0

let private checkFSharpEquality () =
    let tupleValue shape suffix =
        {
            Expr = HL.Var(sourceIdent ("__fsharp_eq_" + suffix))
            Shape = TupleValue [StringValue; shape]
        }
    let rawTupleEq = eqExpr (tupleValue RawFloat64Value "raw_left") (tupleValue RawFloat64Value "raw_right")
    requireFSharpEquality
        (match rawTupleEq with | HL.IfRawBool _ -> true | _ -> false)
        "raw tuple equality must lower structurally, not as raw pointer equality"
    requireFSharpEquality
        (exprContains (isBuiltinNamed "str_eq") rawTupleEq)
        "raw tuple string fields must use string equality"
    requireFSharpEquality
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatCompare Eq, _) -> true | _ -> false) rawTupleEq)
        "tuple raw float fields must preserve typed F# float comparison semantics"

    let signedLeft =
        { Expr = HL.Var(sourceIdent "__fsharp_eq_signed_left"); Shape = signedInt32Shape }
    let signedRight =
        { Expr = HL.Var(sourceIdent "__fsharp_eq_signed_right"); Shape = signedInt32Shape }
    let unsignedLeft =
        { Expr = HL.Var(sourceIdent "__fsharp_eq_unsigned_left"); Shape = unsignedInt32Shape }
    let unsignedRight =
        { Expr = HL.Var(sourceIdent "__fsharp_eq_unsigned_right"); Shape = unsignedInt32Shape }

    requireFSharpIntCompare W32 false Eq (eqExpr signedLeft signedRight) "signed integer equality"
    requireFSharpIntCompare W32 true Eq (eqExpr unsignedLeft unsignedRight) "unsigned integer equality"

    let signedInequality = neqExpr signedLeft signedRight
    requireFSharpEquality
        (exprContains (function | Ops.FSharpOp(Ops.FSharpBoolUnary Ops.BoolNot, _) -> true | _ -> false) signedInequality)
        "integer inequality must preserve explicit F# bool negation semantics"
    requireFSharpEquality
        (exprContains (function | Ops.FSharpOp(Ops.FSharpIntCompare(W32, false, Eq), _) -> true | _ -> false) signedInequality)
        "integer inequality must preserve typed F# equality comparison semantics"

    printfn "fsharp-equality=ok"
    0

let private requireFSharpMap condition message =
    if not condition then
        failwithf "F# map check failed: %s" message

let private checkFSharpMapOps () =
    let mapValue =
        {
            Expr = HL.Var(sourceIdent "__fsharp_map_value")
            Shape = TypedMapValue(StringValue, StringValue)
        }
    let countExpr = lowerLengthValue mapValue
    requireFSharpMap
        (not (exprContains (isBuiltinNamed "runtime_length") countExpr))
        "Map.Count must not fall through to generic runtime_length"
    requireFSharpMap
        (not (exprContains (isBuiltinNamed "arr_len_smi") countExpr))
        "Map.Count must not use JS array length"

    printfn "fsharp-map-ops=ok"
    0

let private requireFSharpFloat condition message =
    if not condition then
        failwithf "F# float check failed: %s" message

let private checkFSharpFloatOps () =
    let rawValue =
        {
            Expr = HL.Var(sourceIdent "__fsharp_float_value")
            Shape = RawFloat64Value
        }
    let intValue =
        {
            Expr = HL.Var(sourceIdent "__fsharp_int_value")
            Shape = int32Shape
        }
    let intToFloat = toRawFloat64Value intValue
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpIntToFloat64(W32, false), _) -> true | _ -> false) intToFloat)
        "typed int-to-float conversion must preserve F# conversion semantics in HighLang"
    requireFSharpFloat
        (not (exprContains (function | HL.Intrinsic(FloatFromInt, _) -> true | _ -> false) intToFloat))
        "typed int-to-float conversion must not emit frontend FloatFromInt directly"

    let negated = numericUnaryNeg rawValue
    requireFSharpFloat (negated.Shape = RawFloat64Value) "raw float unary negation must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatUnary Ops.FloatNeg, _) -> true | _ -> false) negated.Expr)
        "raw float unary negation must preserve typed F# unary semantics in HighLang"
    requireFSharpFloat
        (not (exprContains (function | HL.Op(ISub _, _) -> true | _ -> false) negated.Expr))
        "float unary negation must not lower through integer subtraction"

    let sum = numericBinary (IAdd W64) 0L [rawValue; rawValue]
    requireFSharpFloat (sum.Shape = RawFloat64Value) "raw float addition must produce RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatBinary Ops.FloatAdd, _) -> true | _ -> false) sum.Expr)
        "raw float addition must preserve typed F# float semantics in HighLang"

    let rem = numericBinary (IRem W64) 4L [rawValue; rawValue]
    requireFSharpFloat (rem.Shape = RawFloat64Value) "raw float remainder must produce RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (isBuiltinNamed "fsharp_float_arith") rem.Expr)
        "raw float remainder must fall back to the tagged F# float helper instead of using an unrelated raw intrinsic"
    requireFSharpFloat
        (not (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatBinary Ops.FloatSub, _) -> true | _ -> false) rem.Expr))
        "raw float remainder must not accidentally lower as subtraction"

    for label, expected in [
        ("abs", Ops.FloatMathAbs)
        ("asin", Ops.FloatMathAsin)
        ("acos", Ops.FloatMathAcos)
        ("atan", Ops.FloatMathAtan)
        ("floor", Ops.FloatMathFloor)
        ("ceil", Ops.FloatMathCeil)
    ] do
        let lowered = lowerUnaryFloatMathValue expected rawValue
        requireFSharpFloat
            (lowered.Shape = RawFloat64Value)
            (sprintf "raw float %s must preserve RawFloat64Value shape" label)
        requireFSharpFloat
            (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatUnaryMath op, _) when op = expected -> true | _ -> false) lowered.Expr)
            (sprintf "raw float %s must preserve typed F# float math semantics in HighLang" label)

    let rawRound = lowerMathRoundValue rawValue
    requireFSharpFloat
        (rawRound.Shape = RawFloat64Value)
        "raw float round must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatUnaryMath Ops.FloatMathRound, _) -> true | _ -> false) rawRound.Expr)
        "raw float round must preserve typed F# float math semantics in HighLang"

    let rawTruncate = lowerMathTruncateValue rawValue
    requireFSharpFloat
        (rawTruncate.Shape = RawFloat64Value)
        "raw float truncate must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatUnaryMath Ops.FloatMathTrunc, _) -> true | _ -> false) rawTruncate.Expr)
        "raw float truncate must preserve typed F# float math semantics in HighLang"

    let rawSqrt = lowerUnaryFloatMathValue Ops.FloatMathSqrt rawValue
    requireFSharpFloat
        (rawSqrt.Shape = RawFloat64Value)
        "raw float sqrt must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatUnaryMath Ops.FloatMathSqrt, _) -> true | _ -> false) rawSqrt.Expr)
        "raw float sqrt must preserve typed F# float math semantics in HighLang"

    let rawAtan2 = lowerBinaryFloatMathValue Ops.FloatMathAtan2 rawValue rawValue
    requireFSharpFloat
        (rawAtan2.Shape = RawFloat64Value)
        "raw float atan2 must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatBinaryMath Ops.FloatMathAtan2, _) -> true | _ -> false) rawAtan2.Expr)
        "raw float atan2 must preserve typed F# float math semantics in HighLang"

    let rawPow = numericPow [rawValue; rawValue]
    requireFSharpFloat
        (rawPow.Shape = RawFloat64Value)
        "raw float pow must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatBinaryMath Ops.FloatMathPow, _) -> true | _ -> false) rawPow.Expr)
        "raw float pow must preserve typed F# float math semantics in HighLang"

    let cmp = numericCompare (ICmp(W64, Eq)) 4L [rawValue; rawValue]
    requireFSharpFloat (cmp.Shape = int32Shape) "raw float comparison must produce raw boolean int32 shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatCompare Eq, _) -> true | _ -> false) cmp.Expr)
        "raw float comparison must preserve typed F# float comparison semantics in HighLang"

    let isNaN = lowerFloatIsNaNValue rawValue
    requireFSharpFloat (isNaN.Shape = int32Shape) "raw float IsNaN must produce raw boolean int32 shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatPredicate Ops.FloatIsNaN, _) -> true | _ -> false) isNaN.Expr)
        "raw float IsNaN must preserve typed F# predicate semantics in HighLang"

    let isInfinity = lowerFloatIsInfinityValue rawValue
    requireFSharpFloat (isInfinity.Shape = int32Shape) "raw float IsInfinity must produce raw boolean int32 shape"
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatPredicate Ops.FloatIsInfinity, _) -> true | _ -> false) isInfinity.Expr)
        "raw float IsInfinity must preserve typed F# predicate semantics in HighLang"

    let rawToInt = taggedNumberToRawInt rawValue
    requireFSharpFloat
        (exprContains (function | Ops.FSharpOp(Ops.FSharpFloatToInt64, _) -> true | _ -> false) rawToInt)
        "raw float-to-int conversion must preserve typed F# conversion semantics in HighLang"
    requireFSharpFloat
        (not (exprContains (function | HL.Intrinsic(FloatToInt, _) -> true | _ -> false) rawToInt))
        "raw float-to-int conversion must not emit frontend FloatToInt directly"

    let defaulted =
        lowerOptionDefaultValue
            { Expr = rawFloat64BitsLit 0.0; Shape = RawFloat64Value }
            { Expr = HL.Var(sourceIdent "__fsharp_float_option"); Shape = OptionValue RawFloat64Value }
    requireFSharpFloat
        (defaulted.Shape = RawFloat64Value)
        "Option.defaultValue over float option must preserve RawFloat64Value shape"
    requireFSharpFloat
        (exprContains (isBuiltinNamed "fsharp_float_unbox_raw") defaulted.Expr)
        "Option.defaultValue Some payload must be unboxed with F# float semantics before raw-float use"

    let tryParseSuccess, tryParseFailure =
        tryParsePayloadExprs true RawFloat64Value (HL.Var(sourceIdent "__fsharp_try_parse_tagged_float"))
    requireFSharpFloat
        (tryParseSuccess = HL.Var(sourceIdent "__fsharp_try_parse_tagged_float")
         && not (exprContains (isBuiltinNamed "to_number") tryParseSuccess))
        "Double.TryParse raw match payload must stay raw without JS number coercion"
    requireFSharpFloat
        (tryParseFailure = rawFloat64BitsLit 0.0)
        "Double.TryParse match failure payload must use raw zero bits when raw-float intrinsics are enabled"

    let stringValue =
        {
            Expr = HL.Var(sourceIdent "__fsharp_float_text")
            Shape = StringValue
        }
    let rawFromString = toRawFloat64Value stringValue
    requireFSharpFloat
        (exprContains (isBuiltinNamed "fsharp_float_from_value_raw") rawFromString)
        "typed string-to-raw-float conversion must use F# conversion semantics"
    requireFSharpFloat
        (not (exprContains (isBuiltinNamed "to_number") rawFromString))
        "typed string-to-raw-float conversion must not use JS number coercion"
    let boxedFromString = toFloatValue stringValue
    requireFSharpFloat
        (exprContains (isBuiltinNamed "fsharp_float_from_value_raw") boxedFromString
         && exprContains (isBuiltinNamed "fsharp_float_box_raw") boxedFromString)
        "typed string-to-float conversion must use F# raw conversion and F# raw boxing helpers"
    requireFSharpFloat
        (not (exprContains (isBuiltinNamed "to_number") boxedFromString))
        "typed string-to-float conversion must not use JS number coercion"

    printfn "fsharp-float-ops=ok"
    0

// `--check-fsharp-char-predicates` was retired on 2026-10-04 (FCS-TYPED-FRONTEND-PLAN, T8): all
// 23 of its assertions were about the legacy front-end's name-resolution gates
// (shouldLowerResolvedFSharpCharPredicate / ...ParserHelperCall, resolvedFSharpCallee,
// lowerFunctionForEntry) - whether a LOCAL function called `isDigit` is mistaken for
// System.Char.IsDigit. The typed front-end resolves by checker symbol, where that question
// cannot arise; the real predicates are gated by sweep row `char-upper-lower`.

let private findHighLangFreeVar entryName targetName paths =
    setFSharpSources paths
    let hl = buildHighLangEntry entryName []
    let targetMatches expr =
        HL.freeVars expr
        |> Set.exists (fun id -> Js.IR.Ident.name id = targetName)
    let onFunction path name parameters rest fnBody =
        if targetMatches fnBody then
            let paramSummary =
                HL.Params.all parameters
                |> List.map Js.IR.Ident.name
                |> String.concat ","
            let restSummary = rest |> Option.map Js.IR.Ident.name |> Option.defaultValue ""
            printfn
                "freevar target=%s function=%s params=[%s] rest=%s path=%s"
                targetName
                (Js.IR.Ident.name name)
                paramSummary
                restSummary
                (displayPath path)
    let onLet path names value =
        if targetMatches value then
            printfn
                "freevar target=%s let=[%s] path=%s"
                targetName
                (names |> List.map Js.IR.Ident.name |> String.concat ",")
                (displayPath path)
    inspectHighLang onFunction onLet (fun _ -> false) hl.Main |> ignore

let private listHighLangFunctions entryName filter paths =
    let containsFilter (name: string) =
        String.IsNullOrWhiteSpace filter
        || name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    setFSharpSources paths
    let hl = buildHighLangEntry entryName []
    let onFunction path name parameters rest fnBody =
        let nameText = Js.IR.Ident.name name
        let freeVars =
            HL.freeVars fnBody
            |> Set.toList
            |> List.map Js.IR.Ident.name
        if containsFilter nameText || freeVars |> List.exists containsFilter then
            printfn
                "hl-function %s params=%d rest=%b freevars=[%s] path=%s"
                nameText
                (HL.Params.all parameters).Length
                (Option.isSome rest)
                (freeVars |> String.concat ",")
                (displayPath path)
    inspectHighLang onFunction (fun _ _ _ -> ()) (fun _ -> false) hl.Main |> ignore

let private checkFSharpLoweredSourceSemanticBoundary () =
    let source = """
module DocumentWorldLayout

type NodeKind =
    | ElementNode of tagName: string
    | TextNode of text: string

[<Browser.SharedJsObject>]
type DomNode = {
    mutable kind: NodeKind
    mutable parent: DomNode
    mutable firstChild: DomNode
    mutable lastChild: DomNode
    mutable nextSibling: DomNode
    mutable text: string
    mutable className: string
    mutable x: int64
    mutable y: int64
    mutable width: int64
    mutable height: int64
    mutable styleWidth: int64
    mutable styleHeight: int64
    mutable styleR: int64
    mutable styleG: int64
    mutable styleB: int64
    mutable inlineStyleWidth: int64
    mutable inlineStyleHeight: int64
    mutable inlineStyleR: int64
    mutable inlineStyleG: int64
    mutable inlineStyleB: int64
    mutable dirty: int64
    mutable pendingInput: int64
    mutable pendingFetch: int64
    mutable pendingScript: string
    mutable inputDispatchCount: int64
    mutable fetchDispatchCount: int64
}

let render () =
    let values = [| 1; 2; 3 |]
    let items = [ 4; 5; 6 ]
    let node =
        {
            kind = ElementNode "main"
            parent = Unchecked.defaultof<DomNode>
            firstChild = Unchecked.defaultof<DomNode>
            lastChild = Unchecked.defaultof<DomNode>
            nextSibling = Unchecked.defaultof<DomNode>
            text = ""
            className = ""
            x = 0L
            y = 0L
            width = 11L
            height = 13L
            styleWidth = 0L
            styleHeight = 0L
            styleR = 0L
            styleG = 0L
            styleB = 0L
            inlineStyleWidth = 0L
            inlineStyleHeight = 0L
            inlineStyleR = 0L
            inlineStyleG = 0L
            inlineStyleB = 0L
            dirty = 1L
            pendingInput = 0L
            pendingFetch = 0L
            pendingScript = ""
            inputDispatchCount = 0L
            fetchDispatchCount = 0L
        }
    let arrayCount = Array.length values
    let listCount = List.length items
    let emptyScore =
        if System.String.IsNullOrEmpty "" then 1 else 0
    let digitScore =
        if System.Char.IsDigit '7' then 1 else 0
    arrayCount + listCount + emptyScore + digitScore + int node.width
"""
    let path =
        Path.Combine(
            Path.GetTempPath(),
            sprintf "fsharp-lowered-source-semantic-boundary-%s.fs" (Guid.NewGuid().ToString("N")))
    try
        File.WriteAllText(path, source)
        // Shared records must stay within the F# entry's permitted semantic domains.
        setFSharpSources (standaloneSourcePaths path)
        let hl = buildHighLangEntry "render" [ intLit 0L ]
        requireFSharpSemanticBoundary "lowered-source:render" hl.Main |> ignore
    finally
        try File.Delete(path) with _ -> ()

let private usage () =
    eprintfn "  FSharpLayoutCompiler --compiler-stack-test [case] <depth>"
    eprintfn "usage:"
    eprintfn "  FSharpLayoutCompiler <input.fs> <output.mc>"
    eprintfn "  FSharpLayoutCompiler --find-hl-freevar-entry-many <entry> <freevar> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --list-hl-functions-entry-many <entry> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --check-pinned-contracts"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-signedness"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-equality"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-map-ops"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-float-ops"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-condition-semantics"
    eprintfn "  FSharpLayoutCompiler --check-fsharp-frontend-boundary"
    eprintfn "  FSharpLayoutCompiler --dump-hl <input.fs>"
    eprintfn "  FSharpLayoutCompiler --dump-hl-entry-many <entry> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --run-shared-dom <input.fs>"
    eprintfn "  FSharpLayoutCompiler --run-shared-dom-api <input.fs>"
    eprintfn "  FSharpLayoutCompiler --run-document-world <input.fs> [output.svg]"
    eprintfn "  FSharpLayoutCompiler --run-document-world-trace <input.fs> [output.svg]"
    eprintfn "  FSharpLayoutCompiler --run-document-world-css-trace <input.fs> [output.svg]"
    eprintfn "  FSharpLayoutCompiler --benchmark-render <input.fs> [iterations]"
    eprintfn "  FSharpLayoutCompiler --benchmark-fsharp-runtime <input.fs> [iterations]"
    eprintfn "  FSharpLayoutCompiler --benchmark-fsharp-parser-entry <input.fs> <entry> <fixture> [iterations]"
    eprintfn "  FSharpLayoutCompiler --benchmark-fsharp-parser-entry-many <entry> <fixture> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --benchmark-fsharp-layout-entry-many <entry> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --time-fsharp-layout-entry-many <entry> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --diagnose-fsharp-parser-entry-many <entry> <fixture> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --diagnose-fsharp-layout-entry-many <entry> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --dump-linear-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --dump-low-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --dump-linear-layout-entry-many <entry> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --list-linear-layout-entry-many <entry> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --dump-low-layout-entry-many <entry> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FSharpLayoutCompiler --benchmark-document-world <input.fs> [iterations]"
    eprintfn "  FSharpLayoutCompiler --benchmark-dotnet-layout <component> [iterations]"
    eprintfn "  FSharpLayoutCompiler --benchmark-dotnet-parsers [iterations]"
    eprintfn "  FSharpLayoutCompiler --dotnet-css-details <fixture>"
    2

[<EntryPoint>]
let main argv =
    // The shared backend and the JS runtime are generic; the F# front-end supplies
    // its own builtins and passes. Must run before the first compilation and
    // before the runtime is initialised (its snapshot is keyed on the pack).
    Js.Runtime.FSharpRuntimeBuiltins.install ()
    try
        match argv with
        | [| "--compiler-stack-child"; phase; depth; directory |] -> stackTestChild phase (int depth) directory
        | [| "--compiler-stack-test"; depth |] -> stackTest (int depth) ["shapes"; "structural"; "types"; "packages"; "dependencies"; "fields"; "bindings"; "cons"; "appliers"; "targets"; "diagnostic"]
        | [| "--compiler-stack-test"; phase; depth |] -> stackTest (int depth) [phase]
        | [| "--build-runtime-snapshot" |] ->
            // The build step of this project (FSharpLayoutCompiler.fsproj, target RuntimeSnapshot):
            // the runtime under the F# pack, compiled once into the snapshot next to the binaries,
            // so a harness run loads it instead of compiling the runtime.
            for var in [ "JS_HEAP_SIZE_MB"; "JS_GC_NURSERY_KB"; "JS_GC_STRESS"; "JS_GC_POISON"
                         "JS_SNAPSHOT_LOAD"; "JS_SNAPSHOT_SAVE"; "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_ALLOW_STALE" ] do
                Environment.SetEnvironmentVariable(var, null)
            Js.IR.Backend.install Js.JavaScriptBackend.Pack.pack
            let path, () =
                Js.Program.buildRuntimeSnapshotAtomically [||] (fun () ->
                    Js.Program.ensureJitInitialized () |> ignore)
            printfn "[runtime-snapshot] ready %s" path
            0
        | args when args.Length >= 4 && args.[0] = "--find-hl-freevar-entry-many" ->
            let entryName = args.[1]
            let targetName = args.[2]
            let inputs = args.[3..] |> Array.toList
            findHighLangFreeVar entryName targetName inputs
            0
        | args when args.Length >= 4 && args.[0] = "--list-hl-functions-entry-many" ->
            let entryName = args.[1]
            let filter = args.[2]
            let inputs = args.[3..] |> Array.toList
            listHighLangFunctions entryName filter inputs
            0
        | args when args.Length >= 3 && args.[0] = "--check-fsharp-semantic-boundary-entry-many" ->
            let entryName = args.[1]
            let inputs = args.[2..] |> Array.toList
            setFSharpSources inputs
            let hl = buildHighLangEntry entryName []
            requireFSharpSemanticBoundary (sprintf "entry:%s" entryName) hl.Main |> ignore
            printfn "fsharp-semantic-boundary=ok entry=%s inputs=%d" entryName inputs.Length
            0
        | [| "--check-pinned-contracts" |] ->
            checkPinnedContracts ()
        | [| "--check-fsharp-signedness" |] ->
            checkFSharpSignedness ()
        | [| "--check-fsharp-equality" |] ->
            checkFSharpEquality ()
        | [| "--check-fsharp-map-ops" |] ->
            checkFSharpMapOps ()
        | [| "--check-fsharp-float-ops" |] ->
            checkFSharpFloatOps ()
        | [| "--check-fsharp-condition-semantics" |] ->
            checkFSharpConditionSemantics ()
        | [| "--check-fsharp-frontend-boundary" |] ->
            let status = checkFSharpFrontendBoundary ()
            checkFSharpLoweredSourceSemanticBoundary ()
            status
        | [| "--dump-hl"; input |] ->
            let hl, _, _ = buildWholeFileRender input
            printfn "%s" (HL.prettyPrint hl.Main)
            0
        | args when args.Length >= 3 && args.[0] = "--dump-hl-entry-many" ->
            let entryName = args.[1]
            let inputs = args.[2..] |> Array.toList
            setFSharpSources inputs
            let hl = buildHighLangEntry entryName []
            printfn "%s" (HL.prettyPrint hl.Main)
            0
        | [| "--run-shared-dom"; input |] ->
            let hl, _, _ = buildWholeFileRender input
            let result = runWithRealJsRuntime "fsharp-shared-dom-lowering" hl
            printfn "shared-dom-lowering input=%s result=%d 0x%X" input result result
            if result = 1L then 0 else 1
        | [| "--run-shared-dom-api"; input |] ->
            runSharedDomApiSmoke input
        | [| "--run-document-world"; input |] ->
            runDocumentWorldSmoke input "out/fsharp-document-world.svg"
        | [| "--run-document-world"; input; outputSvg |] ->
            runDocumentWorldSmoke input outputSvg
        | [| "--run-document-world-trace"; input |] ->
            runDocumentWorldTraceSmoke input "out/fsharp-document-world-trace.svg"
        | [| "--run-document-world-trace"; input; outputSvg |] ->
            runDocumentWorldTraceSmoke input outputSvg
        | [| "--run-document-world-css-trace"; input |] ->
            runDocumentWorldCssTraceSmoke input "out/fsharp-document-world-css-trace.svg"
        | [| "--run-document-world-css-trace"; input; outputSvg |] ->
            runDocumentWorldCssTraceSmoke input outputSvg
        | [| "--benchmark-render"; input |] ->
            benchmarkRender input 1
        | [| "--benchmark-render"; input; iterations |] ->
            benchmarkRender input (parseIterations iterations)
        | [| "--benchmark-fsharp-runtime"; input |] ->
            benchmarkFSharpRuntime input 20
        | [| "--benchmark-fsharp-runtime"; input; iterations |] ->
            benchmarkFSharpRuntime input (parseIterations iterations)
        | [| "--benchmark-fsharp-parser-entry"; input; entryName; fixtureName |] ->
            benchmarkFSharpParserEntry input entryName fixtureName 20
        | [| "--benchmark-fsharp-parser-entry"; input; entryName; fixtureName; iterations |] ->
            benchmarkFSharpParserEntry input entryName fixtureName (parseIterations iterations)
        | args when args.Length >= 5 && args.[0] = "--benchmark-fsharp-parser-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let inputs = args.[4..] |> Array.toList
            benchmarkFSharpParserEntrySources inputs entryName fixtureName iterations
        | args when args.Length >= 2 && args.[0] = "--typed-node-census" ->
            let inputs = args.[1..] |> Array.toList
            TypedFrontend.runNodeCensus (expandFSharpInputPaths inputs)
            0
        | args when args.Length >= 3 && args.[0] = "--dump-typed-tree" ->
            let entryName = args.[1]
            let inputs = args.[2..] |> Array.toList
            TypedFrontend.dumpTypedTree entryName (expandFSharpInputPaths inputs)
            0
        | args when args.Length >= 4 && args.[0] = "--benchmark-fsharp-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let inputs = args.[3..] |> Array.toList
            benchmarkFSharpLayoutEntrySources inputs entryName iterations
        | args when args.Length >= 4 && args.[0] = "--time-fsharp-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let inputs = args.[3..] |> Array.toList
            timeFSharpLayoutEntryLower inputs entryName iterations
        | args when args.Length >= 5 && args.[0] = "--diagnose-fsharp-parser-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let inputs = args.[4..] |> Array.toList
            diagnoseFSharpParserEntrySources inputs entryName fixtureName iterations
        | args when args.Length >= 4 && args.[0] = "--diagnose-fsharp-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let inputs = args.[3..] |> Array.toList
            diagnoseFSharpLayoutEntrySources inputs entryName iterations
        | args when args.Length >= 6 && args.[0] = "--dump-linear-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let filter = args.[4]
            let inputs = args.[5..] |> Array.toList
            dumpLinearFSharpParserEntrySources inputs entryName fixtureName iterations filter
        | args when args.Length >= 6 && args.[0] = "--dump-low-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let filter = args.[4]
            let inputs = args.[5..] |> Array.toList
            dumpLowFSharpParserEntrySources inputs entryName fixtureName iterations filter
        | args when args.Length >= 5 && args.[0] = "--dump-linear-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let filter = args.[3]
            let inputs = args.[4..] |> Array.toList
            dumpLinearFSharpLayoutEntrySources inputs entryName iterations filter
        | args when args.Length >= 4 && args.[0] = "--list-linear-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let inputs = args.[3..] |> Array.toList
            listLinearFSharpLayoutEntrySources inputs entryName iterations
        | args when args.Length >= 5 && args.[0] = "--dump-low-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let filter = args.[3]
            let inputs = args.[4..] |> Array.toList
            dumpLowFSharpLayoutEntrySources inputs entryName iterations filter
        | [| "--benchmark-document-world"; input |] ->
            benchmarkDocumentWorld input 1
        | [| "--benchmark-document-world"; input; iterations |] ->
            benchmarkDocumentWorld input (parseIterations iterations)
        // Every `cell*` function of FSharpReprBench whose name matches <regex>, compiled and run
        // in THIS process (one type-check for all of them): the compiled column of repr-table.sh.
        // A cell that cannot be compiled prints `refused=`; a crash ends the run, and the script
        // re-runs whatever is missing one process per cell.
        | args when args.Length >= 4 && args.[0] = "--repr-cells-compiled" ->
            let n = parseIterations args.[1]
            let filter = System.Text.RegularExpressions.Regex args.[2]
            let inputs = args.[3..] |> Array.toList
            let moduleType = typeof<Browser.FSharpReprBench.ReprModuleMarker>.DeclaringType
            setFSharpSources inputs
            let jit = Js.Program.ensureJitInitialized()
            TypedFrontend.withCachedProjects (fun () ->
                for m in moduleType.GetMethods(System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.Static) do
                    if m.Name.StartsWith "cell" && filter.IsMatch m.Name then
                        printfn "repr-cell-start name=%s" m.Name
                        System.Console.Out.Flush()
                        try
                            let hl = buildHighLangEntry m.Name [ intLit (int64 n) ] |> guardUncaughtException
                            let backend = X64Backend() :> IBackend
                            let addr, _ =
                                withFSharpWholeProgramGate (fun wholeProgram ->
                                    let optimizationContract = fsharpOptimizationContract wholeProgram
                                    Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContractAndConvention optimizationContract backend jit true hl.Main, wholeProgram)
                            let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
                            let checksum = Js.Compile.Compile.runWithHeapNamed "fsharp-layout-entry-benchmark" func
                            failIfUncaughtException m.Name
                            printfn "repr-cell name=%s checksum=%d" m.Name checksum
                        with ex ->
                            printfn "repr-cell name=%s refused=%s" m.Name (ex.Message.Replace('\n', ' '))
                        System.Console.Out.Flush())
            0
        // Every `cell*` function of FSharpReprBench on .NET, one line each: the oracle column of
        // experiments/fcs-renderer/repr-table.sh.
        | [| "--repr-cells-dotnet"; iterations |] ->
            let n = parseIterations iterations
            let moduleType = typeof<Browser.FSharpReprBench.ReprModuleMarker>.DeclaringType
            for m in moduleType.GetMethods(System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.Static) do
                if m.Name.StartsWith "cell" then
                    printfn "repr-cell name=%s checksum=%d" m.Name (m.Invoke(null, [| box n |]) :?> int64)
            0
        | [| "--benchmark-dotnet-layout"; componentName |] ->
            benchmarkDotnetLayoutComponent componentName 1000000
        | [| "--benchmark-dotnet-layout"; componentName; iterations |] ->
            benchmarkDotnetLayoutComponent componentName (parseIterations iterations)
        | [| "--benchmark-dotnet-parsers" |] ->
            benchmarkDotnetParsers 20
        | [| "--benchmark-dotnet-parsers"; iterations |] ->
            benchmarkDotnetParsers (parseIterations iterations)
        | [| "--benchmark-dotnet-tokenizers"; iterations |] ->
            benchmarkDotnetTokenizers (parseIterations iterations)
        | [| "--dotnet-css-details"; fixtureName |] ->
            printDotnetCssDetails fixtureName
            0
        | [| input; output |] ->
            let hl, displayBase, displayBytes = buildWholeFileRender input
            let code = compileMachineCode hl
            Artifact.write output displayBase displayBytes code
            printfn "compiled %s -> %s" input output
            printfn "displayBase=0x%X displayBytes=%d codeBytes=%d"
                displayBase displayBytes code.Length
            0
        | _ -> usage ()
    with ex ->
        eprintfn "FSharpLayoutCompiler failed: %s" ex.Message
        if System.Environment.GetEnvironmentVariable("CPS_PRINT_STACK") = "1" then
            eprintfn "%O" ex
        1

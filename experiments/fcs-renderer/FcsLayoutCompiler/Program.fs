module FcsLayoutCompiler.Program

open System
open System.Collections
open System.IO
open System.Reflection
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Xml.Linq
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open Renderer
open Js.Asm.Backend
open Js.Asm.BackendInterface
open Js.IR
open Js.IR.Types

module HL = Js.IR.HighLang

type FieldShape = {
    Name: string
    TypeName: string
    TypeArgs: string list
    Slot: int64
    IsMutable: bool
}

type UnionCaseShape = {
    Name: string
    Tag: int64
    Fields: FieldShape list
}

type RecordShape = {
    Name: string
    Fields: FieldShape list
}

type UnionShape = {
    Name: string
    TagSlot: int64
    Cases: UnionCaseShape list
}

type TypeShapes = {
    Records: Map<string, RecordShape>
    Unions: Map<string, UnionShape>
    UnionCases: Map<string, string>
    Enums: Map<string, Map<string, int64>>
    EnumCases: Map<string, int64>
    TypeAliases: Map<string, string>
}

type IntSign =
    | Signed
    | Unsigned

type ValueShape =
    | UnknownValue
    | RecordValue of string
    | GenericRecordValue of string * string list
    | AnonRecordValue of (string * ValueShape) list
    | UnionValue of string
    | EnumValue of string
    | IntValue of Width * IntSign
    | CharValue
    // Tagged JS/F# number value. Raw F# float64 bits use RawFloat64Value.
    | FloatValue
    | RawFloat64Value
    | StringValue
    | OptionValue of ValueShape
    | ValueOptionValue of ValueShape
    | ChoiceValue of ValueShape list
    | LazyValue of ValueShape
    | TupleValue of ValueShape list
    | ArrayValue of ValueShape
    | JsArrayValue of ValueShape
    | ResizeArrayValue of ValueShape
    | DictionaryValue of ValueShape * ValueShape
    | HashSetValue of ValueShape
    | StackValue of ValueShape
    | StringBuilderValue
    | MemoryStreamValue
    | CompressionStreamValue
    | ArrayBackedListValue of ValueShape
    | ListValue of ValueShape
    | MapValue
    | TypedMapValue of ValueShape * ValueShape
    | RegexMatchValue
    | RegexGroupValue

type LowerEnv = {
    Constants: Map<string, int64>
    TopValues: Map<string, HL.Expr * ValueShape>
    Locals: Set<string>
    Values: Map<string, ValueShape>
    FunctionParamShapes: Map<string * int, ValueShape list>
    NameAliases: Map<string, string>
    Types: TypeShapes
    ModulePath: string list
    OpenedModules: string list list
}

type Binding = {
    Name: string
    SimpleName: string
    ModulePath: string list
    OpenedModules: string list list
    Params: string list
    ParamTypeNames: string option list
    ReturnTypeName: string option
    HeadPat: obj
    Body: obj
    IsMutable: bool
    IsFunction: bool
    IsMatchLambdaFunction: bool
}

module Artifact =
    let magic = [| byte 'F'; byte 'C'; byte 'S'; byte 'R'; byte 'N'; byte 'D'; byte '3'; 0uy |]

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

type TraceHostChain = {
    Id: int
    Segments: byte[][]
    Length: int
}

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

let private isCompilerNode (value: obj) =
    let t = value.GetType()
    let name = t.FullName
    not (isNull name) && name.StartsWith("FSharp.Compiler.", StringComparison.Ordinal)

let private isPrimitiveLike (value: obj) =
    isNull value
    || value :? string
    || value.GetType().IsPrimitive
    || value.GetType().IsEnum
    || value.GetType().FullName = "FSharp.Compiler.Text.Range"

type private UnionFieldCache = {
    CaseName: string
    CaseFields: (string * obj) list
}

type private ObjListCache = {
    CachedItems: obj list
}

type private StringListCache = {
    CachedTexts: string list
}

let private unionFieldsCache = ConditionalWeakTable<obj, UnionFieldCache>()
let private listItemsCache = ConditionalWeakTable<obj, ObjListCache>()
let private childrenCache = ConditionalWeakTable<obj, ObjListCache>()
let private identTextsCache = ConditionalWeakTable<obj, StringListCache>()

let private fullName (value: obj) =
    if isNull value then "" else value.GetType().FullName

let private isUnion (value: obj) =
    not (isNull value) && FSharpType.IsUnion(value.GetType(), true)

let private unionCaseAndFields (value: obj) =
    let cached =
        unionFieldsCache.GetValue(
            value,
            ConditionalWeakTable<obj, UnionFieldCache>.CreateValueCallback(fun value ->
                let case, fields = FSharpValue.GetUnionFields(value, value.GetType(), true)
                let props = case.GetFields()
                {
                    CaseName = case.Name
                    CaseFields = Array.zip props fields |> Array.map (fun (p, v) -> p.Name, v) |> Array.toList
                }))
    cached.CaseName, cached.CaseFields

let private tryField name fields =
    fields
    |> List.tryFind (fun (n, _) -> String.Equals(n, name, StringComparison.OrdinalIgnoreCase))
    |> Option.map snd

let private tryAsOption (value: obj) =
    if isNull value then
        None
    else
        let t = value.GetType()
        if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<_>> then
            let case, fields = unionCaseAndFields value
            if case = "Some" then Some(fields.[0] |> snd) else Some null
        else
            None

let private tryAsList (value: obj) =
    if isNull value then
        None
    else
        let t = value.GetType()
        if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<_>> then
            let cached =
                listItemsCache.GetValue(
                    value,
                    ConditionalWeakTable<obj, ObjListCache>.CreateValueCallback(fun value ->
                        { CachedItems = value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList }))
            Some cached.CachedItems
        else
            None

let private childrenOf (value: obj) =
    if isPrimitiveLike value then
        []
    else
        childrenCache.GetValue(
            value,
            ConditionalWeakTable<obj, ObjListCache>.CreateValueCallback(fun value ->
                let items =
                    match tryAsOption value with
                    | Some null -> []
                    | Some child -> [child]
                    | None ->
                        match tryAsList value with
                        | Some xs -> xs
                        | None when value.GetType().IsArray ->
                            value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList
                        | None when isUnion value ->
                            unionCaseAndFields value |> snd |> List.map snd
                        | None when isCompilerNode value ->
                            value.GetType().GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
                            |> Array.filter (fun p -> p.GetIndexParameters().Length = 0)
                            |> Array.choose (fun p ->
                                try Some(p.GetValue(value))
                                with _ -> None)
                            |> Array.toList
                        | None -> []
                { CachedItems = items }))
        |> fun cached -> cached.CachedItems

let rec private tryFindProperty name (value: obj) =
    if isNull value || isPrimitiveLike value then
        None
    else
        let prop =
            value.GetType().GetProperty(name, BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.IgnoreCase)
        if not (isNull prop) && prop.GetIndexParameters().Length = 0 then
            try Some(prop.GetValue(value))
            with _ -> None
        else
            childrenOf value |> List.tryPick (tryFindProperty name)

let private tryIdentText (value: obj) =
    if isNull value then
        None
    else
        let prop =
            value.GetType().GetProperty("idText", BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.IgnoreCase)
        if isNull prop || prop.PropertyType <> typeof<string> then
            None
        else
            Some(prop.GetValue(value) :?> string)

let private collectIdentTexts (value: obj) =
    let splitIdentText (text: string) =
        if text.IndexOf('.') < 0 then
            [text]
        else
            text.Split('.', StringSplitOptions.RemoveEmptyEntries)
            |> Array.toList
    let rec loop value =
        if isNull value || isPrimitiveLike value then
            []
        else
            let cached =
                identTextsCache.GetValue(
                    value,
                    ConditionalWeakTable<obj, StringListCache>.CreateValueCallback(fun value ->
                        let texts =
                            match tryIdentText value with
                            | Some text -> splitIdentText text
                            | None -> childrenOf value |> List.collect loop
                        { CachedTexts = texts }))
            cached.CachedTexts
    loop value

let private caseName value =
    if isUnion value then
        unionCaseAndFields value |> fst
    else
        value.GetType().Name

let private exprChildFields value =
    unionCaseAndFields value
    |> snd
    |> List.filter (fun (_, v) ->
        not (isNull v)
        && v.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal))

let private isSynExprValue value =
    not (isNull value)
    && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal)

let rec private collectSynExprs value =
    if isNull value || isPrimitiveLike value then
        []
    elif isSynExprValue value then
        [value]
    else
        childrenOf value |> List.collect collectSynExprs

let rec private immediateSynExprChildren value =
    if isNull value || isPrimitiveLike value then
        []
    elif isSynExprValue value then
        [value]
    else
        match tryAsOption value with
        | Some null -> []
        | Some child -> immediateSynExprChildren child
        | None ->
            match tryAsList value with
            | Some xs -> xs |> List.collect immediateSynExprChildren
            | None when value.GetType().IsArray ->
                value :?> IEnumerable
                |> Seq.cast<obj>
                |> Seq.toList
                |> List.collect immediateSynExprChildren
            | None when isUnion value ->
                unionCaseAndFields value
                |> snd
                |> List.collect (snd >> immediateSynExprChildren)
            | None ->
                childrenOf value |> List.collect immediateSynExprChildren

let private synExprsInField name fields =
    tryField name fields
    |> Option.map collectSynExprs
    |> Option.defaultValue []

let private describeFields fields =
    fields
    |> List.map (fun (name, value) ->
        let typ = if isNull value then "<null>" else value.GetType().FullName
        sprintf "%s:%s" name typ)
    |> String.concat "; "

let private forLoopIsAscending (fields: (string * obj) list) =
    tryField "direction" fields
    |> Option.map (function
        | :? bool as isAscending -> isAscending
        | value when not (isNull value) && isUnion value ->
            let name = caseName value
            if name.Contains("Down", StringComparison.OrdinalIgnoreCase) then false
            elif name.Contains("Up", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("To", StringComparison.OrdinalIgnoreCase) then true
            else true
        | _ -> true)
    |> Option.defaultValue true

let private tryGetPublicProperty name (value: obj) =
    if isNull value then
        None
    else
        let prop = value.GetType().GetProperty(name, BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.IgnoreCase)
        if isNull prop || prop.GetIndexParameters().Length <> 0 then
            None
        else
            try Some(prop.GetValue(value))
            with _ -> None

let private rangeSummary fields =
    let propText name value =
        tryGetPublicProperty name value
        |> Option.map string
        |> Option.defaultValue "?"
    match tryField "range" fields with
    | Some range ->
        sprintf
            "%s:%s:%s-%s:%s"
            (propText "FileName" range)
            (propText "StartLine" range)
            (propText "StartColumn" range)
            (propText "EndLine" range)
            (propText "EndColumn" range)
    | None -> "<no-range>"

let private isSynBinding (value: obj) =
    not (isNull value)
    && value.GetType().FullName.Contains("SynBinding", StringComparison.Ordinal)

let rec private findSynBindingList (value: obj) =
    if isNull value || isPrimitiveLike value then
        None
    else
        match tryAsList value with
        | Some xs when xs |> List.exists isSynBinding -> Some xs
        | Some xs -> xs |> List.tryPick findSynBindingList
        | None when isUnion value ->
            unionCaseAndFields value
            |> snd
            |> List.tryPick (snd >> findSynBindingList)
        | None -> childrenOf value |> List.tryPick findSynBindingList

let private firstExprField value =
    match exprChildFields value with
    | (_, v) :: _ -> v
    | [] -> failwithf "Expected expression child in %s" (caseName value)

let private lastExprField value =
    match exprChildFields value |> List.rev with
    | (_, v) :: _ -> v
    | [] -> failwithf "Expected expression child in %s" (caseName value)

let private literalOfConst (value: obj) =
    let case, fields = unionCaseAndFields value
    let first = fields |> List.tryHead |> Option.map snd
    match case, first with
    | "Int32", Some (:? int as n) -> HL.Lit(HL.LInt(int64 n))
    | "Int64", Some (:? int64 as n) -> HL.Lit(HL.LInt n)
    | "UInt32", Some (:? uint32 as n) -> HL.Lit(HL.LInt(int64 n))
    | "UInt64", Some (:? uint64 as n) -> HL.Lit(HL.LInt(int64 n))
    | "Byte", Some (:? byte as n) -> HL.Lit(HL.LInt(int64 n))
    | "SByte", Some (:? sbyte as n) -> HL.Lit(HL.LInt(int64 n))
    | "Int16", Some (:? int16 as n) -> HL.Lit(HL.LInt(int64 n))
    | "UInt16", Some (:? uint16 as n) -> HL.Lit(HL.LInt(int64 n))
    | "Double", Some (:? double as n) -> HL.Lit(HL.LFloat n)
    | "Single", Some (:? single as n) -> HL.Lit(HL.LFloat(float n))
    | "Decimal", Some (:? decimal as n) -> HL.Lit(HL.LFloat(float n))
    | "Bool", Some (:? bool as b) -> HL.Lit(HL.LInt(if b then 1L else 0L))
    | "String", Some (:? string as s) -> HL.Lit(HL.LString s)
    | "Char", Some (:? char as c) -> HL.Lit(HL.LInt(int64 (int c)))
    | "Null", _ -> HL.Lit(HL.LInt(int64 Js.Value.Tagged.jsNull))
    | "Unit", _ -> HL.Lit(HL.LInt 0L)
    | _ -> failwithf "Unsupported F# constant: %s" case

let private sourceIdent name = Js.IR.Ident.src name

let private emptyTypeShapes = {
    Records = Map.empty
    Unions = Map.empty
    UnionCases = Map.empty
    Enums = Map.empty
    EnumCases = Map.empty
    TypeAliases = Map.empty
}

let private smi (value: int64) =
    (value <<< 3) ||| Js.IR.Types.Tag.Smi

let private intLit value =
    HL.Lit(HL.LInt value)

let private stringLit value =
    HL.Lit(HL.LString value)

let private call name args =
    HL.Builtin(name, args)

let private rawFloat64BitsLit value =
    intLit (BitConverter.DoubleToInt64Bits value)

let private boxRawFloat64Bits expr =
    call "num_from_f64_bits" [expr]

let private tryStringLiteral (expr: HL.Expr) =
    match expr with
    | HL.Lit(HL.LString text) -> Some text
    | _ -> None

let private stringLiteralBuiltinArgs (valueExpr: HL.Expr) (literalText: string) =
    let charArgs =
        literalText
        |> Seq.map (fun ch -> intLit (int64 (int ch)))
        |> Seq.toList

    valueExpr :: intLit (int64 literalText.Length) :: charArgs

let private useFSharpFastStringBuiltins () =
    match Environment.GetEnvironmentVariable("JS_FCS_FAST_STRING_BUILTINS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpUncheckedStringBuiltins () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FCS_UNCHECKED_STRING_BUILTINS") with
        | "0" | "false" | "FALSE" -> false
        | _ -> true

let private useFSharpStringPrefixSuffixLiteralBuiltins () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FCS_STRING_PREFIX_SUFFIX_LIT_BUILTINS") with
        | "0" | "false" | "FALSE" -> false
        | _ -> true

let private fSharpStringPrefixSuffixLiteralMaxInlineLength () =
    match Environment.GetEnvironmentVariable("JS_FCS_STRING_PREFIX_SUFFIX_LIT_MAX_INLINE") with
    | null | "" -> 4
    | value ->
        match System.Int32.TryParse value with
        | true, parsed when parsed >= 0 -> parsed
        | _ -> 4

let private shouldUseStringPrefixSuffixLiteralBuiltin (literalText: string) =
    useFSharpStringPrefixSuffixLiteralBuiltins()
    && literalText.Length <= fSharpStringPrefixSuffixLiteralMaxInlineLength()

let private useFSharpStringEqLiteralBuiltins () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FCS_STRING_EQ_LIT_BUILTINS") with
        | "0" | "false" | "FALSE" -> false
        | _ -> true

let private fSharpStringEqLiteralMaxInlineLength () =
    match Environment.GetEnvironmentVariable("JS_FCS_STRING_EQ_LIT_MAX_INLINE") with
    | null | "" -> 4
    | value ->
        match System.Int32.TryParse value with
        | true, parsed when parsed >= 0 -> parsed
        | _ -> 4

let private shouldUseStringEqLiteralBuiltin (literalText: string) =
    useFSharpStringEqLiteralBuiltins()
    && literalText.Length <= fSharpStringEqLiteralMaxInlineLength()

let private useFSharpStringEqLiteralValueBuiltin () =
    useFSharpStringEqLiteralBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FCS_STRING_EQ_LIT_VALUE_BUILTIN") with
        | "1" | "true" | "TRUE" -> true
        | _ -> false

let private fSharpStringEqLiteralBuiltinName () =
    if useFSharpStringEqLiteralValueBuiltin() then
        "fsharp_string_eq_lit_value"
    else
        "fsharp_string_eq_lit"

let private useFSharpStringEqLowerLiteralBuiltin () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FCS_STRING_EQ_LOWER_LIT_BUILTIN") with
        | "1" | "true" | "TRUE" -> true
        | _ -> false

let private asciiLowerString (literalText: string) =
    literalText.ToCharArray()
    |> Array.map (fun ch ->
        if ch >= 'A' && ch <= 'Z' then
            char (int ch + 32)
        else
            ch)
    |> System.String

let private tryStringToLowerInput (expr: HL.Expr) =
    match expr with
    | HL.Builtin("method_str_toLowerCase", [source]) -> Some source
    | _ -> None

let private stringEqLowerLiteralExpr valueExpr literal =
    call "fsharp_string_eq_lower_lit" (stringLiteralBuiltinArgs valueExpr (asciiLowerString literal))

let private useFcsLiteralStringMapDispatch () =
    match Environment.GetEnvironmentVariable("JS_FCS_LITERAL_STRING_MAP_DISPATCH") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLiteralStringMapEqLit () =
    match Environment.GetEnvironmentVariable("JS_FCS_LITERAL_STRING_MAP_EQ_LIT") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLiteralStringMapHelper () =
    match Environment.GetEnvironmentVariable("JS_FCS_LITERAL_STRING_MAP_HELPER") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsLiteralStringMapStaticRgba () =
    match Environment.GetEnvironmentVariable("JS_FCS_LITERAL_STRING_MAP_STATIC_RGBA") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsStaticStringPairSetMatch () =
    match Environment.GetEnvironmentVariable("JS_FCS_STATIC_STRING_PAIR_SET_MATCH") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsStaticStringStringOptionMatch () =
    match Environment.GetEnvironmentVariable("JS_FCS_STATIC_STRING_STRING_OPTION_MATCH") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsTryParseMatchFastPath () =
    match Environment.GetEnvironmentVariable("JS_FCS_TRYPARSE_MATCH_FAST") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsSplitRemoveEmptyFastPath () =
    match Environment.GetEnvironmentVariable("JS_FCS_SPLIT_REMOVE_EMPTY_FAST") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpFastPackedFieldBuiltins () =
    match Environment.GetEnvironmentVariable("JS_FCS_FAST_PACKED_FIELDS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpImmediateNullaryUnions () =
    match Environment.GetEnvironmentVariable("JS_FCS_IMMEDIATE_NULLARY_UNIONS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpFastPrivateRecordSmiFields () =
    match Environment.GetEnvironmentVariable("JS_FCS_FAST_PRIVATE_RECORD_SMI_FIELDS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpUncheckedPrivateRecordSmiSet () =
    match Environment.GetEnvironmentVariable("JS_FCS_UNCHECKED_PRIVATE_RECORD_SMI_SET") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpUncheckedPrivateRecordSmiGet () =
    match Environment.GetEnvironmentVariable("JS_FCS_UNCHECKED_PRIVATE_RECORD_SMI_GET") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsPrivateUnionCaseTests () =
    match Environment.GetEnvironmentVariable("JS_FCS_PRIVATE_UNION_CASE_TESTS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFSharpFastPrivateImmutableStringFields () =
    match Environment.GetEnvironmentVariable("JS_FCS_FAST_PRIVATE_IMMUTABLE_STRING_FIELDS") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFSharpFastListFields () =
    match Environment.GetEnvironmentVariable("JS_FCS_FAST_LIST_FIELDS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsSccFunctionGroups () =
    match Environment.GetEnvironmentVariable("JS_FCS_SCC_FUNCTION_GROUPS") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLocalFunctionShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_FUNCTION_SHAPES") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsTopLevelFunctionShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_TOP_FUNCTION_SHAPES") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private traceFcsLocalFunctionShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_FUNCTION_SHAPES_TRACE") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLocalFunctionReturnShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_FUNCTION_RETURN_SHAPES") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsLocalNumericParamShapes () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_NUMERIC_PARAM_SHAPES") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsRawFloatIntrinsics () =
    match Environment.GetEnvironmentVariable("JS_FCS_RAW_FLOAT_INTRINSICS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let private useFcsInlineParserTokenHelpers () =
    match Environment.GetEnvironmentVariable("JS_FCS_INLINE_PARSER_TOKEN_HELPERS") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsInlineCharPredicates () =
    match Environment.GetEnvironmentVariable("JS_FCS_INLINE_CHAR_PREDICATES") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsCharPredicateBuiltins () =
    match Environment.GetEnvironmentVariable("JS_FCS_CHAR_PREDICATE_BUILTINS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let mutable private hiddenSlotICNextIndex = -1L

let private hiddenSlotGet obj slot =
    hiddenSlotICNextIndex <- hiddenSlotICNextIndex + 1L
    if hiddenSlotICNextIndex < 65536L then
        call "hidden_slot_get_ic" [obj; intLit slot; intLit hiddenSlotICNextIndex]
    else
        call "hidden_slot_get" [obj; intLit slot]

let private tupleItem index (value: obj) =
    if isNull value then None
    else
        let flags = BindingFlags.Public ||| BindingFlags.Instance
        let item0 = value.GetType().GetProperty("Item0", flags)
        let propName = if isNull item0 then sprintf "Item%d" (index + 1) else sprintf "Item%d" index
        let prop = value.GetType().GetProperty(propName, flags)
        if isNull prop then None else Some(prop.GetValue(value))

let private optionValue value =
    match tryAsOption value with
    | Some null -> None
    | Some v -> Some v
    | None -> None

let private optionOrDirectValue value =
    optionValue value
    |> Option.orElseWith (fun () -> if isNull value then None else Some value)

let private simpleTypeName (typeName: string) =
    let dot = typeName.LastIndexOf('.')
    if dot >= 0 && dot + 1 < typeName.Length then
        typeName.Substring(dot + 1)
    else
        typeName

let private simpleName (name: string) =
    let dot = name.LastIndexOf('.')
    if dot >= 0 && dot + 1 < name.Length then name.Substring(dot + 1) else name

let private qualifiedName (names: string list) =
    String.concat "." names

let private qualifiedBindingName modulePath simple =
    match modulePath with
    | [] -> simple
    | path -> qualifiedName (path @ [simple])

let private typeShapeName modulePath simple =
    qualifiedBindingName modulePath simple

let private sharedRecordStorageName typeName =
    let localName = simpleTypeName typeName
    if DomSchema.SharedContract.isSharedRecordType localName then localName else typeName

let private listStartsWith prefix values =
    let rec loop prefix values =
        match prefix, values with
        | [], _ -> true
        | p :: ps, v :: vs when p = v -> loop ps vs
        | _ -> false
    loop prefix values

let private pathSuffixes names =
    let rec loop acc names =
        match names with
        | [] -> acc
        | _ :: rest ->
            let acc' = if List.isEmpty names then acc else names :: acc
            loop acc' rest
    loop [] names |> List.rev

let private topLevelAliasesForBinding (bindings: Binding list) (binding: Binding) =
    let addAlias key value aliases =
        if String.IsNullOrWhiteSpace key then aliases else Map.add key value aliases
    let sameModuleAliases =
        bindings
        |> List.filter (fun other -> other.ModulePath = binding.ModulePath)
        |> List.map (fun other -> other.SimpleName, other.Name)
    let uniqueSimpleAliases =
        bindings
        |> List.groupBy _.SimpleName
        |> List.choose (function
            | simpleName, [other] -> Some(simpleName, other.Name)
            | _ -> None)
    let openedModuleAliases =
        binding.OpenedModules
        |> List.collect (fun openedModule ->
            bindings
            |> List.filter (fun other -> other.ModulePath = openedModule)
            |> List.map (fun other -> other.SimpleName, other.Name))
    let qualifiedAliases =
        bindings
        |> List.collect (fun other ->
            pathSuffixes (other.ModulePath @ [other.SimpleName])
            |> List.filter (fun path -> path.Length >= 2)
            |> List.map (fun path -> qualifiedName path, other.Name))
    (qualifiedAliases @ uniqueSimpleAliases @ openedModuleAliases @ sameModuleAliases)
    |> List.fold (fun aliases (key, value) -> addAlias key value aliases) Map.empty

let private resolveEntryBindingName (bindings: Binding list) entryName =
    bindings
    |> List.tryFind (fun binding -> binding.Name = entryName)
    |> Option.orElseWith (fun () ->
        match bindings |> List.filter (fun binding -> binding.SimpleName = entryName) with
        | [binding] -> Some binding
        | _ -> None)
    |> Option.map _.Name
    |> Option.defaultValue entryName

let private resolveAlias (env: LowerEnv) name =
    Map.tryFind name env.NameAliases |> Option.defaultValue name

let private resolveValueShape (env: LowerEnv) name =
    let canonical = resolveAlias env name
    Map.tryFind canonical env.Values
    |> Option.orElseWith (fun () -> Map.tryFind name env.Values)
    |> Option.defaultValue UnknownValue

let private resolveFunctionAlias (env: LowerEnv) funcExpr fallbackFullName fallbackLastName =
    if Set.contains fallbackLastName env.Locals then
        fallbackLastName
    else
        let fromPath =
            collectIdentTexts funcExpr
            |> function
               | [] -> None
               | names ->
                   pathSuffixes names
                   |> List.map qualifiedName
                   |> List.tryPick (fun name -> Map.tryFind name env.NameAliases)
        match fromPath with
        | Some canonical -> canonical
        | None ->
            let resolvedFull = resolveAlias env fallbackFullName
            if resolvedFull <> fallbackFullName then resolvedFull else resolveAlias env fallbackLastName

let rec private immediateSynTypeChildren value =
    if isNull value || isPrimitiveLike value then
        []
    elif value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynType", StringComparison.Ordinal) then
        [value]
    else
        match tryAsOption value with
        | Some null -> []
        | Some child -> immediateSynTypeChildren child
        | None ->
            match tryAsList value with
            | Some xs -> xs |> List.collect immediateSynTypeChildren
            | None when value.GetType().IsArray ->
                value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList |> List.collect immediateSynTypeChildren
            | None when isUnion value ->
                unionCaseAndFields value
                |> snd
                |> List.collect (snd >> immediateSynTypeChildren)
            | None -> []

let rec private typeNameAndArgsOfSynType value =
    let names = collectIdentTexts value
    let encodeTypeName (typeName, typeArgs) =
        match typeArgs with
        | [] -> typeName
        | args -> sprintf "%s<%s>" typeName (String.concat "," args)
    let encodeSynType elemType =
        let elemName, elemArgs = typeNameAndArgsOfSynType elemType
        encodeTypeName (elemName, elemArgs)
    let trySynTypeChild () =
        childrenOf value
        |> List.tryPick (fun child ->
            if not (isNull child)
               && child.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynType", StringComparison.Ordinal) then
                Some child
            else
                None)
    let argsAfter name =
        match names |> List.tryFindIndex ((=) name) with
        | Some i ->
            match names |> List.skip (i + 1) with
            | _ :: _ as args -> [qualifiedName args]
            | [] when i > 0 -> [qualifiedName (names |> List.take i)]
            | [] -> []
        | None -> []
    let nestedSynTypeArgsAfter typeName =
        unionCaseAndFields value
        |> snd
        |> List.collect (snd >> immediateSynTypeChildren)
        |> List.filter (fun child ->
            let childNames = collectIdentTexts child
            not (
                caseName child = "LongIdent"
                && (childNames |> List.tryLast = Some typeName)))
        |> List.map encodeSynType
    let appArgsAfter typeName =
        match nestedSynTypeArgsAfter typeName with
        | [] -> argsAfter typeName
        | args -> args
    let parseAnonRecordTypeField fieldValue =
        let fields =
            if isUnion fieldValue then unionCaseAndFields fieldValue |> snd else []
        let fieldName =
            tupleItem 0 fieldValue
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.orElseWith (fun () ->
                [ "ident"; "id"; "fieldName" ]
                |> List.tryPick (fun name ->
                    tryField name fields
                    |> Option.map collectIdentTexts
                    |> Option.bind List.tryLast))
            |> Option.orElseWith (fun () ->
                collectIdentTexts fieldValue
                |> List.tryHead)
        let fieldType =
            tupleItem 1 fieldValue
            |> Option.orElseWith (fun () ->
                [ "fieldType"; "synType"; "typeName"; "typ" ]
                |> List.tryPick (fun name -> tryField name fields))
            |> Option.orElseWith (fun () ->
                immediateSynTypeChildren fieldValue
                |> List.tryHead)
        match fieldName, fieldType with
        | Some name, Some typ ->
            let typeName, typeArgs = typeNameAndArgsOfSynType typ
            Some(name, encodeTypeName (typeName, typeArgs))
        | _ ->
            None
    match caseName value with
    | "Paren" ->
        match trySynTypeChild () with
        | Some inner -> typeNameAndArgsOfSynType inner
        | None -> "obj", []
    | "AnonRecd" ->
        let _, fields = unionCaseAndFields value
        let anonFields =
            [ "fields"; "recordFields" ]
            |> List.tryPick (fun name -> tryField name fields |> Option.bind tryAsList)
            |> Option.defaultValue []
        let fieldArgs =
            anonFields
            |> List.choose parseAnonRecordTypeField
            |> List.map (fun (fieldName, fieldType) -> sprintf "%s:%s" fieldName fieldType)
        "anonrecord", fieldArgs
    | "Tuple" ->
        let elemTypes =
            unionCaseAndFields value
            |> snd
            |> List.collect (snd >> immediateSynTypeChildren)
            |> List.map encodeSynType
        "tuple", elemTypes
    | "Array" ->
        match trySynTypeChild () with
        | Some elemType ->
            let elemName, elemArgs = typeNameAndArgsOfSynType elemType
            "array", [encodeTypeName (elemName, elemArgs)]
        | None ->
            "array", []
    | "App" ->
        let synTypeChildren =
            unionCaseAndFields value
            |> snd
            |> List.collect (snd >> immediateSynTypeChildren)
        let childArgs =
            match synTypeChildren with
            | _ :: args -> args |> List.map encodeSynType
            | [] -> []
        let childBase =
            match synTypeChildren with
            | baseType :: _ ->
                let baseName, baseArgs = typeNameAndArgsOfSynType baseType
                Some(baseName, baseArgs)
            | [] ->
                None
        let argsFor name =
            if not childArgs.IsEmpty then childArgs else appArgsAfter name
        if names |> List.exists ((=) "option") then
            "option", argsFor "option"
        elif names |> List.exists ((=) "Choice") then
            "Choice", argsFor "Choice"
        elif names |> List.exists ((=) "list") then
            "list", argsFor "list"
        elif names |> List.exists ((=) "array") then
            "array", argsFor "array"
        elif names |> List.exists ((=) "seq") then
            "seq", argsFor "seq"
        elif names |> List.exists ((=) "Map") then
            "Map", argsFor "Map"
        else
            match childBase with
            | Some(baseName, baseArgs) ->
                baseName, if not childArgs.IsEmpty then childArgs else baseArgs
            | None ->
                match names with
                | outer :: args -> outer, if not childArgs.IsEmpty then childArgs else args
                | [] -> "obj", []
    | _ ->
        if names |> List.exists ((=) "list") then
            "list", argsAfter "list"
        elif names |> List.exists ((=) "option") then
            "option", argsAfter "option"
        elif names |> List.exists ((=) "Choice") then
            "Choice", argsAfter "Choice"
        elif names |> List.exists ((=) "array") then
            "array", argsAfter "array"
        elif names |> List.exists ((=) "seq") then
            "seq", argsAfter "seq"
        else
            match names with
            | [] -> "obj", []
            | [name] -> name, []
            | _ -> qualifiedName names, []

let private encodedTypeName typeName typeArgs =
    match typeArgs with
    | [] -> typeName
    | args -> sprintf "%s<%s>" typeName (String.concat "," args)

let private splitTopLevelTypeArgs (text: string) =
    let rec loop index depth start acc =
        if index >= text.Length then
            let part = text.Substring(start).Trim()
            if part = "" then List.rev acc else List.rev (part :: acc)
        else
            match text.[index] with
            | '<' -> loop (index + 1) (depth + 1) start acc
            | '>' -> loop (index + 1) (max 0 (depth - 1)) start acc
            | ',' when depth = 0 ->
                let part = text.Substring(start, index - start).Trim()
                let acc = if part = "" then acc else part :: acc
                loop (index + 1) depth (index + 1) acc
            | _ ->
                loop (index + 1) depth start acc
    loop 0 0 0 []

let private splitEncodedTypeName (typeName: string) =
    let lt = typeName.IndexOf('<')
    if lt > 0 && typeName.EndsWith(">", StringComparison.Ordinal) then
        let inner = typeName.Substring(lt + 1, typeName.Length - lt - 2)
        typeName.Substring(0, lt), splitTopLevelTypeArgs inner
    else
        typeName, []

let private typeNameOfSynType value =
    let typeName, typeArgs = typeNameAndArgsOfSynType value
    encodedTypeName typeName typeArgs

let private hasKnownTypeName (types: TypeShapes) typeName =
    Map.containsKey typeName types.Records
    || Map.containsKey typeName types.Unions
    || Map.containsKey typeName types.Enums
    || Map.containsKey typeName types.TypeAliases

let private qualifyTypeNameInScope (types: TypeShapes) modulePath openedModules typeName =
    let rec qualify typeName =
        let baseName, typeArgs = splitEncodedTypeName typeName
        let qualifiedArgs = typeArgs |> List.map qualify
        let qualifiedBaseName =
            if String.IsNullOrWhiteSpace baseName || baseName.Contains(".", StringComparison.Ordinal) then
                baseName
            else
                let sameModuleName = typeShapeName modulePath baseName
                if hasKnownTypeName types sameModuleName then
                    sameModuleName
                else
                    openedModules
                    |> List.rev
                    |> List.map (fun modulePath -> typeShapeName modulePath baseName)
                    |> List.tryFind (hasKnownTypeName types)
                    |> Option.defaultValue baseName
        encodedTypeName qualifiedBaseName qualifiedArgs
    qualify typeName

let private qualifyBindingTypeNamesInScope types modulePath openedModules binding =
    {
        binding with
            ModulePath = modulePath
            OpenedModules = openedModules
            ParamTypeNames =
                binding.ParamTypeNames
                |> List.map (Option.map (qualifyTypeNameInScope types modulePath openedModules))
            ReturnTypeName =
                binding.ReturnTypeName
                |> Option.map (qualifyTypeNameInScope types modulePath openedModules)
    }

let private qualifyBindingTypeNames types binding =
    qualifyBindingTypeNamesInScope types binding.ModulePath binding.OpenedModules binding

let private qualifyBindingTypeNamesForEnv env binding =
    qualifyBindingTypeNamesInScope env.Types env.ModulePath env.OpenedModules binding

let private parseSynField (slotForField: string -> int64) (fallbackName: string) (value: obj) =
    let _, fields = unionCaseAndFields value
    let fieldName =
        tryField "idOpt" fields
        |> Option.bind optionValue
        |> Option.bind (collectIdentTexts >> List.tryHead)
        |> Option.defaultValue fallbackName
    let typeName =
        tryField "fieldType" fields
        |> Option.map typeNameAndArgsOfSynType
        |> Option.defaultValue ("obj", [])
    let isMutable =
        tryField "isMutable" fields
        |> Option.bind (function :? bool as b -> Some b | _ -> None)
        |> Option.defaultValue false
    {
        Name = fieldName
        TypeName = fst typeName
        TypeArgs = snd typeName
        Slot = slotForField fieldName
        IsMutable = isMutable
    }

let private collectTypeShapes parseTree =
    let addShapeAliases simpleName fullName shape shapes =
        [ fullName; simpleName ]
        |> List.distinct
        |> List.fold (fun acc name -> Map.add name shape acc) shapes
    let modulePathFromFields (fields: (string * obj) list) =
        let clean names =
            names
            |> List.filter (fun name ->
                not (String.IsNullOrWhiteSpace name)
                && name <> "global"
                && name <> "module")
        [ "longId"; "moduleInfo"; "componentInfo" ]
        |> List.tryPick (fun fieldName ->
            tryField fieldName fields
            |> Option.map collectIdentTexts
            |> Option.map clean
            |> Option.filter (List.isEmpty >> not))
    let tryLiteralInt value =
        try
            let lit =
                if caseName value = "Const" then
                    unionCaseAndFields value
                    |> snd
                    |> List.tryHead
                    |> Option.map snd
                    |> Option.map literalOfConst
                else
                    Some(literalOfConst value)
            match lit with
            | Some(HL.Lit(HL.LInt n)) -> Some n
            | _ -> None
        with _ ->
            None
    let enumCaseLiteralValue fallback value =
        let _, fields = unionCaseAndFields value
        [ "value"; "constExpr"; "constant"; "expr" ]
        |> List.tryPick (fun name ->
            tryField name fields
            |> Option.bind optionOrDirectValue
            |> Option.bind tryLiteralInt)
        |> Option.defaultValue fallback
    let addTypeDefn modulePath (types: TypeShapes) value =
        let _, fields = unionCaseAndFields value
        let typeName =
            tryField "typeInfo" fields
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.defaultValue "<anonymous>"
        let fullTypeName = typeShapeName modulePath typeName
        let privateTypeName = sharedRecordStorageName fullTypeName
        let simpleRepr =
            tryField "typeRepr" fields
            |> Option.bind (fun repr ->
                if caseName repr = "Simple" then
                    unionCaseAndFields repr
                    |> snd
                    |> tryField "simpleRepr"
                else
                    None)
        match simpleRepr with
        | Some repr when caseName repr = "TypeAbbrev" ->
            let aliasedType =
                unionCaseAndFields repr
                |> snd
                |> tryField "rhsType"
                |> Option.orElseWith (fun () ->
                    unionCaseAndFields repr
                    |> snd
                    |> List.tryPick (fun (_, value) ->
                        if not (isNull value)
                           && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynType", StringComparison.Ordinal) then
                            Some value
                        else
                            None))
                |> Option.map typeNameOfSynType
            match aliasedType with
            | Some aliasedType ->
                { types with
                    TypeAliases =
                        types.TypeAliases
                        |> addShapeAliases typeName fullTypeName aliasedType }
            | None -> types
        | Some repr when caseName repr = "Record" ->
            let recordFields =
                unionCaseAndFields repr
                |> snd
                |> tryField "recordFields"
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.mapi (fun i field -> parseSynField (DomSchema.recordFieldSlot privateTypeName) (sprintf "field%d" i) field)
            let record = { Name = privateTypeName; Fields = recordFields }
            { types with
                Records =
                    types.Records
                    |> addShapeAliases typeName fullTypeName record }
        | Some repr when caseName repr = "Union" ->
            let cases =
                unionCaseAndFields repr
                |> snd
                |> tryField "unionCases"
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.mapi (fun tag caseValue ->
                    let _, caseFields = unionCaseAndFields caseValue
                    let caseIdent =
                        tryField "ident" caseFields
                        |> Option.map collectIdentTexts
                        |> Option.bind List.tryHead
                        |> Option.defaultValue (sprintf "Case%d" tag)
                    let fields =
                        tryField "caseType" caseFields
                        |> Option.bind (fun caseType ->
                            if caseName caseType = "Fields" then
                                unionCaseAndFields caseType
                                |> snd
                                |> tryField "cases"
                                |> Option.bind tryAsList
                            else
                                Some [])
                        |> Option.defaultValue []
                            |> List.mapi (fun i field ->
                                parseSynField
                                    (fun fieldName -> DomSchema.unionFieldSlot fullTypeName caseIdent fieldName)
                                    (sprintf "field%d" i)
                                    field)
                    { Name = caseIdent; Tag = int64 tag; Fields = fields })
            let union = {
                Name = fullTypeName
                TagSlot = DomSchema.unionTagSlot fullTypeName
                Cases = cases
            }
            let unionCases =
                cases
                |> List.fold (fun acc case -> Map.add case.Name fullTypeName acc) types.UnionCases
            { types with
                Unions =
                    types.Unions
                    |> addShapeAliases typeName fullTypeName union
                UnionCases = unionCases }
        | Some repr when caseName repr = "Enum" ->
            let enumCases =
                unionCaseAndFields repr
                |> snd
                |> tryField "cases"
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.mapi (fun i caseValue ->
                    let _, caseFields = unionCaseAndFields caseValue
                    let caseIdent =
                        tryField "ident" caseFields
                        |> Option.map collectIdentTexts
                        |> Option.bind List.tryHead
                        |> Option.defaultValue (sprintf "Case%d" i)
                    caseIdent, enumCaseLiteralValue (int64 i) caseValue)
            let enumCaseValues = enumCases |> Map.ofList
            let enumCaseMap =
                enumCases
                |> List.fold (fun acc (caseIdent, value) -> Map.add caseIdent value acc) types.EnumCases
            { types with
                Enums =
                    types.Enums
                    |> addShapeAliases typeName fullTypeName enumCaseValues
                EnumCases = enumCaseMap }
        | _ ->
            types

    let rec walk modulePath types value =
        if isNull value || isPrimitiveLike value then
            types
        else
            match tryAsList value with
            | Some xs -> xs |> List.fold (walk modulePath) types
            | None when value.GetType().IsArray ->
                value :?> IEnumerable |> Seq.cast<obj> |> Seq.fold (walk modulePath) types
            | None when isUnion value ->
                let valueFullName = fullName value
                let cname, fields = unionCaseAndFields value
                if valueFullName.Contains("SynModuleOrNamespace", StringComparison.Ordinal) then
                    let modulePath' =
                        modulePathFromFields fields
                        |> Option.defaultValue modulePath
                    fields |> List.fold (fun acc (_, child) -> walk modulePath' acc child) types
                elif valueFullName.Contains("SynModuleDecl", StringComparison.Ordinal) then
                    match cname with
                    | "NestedModule" ->
                        let modulePath' =
                            modulePathFromFields fields
                            |> Option.map (fun nested ->
                                match modulePath with
                                | [] -> nested
                                | path when listStartsWith path nested -> nested
                                | path -> path @ nested)
                            |> Option.defaultValue modulePath
                        fields |> List.fold (fun acc (_, child) -> walk modulePath' acc child) types
                    | "Let"
                    | "Open" ->
                        types
                    | _ ->
                        fields |> List.fold (fun acc (_, child) -> walk modulePath acc child) types
                elif valueFullName.Contains("SynTypeDefn", StringComparison.Ordinal) && cname = "SynTypeDefn" then
                    addTypeDefn modulePath types value
                else
                    if valueFullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal)
                       || valueFullName.Contains("SynBinding", StringComparison.Ordinal)
                       || valueFullName.StartsWith("FSharp.Compiler.Syntax.SynPat", StringComparison.Ordinal) then
                        types
                    else
                        fields |> List.fold (fun acc (_, child) -> walk modulePath acc child) types
            | None ->
                let valueFullName = fullName value
                if valueFullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal)
                   || valueFullName.Contains("SynBinding", StringComparison.Ordinal)
                   || valueFullName.StartsWith("FSharp.Compiler.Syntax.SynPat", StringComparison.Ordinal) then
                    types
                else
                    childrenOf value |> List.fold (walk modulePath) types
    walk [] emptyTypeShapes parseTree

let private sourceIntegerTypes =
    set [
        "sbyte"; "byte"; "int16"; "uint16"
        "int"; "int32"; "uint"; "uint32"
        "int64"; "uint64"; "nativeint"; "unativeint"
    ]

let private sourceUnsignedIntegerTypes =
    set ["byte"; "uint16"; "uint"; "uint32"; "uint64"; "unativeint"]

let private sourceFloatTypes =
    set ["float"; "double"; "single"; "float32"]

let private isIntType typeName =
    Set.contains typeName sourceIntegerTypes

let private sourceIntWidth typeName =
    match typeName with
    | "int64"
    | "uint64"
    | "nativeint"
    | "unativeint" -> W64
    | _ -> W32

let private sourceIntSign typeName =
    if Set.contains typeName sourceUnsignedIntegerTypes then Unsigned else Signed

let private isGenericTypeParameterName typeName =
    let simple = simpleTypeName typeName
    simple.StartsWith("'", StringComparison.Ordinal)
    || (simple.Length = 1 && Char.IsUpper simple.[0])

let private signedInt32Shape = IntValue(W32, Signed)
let private signedInt64Shape = IntValue(W64, Signed)
let private unsignedInt32Shape = IntValue(W32, Unsigned)
let private unsignedInt64Shape = IntValue(W64, Unsigned)
let private int32Shape = signedInt32Shape
let private int64Shape = signedInt64Shape

let private shapeOfIntLiteral value =
    if value >= int64 Int32.MinValue && value <= int64 Int32.MaxValue then
        int32Shape
    else
        int64Shape

let private widenIntWidth left right =
    let rank =
        function
        | W8 -> 0
        | W16 -> 1
        | W32 -> 2
        | W64 -> 3
    match max (rank left) (rank right) with
    | 0 -> W8
    | 1 -> W16
    | 2 -> W32
    | _ -> W64

let private mergeIntSign left right =
    if left = Unsigned && right = Unsigned then Unsigned else Signed

let private widenIntShape leftWidth leftSign rightWidth rightSign =
    IntValue(widenIntWidth leftWidth rightWidth, mergeIntSign leftSign rightSign)

let private intShapeWidth =
    function
    | IntValue(width, _) -> Some width
    | _ -> None

let private intShapeSign =
    function
    | IntValue(_, sign) -> Some sign
    | _ -> None

let private isIntShape shape =
    intShapeWidth shape |> Option.isSome

let private signExtend32 expr =
    HL.Op(IShr W64, [HL.Op(IShl W64, [expr; intLit 32L]); intLit 32L])

let private signExtend16 expr =
    HL.Op(IShr W64, [HL.Op(IShl W64, [expr; intLit 48L]); intLit 48L])

let private signExtend8 expr =
    HL.Op(IShr W64, [HL.Op(IShl W64, [expr; intLit 56L]); intLit 56L])

let private zeroExtend32 expr =
    HL.Op(IAnd W64, [expr; intLit 0xFFFFFFFFL])

let private zeroExtend16 expr =
    HL.Op(IAnd W64, [expr; intLit 0xFFFFL])

let private zeroExtend8 expr =
    HL.Op(IAnd W64, [expr; intLit 0xFFL])

type IntLane =
    | I8
    | U8
    | I16
    | U16
    | I32
    | U32

let private intLaneWidth =
    function
    | I8
    | U8 -> W8
    | I16
    | U16 -> W16
    | I32
    | U32 -> W32

let private intLaneShape =
    function
    | I8
    | I16
    | I32 -> signedInt32Shape
    | U8
    | U16
    | U32 -> unsignedInt32Shape

let private loadIntLane lane addr =
    let raw = HL.Load(intLaneWidth lane, addr)
    match lane with
    | I8 -> signExtend8 raw
    | U8 -> zeroExtend8 raw
    | I16 -> signExtend16 raw
    | U16 -> zeroExtend16 raw
    | I32 -> signExtend32 raw
    | U32 -> zeroExtend32 raw

let private storeIntWidth width addr value =
    HL.Store(width, addr, value)

let private coerceIntExpr targetWidth (value: HL.Expr) shape =
    match targetWidth, shape with
    | W64, IntValue(W32, Signed) -> signExtend32 value
    | W64, IntValue(W32, Unsigned) -> zeroExtend32 value
    | _ -> value

let private opWithWidth width op =
    match op with
    | IAdd _ -> IAdd width
    | ISub _ -> ISub width
    | IMul _ -> IMul width
    | IDiv _ -> IDiv width
    | IDivU _ -> IDivU width
    | IRem _ -> IRem width
    | IRemU _ -> IRemU width
    | IAnd _ -> IAnd width
    | IOr _ -> IOr width
    | IXor _ -> IXor width
    | IShl _ -> IShl width
    | IShr _ -> IShr width
    | IShrU _ -> IShrU width
    | ICmp(_, cmp) -> ICmp(width, cmp)
    | ICmpU(_, cmp) -> ICmpU(width, cmp)

let private opWithIntShape shape op =
    let width, sign =
        match shape with
        | IntValue(width, sign) -> width, sign
        | _ -> W64, Signed
    match sign, opWithWidth width op with
    | Unsigned, IDiv width -> IDivU width
    | Unsigned, IRem width -> IRemU width
    | Unsigned, IShr width -> IShrU width
    | Unsigned, ICmp(width, cmp) -> ICmpU(width, cmp)
    | _ -> opWithWidth width op

let private isFloatType typeName =
    Set.contains typeName sourceFloatTypes

let private isBoolType typeName =
    typeName = "bool"

let private isCharType typeName =
    typeName = "char"

let private isUnitType typeName =
    typeName = "unit"

let private isNonRootScalarType typeName =
    isIntType typeName
    || isBoolType typeName
    || isCharType typeName
    || isUnitType typeName

let private typeNameLookupCandidates typeName =
    [ typeName; simpleTypeName typeName ]
    |> List.distinct

let private tryRecordType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Records |> Option.map (fun record -> name, record))

let private tryUnionType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Unions |> Option.map (fun unionShape -> name, unionShape))

let private tryEnumType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Enums |> Option.map (fun enumCases -> name, enumCases))

let private shapeOfType (types: TypeShapes) typeName =
    let rec resolve depth typeName =
        let baseTypeName, typeArgs = splitEncodedTypeName typeName
        let simpleBaseTypeName = simpleTypeName baseTypeName
        let isUnicodeQualifiedType =
            baseTypeName.StartsWith("Unicode.", StringComparison.Ordinal)
        let firstArgShape () =
            typeArgs
            |> List.tryHead
            |> Option.map (resolve (depth + 1))
            |> Option.defaultValue UnknownValue
        let collectionArgShape () =
            match typeArgs with
            | [] -> UnknownValue
            | [single] -> resolve (depth + 1) single
            | many -> TupleValue(many |> List.map (resolve (depth + 1)))
        let recordShape recordName =
            match typeArgs with
            | [] -> RecordValue recordName
            | args -> GenericRecordValue(recordName, args)
        if isIntType simpleBaseTypeName then IntValue(sourceIntWidth simpleBaseTypeName, sourceIntSign simpleBaseTypeName)
        elif isFloatType simpleBaseTypeName then
            if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue
        elif isCharType simpleBaseTypeName then CharValue
        elif isBoolType simpleBaseTypeName || isUnitType simpleBaseTypeName then int32Shape
        elif simpleBaseTypeName = "string" || baseTypeName = "System.String" then StringValue
        elif simpleBaseTypeName = "tuple" then TupleValue(typeArgs |> List.map (resolve (depth + 1)))
        elif simpleBaseTypeName = "anonrecord" then
            let parseFieldArg (arg: string) =
                let colon = arg.IndexOf(':')
                if colon <= 0 then
                    None
                else
                    let fieldName = arg.Substring(0, colon)
                    let fieldType = arg.Substring(colon + 1)
                    Some(fieldName, resolve (depth + 1) fieldType)
            AnonRecordValue(typeArgs |> List.choose parseFieldArg)
        elif simpleBaseTypeName = "option" then OptionValue(collectionArgShape ())
        elif simpleBaseTypeName = "ValueOption" || simpleBaseTypeName = "voption" then ValueOptionValue(collectionArgShape ())
        elif simpleBaseTypeName = "Choice" || simpleBaseTypeName = "FSharpChoice" then
            ChoiceValue(typeArgs |> List.map (resolve (depth + 1)))
        elif simpleBaseTypeName = "Lazy" then LazyValue(collectionArgShape ())
        elif simpleBaseTypeName = "array" then ArrayValue(collectionArgShape ())
        elif simpleBaseTypeName = "seq" || simpleBaseTypeName = "IEnumerable" then ResizeArrayValue(collectionArgShape ())
        elif simpleBaseTypeName = "ResizeArray" || simpleBaseTypeName = "List" then ResizeArrayValue(collectionArgShape ())
        elif simpleBaseTypeName = "Dictionary" then
            match typeArgs with
            | keyType :: valueType :: _ -> DictionaryValue(resolve (depth + 1) keyType, resolve (depth + 1) valueType)
            | _ -> DictionaryValue(UnknownValue, UnknownValue)
        elif simpleBaseTypeName = "HashSet" then
            HashSetValue(firstArgShape ())
        elif simpleBaseTypeName = "Set"
             || simpleBaseTypeName = "set"
             || simpleBaseTypeName = "FSharpSet" then
            ListValue(firstArgShape ())
        elif simpleBaseTypeName = "Stack" then
            StackValue(firstArgShape ())
        elif simpleBaseTypeName = "StringBuilder" then StringBuilderValue
        elif simpleBaseTypeName = "MemoryStream" then MemoryStreamValue
        elif simpleBaseTypeName = "DeflateStream" || simpleBaseTypeName = "BrotliStream" then CompressionStreamValue
        elif simpleBaseTypeName = "list" then ListValue(collectionArgShape ())
        elif simpleBaseTypeName = "Map" then
            match typeArgs with
            | keyType :: valueType :: _ -> TypedMapValue(resolve (depth + 1) keyType, resolve (depth + 1) valueType)
            | _ -> MapValue
        elif isUnicodeQualifiedType then
            match tryEnumType types baseTypeName, tryRecordType types baseTypeName, tryUnionType types baseTypeName with
            | Some(enumName, _), _, _ -> EnumValue enumName
            | None, Some(recordName, _), _ -> recordShape recordName
            | None, None, Some(unionName, _) -> UnionValue unionName
            | None, None, None -> UnknownValue
        elif tryRecordType types baseTypeName |> Option.isSome then
            tryRecordType types baseTypeName |> Option.map fst |> Option.map recordShape |> Option.get
        elif tryUnionType types baseTypeName |> Option.isSome then
            tryUnionType types baseTypeName |> Option.map fst |> Option.map UnionValue |> Option.get
        elif tryEnumType types baseTypeName |> Option.isSome then
            tryEnumType types baseTypeName |> Option.map fst |> Option.map EnumValue |> Option.get
        elif depth < 8 then
            match Map.tryFind baseTypeName types.TypeAliases |> Option.orElseWith (fun () -> Map.tryFind simpleBaseTypeName types.TypeAliases) with
            | Some aliasedType -> resolve (depth + 1) aliasedType
            | None -> UnknownValue
        else
            UnknownValue
    resolve 0 typeName

let private shapeOfDeclaredFieldType (types: TypeShapes) (field: FieldShape) =
    shapeOfType types (encodedTypeName field.TypeName field.TypeArgs)

let private recordShapeNameAndArgs =
    function
    | RecordValue recordName -> Some(recordName, [])
    | GenericRecordValue(recordName, typeArgs) -> Some(recordName, typeArgs)
    | _ -> None

let private shapeIsGcRoot =
    function
    | IntValue _
    | EnumValue _
    | CharValue
    | RawFloat64Value -> false
    | UnknownValue
    | FloatValue
    | StringValue
    | RecordValue _
    | GenericRecordValue _
    | AnonRecordValue _
    | UnionValue _
    | OptionValue _
    | ValueOptionValue _
    | ChoiceValue _
    | LazyValue _
    | TupleValue _
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _
    | DictionaryValue _
    | HashSetValue _
    | StackValue _
    | StringBuilderValue
    | MemoryStreamValue
    | CompressionStreamValue
    | ArrayBackedListValue _
    | ListValue _
    | MapValue
    | TypedMapValue _
    | RegexMatchValue
    | RegexGroupValue -> true

let private isFSharpArrayShape =
    function
    | ArrayValue _
    | ArrayBackedListValue _ -> true
    | _ -> false

let private isJsArrayShape =
    function
    | JsArrayValue _
    | ResizeArrayValue _
    | DictionaryValue _
    | HashSetValue _
    | StackValue _
    | StringBuilderValue
    | MemoryStreamValue
    | CompressionStreamValue -> true
    | _ -> false

let private isArrayLikeShape shape =
    isFSharpArrayShape shape || isJsArrayShape shape

let private isListShape =
    function
    | ListValue _ -> true
    | _ -> false

let private arrayElementShape =
    function
    | ArrayValue shape
    | JsArrayValue shape
    | ResizeArrayValue shape
    | HashSetValue shape
    | StackValue shape
    | ArrayBackedListValue shape
    | ListValue shape -> shape
    | StringValue -> CharValue
    | DictionaryValue(keyShape, valueShape) -> TupleValue [keyShape; valueShape]
    | StringBuilderValue -> StringValue
    | MemoryStreamValue -> IntValue(W8, Unsigned)
    | _ -> UnknownValue

let private typeNameIsGcRoot (types: TypeShapes) typeName =
    let rec resolve depth typeName =
        match shapeOfType types typeName with
        | IntValue _
        | EnumValue _
        | CharValue
        | RawFloat64Value -> false
        | _ ->
            if isNonRootScalarType (simpleTypeName typeName) then false
            elif depth < 8 then
                match Map.tryFind typeName types.TypeAliases |> Option.orElseWith (fun () -> Map.tryFind (simpleTypeName typeName) types.TypeAliases) with
                | Some aliasedType -> resolve (depth + 1) aliasedType
                | None -> true
            else
                true
    resolve 0 typeName

let private fsharpAggregateRootMask (fieldIsRoot: bool list) =
    fieldIsRoot
    |> List.mapi (fun i isRoot -> if isRoot then 1L <<< i else 0L)
    |> List.fold (|||) 0L

let private fsharpAggregateCtorWithMask ctorName fieldIsRoot =
    sprintf "%s:gc=%X" ctorName (fsharpAggregateRootMask fieldIsRoot)

let private tagForHiddenSlot typeName value =
    let simple = simpleTypeName typeName
    if isIntType simple then
        let raw =
            coerceIntExpr W64 value (IntValue(sourceIntWidth simple, sourceIntSign simple))
        HL.Op(IOr W64, [
            HL.Op(IShl W64, [raw; intLit 3L])
            intLit Js.IR.Types.Tag.Smi
        ])
    else
        value

let private untagFromHiddenSlot typeName value =
    let simple = simpleTypeName typeName
    if isIntType simple then
        let raw =
            match sourceIntSign simple with
            | Signed -> HL.Op(IShr W64, [value; intLit 3L])
            | Unsigned -> HL.Op(IShrU W64, [value; intLit 3L])
        coerceIntExpr (sourceIntWidth simple) raw (IntValue(sourceIntWidth simple, sourceIntSign simple))
    else
        value

type LoweredExpr = {
    Expr: HL.Expr
    Shape: ValueShape
}

type ParsedPattern =
    | PatWild
    | PatNamed of string
    | PatConst of HL.Expr * ValueShape
    | PatUnion of string * ParsedPattern list
    | PatTuple of ParsedPattern list
    | PatArray of ParsedPattern list
    | PatListEmpty
    | PatListCons of ParsedPattern * ParsedPattern
    | PatOr of ParsedPattern list
    | PatAnd of ParsedPattern list

type PatternBinding = {
    Name: string
    Value: HL.Expr
    Shape: ValueShape
}

type LoweredPattern = {
    Tests: HL.Expr list
    Bindings: PatternBinding list
}

let mutable private freshCounter = 0

let private freshIdent prefix =
    freshCounter <- freshCounter + 1
    sourceIdent (sprintf "__fcs_%s_%d" prefix freshCounter)

let private taggedNumberToRawFloat64BitsExpr value =
    let numberId = freshIdent "raw_float_value"
    let absId = freshIdent "raw_float_abs"
    let numberRef = HL.Var numberId
    let absRef = HL.Var absId
    let tagExpr = HL.Op(IAnd W64, [numberRef; intLit Js.IR.Types.Tag.Mask])
    let isSmi = HL.Op(ICmp(W64, Eq), [tagExpr; intLit Js.IR.Types.Tag.Smi])
    let isHeapTag = HL.Op(ICmp(W64, Eq), [tagExpr; intLit Js.IR.Types.Tag.Heap])
    let isNonZero = HL.Op(ICmp(W64, Ne), [numberRef; intLit 0L])
    let isHeap = HL.IfRawBool(isHeapTag, isNonZero, intLit 0L)
    let nanBits = intLit 0x7FF8000000000000L
    let heapBits =
        HL.Let(
            [absId],
            call "heap_abs_from_ref" [numberRef],
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [HL.Load(W8, absRef); intLit Js.IR.Types.HeapTag.Number]),
                HL.Load(W64, HL.Op(IAdd W64, [absRef; intLit 4L])),
                nanBits))
    HL.Let(
        [numberId],
        call "to_number" [value],
        HL.IfRawBool(
            isSmi,
            HL.Intrinsic(FloatFromInt, [HL.Op(IShr W64, [numberRef; intLit 3L])]),
            HL.IfRawBool(isHeap, heapBits, nanBits)))

let private unitConst expr =
    caseName expr = "Const"
    && (unionCaseAndFields expr |> snd |> List.head |> snd |> caseName) = "Unit"

let private rawFloat64BitsExprForShape shape expr =
    match shape with
    | RawFloat64Value -> expr
    | FloatValue -> taggedNumberToRawFloat64BitsExpr expr
    | IntValue _ -> HL.Intrinsic(FloatFromInt, [coerceIntExpr W64 expr shape])
    | CharValue
    | EnumValue _ -> HL.Intrinsic(FloatFromInt, [expr])
    | _ -> taggedNumberToRawFloat64BitsExpr expr

let private aggregateSlotIsGcRoot shape =
    match shape with
    | RawFloat64Value -> true
    | _ -> shapeIsGcRoot shape

let private aggregateSlotExprForShape shape expr =
    match shape with
    | RawFloat64Value -> boxRawFloat64Bits expr
    | _ -> expr

let private aggregateSlotExpr (value: LoweredExpr) =
    aggregateSlotExprForShape value.Shape value.Expr

let private aggregateSlotLoadExprForShape shape expr =
    match shape with
    | RawFloat64Value -> taggedNumberToRawFloat64BitsExpr expr
    | _ -> expr

let private lowerTopValueReference name expr shape =
    match shape with
    | IntValue _
    | CharValue
    | FloatValue
    | RawFloat64Value
    | StringValue ->
        { Expr = expr; Shape = shape }
    | _ ->
        { Expr = HL.Var(sourceIdent name); Shape = shape }

let private arrayOrListIsArray (fields: (string * obj) list) =
    tryField "isArray" fields
    |> Option.bind (function :? bool as isArray -> Some isArray | _ -> None)
    |> Option.defaultValue false

let rec private containsUnitArgumentPattern value =
    if isNull value || isPrimitiveLike value then
        false
    else
        match tryAsOption value with
        | Some null -> false
        | Some child -> containsUnitArgumentPattern child
        | None ->
            match tryAsList value with
            | Some xs -> xs |> List.exists containsUnitArgumentPattern
            | None when value.GetType().IsArray ->
                value :?> IEnumerable |> Seq.cast<obj> |> Seq.exists containsUnitArgumentPattern
            | None when isUnion value ->
                let name = fullName value
                if not (name.Contains("SynPat", StringComparison.Ordinal) || name.Contains("SynArgPats", StringComparison.Ordinal)) then
                    false
                else
                    let cname, fields = unionCaseAndFields value
                    cname = "Unit"
                    || fields
                       |> List.exists (fun (_, child) ->
                           (not (isNull child) && isUnion child && caseName child = "Unit")
                           || containsUnitArgumentPattern child)
            | None -> false

let private isFunctionBinding binding =
    binding.IsFunction

let private shapeOfParam (types: TypeShapes) typeName =
    match typeName with
    | Some name ->
        let baseName, _ = splitEncodedTypeName name
        if useFcsRawFloatIntrinsics() && isFloatType (simpleTypeName baseName) then
            RawFloat64Value
        else
            shapeOfType types name
    | None -> UnknownValue

let private bindingParamValues types binding overrideShapes =
    binding.Params
    |> List.mapi (fun i p ->
        let annotated =
            binding.ParamTypeNames
            |> List.tryItem i
            |> Option.defaultValue None
            |> shapeOfParam types
        let shape =
            match annotated, overrideShapes |> List.tryItem i with
            | UnknownValue, Some inferred -> inferred
            | _ -> annotated
        p, shape)
    |> Map.ofList

let private overlayValueShapes baseValues overlay =
    (baseValues, overlay)
    ||> Map.fold (fun acc k v -> Map.add k v acc)

let private shapeOfLiteralExpr expr =
    match expr with
    | HL.Lit(HL.LInt n) -> shapeOfIntLiteral n
    | HL.Lit(HL.LFloat _) -> FloatValue
    | HL.Lit(HL.LString _) -> StringValue
    | _ -> UnknownValue

let private fsharpFloatConstShape () =
    if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue

let private shapeOfConstValue value =
    match caseName value with
    | "Int64" -> int64Shape
    | "UInt64" -> unsignedInt64Shape
    | "Int32" -> int32Shape
    | "SByte" -> IntValue(W8, Signed)
    | "Int16" -> IntValue(W16, Signed)
    | "UInt32"
    | "UInt" -> unsignedInt32Shape
    | "Byte" -> IntValue(W8, Unsigned)
    | "UInt16" -> IntValue(W16, Unsigned)
    | "Bool"
    | "Unit" -> int32Shape
    | "Char" -> CharValue
    | "Double"
    | "Single"
    | "Decimal" -> fsharpFloatConstShape()
    | "String" -> StringValue
    | _ -> UnknownValue

let private literalForShape shape lit =
    match shape, lit with
    | RawFloat64Value, HL.Lit(HL.LFloat value) -> rawFloat64BitsLit value
    | _ -> lit

let private tryMergeRecordShapeName (leftName: string) (rightName: string) =
    if leftName = rightName then
        Some leftName
    elif leftName.EndsWith("." + rightName, StringComparison.Ordinal) then
        Some leftName
    elif rightName.EndsWith("." + leftName, StringComparison.Ordinal) then
        Some rightName
    else
        None

let rec private mergeValueShape left right =
    match left, right with
    | CharValue, CharValue -> CharValue
    | EnumValue leftName, EnumValue rightName when leftName = rightName -> EnumValue leftName
    | IntValue(leftWidth, leftSign), IntValue(rightWidth, rightSign) ->
        widenIntShape leftWidth leftSign rightWidth rightSign
    | CharValue, IntValue(width, _)
    | IntValue(width, _), CharValue -> IntValue(width, Unsigned)
    | RecordValue leftName, RecordValue rightName ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map RecordValue
        |> Option.defaultValue UnknownValue
    | GenericRecordValue(leftName, leftArgs), GenericRecordValue(rightName, rightArgs) when leftArgs = rightArgs ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map (fun name -> GenericRecordValue(name, leftArgs))
        |> Option.defaultValue UnknownValue
    | RecordValue leftName, GenericRecordValue(rightName, rightArgs)
    | GenericRecordValue(rightName, rightArgs), RecordValue leftName ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map (fun name -> GenericRecordValue(name, rightArgs))
        |> Option.defaultValue UnknownValue
    | UnknownValue, shape
    | shape, UnknownValue -> shape
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let merged = List.map2 mergeValueShape leftElems rightElems
        TupleValue merged
    | AnonRecordValue leftFields, AnonRecordValue rightFields when (leftFields |> List.map fst) = (rightFields |> List.map fst) ->
        let merged =
            (leftFields, rightFields)
            ||> List.map2 (fun (leftName, leftShape) (_, rightShape) -> leftName, mergeValueShape leftShape rightShape)
        if merged |> List.exists (snd >> ((=) UnknownValue)) then UnknownValue else AnonRecordValue merged
    | OptionValue leftElem, OptionValue rightElem ->
        OptionValue(mergeValueShape leftElem rightElem)
    | ValueOptionValue leftElem, ValueOptionValue rightElem ->
        ValueOptionValue(mergeValueShape leftElem rightElem)
    | ChoiceValue leftElems, ChoiceValue rightElems when leftElems.Length = rightElems.Length ->
        ChoiceValue(List.map2 mergeValueShape leftElems rightElems)
    | LazyValue leftElem, LazyValue rightElem ->
        LazyValue(mergeValueShape leftElem rightElem)
    | ArrayValue leftElem, ArrayValue rightElem ->
        ArrayValue(mergeValueShape leftElem rightElem)
    | JsArrayValue leftElem, JsArrayValue rightElem ->
        JsArrayValue(mergeValueShape leftElem rightElem)
    | ResizeArrayValue leftElem, ResizeArrayValue rightElem ->
        ResizeArrayValue(mergeValueShape leftElem rightElem)
    | DictionaryValue(leftKey, leftValue), DictionaryValue(rightKey, rightValue) ->
        DictionaryValue(mergeValueShape leftKey rightKey, mergeValueShape leftValue rightValue)
    | HashSetValue leftElem, HashSetValue rightElem ->
        HashSetValue(mergeValueShape leftElem rightElem)
    | StackValue leftElem, StackValue rightElem ->
        StackValue(mergeValueShape leftElem rightElem)
    | StringBuilderValue, StringBuilderValue ->
        StringBuilderValue
    | ArrayBackedListValue leftElem, ArrayBackedListValue rightElem ->
        ArrayBackedListValue(mergeValueShape leftElem rightElem)
    | ListValue leftElem, ListValue rightElem ->
        ListValue(mergeValueShape leftElem rightElem)
    | TypedMapValue(leftKey, leftValue), TypedMapValue(rightKey, rightValue) ->
        TypedMapValue(mergeValueShape leftKey rightKey, mergeValueShape leftValue rightValue)
    | MapValue, TypedMapValue _
    | TypedMapValue _, MapValue ->
        if left = MapValue then right else left
    | _ when left = right -> left
    | _ -> UnknownValue

let private numericIntConstraintShape argShapes =
    argShapes
    |> List.choose (function
        | IntValue(width, sign) -> Some(IntValue(width, sign))
        | CharValue -> Some unsignedInt32Shape
        | _ -> None)
    |> List.fold mergeValueShape UnknownValue
    |> function
       | IntValue _ as shape -> shape
       | _ -> int32Shape

let private knownReturnShapeForName (_name: string) : ValueShape option =
    None

let private knownBindingReturnShape (binding: Binding) =
    knownReturnShapeForName binding.Name

let private bindingReturnShape types (binding: Binding) =
    knownBindingReturnShape binding
    |> Option.orElseWith (fun () -> binding.ReturnTypeName |> Option.map (shapeOfType types))
    |> Option.defaultValue UnknownValue

let private mergeBindingReturnShape types binding bodyShape =
    match bindingReturnShape types binding, bodyShape with
    | FloatValue, RawFloat64Value when useFcsRawFloatIntrinsics() -> RawFloat64Value
    | declaredShape, _ -> mergeValueShape declaredShape bodyShape

let rec private mergeBranchValueShape left right =
    match left, right with
    | UnknownValue, shape
    | shape, UnknownValue -> shape
    | EnumValue leftName, EnumValue rightName when leftName = rightName -> EnumValue leftName
    | IntValue(leftWidth, leftSign), IntValue(rightWidth, rightSign) ->
        widenIntShape leftWidth leftSign rightWidth rightSign
    | RecordValue leftName, RecordValue rightName ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map RecordValue
        |> Option.defaultValue UnknownValue
    | GenericRecordValue(leftName, leftArgs), GenericRecordValue(rightName, rightArgs) when leftArgs = rightArgs ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map (fun name -> GenericRecordValue(name, leftArgs))
        |> Option.defaultValue UnknownValue
    | RecordValue leftName, GenericRecordValue(rightName, rightArgs)
    | GenericRecordValue(rightName, rightArgs), RecordValue leftName ->
        tryMergeRecordShapeName leftName rightName
        |> Option.map (fun name -> GenericRecordValue(name, rightArgs))
        |> Option.defaultValue UnknownValue
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let merged = List.map2 mergeBranchValueShape leftElems rightElems
        TupleValue merged
    | AnonRecordValue leftFields, AnonRecordValue rightFields when (leftFields |> List.map fst) = (rightFields |> List.map fst) ->
        let merged =
            (leftFields, rightFields)
            ||> List.map2 (fun (leftName, leftShape) (_, rightShape) -> leftName, mergeBranchValueShape leftShape rightShape)
        if merged |> List.exists (snd >> ((=) UnknownValue)) then UnknownValue else AnonRecordValue merged
    | OptionValue UnknownValue, OptionValue elem
    | OptionValue elem, OptionValue UnknownValue ->
        OptionValue elem
    | OptionValue leftElem, OptionValue rightElem ->
        OptionValue(mergeBranchValueShape leftElem rightElem)
    | ValueOptionValue UnknownValue, ValueOptionValue elem
    | ValueOptionValue elem, ValueOptionValue UnknownValue ->
        ValueOptionValue elem
    | ValueOptionValue leftElem, ValueOptionValue rightElem ->
        ValueOptionValue(mergeBranchValueShape leftElem rightElem)
    | ChoiceValue leftElems, ChoiceValue rightElems when leftElems.Length = rightElems.Length ->
        ChoiceValue(List.map2 mergeBranchValueShape leftElems rightElems)
    | LazyValue leftElem, LazyValue rightElem ->
        LazyValue(mergeBranchValueShape leftElem rightElem)
    | ArrayValue leftElem, ArrayValue rightElem ->
        ArrayValue(mergeBranchValueShape leftElem rightElem)
    | JsArrayValue leftElem, JsArrayValue rightElem ->
        JsArrayValue(mergeBranchValueShape leftElem rightElem)
    | ResizeArrayValue leftElem, ResizeArrayValue rightElem ->
        ResizeArrayValue(mergeBranchValueShape leftElem rightElem)
    | DictionaryValue(leftKey, leftValue), DictionaryValue(rightKey, rightValue) ->
        DictionaryValue(mergeBranchValueShape leftKey rightKey, mergeBranchValueShape leftValue rightValue)
    | HashSetValue leftElem, HashSetValue rightElem ->
        HashSetValue(mergeBranchValueShape leftElem rightElem)
    | StackValue leftElem, StackValue rightElem ->
        StackValue(mergeBranchValueShape leftElem rightElem)
    | ListValue leftElem, ListValue rightElem ->
        ListValue(mergeBranchValueShape leftElem rightElem)
    | TypedMapValue(leftKey, leftValue), TypedMapValue(rightKey, rightValue) ->
        TypedMapValue(mergeBranchValueShape leftKey rightKey, mergeBranchValueShape leftValue rightValue)
    | MapValue, TypedMapValue _
    | TypedMapValue _, MapValue ->
        if left = MapValue then right else left
    | _ when left = right -> left
    | _ -> UnknownValue

let private isSynPatValue value =
    not (isNull value)
    && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynPat", StringComparison.Ordinal)

let rec private immediatePatternChildren value =
    if isNull value || isPrimitiveLike value then
        []
    elif isSynPatValue value then
        [value]
    else
        match tryAsOption value with
        | Some null -> []
        | Some child -> immediatePatternChildren child
        | None ->
            match tryAsList value with
            | Some xs -> xs |> List.collect immediatePatternChildren
            | None when value.GetType().IsArray ->
                value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList |> List.collect immediatePatternChildren
            | None when isUnion value ->
                unionCaseAndFields value
                |> snd
                |> List.collect (snd >> immediatePatternChildren)
            | None ->
                childrenOf value |> List.collect immediatePatternChildren

let private immediatePatternFields fields =
    fields |> List.collect (snd >> immediatePatternChildren)

let private longIdentNameFromFields fields =
    tryField "longDotId" fields
    |> Option.map collectIdentTexts
    |> Option.bind List.tryLast

let private longIdentPathFromFields fields =
    tryField "longDotId" fields
    |> Option.map collectIdentTexts
    |> Option.filter (List.isEmpty >> not)
    |> Option.map qualifiedName

let rec private parsePattern pat =
    let cname = caseName pat
    let _, fields = unionCaseAndFields pat
    match cname with
    | "Wild" -> PatWild
    | "Named" ->
        let name =
            tryField "ident" fields
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.orElseWith (fun () -> collectIdentTexts pat |> List.tryHead)
            |> Option.defaultValue "_"
        PatNamed name
    | "Const" ->
        let constValue =
            fields
            |> List.tryHead
            |> Option.map snd
            |> Option.defaultWith (fun () -> failwith "Const pattern had no literal")
        let lit = literalOfConst constValue
        let shape =
            match shapeOfConstValue constValue, lit with
            | UnknownValue, _ -> shapeOfLiteralExpr lit
            | known, _ -> known
        PatConst(literalForShape shape lit, shape)
    | "LongIdent" ->
        let caseText =
            longIdentPathFromFields fields
            |> Option.orElseWith (fun () -> collectIdentTexts pat |> function | [] -> None | names -> Some(qualifiedName names))
            |> Option.defaultWith (fun () -> failwith "LongIdent pattern had no identifier")
        let args =
            tryField "argPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue []
            |> List.map parsePattern
        if simpleName caseText = "KeyValue" && args.Length = 2 then
            PatTuple args
        else
            PatUnion(caseText, args)
    | "Tuple" ->
        let args =
            tryField "elementPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue (immediatePatternFields fields)
            |> List.map parsePattern
        PatTuple args
    | "ArrayOrList" ->
        let elems =
            tryField "elementPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue (immediatePatternFields fields)
            |> List.map parsePattern
        if arrayOrListIsArray fields then
            PatArray elems
        else
            List.foldBack (fun head tail -> PatListCons(head, tail)) elems PatListEmpty
    | "ListCons" ->
        match immediatePatternFields fields with
        | head :: tail :: _ -> PatListCons(parsePattern head, parsePattern tail)
        | _ -> failwithf "ListCons pattern had unexpected fields: %s" (describeFields fields)
    | "Paren"
    | "Typed" ->
        immediatePatternFields fields
        |> List.tryHead
        |> Option.map parsePattern
        |> Option.defaultValue PatWild
    | "Or" ->
        let alts = immediatePatternFields fields |> List.map parsePattern
        PatOr alts
    | "Ands" ->
        let parts = immediatePatternFields fields |> List.map parsePattern
        PatAnd parts
    | "As" ->
        let parts = immediatePatternFields fields |> List.map parsePattern
        PatAnd parts
    | "Null" ->
        PatConst(intLit (int64 Js.Value.Tagged.jsNull), UnknownValue)
    | _ ->
        match collectIdentTexts pat with
        | [name] -> PatNamed name
        | name :: args when simpleName name = "KeyValue" && args.Length = 2 ->
            PatTuple(args |> List.map PatNamed)
        | name :: args -> PatUnion(name, args |> List.map PatNamed)
        | [] -> PatWild

let rec private parsedPatternSummary pat =
    match pat with
    | PatWild -> "_"
    | PatNamed name -> name
    | PatConst(_, shape) -> sprintf "const:%A" shape
    | PatUnion(name, args) -> sprintf "%s(%s)" name (args |> List.map parsedPatternSummary |> String.concat ",")
    | PatTuple args -> sprintf "(%s)" (args |> List.map parsedPatternSummary |> String.concat ",")
    | PatArray args -> sprintf "[|%s|]" (args |> List.map parsedPatternSummary |> String.concat ",")
    | PatListEmpty -> "[]"
    | PatListCons(head, tail) -> sprintf "%s::%s" (parsedPatternSummary head) (parsedPatternSummary tail)
    | PatOr args -> sprintf "or(%s)" (args |> List.map parsedPatternSummary |> String.concat "|")
    | PatAnd args -> sprintf "and(%s)" (args |> List.map parsedPatternSummary |> String.concat "&")

let private caseSimpleName = simpleTypeName

let private tryLongIdentParts expr =
    match caseName expr with
    | "Ident" ->
        collectIdentTexts expr
        |> function
           | [] -> None
           | names -> Some names
    | "LongIdent" ->
        let _, fields = unionCaseAndFields expr
        tryField "longDotId" fields
        |> Option.map collectIdentTexts
    | _ -> None

let private tryFindRecordShapeByName (types: TypeShapes) recordName =
    match Map.tryFind recordName types.Records with
    | Some record -> Some record
    | None ->
        let simpleRecordName = simpleTypeName recordName
        types.Records
        |> Map.toList
        |> List.choose (fun (candidateName, record) ->
            let simpleCandidateName = simpleTypeName candidateName
            if candidateName = recordName
               || candidateName.EndsWith("." + recordName, StringComparison.Ordinal)
               || simpleCandidateName = simpleRecordName then
                Some record
            else
                None)
        |> List.distinctBy _.Name
        |> function
           | [record] -> Some record
           | _ -> None

let private allRecordShapes (types: TypeShapes) =
    types.Records
    |> Map.toList
    |> List.map snd
    |> List.distinctBy _.Name

let private tryUniqueRecordField (types: TypeShapes) fieldName =
    let matches =
        allRecordShapes types
        |> List.choose (fun record ->
            record.Fields
            |> List.tryFind (fun field -> field.Name = fieldName)
            |> Option.map (fun field -> record, field))
    match matches with
    | [record, field] -> Some(record, field)
    | _ -> None

let private tryRecordWithFields (types: TypeShapes) fieldNames =
    let wanted = Set.ofList fieldNames
    allRecordShapes types
    |> List.choose (fun record ->
        let actual = record.Fields |> List.map _.Name |> Set.ofList
        if Set.isSubset wanted actual then Some record else None)
    |> function
       | [record] -> Some record
       | _ -> None

let private tryInputPosRecordField (types: TypeShapes) fieldName =
    if fieldName <> "Input" && fieldName <> "Pos" then
        None
    else
        allRecordShapes types
        |> List.choose (fun record ->
            let fields = record.Fields |> List.map _.Name |> Set.ofList
            let inputField = record.Fields |> List.tryFind (fun field -> field.Name = "Input" && field.TypeName = "string")
            let posField = record.Fields |> List.tryFind (fun field -> field.Name = "Pos" && isIntType field.TypeName)
            if fields = Set.ofList ["Input"; "Pos"] && inputField.IsSome && posField.IsSome then
                record.Fields
                |> List.tryFind (fun field -> field.Name = fieldName)
                |> Option.map (fun field -> record, field)
            else
                None)
        |> List.sortBy (fun (record, _) -> record.Name)
        |> List.tryHead

let private isCommonPropertyName =
    function
    | "Length"
    | "Count"
    | "IsEmpty"
    | "IsSome"
    | "Value" -> true
    | _ -> false

let private tryRecordFieldForBaseWithTypeArgs (env: LowerEnv) baseName fieldName =
    match Map.tryFind baseName env.Values |> Option.bind recordShapeNameAndArgs with
    | Some(recordName, typeArgs) ->
        tryFindRecordShapeByName env.Types recordName
        |> Option.bind (fun record ->
                    record.Fields
                    |> List.tryFind (fun field -> field.Name = fieldName)
                    |> Option.map (fun field -> record, typeArgs, field))
    | None ->
        match Map.tryFind baseName env.Values with
        | Some UnknownValue when not (isCommonPropertyName fieldName) ->
            tryUniqueRecordField env.Types fieldName
            |> Option.map (fun (record, field) -> record, [], field)
            |> Option.orElseWith (fun () ->
                tryInputPosRecordField env.Types fieldName
                |> Option.map (fun (record, field) -> record, [], field))
            |> Option.orElseWith (fun () ->
                if baseName = "state" && fieldName = "Pos" then
                    tryRecordWithFields env.Types ["Tokens"; "Pos"]
                    |> Option.bind (fun record ->
                        record.Fields
                        |> List.tryFind (fun field -> field.Name = fieldName)
                        |> Option.map (fun field -> record, [], field))
                else
                    None)
        | None when not (isCommonPropertyName fieldName) ->
            tryUniqueRecordField env.Types fieldName
            |> Option.map (fun (record, field) -> record, [], field)
            |> Option.orElseWith (fun () ->
                tryInputPosRecordField env.Types fieldName
                |> Option.map (fun (record, field) -> record, [], field))
            |> Option.orElseWith (fun () ->
                if baseName = "state" && fieldName = "Pos" then
                    tryRecordWithFields env.Types ["Tokens"; "Pos"]
                    |> Option.bind (fun record ->
                        record.Fields
                        |> List.tryFind (fun field -> field.Name = fieldName)
                        |> Option.map (fun field -> record, [], field))
                else
                    None)
        | _ ->
            None

let private tryRecordFieldForBase (env: LowerEnv) baseName fieldName =
    tryRecordFieldForBaseWithTypeArgs env baseName fieldName
    |> Option.map (fun (record, _, field) -> record, field)

let private isCompactPrivateRecord recordName =
    // Ordinary F# records are private compiler values and should not use the
    // shared DOM hidden-slot object model. SharedContract lists the explicit
    // JS/F# heap boundary records for this experiment.
    not (DomSchema.SharedContract.isSharedRecordType recordName)

let private isUnsignedIntType typeName =
    isIntType typeName && sourceIntSign typeName = Unsigned

let private compactRecordFieldIndex (record: RecordShape) (field: FieldShape) =
    record.Fields
    |> List.findIndex (fun candidate -> candidate.Name = field.Name)
    |> int64

let private compactRecordFieldStoresRaw (record: RecordShape) (field: FieldShape) =
    isCompactPrivateRecord record.Name && isUnsignedIntType field.TypeName

let private recordFieldStoredValue (record: RecordShape) (field: FieldShape) (value: LoweredExpr) =
    if isFloatType field.TypeName then
        match value.Shape with
        | FloatValue -> value.Expr
        | _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape value.Shape value.Expr)
    elif compactRecordFieldStoresRaw record field then
        coerceIntExpr W64 value.Expr (IntValue(sourceIntWidth field.TypeName, sourceIntSign field.TypeName))
    else
        tagForHiddenSlot field.TypeName value.Expr

let private fieldSlotStoredValue typeName (value: LoweredExpr) =
    if isFloatType typeName then
        match value.Shape with
        | FloatValue -> value.Expr
        | _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape value.Shape value.Expr)
    else
        tagForHiddenSlot typeName value.Expr

let private fieldSlotLoadedValue typeName shape value =
    if isFloatType typeName then
        aggregateSlotLoadExprForShape shape value
    else
        untagFromHiddenSlot typeName value

let private recordFieldRawGet (record: RecordShape) (field: FieldShape) value =
    if isCompactPrivateRecord record.Name then
        let index = compactRecordFieldIndex record field
        if compactRecordFieldStoresRaw record field then
            call "fsharp_private_immutable_field_get" [value; intLit index]
        elif isIntType field.TypeName then
            if not field.IsMutable then
                call "fsharp_private_immutable_field_get_smi" [value; intLit index]
            elif useFSharpFastPrivateRecordSmiFields() then
                let builtin =
                    if useFSharpUncheckedPrivateRecordSmiGet() then
                        "fsharp_private_field_get_smi_unchecked"
                    else
                        "fsharp_private_field_get_smi"
                call builtin [value; intLit index]
            else
                call "fsharp_compact_field_get_smi" [value; intLit index]
        else
            call "fsharp_private_immutable_field_get_unchecked" [value; intLit index]
    else
        hiddenSlotGet value field.Slot

let private substituteGenericFieldType currentTypeArgs typeName =
    match typeName, currentTypeArgs with
    | ("T" | "'T"), arg :: _ -> arg
    | _ -> typeName

let private substituteGenericFieldTypeArgs currentTypeArgs (field: FieldShape) =
    field.TypeArgs
    |> List.map (substituteGenericFieldType currentTypeArgs)

let private shapeOfField (types: TypeShapes) currentTypeArgs (field: FieldShape) =
    let effectiveTypeName = substituteGenericFieldType currentTypeArgs field.TypeName
    let effectiveTypeArgs = substituteGenericFieldTypeArgs currentTypeArgs field
    shapeOfType types (encodedTypeName effectiveTypeName effectiveTypeArgs), effectiveTypeName, effectiveTypeArgs

let private lowerRecordFieldGet (env: LowerEnv) (receiver: HL.Expr) (record: RecordShape) currentTypeArgs (field: FieldShape) : LoweredExpr * string list =
    let shape, effectiveTypeName, effectiveTypeArgs = shapeOfField env.Types currentTypeArgs field
    let raw = recordFieldRawGet record field receiver
    let isUnionValue =
        Map.containsKey effectiveTypeName env.Types.Unions
    if isUnionValue && not (isCompactPrivateRecord record.Name) then
        failwithf "Union-valued field '%s.%s' can only be lowered as a projected match/set in this spike" record.Name field.Name
    let expr =
        if compactRecordFieldStoresRaw record field then raw
        elif isUnionValue then raw
        elif isFloatType effectiveTypeName then aggregateSlotLoadExprForShape shape raw
        else untagFromHiddenSlot effectiveTypeName raw
    let nextRecordArgs =
        match shape with
        | RecordValue _
        | GenericRecordValue _ -> effectiveTypeArgs
        | _ -> []
    ({ Expr = expr; Shape = shape }: LoweredExpr), nextRecordArgs

let private recordFieldSet (record: RecordShape) (field: FieldShape) value tagged =
    if isCompactPrivateRecord record.Name then
        let index = compactRecordFieldIndex record field
        if isIntType field.TypeName then
            if useFSharpFastPrivateRecordSmiFields() then
                let builtin =
                    if useFSharpUncheckedPrivateRecordSmiSet() then
                        "fsharp_private_field_set_smi_unchecked"
                    else
                        "fsharp_private_field_set_smi"
                call builtin [value; intLit index; tagged]
            else
                call "fsharp_compact_field_set_smi" [value; intLit index; tagged]
        else
            call "fsharp_private_field_set_unchecked" [value; intLit index; tagged]
    else
        call "hidden_slot_set" [value; intLit field.Slot; tagged]

let private tryRecordFieldForCurrentShapeWithTypeArgs (env: LowerEnv) shape fieldName =
    match recordShapeNameAndArgs shape with
    | Some(recordName, typeArgs) ->
        tryFindRecordShapeByName env.Types recordName
        |> Option.bind (fun record ->
            record.Fields
            |> List.tryFind (fun field -> field.Name = fieldName)
            |> Option.map (fun field -> record, typeArgs, field))
    | None ->
        match shape with
        | UnknownValue when not (isCommonPropertyName fieldName) ->
            tryUniqueRecordField env.Types fieldName
            |> Option.map (fun (record, field) -> record, [], field)
            |> Option.orElseWith (fun () ->
                tryInputPosRecordField env.Types fieldName
                |> Option.map (fun (record, field) -> record, [], field))
        | _ ->
            None

let private tryRecordFieldForCurrentShape (env: LowerEnv) shape fieldName =
    tryRecordFieldForCurrentShapeWithTypeArgs env shape fieldName
    |> Option.map (fun (record, _, field) -> record, field)

let private tryLowerResolvedReference (env: LowerEnv) name =
    if Map.containsKey name env.Constants then
        let value = env.Constants.[name]
        Some { Expr = HL.Lit(HL.LInt value); Shape = shapeOfIntLiteral value }
    elif Map.containsKey name env.TopValues then
        let expr, shape = env.TopValues.[name]
        Some(lowerTopValueReference name expr shape)
    elif Map.containsKey name env.Values then
        Some { Expr = HL.Var(sourceIdent name); Shape = env.Values.[name] }
    else
        None

let private tryLowerPathBase (env: LowerEnv) prefix =
    let text = qualifiedName prefix
    if prefix.Length = 1 && Set.contains text env.Locals then
        Some { Expr = HL.Var(sourceIdent text); Shape = Map.tryFind text env.Values |> Option.defaultValue UnknownValue }
    else
        let canonical = resolveAlias env text
        tryLowerResolvedReference env canonical
        |> Option.orElseWith (fun () ->
            if canonical = text then None else tryLowerResolvedReference env text)

let private tryLowerRecordPathValue (env: LowerEnv) names : LoweredExpr option =
    match names with
    | baseName :: fieldNames when not (List.isEmpty fieldNames) ->
        let rec loop (current: LoweredExpr) currentTypeArgs remaining =
            match remaining with
            | [] -> Some current
            | fieldName :: rest ->
                match fieldName, current.Shape with
                | "Value", LazyValue valueShape ->
                    let next = { Expr = HL.Call(current.Expr, []); Shape = valueShape }
                    loop next [] rest
                | "Value", OptionValue valueShape
                | "Value", ValueOptionValue valueShape ->
                    let payload = call "fsharp_private_immutable_field_get_unchecked" [current.Expr; intLit 1L]
                    let next = { Expr = aggregateSlotLoadExprForShape valueShape payload; Shape = valueShape }
                    loop next [] rest
                | _ ->
                    match current.Shape with
                    | AnonRecordValue fields ->
                        fields
                        |> List.mapi (fun index (name, shape) -> index, name, shape)
                        |> List.tryFind (fun (_, name, _) -> name = fieldName)
                        |> Option.bind (fun (index, _, shape) ->
                            let next =
                                {
                                    Expr = call "fsharp_private_immutable_field_get_unchecked" [current.Expr; intLit (int64 index)]
                                    Shape = shape
                                }
                            loop next [] rest)
                    | _ ->
                        tryRecordFieldForCurrentShapeWithTypeArgs env current.Shape fieldName
                        |> Option.bind (fun (record, shapeTypeArgs, field) ->
                            let typeArgs = if List.isEmpty currentTypeArgs then shapeTypeArgs else currentTypeArgs
                            let next, nextTypeArgs = lowerRecordFieldGet env current.Expr record typeArgs field
                            loop next nextTypeArgs rest)
        let resolvedBases =
            [ names.Length - 1 .. -1 .. 1 ]
            |> List.choose (fun prefixLength ->
                let prefix = names |> List.take prefixLength
                let rest = names |> List.skip prefixLength
                tryLowerPathBase env prefix
                |> Option.map (fun lowered -> lowered, rest))
        let fallbackBase =
            { Expr = HL.Var(sourceIdent baseName); Shape = Map.tryFind baseName env.Values |> Option.defaultValue UnknownValue },
            fieldNames
        (resolvedBases @ [fallbackBase])
        |> List.tryPick (fun (baseValue, rest) -> loop baseValue [] rest)
    | _ -> None

let private lowerAliasedReference (env: LowerEnv) canonical =
    if Map.containsKey canonical env.Constants then
        let value = env.Constants.[canonical]
        { Expr = HL.Lit(HL.LInt value); Shape = shapeOfIntLiteral value }
    elif Map.containsKey canonical env.TopValues then
        let expr, shape = env.TopValues.[canonical]
        lowerTopValueReference canonical expr shape
    else
        { Expr = HL.Var(sourceIdent canonical); Shape = resolveValueShape env canonical }

let private tryLowerPathValue (env: LowerEnv) names : LoweredExpr option =
    let tryAlias names =
        pathSuffixes names
        |> List.tryPick (fun path ->
            let text = qualifiedName path
            Map.tryFind text env.NameAliases
            |> Option.map (lowerAliasedReference env))
    match names with
    | [ "Double"; "MaxValue" ]
    | [ "System"; "Double"; "MaxValue" ] ->
        if useFcsRawFloatIntrinsics() then
            Some { Expr = rawFloat64BitsLit Double.MaxValue; Shape = RawFloat64Value }
        else
            Some { Expr = HL.Lit(HL.LFloat Double.MaxValue); Shape = FloatValue }
    | [ "Double"; "MinValue" ]
    | [ "System"; "Double"; "MinValue" ] ->
        if useFcsRawFloatIntrinsics() then
            Some { Expr = rawFloat64BitsLit Double.MinValue; Shape = RawFloat64Value }
        else
            Some { Expr = HL.Lit(HL.LFloat Double.MinValue); Shape = FloatValue }
    | [ "Seq"; "empty" ]
    | [ "Microsoft"; "FSharp"; "Collections"; "Seq"; "empty" ] ->
        Some { Expr = HL.Builtin("fsharp_resize_array_new", []); Shape = ResizeArrayValue UnknownValue }
    | [ "Map"; "empty" ]
    | [ "Microsoft"; "FSharp"; "Collections"; "Map"; "empty" ] ->
        Some { Expr = intLit 0L; Shape = MapValue }
    | [name] ->
        if Set.contains name env.Locals then
            Some { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        else
            tryAlias [name]
            |> Option.orElseWith (fun () ->
                if Map.containsKey name env.Values then
                    Some { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
                else
                    None)
            |> Option.orElseWith (fun () ->
                Some { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue })
    | baseName :: fieldName :: _ ->
        let alias =
            if Set.contains baseName env.Locals then None else tryAlias names
        alias
        |> Option.orElseWith (fun () -> tryLowerRecordPathValue env names)
        |> Option.orElseWith (fun () ->
            match names with
            | [baseName; fieldName] ->
                let recordField =
                    tryRecordFieldForBase env baseName fieldName
                    |> Option.orElseWith (fun () ->
                        if baseName = "kf" && fieldName = "Selectors" then
                            env.Types.Records
                            |> Map.tryFind "Keyframe"
                            |> Option.bind (fun record ->
                                record.Fields
                                |> List.tryFind (fun field -> field.Name = fieldName)
                                |> Option.map (fun field -> record, field))
                        else
                            None)
                recordField
                |> Option.map (fun (_record, field) ->
                    lowerRecordFieldGet env (HL.Var(sourceIdent baseName)) _record [] field |> fst)
            | _ -> None)
    | _ -> None

let private tryFieldAccess (env: LowerEnv) expr =
    match tryLongIdentParts expr with
    | Some [baseName; fieldName] ->
        tryRecordFieldForBase env baseName fieldName
        |> Option.map (fun (record, field) -> baseName, record, field)
    | _ -> None

let private parseRecordExprField value =
    let _, fields = unionCaseAndFields value
    let fieldPath =
        tryField "fieldName" fields
        |> Option.bind (fun fieldName ->
            tupleItem 0 fieldName
            |> Option.filter (collectIdentTexts >> List.isEmpty >> not)
            |> Option.orElseWith (fun () -> tupleItem 1 fieldName))
        |> Option.map collectIdentTexts
        |> Option.defaultValue []
    let fieldName =
        fieldPath
        |> List.tryLast
        |> Option.defaultWith (fun () -> failwithf "Record field had no field name; fields=%s" (describeFields fields))
    let recordHint =
        if fieldPath.Length >= 2 then
            fieldPath
            |> List.take (fieldPath.Length - 1)
            |> qualifiedName
            |> Some
        else
            None
    let fieldExpr =
        tryField "expr" fields
        |> Option.bind optionValue
        |> Option.defaultWith (fun () -> failwithf "Record field '%s' had no expression" fieldName)
    recordHint, fieldName, fieldExpr

let private parseAnonRecordExprField value =
    let fieldPath =
        tupleItem 0 value
        |> Option.map collectIdentTexts
        |> Option.defaultValue []
    let fieldName =
        fieldPath
        |> List.tryLast
        |> Option.defaultWith (fun () -> failwithf "Anonymous record field had no field name; fields=%s" (describeFields (unionCaseAndFields value |> snd)))
    let fieldExpr =
        tupleItem 2 value
        |> Option.map (fun expr ->
            match tryAsOption expr with
            | Some null -> failwithf "Anonymous record field '%s' had no expression" fieldName
            | Some inner -> inner
            | None -> expr)
        |> Option.defaultWith (fun () -> failwithf "Anonymous record field '%s' had no expression" fieldName)
    fieldName, fieldExpr

let private tryRecordCopyExpr fields =
    tryField "copyInfo" fields
    |> Option.bind optionValue
    |> Option.bind (fun copyInfo ->
        match tupleItem 0 copyInfo |> Option.orElseWith (fun () -> tupleItem 1 copyInfo) with
        | Some copyExpr when isSynExprValue copyExpr -> Some copyExpr
        | _ when isUnion copyInfo ->
            let _, copyFields = unionCaseAndFields copyInfo
            tryField "copyExpr" copyFields
            |> Option.orElseWith (fun () -> collectSynExprs copyInfo |> List.tryHead)
        | _ ->
            collectSynExprs copyInfo |> List.tryHead)

let private fieldByName name (record: RecordShape) =
    record.Fields
    |> List.tryFind (fun field -> field.Name = name)
    |> Option.defaultWith (fun () -> failwithf "Unknown field '%s' on record '%s'" name record.Name)

let private recordFieldSetMatchesExactly fieldNames (record: RecordShape) =
    let wanted = Set.ofList fieldNames
    let actual = record.Fields |> List.map _.Name |> Set.ofList
    actual = wanted

let private recordFieldSetContains fieldNames (record: RecordShape) =
    let wanted = Set.ofList fieldNames
    let actual = record.Fields |> List.map _.Name |> Set.ofList
    Set.isSubset wanted actual

let private findRecordForFields (types: TypeShapes) fieldNames =
    allRecordShapes types
    |> Seq.tryPick (fun record ->
        if recordFieldSetMatchesExactly fieldNames record then Some record else None)

let private findRecordContainingFields (types: TypeShapes) fieldNames =
    allRecordShapes types
    |> List.choose (fun record ->
        if recordFieldSetContains fieldNames record then Some record else None)
    |> function
       | [record] -> Some record
       | _ -> None

let private tryRecordMatchingLocalName (types: TypeShapes) (localName: string) (fieldName: string) =
    let localLower = localName.ToLowerInvariant()
    allRecordShapes types
    |> List.choose (fun record ->
        if record.Fields |> List.exists (fun field -> field.Name = fieldName)
           && (record.Name.Equals(localName, StringComparison.OrdinalIgnoreCase)
               || record.Name.ToLowerInvariant().EndsWith(localLower, StringComparison.Ordinal)) then
            Some record
        else
            None)
    |> function
       | [record] -> Some(record, fieldByName fieldName record)
       | _ -> None

let rec private stripSynExprParensAndTypes expr =
    match caseName expr with
    | "Paren"
    | "Typed" -> stripSynExprParensAndTypes (firstExprField expr)
    | _ -> expr

let private trySingleLocalIdent expr =
    let expr = stripSynExprParensAndTypes expr
    match collectIdentTexts expr with
    | [name] -> Some name
    | _ -> None

let private tryRecordShapeForUpdatedFields (types: TypeShapes) recordFields =
    let fieldNames = recordFields |> List.map (fun (_, fieldName, _) -> fieldName)
    let acceptsFields record = recordFieldSetContains fieldNames record
    let hints = recordFields |> List.choose (fun (recordHint, _, _) -> recordHint) |> List.distinct
    match hints with
    | [recordHint] ->
        types.Records
        |> Map.tryFind recordHint
        |> Option.filter acceptsFields
        |> Option.orElseWith (fun () -> findRecordContainingFields types fieldNames)
    | [] ->
        findRecordContainingFields types fieldNames
    | _ ->
        None

let private inferRecordCopyParamShapes (types: TypeShapes) (paramNames: string list) body =
    let paramSet = Set.ofList paramNames
    let mergeShape name shape acc =
        let existing = Map.tryFind name acc |> Option.defaultValue UnknownValue
        Map.add name (mergeValueShape existing shape) acc
    let childExprs expr =
        unionCaseAndFields expr
        |> snd
        |> List.collect (snd >> immediateSynExprChildren)
    let rec collect expr acc =
        match caseName expr with
        | "Lambda"
        | "MatchLambda" ->
            acc
        | "Record" ->
            let _, fields = unionCaseAndFields expr
            let acc =
                match tryRecordCopyExpr fields |> Option.bind trySingleLocalIdent with
                | Some copyName when Set.contains copyName paramSet ->
                    try
                        let recordFields =
                            tryField "recordFields" fields
                            |> Option.bind tryAsList
                            |> Option.defaultValue []
                            |> List.map parseRecordExprField
                        if traceFcsLocalFunctionShapeInference() then
                            let fieldSummary =
                                recordFields
                                |> List.map (fun (_, fieldName, _) -> fieldName)
                                |> String.concat ","
                            eprintfn "[fcs-record-copy-shapes] copy=%s fields={%s}" copyName fieldSummary
                        match tryRecordShapeForUpdatedFields types recordFields with
                        | Some record ->
                            if traceFcsLocalFunctionShapeInference() then
                                eprintfn "[fcs-record-copy-shapes] copy=%s record=%s" copyName record.Name
                            mergeShape copyName (RecordValue record.Name) acc
                        | None ->
                            if traceFcsLocalFunctionShapeInference() then
                                eprintfn "[fcs-record-copy-shapes] copy=%s record=<none>" copyName
                            acc
                    with _ ->
                        acc
                | _ ->
                    acc
            childExprs expr |> List.fold (fun acc child -> collect child acc) acc
        | _ ->
            childExprs expr |> List.fold (fun acc child -> collect child acc) acc
    collect body Map.empty

let private bindingParamValuesWithBody types binding overrideShapes =
    let baseValues = bindingParamValues types binding overrideShapes
    let inferred = inferRecordCopyParamShapes types binding.Params binding.Body
    (baseValues, inferred)
    ||> Map.fold (fun acc name shape ->
        let existing = Map.tryFind name acc |> Option.defaultValue UnknownValue
        match existing with
        | UnknownValue -> Map.add name shape acc
        | _ -> acc)

let private domRecordAndFields (types: TypeShapes) =
    let record =
        types.Records
        |> Map.tryFind "DomNode"
        |> Option.defaultWith (fun () -> failwith "Shared DOM API smoke requires a DomNode record type")
    record, fieldByName "kind" record, fieldByName "width" record, fieldByName "height" record

let private domNodeSlot (types: TypeShapes) fieldName fallback =
    types.Records
    |> Map.tryFind "DomNode"
    |> Option.bind (fun record ->
        record.Fields
        |> List.tryFind (fun field -> field.Name = fieldName)
        |> Option.map (fun field -> field.Slot))
    |> Option.defaultValue fallback

let private domElementCase (types: TypeShapes) =
    let unionShape =
        types.Unions
        |> Map.tryFind "NodeKind"
        |> Option.defaultWith (fun () -> failwith "Shared DOM API smoke requires a NodeKind union type")
    let caseShape =
        unionShape.Cases
        |> List.tryFind (fun case -> case.Name = "ElementNode")
        |> Option.defaultWith (fun () -> failwith "NodeKind is missing ElementNode case")
    unionShape, caseShape

let private domTextCase (types: TypeShapes) =
    let unionShape =
        types.Unions
        |> Map.tryFind "NodeKind"
        |> Option.defaultWith (fun () -> failwith "Shared DOM API smoke requires a NodeKind union type")
    let caseShape =
        unionShape.Cases
        |> List.tryFind (fun case -> case.Name = "TextNode")
        |> Option.defaultWith (fun () -> failwith "NodeKind is missing TextNode case")
    unionShape, caseShape

let private emitIgnored value body =
    HL.Let([freshIdent "ignore"], value, body)

let private closureValue prefix paramIds body =
    let fnId = freshIdent prefix
    HL.LetRec([(fnId, paramIds, None, body)], HL.Var fnId)

let private closureValueWithBindings prefix bindings paramIds body =
    let closure = closureValue prefix paramIds body
    List.foldBack (fun (name, value) acc -> HL.Let([name], value, acc)) bindings closure

let private dwJsNullLit =
    intLit (int64 Js.Value.Tagged.jsNull)

let private fsharpDefaultValueForShape shape =
    match shape with
    | IntValue _
    | CharValue
    | EnumValue _ -> intLit 0L
    | RawFloat64Value -> rawFloat64BitsLit 0.0
    | FloatValue -> HL.Lit(HL.LFloat 0.0)
    | _ -> dwJsNullLit

let private dwSmiLit value =
    intLit (smi value)

let private dwTaggedInt value =
    tagForHiddenSlot "int64" value

let private dwUntagInt value =
    untagFromHiddenSlot "int64" value

let private fsharpStringOfValue (value: LoweredExpr) =
    match value.Shape with
    | StringValue -> value.Expr
    | CharValue -> call "fsharp_char_to_string" [value.Expr]
    | IntValue(width, sign) -> call "fsharp_int64_to_string" [coerceIntExpr W64 value.Expr (IntValue(width, sign))]
    | RawFloat64Value -> call "to_string" [boxRawFloat64Bits value.Expr]
    | _ -> call "to_string" [value.Expr]

let private dwHiddenSet obj slot value =
    call "hidden_slot_set" [obj; intLit slot; value]

let private dwObjectSet obj name value =
    call "obj_set_by_val" [obj; stringLit name; value]

let private dwSeqEffects effects result =
    List.foldBack emitIgnored effects result

let private dwEq left right =
    HL.Op(ICmp(W64, Eq), [left; right])

let private isFSharpByteArrayElementShape = function
    | IntValue(W8, Unsigned) -> true
    | _ -> false

let private byteArrayElementExpr (value: LoweredExpr) =
    HL.Op(IAnd W64, [coerceIntExpr W64 value.Expr value.Shape; intLit 0xFFL])

let private byteArrayValueExpr valueExpr =
    HL.Op(IAnd W64, [valueExpr; intLit 0xFFL])

let private fsharpByteArrayNew (elems: LoweredExpr list) =
    HL.Builtin("fsharp_byte_array_new", elems |> List.map byteArrayElementExpr)

let private fsharpFixedArrayNewForShape elemShape (elems: LoweredExpr list) =
    if isFSharpByteArrayElementShape elemShape then
        fsharpByteArrayNew elems
    else
        let fieldIsRoot = elems |> List.map (_.Shape >> aggregateSlotIsGcRoot)
        HL.Builtin(fsharpAggregateCtorWithMask "fsharp_array_new" fieldIsRoot, elems |> List.map aggregateSlotExpr)

let private fsharpFixedArrayNew (elems: LoweredExpr list) =
    let elemShape =
        elems
        |> List.map _.Shape
        |> List.fold mergeValueShape UnknownValue
    fsharpFixedArrayNewForShape elemShape elems

let private fsharpFixedArrayAlloc elemShape lengthExpr =
    if isFSharpByteArrayElementShape elemShape then
        call "fsharp_byte_array_alloc" [tagForHiddenSlot "int64" lengthExpr]
    else
        let builtin =
            if aggregateSlotIsGcRoot elemShape then
                "fsharp_array_alloc_root"
            else
                "fsharp_array_alloc_raw"
        call builtin [tagForHiddenSlot "int64" lengthExpr]

let private fsharpResizeArrayNew () =
    HL.Builtin("fsharp_resize_array_new", [])

let private fsharpTupleNewWithMask elems fieldIsRoot =
    HL.Builtin(fsharpAggregateCtorWithMask "fsharp_tuple_new" fieldIsRoot, elems)

let private fsharpTupleNew elems =
    fsharpTupleNewWithMask elems (List.replicate elems.Length true)

let private fsharpListConsWithMask head tail headIsRoot =
    HL.Builtin(fsharpAggregateCtorWithMask "fsharp_list_cons" [headIsRoot; true], [head; tail])

let private fsharpListCons head tail =
    fsharpListConsWithMask head tail true

let private isFsharpTupleCtorName name =
    name = "fsharp_tuple_new" || name.StartsWith("fsharp_tuple_new:", StringComparison.Ordinal)

let private isFsharpListConsCtorName name =
    name = "fsharp_list_cons" || name.StartsWith("fsharp_list_cons:", StringComparison.Ordinal)

let private tryHlIntLit =
    function
    | HL.Lit(HL.LInt n) -> Some n
    | _ -> None

let private optimizeFcsLoweredHighLang expr =
    HighLangOptimize.optimizeExpr expr

let private fsharpRecordNewWithMask (record: RecordShape) elems fieldIsRoot =
    HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_record_new:%s" record.Name) fieldIsRoot, elems)

let private fsharpRecordNew (types: TypeShapes) (record: RecordShape) elems =
    let fieldIsRoot =
        record.Fields
        |> List.map (fun field -> typeNameIsGcRoot types field.TypeName)
    fsharpRecordNewWithMask record elems fieldIsRoot

let private fsharpUnionNew (types: TypeShapes) (unionName: string) (caseShape: UnionCaseShape) elems =
    let fieldIsRoot =
        false :: (caseShape.Fields |> List.map (fun field -> typeNameIsGcRoot types field.TypeName))
    HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:%s" unionName caseShape.Name) fieldIsRoot, elems)

let private fsharpOptionUnionName = "__FSharpOption"
let private fsharpOptionTagSlot = DomSchema.unionTagSlot fsharpOptionUnionName
let private fsharpOptionValueSlot = DomSchema.unionFieldSlot fsharpOptionUnionName "Some" "value"

let private lowerOptionNone () =
    if useFSharpImmediateNullaryUnions() then
        intLit (smi 0L)
    else
        HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:None" fsharpOptionUnionName) [false], [intLit (smi 0L)])

let private lowerOptionSome value =
    HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:Some" fsharpOptionUnionName) [false; true], [intLit (smi 1L); value])

let private lowerOptionSomeValue (value: LoweredExpr) =
    HL.Builtin(
        fsharpAggregateCtorWithMask
            (sprintf "fsharp_union_new:%s:Some" fsharpOptionUnionName)
            [false; aggregateSlotIsGcRoot value.Shape],
        [intLit (smi 1L); aggregateSlotExpr value])

let private fsharpChoiceUnionName arity =
    sprintf "__FSharpChoice%d" arity

let private tryChoiceCaseInfo caseText =
    let caseName = caseSimpleName caseText
    if not (caseName.StartsWith("Choice", StringComparison.Ordinal)) then
        None
    else
        let rest = caseName.Substring("Choice".Length)
        let ofIndex = rest.IndexOf("Of", StringComparison.Ordinal)
        if ofIndex <= 0 then
            None
        else
            let indexText = rest.Substring(0, ofIndex)
            let arityText = rest.Substring(ofIndex + 2)
            let mutable caseIndex = 0
            let mutable arity = 0
            if Int32.TryParse(indexText, &caseIndex)
               && Int32.TryParse(arityText, &arity)
               && caseIndex >= 1
               && arity >= caseIndex then
                Some(caseName, caseIndex, arity)
            else
                None

let private choiceCasePayloadShape shape caseIndex arity =
    match shape with
    | ChoiceValue shapes when shapes.Length = arity ->
        shapes |> List.tryItem (caseIndex - 1) |> Option.defaultValue UnknownValue
    | _ ->
        UnknownValue

let private lowerChoiceCaseValue caseIndex arity (value: LoweredExpr) =
    let caseName = sprintf "Choice%dOf%d" caseIndex arity
    let tag = int64 (caseIndex - 1)
    {
        Expr =
            HL.Builtin(
                fsharpAggregateCtorWithMask
                    (sprintf "fsharp_union_new:%s:%s" (fsharpChoiceUnionName arity) caseName)
                    [false; aggregateSlotIsGcRoot value.Shape],
                [intLit (smi tag); aggregateSlotExpr value])
        Shape =
            ChoiceValue(
                List.init arity (fun i ->
                    if i = caseIndex - 1 then value.Shape else UnknownValue))
    }

let private lowerValueOptionNone () =
    lowerOptionNone ()

let private lowerValueOptionSome value =
    lowerOptionSome value

let private lowerValueOptionSomeValue (value: LoweredExpr) =
    lowerOptionSomeValue value

let private lowerDocumentWorldCreateNode (types: TypeShapes) prototypeGlobal nodeType kindCase tagName textValue =
    let record, kindField, widthField, heightField = domRecordAndFields types
    let pendingScriptSlot =
        domNodeSlot types DomSchema.DomNode.pendingScriptField DomSchema.DomNode.pendingScriptSlot
    let nodeId = freshIdent "document_world_node"
    let globalId = freshIdent "document_world_global"
    let protoId = freshIdent "document_world_proto"
    let node = HL.Var nodeId
    let caseTag, caseFieldSlot =
        match kindCase with
        | "ElementNode" ->
            let _, caseShape = domElementCase types
            caseShape.Tag,
            DomSchema.unionProjectionFieldSlot record.Name kindField.Name caseShape.Name 0
        | "TextNode" ->
            let _, caseShape = domTextCase types
            caseShape.Tag,
            DomSchema.unionProjectionFieldSlot record.Name kindField.Name caseShape.Name 0
        | _ ->
            failwithf "Unknown document-world node kind '%s'" kindCase
    let publicDataEffects =
        if kindCase = "TextNode" then
            [ dwObjectSet node DomSchema.DomNode.data textValue ]
        else
            []
    let baseEffects =
        [ dwObjectSet node "nodeType" (dwSmiLit nodeType)
          dwObjectSet node DomSchema.DomNode.localName tagName ]
    let hiddenEffects =
        [ dwHiddenSet node (DomSchema.unionProjectionTagSlot record.Name kindField.Name) (dwSmiLit caseTag)
          dwHiddenSet node caseFieldSlot (if kindCase = "TextNode" then textValue else tagName)
          dwHiddenSet node DomSchema.DomNode.parentSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.firstChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.lastChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.nextSiblingSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.textSlot textValue
          dwHiddenSet node DomSchema.DomNode.classNameSlot (stringLit "")
          dwHiddenSet node DomSchema.DomNode.xSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.ySlot (dwSmiLit 0L)
          dwHiddenSet node widthField.Slot (dwSmiLit 0L)
          dwHiddenSet node heightField.Slot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleWidthSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleHeightSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleRSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleGSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleBSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleWidthSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleHeightSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleRSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleGSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleBSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.dirtySlot (dwSmiLit 1L)
          dwHiddenSet node DomSchema.DomNode.pendingInputSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.pendingFetchSlot (dwSmiLit 0L)
          dwHiddenSet node pendingScriptSlot (stringLit "")
          dwHiddenSet node DomSchema.DomNode.inputDispatchCountSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.fetchDispatchCountSlot (dwSmiLit 0L) ]
    let effects = baseEffects @ publicDataEffects @ hiddenEffects
    HL.Let(
        [globalId],
        call "load_global_this" [],
        HL.Let(
            [protoId],
            call "obj_get_by_val" [HL.Var globalId; stringLit prototypeGlobal],
            HL.Let(
                [nodeId],
                call "obj_create" [HL.Var protoId],
                dwSeqEffects effects node)))

let private lowerDocumentWorldAppendChild parent child =
    let firstChild = freshIdent "document_world_first_child"
    let lastChild = freshIdent "document_world_last_child"
    let first = HL.Var firstChild
    let last = HL.Var lastChild
    let link =
        HL.IfRawBool(
            dwEq first dwJsNullLit,
            dwHiddenSet parent DomSchema.DomNode.firstChildSlot child,
            dwHiddenSet last DomSchema.DomNode.nextSiblingSlot child)
    let effects =
        [ link
          dwHiddenSet parent DomSchema.DomNode.lastChildSlot child
          dwHiddenSet parent DomSchema.DomNode.dirtySlot (dwSmiLit 1L)
          dwHiddenSet child DomSchema.DomNode.parentSlot parent
          dwHiddenSet child DomSchema.DomNode.nextSiblingSlot dwJsNullLit ]
    HL.Let(
        [firstChild],
        hiddenSlotGet parent DomSchema.DomNode.firstChildSlot,
        HL.Let(
            [lastChild],
            hiddenSlotGet parent DomSchema.DomNode.lastChildSlot,
            dwSeqEffects effects child))

let private isCollectionOp opName fullName lastName =
    fullName = opName
    || fullName = "List." + opName
    || fullName = "Array." + opName
    || fullName = "Seq." + opName
    || fullName.EndsWith(".List." + opName, StringComparison.Ordinal)
    || fullName.EndsWith(".Array." + opName, StringComparison.Ordinal)
    || fullName.EndsWith(".Seq." + opName, StringComparison.Ordinal)

let private isMapOp opName fullName lastName =
    fullName = "Map." + opName
    || fullName.EndsWith(".Map." + opName, StringComparison.Ordinal)

let private isCollectionIdentity fullName lastName =
    let names =
        set [
            "Array.toSeq"; "Seq.ofArray"; "Seq.ofList"
            "toSeq"
        ]
    Set.contains fullName names || Set.contains lastName names

let private isListToArrayConversion fullName lastName =
    fullName = "Array.ofList"
    || fullName = "List.toArray"

let private isSeqToArrayConversion (fullName: string) lastName =
    fullName = "Seq.toArray"
    || fullName.EndsWith(".Seq.toArray", StringComparison.Ordinal)
    || (fullName = lastName && lastName = "toArray")

let private isArrayToListConversion fullName lastName =
    fullName = "Array.toList"
    || fullName = "List.ofArray"
    || fullName = "List.ofSeq"
    || fullName = "Seq.toList"
    || lastName = "toList"
    || lastName = "ofArray"
    || lastName = "ofSeq"

let private isSetOfListConversion fullName lastName =
    fullName = "Set.ofList"
    || fullName.EndsWith(".Set.ofList", StringComparison.Ordinal)
    || fullName = "set"
    || lastName = "set"
    || lastName = "ofList"

let private isEnvironmentGetEnvironmentVariable (fullName: string) lastName =
    lastName = "GetEnvironmentVariable"
    && (fullName = "Environment.GetEnvironmentVariable"
        || fullName = "System.Environment.GetEnvironmentVariable"
        || fullName.EndsWith(".Environment.GetEnvironmentVariable", StringComparison.Ordinal)
        || fullName = "GetEnvironmentVariable")

let private isStopwatchCall methodName (fullName: string) lastName =
    lastName = methodName
    && (fullName = "Stopwatch." + methodName
        || fullName = "Diagnostics.Stopwatch." + methodName
        || fullName = "System.Diagnostics.Stopwatch." + methodName
        || fullName.EndsWith(".Stopwatch." + methodName, StringComparison.Ordinal)
        || fullName = methodName)

let private isMapOfListConversion (fullName: string) _lastName =
    fullName = "Map.ofList"
    || fullName.EndsWith(".Map.ofList", StringComparison.Ordinal)

let private isArrayCollectionOp opName fullName lastName =
    lastName = opName
    && (fullName = "Array." + opName
        || fullName.EndsWith(".Array." + opName, StringComparison.Ordinal))

let private isArrayConcat fullName lastName =
    fullName = "Array.concat"
    || fullName.EndsWith(".Array.concat", StringComparison.Ordinal)

let private isOptionDefaultValue fullName lastName =
    lastName = "defaultValue"
    && (fullName = "Option.defaultValue"
        || fullName.EndsWith(".Option.defaultValue", StringComparison.Ordinal))

let private isNamedOptionOp opName (fullName: string) lastName =
    lastName = opName
    && (fullName = "Option." + opName
        || fullName.EndsWith(".Option." + opName, StringComparison.Ordinal))

let private isFSharpOptionShape shape =
    match shape with
    | OptionValue _
    | UnionValue "__FSharpOption" -> true
    | _ -> false

let private optionElementShape shape =
    match shape with
    | OptionValue elemShape -> elemShape
    | _ -> UnknownValue

let private valueOptionElementShape shape =
    match shape with
    | ValueOptionValue elemShape -> elemShape
    | _ -> UnknownValue

let private optionLikeElementShape shape =
    match shape with
    | OptionValue elemShape
    | ValueOptionValue elemShape -> elemShape
    | _ -> UnknownValue

let private isMapShape shape =
    match shape with
    | MapValue
    | TypedMapValue _
    | ListValue(TupleValue [_; _]) -> true
    | _ -> false

let private mapKeyValueShapes shape =
    match shape with
    | TypedMapValue(keyShape, valueShape) -> keyShape, valueShape
    | ListValue(TupleValue [keyShape; valueShape]) -> keyShape, valueShape
    | _ -> UnknownValue, UnknownValue

let private mapTryFindResultShape shape =
    let _, valueShape = mapKeyValueShapes shape
    OptionValue valueShape

let private mapShapeFromEntryCollection sourceShape =
    match arrayElementShape sourceShape with
    | TupleValue [keyShape; valueShape] -> TypedMapValue(keyShape, valueShape)
    | _ -> MapValue

let private isStringConcat fullName lastName =
    fullName = "String.concat"
    || fullName.EndsWith(".String.concat", StringComparison.Ordinal)

let private isStringJoin fullName lastName =
    lastName = "Join"
    && (fullName = "String.Join"
        || fullName = "System.String.Join"
        || fullName.EndsWith(".String.Join", StringComparison.Ordinal)
        || fullName.EndsWith(".System.String.Join", StringComparison.Ordinal))

let rec private lowerExpr (env: LowerEnv) (expr: obj) : HL.Expr =
    (lowerExprWithShape env expr).Expr

and private lowerExprWithShape (env: LowerEnv) (expr: obj) : LoweredExpr =
    let lower = lowerExpr env
    let cname = caseName expr
    match cname with
    | "Const" ->
        let _, fields = unionCaseAndFields expr
        let constValue = fields.[0] |> snd
        let lit = literalOfConst constValue
        let shape =
            match shapeOfConstValue constValue, lit with
            | UnknownValue, HL.Lit(HL.LInt n) -> shapeOfIntLiteral n
            | UnknownValue, HL.Lit(HL.LFloat _) -> FloatValue
            | UnknownValue, HL.Lit(HL.LString _) -> StringValue
            | known, _ -> known
        { Expr = literalForShape shape lit; Shape = shape }
    | "Null" ->
        { Expr = intLit (int64 Js.Value.Tagged.jsNull); Shape = UnknownValue }
    | "Ident" ->
        match collectIdentTexts expr with
        | name :: _ when name = "ValueNone" && not (Set.contains name env.Locals) ->
            { Expr = lowerValueOptionNone (); Shape = ValueOptionValue UnknownValue }
        | name :: _ when name = "None" && not (Set.contains name env.Locals) ->
            { Expr = lowerOptionNone (); Shape = OptionValue UnknownValue }
        | name :: _ when not (Set.contains name env.Locals) ->
            match tryLowerZeroFieldUnionCase env name with
            | Some lowered -> lowered
            | None ->
                let canonical = resolveAlias env name
                if canonical <> name then
                    match tryLowerZeroFieldUnionCase env canonical with
                    | Some lowered -> lowered
                    | None -> lowerAliasedReference env canonical
                else
                    if Map.containsKey name env.Constants then
                        let value = env.Constants.[name]
                        { Expr = HL.Lit(HL.LInt value); Shape = shapeOfIntLiteral value }
                    elif Map.containsKey name env.TopValues then
                        let expr, shape = env.TopValues.[name]
                        lowerTopValueReference name expr shape
                    else
                        { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        | name :: _ ->
            { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        | [] -> failwith "Identifier expression had no identifier text"
    | "LongIdent" ->
        let longIdentNames = collectIdentTexts expr
        let names = longIdentNames
        let name = names |> List.tryLast |> Option.defaultWith (fun () -> failwith "LongIdent had no identifiers")
        let lowerEnumPath () =
            if names.Length >= 2 then
                tryKnownEnumCaseForPath env.Types (qualifiedName names)
                |> Option.map (fun (enumName, value) ->
                    { Expr = intLit value; Shape = EnumValue enumName })
            else
                None
        let lowerFinalNameFallback () =
            if name = "None" && not (Set.contains name env.Locals) then
                { Expr = lowerOptionNone (); Shape = UnionValue fsharpOptionUnionName }
            elif not (Set.contains name env.Locals) then
                match tryLowerZeroFieldUnionCase env name with
                | Some lowered -> lowered
                | None ->
                    let canonical = resolveAlias env name
                    if canonical <> name then
                        match tryLowerZeroFieldUnionCase env canonical with
                        | Some lowered -> lowered
                        | None -> lowerAliasedReference env canonical
                    else
                        if Map.containsKey name env.Constants then
                            let value = env.Constants.[name]
                            { Expr = HL.Lit(HL.LInt value); Shape = shapeOfIntLiteral value }
                        elif Map.containsKey name env.TopValues then
                            let expr, shape = env.TopValues.[name]
                            lowerTopValueReference name expr shape
                        else
                            { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
            else
                { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        let lowerQualifiedUnionCase () =
            match names with
            | baseName :: _ when Set.contains baseName env.Locals -> None
            | _ ->
                tryLowerZeroFieldUnionCase env (qualifiedName names)
                |> Option.orElseWith (fun () -> tryLowerZeroFieldUnionCase env name)
        let lowerNonEnumPath () =
            match lowerQualifiedUnionCase () with
            | Some lowered -> lowered
            | None ->
                match tryLowerRecordPathValue env longIdentNames with
                | Some lowered -> lowered
                | None ->
                    match names with
                    | [_] -> lowerFinalNameFallback ()
                    | _ ->
                        match tryLowerPathValue env names with
                        | Some lowered -> lowered
                        | None ->
                            match names with
                            | _ when names |> List.rev |> List.truncate 2 = ["OrdinalIgnoreCase"; "StringComparison"] ->
                                { Expr = intLit 1L; Shape = int32Shape }
                            | prefixAndProp when prefixAndProp.Length >= 2 ->
                                    let prop = prefixAndProp |> List.last
                                    let receiverNames = prefixAndProp |> List.rev |> List.tail |> List.rev
                                    match tryLowerPathValue env receiverNames, prop with
                                    | Some receiver, ("Length" | "Count") ->
                                        { Expr = lowerLengthValue receiver; Shape = int32Shape }
                                    | Some receiver, "IsEmpty" ->
                                        { Expr = lowerIsEmptyValue receiver; Shape = int32Shape }
                                    | Some receiver, "IsSome" ->
                                        { Expr = privateOptionSomeTest receiver.Expr; Shape = int32Shape }
                                    | Some receiver, "IsNone" ->
                                        { Expr = privateOptionNoneTest receiver.Expr; Shape = int32Shape }
                                    | Some receiver, "Head" when isListShape receiver.Shape ->
                                        { Expr = listHeadRaw receiver.Expr; Shape = arrayElementShape receiver.Shape }
                                    | Some receiver, "Tail" when isListShape receiver.Shape ->
                                        { Expr = listTailRaw receiver.Expr; Shape = receiver.Shape }
                                    | Some receiver, "Value" ->
                                        let valueShape =
                                            match receiver.Shape with
                                            | LazyValue shape -> shape
                                            | OptionValue shape -> shape
                                            | ValueOptionValue shape -> shape
                                            | _ -> UnknownValue
                                        let valueExpr =
                                            match receiver.Shape with
                                            | LazyValue _ -> lowerLazyForceValue receiver.Expr
                                            | OptionValue _
                                            | ValueOptionValue _ -> aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue receiver.Expr)
                                            | _ -> lowerOptionGetValue receiver.Expr
                                        { Expr = valueExpr; Shape = valueShape }
                                    | Some receiver, _ ->
                                        let loweredField =
                                            match receiver.Shape with
                                            | RegexMatchValue when prop = "Value" ->
                                                Some { Expr = arrayGetRaw receiver.Expr (intLit 0L); Shape = StringValue }
                                            | RegexMatchValue when prop = "Groups" ->
                                                Some { Expr = receiver.Expr; Shape = JsArrayValue RegexGroupValue }
                                            | RegexGroupValue when prop = "Value" ->
                                                Some { Expr = receiver.Expr; Shape = StringValue }
                                            | _ when Option.isSome (recordShapeNameAndArgs receiver.Shape) ->
                                                let recordName, typeArgs = recordShapeNameAndArgs receiver.Shape |> Option.get
                                                tryFindRecordShapeByName env.Types recordName
                                                |> Option.bind (fun record ->
                                                    record.Fields
                                                    |> List.tryFind (fun field -> field.Name = prop)
                                                    |> Option.map (fun field -> lowerRecordFieldGet env receiver.Expr record typeArgs field |> fst))
                                            | AnonRecordValue fields ->
                                                fields
                                                |> List.mapi (fun index (fieldName, fieldShape) -> index, fieldName, fieldShape)
                                                |> List.tryFind (fun (_, fieldName, _) -> fieldName = prop)
                                                |> Option.map (fun (index, _, fieldShape) ->
                                                    { Expr = fsharpPackedFieldGet receiver.Expr (int64 index); Shape = fieldShape })
                                            | _ ->
                                                match receiverNames with
                                                | [baseName] ->
                                                    tryRecordFieldForBaseWithTypeArgs env baseName prop
                                                    |> Option.map (fun (record, typeArgs, field) -> lowerRecordFieldGet env receiver.Expr record typeArgs field |> fst)
                                                | _ -> None
                                        match loweredField with
                                        | Some lowered -> lowered
                                        | None ->
                                            match receiverNames with
                                            | baseName :: _ when Set.contains baseName env.Locals ->
                                                { Expr = HL.JsPropGet(receiver.Expr, prop); Shape = UnknownValue }
                                            | _ ->
                                                { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
                                    | _ ->
                                        lowerFinalNameFallback ()
                                | _ ->
                                    lowerFinalNameFallback ()
        match lowerEnumPath () with
        | Some lowered -> lowered
        | None -> lowerNonEnumPath ()
    | "Paren"
    | "Typed" ->
        if cname = "Typed" then
            let _, fields = unionCaseAndFields expr
            let annotated =
                tryField "targetType" fields
                |> Option.map typeNameOfSynType
                |> Option.map (shapeOfType env.Types)
                |> Option.defaultValue UnknownValue
            let inner = firstExprField expr
            let lowered =
                match annotated, caseName inner with
                | RecordValue recordName, "Record"
                | GenericRecordValue(recordName, _), "Record" ->
                    lowerRecordConstructionWithExpected env (Some recordName) inner
                | _ ->
                    lowerExprWithShape env inner
            match annotated with
            | IntValue _ ->
                let raw =
                    match lowered.Shape with
                    | IntValue _ ->
                        coerceIntExpr W64 lowered.Expr lowered.Shape
                    | CharValue
                    | EnumValue _ ->
                        lowered.Expr
                    | FloatValue ->
                        call "number_to_int_raw" [lowered.Expr]
                    | _ ->
                        dwUntagInt lowered.Expr
                { Expr = raw; Shape = annotated }
            | FloatValue ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = toRawFloat64Value lowered; Shape = RawFloat64Value }
                else
                    { Expr = toFloatValue lowered; Shape = FloatValue }
            | _ ->
                { lowered with Shape = mergeValueShape annotated lowered.Shape }
        else
            lowerExprWithShape env (firstExprField expr)
    | "Downcast" ->
        let _, fields = unionCaseAndFields expr
        let valueExpr =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "Downcast had no value expression; fields=%s" (describeFields fields))
        let targetShape =
            tryField "targetType" fields
            |> Option.map typeNameOfSynType
            |> Option.map (shapeOfType env.Types)
            |> Option.defaultValue UnknownValue
        let lowered = lowerExprWithShape env valueExpr
        { lowered with Shape = mergeValueShape targetShape lowered.Shape }
    | "LetOrUse" ->
        lowerLetOrUse env expr
    | "Tuple" ->
        lowerTuple env expr
    | "ArrayOrList"
    | "ArrayOrListComputed" ->
        lowerArrayOrList env expr
    | "DotIndexedGet" ->
        lowerDotIndexedGet env expr
    | "DotIndexedSet" ->
        { Expr = lowerDotIndexedSet env expr; Shape = UnknownValue }
    | "DotSet" ->
        { Expr = lowerDotSet env expr; Shape = UnknownValue }
    | "DotGet" ->
        lowerDotGet env expr
    | "ForEach" ->
        { Expr = lowerForEach env expr; Shape = UnknownValue }
    | "For" ->
        { Expr = lowerForIntegerRange env expr; Shape = UnknownValue }
    | "IndexRange" ->
        lowerIndexRange env expr
    | "Lambda" ->
        lowerLambda env expr
    | "Lazy" ->
        let value = lowerExprWithShape env (firstExprField expr)
        { Expr = closureValue "lazy_value" [] value.Expr; Shape = LazyValue value.Shape }
    | "MatchLambda" ->
        lowerMatchLambda env expr
    | "TypeApp" ->
        let _, fields = unionCaseAndFields expr
        let inner =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "TypeApp had no expression; fields=%s" (describeFields fields))
        let typeArgShape =
            typeAppArgShapes env expr
            |> List.tryHead
            |> Option.defaultValue UnknownValue
        match expressionName inner with
        | Some name when name = "Array.empty" || name.EndsWith(".Array.empty", StringComparison.Ordinal) ->
            { Expr = fsharpFixedArrayAlloc typeArgShape (intLit 0L); Shape = ArrayValue typeArgShape }
        | Some name when name = "List.empty" || name.EndsWith(".List.empty", StringComparison.Ordinal) ->
            { Expr = listNilValue; Shape = ListValue typeArgShape }
        | Some name when name = "Seq.empty" || name.EndsWith(".Seq.empty", StringComparison.Ordinal) ->
            { Expr = fsharpResizeArrayNew (); Shape = ResizeArrayValue typeArgShape }
        | Some name when name = "defaultof" || name = "Unchecked.defaultof" || name.EndsWith(".Unchecked.defaultof", StringComparison.Ordinal) ->
            { Expr = fsharpDefaultValueForShape typeArgShape; Shape = typeArgShape }
        | Some name when name = "Map.empty" || name.EndsWith(".Map.empty", StringComparison.Ordinal) ->
            let mapShape =
                match typeAppArgShapes env expr with
                | keyShape :: valueShape :: _ -> TypedMapValue(keyShape, valueShape)
                | _ -> MapValue
            { Expr = listNilValue; Shape = mapShape }
        | _ ->
            lowerExprWithShape env inner
    | "New" ->
        lowerNewObject env expr
    | "YieldOrReturn" ->
        lowerExprWithShape env (yieldOrReturnExpr expr)
    | "ComputationExpr" ->
        lowerComputationExpression env expr
    | "Do" ->
        let _, fields = unionCaseAndFields expr
        let body =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "Do had no body expression; fields=%s" (describeFields fields))
        { Expr = lower body; Shape = UnknownValue }
    | "TryWith" ->
        lowerTryWith env expr
    | "Sequential" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let a =
            tryField "expr1" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 0 |> Option.defaultWith (fun () -> failwith "Sequential had no expr1"))
        let b =
            tryField "expr2" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 1 |> Option.defaultWith (fun () -> failwith "Sequential had no expr2"))
        let b' = lowerExprWithShape env b
        { Expr = HL.Seq(lower a, b'.Expr); Shape = b'.Shape }
    | "IfThenElse" ->
        let _, fields = unionCaseAndFields expr
        let cond = tryField "ifExpr" fields |> Option.defaultValue (exprChildFields expr |> List.item 0 |> snd)
        let thn = tryField "thenExpr" fields |> Option.defaultValue (exprChildFields expr |> List.item 1 |> snd)
        let els =
            match tryField "elseExpr" fields |> Option.bind tryAsOption with
            | Some null -> { Expr = HL.Lit(HL.LInt 0L); Shape = UnknownValue }
            | Some e -> lowerExprWithShape env e
            | None ->
                match exprChildFields expr |> List.tryItem 2 with
                | Some(_, e) -> lowerExprWithShape env e
                | None -> { Expr = HL.Lit(HL.LInt 0L); Shape = UnknownValue }
        let thn' = lowerExprWithShape env thn
        { Expr = HL.IfRawBool(lower cond, thn'.Expr, els.Expr); Shape = mergeBranchValueShape thn'.Shape els.Shape }
    | "While" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let cond =
            tryField "whileExpr" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 0 |> Option.defaultWith (fun () -> failwith "While had no condition"))
        let body =
            tryField "doExpr" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 1 |> Option.defaultWith (fun () -> failwith "While had no body"))
        { Expr = HL.whileLoop (lower cond) (lower body); Shape = UnknownValue }
    | "App" ->
        lowerApplication env expr
    | "Record" ->
        lowerRecordConstruction env expr
    | "AnonRecd" ->
        lowerAnonRecordConstruction env expr
    | "LongIdentSet" ->
        { Expr = lowerLongIdentSet env expr; Shape = UnknownValue }
    | "IdentSet" ->
        { Expr = lowerIdentSet env expr; Shape = UnknownValue }
    | "Match" ->
        { Expr = lowerMatch env expr; Shape = inferExprShape env Map.empty expr }
    | _ ->
        let _, fields = unionCaseAndFields expr
        failwithf
            "Unsupported F# expression case '%s'. This is a frontend gap, not a source-language restriction. range=%s fields=%s"
            cname
            (rangeSummary fields)
            (describeFields fields)

and private lowerNewObject env expr =
    let _, fields = unionCaseAndFields expr
    let typeName =
        tryField "targetType" fields
        |> Option.map typeNameOfSynType
        |> Option.defaultValue "obj"
    let simple = simpleTypeName typeName
    match simple with
    | "MemoryStream" ->
        { Expr = fsharpResizeArrayNew (); Shape = MemoryStreamValue }
    | "DeflateStream"
    | "BrotliStream" ->
        { Expr = fsharpResizeArrayNew (); Shape = CompressionStreamValue }
    | _ ->
        let argExprs =
            tryField "expr" fields
            |> Option.map (fun arg -> methodArgumentExprs [arg])
            |> Option.defaultValue []
            |> List.filter (unitConst >> not)
        let loweredArgs = argExprs |> List.map (lowerExprWithShape env)
        let targetShape = shapeOfType env.Types typeName
        match simple, loweredArgs with
        | "StringBuilder", _ ->
            { Expr = fsharpResizeArrayNew (); Shape = StringBuilderValue }
        | "ResizeArray", _
        | "List", _ ->
            let elemShape =
                match targetShape with
                | ResizeArrayValue elemShape -> elemShape
                | _ -> UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = ResizeArrayValue elemShape }
        | "Dictionary", _ ->
            let keyShape, valueShape =
                match targetShape with
                | DictionaryValue(keyShape, valueShape) -> keyShape, valueShape
                | _ -> UnknownValue, UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = DictionaryValue(keyShape, valueShape) }
        | "HashSet", _ ->
            let elemShape =
                match targetShape with
                | HashSetValue elemShape -> elemShape
                | _ -> UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = HashSetValue elemShape }
        | "Stack", _ ->
            let elemShape =
                match targetShape with
                | StackValue elemShape -> elemShape
                | _ -> UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = StackValue elemShape }
        | _ ->
            { Expr = HL.Call(HL.Var(sourceIdent simple), loweredArgs |> List.map _.Expr); Shape = shapeOfType env.Types typeName }

and private splitSequentialElements expr =
    match caseName expr with
    | "Paren"
    | "Typed" ->
        splitSequentialElements (firstExprField expr)
    | "YieldOrReturn" ->
        splitSequentialElements (yieldOrReturnExpr expr)
    | "Sequential" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let left =
            tryField "expr1" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 0 |> Option.defaultWith (fun () -> failwith "Sequential array element list had no expr1"))
        let right =
            tryField "expr2" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 1 |> Option.defaultWith (fun () -> failwith "Sequential array element list had no expr2"))
        splitSequentialElements left @ splitSequentialElements right
    | _ ->
        [expr]

and private yieldOrReturnExpr expr =
    let _, fields = unionCaseAndFields expr
    tryField "expr" fields
    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
    |> Option.defaultWith (fun () -> failwithf "%s had no yielded expression; fields=%s" (caseName expr) (describeFields fields))

and private lowerTuple env expr =
    let _, fields = unionCaseAndFields expr
    let loweredElems =
        synExprsInField "exprs" fields
        |> function
           | [] -> exprChildFields expr |> List.map snd
           | xs -> xs
        |> List.filter (unitConst >> not)
        |> List.map (lowerExprWithShape env)
    {
        Expr =
            fsharpTupleNewWithMask
                (loweredElems |> List.map aggregateSlotExpr)
                (loweredElems |> List.map (_.Shape >> aggregateSlotIsGcRoot))
        Shape = TupleValue (loweredElems |> List.map _.Shape)
    }

and private lowerComputationForEach (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    let _, fields = unionCaseAndFields expr
    let pat =
        tryField "pat" fields
        |> Option.defaultWith (fun () -> failwithf "ForEach had no pattern; fields=%s" (describeFields fields))
    let enumExpr =
        tryField "enumExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "ForEach had no enum expression; fields=%s" (describeFields fields))
    let bodyExpr =
        tryField "bodyExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "ForEach had no body expression; fields=%s" (describeFields fields))
    let binderName =
        collectIdentTexts pat
        |> List.filter (fun name -> name <> "_")
        |> List.tryHead
        |> Option.defaultValue (sprintf "__fcs_for_value_%d" freshCounter)
    let binderId = sourceIdent binderName
    let bindAndLower binderValue binderShape =
        let loweredPattern = lowerPatternAgainst env binderValue binderShape (parsePattern pat)
        let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
        let envWithBindings =
            (env, bindings)
            ||> List.fold (fun acc binding ->
                {
                    acc with
                        Locals = Set.add binding.Name acc.Locals
                        Values = Map.add binding.Name binding.Shape acc.Values
                })
        let body = lowerComputationBody envWithBindings resultExpr bodyExpr
        let bodyWithBindings =
            bindings
            |> List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) <| body.Expr
        let expr =
            match loweredPattern.Tests with
            | [] -> bodyWithBindings
            | tests -> HL.IfRawBool(lowerPatternTest tests, bodyWithBindings, intLit 0L)
        { body with Expr = expr }
    match tryIndexRangeBounds env enumExpr with
    | Some(startExpr, endExpr) ->
        let envWithBinder = {
            env with
                Locals = Set.add binderName env.Locals
                Values = Map.add binderName int32Shape env.Values
        }
        let body = lowerComputationBody envWithBinder resultExpr bodyExpr
        {
            Expr =
                HL.Let(
                    [binderId],
                    startExpr,
                    HL.whileLoop
                        (HL.Op(ICmp(W64, Le), [HL.Var binderId; endExpr]))
                        (HL.Seq(
                            body.Expr,
                            HL.Set(binderId, HL.Op(IAdd W64, [HL.Var binderId; intLit 1L])))))
            Shape = body.Shape
        }
    | None ->
        let sourceId = freshIdent "comp_source"
        let indexId = freshIdent "comp_index"
        let source = HL.Var sourceId
        let index = HL.Var indexId
        let enumLowered = lowerExprWithShape env enumExpr
        match enumLowered.Shape with
        | ListValue elemShape ->
            let curId = freshIdent "comp_list_cur"
            let cur = HL.Var curId
            let body = bindAndLower (listHeadUnchecked cur) elemShape
            {
                Expr =
                    HL.Let(
                        [sourceId],
                        enumLowered.Expr,
                        HL.Let(
                            [curId],
                            source,
                            HL.whileLoop
                                (listIsConsRaw cur)
                                (HL.Seq(body.Expr, HL.Set(curId, listTailUnchecked cur)))))
                Shape = body.Shape
            }
        | StringValue ->
            let charAt =
                let builtin =
                    if useFSharpUncheckedStringBuiltins() then
                        "fsharp_string_char_code_at_unchecked"
                    elif useFSharpFastStringBuiltins() then
                        "fsharp_string_char_code_at"
                    else
                        "js_string_char_code_at"
                call builtin [source; index]
            let body = bindAndLower charAt CharValue
            {
                Expr =
                    HL.Let(
                        [sourceId],
                        enumLowered.Expr,
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.whileLoop
                                (HL.Op(ICmp(W64, Lt), [index; lowerLengthValue { enumLowered with Expr = source; Shape = StringValue }]))
                                (HL.Seq(body.Expr, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))
                Shape = body.Shape
            }
        | _ ->
            let elemShape = arrayElementShape enumLowered.Shape
            let body = bindAndLower (arrayGetForShape enumLowered.Shape source index) elemShape
            {
                Expr =
                    HL.Let(
                        [sourceId],
                        enumLowered.Expr,
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.whileLoop
                                (HL.Op(ICmp(W64, Lt), [index; arrayLengthForShape enumLowered.Shape source]))
                                (HL.Seq(body.Expr, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))
                Shape = body.Shape
            }

and private lowerComputationForIntegerRange (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    let _, fields = unionCaseAndFields expr
    let ident =
        tryField "ident" fields
        |> Option.defaultWith (fun () -> failwithf "For had no ident; fields=%s" (describeFields fields))
    let binderName =
        collectIdentTexts ident
        |> List.tryHead
        |> Option.defaultValue (sprintf "__fcs_for_index_%d" freshCounter)
    let startExpr =
        tryField "identBody" fields
        |> Option.orElseWith (fun () -> tryField "startExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 0 |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no start expression; fields=%s" (describeFields fields))
    let endExpr =
        tryField "toBody" fields
        |> Option.orElseWith (fun () -> tryField "finishExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 1 |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no end expression; fields=%s" (describeFields fields))
    let bodyExpr =
        tryField "doBody" fields
        |> Option.orElseWith (fun () -> tryField "bodyExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no body expression; fields=%s" (describeFields fields))
    let isAscending = forLoopIsAscending fields
    let binderId = sourceIdent binderName
    let limitId = freshIdent "comp_for_limit"
    let envWithBinder = {
        env with
            Locals = Set.add binderName env.Locals
            Values = Map.add binderName int32Shape env.Values
    }
    let body = lowerComputationBody envWithBinder resultExpr bodyExpr
    let compare, stepOp =
        if isAscending then
            ICmp(W64, Le), IAdd W64
        else
            ICmp(W64, Ge), ISub W64
    let rangeBound boundExpr =
        let lowered = lowerExprWithShape env boundExpr
        let shape =
            match lowered.Shape with
            | IntValue _
            | CharValue -> lowered.Shape
            | _ -> int32Shape
        coerceIntExpr W64 lowered.Expr shape
    {
        Expr =
            HL.Let(
                [binderId],
                rangeBound startExpr,
                HL.Let(
                    [limitId],
                    rangeBound endExpr,
                    HL.whileLoop
                        (HL.Op(compare, [HL.Var binderId; HL.Var limitId]))
                        (HL.Seq(
                            body.Expr,
                            HL.Set(binderId, HL.Op(stepOp, [HL.Var binderId; intLit 1L]))))))
        Shape = body.Shape
    }

and private lowerComputationLetOrUse (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    let _, fields = unionCaseAndFields expr
    let bindings =
        tryField "bindings" fields
        |> Option.bind tryAsList
        |> Option.orElseWith (fun () -> tryFindProperty "bindings" expr |> Option.bind tryAsList)
        |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
        |> Option.defaultWith (fun () -> failwith "LetOrUse had no binding list")
    let body =
        tryField "body" fields
        |> Option.orElseWith (fun () -> tryFindProperty "body" expr)
        |> Option.defaultWith (fun () ->
            match exprChildFields expr |> List.rev with
            | (_, v) :: _ -> v
            | [] -> failwithf "LetOrUse had no body expression; fields=%s" (describeFields fields))
    let parsedBindings = bindings |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
    let bindPatternValues bindings body =
        List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body
    let envWithPatternBindings env bindings =
        (env, bindings)
        ||> List.fold (fun acc binding ->
            {
                acc with
                    Locals = Set.add binding.Name acc.Locals
                    Values = Map.add binding.Name binding.Shape acc.Values
            })
    let rec lowerBindings env parsed =
        match parsed with
        | [] -> lowerComputationBody env resultExpr body
        | b :: rest when not (isFunctionBinding b) ->
            let loweredValue = lowerExprWithShape env b.Body
            let value = { loweredValue with Shape = mergeBindingReturnShape env.Types b loweredValue.Shape }
            let valueId = freshIdent "comp_let_pattern_value"
            let loweredPattern = lowerPatternAgainst env (HL.Var valueId) value.Shape (parsePattern b.HeadPat)
            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
            let env' = envWithPatternBindings env bindings
            let rest = lowerBindings env' rest
            let restBody = bindPatternValues bindings rest.Expr
            let bodyWithTest =
                match loweredPattern.Tests with
                | [] -> restBody
                | tests -> HL.IfRawBool(lowerPatternTest tests, restBody, intLit 0L)
            { rest with Expr = HL.Let([valueId], value.Expr, bodyWithTest) }
        | b :: rest ->
            let fnGroup, rest =
                (b :: rest)
                |> List.splitAt ((b :: rest) |> List.takeWhile isFunctionBinding |> List.length)
            let fnNames = fnGroup |> List.map _.Name |> Set.ofList
            let envWithFunctionNames = { env with Locals = Set.union env.Locals fnNames }
            let inferredParamShapes, inferredReturnShapes =
                if useFcsLocalFunctionShapeInference() then
                    inferLocalFunctionGroupShapes envWithFunctionNames fnGroup rest body
                else
                    Map.empty, Map.empty
            let annotatedReturnShapes =
                fnGroup
                |> List.choose (fun fn ->
                    match bindingReturnShape env.Types fn with
                    | UnknownValue -> None
                    | shape -> Some(fn.Name, shape))
                |> Map.ofList
            let functionReturnShapes =
                (annotatedReturnShapes, inferredReturnShapes)
                ||> Map.fold (fun acc name shape ->
                    let existing = Map.tryFind name acc |> Option.defaultValue UnknownValue
                    match mergeValueShape existing shape with
                    | UnknownValue -> Map.remove name acc
                    | merged -> Map.add name merged acc)
            let inferredParamShapes =
                (inferredParamShapes, fnGroup)
                ||> List.fold (fun acc fn ->
                    let seed =
                        Map.tryFind fn.Name acc
                        |> Option.defaultValue
                            (fn.ParamTypeNames
                             |> List.map (fun typeName -> shapeOfParam env.Types typeName))
                    let numericShapes = inferLocalNumericParamShapes envWithFunctionNames fn seed
                    if numericShapes = seed then
                        acc
                    else
                        Map.add fn.Name numericShapes acc)
            let envWithFunctions =
                let values =
                    if useFcsLocalFunctionReturnShapeInference() || not (Map.isEmpty annotatedReturnShapes) then
                        (env.Values, functionReturnShapes)
                        ||> Map.fold (fun acc name shape ->
                            match shape with
                            | UnknownValue -> acc
                            | _ -> Map.add name shape acc)
                    else
                        env.Values
                { envWithFunctionNames with Values = values }
            let loweredFunctions =
                fnGroup
                |> List.map (fun fn ->
                    let paramSet = Set.ofList fn.Params
                    let paramValues =
                        bindingParamValuesWithBody
                            env.Types
                            fn
                            (Map.tryFind fn.Name inferredParamShapes |> Option.defaultValue [])
                    let fnEnv = {
                        envWithFunctions with
                            Locals = Set.union envWithFunctions.Locals paramSet
                            Values = Map.fold (fun acc k v -> Map.add k v acc) envWithFunctions.Values paramValues
                    }
                    let loweredBody =
                        if fn.IsMatchLambdaFunction then
                            (lowerMatchLambdaBindingBody fnEnv fn).Expr
                        else
                            tryLowerParserHelperBody fnEnv fn
                            |> Option.map _.Expr
                            |> Option.defaultWith (fun () -> lowerExpr fnEnv fn.Body)
                    sourceIdent fn.Name,
                    fn.Params |> List.map sourceIdent,
                    None,
                    loweredBody)
            let loweredRest = lowerBindings envWithFunctions rest
            { loweredRest with Expr = HL.LetRec(loweredFunctions, loweredRest.Expr) }
    lowerBindings env parsedBindings

and private lowerComputationMatch (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    let _, fields = unionCaseAndFields expr
    let matchExpr =
        tryField "expr" fields
        |> Option.defaultWith (fun () -> failwith "Match had no expr")
    let clauses =
        tryField "clauses" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwith "Match had no clauses")
    let loweredMatch = lowerExprWithShape env matchExpr
    let bindPatternValues bindings body =
        List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body
    let envWithPatternBindings bindings =
        (env, bindings)
        ||> List.fold (fun acc binding ->
            {
                acc with
                    Locals = Set.add binding.Name acc.Locals
                    Values = Map.add binding.Name binding.Shape acc.Values
            })
    let rec build matchValue clauses =
        match clauses with
        | [] -> { Expr = intLit 0L; Shape = UnknownValue }
        | clause :: restClauses ->
            let rest = build matchValue restClauses
            let _, clauseFields = unionCaseAndFields clause
            let pat =
                tryField "pat" clauseFields
                |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
            let loweredPattern = lowerPatternAgainst env matchValue loweredMatch.Shape (parsePattern pat)
            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
            let envForResult = envWithPatternBindings bindings
            let resultAst =
                tryField "resultExpr" clauseFields
                |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
            let result = lowerComputationBody envForResult resultExpr resultAst
            let guarded =
                match tryField "whenExpr" clauseFields |> Option.bind optionValue with
                | Some guardExpr -> { result with Expr = HL.IfRawBool(lowerExpr envForResult guardExpr, result.Expr, rest.Expr) }
                | None -> result
            let branch = bindPatternValues bindings guarded.Expr
            let expr =
                match loweredPattern.Tests with
                | [] -> branch
                | tests -> HL.IfRawBool(lowerPatternTest tests, branch, rest.Expr)
            { Expr = expr; Shape = mergeValueShape guarded.Shape rest.Shape }
    let matchId = freshIdent "comp_match_value"
    let body = build (HL.Var matchId) clauses
    { body with Expr = HL.Let([matchId], loweredMatch.Expr, body.Expr) }

and private isComputationEffectOnlyExpr expr =
    match caseName expr with
    | "IdentSet"
    | "LongIdentSet"
    | "DotSet"
    | "DotIndexedSet"
    | "While" -> true
    | _ -> false

and private lowerComputationBody (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    match caseName expr with
    | "ComputationExpr" ->
        let _, fields = unionCaseAndFields expr
        let body =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "ComputationExpr had no body expression; fields=%s" (describeFields fields))
        lowerComputationBody env resultExpr body
    | "YieldOrReturn" ->
        let value = lowerExprWithShape env (yieldOrReturnExpr expr)
        { Expr = arrayPushValue value.Shape resultExpr value.Expr; Shape = value.Shape }
    | "Sequential" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let left =
            tryField "expr1" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 0 |> Option.defaultWith (fun () -> failwith "Sequential had no expr1"))
        let right =
            tryField "expr2" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 1 |> Option.defaultWith (fun () -> failwith "Sequential had no expr2"))
        let left = lowerComputationEffect env resultExpr left
        let right = lowerComputationBody env resultExpr right
        { Expr = HL.Seq(left.Expr, right.Expr); Shape = mergeValueShape left.Shape right.Shape }
    | "LetOrUse" ->
        lowerComputationLetOrUse env resultExpr expr
    | "Match" ->
        lowerComputationMatch env resultExpr expr
    | "IfThenElse" ->
        let _, fields = unionCaseAndFields expr
        let children = exprChildFields expr |> List.map snd
        let cond = tryField "ifExpr" fields |> Option.defaultValue (children |> List.item 0)
        let thn = tryField "thenExpr" fields |> Option.defaultValue (children |> List.item 1)
        let els =
            match tryField "elseExpr" fields |> Option.bind tryAsOption with
            | Some null -> None
            | Some e -> Some e
            | None -> children |> List.tryItem 2
        let thn = lowerComputationBody env resultExpr thn
        let els =
            els
            |> Option.map (lowerComputationBody env resultExpr)
            |> Option.defaultValue { Expr = intLit 0L; Shape = UnknownValue }
        { Expr = HL.IfRawBool(lowerExpr env cond, thn.Expr, els.Expr); Shape = mergeValueShape thn.Shape els.Shape }
    | "ForEach" ->
        lowerComputationForEach env resultExpr expr
    | "For" ->
        lowerComputationForIntegerRange env resultExpr expr
    | "Paren"
    | "Typed" ->
        lowerComputationBody env resultExpr (firstExprField expr)
    | _ when isComputationEffectOnlyExpr expr ->
        { Expr = lowerExpr env expr; Shape = UnknownValue }
    | _ when unitConst expr ->
        { Expr = intLit 0L; Shape = UnknownValue }
    | _ ->
        let value = lowerExprWithShape env expr
        { Expr = arrayPushValue value.Shape resultExpr value.Expr; Shape = value.Shape }

and private lowerComputationEffect (env: LowerEnv) (resultExpr: HL.Expr) expr : LoweredExpr =
    match caseName expr with
    | "ComputationExpr" ->
        lowerComputationEffect env resultExpr (computationExpressionBody expr)
    | "YieldOrReturn"
    | "ForEach"
    | "For"
    | "Match"
    | "IfThenElse" ->
        lowerComputationBody env resultExpr expr
    | "Sequential" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let left =
            tryField "expr1" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 0 |> Option.defaultWith (fun () -> failwith "Sequential had no expr1"))
        let right =
            tryField "expr2" fields
            |> Option.defaultWith (fun () -> exprs |> List.tryItem 1 |> Option.defaultWith (fun () -> failwith "Sequential had no expr2"))
        let left = lowerComputationEffect env resultExpr left
        let right = lowerComputationEffect env resultExpr right
        { Expr = HL.Seq(left.Expr, right.Expr); Shape = mergeValueShape left.Shape right.Shape }
    | "Paren"
    | "Typed" ->
        lowerComputationEffect env resultExpr (firstExprField expr)
    | _ when unitConst expr ->
        { Expr = intLit 0L; Shape = UnknownValue }
    | _ ->
        { Expr = lowerExpr env expr; Shape = UnknownValue }

and private computationExpressionBody expr =
    let _, fields = unionCaseAndFields expr
    tryField "expr" fields
    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
    |> Option.defaultWith (fun () -> failwithf "ComputationExpr had no body expression; fields=%s" (describeFields fields))

and private lowerComputationExpression env expr =
    let resultId = freshIdent "comp_result"
    let body = lowerComputationBody env (HL.Var resultId) (computationExpressionBody expr)
    {
        Expr =
            HL.Let(
                [resultId],
                fsharpResizeArrayNew(),
                HL.Seq(body.Expr, HL.Var resultId))
        Shape = ResizeArrayValue body.Shape
    }

and private tryLowerArrayOrListComputation (env: LowerEnv) isArray expr : LoweredExpr option =
    match caseName expr with
    | "ComputationExpr" ->
        match tryLowerArrayOrListComputation env isArray (computationExpressionBody expr) with
        | Some lowered -> Some lowered
        | None ->
            let collected = lowerComputationExpression env expr
            let elemShape = arrayElementShape collected.Shape
            let final =
                if isArray then
                    { Expr = lowerArrayCopyValue collected; Shape = ArrayValue elemShape }
                else
                    { Expr = lowerArrayToListValue collected; Shape = ListValue elemShape }
            Some final
    | "ForEach" ->
        let resultId = freshIdent "comp_result"
        let body = lowerComputationBody env (HL.Var resultId) expr
        let collected = { Expr = HL.Var resultId; Shape = ResizeArrayValue body.Shape }
        let final =
            if isArray then
                { Expr = lowerArrayCopyValue collected; Shape = ArrayValue body.Shape }
            else
                { Expr = lowerArrayToListValue collected; Shape = ListValue body.Shape }
        Some { final with Expr = HL.Let([resultId], fsharpResizeArrayNew(), HL.Seq(body.Expr, final.Expr)) }
    | _ ->
        None

and private tryLowerIndexRangeArrayOrList env isArray expr : LoweredExpr option =
    match tryIndexRangeBounds env expr with
    | None -> None
    | Some(startExpr, endExpr) ->
        let resultId = freshIdent "range_collection"
        let iId = freshIdent "range_i"
        let i = HL.Var iId
        let result = HL.Var resultId
        let resultValue = { Expr = result; Shape = ResizeArrayValue int32Shape }
        let finalExpr =
            if isArray then
                lowerArrayCopyValue resultValue
            else
                lowerArrayToListValue resultValue
        let finalShape =
            if isArray then ArrayValue int32Shape else ListValue int32Shape
        Some {
            Expr =
                HL.Let(
                    [resultId],
                    fsharpResizeArrayNew(),
                    HL.Let(
                        [iId],
                        startExpr,
                        HL.Seq(
                            HL.whileLoop
                                (HL.Op(ICmp(W64, Le), [i; endExpr]))
                                (HL.Seq(
                                    arrayPushValue int32Shape result i,
                                    HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                            finalExpr)))
            Shape = finalShape
        }

and private lowerArrayOrList env expr =
    let _, fields = unionCaseAndFields expr
    let isArray = arrayOrListIsArray fields
    match tryField "expr" fields |> Option.bind (tryLowerArrayOrListComputation env isArray) with
    | Some lowered -> lowered
    | None ->
        let elems =
            match synExprsInField "exprs" fields with
            | _ :: _ as xs -> xs
            | [] ->
                match tryField "expr" fields with
                | Some inner -> collectSynExprs inner |> List.collect splitSequentialElements
                | None -> exprChildFields expr |> List.map snd
        match elems |> List.filter (unitConst >> not) with
        | [single] ->
            match tryLowerIndexRangeArrayOrList env isArray single with
            | Some lowered -> lowered
            | None ->
                let lowered = [lowerExprWithShape env single]
                if isArray then
                    { Expr = fsharpFixedArrayNewForShape lowered.Head.Shape lowered; Shape = ArrayValue lowered.Head.Shape }
                else
                    { Expr = lowerListFromValues lowered; Shape = ListValue lowered.Head.Shape }
        | elems ->
            let lowered =
                elems
                |> List.map (lowerExprWithShape env)
            if isArray then
                let elemShape =
                    lowered
                    |> List.map _.Shape
                    |> List.fold mergeValueShape UnknownValue
                { Expr = fsharpFixedArrayNewForShape elemShape lowered; Shape = ArrayValue elemShape }
            else
                let elemShape =
                    lowered
                    |> List.map _.Shape
                    |> List.fold mergeValueShape UnknownValue
                { Expr = lowerListFromValues lowered; Shape = ListValue elemShape }

and private lowerDotIndexedGet env expr =
    let _, fields = unionCaseAndFields expr
    let target =
        tryField "objectExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "DotIndexedGet had no object expression; fields=%s" (describeFields fields))
    let index =
        synExprsInField "indexArgs" fields
        |> List.tryHead
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 1 |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "DotIndexedGet had no index expression; fields=%s" (describeFields fields))
    let targetLowered =
        let lowered = lowerExprWithShape env target
        match lowered.Shape with
        | UnknownValue ->
            match inferExprShape env Map.empty target with
            | UnknownValue -> lowered
            | inferred -> { lowered with Shape = inferred }
        | _ -> lowered
    match tryIndexRangeBounds env index with
    | Some(startIndex, endIndex) when isFSharpArrayShape targetLowered.Shape ->
        lowerArraySliceValue targetLowered startIndex endIndex
    | _ ->
        let indexLowered = lowerExprWithShape env index
        let indexed, shape =
            match targetLowered.Shape with
            | MapValue
            | TypedMapValue _ ->
                let value = lowerMapFindValue env indexLowered targetLowered
                value.Expr, value.Shape
            | DictionaryValue(keyShape, valueShape) ->
                let value = lowerDictionaryGetValue keyShape valueShape targetLowered.Expr indexLowered
                value.Expr, value.Shape
            | StringValue ->
                let builtin =
                    if useFSharpUncheckedStringBuiltins() then
                        "fsharp_string_char_code_at_unchecked"
                    elif useFSharpFastStringBuiltins() then
                        "fsharp_string_char_code_at"
                    else
                        "js_string_char_code_at"
                call builtin [targetLowered.Expr; indexLowered.Expr], CharValue
            | ListValue elemShape ->
                lowerListItemValue targetLowered.Expr indexLowered.Expr, elemShape
            | ArrayValue elemShape
            | ArrayBackedListValue elemShape ->
                arrayGetForShape targetLowered.Shape targetLowered.Expr indexLowered.Expr, elemShape
            | JsArrayValue elemShape
            | ResizeArrayValue elemShape ->
                arrayGetForShape targetLowered.Shape targetLowered.Expr indexLowered.Expr, elemShape
            | _ ->
                arrayGetRaw targetLowered.Expr indexLowered.Expr, int32Shape
        { Expr = indexed; Shape = shape }

and private arraySetForShape shape arrayExpr indexExpr (value: LoweredExpr) =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape ->
        fsharpArraySetValueForShape elemShape arrayExpr indexExpr value
    | _ ->
        arraySetRaw arrayExpr indexExpr value.Expr

and private lowerDotIndexedSet env expr =
    let _, fields = unionCaseAndFields expr
    let exprs = exprChildFields expr |> List.map snd
    let target =
        tryField "objectExpr" fields
        |> Option.orElseWith (fun () -> exprs |> List.tryItem 0)
        |> Option.defaultWith (fun () -> failwithf "DotIndexedSet had no object expression; fields=%s" (describeFields fields))
    let index =
        synExprsInField "indexArgs" fields
        |> List.tryHead
        |> Option.orElseWith (fun () -> exprs |> List.tryItem 1)
        |> Option.defaultWith (fun () -> failwithf "DotIndexedSet had no index expression; fields=%s" (describeFields fields))
    let valueExpr =
        tryField "valueExpr" fields
        |> Option.orElseWith (fun () -> tryField "rhsExpr" fields)
        |> Option.orElseWith (fun () -> exprs |> List.tryItem 2)
        |> Option.defaultWith (fun () -> failwithf "DotIndexedSet had no value expression; fields=%s" (describeFields fields))
    let targetLowered =
        let lowered = lowerExprWithShape env target
        match lowered.Shape with
        | UnknownValue ->
            match inferExprShape env Map.empty target with
            | UnknownValue -> lowered
            | inferred -> { lowered with Shape = inferred }
        | _ -> lowered
    let indexLowered = lowerExprWithShape env index
    let valueLowered = lowerExprWithShape env valueExpr
    match targetLowered.Shape with
    | DictionaryValue(keyShape, valueShape) ->
        lowerDictionarySetValue keyShape valueShape targetLowered.Expr indexLowered valueLowered
    | _ ->
        emitIgnored
            (arraySetForShape targetLowered.Shape targetLowered.Expr indexLowered.Expr valueLowered)
            (intLit 0L)

and private lowerTargetWithInferredShape env target =
    let lowered = lowerExprWithShape env target
    match lowered.Shape with
    | UnknownValue ->
        match inferExprShape env Map.empty target with
        | UnknownValue -> lowered
        | inferred -> { lowered with Shape = inferred }
    | _ -> lowered

and private lowerDotGet env expr =
    let _, fields = unionCaseAndFields expr
    let target =
        tryField "expr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "DotGet had no target expression; fields=%s" (describeFields fields))
    let prop =
        collectIdentTexts expr
        |> List.tryLast
        |> Option.defaultWith (fun () -> failwithf "DotGet had no property name; fields=%s" (describeFields fields))
    let targetNames = collectIdentTexts target
    let targetIsLocal =
        match targetNames with
        | baseName :: _ -> Set.contains baseName env.Locals
        | [] -> false
    let qualifiedCaseName =
        match targetNames with
        | [] -> prop
        | names -> qualifiedName (names @ [prop])
    let qualifiedUnionCase =
        if targetIsLocal then None
        else tryLowerZeroFieldUnionCase env qualifiedCaseName
    let targetLowered =
        lazy (lowerTargetWithInferredShape env target)
    let rec hasPrefix prefix values =
        match prefix, values with
        | [], _ -> true
        | p :: ps, v :: vs when p = v -> hasPrefix ps vs
        | _ -> false
    let applyRecordField (receiver: LoweredExpr) fieldName =
        match recordShapeNameAndArgs receiver.Shape with
        | Some(recordName, typeArgs) ->
            tryFindRecordShapeByName env.Types recordName
            |> Option.bind (fun record ->
                record.Fields
                |> List.tryFind (fun field -> field.Name = fieldName)
                |> Option.map (fun field -> lowerRecordFieldGet env receiver.Expr record typeArgs field |> fst))
        | None ->
            match receiver.Shape with
            | AnonRecordValue fields ->
                fields
                |> List.mapi (fun index (name, shape) -> index, name, shape)
                |> List.tryFind (fun (_, name, _) -> name = fieldName)
                |> Option.map (fun (index, _, shape) ->
                    { Expr = fsharpPackedFieldGet receiver.Expr (int64 index); Shape = shape })
            | _ -> None
    let targetWithIntermediateFields () =
        let exprNames = collectIdentTexts expr
        let targetNames = collectIdentTexts target
        let suffix =
            if not (List.isEmpty targetNames) && hasPrefix targetNames exprNames then
                exprNames |> List.skip targetNames.Length
            else
                [prop]
        if suffix.Length > 1 && List.last suffix = prop then
            let loweredTarget = targetLowered.Value
            (Some loweredTarget, suffix |> List.take (suffix.Length - 1))
            ||> List.fold (fun current fieldName -> current |> Option.bind (fun receiver -> applyRecordField receiver fieldName))
            |> Option.defaultValue loweredTarget
        else
            targetLowered.Value
    let lowerPropertyAccess () =
        if prop = "Length" || prop = "Count" then
            { Expr = lowerLengthValue (targetWithIntermediateFields ()); Shape = int32Shape }
        elif prop = "IsEmpty" then
            { Expr = lowerIsEmptyValue (targetWithIntermediateFields ()); Shape = int32Shape }
        elif prop = "IsSome" then
            { Expr = privateOptionSomeTest (targetWithIntermediateFields ()).Expr; Shape = int32Shape }
        elif prop = "IsNone" then
            { Expr = privateOptionNoneTest (targetWithIntermediateFields ()).Expr; Shape = int32Shape }
        elif prop = "Value" then
            let targetLowered = targetLowered.Value
            match targetLowered.Shape with
            | RegexMatchValue ->
                { Expr = arrayGetRaw targetLowered.Expr (intLit 0L); Shape = StringValue }
            | RegexGroupValue ->
                { Expr = targetLowered.Expr; Shape = StringValue }
            | _ when Option.isSome (recordShapeNameAndArgs targetLowered.Shape) ->
                let recordName, typeArgs = recordShapeNameAndArgs targetLowered.Shape |> Option.get
                tryFindRecordShapeByName env.Types recordName
                |> Option.bind (fun record ->
                    record.Fields
                    |> List.tryFind (fun field -> field.Name = prop)
                    |> Option.map (fun field -> lowerRecordFieldGet env targetLowered.Expr record typeArgs field |> fst))
                |> Option.defaultValue { Expr = HL.JsPropGet(targetLowered.Expr, prop); Shape = UnknownValue }
            | LazyValue valueShape ->
                { Expr = lowerLazyForceValue targetLowered.Expr; Shape = valueShape }
            | OptionValue valueShape ->
                { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue targetLowered.Expr); Shape = valueShape }
            | ValueOptionValue valueShape ->
                { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue targetLowered.Expr); Shape = valueShape }
            | _ ->
                { Expr = HL.JsPropGet(targetLowered.Expr, prop); Shape = UnknownValue }
        else
            let targetLowered = targetLowered.Value
            match targetLowered.Shape with
            | RegexMatchValue when prop = "Groups" ->
                { Expr = targetLowered.Expr; Shape = JsArrayValue RegexGroupValue }
            | _ when Option.isSome (recordShapeNameAndArgs targetLowered.Shape) ->
                let recordName, typeArgs = recordShapeNameAndArgs targetLowered.Shape |> Option.get
                tryFindRecordShapeByName env.Types recordName
                |> Option.bind (fun record ->
                    record.Fields
                    |> List.tryFind (fun field -> field.Name = prop)
                    |> Option.map (fun field -> lowerRecordFieldGet env targetLowered.Expr record typeArgs field |> fst))
                |> Option.defaultValue { Expr = HL.JsPropGet(targetLowered.Expr, prop); Shape = UnknownValue }
            | AnonRecordValue fields ->
                fields
                |> List.mapi (fun index (fieldName, fieldShape) -> index, fieldName, fieldShape)
                |> List.tryFind (fun (_, fieldName, _) -> fieldName = prop)
                |> Option.map (fun (index, _, fieldShape) ->
                    { Expr = aggregateSlotLoadExprForShape fieldShape (fsharpPackedFieldGet targetLowered.Expr (int64 index)); Shape = fieldShape })
                |> Option.defaultValue { Expr = HL.JsPropGet(targetLowered.Expr, prop); Shape = UnknownValue }
            | _ ->
                let inferredField =
                    match collectIdentTexts target with
                    | [baseName] ->
                        tryRecordMatchingLocalName env.Types baseName prop
                        |> Option.map (fun (record, field) -> lowerRecordFieldGet env targetLowered.Expr record [] field |> fst)
                    | _ ->
                        None
                inferredField
                |> Option.defaultValue { Expr = HL.JsPropGet(targetLowered.Expr, prop); Shape = UnknownValue }
    match qualifiedUnionCase with
    | Some lowered -> lowered
    | None -> lowerPropertyAccess ()

and private lowerRecordFieldSetValue env targetExpr (record: RecordShape) (field: FieldShape) rhs =
    match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env rhs with
    | Some _unionShape, Some(_, caseShape, argExprs) when not (isCompactPrivateRecord record.Name) ->
        let argExprs = expandTupledArgs caseShape.Fields.Length argExprs
        let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
        let sets =
            [ yield (call "hidden_slot_set" [
                    targetExpr
                    intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                    intLit (smi caseShape.Tag)
                ])
              for i, (caseField, value) in List.zip caseShape.Fields argValues |> List.indexed do
                  yield (call "hidden_slot_set" [
                      targetExpr
                      intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                      fieldSlotStoredValue caseField.TypeName value
                  ]) ]
        List.foldBack emitIgnored sets (intLit 0L)
    | Some unionShape, _ when not (isCompactPrivateRecord record.Name) ->
        let value = lowerExprWithShape env rhs
        lowerUnionProjectionCopy targetExpr record field unionShape value.Expr (intLit 0L)
    | _ ->
        let value = lowerExprWithShape env rhs
        let taggedId = freshIdent "field_value"
        HL.Let(
            [taggedId],
            recordFieldStoredValue record field value,
            emitIgnored
                (recordFieldSet record field targetExpr (HL.Var taggedId))
                (intLit 0L))

and private lowerDotSet env expr =
    let _, fields = unionCaseAndFields expr
    let exprs = exprChildFields expr |> List.map snd
    let target =
        tryField "targetExpr" fields
        |> Option.orElseWith (fun () -> tryField "expr" fields)
        |> Option.orElseWith (fun () -> exprs |> List.tryHead)
        |> Option.defaultWith (fun () -> failwithf "DotSet had no target expression; fields=%s" (describeFields fields))
    let prop =
        tryField "longDotId" fields
        |> Option.map collectIdentTexts
        |> Option.bind List.tryLast
        |> Option.orElseWith (fun () -> collectIdentTexts expr |> List.tryLast)
        |> Option.defaultWith (fun () -> failwithf "DotSet had no property name; fields=%s" (describeFields fields))
    let rhs =
        tryField "rhsExpr" fields
        |> Option.orElseWith (fun () -> tryField "valueExpr" fields)
        |> Option.orElseWith (fun () -> exprs |> List.tryLast)
        |> Option.defaultWith (fun () -> failwithf "DotSet had no rhs expression; fields=%s" (describeFields fields))
    let targetLowered = lowerExprWithShape env target
    let recordAndField =
        match recordShapeNameAndArgs targetLowered.Shape with
        | Some(recordName, _) ->
            let record = env.Types.Records |> Map.find recordName
            Some(record, fieldByName prop record)
        | None ->
            match collectIdentTexts target with
            | [baseName] -> tryRecordMatchingLocalName env.Types baseName prop
            | _ -> None
    match recordAndField with
    | Some(record, field) ->
        let targetId = freshIdent "dotset_target"
        HL.Let(
            [targetId],
            targetLowered.Expr,
            lowerRecordFieldSetValue env (HL.Var targetId) record field rhs)
    | None ->
        let value = lowerExprWithShape env rhs
        HL.JsPropSet(targetLowered.Expr, prop, value.Expr)

and private lowerIndexRange env expr =
    let _, fields = unionCaseAndFields expr
    let lowerOptional name fallback =
        tryField name fields
        |> Option.bind optionValue
        |> Option.map (lowerExpr env)
        |> Option.defaultValue fallback
    {
        Expr =
            fsharpTupleNewWithMask
                [lowerOptional "expr1" (intLit 0L); lowerOptional "expr2" (intLit Int64.MaxValue)]
                [false; false]
        Shape = UnknownValue
    }

and private tryIndexRangeBounds env expr =
    let rec unwrap e =
        match caseName e with
        | "Paren"
        | "Typed" -> unwrap (firstExprField e)
        | _ -> e
    let expr = unwrap expr
    if caseName expr = "IndexRange" then
        let _, fields = unionCaseAndFields expr
        let rangeBound expr =
            let lowered = lowerExprWithShape env expr
            let shape =
                match lowered.Shape with
                | IntValue _
                | CharValue -> lowered.Shape
                | _ -> int32Shape
            coerceIntExpr W64 lowered.Expr shape
        let lowerOptional name fallback =
            tryField name fields
            |> Option.bind optionValue
            |> Option.map rangeBound
            |> Option.defaultValue fallback
        Some(lowerOptional "expr1" (intLit 0L), lowerOptional "expr2" (intLit Int64.MaxValue))
    else
        None

and private lowerForEach env expr =
    let _, fields = unionCaseAndFields expr
    let pat =
        tryField "pat" fields
        |> Option.defaultWith (fun () -> failwithf "ForEach had no pattern; fields=%s" (describeFields fields))
    let enumExpr =
        tryField "enumExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "ForEach had no enum expression; fields=%s" (describeFields fields))
    let bodyExpr =
        tryField "bodyExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "ForEach had no body expression; fields=%s" (describeFields fields))
    let bindAndLower binderValue binderShape =
        let loweredPattern = lowerPatternAgainst env binderValue binderShape (parsePattern pat)
        let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
        let envWithBindings =
            (env, bindings)
            ||> List.fold (fun acc binding ->
                {
                    acc with
                        Locals = Set.add binding.Name acc.Locals
                        Values = Map.add binding.Name binding.Shape acc.Values
                })
        let body =
            bindings
            |> List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc))
            <| lowerExpr envWithBindings bodyExpr
        match loweredPattern.Tests with
        | [] -> body
        | tests -> HL.IfRawBool(lowerPatternTest tests, body, intLit 0L)
    match tryIndexRangeBounds env enumExpr with
    | Some(startExpr, endExpr) ->
        let loopId = freshIdent "foreach_range"
        let loopValue = HL.Var loopId
        HL.Let(
            [loopId],
            startExpr,
            HL.whileLoop
                (HL.Op(ICmp(W64, Le), [loopValue; endExpr]))
                (HL.Seq(
                    bindAndLower loopValue int32Shape,
                    HL.Set(loopId, HL.Op(IAdd W64, [loopValue; intLit 1L])))))
    | None ->
        let arrayId = freshIdent "foreach_array"
        let indexId = freshIdent "foreach_index"
        let index = HL.Var indexId
        let enumLowered = lowerExprWithShape env enumExpr
        match enumLowered.Shape with
        | ListValue elemShape ->
            let curId = freshIdent "foreach_list_cur"
            let itemId = freshIdent "foreach_item"
            let cur = HL.Var curId
            HL.Let(
                [arrayId],
                enumLowered.Expr,
                HL.Let(
                    [curId],
                    HL.Var arrayId,
                    HL.whileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(
                            HL.Let([itemId], listHeadUnchecked cur, bindAndLower (HL.Var itemId) elemShape),
                            HL.Set(curId, listTailUnchecked cur)))))
        | StringValue ->
            let charAt =
                let builtin =
                    if useFSharpUncheckedStringBuiltins() then
                        "fsharp_string_char_code_at_unchecked"
                    elif useFSharpFastStringBuiltins() then
                        "fsharp_string_char_code_at"
                    else
                        "js_string_char_code_at"
                call builtin [HL.Var arrayId; index]
            let itemId = freshIdent "foreach_char"
            HL.Let(
                [arrayId],
                enumLowered.Expr,
                HL.Let(
                    [indexId],
                    intLit 0L,
                    HL.whileLoop
                        (HL.Op(ICmp(W64, Lt), [index; lowerLengthValue { enumLowered with Expr = HL.Var arrayId }]))
                        (HL.Seq(
                            HL.Let([itemId], charAt, bindAndLower (HL.Var itemId) CharValue),
                            HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))
        | _ ->
            let itemId = freshIdent "foreach_item"
            let elemShape = arrayElementShape enumLowered.Shape
            HL.Let(
                [arrayId],
                enumLowered.Expr,
                HL.Let(
                    [indexId],
                    intLit 0L,
                    HL.whileLoop
                        (HL.Op(ICmp(W64, Lt), [index; arrayLengthForShape enumLowered.Shape (HL.Var arrayId)]))
                        (HL.Seq(
                            HL.Let([itemId], arrayGetForShape enumLowered.Shape (HL.Var arrayId) index, bindAndLower (HL.Var itemId) elemShape),
                            HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))

and private lowerForIntegerRange env expr =
    let _, fields = unionCaseAndFields expr
    let ident =
        tryField "ident" fields
        |> Option.defaultWith (fun () -> failwithf "For had no ident; fields=%s" (describeFields fields))
    let binderName =
        collectIdentTexts ident
        |> List.tryHead
        |> Option.defaultValue (sprintf "__fcs_for_index_%d" freshCounter)
    let startExpr =
        tryField "identBody" fields
        |> Option.orElseWith (fun () -> tryField "startExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 0 |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no start expression; fields=%s" (describeFields fields))
    let endExpr =
        tryField "toBody" fields
        |> Option.orElseWith (fun () -> tryField "finishExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 1 |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no end expression; fields=%s" (describeFields fields))
    let bodyExpr =
        tryField "doBody" fields
        |> Option.orElseWith (fun () -> tryField "bodyExpr" fields)
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "For had no body expression; fields=%s" (describeFields fields))
    let isAscending = forLoopIsAscending fields
    let binderId = sourceIdent binderName
    let limitId = freshIdent "for_limit"
    let envWithBinder = {
        env with
            Locals = Set.add binderName env.Locals
            Values = Map.add binderName int32Shape env.Values
    }
    let compare, stepOp =
        if isAscending then
            ICmp(W64, Le), IAdd W64
        else
            ICmp(W64, Ge), ISub W64
    let rangeBound expr =
        let lowered = lowerExprWithShape env expr
        let shape =
            match lowered.Shape with
            | IntValue _
            | CharValue -> lowered.Shape
            | _ -> int32Shape
        coerceIntExpr W64 lowered.Expr shape
    HL.Let(
        [binderId],
        rangeBound startExpr,
        HL.Let(
            [limitId],
            rangeBound endExpr,
            HL.whileLoop
                (HL.Op(compare, [HL.Var binderId; HL.Var limitId]))
                (HL.Seq(
                    lowerExpr envWithBinder bodyExpr,
                    HL.Set(binderId, HL.Op(stepOp, [HL.Var binderId; intLit 1L]))))))

and private lowerLambda env expr =
    let fnId, paramIds, body = lowerLambdaFunction env "lambda" expr
    {
        Expr = HL.LetRec([(fnId, paramIds, None, body)], HL.Var fnId)
        Shape = UnknownValue
    }

and private lowerLambdaFunctionWithParamShapesAndBodyShape env prefix paramShapes expr =
    let rec collectLambdaParts expr =
        let _, fields = unionCaseAndFields expr
        let body =
            tryField "body" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "Lambda had no body; fields=%s" (describeFields fields))
        let paramPatterns =
            tryField "parsedData" fields
            |> Option.bind optionValue
            |> Option.bind (tupleItem 0)
            |> Option.bind tryAsList
            |> Option.map (List.map parsePattern)
            |> Option.orElseWith (fun () ->
                [ "args"; "pats" ]
                |> List.tryPick (fun name ->
                    tryField name fields
                    |> Option.map immediatePatternChildren)
                |> Option.map (List.map parsePattern))
            |> Option.orElseWith (fun () ->
                let names =
                    fields
                    |> List.tryPick (fun (_, value) ->
                        if not (isNull value) && value.GetType().FullName.Contains("SynSimplePats", StringComparison.Ordinal) then
                            Some(collectIdentTexts value)
                        else
                            None)
                    |> Option.defaultValue []
                    |> List.filter (fun text -> text <> "_")
                if List.isEmpty names then None else Some(names |> List.map PatNamed))
            |> Option.defaultValue []
        let body = stripSynExprWrapper body
        if caseName body = "Lambda" then
            let nestedParams, nestedBody = collectLambdaParts body
            paramPatterns @ nestedParams, nestedBody
        else
            paramPatterns, body
    let paramPatterns, body = collectLambdaParts expr
    if List.isEmpty paramPatterns then
        let _, fields = unionCaseAndFields expr
        failwithf "Lambda had no parameter patterns; case=%s fields=%s range=%s" (caseName expr) (describeFields fields) (rangeSummary fields)
    let directParamNames =
        paramPatterns
        |> List.choose (function | PatNamed name when name <> "_" -> Some name | _ -> None)
    let recordCopyParamShapes = inferRecordCopyParamShapes env.Types directParamNames body
    let paramInfos =
        paramPatterns
        |> List.mapi (fun i pat ->
            let annotatedShape =
                paramShapes
                |> List.tryItem i
                |> Option.defaultValue UnknownValue
            match pat with
            | PatNamed name when name <> "_" ->
                let shape =
                    recordCopyParamShapes
                    |> Map.tryFind name
                    |> Option.map (mergeValueShape annotatedShape)
                    |> Option.defaultValue annotatedShape
                pat, sourceIdent name, true, shape
            | _ ->
                pat, freshIdent (sprintf "%s_arg%d" prefix i), false, annotatedShape)
    let patternLowerings =
        paramInfos
        |> List.choose (fun (pat, argId, directNamed, shape) ->
            if directNamed then
                None
            else
                Some(lowerPatternAgainst env (HL.Var argId) shape pat))
    let patternBindings =
        patternLowerings
        |> List.collect (fun lowered -> lowered.Bindings)
        |> List.filter (fun binding -> binding.Name <> "_")
    let envWithParams =
        (env, paramInfos)
        ||> List.fold (fun acc (pat, argId, directNamed, shape) ->
            let name = Js.IR.Ident.name argId
            {
                acc with
                    Locals = if directNamed then Set.add name acc.Locals else acc.Locals
                    Values = if directNamed then Map.add name shape acc.Values else acc.Values
            })
    let envWithPatternBindings =
        (envWithParams, patternBindings)
        ||> List.fold (fun acc binding ->
            {
                acc with
                    Locals = Set.add binding.Name acc.Locals
                    Values = Map.add binding.Name binding.Shape acc.Values
            })
    let bindPatternValues body =
        List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) patternBindings body
    let loweredBody = lowerExprWithShape envWithPatternBindings body
    let bodyExpr = loweredBody.Expr |> bindPatternValues
    let patternTests =
        patternLowerings
        |> List.collect (fun lowered -> lowered.Tests)
    let bodyExpr =
        match patternTests with
        | [] -> bodyExpr
        | tests -> HL.IfRawBool(lowerPatternTest tests, bodyExpr, intLit 0L)
    freshIdent prefix,
    paramInfos |> List.map (fun (_, argId, _, _) -> argId),
    bodyExpr,
    loweredBody.Shape

and private lowerLambdaFunctionWithParamShapes env prefix paramShapes expr =
    let fnId, paramIds, body, _ = lowerLambdaFunctionWithParamShapesAndBodyShape env prefix paramShapes expr
    fnId, paramIds, body

and private lowerLambdaFunction env prefix expr =
    lowerLambdaFunctionWithParamShapes env prefix [] expr

and private lowerMatchLambda env expr =
    let fnId, paramIds, body = lowerMatchLambdaFunction env "match_lambda" expr
    {
        Expr = HL.LetRec([(fnId, paramIds, None, body)], HL.Var fnId)
        Shape = UnknownValue
    }

and private matchLambdaClauses expr =
    let _, fields = unionCaseAndFields expr
    tryField "matchClauses" fields
    |> Option.bind tryAsList
    |> Option.defaultWith (fun () -> failwithf "MatchLambda had no clauses; fields=%s" (describeFields fields))

and private lowerMatchLambdaBody env argId argShape expr =
    lowerUnionMatchValue env (HL.Var argId) argShape (matchLambdaClauses expr)

and private lowerMatchLambdaBindingBody env (binding: Binding) =
    let paramName =
        binding.Params
        |> List.tryLast
        |> Option.defaultWith (fun () -> failwithf "MatchLambda function '%s' missing synthetic parameter" binding.Name)
    let paramShape = Map.tryFind paramName env.Values |> Option.defaultValue UnknownValue
    {
        Expr = lowerMatchLambdaBody env (sourceIdent paramName) paramShape binding.Body
        Shape = UnknownValue
    }

and private lowerMatchLambdaFunction env prefix expr =
    let fnId = freshIdent prefix
    let argId = freshIdent (prefix + "_arg")
    fnId,
    [argId],
    lowerMatchLambdaBody env argId UnknownValue expr

and private lowerTryWith env expr =
    let _, fields = unionCaseAndFields expr
    let body =
        tryField "tryExpr" fields
        |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        |> Option.defaultWith (fun () -> failwithf "TryWith had no try body; fields=%s" (describeFields fields))
    let catchAll =
        tryField "withCases" fields
        |> Option.bind tryAsList
        |> Option.bind List.tryHead
        |> Option.bind (fun clause ->
            unionCaseAndFields clause
            |> snd
            |> tryField "resultExpr")
        |> Option.map (lowerExpr env)
    { Expr = HL.Try(lowerExpr env body, [], catchAll); Shape = UnknownValue }

and private lowerLetOrUse env expr =
    let _, fields = unionCaseAndFields expr
    let bindings =
        tryField "bindings" fields
        |> Option.bind tryAsList
        |> Option.orElseWith (fun () -> tryFindProperty "bindings" expr |> Option.bind tryAsList)
        |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
        |> Option.defaultWith (fun () -> failwith "LetOrUse had no binding list")
    let body =
        tryField "body" fields
        |> Option.orElseWith (fun () -> tryFindProperty "body" expr)
        |> Option.defaultWith (fun () ->
            match exprChildFields expr |> List.rev with
            | (_, v) :: _ -> v
            | [] -> failwithf "LetOrUse had no body expression; fields=%s" (describeFields fields))
    let parsedBindings = bindings |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
    let bindPatternValues bindings body =
        List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body
    let envWithPatternBindings env bindings =
        (env, bindings)
        ||> List.fold (fun acc binding ->
            {
                acc with
                    Locals = Set.add binding.Name acc.Locals
                    Values = Map.add binding.Name binding.Shape acc.Values
            })
    let rec lowerBindings env parsed =
        match parsed with
        | [] -> lowerExprWithShape env body
        | b :: rest when not (isFunctionBinding b) ->
            let loweredValue = lowerExprWithShape env b.Body
            let value = { loweredValue with Shape = mergeBindingReturnShape env.Types b loweredValue.Shape }
            let valueId = freshIdent "let_pattern_value"
            let loweredPattern = lowerPatternAgainst env (HL.Var valueId) value.Shape (parsePattern b.HeadPat)
            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
            let env' = envWithPatternBindings env bindings
            let rest = lowerBindings env' rest
            let restBody = bindPatternValues bindings rest.Expr
            let bodyWithTest =
                match loweredPattern.Tests with
                | [] -> restBody
                | tests -> HL.IfRawBool(lowerPatternTest tests, restBody, intLit 0L)
            { rest with Expr = HL.Let([valueId], value.Expr, bodyWithTest) }
        | b :: rest ->
            let fnGroup, rest =
                (b :: rest)
                |> List.splitAt ((b :: rest) |> List.takeWhile isFunctionBinding |> List.length)
            let fnNames = fnGroup |> List.map _.Name |> Set.ofList
            let envWithFunctionNames = { env with Locals = Set.union env.Locals fnNames }
            let inferredParamShapes, inferredReturnShapes =
                if useFcsLocalFunctionShapeInference() then
                    inferLocalFunctionGroupShapes envWithFunctionNames fnGroup rest body
                else
                    Map.empty, Map.empty
            let annotatedReturnShapes =
                fnGroup
                |> List.choose (fun fn ->
                    match bindingReturnShape env.Types fn with
                    | UnknownValue -> None
                    | shape -> Some(fn.Name, shape))
                |> Map.ofList
            let mergeReturnShapes baseShapes inferredShapes =
                (baseShapes, inferredShapes)
                ||> Map.fold (fun acc name shape ->
                    let existing = Map.tryFind name acc |> Option.defaultValue UnknownValue
                    match mergeValueShape existing shape with
                    | UnknownValue -> Map.remove name acc
                    | merged -> Map.add name merged acc)
            let functionReturnShapes =
                mergeReturnShapes annotatedReturnShapes inferredReturnShapes
            if traceFcsLocalFunctionShapeInference() then
                let paramSummary =
                    inferredParamShapes
                    |> Seq.map (fun kv -> sprintf "%s=%A" kv.Key kv.Value)
                    |> String.concat "; "
                let returnSummary =
                    functionReturnShapes
                    |> Seq.map (fun kv -> sprintf "%s=%A" kv.Key kv.Value)
                    |> String.concat "; "
                eprintfn "[fcs-local-shapes] group=%s params={%s} returns={%s}" (String.concat "," (fnGroup |> List.map _.Name)) paramSummary returnSummary
            let inferredParamShapes =
                (inferredParamShapes, fnGroup)
                ||> List.fold (fun acc fn ->
                    let seed =
                        Map.tryFind fn.Name acc
                        |> Option.defaultValue
                            (fn.ParamTypeNames
                             |> List.map (fun typeName -> shapeOfParam env.Types typeName))
                    let numericShapes = inferLocalNumericParamShapes envWithFunctionNames fn seed
                    if numericShapes = seed then
                        acc
                    else
                        Map.add fn.Name numericShapes acc)
            let functionReturnShapes =
                if useFcsLocalFunctionReturnShapeInference() then
                    let numericReturnShapes =
                        fnGroup
                        |> List.choose (fun fn ->
                            let paramSet = Set.ofList fn.Params
                            let paramValues =
                                bindingParamValuesWithBody
                                    env.Types
                                    fn
                                    (Map.tryFind fn.Name inferredParamShapes |> Option.defaultValue [])
                            let fnEnv = {
                                envWithFunctionNames with
                                    Locals = Set.union envWithFunctionNames.Locals paramSet
                                    Values =
                                        env.Values
                                        |> overlayValueShapes functionReturnShapes
                                        |> fun values -> overlayValueShapes values paramValues
                            }
                            let inferred = inferExprShape fnEnv functionReturnShapes fn.Body
                            let shape =
                                match inferred with
                                | UnknownValue -> (lowerExprWithShape fnEnv fn.Body).Shape
                                | shape -> shape
                            match shape with
                            | UnknownValue -> None
                            | shape -> Some(fn.Name, shape))
                        |> Map.ofList
                    mergeReturnShapes functionReturnShapes numericReturnShapes
                else
                    functionReturnShapes
            if traceFcsLocalFunctionShapeInference() then
                let paramSummary =
                    inferredParamShapes
                    |> Seq.map (fun kv -> sprintf "%s=%A" kv.Key kv.Value)
                    |> String.concat "; "
                let returnSummary =
                    functionReturnShapes
                    |> Seq.map (fun kv -> sprintf "%s=%A" kv.Key kv.Value)
                    |> String.concat "; "
                eprintfn "[fcs-local-shapes] final group=%s params={%s} returns={%s}" (String.concat "," (fnGroup |> List.map _.Name)) paramSummary returnSummary
            let envWithFunctions =
                let values =
                    if useFcsLocalFunctionReturnShapeInference() || not (Map.isEmpty annotatedReturnShapes) then
                        (env.Values, functionReturnShapes)
                        ||> Map.fold (fun acc name shape ->
                            match shape with
                            | UnknownValue -> acc
                            | _ -> Map.add name shape acc)
                    else
                        env.Values
                { envWithFunctionNames with Values = values }
            let loweredFunctions =
                fnGroup
                |> List.map (fun fn ->
                    let paramSet = Set.ofList fn.Params
                    let paramValues =
                        bindingParamValuesWithBody
                            env.Types
                            fn
                            (Map.tryFind fn.Name inferredParamShapes |> Option.defaultValue [])
                    let fnEnv = {
                        envWithFunctions with
                            Locals = Set.union envWithFunctions.Locals paramSet
                            Values = Map.fold (fun acc k v -> Map.add k v acc) envWithFunctions.Values paramValues
                    }
                    let loweredBody =
                        if fn.IsMatchLambdaFunction then
                            (lowerMatchLambdaBindingBody fnEnv fn).Expr
                        else
                            tryLowerParserHelperBody fnEnv fn
                            |> Option.map _.Expr
                            |> Option.defaultWith (fun () -> lowerExpr fnEnv fn.Body)
                    sourceIdent fn.Name,
                    fn.Params |> List.map sourceIdent,
                    None,
                    loweredBody)
            let loweredRest = lowerBindings envWithFunctions rest
            { loweredRest with Expr = HL.LetRec(loweredFunctions, loweredRest.Expr) }
    lowerBindings env parsedBindings

and private flattenApplication expr =
    match caseName expr with
    | "Paren"
    | "Typed" -> flattenApplication (firstExprField expr)
    | "App" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let funcExpr =
            tryField "funcExpr" fields
            |> Option.defaultWith (fun () ->
                if exprs.Length >= 2 then exprs.[exprs.Length - 2] else failwith "App had no funcExpr")
        let argExpr =
            tryField "argExpr" fields
            |> Option.defaultWith (fun () ->
                if exprs.Length >= 1 then exprs.[exprs.Length - 1] else failwith "App had no argExpr")
        let f, args = flattenApplication funcExpr
        f, args @ [argExpr]
    | _ -> expr, []

and private expressionName expr =
    let rec go expr =
        match caseName expr with
        | "Paren"
        | "Typed" -> go (firstExprField expr)
        | "TypeApp" ->
            let _, fields = unionCaseAndFields expr
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.bind go
        | _ ->
            collectIdentTexts expr
            |> function
               | [] -> None
               | names -> Some(String.concat "." names)
    go expr

and private inferPatternEnv env shape pat =
    let rec collect shape pat =
        match pat with
        | PatWild
        | PatConst _ -> []
        | PatNamed name when name <> "_" -> [name, shape]
        | PatNamed _ -> []
        | PatTuple elems ->
            let elemShapes =
                match shape with
                | TupleValue shapes when shapes.Length = elems.Length -> shapes
                | _ -> elems |> List.map (fun _ -> UnknownValue)
            List.map2 collect elemShapes elems |> List.concat
        | PatArray elems ->
            elems |> List.collect (collect UnknownValue)
        | PatListEmpty -> []
        | PatListCons(head, tail) ->
            let elemShape =
                match shape with
                | ListValue elemShape -> elemShape
                | _ -> UnknownValue
            collect elemShape head @ collect (ListValue elemShape) tail
        | PatUnion(caseText, args) when caseText = "ValueSome" ->
            args |> List.collect (collect (valueOptionElementShape shape))
        | PatUnion(caseText, args) when caseText = "ValueNone" ->
            args |> List.collect (collect UnknownValue)
        | PatUnion(caseText, args) when Option.isSome (tryChoiceCaseInfo caseText) ->
            let _, caseIndex, arity = tryChoiceCaseInfo caseText |> Option.get
            args |> List.collect (collect (choiceCasePayloadShape shape caseIndex arity))
        | PatUnion(caseText, args) ->
            match tryKnownUnionCaseForPattern env shape (caseSimpleName caseText) args with
            | Some(_, caseShape) ->
                let args = expandPatternTupleArgs caseShape.Fields.Length args
                if args.Length = caseShape.Fields.Length then
                    (args, caseShape.Fields)
                    ||> List.map2 (fun arg field -> collect (shapeOfDeclaredFieldType env.Types field) arg)
                    |> List.concat
                else
                    args |> List.collect (collect UnknownValue)
            | None ->
                args |> List.collect (collect UnknownValue)
        | PatOr alternatives ->
            alternatives
            |> List.tryHead
            |> Option.map (collect shape)
            |> Option.defaultValue []
        | PatAnd parts ->
            parts |> List.collect (collect shape)
    (env, collect shape pat)
    ||> List.fold (fun acc (name, shape) ->
        {
            acc with
                Locals = Set.add name acc.Locals
                Values = Map.add name shape acc.Values
        })

and private inferBindingEnv env (binding: Binding) shape =
    let env' = inferPatternEnv env shape (parsePattern binding.HeadPat)
    if binding.Name <> "_" && not (Map.containsKey binding.Name env'.Values) then
        {
            env' with
                Locals = Set.add binding.Name env'.Locals
                Values = Map.add binding.Name shape env'.Values
        }
    else
        env'

and private inferExprShape env functionReturnShapes expr =
    let numericResult shapes =
        if shapes |> List.exists (fun shape -> shape = RawFloat64Value || shape = FloatValue) then
            if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue
        elif shapes |> List.exists ((=) UnknownValue) then UnknownValue
        else
            let intShapes =
                shapes
                |> List.choose (function | IntValue(width, sign) -> Some(width, sign) | _ -> None)
            match intShapes with
            | [] -> int32Shape
            | (firstWidth, firstSign) :: rest ->
                ((firstWidth, firstSign), rest)
                ||> List.fold (fun (width, sign) (nextWidth, nextSign) ->
                    widenIntWidth width nextWidth, mergeIntSign sign nextSign)
                |> fun (width, sign) -> IntValue(width, sign)
    let inferArgs argExprs =
        argExprs
        |> List.filter (unitConst >> not)
        |> List.map (inferExprShape env functionReturnShapes)
    let inferLetBindings env parsed body =
        let rec loop env parsed =
            match parsed with
            | [] -> inferExprShape env functionReturnShapes body
            | b :: rest when not (isFunctionBinding b) ->
                let valueShape = inferExprShape env functionReturnShapes b.Body
                let env' = inferBindingEnv env b valueShape
                loop env' rest
            | b :: rest ->
                let fnGroup, rest' =
                    (b :: rest)
                    |> List.splitAt ((b :: rest) |> List.takeWhile isFunctionBinding |> List.length)
                let fnNames = fnGroup |> List.map _.Name |> Set.ofList
                let env' = { env with Locals = Set.union env.Locals fnNames }
                loop env' rest'
        loop env parsed
    let rec inferComputationYieldShape env expr =
        match caseName expr with
        | "ComputationExpr" ->
            inferComputationYieldShape env (computationExpressionBody expr)
        | "YieldOrReturn" ->
            inferExprShape env functionReturnShapes (yieldOrReturnExpr expr)
        | "Sequential" ->
            let _, fields = unionCaseAndFields expr
            let exprs = exprChildFields expr |> List.map snd
            let left =
                tryField "expr1" fields
                |> Option.orElseWith (fun () -> exprs |> List.tryItem 0)
            let right =
                tryField "expr2" fields
                |> Option.orElseWith (fun () -> exprs |> List.tryItem 1)
            let leftShape =
                match left with
                | Some left when caseName left = "YieldOrReturn" -> inferComputationYieldShape env left
                | _ -> UnknownValue
            let rightShape =
                right
                |> Option.map (inferComputationYieldShape env)
                |> Option.defaultValue UnknownValue
            mergeValueShape leftShape rightShape
        | "LetOrUse" ->
            let _, fields = unionCaseAndFields expr
            let bindings =
                tryField "bindings" fields
                |> Option.bind tryAsList
                |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                |> Option.defaultValue []
                |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
            let body =
                tryField "body" fields
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
            let rec loop env parsed =
                match parsed with
                | [] ->
                    body
                    |> Option.map (inferComputationYieldShape env)
                    |> Option.defaultValue UnknownValue
                | b :: rest when not (isFunctionBinding b) ->
                    let valueShape = inferExprShape env functionReturnShapes b.Body
                    loop (inferBindingEnv env b valueShape) rest
                | _ :: rest ->
                    loop env rest
            loop env bindings
        | "IfThenElse" ->
            let _, fields = unionCaseAndFields expr
            let exprs = exprChildFields expr |> List.map snd
            let thn =
                tryField "thenExpr" fields
                |> Option.orElseWith (fun () -> exprs |> List.tryItem 1)
            let els =
                match tryField "elseExpr" fields |> Option.bind tryAsOption with
                | Some null -> None
                | Some e -> Some e
                | None -> exprs |> List.tryItem 2
            mergeValueShape
                (thn |> Option.map (inferComputationYieldShape env) |> Option.defaultValue UnknownValue)
                (els |> Option.map (inferComputationYieldShape env) |> Option.defaultValue UnknownValue)
        | "ForEach"
        | "For" ->
            let _, fields = unionCaseAndFields expr
            tryField "bodyExpr" fields
            |> Option.orElseWith (fun () -> tryField "doBody" fields)
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
            |> Option.map (inferComputationYieldShape env)
            |> Option.defaultValue UnknownValue
        | "Paren"
        | "Typed" ->
            inferComputationYieldShape env (firstExprField expr)
        | _ when isComputationEffectOnlyExpr expr ->
            UnknownValue
        | _ when unitConst expr ->
            UnknownValue
        | _ ->
            inferExprShape env functionReturnShapes expr

    match caseName expr with
    | "Const" ->
        let _, fields = unionCaseAndFields expr
        fields
        |> List.tryHead
        |> Option.map snd
        |> Option.map shapeOfConstValue
        |> Option.defaultValue UnknownValue
    | "Null" -> UnknownValue
    | "Ident" ->
        match collectIdentTexts expr with
        | name :: _ ->
            if name = "ValueNone" then
                ValueOptionValue UnknownValue
            elif name = "None" then
                OptionValue UnknownValue
            elif Set.contains name env.Locals then
                Map.tryFind name env.Values
                |> Option.orElseWith (fun () -> Map.tryFind name functionReturnShapes)
                |> Option.defaultValue UnknownValue
            else
                let canonical = resolveAlias env name
                resolveValueShape env canonical
                |> fun shape ->
                    if shape <> UnknownValue then
                        shape
                    else
                        Map.tryFind canonical functionReturnShapes
                        |> Option.orElseWith (fun () -> env.TopValues |> Map.tryFind canonical |> Option.map snd)
                        |> Option.defaultValue UnknownValue
        | [] -> UnknownValue
    | "LongIdent" ->
        let directFieldShape =
            match tryLongIdentParts expr with
            | Some [baseName; fieldName] ->
                tryRecordFieldForBaseWithTypeArgs env baseName fieldName
                |> Option.map (fun (_, typeArgs, field) ->
                    let shape, _, _ = shapeOfField env.Types typeArgs field
                    shape)
            | _ ->
                None
        match directFieldShape with
        | Some shape -> shape
        | None ->
            let names = collectIdentTexts expr
            match names with
            | _ when names |> List.tryLast = Some "None" ->
                OptionValue UnknownValue
            | prefixAndProp when prefixAndProp.Length >= 2 ->
                match prefixAndProp |> List.last with
                | "Length"
                | "Count"
                | "IsEmpty"
                | "IsSome"
                | "IsNone" -> int32Shape
                | "Value" -> UnknownValue
                | prop ->
                    let receiverNames = prefixAndProp |> List.rev |> List.tail |> List.rev
                    match tryLowerPathValue env receiverNames with
                    | Some { Shape = AnonRecordValue fields } ->
                        fields
                        |> List.tryFind (fun (fieldName, _) -> fieldName = prop)
                        |> Option.map snd
                        |> Option.defaultValue UnknownValue
                    | _ ->
                        Map.tryFind prop env.Values
                        |> Option.orElseWith (fun () -> Map.tryFind prop functionReturnShapes)
                        |> Option.defaultValue UnknownValue
            | name :: _ ->
                if Set.contains name env.Locals then
                    Map.tryFind name env.Values
                    |> Option.orElseWith (fun () -> Map.tryFind name functionReturnShapes)
                    |> Option.defaultValue UnknownValue
                else
                    let canonical =
                        let full = qualifiedName names
                        let resolvedFull = resolveAlias env full
                        if resolvedFull <> full then resolvedFull else resolveAlias env name
                    resolveValueShape env canonical
                    |> fun shape ->
                        if shape <> UnknownValue then shape
                        else Map.tryFind canonical functionReturnShapes |> Option.defaultValue UnknownValue
            | [] -> UnknownValue
    | "Paren" ->
        inferExprShape env functionReturnShapes (firstExprField expr)
    | "YieldOrReturn" ->
        inferExprShape env functionReturnShapes (yieldOrReturnExpr expr)
    | "ComputationExpr" ->
        ResizeArrayValue(inferComputationYieldShape env expr)
    | "Typed" ->
        let _, fields = unionCaseAndFields expr
        let annotated =
            tryField "targetType" fields
            |> Option.map typeNameOfSynType
            |> Option.map (shapeOfType env.Types)
            |> Option.defaultValue UnknownValue
        let childShape = inferExprShape env functionReturnShapes (firstExprField expr)
        mergeValueShape annotated childShape
    | "Downcast" ->
        let _, fields = unionCaseAndFields expr
        let annotated =
            tryField "targetType" fields
            |> Option.map typeNameOfSynType
            |> Option.map (shapeOfType env.Types)
            |> Option.defaultValue UnknownValue
        let childShape =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.map (inferExprShape env functionReturnShapes)
            |> Option.defaultValue UnknownValue
        mergeValueShape annotated childShape
    | "Do" ->
        UnknownValue
    | "Tuple" ->
        let _, fields = unionCaseAndFields expr
        let elems =
            synExprsInField "exprs" fields
            |> function
               | [] -> exprChildFields expr |> List.map snd
               | xs -> xs
            |> List.filter (unitConst >> not)
            |> List.map (inferExprShape env functionReturnShapes)
        TupleValue elems
    | "DotIndexedGet" ->
        let _, fields = unionCaseAndFields expr
        let target =
            tryField "objectExpr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        let isRangeIndex =
            synExprsInField "indexArgs" fields
            |> List.tryHead
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryItem 1 |> Option.map snd)
            |> Option.exists (tryIndexRangeBounds env >> Option.isSome)
        match target |> Option.map (inferExprShape env functionReturnShapes), isRangeIndex with
        | Some(ArrayValue elemShape), true
        | Some(ArrayBackedListValue elemShape), true ->
            ArrayValue elemShape
        | Some((MapValue | TypedMapValue _) as mapShape), _ ->
            let _, valueShape = mapKeyValueShapes mapShape
            valueShape
        | Some(DictionaryValue(_, valueShape)), _ -> valueShape
        | Some StringValue, _ -> CharValue
        | Some(ArrayValue elemShape), _
        | Some(ArrayBackedListValue elemShape), _
        | Some(JsArrayValue elemShape), _
        | Some(ResizeArrayValue elemShape), _
        | Some(StackValue elemShape), _
        | Some(ListValue elemShape), _ -> elemShape
        | _ -> UnknownValue
    | "AnonRecd" ->
        let _, fields = unionCaseAndFields expr
        tryField "recordFields" fields
        |> Option.bind tryAsList
        |> Option.defaultValue []
        |> List.map parseAnonRecordExprField
        |> List.map (fun (fieldName, fieldExpr) -> fieldName, inferExprShape env functionReturnShapes fieldExpr)
        |> AnonRecordValue
    | "LetOrUse" ->
        let _, rawFields = unionCaseAndFields expr
        let expr, fields =
            match tryField "Item" rawFields with
            | Some inner when not (isNull inner) && caseName inner = "LetOrUse" ->
                inner, (unionCaseAndFields inner |> snd)
            | _ ->
                expr, rawFields
        let bindings =
            tryField "bindings" fields
            |> Option.bind tryAsList
            |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
            |> Option.defaultValue []
            |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
        let body =
            tryField "body" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
        body
        |> Option.map (inferLetBindings env bindings)
        |> Option.defaultValue UnknownValue
    | "IfThenElse" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let thn =
            tryField "thenExpr" fields
            |> Option.orElseWith (fun () -> exprs |> List.tryItem 1)
        let els =
            match tryField "elseExpr" fields |> Option.bind tryAsOption with
            | Some null -> None
            | Some e -> Some e
            | None -> exprs |> List.tryItem 2
        match thn, els with
        | Some t, Some e ->
            mergeBranchValueShape
                (inferExprShape env functionReturnShapes t)
                (inferExprShape env functionReturnShapes e)
        | Some t, None ->
            mergeBranchValueShape (inferExprShape env functionReturnShapes t) UnknownValue
        | _ -> UnknownValue
    | "Sequential" ->
        let _, fields = unionCaseAndFields expr
        let exprs = exprChildFields expr |> List.map snd
        let b =
            exprs
            |> List.tryLast
            |> Option.orElseWith (fun () -> tryField "expr2" fields)
        b |> Option.map (inferExprShape env functionReturnShapes) |> Option.defaultValue UnknownValue
    | "App" ->
        let funcExpr, argExprs = flattenApplication expr
        let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
        let lastName =
            let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
            if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
        let inferAppliedFunctionShape (fnExpr: obj) (argShapes: ValueShape list) : ValueShape =
            let rec strip (expr: obj) =
                match caseName expr with
                | "Paren"
                | "Typed" -> strip (firstExprField expr)
                | _ -> expr
            let rec collectLambdaParts (expr: obj) =
                let _, fields = unionCaseAndFields expr
                let body =
                    tryField "body" fields
                    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
                    |> Option.defaultWith (fun () -> failwithf "Lambda had no body while inferring shape; fields=%s" (describeFields fields))
                let paramPatterns =
                    tryField "parsedData" fields
                    |> Option.bind optionValue
                    |> Option.bind (tupleItem 0)
                    |> Option.bind tryAsList
                    |> Option.map (List.map parsePattern)
                    |> Option.orElseWith (fun () ->
                        [ "args"; "pats" ]
                        |> List.tryPick (fun name ->
                            tryField name fields
                            |> Option.map immediatePatternChildren)
                        |> Option.map (List.map parsePattern))
                    |> Option.defaultValue []
                let body = strip body
                if caseName body = "Lambda" then
                    let nestedParams, nestedBody = collectLambdaParts body
                    paramPatterns @ nestedParams, nestedBody
                else
                    paramPatterns, body
            let fnExpr = strip fnExpr
            match caseName fnExpr with
            | "Lambda" ->
                let paramPatterns, body = collectLambdaParts fnExpr
                if paramPatterns.Length = argShapes.Length then
                    let envWithArgs =
                        (env, List.zip paramPatterns argShapes)
                        ||> List.fold (fun acc (pat, shape) -> inferPatternEnv acc shape pat)
                    inferExprShape envWithArgs functionReturnShapes body
                else
                    UnknownValue
            | _ ->
                let fnName = expressionName fnExpr |> Option.defaultValue ""
                let fnLastName =
                    let pieces = fnName.Split('.', StringSplitOptions.RemoveEmptyEntries)
                    if pieces.Length = 0 then fnName else pieces.[pieces.Length - 1]
                [ fnName; fnLastName ]
                |> List.map (resolveAlias env)
                |> List.distinct
                |> List.tryPick (fun name ->
                    Map.tryFind name functionReturnShapes
                    |> Option.orElseWith (fun () -> Map.tryFind name env.Values)
                    |> Option.orElseWith (fun () -> knownReturnShapeForName name))
                |> Option.defaultValue UnknownValue
        let argShapes = inferArgs argExprs
        let directReturnShape =
            [ funcName; lastName ]
            |> List.map (resolveAlias env)
            |> List.distinct
            |> List.tryPick (fun name -> Map.tryFind name functionReturnShapes)
            |> Option.orElseWith (fun () -> knownReturnShapeForName (resolveAlias env funcName))
            |> Option.orElseWith (fun () -> knownReturnShapeForName funcName)
            |> Option.orElseWith (fun () -> knownReturnShapeForName (resolveAlias env lastName))
            |> Option.orElseWith (fun () -> knownReturnShapeForName lastName)
        match directReturnShape with
        | Some shape -> shape
        | None ->
            match lastName, argShapes with
            | "Some", [shape] -> OptionValue shape
            | "None", _ -> OptionValue UnknownValue
            | "ValueSome", [shape] -> ValueOptionValue shape
            | "ValueNone", _ -> ValueOptionValue UnknownValue
            | choiceCase, [shape] when Option.isSome (tryChoiceCaseInfo choiceCase) ->
                let _, caseIndex, arity = tryChoiceCaseInfo choiceCase |> Option.get
                ChoiceValue(
                    List.init arity (fun i ->
                        if i = caseIndex - 1 then shape else UnknownValue))
            | "init", [_; _] when funcName = "Array.init" || funcName.EndsWith(".Array.init", StringComparison.Ordinal) ->
                match argExprs |> List.filter (unitConst >> not) with
                | [_lengthExpr; fnExpr] -> ArrayValue(inferAppliedFunctionShape fnExpr [int32Shape])
                | _ -> ArrayValue UnknownValue
            | "tryFind", [_; mapShape] when funcName = "Map.tryFind" || funcName.EndsWith(".Map.tryFind", StringComparison.Ordinal) || isMapShape mapShape ->
                mapTryFindResultShape mapShape
            | "find", [_; mapShape] when funcName = "Map.find" || funcName.EndsWith(".Map.find", StringComparison.Ordinal) || isMapShape mapShape ->
                let _, valueShape = mapKeyValueShapes mapShape
                valueShape
            | "map", [_; sourceShape] when isNamedOptionOp "map" funcName lastName || isFSharpOptionShape sourceShape ->
                OptionValue(inferAppliedFunctionShape (argExprs |> List.filter (unitConst >> not) |> List.head) [optionElementShape sourceShape])
            | "bind", [_; sourceShape] when isNamedOptionOp "bind" funcName lastName || isFSharpOptionShape sourceShape ->
                inferAppliedFunctionShape (argExprs |> List.filter (unitConst >> not) |> List.head) [optionElementShape sourceShape]
            | "defaultValue", [defaultShape; optionShape] when isOptionDefaultValue funcName lastName ->
                mergeValueShape defaultShape (optionElementShape optionShape)
            | "orElse", [fallbackShape; sourceShape] when isNamedOptionOp "orElse" funcName lastName || isFSharpOptionShape sourceShape ->
                mergeValueShape fallbackShape sourceShape
            | "orElseWith", [_; sourceShape] when isNamedOptionOp "orElseWith" funcName lastName || isFSharpOptionShape sourceShape ->
                sourceShape
            | "op_Addition", [a; b] when a = StringValue || b = StringValue -> StringValue
            | "op_Addition", shapes
            | "op_Subtraction", shapes
            | "op_Multiply", shapes
            | "op_Division", shapes
            | "op_Modulus", shapes -> numericResult shapes
            | "op_UnaryNegation", [shape] -> shape
            | "compare", [_; _] -> int32Shape
            | "op_Equality", _
            | "op_Inequality", _
            | "op_LessThan", _
            | "op_LessThanOrEqual", _
            | "op_GreaterThan", _
            | "op_GreaterThanOrEqual", _
            | "op_BooleanAnd", _
            | "op_BooleanOr", _
            | "op_BitwiseAnd", _
            | "op_BitwiseOr", _
            | "op_ExclusiveOr", _
            | "op_LeftShift", _
            | "op_RightShift", _ -> int32Shape
            | "min", [shape]
            | "max", [shape] when isFSharpArrayShape shape || isListShape shape -> arrayElementShape shape
            | "minBy", [_; shape]
            | "maxBy", [_; shape] when isFSharpArrayShape shape || isListShape shape -> arrayElementShape shape
            | "sumBy", [_; shape] when isArrayLikeShape shape || isListShape shape ->
                match argExprs |> List.filter (unitConst >> not) with
                | fnExpr :: _ -> numericAccumulatorShape (inferAppliedFunctionShape fnExpr [arrayElementShape shape])
                | _ -> UnknownValue
            | "sum", [shape] when isArrayLikeShape shape || isListShape shape -> arrayElementShape shape
            | "min", shapes
            | "max", shapes -> numericResult shapes
            | "abs", shapes -> numericResult shapes
            | "sqrt", _ -> if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue
            | "float", _
            | "double", _
            | "single", _
            | "ToDouble", _
            | "ToSingle", _ -> if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue
            | "byte", _
            | "uint8", _
            | "ToByte", _ -> IntValue(W8, Unsigned)
            | "int8", _
            | "sbyte", _
            | "ToSByte", _ -> IntValue(W8, Signed)
            | "int16", _
            | "ToInt16", _ -> IntValue(W16, Signed)
            | "uint16", _
            | "ToUInt16", _ -> IntValue(W16, Unsigned)
            | "uint", _
            | "uint32", _
            | "ToUInt32", _ -> unsignedInt32Shape
            | "uint64", _
            | "ToUInt64", _ -> unsignedInt64Shape
            | "int64", _
            | "ToInt64", _ -> int64Shape
            | "int", _
            | "ToInt32", _
            | "IndexOf", _
            | "LastIndexOf", _ -> int32Shape
            | "Parse", _ ->
                if funcName.Contains("Double", StringComparison.Ordinal)
                   || funcName.Contains("Single", StringComparison.Ordinal)
                   || funcName.Contains("float", StringComparison.OrdinalIgnoreCase) then
                    if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue
                else
                    int32Shape
            | "string", _
            | "ToLower", _
            | "ToLowerInvariant", _
            | "Trim", _
            | "TrimStart", _
            | "TrimEnd", _
            | "Substring", _
            | "Replace", _ -> StringValue
            | "StartsWith", _
            | "EndsWith", _
            | "Contains", _ -> int32Shape
            | "TryParse", _ ->
                let isFloatTryParse =
                    funcName.Contains("Double", StringComparison.Ordinal)
                    || funcName.Contains("Single", StringComparison.Ordinal)
                    || funcName.Contains("float", StringComparison.OrdinalIgnoreCase)
                TupleValue [int32Shape; if isFloatTryParse then (if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue) else int32Shape]
            | "fst", [TupleValue(first :: _)] -> first
            | "snd", [TupleValue(_ :: second :: _)] -> second
            | _ ->
                resolveValueShape env lastName
                |> fun shape ->
                    if shape <> UnknownValue then shape
                    else Map.tryFind lastName functionReturnShapes |> Option.defaultValue UnknownValue
    | "DotGet" ->
        let names = collectIdentTexts expr
        match names |> List.tryLast with
        | Some("Length" | "Count" | "IsEmpty" | "IsSome" | "IsNone") -> int32Shape
        | Some "Value" -> UnknownValue
        | _ ->
            let _, fields = unionCaseAndFields expr
            let target =
                tryField "expr" fields
                |> Option.orElseWith (fun () -> tryField "objectExpr" fields)
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            let prop = names |> List.tryLast
            match target, prop with
            | Some target, Some prop ->
                match inferExprShape env functionReturnShapes target with
                | shape when Option.isSome (recordShapeNameAndArgs shape) ->
                    let recordName, typeArgs = recordShapeNameAndArgs shape |> Option.get
                    tryFindRecordShapeByName env.Types recordName
                    |> Option.bind (fun record ->
                        record.Fields
                        |> List.tryFind (fun field -> field.Name = prop)
                        |> Option.map (fun field ->
                            let shape, _, _ = shapeOfField env.Types typeArgs field
                            shape))
                    |> Option.defaultValue UnknownValue
                | AnonRecordValue fields ->
                    fields
                    |> List.tryFind (fun (fieldName, _) -> fieldName = prop)
                    |> Option.map snd
                    |> Option.defaultValue UnknownValue
                | _ -> UnknownValue
            | _ -> UnknownValue
    | "ArrayOrList" ->
        let _, fields = unionCaseAndFields expr
        let elems =
            synExprsInField "exprs" fields
            |> function
               | [] -> exprChildFields expr |> List.map snd
               | xs -> xs
            |> List.filter (unitConst >> not)
        let elemShape =
            match elems with
            | [single] when Option.isSome (tryIndexRangeBounds env single) -> int32Shape
            | _ ->
                elems
                |> List.map (inferExprShape env functionReturnShapes)
                |> List.fold mergeValueShape UnknownValue
        if arrayOrListIsArray fields then ArrayValue elemShape else ListValue elemShape
    | "ArrayOrListComputed" ->
        let _, fields = unionCaseAndFields expr
        let elemShape =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.map (inferComputationYieldShape env)
            |> Option.defaultValue UnknownValue
        if arrayOrListIsArray fields then ArrayValue elemShape else ListValue elemShape
    | "Match" ->
        let _, fields = unionCaseAndFields expr
        let matchShape =
            tryField "expr" fields
            |> Option.map (inferExprShape env functionReturnShapes)
            |> Option.defaultValue UnknownValue
        tryField "clauses" fields
        |> Option.bind tryAsList
        |> Option.map (fun clauses ->
            clauses
            |> List.choose (fun clause ->
                let _, clauseFields = unionCaseAndFields clause
                let clauseEnv =
                    tryField "pat" clauseFields
                    |> Option.map (parsePattern >> inferPatternEnv env matchShape)
                    |> Option.defaultValue env
                tryField "resultExpr" clauseFields
                |> Option.map (inferExprShape clauseEnv functionReturnShapes))
            |> List.fold mergeValueShape UnknownValue)
        |> Option.defaultValue UnknownValue
    | _ -> UnknownValue

and private collectLocalFunctionCallObservations env targetNames arities functionReturnShapes expr =
    let addDirectCallObservation expr observations =
        match caseName expr with
        | "App" ->
            let funcExpr, argExprs = flattenApplication expr
            let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
            let lastName =
                let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
                if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
            let addFunctionValueObservation (fnExpr: obj) (shapes: ValueShape list) (observations: (string * ValueShape list) list) =
                let fnName = expressionName fnExpr |> Option.defaultValue ""
                let fnLastName =
                    let pieces = fnName.Split('.', StringSplitOptions.RemoveEmptyEntries)
                    if pieces.Length = 0 then fnName else pieces.[pieces.Length - 1]
                match Map.tryFind fnLastName arities with
                | Some arity when Set.contains fnLastName targetNames && shapes.Length = arity ->
                    if traceFcsLocalFunctionShapeInference() then
                        eprintfn "[fcs-local-shapes] call %s via %s args=%A" fnLastName lastName shapes
                    (fnLastName, shapes) :: observations
                | _ ->
                    observations
            let args = argExprs |> List.filter (unitConst >> not)
            let directObservations =
                match Map.tryFind lastName arities with
                | Some arity when Set.contains lastName targetNames ->
                    if args.Length = arity then
                        let shapes = args |> List.map (inferExprShape env functionReturnShapes)
                        if traceFcsLocalFunctionShapeInference() then
                            let argNames =
                                args
                                |> List.map (fun arg -> expressionName arg |> Option.defaultValue (caseName arg))
                            eprintfn "[fcs-local-shapes] call %s argNames=%A args=%A" lastName argNames shapes
                        (lastName, shapes) :: observations
                    else
                        observations
                | _ -> observations
            match args with
            | [fnArg; sourceArg] when isNamedOptionOp "map" funcName lastName || isNamedOptionOp "bind" funcName lastName ->
                let sourceShape = inferExprShape env functionReturnShapes sourceArg
                addFunctionValueObservation fnArg [optionElementShape sourceShape] directObservations
            | [fnArg; sourceArg] when (lastName = "map" || lastName = "bind") && isFSharpOptionShape (inferExprShape env functionReturnShapes sourceArg) ->
                let sourceShape = inferExprShape env functionReturnShapes sourceArg
                addFunctionValueObservation fnArg [optionElementShape sourceShape] directObservations
            | _ ->
                directObservations
        | _ -> observations
    let rec collect env expr =
        let direct = addDirectCallObservation expr []
        match caseName expr with
        | "Match" ->
            let _, fields = unionCaseAndFields expr
            let matchExpr = tryField "expr" fields
            let matchExprObs =
                matchExpr
                |> Option.map (collect env)
                |> Option.defaultValue []
            let matchShape =
                matchExpr
                |> Option.map (inferExprShape env functionReturnShapes)
                |> Option.defaultValue UnknownValue
            let clauseObs =
                tryField "clauses" fields
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.collect (fun clause ->
                    let _, clauseFields = unionCaseAndFields clause
                    let clauseEnv =
                        tryField "pat" clauseFields
                        |> Option.map (parsePattern >> inferPatternEnv env matchShape)
                        |> Option.defaultValue env
                    tryField "resultExpr" clauseFields
                    |> Option.map (collect clauseEnv)
                    |> Option.defaultValue [])
            direct @ matchExprObs @ clauseObs
        | "LetOrUse" ->
            let _, fields = unionCaseAndFields expr
            let bindings =
                tryField "bindings" fields
                |> Option.bind tryAsList
                |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                |> Option.defaultValue []
                |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
            let body =
                tryField "body" fields
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
            let rec collectBindings env parsed acc =
                match parsed with
                | [] ->
                    match body with
                    | Some bodyExpr -> acc @ collect env bodyExpr
                    | None -> acc
                | b :: rest when not (isFunctionBinding b) ->
                    let rhsObs = collect env b.Body
                    let valueShape = inferExprShape env functionReturnShapes b.Body
                    if traceFcsLocalFunctionShapeInference() then
                        eprintfn "[fcs-local-shapes] bind %s case=%s shape=%A" b.Name (caseName b.Body) valueShape
                    let env' = inferBindingEnv env b valueShape
                    collectBindings env' rest (acc @ rhsObs)
                | b :: rest ->
                    let fnGroup, rest' =
                        (b :: rest)
                        |> List.splitAt ((b :: rest) |> List.takeWhile isFunctionBinding |> List.length)
                    let nestedNames = fnGroup |> List.map _.Name |> Set.ofList
                    let env' = { env with Locals = Set.union env.Locals nestedNames }
                    let fnObs =
                        fnGroup
                        |> List.collect (fun fn ->
                            let paramEnv =
                                let values = bindingParamValuesWithBody env.Types fn []
                                {
                                    env' with
                                        Locals = Set.union env'.Locals (Set.ofList fn.Params)
                                        Values = Map.fold (fun acc k v -> Map.add k v acc) env'.Values values
                                }
                            collect paramEnv fn.Body)
                    collectBindings env' rest' (acc @ fnObs)
            direct @ collectBindings env bindings []
        | _ ->
            direct @ (exprChildFields expr |> List.collect (fun (_, child) -> collect env child))
    collect env expr

and private inferLocalFunctionGroupShapes (env: LowerEnv) (fnGroup: Binding list) (rest: Binding list) body =
    let fnNames = fnGroup |> List.map _.Name |> Set.ofList
    let arities = fnGroup |> List.map (fun fn -> fn.Name, fn.Params.Length) |> Map.ofList
    let initialParamShapes: Map<string, ValueShape list> =
        fnGroup
        |> List.map (fun fn ->
            fn.Name,
            fn.Params
            |> List.mapi (fun i _ ->
                fn.ParamTypeNames
                |> List.tryItem i
                |> Option.defaultValue None
                |> shapeOfParam env.Types))
        |> Map.ofList
    let initialReturnShapes: Map<string, ValueShape> =
        fnGroup
        |> List.map (fun fn ->
            let declaredShape = bindingReturnShape env.Types fn
            let scopedShape = Map.tryFind fn.Name env.Values |> Option.defaultValue UnknownValue
            fn.Name, mergeValueShape scopedShape declaredShape)
        |> Map.ofList
    let mergeShapeLists (oldShapes: ValueShape list) (newShapes: ValueShape list) =
        List.map2 mergeValueShape oldShapes newShapes
    let mergeObservation (acc: Map<string, ValueShape list>) (name, shapes: ValueShape list) =
        match Map.tryFind name acc with
        | Some existing when existing.Length = shapes.Length ->
            Map.add name (mergeShapeLists existing shapes) acc
        | Some _ -> acc
        | None -> Map.add name shapes acc
    let addFunctionReturns (env: LowerEnv) (returnShapes: Map<string, ValueShape>) =
        let values =
            (env.Values, returnShapes)
            ||> Map.fold (fun acc name shape ->
                match shape with
                | UnknownValue -> acc
                | _ -> Map.add name shape acc)
        { env with Values = values }
    let bindFunctionParams (env: LowerEnv) (fn: Binding) (paramShapes: ValueShape list) =
        let values = bindingParamValuesWithBody env.Types fn paramShapes
        {
            env with
                Locals = Set.union env.Locals (Set.ofList fn.Params)
                Values = Map.fold (fun acc k v -> Map.add k v acc) env.Values values
        }
    let collectWithShapes (paramShapes: Map<string, ValueShape list>) (returnShapes: Map<string, ValueShape>) =
        let envWithReturns = addFunctionReturns env returnShapes
        let bodyObservations =
            let rec collectRest (env: LowerEnv) (parsed: Binding list) =
                match parsed with
                | [] -> collectLocalFunctionCallObservations env fnNames arities returnShapes body
                | b :: tail when not (isFunctionBinding b) ->
                    let rhsObs = collectLocalFunctionCallObservations env fnNames arities returnShapes b.Body
                    let valueShape = inferExprShape env returnShapes b.Body
                    if traceFcsLocalFunctionShapeInference() then
                        eprintfn "[fcs-local-shapes] bind %s case=%s shape=%A" b.Name (caseName b.Body) valueShape
                    let env' = inferBindingEnv env b valueShape
                    rhsObs @ collectRest env' tail
                | b :: tail ->
                    let nestedGroup, tail' =
                        (b :: tail)
                        |> List.splitAt ((b :: tail) |> List.takeWhile isFunctionBinding |> List.length)
                    let nestedNames = nestedGroup |> List.map _.Name |> Set.ofList
                    collectRest { env with Locals = Set.union env.Locals nestedNames } tail'
            collectRest envWithReturns rest
        let functionObservations =
            fnGroup
            |> List.collect (fun fn ->
                let fnEnv =
                    bindFunctionParams
                        envWithReturns
                        fn
                        (Map.tryFind fn.Name paramShapes |> Option.defaultValue [])
                collectLocalFunctionCallObservations fnEnv fnNames arities returnShapes fn.Body)
        bodyObservations @ functionObservations
    let inferReturns (paramShapes: Map<string, ValueShape list>) (returnShapes: Map<string, ValueShape>) =
        let envWithReturns = addFunctionReturns env returnShapes
        fnGroup
        |> List.fold (fun acc fn ->
            let fnEnv =
                bindFunctionParams
                    envWithReturns
                    fn
                    (Map.tryFind fn.Name paramShapes |> Option.defaultValue [])
            let inferred = inferExprShape fnEnv returnShapes fn.Body
            if traceFcsLocalFunctionShapeInference() && inferred = UnknownValue then
                let _, bodyFields = unionCaseAndFields fn.Body
                eprintfn "[fcs-local-return-shape] fn=%s bodyCase=%s fields=%s range=%s" fn.Name (caseName fn.Body) (describeFields bodyFields) (rangeSummary bodyFields)
            Map.add fn.Name (mergeValueShape (Map.find fn.Name acc) inferred) acc) returnShapes
    let rec iterate count (paramShapes: Map<string, ValueShape list>) (returnShapes: Map<string, ValueShape>) =
        if count = 0 then
            paramShapes, returnShapes
        else
            let returnShapes' = inferReturns paramShapes returnShapes
            let observations: Map<string, ValueShape list> =
                collectWithShapes paramShapes returnShapes'
                |> List.fold mergeObservation Map.empty
            let paramShapes' =
                (paramShapes, observations)
                ||> Map.fold (fun acc name observed ->
                    match Map.tryFind name acc with
                    | Some existing when existing.Length = observed.Length ->
                        Map.add name (mergeShapeLists existing observed) acc
                    | _ -> acc)
            if paramShapes' = paramShapes && returnShapes' = returnShapes then
                paramShapes', returnShapes'
            else
                iterate (count - 1) paramShapes' returnShapes'
    iterate 4 initialParamShapes initialReturnShapes

and private inferTopLevelFunctionParamShapes (types: TypeShapes) (bindings: Binding list) entryName entryArgShapes =
    let functions = bindings |> List.filter isFunctionBinding
    let functionKey (fn: Binding) = fn.Name, fn.Params.Length
    let normalizeShapes (fn: Binding) (shapes: ValueShape list) : ValueShape list =
        fn.Params
        |> List.mapi (fun i _ ->
            shapes
            |> List.tryItem i
            |> Option.defaultValue UnknownValue)
    let mergeShapeLists (oldShapes: ValueShape list) (newShapes: ValueShape list) : ValueShape list =
        List.map2 mergeValueShape oldShapes newShapes
    let mergeParamShape (key: string * int) (shapes: ValueShape list) (acc: Map<string * int, ValueShape list>) =
        match Map.tryFind key acc with
        | Some existing when existing.Length = shapes.Length ->
            Map.add key (mergeShapeLists existing shapes) acc
        | Some _ ->
            acc
        | None ->
            Map.add key shapes acc
    let initialParamShapes =
        (Map.empty, functions)
        ||> List.fold (fun acc fn ->
            let annotated =
                fn.ParamTypeNames
                |> List.map (fun typeName -> shapeOfParam types typeName)
                |> normalizeShapes fn
            let seeded =
                if fn.Name = entryName then
                    mergeShapeLists annotated (normalizeShapes fn entryArgShapes)
                else
                    annotated
            mergeParamShape (functionKey fn) seeded acc)
    let declaredReturnShapes =
        functions
        |> List.choose (fun fn ->
            match bindingReturnShape types fn with
            | UnknownValue -> None
            | shape -> Some(fn.Name, shape))
        |> Map.ofList
    let functionNames = functions |> List.map _.Name |> Set.ofList
    let targetArities =
        functions
        |> List.fold (fun acc fn ->
            let arities = Map.tryFind fn.Name acc |> Option.defaultValue Set.empty
            Map.add fn.Name (Set.add fn.Params.Length arities) acc) Map.empty
    let baseEnv = {
        Constants = types.EnumCases
        TopValues = Map.empty
        Locals = functionNames
        Values = declaredReturnShapes
        FunctionParamShapes = Map.empty
        NameAliases = Map.empty
        Types = types
        ModulePath = []
        OpenedModules = []
    }
    let bindFunctionParams (returnShapes: Map<string, ValueShape>) (paramShapes: Map<string * int, ValueShape list>) (fn: Binding) =
        let values =
            bindingParamValuesWithBody
                types
                fn
                (Map.tryFind (functionKey fn) paramShapes |> Option.defaultValue [])
        {
            baseEnv with
                Locals = Set.union functionNames (Set.ofList fn.Params)
                Values =
                    let valuesWithReturns = overlayValueShapes baseEnv.Values returnShapes
                    overlayValueShapes valuesWithReturns values
                NameAliases = topLevelAliasesForBinding functions fn
                ModulePath = fn.ModulePath
                OpenedModules = fn.OpenedModules
        }
    let rec collectCallObservations (env: LowerEnv) returnShapes expr =
        let direct =
            match caseName expr with
            | "App" ->
                let funcExpr, argExprs = flattenApplication expr
                let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
                let lastName =
                    let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
                    if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
                let args = argExprs |> List.filter (unitConst >> not)
                let target =
                    [ funcName; lastName ]
                    |> List.map (resolveAlias env)
                    |> List.distinct
                    |> List.tryPick (fun name ->
                        Map.tryFind name targetArities
                        |> Option.map (fun arities -> name, arities))
                match target with
                | Some(targetName, arities) when Set.contains args.Length arities ->
                    let shapes = args |> List.map (inferExprShape env returnShapes)
                    if traceFcsLocalFunctionShapeInference() then
                        let argNames =
                            args
                            |> List.map (fun arg -> expressionName arg |> Option.defaultValue (caseName arg))
                        eprintfn "[fcs-top-call-shapes] call %s/%d argNames=%A args=%A" targetName args.Length argNames shapes
                    [((targetName, args.Length), shapes)]
                | _ ->
                    []
            | _ ->
                []
        match caseName expr with
        | "Match" ->
            let _, fields = unionCaseAndFields expr
            let matchExpr = tryField "expr" fields
            let matchExprObs =
                matchExpr
                |> Option.map (collectCallObservations env returnShapes)
                |> Option.defaultValue []
            let matchShape =
                matchExpr
                |> Option.map (inferExprShape env returnShapes)
                |> Option.defaultValue UnknownValue
            let clauseObs =
                tryField "clauses" fields
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.collect (fun clause ->
                    let _, clauseFields = unionCaseAndFields clause
                    let clauseEnv =
                        tryField "pat" clauseFields
                        |> Option.map (parsePattern >> inferPatternEnv env matchShape)
                        |> Option.defaultValue env
                    tryField "resultExpr" clauseFields
                    |> Option.map (collectCallObservations clauseEnv returnShapes)
                    |> Option.defaultValue [])
            direct @ matchExprObs @ clauseObs
        | "LetOrUse" ->
            let _, fields = unionCaseAndFields expr
            let bindings =
                tryField "bindings" fields
                |> Option.bind tryAsList
                |> Option.orElseWith (fun () -> tryFindProperty "bindings" expr |> Option.bind tryAsList)
                |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                |> Option.defaultValue []
                |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
            let body =
                tryField "body" fields
                |> Option.orElseWith (fun () -> tryFindProperty "body" expr)
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
            let rec collectBindings env parsed acc =
                match parsed with
                | [] ->
                    match body with
                    | Some bodyExpr -> acc @ collectCallObservations env returnShapes bodyExpr
                    | None -> acc
                | b :: rest when not (isFunctionBinding b) ->
                    let rhsObs = collectCallObservations env returnShapes b.Body
                    let valueShape = inferExprShape env returnShapes b.Body
                    let env' = inferBindingEnv env b valueShape
                    collectBindings env' rest (acc @ rhsObs)
                | b :: rest ->
                    let fnGroup, rest' =
                        (b :: rest)
                        |> List.splitAt ((b :: rest) |> List.takeWhile isFunctionBinding |> List.length)
                    let nestedNames = fnGroup |> List.map _.Name |> Set.ofList
                    let envWithNestedNames = {
                        env with
                            Locals = Set.union env.Locals nestedNames
                    }
                    let fnObs =
                        fnGroup
                        |> List.collect (fun fn ->
                            let values = bindingParamValuesWithBody types fn []
                            let fnEnv = {
                                envWithNestedNames with
                                    Locals = Set.union envWithNestedNames.Locals (Set.ofList fn.Params)
                                    Values = overlayValueShapes envWithNestedNames.Values values
                            }
                            collectCallObservations fnEnv returnShapes fn.Body)
                    collectBindings envWithNestedNames rest' (acc @ fnObs)
            direct @ collectBindings env bindings []
        | _ ->
            direct @ (exprChildFields expr |> List.collect (fun (_, child) -> collectCallObservations env returnShapes child))
    let inferReturns paramShapes returnShapes =
        (returnShapes, functions)
        ||> List.fold (fun acc fn ->
            let fnEnv = bindFunctionParams acc paramShapes fn
            let inferred = inferExprShape fnEnv acc fn.Body
            let existing = Map.tryFind fn.Name acc |> Option.defaultValue UnknownValue
            match mergeValueShape existing inferred with
            | UnknownValue -> acc
            | merged -> Map.add fn.Name merged acc)
    let inferNumericParamShapes returnShapes paramShapes =
        (paramShapes, functions)
        ||> List.fold (fun acc fn ->
            let key = functionKey fn
            let seed =
                Map.tryFind key acc
                |> Option.defaultValue
                    (fn.ParamTypeNames
                     |> List.map (fun typeName -> shapeOfParam types typeName)
                     |> normalizeShapes fn)
            let envWithReturns = {
                baseEnv with
                    Locals = functionNames
                    Values = overlayValueShapes baseEnv.Values returnShapes
                    NameAliases = topLevelAliasesForBinding functions fn
            }
            let numericShapes = inferLocalNumericParamShapes envWithReturns fn seed
            if numericShapes = seed then
                acc
            else
                Map.add key numericShapes acc)
    let rec iterate count paramShapes returnShapes =
        if count = 0 then
            paramShapes, returnShapes
        else
            let paramShapesWithNumeric = inferNumericParamShapes returnShapes paramShapes
            let returnShapes' = inferReturns paramShapesWithNumeric returnShapes
            let observations =
                functions
                |> List.collect (fun fn ->
                    let fnEnv = bindFunctionParams returnShapes' paramShapesWithNumeric fn
                    collectCallObservations fnEnv returnShapes' fn.Body)
                |> List.fold (fun acc (key, shapes) -> mergeParamShape key shapes acc) Map.empty
            let observedParamShapes =
                (paramShapesWithNumeric, observations)
                ||> Map.fold (fun acc key observed ->
                    match Map.tryFind key acc with
                    | Some existing when existing.Length = observed.Length ->
                        Map.add key (mergeShapeLists existing observed) acc
                    | _ ->
                        acc)
            let paramShapes' = inferNumericParamShapes returnShapes' observedParamShapes
            if paramShapes' = paramShapes && returnShapes' = returnShapes then
                paramShapes', returnShapes'
            else
                iterate (count - 1) paramShapes' returnShapes'
    iterate 4 initialParamShapes declaredReturnShapes

and private inferLocalNumericParamShapes (env: LowerEnv) (fn: Binding) (seedShapes: ValueShape list) =
    if not (useFcsLocalNumericParamShapes()) then
        seedShapes
    else
        let paramSet = Set.ofList fn.Params
        let normalizeShapes shapes =
            fn.Params
            |> List.mapi (fun i _ ->
                shapes
                |> List.tryItem i
                |> Option.defaultValue UnknownValue)
        let shapeMap shapes =
            (Map.empty, List.zip fn.Params (normalizeShapes shapes))
            ||> List.fold (fun acc (name, shape) -> Map.add name shape acc)
        let envForShapes shapes =
            let paramShapes = shapeMap shapes
            {
                env with
                    Locals = Set.union env.Locals paramSet
                    Values = Map.fold (fun acc k v -> Map.add k v acc) env.Values paramShapes
            }
        let mergeAt index shape shapes =
            shapes
            |> List.mapi (fun i existing ->
                if i = index then mergeValueShape existing shape else existing)
        let markIntParam name inferredShape shapes =
            match fn.Params |> List.tryFindIndex ((=) name) with
            | Some index ->
                match shapes |> List.tryItem index |> Option.defaultValue UnknownValue with
                | UnknownValue -> mergeAt index inferredShape shapes
                | IntValue _
                | CharValue -> shapes
                | _ -> shapes
            | None -> shapes
        let markFloatParam name shapes =
            match fn.Params |> List.tryFindIndex ((=) name) with
            | Some index ->
                match shapes |> List.tryItem index |> Option.defaultValue UnknownValue with
                | UnknownValue -> mergeAt index (if useFcsRawFloatIntrinsics() then RawFloat64Value else FloatValue) shapes
                | FloatValue
                | RawFloat64Value -> shapes
                | _ -> shapes
            | None -> shapes
        let lastName funcExpr =
            let funcName = expressionName funcExpr |> Option.defaultValue ""
            let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
            if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
        let isNumericFloatConstrainedCall name =
            match name with
            | "op_Addition"
            | "op_Subtraction"
            | "op_Multiply"
            | "op_Division"
            | "op_Modulus"
            | "op_LessThan"
            | "op_LessThanOrEqual"
            | "op_GreaterThan"
            | "op_GreaterThanOrEqual"
            | "min"
            | "max" -> true
            | _ -> false
        let rec numericParamNamesInExpr expr =
            match caseName expr with
            | "Ident"
            | "LongIdent" ->
                collectIdentTexts expr
                |> function
                   | [name] when Set.contains name paramSet -> [name]
                   | _ -> []
            | "Paren"
            | "Typed" ->
                numericParamNamesInExpr (firstExprField expr)
            | "App" ->
                let funcExpr, argExprs = flattenApplication expr
                if isNumericFloatConstrainedCall (lastName funcExpr) then
                    argExprs
                    |> List.filter (unitConst >> not)
                    |> List.collect numericParamNamesInExpr
                else
                    []
            | _ -> []
        let rec collect env shapes expr =
            let collectChildren env shapes =
                exprChildFields expr
                |> List.fold (fun acc (_, child) -> collect env acc child) shapes
            match caseName expr with
            | "App" ->
                let funcExpr, argExprs = flattenApplication expr
                let args = argExprs |> List.filter (unitConst >> not)
                let argShapes = args |> List.map (inferExprShape env Map.empty)
                let shapes' =
                    if isNumericFloatConstrainedCall (lastName funcExpr)
                       && (argShapes |> List.exists isFloatShape) then
                        (shapes, List.zip args argShapes)
                        ||> List.fold (fun acc (arg, shape) ->
                            match shape with
                            | UnknownValue ->
                                (acc, numericParamNamesInExpr arg)
                                ||> List.fold (fun acc name -> markFloatParam name acc)
                            | _ -> acc)
                    elif isNumericFloatConstrainedCall (lastName funcExpr)
                         && (argShapes |> List.exists (fun shape -> isIntShape shape || shape = CharValue)) then
                        let inferredIntShape = numericIntConstraintShape argShapes
                        (shapes, List.zip args argShapes)
                        ||> List.fold (fun acc (arg, shape) ->
                            match shape with
                            | UnknownValue ->
                                (acc, numericParamNamesInExpr arg)
                                ||> List.fold (fun acc name -> markIntParam name inferredIntShape acc)
                            | _ -> acc)
                    else
                        shapes
                args |> List.fold (collect env) shapes'
            | "LetOrUse" ->
                let _, fields = unionCaseAndFields expr
                let bindings =
                    tryField "bindings" fields
                    |> Option.bind tryAsList
                    |> Option.orElseWith (fun () -> tryFindProperty "bindings" expr |> Option.bind tryAsList)
                    |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                    |> Option.defaultValue []
                    |> List.map (parseBinding >> qualifyBindingTypeNamesForEnv env)
                let body =
                    tryField "body" fields
                    |> Option.orElseWith (fun () -> tryFindProperty "body" expr)
                    |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
                let rec collectBindings env shapes parsed =
                    match parsed with
                    | [] ->
                        match body with
                        | Some bodyExpr -> collect env shapes bodyExpr
                        | None -> shapes
                    | binding :: rest when not (isFunctionBinding binding) ->
                        let shapesAfterRhs = collect env shapes binding.Body
                        let envWithLatestParams = envForShapes shapesAfterRhs
                        let valueShape = inferExprShape envWithLatestParams Map.empty binding.Body
                        let env' = inferBindingEnv envWithLatestParams binding valueShape
                        collectBindings env' shapesAfterRhs rest
                    | binding :: rest ->
                        let nestedGroup, rest' =
                            (binding :: rest)
                            |> List.splitAt ((binding :: rest) |> List.takeWhile isFunctionBinding |> List.length)
                        let nestedNames = nestedGroup |> List.map _.Name |> Set.ofList
                        collectBindings { env with Locals = Set.union env.Locals nestedNames } shapes rest'
                collectBindings env shapes bindings
            | _ ->
                collectChildren env shapes
        let rec iterate count shapes =
            if count = 0 then
                shapes
            else
                let normalized = normalizeShapes shapes
                let envWithParams = envForShapes normalized
                let shapes' = collect envWithParams normalized fn.Body
                if shapes' = normalized then shapes'
                else iterate (count - 1) shapes'
        let result = iterate 4 seedShapes
        if traceFcsLocalFunctionShapeInference() && result <> normalizeShapes seedShapes then
            eprintfn "[fcs-local-numeric-shapes] fn=%s seed=%A result=%A" fn.Name (normalizeShapes seedShapes) result
        result

and private prioritizedUnionCaseCandidates env (funcName: string) caseName =
    let candidates = knownUnionCaseCandidates env caseName
    let pieces =
        funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
    let qualified =
        match pieces |> List.rev with
        | actualCase :: revQualifier when actualCase = caseName && not (List.isEmpty revQualifier) ->
            let qualifier = revQualifier |> List.rev |> qualifiedName
            let simpleQualifier = simpleTypeName qualifier
            candidates
            |> List.filter (fun (unionShape, _) ->
                unionShape.Name = qualifier
                || unionShape.Name.EndsWith("." + qualifier, StringComparison.Ordinal)
                || simpleTypeName unionShape.Name = simpleQualifier)
        | _ ->
            []
    if List.isEmpty qualified then candidates else qualified

and private resolveUnionCaseForArgExprs env funcName caseName argExprs =
    let candidates = prioritizedUnionCaseCandidates env funcName caseName
    let expandedCandidates =
        candidates
        |> List.map (fun (unionShape, caseShape) ->
            let expanded = expandTupledArgs caseShape.Fields.Length argExprs
            let valueCount = expanded |> List.filter (unitConst >> not) |> List.length
            unionShape, caseShape, expanded, valueCount)
    expandedCandidates
    |> List.tryFind (fun (_, caseShape, _, valueCount) -> valueCount = caseShape.Fields.Length)
    |> Option.orElseWith (fun () -> expandedCandidates |> List.tryHead)

and private resolveUnionCaseForArgValues env funcName caseName (argValues: LoweredExpr list) =
    prioritizedUnionCaseCandidates env funcName caseName
    |> List.tryFind (fun (_, caseShape) -> argValues.Length = caseShape.Fields.Length)
    |> Option.orElseWith (fun () -> prioritizedUnionCaseCandidates env funcName caseName |> List.tryHead)

and private tryUnionConstruction (env: LowerEnv) expr : (UnionShape * UnionCaseShape * obj list) option =
    let funcExpr, argExprs = flattenApplication expr
    let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    if Map.containsKey lastName env.Types.UnionCases then
        resolveUnionCaseForArgExprs env funcName lastName argExprs
        |> Option.map (fun (unionShape, caseShape, expandedArgs, _) -> unionShape, caseShape, expandedArgs)
    else
        None

and private arrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "arr_len_smi" [arrayExpr])

and private fsharpArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_array_len_smi" [arrayExpr])

and private fsharpByteArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_byte_array_len_smi" [arrayExpr])

and private arrayGetRaw arrayExpr indexExpr =
    call "arr_get_index" [arrayExpr; indexExpr]

and private fsharpArrayGetRaw elemShape arrayExpr indexExpr =
    let builtin =
        if isFSharpByteArrayElementShape elemShape then
            "fsharp_byte_array_get_u8_raw"
        elif aggregateSlotIsGcRoot elemShape then
            "fsharp_array_get_index"
        else
            "fsharp_array_get_index_raw"
    call builtin [arrayExpr; indexExpr]

and private arrayLengthForShape shape arrayExpr =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape when isFSharpByteArrayElementShape elemShape ->
        fsharpByteArrayLengthRaw arrayExpr
    | _ ->
        if isFSharpArrayShape shape then
            fsharpArrayLengthRaw arrayExpr
        else
            arrayLengthRaw arrayExpr

and private arrayGetForShape shape arrayExpr indexExpr =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape ->
        fsharpArrayGetRaw elemShape arrayExpr indexExpr
        |> aggregateSlotLoadExprForShape elemShape
    | ResizeArrayValue elemShape
    | HashSetValue elemShape
    | StackValue elemShape ->
        jsArrayLoadValue elemShape (arrayGetRaw arrayExpr indexExpr)
    | _ ->
        arrayGetRaw arrayExpr indexExpr

and private lowerArrayTryHeadValue (source: LoweredExpr) =
    let sourceId = freshIdent "array_tryhead_source"
    let sourceValue = HL.Var sourceId
    let elemShape = arrayElementShape source.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [arrayLengthForShape source.Shape sourceValue; intLit 0L]),
                    lowerOptionSomeValue { Expr = arrayGetForShape source.Shape sourceValue (intLit 0L); Shape = elemShape },
                    lowerOptionNone ()))
        Shape = OptionValue elemShape
    }

and private lowerListTryHeadValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_tryhead_source"
    let sourceValue = HL.Var sourceId
    let elemShape = arrayElementShape source.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    listIsConsRaw sourceValue,
                    lowerOptionSomeValue {
                        Expr = aggregateSlotLoadExprForShape elemShape (listHeadUnchecked sourceValue)
                        Shape = elemShape
                    },
                    lowerOptionNone ()))
        Shape = OptionValue elemShape
    }

and private fsharpPackedFieldGet value index =
    if useFSharpFastPackedFieldBuiltins() then
        call "fsharp_private_immutable_field_get_unchecked" [value; intLit index]
    else
        arrayGetRaw value (intLit index)

and private fsharpPackedFieldGetSmi value index =
    if useFSharpFastPackedFieldBuiltins() then
        call "fsharp_private_immutable_field_get_smi" [value; intLit index]
    else
        arrayGetRaw value (intLit index)

and private arraySetRaw arrayExpr indexExpr valueExpr =
    call "arr_set" [arrayExpr; tagForHiddenSlot "int64" indexExpr; valueExpr]

and private fsharpArraySetRaw arrayExpr indexExpr valueExpr =
    call "fsharp_array_set" [arrayExpr; tagForHiddenSlot "int64" indexExpr; valueExpr]

and private fsharpArraySetValueForShape elemShape arrayExpr indexExpr (value: LoweredExpr) =
    if isFSharpByteArrayElementShape elemShape then
        call "fsharp_byte_array_set_u8" [arrayExpr; indexExpr; byteArrayElementExpr value]
    else
        let stored =
            match elemShape, value.Shape with
            | _, RawFloat64Value -> boxRawFloat64Bits value.Expr
            | RawFloat64Value, FloatValue -> value.Expr
            | RawFloat64Value, _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape value.Shape value.Expr)
            | _ -> value.Expr
        fsharpArraySetRaw arrayExpr indexExpr stored

and private fsharpArraySetRawForShape elemShape arrayExpr indexExpr valueExpr =
    if isFSharpByteArrayElementShape elemShape then
        call "fsharp_byte_array_set_u8" [arrayExpr; indexExpr; byteArrayValueExpr valueExpr]
    elif elemShape = RawFloat64Value then
        fsharpArraySetRaw arrayExpr indexExpr (boxRawFloat64Bits valueExpr)
    else
        fsharpArraySetRaw arrayExpr indexExpr valueExpr

and private arrayPush (arrayExpr: HL.Expr) (valueExpr: HL.Expr) =
    emitIgnored (call "method_arr_push" [arrayExpr; valueExpr]) (intLit 0L)

and private jsArrayStoreValue elemShape valueExpr =
    match elemShape with
    | RawFloat64Value ->
        boxRawFloat64Bits valueExpr
    | IntValue(width, sign) ->
        let raw = coerceIntExpr W64 valueExpr (IntValue(width, sign))
        HL.Op(IOr W64, [HL.Op(IShl W64, [raw; intLit 3L]); intLit Js.IR.Types.Tag.Smi])
    | CharValue ->
        HL.Op(IOr W64, [HL.Op(IShl W64, [coerceIntExpr W64 valueExpr CharValue; intLit 3L]); intLit Js.IR.Types.Tag.Smi])
    | _ ->
        valueExpr

and private jsArrayLoadValue elemShape valueExpr =
    match elemShape with
    | RawFloat64Value ->
        taggedNumberToRawFloat64BitsExpr valueExpr
    | IntValue(width, sign) ->
        let shifted =
            match sign with
            | Signed -> HL.Op(IShr W64, [valueExpr; intLit 3L])
            | Unsigned -> HL.Op(IShrU W64, [valueExpr; intLit 3L])
        coerceIntExpr width shifted (IntValue(W64, sign))
    | CharValue ->
        coerceIntExpr W32 (HL.Op(IShrU W64, [valueExpr; intLit 3L])) (IntValue(W64, Unsigned))
    | _ ->
        valueExpr

and private arrayPushValue elemShape arrayExpr valueExpr =
    arrayPush arrayExpr (jsArrayStoreValue elemShape valueExpr)

and private isCompactPrivateUnion unionName =
    // Ordinary F# DUs are private compiler values and should not use the shared
    // DOM hidden-slot object model.
    true

and private compactUnionTag value =
    if useFSharpFastPackedFieldBuiltins() then
        call "fsharp_private_union_tag" [value]
    elif useFSharpImmediateNullaryUnions() then
        call "fsharp_union_tag" [value]
    else
        fsharpPackedFieldGetSmi value 0L

and private compactUnionField value index =
    fsharpPackedFieldGet value (int64 index + 1L)

and private unionTagValue unionName (unionShape: UnionShape) value =
    if isCompactPrivateUnion unionName then
        compactUnionTag value
    else
        hiddenSlotGet value unionShape.TagSlot

and private unionTagEquals unionName (unionShape: UnionShape) value tag =
    HL.Op(ICmp(W64, Eq), [unionTagValue unionName unionShape value; intLit (smi tag)])

and private privateUnionCaseTest (unionShape: UnionShape) (caseShape: UnionCaseShape) value =
    if isCompactPrivateUnion unionShape.Name
       && useFcsPrivateUnionCaseTests()
       && List.isEmpty caseShape.Fields
       && useFSharpImmediateNullaryUnions() then
        HL.Op(ICmp(W64, Eq), [value; intLit (smi caseShape.Tag)])
    else
        unionTagEquals unionShape.Name unionShape value caseShape.Tag

and private privateOptionSomeTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 1L)])

and private privateOptionNoneTest value =
    if useFcsPrivateUnionCaseTests() && useFSharpImmediateNullaryUnions() then
        HL.Op(ICmp(W64, Eq), [value; intLit (smi 0L)])
    else
        HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 0L)])

and private eqExpr (left: LoweredExpr) (right: LoweredExpr) =
    match left.Shape, right.Shape with
    | OptionValue leftElem, OptionValue rightElem ->
        let leftValue = { Expr = aggregateSlotLoadExprForShape leftElem (lowerOptionGetValue left.Expr); Shape = leftElem }
        let rightValue = { Expr = aggregateSlotLoadExprForShape rightElem (lowerOptionGetValue right.Expr); Shape = rightElem }
        HL.IfRawBool(
            privateOptionSomeTest left.Expr,
            HL.IfRawBool(privateOptionSomeTest right.Expr, eqExpr leftValue rightValue, intLit 0L),
            HL.IfRawBool(privateOptionSomeTest right.Expr, intLit 0L, intLit 1L))
    | StringValue, StringValue ->
        match tryStringLiteral left.Expr, tryStringLiteral right.Expr with
        | Some leftLiteral, Some rightLiteral ->
            if leftLiteral = rightLiteral then intLit 1L else intLit 0L
        | Some literal, None ->
            match tryStringToLowerInput right.Expr with
            | Some source when useFSharpStringEqLowerLiteralBuiltin() ->
                stringEqLowerLiteralExpr source literal
            | _ when shouldUseStringEqLiteralBuiltin literal ->
                call (fSharpStringEqLiteralBuiltinName()) (stringLiteralBuiltinArgs right.Expr literal)
            | _ ->
                HL.Op(ICmp(W64, Eq), [call "str_eq" [left.Expr; right.Expr]; intLit 5L])
        | None, Some literal ->
            match tryStringToLowerInput left.Expr with
            | Some source when useFSharpStringEqLowerLiteralBuiltin() ->
                stringEqLowerLiteralExpr source literal
            | _ when shouldUseStringEqLiteralBuiltin literal ->
                call (fSharpStringEqLiteralBuiltinName()) (stringLiteralBuiltinArgs left.Expr literal)
            | _ ->
                HL.Op(ICmp(W64, Eq), [call "str_eq" [left.Expr; right.Expr]; intLit 5L])
        | _ ->
            HL.Op(ICmp(W64, Eq), [call "str_eq" [left.Expr; right.Expr]; intLit 5L])
    | StringValue, _
    | _, StringValue ->
        HL.Op(ICmp(W64, Eq), [call "str_eq" [left.Expr; right.Expr]; intLit 5L])
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let rec compareFields index =
            if index >= leftElems.Length then
                intLit 1L
            else
                let leftField =
                    { Expr = aggregateSlotLoadExprForShape leftElems.[index] (fsharpPackedFieldGet left.Expr (int64 index))
                      Shape = leftElems.[index] }
                let rightField =
                    { Expr = aggregateSlotLoadExprForShape rightElems.[index] (fsharpPackedFieldGet right.Expr (int64 index))
                      Shape = rightElems.[index] }
                HL.IfRawBool(eqExpr leftField rightField, compareFields (index + 1), intLit 0L)
        compareFields 0
        | _ when anyFloatShape [left; right] ->
            if useFcsRawFloatIntrinsics() then
                let leftId = freshIdent "raw_float_eq_left"
                let rightId = freshIdent "raw_float_eq_right"
                HL.Let(
                    [leftId],
                    toRawFloat64Value left,
                    HL.Let(
                        [rightId],
                        toRawFloat64Value right,
                        rawFloatCompareBool 4L (HL.Var leftId) (HL.Var rightId)))
            else
                call "fsharp_float_compare_raw" [intLit 4L; toFloatValue left; toFloatValue right]
    | UnionValue unionName, _
    | _, UnionValue unionName ->
        if isCompactPrivateUnion unionName then
            HL.Op(ICmp(W64, Eq), [compactUnionTag left.Expr; compactUnionTag right.Expr])
        else
            let tagSlot = DomSchema.unionTagSlot unionName
            HL.Op(ICmp(W64, Eq), [hiddenSlotGet left.Expr tagSlot; hiddenSlotGet right.Expr tagSlot])
    | IntValue _, IntValue _ ->
        let shape = integerOperationShape [left; right]
        let width = intShapeWidth shape |> Option.defaultValue W64
        HL.Op(opWithIntShape shape (ICmp(width, Eq)), integerOperands width [left; right])
    | _ ->
        HL.Op(ICmp(W64, Eq), [left.Expr; right.Expr])

and private neqExpr left right =
    HL.Op(ICmp(W64, Eq), [eqExpr left right; intLit 0L])

and private lowerTupleGet index value =
    {
        Expr = fsharpPackedFieldGet value index
        Shape = UnknownValue
    }

and private tupleExprElements expr =
    let rec unwrap e =
        match caseName e with
        | "Paren"
        | "Typed" -> unwrap (firstExprField e)
        | _ -> e
    let e = unwrap expr
    if caseName e = "Tuple" then
        let _, fields = unionCaseAndFields e
        synExprsInField "exprs" fields
        |> function
           | [] -> exprChildFields e |> List.map snd
           | xs -> xs
        |> List.filter (unitConst >> not)
    else
        []

and private expandTupledArgs expectedCount argExprs =
    match argExprs with
    | [single] when expectedCount <> 1 ->
        match tupleExprElements single with
        | elems when elems.Length = expectedCount -> elems
        | _ -> argExprs
    | _ -> argExprs

and private listNilValue =
    intLit 0L

and private listConsRaw head tail =
    fsharpListCons head tail

and private listConsWithHeadShape head tail headShape =
    fsharpListConsWithMask
        (aggregateSlotExprForShape headShape head)
        tail
        (aggregateSlotIsGcRoot headShape)

and private listHeadRaw listValue =
    if useFSharpFastListFields() then
        call "fsharp_list_head" [listValue]
    else
        arrayGetRaw listValue (intLit 0L)

and private listTailRaw listValue =
    if useFSharpFastListFields() then
        call "fsharp_list_tail" [listValue]
    else
        arrayGetRaw listValue (intLit 1L)

and private listHeadUnchecked listValue =
    fsharpPackedFieldGet listValue 0L

and private listTailUnchecked listValue =
    fsharpPackedFieldGet listValue 1L

and private lowerListItemValue listValue indexValue =
    let sourceId = freshIdent "list_item_source"
    let curId = freshIdent "list_item_cur"
    let indexId = freshIdent "list_item_index"
    let rec tailAt index cur =
        if index <= 0L then
            cur
        else
            tailAt (index - 1L) (listTailRaw cur)
    let fromSource =
        match indexValue with
        | HL.Lit(HL.LInt index) when index >= 0L ->
            listHeadRaw (tailAt index (HL.Var sourceId))
        | _ ->
            let cur = HL.Var curId
            let index = HL.Var indexId
            HL.Let(
                [indexId],
                indexValue,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Gt), [index; intLit 0L]))
                            (HL.Seq(
                                HL.Set(curId, listTailRaw cur),
                                HL.Set(indexId, HL.Op(ISub W64, [index; intLit 1L])))),
                        listHeadRaw cur)))
    HL.Let([sourceId], listValue, fromSource)

and private listIsEmptyRaw listValue =
    HL.Op(ICmp(W64, Eq), [listValue; listNilValue])

and private listIsConsRaw listValue =
    HL.Op(ICmp(W64, Ne), [listValue; listNilValue])

and private lowerListFromValues (values: LoweredExpr list) =
    List.foldBack (fun head tail -> listConsWithHeadShape head.Expr tail head.Shape) values listNilValue

and private lowerListLengthValue listValue =
    let sourceId = freshIdent "list_len_source"
    let curId = freshIdent "list_len_cur"
    let lenId = freshIdent "list_len"
    let cur = HL.Var curId
    HL.Let(
        [sourceId],
        listValue,
        HL.Let(
            [curId],
            HL.Var sourceId,
            HL.Let(
                [lenId],
                intLit 0L,
                HL.Seq(
                    HL.whileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(
                            HL.Set(lenId, HL.Op(IAdd W64, [HL.Var lenId; intLit 1L])),
                            HL.Set(curId, listTailUnchecked cur))),
                    HL.Var lenId))))

and private lowerListToArrayValue elemShape listValue =
    let sourceId = freshIdent "list_to_array_source"
    let curId = freshIdent "list_to_array_cur"
    let lenId = freshIdent "list_to_array_len"
    let iId = freshIdent "list_to_array_i"
    let resultId = freshIdent "list_to_array_result"
    let cur = HL.Var curId
    HL.Let(
        [sourceId],
        listValue,
        HL.Let(
            [curId],
            HL.Var sourceId,
            HL.Let(
                [lenId],
                lowerListLengthValue (HL.Var sourceId),
                HL.Let(
                    [resultId],
                    fsharpFixedArrayAlloc elemShape (HL.Var lenId),
                    HL.Let(
                        [iId],
                        intLit 0L,
                        HL.Seq(
                            HL.whileLoop
                                (listIsConsRaw cur)
                                (HL.Seq(
                                    emitIgnored
                                        (fsharpArraySetRawForShape elemShape (HL.Var resultId) (HL.Var iId) (listHeadUnchecked cur))
                                        (HL.Set(iId, HL.Op(IAdd W64, [HL.Var iId; intLit 1L]))),
                                    HL.Set(curId, listTailUnchecked cur))),
                            HL.Var resultId))))))

and private lowerArrayCopyValue (arrayValue: LoweredExpr) =
    let sourceId = freshIdent "array_copy_source"
    let lenId = freshIdent "array_copy_len"
    let iId = freshIdent "array_copy_i"
    let resultId = freshIdent "array_copy_result"
    let i = HL.Var iId
    let elemShape = arrayElementShape arrayValue.Shape
    HL.Let(
        [sourceId],
        arrayValue.Expr,
        HL.Let(
            [lenId],
            arrayLengthForShape arrayValue.Shape (HL.Var sourceId),
            HL.Let(
                [resultId],
                fsharpFixedArrayAlloc elemShape (HL.Var lenId),
                HL.Let(
                    [iId],
                    intLit 0L,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpArraySetRawForShape elemShape (HL.Var resultId) i (arrayGetForShape arrayValue.Shape (HL.Var sourceId) i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and private lowerArrayBlitValue (source: LoweredExpr) sourceIndex (target: LoweredExpr) targetIndex count =
    let sourceId = freshIdent "array_blit_source"
    let targetId = freshIdent "array_blit_target"
    let sourceIndexId = freshIdent "array_blit_source_i0"
    let targetIndexId = freshIdent "array_blit_target_i0"
    let countId = freshIdent "array_blit_count"
    let iId = freshIdent "array_blit_i"
    let sourceValue = HL.Var sourceId
    let targetValue = HL.Var targetId
    let sourceStart = HL.Var sourceIndexId
    let targetStart = HL.Var targetIndexId
    let countValue = HL.Var countId
    let i = HL.Var iId
    let copyAt offset =
        let sourceOffset = HL.Op(IAdd W64, [sourceStart; offset])
        let targetOffset = HL.Op(IAdd W64, [targetStart; offset])
        fsharpArraySetRawForShape (arrayElementShape target.Shape) targetValue targetOffset (arrayGetForShape source.Shape sourceValue sourceOffset)
    let forwardCopy =
        HL.Let(
            [iId],
            intLit 0L,
            HL.whileLoop
                (HL.Op(ICmp(W64, Lt), [i; countValue]))
                (HL.Seq(copyAt i, HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))))
    let backwardCopy =
        HL.Let(
            [iId],
            HL.Op(ISub W64, [countValue; intLit 1L]),
            HL.whileLoop
                (HL.Op(ICmp(W64, Ge), [i; intLit 0L]))
                (HL.Seq(copyAt i, HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])))))
    HL.Let(
        [sourceId],
        source.Expr,
        HL.Let(
            [targetId],
            target.Expr,
            HL.Let(
                [sourceIndexId],
                sourceIndex,
                HL.Let(
                    [targetIndexId],
                    targetIndex,
                    HL.Let(
                        [countId],
                        count,
                        HL.Seq(
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Gt), [targetStart; sourceStart]),
                                backwardCopy,
                                forwardCopy),
                            intLit 0L))))))

and private lowerDistinctValue (source: LoweredExpr) =
    let elemShape = arrayElementShape source.Shape
    let sourceShape = ArrayValue elemShape
    let sourceId = freshIdent "distinct_source"
    let lenId = freshIdent "distinct_len"
    let indexId = freshIdent "distinct_i"
    let resultId = freshIdent "distinct_result"
    let itemId = freshIdent "distinct_item"
    let sourceValue = HL.Var sourceId
    let resultValue = HL.Var resultId
    let i = HL.Var indexId
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let contains = lowerArrayContainsValue (ResizeArrayValue elemShape) resultValue item
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToArrayValue source,
                HL.Let(
                    [lenId],
                    arrayLengthForShape sourceShape sourceValue,
                    HL.Let(
                        [resultId],
                        fsharpResizeArrayNew (),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(itemId, arrayGetForShape sourceShape sourceValue i),
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    contains.Expr,
                                                    intLit 0L,
                                                    arrayPushValue elemShape resultValue (HL.Var itemId)),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    resultValue))))))
        Shape = ResizeArrayValue elemShape
    }

and private lowerArrayAppendValue (left: LoweredExpr) (right: LoweredExpr) =
    let leftId = freshIdent "array_append_left"
    let rightId = freshIdent "array_append_right"
    let leftLenId = freshIdent "array_append_left_len"
    let rightLenId = freshIdent "array_append_right_len"
    let iId = freshIdent "array_append_i"
    let resultId = freshIdent "array_append_result"
    let leftValue = HL.Var leftId
    let rightValue = HL.Var rightId
    let leftLen = HL.Var leftLenId
    let i = HL.Var iId
    let result = HL.Var resultId
    let elemShape = mergeValueShape (arrayElementShape left.Shape) (arrayElementShape right.Shape)
    let resultShape = ArrayValue elemShape
    let copyLeft =
        HL.Seq(
            fsharpArraySetRawForShape elemShape result i (arrayGetForShape left.Shape leftValue i),
            HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))
    let copyRight =
        let rightIndex = HL.Op(ISub W64, [i; leftLen])
        HL.Seq(
            fsharpArraySetRawForShape elemShape result i (arrayGetForShape right.Shape rightValue rightIndex),
            HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))
    {
        Expr =
            HL.Let(
                [leftId],
                lowerToArrayValue left,
                HL.Let(
                    [rightId],
                    lowerToArrayValue right,
                    HL.Let(
                        [leftLenId],
                        arrayLengthForShape left.Shape leftValue,
                        HL.Let(
                            [rightLenId],
                            arrayLengthForShape right.Shape rightValue,
                            HL.Let(
                                [resultId],
                                fsharpFixedArrayAlloc elemShape (HL.Op(IAdd W64, [leftLen; HL.Var rightLenId])),
                                HL.Let(
                                    [iId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.whileLoop
                                            (HL.Op(ICmp(W64, Lt), [i; leftLen]))
                                            copyLeft,
                                        HL.Seq(
                                            HL.whileLoop
                                                (HL.Op(ICmp(W64, Lt), [i; HL.Op(IAdd W64, [leftLen; HL.Var rightLenId])]))
                                                copyRight,
                                            result))))))))
        Shape = resultShape
    }

and private lowerResizeArrayAddRangeValue elemShape (receiver: LoweredExpr) (source: LoweredExpr) =
    let receiverId = freshIdent "resize_array_addrange_receiver"
    let sourceId = freshIdent "resize_array_addrange_source"
    let lenId = freshIdent "resize_array_addrange_len"
    let iId = freshIdent "resize_array_addrange_i"
    let sourceShape = ArrayValue(arrayElementShape source.Shape)
    let i = HL.Var iId
    {
        Expr =
            HL.Let(
                [receiverId],
                receiver.Expr,
                HL.Let(
                    [sourceId],
                    lowerToArrayValue source,
                    HL.Let(
                        [lenId],
                        arrayLengthForShape sourceShape (HL.Var sourceId),
                        HL.Let(
                            [iId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                    (HL.Seq(
                                        arrayPushValue
                                            elemShape
                                            (HL.Var receiverId)
                                            (arrayGetForShape sourceShape (HL.Var sourceId) i),
                                        HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                                intLit 0L)))))
        Shape = int32Shape
    }

and private lowerArrayConcatValue (source: LoweredExpr) =
    let outerShape = ArrayValue(arrayElementShape source.Shape)
    let innerShape = arrayElementShape outerShape
    let elemShape = arrayElementShape innerShape
    let sourceId = freshIdent "array_concat_source"
    let outerLenId = freshIdent "array_concat_outer_len"
    let outerIId = freshIdent "array_concat_outer_i"
    let totalLenId = freshIdent "array_concat_total_len"
    let innerId = freshIdent "array_concat_inner"
    let innerLenId = freshIdent "array_concat_inner_len"
    let resultId = freshIdent "array_concat_result"
    let resultIId = freshIdent "array_concat_result_i"
    let copyIId = freshIdent "array_concat_copy_i"
    let sourceValue = HL.Var sourceId
    let outerI = HL.Var outerIId
    let innerValue = HL.Var innerId
    let innerLen = HL.Var innerLenId
    let copyI = HL.Var copyIId
    let result = HL.Var resultId
    let resultI = HL.Var resultIId
    let getInner index =
        arrayGetForShape outerShape sourceValue index
    let countSegment =
        HL.Let(
            [innerId],
            getInner outerI,
            HL.Seq(
                HL.Set(totalLenId, HL.Op(IAdd W64, [HL.Var totalLenId; arrayLengthForShape innerShape innerValue])),
                HL.Set(outerIId, HL.Op(IAdd W64, [outerI; intLit 1L]))))
    let copySegment =
        HL.Let(
            [innerId],
            getInner outerI,
            HL.Let(
                [innerLenId],
                arrayLengthForShape innerShape innerValue,
                HL.Let(
                    [copyIId],
                    intLit 0L,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [copyI; innerLen]))
                            (HL.Seq(
                                fsharpArraySetRawForShape elemShape result resultI (arrayGetForShape innerShape innerValue copyI),
                                HL.Seq(
                                    HL.Set(resultIId, HL.Op(IAdd W64, [resultI; intLit 1L])),
                                    HL.Set(copyIId, HL.Op(IAdd W64, [copyI; intLit 1L]))))),
                        HL.Set(outerIId, HL.Op(IAdd W64, [outerI; intLit 1L]))))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToArrayValue source,
                HL.Let(
                    [outerLenId],
                    arrayLengthForShape outerShape sourceValue,
                    HL.Let(
                        [outerIId],
                        intLit 0L,
                        HL.Let(
                            [totalLenId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (HL.Op(ICmp(W64, Lt), [outerI; HL.Var outerLenId]))
                                    countSegment,
                                HL.Let(
                                    [resultId],
                                    fsharpFixedArrayAlloc elemShape (HL.Var totalLenId),
                                    HL.Let(
                                        [resultIId],
                                        intLit 0L,
                                        HL.Seq(
                                            HL.Set(outerIId, intLit 0L),
                                            HL.Seq(
                                                HL.whileLoop
                                                    (HL.Op(ICmp(W64, Lt), [outerI; HL.Var outerLenId]))
                                                    copySegment,
                                                result)))))))))
        Shape = ArrayValue elemShape
    }

and private lowerArraySliceValue (arrayValue: LoweredExpr) startIndex endIndex =
    let sourceId = freshIdent "array_slice_source"
    let lenId = freshIdent "array_slice_len"
    let startId = freshIdent "array_slice_start"
    let rawEndId = freshIdent "array_slice_raw_end"
    let endId = freshIdent "array_slice_end"
    let countId = freshIdent "array_slice_count"
    let iId = freshIdent "array_slice_i"
    let resultId = freshIdent "array_slice_result"
    let source = HL.Var sourceId
    let len = HL.Var lenId
    let startValue = HL.Var startId
    let rawEnd = HL.Var rawEndId
    let endValue = HL.Var endId
    let count = HL.Var countId
    let i = HL.Var iId
    let result = HL.Var resultId
    let elemShape = arrayElementShape arrayValue.Shape
    let effectiveEnd =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [rawEnd; intLit Int64.MaxValue]),
            HL.Op(ISub W64, [len; intLit 1L]),
            rawEnd)
    let countExpr =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Lt), [endValue; startValue]),
            intLit 0L,
            HL.Op(IAdd W64, [HL.Op(ISub W64, [endValue; startValue]); intLit 1L]))
    {
        Expr =
            HL.Let(
                [sourceId],
                arrayValue.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape arrayValue.Shape source,
                    HL.Let(
                        [startId],
                        startIndex,
                        HL.Let(
                            [rawEndId],
                            endIndex,
                            HL.Let(
                                [endId],
                                effectiveEnd,
                                HL.Let(
                                    [countId],
                                    countExpr,
                                    HL.Let(
                                        [resultId],
                                        fsharpFixedArrayAlloc elemShape count,
                                        HL.Let(
                                            [iId],
                                            intLit 0L,
                                            HL.Seq(
                                                HL.whileLoop
                                                    (HL.Op(ICmp(W64, Lt), [i; count]))
                                                    (HL.Seq(
                                                        fsharpArraySetRawForShape
                                                            elemShape
                                                            result
                                                            i
                                                            (arrayGetForShape arrayValue.Shape source (HL.Op(IAdd W64, [startValue; i]))),
                                                        HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                                                result)))))))))
        Shape = ArrayValue elemShape
    }

and private lowerArraySortValue (arrayValue: LoweredExpr) =
    let resultId = freshIdent "array_sort_result"
    let lenId = freshIdent "array_sort_len"
    let iId = freshIdent "array_sort_i"
    let jId = freshIdent "array_sort_j"
    let scanningId = freshIdent "array_sort_scanning"
    let keyId = freshIdent "array_sort_key"
    let jValueId = freshIdent "array_sort_j_value"
    let result = HL.Var resultId
    let i = HL.Var iId
    let j = HL.Var jId
    let scanning = HL.Var scanningId
    let key = HL.Var keyId
    let jValue = HL.Var jValueId
    let elemShape = arrayElementShape arrayValue.Shape
    let get index = arrayGetForShape (ArrayValue elemShape) result index
    let set index value =
        fsharpArraySetRawForShape elemShape result index value
    let innerBody =
        HL.Let(
            [jValueId],
            get j,
            HL.IfRawBool(
                HL.Op(ICmp(W64, Gt), [jValue; key]),
                HL.Seq(
                    set (HL.Op(IAdd W64, [j; intLit 1L])) jValue,
                    HL.Set(jId, HL.Op(ISub W64, [j; intLit 1L]))),
                HL.Set(scanningId, intLit 0L)))
    let outerBody =
        HL.Seq(
            HL.Set(keyId, get i),
            HL.Seq(
                HL.Set(jId, HL.Op(ISub W64, [i; intLit 1L])),
                HL.Seq(
                    HL.Set(scanningId, intLit 1L),
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [j; intLit 0L]); scanning]))
                            innerBody,
                        HL.Seq(
                            set (HL.Op(IAdd W64, [j; intLit 1L])) key,
                            HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))))))
    {
        Expr =
            HL.Let(
                [resultId],
                lowerArrayCopyValue arrayValue,
                HL.Let(
                    [lenId],
                    arrayLengthForShape (ArrayValue elemShape) result,
                    HL.Let(
                        [iId],
                        intLit 1L,
                        HL.Let(
                            [jId],
                            intLit 0L,
                            HL.Let(
                                [scanningId],
                                intLit 0L,
                                HL.Let(
                                    [keyId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.whileLoop
                                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                            outerBody,
                                        result)))))))
        Shape = ArrayValue elemShape
    }

and private lowerListSortByValue env fnExpr (source: LoweredExpr) : LoweredExpr =
    let arrayId = freshIdent "list_sortby_array"
    let lenId = freshIdent "list_sortby_len"
    let iId = freshIdent "list_sortby_i"
    let jId = freshIdent "list_sortby_j"
    let scanningId = freshIdent "list_sortby_scanning"
    let keyValueId = freshIdent "list_sortby_key_value"
    let keyId = freshIdent "list_sortby_key"
    let jValueId = freshIdent "list_sortby_j_value"
    let jKeyId = freshIdent "list_sortby_j_key"
    let arrayValue = HL.Var arrayId
    let i = HL.Var iId
    let j = HL.Var jId
    let scanning = HL.Var scanningId
    let keyValue = HL.Var keyValueId
    let key = HL.Var keyId
    let jValue = HL.Var jValueId
    let jKey = HL.Var jKeyId
    let elemShape = arrayElementShape source.Shape
    let arrayShape = ArrayValue elemShape
    let get index = arrayGetForShape arrayShape arrayValue index
    let set index value = fsharpArraySetRawForShape elemShape arrayValue index value
    let keyOf expr : LoweredExpr =
        lowerApplyFunctionExpr env fnExpr [({ Expr = expr; Shape = elemShape } : LoweredExpr)]
    let keyExpr: LoweredExpr = keyOf keyValue
    let jKeyExpr: LoweredExpr = keyOf jValue
    let keyShape = mergeValueShape keyExpr.Shape jKeyExpr.Shape
    let keyValueForCompare: LoweredExpr = { Expr = key; Shape = keyShape }
    let jKeyValueForCompare: LoweredExpr = { Expr = jKey; Shape = keyShape }
    let innerBody =
        HL.Seq(
            HL.Set(jValueId, get j),
            HL.Seq(
                HL.Set(jKeyId, jKeyExpr.Expr),
                HL.IfRawBool(
                    (numericCompare (ICmp(W64, Gt)) 2L [jKeyValueForCompare; keyValueForCompare]).Expr,
                    HL.Seq(
                        set (HL.Op(IAdd W64, [j; intLit 1L])) jValue,
                        HL.Set(jId, HL.Op(ISub W64, [j; intLit 1L]))),
                    HL.Set(scanningId, intLit 0L))))
    let outerBody =
        HL.Seq(
            HL.Set(keyValueId, get i),
            HL.Seq(
                HL.Set(keyId, keyExpr.Expr),
                HL.Seq(
                    HL.Set(jId, HL.Op(ISub W64, [i; intLit 1L])),
                    HL.Seq(
                        HL.Set(scanningId, intLit 1L),
                        HL.Seq(
                            HL.whileLoop
                                (HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [j; intLit 0L]); scanning]))
                                innerBody,
                            HL.Seq(
                                set (HL.Op(IAdd W64, [j; intLit 1L])) keyValue,
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L]))))))))
    {
        Expr =
            HL.Let(
                [arrayId],
                lowerToArrayValue source,
                HL.Let(
                    [lenId],
                    arrayLengthForShape arrayShape arrayValue,
                    HL.Let(
                        [iId],
                        intLit 1L,
                            HL.Let(
                                [jId],
                                intLit 0L,
                                HL.Let(
                                    [scanningId],
                                    intLit 0L,
                                    HL.Let(
                                        [keyValueId],
                                        intLit 0L,
                                        HL.Let(
                                            [keyId],
                                            intLit 0L,
                                            HL.Let(
                                                [jValueId],
                                                intLit 0L,
                                                HL.Let(
                                                    [jKeyId],
                                                    intLit 0L,
                                                    HL.Seq(
                                                        HL.whileLoop
                                                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                                            outerBody,
                                                        lowerArrayToListValue { Expr = arrayValue; Shape = arrayShape }))))))))))
        Shape = ListValue elemShape
    }

and private lowerCollectionSortWithArrayValue env compareExpr (source: LoweredExpr) returnArray =
    let arrayId = freshIdent "collection_sortwith_array"
    let lenId = freshIdent "collection_sortwith_len"
    let iId = freshIdent "collection_sortwith_i"
    let jId = freshIdent "collection_sortwith_j"
    let scanningId = freshIdent "collection_sortwith_scanning"
    let keyValueId = freshIdent "collection_sortwith_key_value"
    let jValueId = freshIdent "collection_sortwith_j_value"
    let compareId = freshIdent "collection_sortwith_compare"
    let arrayValue = HL.Var arrayId
    let i = HL.Var iId
    let j = HL.Var jId
    let scanning = HL.Var scanningId
    let keyValue = HL.Var keyValueId
    let jValue = HL.Var jValueId
    let elemShape = arrayElementShape source.Shape
    let arrayShape = ArrayValue elemShape
    let get index = arrayGetForShape arrayShape arrayValue index
    let set index value = fsharpArraySetRawForShape elemShape arrayValue index value
    let comparison =
        lowerApplyFunctionExpr
            env
            compareExpr
            [
                { Expr = jValue; Shape = elemShape }
                { Expr = keyValue; Shape = elemShape }
            ]
    let comparisonRaw = coerceIntExpr W64 (HL.Var compareId) comparison.Shape
    let innerBody =
        HL.Seq(
            HL.Set(jValueId, get j),
            HL.Let(
                [compareId],
                comparison.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [comparisonRaw; intLit 0L]),
                    HL.Seq(
                        set (HL.Op(IAdd W64, [j; intLit 1L])) jValue,
                        HL.Set(jId, HL.Op(ISub W64, [j; intLit 1L]))),
                    HL.Set(scanningId, intLit 0L))))
    let outerBody =
        HL.Seq(
            HL.Set(keyValueId, get i),
            HL.Seq(
                HL.Set(jId, HL.Op(ISub W64, [i; intLit 1L])),
                HL.Seq(
                    HL.Set(scanningId, intLit 1L),
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [j; intLit 0L]); scanning]))
                            innerBody,
                        HL.Seq(
                            set (HL.Op(IAdd W64, [j; intLit 1L])) keyValue,
                            HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))))))
    {
        Expr =
            HL.Let(
                [arrayId],
                lowerToArrayValue source,
                HL.Let(
                    [lenId],
                    arrayLengthForShape arrayShape arrayValue,
                    HL.Let(
                        [iId],
                        intLit 1L,
                        HL.Let(
                            [jId],
                            intLit 0L,
                            HL.Let(
                                [scanningId],
                                intLit 0L,
                                HL.Let(
                                    [keyValueId],
                                    intLit 0L,
                                    HL.Let(
                                        [jValueId],
                                        intLit 0L,
                                        HL.Seq(
                                            HL.whileLoop
                                                (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                                outerBody,
                                            if returnArray then
                                                arrayValue
                                            else
                                                lowerArrayToListValue { Expr = arrayValue; Shape = arrayShape }))))))))
        Shape = if returnArray then arrayShape else ListValue elemShape
    }

and private lowerCollectionSortWithValue env compareExpr (source: LoweredExpr) : LoweredExpr =
    lowerCollectionSortWithArrayValue env compareExpr source (isFSharpArrayShape source.Shape)

and private lowerCollectionSortWith env compareExpr sourceExpr =
    lowerCollectionSortWithValue env compareExpr (lowerExprWithShape env sourceExpr)

and private lowerArrayToListValue (arrayValue: LoweredExpr) =
    let sourceId = freshIdent "array_to_list_source"
    let lenId = freshIdent "array_to_list_len"
    let iId = freshIdent "array_to_list_i"
    let resultId = freshIdent "array_to_list_result"
    let i = HL.Var iId
    HL.Let(
        [sourceId],
        arrayValue.Expr,
        HL.Let(
            [lenId],
            arrayLengthForShape arrayValue.Shape (HL.Var sourceId),
            HL.Let(
                [iId],
                HL.Op(ISub W64, [HL.Var lenId; intLit 1L]),
                HL.Let(
                    [resultId],
                    listNilValue,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Ge), [i; intLit 0L]))
                            (HL.Seq(
                                HL.Set(resultId, listConsWithHeadShape (arrayGetForShape arrayValue.Shape (HL.Var sourceId) i) (HL.Var resultId) (arrayElementShape arrayValue.Shape)),
                                HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and private stringCharCodeAtValue sourceExpr indexExpr =
    let builtin =
        if useFSharpUncheckedStringBuiltins() then
            "fsharp_string_char_code_at_unchecked"
        elif useFSharpFastStringBuiltins() then
            "fsharp_string_char_code_at"
        else
            "js_string_char_code_at"
    call builtin [sourceExpr; indexExpr]

and private lowerStringHeadValue (value: LoweredExpr) =
    stringCharCodeAtValue value.Expr (intLit 0L)

and private lowerStringTryHeadValue (source: LoweredExpr) =
    let sourceId = freshIdent "string_tryhead_source"
    let sourceValue = HL.Var sourceId
    let headValue =
        { Expr = stringCharCodeAtValue sourceValue (intLit 0L); Shape = CharValue }
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [lowerLengthValue { source with Expr = sourceValue; Shape = StringValue }; intLit 0L]),
                    lowerOptionSomeValue headValue,
                    lowerOptionNone ()))
        Shape = OptionValue CharValue
    }

and private lowerStringToListValue (value: LoweredExpr) =
    let sourceId = freshIdent "string_to_list_source"
    let lenId = freshIdent "string_to_list_len"
    let iId = freshIdent "string_to_list_i"
    let resultId = freshIdent "string_to_list_result"
    let source = HL.Var sourceId
    let i = HL.Var iId
    HL.Let(
        [sourceId],
        value.Expr,
        HL.Let(
            [lenId],
            lowerLengthValue { value with Expr = source; Shape = StringValue },
            HL.Let(
                [iId],
                HL.Op(ISub W64, [HL.Var lenId; intLit 1L]),
                HL.Let(
                    [resultId],
                    listNilValue,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Ge), [i; intLit 0L]))
                            (HL.Seq(
                                HL.Set(resultId, listConsWithHeadShape (stringCharCodeAtValue source i) (HL.Var resultId) CharValue),
                                HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and private lowerStringToArrayValue (value: LoweredExpr) =
    let sourceId = freshIdent "string_to_array_source"
    let lenId = freshIdent "string_to_array_len"
    let iId = freshIdent "string_to_array_i"
    let resultId = freshIdent "string_to_array_result"
    let source = HL.Var sourceId
    let i = HL.Var iId
    HL.Let(
        [sourceId],
        value.Expr,
        HL.Let(
            [lenId],
            lowerLengthValue { value with Expr = source; Shape = StringValue },
            HL.Let(
                [resultId],
                fsharpFixedArrayAlloc CharValue (HL.Var lenId),
                HL.Let(
                    [iId],
                    intLit 0L,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpArraySetRaw (HL.Var resultId) i (stringCharCodeAtValue source i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and private lowerCharArrayToStringValue (value: LoweredExpr) =
    let sourceId = freshIdent "char_array_to_string_source"
    let lenId = freshIdent "char_array_to_string_len"
    let iId = freshIdent "char_array_to_string_i"
    let resultId = freshIdent "char_array_to_string_result"
    let arrayShape = ArrayValue(arrayElementShape value.Shape)
    let source = HL.Var sourceId
    let i = HL.Var iId
    let appendChar =
        let current = arrayGetForShape arrayShape source i
        HL.Seq(
            HL.Set(
                resultId,
                call "str_concat" [
                    HL.Var resultId
                    call "str_fromCharCode" [dwTaggedInt current]
                ]),
            HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))
    HL.Let(
        [sourceId],
        lowerToArrayValue value,
        HL.Let(
            [lenId],
            arrayLengthForShape arrayShape source,
            HL.Let(
                [resultId],
                stringLit "",
                HL.Let(
                    [iId],
                    intLit 0L,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            appendChar,
                        HL.Var resultId)))))

and private lowerToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ArrayValue _ -> value.Expr
    | JsArrayValue _ -> value.Expr
    | StringValue -> lowerStringToArrayValue value
    | ResizeArrayValue _ -> lowerArrayCopyValue value
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | _ -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr

and private lowerToListValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _
    | MapValue
    | TypedMapValue _ -> value.Expr
    | StringValue -> lowerStringToListValue value
    | ArrayBackedListValue _ -> lowerArrayToListValue value
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _ -> lowerArrayToListValue value
    | _ -> lowerArrayToListValue { value with Shape = JsArrayValue UnknownValue }

and private lowerSeqToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr
    | StringValue -> lowerStringToArrayValue value
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | ResizeArrayValue _ -> lowerArrayCopyValue value
    | _ -> value.Expr

and private lowerLengthValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> lowerListLengthValue value.Expr
    | StringValue ->
        let builtin =
            if useFSharpUncheckedStringBuiltins() then
                "fsharp_string_length_unchecked_value"
            elif useFSharpFastStringBuiltins() then
                "fsharp_string_length_value"
            else
                "js_string_length_value"
        call builtin [value.Expr]
    | ArrayValue _
    | JsArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _ -> arrayLengthForShape value.Shape value.Expr
    | DictionaryValue _
    | HashSetValue _
    | StackValue _ -> arrayLengthRaw value.Expr
    | _ -> untagFromHiddenSlot "int64" (call "runtime_length" [value.Expr])

and private lowerIsEmptyValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _
    | MapValue
    | TypedMapValue _ -> listIsEmptyRaw value.Expr
    | StringValue -> HL.Op(ICmp(W64, Eq), [lowerLengthValue value; intLit 0L])
    | ArrayValue _
    | JsArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _ -> HL.Op(ICmp(W64, Eq), [arrayLengthForShape value.Shape value.Expr; intLit 0L])
    | DictionaryValue _
    | HashSetValue _
    | StackValue _ -> HL.Op(ICmp(W64, Eq), [arrayLengthRaw value.Expr; intLit 0L])
    | _ -> HL.Op(ICmp(W64, Eq), [arrayLengthRaw value.Expr; intLit 0L])

and private lowerStringIsNullOrEmptyValue (value: LoweredExpr) =
    let valueId = freshIdent "string_is_null_or_empty"
    let valueExpr = HL.Var valueId
    HL.Let(
        [valueId],
        value.Expr,
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [valueExpr; dwJsNullLit]),
            intLit 1L,
            HL.Op(ICmp(W64, Eq), [lowerLengthValue { value with Expr = valueExpr; Shape = StringValue }; intLit 0L])))

and private lowerArrayToListConversionValue (source: LoweredExpr) =
    match source.Shape with
    | ArrayValue elemShape ->
        { Expr = source.Expr; Shape = ArrayBackedListValue elemShape }
    | _ ->
        { Expr = lowerToListValue source; Shape = ListValue(arrayElementShape source.Shape) }

and private lowerListCons env argExprs =
    let consShape (head: LoweredExpr) (tail: LoweredExpr) =
        let elemShape =
            match tail.Shape with
            | ListValue tailElem -> mergeValueShape head.Shape tailElem
            | _ -> head.Shape
        { Expr = listConsWithHeadShape head.Expr tail.Expr head.Shape; Shape = ListValue elemShape }
    match argExprs with
    | [tupleArg] ->
        match tupleExprElements tupleArg with
        | [headExpr; tailExpr] ->
            let head = lowerExprWithShape env headExpr
            let tail = lowerExprWithShape env tailExpr
            consShape head tail
        | _ ->
            failwith "op_ColonColon expected tuple argument with head and tail"
    | [headExpr; tailExpr] ->
        let head = lowerExprWithShape env headExpr
        let tail = lowerExprWithShape env tailExpr
        consShape head tail
    | _ ->
        failwithf "op_ColonColon expected two values, got %d" argExprs.Length

and private lowerListRevValue listValue =
    let sourceId = freshIdent "list_rev_source"
    let curId = freshIdent "list_rev_cur"
    let resultId = freshIdent "list_rev_result"
    let cur = HL.Var curId
    HL.Let(
        [sourceId],
        listValue,
        HL.Let(
            [curId],
            HL.Var sourceId,
            HL.Let(
                [resultId],
                listNilValue,
                HL.Seq(
                    HL.whileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(
                            HL.Set(resultId, listConsRaw (listHeadUnchecked cur) (HL.Var resultId)),
                            HL.Set(curId, listTailUnchecked cur))),
                    HL.Var resultId))))

and private lowerListAppendValues (left: LoweredExpr) (right: LoweredExpr) =
    let leftId = freshIdent "list_append_left"
    let rightId = freshIdent "list_append_right"
    let curId = freshIdent "list_append_cur"
    let resultId = freshIdent "list_append_result"
    let cur = HL.Var curId
    let listAppendOperand (value: LoweredExpr) =
        match value.Shape with
        | ArrayValue _
        | JsArrayValue _
        | ArrayBackedListValue _
        | ResizeArrayValue _ -> lowerArrayToListValue value
        | _ -> value.Expr
    let leftElemShape = arrayElementShape left.Shape
    let elemShape = mergeValueShape leftElemShape (arrayElementShape right.Shape)
    {
        Expr =
            HL.Let(
                [leftId],
                listAppendOperand left,
                HL.Let(
                    [rightId],
                    listAppendOperand right,
                    HL.Let(
                        [curId],
                        lowerListRevValue (HL.Var leftId),
                        HL.Let(
                            [resultId],
                            HL.Var rightId,
                            HL.Seq(
                                HL.whileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(resultId, listConsWithHeadShape (listHeadUnchecked cur) (HL.Var resultId) leftElemShape),
                                        HL.Set(curId, listTailUnchecked cur))),
                                HL.Var resultId)))))
        Shape = ListValue elemShape
    }

and private lowerListTakeValue (count: LoweredExpr) (source: LoweredExpr) =
    let countId = freshIdent "list_take_count"
    let sourceId = freshIdent "list_take_source"
    let curId = freshIdent "list_take_cur"
    let remainingId = freshIdent "list_take_remaining"
    let resultId = freshIdent "list_take_result"
    let cur = HL.Var curId
    let remaining = HL.Var remainingId
    let elemShape = arrayElementShape source.Shape
    {
        Expr =
            HL.Let(
                [countId],
                count.Expr,
                HL.Let(
                    [sourceId],
                    lowerToListValue source,
                    HL.Let(
                        [curId],
                        HL.Var sourceId,
                        HL.Let(
                            [remainingId],
                            HL.Var countId,
                            HL.Let(
                                [resultId],
                                listNilValue,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [
                                            HL.Op(ICmp(W64, Gt), [remaining; intLit 0L])
                                            listIsConsRaw cur
                                        ]))
                                        (HL.Seq(
                                            HL.Set(resultId, listConsWithHeadShape (listHeadUnchecked cur) (HL.Var resultId) elemShape),
                                            HL.Seq(
                                                HL.Set(curId, listTailUnchecked cur),
                                                HL.Set(remainingId, HL.Op(ISub W64, [remaining; intLit 1L]))))),
                                    lowerListRevValue (HL.Var resultId)))))))
        Shape = ListValue elemShape
    }

and private lowerStringConcatValue (sep: LoweredExpr) (source: LoweredExpr) =
    let sepId = freshIdent "string_concat_sep"
    let sourceId = freshIdent "string_concat_source"
    let curId = freshIdent "string_concat_cur"
    let lenId = freshIdent "string_concat_len"
    let indexId = freshIdent "string_concat_index"
    let resultId = freshIdent "string_concat_result"
    let firstId = freshIdent "string_concat_first"
    let result = HL.Var resultId
    let first = HL.Var firstId
    let elemShape = arrayElementShape source.Shape
    let appendPart value =
        let partId = freshIdent "string_concat_part"
        let part = HL.Var partId
        let withSeparator = call "str_concat" [result; call "str_concat" [HL.Var sepId; part]]
        HL.Let(
            [partId],
            fsharpStringOfValue { Expr = value; Shape = elemShape },
            HL.IfRawBool(
                first,
                HL.Seq(HL.Set(resultId, part), HL.Set(firstId, intLit 0L)),
                HL.Set(resultId, withSeparator)))
    let finishWith body =
        HL.Let(
            [sepId],
            fsharpStringOfValue sep,
            HL.Let(
                [resultId],
                stringLit "",
                HL.Let(
                    [firstId],
                    intLit 1L,
                    HL.Seq(body, result))))
    let expr =
        match source.Shape with
        | ListValue _ ->
            let cur = HL.Var curId
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    finishWith
                        (HL.whileLoop
                            (listIsConsRaw cur)
                            (HL.Seq(
                                appendPart (listHeadUnchecked cur),
                                HL.Set(curId, listTailUnchecked cur))))))
        | ArrayValue _
        | JsArrayValue _
        | ResizeArrayValue _
        | ArrayBackedListValue _ ->
            let index = HL.Var indexId
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape (HL.Var sourceId),
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        finishWith
                            (HL.whileLoop
                                (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                (HL.Seq(
                                    appendPart (arrayGetForShape source.Shape (HL.Var sourceId) index),
                                    HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))))
        | _ ->
            HL.Let(
                [sepId],
                fsharpStringOfValue sep,
                call "method_arr_join" [lowerToArrayValue source; HL.Var sepId])
    { Expr = expr; Shape = StringValue }

and private lowerStringSplitCharsValue (receiver: LoweredExpr) (separatorCodes: int64 list) removeEmpty =
    let sourceId = freshIdent "string_split_source"
    let lenId = freshIdent "string_split_len"
    let indexId = freshIdent "string_split_index"
    let startId = freshIdent "string_split_start"
    let resultId = freshIdent "string_split_result"
    let source = HL.Var sourceId
    let len = HL.Var lenId
    let index = HL.Var indexId
    let start = HL.Var startId
    let result = HL.Var resultId
    let charAt pos =
        let builtin =
            if useFSharpUncheckedStringBuiltins() then
                "fsharp_string_char_code_at_unchecked"
            elif useFSharpFastStringBuiltins() then
                "fsharp_string_char_code_at"
            else
                "js_string_char_code_at"
        call builtin [source; pos]
    let rec orMany values =
        match values with
        | [] -> intLit 0L
        | [value] -> value
        | value :: rest -> HL.Op(IOr W64, [value; orMany rest])
    let isSeparator pos =
        separatorCodes
        |> List.map (fun code -> HL.Op(ICmp(W64, Eq), [charAt pos; intLit code]))
        |> orMany
    let pushPart endIndex =
        let partId = freshIdent "string_split_part"
        let push =
            HL.Let(
                [partId],
                call "method_str_substring" [source; dwTaggedInt start; dwTaggedInt endIndex],
                arrayPush result (HL.Var partId))
        if removeEmpty then
            HL.IfRawBool(HL.Op(ICmp(W64, Gt), [endIndex; start]), push, intLit 0L)
        else
            push
    let loopBody =
        HL.Seq(
            HL.IfRawBool(
                isSeparator index,
                HL.Seq(
                    pushPart index,
                    HL.Set(startId, HL.Op(IAdd W64, [index; intLit 1L]))),
                intLit 0L),
            HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L])))
    {
        Expr =
            HL.Let(
                [sourceId],
                receiver.Expr,
                HL.Let(
                    [lenId],
                    lowerLengthValue { receiver with Expr = source },
                    HL.Let(
                        [resultId],
                        fsharpResizeArrayNew (),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Let(
                                [startId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop (HL.Op(ICmp(W64, Lt), [index; len])) loopBody,
                                    HL.Seq(pushPart len, result)))))))
        Shape = ResizeArrayValue StringValue
    }

and private lowerOptionGetValue optionValue =
    compactUnionField optionValue 0

and private lowerLazyForceValue lazyValue =
    HL.Call(lazyValue, [])

and private lowerOptionDefaultValue (defaultValue: LoweredExpr) (optionValue: LoweredExpr) =
    let optionId = freshIdent "option_default"
    let valueShape = mergeValueShape defaultValue.Shape (optionElementShape optionValue.Shape)
    let defaultExpr = adaptCallArgumentForParamShape valueShape defaultValue
    {
        Expr =
            HL.Let(
                [optionId],
                optionValue.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var optionId),
                    aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue (HL.Var optionId)),
                    defaultExpr))
        Shape = valueShape
    }

and private lowerOptionDefaultWithValue env fallbackExpr (optionValue: LoweredExpr) =
    let optionId = freshIdent "option_default_with"
    let fallback = lowerUnitThunkBody env fallbackExpr
    let valueShape = mergeValueShape (optionElementShape optionValue.Shape) fallback.Shape
    let fallbackExpr = adaptCallArgumentForParamShape valueShape fallback
    {
        Expr =
            HL.Let(
                [optionId],
                optionValue.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var optionId),
                    aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue (HL.Var optionId)),
                    fallbackExpr))
        Shape = valueShape
    }

and private lowerOptionBindValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "option_bind_source"
    let elemShape = optionElementShape source.Shape
    let item =
        {
            Expr = aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue (HL.Var sourceId))
            Shape = elemShape
        }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    applied.Expr,
                    lowerOptionNone ()))
        Shape =
            match applied.Shape with
            | OptionValue _ -> applied.Shape
            | _ -> OptionValue UnknownValue
    }

and private lowerOptionMapValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "option_map_source"
    let mappedId = freshIdent "option_map_value"
    let elemShape = optionElementShape source.Shape
    let item =
        {
            Expr = aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue (HL.Var sourceId))
            Shape = elemShape
        }
    let mapped = lowerApplyFunctionExpr env fnExpr [item]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    HL.Let([mappedId], mapped.Expr, lowerOptionSomeValue { Expr = HL.Var mappedId; Shape = mapped.Shape }),
                    lowerOptionNone ()))
        Shape = OptionValue mapped.Shape
    }

and private lowerOptionOrElseValue (fallback: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "option_or_else_source"
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    HL.Var sourceId,
                    fallback.Expr))
        Shape = mergeBranchValueShape source.Shape fallback.Shape
    }

and private lowerOptionOrElseWithValue env fallbackExpr (source: LoweredExpr) =
    let sourceId = freshIdent "option_or_else_with_source"
    let fallback = lowerUnitThunkBody env fallbackExpr
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    HL.Var sourceId,
                    fallback.Expr))
        Shape = mergeBranchValueShape source.Shape fallback.Shape
    }

and private lowerOptionToListValue (source: LoweredExpr) =
    let sourceId = freshIdent "option_to_list_source"
    let elemShape = optionElementShape source.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    listConsWithHeadShape
                        (aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue (HL.Var sourceId)))
                        listNilValue
                        elemShape,
                    listNilValue))
        Shape = ListValue elemShape
    }

and private lowerUnionConstructionValues env funcName caseName (argValues: LoweredExpr list) =
    let unionShape, caseShape =
        resolveUnionCaseForArgValues env funcName caseName argValues
        |> Option.defaultWith (fun () -> failwithf "Unknown union case '%s'" caseName)
    let unionName = unionShape.Name
    let objId = freshIdent "union"
    if argValues.Length <> caseShape.Fields.Length then
        failwithf "Union case '%s' expected %d fields, got %d" caseName caseShape.Fields.Length argValues.Length
    if unionName = fsharpOptionUnionName then
        match caseShape.Name, argValues with
        | "None", [] ->
            { Expr = lowerOptionNone (); Shape = OptionValue UnknownValue }
        | "Some", [value] ->
            { Expr = lowerOptionSomeValue value; Shape = OptionValue value.Shape }
        | _ ->
            failwithf "F# option case '%s' expected option arity, got %d" caseShape.Name argValues.Length
    elif isCompactPrivateUnion unionName then
        let resultShape =
            UnionValue unionName
        {
            Expr =
                if List.isEmpty caseShape.Fields && useFSharpImmediateNullaryUnions() then
                    intLit (smi caseShape.Tag)
                else
                    let storedArgs =
                        (caseShape.Fields, argValues)
                        ||> List.map2 (fun field value -> fieldSlotStoredValue field.TypeName value)
                    fsharpUnionNew env.Types unionName caseShape (intLit (smi caseShape.Tag) :: storedArgs)
            Shape = resultShape
        }
    else
        let sets =
            [ yield (call "hidden_slot_set" [HL.Var objId; intLit unionShape.TagSlot; intLit (smi caseShape.Tag)])
              for field, value in List.zip caseShape.Fields argValues do
                  yield (call "hidden_slot_set" [HL.Var objId; intLit field.Slot; fieldSlotStoredValue field.TypeName value]) ]
        let body =
            List.foldBack emitIgnored sets (HL.Var objId)
        {
            Expr = HL.Let([objId], call "obj_create_default" [intLit 0L], body)
            Shape = UnionValue unionName
        }

and private lowerRegexMatchesValue input pattern =
    let regexId = freshIdent "regex_matches_re"
    {
        Expr =
            HL.Let(
                [regexId],
                call "regex_compile" [pattern.Expr; stringLit ""],
                call "regex_match_all" [input.Expr; HL.Var regexId])
        Shape = JsArrayValue RegexMatchValue
    }

and private stringSubstringRaw source startIndex endIndex =
    call "method_str_substring" [source; dwTaggedInt startIndex; dwTaggedInt endIndex]

and private stringIndexOfRaw source needle startIndex =
    untagFromHiddenSlot "int64" (call "method_str_indexOf" [source; needle; dwTaggedInt startIndex])

and private lowerRegexReplacementTemplateValue replacement matchArray =
    let replacementId = freshIdent "regex_replace_template"
    let matchArrayId = freshIdent "regex_replace_match"
    let lenId = freshIdent "regex_replace_template_len"
    let indexId = freshIdent "regex_replace_template_index"
    let outId = freshIdent "regex_replace_template_out"
    let codeId = freshIdent "regex_replace_template_code"
    let nextId = freshIdent "regex_replace_template_next"
    let captureIndexId = freshIdent "regex_replace_capture_index"
    let captureId = freshIdent "regex_replace_capture"
    let replacementValue = HL.Var replacementId
    let matchValue = HL.Var matchArrayId
    let index = HL.Var indexId
    let next = HL.Var nextId
    let captureIndex = HL.Var captureIndexId
    let append piece =
        HL.Set(outId, call "str_concat" [HL.Var outId; piece])
    let advance amount =
        HL.Set(indexId, HL.Op(IAdd W64, [index; intLit amount]))
    let appendAndAdvance piece amount =
        HL.Seq(append piece, advance amount)
    let singleLiteral () =
        stringSubstringRaw replacementValue index (HL.Op(IAdd W64, [index; intLit 1L]))
    let twoCharLiteral () =
        stringSubstringRaw replacementValue index (HL.Op(IAdd W64, [index; intLit 2L]))
    let fullMatch =
        arrayGetRaw matchValue (intLit 0L)
    let captureBranch =
        HL.Seq(
            HL.Set(captureIndexId, HL.Op(ISub W64, [next; intLit 48L])),
            HL.IfRawBool(
                HL.Op(ICmp(W64, Lt), [captureIndex; arrayLengthRaw matchValue]),
                HL.Seq(
                    HL.Set(captureId, arrayGetRaw matchValue captureIndex),
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Ne), [HL.Var captureId; intLit (int64 Js.Value.Tagged.jsUndefined)]),
                        appendAndAdvance (HL.Var captureId) 2L,
                        advance 2L)),
                appendAndAdvance (twoCharLiteral ()) 2L))
    let dollarBranch =
        HL.Seq(
            HL.Set(nextId, call "fsharp_string_char_code_at_unchecked" [replacementValue; HL.Op(IAdd W64, [index; intLit 1L])]),
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [next; intLit 36L]),
                appendAndAdvance (stringLit "$") 2L,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Eq), [next; intLit 38L]),
                    appendAndAdvance fullMatch 2L,
                    HL.IfRawBool(
                        HL.Op(IAnd W64, [
                            HL.Op(ICmp(W64, Ge), [next; intLit 48L])
                            HL.Op(ICmp(W64, Le), [next; intLit 57L])
                        ]),
                        captureBranch,
                        appendAndAdvance (singleLiteral ()) 1L))))
    let loopBody =
        HL.Seq(
            HL.Set(codeId, call "fsharp_string_char_code_at_unchecked" [replacementValue; index]),
            HL.IfRawBool(
                HL.Op(IAnd W64, [
                    HL.Op(ICmp(W64, Eq), [HL.Var codeId; intLit 36L])
                    HL.Op(ICmp(W64, Lt), [HL.Op(IAdd W64, [index; intLit 1L]); HL.Var lenId])
                ]),
                dollarBranch,
                appendAndAdvance (singleLiteral ()) 1L))
    HL.Let(
        [replacementId],
        replacement,
        HL.Let(
            [matchArrayId],
            matchArray,
            HL.Let(
                [lenId],
                lowerLengthValue { Expr = replacementValue; Shape = StringValue },
                HL.Let(
                    [indexId],
                    intLit 0L,
                    HL.Let(
                        [outId],
                        stringLit "",
                        HL.Let(
                            [codeId],
                            intLit 0L,
                            HL.Let(
                                [nextId],
                                intLit 0L,
                                HL.Let(
                                    [captureIndexId],
                                    intLit 0L,
                                    HL.Let(
                                        [captureId],
                                        intLit (int64 Js.Value.Tagged.jsUndefined),
                                        HL.Seq(
                                            HL.whileLoop
                                                (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                                loopBody,
                                            HL.Var outId))))))))))

and private lowerRegexReplaceValue input pattern replacement =
    let inputId = freshIdent "regex_replace_input"
    let patternId = freshIdent "regex_replace_pattern"
    let replacementId = freshIdent "regex_replace_replacement"
    let regexId = freshIdent "regex_replace_re"
    let matchesId = freshIdent "regex_replace_matches"
    let matchCountId = freshIdent "regex_replace_match_count"
    let inputLenId = freshIdent "regex_replace_input_len"
    let indexId = freshIdent "regex_replace_index"
    let outId = freshIdent "regex_replace_out"
    let appendStartId = freshIdent "regex_replace_append_start"
    let searchStartId = freshIdent "regex_replace_search_start"
    let matchArrayId = freshIdent "regex_replace_match_array"
    let fullMatchId = freshIdent "regex_replace_full_match"
    let matchLenId = freshIdent "regex_replace_match_len"
    let matchPosId = freshIdent "regex_replace_match_pos"
    let replacementPartId = freshIdent "regex_replace_part"
    let inputValue = HL.Var inputId
    let matchesValue = HL.Var matchesId
    let matchArray = HL.Var matchArrayId
    let fullMatch = HL.Var fullMatchId
    let matchLen = HL.Var matchLenId
    let matchPos = HL.Var matchPosId
    let appendStart = HL.Var appendStartId
    let searchStart = HL.Var searchStartId
    let append piece =
        HL.Set(outId, call "str_concat" [HL.Var outId; piece])
    let appendSegment startIndex endIndex =
        append (stringSubstringRaw inputValue startIndex endIndex)
    let loopBody =
        HL.Seq(
            HL.Set(matchArrayId, arrayGetRaw matchesValue (HL.Var indexId)),
            HL.Seq(
                HL.Set(fullMatchId, arrayGetRaw matchArray (intLit 0L)),
                HL.Seq(
                    HL.Set(matchLenId, lowerLengthValue { Expr = fullMatch; Shape = StringValue }),
                    HL.Seq(
                        HL.Set(
                            matchPosId,
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Eq), [matchLen; intLit 0L]),
                                searchStart,
                                stringIndexOfRaw inputValue fullMatch searchStart)),
                        HL.Seq(
                            appendSegment appendStart matchPos,
                            HL.Seq(
                                HL.Set(replacementPartId, lowerRegexReplacementTemplateValue (HL.Var replacementId) matchArray),
                                HL.Seq(
                                    append (HL.Var replacementPartId),
                                    HL.Seq(
                                        HL.Set(appendStartId, HL.Op(IAdd W64, [matchPos; matchLen])),
                                        HL.Seq(
                                            HL.Set(
                                                searchStartId,
                                                HL.IfRawBool(
                                                    HL.Op(ICmp(W64, Eq), [matchLen; intLit 0L]),
                                                    HL.Op(IAdd W64, [HL.Var appendStartId; intLit 1L]),
                                                    HL.Var appendStartId)),
                                            HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])))))))))))
    {
        Expr =
            HL.Let(
                [inputId],
                input.Expr,
                HL.Let(
                    [patternId],
                    pattern.Expr,
                    HL.Let(
                        [replacementId],
                        replacement.Expr,
                        HL.Let(
                            [regexId],
                            call "regex_compile" [HL.Var patternId; stringLit ""],
                            HL.Let(
                                [matchesId],
                                call "regex_match_all" [HL.Var inputId; HL.Var regexId],
                                HL.Let(
                                    [matchCountId],
                                    arrayLengthRaw (HL.Var matchesId),
                                    HL.Let(
                                        [inputLenId],
                                        lowerLengthValue { Expr = HL.Var inputId; Shape = StringValue },
                                        HL.Let(
                                            [indexId],
                                            intLit 0L,
                                            HL.Let(
                                                [outId],
                                                stringLit "",
                                                HL.Let(
                                                    [appendStartId],
                                                    intLit 0L,
                                                    HL.Let(
                                                        [searchStartId],
                                                        intLit 0L,
                                                        HL.Let(
                                                            [matchArrayId],
                                                            dwJsNullLit,
                                                            HL.Let(
                                                                [fullMatchId],
                                                                stringLit "",
                                                                HL.Let(
                                                                    [matchLenId],
                                                                    intLit 0L,
                                                                    HL.Let(
                                                                        [matchPosId],
                                                                        intLit 0L,
                                                                        HL.Let(
                                                                            [replacementPartId],
                                                                            stringLit "",
                                                                            HL.Seq(
                                                                                HL.whileLoop
                                                                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var matchCountId]))
                                                                                    loopBody,
                                                                                call "str_concat" [
                                                                                    HL.Var outId
                                                                                    stringSubstringRaw inputValue appendStart (HL.Var inputLenId)
                                                                                ])))))))))))))))))
        Shape = StringValue
    }

and private lowerApplyFunctionExpr env fnExpr (extraArgs: LoweredExpr list) =
    let funcExpr, argExprs = flattenApplication fnExpr
    let rec stripFunctionWrapper expr =
        match caseName expr with
        | "Paren"
        | "Typed" -> stripFunctionWrapper (firstExprField expr)
        | _ -> expr
    let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    let canonicalFuncName = resolveFunctionAlias env funcExpr funcName lastName
    let fallbackCallShape () =
        match resolveValueShape env canonicalFuncName with
        | UnknownValue ->
            knownReturnShapeForName canonicalFuncName
            |> Option.orElseWith (fun () -> knownReturnShapeForName funcName)
            |> Option.orElseWith (fun () ->
                match resolveValueShape env lastName with
                | UnknownValue -> knownReturnShapeForName lastName
                | shape -> Some shape)
            |> Option.defaultValue UnknownValue
        | shape -> shape
    let bindLambdaArgs (paramIds: Js.IR.Ident.Ident list) (body: HL.Expr) =
        if paramIds.Length = extraArgs.Length then
            let bindings = List.zip paramIds extraArgs
            List.foldBack (fun (paramId, arg: LoweredExpr) acc -> HL.Let([paramId], arg.Expr, acc)) bindings body
        elif extraArgs.Length = 1 && paramIds.Length > 1 then
            let tupleValue = extraArgs.Head.Expr
            paramIds
            |> List.mapi (fun index paramId -> paramId, fsharpPackedFieldGet tupleValue (int64 index))
            |> fun bindings -> List.foldBack (fun (paramId, value) acc -> HL.Let([paramId], value, acc)) bindings body
        else
            failwithf "Lambda expected %d arguments, got %d" paramIds.Length extraArgs.Length

    match stripFunctionWrapper funcExpr |> caseName, argExprs, extraArgs with
    | "Lambda", [], _ when not (List.isEmpty extraArgs) ->
        let _, paramIds, body, bodyShape =
            lowerLambdaFunctionWithParamShapesAndBodyShape
                env
                "inline_lambda"
                (extraArgs |> List.map _.Shape)
                (stripFunctionWrapper funcExpr)
        { Expr = bindLambdaArgs paramIds body; Shape = bodyShape }
    | "MatchLambda", [], _ when not (List.isEmpty extraArgs) ->
        let _, paramIds, body = lowerMatchLambdaFunction env "inline_match_lambda" (stripFunctionWrapper funcExpr)
        { Expr = bindLambdaArgs paramIds body; Shape = UnknownValue }
    | _ ->
        match lastName, argExprs, extraArgs with
        | "op_ComposeRight", [firstFn; secondFn], [arg] ->
            let first = lowerApplyFunctionExpr env firstFn [arg]
            lowerApplyFunctionExpr env secondFn [first]
        | "op_ComposeLeft", [secondFn; firstFn], [arg] ->
            let first = lowerApplyFunctionExpr env firstFn [arg]
            lowerApplyFunctionExpr env secondFn [first]
        | "fst", [], [arg] ->
            lowerTupleGet 0L arg.Expr
        | "snd", [], [arg] ->
            lowerTupleGet 1L arg.Expr
        | "Option.get", [], [arg] ->
            let valueShape = optionLikeElementShape arg.Shape
            { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue arg.Expr); Shape = valueShape }
        | "cast", [], [arg] ->
            arg
        | "box", [], [arg] ->
            { arg with Shape = UnknownValue }
        | choiceCase, [], [arg] when Option.isSome (tryChoiceCaseInfo choiceCase) ->
            let _, caseIndex, arity = tryChoiceCaseInfo choiceCase |> Option.get
            lowerChoiceCaseValue caseIndex arity arg
        | caseName, [], args when Map.containsKey caseName env.Types.UnionCases ->
            lowerUnionConstructionValues env funcName caseName args
        | "not", [], [arg] ->
            { Expr = HL.Op(ICmp(W64, Eq), [arg.Expr; intLit 0L]); Shape = int32Shape }
        | "ignore", [], [arg] ->
            { Expr = emitIgnored arg.Expr (intLit 0L); Shape = int32Shape }
        | "id", [], [arg] ->
            arg
        | "min", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            numericMinMax (ICmp(W64, Lt)) 0L [left; right]
        | "max", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            numericMinMax (ICmp(W64, Gt)) 2L [left; right]
        | "compare", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            numericCompare3Way [left; right]
        | "op_Equality", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            { Expr = eqExpr left right; Shape = int32Shape }
        | "op_Inequality", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            { Expr = neqExpr left right; Shape = int32Shape }
        | name, [defaultExpr], [optionValue] when isOptionDefaultValue name lastName ->
            lowerOptionDefaultValue (lowerExprWithShape env defaultExpr) optionValue
        | name, [fallbackExpr], [optionValue] when name = "Option.defaultWith" || name.EndsWith(".Option.defaultWith", StringComparison.Ordinal) || (lastName = "defaultWith" && isFSharpOptionShape optionValue.Shape) ->
            lowerOptionDefaultWithValue env fallbackExpr optionValue
        | name, [fnExpr], [source] when isNamedOptionOp "bind" name lastName || (lastName = "bind" && not (Set.contains "bind" env.Locals)) ->
            lowerOptionBindValue env fnExpr source
        | name, [fnExpr], [source] when isNamedOptionOp "map" name lastName || (lastName = "map" && isFSharpOptionShape source.Shape) ->
            lowerOptionMapValue env fnExpr source
        | name, [fallbackExpr], [source] when isNamedOptionOp "orElse" name lastName || (lastName = "orElse" && isFSharpOptionShape source.Shape) ->
            lowerOptionOrElseValue (lowerExprWithShape env fallbackExpr) source
        | name, [fallbackExpr], [source] when isNamedOptionOp "orElseWith" name lastName || (lastName = "orElseWith" && isFSharpOptionShape source.Shape) ->
            lowerOptionOrElseWithValue env fallbackExpr source
        | name, [], [source] when isNamedOptionOp "isSome" name lastName || (lastName = "isSome" && (isFSharpOptionShape source.Shape || not (Set.contains "isSome" env.Locals))) ->
            { Expr = privateOptionSomeTest source.Expr; Shape = int32Shape }
        | name, [], [source] when isNamedOptionOp "isNone" name lastName || (lastName = "isNone" && (isFSharpOptionShape source.Shape || not (Set.contains "isNone" env.Locals))) ->
            { Expr = privateOptionNoneTest source.Expr; Shape = int32Shape }
        | name, [], [source] when isNamedOptionOp "toList" name lastName || (lastName = "toList" && isFSharpOptionShape source.Shape) ->
            lowerOptionToListValue source
        | name, [], [source] when isCollectionOp "tryHead" name lastName ->
            if isListShape source.Shape then lowerListTryHeadValue source
            elif source.Shape = StringValue then lowerStringTryHeadValue source
            else lowerArrayTryHeadValue source
        | name, [], [source] when isListToArrayConversion name lastName ->
            { Expr = lowerToArrayValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
        | name, [], [source] when isSeqToArrayConversion name lastName ->
            { Expr = lowerSeqToArrayValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
        | name, [], [source] when isArrayConcat name lastName || (lastName = "concat" && isFSharpArrayShape (arrayElementShape source.Shape)) ->
            lowerArrayConcatValue source
        | name, [], [source] when isCollectionOp "concat" name lastName ->
            lowerListConcatValue source
        | name, [], [source] when isArrayToListConversion name lastName ->
            lowerArrayToListConversionValue source
        | _, [], [source] when isMapOfListConversion canonicalFuncName lastName || isMapOfListConversion funcName lastName ->
            { Expr = lowerToListValue source; Shape = mapShapeFromEntryCollection source.Shape }
        | _, [], [source] when isSetOfListConversion canonicalFuncName lastName || isSetOfListConversion funcName lastName ->
            { Expr = lowerToListValue source; Shape = ListValue(arrayElementShape source.Shape) }
        | name, [], [source] when isCollectionIdentity name lastName ->
            source
        | name, [], [source] when isCollectionOp "distinct" name lastName ->
            lowerDistinctValue source
        | name, [], [source] when isCollectionOp "rev" name lastName ->
            { Expr = lowerListRevValue (lowerToListValue source); Shape = ListValue(arrayElementShape source.Shape) }
        | name, [], [source] when isCollectionOp "sort" name lastName && isFSharpArrayShape source.Shape ->
            lowerArraySortValue source
        | name, [fnExpr], [source] when isCollectionOp "sortBy" name lastName ->
            lowerListSortByValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "sortWith" name lastName ->
            lowerCollectionSortWithValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "minBy" name lastName ->
            lowerCollectionMinMaxByValue env fnExpr source (ICmp(W64, Lt)) 0L
        | name, [fnExpr], [source] when isCollectionOp "maxBy" name lastName ->
            lowerCollectionMinMaxByValue env fnExpr source (ICmp(W64, Gt)) 2L
        | name, [fnExpr], [source] when isCollectionOp "sumBy" name lastName ->
            lowerCollectionSumByValue env fnExpr source
        | name, [], [source] when isCollectionOp "head" name lastName ->
            if isListShape source.Shape then
                { Expr = listHeadRaw source.Expr; Shape = arrayElementShape source.Shape }
            elif source.Shape = StringValue then
                { Expr = lowerStringHeadValue source; Shape = CharValue }
            elif isFSharpArrayShape source.Shape then
                { Expr = arrayGetForShape source.Shape source.Expr (intLit 0L); Shape = arrayElementShape source.Shape }
            else
                lowerTupleGet 0L source.Expr
        | name, [], [source] when isCollectionOp "min" name lastName && isFSharpArrayShape source.Shape ->
            lowerArrayMinMaxValue (ICmp(W64, Lt)) 0L source
        | name, [], [source] when isCollectionOp "min" name lastName && isListShape source.Shape ->
            lowerListMinMaxValue (ICmp(W64, Lt)) 0L source
        | name, [], [source] when isCollectionOp "max" name lastName && isFSharpArrayShape source.Shape ->
            lowerArrayMinMaxValue (ICmp(W64, Gt)) 2L source
        | name, [], [source] when isCollectionOp "max" name lastName && isListShape source.Shape ->
            lowerListMinMaxValue (ICmp(W64, Gt)) 2L source
        | name, [], [source] when isCollectionOp "sum" name lastName && (isArrayLikeShape source.Shape || isListShape source.Shape) ->
            lowerCollectionSumValue source
        | name, [], [source] when isCollectionOp "length" name lastName ->
            { Expr = lowerLengthValue source; Shape = int32Shape }
        | name, [], [source] when isCollectionOp "isEmpty" name lastName || isMapOp "isEmpty" name lastName ->
            { Expr = lowerIsEmptyValue source; Shape = int32Shape }
        | name, [itemExpr], [source] when isCollectionOp "contains" name lastName ->
            lowerCollectionContainsValue name lastName (lowerExprWithShape env itemExpr) source
        | name, [countExpr], [source] when isCollectionOp "take" name lastName ->
            lowerListTakeValue (lowerExprWithShape env countExpr) source
        | name, [fnExpr], [source] when isArrayCollectionOp "map" name lastName || (isCollectionOp "map" name lastName && isFSharpArrayShape source.Shape) ->
            lowerArrayMapValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "map" name lastName ->
            lowerListMapValue env fnExpr source
        | name, [fnExpr], [source] when isArrayCollectionOp "mapi" name lastName || (isCollectionOp "mapi" name lastName && isFSharpArrayShape source.Shape) ->
            lowerArrayMapiValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "mapi" name lastName ->
            lowerListMapiValue env fnExpr source
        | name, [fnExpr], [pair] when isCollectionOp "map2" name lastName ->
            let pairExpr = pair.Expr
            let left = { Expr = fsharpPackedFieldGet pairExpr 0L; Shape = ListValue UnknownValue }
            let right = { Expr = fsharpPackedFieldGet pairExpr 1L; Shape = ListValue UnknownValue }
            lowerListMap2Value env fnExpr left right
        | name, [fnExpr; leftExpr], [right] when isCollectionOp "map2" name lastName ->
            lowerListMap2Value env fnExpr (lowerExprWithShape env leftExpr) right
        | name, [fnExpr], [source] when isCollectionOp "iter" name lastName ->
            lowerCollectionIterValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "iteri" name lastName ->
            lowerCollectionIteriValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "collect" name lastName ->
            lowerListCollectValue env fnExpr source
        | name, [fnExpr; stateExpr], [source] when isMapOp "fold" name lastName || (lastName = "fold" && isMapShape source.Shape) ->
            lowerMapFoldValue env fnExpr (lowerExprWithShape env stateExpr) source
        | name, [fnExpr; stateExpr], [source] when isCollectionOp "fold" name lastName ->
            lowerCollectionFoldValue env fnExpr (lowerExprWithShape env stateExpr) source
        | name, [fnExpr], [source] when isArrayCollectionOp "filter" name lastName || (isCollectionOp "filter" name lastName && isArrayLikeShape source.Shape) ->
            lowerArrayFilterValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "filter" name lastName ->
            lowerListFilterValue env fnExpr source false
        | name, [fnExpr], [source] when isCollectionOp "choose" name lastName && isFSharpArrayShape source.Shape ->
            lowerArrayFilterToListValue env fnExpr source true
        | name, [fnExpr], [source] when isCollectionOp "choose" name lastName ->
            lowerListFilterValue env fnExpr source true
        | name, [fnExpr], [source] when isCollectionOp "exists" name lastName ->
            lowerListPredicateFoldValue env fnExpr source true
        | name, [fnExpr], [source] when isCollectionOp "forall" name lastName ->
            lowerListPredicateFoldValue env fnExpr source false
        | name, [fnExpr], [source] when isCollectionOp "find" name lastName ->
            lowerListFindValue env fnExpr source false
        | name, [keyExpr], [source] when name = "Map.tryFind" || name.EndsWith(".Map.tryFind", StringComparison.Ordinal) || (lastName = "tryFind" && isMapShape source.Shape) ->
            lowerMapTryFindValue env (lowerExprWithShape env keyExpr) source
        | name, [keyExpr], [source] when name = "Map.find" || name.EndsWith(".Map.find", StringComparison.Ordinal) || (lastName = "find" && isMapShape source.Shape) ->
            lowerMapFindValue env (lowerExprWithShape env keyExpr) source
        | name, [keyExpr], [source] when name = "Map.containsKey" || name.EndsWith(".Map.containsKey", StringComparison.Ordinal) || (lastName = "containsKey" && isMapShape source.Shape) ->
            lowerMapContainsKeyValue env (lowerExprWithShape env keyExpr) source
        | name, [keyExpr; valueExpr], [source] when name = "Map.add" || name.EndsWith(".Map.add", StringComparison.Ordinal) || (lastName = "add" && isMapShape source.Shape) ->
            lowerMapAddValue (lowerExprWithShape env keyExpr) (lowerExprWithShape env valueExpr) source
        | name, [keyExpr; changeExpr], [source] when name = "Map.change" || name.EndsWith(".Map.change", StringComparison.Ordinal) || (lastName = "change" && isMapShape source.Shape) ->
            lowerMapChangeValue env (lowerExprWithShape env keyExpr) changeExpr source
        | name, [fnExpr], [source] when isCollectionOp "tryFind" name lastName ->
            lowerListFindValue env fnExpr source true
        | name, [fnExpr], [source] when isCollectionOp "tryPick" name lastName ->
            lowerListTryPickValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "skipWhile" name lastName ->
            lowerListSkipWhileValue env fnExpr source
        | name, [leftExpr], [right] when name = "Set.union" || name.EndsWith(".Set.union", StringComparison.Ordinal) || lastName = "union" ->
            lowerListAppendValues (lowerExprWithShape env leftExpr) right
        | _ ->
            let baseArgs =
                argExprs
                |> List.filter (unitConst >> not)
                |> List.map (lowerExprWithShape env)
            let allArgs = baseArgs @ extraArgs
            match lastName, allArgs with
            | "fst", [arg] -> lowerTupleGet 0L arg.Expr
            | "snd", [arg] -> lowerTupleGet 1L arg.Expr
            | "Option.get", [arg] ->
                let valueShape = optionLikeElementShape arg.Shape
                { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue arg.Expr); Shape = valueShape }
            | "not", [arg] -> { Expr = HL.Op(ICmp(W64, Eq), [arg.Expr; intLit 0L]); Shape = int32Shape }
            | "ignore", [arg] -> { Expr = emitIgnored arg.Expr (intLit 0L); Shape = int32Shape }
            | "id", [arg] -> arg
            | "op_Equality", [left; right] -> { Expr = eqExpr left right; Shape = int32Shape }
            | "op_Inequality", [left; right] -> { Expr = neqExpr left right; Shape = int32Shape }
            | "op_Addition", [left; right] when left.Shape = StringValue || right.Shape = StringValue ->
                { Expr = call "str_concat" [left.Expr; right.Expr]; Shape = StringValue }
            | "op_Addition", args -> numericBinary (IAdd W64) 0L args
            | "op_Subtraction", args -> numericBinary (ISub W64) 1L args
            | "op_Multiply", args -> numericBinary (IMul W64) 2L args
            | "op_Division", args -> numericBinary (IDiv W64) 3L args
            | "op_Modulus", args -> numericBinary (IRem W64) 4L args
            | "op_LessThan", args -> numericCompare (ICmp(W64, Lt)) 0L args
            | "op_LessThanOrEqual", args -> numericCompare (ICmp(W64, Le)) 1L args
            | "op_GreaterThan", args -> numericCompare (ICmp(W64, Gt)) 2L args
            | "op_GreaterThanOrEqual", args -> numericCompare (ICmp(W64, Ge)) 3L args
            | "compare", args -> numericCompare3Way args
            | _, [defaultValue; optionValue] when isOptionDefaultValue funcName lastName ->
                lowerOptionDefaultValue defaultValue optionValue
            | _, [fallback; optionValue] when (funcName = "Option.defaultWith" || funcName.EndsWith(".Option.defaultWith", StringComparison.Ordinal) || (lastName = "defaultWith" && isFSharpOptionShape optionValue.Shape)) ->
                let fallbackExpr =
                    argExprs
                    |> List.filter (unitConst >> not)
                    |> List.tryHead
                    |> Option.defaultWith (fun () -> failwith "Option.defaultWith fallback expression missing")
                lowerOptionDefaultWithValue env fallbackExpr optionValue
            | _, [fallback; source] when isNamedOptionOp "orElse" funcName lastName || (lastName = "orElse" && isFSharpOptionShape source.Shape) ->
                lowerOptionOrElseValue fallback source
            | _, [_fallback; source] when isNamedOptionOp "orElseWith" funcName lastName || (lastName = "orElseWith" && isFSharpOptionShape source.Shape) ->
                let fallbackExpr =
                    argExprs
                    |> List.filter (unitConst >> not)
                    |> List.tryHead
                    |> Option.defaultWith (fun () -> failwith "Option.orElseWith fallback expression missing")
                lowerOptionOrElseWithValue env fallbackExpr source
            | _, [source] when isNamedOptionOp "toList" funcName lastName || (lastName = "toList" && isFSharpOptionShape source.Shape) ->
                lowerOptionToListValue source
            | caseName, args when Map.containsKey caseName env.Types.UnionCases ->
                lowerUnionConstructionValues env funcName caseName args
            | _, [source] when isCollectionOp "isEmpty" funcName lastName || isMapOp "isEmpty" funcName lastName || (lastName = "isEmpty" && isMapShape source.Shape) ->
                { Expr = lowerIsEmptyValue source; Shape = int32Shape }
            | _, [source] when isCollectionOp "tryHead" funcName lastName ->
                if isListShape source.Shape then lowerListTryHeadValue source
                elif source.Shape = StringValue then lowerStringTryHeadValue source
                else lowerArrayTryHeadValue source
            | _, [source] when isCollectionOp "min" funcName lastName && isFSharpArrayShape source.Shape ->
                lowerArrayMinMaxValue (ICmp(W64, Lt)) 0L source
            | _, [source] when isCollectionOp "min" funcName lastName && isListShape source.Shape ->
                lowerListMinMaxValue (ICmp(W64, Lt)) 0L source
            | _, [source] when isCollectionOp "max" funcName lastName && isFSharpArrayShape source.Shape ->
                lowerArrayMinMaxValue (ICmp(W64, Gt)) 2L source
            | _, [source] when isCollectionOp "max" funcName lastName && isListShape source.Shape ->
                lowerListMinMaxValue (ICmp(W64, Gt)) 2L source
            | _, [fn; source] when isCollectionOp "minBy" funcName lastName ->
                lowerCollectionMinMaxByValue env fn source (ICmp(W64, Lt)) 0L
            | _, [fn; source] when isCollectionOp "maxBy" funcName lastName ->
                lowerCollectionMinMaxByValue env fn source (ICmp(W64, Gt)) 2L
            | _, [fn; source] when isCollectionOp "sumBy" funcName lastName ->
                lowerCollectionSumByValue env fn source
            | _, [source] when isCollectionOp "sum" funcName lastName && (isArrayLikeShape source.Shape || isListShape source.Shape) ->
                lowerCollectionSumValue source
            | _, [left; right] when funcName = "Set.union" || funcName.EndsWith(".Set.union", StringComparison.Ordinal) || lastName = "union" ->
                lowerListAppendValues left right
            | _, [sep; source] when isStringConcat funcName lastName ->
                lowerStringConcatValue sep source
            | _, [source] when isCollectionOp "concat" funcName lastName ->
                lowerListConcatValue source
            | "string", [value] when value.Shape = StringValue -> value
            | "string", [value] -> { Expr = fsharpStringOfValue value; Shape = StringValue }
            | "int64", [value] ->
                { Expr = coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape; Shape = int64Shape }
            | "uint64", [value] ->
                { Expr = coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape; Shape = unsignedInt64Shape }
            | "int", [value] when isIntShape value.Shape || value.Shape = CharValue ->
                { Expr = coerceIntExpr W64 value.Expr value.Shape; Shape = int32Shape }
            | "int", [value] -> { Expr = taggedNumberToRawInt value; Shape = int32Shape }
            | "byte", [value]
            | "uint8", [value] ->
                { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFL]); Shape = IntValue(W8, Unsigned) }
            | "int8", [value]
            | "sbyte", [value] ->
                { Expr = signExtend8 (taggedNumberToRawInt value); Shape = IntValue(W8, Signed) }
            | "int16", [value]
            | "ToInt16", [value] ->
                { Expr = signExtend16 (taggedNumberToRawInt value); Shape = IntValue(W16, Signed) }
            | "uint16", [value] ->
                { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFFFL]); Shape = IntValue(W16, Unsigned) }
            | "char", [value] ->
                { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFFFL]); Shape = CharValue }
            | "uint", [value]
            | "uint32", [value] ->
                { Expr = zeroExtend32 (taggedNumberToRawInt value); Shape = unsignedInt32Shape }
            | "EnumOfValue", [value] ->
                { Expr = taggedNumberToRawInt value; Shape = int32Shape }
            | "float", [value]
            | "double", [value]
            | "single", [value] ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = toRawFloat64Value value; Shape = RawFloat64Value }
                else
                    { Expr = toFloatValue value; Shape = FloatValue }
            | "abs", [value] when useFcsRawFloatIntrinsics() && isFloatShape value.Shape ->
                { Expr = HL.Op(IAnd W64, [toRawFloat64Value value; intLit Int64.MaxValue]); Shape = RawFloat64Value }
            | "abs", [value] when value.Shape = FloatValue ->
                { Expr = call "math_abs" [value.Expr]; Shape = FloatValue }
            | "abs", [value] ->
                let shape =
                    match value.Shape with
                    | IntValue _ -> value.Shape
                    | _ -> int64Shape
                let width = intShapeWidth shape |> Option.defaultValue W64
                let coerced = coerceIntExpr width value.Expr value.Shape
                { Expr = HL.IfRawBool(HL.Op(ICmp(width, Lt), [coerced; intLit 0L]), HL.Op(ISub width, [intLit 0L; coerced]), coerced); Shape = shape }
            | "sqrt", [value] when useFcsRawFloatIntrinsics() ->
                { Expr = HL.Intrinsic(FloatSqrt, [toRawFloat64Value value]); Shape = RawFloat64Value }
            | "sqrt", [value] ->
                { Expr = call "math_sqrt" [toFloatValue value]; Shape = FloatValue }
            | "floor", [value] ->
                { Expr = call "math_floor" [toFloatValue value]; Shape = FloatValue }
            | "min", [source] when isFSharpArrayShape source.Shape -> lowerArrayMinMaxValue (ICmp(W64, Lt)) 0L source
            | "min", [source] when isListShape source.Shape -> lowerListMinMaxValue (ICmp(W64, Lt)) 0L source
            | "min", values -> numericMinMaxOrPartial (ICmp(W64, Lt)) 0L values
            | "max", [source] when isFSharpArrayShape source.Shape -> lowerArrayMinMaxValue (ICmp(W64, Gt)) 2L source
            | "max", [source] when isListShape source.Shape -> lowerListMinMaxValue (ICmp(W64, Gt)) 2L source
            | "max", values -> numericMinMaxOrPartial (ICmp(W64, Gt)) 2L values
            | "sum", [source] when isArrayLikeShape source.Shape || isListShape source.Shape ->
                lowerCollectionSumValue source
            | "sumBy", [fn; source] when isArrayLikeShape source.Shape || isListShape source.Shape ->
                lowerCollectionSumByValue env fn source
            | _ ->
                let func = (lowerExprWithShape env funcExpr).Expr
                let callShape = fallbackCallShape ()
                {
                    Expr = HL.Call(func, adaptCallArgumentsForCallee env funcExpr allArgs)
                    Shape = callShape
                }

and private lowerListMapValue env fnExpr source =
    let sourceId = freshIdent "list_map_source"
    let curId = freshIdent "list_map_cur"
    let resultId = freshIdent "list_map_result"
    let itemId = freshIdent "list_map_item"
    let mappedId = freshIdent "list_map_mapped"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [item]
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        listNilValue,
                        HL.Seq(
                            HL.whileLoop
                                (listIsConsRaw cur)
                                (HL.Let(
                                    [itemId],
                                    listHeadUnchecked cur,
                                    HL.Let(
                                        [mappedId],
                                        mapped.Expr,
                                        HL.Seq(
                                            HL.Set(resultId, listConsRaw (HL.Var mappedId) (HL.Var resultId)),
                                            HL.Set(curId, listTailUnchecked cur))))),
                            lowerListRevValue (HL.Var resultId)))))
        Shape = ListValue mapped.Shape
    }

and private lowerListMap env fnExpr listExpr =
    lowerListMapValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListMapiValue env fnExpr source =
    let sourceId = freshIdent "list_mapi_source"
    let curId = freshIdent "list_mapi_cur"
    let indexId = freshIdent "list_mapi_index"
    let resultId = freshIdent "list_mapi_result"
    let itemId = freshIdent "list_mapi_item"
    let mappedId = freshIdent "list_mapi_mapped"
    let cur = HL.Var curId
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [index; item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadUnchecked cur,
            HL.Let(
                [mappedId],
                mapped.Expr,
                HL.Seq(
                    HL.Set(resultId, listConsRaw (HL.Var mappedId) (HL.Var resultId)),
                    HL.Seq(
                        HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])),
                        HL.Set(curId, listTailUnchecked cur)))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            listNilValue,
                            HL.Seq(
                                HL.whileLoop (listIsConsRaw cur) loopBody,
                                lowerListRevValue (HL.Var resultId))))))
        Shape = ListValue mapped.Shape
    }

and private lowerListMapi env fnExpr listExpr =
    lowerListMapiValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListMap2Value env fnExpr (left: LoweredExpr) (right: LoweredExpr) =
    let leftId = freshIdent "list_map2_left"
    let rightId = freshIdent "list_map2_right"
    let leftCurId = freshIdent "list_map2_left_cur"
    let rightCurId = freshIdent "list_map2_right_cur"
    let resultId = freshIdent "list_map2_result"
    let leftItemId = freshIdent "list_map2_left_item"
    let rightItemId = freshIdent "list_map2_right_item"
    let mappedId = freshIdent "list_map2_mapped"
    let leftCur = HL.Var leftCurId
    let rightCur = HL.Var rightCurId
    let leftItem = { Expr = HL.Var leftItemId; Shape = arrayElementShape left.Shape }
    let rightItem = { Expr = HL.Var rightItemId; Shape = arrayElementShape right.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [leftItem; rightItem]
    let loopCond =
        HL.Op(IAnd W64, [listIsConsRaw leftCur; listIsConsRaw rightCur])
    let loopBody =
        HL.Let(
            [leftItemId],
            listHeadUnchecked leftCur,
            HL.Let(
                [rightItemId],
                listHeadUnchecked rightCur,
                HL.Let(
                    [mappedId],
                    mapped.Expr,
                    HL.Seq(
                        HL.Set(resultId, listConsRaw (HL.Var mappedId) (HL.Var resultId)),
                        HL.Seq(
                            HL.Set(leftCurId, listTailUnchecked leftCur),
                            HL.Set(rightCurId, listTailUnchecked rightCur))))))
    {
        Expr =
            HL.Let(
                [leftId],
                lowerToListValue left,
                HL.Let(
                    [rightId],
                    lowerToListValue right,
                    HL.Let(
                        [leftCurId],
                        HL.Var leftId,
                        HL.Let(
                            [rightCurId],
                            HL.Var rightId,
                            HL.Let(
                                [resultId],
                                listNilValue,
                                HL.Seq(
                                    HL.whileLoop loopCond loopBody,
                                    lowerListRevValue (HL.Var resultId)))))))
        Shape = ListValue mapped.Shape
    }

and private lowerListMap2 env fnExpr leftExpr rightExpr =
    lowerListMap2Value env fnExpr (lowerExprWithShape env leftExpr) (lowerExprWithShape env rightExpr)

and private lowerCollectionIterValue env fnExpr source =
    let sourceId = freshIdent "list_iter_source"
    let curId = freshIdent "list_iter_cur"
    let itemId = freshIdent "list_iter_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadUnchecked cur,
            emitIgnored
                applied.Expr
                (HL.Set(curId, listTailUnchecked cur)))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Seq(
                        HL.whileLoop (listIsConsRaw cur) loopBody,
                        intLit 0L)))
        Shape = int32Shape
    }

and private lowerCollectionIter env fnExpr sourceExpr =
    lowerCollectionIterValue env fnExpr (lowerExprWithShape env sourceExpr)

and private lowerCollectionIteriValue env fnExpr source =
    let sourceId = freshIdent "list_iteri_source"
    let curId = freshIdent "list_iteri_cur"
    let indexId = freshIdent "list_iteri_index"
    let itemId = freshIdent "list_iteri_item"
    let cur = HL.Var curId
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [index; item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadUnchecked cur,
            emitIgnored
                applied.Expr
                (HL.Seq(
                    HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])),
                    HL.Set(curId, listTailUnchecked cur))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Seq(
                            HL.whileLoop (listIsConsRaw cur) loopBody,
                            intLit 0L))))
        Shape = int32Shape
    }

and private lowerCollectionIteri env fnExpr sourceExpr =
    lowerCollectionIteriValue env fnExpr (lowerExprWithShape env sourceExpr)

and private lowerListCollectValue env fnExpr source =
    let sourceId = freshIdent "list_collect_source"
    let outerCurId = freshIdent "list_collect_outer"
    let innerCurId = freshIdent "list_collect_inner"
    let resultId = freshIdent "list_collect_result"
    let itemId = freshIdent "list_collect_item"
    let mappedId = freshIdent "list_collect_mapped"
    let outerCur = HL.Var outerCurId
    let innerCur = HL.Var innerCurId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [item]
    let innerLoop =
        HL.whileLoop
            (listIsConsRaw innerCur)
            (HL.Seq(
                HL.Set(resultId, listConsRaw (listHeadUnchecked innerCur) (HL.Var resultId)),
                HL.Set(innerCurId, listTailUnchecked innerCur)))
    let loopBody =
        HL.Let(
            [itemId],
            listHeadUnchecked outerCur,
            HL.Let(
                [mappedId],
                mapped.Expr,
                HL.Let(
                    [innerCurId],
                    HL.Var mappedId,
                    HL.Seq(
                        innerLoop,
                        HL.Set(outerCurId, listTailUnchecked outerCur)))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [outerCurId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        listNilValue,
                        HL.Seq(
                            HL.whileLoop (listIsConsRaw outerCur) loopBody,
                            lowerListRevValue (HL.Var resultId)))))
        Shape = ListValue(arrayElementShape mapped.Shape)
    }

and private lowerListCollect env fnExpr listExpr =
    lowerListCollectValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListConcatValue source =
    let sourceId = freshIdent "list_concat_source"
    let outerCurId = freshIdent "list_concat_outer"
    let innerCurId = freshIdent "list_concat_inner"
    let resultId = freshIdent "list_concat_result"
    let outerCur = HL.Var outerCurId
    let innerCur = HL.Var innerCurId
    let innerShape = arrayElementShape source.Shape
    let elemShape = arrayElementShape innerShape
    let innerLoop =
        HL.whileLoop
            (listIsConsRaw innerCur)
            (HL.Seq(
                HL.Set(resultId, listConsWithHeadShape (listHeadUnchecked innerCur) (HL.Var resultId) elemShape),
                HL.Set(innerCurId, listTailUnchecked innerCur)))
    let loopBody =
        HL.Seq(
            HL.Let(
                [innerCurId],
                listHeadUnchecked outerCur,
                innerLoop),
            HL.Set(outerCurId, listTailUnchecked outerCur))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [outerCurId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        listNilValue,
                        HL.Seq(
                            HL.whileLoop (listIsConsRaw outerCur) loopBody,
                            lowerListRevValue (HL.Var resultId)))))
        Shape = ListValue elemShape
    }

and private stripSynExprWrapper expr =
    match caseName expr with
    | "Paren"
    | "Typed" -> stripSynExprWrapper (firstExprField expr)
    | _ -> expr

and private lambdaParamNamesAndBody expr =
    let expr = stripSynExprWrapper expr
    if caseName expr <> "Lambda" then
        None
    else
        let _, fields = unionCaseAndFields expr
        let body =
            tryField "body" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
        let paramNames =
            [ "args"; "pats" ]
            |> List.tryPick (fun name ->
                tryField name fields
                |> Option.map collectIdentTexts
                |> Option.map (List.filter (fun text -> text <> "_")))
            |> Option.defaultValue []
        match paramNames, body with
        | [paramName], Some bodyExpr -> Some(paramName, bodyExpr)
        | _ -> None

and private constIntValue expr =
    match stripSynExprWrapper expr |> caseName with
    | "Const" ->
        let _, fields = unionCaseAndFields (stripSynExprWrapper expr)
        match literalOfConst (fields.[0] |> snd) with
        | HL.Lit(HL.LInt value) -> Some value
        | _ -> None
    | _ -> None

and private isParamLengthExpr paramName expr =
    let expr = stripSynExprWrapper expr
    caseName expr = "DotGet"
    && (collectIdentTexts expr |> List.tryLast = Some "Length")
    && (
        let _, fields = unionCaseAndFields expr
        let target =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
        match target with
        | Some targetExpr ->
            match stripSynExprWrapper targetExpr |> collectIdentTexts with
            | [name] -> name = paramName
            | _ -> false
        | None -> false)

and private isSourceNonEmptyStringPredicate fnExpr =
    match lambdaParamNamesAndBody fnExpr with
    | None -> false
    | Some(paramName, bodyExpr) ->
        let funcExpr, argExprs = flattenApplication bodyExpr
        let funcName = expressionName funcExpr |> Option.defaultValue ""
        let lastName =
            let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
            if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
        match lastName, methodArgumentExprs argExprs with
        | ("op_GreaterThan" | "op_Inequality"), [left; right] ->
            (isParamLengthExpr paramName left && constIntValue right = Some 0L)
            || (constIntValue left = Some 0L && isParamLengthExpr paramName right)
        | _ ->
            false

and private isLoweredNonEmptyStringPredicate env fnExpr =
    let fnExpr = stripSynExprWrapper fnExpr
    if caseName fnExpr <> "Lambda" then
        false
    else
        let _, paramIds, body = lowerLambdaFunction env "split_nonempty_pred" fnExpr
        match paramIds with
        | [paramId] ->
            let isZero expr =
                match expr with
                | HL.Lit(HL.LInt 0L) -> true
                | _ -> false
            let rec isParamLength expr =
                match expr with
                | HL.Op(IShr W64, [HL.Builtin("runtime_length", [HL.Var valueId]); HL.Lit(HL.LInt 3L)])
                    when valueId = paramId ->
                    true
                | HL.Builtin(("fsharp_string_length_unchecked_value" | "fsharp_string_length_value" | "js_string_length_value"), [HL.Var valueId])
                    when valueId = paramId ->
                    true
                | _ -> false
            match body with
            | HL.Op(ICmp(W64, Gt), [left; right])
            | HL.Op(ICmpU(W64, Gt), [left; right]) ->
                isParamLength left && isZero right
            | HL.Op(ICmp(W64, Lt), [left; right])
            | HL.Op(ICmpU(W64, Lt), [left; right]) ->
                isZero left && isParamLength right
            | HL.Op(ICmp(W64, Ne), [left; right])
            | HL.Op(ICmpU(W64, Ne), [left; right]) ->
                (isParamLength left && isZero right) || (isZero left && isParamLength right)
            | _ ->
                false
        | _ ->
            false

and private isNonEmptyStringPredicate env fnExpr =
    isSourceNonEmptyStringPredicate fnExpr || isLoweredNonEmptyStringPredicate env fnExpr

and private tryLowerSplitRemoveEmptyFilter env fnExpr (source: LoweredExpr) =
    if not (useFcsSplitRemoveEmptyFastPath()) then
        None
    else
        match source.Shape, source.Expr with
        | JsArrayValue _, HL.Builtin("method_str_split", [str; sep]) when isNonEmptyStringPredicate env fnExpr ->
            Some { Expr = call "method_str_split_remove_empty" [str; sep]; Shape = JsArrayValue StringValue }
        | _ ->
            None

and private lowerArrayFilterValue env fnExpr source =
    match tryLowerSplitRemoveEmptyFilter env fnExpr source with
    | Some lowered ->
        lowered
    | None ->
        let sourceId = freshIdent "array_filter_source"
        let resultId = freshIdent "array_filter_result"
        let lenId = freshIdent "array_filter_len"
        let iId = freshIdent "array_filter_i"
        let itemId = freshIdent "array_filter_item"
        let i = HL.Var iId
        let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
        let applied = lowerApplyFunctionExpr env fnExpr [item]
        let loopBody =
            HL.Let(
                [itemId],
                arrayGetForShape source.Shape (HL.Var sourceId) i,
                HL.Seq(
                    HL.IfRawBool(applied.Expr, arrayPushValue item.Shape (HL.Var resultId) (HL.Var itemId), intLit 0L),
                    HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L]))))

        {
            Expr =
                HL.Let(
                    [sourceId],
                    source.Expr,
                    HL.Let(
                        [resultId],
                        fsharpResizeArrayNew (),
                        HL.Let(
                            [lenId],
                            arrayLengthForShape source.Shape (HL.Var sourceId),
                            HL.Let(
                                [iId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId])) loopBody,
                                    lowerArrayCopyValue { Expr = HL.Var resultId; Shape = ResizeArrayValue item.Shape })))))
            Shape = ArrayValue item.Shape
        }

and private lowerArrayFilterToListValue env fnExpr source chooseMode =
    let sourceId = freshIdent "array_list_filter_source"
    let resultId = freshIdent "array_list_filter_result"
    let lenId = freshIdent "array_list_filter_len"
    let iId = freshIdent "array_list_filter_i"
    let itemId = freshIdent "array_list_filter_item"
    let chosenId = freshIdent "array_list_filter_chosen"
    let i = HL.Var iId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let resultElemShape =
        if chooseMode then
            match applied.Shape with
            | OptionValue elemShape -> elemShape
            | _ -> UnknownValue
        else
            item.Shape
    let keepExpr =
        if chooseMode then
            HL.Let(
                [chosenId],
                applied.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var chosenId),
                    HL.Set(
                        resultId,
                        listConsWithHeadShape
                            (aggregateSlotLoadExprForShape resultElemShape (lowerOptionGetValue (HL.Var chosenId)))
                            (HL.Var resultId)
                            resultElemShape),
                    intLit 0L))
        else
            HL.IfRawBool(applied.Expr, HL.Set(resultId, listConsRaw (HL.Var itemId) (HL.Var resultId)), intLit 0L)
    let loopBody =
        HL.Let(
            [itemId],
            arrayGetForShape source.Shape (HL.Var sourceId) i,
            HL.Seq(
                keepExpr,
                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L]))))
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [resultId],
                    listNilValue,
                    HL.Let(
                        [lenId],
                        arrayLengthForShape source.Shape (HL.Var sourceId),
                        HL.Let(
                            [iId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId])) loopBody,
                                lowerListRevValue (HL.Var resultId))))))
        Shape = ListValue resultElemShape
    }

and private lowerListFilterValue env fnExpr source chooseMode =
    let sourceId = freshIdent "list_filter_source"
    let curId = freshIdent "list_filter_cur"
    let resultId = freshIdent "list_filter_result"
    let itemId = freshIdent "list_filter_item"
    let chosenId = freshIdent "list_filter_chosen"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let resultElemShape =
        if chooseMode then
            match applied.Shape with
            | OptionValue elemShape -> elemShape
            | _ -> UnknownValue
        else
            item.Shape
    let keepExpr =
        if chooseMode then
            HL.Let(
                [chosenId],
                applied.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var chosenId),
                    HL.Set(
                        resultId,
                        listConsWithHeadShape
                            (aggregateSlotLoadExprForShape resultElemShape (lowerOptionGetValue (HL.Var chosenId)))
                            (HL.Var resultId)
                            resultElemShape),
                    intLit 0L))
        else
            HL.IfRawBool(applied.Expr, HL.Set(resultId, listConsRaw (HL.Var itemId) (HL.Var resultId)), intLit 0L)
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        listNilValue,
                        HL.Seq(
                            HL.whileLoop
                                (listIsConsRaw cur)
                                (HL.Let(
                                    [itemId],
                                    listHeadUnchecked cur,
                                    HL.Seq(
                                        keepExpr,
                                        HL.Set(curId, listTailUnchecked cur)))),
                            lowerListRevValue (HL.Var resultId)))))
        Shape = ListValue resultElemShape
    }

and private lowerListFilter env fnExpr listExpr chooseMode =
    lowerListFilterValue env fnExpr (lowerExprWithShape env listExpr) chooseMode

and private lowerListPredicateFoldValue env fnExpr source wantExists =
    let sourceId = freshIdent "list_pred_source"
    let curId = freshIdent "list_pred_cur"
    let resultId = freshIdent "list_pred_result"
    let itemId = freshIdent "list_pred_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let initial = if wantExists then intLit 0L else intLit 1L
    let loopCond =
        if wantExists then
            HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var resultId; intLit 0L])])
        else
            HL.Op(IAnd W64, [listIsConsRaw cur; HL.Var resultId])
    let updateResult =
        if wantExists then
            HL.IfRawBool(applied.Expr, HL.Set(resultId, intLit 1L), intLit 0L)
        else
            HL.IfRawBool(applied.Expr, intLit 0L, HL.Set(resultId, intLit 0L))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        initial,
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    loopCond
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadUnchecked cur),
                                        HL.Seq(
                                            updateResult,
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var resultId)))))
        Shape = int32Shape
    }

and private lowerListPredicateFold env fnExpr listExpr wantExists =
    lowerListPredicateFoldValue env fnExpr (lowerExprWithShape env listExpr) wantExists

and private lowerCollectionFoldValue env fnExpr (state: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "list_fold_source"
    let curId = freshIdent "list_fold_cur"
    let accId = freshIdent "list_fold_acc"
    let itemId = freshIdent "list_fold_item"
    let cur = HL.Var curId
    let acc = { Expr = HL.Var accId; Shape = state.Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [acc; item]
    let resultShape = mergeValueShape state.Shape applied.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [accId],
                        state.Expr,
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadUnchecked cur),
                                        HL.Seq(
                                            HL.Set(accId, applied.Expr),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var accId)))))
        Shape = resultShape
    }

and private lowerCollectionFold env fnExpr stateExpr sourceExpr =
    lowerCollectionFoldValue env fnExpr (lowerExprWithShape env stateExpr) (lowerExprWithShape env sourceExpr)

and private lowerMapFoldValue env fnExpr (state: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "map_fold_source"
    let curId = freshIdent "map_fold_cur"
    let accId = freshIdent "map_fold_acc"
    let itemId = freshIdent "map_fold_item"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let acc = { Expr = HL.Var accId; Shape = state.Shape }
    let key =
        {
            Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet item 0L)
            Shape = keyShape
        }
    let value =
        {
            Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet item 1L)
            Shape = valueShape
        }
    let applied = lowerApplyFunctionExpr env fnExpr [acc; key; value]
    let resultShape = mergeValueShape state.Shape applied.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [accId],
                        state.Expr,
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadUnchecked cur),
                                        HL.Seq(
                                            HL.Set(accId, applied.Expr),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var accId)))))
        Shape = resultShape
    }

and private lowerMapFold env fnExpr stateExpr sourceExpr =
    lowerMapFoldValue env fnExpr (lowerExprWithShape env stateExpr) (lowerExprWithShape env sourceExpr)

and private lowerListFindValue env fnExpr source tryFind =
    let sourceId = freshIdent "list_find_source"
    let curId = freshIdent "list_find_cur"
    let foundId = freshIdent "list_find_found"
    let resultId = freshIdent "list_find_result"
    let itemId = freshIdent "list_find_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let resultValue =
        if tryFind then lowerOptionSomeValue item else HL.Var itemId
    let initialResult =
        if tryFind then lowerOptionNone () else intLit 0L
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [foundId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            initialResult,
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(itemId, listHeadUnchecked cur),
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    applied.Expr,
                                                    HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, resultValue)),
                                                    intLit 0L),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    HL.Var resultId))))))
        Shape = if tryFind then OptionValue item.Shape else item.Shape
    }

and private lowerListFind env fnExpr listExpr tryFind =
    lowerListFindValue env fnExpr (lowerExprWithShape env listExpr) tryFind

and private lowerListTryPickValue env fnExpr source =
    let sourceId = freshIdent "list_trypick_source"
    let curId = freshIdent "list_trypick_cur"
    let foundId = freshIdent "list_trypick_found"
    let resultId = freshIdent "list_trypick_result"
    let itemId = freshIdent "list_trypick_item"
    let pickedId = freshIdent "list_trypick_picked"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let picked = lowerApplyFunctionExpr env fnExpr [item]
    let resultElemShape = optionElementShape picked.Shape
    let pickedValue = HL.Var pickedId
    let pickedPayload =
        {
            Expr = aggregateSlotLoadExprForShape resultElemShape (lowerOptionGetValue pickedValue)
            Shape = resultElemShape
        }
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [foundId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            lowerOptionNone (),
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(itemId, listHeadUnchecked cur),
                                            HL.Seq(
                                                HL.Let(
                                                    [pickedId],
                                                    picked.Expr,
                                                    HL.IfRawBool(
                                                        privateOptionSomeTest pickedValue,
                                                        HL.Seq(
                                                            HL.Set(foundId, intLit 1L),
                                                            HL.Set(resultId, lowerOptionSomeValue pickedPayload)),
                                                        intLit 0L)),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    HL.Var resultId))))))
        Shape = OptionValue resultElemShape
    }

and private literalMapLookupHelperName name =
    sprintf "__fcs_map_tryfind_%s" name

and private tryStringLiteralMapEntries expr =
    let rec listEntries expr =
        match expr with
        | HL.Lit(HL.LInt 0L) ->
            Some []
        | HL.Builtin(name, [head; tail]) when isFsharpListConsCtorName name ->
            match mapEntry head, listEntries tail with
            | Some entry, Some rest -> Some(entry :: rest)
            | _ -> None
        | _ ->
            None
    and mapEntry expr =
        match expr with
        | HL.Builtin(name, [HL.Lit(HL.LString key); value]) when isFsharpTupleCtorName name ->
            Some(key, value)
        | _ ->
            None
    listEntries expr
    |> Option.map (fun entries ->
        let seen = System.Collections.Generic.HashSet<string>()
        entries
        |> List.rev
        |> List.choose (fun (key, value) ->
            if seen.Add key then Some(key, value) else None)
        |> List.rev)

and private tryStringLiteralRgbaMapEntries (entries: (string * HL.Expr) list) =
    let tryByte =
        function
        | HL.Lit(HL.LInt n) when n >= 0L && n <= 255L -> Some n
        | _ -> None
    let tryRgba =
        function
        | HL.Builtin(name, [r; g; b; a]) when isFsharpTupleCtorName name ->
            match tryByte r, tryByte g, tryByte b, tryByte a with
            | Some r, Some g, Some b, Some a ->
                Some(r ||| (g <<< 8) ||| (b <<< 16) ||| (a <<< 24))
            | _ -> None
        | _ -> None
    let rec loop acc entries =
        match entries with
        | [] -> Some(List.rev acc)
        | (key, value) :: rest ->
            match tryRgba value with
            | Some packed -> loop ((key, packed) :: acc) rest
            | None -> None
    loop [] entries

and private lowerStaticStringRgbaMapTryFind tableName (key: LoweredExpr) =
    let keyId = freshIdent "map_find_key"
    let payloadId = freshIdent "map_find_rgba"
    let payload = HL.Var payloadId
    let tupleShape =
        TupleValue [IntValue(W8, Unsigned); IntValue(W8, Unsigned); IntValue(W8, Unsigned); IntValue(W8, Unsigned)]
    let byteAt shift =
        let shifted =
            if shift = 0L then
                payload
            else
                HL.Op(IShrU W64, [payload; intLit shift])
        HL.Op(IAnd W64, [shifted; intLit 255L])
    let tupleValue =
        {
            Expr = fsharpTupleNewWithMask [byteAt 0L; byteAt 8L; byteAt 16L; byteAt 24L] [false; false; false; false]
            Shape = tupleShape
        }
    {
        Expr =
            HL.Let(
                [keyId],
                key.Expr,
                HL.Let(
                    [payloadId],
                    call (LowCodeGen.fsharpStaticStringRgbaMapTryFindPrefix + tableName) [HL.Var keyId],
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Eq), [payload; intLit -1L]),
                        lowerOptionNone (),
                        lowerOptionSomeValue tupleValue)))
        Shape = OptionValue tupleShape
    }

and private lowerStringLiteralMapTryFind (key: LoweredExpr) valueShape (entries: (string * HL.Expr) list) =
    let keyId = freshIdent "map_find_key"
    let lenId = freshIdent "map_find_len"
    let firstId = freshIdent "map_find_first"
    let keyValue = { Expr = HL.Var keyId; Shape = StringValue }
    let stringLength value =
        let builtin =
            if useFSharpUncheckedStringBuiltins() then
                "fsharp_string_length_unchecked_value"
            elif useFSharpFastStringBuiltins() then
                "fsharp_string_length_value"
            else
                "js_string_length_value"
        call builtin [value]
    let stringCharAt value index =
        let builtin =
            if useFSharpUncheckedStringBuiltins() then
                "fsharp_string_char_code_at_unchecked"
            elif useFSharpFastStringBuiltins() then
                "fsharp_string_char_code_at"
            else
                "js_string_char_code_at"
        call builtin [value; intLit index]
    let literalStringEq (literal: string) =
        if useFSharpFastStringBuiltins() && useFcsLiteralStringMapEqLit() then
            let charArgs =
                literal
                |> Seq.map (fun ch -> intLit (int64 (int ch)))
                |> Seq.toList
            HL.Op(ICmp(W64, Eq), [call (fSharpStringEqLiteralBuiltinName()) (keyValue.Expr :: intLit (int64 literal.Length) :: charArgs); intLit 1L])
        else
            eqExpr keyValue { Expr = HL.Lit(HL.LString literal); Shape = StringValue }
    let rec buildExact (entries: (string * HL.Expr) list) =
        match entries with
        | [] -> lowerOptionNone ()
        | (literal, value) :: rest ->
            HL.IfRawBool(
                literalStringEq literal,
                lowerOptionSomeValue { Expr = value; Shape = valueShape },
                buildExact rest)
    let buildDispatched (entries: (string * HL.Expr) list) =
        let rec byLength (groups: (int * (string * HL.Expr) list) list) =
            match groups with
            | [] -> lowerOptionNone ()
            | (len, bucket) :: rest ->
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Eq), [HL.Var lenId; intLit (int64 len)]),
                    byFirstChar bucket,
                    byLength rest)
        and byFirstChar (bucket: (string * HL.Expr) list) =
            if List.length bucket < 4 || (bucket |> List.exists (fun (literal, _) -> literal.Length = 0)) then
                buildExact bucket
            else
                let groups =
                    bucket
                    |> List.groupBy (fun (literal, _) -> int64 (int literal.[0]))
                if List.length groups <= 1 then
                    buildExact bucket
                else
                    let rec loop (groups: (int64 * (string * HL.Expr) list) list) =
                        match groups with
                        | [] -> lowerOptionNone ()
                        | (first, bucket) :: rest ->
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Eq), [HL.Var firstId; intLit first]),
                                buildExact bucket,
                                loop rest)
                    loop groups
        entries
        |> List.groupBy (fun (literal, _) -> literal.Length)
        |> byLength
    let body =
        if useFcsLiteralStringMapDispatch() && List.length entries >= 16 then
            HL.Let(
                [lenId],
                stringLength keyValue.Expr,
                HL.Let(
                    [firstId],
                    stringCharAt keyValue.Expr 0L,
                    buildDispatched entries))
        else
            buildExact entries
    {
        Expr = HL.Let([keyId], key.Expr, body)
        Shape = OptionValue valueShape
    }

and private tryTopValueStringLiteralMapName (env: LowerEnv) (source: LoweredExpr) =
    match source.Expr with
    | HL.Var id ->
        let name = Js.IR.Ident.name id
        match Map.tryFind name env.TopValues with
        | Some(expr, (MapValue | TypedMapValue _ | ListValue _)) ->
            tryStringLiteralMapEntries expr
            |> Option.map (fun _ -> name)
        | _ -> None
    | _ -> None

and private lowerMapTryFindValue env (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
    let withResultShape (lowered: LoweredExpr) : LoweredExpr =
        { lowered with Shape = mapTryFindResultShape source.Shape }
    let _, valueShape = mapKeyValueShapes source.Shape
    match source.Shape, key.Shape, tryTopValueStringLiteralMapName env source, tryStringLiteralMapEntries source.Expr with
    | (MapValue | TypedMapValue _ | ListValue _), StringValue, Some topName, _ when useFcsLiteralStringMapHelper() ->
        withResultShape {
            Expr = HL.Call(HL.Var(sourceIdent (literalMapLookupHelperName topName)), [key.Expr])
            Shape = UnionValue fsharpOptionUnionName
        }
    | (MapValue | TypedMapValue _ | ListValue _), StringValue, Some _, _ ->
        lowerMapTryFindListValue key source |> withResultShape
    | (MapValue | TypedMapValue _ | ListValue _), StringValue, None, Some entries ->
        lowerStringLiteralMapTryFind key valueShape entries |> withResultShape
    | (MapValue | TypedMapValue _), UnknownValue, _, _ ->
        lowerMapTryFindListValue { key with Shape = StringValue } source |> withResultShape
    | (MapValue | TypedMapValue _ | ListValue _), _, _, _ ->
        lowerMapTryFindListValue key source |> withResultShape
    | _ ->
        lowerMapTryFindArrayValue key source |> withResultShape

and private lowerMapTryFindArrayValue (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
    let sourceId = freshIdent "map_find_source"
    let lenId = freshIdent "map_find_len"
    let iId = freshIdent "map_find_i"
    let foundId = freshIdent "map_find_found"
    let resultId = freshIdent "map_find_result"
    let itemId = freshIdent "map_find_item"
    let i = HL.Var iId
    let item = HL.Var itemId
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let itemKey =
        {
            Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet item 0L)
            Shape = keyShape
        }
    let itemValue =
        {
            Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet item 1L)
            Shape = valueShape
        }
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape (HL.Var sourceId),
                    HL.Let(
                        [iId],
                        intLit 0L,
                        HL.Let(
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                lowerOptionNone (),
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]); HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                        (HL.Let(
                                            [itemId],
                                            arrayGetForShape source.Shape (HL.Var sourceId) i,
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    eqExpr itemKey key,
                                                    HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, lowerOptionSomeValue itemValue)),
                                                    intLit 0L),
                                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = mapTryFindResultShape source.Shape
    }

and private lowerMapTryFindListValue (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
    let sourceId = freshIdent "map_find_source"
    let curId = freshIdent "map_find_cur"
    let foundId = freshIdent "map_find_found"
    let resultId = freshIdent "map_find_result"
    let itemId = freshIdent "map_find_item"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let itemKey =
        {
            Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet item 0L)
            Shape = keyShape
        }
    let itemValue =
        {
            Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet item 1L)
            Shape = valueShape
        }
    {
        Expr =
            let loop =
                HL.whileLoop
                    (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                    (HL.Let(
                        [itemId],
                        listHeadUnchecked cur,
                        HL.Seq(
                            HL.IfRawBool(
                                eqExpr itemKey key,
                                HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, lowerOptionSomeValue itemValue)),
                                intLit 0L),
                            HL.Set(curId, listTailUnchecked cur))))
            HL.Let(
                [sourceId], source.Expr,
                HL.Let(
                    [curId], HL.Var sourceId,
                    HL.Let(
                        [foundId], intLit 0L,
                        HL.Let(
                            [resultId], lowerOptionNone (),
                            HL.Seq(loop, HL.Var resultId)))))
        Shape = mapTryFindResultShape source.Shape
    }

and private lowerMapTryFind env keyExpr mapExpr =
    lowerMapTryFindValue env (lowerExprWithShape env keyExpr) (lowerExprWithShape env mapExpr)

and private lowerMapFindValue env (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
    let found = lowerMapTryFindValue env key source
    let _, valueShape = mapKeyValueShapes source.Shape
    { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue found.Expr); Shape = valueShape }

and private lowerMapFind env keyExpr mapExpr =
    lowerMapFindValue env (lowerExprWithShape env keyExpr) (lowerExprWithShape env mapExpr)

and private lowerMapContainsKeyValue env (key: LoweredExpr) (source: LoweredExpr) =
    let found = lowerMapTryFindValue env key source
    let foundId = freshIdent "map_contains_key_found"
    {
        Expr =
            HL.Let(
                [foundId],
                found.Expr,
                privateOptionSomeTest (HL.Var foundId))
        Shape = int32Shape
    }

and private lowerMapContainsKey env keyExpr mapExpr =
    lowerMapContainsKeyValue env (lowerExprWithShape env keyExpr) (lowerExprWithShape env mapExpr)

and private lowerMapRemoveKeyValue (key: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "map_remove_source"
    let keyId = freshIdent "map_remove_key"
    let curId = freshIdent "map_remove_cur"
    let resultId = freshIdent "map_remove_result"
    let itemId = freshIdent "map_remove_item"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let entryShape = TupleValue [keyShape; valueShape]
    let itemKey =
        {
            Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet item 0L)
            Shape = keyShape
        }
    let keyValue = { key with Expr = HL.Var keyId }
    let loopBody =
        HL.Seq(
            HL.Let(
                [itemId],
                listHeadUnchecked cur,
                HL.IfRawBool(
                    eqExpr itemKey keyValue,
                    intLit 0L,
                    HL.Set(resultId, listConsWithHeadShape item (HL.Var resultId) entryShape))),
            HL.Set(curId, listTailUnchecked cur))
    let body =
        HL.Seq(
            HL.whileLoop (listIsConsRaw cur) loopBody,
            lowerListRevValue (HL.Var resultId))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [keyId],
                    key.Expr,
                    HL.Let(
                        [curId],
                        HL.Var sourceId,
                        HL.Let(
                            [resultId],
                            listNilValue,
                            body))))
        Shape = ListValue entryShape
    }

and private lowerMapChangeValue env (key: LoweredExpr) fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "map_change_source"
    let keyId = freshIdent "map_change_key"
    let currentId = freshIdent "map_change_current"
    let changedId = freshIdent "map_change_changed"
    let baseId = freshIdent "map_change_base"
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let entryShape = TupleValue [keyShape; valueShape]
    let keyValue = { key with Expr = HL.Var keyId }
    let sourceValue = { source with Expr = HL.Var sourceId }
    let current = lowerMapTryFindValue env keyValue sourceValue
    let changed = lowerApplyFunctionExpr env fnExpr [{ Expr = HL.Var currentId; Shape = OptionValue valueShape }]
    let withoutKey = lowerMapRemoveKeyValue keyValue sourceValue
    let newValue =
        {
            Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue (HL.Var changedId))
            Shape = valueShape
        }
    let baseMap = { Expr = HL.Var baseId; Shape = ListValue entryShape }
    let added = lowerMapAddValue keyValue newValue baseMap
    let body =
        HL.IfRawBool(
            privateOptionSomeTest (HL.Var changedId),
            added.Expr,
            HL.Var baseId)
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [keyId],
                    key.Expr,
                    HL.Let(
                        [currentId],
                        current.Expr,
                        HL.Let(
                            [changedId],
                            changed.Expr,
                            HL.Let(
                                [baseId],
                                withoutKey.Expr,
                                body)))))
        Shape = ListValue entryShape
    }

and private lowerMapAddValue (key: LoweredExpr) (value: LoweredExpr) (source: LoweredExpr) =
    let entryShape = TupleValue [key.Shape; value.Shape]
    let entry =
        fsharpTupleNewWithMask
            [aggregateSlotExpr key; aggregateSlotExpr value]
            [aggregateSlotIsGcRoot key.Shape; aggregateSlotIsGcRoot value.Shape]
    {
        Expr = fsharpListConsWithMask entry source.Expr true
        Shape = ListValue entryShape
    }

and private lowerMapAdd env keyExpr valueExpr mapExpr =
    lowerMapAddValue
        (lowerExprWithShape env keyExpr)
        (lowerExprWithShape env valueExpr)
        (lowerExprWithShape env mapExpr)

and private lowerListSkipWhileValue env fnExpr source =
    let sourceId = freshIdent "list_skip_source"
    let curId = freshIdent "list_skip_cur"
    let skippingId = freshIdent "list_skip_skipping"
    let itemId = freshIdent "list_skip_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [skippingId],
                        intLit 1L,
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Var skippingId]))
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadUnchecked cur),
                                        HL.IfRawBool(
                                            applied.Expr,
                                            HL.Set(curId, listTailUnchecked cur),
                                            HL.Set(skippingId, intLit 0L)))),
                                HL.Var curId)))))
        Shape = ListValue item.Shape
    }

and private lowerListSkipWhile env fnExpr listExpr =
    lowerListSkipWhileValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListContainsValue (item: LoweredExpr) (source: LoweredExpr) =
    let itemId = freshIdent "set_contains_item"
    let sourceId = freshIdent "set_contains_source"
    let curId = freshIdent "set_contains_cur"
    let resultId = freshIdent "set_contains_result"
    let valueId = freshIdent "set_contains_value"
    let cur = HL.Var curId
    let itemValue = { item with Expr = HL.Var itemId }
    {
        Expr =
            HL.Let(
                [itemId],
                item.Expr,
                HL.Let(
                    [sourceId],
                    source.Expr,
                    HL.Let(
                        [curId],
                        HL.Var sourceId,
                        HL.Let(
                            [resultId],
                            intLit 0L,
                            HL.Let(
                                [valueId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var resultId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(valueId, listHeadUnchecked cur),
                                            HL.Seq(
                                                HL.IfRawBool(eqExpr { Expr = HL.Var valueId; Shape = item.Shape } itemValue, HL.Set(resultId, intLit 1L), intLit 0L),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    HL.Var resultId))))))
        Shape = int32Shape
    }

and private lowerListContains env itemExpr listExpr =
    lowerListContainsValue (lowerExprWithShape env itemExpr) (lowerExprWithShape env listExpr)

and private lowerArrayContainsValue sourceShape sourceExpr (item: LoweredExpr) =
    let elemShape = mergeValueShape (arrayElementShape sourceShape) item.Shape
    let sourceId = freshIdent "array_contains_source"
    let itemId = freshIdent "array_contains_item"
    let lenId = freshIdent "array_contains_len"
    let indexId = freshIdent "array_contains_i"
    let resultId = freshIdent "array_contains_result"
    let currentId = freshIdent "array_contains_value"
    let i = HL.Var indexId
    let current = { Expr = HL.Var currentId; Shape = elemShape }
    let itemValue = { item with Expr = HL.Var itemId }
    {
        Expr =
            HL.Let(
                [sourceId],
                sourceExpr,
                HL.Let(
                    [itemId],
                    item.Expr,
                    HL.Let(
                        [lenId],
                        arrayLengthForShape sourceShape (HL.Var sourceId),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 0L,
                                HL.Let(
                                    [currentId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.whileLoop
                                            (HL.Op(IAnd W64, [
                                                HL.Op(ICmp(W64, Lt), [i; HL.Var lenId])
                                                HL.Op(ICmp(W64, Eq), [HL.Var resultId; intLit 0L])
                                            ]))
                                            (HL.Seq(
                                                HL.Set(currentId, arrayGetForShape sourceShape (HL.Var sourceId) i),
                                                HL.Seq(
                                                    HL.IfRawBool(eqExpr current itemValue, HL.Set(resultId, intLit 1L), intLit 0L),
                                                    HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                        HL.Var resultId)))))))
        Shape = int32Shape
    }

and private lowerCollectionContainsValue fullName lastName (item: LoweredExpr) (source: LoweredExpr) =
    if isListShape source.Shape
       || fullName = "List.contains"
       || fullName.EndsWith(".List.contains", StringComparison.Ordinal)
       || fullName = "Set.contains"
       || fullName.EndsWith(".Set.contains", StringComparison.Ordinal) then
        lowerListContainsValue item source
    else
        lowerArrayContainsValue source.Shape source.Expr item

and private lowerDictionaryTryGetValue keyShape valueShape dictExpr (key: LoweredExpr) =
    let dictId = freshIdent "dict_get_source"
    let keyId = freshIdent "dict_get_key"
    let indexId = freshIdent "dict_get_i"
    let foundId = freshIdent "dict_get_found"
    let resultId = freshIdent "dict_get_result"
    let entryId = freshIdent "dict_get_entry"
    let i = HL.Var indexId
    let entry = HL.Var entryId
    let entryKey = { Expr = fsharpPackedFieldGet entry 0L; Shape = keyShape }
    let keyValue = { key with Expr = HL.Var keyId }
    {
        Expr =
            HL.Let(
                [dictId],
                dictExpr,
                HL.Let(
                    [keyId],
                    key.Expr,
                    HL.Let(
                        [indexId],
                        HL.Op(ISub W64, [arrayLengthRaw (HL.Var dictId); intLit 1L]),
                        HL.Let(
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(IAnd W64, [
                                            HL.Op(ICmp(W64, Ge), [i; intLit 0L])
                                            HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])
                                        ]))
                                        (HL.Let(
                                            [entryId],
                                            arrayGetRaw (HL.Var dictId) i,
                                            HL.Seq(
                                                HL.IfRawBool(
                                                        eqExpr entryKey keyValue,
                                                        HL.Seq(
                                                            HL.Set(foundId, intLit 1L),
                                                            HL.Set(resultId, aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet entry 1L))),
                                                        intLit 0L),
                                                HL.Set(indexId, HL.Op(ISub W64, [i; intLit 1L]))))),
                                        fsharpTupleNewWithMask
                                            [HL.Var foundId; aggregateSlotExprForShape valueShape (HL.Var resultId)]
                                            [false; aggregateSlotIsGcRoot valueShape]))))))
        Shape = TupleValue [int32Shape; valueShape]
    }

and private lowerDictionaryGetValue keyShape valueShape dictExpr key =
    let found = lowerDictionaryTryGetValue keyShape valueShape dictExpr key
    {
        Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet found.Expr 1L)
        Shape = valueShape
    }

and private lowerDictionarySetValue keyShape valueShape dictExpr (key: LoweredExpr) (value: LoweredExpr) =
    let dictId = freshIdent "dict_set_source"
    let keyId = freshIdent "dict_set_key"
    let valueId = freshIdent "dict_set_value"
    let entry =
        fsharpTupleNewWithMask
            [aggregateSlotExprForShape keyShape (HL.Var keyId); aggregateSlotExprForShape valueShape (HL.Var valueId)]
            [aggregateSlotIsGcRoot keyShape; aggregateSlotIsGcRoot valueShape]
    HL.Let(
        [dictId],
        dictExpr,
        HL.Let(
            [keyId],
            key.Expr,
            HL.Let(
                [valueId],
                value.Expr,
                emitIgnored (arrayPush (HL.Var dictId) entry) (intLit 0L))))

and private lowerHashSetAdd elemShape setExpr (item: LoweredExpr) =
    let setId = freshIdent "hashset_add_source"
    let itemId = freshIdent "hashset_add_item"
    let containsId = freshIdent "hashset_add_contains"
    let itemValue = { item with Expr = HL.Var itemId }
    {
        Expr =
            HL.Let(
                [setId],
                setExpr,
                HL.Let(
                    [itemId],
                    item.Expr,
                    HL.Let(
                        [containsId],
                        (lowerArrayContainsValue (HashSetValue elemShape) (HL.Var setId) itemValue).Expr,
                        HL.IfRawBool(
                            HL.Var containsId,
                            intLit 0L,
                            HL.Seq(arrayPushValue elemShape (HL.Var setId) (HL.Var itemId), intLit 1L)))))
        Shape = int32Shape
    }

and private lowerArrayInitValue env elemShape length fnExpr =
    let len = length.Expr
    let lenId = freshIdent "array_init_len"
    let resultId = freshIdent "array_init_result"
    let indexId = freshIdent "array_init_i"
    let valueId = freshIdent "array_init_value"
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let value = lowerApplyFunctionExpr env fnExpr [index]
    let resultElemShape = mergeValueShape elemShape value.Shape
    {
        Expr =
            HL.Let(
                [lenId],
                len,
                HL.Let(
                    [resultId],
                    fsharpFixedArrayAlloc resultElemShape (HL.Var lenId),
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [valueId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                    (HL.Seq(
                                        HL.Set(valueId, value.Expr),
                                        HL.Seq(
                                            fsharpArraySetRawForShape resultElemShape (HL.Var resultId) (HL.Var indexId) (HL.Var valueId),
                                            HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L]))))),
                                HL.Var resultId)))))
        Shape = ArrayValue resultElemShape
    }

and private lowerArrayCreateValue elemShape (length: LoweredExpr) (value: LoweredExpr) =
    let lenId = freshIdent "array_create_len"
    let valueId = freshIdent "array_create_value"
    let resultId = freshIdent "array_create_result"
    let indexId = freshIdent "array_create_i"
    let resultElemShape = mergeValueShape elemShape value.Shape
    {
        Expr =
            HL.Let(
                [lenId],
                length.Expr,
                HL.Let(
                    [valueId],
                    value.Expr,
                    HL.Let(
                        [resultId],
                        fsharpFixedArrayAlloc resultElemShape (HL.Var lenId),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Seq(
                                HL.whileLoop
                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                    (HL.Seq(
                                        fsharpArraySetRawForShape resultElemShape (HL.Var resultId) (HL.Var indexId) (HL.Var valueId),
                                        HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])))),
                                HL.Var resultId)))))
        Shape = ArrayValue resultElemShape
    }

and private lowerArrayMapValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "array_map_source"
    let lenId = freshIdent "array_map_len"
    let resultId = freshIdent "array_map_result"
    let indexId = freshIdent "array_map_i"
    let valueId = freshIdent "array_map_value"
    let i = HL.Var indexId
    let item = { Expr = arrayGetForShape source.Shape (HL.Var sourceId) i; Shape = arrayElementShape source.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [item]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape (HL.Var sourceId),
                    HL.Let(
                        [resultId],
                        fsharpFixedArrayAlloc mapped.Shape (HL.Var lenId),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Let(
                                [valueId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(valueId, mapped.Expr),
                                            HL.Seq(
                                                fsharpArraySetRawForShape mapped.Shape (HL.Var resultId) i (HL.Var valueId),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = ArrayValue mapped.Shape
    }

and private lowerArrayMapiValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "array_mapi_source"
    let lenId = freshIdent "array_mapi_len"
    let resultId = freshIdent "array_mapi_result"
    let indexId = freshIdent "array_mapi_i"
    let valueId = freshIdent "array_mapi_value"
    let i = HL.Var indexId
    let index = { Expr = i; Shape = int32Shape }
    let item = { Expr = arrayGetForShape source.Shape (HL.Var sourceId) i; Shape = arrayElementShape source.Shape }
    let mapped = lowerApplyFunctionExpr env fnExpr [index; item]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape (HL.Var sourceId),
                    HL.Let(
                        [resultId],
                        fsharpFixedArrayAlloc mapped.Shape (HL.Var lenId),
                        HL.Let(
                            [indexId],
                            intLit 0L,
                            HL.Let(
                                [valueId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(valueId, mapped.Expr),
                                            HL.Seq(
                                                fsharpArraySetRawForShape mapped.Shape (HL.Var resultId) i (HL.Var valueId),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = ArrayValue mapped.Shape
    }

and private typeAppArgShapes env expr =
    let rec unwrap e =
        match caseName e with
        | "Paren"
        | "Typed" -> unwrap (firstExprField e)
        | _ -> e
    let expr = unwrap expr
    if caseName expr = "TypeApp" then
        let _, fields = unionCaseAndFields expr
        tryField "typeArgs" fields
        |> Option.bind tryAsList
        |> Option.defaultValue []
        |> List.map (typeNameOfSynType >> shapeOfType env.Types)
    else
        []

and private lowerUnitThunkBody env thunkExpr : LoweredExpr =
    let thunkExpr = stripSynExprWrapper thunkExpr
    match caseName thunkExpr with
    | "Lambda" ->
        let _, fields = unionCaseAndFields thunkExpr
        let body =
            tryField "body" fields
            |> Option.orElseWith (fun () -> exprChildFields thunkExpr |> List.tryLast |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "lock thunk lambda had no body; fields=%s" (describeFields fields))
        lowerExprWithShape env body
    | _ ->
        { Expr = HL.Call(lowerExpr env thunkExpr, []); Shape = UnknownValue }

and private lowerLockExpression env argExprs =
    match argExprs with
    | [lockExpr; thunkExpr] ->
        let lockValue = lowerExpr env lockExpr
        let body = lowerUnitThunkBody env thunkExpr
        { body with Expr = emitIgnored lockValue body.Expr }
    | _ ->
        failwithf "lock expected a lock object and thunk, got %d arguments" argExprs.Length

and private tryTokenUnionShape (env: LowerEnv) =
    env.Types.Unions
    |> Map.tryFind "Token"
    |> Option.orElseWith (fun () ->
        env.Types.UnionCases
        |> Map.tryPick (fun caseName unionName ->
            if caseName.StartsWith("T", StringComparison.Ordinal) then
                env.Types.Unions |> Map.tryFind unionName
            else
                None))

and private tryTokenEofValue (env: LowerEnv) =
    env.Types.UnionCases
    |> Map.tryFind "TEof"
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun caseShape -> caseShape.Name = "TEof" && List.isEmpty caseShape.Fields)
            |> Option.map (fun caseShape ->
                {
                    Expr =
                        if isCompactPrivateUnion unionName && useFSharpImmediateNullaryUnions() then
                            intLit (smi caseShape.Tag)
                        else
                            fsharpUnionNew env.Types unionName caseShape [intLit (smi caseShape.Tag)]
                    Shape = UnionValue unionName
                })))

and private tryTokenCaseTag (env: LowerEnv) caseName =
    env.Types.UnionCases
    |> Map.tryFind caseName
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun caseShape -> caseShape.Name = caseName)
            |> Option.map (fun caseShape -> unionShape, caseShape)))

and private parserStateFields stateRecord =
    let tokensField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Tokens")
    let posField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Pos")
    match tokensField, posField with
    | Some tokensField, Some posField -> Some(stateRecord, tokensField, posField)
    | _ -> None

and private tryParserStateFieldsFor env stateShape =
    match recordShapeNameAndArgs stateShape with
    | Some(recordName, _) ->
        tryFindRecordShapeByName env.Types recordName
        |> Option.bind parserStateFields
    | None ->
        tryRecordWithFields env.Types ["Tokens"; "Pos"]
        |> Option.bind parserStateFields

and private tryParserStateFields env =
    tryRecordWithFields env.Types ["Tokens"; "Pos"]
    |> Option.bind parserStateFields

and private tryParserStateFieldsForValue env (state: LoweredExpr) =
    tryParserStateFieldsFor env state.Shape

and private lexerStateFields stateRecord =
    let inputField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Input" && field.TypeName = "string")
    let posField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Pos")
    match inputField, posField with
    | Some inputField, Some posField -> Some(stateRecord, inputField, posField)
    | _ -> None

and private tryLexerStateFieldsFor env stateShape =
    match recordShapeNameAndArgs stateShape with
    | Some(recordName, _) ->
        tryFindRecordShapeByName env.Types recordName
        |> Option.bind lexerStateFields
    | None ->
        None

and private tryLexerStateFieldsForValue env (state: LoweredExpr) =
    tryLexerStateFieldsFor env state.Shape

and private lexerStateInputAndPos stateRecord stateValue inputField posField =
    let input = recordFieldRawGet stateRecord inputField stateValue
    let pos = untagFromHiddenSlot "int64" (recordFieldRawGet stateRecord posField stateValue)
    input, pos

and private lexerInputLength input =
    call "fsharp_string_length_unchecked_value" [input]

and private tryLowerLexerAtEnd env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryLexerStateFieldsForValue env state
    |> Option.map (fun (stateRecord, inputField, posField) ->
        let stateId = freshIdent "lexer_state"
        let stateValue = HL.Var stateId
        let input, pos = lexerStateInputAndPos stateRecord stateValue inputField posField
        {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.Op(ICmp(W64, Ge), [pos; lexerInputLength input]))
            Shape = int32Shape
        })

and private tryLowerLexerPeek env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryLexerStateFieldsForValue env state
    |> Option.map (fun (stateRecord, inputField, posField) ->
        let stateId = freshIdent "lexer_state"
        let stateValue = HL.Var stateId
        let input, pos = lexerStateInputAndPos stateRecord stateValue inputField posField
        {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Ge), [pos; lexerInputLength input]),
                        intLit 0L,
                        call "fsharp_string_char_code_at_unchecked" [input; pos]))
            Shape = CharValue
        })

and private tryLowerLexerAdvance env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryLexerStateFieldsForValue env state
    |> Option.map (fun (stateRecord, inputField, posField) ->
        let stateId = freshIdent "lexer_state"
        let charId = freshIdent "lexer_char"
        let stateValue = HL.Var stateId
        let input, pos = lexerStateInputAndPos stateRecord stateValue inputField posField
        let nextPos = tagForHiddenSlot "int64" (HL.Op(IAdd W64, [pos; intLit 1L]))
        {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.Let(
                        [charId],
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Ge), [pos; lexerInputLength input]),
                            intLit 0L,
                            call "fsharp_string_char_code_at_unchecked" [input; pos]),
                        emitIgnored
                            (recordFieldSet stateRecord posField stateValue nextPos)
                            (HL.Var charId)))
            Shape = CharValue
        })

and private parserStateTokensAndPos stateRecord stateValue tokensField posField =
    let tokens = recordFieldRawGet stateRecord tokensField stateValue
    let pos = untagFromHiddenSlot "int64" (recordFieldRawGet stateRecord posField stateValue)
    tokens, pos

and private parserTokenElementShape env =
    match tryTokenUnionShape env with
    | Some tokenUnion -> UnionValue tokenUnion.Name
    | None -> UnknownValue

and private parserTokensLength tokens =
    fsharpArrayLengthRaw tokens

and private parserTokensGet env tokens pos =
    fsharpArrayGetRaw (parserTokenElementShape env) tokens pos

and private tryLowerParserAtEnd env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryParserStateFieldsForValue env state
    |> Option.map (fun (stateRecord, tokensField, posField) ->
        let stateId = freshIdent "parser_state"
        let stateValue = HL.Var stateId
        let tokens, pos = parserStateTokensAndPos stateRecord stateValue tokensField posField
        {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens]))
            Shape = int32Shape
        })

and private tryLowerParserPeek env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryParserStateFieldsForValue env state
    |> Option.map (fun (stateRecord, tokensField, posField) ->
        let stateId = freshIdent "parser_state"
        let stateValue = HL.Var stateId
        let tokens, pos = parserStateTokensAndPos stateRecord stateValue tokensField posField
        {
            Expr =
                HL.Let(
                            [stateId],
                            state.Expr,
                            HL.IfRawBool(
                        HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens]),
                        lowerOptionNone (),
                        lowerOptionSomeValue { Expr = parserTokensGet env tokens pos; Shape = parserTokenElementShape env }))
            Shape = OptionValue (parserTokenElementShape env)
        })

and private tryLowerParserAdvance env stateExpr =
    let state = lowerExprWithShape env stateExpr
    tryParserStateFieldsForValue env state
    |> Option.map (fun (stateRecord, tokensField, posField) ->
        let stateId = freshIdent "parser_state"
        let tokId = freshIdent "parser_advance_token"
        let stateValue = HL.Var stateId
        let tokens, pos = parserStateTokensAndPos stateRecord stateValue tokensField posField
        let atEnd = HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens])
        let nextPos = tagForHiddenSlot "int64" (HL.Op(IAdd W64, [pos; intLit 1L]))
        {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.IfRawBool(
                        atEnd,
                        lowerOptionNone (),
                        HL.Let(
                            [tokId],
                            parserTokensGet env tokens pos,
                            emitIgnored
                                (recordFieldSet stateRecord posField stateValue nextPos)
                                (lowerOptionSomeValue { Expr = HL.Var tokId; Shape = parserTokenElementShape env }))))
            Shape = OptionValue (parserTokenElementShape env)
        })

and private tryLowerParserTokenPeekOrEofValue env (state: LoweredExpr) =
    match tryParserStateFieldsForValue env state, tryTokenEofValue env with
    | Some(stateRecord, tokensField, posField), Some eofValue ->
        let stateId = freshIdent "parser_state"
        let tokensId = freshIdent "parser_tokens"
        let posId = freshIdent "parser_pos"
        let stateValue = HL.Var stateId
        let tokens = HL.Var tokensId
        let pos = HL.Var posId
        Some {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.Let(
                        [tokensId],
                        recordFieldRawGet stateRecord tokensField stateValue,
                        HL.Let(
                            [posId],
                            untagFromHiddenSlot "int64" (recordFieldRawGet stateRecord posField stateValue),
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens]),
                                eofValue.Expr,
                                parserTokensGet env tokens pos))))
            Shape = eofValue.Shape
        }
    | _ -> None

and private tryLowerParserTokenPeekOrEof env stateExpr =
    tryLowerParserTokenPeekOrEofValue env (lowerExprWithShape env stateExpr)

and private tryLowerParserTokenAdvanceOrEofValue env (state: LoweredExpr) =
    match tryParserStateFieldsForValue env state, tryTokenEofValue env with
    | Some(stateRecord, tokensField, posField), Some eofValue ->
        let stateId = freshIdent "parser_state"
        let tokensId = freshIdent "parser_tokens"
        let posId = freshIdent "parser_pos"
        let tokId = freshIdent "parser_advance_token"
        let stateValue = HL.Var stateId
        let tokens = HL.Var tokensId
        let pos = HL.Var posId
        let atEnd = HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens])
        let nextPos = tagForHiddenSlot "int64" (HL.Op(IAdd W64, [pos; intLit 1L]))
        Some {
            Expr =
                HL.Let(
                    [stateId],
                    state.Expr,
                    HL.Let(
                        [tokensId],
                        recordFieldRawGet stateRecord tokensField stateValue,
                        HL.Let(
                            [posId],
                            untagFromHiddenSlot "int64" (recordFieldRawGet stateRecord posField stateValue),
                            HL.IfRawBool(
                                atEnd,
                                eofValue.Expr,
                                HL.Let(
                                    [tokId],
                                    parserTokensGet env tokens pos,
                                    emitIgnored
                                        (recordFieldSet stateRecord posField stateValue nextPos)
                                        (HL.Var tokId))))))
            Shape = eofValue.Shape
        }
    | _ -> None

and private tryLowerParserTokenAdvanceOrEof env stateExpr =
    tryLowerParserTokenAdvanceOrEofValue env (lowerExprWithShape env stateExpr)

and private tryLowerParserTokenHelperBody env (binding: Binding) =
    match binding.Name, binding.Params with
    | ("cssPeekToken" | "htmlPeekToken"), [stateParam] ->
        let state = {
            Expr = HL.Var(sourceIdent stateParam)
            Shape = Map.tryFind stateParam env.Values |> Option.defaultValue UnknownValue
        }
        tryLowerParserTokenPeekOrEofValue env state
    | ("cssAdvanceToken" | "htmlAdvanceToken"), [stateParam] ->
        let state = {
            Expr = HL.Var(sourceIdent stateParam)
            Shape = Map.tryFind stateParam env.Values |> Option.defaultValue UnknownValue
        }
        tryLowerParserTokenAdvanceOrEofValue env state
    | _ ->
        None

and private tryLowerParserWhitespaceSkipBody env (binding: Binding) =
    match binding.Name, binding.Params with
    | "skipWS", [stateParam] ->
        let state = {
            Expr = HL.Var(sourceIdent stateParam)
            Shape = Map.tryFind stateParam env.Values |> Option.defaultValue UnknownValue
        }
        match tryParserStateFieldsForValue env state, tryTokenCaseTag env "TWhitespace" with
        | Some(stateRecord, tokensField, posField), Some(tokenUnion, whitespaceCase) ->
            let stateId = freshIdent "parser_state"
            let tokensId = freshIdent "parser_tokens"
            let lenId = freshIdent "parser_tokens_len"
            let posId = freshIdent "parser_pos"
            let tokId = freshIdent "parser_token"
            let stateValue = HL.Var stateId
            let tokens = HL.Var tokensId
            let len = HL.Var lenId
            let pos = HL.Var posId
            let nextPos = tagForHiddenSlot "int64" (HL.Op(IAdd W64, [pos; intLit 1L]))
            let loop =
                HL.Loop(
                    HL.Let(
                        [posId],
                        untagFromHiddenSlot "int64" (recordFieldRawGet stateRecord posField stateValue),
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Ge), [pos; len]),
                            HL.Break(0, []),
                            HL.Let(
                                [tokId],
                                parserTokensGet env tokens pos,
                                HL.IfRawBool(
                                    privateUnionCaseTest tokenUnion whitespaceCase (HL.Var tokId),
                                    HL.Seq(
                                        recordFieldSet stateRecord posField stateValue nextPos,
                                        HL.Continue 0),
                                    HL.Break(0, []))))))
            Some {
                Expr =
                    HL.Let(
                        [stateId],
                        state.Expr,
                        HL.Let(
                            [tokensId],
                            recordFieldRawGet stateRecord tokensField stateValue,
                            HL.Let(
                                [lenId],
                                parserTokensLength tokens,
                                HL.Seq(loop, HL.Lit HL.LUndefined))))
                Shape = UnknownValue
            }
        | _ ->
            None
    | _ ->
        None

and private tryLowerParserHelperBody env binding =
    tryLowerParserTokenHelperBody env binding
    |> Option.orElseWith (fun () -> tryLowerParserWhitespaceSkipBody env binding)

and private tryLowerParserCheckValues env (state: LoweredExpr) (expected: LoweredExpr) =
    match tryParserStateFieldsForValue env state, tryTokenUnionShape env with
    | Some(stateRecord, tokensField, posField), Some tokenUnion ->
            let stateId = freshIdent "parser_state"
            let expectedId = freshIdent "parser_token"
            let stateValue = HL.Var stateId
            let tokens, pos = parserStateTokensAndPos stateRecord stateValue tokensField posField
            let atEnd = HL.Op(ICmp(W64, Ge), [pos; parserTokensLength tokens])
            let current = parserTokensGet env tokens pos
            let sameKind =
                HL.Op(
                    ICmp(W64, Eq),
                    [ unionTagValue tokenUnion.Name tokenUnion current
                      unionTagValue tokenUnion.Name tokenUnion (HL.Var expectedId) ])
            {
                Expr =
                    HL.Let(
                        [stateId],
                        state.Expr,
                        HL.Let(
                            [expectedId],
                            expected.Expr,
                            HL.IfRawBool(atEnd, intLit 0L, sameKind)))
                Shape = int32Shape
            }
            |> Some
    | _ ->
        None

and private tryLowerParserCheck env stateExpr tokExpr =
    tryLowerParserCheckValues env (lowerExprWithShape env stateExpr) (lowerExprWithShape env tokExpr)

and private lowerPipeRight env valueExpr fnExpr =
    let value = lowerExprWithShape env valueExpr
    lowerApplyFunctionExpr env fnExpr [value]

and private methodArgumentExprs argExprs =
    match argExprs with
    | [single] ->
        match tupleExprElements single with
        | [] -> argExprs
        | elems -> elems
    | _ -> argExprs

and private jsBoolToRaw expr =
    HL.Op(ICmp(W64, Eq), [expr; intLit 5L])

and private tryLowerTryParseParts (env: LowerEnv) (funcName: string) (argExprs: obj list) =
    let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
    let lastName =
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    if lastName <> "TryParse" then
        None
    else
        let methodArgs = methodArgumentExprs argExprs
        let parseArgs =
            methodArgs
            |> List.filter (unitConst >> not)
            |> List.map (lowerExprWithShape env)
        match parseArgs with
        | value :: _ ->
            let isFloatTryParse =
                funcName.Contains("Double", StringComparison.Ordinal)
                || funcName.Contains("Single", StringComparison.Ordinal)
                || funcName.Contains("float", StringComparison.OrdinalIgnoreCase)
            let radix =
                if funcName.Contains("Int32", StringComparison.Ordinal) && methodArgs.Length >= 3 then Some 16L
                else None
            let parsedTagged =
                if isFloatTryParse then
                    call "to_number" [value.Expr]
                else
                    match radix with
                    | Some r -> call "parseInt_radix" [value.Expr; dwTaggedInt (intLit r)]
                    | None -> call "parseInt" [value.Expr]
            let valueShape = if isFloatTryParse && useFcsRawFloatIntrinsics() then RawFloat64Value elif isFloatTryParse then FloatValue else int32Shape
            Some(parsedTagged, isFloatTryParse, valueShape)
        | [] ->
            None

and private tryParsePayloadExprs isFloatTryParse valueShape parsed =
    let valueOnSuccess =
        if isFloatTryParse && valueShape = RawFloat64Value then taggedNumberToRawFloat64BitsExpr parsed
        elif isFloatTryParse then parsed
        else untagFromHiddenSlot "int64" parsed
    let valueOnFailure =
        if isFloatTryParse && valueShape = RawFloat64Value then rawFloat64BitsLit 0.0
        elif isFloatTryParse then HL.Lit(HL.LFloat 0.0)
        else intLit 0L
    valueOnSuccess, valueOnFailure

and private isFloatShape =
    function
    | FloatValue
    | RawFloat64Value -> true
    | _ -> false

and private anyFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> isFloatShape value.Shape)

and private anyRawFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> value.Shape = RawFloat64Value)

and private taggedNumberToRawInt (value: LoweredExpr) =
    match value.Shape with
    | IntValue _ -> coerceIntExpr W64 value.Expr value.Shape
    | CharValue
    | EnumValue _ -> value.Expr
    | RawFloat64Value -> HL.Intrinsic(FloatToInt, [value.Expr])
    | FloatValue -> call "number_to_int_raw" [value.Expr]
    | _ -> dwUntagInt value.Expr

and private toFloatValue (value: LoweredExpr) =
    match value.Shape with
    | RawFloat64Value -> boxRawFloat64Bits value.Expr
    | FloatValue -> value.Expr
    | IntValue _ -> tagForHiddenSlot "int64" (coerceIntExpr W64 value.Expr value.Shape)
    | StringValue -> call "to_number" [value.Expr]
    | _ -> call "to_number" [value.Expr]

and private toRawFloat64Value (value: LoweredExpr) =
    rawFloat64BitsExprForShape value.Shape value.Expr

and private adaptCallArgumentForParamShape expectedShape (value: LoweredExpr) =
    match expectedShape with
    | RawFloat64Value -> toRawFloat64Value value
    | FloatValue when value.Shape = RawFloat64Value -> toFloatValue value
    | FloatValue when isFloatShape value.Shape -> toFloatValue value
    | _ -> value.Expr

and private functionParamShapesForCall env funcExpr argCount =
    let funcName = expressionName funcExpr |> Option.defaultValue ""
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    [funcName; lastName; resolveAlias env funcName; resolveAlias env lastName]
    |> List.filter (String.IsNullOrWhiteSpace >> not)
    |> List.distinct
    |> List.tryPick (fun name -> Map.tryFind (name, argCount) env.FunctionParamShapes)

and private adaptCallArgumentsForCallee env funcExpr (values: LoweredExpr list) =
    match functionParamShapesForCall env funcExpr values.Length with
    | Some expectedShapes when expectedShapes.Length = values.Length ->
        (expectedShapes, values)
        ||> List.map2 adaptCallArgumentForParamShape
    | _ ->
        values |> List.map _.Expr

and private floatIntrinsicForOp floatOp =
    match floatOp with
    | 0L -> FloatAdd
    | 1L -> FloatSub
    | 2L -> FloatMul
    | 3L -> FloatDiv
    | _ -> FloatSub

and private rawFloatIsNaN bits =
    let exponent = HL.Op(IAnd W64, [HL.Op(IShrU W64, [bits; intLit 52L]); intLit 0x7FFL])
    let mantissa = HL.Op(IAnd W64, [bits; intLit 0x000FFFFFFFFFFFFFL])
    HL.Op(
        IAnd W64,
        [
            HL.Op(ICmp(W64, Eq), [exponent; intLit 0x7FFL])
            HL.Op(ICmp(W64, Ne), [mantissa; intLit 0L])
        ])

and private rawFloatCompareBool floatCmp aBits bBits =
    let cmpId = freshIdent "raw_float_cmp"
    let nan =
        HL.Op(IOr W64, [rawFloatIsNaN aBits; rawFloatIsNaN bBits])
    let cmp = HL.Var cmpId
    let cmpTest =
        match floatCmp with
        | 0L -> HL.Op(ICmp(W64, Lt), [cmp; intLit 0L])
        | 1L -> HL.Op(ICmp(W64, Le), [cmp; intLit 0L])
        | 2L -> HL.Op(ICmp(W64, Gt), [cmp; intLit 0L])
        | 3L -> HL.Op(ICmp(W64, Ge), [cmp; intLit 0L])
        | 4L -> HL.Op(ICmp(W64, Eq), [cmp; intLit 0L])
        | 5L -> HL.Op(ICmp(W64, Ne), [cmp; intLit 0L])
        | _ -> intLit 0L
    HL.IfRawBool(
        nan,
        (if floatCmp = 5L then intLit 1L else intLit 0L),
        HL.Let([cmpId], HL.Intrinsic(FloatCmp, [aBits; bBits]), cmpTest))

and private integerOperationWidth (values: LoweredExpr list) =
    values
    |> List.choose (fun value -> intShapeWidth value.Shape)
    |> function
       | [] -> W64
       | widths -> List.fold widenIntWidth W32 widths

and private integerOperationShape (values: LoweredExpr list) =
    values
    |> List.choose (fun value ->
        match value.Shape with
        | IntValue(width, sign) -> Some(width, sign)
        | CharValue -> Some(W32, Unsigned)
        | _ -> None)
    |> function
       | [] -> IntValue(W64, Signed)
       | (firstWidth, firstSign) :: rest ->
           ((firstWidth, firstSign), rest)
           ||> List.fold (fun (width, sign) (nextWidth, nextSign) ->
               widenIntWidth width nextWidth, mergeIntSign sign nextSign)
           |> fun (width, sign) -> IntValue(width, sign)

and private integerOperands targetWidth (values: LoweredExpr list) =
    values
    |> List.map (fun value -> coerceIntExpr targetWidth value.Expr value.Shape)

and private numericBinary intOp floatOp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when useFcsRawFloatIntrinsics() && anyFloatShape values ->
        let aId = freshIdent "raw_float_a"
        let bId = freshIdent "raw_float_b"
        {
            Expr =
                HL.Let(
                    [aId],
                    toRawFloat64Value a,
                    HL.Let(
                        [bId],
                        toRawFloat64Value b,
                        HL.Intrinsic(floatIntrinsicForOp floatOp, [HL.Var aId; HL.Var bId])))
            Shape = RawFloat64Value
        }
    | [a; b] when anyFloatShape values ->
        { Expr = call "fsharp_float_arith" [intLit floatOp; toFloatValue a; toFloatValue b]; Shape = FloatValue }
    | [a; b] ->
        let shape = integerOperationShape values
        let width = intShapeWidth shape |> Option.defaultValue W64
        { Expr = HL.Op(opWithIntShape shape intOp, integerOperands width values); Shape = shape }
    | _ -> failwithf "numeric operator expected two arguments, got %d" values.Length

and private numericCompare intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when useFcsRawFloatIntrinsics() && anyFloatShape values ->
        let aId = freshIdent "raw_float_cmp_a"
        let bId = freshIdent "raw_float_cmp_b"
        {
            Expr =
                HL.Let(
                    [aId],
                    toRawFloat64Value a,
                    HL.Let(
                        [bId],
                        toRawFloat64Value b,
                        rawFloatCompareBool floatCmp (HL.Var aId) (HL.Var bId)))
            Shape = int32Shape
        }
    | [a; b] when anyFloatShape values ->
        { Expr = call "fsharp_float_compare_raw" [intLit floatCmp; toFloatValue a; toFloatValue b]; Shape = int32Shape }
    | [a; b] ->
        let shape = integerOperationShape values
        let width = intShapeWidth shape |> Option.defaultValue W64
        { Expr = HL.Op(opWithIntShape shape intCmp, integerOperands width values); Shape = int32Shape }
    | _ -> failwithf "numeric comparison expected two arguments, got %d" values.Length

and private numericCompare3Way (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] ->
        let lt = numericCompare (ICmp(W64, Lt)) 0L [a; b]
        let gt = numericCompare (ICmp(W64, Gt)) 2L [a; b]
        {
            Expr =
                HL.IfRawBool(
                    lt.Expr,
                    intLit -1L,
                    HL.IfRawBool(gt.Expr, intLit 1L, intLit 0L))
            Shape = int32Shape
        }
    | _ -> failwithf "compare expected two arguments, got %d" values.Length

and private numericMinMax intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when useFcsRawFloatIntrinsics() && anyFloatShape values ->
        let aId = freshIdent "raw_float_minmax_a"
        let bId = freshIdent "raw_float_minmax_b"
        let aRaw = HL.Var aId
        let bRaw = HL.Var bId
        {
            Expr =
                HL.Let(
                    [aId],
                    toRawFloat64Value a,
                    HL.Let(
                        [bId],
                        toRawFloat64Value b,
                        HL.IfRawBool(rawFloatCompareBool floatCmp aRaw bRaw, aRaw, bRaw)))
            Shape = RawFloat64Value
        }
    | [a; b] when anyFloatShape values ->
        let aFloat = toFloatValue a
        let bFloat = toFloatValue b
        { Expr = HL.IfRawBool(call "fsharp_float_compare_raw" [intLit floatCmp; aFloat; bFloat], aFloat, bFloat); Shape = FloatValue }
    | [a; b] ->
        let shape = integerOperationShape values
        let width = intShapeWidth shape |> Option.defaultValue W64
        let operands = integerOperands width values
        { Expr = HL.IfRawBool(HL.Op(opWithIntShape shape intCmp, operands), operands.[0], operands.[1]); Shape = shape }
    | _ -> failwithf "min/max expected two arguments, got %d" values.Length

and private numericUnaryNeg (value: LoweredExpr) : LoweredExpr =
    match value.Shape with
    | RawFloat64Value ->
        { Expr = HL.Op(IXor W64, [value.Expr; intLit Int64.MinValue]); Shape = RawFloat64Value }
    | FloatValue ->
        if useFcsRawFloatIntrinsics() then
            let raw = toRawFloat64Value value
            { Expr = HL.Op(IXor W64, [raw; intLit Int64.MinValue]); Shape = RawFloat64Value }
        else
            { Expr = call "fsharp_float_arith" [intLit 1L; HL.Lit(HL.LFloat 0.0); toFloatValue value]; Shape = FloatValue }
    | IntValue(width, _) ->
        let shape = IntValue(width, Signed)
        { Expr = HL.Op(ISub width, [intLit 0L; coerceIntExpr width value.Expr value.Shape]); Shape = shape }
    | _ ->
        let shape = IntValue(W64, Signed)
        { Expr = HL.Op(ISub W64, [intLit 0L; coerceIntExpr W64 value.Expr value.Shape]); Shape = shape }

and private numericZeroExprForShape shape =
    match shape with
    | RawFloat64Value -> rawFloat64BitsLit 0.0
    | FloatValue -> HL.Lit(HL.LFloat 0.0)
    | _ -> intLit 0L

and private numericAccumulatorShape elemShape =
    match elemShape with
    | FloatValue when useFcsRawFloatIntrinsics() -> RawFloat64Value
    | shape -> shape

and private lowerIndexedCollectionSumValue (source: LoweredExpr) =
    let sourceId = freshIdent "collection_sum_source"
    let lenId = freshIdent "collection_sum_len"
    let indexId = freshIdent "collection_sum_index"
    let resultId = freshIdent "collection_sum_result"
    let itemId = freshIdent "collection_sum_item"
    let sourceValue = HL.Var sourceId
    let index = HL.Var indexId
    let elemShape = arrayElementShape source.Shape
    let resultShape = numericAccumulatorShape elemShape
    let current = { Expr = HL.Var resultId; Shape = resultShape }
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let sum = numericBinary (IAdd W64) 0L [current; item]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape sourceValue,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            numericZeroExprForShape resultShape,
                            HL.Let(
                                [itemId],
                                numericZeroExprForShape elemShape,
                                HL.Seq(
                                    HL.whileLoop
                                        (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                            HL.Seq(
                                                HL.Set(resultId, sum.Expr),
                                                HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = sum.Shape
    }

and private lowerListSumValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_sum_source"
    let curId = freshIdent "list_sum_cur"
    let resultId = freshIdent "list_sum_result"
    let itemId = freshIdent "list_sum_item"
    let elemShape = arrayElementShape source.Shape
    let resultShape = numericAccumulatorShape elemShape
    let cur = HL.Var curId
    let current = { Expr = HL.Var resultId; Shape = resultShape }
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let sum = numericBinary (IAdd W64) 0L [current; item]
    let loopBody =
        HL.Seq(
            HL.Set(itemId, aggregateSlotLoadExprForShape elemShape (listHeadUnchecked cur)),
            HL.Seq(
                HL.Set(resultId, sum.Expr),
                HL.Set(curId, listTailUnchecked cur)))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        numericZeroExprForShape resultShape,
                        HL.Let(
                            [itemId],
                            numericZeroExprForShape elemShape,
                            HL.Seq(
                                HL.whileLoop (listIsConsRaw cur) loopBody,
                                HL.Var resultId)))))
        Shape = sum.Shape
    }

and private lowerCollectionSumValue source =
    if isListShape source.Shape then
        lowerListSumValue source
    else
        lowerIndexedCollectionSumValue source

and private lowerIndexedCollectionSumByValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "collection_sumby_source"
    let lenId = freshIdent "collection_sumby_len"
    let indexId = freshIdent "collection_sumby_index"
    let resultId = freshIdent "collection_sumby_result"
    let itemId = freshIdent "collection_sumby_item"
    let valueId = freshIdent "collection_sumby_value"
    let sourceValue = HL.Var sourceId
    let index = HL.Var indexId
    let elemShape = arrayElementShape source.Shape
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let selected = lowerApplyFunctionExpr env fnExpr [item]
    let resultShape = numericAccumulatorShape selected.Shape
    let current = { Expr = HL.Var resultId; Shape = resultShape }
    let selectedValue = { Expr = HL.Var valueId; Shape = selected.Shape }
    let sum = numericBinary (IAdd W64) 0L [current; selectedValue]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape sourceValue,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            numericZeroExprForShape resultShape,
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Let(
                                    [valueId],
                                    numericZeroExprForShape selected.Shape,
                                    HL.Seq(
                                        HL.whileLoop
                                            (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                            (HL.Seq(
                                                HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                                HL.Seq(
                                                    HL.Set(valueId, selected.Expr),
                                                    HL.Seq(
                                                        HL.Set(resultId, sum.Expr),
                                                        HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L])))))),
                                        HL.Var resultId)))))))
        Shape = sum.Shape
    }

and private lowerListSumByValue env fnExpr (source: LoweredExpr) =
    let sourceId = freshIdent "list_sumby_source"
    let curId = freshIdent "list_sumby_cur"
    let resultId = freshIdent "list_sumby_result"
    let itemId = freshIdent "list_sumby_item"
    let valueId = freshIdent "list_sumby_value"
    let elemShape = arrayElementShape source.Shape
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let selected = lowerApplyFunctionExpr env fnExpr [item]
    let resultShape = numericAccumulatorShape selected.Shape
    let current = { Expr = HL.Var resultId; Shape = resultShape }
    let selectedValue = { Expr = HL.Var valueId; Shape = selected.Shape }
    let sum = numericBinary (IAdd W64) 0L [current; selectedValue]
    let loopBody =
        HL.Seq(
            HL.Set(itemId, listHeadUnchecked cur),
            HL.Seq(
                HL.Set(valueId, selected.Expr),
                HL.Seq(
                    HL.Set(resultId, sum.Expr),
                    HL.Set(curId, listTailUnchecked cur))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [resultId],
                        numericZeroExprForShape resultShape,
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Let(
                                [valueId],
                                numericZeroExprForShape selected.Shape,
                                HL.Seq(
                                    HL.whileLoop (listIsConsRaw cur) loopBody,
                                    HL.Var resultId))))))
        Shape = sum.Shape
    }

and private lowerCollectionSumByValue env fnExpr source =
    if isListShape source.Shape then
        lowerListSumByValue env fnExpr source
    else
        lowerIndexedCollectionSumByValue env fnExpr source

and private lowerCollectionSumBy env fnExpr sourceExpr =
    lowerCollectionSumByValue env fnExpr (lowerExprWithShape env sourceExpr)

and private lowerArrayMinMaxValue intCmp floatCmp (source: LoweredExpr) =
    let sourceId = freshIdent "array_minmax_source"
    let lenId = freshIdent "array_minmax_len"
    let indexId = freshIdent "array_minmax_index"
    let initializedId = freshIdent "array_minmax_initialized"
    let resultId = freshIdent "array_minmax_result"
    let itemId = freshIdent "array_minmax_item"
    let sourceValue = HL.Var sourceId
    let index = HL.Var indexId
    let elemShape = arrayElementShape source.Shape
    let current = { Expr = HL.Var resultId; Shape = elemShape }
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let selected = numericMinMax intCmp floatCmp [current; item]
    let updateResult =
        HL.IfRawBool(
            HL.Var initializedId,
            HL.Set(resultId, selected.Expr),
            HL.Seq(HL.Set(resultId, HL.Var itemId), HL.Set(initializedId, intLit 1L)))
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape sourceValue,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [initializedId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 0L,
                                HL.Let(
                                    [itemId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.whileLoop
                                            (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                            (HL.Seq(
                                                HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                                HL.Seq(updateResult, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))),
                                        HL.Var resultId)))))))
        Shape = elemShape
    }

and private lowerListMinMaxValue intCmp floatCmp (source: LoweredExpr) =
    let sourceId = freshIdent "list_minmax_source"
    let curId = freshIdent "list_minmax_cur"
    let initializedId = freshIdent "list_minmax_initialized"
    let resultId = freshIdent "list_minmax_result"
    let itemId = freshIdent "list_minmax_item"
    let elemShape = arrayElementShape source.Shape
    let cur = HL.Var curId
    let current = { Expr = HL.Var resultId; Shape = elemShape }
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let selected = numericMinMax intCmp floatCmp [current; item]
    let updateResult =
        HL.IfRawBool(
            HL.Var initializedId,
            HL.Set(resultId, selected.Expr),
            HL.Seq(HL.Set(resultId, HL.Var itemId), HL.Set(initializedId, intLit 1L)))
    let loopBody =
        HL.Seq(
            HL.Set(itemId, listHeadUnchecked cur),
            HL.Seq(updateResult, HL.Set(curId, listTailUnchecked cur)))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [initializedId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            intLit 0L,
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop (listIsConsRaw cur) loopBody,
                                    HL.Var resultId))))))
        Shape = elemShape
    }

and private lowerIndexedCollectionMinMaxByValue env fnExpr intCmp floatCmp (source: LoweredExpr) =
    let sourceId = freshIdent "array_minmaxby_source"
    let lenId = freshIdent "array_minmaxby_len"
    let indexId = freshIdent "array_minmaxby_index"
    let initializedId = freshIdent "array_minmaxby_initialized"
    let resultId = freshIdent "array_minmaxby_result"
    let resultKeyId = freshIdent "array_minmaxby_result_key"
    let itemId = freshIdent "array_minmaxby_item"
    let keyId = freshIdent "array_minmaxby_key"
    let sourceValue = HL.Var sourceId
    let index = HL.Var indexId
    let elemShape = arrayElementShape source.Shape
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let key = lowerApplyFunctionExpr env fnExpr [item]
    let candidateKey = { key with Expr = HL.Var keyId }
    let currentKey = { key with Expr = HL.Var resultKeyId }
    let shouldReplace = numericCompare intCmp floatCmp [candidateKey; currentKey]
    let replaceCandidate =
        HL.Seq(
            HL.Set(resultId, HL.Var itemId),
            HL.Set(resultKeyId, HL.Var keyId))
    let updateResult =
        HL.IfRawBool(
            HL.Var initializedId,
            HL.IfRawBool(shouldReplace.Expr, replaceCandidate, intLit 0L),
            HL.Seq(replaceCandidate, HL.Set(initializedId, intLit 1L)))
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape sourceValue,
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [initializedId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 0L,
                                HL.Let(
                                    [resultKeyId],
                                    numericZeroExprForShape key.Shape,
                                    HL.Let(
                                        [itemId],
                                        intLit 0L,
                                        HL.Let(
                                            [keyId],
                                            numericZeroExprForShape key.Shape,
                                            HL.Seq(
                                                HL.whileLoop
                                                    (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                                    (HL.Seq(
                                                        HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                                        HL.Seq(
                                                            HL.Set(keyId, key.Expr),
                                                            HL.Seq(updateResult, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L])))))),
                                                HL.Var resultId)))))))))
        Shape = elemShape
    }

and private lowerListMinMaxByValue env fnExpr intCmp floatCmp (source: LoweredExpr) =
    let sourceId = freshIdent "list_minmaxby_source"
    let curId = freshIdent "list_minmaxby_cur"
    let initializedId = freshIdent "list_minmaxby_initialized"
    let resultId = freshIdent "list_minmaxby_result"
    let resultKeyId = freshIdent "list_minmaxby_result_key"
    let itemId = freshIdent "list_minmaxby_item"
    let keyId = freshIdent "list_minmaxby_key"
    let elemShape = arrayElementShape source.Shape
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let key = lowerApplyFunctionExpr env fnExpr [item]
    let candidateKey = { key with Expr = HL.Var keyId }
    let currentKey = { key with Expr = HL.Var resultKeyId }
    let shouldReplace = numericCompare intCmp floatCmp [candidateKey; currentKey]
    let replaceCandidate =
        HL.Seq(
            HL.Set(resultId, HL.Var itemId),
            HL.Set(resultKeyId, HL.Var keyId))
    let updateResult =
        HL.IfRawBool(
            HL.Var initializedId,
            HL.IfRawBool(shouldReplace.Expr, replaceCandidate, intLit 0L),
            HL.Seq(replaceCandidate, HL.Set(initializedId, intLit 1L)))
    let loopBody =
        HL.Seq(
            HL.Set(itemId, listHeadUnchecked cur),
            HL.Seq(
                HL.Set(keyId, key.Expr),
                HL.Seq(updateResult, HL.Set(curId, listTailUnchecked cur))))
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [initializedId],
                        intLit 0L,
                        HL.Let(
                            [resultId],
                            intLit 0L,
                            HL.Let(
                                [resultKeyId],
                                numericZeroExprForShape key.Shape,
                                HL.Let(
                                    [itemId],
                                    intLit 0L,
                                    HL.Let(
                                        [keyId],
                                        numericZeroExprForShape key.Shape,
                                        HL.Seq(
                                            HL.whileLoop (listIsConsRaw cur) loopBody,
                                            HL.Var resultId))))))))
        Shape = elemShape
    }

and private lowerCollectionMinMaxByValue env fnExpr source intCmp floatCmp =
    if isFSharpArrayShape source.Shape then
        lowerIndexedCollectionMinMaxByValue env fnExpr intCmp floatCmp source
    else
        lowerListMinMaxByValue env fnExpr intCmp floatCmp source

and private lowerCollectionMinMaxBy env fnExpr sourceExpr intCmp floatCmp =
    lowerCollectionMinMaxByValue env fnExpr (lowerExprWithShape env sourceExpr) intCmp floatCmp

and private numericMinMaxOrPartial intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] ->
        numericMinMax intCmp floatCmp [a; b]
    | [a] ->
        let leftId = freshIdent "partial_minmax_left"
        let rightId = freshIdent "partial_minmax"
        let left = { Expr = HL.Var leftId; Shape = a.Shape }
        let right = { Expr = HL.Var rightId; Shape = a.Shape }
        let result = numericMinMax intCmp floatCmp [left; right]
        { Expr = closureValueWithBindings "partial_minmax_fn" [leftId, a.Expr] [rightId] result.Expr; Shape = UnknownValue }
    | _ ->
        failwithf "min/max expected one or two arguments, got %d" values.Length

and private tryLowerUnicodeUcdCall funcName canonicalFuncName funcIdentTexts lastName loweredArgs =
    let isMember memberName =
        let exact = "Unicode.Ucd." + memberName
        [ funcName; canonicalFuncName; qualifiedName funcIdentTexts ]
        |> List.exists (fun name ->
            name = exact || name.EndsWith("." + exact, StringComparison.Ordinal))
    let codePointArg value =
        coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape
    let oneArg builtin shape =
        match loweredArgs with
        | [codePoint] -> Some { Expr = call builtin [codePointArg codePoint]; Shape = shape }
        | _ -> failwithf "Unicode.Ucd.%s expected one argument, got %d" lastName loweredArgs.Length
    let oneArgScalar builtin =
        oneArg builtin int32Shape
    let oneArgInt builtin =
        oneArg builtin int32Shape
    let oneArgBool builtin =
        oneArg builtin int32Shape
    let oneArgArray builtin =
        oneArg builtin (ArrayValue int32Shape)
    let twoArgValueOption builtin =
        match loweredArgs with
        | [starter; combining] ->
            let resultId = freshIdent "ucd_compose"
            let result = HL.Var resultId
            Some {
                Expr =
                    HL.Let(
                        [resultId],
                        call builtin [codePointArg starter; codePointArg combining],
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Lt), [result; intLit 0L]),
                            lowerValueOptionNone (),
                            lowerValueOptionSomeValue { Expr = result; Shape = int32Shape }))
                Shape = ValueOptionValue int32Shape
            }
        | _ -> failwithf "Unicode.Ucd.%s expected two arguments, got %d" lastName loweredArgs.Length
    match lastName with
    | "generalCategory" when isMember "generalCategory" -> oneArgScalar "fcs_ucd_general_category"
    | "bidiClass" when isMember "bidiClass" -> oneArgScalar "fcs_ucd_bidi_class"
    | "canonicalCombiningClass" when isMember "canonicalCombiningClass" -> oneArgInt "fcs_ucd_canonical_combining_class"
    | "bidiPairedBracketType" when isMember "bidiPairedBracketType" -> oneArgScalar "fcs_ucd_bidi_paired_bracket_type"
    | "bidiPairedBracket" when isMember "bidiPairedBracket" -> oneArgInt "fcs_ucd_bidi_paired_bracket"
    | "bidiMirroringGlyph" when isMember "bidiMirroringGlyph" -> oneArgInt "fcs_ucd_bidi_mirroring_glyph"
    | "script" when isMember "script" -> oneArgScalar "fcs_ucd_script"
    | "joiningType" when isMember "joiningType" -> oneArgScalar "fcs_ucd_joining_type"
    | "joiningGroup" when isMember "joiningGroup" -> oneArgScalar "fcs_ucd_joining_group"
    | "indicSyllabicCategory" when isMember "indicSyllabicCategory" -> oneArgScalar "fcs_ucd_indic_syllabic_category"
    | "indicPositionalCategory" when isMember "indicPositionalCategory" -> oneArgScalar "fcs_ucd_indic_positional_category"
    | "graphemeClusterBreak" when isMember "graphemeClusterBreak" -> oneArgScalar "fcs_ucd_grapheme_cluster_break"
    | "wordBreak" when isMember "wordBreak" -> oneArgScalar "fcs_ucd_word_break"
    | "sentenceBreak" when isMember "sentenceBreak" -> oneArgScalar "fcs_ucd_sentence_break"
    | "lineBreak" when isMember "lineBreak" -> oneArgScalar "fcs_ucd_line_break"
    | "eastAsianWidth" when isMember "eastAsianWidth" -> oneArgScalar "fcs_ucd_east_asian_width"
    | "verticalOrientation" when isMember "verticalOrientation" -> oneArgScalar "fcs_ucd_vertical_orientation"
    | "isEmoji" when isMember "isEmoji" -> oneArgBool "fcs_ucd_is_emoji"
    | "isEmojiPresentation" when isMember "isEmojiPresentation" -> oneArgBool "fcs_ucd_is_emoji_presentation"
    | "isEmojiModifier" when isMember "isEmojiModifier" -> oneArgBool "fcs_ucd_is_emoji_modifier"
    | "isEmojiModifierBase" when isMember "isEmojiModifierBase" -> oneArgBool "fcs_ucd_is_emoji_modifier_base"
    | "isEmojiComponent" when isMember "isEmojiComponent" -> oneArgBool "fcs_ucd_is_emoji_component"
    | "isExtendedPictographic" when isMember "isExtendedPictographic" -> oneArgBool "fcs_ucd_is_extended_pictographic"
    | "nfcQuickCheck" when isMember "nfcQuickCheck" -> oneArgScalar "fcs_ucd_nfc_quick_check"
    | "nfdQuickCheck" when isMember "nfdQuickCheck" -> oneArgScalar "fcs_ucd_nfd_quick_check"
    | "nfkcQuickCheck" when isMember "nfkcQuickCheck" -> oneArgScalar "fcs_ucd_nfkc_quick_check"
    | "nfkdQuickCheck" when isMember "nfkdQuickCheck" -> oneArgScalar "fcs_ucd_nfkd_quick_check"
    | "isAlphabetic" when isMember "isAlphabetic" -> oneArgBool "fcs_ucd_is_alphabetic"
    | "isWhiteSpace" when isMember "isWhiteSpace" -> oneArgBool "fcs_ucd_is_white_space"
    | "isDefaultIgnorable" when isMember "isDefaultIgnorable" -> oneArgBool "fcs_ucd_is_default_ignorable"
    | "isGraphemeBase" when isMember "isGraphemeBase" -> oneArgBool "fcs_ucd_is_grapheme_base"
    | "isGraphemeExtend" when isMember "isGraphemeExtend" -> oneArgBool "fcs_ucd_is_grapheme_extend"
    | "isBidiControl" when isMember "isBidiControl" -> oneArgBool "fcs_ucd_is_bidi_control"
    | "isJoinControl" when isMember "isJoinControl" -> oneArgBool "fcs_ucd_is_join_control"
    | "isIdStart" when isMember "isIdStart" -> oneArgBool "fcs_ucd_is_id_start"
    | "isIdContinue" when isMember "isIdContinue" -> oneArgBool "fcs_ucd_is_id_continue"
    | "isXidStart" when isMember "isXidStart" -> oneArgBool "fcs_ucd_is_xid_start"
    | "isXidContinue" when isMember "isXidContinue" -> oneArgBool "fcs_ucd_is_xid_continue"
    | "isMath" when isMember "isMath" -> oneArgBool "fcs_ucd_is_math"
    | "isUppercase" when isMember "isUppercase" -> oneArgBool "fcs_ucd_is_uppercase"
    | "isLowercase" when isMember "isLowercase" -> oneArgBool "fcs_ucd_is_lowercase"
    | "isNoncharacter" when isMember "isNoncharacter" -> oneArgBool "fcs_ucd_is_noncharacter"
    | "isVariationSelector" when isMember "isVariationSelector" -> oneArgBool "fcs_ucd_is_variation_selector"
    | "canonicalDecomposition" when isMember "canonicalDecomposition" -> oneArgArray "fcs_ucd_canonical_decomposition"
    | "compatibilityDecomposition" when isMember "compatibilityDecomposition" -> oneArgArray "fcs_ucd_compatibility_decomposition"
    | "canonicalCompose" when isMember "canonicalCompose" -> twoArgValueOption "fcs_ucd_canonical_compose"
    | "simpleUppercase" when isMember "simpleUppercase" -> oneArgInt "fcs_ucd_simple_uppercase"
    | "simpleLowercase" when isMember "simpleLowercase" -> oneArgInt "fcs_ucd_simple_lowercase"
    | "simpleTitlecase" when isMember "simpleTitlecase" -> oneArgInt "fcs_ucd_simple_titlecase"
    | _ -> None

and private tryLowerInstanceMethod env funcExpr methodName argExprs =
    let names = collectIdentTexts funcExpr
    let receiverFromPath =
        if names.Length >= 2 && (names |> List.last) = methodName then
            let receiverNames = names |> List.rev |> List.tail |> List.rev
            tryLowerPathValue env receiverNames
        else
            None
    let receiverFromDotGet =
        if caseName funcExpr = "DotGet" then
            let _, fields = unionCaseAndFields funcExpr
            let prop = names |> List.tryLast
            if prop = Some methodName then
                tryField "expr" fields
                |> Option.orElseWith (fun () -> exprChildFields funcExpr |> List.tryHead |> Option.map snd)
                |> Option.map (lowerExprWithShape env)
            else
                None
        else
            None
    match receiverFromDotGet |> Option.orElseWith (fun () -> receiverFromPath) with
        | None -> None
        | Some receiver ->
            let rawMethodArgs =
                methodArgumentExprs argExprs
                |> List.filter (unitConst >> not)
            let loweredArgs: LoweredExpr list =
                rawMethodArgs
                |> List.map (lowerExprWithShape env)
            let isOrdinalIgnoreCaseArg expr =
                let names = collectIdentTexts expr
                names |> List.rev |> List.truncate 2 = ["OrdinalIgnoreCase"; "StringComparison"]
            let isRemoveEmptyEntriesArg expr =
                let names = collectIdentTexts expr
                names |> List.rev |> List.truncate 2 = ["RemoveEmptyEntries"; "StringSplitOptions"]
            let charLiteralString expr =
                match expr with
                | HL.Lit(HL.LInt code) when code >= 0L && code <= 0xFFFFL ->
                    Some(HL.Lit(HL.LString(string (char (int code)))))
                | _ ->
                    None
            let charOrString (value: LoweredExpr) =
                match value.Shape with
                | CharValue ->
                    charLiteralString value.Expr
                    |> Option.defaultWith (fun () -> call "str_fromCharCode" [dwTaggedInt value.Expr])
                | _ -> value.Expr
            let trimCharCodes =
                loweredArgs
                |> List.choose (fun value ->
                    match value.Shape with
                    | CharValue -> Some value.Expr
                    | _ -> None)
            let hasOnlyCharTrimArgs =
                not trimCharCodes.IsEmpty && trimCharCodes.Length = loweredArgs.Length
            let lowerStringTrimChars trimStart sourceExpr =
                let sourceId = freshIdent (if trimStart then "trim_start_source" else "trim_end_source")
                let lenId = freshIdent (if trimStart then "trim_start_len" else "trim_end_len")
                let indexId = freshIdent (if trimStart then "trim_start_index" else "trim_end_index")
                let source = HL.Var sourceId
                let len = HL.Var lenId
                let index = HL.Var indexId
                let rec orMany values =
                    match values with
                    | [] -> intLit 0L
                    | [value] -> value
                    | value :: rest -> HL.Op(IOr W64, [value; orMany rest])
                let charMatches value =
                    trimCharCodes
                    |> List.map (fun code -> HL.Op(ICmp(W64, Eq), [value; code]))
                    |> orMany
                let charAt pos =
                    call "fsharp_string_char_code_at_unchecked" [source; pos]
                if trimStart then
                    let keepScanning =
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Lt), [index; len]),
                            charMatches (charAt index),
                            intLit 0L)
                    HL.Let(
                        [sourceId],
                        sourceExpr,
                        HL.Let(
                            [lenId],
                            call "fsharp_string_length_unchecked_value" [source],
                            HL.Let(
                                [indexId],
                                intLit 0L,
                                HL.Seq(
                                    HL.whileLoop
                                        keepScanning
                                        (HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))),
                                    HL.IfRawBool(
                                        HL.Op(ICmp(W64, Eq), [index; intLit 0L]),
                                        source,
                                        call "method_str_substring" [source; dwTaggedInt index; dwTaggedInt len])))))
                else
                    let previousIndex = HL.Op(ISub W64, [index; intLit 1L])
                    let keepScanning =
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Gt), [index; intLit 0L]),
                            charMatches (charAt previousIndex),
                            intLit 0L)
                    HL.Let(
                        [sourceId],
                        sourceExpr,
                        HL.Let(
                            [lenId],
                            call "fsharp_string_length_unchecked_value" [source],
                            HL.Let(
                                [indexId],
                                len,
                                HL.Seq(
                                    HL.whileLoop
                                        keepScanning
                                        (HL.Set(indexId, previousIndex)),
                                    HL.IfRawBool(
                                        HL.Op(ICmp(W64, Eq), [index; len]),
                                        source,
                                        call "method_str_substring" [source; dwTaggedInt (intLit 0L); dwTaggedInt index])))))
            let stringBuilderAppendPart (value: LoweredExpr) =
                match value.Shape with
                | CharValue -> dwTaggedInt value.Expr
                | StringValue -> value.Expr
                | _ -> fsharpStringOfValue value
            let separatorString (value: LoweredExpr) =
                match value.Expr with
                | HL.JsNewArray(first :: _)
                | HL.Builtin("fsharp_array_new", first :: _) ->
                    charOrString { Expr = first; Shape = arrayElementShape value.Shape }
                | HL.Builtin(name, first :: _) when name.StartsWith("fsharp_array_new:", StringComparison.Ordinal) ->
                    charOrString { Expr = first; Shape = arrayElementShape value.Shape }
                | _ ->
                    charOrString value
            let tryCharSeparatorCodes (value: LoweredExpr) =
                let tryCharCode expr =
                    match expr with
                    | HL.Lit(HL.LInt code) when code >= 0L && code <= 0xFFFFL -> Some code
                    | _ -> None
                let fromElems elems =
                    let codes = elems |> List.choose tryCharCode
                    if codes.Length = elems.Length then Some codes else None
                match value.Expr, value.Shape with
                | HL.JsNewArray elems, _
                | HL.Builtin("fsharp_array_new", elems), _
                | HL.Builtin(_, elems), ArrayValue CharValue -> fromElems elems
                | HL.Builtin(name, elems), _ when name.StartsWith("fsharp_array_new:", StringComparison.Ordinal) -> fromElems elems
                | expr, CharValue -> tryCharCode expr |> Option.map List.singleton
                | _ -> None
            match methodName, loweredArgs with
            | "TryGetValue", [key] ->
                match receiver.Shape with
                | DictionaryValue(keyShape, valueShape) ->
                    Some(lowerDictionaryTryGetValue keyShape valueShape receiver.Expr key)
                | _ -> None
            | "TryFind", [key] ->
                if isMapShape receiver.Shape then
                    Some(lowerMapTryFindValue env key receiver)
                else
                    None
            | "Find", [key] ->
                if isMapShape receiver.Shape then
                    Some(lowerMapFindValue env key receiver)
                else
                    None
            | "ContainsKey", [key] ->
                match receiver.Shape with
                | shape when isMapShape shape ->
                    Some(lowerMapContainsKeyValue env key receiver)
                | DictionaryValue(keyShape, valueShape) ->
                    let found = lowerDictionaryTryGetValue keyShape valueShape receiver.Expr key
                    Some { Expr = fsharpPackedFieldGet found.Expr 0L; Shape = int32Shape }
                | _ -> None
            | "Add", values when not values.IsEmpty ->
                match receiver.Shape, values with
                | DictionaryValue(keyShape, valueShape), [key; value] ->
                    Some { Expr = lowerDictionarySetValue keyShape valueShape receiver.Expr key value; Shape = int32Shape }
                | HashSetValue elemShape, [value] ->
                    Some(lowerHashSetAdd elemShape receiver.Expr value)
                | (ResizeArrayValue elemShape | StackValue elemShape), _ ->
                    let value =
                        match values with
                        | [value] -> value.Expr
                        | _ ->
                            fsharpTupleNewWithMask
                                (values |> List.map aggregateSlotExpr)
                                (values |> List.map (_.Shape >> aggregateSlotIsGcRoot))
                    Some { Expr = arrayPushValue elemShape receiver.Expr value; Shape = int32Shape }
                | _, [value] ->
                    Some { Expr = arrayPush receiver.Expr value.Expr; Shape = int32Shape }
                | _ -> None
            | "AddRange", [source] ->
                match receiver.Shape with
                | ResizeArrayValue elemShape ->
                    Some(lowerResizeArrayAddRangeValue elemShape receiver source)
                | _ -> None
            | "Contains", [needle] ->
                match receiver.Shape with
                | HashSetValue elemShape ->
                    Some(lowerArrayContainsValue (HashSetValue elemShape) receiver.Expr needle)
                | _ ->
                    Some { Expr = jsBoolToRaw (call "method_str_includes" [receiver.Expr; charOrString needle]); Shape = int32Shape }
            | "HasFlag", [flag] ->
                let receiverRaw = coerceIntExpr W64 receiver.Expr receiver.Shape
                let flagRaw = coerceIntExpr W64 flag.Expr flag.Shape
                Some {
                    Expr =
                        HL.Op(
                            ICmp(W64, Eq),
                            [HL.Op(IAnd W64, [receiverRaw; flagRaw]); flagRaw])
                    Shape = int32Shape
                }
            | "Push", values when not values.IsEmpty ->
                match receiver.Shape with
                | StackValue elemShape
                | ResizeArrayValue elemShape ->
                    let value =
                        match values with
                        | [value] -> value.Expr
                        | _ ->
                            fsharpTupleNewWithMask
                                (values |> List.map aggregateSlotExpr)
                                (values |> List.map (_.Shape >> aggregateSlotIsGcRoot))
                    Some { Expr = arrayPushValue elemShape receiver.Expr value; Shape = int32Shape }
                | _ -> None
            | "Pop", [] ->
                match receiver.Shape with
                | StackValue elemShape
                | ResizeArrayValue elemShape ->
                    Some { Expr = jsArrayLoadValue elemShape (call "method_arr_pop" [receiver.Expr]); Shape = elemShape }
                | _ -> None
            | "Peek", [] ->
                match receiver.Shape with
                | StackValue elemShape
                | ResizeArrayValue elemShape ->
                    let len = arrayLengthRaw receiver.Expr
                    Some { Expr = arrayGetForShape receiver.Shape receiver.Expr (HL.Op(ISub W64, [len; intLit 1L])); Shape = elemShape }
                | _ -> None
            | "ToArray", [] ->
                match receiver.Shape with
                | ResizeArrayValue _
                | HashSetValue _
                | StackValue _ ->
                    Some { Expr = lowerArrayCopyValue { receiver with Shape = ResizeArrayValue(arrayElementShape receiver.Shape) }; Shape = ArrayValue(arrayElementShape receiver.Shape) }
                | MemoryStreamValue ->
                    Some { Expr = lowerArrayCopyValue { receiver with Shape = ResizeArrayValue(IntValue(W8, Unsigned)) }; Shape = ArrayValue(IntValue(W8, Unsigned)) }
                | _ -> None
            | "CopyTo", [target] ->
                match receiver.Shape, target.Shape with
                | (MemoryStreamValue | CompressionStreamValue), MemoryStreamValue ->
                    Some { Expr = intLit 0L; Shape = int32Shape }
                | _ -> None
            | "Dispose", [] ->
                match receiver.Shape with
                | MemoryStreamValue
                | CompressionStreamValue ->
                    Some { Expr = intLit 0L; Shape = int32Shape }
                | _ -> None
            | "Clear", [] ->
                Some {
                    Expr =
                        emitIgnored
                            (call "method_arr_splice" [receiver.Expr; dwTaggedInt (intLit 0L); call "arr_len_smi" [receiver.Expr]])
                            (intLit 0L)
                    Shape = int32Shape
                }
            | "RemoveAt", [index] ->
                match receiver.Shape with
                | ResizeArrayValue _
                | StackValue _
                | JsArrayValue _
                | ArrayBackedListValue _ ->
                    Some {
                        Expr =
                            emitIgnored
                                (call "method_arr_splice" [receiver.Expr; dwTaggedInt index.Expr; dwTaggedInt (intLit 1L)])
                                (intLit 0L)
                        Shape = int32Shape
                    }
                | _ -> None
            | "RemoveRange", [index; count] ->
                match receiver.Shape with
                | ResizeArrayValue _
                | StackValue _
                | JsArrayValue _
                | ArrayBackedListValue _ ->
                    Some {
                        Expr =
                            emitIgnored
                                (call "method_arr_splice" [receiver.Expr; dwTaggedInt index.Expr; dwTaggedInt count.Expr])
                                (intLit 0L)
                        Shape = int32Shape
                    }
                | _ -> None
            | "Append", [value; start; length] ->
                match receiver.Shape with
                | StringBuilderValue ->
                    let endIndex = HL.Op(IAdd W64, [start.Expr; length.Expr])
                    Some {
                        Expr =
                            emitIgnored
                                (arrayPush receiver.Expr (call "method_str_substring" [value.Expr; dwTaggedInt start.Expr; dwTaggedInt endIndex]))
                                receiver.Expr
                        Shape = receiver.Shape
                    }
                | _ -> None
            | "Append", [value] ->
                let part =
                    match receiver.Shape with
                    | StringBuilderValue -> stringBuilderAppendPart value
                    | _ -> charOrString value
                Some { Expr = emitIgnored (arrayPush receiver.Expr part) receiver.Expr; Shape = receiver.Shape }
            | "ToString", [] ->
                match receiver.Shape with
                | StringValue -> Some receiver
                | StringBuilderValue ->
                    Some { Expr = call "fsharp_string_builder_to_string" [receiver.Expr]; Shape = StringValue }
                | ArrayValue _
                | JsArrayValue _
                | ResizeArrayValue _
                | ArrayBackedListValue _ ->
                    Some { Expr = call "method_arr_join" [receiver.Expr; stringLit ""]; Shape = StringValue }
                | _ -> Some { Expr = fsharpStringOfValue receiver; Shape = StringValue }
            | "Trim", [] ->
                Some { Expr = call "method_str_trim" [receiver.Expr]; Shape = StringValue }
            | "Trim", _ when hasOnlyCharTrimArgs ->
                Some {
                    Expr = receiver.Expr |> lowerStringTrimChars false |> lowerStringTrimChars true
                    Shape = StringValue
                }
            | "Trim", _ ->
                Some { Expr = call "method_str_trim" [receiver.Expr]; Shape = StringValue }
            | "TrimStart", [] ->
                Some { Expr = call "method_str_trimStart" [receiver.Expr]; Shape = StringValue }
            | "TrimStart", _ when hasOnlyCharTrimArgs ->
                Some { Expr = lowerStringTrimChars true receiver.Expr; Shape = StringValue }
            | "TrimStart", _ ->
                Some { Expr = call "method_str_trimStart" [receiver.Expr]; Shape = StringValue }
            | "TrimEnd", [] ->
                Some { Expr = call "method_str_trimEnd" [receiver.Expr]; Shape = StringValue }
            | "TrimEnd", _ when hasOnlyCharTrimArgs ->
                Some { Expr = lowerStringTrimChars false receiver.Expr; Shape = StringValue }
            | "TrimEnd", _ ->
                Some { Expr = call "method_str_trimEnd" [receiver.Expr]; Shape = StringValue }
            | ("ToLower" | "ToLowerInvariant"), [] ->
                Some { Expr = call "method_str_toLowerCase" [receiver.Expr]; Shape = StringValue }
            | ("ToUpper" | "ToUpperInvariant"), [] ->
                Some { Expr = call "method_str_toUpperCase" [receiver.Expr]; Shape = StringValue }
            | "Substring", [start] ->
                Some {
                    Expr = call "method_str_substring" [receiver.Expr; dwTaggedInt start.Expr; call "runtime_length" [receiver.Expr]]
                    Shape = StringValue
                }
            | "Substring", [start; length] ->
                let endIndex = HL.Op(IAdd W64, [start.Expr; length.Expr])
                Some {
                    Expr = call "method_str_substring" [receiver.Expr; dwTaggedInt start.Expr; dwTaggedInt endIndex]
                    Shape = StringValue
                }
            | "IndexOf", [needle] ->
                let expr =
                    match receiver.Shape, needle.Shape with
                    | StringValue, IntValue _ when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_index_of_char" [receiver.Expr; needle.Expr; intLit 0L]
                    | _ ->
                        untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt (intLit 0L)])
                Some { Expr = expr; Shape = int32Shape }
            | "IndexOf", [needle; _comparison] when rawMethodArgs.Length = 2 && isOrdinalIgnoreCaseArg rawMethodArgs.[1] ->
                let receiverLower = call "method_str_toLowerCase" [receiver.Expr]
                let needleLower = call "method_str_toLowerCase" [charOrString needle]
                Some {
                    Expr = untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiverLower; needleLower; dwTaggedInt (intLit 0L)])
                    Shape = int32Shape
                }
            | "IndexOf", [needle; start] ->
                let expr =
                    match receiver.Shape, needle.Shape with
                    | StringValue, IntValue _ when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_index_of_char" [receiver.Expr; needle.Expr; start.Expr]
                    | _ ->
                        untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt start.Expr])
                Some { Expr = expr; Shape = int32Shape }
            | "IndexOf", [needle; start; _comparison] ->
                Some {
                    Expr = untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt start.Expr])
                    Shape = int32Shape
                }
            | "StartsWith", [prefix] ->
                let expr =
                    match receiver.Shape, prefix.Shape with
                    | StringValue, StringValue when useFSharpStringPrefixSuffixLiteralBuiltins() ->
                        match tryStringLiteral prefix.Expr with
                        | Some literal when shouldUseStringPrefixSuffixLiteralBuiltin literal ->
                            call "fsharp_string_starts_with_lit" (stringLiteralBuiltinArgs receiver.Expr literal)
                        | Some _ ->
                            call "fsharp_string_starts_with" [receiver.Expr; prefix.Expr]
                        | None ->
                            call "fsharp_string_starts_with" [receiver.Expr; prefix.Expr]
                    | StringValue, StringValue when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_starts_with" [receiver.Expr; prefix.Expr]
                    | _ ->
                        jsBoolToRaw (call "method_str_startsWith" [receiver.Expr; prefix.Expr])
                Some { Expr = expr; Shape = int32Shape }
            | "EndsWith", [suffix] ->
                let expr =
                    match receiver.Shape, suffix.Shape with
                    | StringValue, StringValue when useFSharpStringPrefixSuffixLiteralBuiltins() ->
                        match tryStringLiteral suffix.Expr with
                        | Some literal when shouldUseStringPrefixSuffixLiteralBuiltin literal ->
                            call "fsharp_string_ends_with_lit" (stringLiteralBuiltinArgs receiver.Expr literal)
                        | Some _ ->
                            call "fsharp_string_ends_with" [receiver.Expr; suffix.Expr]
                        | None ->
                            call "fsharp_string_ends_with" [receiver.Expr; suffix.Expr]
                    | StringValue, StringValue when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_ends_with" [receiver.Expr; suffix.Expr]
                    | _ ->
                        jsBoolToRaw (call "method_str_endsWith" [receiver.Expr; suffix.Expr])
                Some { Expr = expr; Shape = int32Shape }
            | "Replace", [search; replacement] ->
                Some { Expr = call "method_str_replace" [receiver.Expr; charOrString search; charOrString replacement]; Shape = StringValue }
            | "Split", separator :: _ ->
                let removeEmpty = rawMethodArgs |> List.skip 1 |> List.exists isRemoveEmptyEntriesArg
                match tryCharSeparatorCodes separator with
                | Some separatorCodes when not separatorCodes.IsEmpty ->
                    Some(lowerStringSplitCharsValue receiver separatorCodes removeEmpty)
                | _ ->
                    let helper = if removeEmpty then "method_str_split_remove_empty" else "method_str_split"
                    Some { Expr = call helper [receiver.Expr; separatorString separator]; Shape = JsArrayValue StringValue }
            | _ ->
                None

and private lowerApplication env expr =
    let funcExpr, argExprs = flattenApplication expr
    let rec stripValueWrapper argExpr =
        match caseName argExpr with
        | "Paren"
        | "Typed" -> stripValueWrapper (firstExprField argExpr)
        | _ -> argExpr
    let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
    let funcIdentTexts = collectIdentTexts funcExpr
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    let canonicalFuncName = resolveFunctionAlias env funcExpr funcName lastName
    let fallbackCallShape () =
        match resolveValueShape env canonicalFuncName with
        | UnknownValue ->
            knownReturnShapeForName canonicalFuncName
            |> Option.orElseWith (fun () -> knownReturnShapeForName funcName)
            |> Option.orElseWith (fun () ->
                match resolveValueShape env lastName with
                | UnknownValue -> knownReturnShapeForName lastName
                | shape -> Some shape)
            |> Option.defaultValue UnknownValue
        | shape -> shape
    let emptyLambdaBindings : (Js.IR.Ident.Ident * Js.IR.Ident.Ident list * Js.IR.Ident.Ident option * HL.Expr) list = []
    let lambdaBindings, loweredArgs =
        if lastName = "op_PipeRight" || lastName = "op_PipeLeft" || lastName = "lock" then
            emptyLambdaBindings, []
        else
            ((emptyLambdaBindings, []), argExprs)
            ||> List.fold (fun (bindings, loweredArgs) argExpr ->
                if unitConst argExpr then
                    bindings, loweredArgs
                else
                    match stripValueWrapper argExpr |> caseName with
                    | "Lambda" ->
                        let fnId, paramIds, body = lowerLambdaFunction env "lambda_arg" (stripValueWrapper argExpr)
                        bindings @ [(fnId, paramIds, None, body)],
                        loweredArgs @ [{ Expr = HL.Var fnId; Shape = UnknownValue }]
                    | "MatchLambda" ->
                        let fnId, paramIds, body = lowerMatchLambdaFunction env "match_lambda_arg" (stripValueWrapper argExpr)
                        bindings @ [(fnId, paramIds, None, body)],
                        loweredArgs @ [{ Expr = HL.Var fnId; Shape = UnknownValue }]
                    | _ ->
                        bindings, loweredArgs @ [lowerExprWithShape env argExpr])
    let args = loweredArgs |> List.map _.Expr
    let loweredMethodArgs () =
        methodArgumentExprs argExprs
        |> List.filter (unitConst >> not)
        |> List.map (lowerExprWithShape env)
    let isStringJoinArgList (joinArgs: LoweredExpr list) =
        match joinArgs with
        | [sep; valuesArg] -> sep.Shape = StringValue && arrayElementShape valuesArg.Shape = StringValue
        | _ -> false
    let funcTypeArgShapes () =
        typeAppArgShapes env funcExpr

    let integerBinary op =
        match loweredArgs with
        | [_; _] ->
            let shape = integerOperationShape loweredArgs
            let width = intShapeWidth shape |> Option.defaultValue W64
            { Expr = HL.Op(opWithIntShape shape op, integerOperands width loweredArgs); Shape = shape }
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let integerShift op =
        match loweredArgs with
        | [value; count] ->
            let shape =
                match value.Shape with
                | IntValue _ -> value.Shape
                | CharValue -> IntValue(W32, Unsigned)
                | _ -> IntValue(W64, Signed)
            let width = intShapeWidth shape |> Option.defaultValue W64
            {
                Expr = HL.Op(opWithIntShape shape op, [coerceIntExpr width value.Expr value.Shape; count.Expr])
                Shape = shape
            }
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let booleanAnd () =
        match loweredArgs with
        | [a; b] -> HL.IfRawBool(a.Expr, b.Expr, intLit 0L)
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let booleanOr () =
        match loweredArgs with
        | [a; b] -> HL.IfRawBool(a.Expr, intLit 1L, b.Expr)
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let addByShape () =
        match loweredArgs with
        | [a; b] when a.Shape = StringValue || b.Shape = StringValue ->
            { Expr = call "str_concat" [a.Expr; b.Expr]; Shape = StringValue }
        | [a; b] ->
            numericBinary (IAdd W64) 0L [a; b]
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let unaryNeg () =
        match loweredArgs with
        | [a] -> numericUnaryNeg a
        | _ -> failwithf "Operator %s expected one argument, got %d" funcName loweredArgs.Length

    let boolTuple value =
        fsharpTupleNewWithMask [intLit 1L; value] [false; true]

    let parseNumberTuple () =
        match tryLowerTryParseParts env funcName argExprs with
        | Some(parsedTagged, isFloatTryParse, valueShape) ->
            let parsedId = freshIdent "try_parse_value"
            let okId = freshIdent "try_parse_ok"
            let parsed = HL.Var parsedId
            let ok = HL.Var okId
            let isNanRaw = jsBoolToRaw (call "number_isNaN" [parsed])
            let valueOnSuccess, valueOnFailure = tryParsePayloadExprs isFloatTryParse valueShape parsed
            {
                Expr =
                    HL.Let(
                        [parsedId],
                        parsedTagged,
                        HL.Let(
                            [okId],
                            HL.Op(ICmp(W64, Eq), [isNanRaw; intLit 0L]),
                            fsharpTupleNewWithMask
                                [ok; aggregateSlotExprForShape valueShape (HL.IfRawBool(ok, valueOnSuccess, valueOnFailure))]
                                [false; aggregateSlotIsGcRoot valueShape]))
                Shape = TupleValue [int32Shape; valueShape]
            }
        | None ->
            { Expr = fsharpTupleNewWithMask [intLit 0L; intLit 0L] [false; false]; Shape = TupleValue [int32Shape; int32Shape] }

    let partialNumericBinary intOp floatOp =
        match loweredArgs with
        | [leftArg] ->
            let leftId = freshIdent "partial_numeric_left"
            let rightId = freshIdent "partial_numeric"
            let left = { leftArg with Expr = HL.Var leftId }
            let right = { Expr = HL.Var rightId; Shape = leftArg.Shape }
            let result = numericBinary intOp floatOp [left; right]
            { Expr = closureValueWithBindings "partial_numeric_fn" [leftId, leftArg.Expr] [rightId] result.Expr; Shape = UnknownValue }
        | _ ->
            failwithf "%s partial numeric operator expected one argument, got %d" lastName loweredArgs.Length

    let asciiRange value low high =
        HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [value; intLit low]); HL.Op(ICmp(W64, Le), [value; intLit high])])

    let rec orMany values =
        match values with
        | [] -> intLit 0L
        | [value] -> value
        | value :: rest -> HL.Op(IOr W64, [value; orMany rest])

    let rec andMany values =
        match values with
        | [] -> intLit 1L
        | [value] -> value
        | value :: rest -> HL.Op(IAnd W64, [value; andMany rest])

    let charEq value code =
        HL.Op(ICmp(W64, Eq), [value; intLit code])

    let charNe value code =
        HL.Op(ICmp(W64, Ne), [value; intLit code])

    let charWhitespace value =
        orMany [charEq value 32L; charEq value 9L; charEq value 10L; charEq value 13L]

    let charDigit value =
        asciiRange value 48L 57L

    let charLetter value =
        orMany [asciiRange value 65L 90L; asciiRange value 97L 122L]

    let charLetterOrDigit value =
        orMany [charDigit value; charLetter value]

    let charToUpperInvariant value =
        HL.IfRawBool(
            asciiRange value 97L 122L,
            HL.Op(ISub W64, [value; intLit 32L]),
            value)

    let charToLowerInvariant value =
        HL.IfRawBool(
            asciiRange value 65L 90L,
            HL.Op(IAdd W64, [value; intLit 32L]),
            value)

    let isCssParserSource =
        Map.containsKey "TWhitespace" env.Types.UnionCases
        && Map.containsKey "TAtKeyword" env.Types.UnionCases

    let isHtmlParserSource =
        Map.containsKey "TOpenTag" env.Types.UnionCases
        || Map.containsKey "TCloseTag" env.Types.UnionCases

    let isParserHelperCall memberName =
        funcName = "ParserCombinators." + memberName
        || funcName.EndsWith(".ParserCombinators." + memberName, StringComparison.Ordinal)
        || ((isCssParserSource || isHtmlParserSource) && funcName = memberName && argExprs.Length = 1)

    let isRegexMatchesCall =
        let path = qualifiedName funcIdentTexts
        lastName = "Matches"
        && (path = "System.Text.RegularExpressions.Regex.Matches"
            || path.EndsWith(".System.Text.RegularExpressions.Regex.Matches", StringComparison.Ordinal)
            || path.EndsWith(".Regex.Matches", StringComparison.Ordinal)
            || canonicalFuncName = "System.Text.RegularExpressions.Regex.Matches"
            || canonicalFuncName.EndsWith(".System.Text.RegularExpressions.Regex.Matches", StringComparison.Ordinal)
            || canonicalFuncName.EndsWith(".Regex.Matches", StringComparison.Ordinal))
    let isRegexReplaceCall =
        let path = qualifiedName funcIdentTexts
        lastName = "Replace"
        && (path = "System.Text.RegularExpressions.Regex.Replace"
            || path.EndsWith(".System.Text.RegularExpressions.Regex.Replace", StringComparison.Ordinal)
            || path.EndsWith(".Regex.Replace", StringComparison.Ordinal)
            || canonicalFuncName = "System.Text.RegularExpressions.Regex.Replace"
            || canonicalFuncName.EndsWith(".System.Text.RegularExpressions.Regex.Replace", StringComparison.Ordinal)
            || canonicalFuncName.EndsWith(".Regex.Replace", StringComparison.Ordinal))

    let charPredicateBuiltin name value =
        { Expr = call name [value]; Shape = int32Shape }

    let wrapLambdaBindings result =
        if List.isEmpty lambdaBindings then
            result
        else
            { result with Expr = HL.LetRec(lambdaBindings, result.Expr) }

    let result =
        match funcName, lastName with
        | _, "lock" ->
            lowerLockExpression env argExprs
        | _, "seq" ->
            match loweredArgs with
            | [value] -> value
            | _ -> failwithf "seq expected one argument, got %d" loweredArgs.Length
        | _, "cast" ->
            match loweredArgs with
            | [value] -> value
            | _ -> failwithf "Seq.cast expected one argument, got %d" loweredArgs.Length
        | _, "defaultof" ->
            match loweredArgs with
            | [] ->
                let shape =
                    funcTypeArgShapes ()
                    |> List.tryHead
                    |> Option.defaultValue UnknownValue
                { Expr = fsharpDefaultValueForShape shape; Shape = shape }
            | _ -> failwithf "defaultof expected no arguments, got %d" loweredArgs.Length
        | _, "box" ->
            match loweredArgs with
            | [value] -> { value with Shape = UnknownValue }
            | _ -> failwithf "box expected one argument, got %d" loweredArgs.Length
        | _, "Matches" when isRegexMatchesCall ->
            match methodArgumentExprs argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env) with
            | [input; pattern] -> lowerRegexMatchesValue input pattern
            | args -> failwithf "Regex.Matches expected two arguments, got %d" args.Length
        | _, "Replace" when isRegexReplaceCall ->
            match methodArgumentExprs argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env) with
            | [input; pattern; replacement] -> lowerRegexReplaceValue input pattern replacement
            | args -> failwithf "Regex.Replace expected three arguments, got %d" args.Length
        | _, "obj" ->
            match args with
            | [] -> { Expr = HL.JsNewObject []; Shape = UnknownValue }
            | _ -> failwithf "obj expected no arguments, got %d" args.Length
        | _, "Dictionary" ->
            let keyShape, valueShape =
                match funcTypeArgShapes () with
                | keyShape :: valueShape :: _ -> keyShape, valueShape
                | _ -> UnknownValue, UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = DictionaryValue(keyShape, valueShape) }
        | _, "HashSet" ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match loweredArgs with
            | [] -> { Expr = fsharpResizeArrayNew (); Shape = HashSetValue elemShape }
            | [source] -> { Expr = lowerToArrayValue source; Shape = HashSetValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
            | _ -> failwithf "HashSet expected zero or one arguments, got %d" loweredArgs.Length
        | _, "Stack" ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match loweredArgs with
            | [] -> { Expr = fsharpResizeArrayNew (); Shape = StackValue elemShape }
            | [source] -> { Expr = lowerToArrayValue source; Shape = StackValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
            | _ -> failwithf "Stack expected zero or one arguments, got %d" loweredArgs.Length
        | _, "List" ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match loweredArgs with
            | [] -> { Expr = fsharpResizeArrayNew (); Shape = ResizeArrayValue elemShape }
            | [source] -> { Expr = lowerToArrayValue source; Shape = ResizeArrayValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
            | _ -> failwithf "List constructor expected zero or one arguments, got %d" loweredArgs.Length
        | name, "zeroCreate" when name = "Array.zeroCreate" || name.EndsWith(".Array.zeroCreate", StringComparison.Ordinal) ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match loweredArgs with
            | [length] -> { Expr = fsharpFixedArrayAlloc elemShape length.Expr; Shape = ArrayValue elemShape }
            | _ -> failwithf "Array.zeroCreate expected one argument, got %d" loweredArgs.Length
        | name, "create" when name = "Array.create" || name.EndsWith(".Array.create", StringComparison.Ordinal) || funcIdentTexts = ["Array"; "create"] ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match loweredArgs with
            | [length; value] -> lowerArrayCreateValue elemShape length value
            | _ -> failwithf "Array.create expected two arguments, got %d" loweredArgs.Length
        | name, "init" when name = "Array.init" || name.EndsWith(".Array.init", StringComparison.Ordinal) ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            match argExprs with
            | [lengthExpr; fnExpr] -> lowerArrayInitValue env elemShape (lowerExprWithShape env lengthExpr) fnExpr
            | _ -> failwithf "Array.init expected two arguments, got %d" argExprs.Length
        | name, "copy" when name = "Array.copy" || name.EndsWith(".Array.copy", StringComparison.Ordinal) ->
            match loweredArgs with
            | [source] -> { Expr = lowerArrayCopyValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
            | _ -> failwithf "Array.copy expected one argument, got %d" loweredArgs.Length
        | name, "blit" when name = "Array.blit" || name.EndsWith(".Array.blit", StringComparison.Ordinal) || name = "blit" ->
            let blitArgs =
                expandTupledArgs 5 argExprs
                |> List.filter (unitConst >> not)
                |> List.map (lowerExprWithShape env)
            match blitArgs with
            | [source; sourceIndex; target; targetIndex; count] ->
                {
                    Expr = lowerArrayBlitValue source sourceIndex.Expr target targetIndex.Expr count.Expr
                    Shape = int32Shape
                }
            | _ -> failwithf "Array.blit expected five arguments, got %d" blitArgs.Length
        | name, "Copy" when name = "Array.Copy" || name = "System.Array.Copy" || name.EndsWith(".Array.Copy", StringComparison.Ordinal) || name = "Copy" ->
            let copyArgs =
                expandTupledArgs 5 argExprs
                |> List.filter (unitConst >> not)
                |> List.map (lowerExprWithShape env)
            match copyArgs with
            | [source; sourceIndex; target; targetIndex; count] ->
                {
                    Expr = lowerArrayBlitValue source sourceIndex.Expr target targetIndex.Expr count.Expr
                    Shape = int32Shape
                }
            | _ -> failwithf "Array.Copy expected five arguments, got %d" copyArgs.Length
        | name, "append" when name = "Array.append" || name.EndsWith(".Array.append", StringComparison.Ordinal) ->
            match loweredArgs with
            | [left; right] -> lowerArrayAppendValue left right
            | _ -> failwithf "Array.append expected two arguments, got %d" loweredArgs.Length
        | name, "append" when not (Set.contains "append" env.Locals) && isCollectionOp "append" name lastName ->
            match loweredArgs with
            | [left; right] -> lowerListAppendValues left right
            | _ -> failwithf "List.append expected two arguments, got %d" loweredArgs.Length
        | name, "sub" when name = "Array.sub" || name.EndsWith(".Array.sub", StringComparison.Ordinal) ->
            match loweredArgs with
            | [source; startIndex; count] ->
                let endIndex = HL.Op(ISub W64, [HL.Op(IAdd W64, [startIndex.Expr; count.Expr]); intLit 1L])
                lowerArraySliceValue source startIndex.Expr endIndex
            | _ -> failwithf "Array.sub expected three arguments, got %d" loweredArgs.Length
        | name, "String" when name = "String" || name = "System.String" || name.EndsWith(".System.String", StringComparison.Ordinal) ->
            match loweredArgs with
            | [chars] when arrayElementShape chars.Shape = CharValue ->
                { Expr = lowerCharArrayToStringValue chars; Shape = StringValue }
            | [value] ->
                { Expr = fsharpStringOfValue value; Shape = StringValue }
            | _ -> failwithf "String constructor expected one argument, got %d" loweredArgs.Length
        | _, "PhysicalHash" ->
            match loweredArgs with
            | [value] -> { Expr = HL.Op(IAnd W64, [value.Expr; intLit 0x7FFFFFFFL]); Shape = int32Shape }
            | _ -> failwithf "PhysicalHash expected one argument, got %d" loweredArgs.Length
        | _, "hash" ->
            match loweredArgs with
            | [value] when isIntShape value.Shape || value.Shape = CharValue ->
                { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0x7FFFFFFFL]); Shape = int32Shape }
            | [value] ->
                { Expr = HL.Op(IAnd W64, [value.Expr; intLit 0x7FFFFFFFL]); Shape = int32Shape }
            | _ -> failwithf "hash expected one argument, got %d" loweredArgs.Length
        | name, _ when isEnvironmentGetEnvironmentVariable name lastName ->
            match loweredArgs with
            | [_] -> { Expr = dwJsNullLit; Shape = StringValue }
            | _ -> failwithf "Environment.GetEnvironmentVariable expected one argument, got %d" loweredArgs.Length
        | name, _ when isStopwatchCall "GetTimestamp" name lastName ->
            match loweredArgs with
            | [] -> { Expr = intLit 0L; Shape = int64Shape }
            | _ -> failwithf "Stopwatch.GetTimestamp expected no arguments, got %d" loweredArgs.Length
        | name, _ when isStopwatchCall "StartNew" name lastName ->
            match loweredArgs with
            | [] -> { Expr = dwJsNullLit; Shape = UnknownValue }
            | _ -> failwithf "Stopwatch.StartNew expected no arguments, got %d" loweredArgs.Length
        | _, "isNull" ->
            match loweredArgs with
            | [value] -> { Expr = HL.Op(ICmp(W64, Eq), [value.Expr; dwJsNullLit]); Shape = int32Shape }
            | _ -> failwithf "isNull expected one argument, got %d" loweredArgs.Length
        | _, "IsNullOrEmpty" ->
            match loweredArgs with
            | [value] -> { Expr = lowerStringIsNullOrEmptyValue value; Shape = int32Shape }
            | _ -> failwithf "String.IsNullOrEmpty expected one argument, got %d" loweredArgs.Length
        | name, "Join" when isStringJoin name lastName || name = "Join" ->
            let joinArgs = loweredMethodArgs ()
            match joinArgs with
            | [sep; valuesArg] when isStringJoinArgList joinArgs ->
                lowerStringConcatValue sep valuesArg
            | _ when isStringJoin name lastName ->
                failwithf "String.Join expected separator and string collection, got %d arguments" joinArgs.Length
            | _ ->
                { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), args); Shape = fallbackCallShape () }
        | _, "EnumOfValue" ->
            match loweredArgs with
            | [value] -> { Expr = taggedNumberToRawInt value; Shape = int32Shape }
            | _ -> failwithf "EnumOfValue expected one argument, got %d" loweredArgs.Length
        | _, "ValueSome" ->
            match loweredArgs with
            | [value] -> { Expr = lowerValueOptionSomeValue value; Shape = ValueOptionValue value.Shape }
            | _ -> failwithf "ValueSome expected one argument, got %d" loweredArgs.Length
        | _, "ValueNone" ->
            match args with
            | [] -> { Expr = lowerValueOptionNone (); Shape = ValueOptionValue UnknownValue }
            | _ -> failwithf "ValueNone expected no arguments, got %d" args.Length
        | _, "Some" ->
            match loweredArgs with
            | [value] -> { Expr = lowerOptionSomeValue value; Shape = OptionValue value.Shape }
            | _ -> failwithf "Some expected one argument, got %d" loweredArgs.Length
        | _, "None" ->
            match args with
            | [] -> { Expr = lowerOptionNone (); Shape = OptionValue UnknownValue }
            | _ -> failwithf "None expected no arguments, got %d" args.Length
        | _, choiceCase when Option.isSome (tryChoiceCaseInfo choiceCase) ->
            let _, caseIndex, arity = tryChoiceCaseInfo choiceCase |> Option.get
            match loweredArgs with
            | [value] -> lowerChoiceCaseValue caseIndex arity value
            | _ -> failwithf "%s expected one argument, got %d" choiceCase loweredArgs.Length
        | _, "ignore" ->
            match args with
            | [] -> { Expr = intLit 0L; Shape = int32Shape }
            | [value] -> { Expr = emitIgnored value (intLit 0L); Shape = int32Shape }
            | _ -> failwithf "ignore expected one argument, got %d" args.Length
        | _, "id" ->
            match loweredArgs with
            | [value] -> value
            | _ -> failwithf "id expected one argument, got %d" loweredArgs.Length
        | _, "isWhitespace" when useFcsInlineCharPredicates() ->
            match args with
            | [value] -> { Expr = charWhitespace value; Shape = int32Shape }
            | _ -> failwithf "isWhitespace expected one argument, got %d" args.Length
        | _, "isWhitespace" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_whitespace_ascii" value
            | _ -> failwithf "isWhitespace expected one argument, got %d" args.Length
        | _, "isDigit" when useFcsInlineCharPredicates() ->
            match args with
            | [value] -> { Expr = charDigit value; Shape = int32Shape }
            | _ -> failwithf "isDigit expected one argument, got %d" args.Length
        | _, "isDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_digit_ascii" value
            | _ -> failwithf "isDigit expected one argument, got %d" args.Length
        | _, "isHexDigit" when useFcsInlineCharPredicates() ->
            match args with
            | [value] ->
                {
                    Expr =
                        orMany [
                            charDigit value
                            asciiRange value 65L 70L
                            asciiRange value 97L 102L
                        ]
                    Shape = int32Shape
                }
            | _ -> failwithf "isHexDigit expected one argument, got %d" args.Length
        | _, "isHexDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_hex_digit_ascii" value
            | _ -> failwithf "isHexDigit expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsInlineCharPredicates() && isCssParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetter value; charEq value 45L; charEq value 95L]; Shape = int32Shape }
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsCharPredicateBuiltins() && isCssParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_css_ident_start_ascii" value
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsInlineCharPredicates() && isHtmlParserSource ->
            match args with
            | [value] -> { Expr = charLetter value; Shape = int32Shape }
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsCharPredicateBuiltins() && isHtmlParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_html_ident_start_ascii" value
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsInlineCharPredicates() && isCssParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetterOrDigit value; charEq value 45L; charEq value 95L]; Shape = int32Shape }
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsCharPredicateBuiltins() && isCssParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_css_ident_char_ascii" value
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsInlineCharPredicates() && isHtmlParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetterOrDigit value; charEq value 45L; charEq value 58L; charEq value 95L]; Shape = int32Shape }
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsCharPredicateBuiltins() && isHtmlParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_html_ident_char_ascii" value
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isAttrNameChar" when useFcsInlineCharPredicates() && isHtmlParserSource ->
            match args with
            | [value] ->
                {
                    Expr =
                        andMany [
                            HL.Op(ICmp(W64, Eq), [charWhitespace value; intLit 0L])
                            charNe value 47L
                            charNe value 62L
                            charNe value 61L
                            charNe value 34L
                            charNe value 39L
                            charNe value 60L
                        ]
                    Shape = int32Shape
                }
            | _ -> failwithf "isAttrNameChar expected one argument, got %d" args.Length
        | _, "isAttrNameChar" when useFcsCharPredicateBuiltins() && isHtmlParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_html_attr_name_ascii" value
            | _ -> failwithf "isAttrNameChar expected one argument, got %d" args.Length
        | _, "op_PipeRight" ->
            match argExprs with
            | [valueExpr; fnExpr] -> lowerPipeRight env valueExpr fnExpr
            | _ -> failwithf "op_PipeRight expected a value and function, got %d arguments" argExprs.Length
        | _, "op_PipeRight2" ->
            match argExprs with
            | [valueExpr; fnExpr] -> lowerPipeRight env valueExpr fnExpr
            | _ -> failwithf "op_PipeRight2 expected a tuple value and function, got %d arguments" argExprs.Length
        | _, "op_PipeLeft" ->
            match argExprs with
            | [fnExpr; valueExpr] -> lowerPipeRight env valueExpr fnExpr
            | _ -> failwithf "op_PipeLeft expected a function and value, got %d arguments" argExprs.Length
        | _, "op_PipeLeft2" ->
            match argExprs with
            | [fnExpr; valueExpr] -> lowerPipeRight env valueExpr fnExpr
            | _ -> failwithf "op_PipeLeft2 expected a function and tuple value, got %d arguments" argExprs.Length
        | _, ("cssPeekToken" | "htmlPeekToken") when useFcsInlineParserTokenHelpers() ->
            match argExprs with
            | [stateExpr] ->
                    tryLowerParserTokenPeekOrEof env stateExpr
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = UnknownValue }
                        | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length)
            | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length
        | _, ("cssAdvanceToken" | "htmlAdvanceToken") when useFcsInlineParserTokenHelpers() ->
            match argExprs with
            | [stateExpr] ->
                    tryLowerParserTokenAdvanceOrEof env stateExpr
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = UnknownValue }
                        | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length)
            | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length
        | _, "atEnd" when isParserHelperCall "atEnd" ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerAtEnd env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserAtEnd env stateExpr)
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = fallbackCallShape () }
                        | _ -> failwithf "ParserCombinators.atEnd expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.atEnd expected one argument, got %d" argExprs.Length
        | _, "peek" when isParserHelperCall "peek" ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerPeek env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserPeek env stateExpr)
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = fallbackCallShape () }
                        | _ -> failwithf "ParserCombinators.peek expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.peek expected one argument, got %d" argExprs.Length
        | _, "advance" when isParserHelperCall "advance" ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerAdvance env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserAdvance env stateExpr)
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = fallbackCallShape () }
                        | _ -> failwithf "ParserCombinators.advance expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.advance expected one argument, got %d" argExprs.Length
        | _, "check" ->
            match argExprs with
            | [stateExpr; tokExpr] ->
                tryLowerParserCheck env stateExpr tokExpr
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state; tok] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr; tok.Expr]); Shape = UnknownValue }
                        | _ -> failwithf "check expected two arguments, got %d" argExprs.Length)
            | [stateExpr] ->
                let stateId = freshIdent "partial_check_state"
                let tokenId = freshIdent "partial_check_token"
                let state = lowerExprWithShape env stateExpr
                let stateForBody = { state with Expr = HL.Var stateId }
                let expected = { Expr = HL.Var tokenId; Shape = UnionValue "Token" }
                tryLowerParserCheckValues env stateForBody expected
                |> Option.map (fun lowered -> { Expr = closureValueWithBindings "partial_check_fn" [stateId, state.Expr] [tokenId] lowered.Expr; Shape = UnknownValue })
                    |> Option.defaultWith (fun () ->
                        match loweredArgs with
                        | [state] -> { Expr = HL.Call(HL.Var(sourceIdent canonicalFuncName), [state.Expr]); Shape = UnknownValue }
                        | _ -> failwithf "check expected one or two arguments, got %d" argExprs.Length)
            | _ -> failwithf "check expected two arguments, got %d" argExprs.Length
        | _, "op_ColonColon" ->
            lowerListCons env argExprs
        | _, "op_Append" ->
            match loweredArgs with
            | [left; right] -> lowerListAppendValues left right
            | _ -> failwithf "op_Append expected two arguments, got %d" loweredArgs.Length
        | _, "StringBuilder" ->
            { Expr = fsharpResizeArrayNew (); Shape = StringBuilderValue }
        | _, "ResizeArray" ->
            let elemShape =
                funcTypeArgShapes ()
                |> List.tryHead
                |> Option.defaultValue UnknownValue
            { Expr = fsharpResizeArrayNew (); Shape = ResizeArrayValue elemShape }
        | _, typeName when args.Length = 0 && Map.containsKey typeName env.Types.Unions ->
            { Expr = HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:__empty" typeName) [], []); Shape = UnknownValue }
        | _, "printfn"
        | _, "eprintfn"
        | _, "failwith"
        | _, "failwithf" ->
            { Expr = intLit 0L; Shape = int32Shape }
        | _, "enum" ->
            match loweredArgs with
            | [value] ->
                let targetShape =
                    funcTypeArgShapes ()
                    |> List.tryHead
                    |> Option.defaultValue int32Shape
                let raw =
                    match value.Shape with
                    | IntValue _ -> coerceIntExpr W64 value.Expr value.Shape
                    | _ -> taggedNumberToRawInt value
                {
                    Expr = raw
                    Shape =
                        match targetShape with
                        | EnumValue _ -> targetShape
                        | _ -> int32Shape
                }
            | _ -> failwithf "enum expected one argument, got %d" loweredArgs.Length
        | _, "sprintf" ->
            match loweredArgs with
            | fmt :: _ -> { Expr = fmt.Expr; Shape = StringValue }
            | [] -> { Expr = stringLit ""; Shape = StringValue }
        | _, "IsHighSurrogate" ->
            match loweredArgs with
            | [value] ->
                let code = coerceIntExpr W64 value.Expr value.Shape
                {
                    Expr =
                        HL.Op(IAnd W64, [
                            HL.Op(ICmp(W64, Ge), [code; intLit 0xD800L])
                            HL.Op(ICmp(W64, Le), [code; intLit 0xDBFFL])
                        ])
                    Shape = int32Shape
                }
            | _ -> failwithf "Char.IsHighSurrogate expected one argument, got %d" loweredArgs.Length
        | _, "IsLowSurrogate" ->
            match loweredArgs with
            | [value] ->
                let code = coerceIntExpr W64 value.Expr value.Shape
                {
                    Expr =
                        HL.Op(IAnd W64, [
                            HL.Op(ICmp(W64, Ge), [code; intLit 0xDC00L])
                            HL.Op(ICmp(W64, Le), [code; intLit 0xDFFFL])
                        ])
                    Shape = int32Shape
                }
            | _ -> failwithf "Char.IsLowSurrogate expected one argument, got %d" loweredArgs.Length
        | _, "IsUpper" ->
            match loweredArgs with
            | [value] ->
                let code = coerceIntExpr W64 value.Expr value.Shape
                { Expr = asciiRange code 65L 90L; Shape = int32Shape }
            | _ -> failwithf "Char.IsUpper expected one argument, got %d" loweredArgs.Length
        | _, "IsLower" ->
            match loweredArgs with
            | [value] ->
                let code = coerceIntExpr W64 value.Expr value.Shape
                { Expr = asciiRange code 97L 122L; Shape = int32Shape }
            | _ -> failwithf "Char.IsLower expected one argument, got %d" loweredArgs.Length
        | _, "IsDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_digit_ascii" value
            | _ -> failwithf "Char.IsDigit expected one argument, got %d" args.Length
        | _, "IsDigit" ->
            match args with
            | [value] -> { Expr = asciiRange value 48L 57L; Shape = int32Shape }
            | _ -> failwithf "Char.IsDigit expected one argument, got %d" args.Length
        | _, "IsLetter" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_letter_ascii" value
            | _ -> failwithf "Char.IsLetter expected one argument, got %d" args.Length
        | _, "IsLetter" ->
            match args with
            | [value] ->
                { Expr = HL.Op(IOr W64, [asciiRange value 65L 90L; asciiRange value 97L 122L]); Shape = int32Shape }
            | _ -> failwithf "Char.IsLetter expected one argument, got %d" args.Length
        | _, "IsLetterOrDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_letter_or_digit_ascii" value
            | _ -> failwithf "Char.IsLetterOrDigit expected one argument, got %d" args.Length
        | _, "IsLetterOrDigit" ->
            match args with
            | [value] ->
                { Expr = HL.Op(IOr W64, [asciiRange value 48L 57L; HL.Op(IOr W64, [asciiRange value 65L 90L; asciiRange value 97L 122L])]); Shape = int32Shape }
            | _ -> failwithf "Char.IsLetterOrDigit expected one argument, got %d" args.Length
        | _, "IsWhiteSpace" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_whitespace_ascii" value
            | _ -> failwithf "Char.IsWhiteSpace expected one argument, got %d" args.Length
        | _, "IsWhiteSpace" ->
            match args with
            | [value] ->
                {
                    Expr =
                        HL.Op(IOr W64, [
                            HL.Op(ICmp(W64, Eq), [value; intLit 32L])
                            HL.Op(IOr W64, [
                                HL.Op(ICmp(W64, Eq), [value; intLit 9L])
                                HL.Op(IOr W64, [
                                    HL.Op(ICmp(W64, Eq), [value; intLit 10L])
                                    HL.Op(ICmp(W64, Eq), [value; intLit 13L])
                                ])
                            ])
                        ])
                    Shape = int32Shape
                }
            | _ -> failwithf "Char.IsWhiteSpace expected one argument, got %d" args.Length
        | _, ("ToUpper" | "ToUpperInvariant") when not loweredArgs.IsEmpty ->
            match loweredArgs with
            | [value] when value.Shape = CharValue ->
                { Expr = charToUpperInvariant value.Expr; Shape = CharValue }
            | [value] ->
                { Expr = call "method_str_toUpperCase" [fsharpStringOfValue value]; Shape = StringValue }
            | _ -> failwithf "Char.ToUpperInvariant expected one argument, got %d" loweredArgs.Length
        | _, ("ToLower" | "ToLowerInvariant") when not loweredArgs.IsEmpty ->
            match loweredArgs with
            | [value] when value.Shape = CharValue ->
                { Expr = charToLowerInvariant value.Expr; Shape = CharValue }
            | [value] ->
                { Expr = call "method_str_toLowerCase" [fsharpStringOfValue value]; Shape = StringValue }
            | _ -> failwithf "Char.ToLowerInvariant expected one argument, got %d" loweredArgs.Length
        | _, "TryParse" ->
            parseNumberTuple ()
        | _, "Parse" ->
            let isFloatParse =
                funcName.Contains("Double", StringComparison.Ordinal)
                || funcName.Contains("Single", StringComparison.Ordinal)
                || funcName.Contains("float", StringComparison.OrdinalIgnoreCase)
            match loweredMethodArgs () with
            | value :: _ when isFloatParse ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = toRawFloat64Value value; Shape = RawFloat64Value }
                else
                    { Expr = toFloatValue value; Shape = FloatValue }
            | [value] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt" [value.Expr]); Shape = int32Shape }
            | args -> failwithf "Parse expected one argument, got %d" args.Length
        | _, "ToInt32" ->
            match loweredMethodArgs () with
            | [value] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt" [value.Expr]); Shape = int32Shape }
            | [value; radix] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); Shape = int32Shape }
            | args -> failwithf "Convert.ToInt32 expected one or two arguments, got %d" args.Length
        | _, "ToInt64" ->
            match loweredMethodArgs () with
            | [value] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt" [value.Expr]); Shape = int64Shape }
            | [value; radix] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); Shape = int64Shape }
            | args -> failwithf "Convert.ToInt64 expected one or two arguments, got %d" args.Length
        | _, "ToUInt32" ->
            match loweredMethodArgs () with
            | [value] ->
                { Expr = zeroExtend32 (untagFromHiddenSlot "int64" (call "parseInt" [value.Expr])); Shape = unsignedInt32Shape }
            | [value; radix] ->
                { Expr = zeroExtend32 (untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr])); Shape = unsignedInt32Shape }
            | args -> failwithf "Convert.ToUInt32 expected one or two arguments, got %d" args.Length
        | _, "ToUInt64" ->
            match loweredMethodArgs () with
            | [value] ->
                { Expr = untagFromHiddenSlot "uint64" (call "parseInt" [value.Expr]); Shape = unsignedInt64Shape }
            | [value; radix] ->
                { Expr = untagFromHiddenSlot "uint64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); Shape = unsignedInt64Shape }
            | args -> failwithf "Convert.ToUInt64 expected one or two arguments, got %d" args.Length
        | _, "ToDouble"
        | _, "ToSingle" ->
            match loweredMethodArgs () with
            | [value] ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = toRawFloat64Value value; Shape = RawFloat64Value }
                else
                    { Expr = toFloatValue value; Shape = FloatValue }
            | args -> failwithf "Convert.%s expected one argument, got %d" lastName args.Length
        | _, "ToByte" ->
            match loweredMethodArgs () with
            | [value] -> { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFL]); Shape = IntValue(W8, Unsigned) }
            | [value; radix] ->
                { Expr = HL.Op(IAnd W64, [untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); intLit 0xFFL]); Shape = IntValue(W8, Unsigned) }
            | args -> failwithf "Convert.ToByte expected one or two arguments, got %d" args.Length
        | _, "ConvertFromUtf32" ->
            match args with
            | [value] -> { Expr = call "str_fromCharCode" [dwTaggedInt value]; Shape = StringValue }
            | _ -> failwithf "Char.ConvertFromUtf32 expected one argument, got %d" args.Length
        | _, "int64" ->
            match loweredArgs with
            | [value] -> { Expr = coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape; Shape = int64Shape }
            | [] -> { Expr = intLit 0L; Shape = int64Shape }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "uint64" ->
            match loweredArgs with
            | [value] -> { Expr = coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape; Shape = unsignedInt64Shape }
            | [] -> { Expr = intLit 0L; Shape = unsignedInt64Shape }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "byte"
        | _, "uint8" ->
            match loweredArgs with
            | [value] -> { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFL]); Shape = IntValue(W8, Unsigned) }
            | [] -> { Expr = intLit 0L; Shape = IntValue(W8, Unsigned) }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "int8"
        | _, "sbyte"
        | _, "ToSByte" ->
            match loweredArgs with
            | [value] -> { Expr = signExtend8 (taggedNumberToRawInt value); Shape = IntValue(W8, Signed) }
            | [] -> { Expr = intLit 0L; Shape = IntValue(W8, Signed) }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "int16"
        | _, "ToInt16" ->
            match loweredArgs with
            | [value] -> { Expr = signExtend16 (taggedNumberToRawInt value); Shape = IntValue(W16, Signed) }
            | [] -> { Expr = intLit 0L; Shape = IntValue(W16, Signed) }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "uint16" ->
            match loweredArgs with
            | [value] -> { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFFFL]); Shape = IntValue(W16, Unsigned) }
            | [] -> { Expr = intLit 0L; Shape = IntValue(W16, Unsigned) }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "char" ->
            match loweredArgs with
            | [value] -> { Expr = HL.Op(IAnd W64, [taggedNumberToRawInt value; intLit 0xFFFFL]); Shape = CharValue }
            | [] -> { Expr = intLit 0L; Shape = CharValue }
            | _ -> failwithf "char expected one argument, got %d" loweredArgs.Length
        | _, "uint"
        | _, "uint32" ->
            match loweredArgs with
            | [value] -> { Expr = zeroExtend32 (taggedNumberToRawInt value); Shape = unsignedInt32Shape }
            | [] -> { Expr = intLit 0L; Shape = unsignedInt32Shape }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "int" ->
            match loweredArgs with
            | [value] when isIntShape value.Shape || value.Shape = CharValue ->
                { Expr = coerceIntExpr W64 value.Expr value.Shape; Shape = int32Shape }
            | [value] -> { Expr = taggedNumberToRawInt value; Shape = int32Shape }
            | [] -> { Expr = intLit 0L; Shape = int32Shape }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "float"
        | _, "double"
        | _, "single" ->
            match loweredArgs with
            | [value] ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = toRawFloat64Value value; Shape = RawFloat64Value }
                else
                    { Expr = toFloatValue value; Shape = FloatValue }
            | [] ->
                if useFcsRawFloatIntrinsics() then
                    { Expr = rawFloat64BitsLit 0.0; Shape = RawFloat64Value }
                else
                    { Expr = HL.Lit(HL.LFloat 0.0); Shape = FloatValue }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "abs" ->
            match loweredArgs with
            | [value] when useFcsRawFloatIntrinsics() && isFloatShape value.Shape ->
                { Expr = HL.Op(IAnd W64, [toRawFloat64Value value; intLit Int64.MaxValue]); Shape = RawFloat64Value }
            | [value] when value.Shape = FloatValue ->
                { Expr = call "math_abs" [value.Expr]; Shape = FloatValue }
            | [value] ->
                let shape =
                    match value.Shape with
                    | IntValue _ -> value.Shape
                    | _ -> int64Shape
                let width = intShapeWidth shape |> Option.defaultValue W64
                let coerced = coerceIntExpr width value.Expr value.Shape
                { Expr = HL.IfRawBool(HL.Op(ICmp(width, Lt), [coerced; intLit 0L]), HL.Op(ISub width, [intLit 0L; coerced]), coerced); Shape = shape }
            | _ -> failwithf "abs expected one argument, got %d" loweredArgs.Length
        | _, "sqrt" ->
            match loweredArgs with
            | [value] when useFcsRawFloatIntrinsics() ->
                { Expr = HL.Intrinsic(FloatSqrt, [toRawFloat64Value value]); Shape = RawFloat64Value }
            | [value] -> { Expr = call "math_sqrt" [toFloatValue value]; Shape = FloatValue }
            | _ -> failwithf "sqrt expected one argument, got %d" loweredArgs.Length
        | _, "floor" ->
            match loweredArgs with
            | [value] -> { Expr = call "math_floor" [toFloatValue value]; Shape = FloatValue }
            | _ -> failwithf "floor expected one argument, got %d" loweredArgs.Length
        | _, "string" ->
            match loweredArgs with
            | [value] when value.Shape = StringValue -> value
            | [value] -> { Expr = fsharpStringOfValue value; Shape = StringValue }
            | [] -> { Expr = stringLit ""; Shape = StringValue }
            | _ -> failwithf "string expected one argument, got %d" loweredArgs.Length
        | _, "min" ->
            match loweredArgs with
            | [source] when isFSharpArrayShape source.Shape -> lowerArrayMinMaxValue (ICmp(W64, Lt)) 0L source
            | [source] when isListShape source.Shape -> lowerListMinMaxValue (ICmp(W64, Lt)) 0L source
            | _ -> numericMinMaxOrPartial (ICmp(W64, Lt)) 0L loweredArgs
        | _, "max" ->
            match loweredArgs with
            | [source] when isFSharpArrayShape source.Shape -> lowerArrayMinMaxValue (ICmp(W64, Gt)) 2L source
            | [source] when isListShape source.Shape -> lowerListMinMaxValue (ICmp(W64, Gt)) 2L source
            | _ -> numericMinMaxOrPartial (ICmp(W64, Gt)) 2L loweredArgs
        | name, _ when isCollectionOp "sum" name lastName ->
            match loweredArgs with
            | [source] when isArrayLikeShape source.Shape || isListShape source.Shape -> lowerCollectionSumValue source
            | _ -> failwithf "%s expected one collection argument, got %d" funcName loweredArgs.Length
        | _, "fst" ->
            match args with
            | [value] -> lowerTupleGet 0L value
            | _ -> failwithf "fst expected one argument, got %d" args.Length
        | _, "snd" ->
            match args with
            | [value] -> lowerTupleGet 1L value
            | _ -> failwithf "snd expected one argument, got %d" args.Length
        | _, "not" ->
            match args with
            | [value] -> { Expr = HL.Op(ICmp(W64, Eq), [value; intLit 0L]); Shape = int32Shape }
            | _ -> failwithf "not expected one argument, got %d" args.Length
        | name, _ when isNamedOptionOp "get" name lastName || (lastName = "get" && loweredArgs.Length = 1 && isFSharpOptionShape loweredArgs.[0].Shape) ->
            match loweredArgs with
            | [value] ->
                let valueShape = optionLikeElementShape value.Shape
                { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue value.Expr); Shape = valueShape }
            | _ -> failwithf "Option.get expected one argument, got %d" loweredArgs.Length
        | name, _ when isOptionDefaultValue name lastName ->
            match loweredArgs with
            | [defaultValue; optionValue] -> lowerOptionDefaultValue defaultValue optionValue
            | [defaultValue] ->
                let defaultId = freshIdent "partial_option_default_value"
                let sourceId = freshIdent "partial_option_default_source"
                let capturedDefault = { defaultValue with Expr = HL.Var defaultId }
                let source = { Expr = HL.Var sourceId; Shape = OptionValue defaultValue.Shape }
                let result = lowerOptionDefaultValue capturedDefault source
                { Expr = closureValueWithBindings "partial_option_default_value_fn" [defaultId, defaultValue.Expr] [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.defaultValue expected one or two arguments, got %d" loweredArgs.Length
        | name, "defaultWith" when name = "Option.defaultWith" || name.EndsWith(".Option.defaultWith", StringComparison.Ordinal) || (lastName = "defaultWith" && loweredArgs.Length = 2 && isFSharpOptionShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [fallbackExpr; optionExpr] -> lowerOptionDefaultWithValue env fallbackExpr (lowerExprWithShape env optionExpr)
            | [fallbackExpr] ->
                let sourceId = freshIdent "partial_option_default_with_source"
                let source = { Expr = HL.Var sourceId; Shape = OptionValue UnknownValue }
                let result = lowerOptionDefaultWithValue env fallbackExpr source
                { Expr = closureValue "partial_option_default_with_fn" [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.defaultWith expected one or two arguments, got %d" argExprs.Length
        | name, _ when isNamedOptionOp "bind" name lastName || (lastName = "bind" && not (Set.contains "bind" env.Locals) && (loweredArgs.Length = 1 || loweredArgs.Length = 2)) ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerOptionBindValue env fnExpr (lowerExprWithShape env sourceExpr)
            | [fnExpr] ->
                let sourceId = freshIdent "partial_option_bind_source"
                let source = { Expr = HL.Var sourceId; Shape = OptionValue UnknownValue }
                let result = lowerOptionBindValue env fnExpr source
                { Expr = closureValue "partial_option_bind_fn" [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.bind expected one or two arguments, got %d" argExprs.Length
        | name, _ when isNamedOptionOp "map" name lastName || (lastName = "map" && loweredArgs.Length = 2 && isFSharpOptionShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerOptionMapValue env fnExpr (lowerExprWithShape env sourceExpr)
            | [fnExpr] ->
                let sourceId = freshIdent "partial_option_map_source"
                let source = { Expr = HL.Var sourceId; Shape = OptionValue UnknownValue }
                let result = lowerOptionMapValue env fnExpr source
                { Expr = closureValue "partial_option_map_fn" [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.map expected one or two arguments, got %d" argExprs.Length
        | name, _ when isNamedOptionOp "orElse" name lastName || (lastName = "orElse" && loweredArgs.Length = 2 && isFSharpOptionShape loweredArgs.[1].Shape) ->
            match loweredArgs with
            | [fallback; source] -> lowerOptionOrElseValue fallback source
            | [fallback] ->
                let fallbackId = freshIdent "partial_option_or_else_fallback"
                let sourceId = freshIdent "partial_option_or_else_source"
                let fallbackValue = { fallback with Expr = HL.Var fallbackId }
                let sourceShape = if isFSharpOptionShape fallback.Shape then fallback.Shape else OptionValue UnknownValue
                let source = { Expr = HL.Var sourceId; Shape = sourceShape }
                let result = lowerOptionOrElseValue fallbackValue source
                { Expr = closureValueWithBindings "partial_option_or_else_fn" [fallbackId, fallback.Expr] [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.orElse expected one or two arguments, got %d" loweredArgs.Length
        | name, _ when isNamedOptionOp "orElseWith" name lastName || (lastName = "orElseWith" && loweredArgs.Length = 2 && isFSharpOptionShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [fallbackExpr; sourceExpr] -> lowerOptionOrElseWithValue env fallbackExpr (lowerExprWithShape env sourceExpr)
            | [fallbackExpr] ->
                let sourceId = freshIdent "partial_option_or_else_with_source"
                let source = { Expr = HL.Var sourceId; Shape = OptionValue UnknownValue }
                let result = lowerOptionOrElseWithValue env fallbackExpr source
                { Expr = closureValue "partial_option_or_else_with_fn" [sourceId] result.Expr; Shape = UnknownValue }
            | _ -> failwithf "Option.orElseWith expected one or two arguments, got %d" argExprs.Length
        | name, _ when isNamedOptionOp "isSome" name lastName || (lastName = "isSome" && loweredArgs.Length = 1 && (isFSharpOptionShape loweredArgs.[0].Shape || not (Set.contains "isSome" env.Locals))) ->
            match loweredArgs with
            | [source] -> { Expr = privateOptionSomeTest source.Expr; Shape = int32Shape }
            | _ -> failwithf "Option.isSome expected one argument, got %d" loweredArgs.Length
        | name, _ when isNamedOptionOp "isNone" name lastName || (lastName = "isNone" && loweredArgs.Length = 1 && (isFSharpOptionShape loweredArgs.[0].Shape || not (Set.contains "isNone" env.Locals))) ->
            match loweredArgs with
            | [source] -> { Expr = privateOptionNoneTest source.Expr; Shape = int32Shape }
            | _ -> failwithf "Option.isNone expected one argument, got %d" loweredArgs.Length
        | name, _ when isNamedOptionOp "toList" name lastName || (lastName = "toList" && loweredArgs.Length = 1 && isFSharpOptionShape loweredArgs.[0].Shape) ->
            match loweredArgs with
            | [source] -> lowerOptionToListValue source
            | _ -> failwithf "Option.toList expected one argument, got %d" loweredArgs.Length
        | _, "op_ComposeRight" ->
            match argExprs with
            | [firstFn; secondFn] ->
                let argId = freshIdent "compose_arg"
                let arg = { Expr = HL.Var argId; Shape = UnknownValue }
                let first = lowerApplyFunctionExpr env firstFn [arg]
                let second = lowerApplyFunctionExpr env secondFn [first]
                { Expr = closureValue "compose_right_fn" [argId] second.Expr; Shape = UnknownValue }
            | _ -> failwithf "op_ComposeRight expected two functions, got %d" argExprs.Length
        | _, "op_ComposeLeft" ->
            match argExprs with
            | [secondFn; firstFn] ->
                let argId = freshIdent "compose_arg"
                let arg = { Expr = HL.Var argId; Shape = UnknownValue }
                let first = lowerApplyFunctionExpr env firstFn [arg]
                let second = lowerApplyFunctionExpr env secondFn [first]
                { Expr = closureValue "compose_left_fn" [argId] second.Expr; Shape = UnknownValue }
            | _ -> failwithf "op_ComposeLeft expected two functions, got %d" argExprs.Length
        | name, _ when isListToArrayConversion name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerToArrayValue value; Shape = ArrayValue(arrayElementShape value.Shape) }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isSeqToArrayConversion name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerSeqToArrayValue value; Shape = ArrayValue(arrayElementShape value.Shape) }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isArrayToListConversion name lastName ->
            match loweredArgs with
            | [value] -> lowerArrayToListConversionValue value
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isMapOfListConversion name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerToListValue value; Shape = mapShapeFromEntryCollection value.Shape }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isSetOfListConversion name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerToListValue value; Shape = ListValue(arrayElementShape value.Shape) }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionIdentity name lastName ->
            match loweredArgs with
            | [value] -> value
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "distinct" name lastName ->
            match loweredArgs with
            | [value] -> lowerDistinctValue value
            | _ -> failwithf "%s expected one argument, got %d" funcName loweredArgs.Length
        | name, _ when isCollectionOp "rev" name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerListRevValue (lowerToListValue value); Shape = ListValue(arrayElementShape value.Shape) }
            | _ -> failwithf "List.rev expected one argument, got %d" loweredArgs.Length
        | name, _ when isCollectionOp "sort" name lastName ->
            match loweredArgs with
            | [value] when isFSharpArrayShape value.Shape -> lowerArraySortValue value
            | [_] -> failwith "Only Array.sort is supported by FCS lowering currently"
            | _ -> failwithf "Array.sort expected one argument, got %d" loweredArgs.Length
        | name, _ when isCollectionOp "sortBy" name lastName ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerListSortByValue env fnExpr (lowerExprWithShape env sourceExpr)
            | _ -> failwithf "List.sortBy expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "sortWith" name lastName ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerCollectionSortWith env fnExpr sourceExpr
            | [fnExpr] ->
                let sourceId = freshIdent "partial_collection_sortwith"
                let source = { Expr = HL.Var sourceId; Shape = UnknownValue }
                { Expr = closureValue "partial_collection_sortwith_fn" [sourceId] (lowerCollectionSortWithValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.sortWith expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "minBy" name lastName ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerCollectionMinMaxBy env fnExpr sourceExpr (ICmp(W64, Lt)) 0L
            | [fnExpr] ->
                let sourceId = freshIdent "partial_collection_minby"
                let source = { Expr = HL.Var sourceId; Shape = UnknownValue }
                { Expr = closureValue "partial_collection_minby_fn" [sourceId] (lowerCollectionMinMaxByValue env fnExpr source (ICmp(W64, Lt)) 0L).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.minBy expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "maxBy" name lastName ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerCollectionMinMaxBy env fnExpr sourceExpr (ICmp(W64, Gt)) 2L
            | [fnExpr] ->
                let sourceId = freshIdent "partial_collection_maxby"
                let source = { Expr = HL.Var sourceId; Shape = UnknownValue }
                { Expr = closureValue "partial_collection_maxby_fn" [sourceId] (lowerCollectionMinMaxByValue env fnExpr source (ICmp(W64, Gt)) 2L).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.maxBy expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "sumBy" name lastName ->
            match argExprs with
            | [fnExpr; sourceExpr] -> lowerCollectionSumBy env fnExpr sourceExpr
            | [fnExpr] ->
                let sourceId = freshIdent "partial_collection_sumby"
                let source = { Expr = HL.Var sourceId; Shape = UnknownValue }
                { Expr = closureValue "partial_collection_sumby_fn" [sourceId] (lowerCollectionSumByValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.sumBy expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "head" name lastName ->
            match loweredArgs with
            | [value] when isListShape value.Shape -> { Expr = listHeadRaw value.Expr; Shape = arrayElementShape value.Shape }
            | [value] when value.Shape = StringValue -> { Expr = lowerStringHeadValue value; Shape = CharValue }
            | [value] when isFSharpArrayShape value.Shape -> { Expr = arrayGetForShape value.Shape value.Expr (intLit 0L); Shape = arrayElementShape value.Shape }
            | [value] -> lowerTupleGet 0L value.Expr
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "length" name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerLengthValue value; Shape = int32Shape }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "take" name lastName ->
            match loweredArgs with
            | [count; source] -> lowerListTakeValue count source
            | [count] ->
                let countId = freshIdent "partial_list_take_count"
                let listId = freshIdent "partial_list_take"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                let countValue = { count with Expr = HL.Var countId }
                { Expr = closureValueWithBindings "partial_list_take_fn" [countId, count.Expr] [listId] (lowerListTakeValue countValue source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.take expected one or two arguments, got %d" loweredArgs.Length
        | name, _ when isCollectionOp "tryHead" name lastName ->
            match loweredArgs with
            | [value] when isListShape value.Shape -> lowerListTryHeadValue value
            | [value] when value.Shape = StringValue -> lowerStringTryHeadValue value
            | [value] -> lowerArrayTryHeadValue value
            | _ -> failwithf "%s expected one argument, got %d" funcName loweredArgs.Length
        | name, _ when isArrayCollectionOp "map" name lastName ->
            match argExprs with
            | [fnExpr; arrayExpr] -> lowerArrayMapValue env fnExpr (lowerExprWithShape env arrayExpr)
            | _ -> failwithf "Array.map expected two arguments, got %d" argExprs.Length
        | name, _ when isArrayCollectionOp "mapi" name lastName ->
            match argExprs with
            | [fnExpr; arrayExpr] -> lowerArrayMapiValue env fnExpr (lowerExprWithShape env arrayExpr)
            | _ -> failwithf "Array.mapi expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "map" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListMap env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_map"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_map_fn" [listId] (lowerListMapValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.map expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "mapi" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListMapi env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_mapi"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_mapi_fn" [listId] (lowerListMapiValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.mapi expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "map2" name lastName ->
            match argExprs with
            | [fnExpr; leftExpr; rightExpr] -> lowerListMap2 env fnExpr leftExpr rightExpr
            | [fnExpr] ->
                let pairId = freshIdent "partial_list_map2_pair"
                let pair = HL.Var pairId
                let left = { Expr = fsharpPackedFieldGet pair 0L; Shape = ListValue UnknownValue }
                let right = { Expr = fsharpPackedFieldGet pair 1L; Shape = ListValue UnknownValue }
                { Expr = closureValue "partial_list_map2_fn" [pairId] (lowerListMap2Value env fnExpr left right).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.map2 expected three arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "iter" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerCollectionIter env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_iter"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_iter_fn" [listId] (lowerCollectionIterValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.iter expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "iteri" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerCollectionIteri env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_iteri"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_iteri_fn" [listId] (lowerCollectionIteriValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.iteri expected one or two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "collect" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListCollect env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_collect"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_collect_fn" [listId] (lowerListCollectValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.collect expected two arguments, got %d" argExprs.Length
        | name, _ when isMapOp "fold" name lastName || (lastName = "fold" && loweredArgs.Length = 3 && isMapShape loweredArgs.[2].Shape) ->
            match argExprs with
            | [fnExpr; stateExpr; sourceExpr] -> lowerMapFold env fnExpr stateExpr sourceExpr
            | _ -> failwithf "Map.fold expected three arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "fold" name lastName ->
            match argExprs with
            | [fnExpr; stateExpr; sourceExpr] -> lowerCollectionFold env fnExpr stateExpr sourceExpr
            | [fnExpr; stateExpr] ->
                let sourceId = freshIdent "partial_list_fold"
                let stateId = freshIdent "partial_list_fold_state"
                let source = { Expr = HL.Var sourceId; Shape = UnknownValue }
                let state = lowerExprWithShape env stateExpr
                let capturedState = { state with Expr = HL.Var stateId }
                { Expr = closureValueWithBindings "partial_list_fold_fn" [stateId, state.Expr] [sourceId] (lowerCollectionFoldValue env fnExpr capturedState source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.fold expected two or three arguments, got %d" argExprs.Length
        | name, _ when isArrayCollectionOp "filter" name lastName ->
            match argExprs with
            | [fnExpr; arrayExpr] -> lowerArrayFilterValue env fnExpr (lowerExprWithShape env arrayExpr)
            | _ -> failwithf "Array.filter expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "filter" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListFilter env fnExpr listExpr false
            | [fnExpr] ->
                let listId = freshIdent "partial_list_filter"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_filter_fn" [listId] (lowerListFilterValue env fnExpr source false).Expr; Shape = UnknownValue }
            | _ -> failwithf "%s expected two arguments, got %d" funcName argExprs.Length
        | name, _ when isCollectionOp "choose" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] ->
                let source = lowerExprWithShape env listExpr
                if isFSharpArrayShape source.Shape then
                    lowerArrayFilterToListValue env fnExpr source true
                else
                    lowerListFilterValue env fnExpr source true
            | [fnExpr] ->
                let listId = freshIdent "partial_list_choose"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_choose_fn" [listId] (lowerListFilterValue env fnExpr source true).Expr; Shape = UnknownValue }
            | _ -> failwithf "%s expected two arguments, got %d" funcName argExprs.Length
        | name, _ when isCollectionOp "exists" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListPredicateFold env fnExpr listExpr true
            | [fnExpr] ->
                let listId = freshIdent "partial_list_exists"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_exists_fn" [listId] (lowerListPredicateFoldValue env fnExpr source true).Expr; Shape = UnknownValue }
            | _ -> failwithf "%s expected two arguments, got %d" funcName argExprs.Length
        | name, _ when isCollectionOp "forall" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListPredicateFold env fnExpr listExpr false
            | [fnExpr] ->
                let listId = freshIdent "partial_list_forall"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_forall_fn" [listId] (lowerListPredicateFoldValue env fnExpr source false).Expr; Shape = UnknownValue }
            | _ -> failwithf "%s expected two arguments, got %d" funcName argExprs.Length
        | name, _ when isCollectionOp "find" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListFind env fnExpr listExpr false
            | [fnExpr] ->
                let listId = freshIdent "partial_list_find"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_find_fn" [listId] (lowerListFindValue env fnExpr source false).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.find expected two arguments, got %d" argExprs.Length
        | name, "tryFind" when name = "Map.tryFind" || name.EndsWith(".Map.tryFind", StringComparison.Ordinal) || (name = "tryFind" && loweredArgs.Length = 2 && isMapShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [keyExpr; mapExpr] -> lowerMapTryFind env keyExpr mapExpr
            | _ -> failwithf "Map.tryFind expected two arguments, got %d" argExprs.Length
        | name, "find" when name = "Map.find" || name.EndsWith(".Map.find", StringComparison.Ordinal) || (name = "find" && loweredArgs.Length = 2 && isMapShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [keyExpr; mapExpr] -> lowerMapFind env keyExpr mapExpr
            | _ -> failwithf "Map.find expected two arguments, got %d" argExprs.Length
        | name, "containsKey" when name = "Map.containsKey" || name.EndsWith(".Map.containsKey", StringComparison.Ordinal) || (name = "containsKey" && loweredArgs.Length = 2 && isMapShape loweredArgs.[1].Shape) ->
            match argExprs with
            | [keyExpr; mapExpr] -> lowerMapContainsKey env keyExpr mapExpr
            | _ -> failwithf "Map.containsKey expected two arguments, got %d" argExprs.Length
        | name, "add" when name = "Map.add" || name.EndsWith(".Map.add", StringComparison.Ordinal) || (lastName = "add" && loweredArgs.Length = 3 && isMapShape loweredArgs.[2].Shape) ->
            match argExprs with
            | [keyExpr; valueExpr; mapExpr] -> lowerMapAdd env keyExpr valueExpr mapExpr
            | _ -> failwithf "Map.add expected three arguments, got %d" argExprs.Length
        | name, "change" when name = "Map.change" || name.EndsWith(".Map.change", StringComparison.Ordinal) || (name = "change" && loweredArgs.Length = 3 && isMapShape loweredArgs.[2].Shape) ->
            match argExprs with
            | [keyExpr; changeExpr; mapExpr] ->
                lowerMapChangeValue env (lowerExprWithShape env keyExpr) changeExpr (lowerExprWithShape env mapExpr)
            | _ -> failwithf "Map.change expected three arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "tryFind" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListFind env fnExpr listExpr true
            | [fnExpr] ->
                let listId = freshIdent "partial_list_tryfind"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_tryfind_fn" [listId] (lowerListFindValue env fnExpr source true).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.tryFind expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "tryPick" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListTryPickValue env fnExpr (lowerExprWithShape env listExpr)
            | [fnExpr] ->
                let listId = freshIdent "partial_list_trypick"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_trypick_fn" [listId] (lowerListTryPickValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.tryPick expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "skipWhile" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListSkipWhile env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_skipwhile"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_skipwhile_fn" [listId] (lowerListSkipWhileValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.skipWhile expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "isEmpty" name lastName || isMapOp "isEmpty" name lastName || (lastName = "isEmpty" && loweredArgs.Length = 1 && isMapShape loweredArgs.[0].Shape) ->
            match loweredArgs with
            | [value] -> { Expr = lowerIsEmptyValue value; Shape = int32Shape }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "contains" name lastName || name = "Set.contains" || name.EndsWith(".Set.contains", StringComparison.Ordinal) ->
            match loweredArgs with
            | [item; source] -> lowerCollectionContainsValue name lastName item source
            | _ -> failwithf "%s expected two arguments, got %d" funcName loweredArgs.Length
        | name, _ when isArrayConcat name lastName || (lastName = "concat" && loweredArgs.Length = 1 && isFSharpArrayShape (arrayElementShape loweredArgs.Head.Shape)) ->
            match loweredArgs with
            | [source] -> lowerArrayConcatValue source
            | _ -> failwithf "Array.concat expected one argument, got %d" loweredArgs.Length
        | name, _ when isStringConcat name lastName || (lastName = "concat" && loweredArgs.Length = 2 && loweredArgs.Head.Shape = StringValue) ->
            match loweredArgs with
            | [sep; values] -> lowerStringConcatValue sep values
            | _ -> failwithf "String.concat expected two arguments, got %d" loweredArgs.Length
        | name, _ when isCollectionOp "concat" name lastName ->
            match loweredArgs with
            | [source] -> lowerListConcatValue source
            | _ -> failwithf "List.concat expected one argument, got %d" loweredArgs.Length
        | name, "union" when name = "Set.union" || name.EndsWith(".Set.union", StringComparison.Ordinal) || (lastName = "union" && loweredArgs.Length = 2) ->
            match loweredArgs with
            | [left; right] -> lowerListAppendValues left right
            | _ -> failwithf "Set.union expected two arguments, got %d" loweredArgs.Length
        | _, "op_Equality" when loweredArgs.Length = 1 ->
            let leftArg = loweredArgs.Head
            let leftId = freshIdent "partial_eq_left"
            let left = { leftArg with Expr = HL.Var leftId }
            let rightId = freshIdent "partial_eq"
            let right = { Expr = HL.Var rightId; Shape = left.Shape }
            { Expr = closureValueWithBindings "partial_eq_fn" [leftId, leftArg.Expr] [rightId] (eqExpr left right); Shape = UnknownValue }
        | _, "op_Inequality" when loweredArgs.Length = 1 ->
            let leftArg = loweredArgs.Head
            let leftId = freshIdent "partial_neq_left"
            let left = { leftArg with Expr = HL.Var leftId }
            let rightId = freshIdent "partial_neq"
            let right = { Expr = HL.Var rightId; Shape = left.Shape }
            { Expr = closureValueWithBindings "partial_neq_fn" [leftId, leftArg.Expr] [rightId] (neqExpr left right); Shape = UnknownValue }
        | _, caseName when Map.containsKey caseName env.Types.UnionCases ->
            lowerStandaloneUnionConstruction env funcName caseName argExprs
        | name, _ when name.EndsWith("Native.loadI8", StringComparison.Ordinal) || name = "loadI8" ->
            match args with
            | [addr] -> { Expr = loadIntLane I8 addr; Shape = intLaneShape I8 }
            | _ -> failwithf "Native.loadI8 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.loadU8", StringComparison.Ordinal) || name = "loadU8" ->
            match args with
            | [addr] -> { Expr = loadIntLane U8 addr; Shape = intLaneShape U8 }
            | _ -> failwithf "Native.loadU8 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.loadI16", StringComparison.Ordinal) || name = "loadI16" ->
            match args with
            | [addr] -> { Expr = loadIntLane I16 addr; Shape = intLaneShape I16 }
            | _ -> failwithf "Native.loadI16 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.loadU16", StringComparison.Ordinal) || name = "loadU16" ->
            match args with
            | [addr] -> { Expr = loadIntLane U16 addr; Shape = intLaneShape U16 }
            | _ -> failwithf "Native.loadU16 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.loadI32", StringComparison.Ordinal) || name = "loadI32" ->
            match args with
            | [addr] -> { Expr = loadIntLane I32 addr; Shape = intLaneShape I32 }
            | _ -> failwithf "Native.loadI32 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.loadU32", StringComparison.Ordinal) || name = "loadU32" ->
            match args with
            | [addr] -> { Expr = loadIntLane U32 addr; Shape = intLaneShape U32 }
            | _ -> failwithf "Native.loadU32 expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.load64", StringComparison.Ordinal) || name = "load64" ->
            failwith "Native.load64 is intentionally unsupported: DOM/layout data must live in the shared JS/F# heap representation"
        | name, _ when name.EndsWith("Native.store8", StringComparison.Ordinal) || name = "store8" ->
            match args with
            | [addr; value] -> { Expr = storeIntWidth W8 addr value; Shape = int32Shape }
            | _ -> failwithf "Native.store8 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.store16", StringComparison.Ordinal) || name = "store16" ->
            match args with
            | [addr; value] -> { Expr = storeIntWidth W16 addr value; Shape = int32Shape }
            | _ -> failwithf "Native.store16 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.store64", StringComparison.Ordinal) || name = "store64" ->
            match args with
            | [addr; value] -> { Expr = HL.Store(W64, addr, value); Shape = int32Shape }
            | _ -> failwithf "Native.store64 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.store32", StringComparison.Ordinal) || name = "store32" ->
            match args with
            | [addr; value] -> { Expr = storeIntWidth W32 addr value; Shape = int32Shape }
            | _ -> failwithf "Native.store32 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwIndexOf", StringComparison.Ordinal) || lastName = "dwIndexOf" ->
            match args with
            | [source; needle; fromIndex] ->
                {
                    Expr = dwUntagInt (call "method_str_indexOf" [source; needle; dwTaggedInt fromIndex])
                    Shape = int32Shape
                }
            | _ -> failwithf "Native.dwIndexOf expected three arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwSubstring", StringComparison.Ordinal) || lastName = "dwSubstring" ->
            match args with
            | [source; startIndex; endIndex] ->
                {
                    Expr = call "method_str_substring" [source; dwTaggedInt startIndex; dwTaggedInt endIndex]
                    Shape = StringValue
                }
            | _ -> failwithf "Native.dwSubstring expected three arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwStringEquals", StringComparison.Ordinal) || lastName = "dwStringEquals" ->
            match args with
            | [left; right] ->
                {
                    Expr = HL.Op(ICmp(W64, Eq), [call "str_eq" [left; right]; intLit 5L])
                    Shape = int32Shape
                }
            | _ -> failwithf "Native.dwStringEquals expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwObjectStringEquals", StringComparison.Ordinal) || lastName = "dwObjectStringEquals" ->
            match args with
            | [node; propertyName; expected] ->
                let propertyValue = freshIdent "dw_object_property"
                let value = HL.Var propertyValue
                {
                    Expr =
                        HL.Let(
                            [propertyValue],
                            call "obj_get_by_val" [node; propertyName],
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Eq), [value; intLit (int64 Js.Value.Tagged.jsUndefined)]),
                                intLit 0L,
                                HL.IfRawBool(
                                    HL.Op(ICmp(W64, Eq), [value; intLit (int64 Js.Value.Tagged.jsNull)]),
                                    intLit 0L,
                                    HL.Op(
                                        ICmp(W64, Eq),
                                        [
                                            call "str_eq" [value; expected]
                                            intLit 5L
                                        ]))))
                    Shape = int32Shape
                }
            | _ -> failwithf "Native.dwObjectStringEquals expected three arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwCreateElement", StringComparison.Ordinal) || lastName = "dwCreateElement" ->
            match args with
            | [tagName] ->
                {
                    Expr =
                        lowerDocumentWorldCreateNode
                            env.Types
                            DomSchema.Globals.elementPrototype
                            1L
                            "ElementNode"
                            tagName
                            (stringLit "")
                    Shape = RecordValue DomSchema.DomNode.typeName
                }
            | _ -> failwithf "Native.dwCreateElement expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwCreateTextNode", StringComparison.Ordinal) || lastName = "dwCreateTextNode" ->
            match args with
            | [text] ->
                {
                    Expr =
                        lowerDocumentWorldCreateNode
                            env.Types
                            DomSchema.Globals.textPrototype
                            3L
                            "TextNode"
                            (stringLit "#text")
                            text
                    Shape = RecordValue DomSchema.DomNode.typeName
                }
            | _ -> failwithf "Native.dwCreateTextNode expected one argument, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwAppendChild", StringComparison.Ordinal) || lastName = "dwAppendChild" ->
            match args with
            | [parent; child] ->
                {
                    Expr = lowerDocumentWorldAppendChild parent child
                    Shape = RecordValue DomSchema.DomNode.typeName
                }
            | _ -> failwithf "Native.dwAppendChild expected two arguments, got %d" args.Length
        | _, "op_Addition" when anyFloatShape loweredArgs -> numericBinary (IAdd W64) 0L loweredArgs
        | _, "op_Addition" -> addByShape ()
        | _, "op_Subtraction" -> numericBinary (ISub W64) 1L loweredArgs
        | _, "op_Multiply" when loweredArgs.Length = 1 -> partialNumericBinary (IMul W64) 2L
        | _, "op_Multiply" -> numericBinary (IMul W64) 2L loweredArgs
        | _, "op_Division" -> numericBinary (IDiv W64) 3L loweredArgs
        | _, "op_Modulus" -> numericBinary (IRem W64) 4L loweredArgs
        | _, "op_UnaryNegation" -> unaryNeg ()
        | _, "op_Equality" ->
            match loweredArgs with
            | [a; b] -> { Expr = eqExpr a b; Shape = int32Shape }
            | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length
        | _, "op_Inequality" ->
            match loweredArgs with
            | [a; b] -> { Expr = neqExpr a b; Shape = int32Shape }
            | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length
        | _, "op_LessThan" -> numericCompare (ICmp(W64, Lt)) 0L loweredArgs
        | _, "op_LessThanOrEqual" -> numericCompare (ICmp(W64, Le)) 1L loweredArgs
        | _, "op_GreaterThan" -> numericCompare (ICmp(W64, Gt)) 2L loweredArgs
        | _, "op_GreaterThanOrEqual" -> numericCompare (ICmp(W64, Ge)) 3L loweredArgs
        | _, "compare" -> numericCompare3Way loweredArgs
        | _, "op_BooleanAnd" -> { Expr = booleanAnd (); Shape = int32Shape }
        | _, "op_BooleanOr" -> { Expr = booleanOr (); Shape = int32Shape }
        | _, "op_BitwiseAnd" -> integerBinary (IAnd W64)
        | _, "op_BitwiseOr" -> integerBinary (IOr W64)
        | _, "op_ExclusiveOr" -> integerBinary (IXor W64)
        | _, "op_LeftShift" -> integerShift (IShl W64)
        | _, "op_RightShift" -> integerShift (IShr W64)
        | _ ->
            match tryLowerUnicodeUcdCall funcName canonicalFuncName funcIdentTexts lastName loweredArgs with
            | Some lowered -> lowered
            | None ->
                match tryLowerInstanceMethod env funcExpr lastName argExprs with
                | Some lowered -> lowered
                | None ->
                    let callShape = fallbackCallShape ()
                    {
                        Expr = HL.Call((lowerExprWithShape env funcExpr).Expr, adaptCallArgumentsForCallee env funcExpr loweredArgs)
                        Shape = callShape
                    }

    wrapLambdaBindings result

and private lowerStandaloneUnionConstruction env funcName caseName argExprs =
    let unionShape, caseShape, argExprs, _ =
        resolveUnionCaseForArgExprs env funcName caseName argExprs
        |> Option.defaultWith (fun () -> failwithf "Unknown union case '%s'" caseName)
    let unionName = unionShape.Name
    let objId = freshIdent "union"
    let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
    if argValues.Length <> caseShape.Fields.Length then
        failwithf "Union case '%s' expected %d fields, got %d" caseName caseShape.Fields.Length argValues.Length
    if unionName = fsharpOptionUnionName then
        match caseShape.Name, argValues with
        | "None", [] ->
            { Expr = lowerOptionNone (); Shape = OptionValue UnknownValue }
        | "Some", [value] ->
            { Expr = lowerOptionSomeValue value; Shape = OptionValue value.Shape }
        | _ ->
            failwithf "F# option case '%s' expected option arity, got %d" caseShape.Name argValues.Length
    elif isCompactPrivateUnion unionName then
        {
            Expr =
                if List.isEmpty caseShape.Fields && useFSharpImmediateNullaryUnions() then
                    intLit (smi caseShape.Tag)
                else
                    let storedArgs =
                        (caseShape.Fields, argValues)
                        ||> List.map2 (fun field value -> fieldSlotStoredValue field.TypeName value)
                    fsharpUnionNew env.Types unionName caseShape (intLit (smi caseShape.Tag) :: storedArgs)
            Shape = UnionValue unionName
        }
    else
        let sets =
            [ yield (call "hidden_slot_set" [HL.Var objId; intLit unionShape.TagSlot; intLit (smi caseShape.Tag)])
              for field, value in List.zip caseShape.Fields argValues do
                  yield (call "hidden_slot_set" [HL.Var objId; intLit field.Slot; fieldSlotStoredValue field.TypeName value]) ]
        let body =
            List.foldBack emitIgnored sets (HL.Var objId)
        {
            Expr = HL.Let([objId], call "obj_create_default" [intLit 0L], body)
            Shape = UnionValue unionName
        }

and private lowerUnionProjectionCopy target (record: RecordShape) (field: FieldShape) (unionShape: UnionShape) source result =
    let sourceId = freshIdent "union_projection_source"
    let sourceValue = HL.Var sourceId
    let sourceFieldValue (caseField: FieldShape) index =
        if isCompactPrivateUnion unionShape.Name then
            tagForHiddenSlot caseField.TypeName (compactUnionField sourceValue index)
        else
            hiddenSlotGet sourceValue caseField.Slot
    let stores =
        [ yield call "hidden_slot_set" [
                target
                intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                unionTagValue unionShape.Name unionShape sourceValue
            ]
          for caseShape in unionShape.Cases do
              for i, caseField in caseShape.Fields |> List.indexed do
                  yield call "hidden_slot_set" [
                      target
                      intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                      sourceFieldValue caseField i
                  ] ]
    HL.Let([sourceId], source, List.foldBack emitIgnored stores result)

and private tryLowerZeroFieldUnionCase env caseName =
    let caseName = caseSimpleName caseName
    let lowerCase (unionShape: UnionShape) (caseShape: UnionCaseShape) =
        let unionName = unionShape.Name
        let objId = freshIdent "union_zero"
        if isCompactPrivateUnion unionName then
            {
                Expr =
                    if useFSharpImmediateNullaryUnions() then
                        intLit (smi caseShape.Tag)
                    else
                        fsharpUnionNew env.Types unionName caseShape [intLit (smi caseShape.Tag)]
                Shape = UnionValue unionName
            }
        else
            {
                Expr =
                    HL.Let(
                        [objId],
                        call "obj_create_default" [intLit 0L],
                        emitIgnored
                            (call "hidden_slot_set" [HL.Var objId; intLit unionShape.TagSlot; intLit (smi caseShape.Tag)])
                            (HL.Var objId))
                Shape = UnionValue unionName
            }
    let fromUnionCaseMap =
        env.Types.UnionCases
        |> Map.tryFind caseName
        |> Option.bind (fun unionName ->
            env.Types.Unions
            |> Map.tryFind unionName
            |> Option.bind (fun unionShape ->
                unionShape.Cases
                |> List.tryFind (fun caseShape -> caseShape.Name = caseName && List.isEmpty caseShape.Fields)
                |> Option.map (fun caseShape -> lowerCase unionShape caseShape)))
    fromUnionCaseMap
    |> Option.orElseWith (fun () ->
        knownUnionCaseCandidates env caseName
        |> List.filter (fun (_, caseShape) -> List.isEmpty caseShape.Fields)
        |> function
           | [unionShape, caseShape] -> Some(lowerCase unionShape caseShape)
           | _ -> None)

and private lowerAnonRecordConstruction env expr =
    let _, fields = unionCaseAndFields expr
    let recordFields =
        tryField "recordFields" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwith "Anonymous record expression had no recordFields")
        |> List.map parseAnonRecordExprField
    let lowered =
        recordFields
        |> List.map (fun (fieldName, fieldExpr) -> fieldName, lowerExprWithShape env fieldExpr)
    {
        Expr =
            fsharpTupleNewWithMask
                (lowered |> List.map (fun (_, value) -> aggregateSlotExpr value))
                (lowered |> List.map (fun (_, value) -> aggregateSlotIsGcRoot value.Shape))
        Shape = AnonRecordValue (lowered |> List.map (fun (fieldName, value) -> fieldName, value.Shape))
    }

and private lowerRecordConstructionWithExpected env expectedRecordName expr =
    let _, fields = unionCaseAndFields expr
    let copyExpr =
        tryRecordCopyExpr fields
    let copyValue =
        copyExpr
        |> Option.map (lowerExprWithShape env)
    let copyRecord =
        copyValue
        |> Option.bind (fun value ->
            recordShapeNameAndArgs value.Shape
            |> Option.bind (fun (recordName, _) -> tryFindRecordShapeByName env.Types recordName))
    let recordFields =
        tryField "recordFields" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwith "Record expression had no recordFields")
        |> List.map parseRecordExprField
    let fieldNames =
        recordFields |> List.map (fun (_, fieldName, _) -> fieldName)
    let acceptsFields record =
        match copyValue with
        | Some _ -> recordFieldSetContains fieldNames record
        | None -> recordFieldSetMatchesExactly fieldNames record
    let expectedRecord =
        expectedRecordName
        |> Option.bind (tryFindRecordShapeByName env.Types)
        |> Option.filter acceptsFields
    let record =
        let hints = recordFields |> List.choose (fun (recordHint, _, _) -> recordHint) |> List.distinct
        expectedRecord
        |> Option.orElseWith (fun () ->
            match copyRecord, hints with
            | Some baseRecord, [] ->
                Some baseRecord
                |> Option.filter acceptsFields
            | Some baseRecord, [recordHint] ->
                if recordHint <> baseRecord.Name then
                    failwithf "Record update copied '%s' but used field qualifier '%s'" baseRecord.Name recordHint
                Some baseRecord
                |> Option.filter acceptsFields
            | Some _baseRecord, hints ->
                failwithf "Record expression mixed field qualifiers: %s" (String.concat ", " hints)
            | None, [recordHint] ->
                env.Types.Records
                |> Map.tryFind recordHint
                |> Option.filter acceptsFields
                |> Option.orElseWith (fun () ->
                    match copyValue with
                    | Some _ -> findRecordContainingFields env.Types fieldNames
                    | None -> findRecordForFields env.Types fieldNames)
            | None, [] ->
                match copyValue with
                | Some _ -> findRecordContainingFields env.Types fieldNames
                | None -> findRecordForFields env.Types fieldNames
            | _, hints ->
                failwithf "Record expression mixed field qualifiers: %s" (String.concat ", " hints))
        |> Option.defaultWith (fun () ->
            let copyShape =
                copyValue
                |> Option.map (fun value -> sprintf "%A" value.Shape)
                |> Option.defaultValue "<none>"
            failwithf
                "No record type matches fields {%s}; copyShape=%s; range=%s; exprFields=%s"
                (String.concat ", " fieldNames)
                copyShape
                (rangeSummary fields)
                (describeFields fields))
    let fieldEnv =
        match copyExpr |> Option.bind trySingleLocalIdent with
        | Some copyName ->
            {
                env with
                    Locals = Set.add copyName env.Locals
                    Values = Map.add copyName (RecordValue record.Name) env.Values
            }
        | None ->
            env
    let objId = freshIdent "record"
    let byName =
        recordFields
        |> List.map (fun (_, fieldName, fieldExpr) -> fieldName, fieldExpr)
        |> Map.ofList
    let requireFreshField (field: FieldShape) =
        byName
        |> Map.tryFind field.Name
        |> Option.defaultWith (fun () -> failwithf "Record '%s' construction missing field '%s'" record.Name field.Name)
    if isCompactPrivateRecord record.Name then
        let lowerUpdatedField (field: FieldShape) fieldExpr =
            let value = lowerExprWithShape fieldEnv fieldExpr
            if isGenericTypeParameterName field.TypeName then
                aggregateSlotExpr value, aggregateSlotIsGcRoot value.Shape
            else
                recordFieldStoredValue record field value, typeNameIsGcRoot env.Types field.TypeName
        let copyField baseExpr field =
            recordFieldRawGet record field baseExpr, typeNameIsGcRoot env.Types field.TypeName
        let compactNew (baseValue: HL.Expr option) =
            let storedFields =
                record.Fields
                |> List.map (fun field ->
                    match Map.tryFind field.Name byName, baseValue with
                    | Some fieldExpr, _ -> lowerUpdatedField field fieldExpr
                    | None, Some baseExpr -> copyField baseExpr field
                    | None, None -> lowerUpdatedField field (requireFreshField field))
            let elems = storedFields |> List.map fst
            let fieldIsRoot = storedFields |> List.map snd
            fsharpRecordNewWithMask record elems fieldIsRoot
        let expr =
            match copyValue with
            | Some copy ->
                let baseId = freshIdent "record_copy"
                HL.Let([baseId], copy.Expr, compactNew (Some(HL.Var baseId)))
            | None ->
                compactNew None
        {
            Expr = expr
            Shape = RecordValue record.Name
        }
    else
        let lowerFieldSet (_, fieldName, fieldExpr) =
            let field = fieldByName fieldName record
            match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env fieldExpr with
            | Some unionShape, Some(_, caseShape, argExprs) ->
                let argExprs = expandTupledArgs caseShape.Fields.Length argExprs
                let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape fieldEnv)
                if argValues.Length <> caseShape.Fields.Length then
                    failwithf "Union case '%s' expected %d fields, got %d" caseShape.Name caseShape.Fields.Length argValues.Length
                [ yield (call "hidden_slot_set" [
                        HL.Var objId
                        intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                        intLit (smi caseShape.Tag)
                    ])
                  for i, (caseField, value) in List.zip caseShape.Fields argValues |> List.indexed do
                      yield (call "hidden_slot_set" [
                          HL.Var objId
                          intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                          fieldSlotStoredValue caseField.TypeName value
                      ]) ]
            | Some unionShape, _ ->
                let value = lowerExprWithShape fieldEnv fieldExpr
                [ yield lowerUnionProjectionCopy (HL.Var objId) record field unionShape value.Expr (intLit 0L) ]
            | None, _ ->
                let value = lowerExprWithShape fieldEnv fieldExpr
                let tagged = fieldSlotStoredValue field.TypeName value
                [ yield call "hidden_slot_set" [HL.Var objId; intLit field.Slot; tagged] ]
        let lowerFieldCopy baseExpr (field: FieldShape) =
            match Map.tryFind field.TypeName env.Types.Unions with
            | Some unionShape ->
                [ yield call "hidden_slot_set" [
                        HL.Var objId
                        intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                        hiddenSlotGet baseExpr (DomSchema.unionProjectionTagSlot record.Name field.Name)
                    ]
                  for caseShape in unionShape.Cases do
                      for i, caseField in caseShape.Fields |> List.indexed do
                          yield call "hidden_slot_set" [
                              HL.Var objId
                              intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                              hiddenSlotGet baseExpr (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                          ] ]
            | None ->
                [ yield recordFieldSet record field (HL.Var objId) (recordFieldRawGet record field baseExpr) ]
        let copySets baseExpr =
            record.Fields
            |> List.collect (lowerFieldCopy baseExpr)
        if Option.isNone copyValue then
            record.Fields
            |> List.iter (fun field -> requireFreshField field |> ignore)
        let sets =
            recordFields |> List.collect lowerFieldSet
        let body = List.foldBack emitIgnored sets (HL.Var objId)
        let bodyWithCreate =
            HL.Let([objId], call "obj_create_default" [intLit 0L], body)
        let expr =
            match copyValue with
            | Some copy ->
                let baseId = freshIdent "record_copy"
                let copiedBody =
                    let copyBody = List.foldBack emitIgnored (copySets (HL.Var baseId)) body
                    HL.Let([objId], call "obj_create_default" [intLit 0L], copyBody)
                HL.Let([baseId], copy.Expr, copiedBody)
            | None ->
                bodyWithCreate
        {
            Expr = expr
            Shape = RecordValue record.Name
        }

and private lowerRecordConstruction env expr =
    lowerRecordConstructionWithExpected env None expr

and private lowerLongIdentSet env expr =
    let _, fields = unionCaseAndFields expr
    let resolveSetTargetName name =
        if Set.contains name env.Locals then name else resolveAlias env name
    let names =
        tryField "longDotId" fields
        |> Option.map collectIdentTexts
        |> Option.defaultWith (fun () -> failwith "LongIdentSet had no longDotId")
    let rhs =
        tryField "expr" fields
        |> Option.defaultWith (fun () -> failwith "LongIdentSet had no rhs expression")
    match names with
    | [localName] ->
        let value = lowerExprWithShape env rhs
        HL.Set(sourceIdent (resolveSetTargetName localName), value.Expr)
    | [baseName; fieldName] ->
        let targetName = resolveSetTargetName baseName
        let recordAndField =
            match Map.tryFind targetName env.Values |> Option.orElseWith (fun () -> Map.tryFind baseName env.Values) |> Option.bind recordShapeNameAndArgs with
            | Some(recordName, _) ->
                let record = env.Types.Records |> Map.find recordName
                Some(record, fieldByName fieldName record)
            | None ->
                tryUniqueRecordField env.Types fieldName
                |> Option.orElseWith (fun () -> tryRecordMatchingLocalName env.Types baseName fieldName)
                |> Option.orElseWith (fun () ->
                    if baseName = "state" && fieldName = "Pos" then
                        tryRecordWithFields env.Types ["Tokens"; "Pos"]
                        |> Option.map (fun record -> record, fieldByName fieldName record)
                    else
                        None)
        match recordAndField with
        | Some(record, field) when isCompactPrivateRecord record.Name ->
            let value = lowerExprWithShape env rhs
            let taggedId = freshIdent "field_value"
            HL.Let(
                [taggedId],
                recordFieldStoredValue record field value,
                emitIgnored
                    (recordFieldSet record field (HL.Var(sourceIdent targetName)) (HL.Var taggedId))
                    (intLit 0L))
        | Some(record, field) ->
            match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env rhs with
            | Some _unionShape, Some(_, caseShape, argExprs) ->
                let argExprs = expandTupledArgs caseShape.Fields.Length argExprs
                let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
                let sets =
                    [ yield (call "hidden_slot_set" [
                            HL.Var(sourceIdent targetName)
                            intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                            intLit (smi caseShape.Tag)
                        ])
                      for i, (caseField, value) in List.zip caseShape.Fields argValues |> List.indexed do
                          yield (call "hidden_slot_set" [
                              HL.Var(sourceIdent targetName)
                              intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                              fieldSlotStoredValue caseField.TypeName value
                          ]) ]
                List.foldBack emitIgnored sets (intLit 0L)
            | Some unionShape, _ ->
                let value = lowerExprWithShape env rhs
                lowerUnionProjectionCopy (HL.Var(sourceIdent targetName)) record field unionShape value.Expr (intLit 0L)
            | None, _ ->
                let value = lowerExprWithShape env rhs
                let taggedId = freshIdent "field_value"
                let stores =
                    [ yield recordFieldSet record field (HL.Var(sourceIdent targetName)) (HL.Var taggedId) ]
                HL.Let(
                    [taggedId],
                    recordFieldStoredValue record field value,
                    List.foldBack emitIgnored stores (intLit 0L))
        | None ->
            if Set.contains baseName env.Locals || Map.containsKey targetName env.Values || Map.containsKey baseName env.Values then
                let value = lowerExprWithShape env rhs
                HL.JsPropSet(HL.Var(sourceIdent targetName), fieldName, value.Expr)
            else
                let availableFields =
                    env.Types.Records
                    |> Map.toList
                    |> List.collect (fun (_, record) -> record.Fields |> List.map (fun field -> sprintf "%s.%s" record.Name field.Name))
                    |> String.concat ", "
                failwithf "LongIdentSet target '%s' field '%s' is not a known record local; target=%s availableFields=[%s]" baseName fieldName (String.concat "." names) availableFields
    | _ ->
        failwithf "Unsupported LongIdentSet target '%s'" (String.concat "." names)

and private lowerIdentSet env expr =
    let _, fields = unionCaseAndFields expr
    let name =
        collectIdentTexts expr
        |> List.tryHead
        |> Option.orElseWith (fun () -> tryField "ident" fields |> Option.map collectIdentTexts |> Option.bind List.tryHead)
        |> Option.defaultWith (fun () -> failwith "IdentSet had no identifier")
    let rhs =
        tryField "expr" fields
        |> Option.orElseWith (fun () -> tryField "rhsExpr" fields)
        |> Option.defaultWith (fun () -> lastExprField expr)
    let value = lowerExprWithShape env rhs
    let targetName =
        if Set.contains name env.Locals then name else resolveAlias env name
    HL.Set(sourceIdent targetName, value.Expr)

and private tryKnownUnionCase env caseText : (UnionShape * UnionCaseShape) option =
    let caseText = caseSimpleName caseText
    env.Types.UnionCases
    |> Map.tryFind caseText
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun (caseShape: UnionCaseShape) -> caseShape.Name = caseText)
            |> Option.map (fun caseShape -> unionShape, caseShape)))

and private knownUnionCaseCandidates env caseText : (UnionShape * UnionCaseShape) list =
    let caseText = caseSimpleName caseText
    env.Types.Unions
    |> Map.toList
    |> List.choose (fun (_, unionShape) ->
        unionShape.Cases
        |> List.tryFind (fun (caseShape: UnionCaseShape) -> caseShape.Name = caseText)
        |> Option.map (fun caseShape -> unionShape, caseShape))

and private tryKnownUnionCaseForPattern env shape caseText (args: ParsedPattern list) : (UnionShape * UnionCaseShape) option =
    let caseText = caseSimpleName caseText
    let fromShape =
        match shape with
        | UnionValue unionName ->
            env.Types.Unions
            |> Map.tryFind unionName
            |> Option.bind (fun unionShape ->
                unionShape.Cases
                |> List.tryFind (fun (caseShape: UnionCaseShape) -> caseShape.Name = caseText)
                |> Option.map (fun caseShape -> unionShape, caseShape))
        | _ ->
            None
    fromShape
    |> Option.orElseWith (fun () ->
        knownUnionCaseCandidates env caseText
        |> List.tryFind (fun (_, (caseShape: UnionCaseShape)) ->
            (expandPatternTupleArgs caseShape.Fields.Length args).Length = caseShape.Fields.Length))
    |> Option.orElseWith (fun () -> tryKnownUnionCase env caseText)

and private tryKnownEnumCaseForShape (types: TypeShapes) shape caseName =
    match shape with
    | EnumValue enumName ->
        tryEnumType types enumName
        |> Option.bind (fun (_, enumCases) ->
            enumCases
            |> Map.tryFind caseName
            |> Option.map (fun value -> enumName, value))
    | _ -> None

and private tryKnownEnumCaseForPath (types: TypeShapes) (caseText: string) =
    let parts =
        caseText.Split('.', StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
    match parts |> List.rev with
    | caseName :: revTypeParts when not (List.isEmpty revTypeParts) ->
        let enumTypeText = revTypeParts |> List.rev |> qualifiedName
        let hasEnumQualifier =
            enumTypeText.StartsWith("Unicode.", StringComparison.Ordinal)
        let hasExactEnumType =
            tryEnumType types enumTypeText |> Option.isSome
        let hasUnionCase =
            knownUnionCaseCandidates
                {
                    Constants = Map.empty
                    TopValues = Map.empty
                    Locals = Set.empty
                    Values = Map.empty
                    FunctionParamShapes = Map.empty
                    NameAliases = Map.empty
                    Types = types
                    ModulePath = []
                    OpenedModules = []
                }
                caseName
            |> List.isEmpty
            |> not
        if hasEnumQualifier || hasExactEnumType || not hasUnionCase then
            tryEnumType types enumTypeText
            |> Option.bind (fun (enumName, enumCases) ->
                enumCases
                |> Map.tryFind caseName
                |> Option.map (fun value -> enumName, value))
        else
            None
    | _ ->
        None

and private tryKnownEnumCaseForPattern env shape caseText =
    let caseName = caseSimpleName caseText
    tryKnownEnumCaseForPath env.Types caseText
    |> Option.orElseWith (fun () -> tryKnownEnumCaseForShape env.Types shape caseName)
    |> Option.orElseWith (fun () ->
        if knownUnionCaseCandidates env caseName |> List.isEmpty then
            env.Types.EnumCases
            |> Map.tryFind caseName
            |> Option.map (fun value -> caseName, value)
        else
            None)

and private lowerPatternTagEquals value slot tag =
    HL.Op(
        ICmp(W64, Eq),
        [
            hiddenSlotGet value slot
            intLit (smi tag)
        ])

and private lowerPatternAnd left right =
    HL.IfRawBool(left, right, intLit 0L)

and private lowerPatternOr left right =
    HL.IfRawBool(left, intLit 1L, right)

and private lowerPatternTest tests =
    match tests with
    | [] -> intLit 1L
    | first :: rest -> rest |> List.fold lowerPatternAnd first

and private lowerPatternOrTest tests =
    match tests with
    | [] -> intLit 0L
    | first :: rest -> rest |> List.fold lowerPatternOr first

and private lowerListSliceValue source startIndex =
    let sourceId = freshIdent "list_slice_source"
    let resultId = freshIdent "list_slice_result"
    let lenId = freshIdent "list_slice_len"
    let iId = freshIdent "list_slice_i"
    let i = HL.Var iId
    HL.Let(
        [sourceId],
        source,
        HL.Let(
            [resultId],
            fsharpResizeArrayNew (),
            HL.Let(
                [lenId],
                arrayLengthRaw (HL.Var sourceId),
                HL.Let(
                    [iId],
                    intLit startIndex,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                arrayPush (HL.Var resultId) (arrayGetRaw (HL.Var sourceId) i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and private tryPatternTupleElements (pat: ParsedPattern) =
    match pat with
    | PatTuple elems -> Some elems
    | PatAnd [inner] -> tryPatternTupleElements inner
    | _ -> None

and private expandPatternTupleArgs (expectedCount: int) (args: ParsedPattern list) : ParsedPattern list =
    match args with
    | [ParsedPattern.PatWild] when expectedCount > 1 ->
        List.replicate expectedCount ParsedPattern.PatWild
    | [PatNamed "_"] when expectedCount > 1 ->
        List.replicate expectedCount ParsedPattern.PatWild
    | [single] when expectedCount <> 1 ->
        match tryPatternTupleElements single with
        | Some elems when elems.Length = expectedCount -> elems
        | _ -> args
    | _ -> args

and private combineLoweredPatterns patterns =
    {
        Tests = patterns |> List.collect _.Tests
        Bindings = patterns |> List.collect _.Bindings
    }

and private lowerPatternAgainst env value shape pat =
    match pat with
    | PatWild ->
        { Tests = []; Bindings = [] }
    | PatNamed name when name = "_" ->
        { Tests = []; Bindings = [] }
    | PatNamed name ->
        { Tests = []; Bindings = [{ Name = name; Value = value; Shape = shape }] }
    | PatConst(lit, litShape) ->
        {
            Tests = [eqExpr { Expr = value; Shape = shape } { Expr = lit; Shape = litShape }]
            Bindings = []
        }
    | PatTuple elems ->
        let elemShapes =
            match shape with
            | TupleValue shapes when shapes.Length = elems.Length -> shapes
            | _ -> List.replicate elems.Length UnknownValue
        elems
        |> List.mapi (fun i elem ->
            let elemValue = aggregateSlotLoadExprForShape elemShapes.[i] (fsharpPackedFieldGet value (int64 i))
            lowerPatternAgainst env elemValue elemShapes.[i] elem)
        |> combineLoweredPatterns
    | PatArray elems ->
        let lowered =
            elems
            |> List.mapi (fun i elem -> lowerPatternAgainst env (arrayGetRaw value (intLit (int64 i))) UnknownValue elem)
            |> combineLoweredPatterns
        {
            Tests = HL.Op(ICmp(W64, Eq), [arrayLengthRaw value; intLit (int64 elems.Length)]) :: lowered.Tests
            Bindings = lowered.Bindings
        }
    | PatListEmpty ->
        {
            Tests = [listIsEmptyRaw value]
            Bindings = []
        }
    | PatListCons _ ->
        lowerListPatternAgainst env value (arrayElementShape shape) pat
    | PatUnion(caseText, args) when simpleName (caseSimpleName caseText) = "KeyValue" ->
        let args = expandPatternTupleArgs 2 args
        if args.Length <> 2 then
            failwithf "KeyValue pattern expected two arguments, got %d" args.Length
        lowerPatternAgainst env value shape (PatTuple args)
    | PatUnion(caseText, args) when Option.isSome (tryChoiceCaseInfo caseText) ->
        let caseName, caseIndex, arity = tryChoiceCaseInfo caseText |> Option.get
        let valueShape = choiceCasePayloadShape shape caseIndex arity
        let valueArg = aggregateSlotLoadExprForShape valueShape (compactUnionField value 0)
        let loweredArgs =
            match args with
            | [] -> []
            | [arg] -> [lowerPatternAgainst env valueArg valueShape arg]
            | _ -> failwithf "Choice case '%s' expected one argument, got %d" caseName args.Length
        let lowered = combineLoweredPatterns loweredArgs
        {
            Tests =
                HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi (int64 (caseIndex - 1)))])
                :: lowered.Tests
            Bindings = lowered.Bindings
        }
    | PatUnion(caseText, args) when caseText = "ValueSome" ->
        let valueShape = valueOptionElementShape shape
        let valueArg = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue value)
        let loweredArgs =
            match args with
            | [] -> []
            | [arg] -> [lowerPatternAgainst env valueArg valueShape arg]
            | _ -> failwithf "ValueOption.ValueSome pattern expected one argument, got %d" args.Length
        let lowered = combineLoweredPatterns loweredArgs
        {
            Tests = privateOptionSomeTest value :: lowered.Tests
            Bindings = lowered.Bindings
        }
    | PatUnion(caseText, args) when caseText = "ValueNone" ->
        if not (List.isEmpty args) then
            failwith "ValueOption.ValueNone pattern expected no arguments"
        {
            Tests = [privateOptionNoneTest value]
            Bindings = []
        }
    | PatUnion(caseText, args) when caseText = "Some" ->
        let valueShape =
            match shape with
            | OptionValue inner -> inner
            | _ -> UnknownValue
        let valueArg = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue value)
        let loweredArgs =
            match args with
            | [] -> []
            | [arg] -> [lowerPatternAgainst env valueArg valueShape arg]
            | _ -> failwithf "Option.Some pattern expected one argument, got %d" args.Length
        let lowered = combineLoweredPatterns loweredArgs
        {
            Tests = privateOptionSomeTest value :: lowered.Tests
            Bindings = lowered.Bindings
        }
    | PatUnion(caseText, args) when caseText = "None" ->
        if not (List.isEmpty args) then
            failwith "Option.None pattern expected no arguments"
        {
            Tests = [privateOptionNoneTest value]
            Bindings = []
        }
    | PatUnion(caseText, args) when List.isEmpty args && Option.isSome (tryKnownEnumCaseForPattern env shape caseText) ->
        let _, enumValue = tryKnownEnumCaseForPattern env shape caseText |> Option.get
        {
            Tests = [HL.Op(ICmp(W64, Eq), [value; intLit enumValue])]
            Bindings = []
        }
    | PatUnion(caseText, args) ->
        let caseText = caseSimpleName caseText
        match tryKnownUnionCaseForPattern env shape caseText args with
        | Some(unionShape, caseShape) ->
            let args = expandPatternTupleArgs caseShape.Fields.Length args
            if args.Length <> caseShape.Fields.Length then
                failwithf
                    "Pattern for case '%s' expected %d fields, got %d: %s"
                    caseShape.Name
                    caseShape.Fields.Length
                    args.Length
                    (args |> List.map parsedPatternSummary |> String.concat "; ")
            let loweredFields =
                (args, caseShape.Fields)
                ||> List.mapi2 (fun i arg field ->
                    let fieldShape = shapeOfDeclaredFieldType env.Types field
                    let fieldSlotValue =
                        if isCompactPrivateUnion unionShape.Name then
                            compactUnionField value i
                        else
                            hiddenSlotGet value field.Slot
                    let fieldValue = fieldSlotLoadedValue field.TypeName fieldShape fieldSlotValue
                    lowerPatternAgainst env fieldValue fieldShape arg)
            let lowered = combineLoweredPatterns loweredFields
            {
                Tests = privateUnionCaseTest unionShape caseShape value :: lowered.Tests
                Bindings = lowered.Bindings
            }
        | None ->
            failwithf "Unknown union case pattern '%s'" caseText
    | PatOr alternatives ->
        let loweredAlternatives = alternatives |> List.map (lowerPatternAgainst env value shape)
        let bindingNames =
            loweredAlternatives
            |> List.map (fun lowered -> lowered.Bindings |> List.map _.Name)
        let compatibleBindings =
            match bindingNames with
            | [] -> true
            | first :: rest -> rest |> List.forall ((=) first)
        if not compatibleBindings then
            failwithf
                "Or-pattern alternatives bind different names: %s"
                (alternatives |> List.map parsedPatternSummary |> String.concat " | ")
        let bindings =
            match loweredAlternatives with
            | [] -> []
            | first :: rest ->
                first.Bindings
                |> List.mapi (fun i binding ->
                    let mergedShape =
                        rest
                        |> List.choose (fun lowered -> lowered.Bindings |> List.tryItem i)
                        |> List.map _.Shape
                        |> List.fold mergeValueShape binding.Shape
                    { binding with Shape = mergedShape })
        {
            Tests = [loweredAlternatives |> List.map (fun lowered -> lowerPatternTest lowered.Tests) |> lowerPatternOrTest]
            Bindings = bindings
        }
    | PatAnd parts ->
        parts
        |> List.map (lowerPatternAgainst env value shape)
        |> combineLoweredPatterns

and private lowerListPatternAgainst env source elemShape pat =
    match pat with
    | PatWild ->
        { Tests = []; Bindings = [] }
    | PatNamed name when name = "_" ->
        { Tests = []; Bindings = [] }
    | PatNamed name ->
        {
            Tests = []
            Bindings = [{ Name = name; Value = source; Shape = ListValue elemShape }]
        }
    | PatListEmpty ->
        {
            Tests = [listIsEmptyRaw source]
            Bindings = []
        }
    | PatListCons(headPat, tailPat) ->
        let head =
            lowerPatternAgainst env (listHeadUnchecked source) elemShape headPat
        let tail =
            lowerListPatternAgainst env (listTailUnchecked source) elemShape tailPat
        {
            Tests = listIsConsRaw source :: head.Tests @ tail.Tests
            Bindings = head.Bindings @ tail.Bindings
        }
    | _ ->
        lowerPatternAgainst env source (ListValue elemShape) pat

and private tryLowerTryParseMatchValue env matchExpr clauses =
    if not (useFcsTryParseMatchFastPath()) then
        None
    else
        let funcExpr, argExprs = flattenApplication matchExpr
        let funcName = expressionName funcExpr |> Option.defaultValue ""
        match tryLowerTryParseParts env funcName argExprs with
        | None ->
            None
        | Some(parsedTagged, isFloatTryParse, valueShape) ->
            let parsedId = freshIdent "try_parse_value"
            let okId = freshIdent "try_parse_ok"
            let valueId = freshIdent "try_parse_result"
            let parsed = HL.Var parsedId
            let ok = HL.Var okId
            let value = HL.Var valueId
            let isNanRaw = jsBoolToRaw (call "number_isNaN" [parsed])
            let okExpr = HL.Op(ICmp(W64, Eq), [isNanRaw; intLit 0L])
            let valueOnSuccess, valueOnFailure = tryParsePayloadExprs isFloatTryParse valueShape parsed

            let rec lowerTryParsePattern pat =
                match pat with
                | PatWild ->
                    Some { Tests = []; Bindings = [] }
                | PatNamed name when name = "_" ->
                    Some { Tests = []; Bindings = [] }
                | PatTuple [okPat; valuePat] ->
                    [
                        lowerPatternAgainst env ok int32Shape okPat
                        lowerPatternAgainst env value valueShape valuePat
                    ]
                    |> combineLoweredPatterns
                    |> Some
                | PatOr alternatives ->
                    let loweredAlternatives = alternatives |> List.map lowerTryParsePattern
                    if loweredAlternatives |> List.exists Option.isNone then
                        None
                    else
                        let loweredAlternatives = loweredAlternatives |> List.choose id
                        if loweredAlternatives |> List.exists (fun lowered -> not (List.isEmpty lowered.Bindings)) then
                            failwithf
                                "Or-pattern binders are not supported by the FCS lowering spike: %s"
                                (alternatives |> List.map parsedPatternSummary |> String.concat " | ")
                        {
                            Tests = [loweredAlternatives |> List.map (fun lowered -> lowerPatternTest lowered.Tests) |> lowerPatternOrTest]
                            Bindings = []
                        }
                        |> Some
                | PatAnd parts ->
                    let loweredParts = parts |> List.map lowerTryParsePattern
                    if loweredParts |> List.exists Option.isNone then
                        None
                    else
                        loweredParts
                        |> List.choose id
                        |> combineLoweredPatterns
                        |> Some
                | _ ->
                    None

            let bindPatternValues bindings body =
                List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body

            let envWithPatternBindings bindings =
                (env, bindings)
                ||> List.fold (fun acc binding ->
                    {
                        acc with
                            Locals = Set.add binding.Name acc.Locals
                            Values = Map.add binding.Name binding.Shape acc.Values
                    })

            let lowerResult clauseFields envForResult rest =
                let resultExpr =
                    tryField "resultExpr" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
                let result = lowerExpr envForResult resultExpr
                match tryField "whenExpr" clauseFields |> Option.bind optionValue with
                | Some guardExpr -> HL.IfRawBool(lowerExpr envForResult guardExpr, result, rest)
                | None -> result

            let rec build clauses =
                match clauses with
                | [] -> Some(intLit 0L)
                | clause :: restClauses ->
                    match build restClauses with
                    | None -> None
                    | Some rest ->
                        let _, clauseFields = unionCaseAndFields clause
                        let pat =
                            tryField "pat" clauseFields
                            |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                        match lowerTryParsePattern (parsePattern pat) with
                        | None ->
                            None
                        | Some loweredPattern ->
                            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
                            let envForResult = envWithPatternBindings bindings
                            let branch =
                                lowerResult clauseFields envForResult rest
                                |> bindPatternValues bindings
                            match loweredPattern.Tests with
                            | [] -> Some branch
                            | tests -> Some(HL.IfRawBool(lowerPatternTest tests, branch, rest))

            build clauses
            |> Option.map (fun body ->
                HL.Let(
                    [parsedId],
                    parsedTagged,
                    HL.Let(
                        [okId],
                        okExpr,
                        HL.Let(
                            [valueId],
                            HL.IfRawBool(ok, valueOnSuccess, valueOnFailure),
                            body))))

and private lowerUnionMatchValue env matchValue shape clauses =
    let bindPatternValues bindings body =
        List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body
    let envWithPatternBindings bindings =
        (env, bindings)
        ||> List.fold (fun acc binding ->
            {
                acc with
                    Locals = Set.add binding.Name acc.Locals
                    Values = Map.add binding.Name binding.Shape acc.Values
            })
    let lowerResult clauseFields envForResult rest =
        let resultExpr =
            tryField "resultExpr" clauseFields
            |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
        let result = lowerExpr envForResult resultExpr
        match tryField "whenExpr" clauseFields |> Option.bind optionValue with
        | Some guardExpr -> HL.IfRawBool(lowerExpr envForResult guardExpr, result, rest)
        | None -> result
    let rec build matchValue clauses =
        match clauses with
        | [] -> intLit 0L
        | clause :: restClauses ->
            let rest = build matchValue restClauses
            let _, clauseFields = unionCaseAndFields clause
            let pat =
                tryField "pat" clauseFields
                |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
            let loweredPattern = lowerPatternAgainst env matchValue shape (parsePattern pat)
            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
            let envForResult = envWithPatternBindings bindings
            let branch =
                lowerResult clauseFields envForResult rest
                |> bindPatternValues bindings
            match loweredPattern.Tests with
            | [] -> branch
            | tests -> HL.IfRawBool(lowerPatternTest tests, branch, rest)
    let matchId = freshIdent "match_value"
    HL.Let([matchId], matchValue, build (HL.Var matchId) clauses)

and private tryLowerStaticStringPairSetTupleMatch env elemIds (loweredElems: LoweredExpr list) clauses =
    let tryBoolResult clauseFields =
        let resultExpr =
            tryField "resultExpr" clauseFields
            |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
        match lowerExpr env resultExpr with
        | HL.Lit(HL.LInt 0L) -> Some false
        | HL.Lit(HL.LInt 1L) -> Some true
        | _ -> None

    let rec stringLiteralsFromPattern pat =
        match pat with
        | PatConst(HL.Lit(HL.LString text), _) -> Some [text]
        | PatOr alternatives ->
            alternatives
            |> List.map stringLiteralsFromPattern
            |> List.fold
                (fun acc item ->
                    match acc, item with
                    | Some xs, Some ys -> Some(xs @ ys)
                    | _ -> None)
                (Some [])
        | PatAnd [inner] -> stringLiteralsFromPattern inner
        | _ -> None

    let rec stringPairsFromPattern pat =
        match pat with
        | PatTuple [left; right] ->
            match stringLiteralsFromPattern left, stringLiteralsFromPattern right with
            | Some lefts, Some rights ->
                Some [ for left in lefts do for right in rights do left, right ]
            | _ -> None
        | PatOr alternatives ->
            alternatives
            |> List.map stringPairsFromPattern
            |> List.fold
                (fun acc item ->
                    match acc, item with
                    | Some xs, Some ys -> Some(xs @ ys)
                    | _ -> None)
                (Some [])
        | PatAnd [inner] -> stringPairsFromPattern inner
        | _ -> None

    let rec isWildcardFalsePattern pat =
        match pat with
        | PatWild
        | PatNamed "_" -> true
        | PatAnd [inner] -> isWildcardFalsePattern inner
        | _ -> false

    let rec collect acc clauses =
        match clauses with
        | [] -> None
        | [clause] ->
            let _, clauseFields = unionCaseAndFields clause
            match tryField "whenExpr" clauseFields |> Option.bind optionValue with
            | Some _ -> None
            | None ->
                let pat =
                    tryField "pat" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                    |> parsePattern
                match tryBoolResult clauseFields with
                | Some false when isWildcardFalsePattern pat -> Some(List.rev acc)
                | _ -> None
        | clause :: restClauses ->
            let _, clauseFields = unionCaseAndFields clause
            match tryField "whenExpr" clauseFields |> Option.bind optionValue with
            | Some _ -> None
            | None ->
                let pat =
                    tryField "pat" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                    |> parsePattern
                match tryBoolResult clauseFields, stringPairsFromPattern pat with
                | Some true, Some pairs when not (List.isEmpty pairs) ->
                    collect (pairs @ acc) restClauses
                | _ -> None

    if not (useFcsStaticStringPairSetMatch()) then
        None
    else
        match loweredElems |> List.map _.Shape with
        | [StringValue; StringValue] ->
            collect [] clauses
            |> Option.bind (fun entries ->
                if List.isEmpty entries then
                    None
                else
                    let seen = System.Collections.Generic.HashSet<string * string>()
                    let entries =
                        entries
                        |> List.choose (fun pair ->
                            if seen.Add pair then Some pair else None)
                    let tableName = Js.IR.Ident.name (freshIdent "fcs_string_pair_set")
                    LowCodeGen.registerFSharpStaticStringPairSetTable tableName entries
                    let body =
                        call
                            (LowCodeGen.fsharpStaticStringPairSetContainsPrefix + tableName)
                            (elemIds |> List.map HL.Var)
                    (elemIds, loweredElems)
                    ||> List.foldBack2 (fun id lowered acc -> HL.Let([id], lowered.Expr, acc))
                    <| body
                    |> Some)
        | _ ->
            None

and private tryLowerStaticStringStringOptionMatch env (loweredMatch: LoweredExpr) clauses =
    let someBuiltinName = sprintf "fsharp_union_new:%s:Some" fsharpOptionUnionName
    let noneBuiltinName = sprintf "fsharp_union_new:%s:None" fsharpOptionUnionName

    let tryStringOptionResult clauseFields =
        let resultExpr =
            tryField "resultExpr" clauseFields
            |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
        match lowerExpr env resultExpr with
        | HL.Builtin(name, [_; HL.Lit(HL.LString text)]) when name = someBuiltinName || name.StartsWith(someBuiltinName + ":", StringComparison.Ordinal) ->
            Some(Some text)
        | HL.Lit(HL.LInt tag) when tag = smi 0L ->
            Some None
        | HL.Builtin(name, [_]) when name = noneBuiltinName || name.StartsWith(noneBuiltinName + ":", StringComparison.Ordinal) ->
            Some None
        | _ ->
            None

    let rec stringLiteralsFromPattern pat =
        match pat with
        | PatConst(HL.Lit(HL.LString text), _) -> Some [text]
        | PatOr alternatives ->
            alternatives
            |> List.map stringLiteralsFromPattern
            |> List.fold
                (fun acc item ->
                    match acc, item with
                    | Some xs, Some ys -> Some(xs @ ys)
                    | _ -> None)
                (Some [])
        | PatAnd [inner] -> stringLiteralsFromPattern inner
        | _ -> None

    let rec isWildcardPattern pat =
        match pat with
        | PatWild
        | PatNamed "_" -> true
        | PatAnd [inner] -> isWildcardPattern inner
        | _ -> false

    let rec collect acc clauses =
        match clauses with
        | [] -> None
        | [clause] ->
            let _, clauseFields = unionCaseAndFields clause
            match tryField "whenExpr" clauseFields |> Option.bind optionValue with
            | Some _ -> None
            | None ->
                let pat =
                    tryField "pat" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                    |> parsePattern
                match tryStringOptionResult clauseFields with
                | Some None when isWildcardPattern pat -> Some(List.rev acc)
                | _ -> None
        | clause :: restClauses ->
            let _, clauseFields = unionCaseAndFields clause
            match tryField "whenExpr" clauseFields |> Option.bind optionValue with
            | Some _ -> None
            | None ->
                let pat =
                    tryField "pat" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                    |> parsePattern
                match tryStringOptionResult clauseFields, stringLiteralsFromPattern pat with
                | Some(Some value), Some keys when not (List.isEmpty keys) ->
                    let pairs = keys |> List.map (fun key -> key, value)
                    collect (pairs @ acc) restClauses
                | _ ->
                    None

    if not (useFcsStaticStringStringOptionMatch()) then
        None
    else
        match loweredMatch.Shape with
        | StringValue ->
            collect [] clauses
            |> Option.bind (fun entries ->
                if List.isEmpty entries then
                    None
                else
                    let seen = System.Collections.Generic.HashSet<string>()
                    let entries =
                        entries
                        |> List.choose (fun (key, value) ->
                            if seen.Add key then Some(key, value) else None)
                    let tableName = Js.IR.Ident.name (freshIdent "fcs_string_string_map")
                    LowCodeGen.registerFSharpStaticStringStringMapTable tableName entries
                    let keyId = freshIdent "static_string_map_key"
                    let hitId = freshIdent "static_string_map_hit"
                    let hit = HL.Var hitId
                    HL.Let(
                        [keyId],
                        loweredMatch.Expr,
                        HL.Let(
                            [hitId],
                            call (LowCodeGen.fsharpStaticStringStringMapTryFindPrefix + tableName) [HL.Var keyId],
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Eq), [hit; intLit 0L]),
                                lowerOptionNone (),
                                lowerOptionSome hit)))
                    |> Some)
        | _ ->
            None

and private tryLowerTupleMatchValue env matchExpr clauses =
    let elems = tupleExprElements matchExpr
    if List.isEmpty elems then
        None
    else
        let loweredElems = elems |> List.map (lowerExprWithShape env)
        let elemIds = loweredElems |> List.map (fun _ -> freshIdent "tuple_match_item")
        let elemValues = elemIds |> List.map HL.Var
        let elemShapes = loweredElems |> List.map _.Shape

        match tryLowerStaticStringPairSetTupleMatch env elemIds loweredElems clauses with
        | Some lowered -> Some lowered
        | None ->
            let rec lowerTuplePattern pat =
                match pat with
                | PatWild ->
                    Some { Tests = []; Bindings = [] }
                | PatNamed name when name = "_" ->
                    Some { Tests = []; Bindings = [] }
                | PatTuple args when args.Length = elemValues.Length ->
                    (elemValues, elemShapes, args)
                    |||> List.map3 (fun value shape arg -> lowerPatternAgainst env value shape arg)
                    |> combineLoweredPatterns
                    |> Some
                | PatOr alternatives ->
                    let loweredAlternatives = alternatives |> List.map lowerTuplePattern
                    if loweredAlternatives |> List.exists Option.isNone then
                        None
                    else
                        let loweredAlternatives = loweredAlternatives |> List.choose id
                        if loweredAlternatives |> List.exists (fun lowered -> not (List.isEmpty lowered.Bindings)) then
                            failwithf
                                "Or-pattern binders are not supported by the FCS lowering spike: %s"
                                (alternatives |> List.map parsedPatternSummary |> String.concat " | ")
                        {
                            Tests = [loweredAlternatives |> List.map (fun lowered -> lowerPatternTest lowered.Tests) |> lowerPatternOrTest]
                            Bindings = []
                        }
                        |> Some
                | PatAnd parts ->
                    let loweredParts = parts |> List.map lowerTuplePattern
                    if loweredParts |> List.exists Option.isNone then
                        None
                    else
                        loweredParts
                        |> List.choose id
                        |> combineLoweredPatterns
                        |> Some
                | _ ->
                    None

            let bindPatternValues bindings body =
                List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body

            let envWithPatternBindings bindings =
                (env, bindings)
                ||> List.fold (fun acc binding ->
                    {
                        acc with
                            Locals = Set.add binding.Name acc.Locals
                            Values = Map.add binding.Name binding.Shape acc.Values
                    })

            let lowerResult clauseFields envForResult rest =
                let resultExpr =
                    tryField "resultExpr" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
                let result = lowerExpr envForResult resultExpr
                match tryField "whenExpr" clauseFields |> Option.bind optionValue with
                | Some guardExpr -> HL.IfRawBool(lowerExpr envForResult guardExpr, result, rest)
                | None -> result

            let rec build clauses =
                match clauses with
                | [] -> Some(intLit 0L)
                | clause :: restClauses ->
                    match build restClauses with
                    | None -> None
                    | Some rest ->
                        let _, clauseFields = unionCaseAndFields clause
                        let pat =
                            tryField "pat" clauseFields
                            |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                        match lowerTuplePattern (parsePattern pat) with
                        | None -> None
                        | Some loweredPattern ->
                            let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
                            let envForResult = envWithPatternBindings bindings
                            let branch =
                                lowerResult clauseFields envForResult rest
                                |> bindPatternValues bindings
                            match loweredPattern.Tests with
                            | [] -> Some branch
                            | tests -> Some(HL.IfRawBool(lowerPatternTest tests, branch, rest))

            build clauses
            |> Option.map (fun body ->
                (elemIds, loweredElems)
                ||> List.foldBack2 (fun id lowered acc -> HL.Let([id], lowered.Expr, acc))
                <| body)

and private parseParamPattern pat =
    let cname = caseName pat
    let _, fields = unionCaseAndFields pat
    match cname with
    | "Wild"
    | "Unit" ->
        None
    | "Named" ->
        tryField "ident" fields
        |> Option.map collectIdentTexts
        |> Option.bind List.tryLast
        |> Option.map (fun name -> name, None)
    | "Paren" ->
        immediatePatternFields fields |> List.tryHead |> Option.bind parseParamPattern
    | "Typed" ->
        let typeName = tryField "targetType" fields |> Option.map typeNameOfSynType
        let child =
            tryField "pat" fields
            |> Option.orElseWith (fun () -> immediatePatternFields fields |> List.tryHead)
        child
        |> Option.bind parseParamPattern
        |> Option.map (fun (name, _) -> name, typeName)
    | _ ->
        match collectIdentTexts pat with
        | name :: _ -> Some(name, None)
        | [] -> None

and private parseBindingHead headPat =
    let cname = caseName headPat
    let _, fields = unionCaseAndFields headPat
    match cname with
    | "LongIdent" ->
        let name =
            longIdentNameFromFields fields
            |> Option.orElseWith (fun () -> collectIdentTexts headPat |> List.tryHead)
            |> Option.defaultWith (fun () -> failwith "Binding function head had no name")
        let args =
            tryField "argPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue []
            |> List.choose parseParamPattern
        name, args, None
    | "Paren" ->
        immediatePatternFields fields
        |> List.tryHead
        |> Option.map parseBindingHead
        |> Option.defaultWith (fun () -> failwith "Binding parenthesized head had no pattern")
    | "Typed" ->
        let typeName = tryField "targetType" fields |> Option.map typeNameOfSynType
        let child =
            tryField "pat" fields
            |> Option.orElseWith (fun () -> immediatePatternFields fields |> List.tryHead)
            |> Option.defaultWith (fun () -> failwith "Binding typed head had no child pattern")
        let name, args, childReturnType = parseBindingHead child
        name, args, typeName |> Option.orElse childReturnType
    | "Named" ->
        let name =
            tryField "ident" fields
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.orElseWith (fun () -> collectIdentTexts headPat |> List.tryHead)
            |> Option.defaultWith (fun () -> failwith "Binding named head had no name")
        name, [], None
    | _ ->
        match collectIdentTexts headPat with
        | [] -> failwith "Binding had no identifier name"
        | name :: args -> name, args |> List.map (fun arg -> arg, None), None

and private tryParseValueBindingHead headPat =
    let cname = caseName headPat
    let _, fields = unionCaseAndFields headPat
    match cname with
    | "LongIdent" ->
        longIdentNameFromFields fields
        |> Option.orElseWith (fun () -> collectIdentTexts headPat |> List.tryHead)
        |> Option.map (fun name -> name, [], None)
    | "Paren" ->
        immediatePatternFields fields
        |> List.tryHead
        |> Option.bind tryParseValueBindingHead
    | "Typed" ->
        let typeName = tryField "targetType" fields |> Option.map typeNameOfSynType
        let child =
            tryField "pat" fields
            |> Option.orElseWith (fun () -> immediatePatternFields fields |> List.tryHead)
        child
        |> Option.bind tryParseValueBindingHead
        |> Option.map (fun (name, args, childReturnType) -> name, args, typeName |> Option.orElse childReturnType)
    | "Named" ->
        tryField "ident" fields
        |> Option.map collectIdentTexts
        |> Option.bind List.tryLast
        |> Option.orElseWith (fun () -> collectIdentTexts headPat |> List.tryHead)
        |> Option.map (fun name -> name, [], None)
    | _ ->
        match collectIdentTexts headPat with
        | [name] -> Some(name, [], None)
        | _ -> None

and private bindingHeadIsFunction headPat =
    let cname = caseName headPat
    let _, fields = unionCaseAndFields headPat
    match cname with
    | "LongIdent" ->
        let args =
            tryField "argPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue []
        (not (List.isEmpty args)) || containsUnitArgumentPattern headPat
    | "Paren"
    | "Typed" ->
        immediatePatternFields fields
        |> List.tryHead
        |> Option.exists bindingHeadIsFunction
    | _ ->
        false

and private lowerMatch env expr =
    let _, fields = unionCaseAndFields expr
    let matchExpr =
        tryField "expr" fields
        |> Option.defaultWith (fun () -> failwith "Match had no expr")
    let clauses =
        tryField "clauses" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwith "Match had no clauses")
    match tryFieldAccess env matchExpr with
    | Some(baseName, record, field) when not (isCompactPrivateRecord record.Name) && Map.containsKey field.TypeName env.Types.Unions ->
        let unionShape = env.Types.Unions.[field.TypeName]
        let tagId = freshIdent "du_tag"
        let projectedCaseFieldValue (caseShape: UnionCaseShape) i (caseField: FieldShape) =
            let fieldShape = shapeOfDeclaredFieldType env.Types caseField
            let raw =
                hiddenSlotGet
                    (HL.Var(sourceIdent baseName))
                    (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
            fieldSlotLoadedValue caseField.TypeName fieldShape raw, fieldShape
        let rec lowerProjectedPattern pat =
            match pat with
            | PatWild ->
                Some { Tests = []; Bindings = [] }
            | PatNamed name when name = "_" ->
                Some { Tests = []; Bindings = [] }
            | PatUnion(caseText, args) ->
                let caseName = caseSimpleName caseText
                let caseShape =
                    unionShape.Cases
                    |> List.tryFind (fun case -> case.Name = caseName)
                    |> Option.defaultWith (fun () -> failwithf "Unknown union case '%s' in match on '%s.%s'" caseName record.Name field.Name)
                let args = expandPatternTupleArgs caseShape.Fields.Length args
                if args.Length <> caseShape.Fields.Length then
                    failwithf
                        "Pattern for case '%s' expected %d fields, got %d: %s"
                        caseShape.Name
                        caseShape.Fields.Length
                        args.Length
                        (args |> List.map parsedPatternSummary |> String.concat "; ")
                let loweredFields =
                    (args, caseShape.Fields)
                    ||> List.mapi2 (fun i arg caseField ->
                        let fieldValue, fieldShape = projectedCaseFieldValue caseShape i caseField
                        lowerPatternAgainst env fieldValue fieldShape arg)
                    |> combineLoweredPatterns
                Some {
                    Tests =
                        HL.Op(ICmp(W64, Eq), [HL.Var tagId; intLit (smi caseShape.Tag)])
                        :: loweredFields.Tests
                    Bindings = loweredFields.Bindings
                }
            | PatOr alternatives ->
                let loweredAlternatives = alternatives |> List.map lowerProjectedPattern
                if loweredAlternatives |> List.exists Option.isNone then
                    None
                else
                    let loweredAlternatives = loweredAlternatives |> List.choose id
                    if loweredAlternatives |> List.exists (fun lowered -> not (List.isEmpty lowered.Bindings)) then
                        failwithf
                            "Or-pattern binders are not supported by the FCS lowering spike: %s"
                            (alternatives |> List.map parsedPatternSummary |> String.concat " | ")
                    Some {
                        Tests = [loweredAlternatives |> List.map (fun lowered -> lowerPatternTest lowered.Tests) |> lowerPatternOrTest]
                        Bindings = []
                    }
            | PatAnd parts ->
                let loweredParts = parts |> List.map lowerProjectedPattern
                if loweredParts |> List.exists Option.isNone then
                    None
                else
                    loweredParts
                    |> List.choose id
                    |> combineLoweredPatterns
                    |> Some
            | _ ->
                None
        let bindPatternValues bindings body =
            List.foldBack (fun binding acc -> HL.Let([sourceIdent binding.Name], binding.Value, acc)) bindings body
        let envWithPatternBindings bindings =
            (env, bindings)
            ||> List.fold (fun acc binding ->
                {
                    acc with
                        Locals = Set.add binding.Name acc.Locals
                        Values = Map.add binding.Name binding.Shape acc.Values
                })
        let lowerResult clauseFields envForResult rest =
            let resultExpr =
                tryField "resultExpr" clauseFields
                |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
            let result = lowerExpr envForResult resultExpr
            match tryField "whenExpr" clauseFields |> Option.bind optionValue with
            | Some guardExpr -> HL.IfRawBool(lowerExpr envForResult guardExpr, result, rest)
            | None -> result
        let rec build clauses =
            match clauses with
            | [] -> intLit 0L
            | clause :: rest ->
                let rest = build rest
                let _, clauseFields = unionCaseAndFields clause
                let pat =
                    tryField "pat" clauseFields
                    |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
                    |> parsePattern
                match lowerProjectedPattern pat with
                | Some loweredPattern ->
                    let bindings = loweredPattern.Bindings |> List.filter (fun binding -> binding.Name <> "_")
                    let envForResult = envWithPatternBindings bindings
                    let branch =
                        lowerResult clauseFields envForResult rest
                        |> bindPatternValues bindings
                    match loweredPattern.Tests with
                    | [] -> branch
                    | tests -> HL.IfRawBool(lowerPatternTest tests, branch, rest)
                | None ->
                    failwithf
                        "Unsupported projected union pattern for '%s.%s': %s"
                        record.Name
                        field.Name
                        (parsedPatternSummary pat)
        HL.Let(
            [tagId],
            hiddenSlotGet
                (HL.Var(sourceIdent baseName))
                (DomSchema.unionProjectionTagSlot record.Name field.Name),
            build clauses)
    | Some _
    | None ->
        match tryLowerTryParseMatchValue env matchExpr clauses with
        | Some lowered -> lowered
        | None ->
            match tryLowerTupleMatchValue env matchExpr clauses with
            | Some lowered -> lowered
            | None ->
                let loweredMatch = lowerExprWithShape env matchExpr
                match tryLowerStaticStringStringOptionMatch env loweredMatch clauses with
                | Some lowered -> lowered
                | None -> lowerUnionMatchValue env loweredMatch.Expr loweredMatch.Shape clauses

and private parseBinding (value: obj) : Binding =
    let _, fields = unionCaseAndFields value
    let headPat =
        tryField "headPat" fields
        |> Option.defaultWith (fun () ->
            fields
            |> List.tryPick (fun (_, v) ->
                if not (isNull v) && v.GetType().FullName.Contains("SynPat", StringComparison.Ordinal) then Some v else None)
            |> Option.defaultWith (fun () -> failwith "SynBinding had no head pattern"))
    let expr = tryField "expr" fields |> Option.defaultValue (lastExprField value)
    let headIsFunction = bindingHeadIsFunction headPat
    let isMatchLambdaFunction = caseName expr = "MatchLambda"
    let isFunction = headIsFunction || isMatchLambdaFunction
    let isMutable =
        tryField "isMutable" fields
        |> Option.bind (function :? bool as b -> Some b | _ -> None)
        |> Option.defaultValue false
    let rawName, rawParamInfos, headReturnTypeName =
        if headIsFunction then
            parseBindingHead headPat
        else
            let valueName, valueParams, valueReturnType =
                tryParseValueBindingHead headPat
                |> Option.defaultValue ("_", [], None)
            valueName, valueParams, valueReturnType
    let paramInfos =
        if isMatchLambdaFunction then
            rawParamInfos @ [rawName + "_arg", None]
        else
            rawParamInfos
    let returnInfoTypeName =
        tryField "returnInfo" fields
        |> Option.bind optionOrDirectValue
        |> Option.bind (fun returnInfo ->
            let _, returnFields = unionCaseAndFields returnInfo
            tryField "typeName" returnFields
            |> Option.orElseWith (fun () -> tryField "returnType" returnFields)
            |> Option.orElseWith (fun () ->
                returnFields
                |> List.tryPick (fun (_, v) ->
                    if not (isNull v)
                       && v.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynType", StringComparison.Ordinal) then
                        Some v
                    else
                        None))
            |> Option.map typeNameOfSynType)
    let typedBodyReturnTypeName =
        if caseName expr = "Typed" then
            unionCaseAndFields expr
            |> snd
            |> tryField "targetType"
            |> Option.map typeNameOfSynType
        else
            None
    let returnTypeName =
        returnInfoTypeName
        |> Option.orElse typedBodyReturnTypeName
        |> Option.orElse headReturnTypeName
    let name = rawName
    let args = paramInfos |> List.map fst
    {
        Name = name
        SimpleName = name
        ModulePath = []
        OpenedModules = []
        Params = args
        ParamTypeNames = paramInfos |> List.map snd
        ReturnTypeName = returnTypeName
        HeadPat = headPat
        Body = expr
        IsMutable = isMutable
        IsFunction = isFunction
        IsMatchLambdaFunction = isMatchLambdaFunction
    }

let private isConstantExpr (expr: HL.Expr) =
    match expr with
    | HL.Lit(HL.LInt n) -> Some n
    | _ -> None

let rec private trySourceIntConstantExpr expr =
    match caseName expr with
    | "Const" ->
        try
            let _, fields = unionCaseAndFields expr
            fields
            |> List.tryHead
            |> Option.map snd
            |> Option.map literalOfConst
            |> Option.bind isConstantExpr
        with _ ->
            None
    | "Paren"
    | "Typed" ->
        trySourceIntConstantExpr (firstExprField expr)
    | _ ->
        try
            let env = {
                Constants = Map.empty
                TopValues = Map.empty
                Locals = Set.empty
                Values = Map.empty
                FunctionParamShapes = Map.empty
                NameAliases = Map.empty
                Types = emptyTypeShapes
                ModulePath = []
                OpenedModules = []
            }
            lowerExprWithShape env expr
            |> fun lowered -> lowered.Expr
            |> HighLangOptimize.optimizeExpr
            |> isConstantExpr
        with _ ->
            None

let private sourceTopLevelConstants (bindings: Binding list) =
    bindings
    |> List.choose (fun binding ->
        if binding.IsFunction || binding.IsMutable || not (List.isEmpty binding.Params) then
            None
        else
            trySourceIntConstantExpr binding.Body
            |> Option.map (fun value -> binding.Name, value))
    |> Map.ofList

let private modulePathFromFields (fields: (string * obj) list) =
    let clean names =
        names
        |> List.filter (fun name ->
            not (String.IsNullOrWhiteSpace name)
            && name <> "global"
            && name <> "module")
    [ "longId"; "moduleInfo"; "componentInfo" ]
    |> List.tryPick (fun fieldName ->
        tryField fieldName fields
        |> Option.map collectIdentTexts
        |> Option.map clean
        |> Option.filter (List.isEmpty >> not))

let private openModulePathFromDecl value =
    if isNull value || isPrimitiveLike value || not (isUnion value) then
        None
    else
        let fullName = value.GetType().FullName
        let cname, fields = unionCaseAndFields value
        if fullName.Contains("SynModuleDecl", StringComparison.Ordinal) && cname = "Open" then
            fields
            |> List.collect (snd >> collectIdentTexts)
            |> List.filter (fun name ->
                not (String.IsNullOrWhiteSpace name)
                && name <> "global"
                && name <> "module")
            |> function
               | [] -> None
               | names -> Some names
        else
            None

let private collectModuleBindings parseTree =
    let rec walk modulePath openedModules value =
        if isNull value || isPrimitiveLike value then
            []
        else
            match tryAsList value with
            | Some xs ->
                let results = ResizeArray<_>()
                let mutable opened = openedModules
                for x in xs do
                    match openModulePathFromDecl x with
                    | Some path ->
                        opened <- opened @ [path]
                    | None ->
                        for binding in walk modulePath opened x do
                            results.Add binding
                results |> Seq.toList
            | None when isUnion value ->
                let fullName = value.GetType().FullName
                let cname, fields = unionCaseAndFields value
                if fullName.Contains("SynModuleOrNamespace", StringComparison.Ordinal) then
                    let modulePath' =
                        modulePathFromFields fields
                        |> Option.defaultValue modulePath
                    fields |> List.collect (snd >> walk modulePath' openedModules)
                elif fullName.Contains("SynModuleDecl", StringComparison.Ordinal) then
                    match cname with
                    | "Open" ->
                        []
                    | "Let" ->
                        fields
                        |> List.choose (snd >> tryAsList)
                        |> List.tryFind (fun xs -> xs |> List.exists (fun x -> not (isNull x) && x.GetType().FullName.Contains("SynBinding", StringComparison.Ordinal)))
                        |> Option.defaultValue []
                        |> List.map (fun binding -> modulePath, openedModules, binding)
                    | "NestedModule" ->
                        let modulePath' =
                            modulePathFromFields fields
                            |> Option.map (fun nested ->
                                match modulePath with
                                | [] -> nested
                                | path when listStartsWith path nested -> nested
                                | path -> path @ nested)
                            |> Option.defaultValue modulePath
                        if modulePath' |> List.exists ((=) "Native") then []
                        else fields |> List.collect (snd >> walk modulePath' openedModules)
                    | _ -> fields |> List.collect (snd >> walk modulePath openedModules)
                else
                    fields |> List.collect (snd >> walk modulePath openedModules)
            | None -> childrenOf value |> List.collect (walk modulePath openedModules)
    walk [] [] parseTree

let private parseTopLevelBinding (modulePath, openedModules, bindingValue) =
    let binding = parseBinding bindingValue
    {
        binding with
            Name = qualifiedBindingName modulePath binding.Name
            SimpleName = binding.Name
            ModulePath = modulePath
            OpenedModules = openedModules
    }

let private parseWithFcs path =
    let fullPath = Path.GetFullPath path
    let source = File.ReadAllText fullPath
    let checker = FSharpChecker.Create(projectCacheSize = 16)
    let text = SourceText.ofString source
    let opts, _ = checker.GetProjectOptionsFromScript(fullPath, text) |> Async.RunSynchronously
    let parseOpts, _ = checker.GetParsingOptionsFromProjectOptions opts
    let parseResults = checker.ParseFile(fullPath, text, parseOpts) |> Async.RunSynchronously
    if parseResults.Diagnostics.Length > 0 then
        for d in parseResults.Diagnostics do
            eprintfn "%s(%d,%d): %s FS%04d: %s" fullPath d.StartLine d.StartColumn (string d.Severity) d.ErrorNumber d.Message
        if parseResults.Diagnostics |> Array.exists (fun d -> string d.Severity = "Error") then
            failwith "FCS parse failed"
    parseResults.ParseTree :> obj

let private expandFcsInputPaths paths =
    let visitedProjects = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let seenSources = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let expanded = ResizeArray<string>()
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
    let rec expandPath path =
        let fullPath = Path.GetFullPath path
        if fullPath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) then
            expandProject fullPath
        else
            addSource fullPath
    and expandProject projectPath =
        let fullProjectPath = Path.GetFullPath projectPath
        if visitedProjects.Add fullProjectPath then
            let projectDir =
                Path.GetDirectoryName fullProjectPath
                |> Option.ofObj
                |> Option.defaultValue "."
            let doc = XDocument.Load fullProjectPath
            let elements localName =
                doc.Descendants()
                |> Seq.filter (fun element -> element.Name.LocalName = localName)
            for projectRef in elements "ProjectReference" do
                match attr "Include" projectRef with
                | Some includePath when not (String.IsNullOrWhiteSpace includePath) ->
                    expandProject (Path.Combine(projectDir, msbuildPath includePath))
                | _ -> ()
            for compile in elements "Compile" do
                match attr "Include" compile with
                | Some includePath when not (String.IsNullOrWhiteSpace includePath) ->
                    addSource (Path.Combine(projectDir, msbuildPath includePath))
                | _ -> ()
    paths |> List.iter expandPath
    expanded |> Seq.toList

let private parseWithFcsMany paths =
    let paths = expandFcsInputPaths paths
    match paths with
    | [path] -> parseWithFcs path
    | _ -> paths |> List.map parseWithFcs :> obj

module Scan =
    let private supportedExprCases =
        set [
            "App"
            "AnonRecd"
            "ComputationExpr"
            "Const"
            "ArrayOrList"
            "ArrayOrListComputed"
            "Do"
            "DotGet"
            "DotIndexedGet"
            "DotIndexedSet"
            "DotSet"
            "Downcast"
            "For"
            "ForEach"
            "Ident"
            "IdentSet"
            "IfThenElse"
            "IndexRange"
            "Lambda"
            "Lazy"
            "LetOrUse"
            "LongIdent"
            "LongIdentSet"
            "Match"
            "MatchLambda"
            "New"
            "Null"
            "Paren"
            "Record"
            "Sequential"
            "SynExprRecordField"
            "TypeApp"
            "TryWith"
            "Tuple"
            "Typed"
            "While"
            "YieldOrReturn"
        ]

    type FileReport = {
        Path: string
        ExprCases: Map<string, int>
        UnsupportedExprCases: Map<string, int>
        PatternCases: Map<string, int>
        TypeDeclCases: Map<string, int>
    }

    let private inc key (map: Map<string, int>) =
        map |> Map.change key (function Some n -> Some(n + 1) | None -> Some 1)

    let private fullName (value: obj) =
        if isNull value then "" else value.GetType().FullName

    let private collect parseTree =
        let mutable exprCases = Map.empty
        let mutable patternCases = Map.empty
        let mutable typeDeclCases = Map.empty

        let rec walk value =
            if isNull value || isPrimitiveLike value then
                ()
            else
                let name = fullName value
                if isUnion value then
                    let cname, fields = unionCaseAndFields value
                    if name.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal) then
                        exprCases <- inc cname exprCases
                    elif name.StartsWith("FSharp.Compiler.Syntax.SynPat", StringComparison.Ordinal) then
                        patternCases <- inc cname patternCases
                    elif name.StartsWith("FSharp.Compiler.Syntax.SynTypeDefn", StringComparison.Ordinal) then
                        typeDeclCases <- inc cname typeDeclCases
                    fields |> List.iter (snd >> walk)
                else
                    match tryAsList value with
                    | Some xs -> xs |> List.iter walk
                    | None when value.GetType().IsArray ->
                        value :?> IEnumerable |> Seq.cast<obj> |> Seq.iter walk
                    | None -> childrenOf value |> List.iter walk

        walk parseTree
        exprCases, patternCases, typeDeclCases

    let reportFile path =
        let parseTree = parseWithFcs path
        let exprCases, patternCases, typeDeclCases = collect parseTree
        let unsupported =
            exprCases
            |> Map.filter (fun case _ -> not (Set.contains case supportedExprCases))
        {
            Path = Path.GetFullPath path
            ExprCases = exprCases
            UnsupportedExprCases = unsupported
            PatternCases = patternCases
            TypeDeclCases = typeDeclCases
        }

    let private printTop (title: string) (items: Map<string, int>) =
        printfn ""
        printfn "## %s" title
        if Map.isEmpty items then
            printfn ""
            printfn "- none"
        else
            items
            |> Map.toList
            |> List.sortByDescending snd
            |> List.truncate 32
            |> List.iter (fun (name, count) -> printfn "- `%s`: %d" name count)

    let print reports =
        printfn "# FCS Layout Source Scan"
        printfn ""
        printfn "This is a frontend gap scan only. It parses the current engine F# with FCS and compares expression cases against the tiny syntax slice the prototype lowerer can compile today."
        for report in reports do
            printfn ""
            printfn "# File: `%s`" report.Path
            printTop "Unsupported Expression Cases" report.UnsupportedExprCases
            printTop "All Expression Cases" report.ExprCases
            printTop "Pattern Cases" report.PatternCases
            printTop "Type Declaration Cases" report.TypeDeclCases

module Dump =
    let private fullName (value: obj) =
        if isNull value then "" else value.GetType().FullName

    let private interestingNode (value: obj) =
        let name = fullName value
        if isUnion value then
            let cname = caseName value
            (name.Contains("SynExpr", StringComparison.Ordinal)
             && Set.contains cname (set ["Record"; "SynExprRecordField"; "LongIdentSet"; "Match"; "MatchLambda"; "DotGet"; "DotIndexedGet"; "ArrayOrList"; "ArrayOrListComputed"; "Tuple"; "Lambda"; "TryWith"; "App"; "LongIdent"; "TypeApp"; "For"; "ForEach"; "IndexRange"; "YieldOrReturn"]))
            || name.Contains("SynPat", StringComparison.Ordinal)
            || name.Contains("SynTypeDefn", StringComparison.Ordinal)
            || name.Contains("SynTypeDefnRepr", StringComparison.Ordinal)
            || name.Contains("SynField", StringComparison.Ordinal)
            || name.Contains("SynUnionCase", StringComparison.Ordinal)
            || name.Contains("SynMatchClause", StringComparison.Ordinal)
        else
            false

    let print path =
        let parseTree = parseWithFcs path
        let rec walk depth value =
            if depth > 40 || isNull value || isPrimitiveLike value then
                ()
            else
                if interestingNode value then
                    let names = collectIdentTexts value |> String.concat "."
                    printfn "%s%s %s names=[%s] fields={%s}"
                        (String.replicate depth "  ")
                        (fullName value)
                        (caseName value)
                        names
                        (if isUnion value then unionCaseAndFields value |> snd |> describeFields else "")
                match tryAsList value with
                | Some xs -> xs |> List.iter (walk (depth + 1))
                | None when value.GetType().IsArray ->
                    value :?> IEnumerable |> Seq.cast<obj> |> Seq.iter (walk (depth + 1))
                | None when isUnion value ->
                    unionCaseAndFields value |> snd |> List.iter (snd >> walk (depth + 1))
                | None -> childrenOf value |> List.iter (walk (depth + 1))
        walk 0 parseTree

let private wrapFunctionBindingsByScc functions body =
    let functions = functions |> Seq.toList
    let names = functions |> List.map (fun (name, _, _, _) -> name)
    let nameSet = Set.ofList names
    let deps =
        functions
        |> List.map (fun (name, _, _, body) ->
            name, Set.intersect nameSet (HL.freeVars body))
        |> Map.ofList
    let reachableFrom name =
        let seen = System.Collections.Generic.HashSet<_>()
        let rec visit n =
            if seen.Add n then
                match Map.tryFind n deps with
                | Some targets -> targets |> Set.iter visit
                | None -> ()
        visit name
        seen |> Seq.toList |> Set.ofSeq
    let reachability =
        names
        |> List.map (fun name -> name, reachableFrom name)
        |> Map.ofList
    let parent = System.Collections.Generic.Dictionary<_, _>()
    for name in names do
        parent.[name] <- name
    let rec find name =
        let p = parent.[name]
        if p = name then
            name
        else
            let root = find p
            parent.[name] <- root
            root
    let union a b =
        let ra = find a
        let rb = find b
        if ra <> rb then parent.[rb] <- ra
    for a in names do
        for b in names do
            if a <> b
               && (Map.find a reachability |> Set.contains b)
               && (Map.find b reachability |> Set.contains a) then
                union a b
    let byRoot =
        functions
        |> List.groupBy (fun (name, _, _, _) -> find name)
        |> Map.ofList
    let rootOf name = find name
    let groupDeps =
        byRoot
        |> Map.map (fun root bindings ->
            bindings
            |> List.collect (fun (name, _, _, _) -> Map.find name deps |> Set.toList)
            |> List.map rootOf
            |> List.filter (fun dep -> dep <> root)
            |> Set.ofList)
    let orderedRoots = ResizeArray<_>()
    let visiting = System.Collections.Generic.HashSet<_>()
    let visited = System.Collections.Generic.HashSet<_>()
    let rec visitRoot root =
        if visited.Contains root then
            ()
        elif visiting.Contains root then
            ()
        else
            visiting.Add root |> ignore
            match Map.tryFind root groupDeps with
            | Some ds -> ds |> Set.iter visitRoot
            | None -> ()
            visiting.Remove root |> ignore
            visited.Add root |> ignore
            orderedRoots.Add root
    byRoot |> Map.iter (fun root _ -> visitRoot root)
    orderedRoots
    |> Seq.toList
    |> List.foldBack (fun root acc -> HL.LetRec(Map.find root byRoot, acc)) <| body

let private pruneReachableFunctions seedNames functions =
    let functions = functions |> Seq.toList
    let latestByName =
        functions
        |> List.mapi (fun i ((name, _, _, _) as binding) -> Ident.name name, (i, binding))
        |> Map.ofList
    let functionNames =
        latestByName
        |> Map.toSeq
        |> Seq.map fst
        |> Set.ofSeq
    let depsFor (_, _, _, body) =
        HL.freeVars body
        |> Seq.map Ident.name
        |> Seq.filter (fun name -> Set.contains name functionNames)
        |> Set.ofSeq
    let visited = System.Collections.Generic.HashSet<string>()
    let rec visit name =
        if visited.Add name then
            match Map.tryFind name latestByName with
            | Some(_, binding) ->
                depsFor binding |> Set.iter visit
            | None ->
                ()
    seedNames |> Set.iter visit
    functions
    |> List.mapi (fun i ((name, _, _, _) as binding) -> i, Ident.name name, binding)
    |> List.choose (fun (i, name, binding) ->
        match Map.tryFind name latestByName with
        | Some(latestIndex, _) when latestIndex = i && visited.Contains name -> Some binding
        | _ -> None)

let private pruneSelectedEntryFunctions entryName functions =
    pruneReachableFunctions (Set.singleton entryName) functions

let private wrapFunctionBindings functions body =
    let functions = functions |> Seq.toList
    if List.isEmpty functions then
        body
    elif useFcsSccFunctionGroups() then
        wrapFunctionBindingsByScc functions body
    else
        HL.LetRec(functions, body)

let private splitFunctionsForTopValues functions liveTopValues =
    let functions = functions |> Seq.toList
    let functionNames =
        functions
        |> Seq.map (fun (name, _, _, _) -> Js.IR.Ident.name name)
        |> Set.ofSeq
    let preTopSeeds =
        liveTopValues
        |> List.collect (fun (_, value) -> HL.freeVars value |> Set.toList)
        |> List.map Js.IR.Ident.name
        |> Set.ofList
        |> Set.intersect functionNames
    let preTopFunctions =
        if Set.isEmpty preTopSeeds then []
        else pruneReachableFunctions preTopSeeds functions
    let preTopNames =
        preTopFunctions
        |> List.map (fun (name, _, _, _) -> Js.IR.Ident.name name)
        |> Set.ofList
    let postTopFunctions =
        functions
        |> List.filter (fun (name, _, _, _) -> not (Set.contains (Js.IR.Ident.name name) preTopNames))
    preTopFunctions, postTopFunctions

let private topValueName (name: Ident.Ident, _value: HL.Expr) =
    Js.IR.Ident.name name

let private topValueNameSet bindings =
    bindings
    |> List.map topValueName
    |> Set.ofList

let private topValueDeps topNames ownName value =
    HL.freeVars value
    |> Seq.map Js.IR.Ident.name
    |> Set.ofSeq
    |> Set.intersect topNames
    |> Set.remove ownName

let private orderTopValueBindings bindings =
    let bindings = bindings |> Seq.toList
    let topNames = topValueNameSet bindings
    let latestByName =
        bindings
        |> List.mapi (fun i binding -> topValueName binding, (i, binding))
        |> Map.ofList
    let depsByName =
        bindings
        |> List.map (fun ((name, value) as binding) ->
            let ownName = topValueName binding
            ownName, topValueDeps topNames ownName value)
        |> Map.ofList
    let ordered = ResizeArray<_>()
    let visiting = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    let visited = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    let rec visit name =
        if visited.Contains name then
            ()
        elif visiting.Contains name then
            ()
        else
            visiting.Add name |> ignore
            match Map.tryFind name depsByName with
            | Some deps -> deps |> Set.iter visit
            | None -> ()
            visiting.Remove name |> ignore
            visited.Add name |> ignore
            match Map.tryFind name latestByName with
            | Some(_, binding) -> ordered.Add binding
            | None -> ()
    bindings |> List.iter (topValueName >> visit)
    ordered |> Seq.toList

let private closeTopValueNames bindings seedNames =
    let bindings = bindings |> Seq.toList
    let topNames = topValueNameSet bindings
    let depsByName =
        bindings
        |> List.map (fun ((name, value) as binding) ->
            let ownName = topValueName binding
            ownName, topValueDeps topNames ownName value)
        |> Map.ofList
    let visited = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    let rec visit name =
        if Set.contains name topNames && visited.Add name then
            match Map.tryFind name depsByName with
            | Some deps -> deps |> Set.iter visit
            | None -> ()
    seedNames |> Set.iter visit
    visited |> Seq.toList |> Set.ofSeq

let private lowerEnvConstants typeShapes constants =
    Map.fold (fun acc key value -> Map.add key value acc) constants typeShapes.EnumCases

let private addLiteralStringMapLookupHelper
    (functions: ResizeArray<Ident.Ident * Ident.Ident list * Ident.Ident option * HL.Expr>)
    topName
    expr
    shape =
    match useFcsLiteralStringMapHelper(), shape, tryStringLiteralMapEntries expr with
    | false, _, _ ->
        ()
    | true, (MapValue | TypedMapValue _), Some entries ->
        let helperName = literalMapLookupHelperName topName
        if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = helperName)) then
            let keyId = sourceIdent (helperName + "_key")
            let _, valueShape = mapKeyValueShapes shape
            let helper =
                match useFcsLiteralStringMapStaticRgba(), tryStringLiteralRgbaMapEntries entries with
                | true, Some rgbaEntries ->
                    LowCodeGen.registerFSharpStaticStringRgbaMapTable helperName rgbaEntries
                    lowerStaticStringRgbaMapTryFind
                        helperName
                        { Expr = HL.Var keyId; Shape = StringValue }
                | _ ->
                    lowerStringLiteralMapTryFind
                        { Expr = HL.Var keyId; Shape = StringValue }
                        valueShape
                        entries
            functions.Add(sourceIdent helperName, [keyId], None, helper.Expr)
    | _, _, _ ->
        ()

let private buildHighLang parseTree =
    let rawBindings = collectModuleBindings parseTree |> List.map parseTopLevelBinding
    let typeShapes = collectTypeShapes parseTree
    let rawBindings = rawBindings |> List.map (qualifyBindingTypeNames typeShapes)
    let declaredFunctionShapes =
        rawBindings
        |> List.choose (fun binding ->
            if binding.IsFunction then
                match bindingReturnShape typeShapes binding with
                | UnknownValue -> None
                | shape -> Some(binding.Name, shape)
            else
                None)
        |> Map.ofList
    let mutable constants = sourceTopLevelConstants rawBindings
    let mutable topValues = Map.empty
    let mutable topValueExprs = Map.empty
    let topValueBindings = ResizeArray<_>()
    let functions = ResizeArray<_>()
    let topLevelParamShapes, topLevelFunctionShapes =
        if useFcsTopLevelFunctionShapeInference() then
            let renderName =
                rawBindings
                |> List.tryFind (fun binding -> binding.Name = "render" || binding.SimpleName = "render")
                |> Option.map _.Name
                |> Option.defaultValue "render"
            inferTopLevelFunctionParamShapes typeShapes rawBindings renderName []
        else
            Map.empty, declaredFunctionShapes

    for binding in rawBindings do
        let nameAliases = topLevelAliasesForBinding rawBindings binding
        let paramValues =
            bindingParamValuesWithBody
                typeShapes
                binding
                (Map.tryFind (binding.Name, binding.Params.Length) topLevelParamShapes |> Option.defaultValue [])
        let env = {
            Constants = lowerEnvConstants typeShapes constants
            TopValues = topValueExprs
            Locals = Set.ofList binding.Params
            Values =
                let values = overlayValueShapes topLevelFunctionShapes topValues
                overlayValueShapes values paramValues
            FunctionParamShapes = topLevelParamShapes
            NameAliases = nameAliases
            Types = typeShapes
            ModulePath = binding.ModulePath
            OpenedModules = binding.OpenedModules
        }
        let lowerBindingBody () =
            if binding.IsMatchLambdaFunction then
                lowerMatchLambdaBindingBody env binding
            else
                match bindingReturnShape typeShapes binding, caseName binding.Body with
                | shape, "Record" when Option.isSome (recordShapeNameAndArgs shape) ->
                    let recordName, _ = recordShapeNameAndArgs shape |> Option.get
                    lowerRecordConstructionWithExpected env (Some recordName) binding.Body
                | _ ->
                    lowerExprWithShape env binding.Body
        let lowered =
            tryLowerParserHelperBody env binding
            |> Option.defaultWith lowerBindingBody
        let body = lowered.Expr |> optimizeFcsLoweredHighLang
        let bindingShape = mergeBindingReturnShape typeShapes binding lowered.Shape
        match binding.IsFunction, binding.IsMutable, binding.Params, isConstantExpr body with
        | false, false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | false, _, [], _ ->
            topValues <- Map.add binding.Name bindingShape topValues
            topValueExprs <- Map.add binding.Name (body, bindingShape) topValueExprs
            topValueBindings.Add(sourceIdent binding.Name, body)
            addLiteralStringMapLookupHelper functions binding.Name body bindingShape
        | _ ->
            topValues <- Map.add binding.Name bindingShape topValues
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    let displayBase =
        constants
        |> Map.tryFind "displayBase"
        |> Option.defaultValue 0x560000000000L
    let displayBytes =
        constants
        |> Map.tryFind "displayBytes"
        |> Option.defaultValue 65536L
    let renderName =
        rawBindings
        |> List.tryFind (fun binding -> binding.Name = "render" || binding.SimpleName = "render")
        |> Option.map _.Name
        |> Option.defaultValue "render"
    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = renderName)) then
        failwith "No top-level render function was lowered"

    let liveTopValues =
        topValueBindings
        |> Seq.toList
        |> orderTopValueBindings
    let preTopFunctions, postTopFunctions =
        splitFunctionsForTopValues (functions |> Seq.toList) liveTopValues
    let mainBody =
        HL.Return [HL.Call(HL.Var(sourceIdent renderName), [])]
        |> wrapFunctionBindings postTopFunctions
    let main =
        mainBody
        |> fun body -> List.foldBack (fun (name, value) acc -> HL.Let([name], value, acc)) liveTopValues body
        |> wrapFunctionBindings preTopFunctions
    let module' : HL.Module = { Main = main }
    HighLangOptimize.optimizeModule module', displayBase, displayBytes

let private isPureFSharpAggregateBuiltinName name =
    name = "fsharp_array_new"
    || name.StartsWith("fsharp_array_new:", StringComparison.Ordinal)
    || name = "fsharp_tuple_new"
    || name.StartsWith("fsharp_tuple_new:", StringComparison.Ordinal)
    || name = "fsharp_list_cons"
    || name.StartsWith("fsharp_list_cons:", StringComparison.Ordinal)
    || name.StartsWith("fsharp_record_new:", StringComparison.Ordinal)
    || name.StartsWith("fsharp_union_new:", StringComparison.Ordinal)

let rec private isDroppableUnusedTopValue expr =
    match expr with
    | HL.Lit _ | HL.Var _ -> true
    | HL.Let(names, value, body) ->
        isDroppableUnusedTopValue value
        && isDroppableUnusedTopValue body
        && Set.isEmpty (Set.intersect (Set.ofList names) (HL.freeVars value))
    | HL.Op(_, args)
    | HL.Intrinsic(_, args) ->
        args |> List.forall isDroppableUnusedTopValue
    | HL.Builtin(name, args) when isPureFSharpAggregateBuiltinName name ->
        args |> List.forall isDroppableUnusedTopValue
    | HL.LetRec(_, HL.Var _) ->
        true
    | _ ->
        false

let private liveTopValueBindings (bindings: (Ident.Ident * HL.Expr) list) body =
    match Environment.GetEnvironmentVariable("JS_FCS_ENTRY_TOPLEVEL_DCE") with
    | "0" | "false" | "FALSE" ->
        bindings
    | _ ->
        let mutable live = HL.freeVars body
        let kept = ResizeArray<_>()
        for name, value in List.rev bindings do
            if Set.contains name live || not (isDroppableUnusedTopValue value) then
                kept.Add(name, value)
                live <- Set.union (Set.remove name live) (HL.freeVars value)
        kept |> Seq.toList |> List.rev

let private traceFcsEntrySourceDce () =
    match Environment.GetEnvironmentVariable("JS_FCS_ENTRY_SOURCE_DCE_TRACE") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private traceFcsEntryTiming () =
    match Environment.GetEnvironmentVariable("JS_FCS_ENTRY_TIMING") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private traceFcsEntryBindingTiming () =
    match Environment.GetEnvironmentVariable("JS_FCS_ENTRY_BINDING_TIMING") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private timeFcsEntryPhase label f =
    if traceFcsEntryTiming() then
        let sw = System.Diagnostics.Stopwatch.StartNew()
        try
            let result = f()
            sw.Stop()
            eprintfn "[fcs-entry-timing] %s ms=%d" label sw.ElapsedMilliseconds
            result
        with
        | ex ->
            sw.Stop()
            eprintfn "[fcs-entry-timing] %s failedMs=%d ex=%s" label sw.ElapsedMilliseconds ex.Message
            reraise()
    else
        f()

let private parsedPatternBoundNames pat =
    let rec collect pat =
        match pat with
        | PatWild
        | PatConst _
        | PatListEmpty ->
            Set.empty
        | PatNamed name ->
            if name = "_" then Set.empty else Set.singleton name
        | PatUnion(_, args)
        | PatTuple args
        | PatArray args
        | PatOr args
        | PatAnd args ->
            args |> List.fold (fun acc arg -> Set.union acc (collect arg)) Set.empty
        | PatListCons(head, tail) ->
            Set.union (collect head) (collect tail)
    collect pat

let private sourcePatternBoundNames pat =
    try
        parsePattern pat |> parsedPatternBoundNames
    with _ ->
        collectIdentTexts pat
        |> List.filter (fun name -> name <> "_")
        |> Set.ofList

let private sourceRefPathCandidates names =
    names
    |> List.filter (String.IsNullOrWhiteSpace >> not)
    |> function
       | [] -> []
       | names ->
           let prefixes =
               [1 .. names.Length]
               |> List.map (fun count -> names |> List.take count)
           (prefixes @ pathSuffixes names)
           |> List.map qualifiedName
           |> List.distinct

let rec private sourceDottedPathParts expr =
    if isNull expr || isPrimitiveLike expr || not (isUnion expr) then
        None
    else
        match caseName expr with
        | "Paren"
        | "Typed" ->
            sourceDottedPathParts (firstExprField expr)
        | "TypeApp" ->
            let _, fields = unionCaseAndFields expr
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.bind sourceDottedPathParts
        | "Ident"
        | "LongIdent" ->
            collectIdentTexts expr
            |> function
               | [] -> None
               | names -> Some names
        | "DotGet" ->
            let _, fields = unionCaseAndFields expr
            let target =
                tryField "expr" fields
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            let prop =
                collectIdentTexts expr
                |> List.tryLast
            match target |> Option.bind sourceDottedPathParts, prop with
            | Some targetParts, Some propName -> Some(targetParts @ [propName])
            | _ ->
                collectIdentTexts expr
                |> function
                   | [] -> None
                   | names -> Some names
        | _ ->
            None

let private sourceExprChildren expr =
    if isNull expr || isPrimitiveLike expr || not (isUnion expr) then
        []
    else
        let rec immediateExprs value =
            if isNull value || isPrimitiveLike value then
                []
            elif isSynExprValue value then
                [value]
            else
                match tryAsOption value with
                | Some null -> []
                | Some child -> immediateExprs child
                | None ->
                    match tryAsList value with
                    | Some xs -> xs |> List.collect immediateExprs
                    | None when value.GetType().IsArray ->
                        value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList |> List.collect immediateExprs
                    | None when isUnion value ->
                        unionCaseAndFields value
                        |> snd
                        |> List.collect (snd >> immediateExprs)
                    | None ->
                        []
        unionCaseAndFields expr
        |> snd
        |> List.collect (snd >> immediateExprs)

let private sourceMatchClauseRefs collect locals clause =
    if isNull clause || not (isUnion clause) then
        Set.empty
    else
        let _, fields = unionCaseAndFields clause
        let patNames =
            tryField "pat" fields
            |> Option.map sourcePatternBoundNames
            |> Option.defaultValue Set.empty
        let clauseLocals = Set.union locals patNames
        let guardRefs =
            tryField "whenExpr" fields
            |> Option.bind optionValue
            |> Option.map (collect clauseLocals)
            |> Option.defaultValue Set.empty
        let resultRefs =
            tryField "resultExpr" fields
            |> Option.map (collect clauseLocals)
            |> Option.defaultValue Set.empty
        Set.union guardRefs resultRefs

let private sourceValueReferences (binding: Binding) =
    let rec collect locals expr =
        if isNull expr || isPrimitiveLike expr || not (isUnion expr) then
            Set.empty
        else
            let cname = caseName expr
            let _, fields = unionCaseAndFields expr
            let collectChildren locals =
                sourceExprChildren expr
                |> List.fold (fun acc child -> Set.union acc (collect locals child)) Set.empty
            let pathRefs names =
                match names with
                | [] -> Set.empty
                | root :: _ when Set.contains root locals -> Set.empty
                | [name] when Set.contains name locals -> Set.empty
                | names -> sourceRefPathCandidates names |> Set.ofList
            match cname with
            | "Const" ->
                Set.empty
            | "Ident"
            | "LongIdent" ->
                sourceDottedPathParts expr
                |> Option.defaultValue (collectIdentTexts expr)
                |> pathRefs
            | "DotGet" ->
                let path =
                    sourceDottedPathParts expr
                    |> Option.defaultValue (collectIdentTexts expr)
                    |> pathRefs
                Set.union path (collectChildren locals)
            | "Paren"
            | "Typed" ->
                collect locals (firstExprField expr)
            | "TypeApp" ->
                tryField "expr" fields
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
                |> Option.map (collect locals)
                |> Option.defaultValue Set.empty
            | "App" ->
                let funcExpr, argExprs = flattenApplication expr
                (collect locals funcExpr, argExprs)
                ||> List.fold (fun acc arg -> Set.union acc (collect locals arg))
            | "LetOrUse" ->
                let bindings =
                    tryField "bindings" fields
                    |> Option.bind tryAsList
                    |> Option.orElseWith (fun () -> tryFindProperty "bindings" expr |> Option.bind tryAsList)
                    |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                    |> Option.defaultValue []
                    |> List.map parseBinding
                let localNames =
                    bindings
                    |> List.fold (fun acc b -> Set.union acc (sourcePatternBoundNames b.HeadPat)) Set.empty
                let localsWithBindings = Set.union locals localNames
                let bindingRefs =
                    bindings
                    |> List.fold (fun acc b ->
                        let rhsLocals =
                            if b.IsFunction then
                                Set.union localsWithBindings (Set.ofList b.Params)
                            else
                                localsWithBindings
                        Set.union acc (collect rhsLocals b.Body)) Set.empty
                let bodyRefs =
                    tryField "body" fields
                    |> Option.orElseWith (fun () -> tryFindProperty "body" expr)
                    |> Option.orElseWith (fun () -> exprChildFields expr |> List.rev |> List.tryHead |> Option.map snd)
                    |> Option.map (collect localsWithBindings)
                    |> Option.defaultValue Set.empty
                Set.union bindingRefs bodyRefs
            | "Lambda" ->
                let argPats =
                    [ "args"; "pats"; "patterns" ]
                    |> List.tryPick (fun name -> tryField name fields |> Option.map immediatePatternChildren)
                    |> Option.defaultValue []
                let argNames =
                    argPats
                    |> List.fold (fun acc pat -> Set.union acc (sourcePatternBoundNames pat)) Set.empty
                let body =
                    tryField "body" fields
                    |> Option.orElseWith (fun () -> sourceExprChildren expr |> List.tryLast)
                body
                |> Option.map (collect (Set.union locals argNames))
                |> Option.defaultValue Set.empty
            | "Match" ->
                let matched =
                    tryField "expr" fields
                    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
                    |> Option.map (collect locals)
                    |> Option.defaultValue Set.empty
                let clauseRefs =
                    tryField "clauses" fields
                    |> Option.bind tryAsList
                    |> Option.defaultValue []
                    |> List.fold (fun acc clause -> Set.union acc (sourceMatchClauseRefs collect locals clause)) Set.empty
                Set.union matched clauseRefs
            | "For" ->
                let loopVar =
                    tryField "ident" fields
                    |> Option.map collectIdentTexts
                    |> Option.bind List.tryLast
                    |> Option.orElseWith (fun () -> collectIdentTexts expr |> List.tryHead)
                let localsWithLoopVar =
                    loopVar
                    |> Option.map (fun name -> Set.add name locals)
                    |> Option.defaultValue locals
                let bounds =
                    [ "identBody"; "startExpr"; "toBody" ]
                    |> List.choose (fun name -> tryField name fields)
                    |> List.fold (fun acc bound -> Set.union acc (collect locals bound)) Set.empty
                let body =
                    tryField "doBody" fields
                    |> Option.orElseWith (fun () -> sourceExprChildren expr |> List.tryLast)
                    |> Option.map (collect localsWithLoopVar)
                    |> Option.defaultValue Set.empty
                Set.union bounds body
            | "ForEach" ->
                let binder =
                    tryField "pat" fields
                    |> Option.orElseWith (fun () -> tryField "seqPat" fields)
                    |> Option.map sourcePatternBoundNames
                    |> Option.defaultValue Set.empty
                let source =
                    [ "enumExpr"; "sequenceExpr"; "expr" ]
                    |> List.tryPick (fun name -> tryField name fields)
                    |> Option.map (collect locals)
                    |> Option.defaultValue Set.empty
                let body =
                    tryField "doBody" fields
                    |> Option.orElseWith (fun () -> sourceExprChildren expr |> List.tryLast)
                    |> Option.map (collect (Set.union locals binder))
                    |> Option.defaultValue Set.empty
                Set.union source body
            | "LongIdentSet"
            | "IdentSet"
            | "DotSet"
            | "DotIndexedSet" ->
                collectChildren locals
            | "Record" ->
                collectChildren locals
            | _ ->
                match sourceExprChildren expr with
                | [] -> collectIdentTexts expr |> pathRefs
                | children ->
                    children
                    |> List.fold (fun acc child -> Set.union acc (collect locals child)) Set.empty

    collect (Set.ofList binding.Params) binding.Body

let private pruneSourceBindingsForEntry entryName (bindings: Binding list) =
    match Environment.GetEnvironmentVariable("JS_FCS_ENTRY_SOURCE_DCE") with
    | "0" | "false" | "FALSE" ->
        bindings
    | _ ->
        if bindings |> List.exists (fun binding -> binding.Name = entryName) |> not then
            bindings
        else
            let bindingNames =
                bindings
                |> List.map _.Name
                |> Set.ofList
            let bindingsBySimpleName =
                bindings
                |> List.groupBy _.SimpleName
                |> Map.ofList
            let bindingsByName =
                bindings
                |> List.map (fun binding -> binding.Name, binding)
                |> Map.ofList
            let depsCache = System.Collections.Generic.Dictionary<string, Set<string>>(StringComparer.Ordinal)
            let depsForBinding (binding: Binding) =
                match depsCache.TryGetValue binding.Name with
                | true, deps -> deps
                | false, _ ->
                    if traceFcsEntryTiming() then
                        eprintfn
                            "[fcs-entry-timing] source-dce scan name=%s cached=%d"
                            binding.Name
                            depsCache.Count
                    let refs = sourceValueReferences binding
                    let deps =
                        refs
                        |> Set.toList
                        |> List.collect (fun name ->
                            [
                                if Set.contains name bindingNames then
                                    yield name
                                match Map.tryFind name bindingsBySimpleName with
                                | Some matches ->
                                    for matched in matches do
                                        yield matched.Name
                                | None -> ()
                            ])
                        |> Set.ofList
                        |> Set.remove binding.Name
                    if traceFcsEntrySourceDce() && (binding.Name = entryName || not (Set.isEmpty deps)) then
                        eprintfn
                            "[fcs-source-dce] binding=%s refs=[%s] deps=[%s]"
                            binding.Name
                            (refs |> Set.toList |> String.concat ",")
                            (deps |> Set.toList |> String.concat ",")
                    depsCache.[binding.Name] <- deps
                    deps
            let visited = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
            let rec visit name =
                if visited.Add name then
                    match Map.tryFind name bindingsByName with
                    | Some binding -> depsForBinding binding |> Set.iter visit
                    | None -> ()
            timeFcsEntryPhase
                (sprintf "source-dce-deps entry=%s bindings=%d" entryName bindings.Length)
                (fun () -> visit entryName)
            let kept =
                bindings
                |> List.filter (fun binding -> visited.Contains binding.Name)
            if traceFcsEntrySourceDce() then
                eprintfn
                    "[fcs-source-dce] entry=%s kept=%d/%d names=[%s]"
                    entryName
                    kept.Length
                    bindings.Length
                    (kept |> List.map _.Name |> String.concat ",")
            kept

let private buildHighLangEntry parseTree entryName args =
    let parsedBindings =
        timeFcsEntryPhase
            "collect-bindings"
            (fun () ->
                collectModuleBindings parseTree
                |> List.map parseTopLevelBinding)
    let entryName = resolveEntryBindingName parsedBindings entryName
    if parsedBindings |> List.exists (fun binding -> binding.Name = entryName) |> not then
        failwithf "No top-level %s function was found in FCS input sources" entryName
    let rawBindings =
        timeFcsEntryPhase
            (sprintf "source-dce entry=%s parsedBindings=%d" entryName parsedBindings.Length)
            (fun () ->
                parsedBindings
                |> pruneSourceBindingsForEntry entryName)
    let typeShapes =
        timeFcsEntryPhase
            (sprintf "collect-type-shapes entry=%s" entryName)
            (fun () -> collectTypeShapes parseTree)
    let rawBindings =
        timeFcsEntryPhase
            (sprintf "qualify-binding-types entry=%s bindings=%d" entryName rawBindings.Length)
            (fun () -> rawBindings |> List.map (qualifyBindingTypeNames typeShapes))
    let declaredFunctionShapes =
        timeFcsEntryPhase
            (sprintf "declared-function-shapes bindings=%d" rawBindings.Length)
            (fun () ->
                rawBindings
                |> List.choose (fun binding ->
                    if binding.IsFunction then
                        match bindingReturnShape typeShapes binding with
                        | UnknownValue -> None
                        | shape -> Some(binding.Name, shape)
                    else
                        None)
                |> Map.ofList)
    let mutable constants = sourceTopLevelConstants rawBindings
    let mutable topValues = Map.empty
    let mutable topValueExprs = Map.empty
    let topValueBindings = ResizeArray<_>()
    let functions = ResizeArray<_>()
    let argShapes =
        args
        |> List.map (function
            | HL.Lit(HL.LString _) -> StringValue
            | HL.Lit(HL.LInt n) -> shapeOfIntLiteral n
            | _ -> UnknownValue)
    let topLevelParamShapes, topLevelFunctionShapes =
        timeFcsEntryPhase
            (sprintf "top-level-shape-inference entry=%s bindings=%d" entryName rawBindings.Length)
            (fun () ->
                if useFcsTopLevelFunctionShapeInference() then
                    inferTopLevelFunctionParamShapes typeShapes rawBindings entryName argShapes
                else
                    Map.empty, declaredFunctionShapes)
    timeFcsEntryPhase
        (sprintf "lower-bindings entry=%s bindings=%d" entryName rawBindings.Length)
        (fun () ->
    for binding in rawBindings do
        let profileBinding = traceFcsEntryBindingTiming()
        let bindingSw = System.Diagnostics.Stopwatch.StartNew()
        let timed _stage f =
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let result = f()
            sw.Stop()
            result, sw.ElapsedMilliseconds
        let nameAliases, aliasMs =
            timed "aliases" (fun () -> topLevelAliasesForBinding rawBindings binding)
        let (_, overrideArgShapes, paramValues), paramMs =
            timed "params" (fun () ->
                let inferredArgShapes =
                    Map.tryFind (binding.Name, binding.Params.Length) topLevelParamShapes
                    |> Option.defaultValue []
                let overrideArgShapes =
                    if binding.Name = entryName then
                        let normalizedArgs =
                            binding.Params
                            |> List.mapi (fun i _ ->
                                argShapes
                                |> List.tryItem i
                                |> Option.defaultValue UnknownValue)
                        match inferredArgShapes with
                        | shapes when shapes.Length = normalizedArgs.Length ->
                            List.map2 mergeValueShape shapes normalizedArgs
                        | _ ->
                            normalizedArgs
                    else
                        inferredArgShapes
                let paramValues =
                    bindingParamValuesWithBody typeShapes binding overrideArgShapes
                inferredArgShapes, overrideArgShapes, paramValues)
        if traceFcsLocalFunctionShapeInference() && binding.IsFunction then
            let paramSummary =
                binding.Params
                |> List.map (fun paramName ->
                    sprintf
                        "%s:%A"
                        paramName
                        (Map.tryFind paramName paramValues |> Option.defaultValue UnknownValue))
                |> String.concat ", "
            eprintfn "[fcs-top-shapes] fn=%s params=[%s] return=%A" binding.Name paramSummary (bindingReturnShape typeShapes binding)
        let functionParamShapes =
            if binding.Name = entryName then
                Map.add (binding.Name, binding.Params.Length) overrideArgShapes topLevelParamShapes
            else
                topLevelParamShapes
        let env = {
            Constants = lowerEnvConstants typeShapes constants
            TopValues = topValueExprs
            Locals = Set.ofList binding.Params
            Values =
                let values = overlayValueShapes topLevelFunctionShapes topValues
                overlayValueShapes values paramValues
            FunctionParamShapes = functionParamShapes
            NameAliases = nameAliases
            Types = typeShapes
            ModulePath = binding.ModulePath
            OpenedModules = binding.OpenedModules
        }
        let lowerBindingBody () =
            if binding.IsMatchLambdaFunction then
                lowerMatchLambdaBindingBody env binding
            else
                match bindingReturnShape typeShapes binding, caseName binding.Body with
                | shape, "Record" when Option.isSome (recordShapeNameAndArgs shape) ->
                    let recordName, _ = recordShapeNameAndArgs shape |> Option.get
                    lowerRecordConstructionWithExpected env (Some recordName) binding.Body
                | _ ->
                    lowerExprWithShape env binding.Body
        let lowered, lowerMs =
            timed "lower" (fun () ->
                tryLowerParserHelperBody env binding
                |> Option.defaultWith lowerBindingBody)
        let body, optimizeMs =
            timed "optimize" (fun () -> lowered.Expr |> optimizeFcsLoweredHighLang)
        let bindingShape, shapeMs =
            timed "shape" (fun () -> mergeBindingReturnShape typeShapes binding lowered.Shape)
        match binding.IsFunction, binding.IsMutable, binding.Params, isConstantExpr body with
        | false, false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | false, _, [], _ ->
            topValues <- Map.add binding.Name bindingShape topValues
            topValueExprs <- Map.add binding.Name (body, bindingShape) topValueExprs
            topValueBindings.Add(sourceIdent binding.Name, body)
            addLiteralStringMapLookupHelper functions binding.Name body bindingShape
        | _ ->
            topValues <- Map.add binding.Name bindingShape topValues
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)
        bindingSw.Stop()
        if profileBinding then
            eprintfn
                "[fcs-entry-binding] name=%s kind=%s params=%d aliasMs=%d paramMs=%d lowerMs=%d optMs=%d shapeMs=%d totalMs=%d"
                binding.Name
                (if binding.IsFunction then "fn" else "value")
                binding.Params.Length
                aliasMs
                paramMs
                lowerMs
                optimizeMs
                shapeMs
                bindingSw.ElapsedMilliseconds)

    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = entryName)) then
        failwithf "No top-level %s function was lowered" entryName

    let functionNames =
        functions
        |> Seq.map (fun (name, _, _, _) -> Js.IR.Ident.name name)
        |> Set.ofSeq
    let wrapMainBody reachableFunctions =
        let body = HL.Return [HL.Call(HL.Var(sourceIdent entryName), args)]
        wrapFunctionBindings reachableFunctions body
    let rec closeEntryBindings functionSeeds previousLiveTopNames =
        let reachableFunctions = pruneReachableFunctions functionSeeds (functions |> Seq.toList)
        let mainBody = wrapMainBody reachableFunctions
        let liveTopValues = liveTopValueBindings (topValueBindings |> Seq.toList) mainBody
        let liveTopNames =
            liveTopValues
            |> List.map (fun (name, _) -> Js.IR.Ident.name name)
            |> Set.ofList
        let functionSeedsFromTopValues =
            liveTopValues
            |> List.collect (fun (_, value) -> HL.freeVars value |> Set.toList)
            |> List.map Js.IR.Ident.name
            |> Set.ofList
            |> Set.intersect functionNames
        let nextFunctionSeeds = Set.union functionSeeds functionSeedsFromTopValues
        if nextFunctionSeeds = functionSeeds && liveTopNames = previousLiveTopNames then
            reachableFunctions, liveTopValues
        else
            closeEntryBindings nextFunctionSeeds liveTopNames
    let reachableFunctions, liveTopValues =
        timeFcsEntryPhase
            (sprintf "close-entry-bindings entry=%s functions=%d topValues=%d" entryName functions.Count topValueBindings.Count)
            (fun () ->
                closeEntryBindings (Set.singleton entryName) Set.empty)
    let preTopFunctions, postTopFunctions =
        splitFunctionsForTopValues reachableFunctions liveTopValues
    let topValueNames = topValueNameSet liveTopValues
    let preTopValueSeeds =
        preTopFunctions
        |> List.collect (fun (_, _, _, body) -> HL.freeVars body |> Set.toList)
        |> List.map Js.IR.Ident.name
        |> Set.ofList
        |> Set.intersect topValueNames
    let earlyTopNames = closeTopValueNames liveTopValues preTopValueSeeds
    let earlyTopValues, lateTopValues =
        liveTopValues
        |> List.partition (fun binding -> Set.contains (topValueName binding) earlyTopNames)
    let earlyTopValues = orderTopValueBindings earlyTopValues
    let lateTopValues = orderTopValueBindings lateTopValues
    let mainBody =
        HL.Return [HL.Call(HL.Var(sourceIdent entryName), args)]
        |> wrapFunctionBindings postTopFunctions
    let main =
        mainBody
        |> fun body -> List.foldBack (fun (name, value) acc -> HL.Let([name], value, acc)) lateTopValues body
        |> wrapFunctionBindings preTopFunctions
        |> fun body -> List.foldBack (fun (name, value) acc -> HL.Let([name], value, acc)) earlyTopValues body
    let module' : HL.Module = { Main = main }
    timeFcsEntryPhase
        (sprintf "optimize-module entry=%s reachableFunctions=%d liveTopValues=%d" entryName reachableFunctions.Length liveTopValues.Length)
        (fun () -> HighLangOptimize.optimizeModule module')

let private initDomRootIR (types: TypeShapes) =
    let record, kindField, widthField, heightField = domRecordAndFields types
    let _, elementCase = domElementCase types
    let rootId = sourceIdent "__dom_root"
    let globalId = sourceIdent "__dom_global"
    let stores =
        [ yield call "hidden_slot_set" [
                HL.Var rootId
                intLit (DomSchema.unionProjectionTagSlot record.Name kindField.Name)
                intLit (smi elementCase.Tag)
            ]
          match elementCase.Fields with
          | tagField :: _ ->
              yield call "hidden_slot_set" [
                  HL.Var rootId
                  intLit (DomSchema.unionProjectionFieldSlot record.Name kindField.Name elementCase.Name 0)
                  tagForHiddenSlot tagField.TypeName (stringLit "div")
              ]
          | [] -> ()
          yield call "hidden_slot_set" [HL.Var rootId; intLit widthField.Slot; intLit (smi 0L)]
          yield call "hidden_slot_set" [HL.Var rootId; intLit heightField.Slot; intLit (smi 0L)] ]
    HL.Let(
        [globalId],
        call "load_global_this" [],
        HL.Let(
            [rootId],
            call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
            List.foldBack emitIgnored stores (HL.Var rootId)))

let private buildSharedDomApiHighLang parseTree =
    let rawBindings = collectModuleBindings parseTree |> List.map parseTopLevelBinding
    let layoutName = resolveEntryBindingName rawBindings "layout"
    let typeShapes = collectTypeShapes parseTree
    let rawBindings = rawBindings |> List.map (qualifyBindingTypeNames typeShapes)
    let mutable constants = sourceTopLevelConstants rawBindings
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let nameAliases = topLevelAliasesForBinding rawBindings binding
        let values =
            bindingParamValuesWithBody typeShapes binding []
            |> Map.map (fun p existing ->
                let shape =
                    if binding.SimpleName = "layout" && p = "node" then RecordValue "DomNode"
                    else existing
                shape)
        let env = {
            Constants = lowerEnvConstants typeShapes constants
            TopValues = Map.empty
            Locals = Set.ofList binding.Params
            Values = values
            FunctionParamShapes = Map.empty
            NameAliases = nameAliases
            Types = typeShapes
            ModulePath = binding.ModulePath
            OpenedModules = binding.OpenedModules
        }
        let body =
            (if binding.IsMatchLambdaFunction then
                 Some((lowerMatchLambdaBindingBody env binding).Expr)
             else
                 tryLowerParserHelperBody env binding
                 |> Option.map _.Expr)
            |> Option.defaultWith (fun () -> lowerExpr env binding.Body)
            |> optimizeFcsLoweredHighLang
        match binding.IsFunction, binding.IsMutable, binding.Params, isConstantExpr body with
        | false, false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | _ ->
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = layoutName)) then
        failwith "Shared DOM API smoke requires a top-level layout function"

    let rootId = sourceIdent "__dom_layout_root"
    let main =
        HL.LetRec(
            functions |> Seq.toList,
            HL.Let(
                [rootId],
                initDomRootIR typeShapes,
                HL.Return [HL.Call(HL.Var(sourceIdent layoutName), [HL.Var rootId])]))
    let module' : HL.Module = { Main = main }
    HighLangOptimize.optimizeModule module'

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
        | Linearity.LLetDup(_, _, _, body)
        | Linearity.LDrop(_, body)
        | Linearity.LLetLoad(_, _, _, body)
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
        | Linearity.LLetJsArrayGet(_, _, _, body)
        | Linearity.LJsArraySet(_, _, _, body)
        | Linearity.LLetJsNewArray(_, _, body)
        | Linearity.LLetJsNewObject(_, _, body)
        | Linearity.LLetFuncAddr(_, _, body)
        | Linearity.LLetICGet(_, _, _, _, body)
        | Linearity.LLetAwait(_, _, _, _, body)
        | Linearity.LCall(_, _, _, body)
        | Linearity.LCallIndirect(_, _, _, body)
        | Linearity.LClosureCall(_, _, _, body) ->
            work.Push body
        | Linearity.LIfJsBool(_, thn, els)
        | Linearity.LIfRawBool(_, thn, els) ->
            work.Push thn
            work.Push els
        | Linearity.LTry(body, catches, catchAll) ->
            work.Push body
            catches |> List.iter (fun (_, _, h) -> work.Push h)
            catchAll |> Option.iter work.Push
        | Linearity.LAppCont _
        | Linearity.LThrow _
        | Linearity.LRethrow _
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
        | LowIR.LetJsArgCount(_, body)
        | LowIR.LetJsArgsBase(_, body)
        | LowIR.PushCatch(_, body)
        | LowIR.PopCatch body
        | LowIR.LetJsPropGet(_, _, _, body)
        | LowIR.LetJsPropGetDyn(_, _, _, body)
        | LowIR.JsPropSet(_, _, _, body)
        | LowIR.JsPropSetDyn(_, _, _, body)
        | LowIR.LetJsArrayGet(_, _, _, body)
        | LowIR.JsArraySet(_, _, _, body)
        | LowIR.LetJsNewArray(_, _, body)
        | LowIR.LetFSharpPackedAggregate(_, _, _, body)
        | LowIR.LetJsNewObject(_, _, body) ->
            work.Push body
        | LowIR.CaseJsBool(_, thn, els)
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

let private countLinearBuiltinsAndCalls (program: Linearity.LProgram) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let work = System.Collections.Generic.Stack<Linearity.LExpr>()
    let pushExpr expr = work.Push expr
    program.Functions |> List.iter (fun f -> pushExpr f.Body)
    pushExpr program.Main
    while work.Count > 0 do
        match work.Pop() with
        | Linearity.LLetPrim(_, Linearity.LBuiltin name, _, body) ->
            incrementCount builtins name
            pushExpr body
        | Linearity.LLetPrim(_, _, _, body)
        | Linearity.LLetVal(_, _, body)
        | Linearity.LLetDup(_, _, _, body)
        | Linearity.LDrop(_, body)
        | Linearity.LLetLoad(_, _, _, body)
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
        | Linearity.LLetJsArrayGet(_, _, _, body)
        | Linearity.LJsArraySet(_, _, _, body)
        | Linearity.LLetJsNewArray(_, _, body)
        | Linearity.LLetJsNewObject(_, _, body)
        | Linearity.LLetFuncAddr(_, _, body)
        | Linearity.LLetICGet(_, _, _, _, body)
        | Linearity.LLetAwait(_, _, _, _, body)
        | Linearity.LCallIndirect(_, _, _, body)
        | Linearity.LClosureCall(_, _, _, body) ->
            pushExpr body
        | Linearity.LCall(_, func, _, body) ->
            incrementCount calls (Js.IR.Ident.toLabel func)
            pushExpr body
        | Linearity.LLetCont(_, _, _, contBody, body) ->
            pushExpr body
            pushExpr contBody
        | Linearity.LIfJsBool(_, thn, els)
        | Linearity.LIfRawBool(_, thn, els) ->
            pushExpr thn
            pushExpr els
        | Linearity.LTry(body, catches, catchAll) ->
            pushExpr body
            catches |> List.iter (fun (_, _, handler) -> pushExpr handler)
            catchAll |> Option.iter pushExpr
        | Linearity.LAppCont _
        | Linearity.LThrow _
        | Linearity.LRethrow _
        | Linearity.LHalt _ ->
            ()
    builtins, calls

let private countLowBuiltinsAndCalls (program: LowIR.Program) =
    let builtins = System.Collections.Generic.Dictionary<string, int64>()
    let calls = System.Collections.Generic.Dictionary<string, int64>()
    let work = System.Collections.Generic.Stack<LowIR.Expr>()
    let pushExpr expr = work.Push expr
    program.Functions |> List.iter (fun f -> pushExpr f.Body)
    pushExpr program.Main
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
        | LowIR.LetJsArgCount(_, body)
        | LowIR.LetJsArgsBase(_, body)
        | LowIR.PushCatch(_, body)
        | LowIR.PopCatch body
        | LowIR.LetJsPropGet(_, _, _, body)
        | LowIR.LetJsPropGetDyn(_, _, _, body)
        | LowIR.JsPropSet(_, _, _, body)
        | LowIR.JsPropSetDyn(_, _, _, body)
        | LowIR.LetJsArrayGet(_, _, _, body)
        | LowIR.JsArraySet(_, _, _, body)
        | LowIR.LetJsNewArray(_, _, body)
        | LowIR.LetFSharpPackedAggregate(_, _, _, body)
        | LowIR.LetJsNewObject(_, _, body) ->
            pushExpr body
        | LowIR.Call(_, func, _, body)
        | LowIR.JsCall(_, func, _, _, body) ->
            incrementCount calls func
            pushExpr body
        | LowIR.CaseJsBool(_, thn, els)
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

let private printTopCounts title limit (counts: System.Collections.Generic.Dictionary<string, int64>) =
    let total = counts.Values |> Seq.sum
    printfn "%s total=%d distinct=%d" title total counts.Count
    counts
    |> Seq.map (fun kv -> kv.Key, kv.Value)
    |> Seq.sortByDescending snd
    |> Seq.truncate limit
    |> Seq.iter (fun (name, count) -> printfn "  %s %d" name count)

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

let private fcsOptimizationContract wholeProgram =
    { Js.IR.Types.ProgramOptimizationContract.openWorld with
        WholeProgram = wholeProgram
        IsSharedRecordType = DomSchema.SharedContract.isSharedRecordType
        IsSharedGlobalName = DomSchema.SharedContract.isSharedGlobalName
        IsPinnedRuntimeContract = Js.Runtime.BuiltinRegistry.isPinnedRuntimeContract }

let private withFcsWholeProgramGate f =
    let name = "JS_CPS_WHOLE_PROGRAM"
    let oldValue = Environment.GetEnvironmentVariable name
    let enabled = envFlagEnabled name
    try
        Environment.SetEnvironmentVariable(name, if enabled then "1" else "0")
        f enabled
    finally
        Environment.SetEnvironmentVariable(name, oldValue)

let private benchmarkPipelineFromCfg label registry jsCallConvention forceOneShotLabels iterations (cfg: CfgIR.CoreModule) =
    let backend = X64Backend() :> IBackend
    let runOne mode =
        withCpsOptimizeSettings mode (fun () ->
            FrameState.clear()
            FrameState.clearSeededMetadata()
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let cps = Pipeline.compileCfg cfg
            let tCps = sw.ElapsedMilliseconds
            let cpsMetrics = CpsOptimize.measureProgram cps
            let optimizationContract = fcsOptimizationContract mode.WholeProgram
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
        1 + rule.Url.Length + (rule.MediaQuery |> Option.map _.Length |> Option.defaultValue 0)
    | Browser.CssParser.SupportsRule rule ->
        1 + rule.Condition.Length + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.PageRule rule ->
        1 + (rule.Selector |> Option.map _.Length |> Option.defaultValue 0) + rule.Declarations.Length
    | Browser.CssParser.LayerRule rule ->
        1 + (rule.Name |> Option.map _.Length |> Option.defaultValue 0) + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.ContainerRule rule ->
        1 + rule.Query.Length + (rule.Items |> List.sumBy countManagedCssItem)
    | Browser.CssParser.PropertyRule rule ->
        1 + rule.Name.Length + rule.Declarations.Length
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

let private benchmarkDotnetLayoutComponent componentName iterations =
    let run =
        match componentName with
        | "boxmodel" -> boxModelChecksum
        | "units" -> unitsChecksum
        | "cascade-value-style" -> Browser.FcsCascadeValueStyleBench.cascadeValueStyleBench
        | "cascade-value-style-group" -> Browser.FcsCascadeValueStyleBench.cascadeValueStyleGroupBench
        | "textlayout" -> Browser.FcsTextLayoutBench.textLayoutBench
        | "textlayout-score-word" -> Browser.FcsTextLayoutBench.textLayoutScoreWordBench
        | "textlayout-score-line" -> Browser.FcsTextLayoutBench.textLayoutScoreLineBench
        | "textlayout-transform" -> Browser.FcsTextLayoutBench.textLayoutTransformBench
        | "textlayout-parser" -> Browser.FcsTextLayoutBench.textLayoutParserBench
        | "textlayout-breakwords" -> Browser.FcsTextLayoutBench.textLayoutBreakWordsBench
        | "textlayout-wrap-before-newline" -> Browser.FcsTextLayoutBench.textLayoutWrapBeforeNewlineBench
        | "textlayout-wrap-before-newline-word-count-code" -> Browser.FcsTextLayoutBench.textLayoutWrapBeforeNewlineWordCountCodeBench
        | "textlayout-html-like" -> Browser.FcsTextLayoutBench.textLayoutHtmlLikeBench
        | "textlayout-html-like-word-count-code" -> Browser.FcsTextLayoutBench.textLayoutHtmlLikeWordCountCodeBench
        | "textlayout-option-equality" -> Browser.FcsTextLayoutBench.textLayoutOptionEqualityBench
        | "textlayout-broken-segments0" -> Browser.FcsTextLayoutBench.textLayoutBrokenSegments0Bench
        | "textlayout-broken-segments0-count" -> Browser.FcsTextLayoutBench.textLayoutBrokenSegments0CountBench
        | "textlayout-breakwords-lines0-count" -> Browser.FcsTextLayoutBench.textLayoutBreakWordsLines0CountBench
        | "textlayout-case0" -> Browser.FcsTextLayoutBench.textLayoutCase0Bench
        | "textlayout-case1" -> Browser.FcsTextLayoutBench.textLayoutCase1Bench
        | "textlayout-case2" -> Browser.FcsTextLayoutBench.textLayoutCase2Bench
        | "textlayout-case3" -> Browser.FcsTextLayoutBench.textLayoutCase3Bench
        | "textlayout-segments0" -> Browser.FcsTextLayoutBench.textLayoutSegments0Bench
        | "textlayout-segments0-count" -> Browser.FcsTextLayoutBench.textLayoutSegments0CountBench
        | "textlayout-legacy0" -> Browser.FcsTextLayoutBench.textLayoutLegacy0Bench
        | "textlayout-legacy0-count" -> Browser.FcsTextLayoutBench.textLayoutLegacy0CountBench
        | "textlayout-spacewidth0" -> Browser.FcsTextLayoutBench.textLayoutSpaceWidth0Bench
        | "textlayout-spacewidth-param0" -> Browser.FcsTextLayoutBench.textLayoutSpaceWidthParam0Bench
        | "textengine-range" -> Text.FcsTextEngineBench.textEngineRangeBench
        | "textengine-metrics" -> Text.FcsTextEngineBench.textEngineMetricsBench
        | "textengine-full-stack-smoke" -> Text.FcsTextEngineBench.textEngineFullStackSmokeBench
        | "textengine-full-stack-smoke-prefix7" -> Text.FcsTextEngineBench.textEngineFullStackSmokePrefix7Bench
        | "textengine-full-stack-smoke-prefix8" -> Text.FcsTextEngineBench.textEngineFullStackSmokePrefix8Bench
        | "textengine-full-stack-smoke-prefix8-const-prefix" -> Text.FcsTextEngineBench.textEngineFullStackSmokePrefix8ConstPrefixBench
        | "textengine-full-stack-smoke-run-detail-at8" -> Text.FcsTextEngineBench.textEngineFullStackSmokeRunDetailAt8Bench
        | "textengine-full-stack-smoke-run-detail-mod-at8" -> Text.FcsTextEngineBench.textEngineFullStackSmokeRunDetailModAt8Bench
        | "textengine-full-stack-smoke-prefix-check" -> Text.FcsTextEngineBench.textEngineFullStackSmokePrefixCheckBench
        | "textengine-clear-caches-probe" -> Text.FcsTextEngineBench.textEngineClearCachesProbeBench
        | "textengine-font-metrics-probe" -> Text.FcsTextEngineBench.textEngineFontMetricsProbeBench
        | "shaper-shape-ascii" -> Text.FcsTextEngineBench.shaperShapeAsciiBench
        | "shaper-parse-tiny-truetype-smoke" -> Text.FcsTextEngineBench.shaperParseTinyTrueTypeSmokeBench
        | "shaper-parse-tiny-truetype-detail" -> Text.FcsTextEngineBench.shaperParseTinyTrueTypeDetailBench
        | "shaper-parse-tiny-truetype-smoke-failures" -> Text.FcsTextEngineBench.shaperParseTinyTrueTypeSmokeFailuresBench
        | "shaper-parse-tiny-truetype-smoke-failure-mask" -> Text.FcsTextEngineBench.shaperParseTinyTrueTypeSmokeFailureMaskBench
        | "shaper-loose-parse-tiny-truetype-smoke" -> Text.FcsShaperLooseBench.shaperLooseParseTinyTrueTypeSmokeBench
        | "shaper-loose-parse-tiny-truetype-smoke-failures" -> Text.FcsShaperLooseBench.shaperLooseParseTinyTrueTypeSmokeFailuresBench
        | "shaper-loose-api-probe" -> Text.FcsShaperLooseBench.shaperLooseApiProbeBench
        | "textengine-shape-ascii" -> Text.FcsTextEngineBench.textEngineShapeAsciiBench
        | "textengine-shape-only-ascii" -> Text.FcsTextEngineBench.textEngineShapeOnlyAsciiBench
        | "textengine-measure-ascii" -> Text.FcsTextEngineBench.textEngineMeasureAsciiBench
        | "textengine-float-scale-probe" -> Text.FcsTextEngineBench.textEngineFloatScaleProbeBench
        | "textengine-shape-ascii-last-score" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastScoreBench
        | "textengine-shape-ascii-last-run-score" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastRunScoreBench
        | "textengine-shape-ascii-last-total" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastTotalBench
        | "textengine-shape-ascii-last-prefix-checksum" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastPrefixChecksumBench
        | "textengine-shape-ascii-last-glyph5-xadv" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyph5XAdvBench
        | "textengine-shape-ascii-last-glyph5-x" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyph5XBench
        | "textengine-shape-ascii-last-glyph-xadv-first3" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyphXAdvFirst3Bench
        | "textengine-shape-ascii-last-glyph-xadv-last3" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyphXAdvLast3Bench
        | "textengine-shape-ascii-last-glyph-x-first3" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyphXFirst3Bench
        | "textengine-shape-ascii-last-glyph-x-last3" -> Text.FcsTextEngineBench.textEngineShapeAsciiLastGlyphXLast3Bench
        | "textengine-shape-mixed-bidi" -> Text.FcsTextEngineBench.textEngineShapeMixedBidiBench
        | "textengine-mixed-bidi-summary" -> Text.FcsTextEngineBench.textEngineMixedBidiSummaryBench
        | "textengine-mixed-bidi-header" -> Text.FcsTextEngineBench.textEngineMixedBidiHeaderBench
        | "textengine-list-length-probe" -> Text.FcsTextEngineBench.textEngineListLengthProbeBench
        | "textengine-mixed-bidi-run-count-length" -> Text.FcsTextEngineBench.textEngineMixedBidiRunCountLengthProbeBench
        | "textengine-mixed-bidi-run-count-manual" -> Text.FcsTextEngineBench.textEngineMixedBidiRunCountManualProbeBench
        | "textengine-mixed-bidi-total" -> Text.FcsTextEngineBench.textEngineMixedBidiTotalProbeBench
        | "textengine-mixed-bidi-prefix" -> Text.FcsTextEngineBench.textEngineMixedBidiPrefixBench
        | "textengine-mixed-bidi-prefix-at" -> Text.FcsTextEngineBench.textEngineMixedBidiPrefixAtBench
        | "textengine-mixed-bidi-prefix-first4" -> Text.FcsTextEngineBench.textEngineMixedBidiPrefixFirst4Bench
        | "textengine-float-array-max-probe" -> Text.FcsTextEngineBench.textEngineFloatArrayMaxProbeBench
        | "textengine-float-record-probe" -> Text.FcsTextEngineBench.textEngineFloatRecordProbeBench
        | "textengine-positioned-glyph-float-probe" -> Text.FcsTextEngineBench.textEnginePositionedGlyphFloatProbeBench
        | "textengine-float-accum-probe" -> Text.FcsTextEngineBench.textEngineFloatAccumProbeBench
        | "textengine-float-accum-loop-probe" -> Text.FcsTextEngineBench.textEngineFloatAccumLoopProbeBench
        | "textengine-synthetic-prefix-first4" -> Text.FcsTextEngineBench.textEngineSyntheticPrefixFirst4Bench
        | "textengine-mixed-bidi-prefix-first-bad" -> Text.FcsTextEngineBench.textEngineMixedBidiPrefixFirstBadBench
        | "textengine-mixed-bidi-run-detail" -> Text.FcsTextEngineBench.textEngineMixedBidiRunDetailBench
        | "textengine-mixed-bidi-run-detail-after-warm" -> Text.FcsTextEngineBench.textEngineMixedBidiRunDetailAfterWarmBench
        | "textengine-mixed-bidi-run-detail-after-full-warm-clear-shaper" -> Text.FcsTextEngineBench.textEngineMixedBidiRunDetailAfterFullWarmClearShaperBench
        | "textengine-mixed-bidi-clusters" -> Text.FcsTextEngineBench.textEngineMixedBidiClustersBench
        | "textengine-shaper-rtl-clusters" -> Text.FcsTextEngineBench.textEngineShaperRtlClustersBench
        | "textengine-shaper-ltr-mixed-total" -> Text.FcsTextEngineBench.textEngineShaperLtrMixedTotalBench
        | "textengine-shaper-digits-total" -> Text.FcsTextEngineBench.textEngineShaperDigitsTotalBench
        | "textengine-shaper-rtl-mixed-total" -> Text.FcsTextEngineBench.textEngineShaperRtlMixedTotalBench
        | "textengine-shaper-hebrew-ltr-mixed-total" -> Text.FcsTextEngineBench.textEngineShaperHebrewLtrMixedTotalBench
        | "textengine-shaper-space-total" -> Text.FcsTextEngineBench.textEngineShaperSpaceTotalBench
        | "textengine-shaper-hebrew-single-total" -> Text.FcsTextEngineBench.textEngineShaperHebrewSingleTotalBench
        | "textengine-shaper-space-hebrew-total" -> Text.FcsTextEngineBench.textEngineShaperSpaceHebrewTotalBench
        | "textengine-fsharp-constructs-probe" -> Text.FcsTextEngineBench.textEngineFSharpConstructsProbeBench
        | "textengine-shaper-script-probe" -> Text.FcsTextEngineBench.textEngineShaperScriptProbeBench
        | "textengine-shaper-script-scalar-probe" -> Text.FcsTextEngineBench.textEngineShaperScriptScalarProbeBench
        | "textengine-unicode-ccc-probe" -> Text.FcsTextEngineBench.textEngineUnicodeCccProbeBench
        | "textengine-unicode-decomposition-probe" -> Text.FcsTextEngineBench.textEngineUnicodeDecompositionProbeBench
        | "textengine-unicode-public-api-probe" -> Text.FcsTextEngineBench.textEngineUnicodePublicApiProbeBench
        | "textengine-unicode-public-api-group-probe" -> Text.FcsTextEngineBench.textEngineUnicodePublicApiGroupProbeBench
        | "textengine-unicode-public-api-scalar-probe" -> Text.FcsTextEngineBench.textEngineUnicodePublicApiScalarProbeBench
        | "textengine-unicode-mini-conformance" -> Text.FcsTextEngineBench.textEngineUnicodeMiniConformanceBench
        | "textengine-unicode-mini-conformance-failures" -> Text.FcsTextEngineBench.textEngineUnicodeMiniConformanceFailuresBench
        | "textengine-bidi-class-probe" -> Text.FcsTextEngineBench.textEngineBidiClassProbeBench
        | "textengine-bidi-public-helpers-probe" -> Text.FcsTextEngineBench.textEngineBidiPublicHelpersProbeBench
        | "textengine-bidi-mini-conformance" -> Text.FcsTextEngineBench.textEngineBidiMiniConformanceBench
        | "textengine-bidi-mini-conformance-failures" -> Text.FcsTextEngineBench.textEngineBidiMiniConformanceFailuresBench
        | "textengine-bidi-ucd-sample-conformance" -> Text.FcsTextEngineBench.textEngineBidiUcdSampleConformanceBench
        | "textengine-bidi-ucd-sample-conformance-failures" -> Text.FcsTextEngineBench.textEngineBidiUcdSampleConformanceFailuresBench
        | "textengine-string-probe" -> Text.FcsTextEngineBench.textEngineStringProbeBench
        | "textengine-decode-probe" -> Text.FcsTextEngineBench.textEngineDecodeProbeBench
        | "textengine-resolve-levels-probe" -> Text.FcsTextEngineBench.textEngineResolveLevelsProbeBench
        | "textengine-resolve-levels-detail" -> Text.FcsTextEngineBench.textEngineResolveLevelsDetailBench
        | "textengine-neutral-class-detail" -> Text.FcsTextEngineBench.textEngineNeutralClassDetailBench
        | "textengine-mutable-class-field-probe" -> Text.FcsTextEngineBench.textEngineMutableClassFieldProbeBench
        | "textengine-sequence-indices-detail" -> Text.FcsTextEngineBench.textEngineSequenceIndicesDetailBench
        | "textengine-sequence-indices-packed" -> Text.FcsTextEngineBench.textEngineSequenceIndicesPackedBench
        | "textengine-bidi-paragraph-probe" -> Text.FcsTextEngineBench.textEngineBidiParagraphProbeBench
        | "textengine-bidi-raw-probe" -> Text.FcsTextEngineBench.textEngineBidiRawProbeBench
        | "textengine-reorder-line-synthetic" -> Text.FcsTextEngineBench.textEngineReorderLineSyntheticBench
        | "textengine-downto-array-loop-probe" -> Text.FcsTextEngineBench.textEngineDowntoArrayLoopProbeBench
        | "textengine-bidi-visual-runs-probe" -> Text.FcsTextEngineBench.textEngineBidiVisualRunsProbeBench
        | "textengine-visual-runs-packed" -> Text.FcsTextEngineBench.textEngineVisualRunsPackedBench
        | "textengine-visual-run-headers-packed" -> Text.FcsTextEngineBench.textEngineVisualRunHeadersPackedBench
        | "textengine-resolve-core-raw-probe" -> Text.FcsTextEngineBench.textEngineResolveCoreRawProbeBench
        | "textengine-synthetic-visual-runs-headers" -> Text.FcsTextEngineBench.textEngineSyntheticVisualRunsHeadersBench
        | "textengine-visual-run-header-at" -> Text.FcsTextEngineBench.textEngineVisualRunHeaderAtBench
        | "textengine-ascii-cache-scaled-score" -> Text.FcsTextEngineBench.textEngineAsciiCacheScaledScoreBench
        | "textengine-ascii-cache-scaled-total" -> Text.FcsTextEngineBench.textEngineAsciiCacheScaledTotalBench
        | "textengine-ascii-cache-scaled-measured" -> Text.FcsTextEngineBench.textEngineAsciiCacheScaledMeasuredBench
        | "textengine-ascii-cache-scaled-prefix6" -> Text.FcsTextEngineBench.textEngineAsciiCacheScaledPrefix6Bench
        | "bidi-loose-first-codepoints" -> Text.FcsBidiLooseBench.bidiLooseFirstCodepointsBench
        | "bidi-loose-first-classes-packed" -> Text.FcsBidiLooseBench.bidiLooseFirstClassesPackedBench
        | "bidi-loose-first-levels-packed" -> Text.FcsBidiLooseBench.bidiLooseFirstLevelsPackedBench
        | "bidi-loose-first-reorder-packed" -> Text.FcsBidiLooseBench.bidiLooseFirstReorderPackedBench
        | "bidi-loose-first-force-rtl-levels-packed" -> Text.FcsBidiLooseBench.bidiLooseFirstForceRtlLevelsPackedBench
        | "bidi-loose-first-force-rtl-reorder-packed" -> Text.FcsBidiLooseBench.bidiLooseFirstForceRtlReorderPackedBench
        | "bidi-loose-first-levels-checksum" -> Text.FcsBidiLooseBench.bidiLooseFirstLevelsChecksumBench
        | "bidi-loose-first-reorder-checksum" -> Text.FcsBidiLooseBench.bidiLooseFirstReorderChecksumBench
        | "bidi-loose-first-force-rtl-levels-checksum" -> Text.FcsBidiLooseBench.bidiLooseFirstForceRtlLevelsChecksumBench
        | "bidi-loose-first-force-rtl-reorder-checksum" -> Text.FcsBidiLooseBench.bidiLooseFirstForceRtlReorderChecksumBench
        | "bidi-loose-first-result-before-after-forced" -> Text.FcsBidiLooseBench.bidiLooseFirstResultBeforeAfterForcedBench
        | "bidi-loose-first-result-before-after-paragraph" -> Text.FcsBidiLooseBench.bidiLooseFirstResultBeforeAfterParagraphBench
        | "bidi-loose-first-result-before-after-reorder-string" -> Text.FcsBidiLooseBench.bidiLooseFirstResultBeforeAfterReorderStringBench
        | "bidi-loose-resolve-probe" -> Text.FcsBidiLooseBench.bidiLooseResolveProbeBench
        | "bidi-loose-resolve-first-step" -> Text.FcsBidiLooseBench.bidiLooseResolveFirstStepBench
        | "bidi-loose-reorder-string-probe" -> Text.FcsBidiLooseBench.bidiLooseReorderStringProbeBench
        | "bidi-loose-paragraph-probe" -> Text.FcsBidiLooseBench.bidiLooseParagraphProbeBench
        | "bidi-loose-api-probe" -> Text.FcsBidiLooseBench.bidiLooseApiProbeBench
        | "opentype-cmap-format12" -> Text.FcsOpenTypeCoreBench.openTypeCmapFormat12Bench
        | "opentype-cmap-format12-header" -> Text.FcsOpenTypeCoreBench.openTypeCmapFormat12HeaderBench
        | "opentype-cmap-format12-pairs" -> Text.FcsOpenTypeCoreBench.openTypeCmapFormat12PairsProbeBench
        | "opentype-cmap-format12-direct" -> Text.FcsOpenTypeCoreBench.openTypeCmapFormat12DirectProbeBench
        | "opentype-tables-core" -> Text.FcsOpenTypeCoreBench.openTypeTablesCoreBench
        | "opentype-tables-directory" -> Text.FcsOpenTypeCoreBench.openTypeTablesDirectoryProbeBench
        | "opentype-tables-metrics" -> Text.FcsOpenTypeCoreBench.openTypeTablesMetricsProbeBench
        | "opentype-tables-name-os2-post" -> Text.FcsOpenTypeCoreBench.openTypeTablesNameOs2PostProbeBench
        | "opentype-tables-kern-vertical" -> Text.FcsOpenTypeCoreBench.openTypeTablesKernVerticalProbeBench
        | "opentype-float-sentinel-compare" -> Text.FcsOpenTypeCoreBench.openTypeFloatSentinelCompareProbeBench
        | "opentype-direct-path-bbox-packed" -> Text.FcsOpenTypeCoreBench.openTypeDirectPathBBoxPackedProbeBench
        | "opentype-variation-normalize" -> Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeBench
        | "opentype-variation-normalize-details" -> Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeDetailsBench
        | "opentype-variation-normalize-raw-wdth" -> Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeRawWdthBench
        | "opentype-variation-fvar-wdth-raw" -> Text.FcsOpenTypeCoreBench.openTypeVariationFvarWdthRawBench
        | "opentype-variation-fvar-wdth-axis" -> Text.FcsOpenTypeCoreBench.openTypeVariationFvarWdthAxisBench
        | "opentype-variation-normalize-avar-wdth" -> Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeAvarWdthBench
        | "opentype-variation-normalize-full-wdth" -> Text.FcsOpenTypeCoreBench.openTypeVariationNormalizeFullWdthBench
        | "opentype-variation-delta" -> Text.FcsOpenTypeCoreBench.openTypeVariationDeltaBench
        | "opentype-color-tables-color0" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesColor0Bench
        | "opentype-color-tables-color1" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesColor1Bench
        | "opentype-color-tables-layer" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesLayerBench
        | "opentype-color-tables-layer-details" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesLayerDetailsBench
        | "opentype-color-tables-paint" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesPaintBench
        | "opentype-color-tables" -> Text.FcsOpenTypeCoreBench.openTypeColorTablesBench
        | "opentype-woff-decode" -> Text.FcsOpenTypeCoreBench.openTypeWoffDecodeBench
        | "opentype-simple-path-first-command-packed" -> Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandPackedProbeBench
        | "opentype-simple-path-first-command-compare" -> Text.FcsOpenTypeCoreBench.openTypeSimplePathFirstCommandCompareProbeBench
        | "opentype-glyf-outline-simple" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleProbeBench
        | "opentype-glyf-outline-simple-parsed-bbox" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxProbeBench
        | "opentype-glyf-outline-simple-parsed-bbox-outline" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimpleParsedBBoxOutlineProbeBench
        | "opentype-glyf-outline-simple-path" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathProbeBench
        | "opentype-glyf-outline-simple-path-bbox" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxProbeBench
        | "opentype-glyf-outline-simple-path-bbox-packed" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineSimplePathBBoxPackedProbeBench
        | "opentype-glyf-outline-compound" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineCompoundProbeBench
        | "opentype-glyf-outline-compound-path" -> Text.FcsOpenTypeCoreBench.openTypeGlyfOutlineCompoundPathProbeBench
        | "opentype-font-load-tiny-truetype" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadTinyTrueTypeBench
        | "opentype-font-load-tiny-header" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadTinyHeaderProbeBench
        | "opentype-font-load-sfnt-core-tiny-header" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderBench
        | "opentype-font-load-sfnt-core-tiny-truetype" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyTrueTypeBench
        | "opentype-cff-charstring-stack" -> Text.FcsOpenTypeCharStringBench.openTypeCffCharStringStackBench
        | "opentype-cff2-region-scalar-probe" -> Text.FcsOpenTypeCharStringBench.openTypeCff2RegionScalarProbeBench
        | "opentype-cff2-blend-path-length" -> Text.FcsOpenTypeCharStringBench.openTypeCff2BlendPathLengthBench
        | "opentype-cff2-blend-first-move-x" -> Text.FcsOpenTypeCharStringBench.openTypeCff2BlendFirstMoveXBench
        | "opentype-cff2-blend-first-move-y" -> Text.FcsOpenTypeCharStringBench.openTypeCff2BlendFirstMoveYBench
        | "opentype-cff2-blend-stack" -> Text.FcsOpenTypeCharStringBench.openTypeCff2BlendStackBench
        | "opentype-full-smoke" -> Text.FcsOpenTypeCharStringBench.openTypeFullSmokeBench
        | "opentype-smoke-core-a" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreABench
        | "opentype-smoke-core-a1" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreA1Bench
        | "opentype-smoke-core-a2" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreA2Bench
        | "opentype-smoke-core-a3" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreA3Bench
        | "opentype-smoke-core-b" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreBBench
        | "opentype-smoke-core-c" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreCBench
        | "opentype-smoke-core-d" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreDBench
        | "opentype-smoke-core-e" -> Text.FcsOpenTypeCharStringBench.openTypeSmokeCoreEBench
        | "opentype-tiny-font-directory-pack" -> Text.FcsOpenTypeCoreBench.openTypeTinyFontDirectoryPackBench
        | "opentype-simple-glyph-bytes-length" -> Text.FcsOpenTypeCoreBench.openTypeSimpleGlyphBytesLengthBench
        | "opentype-tiny-font-data-length" -> Text.FcsOpenTypeCoreBench.openTypeTinyFontDataLengthBench
        | "opentype-tiny-font-byte-at" -> Text.FcsOpenTypeCoreBench.openTypeTinyFontByteAtBench
        | "opentype-font-load-sfnt-core-tiny-header-pack" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyHeaderPackBench
        | "opentype-font-load-sfnt-core-tiny-field" -> Text.FcsOpenTypeCoreBench.openTypeFontLoadSfntCoreTinyFieldBench
        | "opentype-binary-reader" -> Text.FcsOpenTypeCoreBench.openTypeBinaryReaderBench
        | "opentype-byte-array-index-sum" -> Text.FcsOpenTypeCoreBench.openTypeByteArrayIndexSumBench
        | "opentype-byte-array-u16" -> Text.FcsOpenTypeCoreBench.openTypeByteArrayU16Bench
        | "opentype-binary-reader-u16-only" -> Text.FcsOpenTypeCoreBench.openTypeBinaryReaderU16OnlyBench
        | "opentype-binary-reader-dynamic-u16-only" -> Text.FcsOpenTypeCoreBench.openTypeBinaryReaderDynamicU16OnlyBench
        | "opentype-binary-reader-tag-only" -> Text.FcsOpenTypeCoreBench.openTypeBinaryReaderTagOnlyBench
        | "html-textlayout" -> Browser.FcsHtmlTextLayoutBench.htmlTextLayoutBench
        | "html-dom-shape" -> Browser.FcsHtmlTextLayoutBench.htmlDomShapeBench
        | "html-textsegments" -> Browser.FcsHtmlTextLayoutBench.htmlTextSegmentsBench
        | "html-textsegments-ordered" -> Browser.FcsHtmlTextLayoutBench.htmlTextSegmentsOrderedBench
        | "html-textsegment-newline-bits" -> Browser.FcsHtmlTextLayoutBench.htmlTextSegmentNewlineBitsBench
        | "html-measuredsegments" -> Browser.FcsHtmlTextLayoutBench.htmlMeasuredSegmentsBench
        | "html-measuredsegment-newline-bits" -> Browser.FcsHtmlTextLayoutBench.htmlMeasuredSegmentNewlineBitsBench
        | "html-lines" -> Browser.FcsHtmlTextLayoutBench.htmlLinesBench
        | "html-line-count" -> Browser.FcsHtmlTextLayoutBench.htmlLineCountBench
        | "html-line-metrics" -> Browser.FcsHtmlTextLayoutBench.htmlLineMetricsBench
        | "html-line-words" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordsBench
        | "html-line-widths" -> Browser.FcsHtmlTextLayoutBench.htmlLineWidthsBench
        | "html-line-heights" -> Browser.FcsHtmlTextLayoutBench.htmlLineHeightsBench
        | "html-line-heights-weighted" -> Browser.FcsHtmlTextLayoutBench.htmlLineHeightsWeightedBench
        | "html-line-height-code" -> Browser.FcsHtmlTextLayoutBench.htmlLineHeightCodeBench
        | "html-line-word-count-code" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordCountCodeBench
        | "html-line-width-code" -> Browser.FcsHtmlTextLayoutBench.htmlLineWidthCodeBench
        | "html-line-ys" -> Browser.FcsHtmlTextLayoutBench.htmlLineYsBench
        | "html-line-word-positions" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordPositionsBench
        | "html-line2-details" -> Browser.FcsHtmlTextLayoutBench.htmlLine2DetailsBench
        | "html-line-word-positions-weighted" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordPositionsWeightedBench
        | "html-line-word-positions-weighted2" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordPositionsWeighted2Bench
        | "html-line-word-counts" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordCountsBench
        | "html-line-word-texts" -> Browser.FcsHtmlTextLayoutBench.htmlLineWordTextsBench
        | "html-layout" -> Browser.FcsHtmlLayoutBench.htmlLayoutBench
        | "set-constructor" -> Browser.FcsSetConstructorBench.setConstructorBench
        | "environment-default" -> Browser.FcsSetConstructorBench.environmentDefaultBench
        | "option-isnone" -> Browser.FcsSetConstructorBench.optionIsNoneBench
        | "option-isnone-chain" -> Browser.FcsSetConstructorBench.optionIsNoneBooleanChainBench
        | "option-isnone-qualified-tuple" -> Browser.FcsSetConstructorBench.optionIsNoneQualifiedTupleBench
        | "char-upper-lower" -> Browser.FcsSetConstructorBench.charUpperLowerBench
        | "string-join" -> Browser.FcsSetConstructorBench.stringJoinBench
        | "option-value-length" -> Browser.FcsSetConstructorBench.optionValueLengthBench
        | "float-array-option-slice" -> Browser.FcsSetConstructorBench.floatArrayOptionSliceBench
        | "regex-replace" -> Browser.FcsSetConstructorBench.regexReplaceBench
        | "nested-generic-record-field-chain" -> Browser.FcsSetConstructorBench.nestedGenericRecordFieldChainBench
        | "list-append-option-to-list" -> Browser.FcsSetConstructorBench.listAppendOptionToListBench
        | "option-bind-map-tryfind" -> Browser.FcsSetConstructorBench.optionBindMapTryFindBench
        | "box-option-cast" -> Browser.FcsSetConstructorBench.boxOptionCastBench
        | "map-change-update-remove" -> Browser.FcsSetConstructorBench.mapChangeUpdateRemoveBench
        | "list-concat" -> Browser.FcsSetConstructorBench.listConcatBench
        | "map-contains-key" -> Browser.FcsSetConstructorBench.mapContainsKeyBench
        | "defaultof" -> Browser.FcsSetConstructorBench.defaultOfBench
        | "floor-float" -> Browser.FcsSetConstructorBench.floorFloatBench
        | "list-fold" -> Browser.FcsSetConstructorBench.listFoldBench
        | "map-fold" -> Browser.FcsSetConstructorBench.mapFoldBench
        | "option-predicate-unqualified" -> Browser.FcsSetConstructorBench.optionPredicateUnqualifiedBench
        | "list-iteri" -> Browser.FcsSetConstructorBench.listIteriBench
        | "list-map2" -> Browser.FcsSetConstructorBench.listMap2Bench
        | "collection-minmaxby" -> Browser.FcsSetConstructorBench.collectionMinMaxByBench
        | "option-orelsewith-lazy" -> Browser.FcsSetConstructorBench.optionOrElseWithLazyBench
        | "input-pos-record-inference" -> Browser.FcsSetConstructorBench.inputPosRecordInferenceBench
        | "collection-sortwith" -> Browser.FcsSetConstructorBench.collectionSortWithBench
        | "collection-sumby" -> Browser.FcsSetConstructorBench.collectionSumByBench
        | "local-rec-function-value-sumby" -> Browser.FcsSetConstructorBench.localRecFunctionValueSumByBench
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

let private benchmarkFcsParserEntrySources inputs entryName fixtureName iterations =
    let fixture = parserFixtureByName fixtureName
    let inputBytes = System.Text.Encoding.UTF8.GetByteCount fixture
    let parseTree = parseWithFcsMany inputs
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let lowerMs = sw.ElapsedMilliseconds
    let jit = Js.Program.ensureJitInitialized()
    let backend = X64Backend() :> IBackend
    let compileSw = System.Diagnostics.Stopwatch.StartNew()
    let addr, wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContract optimizationContract backend jit hl.Main, wholeProgram)
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    compileSw.Stop()
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let checksum = Js.Compile.Compile.runWithHeapNamed "fcs-parser-entry-benchmark" func
    runSw.Stop()
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    let mbPerSec =
        runsPerSec * float inputBytes / (1024.0 * 1024.0)
    printfn
        "fcs-parser-entry-benchmark fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d inputBytes=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f mbPerSec=%.3f checksum=%d"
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

let private benchmarkFcsParserEntry input entryName fixtureName iterations =
    benchmarkFcsParserEntrySources [input] entryName fixtureName iterations

let private benchmarkFcsLayoutEntrySources inputs entryName iterations =
    let parseTree = parseWithFcsMany inputs
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ intLit (int64 iterations) ]
    let lowerMs = sw.ElapsedMilliseconds
    let jit = Js.Program.ensureJitInitialized()
    let backend = X64Backend() :> IBackend
    let compileSw = System.Diagnostics.Stopwatch.StartNew()
    let addr, wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            Js.Compile.Compile.compileIRToMachineCodeWithOptimizationContract optimizationContract backend jit hl.Main, wholeProgram)
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    compileSw.Stop()
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let checksum = Js.Compile.Compile.runWithHeapNamed "fcs-layout-entry-benchmark" func
    runSw.Stop()
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    printfn
        "fcs-layout-entry-benchmark inputs=%s entry=%s wholeProgram=%b iterations=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f checksum=%d"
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

let private diagnoseFcsParserEntrySources inputs entryName fixtureName iterations =
    let fixture = parserFixtureByName fixtureName
    let parseTree = parseWithFcsMany inputs
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, cpsMetrics, linear, low), wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let cpsMetrics = CpsOptimize.measureProgram cps
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, cpsMetrics, linear, low), wholeProgram)
    let linearBuiltins, linearCalls = countLinearBuiltinsAndCalls linear
    let lowBuiltins, lowCalls = countLowBuiltinsAndCalls low
    printfn
        "fcs-parser-entry-diagnostics fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d cpsNodes=%d cpsConts=%d linearNodes=%d lowNodes=%d functions=%d"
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
    0

let private dumpLinearFcsParserEntrySources inputs entryName fixtureName iterations filter =
    let fixture = parserFixtureByName fixtureName
    let parseTree = parseWithFcsMany inputs
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, linear), wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            (cfg, cps, linear), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fcs-parser-entry-linear-dump fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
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
            printfn "%A" f.Body
    if labelContains "main" then
        printfn "linear-main"
        printfn "%A" linear.Main
    0

let private dumpLowFcsParserEntrySources inputs entryName fixtureName iterations filter =
    let fixture = parserFixtureByName fixtureName
    let parseTree = parseWithFcsMany inputs
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ stringLit fixture
              intLit (int64 fixture.Length)
              intLit (int64 iterations) ]
    let (cfg, cps, linear, low), wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, linear, low), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fcs-parser-entry-low-dump fixture=%s inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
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
                f.Params
                f.ThisParam
                f.EnvParam
                f.DirectCallAbi
            printfn "%A" f.Body
    if labelContains "main" then
        printfn "low-main"
        printfn "%A" low.Main
    0

let private dumpLowFcsLayoutEntrySources inputs entryName iterations filter =
    let parseTree = parseWithFcsMany inputs
    let hl =
        buildHighLangEntry
            parseTree
            entryName
            [ intLit (int64 iterations) ]
    let (cfg, cps, linear, low), wholeProgram =
        withFcsWholeProgramGate (fun wholeProgram ->
            let optimizationContract = fcsOptimizationContract wholeProgram
            let cfg = Pipeline.compileToCfg hl
            let cps = Pipeline.compileCfg cfg
            let linear = Linearity.linearizeProgramWithOptimizationContract optimizationContract cps
            let low = LowerToLowIR.lowerProgramWithOptimizationContract optimizationContract linear true false
            (cfg, cps, linear, low), wholeProgram)
    let labelContains (label: string) =
        String.IsNullOrWhiteSpace filter
        || label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
    printfn
        "fcs-layout-entry-low-dump inputs=%s entry=%s wholeProgram=%b iterations=%d filter=%s functions=%d"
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
                f.Params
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
    let parseTree = parseWithFcs input
    let hl, _, _ = buildHighLang parseTree
    let lowerMs = sw.ElapsedMilliseconds
    let cfg = Pipeline.compileToCfg hl
    let cfgMs = sw.ElapsedMilliseconds - lowerMs
    printfn "fcs-benchmark input=%s lowerMs=%d cfgMs=%d mode=render" input lowerMs cfgMs
    Js.Program.ensureJitInitialized() |> ignore
    benchmarkPipelineFromCfg "fcs-render" (Js.Compile.Compile.getBuiltinRegistry()) false false iterations cfg |> ignore
    0

let private benchmarkFcsRuntime input iterations =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let parseTree = parseWithFcs input
    let hl, displayBase, displayBytes = buildHighLang parseTree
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
    Js.Compile.Compile.runWithHeapNamed "fcs-runtime-warmup" func |> ignore
    let runSw = System.Diagnostics.Stopwatch.StartNew()
    let mutable checksum = 0L
    for _ in 1 .. iterations do
        let result = Js.Compile.Compile.runWithHeapNamed "fcs-runtime-benchmark" func
        let displayChecksum = readDisplayChecksum()
        checksum <- checksum + if displayChecksum <> 0L then displayChecksum else result
    runSw.Stop()
    let runsPerSec =
        if runSw.Elapsed.TotalSeconds <= 0.0 then 0.0
        else float iterations / runSw.Elapsed.TotalSeconds
    printfn
        "fcs-runtime-benchmark input=%s iterations=%d lowerMs=%d compileMs=%.3f elapsedMs=%.3f runsPerSec=%.2f checksum=%d"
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
    let backend = X64Backend() :> IBackend
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit m.Main
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    Js.Compile.Compile.runWithHeapNamed label func

let private compileDomHiddenSlotGetterMethod jit builtinName slot =
    let thisIdent = Js.IR.Ident.gen "thisObj"
    let builtin : Js.Runtime.Builtins.Builtin = {
        Name = builtinName
        Parameters = ["thisObj"]
        Body = hiddenSlotGet (HL.Var thisIdent) slot
        Mode = Some Js.QuoteLang.Compile.LowLevelNoGc
    }
    let builtinAddr = Js.Compile.Compile.compileBuiltinNative jit builtin 1
    let adapterAddr = Js.Compile.Compile.compileJsMethodBuiltinAdapter0 jit builtinAddr
    int64 (Js.Compile.BridgeClass.createFunction adapterAddr)

let private compileDomMethod1 jit builtinName body =
    let builtin : Js.Runtime.Builtins.Builtin = {
        Name = builtinName
        Parameters = ["thisObj"; "arg0"]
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
        Parameters = ["thisObj"]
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
        (call "hidden_slot_set" [HL.Var thisIdent; intLit slot; HL.Var valueIdent])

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
                call "load_global_this" [],
                HL.Return [call "obj_get_by_val" [HL.Var globalId; stringLit name]])
    }
    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit m.Main
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(addr)
    Js.Compile.Compile.runWithHeapNamed (sprintf "fcs-renderer-read-global:%s" name) func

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
        "fcs_dom_get_layout_width"
        DomSchema.DomNode.widthSlot
    install
        DomSchema.DomNode.getLayoutHeight
        "fcs_dom_get_layout_height"
        DomSchema.DomNode.heightSlot
    install
        DomSchema.DomNode.getInputDispatchCount
        "fcs_dom_get_input_dispatch_count"
        DomSchema.DomNode.inputDispatchCountSlot
    install
        DomSchema.DomNode.getFetchDispatchCount
        "fcs_dom_get_fetch_dispatch_count"
        DomSchema.DomNode.fetchDispatchCountSlot

let private hiddenSet obj slot value =
    call "hidden_slot_set" [obj; intLit slot; value]

let private hiddenGet obj slot =
    hiddenSlotGet obj slot

let private objectGet obj name =
    call "obj_get_by_val" [obj; stringLit name]

let private objectSet obj name value =
    call "obj_set_by_val" [obj; stringLit name; value]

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
    eq (call "str_eq" [left; right]) jsTrueLit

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
        "fcs_dom_class_name_set"
        (seqEffects
            [ hiddenSet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot (HL.Var valueIdent) ]
            (markNodeAndParentDirtyIR (HL.Var thisIdent) (HL.Var valueIdent)))

let private compileClassListAddMethod jit =
    let thisIdent = generatedIdent "thisObj"
    let tokenIdent = generatedIdent "arg0"
    compileDomMethod1
        jit
        "fcs_dom_class_list_add"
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
        "fcs_dom_class_list_remove"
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
        "fcs_dom_class_list_contains"
        (HL.Let(
            [currentIdent],
            hiddenGet (HL.Var thisIdent) DomSchema.DomNode.classNameSlot,
            call "str_eq" [HL.Var currentIdent; HL.Var tokenIdent]))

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
        "fcs_dom_class_list_toggle"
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
                    HL.Call(HL.Var findPrev, [HL.Var currentNext]))))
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
                        HL.Call(HL.Var findPrev, [HL.Var firstChild])),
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
                HL.LetRec([findPrev, [current], None, findPrevBody], unlink))))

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
    compileDomMethod1 jit "fcs_dom_remove_child" body

let private compileAppendChildMethod jit (types: TypeShapes) =
    let record, kindField, widthField, heightField = domRecordAndFields types
    let _, elementCase = domElementCase types
    let _, textCase = domTextCase types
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
            seqEffects
                [ hiddenSet (HL.Var child) (DomSchema.unionProjectionTagSlot record.Name kindField.Name) (intLit (smi textCase.Tag))
                  hiddenSet
                      (HL.Var child)
                      (DomSchema.unionProjectionFieldSlot record.Name kindField.Name textCase.Name 0)
                      (HL.Var text) ]
                (intLit 0L),
            seqEffects
                [ hiddenSet (HL.Var child) (DomSchema.unionProjectionTagSlot record.Name kindField.Name) (intLit (smi elementCase.Tag))
                  hiddenSet
                      (HL.Var child)
                      (DomSchema.unionProjectionFieldSlot record.Name kindField.Name elementCase.Name 0)
                      (HL.Var tagName) ]
                (intLit 0L))
    let effects =
        [ linkChild
          hiddenSet (HL.Var parent) DomSchema.DomNode.lastChildSlot (HL.Var child)
          hiddenSet (HL.Var parent) DomSchema.DomNode.dirtySlot (intLit (smi 1L))
          hiddenSet (HL.Var child) DomSchema.DomNode.parentSlot (HL.Var parent)
          hiddenSet (HL.Var child) DomSchema.DomNode.firstChildSlot jsNullLit
          hiddenSet (HL.Var child) DomSchema.DomNode.lastChildSlot jsNullLit
          hiddenSet (HL.Var child) DomSchema.DomNode.nextSiblingSlot jsNullLit
          initKind
          hiddenSet (HL.Var child) DomSchema.DomNode.xSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.ySlot (intLit (smi 0L))
          hiddenSet (HL.Var child) widthField.Slot (intLit (smi 0L))
          hiddenSet (HL.Var child) heightField.Slot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.styleWidthSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.styleHeightSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.styleRSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.styleGSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.styleBSlot (intLit (smi 0L))
          hiddenSet (HL.Var child) DomSchema.DomNode.dirtySlot (intLit (smi 1L)) ]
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
    compileDomMethod1 jit "fcs_dom_append_child" body

let private installDocumentWorldMethods jit (types: TypeShapes) bodyBits childBitsOpt =
    let installMethod targetBits name methodBits =
        Js.Runtime.ObjectDef.defineProperty
            targetBits
            {
                Name = name
                Value = methodBits
                Flags = Js.Runtime.ObjectDef.PropertyFlags.method_
            }

    installMethod
        bodyBits
        DomSchema.DomNode.appendChild
        (compileAppendChildMethod jit types)
    installMethod
        bodyBits
        DomSchema.DomNode.removeChild
        (compileRemoveChildMethod jit)
    installMethod
        bodyBits
        DomSchema.DomNode.getFirstChild
        (compileDomHiddenSlotGetterMethod jit "fcs_dom_get_first_child" DomSchema.DomNode.firstChildSlot)
    installDomApiMethods jit bodyBits

    match childBitsOpt with
    | Some childBits ->
        installMethod
            childBits
            DomSchema.DomNode.getTextContent
            (compileDomHiddenSlotGetterMethod jit "fcs_dom_get_text_content" DomSchema.DomNode.textSlot)
        installDomApiMethods jit childBits
    | None -> ()

type DocumentWorldSurface = {
    WindowPrototype: int64
    DocumentPrototype: int64
    NodePrototype: int64
    ElementPrototype: int64
    TextPrototype: int64
}

let private installDocumentWorldPrototypeSurface jit (types: TypeShapes) =
    let pendingScriptSlot =
        domNodeSlot types DomSchema.DomNode.pendingScriptField DomSchema.DomNode.pendingScriptSlot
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
        (compileAppendChildMethod jit types)
    method
        nodeProto
        DomSchema.DomNode.removeChild
        (compileRemoveChildMethod jit)
    method
        nodeProto
        DomSchema.DomNode.getFirstChild
        (compileDomHiddenSlotGetterMethod jit "fcs_dom_get_first_child" DomSchema.DomNode.firstChildSlot)
    method
        nodeProto
        DomSchema.DomNode.getTextContent
        (compileDomHiddenSlotGetterMethod jit "fcs_dom_get_text_content" DomSchema.DomNode.textSlot)
    method
        nodeProto
        DomSchema.DomNode.getPendingScriptSource
        (compileDomHiddenSlotGetterMethod jit "fcs_dom_get_pending_script_source" pendingScriptSlot)
    method
        nodeProto
        DomSchema.DomNode.setPendingScriptSource
        (compileDomHiddenSlotSetterMethod jit "fcs_dom_set_pending_script_source" pendingScriptSlot)
    installDomApiMethods jit nodeProto

    accessor
        nodeProto
        DomSchema.DomNode.firstChild
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_first_child_get" DomSchema.DomNode.firstChildSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.lastChild
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_last_child_get" DomSchema.DomNode.lastChildSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.nextSibling
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_next_sibling_get" DomSchema.DomNode.nextSiblingSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.parentNode
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_parent_node_get" DomSchema.DomNode.parentSlot))
        None
    accessor
        nodeProto
        DomSchema.DomNode.textContent
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_text_content_get" DomSchema.DomNode.textSlot))
        (Some (compileDomHiddenSlotSetterMethod jit "fcs_dom_text_content_set" DomSchema.DomNode.textSlot))
    accessor
        nodeProto
        DomSchema.DomNode.className
        (Some (compileDomHiddenSlotGetterMethod jit "fcs_dom_class_name_get" DomSchema.DomNode.classNameSlot))
        (Some (compileClassNameSetterMethod jit))
    accessor
        elementProto
        DomSchema.DomNode.style
        (Some (compileDomThisGetterMethod jit "fcs_dom_style_get"))
        None
    accessor
        elementProto
        DomSchema.DomNode.classList
        (Some (compileDomThisGetterMethod jit "fcs_dom_class_list_get"))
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

let private initDocumentBodyIR (types: TypeShapes) =
    let record, kindField, widthField, heightField = domRecordAndFields types
    let _, elementCase = domElementCase types
    let pendingScriptSlot =
        domNodeSlot types DomSchema.DomNode.pendingScriptField DomSchema.DomNode.pendingScriptSlot
    let rootId = sourceIdent "__document_body"
    let globalId = sourceIdent "__document_global"
    let stores =
        [ hiddenSet
              (HL.Var rootId)
              (DomSchema.unionProjectionTagSlot record.Name kindField.Name)
              (intLit (smi elementCase.Tag))
          hiddenSet
              (HL.Var rootId)
              (DomSchema.unionProjectionFieldSlot record.Name kindField.Name elementCase.Name 0)
              (stringLit "body")
          hiddenSet (HL.Var rootId) DomSchema.DomNode.parentSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.firstChildSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.lastChildSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.nextSiblingSlot jsNullLit
          hiddenSet (HL.Var rootId) DomSchema.DomNode.textSlot (stringLit "")
          hiddenSet (HL.Var rootId) DomSchema.DomNode.classNameSlot (stringLit "")
          hiddenSet (HL.Var rootId) DomSchema.DomNode.xSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.ySlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) widthField.Slot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) heightField.Slot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.styleWidthSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.styleHeightSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.styleRSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.styleGSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.styleBSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inlineStyleWidthSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inlineStyleHeightSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inlineStyleRSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inlineStyleGSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inlineStyleBSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.dirtySlot (intLit (smi 1L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.pendingInputSlot (intLit (smi 1L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.pendingFetchSlot (intLit (smi 1L))
          hiddenSet (HL.Var rootId) pendingScriptSlot (stringLit "")
          hiddenSet (HL.Var rootId) DomSchema.DomNode.inputDispatchCountSlot (intLit (smi 0L))
          hiddenSet (HL.Var rootId) DomSchema.DomNode.fetchDispatchCountSlot (intLit (smi 0L)) ]
    HL.Let(
        [globalId],
        call "load_global_this" [],
        HL.Let(
            [rootId],
            call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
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
            call "load_global_this" [],
            HL.Let(
                [rootId],
                call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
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
            call "load_global_this" [],
            HL.Let(
                [rootId],
                call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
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

let private lowerDocumentWorld parseTree =
    let rawBindings = collectModuleBindings parseTree |> List.map parseTopLevelBinding
    let typeShapes =
        timeFcsEntryPhase "document-world collect-type-shapes" (fun () -> collectTypeShapes parseTree)
    let rawBindings = rawBindings |> List.map (qualifyBindingTypeNames typeShapes)
    let mutable constants = sourceTopLevelConstants rawBindings
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let nameAliases = topLevelAliasesForBinding rawBindings binding
        let values =
            bindingParamValuesWithBody typeShapes binding []
            |> Map.map (fun p existing ->
                let shape =
                    if binding.SimpleName = "layout" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "documentTick" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "drainHooks" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "parseDocument" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "applyElementStyle" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "applyStyles" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.SimpleName = "layoutChildren" && p = "node" then RecordValue DomSchema.DomNode.typeName
                    else existing
                shape)
        let env = {
            Constants = lowerEnvConstants typeShapes constants
            TopValues = Map.empty
            Locals = Set.ofList binding.Params
            Values = values
            FunctionParamShapes = Map.empty
            NameAliases = nameAliases
            Types = typeShapes
            ModulePath = binding.ModulePath
            OpenedModules = binding.OpenedModules
        }
        let body =
            (tryLowerParserHelperBody env binding
             |> Option.map _.Expr
             |> Option.defaultWith (fun () -> lowerExpr env binding.Body))
            |> optimizeFcsLoweredHighLang
        match binding.IsFunction, binding.IsMutable, binding.Params, isConstantExpr body with
        | false, false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | _ ->
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    let layoutName = resolveEntryBindingName rawBindings "layout"
    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = layoutName)) then
        failwith "Document-world smoke requires a top-level layout function"
    let entryName =
        let documentTickName = resolveEntryBindingName rawBindings "documentTick"
        if functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = documentTickName) then
            documentTickName
        else
            layoutName

    let rootId = sourceIdent "__document_layout_root"
    let globalId = sourceIdent "__document_layout_global"
    let main =
        HL.LetRec(
            functions |> Seq.toList,
            HL.Let(
                [globalId],
                call "load_global_this" [],
                HL.Let(
                    [rootId],
                    call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
                    HL.Return [HL.Call(HL.Var(sourceIdent entryName), [HL.Var rootId])])))
    let displayBase =
        constants
        |> Map.tryFind "displayBase"
        |> Option.defaultValue 0x560000000000L
    let displayBytes =
        constants
        |> Map.tryFind "displayBytes"
        |> Option.defaultValue 65536L
    HighLangOptimize.optimizeModule { Main = main }, typeShapes, displayBase, displayBytes

let private benchmarkDocumentWorld input iterations =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let parseTree = parseWithFcs input
    let hl, _, _, _ = lowerDocumentWorld parseTree
    let lowerMs = sw.ElapsedMilliseconds
    // Document-world code uses JS heap builtins; initialize the runtime enough
    // for codegen to see the same builtin registry as runtime compiles.
    Js.Program.ensureJitInitialized() |> ignore
    let cfg = Pipeline.compileToCfg hl
    let cfgMs = sw.ElapsedMilliseconds - lowerMs
    printfn "fcs-benchmark input=%s lowerMs=%d cfgMs=%d mode=document-world" input lowerMs cfgMs
    benchmarkPipelineFromCfg "document-world" (Js.Compile.Compile.getBuiltinRegistry()) true false iterations cfg |> ignore
    0

let private runDocumentWorldSmoke input outputSvg =
    let parseTree = parseWithFcs input
    let hl, typeShapes, displayBase, displayBytes = lowerDocumentWorld parseTree
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit typeShapes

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
        runHighLangMain jit "document-world-body-init" (initDocumentBodyIR typeShapes)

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
        if opCount > 0 then readRects displayPtr opCount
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
    let parseTree = parseWithFcs input
    let hl, typeShapes, displayBase, displayBytes = lowerDocumentWorld parseTree
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit typeShapes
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
        runHighLangMain jit "document-world-trace-body-init" (initDocumentBodyIR typeShapes)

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
        if opCount > 0 then readRects displayPtr opCount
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
    let parseTree = parseWithFcs input
    let hl, typeShapes, displayBase, displayBytes = lowerDocumentWorld parseTree
    let displayPtr = allocFixed displayBase displayBytes
    writeZeroes displayPtr (int displayBytes)

    let jit = Js.Program.ensureJitInitialized()
    let jsOne = smi 1L
    let surface = installDocumentWorldPrototypeSurface jit typeShapes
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
        runHighLangMain jit "document-world-css-trace-body-init" (initDocumentBodyIR typeShapes)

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
        domNodeSlot typeShapes DomSchema.DomNode.pendingScriptField DomSchema.DomNode.pendingScriptSlot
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
        if opCount > 0 then readRects displayPtr opCount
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
    let parseTree = parseWithFcs input
    let hl = buildSharedDomApiHighLang parseTree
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
                        call "load_global_this" [],
                        HL.Let(
                            [rootId],
                            call "obj_get_by_val" [HL.Var globalId; stringLit DomSchema.Globals.domRoot],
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
    let optimizationContract = fcsOptimizationContract false
    requirePinnedContract
        (optimizationContract.IsSharedRecordType DomSchema.DomNode.typeName)
        "DomNode must stay a shared DOM/F# record"
    requirePinnedContract
        (not (optimizationContract.IsSharedRecordType "ParserState"))
        "ordinary parser records must not be pinned as shared DOM records"

    DomSchema.SharedContract.sharedGlobalNames
    |> Set.iter (fun name ->
        requirePinnedContract
            (optimizationContract.IsSharedGlobalName name)
            (sprintf "shared global '%s' must be recognized" name))

    requirePinnedContract
        (not (optimizationContract.IsSharedGlobalName "__privateParserScratch"))
        "private scratch globals must not be pinned by default"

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
        "pinned-contracts=ok sharedRecords=%d sharedGlobals=%d builtinSamples=%d"
        DomSchema.SharedContract.sharedRecordTypes.Count
        DomSchema.SharedContract.sharedGlobalNames.Count
        builtinSamples.Length
    0

let private requireFcsSignedness condition message =
    if not condition then
        failwithf "fcs signedness check failed: %s" message

let private requireFcsOp expected expr message =
    match expr with
    | HL.Op(actual, _) ->
        requireFcsSignedness (actual = expected) (sprintf "%s: expected %A, got %A" message expected actual)
    | other ->
        requireFcsSignedness false (sprintf "%s: expected op %A, got %A" message expected other)

let private checkFcsSignedness () =
    let signedValue n = { Expr = intLit n; Shape = signedInt32Shape }
    let unsignedValue n = { Expr = intLit n; Shape = unsignedInt32Shape }
    let signedA = signedValue -1L
    let signedB = signedValue 2L
    let unsignedA = unsignedValue 0xFFFFFFFFL
    let unsignedB = unsignedValue 2L

    requireFcsOp (ICmp(W32, Lt)) (numericCompare (ICmp(W64, Lt)) 0L [signedA; signedB]).Expr "signed comparison"
    requireFcsOp (ICmpU(W32, Lt)) (numericCompare (ICmp(W64, Lt)) 0L [unsignedA; unsignedB]).Expr "unsigned comparison"
    requireFcsOp (IDivU W32) (numericBinary (IDiv W64) 3L [unsignedA; unsignedB]).Expr "unsigned division"
    requireFcsOp (IRemU W32) (numericBinary (IRem W64) 4L [unsignedA; unsignedB]).Expr "unsigned remainder"
    requireFcsSignedness
        (numericIntConstraintShape [UnknownValue; signedInt64Shape] = signedInt64Shape)
        "unknown local numeric param with int64 operand must infer signed int64"
    requireFcsSignedness
        (numericIntConstraintShape [UnknownValue; unsignedInt64Shape] = unsignedInt64Shape)
        "unknown local numeric param with uint64 operand must infer unsigned int64"
    requireFcsSignedness
        (opWithIntShape unsignedInt32Shape (IShr W64) = IShrU W32)
        "unsigned right shift must lower to logical shift"
    requireFcsSignedness
        (opWithIntShape signedInt32Shape (IShr W64) = IShr W32)
        "signed right shift must lower to arithmetic shift"

    match coerceIntExpr W64 signedA.Expr signedA.Shape with
    | HL.Op(IShr W64, [HL.Op(IShl W64, [_; HL.Lit(HL.LInt 32L)]); HL.Lit(HL.LInt 32L)]) -> ()
    | other -> failwithf "fcs signedness check failed: signed int32 widening used %A" other

    match coerceIntExpr W64 unsignedA.Expr unsignedA.Shape with
    | HL.Op(IAnd W64, [_; HL.Lit(HL.LInt 0xFFFFFFFFL)]) -> ()
    | other -> failwithf "fcs signedness check failed: unsigned int32 widening used %A" other

    let rawRecord = {
        Name = "__FcsSignednessPrivateRecord"
        Fields = []
    }
    let uintField = {
        Name = "Bits"
        TypeName = "uint32"
        TypeArgs = []
        Slot = 0L
        IsMutable = true
    }
    let intField = {
        uintField with
            Name = "SignedBits"
            TypeName = "int32"
    }
    requireFcsSignedness (compactRecordFieldStoresRaw rawRecord uintField) "compact uint32 fields must use raw storage"
    requireFcsSignedness (not (compactRecordFieldStoresRaw rawRecord intField)) "compact int32 fields must keep signed Smi storage"
    match recordFieldStoredValue rawRecord uintField unsignedA with
    | HL.Op(IAnd W64, [_; HL.Lit(HL.LInt 0xFFFFFFFFL)]) -> ()
    | other -> failwithf "fcs signedness check failed: compact uint32 stored as %A" other

    let displayBaseLiteral = 0x560000000000L
    let displayBaseValue = { Expr = intLit displayBaseLiteral; Shape = shapeOfIntLiteral displayBaseLiteral }
    requireFcsSignedness
        (shapeOfIntLiteral 42L = int32Shape)
        "small integer literals should keep compact int32 shape"
    requireFcsSignedness
        (shapeOfIntLiteral displayBaseLiteral = int64Shape)
        "large integer literals must keep int64 shape"
    requireFcsOp (IAdd W64) (numericBinary (IAdd W64) 0L [displayBaseValue; signedValue 64L]).Expr "large literal address arithmetic"

    printfn "fcs-signedness=ok"
    0

let private requireFcsEquality condition message =
    if not condition then
        failwithf "fcs equality check failed: %s" message

let rec private exprContains predicate expr =
    predicate expr
    ||
    match expr with
    | HL.Lit _
    | HL.Var _ ->
        false
    | HL.Let(_, value, body)
    | HL.Seq(value, body) ->
        exprContains predicate value || exprContains predicate body
    | HL.Set(_, value)
    | HL.Load(_, value)
    | HL.Block value
    | HL.Loop value
    | HL.Await(value, _) ->
        exprContains predicate value
    | HL.LetRec(bindings, body) ->
        bindings |> List.exists (fun (_, _, _, bindingBody) -> exprContains predicate bindingBody)
        || exprContains predicate body
    | HL.Lambda(_, _, body) ->
        exprContains predicate body
    | HL.IfJsBool(cond, thn, els)
    | HL.IfRawBool(cond, thn, els)
    | HL.IfJsTruthy(cond, thn, els) ->
        exprContains predicate cond || exprContains predicate thn || exprContains predicate els
    | HL.Store(_, ptr, value)
    | HL.JsPropSet(ptr, _, value) ->
        exprContains predicate ptr || exprContains predicate value
    | HL.JsPropSetDyn(obj, key, value)
    | HL.JsArraySet(obj, key, value) ->
        exprContains predicate obj || exprContains predicate key || exprContains predicate value
    | HL.Op(_, args)
    | HL.JsOp(_, args)
    | HL.Builtin(_, args)
    | HL.Intrinsic(_, args)
    | HL.Throw(_, args)
    | HL.Break(_, args)
    | HL.Return args
    | HL.JsNewArray args ->
        args |> List.exists (exprContains predicate)
    | HL.Call(func, args) ->
        exprContains predicate func || (args |> List.exists (exprContains predicate))
    | HL.JsPropGet(obj, _)
    | HL.ICGet(obj, _, _)
    | HL.Yield(obj, _) ->
        exprContains predicate obj
    | HL.JsPropGetDyn(obj, key)
    | HL.JsArrayGet(obj, key) ->
        exprContains predicate obj || exprContains predicate key
    | HL.JsNewObject props ->
        props |> List.exists (snd >> exprContains predicate)
    | HL.Try(body, catches, catchAll) ->
        exprContains predicate body
        || (catches |> List.exists (fun (_, _, catchBody) -> exprContains predicate catchBody))
        || (catchAll |> Option.exists (exprContains predicate))
    | HL.Rethrow _
    | HL.Continue _ ->
        false

let private checkFcsEquality () =
    let left =
        {
            Expr = HL.Var(sourceIdent "__fcs_eq_left")
            Shape = TupleValue [StringValue; RawFloat64Value]
        }
    let right =
        {
            Expr = HL.Var(sourceIdent "__fcs_eq_right")
            Shape = TupleValue [StringValue; RawFloat64Value]
        }
    let tupleEq = eqExpr left right
    requireFcsEquality
        (match tupleEq with | HL.IfRawBool _ -> true | _ -> false)
        "tuple equality must lower structurally, not as raw pointer equality"
    requireFcsEquality
        (exprContains (function | HL.Builtin("str_eq", _) -> true | _ -> false) tupleEq)
        "tuple string fields must use string equality"
    requireFcsEquality
        (exprContains (function | HL.Intrinsic(FloatCmp, _) -> true | _ -> false) tupleEq)
        "tuple raw float fields must use raw float comparison"

    printfn "fcs-equality=ok"
    0

let private requireFcsFloat condition message =
    if not condition then
        failwithf "fcs float check failed: %s" message

let private checkFcsFloatOps () =
    let oldRawEnv = Environment.GetEnvironmentVariable("JS_FCS_RAW_FLOAT_INTRINSICS")
    let rawChecks () =
        Environment.SetEnvironmentVariable("JS_FCS_RAW_FLOAT_INTRINSICS", "1")
        let rawValue =
            {
                Expr = HL.Var(sourceIdent "__fcs_float_value")
                Shape = RawFloat64Value
            }
        requireFcsFloat
            (shapeOfParam emptyTypeShapes (Some "float") = RawFloat64Value)
            "typed float parameters must use RawFloat64Value shape when raw-float intrinsics are enabled"
        let negated = numericUnaryNeg rawValue
        requireFcsFloat (negated.Shape = RawFloat64Value) "raw float unary negation must preserve RawFloat64Value shape"
        requireFcsFloat
            (match negated.Expr with
             | HL.Op(IXor W64, [_; HL.Lit(HL.LInt mask)]) when mask = Int64.MinValue -> true
             | _ -> false)
            "raw float unary negation must flip the sign bit"
        requireFcsFloat
            (not (exprContains (function | HL.Op(ISub _, _) -> true | _ -> false) negated.Expr))
            "float unary negation must not lower through integer subtraction"

        let sum = numericBinary (IAdd W64) 0L [rawValue; rawValue]
        requireFcsFloat (sum.Shape = RawFloat64Value) "raw float addition must produce RawFloat64Value shape"
        requireFcsFloat
            (exprContains (function | HL.Intrinsic(FloatAdd, _) -> true | _ -> false) sum.Expr)
            "raw float addition must use the raw FloatAdd intrinsic"

        let cmp = numericCompare (ICmp(W64, Eq)) 4L [rawValue; rawValue]
        requireFcsFloat (cmp.Shape = int32Shape) "raw float comparison must produce raw boolean int32 shape"
        requireFcsFloat
            (exprContains (function | HL.Intrinsic(FloatCmp, _) -> true | _ -> false) cmp.Expr)
            "raw float comparison must use the raw FloatCmp intrinsic"

        let floatField =
            {
                Name = "Width"
                TypeName = "float"
                TypeArgs = []
                Slot = 0L
                IsMutable = false
            }
        let floatRecord = { Name = "__FcsFloatRecord"; Fields = [floatField] }
        let floatRecordEnv =
            {
                Constants = Map.empty
                TopValues = Map.empty
                Locals = Set.empty
                Values = Map.empty
                FunctionParamShapes = Map.empty
                NameAliases = Map.empty
                Types = { emptyTypeShapes with Records = Map.ofList [floatRecord.Name, floatRecord] }
                ModulePath = []
                OpenedModules = []
            }
        let projected, _ =
            lowerRecordFieldGet
                floatRecordEnv
                (HL.Var(sourceIdent "__fcs_float_record"))
                floatRecord
                []
                floatField
        requireFcsFloat
            (projected.Shape = RawFloat64Value)
            "typed float record fields must project as RawFloat64Value when raw-float intrinsics are enabled"
        requireFcsFloat
            (exprContains (function | HL.Builtin("to_number", _) -> true | _ -> false) projected.Expr)
            "typed float record fields stored in aggregate slots must be unboxed before raw-float use"

        let defaulted =
            lowerOptionDefaultValue
                { Expr = rawFloat64BitsLit 0.0; Shape = RawFloat64Value }
                { Expr = HL.Var(sourceIdent "__fcs_float_option"); Shape = OptionValue RawFloat64Value }
        requireFcsFloat
            (defaulted.Shape = RawFloat64Value)
            "Option.defaultValue over float option must preserve RawFloat64Value shape"
        requireFcsFloat
            (exprContains (function | HL.Builtin("to_number", _) -> true | _ -> false) defaulted.Expr)
            "Option.defaultValue Some payload must be unboxed before raw-float use"

        let tryParseSuccess, tryParseFailure =
            tryParsePayloadExprs true RawFloat64Value (HL.Var(sourceIdent "__fcs_try_parse_tagged_float"))
        requireFcsFloat
            (exprContains (function | HL.Builtin("to_number", _) -> true | _ -> false) tryParseSuccess)
            "Double.TryParse match payload must convert tagged parse result to raw-float bits"
        requireFcsFloat
            (tryParseFailure = rawFloat64BitsLit 0.0)
            "Double.TryParse match failure payload must use raw zero bits when raw-float intrinsics are enabled"

    let optOutChecks () =
        Environment.SetEnvironmentVariable("JS_FCS_RAW_FLOAT_INTRINSICS", "0")
        requireFcsFloat
            (shapeOfParam emptyTypeShapes (Some "float") = FloatValue)
            "raw-float opt-out must preserve tagged FloatValue parameter shape"
        let taggedValue =
            {
                Expr = HL.Var(sourceIdent "__fcs_tagged_float_value")
                Shape = FloatValue
            }
        let taggedNegated = numericUnaryNeg taggedValue
        requireFcsFloat (taggedNegated.Shape = FloatValue) "raw-float opt-out must preserve tagged FloatValue shape"
        requireFcsFloat
            (match taggedNegated.Expr with
             | HL.Builtin("fsharp_float_arith", [HL.Lit(HL.LInt 1L); HL.Lit(HL.LFloat 0.0); _]) -> true
             | _ -> false)
            "raw-float opt-out must use tagged float subtraction"

    try
        rawChecks ()
        optOutChecks ()
    finally
        Environment.SetEnvironmentVariable("JS_FCS_RAW_FLOAT_INTRINSICS", oldRawEnv)

    printfn "fcs-float-ops=ok"
    0

let private checkFcsLanes () =
    let addr = intLit 0x560000000100L

    match loadIntLane I8 addr with
    | HL.Op(IShr W64, [HL.Op(IShl W64, [HL.Load(W8, _); HL.Lit(HL.LInt 56L)]); HL.Lit(HL.LInt 56L)]) -> ()
    | other -> failwithf "fcs lane check failed: loadI8 lowered as %A" other

    match loadIntLane U8 addr with
    | HL.Op(IAnd W64, [HL.Load(W8, _); HL.Lit(HL.LInt 0xFFL)]) -> ()
    | other -> failwithf "fcs lane check failed: loadU8 lowered as %A" other

    match loadIntLane I16 addr with
    | HL.Op(IShr W64, [HL.Op(IShl W64, [HL.Load(W16, _); HL.Lit(HL.LInt 48L)]); HL.Lit(HL.LInt 48L)]) -> ()
    | other -> failwithf "fcs lane check failed: loadI16 lowered as %A" other

    match loadIntLane U16 addr with
    | HL.Op(IAnd W64, [HL.Load(W16, _); HL.Lit(HL.LInt 0xFFFFL)]) -> ()
    | other -> failwithf "fcs lane check failed: loadU16 lowered as %A" other

    match loadIntLane I32 addr with
    | HL.Op(IShr W64, [HL.Op(IShl W64, [HL.Load(W32, _); HL.Lit(HL.LInt 32L)]); HL.Lit(HL.LInt 32L)]) -> ()
    | other -> failwithf "fcs lane check failed: loadI32 lowered as %A" other

    match loadIntLane U32 addr with
    | HL.Op(IAnd W64, [HL.Load(W32, _); HL.Lit(HL.LInt 0xFFFFFFFFL)]) -> ()
    | other -> failwithf "fcs lane check failed: loadU32 lowered as %A" other

    match storeIntWidth W16 addr (intLit 0xFEEDL) with
    | HL.Store(W16, _, HL.Lit(HL.LInt 0xFEEDL)) -> ()
    | other -> failwithf "fcs lane check failed: store16 lowered as %A" other

    printfn "fcs-lanes=ok"
    0

let private usage () =
    eprintfn "usage:"
    eprintfn "  FcsLayoutCompiler <input.fs> <output.mc>"
    eprintfn "  FcsLayoutCompiler --scan <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-shapes <input.fs>"
    eprintfn "  FcsLayoutCompiler --check-pinned-contracts"
    eprintfn "  FcsLayoutCompiler --check-fcs-signedness"
    eprintfn "  FcsLayoutCompiler --check-fcs-equality"
    eprintfn "  FcsLayoutCompiler --check-fcs-float-ops"
    eprintfn "  FcsLayoutCompiler --check-fcs-lanes"
    eprintfn "  FcsLayoutCompiler --dump-hl <input.fs>"
    eprintfn "  FcsLayoutCompiler --dump-hl-entry-many <entry> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --run-shared-dom <input.fs>"
    eprintfn "  FcsLayoutCompiler --run-shared-dom-api <input.fs>"
    eprintfn "  FcsLayoutCompiler --run-document-world <input.fs> [output.svg]"
    eprintfn "  FcsLayoutCompiler --run-document-world-trace <input.fs> [output.svg]"
    eprintfn "  FcsLayoutCompiler --run-document-world-css-trace <input.fs> [output.svg]"
    eprintfn "  FcsLayoutCompiler --benchmark-render <input.fs> [iterations]"
    eprintfn "  FcsLayoutCompiler --benchmark-fcs-runtime <input.fs> [iterations]"
    eprintfn "  FcsLayoutCompiler --benchmark-fcs-parser-entry <input.fs> <entry> <fixture> [iterations]"
    eprintfn "  FcsLayoutCompiler --benchmark-fcs-parser-entry-many <entry> <fixture> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --benchmark-fcs-layout-entry-many <entry> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --diagnose-fcs-parser-entry-many <entry> <fixture> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-linear-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-low-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-low-layout-entry-many <entry> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --benchmark-document-world <input.fs> [iterations]"
    eprintfn "  FcsLayoutCompiler --benchmark-dotnet-layout <component> [iterations]"
    eprintfn "  FcsLayoutCompiler --benchmark-dotnet-parsers [iterations]"
    eprintfn "  FcsLayoutCompiler --dotnet-css-details <fixture>"
    2

[<EntryPoint>]
let main argv =
    try
        match argv with
        | args when args.Length >= 2 && args.[0] = "--scan" ->
            args.[1..]
            |> Array.map Scan.reportFile
            |> Array.toList
            |> Scan.print
            0
        | [| "--dump-shapes"; input |] ->
            Dump.print input
            0
        | [| "--check-pinned-contracts" |] ->
            checkPinnedContracts ()
        | [| "--check-fcs-signedness" |] ->
            checkFcsSignedness ()
        | [| "--check-fcs-equality" |] ->
            checkFcsEquality ()
        | [| "--check-fcs-float-ops" |] ->
            checkFcsFloatOps ()
        | [| "--check-fcs-lanes" |] ->
            checkFcsLanes ()
        | [| "--dump-hl"; input |] ->
            let parseTree = parseWithFcs input
            let hl, _, _ = buildHighLang parseTree
            printfn "%s" (HL.prettyPrint hl.Main)
            0
        | args when args.Length >= 3 && args.[0] = "--dump-hl-entry-many" ->
            let entryName = args.[1]
            let inputs = args.[2..] |> Array.toList
            let parseTree = parseWithFcsMany inputs
            let hl = buildHighLangEntry parseTree entryName []
            printfn "%s" (HL.prettyPrint hl.Main)
            0
        | [| "--run-shared-dom"; input |] ->
            let parseTree = parseWithFcs input
            let hl, _, _ = buildHighLang parseTree
            let result = runWithRealJsRuntime "fcs-shared-dom-lowering" hl
            printfn "shared-dom-lowering input=%s result=%d 0x%X" input result result
            if result = 1L then 0 else 1
        | [| "--run-shared-dom-api"; input |] ->
            runSharedDomApiSmoke input
        | [| "--run-document-world"; input |] ->
            runDocumentWorldSmoke input "experiments/fcs-renderer/out/document-world.svg"
        | [| "--run-document-world"; input; outputSvg |] ->
            runDocumentWorldSmoke input outputSvg
        | [| "--run-document-world-trace"; input |] ->
            runDocumentWorldTraceSmoke input "experiments/fcs-renderer/out/document-world-trace.svg"
        | [| "--run-document-world-trace"; input; outputSvg |] ->
            runDocumentWorldTraceSmoke input outputSvg
        | [| "--run-document-world-css-trace"; input |] ->
            runDocumentWorldCssTraceSmoke input "experiments/fcs-renderer/out/document-world-css-trace.svg"
        | [| "--run-document-world-css-trace"; input; outputSvg |] ->
            runDocumentWorldCssTraceSmoke input outputSvg
        | [| "--benchmark-render"; input |] ->
            benchmarkRender input 1
        | [| "--benchmark-render"; input; iterations |] ->
            benchmarkRender input (parseIterations iterations)
        | [| "--benchmark-fcs-runtime"; input |] ->
            benchmarkFcsRuntime input 20
        | [| "--benchmark-fcs-runtime"; input; iterations |] ->
            benchmarkFcsRuntime input (parseIterations iterations)
        | [| "--benchmark-fcs-parser-entry"; input; entryName; fixtureName |] ->
            benchmarkFcsParserEntry input entryName fixtureName 20
        | [| "--benchmark-fcs-parser-entry"; input; entryName; fixtureName; iterations |] ->
            benchmarkFcsParserEntry input entryName fixtureName (parseIterations iterations)
        | args when args.Length >= 5 && args.[0] = "--benchmark-fcs-parser-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let inputs = args.[4..] |> Array.toList
            benchmarkFcsParserEntrySources inputs entryName fixtureName iterations
        | args when args.Length >= 4 && args.[0] = "--benchmark-fcs-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let inputs = args.[3..] |> Array.toList
            benchmarkFcsLayoutEntrySources inputs entryName iterations
        | args when args.Length >= 5 && args.[0] = "--diagnose-fcs-parser-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let inputs = args.[4..] |> Array.toList
            diagnoseFcsParserEntrySources inputs entryName fixtureName iterations
        | args when args.Length >= 6 && args.[0] = "--dump-linear-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let filter = args.[4]
            let inputs = args.[5..] |> Array.toList
            dumpLinearFcsParserEntrySources inputs entryName fixtureName iterations filter
        | args when args.Length >= 6 && args.[0] = "--dump-low-entry-many" ->
            let entryName = args.[1]
            let fixtureName = args.[2]
            let iterations = parseIterations args.[3]
            let filter = args.[4]
            let inputs = args.[5..] |> Array.toList
            dumpLowFcsParserEntrySources inputs entryName fixtureName iterations filter
        | args when args.Length >= 5 && args.[0] = "--dump-low-layout-entry-many" ->
            let entryName = args.[1]
            let iterations = parseIterations args.[2]
            let filter = args.[3]
            let inputs = args.[4..] |> Array.toList
            dumpLowFcsLayoutEntrySources inputs entryName iterations filter
        | [| "--benchmark-document-world"; input |] ->
            benchmarkDocumentWorld input 1
        | [| "--benchmark-document-world"; input; iterations |] ->
            benchmarkDocumentWorld input (parseIterations iterations)
        | [| "--benchmark-dotnet-layout"; componentName |] ->
            benchmarkDotnetLayoutComponent componentName 1000000
        | [| "--benchmark-dotnet-layout"; componentName; iterations |] ->
            benchmarkDotnetLayoutComponent componentName (parseIterations iterations)
        | [| "--benchmark-dotnet-parsers" |] ->
            benchmarkDotnetParsers 20
        | [| "--benchmark-dotnet-parsers"; iterations |] ->
            benchmarkDotnetParsers (parseIterations iterations)
        | [| "--dotnet-css-details"; fixtureName |] ->
            printDotnetCssDetails fixtureName
            0
        | [| input; output |] ->
            let parseTree = parseWithFcs input
            let hl, displayBase, displayBytes = buildHighLang parseTree
            let code = compileMachineCode hl
            Artifact.write output displayBase displayBytes code
            printfn "compiled %s -> %s" input output
            printfn "displayBase=0x%X displayBytes=%d codeBytes=%d"
                displayBase displayBytes code.Length
            0
        | _ -> usage ()
    with ex ->
        eprintfn "FcsLayoutCompiler failed: %s" ex.Message
        if System.Environment.GetEnvironmentVariable("FCS_PRINT_STACK") = "1" then
            eprintfn "%O" ex
        1

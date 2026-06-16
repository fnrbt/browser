module FcsLayoutCompiler.Program

open System
open System.Collections
open System.IO
open System.Reflection
open System.Runtime.InteropServices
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
    TypeAliases: Map<string, string>
}

type ValueShape =
    | UnknownValue
    | RecordValue of string
    | UnionValue of string
    | IntValue
    | CharValue
    | FloatValue
    | StringValue
    | TupleValue of ValueShape list
    | ArrayValue of ValueShape
    | JsArrayValue of ValueShape
    | ResizeArrayValue of ValueShape
    | StringBuilderValue
    | ArrayBackedListValue of ValueShape
    | ListValue
    | MapValue

type LowerEnv = {
    Constants: Map<string, int64>
    TopValues: Map<string, HL.Expr * ValueShape>
    Locals: Set<string>
    Values: Map<string, ValueShape>
    Types: TypeShapes
}

type Binding = {
    Name: string
    Params: string list
    ParamTypeNames: string option list
    ReturnTypeName: string option
    HeadPat: obj
    Body: obj
    IsFunction: bool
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

let private fullName (value: obj) =
    if isNull value then "" else value.GetType().FullName

let private isUnion (value: obj) =
    not (isNull value) && FSharpType.IsUnion(value.GetType(), true)

let private unionCaseAndFields (value: obj) =
    let case, fields = FSharpValue.GetUnionFields(value, value.GetType(), true)
    let props = case.GetFields()
    case.Name, Array.zip props fields |> Array.map (fun (p, v) -> p.Name, v) |> Array.toList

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
            let items = value :?> IEnumerable |> Seq.cast<obj> |> Seq.toList
            Some items
        else
            None

let private childrenOf (value: obj) =
    if isPrimitiveLike value then
        []
    else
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
    let rec loop depth value =
        if depth > 80 || isNull value || isPrimitiveLike value then
            []
        else
            match tryIdentText value with
            | Some text -> [text]
            | None ->
                childrenOf value
                |> List.collect (loop (depth + 1))
    loop 0 value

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
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private traceFcsLocalFunctionShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_FUNCTION_SHAPES_TRACE") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLocalFunctionReturnShapeInference () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_FUNCTION_RETURN_SHAPES") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let private useFcsLocalNumericParamShapes () =
    match Environment.GetEnvironmentVariable("JS_FCS_LOCAL_NUMERIC_PARAM_SHAPES") with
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
        let prop = value.GetType().GetProperty(sprintf "Item%d" index, BindingFlags.Public ||| BindingFlags.Instance)
        if isNull prop then None else Some(prop.GetValue(value))

let private optionValue value =
    match tryAsOption value with
    | Some null -> None
    | Some v -> Some v
    | None -> None

let private typeNameOfSynType value =
    let names = collectIdentTexts value
    if caseName value = "Tuple" then
        "tuple"
    elif names |> List.exists (fun name -> name = "list") then
        "list"
    elif names |> List.exists (fun name -> name = "option") then
        "option"
    elif names |> List.exists (fun name -> name = "array") then
        "array"
    elif names |> List.exists (fun name -> name = "seq") then
        "seq"
    else
        names
        |> List.tryLast
        |> Option.defaultValue "obj"

let private parseSynField (slotForField: string -> int64) (fallbackName: string) (value: obj) =
    let _, fields = unionCaseAndFields value
    let fieldName =
        tryField "idOpt" fields
        |> Option.bind optionValue
        |> Option.bind (collectIdentTexts >> List.tryHead)
        |> Option.defaultValue fallbackName
    let typeName =
        tryField "fieldType" fields
        |> Option.map typeNameOfSynType
        |> Option.defaultValue "obj"
    let isMutable =
        tryField "isMutable" fields
        |> Option.bind (function :? bool as b -> Some b | _ -> None)
        |> Option.defaultValue false
    {
        Name = fieldName
        TypeName = typeName
        Slot = slotForField fieldName
        IsMutable = isMutable
    }

let private collectTypeShapes parseTree =
    let addTypeDefn (types: TypeShapes) value =
        let _, fields = unionCaseAndFields value
        let typeName =
            tryField "typeInfo" fields
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.defaultValue "<anonymous>"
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
            | Some aliasedType -> { types with TypeAliases = Map.add typeName aliasedType types.TypeAliases }
            | None -> types
        | Some repr when caseName repr = "Record" ->
            let recordFields =
                unionCaseAndFields repr
                |> snd
                |> tryField "recordFields"
                |> Option.bind tryAsList
                |> Option.defaultValue []
                |> List.mapi (fun i field -> parseSynField (DomSchema.recordFieldSlot typeName) (sprintf "field%d" i) field)
            let record = { Name = typeName; Fields = recordFields }
            { types with Records = Map.add typeName record types.Records }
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
                                    (fun fieldName -> DomSchema.unionFieldSlot typeName caseIdent fieldName)
                                    (sprintf "field%d" i)
                                    field)
                    { Name = caseIdent; Tag = int64 tag; Fields = fields })
            let union = {
                Name = typeName
                TagSlot = DomSchema.unionTagSlot typeName
                Cases = cases
            }
            let unionCases =
                cases
                |> List.fold (fun acc case -> Map.add case.Name typeName acc) types.UnionCases
            { types with
                Unions = Map.add typeName union types.Unions
                UnionCases = unionCases }
        | _ ->
            types

    let rec walk types value =
        if isNull value || isPrimitiveLike value then
            types
        else
            let types =
                if isUnion value && (fullName value).Contains("SynTypeDefn", StringComparison.Ordinal) && caseName value = "SynTypeDefn" then
                    addTypeDefn types value
                else
                    types
            match tryAsList value with
            | Some xs -> xs |> List.fold walk types
            | None when value.GetType().IsArray ->
                value :?> IEnumerable |> Seq.cast<obj> |> Seq.fold walk types
            | None when isUnion value ->
                unionCaseAndFields value |> snd |> List.fold (fun acc (_, child) -> walk acc child) types
            | None ->
                childrenOf value |> List.fold walk types
    walk emptyTypeShapes parseTree

let private sourceIntegerTypes =
    set [
        "sbyte"; "byte"; "int16"; "uint16"
        "int"; "int32"; "uint"; "uint32"
        "int64"; "uint64"; "nativeint"; "unativeint"
    ]

let private sourceFloatTypes =
    set ["float"; "double"; "single"; "float32"]

let private isIntType typeName =
    Set.contains typeName sourceIntegerTypes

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
    || isFloatType typeName
    || isBoolType typeName
    || isCharType typeName
    || isUnitType typeName

let private shapeOfType (types: TypeShapes) typeName =
    let rec resolve depth typeName =
        if isIntType typeName then IntValue
        elif isFloatType typeName then FloatValue
        elif isCharType typeName then CharValue
        elif isBoolType typeName || isUnitType typeName then IntValue
        elif typeName = "string" then StringValue
        elif typeName = "tuple" then TupleValue []
        elif typeName = "array" then ArrayValue UnknownValue
        elif typeName = "ResizeArray" then ResizeArrayValue UnknownValue
        elif typeName = "StringBuilder" then StringBuilderValue
        elif typeName = "list" then ListValue
        elif typeName = "Map" then MapValue
        elif Map.containsKey typeName types.Records then RecordValue typeName
        elif Map.containsKey typeName types.Unions then UnionValue typeName
        elif depth < 8 then
            match Map.tryFind typeName types.TypeAliases with
            | Some aliasedType -> resolve (depth + 1) aliasedType
            | None -> UnknownValue
        else
            UnknownValue
    resolve 0 typeName

let private shapeIsGcRoot =
    function
    | IntValue
    | CharValue
    | FloatValue -> false
    | UnknownValue
    | StringValue
    | RecordValue _
    | UnionValue _
    | TupleValue _
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _
    | StringBuilderValue
    | ArrayBackedListValue _
    | ListValue
    | MapValue -> true

let private isFSharpArrayShape =
    function
    | ArrayValue _
    | ArrayBackedListValue _ -> true
    | _ -> false

let private isJsArrayShape =
    function
    | JsArrayValue _
    | ResizeArrayValue _
    | StringBuilderValue -> true
    | _ -> false

let private isArrayLikeShape shape =
    isFSharpArrayShape shape || isJsArrayShape shape

let private arrayElementShape =
    function
    | ArrayValue shape
    | JsArrayValue shape
    | ResizeArrayValue shape
    | ArrayBackedListValue shape -> shape
    | StringBuilderValue -> StringValue
    | _ -> UnknownValue

let private typeNameIsGcRoot (types: TypeShapes) typeName =
    let rec resolve depth typeName =
        if isNonRootScalarType typeName then false
        elif depth < 8 then
            match Map.tryFind typeName types.TypeAliases with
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
    if isIntType typeName then
        HL.Op(IOr W64, [
            HL.Op(IShl W64, [value; intLit 3L])
            intLit Js.IR.Types.Tag.Smi
        ])
    else
        value

let private untagFromHiddenSlot typeName value =
    if isIntType typeName then
        HL.Op(IShr W64, [value; intLit 3L])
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

let private unitConst expr =
    caseName expr = "Const"
    && (unionCaseAndFields expr |> snd |> List.head |> snd |> caseName) = "Unit"

let private lowerTopValueReference name expr shape =
    match shape with
    | IntValue
    | CharValue
    | FloatValue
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
    | Some name -> shapeOfType types name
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

let private shapeOfLiteralExpr expr =
    match expr with
    | HL.Lit(HL.LInt _) -> IntValue
    | HL.Lit(HL.LFloat _) -> FloatValue
    | HL.Lit(HL.LString _) -> StringValue
    | _ -> UnknownValue

let rec private mergeValueShape left right =
    match left, right with
    | CharValue, CharValue -> CharValue
    | CharValue, IntValue
    | IntValue, CharValue -> IntValue
    | UnknownValue, shape
    | shape, UnknownValue -> shape
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let merged = List.map2 mergeValueShape leftElems rightElems
        if List.exists ((=) UnknownValue) merged then UnknownValue else TupleValue merged
    | ArrayValue leftElem, ArrayValue rightElem ->
        ArrayValue(mergeValueShape leftElem rightElem)
    | JsArrayValue leftElem, JsArrayValue rightElem ->
        JsArrayValue(mergeValueShape leftElem rightElem)
    | ResizeArrayValue leftElem, ResizeArrayValue rightElem ->
        ResizeArrayValue(mergeValueShape leftElem rightElem)
    | StringBuilderValue, StringBuilderValue ->
        StringBuilderValue
    | ArrayBackedListValue leftElem, ArrayBackedListValue rightElem ->
        ArrayBackedListValue(mergeValueShape leftElem rightElem)
    | _ when left = right -> left
    | _ -> UnknownValue

let private bindingReturnShape types binding =
    binding.ReturnTypeName
    |> Option.map (shapeOfType types)
    |> Option.defaultValue UnknownValue

let private mergeBindingReturnShape types binding bodyShape =
    mergeValueShape (bindingReturnShape types binding) bodyShape

let rec private mergeBranchValueShape left right =
    match left, right with
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let merged = List.map2 mergeBranchValueShape leftElems rightElems
        if List.exists ((=) UnknownValue) merged then UnknownValue else TupleValue merged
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
        let lit =
            fields
            |> List.tryHead
            |> Option.map snd
            |> Option.map literalOfConst
            |> Option.defaultWith (fun () -> failwith "Const pattern had no literal")
        PatConst(lit, shapeOfLiteralExpr lit)
    | "LongIdent" ->
        let caseText =
            longIdentNameFromFields fields
            |> Option.orElseWith (fun () -> collectIdentTexts pat |> List.tryHead)
            |> Option.defaultWith (fun () -> failwith "LongIdent pattern had no identifier")
        let args =
            tryField "argPats" fields
            |> Option.map immediatePatternChildren
            |> Option.defaultValue []
            |> List.map parsePattern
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

let private tryUniqueRecordField (types: TypeShapes) fieldName =
    let matches =
        types.Records
        |> Map.toList
        |> List.choose (fun (_, record) ->
            record.Fields
            |> List.tryFind (fun field -> field.Name = fieldName)
            |> Option.map (fun field -> record, field))
    match matches with
    | [record, field] -> Some(record, field)
    | _ -> None

let private tryRecordWithFields (types: TypeShapes) fieldNames =
    let wanted = Set.ofList fieldNames
    types.Records
    |> Map.toList
    |> List.choose (fun (_, record) ->
        let actual = record.Fields |> List.map _.Name |> Set.ofList
        if Set.isSubset wanted actual then Some record else None)
    |> function
       | [record] -> Some record
       | _ -> None

let private tryRecordFieldForBase (env: LowerEnv) baseName fieldName =
    match Map.tryFind baseName env.Values with
    | Some(RecordValue recordName) ->
        env.Types.Records
        |> Map.tryFind recordName
        |> Option.bind (fun record ->
            record.Fields
            |> List.tryFind (fun field -> field.Name = fieldName)
            |> Option.map (fun field -> record, field))
    | _ ->
        tryUniqueRecordField env.Types fieldName
        |> Option.orElseWith (fun () ->
            if baseName = "state" && fieldName = "Pos" then
                tryRecordWithFields env.Types ["Tokens"; "Pos"]
                |> Option.bind (fun record ->
                    record.Fields
                    |> List.tryFind (fun field -> field.Name = fieldName)
                    |> Option.map (fun field -> record, field))
            else
                None)

let private isCompactPrivateRecord recordName =
    // Ordinary F# records are private compiler values and should not use the
    // shared DOM hidden-slot object model. SharedContract lists the explicit
    // JS/F# heap boundary records for this experiment.
    not (DomSchema.SharedContract.isSharedRecordType recordName)

let private compactRecordFieldIndex (record: RecordShape) (field: FieldShape) =
    record.Fields
    |> List.findIndex (fun candidate -> candidate.Name = field.Name)
    |> int64

let private recordFieldRawGet (record: RecordShape) (field: FieldShape) value =
    if isCompactPrivateRecord record.Name then
        let index = compactRecordFieldIndex record field
        if isIntType field.TypeName then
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

let private tryLowerPathValue (env: LowerEnv) names =
    match names with
    | [name] ->
        Some { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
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
            let raw = recordFieldRawGet _record field (HL.Var(sourceIdent baseName))
            {
                Expr = untagFromHiddenSlot field.TypeName raw
                Shape = shapeOfType env.Types field.TypeName
            })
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
        |> Option.bind (tupleItem 1)
        |> Option.map collectIdentTexts
        |> Option.defaultValue []
    let fieldName =
        fieldPath
        |> List.tryLast
        |> Option.defaultWith (fun () -> failwithf "Record field had no field name; fields=%s" (describeFields fields))
    let recordHint =
        if fieldPath.Length >= 2 then
            fieldPath
            |> List.rev
            |> List.tail
            |> List.tryHead
        else
            None
    let fieldExpr =
        tryField "expr" fields
        |> Option.bind optionValue
        |> Option.defaultWith (fun () -> failwithf "Record field '%s' had no expression" fieldName)
    recordHint, fieldName, fieldExpr

let private tryRecordCopyExpr fields =
    tryField "copyInfo" fields
    |> Option.bind optionValue
    |> Option.bind (fun copyInfo ->
        match tupleItem 1 copyInfo with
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
    types.Records
    |> Map.toSeq
    |> Seq.tryPick (fun (_, record) ->
        if recordFieldSetMatchesExactly fieldNames record then Some record else None)

let private findRecordContainingFields (types: TypeShapes) fieldNames =
    types.Records
    |> Map.toList
    |> List.choose (fun (_, record) ->
        if recordFieldSetContains fieldNames record then Some record else None)
    |> function
       | [record] -> Some record
       | _ -> None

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
    | IntValue -> call "fsharp_int64_to_string" [value.Expr]
    | _ -> call "to_string" [value.Expr]

let private dwHiddenSet obj slot value =
    call "hidden_slot_set" [obj; intLit slot; value]

let private dwObjectSet obj name value =
    call "obj_set_by_val" [obj; stringLit name; value]

let private dwSeqEffects effects result =
    List.foldBack emitIgnored effects result

let private dwEq left right =
    HL.Op(ICmp(W64, Eq), [left; right])

let private fsharpFixedArrayNew (elems: LoweredExpr list) =
    let fieldIsRoot = elems |> List.map (_.Shape >> shapeIsGcRoot)
    HL.Builtin(fsharpAggregateCtorWithMask "fsharp_array_new" fieldIsRoot, elems |> List.map _.Expr)

let private fsharpFixedArrayAlloc elemShape lengthExpr =
    let builtin =
        if shapeIsGcRoot elemShape then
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

let private fsharpRecordNew (types: TypeShapes) (record: RecordShape) elems =
    let fieldIsRoot =
        record.Fields
        |> List.map (fun field -> typeNameIsGcRoot types field.TypeName)
    HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_record_new:%s" record.Name) fieldIsRoot, elems)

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
    lastName = opName
    || fullName = "List." + opName
    || fullName = "Array." + opName
    || fullName = "Seq." + opName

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

let private isSeqToArrayConversion fullName lastName =
    fullName = "Seq.toArray" || lastName = "toArray"

let private isArrayToListConversion fullName lastName =
    fullName = "Array.toList"
    || fullName = "List.ofArray"
    || fullName = "List.ofSeq"
    || fullName = "Seq.toList"
    || lastName = "toList"
    || lastName = "ofArray"
    || lastName = "ofSeq"

let private isSetOfListConversion fullName lastName =
    fullName = "Set.ofList" || lastName = "ofList"

let private isMapOfListConversion (fullName: string) _lastName =
    fullName = "Map.ofList"
    || fullName.EndsWith(".Map.ofList", StringComparison.Ordinal)

let private isArrayCollectionOp opName fullName lastName =
    lastName = opName
    && (fullName = "Array." + opName
        || fullName.EndsWith(".Array." + opName, StringComparison.Ordinal))

let private isOptionDefaultValue fullName lastName =
    lastName = "defaultValue"
    && (fullName = "Option.defaultValue"
        || fullName.EndsWith(".Option.defaultValue", StringComparison.Ordinal))

let private isStringConcat fullName lastName =
    fullName = "String.concat" || lastName = "concat"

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
            match caseName constValue, lit with
            | "Char", _ -> CharValue
            | _, HL.Lit(HL.LInt _) -> IntValue
            | _, HL.Lit(HL.LFloat _) -> FloatValue
            | _, HL.Lit(HL.LString _) -> StringValue
            | _ -> UnknownValue
        { Expr = lit; Shape = shape }
    | "Null" ->
        { Expr = intLit (int64 Js.Value.Tagged.jsNull); Shape = UnknownValue }
    | "Ident" ->
        match collectIdentTexts expr with
        | name :: _ when name = "None" && not (Set.contains name env.Locals) ->
            { Expr = lowerOptionNone (); Shape = UnionValue fsharpOptionUnionName }
        | name :: _ when not (Set.contains name env.Locals) ->
            match tryLowerZeroFieldUnionCase env name with
            | Some lowered -> lowered
            | None ->
                if Map.containsKey name env.Constants then
                    { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
                elif Map.containsKey name env.TopValues then
                    let expr, shape = env.TopValues.[name]
                    lowerTopValueReference name expr shape
                else
                    { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        | name :: _ ->
            { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        | [] -> failwith "Identifier expression had no identifier text"
    | "LongIdent" ->
        match tryFieldAccess env expr with
        | Some(baseName, _record, field) when Map.containsKey field.TypeName env.Types.Unions ->
            failwithf "Union-valued field '%s.%s' can only be lowered as a projected match/set in this spike" baseName field.Name
        | Some(baseName, record, field) ->
            let raw = recordFieldRawGet record field (HL.Var(sourceIdent baseName))
            {
                Expr = untagFromHiddenSlot field.TypeName raw
                Shape = shapeOfType env.Types field.TypeName
            }
        | None ->
            let names = collectIdentTexts expr
            let name = names |> List.tryLast |> Option.defaultWith (fun () -> failwith "LongIdent had no identifiers")
            match names with
            | _ when names |> List.rev |> List.truncate 2 = ["OrdinalIgnoreCase"; "StringComparison"] ->
                { Expr = intLit 1L; Shape = IntValue }
            | prefixAndProp when prefixAndProp.Length >= 2 ->
                let prop = prefixAndProp |> List.last
                let receiverNames = prefixAndProp |> List.rev |> List.tail |> List.rev
                match tryLowerPathValue env receiverNames, prop with
                | Some receiver, ("Length" | "Count") ->
                    { Expr = lowerLengthValue receiver; Shape = IntValue }
                | Some receiver, "IsEmpty" ->
                    { Expr = lowerIsEmptyValue receiver; Shape = IntValue }
                | Some receiver, "IsSome" ->
                    { Expr = privateOptionSomeTest receiver.Expr; Shape = IntValue }
                | Some receiver, "Value" ->
                    { Expr = lowerOptionGetValue receiver.Expr; Shape = UnknownValue }
                | _ ->
                    if name = "None" && not (Set.contains name env.Locals) then
                        { Expr = lowerOptionNone (); Shape = UnionValue fsharpOptionUnionName }
                    elif not (Set.contains name env.Locals) then
                        match tryLowerZeroFieldUnionCase env name with
                        | Some lowered -> lowered
                        | None ->
                            if Map.containsKey name env.Constants then
                                { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
                            elif Map.containsKey name env.TopValues then
                                let expr, shape = env.TopValues.[name]
                                lowerTopValueReference name expr shape
                            else
                                { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
                    elif not (Set.contains name env.Locals) && Map.containsKey name env.Constants then
                        { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
                    else
                        { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
            | _ ->
                if name = "None" && not (Set.contains name env.Locals) then
                    { Expr = lowerOptionNone (); Shape = UnionValue fsharpOptionUnionName }
                elif not (Set.contains name env.Locals) then
                    match tryLowerZeroFieldUnionCase env name with
                    | Some lowered -> lowered
                    | None ->
                        if Map.containsKey name env.Constants then
                            { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
                        elif Map.containsKey name env.TopValues then
                            let expr, shape = env.TopValues.[name]
                            lowerTopValueReference name expr shape
                        else
                            { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
                elif not (Set.contains name env.Locals) && Map.containsKey name env.Constants then
                    { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
                else
                    { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
    | "Paren"
    | "Typed" ->
        lowerExprWithShape env (firstExprField expr)
    | "LetOrUse" ->
        lowerLetOrUse env expr
    | "Tuple" ->
        lowerTuple env expr
    | "ArrayOrList"
    | "ArrayOrListComputed" ->
        lowerArrayOrList env expr
    | "DotIndexedGet" ->
        lowerDotIndexedGet env expr
    | "DotGet" ->
        lowerDotGet env expr
    | "ForEach" ->
        { Expr = lowerForEach env expr; Shape = UnknownValue }
    | "IndexRange" ->
        lowerIndexRange env expr
    | "Lambda" ->
        lowerLambda env expr
    | "MatchLambda" ->
        lowerMatchLambda env expr
    | "TypeApp" ->
        let _, fields = unionCaseAndFields expr
        let inner =
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "TypeApp had no expression; fields=%s" (describeFields fields))
        lowerExprWithShape env inner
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
    | "LongIdentSet" ->
        { Expr = lowerLongIdentSet env expr; Shape = UnknownValue }
    | "IdentSet" ->
        { Expr = lowerIdentSet env expr; Shape = UnknownValue }
    | "Match" ->
        { Expr = lowerMatch env expr; Shape = UnknownValue }
    | _ ->
        failwithf "Unsupported F# expression case '%s'. This is a frontend gap, not a source-language restriction." cname

and private splitSequentialElements expr =
    match caseName expr with
    | "Paren"
    | "Typed" ->
        splitSequentialElements (firstExprField expr)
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
                (loweredElems |> List.map _.Expr)
                (loweredElems |> List.map (_.Shape >> shapeIsGcRoot))
        Shape = TupleValue (loweredElems |> List.map _.Shape)
    }

and private lowerArrayOrList env expr =
    let _, fields = unionCaseAndFields expr
    let isArray = arrayOrListIsArray fields
    let elems =
        match synExprsInField "exprs" fields with
        | _ :: _ as xs -> xs
        | [] ->
            match tryField "expr" fields with
            | Some inner -> collectSynExprs inner |> List.collect splitSequentialElements
            | None -> exprChildFields expr |> List.map snd
    let lowered =
        elems
        |> List.filter (unitConst >> not)
        |> List.map (lowerExprWithShape env)
    if isArray then
        let elemShape =
            lowered
            |> List.map _.Shape
            |> List.fold mergeValueShape UnknownValue
        { Expr = fsharpFixedArrayNew lowered; Shape = ArrayValue elemShape }
    else
        { Expr = lowerListFromValues lowered; Shape = ListValue }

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
    let targetLowered = lowerExprWithShape env target
    let indexLowered = lowerExpr env index
    let indexed, shape =
        match targetLowered.Shape with
        | StringValue ->
            let builtin =
                if useFSharpUncheckedStringBuiltins() then
                    "fsharp_string_char_code_at_unchecked"
                elif useFSharpFastStringBuiltins() then
                    "fsharp_string_char_code_at"
                else
                    "js_string_char_code_at"
            call builtin [targetLowered.Expr; indexLowered], CharValue
        | ListValue ->
            lowerListItemValue targetLowered.Expr indexLowered, UnknownValue
        | ArrayValue elemShape
        | ArrayBackedListValue elemShape ->
            arrayGetForShape targetLowered.Shape targetLowered.Expr indexLowered, elemShape
        | JsArrayValue elemShape
        | ResizeArrayValue elemShape ->
            arrayGetForShape targetLowered.Shape targetLowered.Expr indexLowered, elemShape
        | _ ->
            arrayGetRaw targetLowered.Expr indexLowered, IntValue
    { Expr = indexed; Shape = shape }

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
    if prop = "Length" || prop = "Count" then
        { Expr = lowerLengthValue (lowerExprWithShape env target); Shape = IntValue }
    elif prop = "IsEmpty" then
        { Expr = lowerIsEmptyValue (lowerExprWithShape env target); Shape = IntValue }
    else
        { Expr = HL.JsPropGet(lowerExpr env target, prop); Shape = UnknownValue }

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
        let lowerOptional name fallback =
            tryField name fields
            |> Option.bind optionValue
            |> Option.map (lowerExpr env)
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
    let binderName =
        collectIdentTexts pat
        |> List.filter (fun name -> name <> "_")
        |> List.tryHead
        |> Option.defaultValue (sprintf "__fcs_for_value_%d" freshCounter)
    let binderId = sourceIdent binderName
    let envWithBinder = {
        env with
            Locals = Set.add binderName env.Locals
            Values = Map.add binderName UnknownValue env.Values
    }
    match tryIndexRangeBounds env enumExpr with
    | Some(startExpr, endExpr) ->
        HL.Let(
            [binderId],
            startExpr,
            HL.whileLoop
                (HL.Op(ICmp(W64, Le), [HL.Var binderId; endExpr]))
                (HL.Seq(
                    lowerExpr envWithBinder bodyExpr,
                    HL.Set(binderId, HL.Op(IAdd W64, [HL.Var binderId; intLit 1L])))))
    | None ->
        let arrayId = freshIdent "foreach_array"
        let indexId = freshIdent "foreach_index"
        let index = HL.Var indexId
        let enumLowered = lowerExprWithShape env enumExpr
        let envWithArrayBinder = {
            envWithBinder with
                Values = Map.add binderName (arrayElementShape enumLowered.Shape) envWithBinder.Values
        }
        HL.Let(
            [arrayId],
            enumLowered.Expr,
            HL.Let(
                [indexId],
                intLit 0L,
                HL.whileLoop
                    (HL.Op(ICmp(W64, Lt), [index; arrayLengthForShape enumLowered.Shape (HL.Var arrayId)]))
                    (HL.Seq(
                        HL.Let([binderId], arrayGetForShape enumLowered.Shape (HL.Var arrayId) index, lowerExpr envWithArrayBinder bodyExpr),
                        HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))

and private lowerLambda env expr =
    let fnId, paramIds, body = lowerLambdaFunction env "lambda" expr
    {
        Expr = HL.LetRec([(fnId, paramIds, None, body)], HL.Var fnId)
        Shape = UnknownValue
    }

and private lowerLambdaFunction env prefix expr =
    let rec collectLambdaParts expr =
        let _, fields = unionCaseAndFields expr
        let body =
            tryField "body" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryLast |> Option.map snd)
            |> Option.defaultWith (fun () -> failwithf "Lambda had no body; fields=%s" (describeFields fields))
        let paramNames =
            [ "args"; "pats" ]
            |> List.tryPick (fun name ->
                tryField name fields
                |> Option.map collectIdentTexts
                |> Option.map (List.filter (fun text -> text <> "_")))
            |> Option.defaultValue []
        let body = stripSynExprWrapper body
        if caseName body = "Lambda" then
            let nestedParams, nestedBody = collectLambdaParts body
            paramNames @ nestedParams, nestedBody
        else
            paramNames, body
    let paramNames, body = collectLambdaParts expr
    if List.isEmpty paramNames then
        failwithf "Lambda had no simple parameter names; case=%s" (caseName expr)
    let envWithParams =
        (env, paramNames)
        ||> List.fold (fun acc name ->
            {
                acc with
                    Locals = Set.add name acc.Locals
                    Values = Map.add name UnknownValue acc.Values
            })
    freshIdent prefix,
    paramNames |> List.map sourceIdent,
    lowerExpr envWithParams body

and private lowerMatchLambda env expr =
    let fnId, paramIds, body = lowerMatchLambdaFunction env "match_lambda" expr
    {
        Expr = HL.LetRec([(fnId, paramIds, None, body)], HL.Var fnId)
        Shape = UnknownValue
    }

and private lowerMatchLambdaFunction env prefix expr =
    let _, fields = unionCaseAndFields expr
    let clauses =
        tryField "matchClauses" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwithf "MatchLambda had no clauses; fields=%s" (describeFields fields))
    let fnId = freshIdent prefix
    let argId = freshIdent (prefix + "_arg")
    fnId,
    [argId],
    lowerUnionMatchValue env (HL.Var argId) UnknownValue clauses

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
    let parsedBindings = bindings |> List.map parseBinding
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
            let value = lowerExprWithShape env b.Body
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
            let functionReturnShapes =
                (annotatedReturnShapes, inferredReturnShapes)
                ||> Map.fold (fun acc name shape ->
                    let existing = Map.tryFind name acc |> Option.defaultValue UnknownValue
                    match mergeValueShape existing shape with
                    | UnknownValue -> Map.remove name acc
                    | merged -> Map.add name merged acc)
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
                        bindingParamValues
                            env.Types
                            fn
                            (Map.tryFind fn.Name inferredParamShapes |> Option.defaultValue [])
                    let fnEnv = {
                        envWithFunctions with
                            Locals = Set.union envWithFunctions.Locals paramSet
                            Values = Map.fold (fun acc k v -> Map.add k v acc) envWithFunctions.Values paramValues
                    }
                    let loweredBody =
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
            collect UnknownValue head @ collect ListValue tail
        | PatUnion(_, args) ->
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
        if shapes |> List.exists ((=) FloatValue) then FloatValue
        elif shapes |> List.exists ((=) UnknownValue) then UnknownValue
        else IntValue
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

    match caseName expr with
    | "Const" ->
        let _, fields = unionCaseAndFields expr
        fields
        |> List.tryHead
        |> Option.map snd
        |> Option.map literalOfConst
        |> Option.map shapeOfLiteralExpr
        |> Option.defaultValue UnknownValue
    | "Null" -> UnknownValue
    | "Ident" ->
        match collectIdentTexts expr with
        | name :: _ ->
            Map.tryFind name env.Values
            |> Option.orElseWith (fun () -> Map.tryFind name functionReturnShapes)
            |> Option.orElseWith (fun () -> env.TopValues |> Map.tryFind name |> Option.map snd)
            |> Option.defaultValue UnknownValue
        | [] -> UnknownValue
    | "LongIdent" ->
        match tryFieldAccess env expr with
        | Some(_, _, field) -> shapeOfType env.Types field.TypeName
        | None ->
            let names = collectIdentTexts expr
            match names with
            | prefixAndProp when prefixAndProp.Length >= 2 ->
                match prefixAndProp |> List.last with
                | "Length"
                | "Count"
                | "IsEmpty"
                | "IsSome" -> IntValue
                | "Value" -> UnknownValue
                | prop ->
                    Map.tryFind prop env.Values
                    |> Option.orElseWith (fun () -> Map.tryFind prop functionReturnShapes)
                    |> Option.defaultValue UnknownValue
            | name :: _ ->
                Map.tryFind name env.Values
                |> Option.orElseWith (fun () -> Map.tryFind name functionReturnShapes)
                |> Option.defaultValue UnknownValue
            | [] -> UnknownValue
    | "Paren" ->
        inferExprShape env functionReturnShapes (firstExprField expr)
    | "Typed" ->
        let _, fields = unionCaseAndFields expr
        let annotated =
            tryField "targetType" fields
            |> Option.map typeNameOfSynType
            |> Option.map (shapeOfType env.Types)
            |> Option.defaultValue UnknownValue
        let childShape = inferExprShape env functionReturnShapes (firstExprField expr)
        mergeValueShape annotated childShape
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
    | "LetOrUse" ->
        let _, fields = unionCaseAndFields expr
        let bindings =
            tryField "bindings" fields
            |> Option.bind tryAsList
            |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
            |> Option.defaultValue []
            |> List.map parseBinding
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
            tryField "expr2" fields
            |> Option.orElseWith (fun () -> exprs |> List.tryItem 1)
        b |> Option.map (inferExprShape env functionReturnShapes) |> Option.defaultValue UnknownValue
    | "App" ->
        let funcExpr, argExprs = flattenApplication expr
        let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
        let lastName =
            let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
            if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
        let argShapes = inferArgs argExprs
        match lastName, argShapes with
        | name, _ when Map.containsKey name functionReturnShapes ->
            functionReturnShapes.[name]
        | "op_Addition", [a; b] when a = StringValue || b = StringValue -> StringValue
        | "op_Addition", shapes
        | "op_Subtraction", shapes
        | "op_Multiply", shapes
        | "op_Division", shapes
        | "op_Modulus", shapes -> numericResult shapes
        | "op_UnaryNegation", [shape] -> shape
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
        | "op_RightShift", _ -> IntValue
        | "min", shapes
        | "max", shapes -> numericResult shapes
        | "byte", _
        | "int", _
        | "ToByte", _
        | "ToInt32", _
        | "Parse", _
        | "IndexOf", _
        | "LastIndexOf", _ -> IntValue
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
        | "Contains", _ -> IntValue
        | "TryParse", _ ->
            let isFloatTryParse =
                funcName.Contains("Double", StringComparison.Ordinal)
                || funcName.Contains("Single", StringComparison.Ordinal)
                || funcName.Contains("float", StringComparison.OrdinalIgnoreCase)
            TupleValue [IntValue; if isFloatTryParse then FloatValue else IntValue]
        | "fst", [TupleValue(first :: _)] -> first
        | "snd", [TupleValue(_ :: second :: _)] -> second
        | _ ->
            Map.tryFind lastName env.Values
            |> Option.orElseWith (fun () -> Map.tryFind lastName functionReturnShapes)
            |> Option.defaultValue UnknownValue
    | "DotGet" ->
        let names = collectIdentTexts expr
        match names |> List.tryLast with
        | Some("Length" | "Count" | "IsEmpty" | "IsSome") -> IntValue
        | Some "Value" -> UnknownValue
        | _ ->
            match tryFieldAccess env expr with
            | Some(_, _, field) -> shapeOfType env.Types field.TypeName
            | None -> UnknownValue
    | "ArrayOrList" ->
        let _, fields = unionCaseAndFields expr
        if arrayOrListIsArray fields then ArrayValue UnknownValue else ListValue
    | "ArrayOrListComputed" -> ArrayValue UnknownValue
    | "Match" ->
        let _, fields = unionCaseAndFields expr
        tryField "clauses" fields
        |> Option.bind tryAsList
        |> Option.map (fun clauses ->
            clauses
            |> List.choose (fun clause ->
                unionCaseAndFields clause
                |> snd
                |> tryField "resultExpr"
                |> Option.map (inferExprShape env functionReturnShapes))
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
            match Map.tryFind lastName arities with
            | Some arity when Set.contains lastName targetNames ->
                let args = argExprs |> List.filter (unitConst >> not)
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
        | _ -> observations
    let rec collect env expr =
        let direct = addDirectCallObservation expr []
        match caseName expr with
        | "LetOrUse" ->
            let _, fields = unionCaseAndFields expr
            let bindings =
                tryField "bindings" fields
                |> Option.bind tryAsList
                |> Option.orElseWith (fun () -> fields |> List.tryPick (snd >> findSynBindingList))
                |> Option.defaultValue []
                |> List.map parseBinding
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
                                let values = bindingParamValues env.Types fn []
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
        let values = bindingParamValues env.Types fn paramShapes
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
        let markFloatParam name shapes =
            match fn.Params |> List.tryFindIndex ((=) name) with
            | Some index ->
                match shapes |> List.tryItem index |> Option.defaultValue UnknownValue with
                | UnknownValue -> mergeAt index FloatValue shapes
                | FloatValue -> shapes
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
                       && (argShapes |> List.exists ((=) FloatValue)) then
                        (shapes, List.zip args argShapes)
                        ||> List.fold (fun acc (arg, shape) ->
                            match shape with
                            | UnknownValue ->
                                (acc, numericParamNamesInExpr arg)
                                ||> List.fold (fun acc name -> markFloatParam name acc)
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
                    |> List.map parseBinding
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

and private tryUnionConstruction (env: LowerEnv) expr =
    let funcExpr, argExprs = flattenApplication expr
    let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    env.Types.UnionCases
    |> Map.tryFind lastName
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun case -> case.Name = lastName)
            |> Option.map (fun caseShape -> unionShape, caseShape, argExprs)))

and private arrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "arr_len_smi" [arrayExpr])

and private fsharpArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_array_len_smi" [arrayExpr])

and private arrayGetRaw arrayExpr indexExpr =
    call "arr_get_index" [arrayExpr; indexExpr]

and private fsharpArrayGetRaw elemShape arrayExpr indexExpr =
    let builtin =
        if shapeIsGcRoot elemShape then
            "fsharp_array_get_index"
        else
            "fsharp_array_get_index_raw"
    call builtin [arrayExpr; indexExpr]

and private arrayLengthForShape shape arrayExpr =
    if isFSharpArrayShape shape then
        fsharpArrayLengthRaw arrayExpr
    else
        arrayLengthRaw arrayExpr

and private arrayGetForShape shape arrayExpr indexExpr =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape ->
        fsharpArrayGetRaw elemShape arrayExpr indexExpr
    | _ ->
        arrayGetRaw arrayExpr indexExpr

and private lowerArrayTryHeadValue (source: LoweredExpr) =
    let sourceId = freshIdent "array_tryhead_source"
    let sourceValue = HL.Var sourceId
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [arrayLengthForShape source.Shape sourceValue; intLit 0L]),
                    lowerOptionSome (arrayGetForShape source.Shape sourceValue (intLit 0L)),
                    lowerOptionNone ()))
        Shape = UnionValue fsharpOptionUnionName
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

and private arrayPush arrayExpr valueExpr =
    emitIgnored (call "method_arr_push" [arrayExpr; valueExpr]) (intLit 0L)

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
    | UnionValue unionName, _
    | _, UnionValue unionName ->
        if isCompactPrivateUnion unionName then
            HL.Op(ICmp(W64, Eq), [compactUnionTag left.Expr; compactUnionTag right.Expr])
        else
            let tagSlot = DomSchema.unionTagSlot unionName
            HL.Op(ICmp(W64, Eq), [hiddenSlotGet left.Expr tagSlot; hiddenSlotGet right.Expr tagSlot])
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
    fsharpListConsWithMask head tail (shapeIsGcRoot headShape)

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
                                        (fsharpArraySetRaw (HL.Var resultId) (HL.Var iId) (listHeadUnchecked cur))
                                        (HL.Set(iId, HL.Op(IAdd W64, [HL.Var iId; intLit 1L]))),
                                    HL.Set(curId, listTailUnchecked cur))),
                            HL.Var resultId))))))

and private lowerArrayCopyValue (arrayValue: LoweredExpr) =
    let sourceId = freshIdent "array_copy_source"
    let lenId = freshIdent "array_copy_len"
    let iId = freshIdent "array_copy_i"
    let resultId = freshIdent "array_copy_result"
    let i = HL.Var iId
    HL.Let(
        [sourceId],
        arrayValue.Expr,
        HL.Let(
            [lenId],
            arrayLengthForShape arrayValue.Shape (HL.Var sourceId),
            HL.Let(
                [resultId],
                fsharpFixedArrayAlloc (arrayElementShape arrayValue.Shape) (HL.Var lenId),
                HL.Let(
                    [iId],
                    intLit 0L,
                    HL.Seq(
                        HL.whileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpArraySetRaw (HL.Var resultId) i (arrayGetForShape arrayValue.Shape (HL.Var sourceId) i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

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

and private lowerToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ArrayValue _ -> value.Expr
    | JsArrayValue _ -> value.Expr
    | ResizeArrayValue _ -> lowerArrayCopyValue value
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | _ -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr

and private lowerToListValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue -> value.Expr
    | ArrayBackedListValue _ -> lowerArrayToListValue value
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _ -> lowerArrayToListValue value
    | _ -> lowerArrayToListValue { value with Shape = JsArrayValue UnknownValue }

and private lowerSeqToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | ResizeArrayValue _ -> lowerArrayCopyValue value
    | _ -> value.Expr

and private lowerLengthValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue -> lowerListLengthValue value.Expr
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
    | _ -> untagFromHiddenSlot "int64" (call "runtime_length" [value.Expr])

and private lowerIsEmptyValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue -> listIsEmptyRaw value.Expr
    | ArrayValue _
    | JsArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _ -> HL.Op(ICmp(W64, Eq), [arrayLengthForShape value.Shape value.Expr; intLit 0L])
    | _ -> HL.Op(ICmp(W64, Eq), [arrayLengthRaw value.Expr; intLit 0L])

and private lowerArrayToListConversionValue (source: LoweredExpr) =
    match source.Shape with
    | ArrayValue elemShape ->
        { Expr = source.Expr; Shape = ArrayBackedListValue elemShape }
    | _ ->
        { Expr = lowerToListValue source; Shape = ListValue }

and private lowerListCons env argExprs =
    match argExprs with
    | [tupleArg] ->
        match tupleExprElements tupleArg with
        | [headExpr; tailExpr] ->
            let head = lowerExprWithShape env headExpr
            let tail = lowerExprWithShape env tailExpr
            { Expr = listConsWithHeadShape head.Expr tail.Expr head.Shape; Shape = ListValue }
        | _ ->
            failwith "op_ColonColon expected tuple argument with head and tail"
    | [headExpr; tailExpr] ->
        let head = lowerExprWithShape env headExpr
        let tail = lowerExprWithShape env tailExpr
        { Expr = listConsWithHeadShape head.Expr tail.Expr head.Shape; Shape = ListValue }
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

and private lowerOptionGetValue optionValue =
    compactUnionField optionValue 0

and private lowerOptionDefaultValue (defaultValue: LoweredExpr) (optionValue: LoweredExpr) =
    let optionId = freshIdent "option_default"
    {
        Expr =
            HL.Let(
                [optionId],
                optionValue.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var optionId),
                    lowerOptionGetValue (HL.Var optionId),
                    defaultValue.Expr))
        Shape = defaultValue.Shape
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
        let _, paramIds, body = lowerLambdaFunction env "inline_lambda" (stripFunctionWrapper funcExpr)
        { Expr = bindLambdaArgs paramIds body; Shape = UnknownValue }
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
            { Expr = lowerOptionGetValue arg.Expr; Shape = UnknownValue }
        | "not", [], [arg] ->
            { Expr = HL.Op(ICmp(W64, Eq), [arg.Expr; intLit 0L]); Shape = IntValue }
        | "ignore", [], [arg] ->
            { Expr = emitIgnored arg.Expr (intLit 0L); Shape = IntValue }
        | "min", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            numericMinMax (ICmp(W64, Lt)) 0L [left; right]
        | "max", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            numericMinMax (ICmp(W64, Gt)) 2L [left; right]
        | "op_Equality", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            { Expr = eqExpr left right; Shape = IntValue }
        | "op_Inequality", [leftExpr], [right] ->
            let left = lowerExprWithShape env leftExpr
            { Expr = neqExpr left right; Shape = IntValue }
        | name, [defaultExpr], [optionValue] when isOptionDefaultValue name lastName ->
            lowerOptionDefaultValue (lowerExprWithShape env defaultExpr) optionValue
        | name, [], [source] when isArrayCollectionOp "tryHead" name lastName ->
            lowerArrayTryHeadValue source
        | name, [], [source] when isListToArrayConversion name lastName ->
            { Expr = lowerToArrayValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
        | name, [], [source] when isSeqToArrayConversion name lastName ->
            { Expr = lowerSeqToArrayValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
        | name, [], [source] when isArrayToListConversion name lastName ->
            lowerArrayToListConversionValue source
        | name, [], [source] when isMapOfListConversion name lastName ->
            { Expr = lowerToListValue source; Shape = MapValue }
        | name, [], [source] when isSetOfListConversion name lastName ->
            { Expr = lowerToListValue source; Shape = ListValue }
        | name, [], [source] when isCollectionIdentity name lastName ->
            source
        | name, [], [source] when isCollectionOp "rev" name lastName ->
            { Expr = lowerListRevValue (lowerToListValue source); Shape = ListValue }
        | name, [], [source] when isCollectionOp "head" name lastName ->
            if source.Shape = ListValue then
                { Expr = listHeadRaw source.Expr; Shape = UnknownValue }
            elif isFSharpArrayShape source.Shape then
                { Expr = arrayGetForShape source.Shape source.Expr (intLit 0L); Shape = arrayElementShape source.Shape }
            else
                lowerTupleGet 0L source.Expr
        | name, [], [source] when isCollectionOp "length" name lastName ->
            { Expr = lowerLengthValue source; Shape = IntValue }
        | name, [fnExpr], [source] when isCollectionOp "map" name lastName ->
            lowerListMapValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "mapi" name lastName ->
            lowerListMapiValue env fnExpr source
        | name, [fnExpr], [source] when isCollectionOp "collect" name lastName ->
            lowerListCollectValue env fnExpr source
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
        | name, [keyExpr], [source] when name = "Map.tryFind" || name.EndsWith(".Map.tryFind", StringComparison.Ordinal) ->
            lowerMapTryFindValue env (lowerExprWithShape env keyExpr) source
        | name, [fnExpr], [source] when isCollectionOp "tryFind" name lastName ->
            lowerListFindValue env fnExpr source true
        | name, [fnExpr], [source] when isCollectionOp "skipWhile" name lastName ->
            lowerListSkipWhileValue env fnExpr source
        | _ ->
            let baseArgs =
                argExprs
                |> List.filter (unitConst >> not)
                |> List.map (lowerExprWithShape env)
            let allArgs = baseArgs @ extraArgs
            match lastName, allArgs with
            | "fst", [arg] -> lowerTupleGet 0L arg.Expr
            | "snd", [arg] -> lowerTupleGet 1L arg.Expr
            | "Option.get", [arg] -> { Expr = lowerOptionGetValue arg.Expr; Shape = UnknownValue }
            | "not", [arg] -> { Expr = HL.Op(ICmp(W64, Eq), [arg.Expr; intLit 0L]); Shape = IntValue }
            | "ignore", [arg] -> { Expr = emitIgnored arg.Expr (intLit 0L); Shape = IntValue }
            | "op_Equality", [left; right] -> { Expr = eqExpr left right; Shape = IntValue }
            | "op_Inequality", [left; right] -> { Expr = neqExpr left right; Shape = IntValue }
            | _, [defaultValue; optionValue] when isOptionDefaultValue funcName lastName ->
                lowerOptionDefaultValue defaultValue optionValue
            | _, [source] when isArrayCollectionOp "tryHead" funcName lastName ->
                lowerArrayTryHeadValue source
            | _, [sep; source] when isStringConcat funcName lastName ->
                { Expr = call "method_arr_join" [lowerToArrayValue source; sep.Expr]; Shape = StringValue }
            | "string", [value] when value.Shape = StringValue -> value
            | "string", [value] -> { Expr = fsharpStringOfValue value; Shape = StringValue }
            | "int", [value]
            | "byte", [value] -> { Expr = taggedNumberToRawInt value; Shape = IntValue }
            | "min", values -> numericMinMaxOrPartial (ICmp(W64, Lt)) 0L values
            | "max", values -> numericMinMaxOrPartial (ICmp(W64, Gt)) 2L values
            | _ ->
                let func =
                    match caseName funcExpr, expressionName funcExpr with
                    | ("Ident" | "LongIdent"), Some _ -> HL.Var(sourceIdent lastName)
                    | _ -> lowerExpr env funcExpr
                {
                    Expr = HL.Call(func, allArgs |> List.map _.Expr)
                    Shape = Map.tryFind lastName env.Values |> Option.defaultValue UnknownValue
                }

and private lowerListMapValue env fnExpr source =
    let sourceId = freshIdent "list_map_source"
    let curId = freshIdent "list_map_cur"
    let resultId = freshIdent "list_map_result"
    let itemId = freshIdent "list_map_item"
    let mappedId = freshIdent "list_map_mapped"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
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
        Shape = ListValue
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
    let index = { Expr = HL.Var indexId; Shape = IntValue }
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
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
        Shape = ListValue
    }

and private lowerListMapi env fnExpr listExpr =
    lowerListMapiValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListCollectValue env fnExpr source =
    let sourceId = freshIdent "list_collect_source"
    let outerCurId = freshIdent "list_collect_outer"
    let innerCurId = freshIdent "list_collect_inner"
    let resultId = freshIdent "list_collect_result"
    let itemId = freshIdent "list_collect_item"
    let mappedId = freshIdent "list_collect_mapped"
    let outerCur = HL.Var outerCurId
    let innerCur = HL.Var innerCurId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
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
        Shape = ListValue
    }

and private lowerListCollect env fnExpr listExpr =
    lowerListCollectValue env fnExpr (lowerExprWithShape env listExpr)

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
        let item = { Expr = HL.Var itemId; Shape = UnknownValue }
        let applied = lowerApplyFunctionExpr env fnExpr [item]
        let loopBody =
            HL.Let(
                [itemId],
                arrayGetForShape source.Shape (HL.Var sourceId) i,
                HL.Seq(
                    HL.IfRawBool(applied.Expr, arrayPush (HL.Var resultId) (HL.Var itemId), intLit 0L),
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
                                    lowerArrayCopyValue { Expr = HL.Var resultId; Shape = ResizeArrayValue UnknownValue })))))
            Shape = ArrayValue UnknownValue
        }

and private lowerArrayFilterToListValue env fnExpr source chooseMode =
    let sourceId = freshIdent "array_list_filter_source"
    let resultId = freshIdent "array_list_filter_result"
    let lenId = freshIdent "array_list_filter_len"
    let iId = freshIdent "array_list_filter_i"
    let itemId = freshIdent "array_list_filter_item"
    let chosenId = freshIdent "array_list_filter_chosen"
    let i = HL.Var iId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let keepExpr =
        if chooseMode then
            HL.Let(
                [chosenId],
                applied.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var chosenId),
                    HL.Set(resultId, listConsRaw (lowerOptionGetValue (HL.Var chosenId)) (HL.Var resultId)),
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
        Shape = ListValue
    }

and private lowerListFilterValue env fnExpr source chooseMode =
    let sourceId = freshIdent "list_filter_source"
    let curId = freshIdent "list_filter_cur"
    let resultId = freshIdent "list_filter_result"
    let itemId = freshIdent "list_filter_item"
    let chosenId = freshIdent "list_filter_chosen"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let keepExpr =
        if chooseMode then
            HL.Let(
                [chosenId],
                applied.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var chosenId),
                    HL.Set(resultId, listConsRaw (lowerOptionGetValue (HL.Var chosenId)) (HL.Var resultId)),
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
        Shape = ListValue
    }

and private lowerListFilter env fnExpr listExpr chooseMode =
    lowerListFilterValue env fnExpr (lowerExprWithShape env listExpr) chooseMode

and private lowerListPredicateFoldValue env fnExpr source wantExists =
    let sourceId = freshIdent "list_pred_source"
    let curId = freshIdent "list_pred_cur"
    let resultId = freshIdent "list_pred_result"
    let itemId = freshIdent "list_pred_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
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
        Shape = IntValue
    }

and private lowerListPredicateFold env fnExpr listExpr wantExists =
    lowerListPredicateFoldValue env fnExpr (lowerExprWithShape env listExpr) wantExists

and private lowerListFindValue env fnExpr source tryFind =
    let sourceId = freshIdent "list_find_source"
    let curId = freshIdent "list_find_cur"
    let foundId = freshIdent "list_find_found"
    let resultId = freshIdent "list_find_result"
    let itemId = freshIdent "list_find_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
    let applied = lowerApplyFunctionExpr env fnExpr [item]
    let resultValue =
        if tryFind then lowerOptionSome (HL.Var itemId) else HL.Var itemId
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
        Shape = if tryFind then UnionValue fsharpOptionUnionName else UnknownValue
    }

and private lowerListFind env fnExpr listExpr tryFind =
    lowerListFindValue env fnExpr (lowerExprWithShape env listExpr) tryFind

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
    let byteAt shift =
        let shifted =
            if shift = 0L then
                payload
            else
                HL.Op(IShrU W64, [payload; intLit shift])
        HL.Op(IAnd W64, [shifted; intLit 255L])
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
                        lowerOptionSome (fsharpTupleNewWithMask [byteAt 0L; byteAt 8L; byteAt 16L; byteAt 24L] [false; false; false; false]))))
        Shape = UnionValue fsharpOptionUnionName
    }

and private lowerStringLiteralMapTryFind (key: LoweredExpr) (entries: (string * HL.Expr) list) =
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
                lowerOptionSome value,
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
        Shape = UnionValue fsharpOptionUnionName
    }

and private tryTopValueStringLiteralMapName (env: LowerEnv) (source: LoweredExpr) =
    match source.Expr with
    | HL.Var id ->
        let name = Js.IR.Ident.name id
        match Map.tryFind name env.TopValues with
        | Some(expr, (MapValue | ListValue)) ->
            tryStringLiteralMapEntries expr
            |> Option.map (fun _ -> name)
        | _ -> None
    | _ -> None

and private lowerMapTryFindValue env (key: LoweredExpr) (source: LoweredExpr) =
    match source.Shape, key.Shape, tryTopValueStringLiteralMapName env source, tryStringLiteralMapEntries source.Expr with
    | (MapValue | ListValue), StringValue, Some topName, _ when useFcsLiteralStringMapHelper() ->
        {
            Expr = HL.Call(HL.Var(sourceIdent (literalMapLookupHelperName topName)), [key.Expr])
            Shape = UnionValue fsharpOptionUnionName
        }
    | (MapValue | ListValue), StringValue, Some _, _ ->
        lowerMapTryFindListValue key source.Expr
    | (MapValue | ListValue), StringValue, None, Some entries ->
        lowerStringLiteralMapTryFind key entries
    | (MapValue | ListValue), _, _, _ ->
        lowerMapTryFindListValue key source.Expr
    | _ ->
        lowerMapTryFindArrayValue key source

and private lowerMapTryFindArrayValue (key: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "map_find_source"
    let lenId = freshIdent "map_find_len"
    let iId = freshIdent "map_find_i"
    let foundId = freshIdent "map_find_found"
    let resultId = freshIdent "map_find_result"
    let itemId = freshIdent "map_find_item"
    let i = HL.Var iId
    let item = HL.Var itemId
    let itemKey = { Expr = fsharpPackedFieldGet item 0L; Shape = key.Shape }
    let itemValue = fsharpPackedFieldGet item 1L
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
                                                    HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, lowerOptionSome itemValue)),
                                                    intLit 0L),
                                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = UnionValue fsharpOptionUnionName
    }

and private lowerMapTryFindListValue (key: LoweredExpr) sourceExpr =
    let sourceId = freshIdent "map_find_source"
    let curId = freshIdent "map_find_cur"
    let foundId = freshIdent "map_find_found"
    let resultId = freshIdent "map_find_result"
    let itemId = freshIdent "map_find_item"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let itemKey = { Expr = fsharpPackedFieldGet item 0L; Shape = key.Shape }
    let itemValue = fsharpPackedFieldGet item 1L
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
                                HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, lowerOptionSome itemValue)),
                                intLit 0L),
                            HL.Set(curId, listTailUnchecked cur))))
            HL.Let(
                [sourceId], sourceExpr,
                HL.Let(
                    [curId], HL.Var sourceId,
                    HL.Let(
                        [foundId], intLit 0L,
                        HL.Let(
                            [resultId], lowerOptionNone (),
                            HL.Seq(loop, HL.Var resultId)))))
        Shape = UnionValue fsharpOptionUnionName
    }

and private lowerMapTryFind env keyExpr mapExpr =
    lowerMapTryFindValue env (lowerExprWithShape env keyExpr) (lowerExprWithShape env mapExpr)

and private lowerListSkipWhileValue env fnExpr source =
    let sourceId = freshIdent "list_skip_source"
    let curId = freshIdent "list_skip_cur"
    let skippingId = freshIdent "list_skip_skipping"
    let itemId = freshIdent "list_skip_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = UnknownValue }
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
        Shape = ListValue
    }

and private lowerListSkipWhile env fnExpr listExpr =
    lowerListSkipWhileValue env fnExpr (lowerExprWithShape env listExpr)

and private lowerListContains env itemExpr listExpr =
    let item = lowerExprWithShape env itemExpr
    let source = lowerExprWithShape env listExpr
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
        Shape = IntValue
    }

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
    match stateShape with
    | RecordValue recordName ->
        env.Types.Records
        |> Map.tryFind recordName
        |> Option.bind parserStateFields
    | _ ->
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
    match stateShape with
    | RecordValue recordName ->
        env.Types.Records
        |> Map.tryFind recordName
        |> Option.bind lexerStateFields
    | _ ->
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
            Shape = IntValue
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
            Shape = IntValue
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
                        lowerOptionSome (parserTokensGet env tokens pos)))
            Shape = UnionValue fsharpOptionUnionName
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
                                (lowerOptionSome (HL.Var tokId)))))
            Shape = UnionValue fsharpOptionUnionName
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
                Shape = IntValue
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
            let valueShape = if isFloatTryParse then FloatValue else IntValue
            Some(parsedTagged, isFloatTryParse, valueShape)
        | [] ->
            None

and private isFloatShape =
    function
    | FloatValue -> true
    | _ -> false

and private anyFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> isFloatShape value.Shape)

and private taggedNumberToRawInt (value: LoweredExpr) =
    match value.Shape with
    | FloatValue -> call "number_to_int_raw" [value.Expr]
    | _ -> value.Expr

and private numericBinary intOp floatOp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when anyFloatShape values ->
        { Expr = call "fsharp_float_arith" [intLit floatOp; a.Expr; b.Expr]; Shape = FloatValue }
    | [a; b] ->
        { Expr = HL.Op(intOp, [a.Expr; b.Expr]); Shape = IntValue }
    | _ -> failwithf "numeric operator expected two arguments, got %d" values.Length

and private numericCompare intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when anyFloatShape values ->
        { Expr = call "fsharp_float_compare_raw" [intLit floatCmp; a.Expr; b.Expr]; Shape = IntValue }
    | [a; b] ->
        { Expr = HL.Op(intCmp, [a.Expr; b.Expr]); Shape = IntValue }
    | _ -> failwithf "numeric comparison expected two arguments, got %d" values.Length

and private numericMinMax intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when anyFloatShape values ->
        { Expr = HL.IfRawBool(call "fsharp_float_compare_raw" [intLit floatCmp; a.Expr; b.Expr], a.Expr, b.Expr); Shape = FloatValue }
    | [a; b] ->
        { Expr = HL.IfRawBool(HL.Op(intCmp, [a.Expr; b.Expr]), a.Expr, b.Expr); Shape = UnknownValue }
    | _ -> failwithf "min/max expected two arguments, got %d" values.Length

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
            let stringBuilderAppendPart (value: LoweredExpr) =
                match value.Shape with
                | CharValue -> dwTaggedInt value.Expr
                | StringValue -> value.Expr
                | _ -> fsharpStringOfValue value
            let separatorString (value: LoweredExpr) =
                match value.Expr with
                | HL.JsNewArray(first :: _)
                | HL.Builtin("fsharp_array_new", first :: _) ->
                    charOrString { Expr = first; Shape = IntValue }
                | HL.Builtin(name, first :: _) when name.StartsWith("fsharp_array_new:", StringComparison.Ordinal) ->
                    charOrString { Expr = first; Shape = IntValue }
                | _ ->
                    charOrString value
            match methodName, loweredArgs with
            | "Add", [value] ->
                Some { Expr = arrayPush receiver.Expr value.Expr; Shape = IntValue }
            | "Clear", [] ->
                Some {
                    Expr =
                        emitIgnored
                            (call "method_arr_splice" [receiver.Expr; dwTaggedInt (intLit 0L); call "arr_len_smi" [receiver.Expr]])
                            (intLit 0L)
                    Shape = IntValue
                }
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
            | "Trim", _ ->
                Some { Expr = call "method_str_trim" [receiver.Expr]; Shape = StringValue }
            | "TrimStart", [] ->
                Some { Expr = call "method_str_trimStart" [receiver.Expr]; Shape = StringValue }
            | "TrimStart", _ ->
                Some { Expr = call "method_str_trimStart" [receiver.Expr]; Shape = StringValue }
            | "TrimEnd", [] ->
                Some { Expr = call "method_str_trimEnd" [receiver.Expr]; Shape = StringValue }
            | "TrimEnd", _ ->
                Some { Expr = call "method_str_trimEnd" [receiver.Expr]; Shape = StringValue }
            | ("ToLower" | "ToLowerInvariant"), [] ->
                Some { Expr = call "method_str_toLowerCase" [receiver.Expr]; Shape = StringValue }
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
                    | StringValue, IntValue when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_index_of_char" [receiver.Expr; needle.Expr; intLit 0L]
                    | _ ->
                        untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt (intLit 0L)])
                Some { Expr = expr; Shape = IntValue }
            | "IndexOf", [needle; _comparison] when rawMethodArgs.Length = 2 && isOrdinalIgnoreCaseArg rawMethodArgs.[1] ->
                let receiverLower = call "method_str_toLowerCase" [receiver.Expr]
                let needleLower = call "method_str_toLowerCase" [charOrString needle]
                Some {
                    Expr = untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiverLower; needleLower; dwTaggedInt (intLit 0L)])
                    Shape = IntValue
                }
            | "IndexOf", [needle; start] ->
                let expr =
                    match receiver.Shape, needle.Shape with
                    | StringValue, IntValue when useFSharpFastStringBuiltins() ->
                        call "fsharp_string_index_of_char" [receiver.Expr; needle.Expr; start.Expr]
                    | _ ->
                        untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt start.Expr])
                Some { Expr = expr; Shape = IntValue }
            | "IndexOf", [needle; start; _comparison] ->
                Some {
                    Expr = untagFromHiddenSlot "int64" (call "method_str_indexOf" [receiver.Expr; charOrString needle; dwTaggedInt start.Expr])
                    Shape = IntValue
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
                Some { Expr = expr; Shape = IntValue }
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
                Some { Expr = expr; Shape = IntValue }
            | "Contains", [needle] ->
                Some { Expr = jsBoolToRaw (call "method_str_includes" [receiver.Expr; charOrString needle]); Shape = IntValue }
            | "Replace", [search; replacement] ->
                Some { Expr = call "method_str_replace" [receiver.Expr; charOrString search; charOrString replacement]; Shape = StringValue }
            | "Split", separator :: _ ->
                Some { Expr = call "method_str_split" [receiver.Expr; separatorString separator]; Shape = JsArrayValue StringValue }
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
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]
    let emptyLambdaBindings : (Js.IR.Ident.Ident * Js.IR.Ident.Ident list * Js.IR.Ident.Ident option * HL.Expr) list = []
    let lambdaBindings, loweredArgs =
        if lastName = "op_PipeRight" || lastName = "op_PipeLeft" then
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

    let binary op =
        match args with
        | [a; b] -> HL.Op(op, [a; b])
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName args.Length

    let binaryByShape op shaped =
        match shaped with
        | [a; b] -> HL.Op(op, [a.Expr; b.Expr])
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName shaped.Length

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
            { Expr = HL.Op(IAdd W64, [a.Expr; b.Expr]); Shape = IntValue }
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length

    let unaryNeg () =
        match args with
        | [a] -> HL.Op(ISub W64, [intLit 0L; a])
        | _ -> failwithf "Operator %s expected one argument, got %d" funcName args.Length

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
            let valueOnSuccess =
                if isFloatTryParse then parsed
                else untagFromHiddenSlot "int64" parsed
            let valueOnFailure =
                if isFloatTryParse then HL.Lit(HL.LFloat 0.0)
                else intLit 0L
            {
                Expr =
                    HL.Let(
                        [parsedId],
                        parsedTagged,
                        HL.Let(
                            [okId],
                            HL.Op(ICmp(W64, Eq), [isNanRaw; intLit 0L]),
                            fsharpTupleNewWithMask
                                [ok; HL.IfRawBool(ok, valueOnSuccess, valueOnFailure)]
                                [false; shapeIsGcRoot valueShape]))
                Shape = TupleValue [IntValue; valueShape]
            }
        | None ->
            { Expr = fsharpTupleNewWithMask [intLit 0L; intLit 0L] [false; false]; Shape = TupleValue [IntValue; IntValue] }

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

    let isCssParserSource =
        Map.containsKey "TWhitespace" env.Types.UnionCases
        && Map.containsKey "TAtKeyword" env.Types.UnionCases

    let isHtmlParserSource =
        Map.containsKey "TOpenTag" env.Types.UnionCases
        || Map.containsKey "TCloseTag" env.Types.UnionCases

    let charPredicateBuiltin name value =
        { Expr = call name [value]; Shape = IntValue }

    let wrapLambdaBindings result =
        if List.isEmpty lambdaBindings then
            result
        else
            { result with Expr = HL.LetRec(lambdaBindings, result.Expr) }

    let result =
        match funcName, lastName with
        | _, "Some" ->
            match args with
            | [value] -> { Expr = lowerOptionSome value; Shape = UnionValue fsharpOptionUnionName }
            | _ -> failwithf "Some expected one argument, got %d" args.Length
        | _, "None" ->
            match args with
            | [] -> { Expr = lowerOptionNone (); Shape = UnionValue fsharpOptionUnionName }
            | _ -> failwithf "None expected no arguments, got %d" args.Length
        | _, "ignore" ->
            match args with
            | [value] -> { Expr = emitIgnored value (intLit 0L); Shape = IntValue }
            | _ -> failwithf "ignore expected one argument, got %d" args.Length
        | _, "isWhitespace" when useFcsInlineCharPredicates() ->
            match args with
            | [value] -> { Expr = charWhitespace value; Shape = IntValue }
            | _ -> failwithf "isWhitespace expected one argument, got %d" args.Length
        | _, "isWhitespace" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_whitespace_ascii" value
            | _ -> failwithf "isWhitespace expected one argument, got %d" args.Length
        | _, "isDigit" when useFcsInlineCharPredicates() ->
            match args with
            | [value] -> { Expr = charDigit value; Shape = IntValue }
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
                    Shape = IntValue
                }
            | _ -> failwithf "isHexDigit expected one argument, got %d" args.Length
        | _, "isHexDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_hex_digit_ascii" value
            | _ -> failwithf "isHexDigit expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsInlineCharPredicates() && isCssParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetter value; charEq value 45L; charEq value 95L]; Shape = IntValue }
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsCharPredicateBuiltins() && isCssParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_css_ident_start_ascii" value
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsInlineCharPredicates() && isHtmlParserSource ->
            match args with
            | [value] -> { Expr = charLetter value; Shape = IntValue }
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentStart" when useFcsCharPredicateBuiltins() && isHtmlParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_html_ident_start_ascii" value
            | _ -> failwithf "isIdentStart expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsInlineCharPredicates() && isCssParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetterOrDigit value; charEq value 45L; charEq value 95L]; Shape = IntValue }
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsCharPredicateBuiltins() && isCssParserSource ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_css_ident_char_ascii" value
            | _ -> failwithf "isIdentChar expected one argument, got %d" args.Length
        | _, "isIdentChar" when useFcsInlineCharPredicates() && isHtmlParserSource ->
            match args with
            | [value] -> { Expr = orMany [charLetterOrDigit value; charEq value 45L; charEq value 58L; charEq value 95L]; Shape = IntValue }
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
                    Shape = IntValue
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
        | _, "op_PipeLeft" ->
            match argExprs with
            | [fnExpr; valueExpr] -> lowerPipeRight env valueExpr fnExpr
            | _ -> failwithf "op_PipeLeft expected a function and value, got %d arguments" argExprs.Length
        | _, ("cssPeekToken" | "htmlPeekToken") when useFcsInlineParserTokenHelpers() ->
            match argExprs with
            | [stateExpr] ->
                tryLowerParserTokenPeekOrEof env stateExpr
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = UnknownValue }
                    | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length)
            | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length
        | _, ("cssAdvanceToken" | "htmlAdvanceToken") when useFcsInlineParserTokenHelpers() ->
            match argExprs with
            | [stateExpr] ->
                tryLowerParserTokenAdvanceOrEof env stateExpr
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = UnknownValue }
                    | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length)
            | _ -> failwithf "%s expected one argument, got %d" lastName argExprs.Length
        | name, "atEnd" when name = "atEnd" || name.EndsWith("ParserCombinators.atEnd", StringComparison.Ordinal) ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerAtEnd env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserAtEnd env stateExpr)
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = Map.tryFind lastName env.Values |> Option.defaultValue UnknownValue }
                    | _ -> failwithf "ParserCombinators.atEnd expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.atEnd expected one argument, got %d" argExprs.Length
        | name, "peek" when name = "peek" || name.EndsWith("ParserCombinators.peek", StringComparison.Ordinal) ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerPeek env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserPeek env stateExpr)
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = Map.tryFind lastName env.Values |> Option.defaultValue UnknownValue }
                    | _ -> failwithf "ParserCombinators.peek expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.peek expected one argument, got %d" argExprs.Length
        | name, "advance" when name = "advance" || name.EndsWith("ParserCombinators.advance", StringComparison.Ordinal) ->
            match argExprs with
            | [stateExpr] ->
                tryLowerLexerAdvance env stateExpr
                |> Option.orElseWith (fun () -> tryLowerParserAdvance env stateExpr)
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = Map.tryFind lastName env.Values |> Option.defaultValue UnknownValue }
                    | _ -> failwithf "ParserCombinators.advance expected one argument, got %d" argExprs.Length)
            | _ -> failwithf "ParserCombinators.advance expected one argument, got %d" argExprs.Length
        | _, "check" ->
            match argExprs with
            | [stateExpr; tokExpr] ->
                tryLowerParserCheck env stateExpr tokExpr
                |> Option.defaultWith (fun () ->
                    match loweredArgs with
                    | [state; tok] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr; tok.Expr]); Shape = UnknownValue }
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
                    | [state] -> { Expr = HL.Call(HL.Var(sourceIdent lastName), [state.Expr]); Shape = UnknownValue }
                    | _ -> failwithf "check expected one or two arguments, got %d" argExprs.Length)
            | _ -> failwithf "check expected two arguments, got %d" argExprs.Length
        | _, "op_ColonColon" ->
            lowerListCons env argExprs
        | _, "StringBuilder" ->
            { Expr = fsharpResizeArrayNew (); Shape = StringBuilderValue }
        | _, "ResizeArray" ->
            { Expr = fsharpResizeArrayNew (); Shape = ResizeArrayValue UnknownValue }
        | _, typeName when args.Length = 0 && Map.containsKey typeName env.Types.Unions ->
            { Expr = HL.Builtin(fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:__empty" typeName) [], []); Shape = UnknownValue }
        | _, "printfn"
        | _, "eprintfn"
        | _, "failwith"
        | _, "failwithf" ->
            { Expr = intLit 0L; Shape = IntValue }
        | _, "sprintf" ->
            match loweredArgs with
            | fmt :: _ -> { Expr = fmt.Expr; Shape = StringValue }
            | [] -> { Expr = stringLit ""; Shape = StringValue }
        | _, "IsDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_digit_ascii" value
            | _ -> failwithf "Char.IsDigit expected one argument, got %d" args.Length
        | _, "IsDigit" ->
            match args with
            | [value] -> { Expr = asciiRange value 48L 57L; Shape = IntValue }
            | _ -> failwithf "Char.IsDigit expected one argument, got %d" args.Length
        | _, "IsLetter" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_letter_ascii" value
            | _ -> failwithf "Char.IsLetter expected one argument, got %d" args.Length
        | _, "IsLetter" ->
            match args with
            | [value] ->
                { Expr = HL.Op(IOr W64, [asciiRange value 65L 90L; asciiRange value 97L 122L]); Shape = IntValue }
            | _ -> failwithf "Char.IsLetter expected one argument, got %d" args.Length
        | _, "IsLetterOrDigit" when useFcsCharPredicateBuiltins() ->
            match args with
            | [value] -> charPredicateBuiltin "fsharp_char_is_letter_or_digit_ascii" value
            | _ -> failwithf "Char.IsLetterOrDigit expected one argument, got %d" args.Length
        | _, "IsLetterOrDigit" ->
            match args with
            | [value] ->
                { Expr = HL.Op(IOr W64, [asciiRange value 48L 57L; HL.Op(IOr W64, [asciiRange value 65L 90L; asciiRange value 97L 122L])]); Shape = IntValue }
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
                    Shape = IntValue
                }
            | _ -> failwithf "Char.IsWhiteSpace expected one argument, got %d" args.Length
        | _, "TryParse" ->
            parseNumberTuple ()
        | _, "Parse" ->
            match loweredArgs with
            | [value] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt" [value.Expr]); Shape = IntValue }
            | _ -> failwithf "Parse expected one argument, got %d" loweredArgs.Length
        | _, "ToInt32" ->
            match loweredMethodArgs () with
            | [value] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt" [value.Expr]); Shape = IntValue }
            | [value; radix] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); Shape = IntValue }
            | args -> failwithf "Convert.ToInt32 expected one or two arguments, got %d" args.Length
        | _, "ToByte" ->
            match loweredMethodArgs () with
            | [value] -> { Expr = taggedNumberToRawInt value; Shape = IntValue }
            | [value; radix] ->
                { Expr = untagFromHiddenSlot "int64" (call "parseInt_radix" [value.Expr; dwTaggedInt radix.Expr]); Shape = IntValue }
            | args -> failwithf "Convert.ToByte expected one or two arguments, got %d" args.Length
        | _, "ConvertFromUtf32" ->
            match args with
            | [value] -> { Expr = call "str_fromCharCode" [dwTaggedInt value]; Shape = StringValue }
            | _ -> failwithf "Char.ConvertFromUtf32 expected one argument, got %d" args.Length
        | _, "byte"
        | _, "int" ->
            match loweredArgs with
            | [value] -> { Expr = taggedNumberToRawInt value; Shape = IntValue }
            | [] -> { Expr = intLit 0L; Shape = IntValue }
            | _ -> failwithf "%s expected one argument, got %d" lastName loweredArgs.Length
        | _, "string" ->
            match loweredArgs with
            | [value] when value.Shape = StringValue -> value
            | [value] -> { Expr = fsharpStringOfValue value; Shape = StringValue }
            | [] -> { Expr = stringLit ""; Shape = StringValue }
            | _ -> failwithf "string expected one argument, got %d" loweredArgs.Length
        | _, "min" ->
            numericMinMaxOrPartial (ICmp(W64, Lt)) 0L loweredArgs
        | _, "max" ->
            numericMinMaxOrPartial (ICmp(W64, Gt)) 2L loweredArgs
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
            | [value] -> { Expr = HL.Op(ICmp(W64, Eq), [value; intLit 0L]); Shape = IntValue }
            | _ -> failwithf "not expected one argument, got %d" args.Length
        | name, _ when name = "Option.get" || lastName = "get" ->
            match args with
            | [value] -> { Expr = lowerOptionGetValue value; Shape = UnknownValue }
            | _ -> failwithf "Option.get expected one argument, got %d" args.Length
        | name, _ when isOptionDefaultValue name lastName ->
            match loweredArgs with
            | [defaultValue; optionValue] -> lowerOptionDefaultValue defaultValue optionValue
            | _ -> failwithf "Option.defaultValue expected two arguments, got %d" loweredArgs.Length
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
            | [value] -> { Expr = lowerToListValue value; Shape = MapValue }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isSetOfListConversion name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerToListValue value; Shape = ListValue }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionIdentity name lastName ->
            match loweredArgs with
            | [value] -> value
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "rev" name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerListRevValue (lowerToListValue value); Shape = ListValue }
            | _ -> failwithf "List.rev expected one argument, got %d" loweredArgs.Length
        | name, _ when isCollectionOp "head" name lastName ->
            match loweredArgs with
            | [value] when value.Shape = ListValue -> { Expr = listHeadRaw value.Expr; Shape = UnknownValue }
            | [value] when isFSharpArrayShape value.Shape -> { Expr = arrayGetForShape value.Shape value.Expr (intLit 0L); Shape = arrayElementShape value.Shape }
            | [value] -> lowerTupleGet 0L value.Expr
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isCollectionOp "length" name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerLengthValue value; Shape = IntValue }
            | _ -> failwithf "%s expected one argument, got %d" funcName args.Length
        | name, _ when isArrayCollectionOp "tryHead" name lastName ->
            match loweredArgs with
            | [value] -> lowerArrayTryHeadValue value
            | _ -> failwithf "Array.tryHead expected one argument, got %d" loweredArgs.Length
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
        | name, _ when isCollectionOp "collect" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListCollect env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_collect"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_collect_fn" [listId] (lowerListCollectValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.collect expected two arguments, got %d" argExprs.Length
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
        | name, "tryFind" when name = "Map.tryFind" || name.EndsWith(".Map.tryFind", StringComparison.Ordinal) ->
            match argExprs with
            | [keyExpr; mapExpr] -> lowerMapTryFind env keyExpr mapExpr
            | _ -> failwithf "Map.tryFind expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "tryFind" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListFind env fnExpr listExpr true
            | [fnExpr] ->
                let listId = freshIdent "partial_list_tryfind"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_tryfind_fn" [listId] (lowerListFindValue env fnExpr source true).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.tryFind expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "skipWhile" name lastName ->
            match argExprs with
            | [fnExpr; listExpr] -> lowerListSkipWhile env fnExpr listExpr
            | [fnExpr] ->
                let listId = freshIdent "partial_list_skipwhile"
                let source = { Expr = HL.Var listId; Shape = UnknownValue }
                { Expr = closureValue "partial_list_skipwhile_fn" [listId] (lowerListSkipWhileValue env fnExpr source).Expr; Shape = UnknownValue }
            | _ -> failwithf "List.skipWhile expected two arguments, got %d" argExprs.Length
        | name, _ when isCollectionOp "isEmpty" name lastName ->
            match loweredArgs with
            | [value] -> { Expr = lowerIsEmptyValue value; Shape = IntValue }
            | _ -> failwithf "List.isEmpty expected one argument, got %d" args.Length
        | name, _ when isStringConcat name lastName ->
            match loweredArgs with
            | [sep; values] -> { Expr = call "method_arr_join" [lowerToArrayValue values; sep.Expr]; Shape = StringValue }
            | _ -> failwithf "String.concat expected two arguments, got %d" loweredArgs.Length
        | name, _ when name = "Set.contains" ->
            match argExprs with
            | [itemExpr; setExpr] -> lowerListContains env itemExpr setExpr
            | _ -> failwithf "Set.contains expected two arguments, got %d" argExprs.Length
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
            lowerStandaloneUnionConstruction env caseName argExprs
        | name, _ when name.EndsWith("Native.load64", StringComparison.Ordinal) || name = "load64" ->
            failwith "Native.load64 is intentionally unsupported: DOM/layout data must live in the shared JS/F# heap representation"
        | name, _ when name.EndsWith("Native.store64", StringComparison.Ordinal) || name = "store64" ->
            match args with
            | [addr; value] -> { Expr = HL.Store(W64, addr, value); Shape = IntValue }
            | _ -> failwithf "Native.store64 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.store32", StringComparison.Ordinal) || name = "store32" ->
            match args with
            | [addr; value] -> { Expr = HL.Store(W32, addr, value); Shape = IntValue }
            | _ -> failwithf "Native.store32 expected two arguments, got %d" args.Length
        | name, _ when name.EndsWith("Native.dwIndexOf", StringComparison.Ordinal) || lastName = "dwIndexOf" ->
            match args with
            | [source; needle; fromIndex] ->
                {
                    Expr = dwUntagInt (call "method_str_indexOf" [source; needle; dwTaggedInt fromIndex])
                    Shape = IntValue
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
                    Shape = IntValue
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
                    Shape = IntValue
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
        | _, "op_Multiply" -> numericBinary (IMul W64) 2L loweredArgs
        | _, "op_Division" -> numericBinary (IDiv W64) 3L loweredArgs
        | _, "op_Modulus" -> numericBinary (IRem W64) 4L loweredArgs
        | _, "op_UnaryNegation" -> { Expr = unaryNeg (); Shape = IntValue }
        | _, "op_Equality" ->
            match loweredArgs with
            | [a; b] -> { Expr = eqExpr a b; Shape = IntValue }
            | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length
        | _, "op_Inequality" ->
            match loweredArgs with
            | [a; b] -> { Expr = neqExpr a b; Shape = IntValue }
            | _ -> failwithf "Operator %s expected two arguments, got %d" funcName loweredArgs.Length
        | _, "op_LessThan" -> numericCompare (ICmp(W64, Lt)) 0L loweredArgs
        | _, "op_LessThanOrEqual" -> numericCompare (ICmp(W64, Le)) 1L loweredArgs
        | _, "op_GreaterThan" -> numericCompare (ICmp(W64, Gt)) 2L loweredArgs
        | _, "op_GreaterThanOrEqual" -> numericCompare (ICmp(W64, Ge)) 3L loweredArgs
        | _, "op_BooleanAnd" -> { Expr = booleanAnd (); Shape = IntValue }
        | _, "op_BooleanOr" -> { Expr = booleanOr (); Shape = IntValue }
        | _, "op_BitwiseAnd" -> { Expr = binary (IAnd W64); Shape = IntValue }
        | _, "op_BitwiseOr" -> { Expr = binary (IOr W64); Shape = IntValue }
        | _, "op_ExclusiveOr" -> { Expr = binary (IXor W64); Shape = IntValue }
        | _, "op_LeftShift" -> { Expr = binary (IShl W64); Shape = IntValue }
        | _, "op_RightShift" -> { Expr = binary (IShr W64); Shape = IntValue }
        | _ ->
            match tryLowerInstanceMethod env funcExpr lastName argExprs with
            | Some lowered -> lowered
            | None ->
                {
                    Expr = HL.Call(HL.Var(sourceIdent lastName), args)
                    Shape = Map.tryFind lastName env.Values |> Option.defaultValue UnknownValue
                }

    wrapLambdaBindings result

and private lowerStandaloneUnionConstruction env caseName argExprs =
    let unionName =
        env.Types.UnionCases
        |> Map.find caseName
    let unionShape = env.Types.Unions |> Map.find unionName
    let caseShape: UnionCaseShape =
        unionShape.Cases
        |> List.find (fun case -> case.Name = caseName)
    let objId = freshIdent "union"
    let argExprs = expandTupledArgs caseShape.Fields.Length argExprs
    let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
    if argValues.Length <> caseShape.Fields.Length then
        failwithf "Union case '%s' expected %d fields, got %d" caseName caseShape.Fields.Length argValues.Length
    if isCompactPrivateUnion unionName then
        {
            Expr =
                if List.isEmpty caseShape.Fields && useFSharpImmediateNullaryUnions() then
                    intLit (smi caseShape.Tag)
                else
                    fsharpUnionNew env.Types unionName caseShape (intLit (smi caseShape.Tag) :: (argValues |> List.map _.Expr))
            Shape = UnionValue unionName
        }
    else
        let sets =
            [ yield (call "hidden_slot_set" [HL.Var objId; intLit unionShape.TagSlot; intLit (smi caseShape.Tag)])
              for field, value in List.zip caseShape.Fields argValues do
                  yield (call "hidden_slot_set" [HL.Var objId; intLit field.Slot; tagForHiddenSlot field.TypeName value.Expr]) ]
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
    env.Types.UnionCases
    |> Map.tryFind caseName
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun caseShape -> caseShape.Name = caseName && List.isEmpty caseShape.Fields)
            |> Option.map (fun caseShape ->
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
                    })))

and private lowerRecordConstruction env expr =
    let _, fields = unionCaseAndFields expr
    let copyValue =
        tryRecordCopyExpr fields
        |> Option.map (lowerExprWithShape env)
    let copyRecord =
        copyValue
        |> Option.bind (fun value ->
            match value.Shape with
            | RecordValue recordName -> Map.tryFind recordName env.Types.Records
            | _ -> None)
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
    let record =
        let hints = recordFields |> List.choose (fun (recordHint, _, _) -> recordHint) |> List.distinct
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
            failwithf "Record expression mixed field qualifiers: %s" (String.concat ", " hints)
        |> Option.defaultWith (fun () ->
            let copyShape =
                copyValue
                |> Option.map (fun value -> sprintf "%A" value.Shape)
                |> Option.defaultValue "<none>"
            failwithf "No record type matches fields {%s}; copyShape=%s; exprFields=%s" (String.concat ", " fieldNames) copyShape (describeFields fields))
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
            let value = lowerExprWithShape env fieldExpr
            tagForHiddenSlot field.TypeName value.Expr
        let compactNew (baseValue: HL.Expr option) =
            record.Fields
            |> List.map (fun field ->
                match Map.tryFind field.Name byName, baseValue with
                | Some fieldExpr, _ -> lowerUpdatedField field fieldExpr
                | None, Some baseExpr -> recordFieldRawGet record field baseExpr
                | None, None -> lowerUpdatedField field (requireFreshField field))
            |> fsharpRecordNew env.Types record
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
                let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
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
                          tagForHiddenSlot caseField.TypeName value.Expr
                      ]) ]
            | Some unionShape, _ ->
                let value = lowerExprWithShape env fieldExpr
                [ yield lowerUnionProjectionCopy (HL.Var objId) record field unionShape value.Expr (intLit 0L) ]
            | None, _ ->
                let value = lowerExprWithShape env fieldExpr
                let tagged = tagForHiddenSlot field.TypeName value.Expr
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

and private lowerLongIdentSet env expr =
    let _, fields = unionCaseAndFields expr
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
        HL.Set(sourceIdent localName, value.Expr)
    | [baseName; fieldName] ->
        let recordAndField =
            match Map.tryFind baseName env.Values with
            | Some(RecordValue recordName) ->
                let record = env.Types.Records |> Map.find recordName
                Some(record, fieldByName fieldName record)
            | _ ->
                tryUniqueRecordField env.Types fieldName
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
                tagForHiddenSlot field.TypeName value.Expr,
                emitIgnored
                    (recordFieldSet record field (HL.Var(sourceIdent baseName)) (HL.Var taggedId))
                    (intLit 0L))
        | Some(record, field) ->
            match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env rhs with
            | Some _unionShape, Some(_, caseShape, argExprs) ->
                let argExprs = expandTupledArgs caseShape.Fields.Length argExprs
                let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
                let sets =
                    [ yield (call "hidden_slot_set" [
                            HL.Var(sourceIdent baseName)
                            intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                            intLit (smi caseShape.Tag)
                        ])
                      for i, (caseField, value) in List.zip caseShape.Fields argValues |> List.indexed do
                          yield (call "hidden_slot_set" [
                              HL.Var(sourceIdent baseName)
                              intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                              tagForHiddenSlot caseField.TypeName value.Expr
                          ]) ]
                List.foldBack emitIgnored sets (intLit 0L)
            | Some unionShape, _ ->
                let value = lowerExprWithShape env rhs
                lowerUnionProjectionCopy (HL.Var(sourceIdent baseName)) record field unionShape value.Expr (intLit 0L)
            | None, _ ->
                let value = lowerExprWithShape env rhs
                let taggedId = freshIdent "field_value"
                let stores =
                    [ yield recordFieldSet record field (HL.Var(sourceIdent baseName)) (HL.Var taggedId) ]
                HL.Let(
                    [taggedId],
                    tagForHiddenSlot field.TypeName value.Expr,
                    List.foldBack emitIgnored stores (intLit 0L))
        | None ->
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
    HL.Set(sourceIdent name, value.Expr)

and private tryKnownUnionCase env caseText =
    env.Types.UnionCases
    |> Map.tryFind caseText
    |> Option.bind (fun unionName ->
        env.Types.Unions
        |> Map.tryFind unionName
        |> Option.bind (fun unionShape ->
            unionShape.Cases
            |> List.tryFind (fun caseShape -> caseShape.Name = caseText)
            |> Option.map (fun caseShape -> unionShape, caseShape)))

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

and private tryPatternTupleElements pat =
    match pat with
    | PatTuple elems -> Some elems
    | PatAnd [inner] -> tryPatternTupleElements inner
    | _ -> None

and private expandPatternTupleArgs expectedCount args =
    match args with
    | [PatWild] when expectedCount > 1 ->
        List.replicate expectedCount PatWild
    | [PatNamed "_"] when expectedCount > 1 ->
        List.replicate expectedCount PatWild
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
        |> List.mapi (fun i elem -> lowerPatternAgainst env (fsharpPackedFieldGet value (int64 i)) elemShapes.[i] elem)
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
        lowerListPatternAgainst env value pat
    | PatUnion(caseText, args) when caseText = "Some" ->
        let valueArg = lowerOptionGetValue value
        let loweredArgs =
            match args with
            | [] -> []
            | [arg] -> [lowerPatternAgainst env valueArg UnknownValue arg]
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
    | PatUnion(caseText, args) ->
        match tryKnownUnionCase env caseText with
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
                    let fieldValue =
                        if isCompactPrivateUnion unionShape.Name then
                            compactUnionField value i
                        else
                            untagFromHiddenSlot
                                field.TypeName
                                (hiddenSlotGet value field.Slot)
                    lowerPatternAgainst env fieldValue (shapeOfType env.Types field.TypeName) arg)
            let lowered = combineLoweredPatterns loweredFields
            {
                Tests = privateUnionCaseTest unionShape caseShape value :: lowered.Tests
                Bindings = lowered.Bindings
            }
        | None ->
            failwithf "Unknown union case pattern '%s'" caseText
    | PatOr alternatives ->
        let loweredAlternatives = alternatives |> List.map (lowerPatternAgainst env value shape)
        if loweredAlternatives |> List.exists (fun lowered -> not (List.isEmpty lowered.Bindings)) then
            failwith "Or-pattern binders are not supported by the FCS lowering spike"
        {
            Tests = [loweredAlternatives |> List.map (fun lowered -> lowerPatternTest lowered.Tests) |> lowerPatternOrTest]
            Bindings = []
        }
    | PatAnd parts ->
        parts
        |> List.map (lowerPatternAgainst env value shape)
        |> combineLoweredPatterns

and private lowerListPatternAgainst env source pat =
    match pat with
    | PatWild ->
        { Tests = []; Bindings = [] }
    | PatNamed name when name = "_" ->
        { Tests = []; Bindings = [] }
    | PatNamed name ->
        {
            Tests = []
            Bindings = [{ Name = name; Value = source; Shape = ListValue }]
        }
    | PatListEmpty ->
        {
            Tests = [listIsEmptyRaw source]
            Bindings = []
        }
    | PatListCons(headPat, tailPat) ->
        let head =
            lowerPatternAgainst env (listHeadUnchecked source) UnknownValue headPat
        let tail =
            lowerListPatternAgainst env (listTailUnchecked source) tailPat
        {
            Tests = listIsConsRaw source :: head.Tests @ tail.Tests
            Bindings = head.Bindings @ tail.Bindings
        }
    | _ ->
        lowerPatternAgainst env source ListValue pat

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
            let valueOnSuccess =
                if isFloatTryParse then parsed
                else untagFromHiddenSlot "int64" parsed
            let valueOnFailure =
                if isFloatTryParse then HL.Lit(HL.LFloat 0.0)
                else intLit 0L

            let rec lowerTryParsePattern pat =
                match pat with
                | PatWild ->
                    Some { Tests = []; Bindings = [] }
                | PatNamed name when name = "_" ->
                    Some { Tests = []; Bindings = [] }
                | PatTuple [okPat; valuePat] ->
                    [
                        lowerPatternAgainst env ok IntValue okPat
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
                            failwith "Or-pattern binders are not supported by the FCS lowering spike"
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
                            failwith "Or-pattern binders are not supported by the FCS lowering spike"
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
    | Some(baseName, record, field) when not (isCompactPrivateRecord record.Name) ->
        let unionShape =
            env.Types.Unions
            |> Map.tryFind field.TypeName
            |> Option.defaultWith (fun () -> failwithf "Matched field '%s.%s' is not union-valued" record.Name field.Name)
        let tagId = freshIdent "du_tag"
        let parseClause clause =
            let _, clauseFields = unionCaseAndFields clause
            let pat = tryField "pat" clauseFields |> Option.defaultWith (fun () -> failwith "Match clause had no pat")
            let result = tryField "resultExpr" clauseFields |> Option.defaultWith (fun () -> failwith "Match clause had no resultExpr")
            let names = collectIdentTexts pat
            match names with
            | caseName :: binders ->
                let caseShape =
                    unionShape.Cases
                    |> List.tryFind (fun case -> case.Name = caseName)
                    |> Option.defaultWith (fun () -> failwithf "Unknown union case '%s' in match on '%s.%s'" caseName record.Name field.Name)
                Some(caseShape, binders, result)
            | [] when caseName pat = "Wild" ->
                None
            | [] ->
                failwithf "Unsupported match pattern '%s'" (caseName pat)
        let bindCaseFields (caseShape: UnionCaseShape) binders resultExpr =
            let binders =
                binders
                |> List.filter (fun name -> name <> "_")
            let binderFields =
                binders
                |> List.mapi (fun i name ->
                    match caseShape.Fields |> List.tryItem i with
                    | Some field -> name, i, field
                    | None -> failwithf "Pattern for case '%s' binds too many fields" caseShape.Name)
            let envWithBinders =
                (env, binderFields)
                ||> List.fold (fun acc (name, _, field) ->
                    {
                        acc with
                            Locals = Set.add name acc.Locals
                            Values = Map.add name (shapeOfType env.Types field.TypeName) acc.Values
                    })
            let result = lowerExpr envWithBinders resultExpr
            let fieldLoads =
                binderFields
                |> List.map (fun (name, i, caseField) ->
                    name,
                    untagFromHiddenSlot
                        caseField.TypeName
                        (hiddenSlotGet
                            (HL.Var(sourceIdent baseName))
                            (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)))
            List.foldBack (fun (name, value) body -> HL.Let([sourceIdent name], value, body)) fieldLoads result
        let rec build clauses =
            match clauses with
            | [] -> intLit 0L
            | clause :: rest ->
                match parseClause clause with
                | None -> lowerExpr env (tryField "resultExpr" (unionCaseAndFields clause |> snd) |> Option.defaultWith (fun () -> failwith "Wildcard clause had no resultExpr"))
                | Some(caseShape, binders, resultExpr) ->
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Eq), [HL.Var tagId; intLit (smi caseShape.Tag)]),
                        bindCaseFields caseShape binders resultExpr,
                        build rest)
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
    let name, paramInfos, headReturnTypeName = parseBindingHead headPat
    let returnInfoTypeName =
        tryField "returnInfo" fields
        |> Option.bind optionValue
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
    let returnTypeName = returnInfoTypeName |> Option.orElse headReturnTypeName
    let args = paramInfos |> List.map fst
    {
        Name = name
        Params = args
        ParamTypeNames = paramInfos |> List.map snd
        ReturnTypeName = returnTypeName
        HeadPat = headPat
        Body = expr
        IsFunction = bindingHeadIsFunction headPat
    }

let private isConstantExpr (expr: HL.Expr) =
    match expr with
    | HL.Lit(HL.LInt n) -> Some n
    | _ -> None

let private collectModuleBindings parseTree =
    let rec walk value =
        if isNull value || isPrimitiveLike value then
            []
        else
            match tryAsList value with
            | Some xs -> xs |> List.collect walk
            | None when isUnion value ->
                let fullName = value.GetType().FullName
                let cname, fields = unionCaseAndFields value
                if fullName.Contains("SynModuleDecl", StringComparison.Ordinal) then
                    match cname with
                    | "Let" ->
                        fields
                        |> List.choose (snd >> tryAsList)
                        |> List.tryFind (fun xs -> xs |> List.exists (fun x -> not (isNull x) && x.GetType().FullName.Contains("SynBinding", StringComparison.Ordinal)))
                        |> Option.defaultValue []
                    | "NestedModule" ->
                        let names = collectIdentTexts value
                        if names |> List.exists ((=) "Native") then []
                        else fields |> List.collect (snd >> walk)
                    | _ -> fields |> List.collect (snd >> walk)
                else
                    fields |> List.collect (snd >> walk)
            | None -> childrenOf value |> List.collect walk
    walk parseTree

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

let private parseWithFcsMany paths =
    match paths with
    | [path] -> parseWithFcs path
    | _ -> paths |> List.map parseWithFcs :> obj

module Scan =
    let private supportedExprCases =
        set [
            "App"
            "Const"
            "ArrayOrList"
            "ArrayOrListComputed"
            "DotGet"
            "DotIndexedGet"
            "ForEach"
            "Ident"
            "IfThenElse"
            "IdentSet"
            "IndexRange"
            "Lambda"
            "LetOrUse"
            "LongIdent"
            "LongIdentSet"
            "Match"
            "MatchLambda"
            "Paren"
            "Record"
            "Sequential"
            "SynExprRecordField"
            "TypeApp"
            "TryWith"
            "Tuple"
            "Typed"
            "While"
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
             && Set.contains cname (set ["Record"; "SynExprRecordField"; "LongIdentSet"; "Match"; "MatchLambda"; "DotGet"; "DotIndexedGet"; "ArrayOrList"; "ArrayOrListComputed"; "Tuple"; "Lambda"; "TryWith"; "App"; "LongIdent"; "TypeApp"; "ForEach"; "IndexRange"]))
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

let private pruneSelectedEntryFunctions entryName functions =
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
    visit entryName
    functions
    |> List.mapi (fun i ((name, _, _, _) as binding) -> i, Ident.name name, binding)
    |> List.choose (fun (i, name, binding) ->
        match Map.tryFind name latestByName with
        | Some(latestIndex, _) when latestIndex = i && visited.Contains name -> Some binding
        | _ -> None)

let private addLiteralStringMapLookupHelper
    (functions: ResizeArray<Ident.Ident * Ident.Ident list * Ident.Ident option * HL.Expr>)
    topName
    expr
    shape =
    match useFcsLiteralStringMapHelper(), shape, tryStringLiteralMapEntries expr with
    | false, _, _ ->
        ()
    | true, MapValue, Some entries ->
        let helperName = literalMapLookupHelperName topName
        if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = helperName)) then
            let keyId = sourceIdent (helperName + "_key")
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
                        entries
            functions.Add(sourceIdent helperName, [keyId], None, helper.Expr)
    | _, _, _ ->
        ()

let private buildHighLang parseTree =
    let rawBindings = collectModuleBindings parseTree |> List.map parseBinding
    let typeShapes = collectTypeShapes parseTree
    let mutable constants = Map.empty
    let mutable topValues = Map.empty
    let mutable topValueExprs = Map.empty
    let topValueBindings = ResizeArray<_>()
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let paramValues = bindingParamValues typeShapes binding []
        let env = {
            Constants = constants
            TopValues = topValueExprs
            Locals = Set.ofList binding.Params
            Values = Map.fold (fun acc k v -> Map.add k v acc) topValues paramValues
            Types = typeShapes
        }
        let lowered =
            tryLowerParserHelperBody env binding
            |> Option.defaultWith (fun () -> lowerExprWithShape env binding.Body)
        let body = lowered.Expr |> HighLangOptimize.optimizeExpr
        let bindingShape = mergeBindingReturnShape typeShapes binding lowered.Shape
        match binding.IsFunction, binding.Params, isConstantExpr body with
        | false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | false, [], None ->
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
    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = "render")) then
        failwith "No top-level render function was lowered"

    let mainBody =
        let body = HL.Return [HL.Call(HL.Var(sourceIdent "render"), [])]
        if useFcsSccFunctionGroups() then
            wrapFunctionBindingsByScc functions body
        else
            HL.LetRec(functions |> Seq.toList, body)
    let main =
        topValueBindings
        |> Seq.toList
        |> List.foldBack (fun (name, value) body -> HL.Let([name], value, body)) <| mainBody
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

let private buildHighLangEntry parseTree entryName args =
    let rawBindings = collectModuleBindings parseTree |> List.map parseBinding
    let typeShapes = collectTypeShapes parseTree
    let mutable constants = Map.empty
    let mutable topValues = Map.empty
    let mutable topValueExprs = Map.empty
    let topValueBindings = ResizeArray<_>()
    let functions = ResizeArray<_>()
    let argShapes =
        args
        |> List.map (function
            | HL.Lit(HL.LString _) -> StringValue
            | HL.Lit(HL.LInt _) -> IntValue
            | _ -> UnknownValue)

    for binding in rawBindings do
        let paramValues =
            if binding.Name = entryName then
                bindingParamValues typeShapes binding argShapes
            else
                bindingParamValues typeShapes binding []
        let env = {
            Constants = constants
            TopValues = topValueExprs
            Locals = Set.ofList binding.Params
            Values = Map.fold (fun acc k v -> Map.add k v acc) topValues paramValues
            Types = typeShapes
        }
        let lowered =
            tryLowerParserHelperBody env binding
            |> Option.defaultWith (fun () -> lowerExprWithShape env binding.Body)
        let body = lowered.Expr |> HighLangOptimize.optimizeExpr
        let bindingShape = mergeBindingReturnShape typeShapes binding lowered.Shape
        match binding.IsFunction, binding.Params, isConstantExpr body with
        | false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | false, [], None ->
            topValues <- Map.add binding.Name bindingShape topValues
            topValueExprs <- Map.add binding.Name (body, bindingShape) topValueExprs
            topValueBindings.Add(sourceIdent binding.Name, body)
            addLiteralStringMapLookupHelper functions binding.Name body bindingShape
        | _ ->
            topValues <- Map.add binding.Name bindingShape topValues
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = entryName)) then
        failwithf "No top-level %s function was lowered" entryName

    let reachableFunctions = pruneSelectedEntryFunctions entryName (functions |> Seq.toList)
    let mainBody =
        let body = HL.Return [HL.Call(HL.Var(sourceIdent entryName), args)]
        if useFcsSccFunctionGroups() then
            wrapFunctionBindingsByScc reachableFunctions body
        else
            HL.LetRec(reachableFunctions, body)
    let liveTopValues =
        liveTopValueBindings (topValueBindings |> Seq.toList) mainBody
    let main =
        liveTopValues
        |> List.foldBack (fun (name, value) body -> HL.Let([name], value, body)) <| mainBody
    let module' : HL.Module = { Main = main }
    HighLangOptimize.optimizeModule module'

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
    let rawBindings = collectModuleBindings parseTree |> List.map parseBinding
    let typeShapes = collectTypeShapes parseTree
    let mutable constants = Map.empty
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let values =
            bindingParamValues typeShapes binding []
            |> Map.map (fun p existing ->
                let shape =
                    if binding.Name = "layout" && p = "node" then RecordValue "DomNode"
                    else existing
                shape)
        let env = {
            Constants = constants
            TopValues = Map.empty
            Locals = Set.ofList binding.Params
            Values = values
            Types = typeShapes
        }
        let body =
            (tryLowerParserHelperBody env binding
             |> Option.map _.Expr
             |> Option.defaultWith (fun () -> lowerExpr env binding.Body))
            |> HighLangOptimize.optimizeExpr
        match binding.IsFunction, binding.Params, isConstantExpr body with
        | false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | _ ->
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = "layout")) then
        failwith "Shared DOM API smoke requires a top-level layout function"

    let rootId = sourceIdent "__dom_layout_root"
    let main =
        HL.LetRec(
            functions |> Seq.toList,
            HL.Let(
                [rootId],
                initDomRootIR typeShapes,
                HL.Return [HL.Call(HL.Var(sourceIdent "layout"), [HL.Var rootId])]))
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
    let rawBindings = collectModuleBindings parseTree |> List.map parseBinding
    let typeShapes = collectTypeShapes parseTree
    let mutable constants = Map.empty
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let values =
            bindingParamValues typeShapes binding []
            |> Map.map (fun p existing ->
                let shape =
                    if binding.Name = "layout" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "documentTick" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "drainHooks" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "parseDocument" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "applyElementStyle" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "applyStyles" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "layoutChildren" && p = "node" then RecordValue DomSchema.DomNode.typeName
                    else existing
                shape)
        let env = {
            Constants = constants
            TopValues = Map.empty
            Locals = Set.ofList binding.Params
            Values = values
            Types = typeShapes
        }
        let body =
            (tryLowerParserHelperBody env binding
             |> Option.map _.Expr
             |> Option.defaultWith (fun () -> lowerExpr env binding.Body))
            |> HighLangOptimize.optimizeExpr
        match binding.IsFunction, binding.Params, isConstantExpr body with
        | false, [], Some n ->
            constants <- Map.add binding.Name n constants
        | _ ->
            let paramIds = binding.Params |> List.map sourceIdent
            functions.Add(sourceIdent binding.Name, paramIds, None, body)

    if not (functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = "layout")) then
        failwith "Document-world smoke requires a top-level layout function"
    let entryName =
        if functions |> Seq.exists (fun (name, _, _, _) -> Js.IR.Ident.name name = "documentTick") then
            "documentTick"
        else
            "layout"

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

let private usage () =
    eprintfn "usage:"
    eprintfn "  FcsLayoutCompiler <input.fs> <output.mc>"
    eprintfn "  FcsLayoutCompiler --scan <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-shapes <input.fs>"
    eprintfn "  FcsLayoutCompiler --check-pinned-contracts"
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
    eprintfn "  FcsLayoutCompiler --diagnose-fcs-parser-entry-many <entry> <fixture> <iterations> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-linear-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-low-entry-many <entry> <fixture> <iterations> <filter> <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --benchmark-document-world <input.fs> [iterations]"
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
        | [| "--benchmark-document-world"; input |] ->
            benchmarkDocumentWorld input 1
        | [| "--benchmark-document-world"; input; iterations |] ->
            benchmarkDocumentWorld input (parseIterations iterations)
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
        1

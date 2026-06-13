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
}

type ValueShape =
    | UnknownValue
    | RecordValue of string
    | UnionValue of string
    | IntValue
    | StringValue

type LowerEnv = {
    Constants: Map<string, int64>
    Locals: Set<string>
    Values: Map<string, ValueShape>
    Types: TypeShapes
}

type Binding = {
    Name: string
    Params: string list
    Body: obj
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
    | "Bool", Some (:? bool as b) -> HL.Lit(HL.LBool b)
    | "String", Some (:? string as s) -> HL.Lit(HL.LString s)
    | "Null", _ -> HL.Lit(HL.LInt(int64 Js.Value.Tagged.jsNull))
    | "Unit", _ -> HL.Lit(HL.LInt 0L)
    | _ -> failwithf "Unsupported F# constant: %s" case

let private sourceIdent name = Js.IR.Ident.src name

let private emptyTypeShapes = {
    Records = Map.empty
    Unions = Map.empty
    UnionCases = Map.empty
}

let private smi (value: int64) =
    (value <<< 3) ||| Js.IR.Types.Tag.Smi

let private intLit value =
    HL.Lit(HL.LInt value)

let private stringLit value =
    HL.Lit(HL.LString value)

let private call name args =
    HL.Builtin(name, args)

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
    collectIdentTexts value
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
            |> Option.bind List.tryHead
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

let private isIntType typeName =
    typeName = "int64" || typeName = "int" || typeName = "int32"

let private shapeOfType (types: TypeShapes) typeName =
    if isIntType typeName then IntValue
    elif typeName = "string" then StringValue
    elif Map.containsKey typeName types.Records then RecordValue typeName
    elif Map.containsKey typeName types.Unions then UnionValue typeName
    else UnknownValue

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

let mutable private freshCounter = 0

let private freshIdent prefix =
    freshCounter <- freshCounter + 1
    sourceIdent (sprintf "__fcs_%s_%d" prefix freshCounter)

let private unitConst expr =
    caseName expr = "Const"
    && (unionCaseAndFields expr |> snd |> List.head |> snd |> caseName) = "Unit"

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

let private tryFieldAccess (env: LowerEnv) expr =
    match tryLongIdentParts expr with
    | Some [baseName; fieldName] ->
        match Map.tryFind baseName env.Values with
        | Some(RecordValue recordName) ->
            env.Types.Records
            |> Map.tryFind recordName
            |> Option.bind (fun record ->
                record.Fields
                |> List.tryFind (fun field -> field.Name = fieldName)
                |> Option.map (fun field -> baseName, record, field))
        | _ -> None
    | _ -> None

let private parseRecordExprField value =
    let _, fields = unionCaseAndFields value
    let fieldName =
        tryField "fieldName" fields
        |> Option.bind (tupleItem 1)
        |> Option.map collectIdentTexts
        |> Option.bind List.tryLast
        |> Option.defaultWith (fun () -> failwithf "Record field had no field name; fields=%s" (describeFields fields))
    let fieldExpr =
        tryField "expr" fields
        |> Option.bind optionValue
        |> Option.defaultWith (fun () -> failwithf "Record field '%s' had no expression" fieldName)
    fieldName, fieldExpr

let private fieldByName name (record: RecordShape) =
    record.Fields
    |> List.tryFind (fun field -> field.Name = name)
    |> Option.defaultWith (fun () -> failwithf "Unknown field '%s' on record '%s'" name record.Name)

let private findRecordForFields (types: TypeShapes) fieldNames =
    let wanted = Set.ofList fieldNames
    types.Records
    |> Map.toSeq
    |> Seq.tryPick (fun (_, record) ->
        let actual = record.Fields |> List.map _.Name |> Set.ofList
        if actual = wanted then Some record else None)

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

let private dwJsNullLit =
    intLit (int64 Js.Value.Tagged.jsNull)

let private dwSmiLit value =
    intLit (smi value)

let private dwTaggedInt value =
    tagForHiddenSlot "int64" value

let private dwUntagInt value =
    untagFromHiddenSlot "int64" value

let private dwHiddenSet obj slot value =
    call "hidden_slot_set" [obj; intLit slot; value]

let private dwObjectSet obj name value =
    call "obj_set_by_val" [obj; stringLit name; value]

let private dwSeqEffects effects result =
    List.foldBack emitIgnored effects result

let private dwEq left right =
    HL.Op(ICmp(W64, Eq), [left; right])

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
        HL.If(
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
        call "hidden_slot_get" [parent; intLit DomSchema.DomNode.firstChildSlot],
        HL.Let(
            [lastChild],
            call "hidden_slot_get" [parent; intLit DomSchema.DomNode.lastChildSlot],
            dwSeqEffects effects child))

let rec private lowerExpr (env: LowerEnv) (expr: obj) : HL.Expr =
    (lowerExprWithShape env expr).Expr

and private lowerExprWithShape (env: LowerEnv) (expr: obj) : LoweredExpr =
    let lower = lowerExpr env
    let cname = caseName expr
    match cname with
    | "Const" ->
        let _, fields = unionCaseAndFields expr
        let lit = literalOfConst (fields.[0] |> snd)
        let shape =
            match lit with
            | HL.Lit(HL.LInt _) -> IntValue
            | HL.Lit(HL.LString _) -> StringValue
            | _ -> UnknownValue
        { Expr = lit; Shape = shape }
    | "Null" ->
        { Expr = intLit (int64 Js.Value.Tagged.jsNull); Shape = UnknownValue }
    | "Ident" ->
        match collectIdentTexts expr with
        | name :: _ when not (Set.contains name env.Locals) && Map.containsKey name env.Constants ->
            { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
        | name :: _ ->
            { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
        | [] -> failwith "Identifier expression had no identifier text"
    | "LongIdent" ->
        match tryFieldAccess env expr with
        | Some(baseName, _record, field) when Map.containsKey field.TypeName env.Types.Unions ->
            failwithf "Union-valued field '%s.%s' can only be lowered as a projected match/set in this spike" baseName field.Name
        | Some(baseName, _record, field) ->
            let raw = call "hidden_slot_get" [HL.Var(sourceIdent baseName); intLit field.Slot]
            {
                Expr = untagFromHiddenSlot field.TypeName raw
                Shape = shapeOfType env.Types field.TypeName
            }
        | None ->
            let name = collectIdentTexts expr |> List.tryLast |> Option.defaultWith (fun () -> failwith "LongIdent had no identifiers")
            if not (Set.contains name env.Locals) && Map.containsKey name env.Constants then
                { Expr = HL.Lit(HL.LInt env.Constants.[name]); Shape = IntValue }
            else
                { Expr = HL.Var(sourceIdent name); Shape = Map.tryFind name env.Values |> Option.defaultValue UnknownValue }
    | "Paren"
    | "Typed" ->
        lowerExprWithShape env (firstExprField expr)
    | "LetOrUse" ->
        { Expr = lowerLetOrUse env expr; Shape = UnknownValue }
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
            | Some null -> HL.Lit(HL.LInt 0L)
            | Some e -> lower e
            | None ->
                match exprChildFields expr |> List.tryItem 2 with
                | Some(_, e) -> lower e
                | None -> HL.Lit(HL.LInt 0L)
        { Expr = HL.If(lower cond, lower thn, els); Shape = UnknownValue }
    | "App" ->
        lowerApplication env expr
    | "Record" ->
        lowerRecordConstruction env expr
    | "LongIdentSet" ->
        { Expr = lowerLongIdentSet env expr; Shape = UnknownValue }
    | "Match" ->
        { Expr = lowerMatch env expr; Shape = UnknownValue }
    | _ ->
        failwithf "Unsupported F# expression case '%s'. This is a frontend gap, not a source-language restriction." cname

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
    let rec lowerBindings env bindings =
        match bindings with
        | [] -> lowerExpr env body
        | binding :: rest ->
            let b = parseBinding binding
            match b.Params with
            | [] ->
                let value = lowerExprWithShape env b.Body
                let env' = {
                    env with
                        Locals = Set.add b.Name env.Locals
                        Values = Map.add b.Name value.Shape env.Values
                }
                HL.Let([sourceIdent b.Name], value.Expr, lowerBindings env' rest)
            | _ ->
                failwithf "Local function '%s' is not lowered yet; keep helpers top-level for this spike" b.Name
    lowerBindings env bindings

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
        | _ ->
            collectIdentTexts expr
            |> function
               | [] -> None
               | names -> Some(String.concat "." names)
    go expr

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

and private lowerApplication env expr =
    let funcExpr, argExprs = flattenApplication expr
    let loweredArgs =
        argExprs
        |> List.filter (unitConst >> not)
        |> List.map (lowerExprWithShape env)
    let args = loweredArgs |> List.map _.Expr
    let funcName = expressionName funcExpr |> Option.defaultValue "<unknown>"
    let lastName =
        let pieces = funcName.Split('.', StringSplitOptions.RemoveEmptyEntries)
        if pieces.Length = 0 then funcName else pieces.[pieces.Length - 1]

    let binary op =
        match args with
        | [a; b] -> HL.Op(op, [a; b])
        | _ -> failwithf "Operator %s expected two arguments, got %d" funcName args.Length

    match funcName, lastName with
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
                        HL.If(
                            HL.Op(ICmp(W64, Eq), [value; intLit (int64 Js.Value.Tagged.jsUndefined)]),
                            intLit 0L,
                            HL.If(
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
    | _, "op_Addition" -> { Expr = binary (IAdd W64); Shape = IntValue }
    | _, "op_Subtraction" -> { Expr = binary (ISub W64); Shape = IntValue }
    | _, "op_Multiply" -> { Expr = binary (IMul W64); Shape = IntValue }
    | _, "op_Division" -> { Expr = binary (IDiv W64); Shape = IntValue }
    | _, "op_Modulus" -> { Expr = binary (IRem W64); Shape = IntValue }
    | _, "op_Equality" -> { Expr = binary (ICmp(W64, Eq)); Shape = IntValue }
    | _, "op_Inequality" -> { Expr = binary (ICmp(W64, Ne)); Shape = IntValue }
    | _, "op_LessThan" -> { Expr = binary (ICmp(W64, Lt)); Shape = IntValue }
    | _, "op_LessThanOrEqual" -> { Expr = binary (ICmp(W64, Le)); Shape = IntValue }
    | _, "op_GreaterThan" -> { Expr = binary (ICmp(W64, Gt)); Shape = IntValue }
    | _, "op_GreaterThanOrEqual" -> { Expr = binary (ICmp(W64, Ge)); Shape = IntValue }
    | _, "op_BooleanAnd" -> { Expr = binary (IAnd W64); Shape = IntValue }
    | _, "op_BooleanOr" -> { Expr = binary (IOr W64); Shape = IntValue }
    | _ ->
        { Expr = HL.Call(HL.Var(sourceIdent lastName), args); Shape = UnknownValue }

and private lowerStandaloneUnionConstruction env caseName argExprs =
    let unionName =
        env.Types.UnionCases
        |> Map.find caseName
    let unionShape = env.Types.Unions |> Map.find unionName
    let caseShape: UnionCaseShape =
        unionShape.Cases
        |> List.find (fun case -> case.Name = caseName)
    let objId = freshIdent "union"
    let argValues = argExprs |> List.filter (unitConst >> not) |> List.map (lowerExprWithShape env)
    if argValues.Length <> caseShape.Fields.Length then
        failwithf "Union case '%s' expected %d fields, got %d" caseName caseShape.Fields.Length argValues.Length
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

and private lowerRecordConstruction env expr =
    let _, fields = unionCaseAndFields expr
    let recordFields =
        tryField "recordFields" fields
        |> Option.bind tryAsList
        |> Option.defaultWith (fun () -> failwith "Record expression had no recordFields")
        |> List.map parseRecordExprField
    let record =
        recordFields
        |> List.map fst
        |> findRecordForFields env.Types
        |> Option.defaultWith (fun () ->
            failwithf "No record type matches fields {%s}" (recordFields |> List.map fst |> String.concat ", "))
    let objId = freshIdent "record"
    let lowerFieldSet (fieldName, fieldExpr) =
        let field = fieldByName fieldName record
        match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env fieldExpr with
        | Some unionShape, Some(_, caseShape, argExprs) ->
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
        | Some _, _ ->
            failwithf "Record field '%s.%s' is union-valued; this spike only lowers direct union case construction for that field" record.Name field.Name
        | None, _ ->
            let value = lowerExprWithShape env fieldExpr
            let tagged = tagForHiddenSlot field.TypeName value.Expr
            [ yield call "hidden_slot_set" [HL.Var objId; intLit field.Slot; tagged] ]
    let sets = recordFields |> List.collect lowerFieldSet
    let body = List.foldBack emitIgnored sets (HL.Var objId)
    {
        Expr = HL.Let([objId], call "obj_create_default" [intLit 0L], body)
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
    | [baseName; fieldName] ->
        match Map.tryFind baseName env.Values with
        | Some(RecordValue recordName) ->
            let record = env.Types.Records |> Map.find recordName
            let field = fieldByName fieldName record
            match Map.tryFind field.TypeName env.Types.Unions, tryUnionConstruction env rhs with
            | Some _unionShape, Some(_, caseShape, argExprs) ->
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
            | Some _, _ ->
                failwithf "Assignment to union-valued field '%s.%s' needs a direct union case in this spike" record.Name field.Name
            | None, _ ->
                let value = lowerExprWithShape env rhs
                let taggedId = freshIdent "field_value"
                let stores =
                    [ yield call "hidden_slot_set" [
                            HL.Var(sourceIdent baseName)
                            intLit field.Slot
                            HL.Var taggedId
                        ] ]
                HL.Let(
                    [taggedId],
                    tagForHiddenSlot field.TypeName value.Expr,
                    List.foldBack emitIgnored stores (intLit 0L))
        | _ -> failwithf "LongIdentSet target '%s' is not a known record local" baseName
    | _ ->
        failwithf "Unsupported LongIdentSet target '%s'" (String.concat "." names)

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
    | Some(baseName, record, field) ->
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
                        (call "hidden_slot_get" [
                            HL.Var(sourceIdent baseName)
                            intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                        ]))
            List.foldBack (fun (name, value) body -> HL.Let([sourceIdent name], value, body)) fieldLoads result
        let rec build clauses =
            match clauses with
            | [] -> intLit 0L
            | clause :: rest ->
                match parseClause clause with
                | None -> lowerExpr env (tryField "resultExpr" (unionCaseAndFields clause |> snd) |> Option.defaultWith (fun () -> failwith "Wildcard clause had no resultExpr"))
                | Some(caseShape, binders, resultExpr) ->
                    HL.If(
                        HL.Op(ICmp(W64, Eq), [HL.Var tagId; intLit (smi caseShape.Tag)]),
                        bindCaseFields caseShape binders resultExpr,
                        build rest)
        HL.Let(
            [tagId],
            call "hidden_slot_get" [
                HL.Var(sourceIdent baseName)
                intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
            ],
            build clauses)
    | None ->
        failwith "This spike only lowers match expressions over union-valued record fields"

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
    let names = collectIdentTexts headPat
    match names with
    | [] -> failwith "Binding had no identifier name"
    | name :: args -> { Name = name; Params = args; Body = expr }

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

module Scan =
    let private supportedExprCases =
        set [
            "App"
            "Const"
            "Ident"
            "IfThenElse"
            "LetOrUse"
            "LongIdent"
            "LongIdentSet"
            "Match"
            "Paren"
            "Record"
            "Sequential"
            "SynExprRecordField"
            "Typed"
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
             && Set.contains cname (set ["Record"; "SynExprRecordField"; "LongIdentSet"; "Match"; "DotGet"; "App"; "LongIdent"]))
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

let private buildHighLang parseTree =
    let rawBindings = collectModuleBindings parseTree |> List.map parseBinding
    let typeShapes = collectTypeShapes parseTree
    let mutable constants = Map.empty
    let functions = ResizeArray<_>()

    for binding in rawBindings do
        let env = {
            Constants = constants
            Locals = Set.ofList binding.Params
            Values = binding.Params |> List.map (fun p -> p, UnknownValue) |> Map.ofList
            Types = typeShapes
        }
        let body = lowerExpr env binding.Body |> HighLangOptimize.optimizeExpr
        match binding.Params, isConstantExpr body with
        | [], Some n ->
            constants <- Map.add binding.Name n constants
        | _ ->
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

    let main =
        HL.LetRec(
            functions |> Seq.toList,
            HL.Return [HL.Call(HL.Var(sourceIdent "render"), [])])
    let module' : HL.Module = { Main = main }
    HighLangOptimize.optimizeModule module', displayBase, displayBytes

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
            binding.Params
            |> List.map (fun p ->
                let shape =
                    if binding.Name = "layout" && p = "node" then RecordValue "DomNode"
                    else UnknownValue
                p, shape)
            |> Map.ofList
        let env = {
            Constants = constants
            Locals = Set.ofList binding.Params
            Values = values
            Types = typeShapes
        }
        let body = lowerExpr env binding.Body |> HighLangOptimize.optimizeExpr
        match binding.Params, isConstantExpr body with
        | [], Some n ->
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
        Body = call "hidden_slot_get" [HL.Var thisIdent; intLit slot]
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
    call "hidden_slot_get" [obj; intLit slot]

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
        HL.If(
            eq parent jsNullLit,
            intLit 0L,
            HL.If(
                eq parent jsUndefinedLit,
                intLit 0L,
                HL.If(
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
        HL.If(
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
            HL.If(stringEq (HL.Var currentIdent) (HL.Var tokenIdent), clear, add)))

let private detachChildFromParentIR parent child result =
    let findPrev = generatedIdent "findPrev"
    let current = generatedIdent "current"
    let currentNext = generatedIdent "currentNext"
    let firstChild = generatedIdent "detachFirstChild"
    let nextChild = generatedIdent "detachNextChild"
    let prevChild = generatedIdent "detachPrevChild"
    let lastChild = generatedIdent "detachLastChild"
    let findPrevBody =
        HL.If(
            eq (HL.Var current) jsNullLit,
            jsNullLit,
            HL.Let(
                [currentNext],
                hiddenGet (HL.Var current) DomSchema.DomNode.nextSiblingSlot,
                HL.If(
                    eq (HL.Var currentNext) child,
                    HL.Var current,
                    HL.Call(HL.Var findPrev, [HL.Var currentNext]))))
    let unlinkEffects =
        [ HL.If(
              eq (HL.Var firstChild) child,
              hiddenSet parent DomSchema.DomNode.firstChildSlot (HL.Var nextChild),
              HL.If(
                  ne (HL.Var prevChild) jsNullLit,
                  hiddenSet (HL.Var prevChild) DomSchema.DomNode.nextSiblingSlot (HL.Var nextChild),
                  intLit 0L))
          HL.If(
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
                    HL.If(
                        eq (HL.Var firstChild) child,
                        jsNullLit,
                        HL.Call(HL.Var findPrev, [HL.Var firstChild])),
                    HL.Let(
                        [lastChild],
                        hiddenGet parent DomSchema.DomNode.lastChildSlot,
                        seqEffects unlinkEffects result))))
    HL.If(
        eq parent jsNullLit,
        result,
        HL.If(
            eq parent jsUndefinedLit,
            result,
            HL.If(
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
            HL.If(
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
        HL.If(
            eq (HL.Var firstChild) jsNullLit,
            hiddenSet (HL.Var parent) DomSchema.DomNode.firstChildSlot (HL.Var child),
            hiddenSet (HL.Var lastChild) DomSchema.DomNode.nextSiblingSlot (HL.Var child))
    let initKind =
        HL.If(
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
            binding.Params
            |> List.map (fun p ->
                let shape =
                    if binding.Name = "layout" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "documentTick" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "drainHooks" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "parseDocument" && p = "body" then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "applyElementStyle" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "applyStyles" && (p = "body" || p = "node") then RecordValue DomSchema.DomNode.typeName
                    elif binding.Name = "layoutChildren" && p = "node" then RecordValue DomSchema.DomNode.typeName
                    else UnknownValue
                p, shape)
            |> Map.ofList
        let env = {
            Constants = constants
            Locals = Set.ofList binding.Params
            Values = values
            Types = typeShapes
        }
        let body = lowerExpr env binding.Body |> HighLangOptimize.optimizeExpr
        match binding.Params, isConstantExpr body with
        | [], Some n ->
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
                            HL.Return [call "hidden_slot_get" [HL.Var rootId; intLit slot]]))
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

let private usage () =
    eprintfn "usage:"
    eprintfn "  FcsLayoutCompiler <input.fs> <output.mc>"
    eprintfn "  FcsLayoutCompiler --scan <input1.fs> [input2.fs ...]"
    eprintfn "  FcsLayoutCompiler --dump-shapes <input.fs>"
    eprintfn "  FcsLayoutCompiler --run-shared-dom <input.fs>"
    eprintfn "  FcsLayoutCompiler --run-shared-dom-api <input.fs>"
    eprintfn "  FcsLayoutCompiler --run-document-world <input.fs> [output.svg]"
    eprintfn "  FcsLayoutCompiler --run-document-world-trace <input.fs> [output.svg]"
    eprintfn "  FcsLayoutCompiler --run-document-world-css-trace <input.fs> [output.svg]"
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

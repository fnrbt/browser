/// The intrinsic EMITTER bodies, shared by BOTH F# front-ends (the legacy untyped one in
/// Program.fs and the typed FCS one in TypedLower.fs).
///
/// This is a PURE EXTRACTION from Program.fs - every definition below was moved verbatim out of
/// Program.fs's lowering chain, and Program.fs now calls these rather than keeping copies. The
/// extracted set is exactly the closure of the chain members that do NOT depend on `LowerEnv`
/// (i.e. that need neither the untyped syntax tree nor the legacy name-resolution environment):
/// they take LoweredExpr / ValueShape / HL.Expr and return LoweredExpr, so the typed front-end
/// can call them with the shapes `shapeOfFSharpType` reads off the checker.
///
/// The operation DUs (FSharpListModuleOperation, FSharpMapOperation, FSharpCoreScalarOperator,
/// ...) live here too: SymbolKeys.fs maps a checker-resolved (entity, compiledName) pair onto
/// them, which is what replaces the legacy name-based identity gates.
///
/// The higher-order emitters (List.map & co) do not take a function EXPRESSION - they take an
/// `Applier`: given the expected result shape and the already-lowered arguments, produce the
/// applied result. The legacy front-end passes a closure over (env, synExpr); the typed one
/// passes a closure over the FSharpExpr lambda. That callback is the ONE seam that used to make
/// these emitters untyped-AST-only.
module FSharpLayoutCompiler.LayoutIntrinsics

open System
open System.Collections
open System.IO
open System.Reflection
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Xml.Linq
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Rbt.Renderer
open Js.Asm.Backend
open Js.Asm.BackendInterface
open Js.IR
open Js.IR.Types
open Js.IR.SemanticDomains
open FSharpLayoutCompiler.LayoutShapes
open FSharpLayoutCompiler.LayoutEmit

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

// IntSign and ValueShape now live in LayoutShapes.fs (moved verbatim) so that the
// typed front-end, which is compiled before this file, can produce the same shapes.

let rec flattenCurriedFunctionShape =
    function
    | FunctionValue(paramShapes, returnShape) ->
        let tailParamShapes, finalReturnShape = flattenCurriedFunctionShape returnShape
        paramShapes @ tailParamShapes, finalReturnShape
    | shape ->
        [], shape

type FSharpNumericParseKind =
    | FSharpParseInteger of ValueShape
    | FSharpParseFloat

type FSharpNumericParseOperation =
    | FSharpNumericParse
    | FSharpNumericTryParse

type SystemConvertKind =
    | SystemConvertInteger of ValueShape
    | SystemConvertFloat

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

type SourceClassField = {
    Name: string
    FieldInitializer: obj
    FieldTypeName: string option
}

type SourceClassMember = {
    Name: string
    Params: string list
    ParamTypeNames: string option list
    ParamPatterns: ParsedPattern list
    ReturnTypeName: string option
    HeadPat: obj
    Body: obj
    IsMutable: bool
    IsFunction: bool
    IsMatchLambdaFunction: bool
}

type SourceClassShape = {
    Name: string
    SimpleName: string
    ModulePath: string list
    ConstructorParams: (string * string option) list
    ClassFields: SourceClassField list
    ClassMembers: Map<string, SourceClassMember>
}

type LowerEnv = {
    Constants: Map<string, int64>
    SourceConstants: Map<string, int64>
    TopValues: Map<string, HL.Expr * ValueShape>
    LocalValues: Map<string, HL.Expr * ValueShape>
    LocalStores: Map<string, HL.Expr * int64 * ValueShape>
    Locals: Set<string>
    Values: Map<string, ValueShape>
    SourceValueNames: Set<string>
    FunctionParamShapes: Map<string * int, ValueShape list>
    FunctionParamShapeNames: Set<string>
    FunctionParamShapeArities: Map<string, Set<int>>
    NameAliases: Map<string, string>
    Types: TypeShapes
    Classes: Map<string, SourceClassShape>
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
    ParamPatterns: ParsedPattern list
    ReturnTypeName: string option
    HeadPat: obj
    Body: obj
    IsMutable: bool
    IsFunction: bool
    IsMatchLambdaFunction: bool
}

type TraceHostChain = {
    Id: int
    Segments: byte[][]
    Length: int
}

let isCompilerNode (value: obj) =
    let t = value.GetType()
    let name = t.FullName
    not (isNull name) && name.StartsWith("FSharp.Compiler.", StringComparison.Ordinal)

let isPrimitiveLike (value: obj) =
    isNull value
    || value :? string
    || value.GetType().IsPrimitive
    || value.GetType().IsEnum
    || value.GetType().FullName = "FSharp.Compiler.Text.Range"

type UnionFieldCache = {
    CaseName: string
    CaseFields: (string * obj) list
}

type ObjListCache = {
    CachedItems: obj list
}

type NamedObjListCache = {
    CachedFields: (string * obj) list
}

type StringListCache = {
    CachedTexts: string list
}

type StringListOptionCache = {
    CachedTexts: string list option
}

let unionFieldsCache =
    System.Collections.Generic.Dictionary<obj, UnionFieldCache>(System.Collections.Generic.ReferenceEqualityComparer.Instance)

let listItemsCache = ConditionalWeakTable<obj, ObjListCache>()

let childrenCache = ConditionalWeakTable<obj, ObjListCache>()

let exprChildFieldsCache = ConditionalWeakTable<obj, NamedObjListCache>()

let identTextsCache = ConditionalWeakTable<obj, StringListCache>()

let sourceDottedPathPartsCache = ConditionalWeakTable<obj, StringListOptionCache>()

let fullName (value: obj) =
    if isNull value then "" else value.GetType().FullName

let isUnion (value: obj) =
    not (isNull value) && FSharpType.IsUnion(value.GetType(), true)

let unionCaseAndFields (value: obj) =
    let cached =
        match unionFieldsCache.TryGetValue value with
        | true, cached -> cached
        | false, _ ->
            let case, fields = FSharpValue.GetUnionFields(value, value.GetType(), true)
            let props = case.GetFields()
            let cached =
                {
                    CaseName = case.Name
                    CaseFields = Array.zip props fields |> Array.map (fun (p, v) -> p.Name, v) |> Array.toList
                }
            unionFieldsCache.[value] <- cached
            cached
    cached.CaseName, cached.CaseFields

let tryField name fields =
    fields
    |> List.tryFind (fun (n, _) -> String.Equals(n, name, StringComparison.OrdinalIgnoreCase))
    |> Option.map snd

let tryAsOption (value: obj) =
    if isNull value then
        None
    else
        let t = value.GetType()
        if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<_>> then
            let case, fields = unionCaseAndFields value
            if case = "Some" then Some(fields.[0] |> snd) else Some null
        else
            None

let tryAsList (value: obj) =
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

let childrenOf (value: obj) =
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

let tryIdentText (value: obj) =
    if isNull value then
        None
    else
        let prop =
            value.GetType().GetProperty("idText", BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.IgnoreCase)
        if isNull prop || prop.PropertyType <> typeof<string> then
            None
        else
            Some(prop.GetValue(value) :?> string)

let splitIdentPath (text: string) =
    if text.IndexOf('.') < 0 then
        [text]
    else
        text.Split('.', StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList

let collectIdentTexts (value: obj) =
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
                            | Some text -> splitIdentPath text
                            | None -> childrenOf value |> List.collect loop
                        { CachedTexts = texts }))
            cached.CachedTexts
    loop value

let caseName value =
    match unionFieldsCache.TryGetValue value with
    | true, cached -> cached.CaseName
    | false, _ ->
        if isUnion value then
            unionCaseAndFields value |> fst
        else
            value.GetType().Name

let exprChildFields value =
    exprChildFieldsCache.GetValue(
        value,
        ConditionalWeakTable<obj, NamedObjListCache>.CreateValueCallback(fun value ->
            {
                CachedFields =
                    unionCaseAndFields value
                    |> snd
                    |> List.filter (fun (_, v) ->
                        not (isNull v)
                        && v.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal))
            }))
    |> fun cached -> cached.CachedFields

let isSynExprValue value =
    not (isNull value)
    && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynExpr", StringComparison.Ordinal)

let rec collectSynExprs value =
    if isNull value || isPrimitiveLike value then
        []
    elif isSynExprValue value then
        [value]
    else
        childrenOf value |> List.collect collectSynExprs

let synExprsInField name fields =
    tryField name fields
    |> Option.map collectSynExprs
    |> Option.defaultValue []

let describeFields fields =
    fields
    |> List.map (fun (name, value) ->
        let typ = if isNull value then "<null>" else value.GetType().FullName
        sprintf "%s:%s" name typ)
    |> String.concat "; "

let firstExprField value =
    match exprChildFields value with
    | (_, v) :: _ -> v
    | [] -> failwithf "Expected expression child in %s" (caseName value)

let lastExprField value =
    match exprChildFields value |> List.rev with
    | (_, v) :: _ -> v
    | [] -> failwithf "Expected expression child in %s" (caseName value)

let literalOfConst (value: obj) =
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

let sourceIdent name = Js.IR.Ident.src name

let fsharpBoolIf cond thn els =
    HL.IfFSharpBool(cond, thn, els)

let builtinRef = function
    | HL.SemanticBuiltin(builtin, _) ->
        Some builtin
    | HL.FSharpFieldGet(op, _, _) ->
        Some(HL.semanticBuiltinRef FSharpSemantics (HL.fsharpFieldGetBuiltinName op))
    | HL.FSharpFieldSet(op, _, _, _) ->
        Some(HL.semanticBuiltinRef FSharpSemantics (HL.fsharpFieldSetBuiltinName op))
    | _ -> None

let builtinName expr =
    builtinRef expr |> Option.map (fun builtin -> builtin.Name)

let builtinRefAndArgs = function
    | HL.SemanticBuiltin(builtin, args) ->
        Some(builtin, args)
    | _ ->
        None

let fsharpBuiltinRefAndArgs expr =
    match builtinRefAndArgs expr with
    | Some({ Domain = FSharpSemantics } as builtin, args) -> Some(builtin, args)
    | _ -> None

let rawFloat64BitsLit value =
    intLit (BitConverter.DoubleToInt64Bits value)

let boxRawFloat64Bits expr =
    LayoutEmit.boxRawFloat64Bits expr

let tryStringLiteral (expr: HL.Expr) =
    match expr with
    | HL.Lit(HL.LString text) -> Some text
    | _ -> None

let stringLiteralBuiltinArgs (valueExpr: HL.Expr) (literalText: string) =
    let charArgs =
        literalText
        |> Seq.map (fun ch -> intLit (int64 (int ch)))
        |> Seq.toList

    valueExpr :: intLit (int64 literalText.Length) :: charArgs

let useFSharpFastStringBuiltins () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_FAST_STRING_BUILTINS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let fsharpStringScalarBoundsMode = LayoutEmit.fsharpStringScalarBoundsMode

let fsharpStringCharCodeAtBuiltinName () =
    BuiltinMetadata.fSharpStringCharCodeAtBuiltinName (fsharpStringScalarBoundsMode())

let fsharpStringLengthValue value =
    LayoutEmit.fsharpStringLengthValue value

let fsharpStringCharCodeAtValue source index =
    call (fsharpStringCharCodeAtBuiltinName()) [source; index]

let useFSharpStringEqLiteralBuiltins () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FSHARP_STRING_EQ_LIT_BUILTINS") with
        | "0" | "false" | "FALSE" -> false
        | _ -> true

let fSharpStringEqLiteralMaxInlineLength () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_STRING_EQ_LIT_MAX_INLINE") with
    | null | "" -> 4
    | value ->
        match System.Int32.TryParse value with
        | true, parsed when parsed >= 0 -> parsed
        | _ -> 4

let shouldUseStringEqLiteralBuiltin (literalText: string) =
    useFSharpStringEqLiteralBuiltins()
    && literalText.Length <= fSharpStringEqLiteralMaxInlineLength()

let useFSharpStringEqLiteralValueBuiltin () =
    useFSharpStringEqLiteralBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FSHARP_STRING_EQ_LIT_VALUE_BUILTIN") with
        | "1" | "true" | "TRUE" -> true
        | _ -> false

let fSharpStringEqLiteralTestOp () =
    if useFSharpStringEqLiteralValueBuiltin() then
        HL.FSharpStringEqLitValue
    else
        HL.FSharpStringEqLit

let useFSharpStringEqLowerLiteralBuiltin () =
    useFSharpFastStringBuiltins()
    &&
        match Environment.GetEnvironmentVariable("JS_FSHARP_STRING_EQ_LOWER_LIT_BUILTIN") with
        | "1" | "true" | "TRUE" -> true
        | _ -> false

let asciiLowerString (literalText: string) =
    literalText.ToCharArray()
    |> Array.map (fun ch ->
        if ch >= 'A' && ch <= 'Z' then
            char (int ch + 32)
        else
            ch)
    |> System.String

let tryStringToLowerInput (expr: HL.Expr) =
    let isFSharpLowercaseBuiltin (builtin: HL.SemanticBuiltinRef) =
        builtin.Domain = FSharpSemantics
        && BuiltinMetadata.tryFSharpStringCaseConversionBuiltinName builtin.Name = Some BuiltinMetadata.StringToLower

    match expr with
    | HL.SemanticBuiltin(builtin, [source]) when isFSharpLowercaseBuiltin builtin ->
        Some source
    | _ -> None

let fsharpStringLiteralTestExpr op args =
    HL.SemanticBuiltin(HL.fsharpStringLiteralTestBuiltinRef op, args)

let fsharpLowercaseStringLiteralTestExpr op args =
    match HL.fsharpLowercaseStringLiteralTestBuiltinRef op with
    | Some builtin ->
        HL.SemanticBuiltin(builtin, args)
    | None ->
        failwith "string literal helper has no lowercase variant"

let stringEqLiteralExpr valueExpr literal =
    fsharpStringLiteralTestExpr (fSharpStringEqLiteralTestOp()) (stringLiteralBuiltinArgs valueExpr literal)

let stringEqLowerLiteralExpr valueExpr literal =
    fsharpLowercaseStringLiteralTestExpr
        HL.FSharpStringEqLit
        (stringLiteralBuiltinArgs valueExpr (asciiLowerString literal))

let useFSharpLiteralStringMapDispatch () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_LITERAL_STRING_MAP_DISPATCH") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let useFSharpLiteralStringMapEqLit () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_LITERAL_STRING_MAP_EQ_LIT") with
    | "1" | "true" | "TRUE" -> true
    | _ -> false

let useFSharpImmediateNullaryUnions = LayoutEmit.useFSharpImmediateNullaryUnions

let useFSharpPrivateUnionCaseTests = LayoutEmit.useFSharpPrivateUnionCaseTests

let useFSharpFastListFields = LayoutEmit.useFSharpFastListFields

/// Keep float values in RAW 64-bit bits instead of boxing them on the heap. DEFAULT ON.
///
/// This is the representation lever, and it is the one that actually moves a row: boxmodel goes
/// 26.6% -> 49.6% of .NET on the legacy front-end and 27.5% -> 48.3% on the typed one (best-of-3,
/// 1,000,000 iterations, checksum 6323221539 == .NET on all four legs). Real types were NOT the
/// lever -- typed/legacy is 1.03x boxed and 0.97x raw. Representation is.
///
/// It was previously default-off because raw float bits could leak into an aggregate slot without
/// being boxed, which is a WRONG GC MASK -- the collector would trace a float payload as a
/// pointer. That is now structurally handled: `aggregateSlotIsGcRoot` reports RawFloat64Value as
/// a root precisely BECAUSE `aggregateSlotExprForShape` boxes it on the way into a slot, and the
/// slot-bits/value distinction (listHeadSlotForShape vs listHeadValueForShape,
/// listConsSlotBitsWithHeadShape) stops a slot-to-slot copy from boxing an already-boxed
/// reference. One derivation, in LayoutEmit, for both front-ends.
///
/// Evidence for the flip: a 70-row three-way sweep (managed/legacy/typed) run with the flag off
/// and on changes exactly ONE row's outcome, and it changes it from RED to GREEN -- `floor-float`
/// was a typed silent miscompile (1427595 vs .NET 570795) that raw floats FIX. Zero rows regress
/// on either front-end. 14/14 --check-fsharp-* suites pass.
///
/// Set JS_FSHARP_RAW_FLOAT_INTRINSICS=0 to fall back to boxed floats.
let useFSharpRawFloatIntrinsics () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_RAW_FLOAT_INTRINSICS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let useFSharpCharPredicateBuiltins () =
    match Environment.GetEnvironmentVariable("JS_FSHARP_CHAR_PREDICATE_BUILTINS") with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let tupleItem index (value: obj) =
    if isNull value then None
    else
        let flags = BindingFlags.Public ||| BindingFlags.Instance
        let item0 = value.GetType().GetProperty("Item0", flags)
        let propName = if isNull item0 then sprintf "Item%d" (index + 1) else sprintf "Item%d" index
        let prop = value.GetType().GetProperty(propName, flags)
        if isNull prop then None else Some(prop.GetValue(value))

let optionValue value =
    match tryAsOption value with
    | Some null -> None
    | Some v -> Some v
    | None -> None

let optionOrDirectValue value =
    optionValue value
    |> Option.orElseWith (fun () -> if isNull value then None else Some value)

let simpleTypeName (typeName: string) =
    let dot = typeName.LastIndexOf('.')
    if dot >= 0 && dot + 1 < typeName.Length then
        typeName.Substring(dot + 1)
    else
        typeName

let simpleName (name: string) =
    let dot = name.LastIndexOf('.')
    if dot >= 0 && dot + 1 < name.Length then name.Substring(dot + 1) else name

let qualifiedName (names: string list) =
    String.concat "." names

type FSharpValueStaticSemantic =
    | FSharpValueCollectionEmpty of collectionName:string
    | FSharpValueInvariantCulture

type ResolvedFSharpValueSemantic =
    | FSharpValueFloatConstant of float
    | FSharpValueIntegerConstant of value:int64 * shape:ValueShape
    | FSharpValueExternalEnumCase of enumName:string * value:int64
    | FSharpValueStatic of FSharpValueStaticSemantic

type ResolvedFSharpValueReference = {
    RequestedName: string
    CanonicalName: string
    SourceName: string option
    SemanticName: string option
    SemanticFacts: ResolvedFSharpValueSemantic list
}

let rec immediateSynTypeChildren value =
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

let rec typeNameAndArgsOfSynType value =
    let names =
        if isUnion value && caseName value = "LongIdent" then
            let _, fields = unionCaseAndFields value
            tryField "longDotId" fields
            |> Option.map collectIdentTexts
            |> Option.filter (List.isEmpty >> not)
            |> Option.defaultWith (fun () -> collectIdentTexts value)
        else
            collectIdentTexts value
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
    | "Fun" ->
        let typeChildren =
            unionCaseAndFields value
            |> snd
            |> List.collect (snd >> immediateSynTypeChildren)
        match typeChildren with
        | [] ->
            "function", ["obj"]
        | children ->
            "function", (children |> List.map encodeSynType)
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
        let appBaseName =
            childBase
            |> Option.map fst
            |> Option.orElseWith (fun () -> names |> List.tryHead)
        let appBaseIs name =
            match appBaseName with
            | Some baseName ->
                baseName = name || simpleTypeName baseName = name
            | None ->
                false
        if appBaseIs "option" then
            "option", argsFor "option"
        elif appBaseIs "Choice" then
            "Choice", argsFor "Choice"
        elif appBaseIs "list" then
            "list", argsFor "list"
        elif appBaseIs "array" then
            "array", argsFor "array"
        elif appBaseIs "seq" then
            "seq", argsFor "seq"
        elif appBaseIs "Map" then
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

let encodedTypeName typeName typeArgs =
    match typeArgs with
    | [] -> typeName
    | args -> sprintf "%s<%s>" typeName (String.concat "," args)

let splitTopLevelTypeArgs (text: string) =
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

let splitEncodedTypeName (typeName: string) =
    let lt = typeName.IndexOf('<')
    if lt > 0 && typeName.EndsWith(">", StringComparison.Ordinal) then
        let inner = typeName.Substring(lt + 1, typeName.Length - lt - 2)
        typeName.Substring(0, lt), splitTopLevelTypeArgs inner
    else
        typeName, []

let typeNameOfSynType value =
    let typeName, typeArgs = typeNameAndArgsOfSynType value
    encodedTypeName typeName typeArgs

let sourceIntegerTypes =
    set [
        "sbyte"; "byte"; "int16"; "uint16"
        "int"; "int32"; "uint"; "uint32"
        "int64"; "uint64"; "nativeint"; "unativeint"
    ]

let sourceUnsignedIntegerTypes =
    set ["byte"; "uint16"; "uint"; "uint32"; "uint64"; "unativeint"]

let sourceFloatTypes =
    set ["float"; "double"; "single"; "float32"]

let isIntType typeName =
    Set.contains typeName sourceIntegerTypes

let sourceIntWidth typeName =
    match typeName with
    | "sbyte"
    | "byte" -> W8
    | "int16"
    | "uint16" -> W16
    | "int64"
    | "uint64"
    | "nativeint"
    | "unativeint" -> W64
    | _ -> W32

let sourceIntSign typeName =
    if Set.contains typeName sourceUnsignedIntegerTypes then Unsigned else Signed

let signedInt32Shape = IntValue(W32, Signed)

let signedInt64Shape = IntValue(W64, Signed)

let unsignedInt32Shape = IntValue(W32, Unsigned)

let unsignedInt64Shape = IntValue(W64, Unsigned)

let int32Shape = signedInt32Shape

let int64Shape = signedInt64Shape

let shapeOfIntLiteral value =
    if value >= int64 Int32.MinValue && value <= int64 Int32.MaxValue then
        int32Shape
    else
        int64Shape

let widenIntWidth left right =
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

let mergeIntSign left right =
    if left = Unsigned && right = Unsigned then Unsigned else Signed

let widenIntShape leftWidth leftSign rightWidth rightSign =
    IntValue(widenIntWidth leftWidth rightWidth, mergeIntSign leftSign rightSign)

let intShapeWidth =
    function
    | IntValue(width, _) -> Some width
    | _ -> None

let coerceIntExpr targetWidth (value: HL.Expr) shape =
    LayoutEmit.coerceIntExpr targetWidth value shape

let convertIntegerRawToShape targetShape raw =
    LayoutEmit.convertIntegerRawToShape targetShape raw

let rawBoolAnd left right =
    HL.Op(IAnd W64, [left; right])

let integerParseRangeOkExpr targetShape raw =
    let inRange minValue maxValue =
        rawBoolAnd
            (HL.Op(ICmp(W64, Ge), [raw; intLit minValue]))
            (HL.Op(ICmp(W64, Le), [raw; intLit maxValue]))
    match targetShape with
    | IntValue(W8, Unsigned) -> Some(inRange 0L 255L)
    | IntValue(W8, Signed) -> Some(inRange -128L 127L)
    | IntValue(W16, Unsigned) -> Some(inRange 0L 65535L)
    | IntValue(W16, Signed) -> Some(inRange -32768L 32767L)
    | IntValue(W32, Unsigned) -> Some(inRange 0L 4294967295L)
    | IntValue(W32, Signed) -> Some(inRange -2147483648L 2147483647L)
    | _ -> None

let fsharpIntCompareForShape shape cmp left right =
    let width, sign =
        match shape with
        | IntValue(width, sign) -> width, sign
        | _ -> W64, Signed
    HL.FSharpOp(HL.FSharpIntCompare(width, (sign = Unsigned), cmp), [left; right])

let fsharpIntBinaryOp op =
    match op with
    | IAdd _ -> HL.IntAdd
    | ISub _ -> HL.IntSub
    | IMul _ -> HL.IntMul
    | IDiv _ | IDivU _ -> HL.IntDiv
    | IRem _ | IRemU _ -> HL.IntRem
    | IAnd _ -> HL.IntAnd
    | IOr _ -> HL.IntOr
    | IXor _ -> HL.IntXor
    | IShl _ -> HL.IntShl
    | IShr _ | IShrU _ -> HL.IntShr
    | other -> failwithf "Unsupported F# integer binary op %A" other

let fsharpIntBinaryForShape shape op left right =
    let width, sign =
        match shape with
        | IntValue(width, sign) -> width, sign
        | _ -> W64, Signed
    HL.FSharpOp(HL.FSharpIntBinary(width, (sign = Unsigned), fsharpIntBinaryOp op), [left; right])

let fsharpIntMinMaxForShape shape intCmp left right =
    let width, sign =
        match shape with
        | IntValue(width, sign) -> width, sign
        | _ -> W64, Signed
    let op =
        match intCmp with
        | ICmp(_, Lt)
        | ICmpU(_, Lt) -> HL.IntMin
        | ICmp(_, Gt)
        | ICmpU(_, Gt) -> HL.IntMax
        | other -> failwithf "Unsupported F# integer min/max comparison op %A" other
    HL.FSharpOp(HL.FSharpIntMinMax(width, (sign = Unsigned), op), [left; right])

let isFloatType typeName =
    Set.contains typeName sourceFloatTypes

let isBoolType typeName =
    typeName = "bool"

let isCharType typeName =
    typeName = "char"

let isUnitType typeName =
    typeName = "unit"

let typeNameLookupCandidates typeName =
    [ typeName; simpleTypeName typeName ]
    |> List.distinct

let typeNameEquals (left: string) (right: string) =
    left.Equals(right, StringComparison.Ordinal)

let isSystemCollectionsGenericType typeName baseTypeName simpleBaseTypeName =
    typeNameEquals simpleBaseTypeName typeName
    && (typeNameEquals baseTypeName typeName
        || typeNameEquals baseTypeName ("System.Collections.Generic." + typeName))

let isSystemCollectionsConcurrentType typeName baseTypeName simpleBaseTypeName =
    typeNameEquals simpleBaseTypeName typeName
    && (typeNameEquals baseTypeName typeName
        || typeNameEquals baseTypeName ("System.Collections.Concurrent." + typeName))

let isSystemTextType typeName baseTypeName simpleBaseTypeName =
    typeNameEquals simpleBaseTypeName typeName
    && (typeNameEquals baseTypeName typeName
        || typeNameEquals baseTypeName ("System.Text." + typeName))

let isSystemIoType typeName baseTypeName simpleBaseTypeName =
    typeNameEquals simpleBaseTypeName typeName
    && (typeNameEquals baseTypeName typeName
        || typeNameEquals baseTypeName ("IO." + typeName)
        || typeNameEquals baseTypeName ("System.IO." + typeName))

let isSystemIoCompressionType typeName baseTypeName simpleBaseTypeName =
    typeNameEquals simpleBaseTypeName typeName
    && (typeNameEquals baseTypeName typeName
        || typeNameEquals baseTypeName ("IO.Compression." + typeName)
        || typeNameEquals baseTypeName ("System.IO.Compression." + typeName))

let tryRecordType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Records |> Option.map (fun record -> name, record))

let tryUnionType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Unions |> Option.map (fun unionShape -> name, unionShape))

let tryEnumType (types: TypeShapes) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun name -> Map.tryFind name types.Enums |> Option.map (fun enumCases -> name, enumCases))

let tryExternalEnumTypeName typeName =
    if typeNameEquals typeName "System.StringComparison"
       || typeNameEquals typeName "StringComparison" then
        Some "System.StringComparison"
    elif typeNameEquals typeName "System.StringSplitOptions"
         || typeNameEquals typeName "StringSplitOptions" then
        Some "System.StringSplitOptions"
    elif typeNameEquals typeName "System.Text.RegularExpressions.RegexOptions"
         || typeNameEquals typeName "Text.RegularExpressions.RegexOptions"
         || typeNameEquals typeName "RegexOptions" then
        Some "System.Text.RegularExpressions.RegexOptions"
    elif typeNameEquals typeName "System.MidpointRounding"
         || typeNameEquals typeName "MidpointRounding" then
        Some "System.MidpointRounding"
    else
        None

let shapeOfType (types: TypeShapes) typeName =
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
        let hasSourceDefinedType =
            lazy (
                Option.isSome (tryRecordType types baseTypeName)
                || Option.isSome (tryUnionType types baseTypeName)
                || Option.isSome (tryEnumType types baseTypeName))
        if isIntType simpleBaseTypeName then IntValue(sourceIntWidth simpleBaseTypeName, sourceIntSign simpleBaseTypeName)
        elif isFloatType simpleBaseTypeName then
            if useFSharpRawFloatIntrinsics() then RawFloat64Value else FloatValue
        elif isCharType simpleBaseTypeName then CharValue
        elif isBoolType simpleBaseTypeName || isUnitType simpleBaseTypeName then int32Shape
        elif simpleBaseTypeName = "string" || baseTypeName = "System.String" then StringValue
        elif simpleBaseTypeName = "function" then
            match typeArgs |> List.map (resolve (depth + 1)) with
            | [] -> FunctionValue([], UnknownValue)
            | [returnShape] -> FunctionValue([], returnShape)
            | shapes ->
                let returnShape = shapes |> List.last
                FunctionValue(shapes |> List.take (shapes.Length - 1), returnShape)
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
        elif simpleBaseTypeName = "Result" || simpleBaseTypeName = "FSharpResult" then
            match typeArgs with
            | okType :: errType :: _ -> ResultValue(resolve (depth + 1) okType, resolve (depth + 1) errType)
            | _ -> ResultValue(UnknownValue, UnknownValue)
        elif simpleBaseTypeName = "Choice" || simpleBaseTypeName = "FSharpChoice" then
            ChoiceValue(typeArgs |> List.map (resolve (depth + 1)))
        elif simpleBaseTypeName = "Lazy" then LazyValue(collectionArgShape ())
        elif simpleBaseTypeName = "array" then ArrayValue(collectionArgShape ())
        elif simpleBaseTypeName = "array2d" || simpleBaseTypeName = "Array2D" then Array2DValue(collectionArgShape ())
        elif simpleBaseTypeName = "seq" || simpleBaseTypeName = "IEnumerable" then ResizeArrayValue(collectionArgShape ())
        elif not hasSourceDefinedType.Value
             && typeNameEquals baseTypeName "List" then
            ListValue(collectionArgShape ())
        elif not hasSourceDefinedType.Value
             && (typeNameEquals baseTypeName "ResizeArray"
                 || isSystemCollectionsGenericType "List" baseTypeName simpleBaseTypeName) then
            ResizeArrayValue(collectionArgShape ())
        elif not hasSourceDefinedType.Value
             && (isSystemCollectionsGenericType "Dictionary" baseTypeName simpleBaseTypeName
                 || isSystemCollectionsConcurrentType "ConcurrentDictionary" baseTypeName simpleBaseTypeName) then
            match typeArgs with
            | keyType :: valueType :: _ -> DictionaryValue(resolve (depth + 1) keyType, resolve (depth + 1) valueType)
            | _ -> DictionaryValue(UnknownValue, UnknownValue)
        elif not hasSourceDefinedType.Value
             && isSystemCollectionsGenericType "HashSet" baseTypeName simpleBaseTypeName then
            HashSetValue(firstArgShape ())
        elif simpleBaseTypeName = "Set"
             || simpleBaseTypeName = "set"
             || simpleBaseTypeName = "FSharpSet" then
            ListValue(firstArgShape ())
        elif not hasSourceDefinedType.Value
             && isSystemCollectionsGenericType "Stack" baseTypeName simpleBaseTypeName then
            StackValue(firstArgShape ())
        elif not hasSourceDefinedType.Value
             && isSystemTextType "StringBuilder" baseTypeName simpleBaseTypeName then
            StringBuilderValue
        elif not hasSourceDefinedType.Value
             && (typeNameEquals baseTypeName "System.Reflection.Assembly"
                 || typeNameEquals baseTypeName "Reflection.Assembly"
                 || typeNameEquals baseTypeName "Assembly") then
            AssemblyValue
        elif not hasSourceDefinedType.Value
             && isSystemIoType "Stream" baseTypeName simpleBaseTypeName then
            ResourceStreamValue
        elif not hasSourceDefinedType.Value
             && isSystemIoType "MemoryStream" baseTypeName simpleBaseTypeName then
            MemoryStreamValue
        elif not hasSourceDefinedType.Value
             && (isSystemIoCompressionType "DeflateStream" baseTypeName simpleBaseTypeName
                 || isSystemIoCompressionType "BrotliStream" baseTypeName simpleBaseTypeName) then
            CompressionStreamValue
        elif simpleBaseTypeName = "list" then ListValue(collectionArgShape ())
        elif simpleBaseTypeName = "Map" then
            match typeArgs with
            | keyType :: valueType :: _ -> TypedMapValue(resolve (depth + 1) keyType, resolve (depth + 1) valueType)
            | _ -> MapValue
        elif not hasSourceDefinedType.Value && Option.isSome (tryExternalEnumTypeName baseTypeName) then
            EnumValue(tryExternalEnumTypeName baseTypeName |> Option.get)
        elif isUnicodeQualifiedType then
            match tryEnumType types baseTypeName, tryRecordType types baseTypeName, tryUnionType types baseTypeName with
            | Some(enumName, _), _, _ -> EnumValue enumName
            | None, Some(_, record), _ -> recordShape record.Name
            | None, None, Some(_, unionShape) -> UnionValue unionShape.Name
            | None, None, None -> UnknownValue
        else
            match tryRecordType types baseTypeName, tryUnionType types baseTypeName, tryEnumType types baseTypeName with
            | Some(_, record), _, _ -> recordShape record.Name
            | None, Some(_, unionShape), _ -> UnionValue unionShape.Name
            | None, None, Some(enumName, _) -> EnumValue enumName
            | None, None, None ->
                if depth < 8 then
                    match Map.tryFind baseTypeName types.TypeAliases |> Option.orElseWith (fun () -> Map.tryFind simpleBaseTypeName types.TypeAliases) with
                    | Some aliasedType -> resolve (depth + 1) aliasedType
                    | None -> UnknownValue
                else
                    UnknownValue
    resolve 0 typeName

let rec trySourceClassShapeOfType (types: TypeShapes) (classes: Map<string, SourceClassShape>) typeName =
    typeNameLookupCandidates typeName
    |> List.tryPick (fun candidate -> Map.tryFind candidate classes)
    |> Option.map (fun classShape ->
        let ctorParamShapes =
            classShape.ConstructorParams
            |> List.map (fun (_, typeName) ->
                typeName
                |> Option.map (shapeOfTypeInScope types classes)
                |> Option.defaultValue UnknownValue)
        let fieldShapes =
            classShape.ClassFields
            |> List.map (fun field ->
                field.FieldTypeName
                |> Option.map (shapeOfTypeInScope types classes)
                |> Option.defaultValue UnknownValue)
        ClassValue(classShape.Name, ctorParamShapes @ fieldShapes))

and shapeOfTypeInScope (types: TypeShapes) (classes: Map<string, SourceClassShape>) typeName =
    trySourceClassShapeOfType types classes typeName
    |> Option.defaultWith (fun () -> shapeOfType types typeName)

let isFSharpArrayShape =
    function
    | ArrayValue _
    | Array2DValue _
    | ArrayBackedListValue _ -> true
    | _ -> false

let isFSharpSequentialShape =
    function
    | ArrayValue _
    | Array2DValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _
    | HashSetValue _
    | StackValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> true
    | ResourceStreamValue -> true
    | _ -> false

let isListShape =
    function
    | ListValue _ -> true
    | _ -> false

let isFSharpLengthLikePropertyShape =
    function
    | ListValue _
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _
    | StringValue
    | ResourceStreamValue
    | ArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _
    | StringBuilderValue
    | DictionaryValue _
    | HashSetValue _
    | StackValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> true
    | _ -> false

let tryFSharpPropertyGetterName (name: string) =
    if name.StartsWith("get_", StringComparison.Ordinal) && name.Length > 4 then
        Some(name.Substring(4))
    else
        None

let normalizeFSharpPropertyName name =
    tryFSharpPropertyGetterName name
    |> Option.defaultValue name

let isFSharpOptionStatePropertyShape =
    function
    | OptionValue _
    | ValueOptionValue _ -> true
    | _ -> false

let arrayElementShape =
    function
    | ArrayValue shape
    | Array2DValue shape
    | JsArrayValue shape
    | ResizeArrayValue shape
    | HashSetValue shape
    | StackValue shape
    | ArrayBackedListValue shape
    | ListValue shape -> shape
    | StringValue -> CharValue
    | DictionaryValue(keyShape, valueShape) -> TupleValue [keyShape; valueShape]
    | MapValue -> TupleValue [UnknownValue; UnknownValue]
    | TypedMapValue(keyShape, valueShape) -> TupleValue [keyShape; valueShape]
    | StaticStringMapValue(_, valueShape) -> TupleValue [StringValue; valueShape]
    | FunctionValue(_, returnShape) -> returnShape
    | StringBuilderValue -> StringValue
    | MemoryStreamValue -> IntValue(W8, Unsigned)
    | ResourceStreamValue -> IntValue(W8, Unsigned)
    | ClassValue(_, fieldShapes) -> TupleValue fieldShapes
    | RegexMatchCollectionValue -> RegexMatchValue
    | RegexGroupCollectionValue -> RegexGroupValue
    | _ -> UnknownValue

let tagForHiddenSlot typeName value =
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

let untagFromHiddenSlot typeName value =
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

// ---------------------------------------------------------------------------
// HOOKS the typed front-end installs for the duration of a lowering (TypedLower: STRUCTURAL
// EQUALITY AND COMPARISON). The emitters in this file decide equality and order from the
// ValueShape alone, which is not enough for a record or a union (their fields are in the
// checker's type) - they compared records and lists by reference, unions by tag, strings by
// address. With a hook installed, `eqExpr`, the ordering emitters, `Set.add` and `Map.add` ask
// it first; `None` (and the legacy front-end, which installs nothing) means the shape-driven
// code below.
// ---------------------------------------------------------------------------

/// `left = right` as a raw bool.
let mutable structuralEqualityHook : LoweredExpr -> LoweredExpr -> HL.Expr option = fun _ _ -> None

/// `compare left right` as a raw int: negative, zero or positive.
let mutable structuralCompareHook : LoweredExpr -> LoweredExpr -> HL.Expr option = fun _ _ -> None

/// `Set.add item set`.
let mutable sortedSetAddHook : LoweredExpr -> LoweredExpr -> LoweredExpr option = fun _ _ -> None

/// `Map.add key value map`.
let mutable sortedMapAddHook : LoweredExpr -> LoweredExpr -> LoweredExpr -> LoweredExpr option = fun _ _ _ -> None

type FSharpCharPredicateOperation =
    | FSharpCharIsDigit
    | FSharpCharIsLetter
    | FSharpCharIsLetterOrDigit
    | FSharpCharIsWhiteSpace
    | FSharpCharIsUpper
    | FSharpCharIsLower
    | FSharpCharIsHighSurrogate
    | FSharpCharIsLowSurrogate

let fsharpCharPredicateBuiltinSemantics =
    function
    | FSharpCharIsDigit -> Some BuiltinMetadata.CharIsDigitAscii
    | FSharpCharIsLetter -> Some BuiltinMetadata.CharIsLetterAscii
    | FSharpCharIsLetterOrDigit -> Some BuiltinMetadata.CharIsLetterOrDigitAscii
    | FSharpCharIsWhiteSpace -> Some BuiltinMetadata.CharIsWhitespaceAscii
    | FSharpCharIsUpper
    | FSharpCharIsLower
    | FSharpCharIsHighSurrogate
    | FSharpCharIsLowSurrogate -> None

let fsharpCharPredicateBuiltinName operation =
    fsharpCharPredicateBuiltinSemantics operation
    |> Option.map BuiltinMetadata.fSharpCharPredicateBuiltinName

type FSharpCharCaseConversionOperation =
    | FSharpCharToUpper
    | FSharpCharToUpperInvariant
    | FSharpCharToLower
    | FSharpCharToLowerInvariant

let charPredicateAsciiRange value low high =
    HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [value; intLit low]); HL.Op(ICmp(W64, Le), [value; intLit high])])

let lowerResolvedFSharpCharPredicateValue operation (value: LoweredExpr) =
    let code = coerceIntExpr W64 value.Expr value.Shape
    let charEq expected = HL.Op(ICmp(W64, Eq), [code; intLit expected])
    match operation with
    | FSharpCharIsHighSurrogate ->
        {
            Expr =
                HL.Op(IAnd W64, [
                    HL.Op(ICmp(W64, Ge), [code; intLit 0xD800L])
                    HL.Op(ICmp(W64, Le), [code; intLit 0xDBFFL])
                ])
            Shape = int32Shape
        }
    | FSharpCharIsLowSurrogate ->
        {
            Expr =
                HL.Op(IAnd W64, [
                    HL.Op(ICmp(W64, Ge), [code; intLit 0xDC00L])
                    HL.Op(ICmp(W64, Le), [code; intLit 0xDFFFL])
                ])
            Shape = int32Shape
        }
    | FSharpCharIsUpper ->
        { Expr = charPredicateAsciiRange code 65L 90L; Shape = int32Shape }
    | FSharpCharIsLower ->
        { Expr = charPredicateAsciiRange code 97L 122L; Shape = int32Shape }
    | FSharpCharIsDigit ->
        let expr =
            match if useFSharpCharPredicateBuiltins() then fsharpCharPredicateBuiltinName operation else None with
            | Some builtin -> call builtin [code]
            | None -> charPredicateAsciiRange code 48L 57L
        { Expr = expr; Shape = int32Shape }
    | FSharpCharIsLetter ->
        let expr =
            match if useFSharpCharPredicateBuiltins() then fsharpCharPredicateBuiltinName operation else None with
            | Some builtin ->
                call builtin [code]
            | None ->
                HL.Op(IOr W64, [charPredicateAsciiRange code 65L 90L; charPredicateAsciiRange code 97L 122L])
        { Expr = expr; Shape = int32Shape }
    | FSharpCharIsLetterOrDigit ->
        let expr =
            match if useFSharpCharPredicateBuiltins() then fsharpCharPredicateBuiltinName operation else None with
            | Some builtin ->
                call builtin [code]
            | None ->
                HL.Op(
                    IOr W64,
                    [
                        charPredicateAsciiRange code 48L 57L
                        HL.Op(IOr W64, [charPredicateAsciiRange code 65L 90L; charPredicateAsciiRange code 97L 122L])
                    ])
        { Expr = expr; Shape = int32Shape }
    | FSharpCharIsWhiteSpace ->
        let expr =
            match if useFSharpCharPredicateBuiltins() then fsharpCharPredicateBuiltinName operation else None with
            | Some builtin ->
                call builtin [code]
            | None ->
                HL.Op(IOr W64, [charEq 32L; HL.Op(IOr W64, [charEq 9L; HL.Op(IOr W64, [charEq 10L; charEq 13L])])])
        { Expr = expr; Shape = int32Shape }

type PatternBinding = {
    Name: string
    Value: HL.Expr
    Shape: ValueShape
}

type LoweredPattern = {
    Tests: HL.Expr list
    Bindings: PatternBinding list
}

let mutable freshCounter = 0

let freshIdent prefix =
    freshCounter <- freshCounter + 1
    sourceIdent (sprintf "__fsharp_%s_%d" prefix freshCounter)

let fsharpValueToRawFloat64BitsExpr value =
    LayoutEmit.fsharpValueToRawFloat64BitsExpr value

let fsharpFloatParseOkRawExpr value =
    fsharpBuiltin "fsharp_float_parse_ok_raw" [value]

let fsharpInt64ParseRawExpr value =
    fsharpBuiltin "fsharp_int64_parse_raw" [value]

let fsharpInt64ParseOkRawExpr value =
    fsharpBuiltin "fsharp_int64_parse_ok_raw" [value]

let fsharpUInt64ParseOkRawExpr value =
    fsharpBuiltin "fsharp_uint64_parse_ok_raw" [value]

let fsharpInt64ParseRadixRawExpr value radix =
    fsharpBuiltin "fsharp_int64_parse_radix_raw" [value; radix]

let fsharpInt64ParseRadixOkRawExpr value radix =
    fsharpBuiltin "fsharp_int64_parse_radix_ok_raw" [value; radix]

let fsharpUInt64ParseRadixOkRawExpr value radix =
    fsharpBuiltin "fsharp_uint64_parse_radix_ok_raw" [value; radix]

let fsharpIntegerParseRawExpr value radix =
    match radix with
    | Some radixExpr -> fsharpInt64ParseRadixRawExpr value radixExpr
    | None -> fsharpInt64ParseRawExpr value

let fsharpIntegerParseOkRawExpr targetShape value radix =
    match targetShape, radix with
    | IntValue(W64, Unsigned), Some radixExpr -> fsharpUInt64ParseRadixOkRawExpr value radixExpr
    | IntValue(W64, Unsigned), None -> fsharpUInt64ParseOkRawExpr value
    | _, Some radixExpr -> fsharpInt64ParseRadixOkRawExpr value radixExpr
    | _, None -> fsharpInt64ParseOkRawExpr value

let unitConst expr =
    caseName expr = "Const"
    && (unionCaseAndFields expr |> snd |> List.head |> snd |> caseName) = "Unit"

let rawFloat64BitsExprForShape shape expr =
    LayoutEmit.rawFloat64BitsExprForShape shape expr

let aggregateSlotExprForShape shape expr =
    LayoutEmit.aggregateSlotExprForShape shape expr

let aggregateSlotExpr (value: LoweredExpr) =
    aggregateSlotExprForShape value.Shape value.Expr

let aggregateSlotLoadExprForShape shape expr =
    LayoutEmit.aggregateSlotLoadExprForShape shape expr

let arrayOrListIsArray (fields: (string * obj) list) =
    tryField "isArray" fields
    |> Option.bind (function :? bool as isArray -> Some isArray | _ -> None)
    |> Option.defaultValue false

let rec containsUnitArgumentPattern value =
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

let shapeOfLiteralExpr expr =
    match expr with
    | HL.Lit(HL.LInt n) -> shapeOfIntLiteral n
    | HL.Lit(HL.LFloat _) -> FloatValue
    | HL.Lit(HL.LString _) -> StringValue
    | _ -> UnknownValue

let fsharpFloatConstShape () =
    if useFSharpRawFloatIntrinsics() then RawFloat64Value else FloatValue

let shapeOfConstValue value =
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

let literalForShape shape lit =
    match shape, lit with
    | RawFloat64Value, HL.Lit(HL.LFloat value) -> rawFloat64BitsLit value
    | _ -> lit

let tryMergeRecordShapeName (leftName: string) (rightName: string) =
    if leftName = rightName then
        Some leftName
    elif leftName.EndsWith("." + rightName, StringComparison.Ordinal) then
        Some leftName
    elif rightName.EndsWith("." + leftName, StringComparison.Ordinal) then
        Some rightName
    else
        None

let rec mergeValueShape left right =
    match left, right with
    | CharValue, CharValue -> CharValue
    | EnumValue leftName, EnumValue rightName when leftName = rightName -> EnumValue leftName
    | IntValue(leftWidth, leftSign), IntValue(rightWidth, rightSign) ->
        widenIntShape leftWidth leftSign rightWidth rightSign
    | CharValue, IntValue(width, _)
    | IntValue(width, _), CharValue -> IntValue(width, Unsigned)
    | RawFloat64Value, IntValue _
    | IntValue _, RawFloat64Value -> RawFloat64Value
    | RawFloat64Value, FloatValue
    | FloatValue, RawFloat64Value when useFSharpRawFloatIntrinsics() -> RawFloat64Value
    | FloatValue, IntValue _
    | IntValue _, FloatValue -> FloatValue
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
    | ResultValue(leftOk, leftErr), ResultValue(rightOk, rightErr) ->
        ResultValue(mergeValueShape leftOk rightOk, mergeValueShape leftErr rightErr)
    | ChoiceValue leftElems, ChoiceValue rightElems when leftElems.Length = rightElems.Length ->
        ChoiceValue(List.map2 mergeValueShape leftElems rightElems)
    | LazyValue leftElem, LazyValue rightElem ->
        LazyValue(mergeValueShape leftElem rightElem)
    | ArrayValue leftElem, ArrayValue rightElem ->
        ArrayValue(mergeValueShape leftElem rightElem)
    | Array2DValue leftElem, Array2DValue rightElem ->
        Array2DValue(mergeValueShape leftElem rightElem)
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
    | ClassValue(leftName, leftFields), ClassValue(rightName, rightFields) when leftName = rightName && leftFields.Length = rightFields.Length ->
        ClassValue(leftName, List.map2 mergeValueShape leftFields rightFields)
    | ArrayBackedListValue leftElem, ArrayBackedListValue rightElem ->
        ArrayBackedListValue(mergeValueShape leftElem rightElem)
    | ListValue leftElem, ListValue rightElem ->
        ListValue(mergeValueShape leftElem rightElem)
    | TypedMapValue(leftKey, leftValue), TypedMapValue(rightKey, rightValue) ->
        TypedMapValue(mergeValueShape leftKey rightKey, mergeValueShape leftValue rightValue)
    | StaticStringMapValue(leftHelper, leftValue), StaticStringMapValue(rightHelper, rightValue) when leftHelper = rightHelper ->
        StaticStringMapValue(leftHelper, mergeValueShape leftValue rightValue)
    | StaticStringMapValue(_, leftValue), StaticStringMapValue(_, rightValue) ->
        TypedMapValue(StringValue, mergeValueShape leftValue rightValue)
    | StaticStringMapValue(_, staticValue), TypedMapValue(keyShape, valueShape)
    | TypedMapValue(keyShape, valueShape), StaticStringMapValue(_, staticValue) ->
        TypedMapValue(mergeValueShape StringValue keyShape, mergeValueShape staticValue valueShape)
    | StaticStringMapValue(_, staticValue), MapValue
    | MapValue, StaticStringMapValue(_, staticValue) ->
        TypedMapValue(StringValue, staticValue)
    | MapValue, TypedMapValue _
    | TypedMapValue _, MapValue ->
        if left = MapValue then right else left
    | FunctionValue(leftParams, leftReturn), FunctionValue(rightParams, rightReturn) when leftParams.Length = rightParams.Length ->
        FunctionValue(List.map2 mergeValueShape leftParams rightParams, mergeValueShape leftReturn rightReturn)
    | _ when left = right -> left
    | _ -> UnknownValue

let rec mergeBranchValueShape left right =
    match left, right with
    | UnknownValue, shape
    | shape, UnknownValue -> shape
    | EnumValue leftName, EnumValue rightName when leftName = rightName -> EnumValue leftName
    | IntValue(leftWidth, leftSign), IntValue(rightWidth, rightSign) ->
        widenIntShape leftWidth leftSign rightWidth rightSign
    | RawFloat64Value, IntValue _
    | IntValue _, RawFloat64Value -> RawFloat64Value
    | RawFloat64Value, FloatValue
    | FloatValue, RawFloat64Value when useFSharpRawFloatIntrinsics() -> RawFloat64Value
    | FloatValue, IntValue _
    | IntValue _, FloatValue -> FloatValue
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
    | ResultValue(leftOk, leftErr), ResultValue(rightOk, rightErr) ->
        ResultValue(mergeBranchValueShape leftOk rightOk, mergeBranchValueShape leftErr rightErr)
    | ChoiceValue leftElems, ChoiceValue rightElems when leftElems.Length = rightElems.Length ->
        ChoiceValue(List.map2 mergeBranchValueShape leftElems rightElems)
    | LazyValue leftElem, LazyValue rightElem ->
        LazyValue(mergeBranchValueShape leftElem rightElem)
    | ArrayValue leftElem, ArrayValue rightElem ->
        ArrayValue(mergeBranchValueShape leftElem rightElem)
    | Array2DValue leftElem, Array2DValue rightElem ->
        Array2DValue(mergeBranchValueShape leftElem rightElem)
    | JsArrayValue leftElem, JsArrayValue rightElem ->
        JsArrayValue(mergeBranchValueShape leftElem rightElem)
    | ResizeArrayValue leftElem, ResizeArrayValue rightElem ->
        ResizeArrayValue(mergeBranchValueShape leftElem rightElem)
    | ArrayBackedListValue leftElem, ListValue rightElem
    | ListValue leftElem, ArrayBackedListValue rightElem ->
        ListValue(mergeBranchValueShape leftElem rightElem)
    | ArrayBackedListValue leftElem, ArrayBackedListValue rightElem ->
        ArrayBackedListValue(mergeBranchValueShape leftElem rightElem)
    | DictionaryValue(leftKey, leftValue), DictionaryValue(rightKey, rightValue) ->
        DictionaryValue(mergeBranchValueShape leftKey rightKey, mergeBranchValueShape leftValue rightValue)
    | HashSetValue leftElem, HashSetValue rightElem ->
        HashSetValue(mergeBranchValueShape leftElem rightElem)
    | StackValue leftElem, StackValue rightElem ->
        StackValue(mergeBranchValueShape leftElem rightElem)
    | ClassValue(leftName, leftFields), ClassValue(rightName, rightFields) when leftName = rightName && leftFields.Length = rightFields.Length ->
        ClassValue(leftName, List.map2 mergeBranchValueShape leftFields rightFields)
    | ListValue leftElem, ListValue rightElem ->
        ListValue(mergeBranchValueShape leftElem rightElem)
    | TypedMapValue(leftKey, leftValue), TypedMapValue(rightKey, rightValue) ->
        TypedMapValue(mergeBranchValueShape leftKey rightKey, mergeBranchValueShape leftValue rightValue)
    | StaticStringMapValue(leftHelper, leftValue), StaticStringMapValue(rightHelper, rightValue) when leftHelper = rightHelper ->
        StaticStringMapValue(leftHelper, mergeBranchValueShape leftValue rightValue)
    | StaticStringMapValue(_, leftValue), StaticStringMapValue(_, rightValue) ->
        TypedMapValue(StringValue, mergeBranchValueShape leftValue rightValue)
    | StaticStringMapValue(_, staticValue), TypedMapValue(keyShape, valueShape)
    | TypedMapValue(keyShape, valueShape), StaticStringMapValue(_, staticValue) ->
        TypedMapValue(mergeBranchValueShape StringValue keyShape, mergeBranchValueShape staticValue valueShape)
    | StaticStringMapValue(_, staticValue), MapValue
    | MapValue, StaticStringMapValue(_, staticValue) ->
        TypedMapValue(StringValue, staticValue)
    | MapValue, TypedMapValue _
    | TypedMapValue _, MapValue ->
        if left = MapValue then right else left
    | FunctionValue(leftParams, leftReturn), FunctionValue(rightParams, rightReturn) when leftParams.Length = rightParams.Length ->
        FunctionValue(List.map2 mergeBranchValueShape leftParams rightParams, mergeBranchValueShape leftReturn rightReturn)
    | _ when left = right -> left
    | _ -> UnknownValue

let isSynPatValue value =
    not (isNull value)
    && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynPat", StringComparison.Ordinal)

let rec immediatePatternChildren value =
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

let immediatePatternFields fields =
    fields |> List.collect (snd >> immediatePatternChildren)

let longIdentNameFromFields fields =
    tryField "longDotId" fields
    |> Option.map collectIdentTexts
    |> Option.bind List.tryLast

let longIdentPathFromFields fields =
    tryField "longDotId" fields
    |> Option.map collectIdentTexts
    |> Option.filter (List.isEmpty >> not)
    |> Option.map qualifiedName

let rec parsePattern pat =
    let cname = caseName pat
    let _, fields = unionCaseAndFields pat
    match cname with
    | "Wild" -> PatWild
    | "Named" ->
        let names =
            tryField "ident" fields
            |> Option.map collectIdentTexts
            |> Option.filter (List.isEmpty >> not)
            |> Option.defaultValue (collectIdentTexts pat)
        match names with
        | [] -> PatNamed "_"
        | [name] -> PatNamed name
        | names -> PatUnion(qualifiedName names, [])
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
        match simpleName caseText, args with
        | ("true" | "True"), [] -> PatConst(intLit 1L, int32Shape)
        | ("false" | "False"), [] -> PatConst(intLit 0L, int32Shape)
        | _ ->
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
        | ["true"]
        | ["True"] -> PatConst(intLit 1L, int32Shape)
        | ["false"]
        | ["False"] -> PatConst(intLit 0L, int32Shape)
        | [name] -> PatNamed name
        | names when immediatePatternFields fields |> List.isEmpty ->
            PatUnion(qualifiedName names, [])
        | name :: args -> PatUnion(name, args |> List.map PatNamed)
        | [] -> PatWild

let rec parsedPatternSummary pat =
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

let boundNamesOfParsedPattern pat =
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

let emitIgnored value body =
    HL.Let([freshIdent "ignore"], value, body)

let closureValue prefix paramIds body =
    let fnId = freshIdent prefix
    HL.LetRec([(fnId, HL.Params.plain paramIds, None, body)], HL.Var fnId)

let closureValueWithBindings prefix bindings paramIds body =
    let closure = closureValue prefix paramIds body
    List.foldBack (fun (name, value) acc -> HL.Let([name], value, acc)) bindings closure

let dwJsNullLit =
    intLit (int64 Js.Value.Tagged.jsNull)

let dwTaggedInt value =
    tagForHiddenSlot "int64" value

let dwUntagInt value =
    untagFromHiddenSlot "int64" value

let tryFSharpStringOfValue (value: LoweredExpr) =
    match value.Shape with
    | StringValue -> Some value.Expr
    | CharValue -> Some(call "fsharp_char_to_string" [value.Expr])
    | IntValue(W64, Unsigned) when LayoutEmit.exactIntegerSlots () ->
        // The integer formatter is signed. A uint64 with its top bit set is printed as
        // (v / 10) followed by (v % 10), both of which fit a signed 64-bit integer.
        let valueId = freshIdent "uint64_to_string"
        let quotientId = freshIdent "uint64_to_string_q"
        let v = HL.Var valueId
        let q = HL.Var quotientId
        Some(
            HL.Let(
                [valueId],
                value.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Ge), [v; intLit 0L]),
                    call "fsharp_int64_to_string" [v],
                    HL.Let(
                        [quotientId],
                        HL.Op(IDivU W64, [v; intLit 10L]),
                        sharedAbiBuiltin
                            "str_concat"
                            [ call "fsharp_int64_to_string" [q]
                              call "fsharp_int64_to_string" [HL.Op(ISub W64, [v; HL.Op(IMul W64, [q; intLit 10L])])] ]))))
    | IntValue(width, sign) -> Some(call "fsharp_int64_to_string" [coerceIntExpr W64 value.Expr (IntValue(width, sign))])
    | RawFloat64Value -> Some(call "fsharp_float_to_string" [boxRawFloat64Bits value.Expr])
    | FloatValue -> Some(call "fsharp_float_to_string" [value.Expr])
    | _ -> None

let fsharpStringOfValue (value: LoweredExpr) =
    match tryFSharpStringOfValue value with
    | Some expr -> expr
    | None -> failwithf "No typed F# string conversion for shape %A" value.Shape

let isFSharpByteArrayElementShape = function
    | IntValue(W8, Unsigned) -> true
    | _ -> false

let byteArrayElementExpr (value: LoweredExpr) =
    HL.Op(IAnd W64, [coerceIntExpr W64 value.Expr value.Shape; intLit 0xFFL])

let byteArrayValueExpr valueExpr =
    HL.Op(IAnd W64, [valueExpr; intLit 0xFFL])

/// Allocate a fixed-size array of `lengthExpr` elements.
///
/// The runtime's array header keeps the length in 16 bits, and its allocators answer a request
/// they cannot satisfy by RETURNING 0 - which the caller then indexes as if it were an array.
/// That is how the Unicode data table (an 815 KB byte[]) came back as garbage and
/// `textengine-unicode-mini-conformance-failures` computed 3600 failures instead of 0. An array
/// this runtime cannot represent is an error, so it is raised as one, here, for both front-ends.
let fsharpFixedArrayAlloc elemShape lengthExpr =
    let isBytes = isFSharpByteArrayElementShape elemShape
    // fsharp_byte_array_alloc refuses len >= 0xFFFF; the slot arrays refuse len + 1 >= 0xFFFF.
    let limit = if isBytes then 0xFFFFL else 0xFFFEL
    let builtin =
        if isBytes then "fsharp_byte_array_alloc"
        elif aggregateSlotIsGcRoot elemShape then "fsharp_array_alloc_root"
        else "fsharp_array_alloc_raw"
    let lenId = freshIdent "array_alloc_len"
    let len = HL.Var lenId
    HL.Let(
        [lenId],
        lengthExpr,
        HL.IfRawBool(
            HL.Op(ICmp(W64, Lt), [len; intLit limit]),
            call builtin [tagForHiddenSlot "int64" len],
            HL.Throw(
                0,
                [ LayoutEmit.runtimeExceptionValue
                      "|System.OutOfMemoryException|System.SystemException|System.Exception|"
                      "array length exceeds what this runtime can allocate (65534 elements)" ])))

let fsharpResizeArrayNew () =
    fsharpBuiltin "fsharp_resize_array_new" []

let isFsharpTupleCtorName name =
    name = "fsharp_tuple_new" || name.StartsWith("fsharp_tuple_new:", StringComparison.Ordinal)

let isFsharpListConsCtorName name =
    name = "fsharp_list_cons" || name.StartsWith("fsharp_list_cons:", StringComparison.Ordinal)

let fsharpOptionUnionName = "__FSharpOption"

let lowerOptionNone () =
    if useFSharpImmediateNullaryUnions() then
        intLit (smi 0L)
    else
        fsharpBuiltin (fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:None" fsharpOptionUnionName) [false]) [intLit (smi 0L)]

let lowerOptionSomeValue (value: LoweredExpr) =
    fsharpBuiltin
        (fsharpAggregateCtorWithMask
            (sprintf "fsharp_union_new:%s:Some" fsharpOptionUnionName)
            [false; aggregateSlotIsGcRoot value.Shape])
        [intLit (smi 1L); aggregateSlotExpr value]

type PrivateFSharpChoiceCaseOperation = {
    CaseIndex: int
    Arity: int
}

let lowerValueOptionNone () =
    lowerOptionNone ()

let lowerValueOptionSomeValue (value: LoweredExpr) =
    lowerOptionSomeValue value

type ParserHelperSemantic =
    | ParserHelperAdvance
    | ParserHelperAtEnd
    | ParserHelperCheck
    | ParserHelperCreate
    | ParserHelperCreateArray
    | ParserHelperExpect
    | ParserHelperMatchTok
    | ParserHelperPeek

type NativeAbiOperation =
    | NativeAbiLoadI8
    | NativeAbiLoadU8
    | NativeAbiLoadI16
    | NativeAbiLoadU16
    | NativeAbiLoadI32
    | NativeAbiLoadU32
    | NativeAbiLoad64
    | NativeAbiStore8
    | NativeAbiStore16
    | NativeAbiStore32
    | NativeAbiStore64
    | NativeAbiDocumentWorldIndexOf
    | NativeAbiDocumentWorldSubstring
    | NativeAbiDocumentWorldStringEquals
    | NativeAbiDocumentWorldObjectStringEquals
    | NativeAbiDocumentWorldCreateElement
    | NativeAbiDocumentWorldCreateTextNode
    | NativeAbiDocumentWorldAppendChild

type StaticRegexOperation =
    | StaticRegexMatches
    | StaticRegexMatch
    | StaticRegexIsMatch
    | StaticRegexReplace
    | StaticRegexEscape

type StaticStopwatchOperation =
    | StaticStopwatchGetTimestamp
    | StaticStopwatchStartNew

type StaticFloatPredicateOperation =
    | StaticFloatIsNaN
    | StaticFloatIsInfinity
    | StaticFloatIsPositiveInfinity
    | StaticFloatIsNegativeInfinity

type StaticFloatMathOperation =
    | StaticFloatMathSin
    | StaticFloatMathCos
    | StaticFloatMathTan
    | StaticFloatMathAsin
    | StaticFloatMathAcos
    | StaticFloatMathAtan
    | StaticFloatMathLog
    | StaticFloatMathLog2
    | StaticFloatMathLog10
    | StaticFloatMathExp
    | StaticFloatMathCbrt
    | StaticFloatMathAtan2

type UnicodeUcdOperation =
    | UnicodeUcdGeneralCategory
    | UnicodeUcdBidiClass
    | UnicodeUcdCanonicalCombiningClass
    | UnicodeUcdBidiPairedBracketType
    | UnicodeUcdBidiPairedBracket
    | UnicodeUcdBidiMirroringGlyph
    | UnicodeUcdScript
    | UnicodeUcdJoiningType
    | UnicodeUcdJoiningGroup
    | UnicodeUcdIndicSyllabicCategory
    | UnicodeUcdIndicPositionalCategory
    | UnicodeUcdGraphemeClusterBreak
    | UnicodeUcdWordBreak
    | UnicodeUcdSentenceBreak
    | UnicodeUcdLineBreak
    | UnicodeUcdEastAsianWidth
    | UnicodeUcdVerticalOrientation
    | UnicodeUcdIsEmoji
    | UnicodeUcdIsEmojiPresentation
    | UnicodeUcdIsEmojiModifier
    | UnicodeUcdIsEmojiModifierBase
    | UnicodeUcdIsEmojiComponent
    | UnicodeUcdIsExtendedPictographic
    | UnicodeUcdNfcQuickCheck
    | UnicodeUcdNfdQuickCheck
    | UnicodeUcdNfkcQuickCheck
    | UnicodeUcdNfkdQuickCheck
    | UnicodeUcdIsAlphabetic
    | UnicodeUcdIsWhiteSpace
    | UnicodeUcdIsDefaultIgnorable
    | UnicodeUcdIsGraphemeBase
    | UnicodeUcdIsGraphemeExtend
    | UnicodeUcdIsBidiControl
    | UnicodeUcdIsJoinControl
    | UnicodeUcdIsIdStart
    | UnicodeUcdIsIdContinue
    | UnicodeUcdIsXidStart
    | UnicodeUcdIsXidContinue
    | UnicodeUcdIsMath
    | UnicodeUcdIsUppercase
    | UnicodeUcdIsLowercase
    | UnicodeUcdIsNoncharacter
    | UnicodeUcdIsVariationSelector
    | UnicodeUcdCanonicalDecomposition
    | UnicodeUcdCompatibilityDecomposition
    | UnicodeUcdCanonicalCompose
    | UnicodeUcdSimpleUppercase
    | UnicodeUcdSimpleLowercase
    | UnicodeUcdSimpleTitlecase

type FSharpOptionOperation =
    | FSharpOptionBind
    | FSharpOptionDefaultWith
    | FSharpOptionFlatten
    | FSharpOptionGet
    | FSharpOptionIsNone
    | FSharpOptionIsSome
    | FSharpOptionMap
    | FSharpOptionOrElse
    | FSharpOptionOrElseWith
    | FSharpOptionToList

type BclCollectionConstructorOperation =
    | BclConcurrentDictionaryConstructor
    | BclDictionaryConstructor
    | BclHashSetConstructor
    | BclListConstructor
    | BclResizeArrayConstructor
    | BclStackConstructor

type BclStreamConstructorOperation =
    | BclBrotliStreamConstructor
    | BclDeflateStreamConstructor
    | BclMemoryStreamConstructor

type FSharpStringModuleOperation =
    | FSharpStringConcat
    | FSharpStringFilter

type FSharpCollectionEmptyOperation =
    | FSharpArrayEmpty
    | FSharpListEmpty
    | FSharpSeqEmpty
    | FSharpSetEmpty
    | FSharpMapEmpty

type PrivateFSharpOptionCaseOperation =
    | PrivateFSharpOptionNone
    | PrivateFSharpOptionSome
    | PrivateFSharpValueOptionNone
    | PrivateFSharpValueOptionSome

type PrivateFSharpResultCaseOperation =
    | PrivateFSharpResultError
    | PrivateFSharpResultOk

type FSharpMapOperation =
    | FSharpMapAdd
    | FSharpMapChange
    | FSharpMapContainsKey
    | FSharpMapFind
    | FSharpMapFold
    | FSharpMapIsEmpty
    | FSharpMapMap
    | FSharpMapOfList
    | FSharpMapRemove
    | FSharpMapToSeq
    | FSharpMapTryFind

type FSharpSetOperation =
    | FSharpSetAdd
    | FSharpSetContains
    | FSharpSetExists
    | FSharpSetForall
    | FSharpSetOfList
    | FSharpSetUnion

type FSharpArray2DModuleOperation =
    | FSharpArray2DCreate

type FSharpArrayModuleOperation =
    | FSharpArrayAppend
    | FSharpArrayConcat
    | FSharpArrayCopy
    | FSharpArrayCreate
    | FSharpArrayInit
    | FSharpArrayIsEmpty
    | FSharpArrayLength
    | FSharpArraySortWith
    | FSharpArraySub
    | FSharpArrayZeroCreate

type FSharpSeqModuleOperation =
    | FSharpSeqConcat
    | FSharpSeqIsEmpty
    | FSharpSeqLength
    | FSharpSeqTruncate

type FSharpListModuleOperation =
    | FSharpListAppend
    | FSharpListCollect
    | FSharpListContains
    | FSharpListConcat
    | FSharpListIndexed
    | FSharpListIsEmpty
    | FSharpListLength
    | FSharpListPartition
    | FSharpListSingleton
    | FSharpListSortBy
    | FSharpListSortWith
    | FSharpListTruncate
    | FSharpListTryItem

type FSharpArrayCollectionOperation =
    | FSharpArrayCollectionFilter
    | FSharpArrayCollectionMap
    | FSharpArrayCollectionMapi
    | FSharpArrayCollectionTruncate

type FSharpCollectionOperation =
    | FSharpCollectionAppend
    | FSharpCollectionAverageBy
    | FSharpCollectionChoose
    | FSharpCollectionCollect
    | FSharpCollectionContains
    | FSharpCollectionCountBy
    | FSharpCollectionDistinct
    | FSharpCollectionExists
    | FSharpCollectionFilter
    | FSharpCollectionFind
    | FSharpCollectionFold
    | FSharpCollectionForall
    | FSharpCollectionHead
    | FSharpCollectionIsEmpty
    | FSharpCollectionIter
    | FSharpCollectionIteri
    | FSharpCollectionLength
    | FSharpCollectionMap
    | FSharpCollectionMap2
    | FSharpCollectionMapi
    | FSharpCollectionMax
    | FSharpCollectionMaxBy
    | FSharpCollectionMin
    | FSharpCollectionMinBy
    | FSharpCollectionRev
    | FSharpCollectionSkip
    | FSharpCollectionSkipWhile
    | FSharpCollectionSort
    | FSharpCollectionSortBy
    | FSharpCollectionSortWith
    | FSharpCollectionSum
    | FSharpCollectionSumBy
    | FSharpCollectionTake
    | FSharpCollectionTryFind
    | FSharpCollectionTryFindBack
    | FSharpCollectionTryFindIndex
    | FSharpCollectionTryHead
    | FSharpCollectionTryLast
    | FSharpCollectionTryPick

type FSharpCoreScalarOperator =
    | FSharpCoreCompare
    | FSharpCoreScalarMax
    | FSharpCoreScalarMin
    | FSharpCoreAddition
    | FSharpCoreAppend
    | FSharpCoreBitwiseAnd
    | FSharpCoreBitwiseOr
    | FSharpCoreBooleanAnd
    | FSharpCoreBooleanOr
    | FSharpCoreColonColon
    | FSharpCoreComposeLeft
    | FSharpCoreComposeRight
    | FSharpCoreDivision
    | FSharpCoreEquality
    | FSharpCoreExclusiveOr
    | FSharpCoreExponentiation
    | FSharpCoreGreaterThan
    | FSharpCoreGreaterThanOrEqual
    | FSharpCoreInequality
    | FSharpCoreLeftShift
    | FSharpCoreLessThan
    | FSharpCoreLessThanOrEqual
    | FSharpCoreModulus
    | FSharpCoreMultiply
    | FSharpCorePipeLeft
    | FSharpCorePipeLeft2
    | FSharpCorePipeRight
    | FSharpCorePipeRight2
    | FSharpCoreRightShift
    | FSharpCoreSubtraction
    | FSharpCoreUnaryNegation

type FSharpCoreFunction =
    | FSharpCoreAbs
    | FSharpCoreAcos
    | FSharpCoreAsin
    | FSharpCoreAtan
    | FSharpCoreAtan2
    | FSharpCoreBox
    | FSharpCoreByte
    | FSharpCoreCeil
    | FSharpCoreChar
    | FSharpCoreCos
    | FSharpCoreDouble
    | FSharpCoreEnum
    | FSharpCoreEprintfn
    | FSharpCoreExp
    | FSharpCoreFailwith
    | FSharpCoreFailwithf
    | FSharpCoreFloat
    | FSharpCoreFloat32
    | FSharpCoreFloor
    | FSharpCoreFst
    | FSharpCoreHash
    | FSharpCoreId
    | FSharpCoreIgnore
    | FSharpCoreInt
    | FSharpCoreInt8
    | FSharpCoreInt16
    | FSharpCoreInt32
    | FSharpCoreInt64
    | FSharpCoreInvalidArg
    | FSharpCoreIsNull
    | FSharpCoreLog
    | FSharpCoreLog10
    | FSharpCoreLock
    | FSharpCoreMax
    | FSharpCoreMin
    | FSharpCoreNot
    | FSharpCoreLogicalNot
    | FSharpCoreObj
    | FSharpCorePrintfn
    | FSharpCoreRound
    | FSharpCoreSByte
    | FSharpCoreSeq
    | FSharpCoreSingle
    | FSharpCoreSin
    | FSharpCoreSprintf
    | FSharpCoreSqrt
    | FSharpCoreString
    | FSharpCoreSnd
    | FSharpCoreTan
    | FSharpCoreTruncate
    | FSharpCoreUInt
    | FSharpCoreUInt8
    | FSharpCoreUInt16
    | FSharpCoreUInt32
    | FSharpCoreUInt64

type FSharpLanguagePrimitiveOperation =
    | FSharpLanguagePhysicalHash

type ResolvedFSharpCalleeSemantic =
    | ResolvedFSharpArrayBlit
    | ResolvedFSharpArrayCopy
    | ResolvedFSharpSeqCast
    | ResolvedFSharpListToArrayConversion
    | ResolvedFSharpSeqToArrayConversion
    | ResolvedFSharpArrayToListConversion
    | ResolvedFSharpSeqToListConversion
    | ResolvedFSharpMapOfListConversion
    | ResolvedFSharpDictConversion
    | ResolvedFSharpSetOfListConversion
    | ResolvedFSharpSetConversion
    | ResolvedFSharpCollectionIdentity
    | ResolvedFSharpCollectionOp of FSharpCollectionOperation
    | ResolvedFSharpArrayCollectionOp of FSharpArrayCollectionOperation
    | ResolvedFSharpArrayModuleOp of FSharpArrayModuleOperation
    | ResolvedFSharpArray2DModuleOp of FSharpArray2DModuleOperation
    | ResolvedFSharpListModuleOp of FSharpListModuleOperation
    | ResolvedFSharpSeqModuleOp of FSharpSeqModuleOperation
    | ResolvedFSharpMapOp of FSharpMapOperation
    | ResolvedFSharpSetOp of FSharpSetOperation
    | ResolvedFSharpStringModuleOp of FSharpStringModuleOperation
    | ResolvedFSharpCollectionEmptyValue of FSharpCollectionEmptyOperation
    | ResolvedFSharpCharPredicate of FSharpCharPredicateOperation
    | ResolvedFSharpCharCaseConversion of FSharpCharCaseConversionOperation
    | ResolvedFSharpCharConvertFromUtf32
    | ResolvedStaticObjectReferenceEquals
    | ResolvedStaticMathRound
    | ResolvedStaticHashCodeCombine
    | ResolvedStaticEnvironmentGetEnvironmentVariable
    | ResolvedStaticAssemblyGetExecutingAssembly
    | ResolvedStaticEncodingAsciiGetString
    | ResolvedStaticStopwatch of StaticStopwatchOperation
    | ResolvedStaticRegex of StaticRegexOperation
    | ResolvedStaticHtmlDecode
    | ResolvedStaticFloatPredicate of StaticFloatPredicateOperation
    | ResolvedStaticFloatMath of StaticFloatMathOperation
    | ResolvedFSharpStringJoin
    | ResolvedFSharpStringEquals
    | ResolvedFSharpStringIsNullOrEmpty
    | ResolvedFSharpStringIsNullOrWhiteSpace
    | ResolvedFSharpOptionOp of FSharpOptionOperation
    | ResolvedFSharpOptionGet
    | ResolvedFSharpOptionDefaultValue
    | ResolvedParserHelperCall of ParserHelperSemantic
    | ResolvedFSharpCoreFunction of FSharpCoreFunction
    | ResolvedFSharpCoreScalarOperator of FSharpCoreScalarOperator
    | ResolvedFSharpLanguagePrimitivesFunction of FSharpLanguagePrimitiveOperation
    | ResolvedFSharpEnumOfValue
    | ResolvedFSharpDefaultOf
    | ResolvedFSharpNumericParse of operation:FSharpNumericParseOperation * parseKind:FSharpNumericParseKind
    | ResolvedSystemConvert of convertKind:SystemConvertKind
    | ResolvedNativeAbiCall of NativeAbiOperation
    | ResolvedUnicodeUcdCall of UnicodeUcdOperation
    | ResolvedBclStringConstructor
    | ResolvedBclCollectionConstructor of BclCollectionConstructorOperation
    | ResolvedBclStringBuilderConstructor
    | ResolvedBclStreamConstructor of BclStreamConstructorOperation
    | ResolvedPrivateFSharpOptionCase of PrivateFSharpOptionCaseOperation
    | ResolvedPrivateFSharpResultCase of PrivateFSharpResultCaseOperation
    | ResolvedPrivateFSharpChoiceCase of PrivateFSharpChoiceCaseOperation

type ResolvedFSharpCallee = {
    SourceName: string
    CanonicalName: string
    AdditionalNames: string list
    LastName: string
    SemanticFacts: Set<ResolvedFSharpCalleeSemantic>
    Resolution: FSharpCalleeResolution
}

and FSharpCalleeResolution =
    | SourceBindingCallee
    | SemanticCallee
    | UnresolvedCallee

let calleeAllowsResolvedFSharpSemantics callee =
    callee.Resolution = SemanticCallee

let resolvedFSharpCalleeSemanticFacts callee =
    if not (calleeAllowsResolvedFSharpSemantics callee) then
        Set.empty
    else
        callee.SemanticFacts

let tryResolvedUnicodeUcdCall callee =
    resolvedFSharpCalleeSemanticFacts callee
    |> Seq.tryPick (function
        | ResolvedUnicodeUcdCall operation -> Some operation
        | _ -> None)

let optionElementShape shape =
    match shape with
    | OptionValue elemShape -> elemShape
    | _ -> UnknownValue

let mapKeyValueShapes shape =
    match shape with
    | TypedMapValue(keyShape, valueShape) -> keyShape, valueShape
    | StaticStringMapValue(_, valueShape) -> StringValue, valueShape
    | ListValue(TupleValue [keyShape; valueShape]) -> keyShape, valueShape
    | _ -> UnknownValue, UnknownValue

let mapTryFindResultShape shape =
    let _, valueShape = mapKeyValueShapes shape
    OptionValue valueShape

let rec sourceClassMemberAsBinding (classShape: SourceClassShape) (memberShape: SourceClassMember) : Binding = {
    Name = memberShape.Name
    SimpleName = memberShape.Name
    ModulePath = classShape.ModulePath
    OpenedModules = []
    Params = memberShape.Params
    ParamTypeNames = memberShape.ParamTypeNames
    ParamPatterns = memberShape.ParamPatterns
    ReturnTypeName = memberShape.ReturnTypeName
    HeadPat = memberShape.HeadPat
    Body = memberShape.Body
    IsMutable = memberShape.IsMutable
    IsFunction = memberShape.IsFunction
    IsMatchLambdaFunction = memberShape.IsMatchLambdaFunction
}

and sourceClassFieldLocalAccesses receiverExpr (classShape: SourceClassShape) fieldShapes =
    let names =
        (classShape.ConstructorParams |> List.map fst)
        @ (classShape.ClassFields |> List.map _.Name)
    let slots =
        (names, fieldShapes)
        ||> List.mapi2 (fun index name fieldShape ->
            let slot = int64 index
            let raw = fsharpPackedFieldGet receiverExpr slot
            name, slot, fieldShape, aggregateSlotLoadExprForShape fieldShape raw)
    let values =
        slots
        |> List.map (fun (name, _, fieldShape, readExpr) -> name, (readExpr, fieldShape))
        |> Map.ofList
    let stores =
        slots
        |> List.map (fun (name, slot, fieldShape, _) -> name, (receiverExpr, slot, fieldShape))
        |> Map.ofList
    values, stores

and splitSequentialElements expr =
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

and yieldOrReturnExpr expr =
    let _, fields = unionCaseAndFields expr
    tryField "expr" fields
    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
    |> Option.defaultWith (fun () -> failwithf "%s had no yielded expression; fields=%s" (caseName expr) (describeFields fields))

and isComputationEffectOnlyExpr expr =
    match caseName expr with
    | "IdentSet"
    | "LongIdentSet"
    | "DotSet"
    | "DotIndexedSet"
    | "While" -> true
    | _ -> false

and computationExpressionBody expr =
    let _, fields = unionCaseAndFields expr
    tryField "expr" fields
    |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
    |> Option.defaultWith (fun () -> failwithf "ComputationExpr had no body expression; fields=%s" (describeFields fields))

and dotIndexedArgExprs expr fields =
    let direct = synExprsInField "indexArgs" fields
    if direct.IsEmpty then
        exprChildFields expr
        |> List.tryItem 1
        |> Option.map (snd >> List.singleton)
        |> Option.defaultValue []
    else
        direct

and dotIndexedExpandedArgExprs expr fields =
    match dotIndexedArgExprs expr fields with
    | [single] ->
        match tupleExprElements single with
        | [] -> [single]
        | elems -> elems
    | args -> args

and array2DDataExpr elemShape arrayExpr =
    aggregateSlotLoadExprForShape (ArrayValue elemShape) (fsharpPackedFieldGet arrayExpr 1L)

and array2DFlatIndex row col arrayExpr =
    let cols = fsharpPackedFieldGetSmi arrayExpr 0L
    HL.Op(IAdd W64, [
        HL.Op(IMul W64, [row; cols])
        col
    ])

and lowerArray2DGet elemShape arrayExpr (row: LoweredExpr) (col: LoweredExpr) =
    let rowId = freshIdent "array2d_get_row"
    let colId = freshIdent "array2d_get_col"
    let rowValue = coerceIntExpr W64 (HL.Var rowId) row.Shape
    let colValue = coerceIntExpr W64 (HL.Var colId) col.Shape
    let data = array2DDataExpr elemShape arrayExpr
    HL.Let(
        [rowId],
        row.Expr,
        HL.Let(
            [colId],
            col.Expr,
            arrayGetForShape (ArrayValue elemShape) data (array2DFlatIndex rowValue colValue arrayExpr)))

and lowerArray2DSet elemShape arrayExpr (row: LoweredExpr) (col: LoweredExpr) (value: LoweredExpr) =
    let rowId = freshIdent "array2d_set_row"
    let colId = freshIdent "array2d_set_col"
    let rowValue = coerceIntExpr W64 (HL.Var rowId) row.Shape
    let colValue = coerceIntExpr W64 (HL.Var colId) col.Shape
    let data = array2DDataExpr elemShape arrayExpr
    HL.Let(
        [rowId],
        row.Expr,
        HL.Let(
            [colId],
            col.Expr,
            fsharpArraySetValueForShape elemShape data (array2DFlatIndex rowValue colValue arrayExpr) value))

and arraySetForShape shape arrayExpr indexExpr (value: LoweredExpr) =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape ->
        fsharpArraySetValueForShape elemShape arrayExpr indexExpr value
    | ResizeArrayValue elemShape
    | HashSetValue elemShape
    | StackValue elemShape ->
        fsharpResizeArraySetRaw arrayExpr indexExpr (jsArrayStoreValue elemShape value.Expr)
    | JsArrayValue elemShape ->
        arraySetRaw arrayExpr indexExpr (jsArrayStoreValue elemShape value.Expr)
    | _ ->
        arraySetRaw arrayExpr indexExpr value.Expr

and tryLowerTypedFSharpPropertyGet (receiver: LoweredExpr) prop =
    match normalizeFSharpPropertyName prop with
    | "Length"
    | "Count" when isFSharpLengthLikePropertyShape receiver.Shape ->
        Some { Expr = lowerLengthValue receiver; Shape = int32Shape }
    | "Length"
    | "Count" ->
        match receiver.Shape with
        | LazyValue innerShape when isFSharpLengthLikePropertyShape innerShape ->
            Some { Expr = lowerLengthValue { Expr = lowerLazyForceValue receiver.Expr; Shape = innerShape }; Shape = int32Shape }
        | _ -> None
    | "IsEmpty" when isFSharpLengthLikePropertyShape receiver.Shape ->
        Some { Expr = lowerIsEmptyValue receiver; Shape = int32Shape }
    | "IsSome" when isFSharpOptionStatePropertyShape receiver.Shape ->
        Some { Expr = privateOptionSomeTest receiver.Expr; Shape = int32Shape }
    | "IsNone" when isFSharpOptionStatePropertyShape receiver.Shape ->
        Some { Expr = privateOptionNoneTest receiver.Expr; Shape = int32Shape }
    | "Head" when isListShape receiver.Shape ->
        Some { Expr = listHeadRawValueForShape (arrayElementShape receiver.Shape) receiver.Expr; Shape = arrayElementShape receiver.Shape }
    | "Tail" when isListShape receiver.Shape ->
        Some { Expr = listTailRaw receiver.Expr; Shape = receiver.Shape }
    | "Value" ->
        match receiver.Shape with
        | LazyValue valueShape ->
            Some { Expr = lowerLazyForceValue receiver.Expr; Shape = valueShape }
        | OptionValue valueShape
        | ValueOptionValue valueShape ->
            Some { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue receiver.Expr); Shape = valueShape }
        | RegexMatchValue ->
            let matchId = freshIdent "regex_match_value"
            let matchValue = HL.Var matchId
            Some {
                Expr =
                    HL.Let(
                        [matchId],
                        receiver.Expr,
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Gt), [arrayLengthRaw matchValue; intLit 0L]),
                            arrayGetRaw matchValue (intLit 0L),
                            stringLit ""))
                Shape = StringValue
            }
        | RegexGroupValue ->
            Some { Expr = receiver.Expr; Shape = StringValue }
        | _ ->
            None
    | "Groups" ->
        match receiver.Shape with
        | RegexMatchValue -> Some { Expr = receiver.Expr; Shape = RegexGroupCollectionValue }
        | _ -> None
    | "Success" ->
        match receiver.Shape with
        | RegexMatchValue -> Some { Expr = HL.Op(ICmp(W64, Gt), [arrayLengthRaw receiver.Expr; intLit 0L]); Shape = int32Shape }
        | _ -> None
    | _ ->
        None

and isSynSimplePatsValue value =
    not (isNull value)
    && value.GetType().FullName.StartsWith("FSharp.Compiler.Syntax.SynSimplePats", StringComparison.Ordinal)

and simplePatListFromFields fields =
    [ "pats"; "simplePats" ]
    |> List.tryPick (fun name -> tryField name fields |> Option.bind tryAsList)

and parseLambdaParamPatterns value =
    let parseOne value =
        match caseName value with
        | "Wild"
        | "Unit" ->
            Some PatWild
        | _ ->
            parseParamPattern value |> Option.map fst
    if isSynSimplePatsValue value then
        let _, fields = unionCaseAndFields value
        match simplePatListFromFields fields with
        | Some pats ->
            pats |> List.choose parseOne
        | None ->
            match immediatePatternChildren value with
            | [] ->
                parseOne value |> Option.map List.singleton |> Option.defaultValue []
            | pats ->
                pats |> List.choose parseOne
    else
        parseOne value |> Option.map List.singleton |> Option.defaultValue []

and parsedPatternsEndWith (suffix: ParsedPattern list) (patterns: ParsedPattern list) =
    let suffixLength = suffix.Length
    let patternLength = patterns.Length
    if suffixLength = 0 || suffixLength > patternLength then
        false
    else
        let normalized values = values |> List.map parsedPatternSummary
        (patterns |> List.skip (patternLength - suffixLength) |> normalized) = normalized suffix

and parsedPatternsAlreadyInclude (nested: ParsedPattern list) (patterns: ParsedPattern list) =
    parsedPatternsEndWith nested patterns
    ||
    let nestedNames =
        nested
        |> List.fold (fun acc pat -> Set.union acc (boundNamesOfParsedPattern pat)) Set.empty
    let currentNames =
        patterns
        |> List.fold (fun acc pat -> Set.union acc (boundNamesOfParsedPattern pat)) Set.empty
    not (Set.isEmpty nestedNames) && Set.isSubset nestedNames currentNames

and removeRedundantExpandedTupleParamPatterns patterns =
    let isGeneratedWildcardName name =
        name = "_"
        || (name.StartsWith("_arg", StringComparison.Ordinal)
            && name.Length > 4
            && name.Substring(4) |> Seq.forall Char.IsDigit)
    let rec samePattern (left: ParsedPattern) (right: ParsedPattern) =
        match left, right with
        | PatWild, PatWild
        | PatWild, PatNamed "_"
        | PatNamed "_", PatWild
        | PatNamed "_", PatNamed "_" ->
            true
        | PatNamed a, PatNamed b ->
            a = b
        | PatTuple leftElems, PatTuple rightElems ->
            leftElems.Length = rightElems.Length
            && List.forall2 samePattern leftElems rightElems
        | PatArray leftElems, PatArray rightElems ->
            leftElems.Length = rightElems.Length
            && List.forall2 samePattern leftElems rightElems
        | _ ->
            parsedPatternSummary left = parsedPatternSummary right
    let rec expandedTupleChildMatches (tupleElem: ParsedPattern) (expanded: ParsedPattern) =
        match tupleElem, expanded with
        | PatWild, PatWild ->
            true
        | PatWild, PatNamed name ->
            isGeneratedWildcardName name
        | PatNamed name, PatNamed expandedName ->
            name = expandedName
        | PatTuple leftElems, PatTuple rightElems ->
            leftElems.Length = rightElems.Length
            && List.forall2 expandedTupleChildMatches leftElems rightElems
        | PatArray leftElems, PatArray rightElems ->
            leftElems.Length = rightElems.Length
            && List.forall2 expandedTupleChildMatches leftElems rightElems
        | _ ->
            samePattern tupleElem expanded
    let samePatterns (left: ParsedPattern list) (right: ParsedPattern list) =
        left.Length = right.Length
        && List.forall2 samePattern left right
    let nonWildcardBoundNames (patterns: ParsedPattern list) =
        patterns
        |> List.fold (fun acc pat -> Set.union acc (boundNamesOfParsedPattern pat)) Set.empty
        |> Set.remove "_"
    let sameExpandedTupleNames (tupleElems: ParsedPattern list) (expanded: ParsedPattern list) =
        tupleElems.Length = expanded.Length
        && nonWildcardBoundNames tupleElems = nonWildcardBoundNames expanded
    let sameExpandedTupleChildren (tupleElems: ParsedPattern list) (expanded: ParsedPattern list) =
        tupleElems.Length = expanded.Length
        && List.forall2 expandedTupleChildMatches tupleElems expanded
    let rec loop (patterns: ParsedPattern list) =
        match patterns with
        | PatTuple elems :: rest when rest.Length >= elems.Length ->
            let prefix = rest |> List.take elems.Length
            if samePatterns elems prefix || sameExpandedTupleNames elems prefix || sameExpandedTupleChildren elems prefix then
                PatTuple elems :: loop (rest |> List.skip elems.Length)
            else
                PatTuple elems :: loop rest
        | pat :: rest ->
            pat :: loop rest
        | [] ->
            []
    loop patterns

and bindInlineLambdaArguments funcName (paramInfos: (ParsedPattern * Js.IR.Ident.Ident * bool * ValueShape) list) (extraArgs: LoweredExpr list) (body: HL.Expr) =
    let paramIds = paramInfos |> List.map (fun (_, paramId, _, _) -> paramId)
    if paramIds.Length = extraArgs.Length then
        let bindings = List.zip paramIds extraArgs
        List.foldBack (fun (paramId, arg: LoweredExpr) acc -> HL.Let([paramId], arg.Expr, acc)) bindings body
    elif extraArgs.Length = 1 && paramIds.Length > 1 then
        let tupleValue = extraArgs.Head.Expr
        paramIds
        |> List.mapi (fun index paramId -> paramId, fsharpPackedFieldGet tupleValue (int64 index))
        |> fun bindings -> List.foldBack (fun (paramId, value) acc -> HL.Let([paramId], value, acc)) bindings body
    elif paramIds.Length = 1 && extraArgs.Length > 1 then
        match paramInfos with
        | [PatTuple _, paramId, _, _] ->
            let tupleValue =
                fsharpTupleNewWithMask
                    (extraArgs |> List.map aggregateSlotExpr)
                    (extraArgs |> List.map (fun arg -> aggregateSlotIsGcRoot arg.Shape))
            HL.Let([paramId], tupleValue, body)
        | _ ->
            let paramSummary =
                paramInfos
                |> List.map (fun (pat, paramId, _, shape) ->
                    sprintf "%s:%s:%A" (Js.IR.Ident.name paramId) (parsedPatternSummary pat) shape)
                |> String.concat ","
            let argSummary =
                extraArgs
                |> List.map (fun arg -> sprintf "%A" arg.Shape)
                |> String.concat ","
            failwithf
                "Lambda expected %d arguments, got %d; params=[%s]; args=[%s]; callee=%s"
                paramIds.Length
                extraArgs.Length
                paramSummary
                argSummary
                funcName
    else
        let paramSummary =
            paramInfos
            |> List.map (fun (pat, paramId, _, shape) ->
                sprintf "%s:%s:%A" (Js.IR.Ident.name paramId) (parsedPatternSummary pat) shape)
            |> String.concat ","
        let argSummary =
            extraArgs
            |> List.map (fun arg -> sprintf "%A" arg.Shape)
            |> String.concat ","
        failwithf
            "Lambda expected %d arguments, got %d; params=[%s]; args=[%s]; callee=%s"
            paramIds.Length
            extraArgs.Length
            paramSummary
            argSummary
            funcName

and matchLambdaClauses expr =
    let _, fields = unionCaseAndFields expr
    tryField "matchClauses" fields
    |> Option.bind tryAsList
    |> Option.defaultWith (fun () -> failwithf "MatchLambda had no clauses; fields=%s" (describeFields fields))

and flattenApplication (expr: obj) : obj * obj list =
    let rec go (argsRev: obj list) (expr: obj) =
        match expr with
        | :? SynExpr as synExpr ->
            match synExpr with
            | SynExpr.Paren(expr = inner)
            | SynExpr.Typed(expr = inner) ->
                go argsRev inner
            | SynExpr.App(funcExpr = funcExpr; argExpr = argExpr) ->
                go ((argExpr :> obj) :: argsRev) funcExpr
            | _ ->
                expr, argsRev
        | _ ->
            match caseName expr with
            | "Paren"
            | "Typed" -> go argsRev (firstExprField expr)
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
                go (argExpr :: argsRev) funcExpr
            | _ -> expr, argsRev
    go [] expr

and expressionName (expr: obj) =
    let longIdentTexts (SynLongIdent(id = ids)) =
        ids |> List.map (fun ident -> ident.idText)
    let rec go (expr: obj) =
        match expr with
        | :? SynExpr as synExpr ->
            match synExpr with
            | SynExpr.Paren(expr = inner)
            | SynExpr.Typed(expr = inner)
            | SynExpr.TypeApp(expr = inner) ->
                go inner
            | SynExpr.Ident ident ->
                Some ident.idText
            | SynExpr.LongIdent(longDotId = longDotId) ->
                longIdentTexts longDotId
                |> function
                   | [] -> None
                   | names -> Some(String.concat "." names)
            | SynExpr.DotGet(expr = target; longDotId = longDotId) ->
                let prop =
                    longIdentTexts longDotId
                    |> String.concat "."
                match go target, prop with
                | Some targetName, "" -> Some targetName
                | Some targetName, prop -> Some(targetName + "." + prop)
                | None, "" -> None
                | None, prop -> Some prop
            | _ ->
                collectIdentTexts expr
                |> function
                   | [] -> None
                   | names -> Some(String.concat "." names)
        | _ ->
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

and paramPatternsForBinding (binding: Binding) =
    if binding.ParamPatterns.Length = binding.Params.Length then
        binding.ParamPatterns
    else
        binding.Params |> List.map PatNamed

and arrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (javaScriptInteropBuiltin "arr_len_smi" [arrayExpr])

and fsharpResizeArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_resize_array_len_smi" [arrayExpr])

and fsharpArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_array_len_smi" [arrayExpr])

and fsharpByteArrayLengthRaw arrayExpr =
    untagFromHiddenSlot "int64" (call "fsharp_byte_array_len_smi" [arrayExpr])

and arrayGetRaw arrayExpr indexExpr =
    LayoutEmit.arrayGetRaw arrayExpr indexExpr

and fsharpResizeArrayGetRaw arrayExpr indexExpr =
    call "fsharp_resize_array_get_index" [arrayExpr; indexExpr]

and fsharpResizeArrayIndexOfRaw arrayExpr valueExpr =
    call "fsharp_resize_array_index_of" [arrayExpr; valueExpr]

and fsharpResizeArrayIndexOfFromRaw arrayExpr valueExpr fromIndexExpr =
    call "fsharp_resize_array_index_of_from" [arrayExpr; valueExpr; fromIndexExpr]

and fsharpArrayBackedPop arrayExpr =
    call "fsharp_array_backed_pop" [arrayExpr]

and fsharpArrayReadBuiltinName valueMode bounds =
    BuiltinMetadata.fSharpArrayReadBuiltinName {
        ValueMode = valueMode
        Bounds = bounds
    }
    |> Option.defaultWith (fun () -> failwith "unsupported F# array read semantics")

and fsharpByteArrayReadBuiltinName width bounds =
    BuiltinMetadata.fSharpByteArrayReadBuiltinName {
        Width = width
        Bounds = bounds
    }
    |> Option.defaultWith (fun () -> failwith "unsupported F# byte-array read semantics")

and fsharpArrayWriteBuiltinName semantics =
    BuiltinMetadata.fSharpArrayWriteBuiltinName semantics

and fsharpByteArrayWriteBuiltinName semantics =
    BuiltinMetadata.fSharpByteArrayWriteBuiltinName semantics

and fsharpArrayGetRaw elemShape arrayExpr indexExpr =
    let builtin =
        if isFSharpByteArrayElementShape elemShape then
            fsharpByteArrayReadBuiltinName BuiltinMetadata.ByteArrayReadU8 BuiltinMetadata.ByteArrayRawBounds
        elif aggregateSlotIsGcRoot elemShape then
            fsharpArrayReadBuiltinName BuiltinMetadata.ArrayReadValue BuiltinMetadata.ArrayCheckedBounds
        else
            fsharpArrayReadBuiltinName BuiltinMetadata.ArrayReadRawValue BuiltinMetadata.ArrayRawBounds
    call builtin [arrayExpr; indexExpr]

and arrayLengthForShape shape arrayExpr =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape when isFSharpByteArrayElementShape elemShape ->
        fsharpByteArrayLengthRaw arrayExpr
    | ResizeArrayValue _ ->
        fsharpResizeArrayLengthRaw arrayExpr
    | DictionaryValue _
    | HashSetValue _
    | StackValue _ ->
        fsharpResizeArrayLengthRaw arrayExpr
    | _ ->
        if isFSharpArrayShape shape then
            fsharpArrayLengthRaw arrayExpr
        else
            arrayLengthRaw arrayExpr

and arrayGetForShape shape arrayExpr indexExpr =
    match shape with
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape ->
        fsharpArrayGetRaw elemShape arrayExpr indexExpr
        |> aggregateSlotLoadExprForShape elemShape
    | ResizeArrayValue elemShape ->
        jsArrayLoadValue elemShape (fsharpResizeArrayGetRaw arrayExpr indexExpr)
    | HashSetValue elemShape
    | StackValue elemShape ->
        jsArrayLoadValue elemShape (fsharpResizeArrayGetRaw arrayExpr indexExpr)
    | RegexMatchCollectionValue ->
        jsArrayLoadValue RegexMatchValue (arrayGetRaw arrayExpr indexExpr)
    | RegexGroupCollectionValue ->
        jsArrayLoadValue RegexGroupValue (arrayGetRaw arrayExpr indexExpr)
    | _ ->
        arrayGetRaw arrayExpr indexExpr

and lowerArrayTryHeadValue (source: LoweredExpr) =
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

and lowerArrayTryLastValue (source: LoweredExpr) =
    let sourceId = freshIdent "array_trylast_source"
    let lenId = freshIdent "array_trylast_len"
    let sourceValue = HL.Var sourceId
    let len = HL.Var lenId
    let elemShape = arrayElementShape source.Shape
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    arrayLengthForShape source.Shape sourceValue,
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Gt), [len; intLit 0L]),
                        lowerOptionSomeValue {
                            Expr = arrayGetForShape source.Shape sourceValue (HL.Op(ISub W64, [len; intLit 1L]))
                            Shape = elemShape
                        },
                        lowerOptionNone ())))
        Shape = OptionValue elemShape
    }

and lowerListTryHeadValue (source: LoweredExpr) =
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
                        Expr = listHeadValueForShape elemShape sourceValue
                        Shape = elemShape
                    },
                    lowerOptionNone ()))
        Shape = OptionValue elemShape
    }

and lowerListTryLastValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_trylast_source"
    let curId = freshIdent "list_trylast_cur"
    let resultId = freshIdent "list_trylast_result"
    let itemId = freshIdent "list_trylast_item"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let elemShape = arrayElementShape source.Shape
    // `item` is bound to the head VALUE (listHeadValueForShape below), so it is not converted
    // from slot representation a second time: that unboxed a raw float twice.
    let itemValue =
        {
            Expr = item
            Shape = elemShape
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
                        [resultId],
                        lowerOptionNone (),
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadValueForShape elemShape cur),
                                        HL.Seq(
                                            HL.Set(resultId, lowerOptionSomeValue itemValue),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var resultId)))))
        Shape = OptionValue elemShape
    }

and fsharpPackedFieldGet value index =
    LayoutEmit.fsharpPackedFieldGet value index

and fsharpPackedFieldGetSmi value index =
    LayoutEmit.fsharpPackedFieldGetSmi value index

and fsharpPackedFieldSet value index storedValue =
    LayoutEmit.fsharpPackedFieldSet value index storedValue

and arraySetRaw arrayExpr indexExpr valueExpr =
    LayoutEmit.arraySetRaw arrayExpr indexExpr valueExpr

and fsharpResizeArraySetRaw arrayExpr indexExpr valueExpr =
    call "fsharp_resize_array_set" [arrayExpr; tagForHiddenSlot "int64" indexExpr; valueExpr]

and fsharpArraySetRaw arrayExpr indexExpr valueExpr =
    call (fsharpArrayWriteBuiltinName BuiltinMetadata.ArrayWriteValue) [arrayExpr; tagForHiddenSlot "int64" indexExpr; valueExpr]

and fsharpArraySetValueForShape elemShape arrayExpr indexExpr (value: LoweredExpr) =
    if isFSharpByteArrayElementShape elemShape then
        call (fsharpByteArrayWriteBuiltinName BuiltinMetadata.ByteArrayWriteU8) [arrayExpr; indexExpr; byteArrayElementExpr value]
    else
        let stored =
            match elemShape, value.Shape with
            | IntValue(W64, _), _ when LayoutEmit.exactIntegerSlots () ->
                aggregateSlotExprForShape elemShape (coerceIntExpr W64 value.Expr value.Shape)
            | _, RawFloat64Value -> boxRawFloat64Bits value.Expr
            | RawFloat64Value, FloatValue -> value.Expr
            | RawFloat64Value, _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape value.Shape value.Expr)
            | _ -> value.Expr
        fsharpArraySetRaw arrayExpr indexExpr stored

and fsharpArraySetRawForShape elemShape arrayExpr indexExpr valueExpr =
    if isFSharpByteArrayElementShape elemShape then
        call (fsharpByteArrayWriteBuiltinName BuiltinMetadata.ByteArrayWriteU8) [arrayExpr; indexExpr; byteArrayValueExpr valueExpr]
    elif elemShape = RawFloat64Value then
        fsharpArraySetRaw arrayExpr indexExpr (boxRawFloat64Bits valueExpr)
    elif LayoutEmit.exactIntegerSlots () && LayoutEmit.isInt64Shape elemShape then
        fsharpArraySetRaw arrayExpr indexExpr (aggregateSlotExprForShape elemShape valueExpr)
    else
        fsharpArraySetRaw arrayExpr indexExpr valueExpr

and lowerUcdResourceStreamRead (receiver: LoweredExpr) (target: LoweredExpr) (offset: LoweredExpr) (count: LoweredExpr) =
    let streamId = freshIdent "resource_stream"
    let positionId = freshIdent "resource_stream_pos"
    let remainingId = freshIdent "resource_stream_remaining"
    let actualId = freshIdent "resource_stream_read"
    let stream = HL.Var streamId
    let position = HL.Var positionId
    let remaining = HL.Var remainingId
    let actual = HL.Var actualId
    let targetOffset = coerceIntExpr W64 offset.Expr offset.Shape
    let requested = coerceIntExpr W64 count.Expr count.Shape
    let totalLength = call "fsharp_ucd_data_length" [intLit 0L]
    let positiveRemaining =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Gt), [HL.Op(ISub W64, [totalLength; position]); intLit 0L]),
            HL.Op(ISub W64, [totalLength; position]),
            intLit 0L)
    {
        Expr =
            HL.Let(
                [streamId],
                receiver.Expr,
                HL.Let(
                    [positionId],
                    fsharpPackedFieldGet stream 0L,
                    HL.Let(
                        [remainingId],
                        positiveRemaining,
                        HL.Let(
                            [actualId],
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Lt), [requested; remaining]),
                                requested,
                                remaining),
                            emitIgnored
                                (call "fsharp_ucd_copy_to_byte_array" [target.Expr; targetOffset; position; actual])
                                (emitIgnored
                                    (fsharpPackedFieldSet stream 0L (HL.Op(IAdd W64, [position; actual])))
                                    actual)))))
        Shape = int32Shape
    }

and arrayPush (arrayExpr: HL.Expr) (valueExpr: HL.Expr) =
    emitIgnored (javaScriptInteropBuiltin "method_arr_push" [arrayExpr; valueExpr]) (intLit 0L)

and fsharpResizeArrayPush (arrayExpr: HL.Expr) (valueExpr: HL.Expr) =
    emitIgnored (call "fsharp_resize_array_push" [arrayExpr; valueExpr]) (intLit 0L)

and fsharpResizeArraySplice (arrayExpr: HL.Expr) (indexExpr: HL.Expr) (countExpr: HL.Expr) =
    call "fsharp_resize_array_splice" [arrayExpr; indexExpr; countExpr]

and jsArrayStoreValue elemShape valueExpr =
    match elemShape with
    // Every slot of a JS-array-backed collection is scanned by the collector.
    | IntValue _
    | EnumValue _
    | CharValue when LayoutEmit.exactIntegerSlots () ->
        LayoutEmit.scannedSlotIntStore elemShape valueExpr
    | RawFloat64Value ->
        boxRawFloat64Bits valueExpr
    | IntValue(width, sign) ->
        let raw = coerceIntExpr W64 valueExpr (IntValue(width, sign))
        HL.Op(IOr W64, [HL.Op(IShl W64, [raw; intLit 3L]); intLit Js.IR.Types.Tag.Smi])
    | CharValue ->
        HL.Op(IOr W64, [HL.Op(IShl W64, [coerceIntExpr W64 valueExpr CharValue; intLit 3L]); intLit Js.IR.Types.Tag.Smi])
    | _ ->
        valueExpr

and jsArrayLoadValue elemShape valueExpr =
    match elemShape with
    | IntValue _
    | EnumValue _
    | CharValue when LayoutEmit.exactIntegerSlots () ->
        LayoutEmit.scannedSlotIntLoad elemShape valueExpr
    | RawFloat64Value ->
        fsharpValueToRawFloat64BitsExpr valueExpr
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

and arrayPushValue elemShape arrayExpr valueExpr =
    arrayPush arrayExpr (jsArrayStoreValue elemShape valueExpr)

and resizeArrayPushValue elemShape arrayExpr valueExpr =
    fsharpResizeArrayPush arrayExpr (jsArrayStoreValue elemShape valueExpr)

and isCompactPrivateUnion unionName =
    // Ordinary F# DUs are private compiler values and should not use the shared
    // DOM hidden-slot object model.
    true

and compactUnionTag value =
    LayoutEmit.compactUnionTag value

and compactUnionField value index =
    LayoutEmit.compactUnionField value index

and unionTagValue unionName (unionShape: UnionShape) value =
    if isCompactPrivateUnion unionName then
        compactUnionTag value
    else
        hiddenSlotGet value unionShape.TagSlot

and unionTagEquals unionName (unionShape: UnionShape) value tag =
    HL.Op(ICmp(W64, Eq), [unionTagValue unionName unionShape value; intLit (smi tag)])

and privateUnionCaseTest (unionShape: UnionShape) (caseShape: UnionCaseShape) value =
    if isCompactPrivateUnion unionShape.Name
       && useFSharpPrivateUnionCaseTests()
       && List.isEmpty caseShape.Fields
       && useFSharpImmediateNullaryUnions() then
        HL.Op(ICmp(W64, Eq), [value; intLit (smi caseShape.Tag)])
    else
        unionTagEquals unionShape.Name unionShape value caseShape.Tag

and privateOptionSomeTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 1L)])

and privateOptionNoneTest value =
    if useFSharpPrivateUnionCaseTests() && useFSharpImmediateNullaryUnions() then
        HL.Op(ICmp(W64, Eq), [value; intLit (smi 0L)])
    else
        HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 0L)])

and privateResultOkTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 0L)])

and privateResultErrorTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 1L)])

and eqExpr (left: LoweredExpr) (right: LoweredExpr) =
    match structuralEqualityHook left right with
    | Some lowered -> lowered
    | None -> eqExprShapeDriven left right

/// Equality decided from the two ValueShapes alone (see the hook above for what that misses).
and eqExprShapeDriven (left: LoweredExpr) (right: LoweredExpr) =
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
                stringEqLiteralExpr right.Expr literal
            | _ ->
                HL.Op(ICmp(W64, Eq), [sharedAbiBuiltin "str_eq" [left.Expr; right.Expr]; intLit 5L])
        | None, Some literal ->
            match tryStringToLowerInput left.Expr with
            | Some source when useFSharpStringEqLowerLiteralBuiltin() ->
                stringEqLowerLiteralExpr source literal
            | _ when shouldUseStringEqLiteralBuiltin literal ->
                stringEqLiteralExpr left.Expr literal
            | _ ->
                HL.Op(ICmp(W64, Eq), [sharedAbiBuiltin "str_eq" [left.Expr; right.Expr]; intLit 5L])
        | _ ->
            HL.Op(ICmp(W64, Eq), [sharedAbiBuiltin "str_eq" [left.Expr; right.Expr]; intLit 5L])
    | StringValue, _
    | _, StringValue ->
        HL.Op(ICmp(W64, Eq), [sharedAbiBuiltin "str_eq" [left.Expr; right.Expr]; intLit 5L])
    | (MapValue | TypedMapValue _ | StaticStringMapValue _), (MapValue | TypedMapValue _ | StaticStringMapValue _) ->
        lowerMapEquals left right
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
            if useFSharpRawFloatIntrinsics() then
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
        match integerOperands width [left; right] with
        | [leftOperand; rightOperand] ->
            fsharpIntCompareForShape shape Eq leftOperand rightOperand
        | operands ->
            failwithf "eqExpr expected two coerced integer operands, got %d" operands.Length
    | _ ->
        HL.Op(ICmp(W64, Eq), [left.Expr; right.Expr])

and lowerMapEquals (left: LoweredExpr) (right: LoweredExpr) =
    let leftKeyShape, leftValueShape = mapKeyValueShapes left.Shape
    let rightKeyShape, rightValueShape = mapKeyValueShapes right.Shape
    let keyShape = mergeValueShape leftKeyShape rightKeyShape
    let valueShape = mergeValueShape leftValueShape rightValueShape
    let keyShape = if keyShape = UnknownValue then leftKeyShape else keyShape
    let valueShape = if valueShape = UnknownValue then leftValueShape else valueShape
    let entryShape = TupleValue [keyShape; valueShape]
    let leftId = freshIdent "map_eq_left"
    let rightId = freshIdent "map_eq_right"
    let curId = freshIdent "map_eq_cur"
    let scanId = freshIdent "map_eq_scan"
    let itemId = freshIdent "map_eq_item"
    let scanItemId = freshIdent "map_eq_scan_item"
    let foundId = freshIdent "map_eq_found"
    let resultId = freshIdent "map_eq_result"
    let leftList = { Expr = HL.Var leftId; Shape = ListValue entryShape }
    let rightList = { Expr = HL.Var rightId; Shape = ListValue entryShape }
    let item = HL.Var itemId
    let scanItem = HL.Var scanItemId
    let itemKey =
        { Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet item 0L)
          Shape = keyShape }
    let itemValue =
        { Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet item 1L)
          Shape = valueShape }
    let scanKey =
        { Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet scanItem 0L)
          Shape = keyShape }
    let scanValue =
        { Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet scanItem 1L)
          Shape = valueShape }
    let sameEntry =
        HL.IfRawBool(eqExpr itemKey scanKey, eqExpr itemValue scanValue, intLit 0L)
    let scanLoop =
        HL.rawBoolWhileLoop
            (HL.Op(IAnd W64, [
                listIsConsRaw (HL.Var scanId)
                HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])
            ]))
            (HL.Let(
                [scanItemId],
                listHeadUnchecked (HL.Var scanId),
                HL.Seq(
                    HL.IfRawBool(sameEntry, HL.Set(foundId, intLit 1L), intLit 0L),
                    HL.Set(scanId, listTailUnchecked (HL.Var scanId)))))
    let compareLoop =
        HL.rawBoolWhileLoop
            (HL.Op(IAnd W64, [
                listIsConsRaw (HL.Var curId)
                HL.Op(ICmp(W64, Eq), [HL.Var resultId; intLit 1L])
            ]))
            (HL.Let(
                [itemId],
                listHeadUnchecked (HL.Var curId),
                HL.Seq(
                    HL.Set(scanId, HL.Var rightId),
                    HL.Seq(
                        HL.Set(foundId, intLit 0L),
                        HL.Seq(
                            scanLoop,
                            HL.Seq(
                                HL.IfRawBool(
                                    HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L]),
                                    HL.Set(resultId, intLit 0L),
                                    intLit 0L),
                                HL.Set(curId, listTailUnchecked (HL.Var curId))))))))
    HL.Let(
        [leftId],
        lowerToListValue left,
        HL.Let(
            [rightId],
            lowerToListValue right,
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [lowerLengthValue leftList; lowerLengthValue rightList]),
                HL.Let(
                    [curId],
                    HL.Var leftId,
                    HL.Let(
                        [scanId],
                        HL.Var rightId,
                        HL.Let(
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 1L,
                                HL.Seq(compareLoop, HL.Var resultId))))),
                intLit 0L)))

and neqExpr left right =
    HL.FSharpOp(HL.FSharpBoolUnary HL.BoolNot, [eqExpr left right])

and lowerHtmlDecodeValue (value: LoweredExpr) =
    let probeId = freshIdent "html_decode_probe"
    let probe = { Expr = HL.Var probeId; Shape = StringValue }
    let eqLiteral literal =
        eqExpr probe { Expr = stringLit literal; Shape = StringValue }
    let rec choose cases fallback =
        match cases with
        | [] -> fallback
        | (encoded, decoded) :: rest ->
            HL.IfRawBool(eqLiteral encoded, stringLit decoded, choose rest fallback)
    let cases =
        [
            "&amp;", "&"
            "&lt;", "<"
            "&gt;", ">"
            "&quot;", "\""
            "&apos;", "'"
            "&nbsp;", "\u00A0"
        ]
    {
        Expr = HL.Let([probeId], value.Expr, choose cases (HL.Var probeId))
        Shape = StringValue
    }

and lowerTupleGet index value =
    {
        Expr = fsharpPackedFieldGet value index
        Shape = UnknownValue
    }

and tupleExprElements expr =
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

and expandTupledArgs expectedCount argExprs =
    match argExprs with
    | [single] when expectedCount <> 1 ->
        match tupleExprElements single with
        | elems when elems.Length = expectedCount -> elems
        | _ -> argExprs
    | _ -> argExprs

and listNilValue =
    LayoutEmit.listNilValue

and listConsRaw head tail =
    fsharpListCons head tail

and listConsWithHeadShape head tail headShape =
    LayoutEmit.listConsWithHeadShape head tail headShape

/// Cons from head SLOT BITS copied verbatim out of another cell (no re-conversion).
and listConsSlotBitsWithHeadShape headSlotBits tail headShape =
    LayoutEmit.listConsSlotBitsWithHeadShape headSlotBits tail headShape

and listHeadRaw listValue =
    if useFSharpFastListFields() then
        call "fsharp_list_head" [listValue]
    else
        arrayGetRaw listValue (intLit 0L)

/// `listHeadRaw`, but with the getter picked from the head slot's root-ness (see
/// LayoutEmit.listHeadSlotForShape). A raw slot must never be read through a getter that
/// interprets the payload as a tagged value.
and listHeadRawForShape headShape listValue =
    if aggregateSlotIsGcRoot headShape then listHeadRaw listValue
    else LayoutEmit.listHeadSlotForShape headShape listValue

/// `listHeadRawForShape` as a VALUE: slot read + slot->value conversion. Anything that consumes
/// the head as a value (an option payload, a lambda argument, a comparison) needs this form, not
/// the raw slot bits -- with raw floats on, the slot holds a BOXED reference and the value is the
/// unboxed bits.
and listHeadRawValueForShape headShape listValue =
    aggregateSlotLoadExprForShape headShape (listHeadRawForShape headShape listValue)

and listTailRaw listValue =
    if useFSharpFastListFields() then
        call "fsharp_list_tail" [listValue]
    else
        arrayGetRaw listValue (intLit 1L)

and listHeadUnchecked listValue =
    LayoutEmit.listHeadUnchecked listValue

/// Head SLOT BITS for a known element shape. See LayoutEmit.listHeadSlotForShape: the getter is
/// picked from the same root-ness bit that built the cons cell's GC mask.
and listHeadSlotForShape headShape listValue =
    LayoutEmit.listHeadSlotForShape headShape listValue

/// Head VALUE for a known element shape (slot read + slot->value conversion).
and listHeadValueForShape headShape listValue =
    LayoutEmit.listHeadValueForShape headShape listValue

and listTailUnchecked listValue =
    LayoutEmit.listTailUnchecked listValue

and lowerListItemValue elemShape listValue indexValue =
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
            listHeadRawValueForShape elemShape (tailAt index (HL.Var sourceId))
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
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Gt), [index; intLit 0L]))
                            (HL.Seq(
                                HL.Set(curId, listTailRaw cur),
                                HL.Set(indexId, HL.Op(ISub W64, [index; intLit 1L])))),
                        listHeadRawValueForShape elemShape cur)))
    HL.Let([sourceId], listValue, fromSource)

and lowerListTryItemValue indexValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_try_item_source"
    let curId = freshIdent "list_try_item_cur"
    let indexId = freshIdent "list_try_item_index"
    let elemShape = arrayElementShape source.Shape
    let cur = HL.Var curId
    let index = HL.Var indexId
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
                        indexValue,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (HL.Op(IAnd W64, [
                                    HL.Op(ICmp(W64, Gt), [index; intLit 0L])
                                    listIsConsRaw cur
                                ]))
                                (HL.Seq(
                                    HL.Set(curId, listTailRaw cur),
                                    HL.Set(indexId, HL.Op(ISub W64, [index; intLit 1L])))),
                            HL.IfRawBool(
                                HL.Op(IAnd W64, [
                                    HL.Op(ICmp(W64, Eq), [index; intLit 0L])
                                    listIsConsRaw cur
                                ]),
                                lowerOptionSomeValue { Expr = listHeadRawValueForShape elemShape cur; Shape = elemShape },
                                lowerOptionNone ())))))
        Shape = OptionValue elemShape
    }

and tryLowerListTryItemValue indexValue (source: LoweredExpr) =
    match tryLowerListToListConversionValue source with
    | Some _ -> Some(lowerListTryItemValue indexValue source)
    | None -> None

and listIsEmptyRaw listValue =
    LayoutEmit.listIsEmptyRaw listValue

and listIsConsRaw listValue =
    LayoutEmit.listIsConsRaw listValue

and lowerListFromValues (values: LoweredExpr list) =
    List.foldBack (fun head tail -> listConsWithHeadShape head.Expr tail head.Shape) values listNilValue

and lowerListLengthValue listValue =
    LayoutEmit.lowerListLengthValue listValue

and lowerListToArrayValue elemShape listValue =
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
                            HL.rawBoolWhileLoop
                                (listIsConsRaw cur)
                                (HL.Seq(
                                    emitIgnored
                                        (fsharpArraySetRawForShape elemShape (HL.Var resultId) (HL.Var iId) (listHeadValueForShape elemShape cur))
                                        (HL.Set(iId, HL.Op(IAdd W64, [HL.Var iId; intLit 1L]))),
                                    HL.Set(curId, listTailUnchecked cur))),
                            HL.Var resultId))))))

and lowerArrayCopyValue (arrayValue: LoweredExpr) =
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
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpArraySetRawForShape elemShape (HL.Var resultId) i (arrayGetForShape arrayValue.Shape (HL.Var sourceId) i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and tryLowerArrayCopyValue (source: LoweredExpr) =
    if isFSharpArrayShape source.Shape then
        Some { Expr = lowerArrayCopyValue source; Shape = ArrayValue(arrayElementShape source.Shape) }
    else
        None

and lowerArrayBlitValue (source: LoweredExpr) sourceIndex (target: LoweredExpr) targetIndex count =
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
            HL.rawBoolWhileLoop
                (HL.Op(ICmp(W64, Lt), [i; countValue]))
                (HL.Seq(copyAt i, HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))))
    let backwardCopy =
        HL.Let(
            [iId],
            HL.Op(ISub W64, [countValue; intLit 1L]),
            HL.rawBoolWhileLoop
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

and lowerDistinctValue (source: LoweredExpr) =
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(itemId, arrayGetForShape sourceShape sourceValue i),
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    contains.Expr,
                                                    intLit 0L,
                                                    resizeArrayPushValue elemShape resultValue (HL.Var itemId)),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    resultValue))))))
        Shape = ResizeArrayValue elemShape
    }

and tryLowerCollectionDistinctValue (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source with
    | Some _ -> Some(lowerDistinctValue source)
    | None -> None

and lowerArrayAppendValue (left: LoweredExpr) (right: LoweredExpr) =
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
                                        HL.rawBoolWhileLoop
                                            (HL.Op(ICmp(W64, Lt), [i; leftLen]))
                                            copyLeft,
                                        HL.Seq(
                                            HL.rawBoolWhileLoop
                                                (HL.Op(ICmp(W64, Lt), [i; HL.Op(IAdd W64, [leftLen; HL.Var rightLenId])]))
                                                copyRight,
                                            result))))))))
        Shape = resultShape
    }

and tryLowerArrayAppendValue (left: LoweredExpr) (right: LoweredExpr) =
    if isFSharpArrayShape left.Shape && isFSharpArrayShape right.Shape then
        Some(lowerArrayAppendValue left right)
    else
        None

and lowerResizeArrayAddRangeValue elemShape (receiver: LoweredExpr) (source: LoweredExpr) =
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
                                HL.rawBoolWhileLoop
                                    (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                    (HL.Seq(
                                        resizeArrayPushValue
                                            elemShape
                                            (HL.Var receiverId)
                                            (arrayGetForShape sourceShape (HL.Var sourceId) i),
                                        HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                                intLit 0L)))))
        Shape = int32Shape
    }

and tryLowerResizeArrayAddRangeValue elemShape (receiver: LoweredExpr) (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source with
    | Some _ -> Some(lowerResizeArrayAddRangeValue elemShape receiver source)
    | None -> None

and lowerResizeArrayInsertValue elemShape (receiver: LoweredExpr) (index: LoweredExpr) (value: LoweredExpr) =
    let receiverId = freshIdent "resize_array_insert_receiver"
    let indexId = freshIdent "resize_array_insert_index"
    let valueId = freshIdent "resize_array_insert_value"
    let lenId = freshIdent "resize_array_insert_len"
    let iId = freshIdent "resize_array_insert_i"
    let receiverValue = HL.Var receiverId
    let indexValue = HL.Var indexId
    let i = HL.Var iId
    let storedValue = jsArrayStoreValue elemShape (HL.Var valueId)
    let shiftOne =
        HL.Seq(
            fsharpResizeArraySetRaw
                receiverValue
                (HL.Op(IAdd W64, [i; intLit 1L]))
                (fsharpResizeArrayGetRaw receiverValue i),
            HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])))
    let shiftLoop =
        HL.rawBoolWhileLoop
            (HL.Op(ICmp(W64, Ge), [i; indexValue]))
            shiftOne
    let insertBody =
        HL.Seq(
            fsharpResizeArrayPush receiverValue storedValue,
            HL.Seq(
                shiftLoop,
                emitIgnored
                    (fsharpResizeArraySetRaw receiverValue indexValue storedValue)
                    (intLit 0L)))
    {
        Expr =
            HL.Let(
                [receiverId],
                receiver.Expr,
                HL.Let(
                    [indexId],
                    coerceIntExpr W64 index.Expr index.Shape,
                    HL.Let(
                        [valueId],
                        value.Expr,
                        HL.Let(
                            [lenId],
                            fsharpResizeArrayLengthRaw receiverValue,
                            HL.Let(
                                [iId],
                                HL.Op(ISub W64, [HL.Var lenId; intLit 1L]),
                                insertBody)))))
        Shape = int32Shape
    }

and lowerArrayConcatValue (source: LoweredExpr) =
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
                        HL.rawBoolWhileLoop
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
                                HL.rawBoolWhileLoop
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
                                                HL.rawBoolWhileLoop
                                                    (HL.Op(ICmp(W64, Lt), [outerI; HL.Var outerLenId]))
                                                    copySegment,
                                                result)))))))))
        Shape = ArrayValue elemShape
    }

and tryLowerArrayConcatValue (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source, arrayElementShape source.Shape with
    | Some _, ArrayValue _ -> Some(lowerArrayConcatValue source)
    | _ -> None

and lowerArraySliceValue (arrayValue: LoweredExpr) startIndex endIndex =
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
                                                HL.rawBoolWhileLoop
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

and lowerArraySortValue (arrayValue: LoweredExpr) =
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
                        HL.rawBoolWhileLoop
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
                                        HL.rawBoolWhileLoop
                                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                            outerBody,
                                        result)))))))
        Shape = ArrayValue elemShape
    }

and tryLowerArraySortValue (source: LoweredExpr) =
    if isFSharpArrayShape source.Shape then
        Some(lowerArraySortValue source)
    else
        None

and lowerArrayToListValue (arrayValue: LoweredExpr) =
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
                HL.Var lenId,
                HL.Let(
                    [resultId],
                    listNilValue,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Gt), [i; intLit 0L]))
                            (HL.Seq(
                                HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])),
                                HL.Set(resultId, listConsWithHeadShape (arrayGetForShape arrayValue.Shape (HL.Var sourceId) i) (HL.Var resultId) (arrayElementShape arrayValue.Shape)))),
                        HL.Var resultId)))))

and stringCharCodeAtValue sourceExpr indexExpr =
    fsharpStringCharCodeAtValue sourceExpr indexExpr

and lowerStringHeadValue (value: LoweredExpr) =
    stringCharCodeAtValue value.Expr (intLit 0L)

and lowerStringTryHeadValue (source: LoweredExpr) =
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

and lowerStringTryLastValue (source: LoweredExpr) =
    let sourceId = freshIdent "string_trylast_source"
    let lenId = freshIdent "string_trylast_len"
    let sourceValue = HL.Var sourceId
    let len = HL.Var lenId
    let lastValue =
        {
            Expr = stringCharCodeAtValue sourceValue (HL.Op(ISub W64, [len; intLit 1L]))
            Shape = CharValue
        }
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    lowerLengthValue { source with Expr = sourceValue; Shape = StringValue },
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Gt), [len; intLit 0L]),
                        lowerOptionSomeValue lastValue,
                        lowerOptionNone ())))
        Shape = OptionValue CharValue
    }

and tryLowerCollectionTryHeadValue (source: LoweredExpr) =
    match source.Shape with
    | _ when isListShape source.Shape -> Some(lowerListTryHeadValue source)
    | StringValue -> Some(lowerStringTryHeadValue source)
    | _ when isFSharpSequentialShape source.Shape -> Some(lowerArrayTryHeadValue source)
    | _ -> None

and tryLowerCollectionTryLastValue (source: LoweredExpr) =
    match source.Shape with
    | _ when isListShape source.Shape -> Some(lowerListTryLastValue source)
    | StringValue -> Some(lowerStringTryLastValue source)
    | _ when isFSharpSequentialShape source.Shape -> Some(lowerArrayTryLastValue source)
    | _ -> None

and tryLowerCollectionHeadValue (source: LoweredExpr) =
    match source.Shape with
    | _ when isListShape source.Shape ->
        Some { Expr = listHeadRawValueForShape (arrayElementShape source.Shape) source.Expr; Shape = arrayElementShape source.Shape }
    | StringValue ->
        Some { Expr = lowerStringHeadValue source; Shape = CharValue }
    | _ when isFSharpSequentialShape source.Shape ->
        Some { Expr = arrayGetForShape source.Shape source.Expr (intLit 0L); Shape = arrayElementShape source.Shape }
    | _ -> None

and lowerStringToListValue (value: LoweredExpr) =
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
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Ge), [i; intLit 0L]))
                            (HL.Seq(
                                HL.Set(resultId, listConsWithHeadShape (stringCharCodeAtValue source i) (HL.Var resultId) CharValue),
                                HL.Set(iId, HL.Op(ISub W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and lowerStringToArrayValue (value: LoweredExpr) =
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
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpArraySetRaw (HL.Var resultId) i (stringCharCodeAtValue source i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and lowerCharArrayToStringValue (value: LoweredExpr) =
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
                sharedAbiBuiltin "str_concat" [
                    HL.Var resultId
                    sharedAbiBuiltin "str_fromCharCode" [dwTaggedInt current]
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
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            appendChar,
                        HL.Var resultId)))))

and lowerAsciiGetStringValue (source: LoweredExpr) (start: LoweredExpr) (count: LoweredExpr) =
    let sourceId = freshIdent "ascii_get_string_source"
    let startId = freshIdent "ascii_get_string_start"
    let countId = freshIdent "ascii_get_string_count"
    let iId = freshIdent "ascii_get_string_i"
    let resultId = freshIdent "ascii_get_string_result"
    let sourceValue = HL.Var sourceId
    let startValue = HL.Var startId
    let countValue = HL.Var countId
    let i = HL.Var iId
    let byteValue =
        arrayGetForShape
            source.Shape
            sourceValue
            (HL.Op(IAdd W64, [startValue; i]))
    let charCode =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Le), [byteValue; intLit 0x7FL]),
            byteValue,
            intLit 63L)
    HL.Let(
        [sourceId],
        source.Expr,
        HL.Let(
            [startId],
            coerceIntExpr W64 start.Expr start.Shape,
            HL.Let(
                [countId],
                coerceIntExpr W64 count.Expr count.Shape,
                HL.Let(
                    [resultId],
                    stringLit "",
                    HL.Let(
                        [iId],
                        intLit 0L,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (HL.Op(ICmp(W64, Lt), [i; countValue]))
                                (HL.Seq(
                                    HL.Set(
                                        resultId,
                                        sharedAbiBuiltin "str_concat" [
                                            HL.Var resultId
                                            sharedAbiBuiltin "str_fromCharCode" [dwTaggedInt charCode]
                                        ]),
                                    HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                            HL.Var resultId))))))

and lowerToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ArrayValue _ -> value.Expr
    | JsArrayValue _ -> value.Expr
    | StringValue -> lowerStringToArrayValue value
    | ResizeArrayValue _ -> lowerArrayCopyValue value
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> lowerArrayCopyValue value
    | _ -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr

and lowerToListValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _ -> value.Expr
    | StringValue -> lowerStringToListValue value
    | ArrayBackedListValue _ -> lowerArrayToListValue value
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> lowerArrayToListValue value
    | _ -> lowerArrayToListValue { value with Shape = JsArrayValue UnknownValue }

and lowerSeqToArrayValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> lowerListToArrayValue (arrayElementShape value.Shape) value.Expr
    | ArrayValue _ -> lowerArrayCopyValue value
    | StringValue -> lowerStringToArrayValue value
    | ArrayBackedListValue _ -> lowerArrayCopyValue value
    | ResizeArrayValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> lowerArrayCopyValue value
    | _ -> value.Expr

and tryLowerListToArrayConversionValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> Some(lowerListToArrayValue (arrayElementShape value.Shape) value.Expr)
    | ArrayBackedListValue _ -> Some(lowerArrayCopyValue value)
    | _ -> None

and tryLowerSeqToArrayConversionValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> Some(lowerListToArrayValue (arrayElementShape value.Shape) value.Expr)
    | ArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> Some(lowerArrayCopyValue value)
    | StringValue -> Some(lowerStringToArrayValue value)
    | _ -> None

and tryLowerHashSetCtorFromSeqValue elemShape (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source with
    | Some expr -> Some { Expr = expr; Shape = HashSetValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
    | None -> None

and tryLowerStackCtorFromSeqValue elemShape (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source with
    | Some expr -> Some { Expr = expr; Shape = StackValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
    | None -> None

and tryLowerResizeArrayCtorFromSeqValue elemShape (source: LoweredExpr) =
    match tryLowerSeqToArrayConversionValue source with
    | Some expr -> Some { Expr = expr; Shape = ResizeArrayValue(mergeValueShape elemShape (arrayElementShape source.Shape)) }
    | None -> None

and tryLowerListToListConversionValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> Some value
    | ArrayBackedListValue elemShape ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue elemShape }
    | _ -> None

and tryLowerArrayToListConversionValue (value: LoweredExpr) =
    match value.Shape with
    | ArrayValue elemShape ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue elemShape }
    | _ -> None

and tryLowerSeqToListConversionValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _ -> Some value
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _ ->
        Some { Expr = value.Expr; Shape = ListValue(arrayElementShape value.Shape) }
    | StringValue ->
        Some { Expr = lowerStringToListValue value; Shape = ListValue CharValue }
    | ArrayValue elemShape
    | ArrayBackedListValue elemShape
    | ResizeArrayValue elemShape ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue elemShape }
    | RegexMatchCollectionValue ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue RegexMatchValue }
    | RegexGroupCollectionValue ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue RegexGroupValue }
    | DictionaryValue(keyShape, valueShape) ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue(TupleValue [keyShape; valueShape]) }
    | HashSetValue elemShape
    | StackValue elemShape ->
        Some { Expr = lowerArrayToListValue value; Shape = ListValue elemShape }
    | _ -> None

and tryLowerCollectionIdentityValue (value: LoweredExpr) =
    match tryLowerSeqToListConversionValue value with
    | Some _ -> Some value
    | None -> None

and tryLowerSeqCastValue targetElemShape (value: LoweredExpr) =
    let elemShape =
        if targetElemShape = UnknownValue then
            arrayElementShape value.Shape
        else
            targetElemShape
    match tryLowerSeqToListConversionValue value with
    | None -> None
    | Some _ ->
        match value.Shape with
        | ListValue _ -> Some { value with Shape = ListValue elemShape }
        | ArrayValue _ -> Some { value with Shape = ArrayValue elemShape }
        | ArrayBackedListValue _ -> Some { value with Shape = ArrayBackedListValue elemShape }
        | ResizeArrayValue _ -> Some { value with Shape = ResizeArrayValue elemShape }
        | HashSetValue _ -> Some { value with Shape = HashSetValue elemShape }
        | StackValue _ -> Some { value with Shape = StackValue elemShape }
        | StringValue when elemShape = CharValue -> Some value
        | RegexMatchCollectionValue when elemShape = UnknownValue || elemShape = RegexMatchValue -> Some value
        | RegexGroupCollectionValue when elemShape = UnknownValue || elemShape = RegexGroupValue -> Some value
        | _ -> None

and lowerLengthValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _ -> lowerListLengthValue value.Expr
    | StringValue ->
        fsharpStringLengthValue value.Expr
    | ArrayValue _
    | JsArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _ -> arrayLengthForShape value.Shape value.Expr
    | StringBuilderValue -> fsharpResizeArrayLengthRaw value.Expr
    | DictionaryValue _
    | HashSetValue _
    | StackValue _ -> arrayLengthForShape value.Shape value.Expr
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> arrayLengthRaw value.Expr
    | ResourceStreamValue -> call "fsharp_ucd_data_length" [intLit 0L]
    | _ ->
        let sourceId = freshIdent "unknown_len_source"
        let taggedLenId = freshIdent "unknown_len_tagged"
        HL.Let(
            [sourceId],
            value.Expr,
            HL.Let(
                [taggedLenId],
                javaScriptInteropBuiltin "runtime_length" [HL.Var sourceId],
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Eq), [HL.Var taggedLenId; intLit (int64 Js.Value.Tagged.jsUndefined)]),
                    lowerListLengthValue (HL.Var sourceId),
                    untagFromHiddenSlot "int64" (HL.Var taggedLenId))))

and lowerIsEmptyValue (value: LoweredExpr) =
    match value.Shape with
    | ListValue _
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _ -> listIsEmptyRaw value.Expr
    | StringValue -> HL.Op(ICmp(W64, Eq), [lowerLengthValue value; intLit 0L])
    | ArrayValue _
    | JsArrayValue _
    | ArrayBackedListValue _
    | ResizeArrayValue _ -> HL.Op(ICmp(W64, Eq), [arrayLengthForShape value.Shape value.Expr; intLit 0L])
    | DictionaryValue _
    | HashSetValue _
    | StackValue _ -> HL.Op(ICmp(W64, Eq), [arrayLengthForShape value.Shape value.Expr; intLit 0L])
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue -> HL.Op(ICmp(W64, Eq), [arrayLengthRaw value.Expr; intLit 0L])
    | _ -> HL.Op(ICmp(W64, Eq), [arrayLengthRaw value.Expr; intLit 0L])

and int32Result expr =
    { Expr = expr; Shape = int32Shape }

and tryLowerArrayLengthValue (source: LoweredExpr) =
    if isFSharpArrayShape source.Shape then
        Some(int32Result (lowerLengthValue source))
    else
        None

and tryLowerListLengthValue (source: LoweredExpr) =
    match tryLowerListToListConversionValue source with
    | Some _ -> Some(int32Result (lowerLengthValue source))
    | None -> None

and tryLowerSeqLengthValue (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some _ -> Some(int32Result (lowerLengthValue source))
    | None -> None

and tryLowerCollectionLengthValue isArrayLength isListLength isSeqLength (source: LoweredExpr) =
    if isArrayLength then
        tryLowerArrayLengthValue source
    elif isListLength then
        tryLowerListLengthValue source
    elif isSeqLength then
        tryLowerSeqLengthValue source
    else
        None

and tryLowerArrayIsEmptyValue (source: LoweredExpr) =
    if isFSharpArrayShape source.Shape then
        Some(int32Result (lowerIsEmptyValue source))
    else
        None

and tryLowerListIsEmptyValue (source: LoweredExpr) =
    match tryLowerListToListConversionValue source with
    | Some _ -> Some(int32Result (lowerIsEmptyValue source))
    | None -> None

and tryLowerSeqIsEmptyValue (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some _ -> Some(int32Result (lowerIsEmptyValue source))
    | None -> None

and tryLowerCollectionIsEmptyValue isArrayIsEmpty isListIsEmpty isSeqIsEmpty (source: LoweredExpr) =
    if isArrayIsEmpty then
        tryLowerArrayIsEmptyValue source
    elif isListIsEmpty then
        tryLowerListIsEmptyValue source
    elif isSeqIsEmpty then
        tryLowerSeqIsEmptyValue source
    else
        None

and lowerStringIsNullOrEmptyValue (value: LoweredExpr) =
    let valueId = freshIdent "string_is_null_or_empty"
    let valueExpr = HL.Var valueId
    HL.Let(
        [valueId],
        value.Expr,
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [valueExpr; dwJsNullLit]),
            intLit 1L,
            HL.Op(ICmp(W64, Eq), [lowerLengthValue { value with Expr = valueExpr; Shape = StringValue }; intLit 0L])))

and lowerStringCharCodeAtValue source index =
    fsharpStringCharCodeAtValue source index

and lowerStringIsNullOrWhiteSpaceValue (value: LoweredExpr) =
    let valueId = freshIdent "string_is_null_or_whitespace"
    let lenId = freshIdent "string_is_null_or_whitespace_len"
    let indexId = freshIdent "string_is_null_or_whitespace_index"
    let resultId = freshIdent "string_is_null_or_whitespace_result"
    let valueExpr = HL.Var valueId
    let len = HL.Var lenId
    let index = HL.Var indexId
    let result = HL.Var resultId
    let code = lowerStringCharCodeAtValue valueExpr index
    let isWhitespace =
        (lowerResolvedFSharpCharPredicateValue FSharpCharIsWhiteSpace { Expr = code; Shape = CharValue }).Expr
    let scanBody =
        HL.Seq(
            HL.IfRawBool(isWhitespace, intLit 0L, HL.Set(resultId, intLit 0L)),
            HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L])))
    HL.Let(
        [valueId],
        value.Expr,
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [valueExpr; dwJsNullLit]),
            intLit 1L,
            HL.Let(
                [lenId],
                lowerLengthValue { value with Expr = valueExpr; Shape = StringValue },
                HL.Let(
                    [indexId],
                    intLit 0L,
                    HL.Let(
                        [resultId],
                        intLit 1L,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (HL.Op(IAnd W64, [HL.Op(ICmp(W64, Lt), [index; len]); result]))
                                scanBody,
                            result))))))

and lowerListRevValueWithShape elemShape listValue =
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
                    HL.rawBoolWhileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(
                            HL.Set(resultId, listConsSlotBitsWithHeadShape (listHeadSlotForShape elemShape cur) (HL.Var resultId) elemShape),
                            HL.Set(curId, listTailUnchecked cur))),
                    HL.Var resultId))))

and lowerListRevValue listValue =
    lowerListRevValueWithShape UnknownValue listValue

and tryLowerCollectionRevValue (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some lowered ->
        let elemShape = arrayElementShape source.Shape
        Some { Expr = lowerListRevValueWithShape elemShape lowered.Expr; Shape = ListValue elemShape }
    | None -> None

and lowerListAppendValues (left: LoweredExpr) (right: LoweredExpr) =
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
                        lowerListRevValueWithShape leftElemShape (HL.Var leftId),
                        HL.Let(
                            [resultId],
                            HL.Var rightId,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(resultId, listConsSlotBitsWithHeadShape (listHeadSlotForShape leftElemShape cur) (HL.Var resultId) leftElemShape),
                                        HL.Set(curId, listTailUnchecked cur))),
                                HL.Var resultId)))))
        Shape = ListValue elemShape
    }

and tryLowerListAppendValues (left: LoweredExpr) (right: LoweredExpr) =
    match tryLowerListToListConversionValue left, tryLowerListToListConversionValue right with
    | Some _, Some _ -> Some(lowerListAppendValues left right)
    | _ -> None

and lowerListTakeValue (count: LoweredExpr) (source: LoweredExpr) =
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(IAnd W64, [
                                            HL.Op(ICmp(W64, Gt), [remaining; intLit 0L])
                                            listIsConsRaw cur
                                        ]))
                                        (HL.Seq(
                                            HL.Set(resultId, listConsSlotBitsWithHeadShape (listHeadSlotForShape elemShape cur) (HL.Var resultId) elemShape),
                                            HL.Seq(
                                                HL.Set(curId, listTailUnchecked cur),
                                                HL.Set(remainingId, HL.Op(ISub W64, [remaining; intLit 1L]))))),
                                    lowerListRevValueWithShape elemShape (HL.Var resultId)))))))
        Shape = ListValue elemShape
    }

and lowerListSkipValue (count: LoweredExpr) (source: LoweredExpr) =
    let countId = freshIdent "list_skip_count"
    let sourceId = freshIdent "list_skip_source"
    let curId = freshIdent "list_skip_cur"
    let remainingId = freshIdent "list_skip_remaining"
    let cur = HL.Var curId
    let remaining = HL.Var remainingId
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
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (HL.Op(IAnd W64, [
                                        HL.Op(ICmp(W64, Gt), [remaining; intLit 0L])
                                        listIsConsRaw cur
                                    ]))
                                    (HL.Seq(
                                        HL.Set(curId, listTailUnchecked cur),
                                        HL.Set(remainingId, HL.Op(ISub W64, [remaining; intLit 1L])))),
                                HL.Var curId)))))
        Shape = ListValue(arrayElementShape source.Shape)
    }

and lowerArrayTruncateValue (count: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "array_truncate_source"
    let countId = freshIdent "array_truncate_count"
    let lenId = freshIdent "array_truncate_len"
    let takeId = freshIdent "array_truncate_take"
    let iId = freshIdent "array_truncate_i"
    let resultId = freshIdent "array_truncate_result"
    let array = HL.Var sourceId
    let len = HL.Var lenId
    let countValue = HL.Var countId
    let take = HL.Var takeId
    let i = HL.Var iId
    let result = HL.Var resultId
    let elemShape = arrayElementShape source.Shape
    let clampedCount =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Lt), [countValue; intLit 0L]),
            intLit 0L,
            HL.IfRawBool(
                HL.Op(ICmp(W64, Gt), [countValue; len]),
                len,
                countValue))
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [countId],
                    count.Expr,
                    HL.Let(
                        [lenId],
                        arrayLengthForShape source.Shape array,
                        HL.Let(
                            [takeId],
                            clampedCount,
                            HL.Let(
                                [resultId],
                                fsharpFixedArrayAlloc elemShape take,
                                HL.Let(
                                    [iId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.rawBoolWhileLoop
                                            (HL.Op(ICmp(W64, Lt), [i; take]))
                                            (HL.Seq(
                                                fsharpArraySetRawForShape elemShape result i (arrayGetForShape source.Shape array i),
                                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                                        result)))))))
        Shape = ArrayValue elemShape
    }

and tryLowerListTakeValue (count: LoweredExpr) (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some _ -> Some(lowerListTakeValue count source)
    | None -> None

and tryLowerListSkipValue (count: LoweredExpr) (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some _ -> Some(lowerListSkipValue count source)
    | None -> None

and tryLowerArrayTruncateValue (count: LoweredExpr) (source: LoweredExpr) =
    match tryLowerArrayToListConversionValue source with
    | Some _ -> Some(lowerArrayTruncateValue count source)
    | None -> None

and lowerStringConcatValue (sep: LoweredExpr) (source: LoweredExpr) =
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
        let withSeparator = sharedAbiBuiltin "str_concat" [result; sharedAbiBuiltin "str_concat" [HL.Var sepId; part]]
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
                        (HL.rawBoolWhileLoop
                            (listIsConsRaw cur)
                            (HL.Seq(
                                appendPart (listHeadValueForShape elemShape cur),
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
                            (HL.rawBoolWhileLoop
                                (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                (HL.Seq(
                                    appendPart (arrayGetForShape source.Shape (HL.Var sourceId) index),
                                    HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))))))
        | _ ->
            failwithf "String.concat lowering has no typed traversal for source shape %A" source.Shape
    { Expr = expr; Shape = StringValue }

and tryLowerStringConcatValue (sep: LoweredExpr) (source: LoweredExpr) =
    if sep.Shape = StringValue && arrayElementShape source.Shape = StringValue then
        match tryLowerSeqToArrayConversionValue source with
        | Some _ -> Some(lowerStringConcatValue sep source)
        | None -> None
    else
        None

and copyStringArrayResultToFSharpArrayValue (expr: HL.Expr) (shape: ValueShape) =
    {
        Expr = lowerArrayCopyValue { Expr = expr; Shape = shape }
        Shape = ArrayValue StringValue
    }

and lowerStringSplitCharsValue (receiver: LoweredExpr) (separatorCodes: int64 list) removeEmpty =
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
        fsharpStringCharCodeAtValue source pos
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
                call "fsharp_string_substring" [source; dwTaggedInt start; dwTaggedInt endIndex],
                fsharpResizeArrayPush result (HL.Var partId))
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
                                    HL.rawBoolWhileLoop (HL.Op(ICmp(W64, Lt), [index; len])) loopBody,
                                    HL.Seq(
                                        pushPart len,
                                        (copyStringArrayResultToFSharpArrayValue result (ResizeArrayValue StringValue)).Expr)))))))
        Shape = ArrayValue StringValue
    }

and lowerOptionGetValue optionValue =
    compactUnionField optionValue 0

and lowerResultGetValue resultValue =
    compactUnionField resultValue 0

and lowerLazyForceValue lazyValue =
    HL.FSharpCall(lazyValue, [])

and lowerOptionDefaultValue (defaultValue: LoweredExpr) (optionValue: LoweredExpr) =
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

and lowerOptionFlattenValue (source: LoweredExpr) =
    let sourceId = freshIdent "option_flatten_source"
    let nestedShape = optionElementShape source.Shape
    let resultShape =
        match nestedShape with
        | OptionValue elemShape -> OptionValue elemShape
        | _ -> OptionValue UnknownValue
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var sourceId),
                    aggregateSlotLoadExprForShape nestedShape (lowerOptionGetValue (HL.Var sourceId)),
                    lowerOptionNone ()))
        Shape = resultShape
    }

and lowerOptionOrElseValue (fallback: LoweredExpr) (source: LoweredExpr) =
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

and lowerOptionToListValue (source: LoweredExpr) =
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

and trySplitTupleValueForUnionFields (caseShape: UnionCaseShape) (value: LoweredExpr) =
    match value.Shape with
    | TupleValue elemShapes when caseShape.Fields.Length > 1 && elemShapes.Length = caseShape.Fields.Length ->
        let tupleId = freshIdent "union_tuple_arg"
        let tupleExpr = HL.Var tupleId
        let values =
            elemShapes
            |> List.mapi (fun index shape ->
                {
                    Expr = aggregateSlotLoadExprForShape shape (fsharpPackedFieldGet tupleExpr (int64 index))
                    Shape = shape
                })
        Some(tupleId, value.Expr, values)
    | _ ->
        None

and lowerRegexMatchesValue input pattern =
    let regexId = freshIdent "regex_matches_re"
    {
        Expr =
            HL.Let(
                [regexId],
                javaScriptInteropBuiltin "regex_compile" [pattern.Expr; stringLit ""],
                javaScriptInteropBuiltin "regex_match_all" [input.Expr; HL.Var regexId])
        Shape = RegexMatchCollectionValue
    }

and lowerRegexMatchValue input pattern =
    let matchesId = freshIdent "regex_match_matches"
    {
        Expr =
            HL.Let(
                [matchesId],
                (lowerRegexMatchesValue input pattern).Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [arrayLengthRaw (HL.Var matchesId); intLit 0L]),
                    arrayGetRaw (HL.Var matchesId) (intLit 0L),
                    fsharpBuiltin "fsharp_regex_empty_match" []))
        Shape = RegexMatchValue
    }

and lowerRegexIsMatchValue input pattern =
    let matches = lowerRegexMatchesValue input pattern
    {
        Expr = HL.Op(ICmp(W64, Gt), [arrayLengthRaw matches.Expr; intLit 0L])
        Shape = int32Shape
    }

and lowerRegexEscapeValue (input: LoweredExpr) =
    let sourceId = freshIdent "regex_escape_source"
    let lenId = freshIdent "regex_escape_len"
    let indexId = freshIdent "regex_escape_index"
    let outId = freshIdent "regex_escape_out"
    let codeId = freshIdent "regex_escape_code"
    let code = HL.Var codeId
    let charString value =
        sharedAbiBuiltin "str_fromCharCode" [dwTaggedInt value]
    let prefixedChar value =
        sharedAbiBuiltin "str_concat" [stringLit "\\"; charString value]
    let rec ifAnyEq value cases whenMatched otherwise =
        match cases with
        | [] -> otherwise
        | case :: rest ->
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [value; intLit case]),
                whenMatched,
                ifAnyEq value rest whenMatched otherwise)
    let regexMetaChars =
        [
            32L  // space
            35L  // #
            36L  // $
            40L  // (
            41L  // )
            42L  // *
            43L  // +
            46L  // .
            63L  // ?
            91L  // [
            92L  // \
            94L  // ^
            123L // {
            124L // |
        ]
    let escapedPiece =
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [code; intLit 9L]),
            stringLit "\\t",
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [code; intLit 10L]),
                stringLit "\\n",
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Eq), [code; intLit 12L]),
                    stringLit "\\f",
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Eq), [code; intLit 13L]),
                        stringLit "\\r",
                        ifAnyEq code regexMetaChars (prefixedChar code) (charString code)))))
    let appendPiece =
        HL.Seq(
            HL.Set(codeId, fsharpStringCharCodeAtValue (HL.Var sourceId) (HL.Var indexId)),
            HL.Seq(
                HL.Set(outId, sharedAbiBuiltin "str_concat" [HL.Var outId; escapedPiece]),
                HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L]))))
    {
        Expr =
            HL.Let(
                [sourceId],
                input.Expr,
                HL.Let(
                    [lenId],
                    lowerLengthValue { Expr = HL.Var sourceId; Shape = StringValue },
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [outId],
                            stringLit "",
                            HL.Let(
                                [codeId],
                                intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                        appendPiece,
                                    HL.Var outId))))))
        Shape = StringValue
    }

and stringSubstringRaw source startIndex endIndex =
    call "fsharp_string_substring" [source; dwTaggedInt startIndex; dwTaggedInt endIndex]

and stringIndexOfRaw source needle startIndex =
    untagFromHiddenSlot "int64" (call "fsharp_string_index_of" [source; needle; dwTaggedInt startIndex])

and lowerRegexReplacementTemplateValue replacement matchArray =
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
        HL.Set(outId, sharedAbiBuiltin "str_concat" [HL.Var outId; piece])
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
            HL.Set(nextId, fsharpStringCharCodeAtValue replacementValue (HL.Op(IAdd W64, [index; intLit 1L]))),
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
            HL.Set(codeId, fsharpStringCharCodeAtValue replacementValue index),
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
                                            HL.rawBoolWhileLoop
                                                (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                                loopBody,
                                            HL.Var outId))))))))))

and lowerRegexReplaceValue input pattern replacement =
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
        HL.Set(outId, sharedAbiBuiltin "str_concat" [HL.Var outId; piece])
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
                            javaScriptInteropBuiltin "regex_compile" [HL.Var patternId; stringLit ""],
                            HL.Let(
                                [matchesId],
                                javaScriptInteropBuiltin "regex_match_all" [HL.Var inputId; HL.Var regexId],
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
                                                                                HL.rawBoolWhileLoop
                                                                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var matchCountId]))
                                                                                    loopBody,
                                                                                sharedAbiBuiltin "str_concat" [
                                                                                    HL.Var outId
                                                                                    stringSubstringRaw inputValue appendStart (HL.Var inputLenId)
                                                                                ])))))))))))))))))
        Shape = StringValue
    }

and lowerApplyLoweredFunctionValue _env (fn: LoweredExpr) (args: LoweredExpr list) =
    let paramShapes, returnShape =
        match fn.Shape with
        | FunctionValue _ -> flattenCurriedFunctionShape fn.Shape
        | _ -> [], UnknownValue
    let adaptedArgs =
        if paramShapes.Length = args.Length then
            (paramShapes, args)
            ||> List.map2 adaptCallArgumentForParamShape
        else
            args |> List.map aggregateSlotExpr
    {
        Expr = HL.FSharpCall(fn.Expr, adaptedArgs)
        Shape = returnShape
    }

and lowerListIndexedValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_indexed_source"
    let curId = freshIdent "list_indexed_cur"
    let indexId = freshIdent "list_indexed_index"
    let resultId = freshIdent "list_indexed_result"
    let itemId = freshIdent "list_indexed_item"
    let pairId = freshIdent "list_indexed_pair"
    let cur = HL.Var curId
    let elemShape = arrayElementShape source.Shape
    let pairShape = TupleValue [int32Shape; elemShape]
    let pairExpr =
        fsharpTupleNewWithMask
            [
                aggregateSlotExprForShape int32Shape (HL.Var indexId)
                aggregateSlotExprForShape elemShape (HL.Var itemId)
            ]
            [aggregateSlotIsGcRoot int32Shape; aggregateSlotIsGcRoot elemShape]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadValueForShape elemShape cur,
            HL.Let(
                [pairId],
                pairExpr,
                HL.Seq(
                    HL.Set(resultId, listConsWithHeadShape (HL.Var pairId) (HL.Var resultId) pairShape),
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
                                HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                lowerListRevValueWithShape pairShape (HL.Var resultId))))))
        Shape = ListValue pairShape
    }

and tryLowerListIndexedValue (source: LoweredExpr) =
    match tryLowerListToListConversionValue source with
    | Some _ -> Some(lowerListIndexedValue source)
    | None -> None

and lowerListConcatValue (source: LoweredExpr) =
    let sourceId = freshIdent "list_concat_source"
    let outerCurId = freshIdent "list_concat_outer"
    let innerCurId = freshIdent "list_concat_inner"
    let resultId = freshIdent "list_concat_result"
    let outerCur = HL.Var outerCurId
    let innerCur = HL.Var innerCurId
    let innerShape = arrayElementShape source.Shape
    let elemShape = arrayElementShape innerShape
    let innerLoop =
        HL.rawBoolWhileLoop
            (listIsConsRaw innerCur)
            (HL.Seq(
                HL.Set(resultId, listConsSlotBitsWithHeadShape (listHeadSlotForShape elemShape innerCur) (HL.Var resultId) elemShape),
                HL.Set(innerCurId, listTailUnchecked innerCur)))
    let loopBody =
        HL.Seq(
            HL.Let(
                [innerCurId],
                listHeadValueForShape innerShape outerCur,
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
                            HL.rawBoolWhileLoop (listIsConsRaw outerCur) loopBody,
                            lowerListRevValueWithShape elemShape (HL.Var resultId)))))
        Shape = ListValue elemShape
    }

and tryLowerListConcatValue (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source, arrayElementShape source.Shape with
    | Some _, ListValue _ -> Some(lowerListConcatValue source)
    | _ -> None

and stripSynExprWrapper (expr: obj) =
    match expr with
    | :? SynExpr as synExpr ->
        match synExpr with
        | SynExpr.Paren(expr = inner)
        | SynExpr.Typed(expr = inner) ->
            stripSynExprWrapper inner
        | _ ->
            expr
    | _ ->
        match caseName expr with
        | "Paren"
        | "Typed" -> stripSynExprWrapper (firstExprField expr)
        | _ -> expr

and literalMapLookupHelperName name =
    sprintf "__fsharp_map_tryfind_%s" name

and tryStringLiteralMapEntries expr =
    let rec listEntries expr =
        match expr, fsharpBuiltinRefAndArgs expr with
        | HL.Lit(HL.LInt 0L), _ ->
            Some []
        | _, Some({ Name = name }, [head; tail]) when isFsharpListConsCtorName name ->
            match mapEntry head, listEntries tail with
            | Some entry, Some rest -> Some(entry :: rest)
            | _ -> None
        | _ ->
            None
    and mapEntry expr =
        match fsharpBuiltinRefAndArgs expr with
        | Some({ Name = name }, [HL.Lit(HL.LString key); value]) when isFsharpTupleCtorName name ->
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

and lowerStringLiteralMapTryFind (key: LoweredExpr) valueShape (entries: (string * HL.Expr) list) =
    let keyId = freshIdent "map_find_key"
    let lenId = freshIdent "map_find_len"
    let firstId = freshIdent "map_find_first"
    let keyValue = { Expr = HL.Var keyId; Shape = StringValue }
    let stringLength value =
        fsharpStringLengthValue value
    let stringCharAt value index =
        fsharpStringCharCodeAtValue value (intLit index)
    let literalStringEq (literal: string) =
        if useFSharpFastStringBuiltins() && useFSharpLiteralStringMapEqLit() then
            let charArgs =
                literal
                |> Seq.map (fun ch -> intLit (int64 (int ch)))
                |> Seq.toList
            let eqValue =
                fsharpStringLiteralTestExpr
                    (fSharpStringEqLiteralTestOp())
                    (keyValue.Expr :: intLit (int64 literal.Length) :: charArgs)
            HL.Op(ICmp(W64, Eq), [eqValue; intLit 1L])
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
        if useFSharpLiteralStringMapDispatch() && List.length entries >= 16 then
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

and lowerMapTryFindArrayValue (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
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
                                    HL.rawBoolWhileLoop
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

and lowerMapTryFindListValue (key: LoweredExpr) (source: LoweredExpr) : LoweredExpr =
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
                HL.rawBoolWhileLoop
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

and lowerMapRemoveKeyValue (key: LoweredExpr) (source: LoweredExpr) =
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
            HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
            lowerListRevValueWithShape entryShape (HL.Var resultId))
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

and lowerMapAddValue (key: LoweredExpr) (value: LoweredExpr) (source: LoweredExpr) =
    match sortedMapAddHook key value source with
    | Some lowered -> lowered
    | None -> lowerMapAddUnorderedValue key value source

and lowerMapAddUnorderedValue (key: LoweredExpr) (value: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "map_add_source"
    let keyId = freshIdent "map_add_key"
    let valueId = freshIdent "map_add_value"
    let keyValue = { key with Expr = HL.Var keyId }
    let valueValue = { value with Expr = HL.Var valueId }
    let sourceValue = { source with Expr = HL.Var sourceId }
    let withoutKey = lowerMapRemoveKeyValue keyValue sourceValue
    let entryShape = TupleValue [key.Shape; value.Shape]
    let entry =
        fsharpTupleNewWithMask
            [aggregateSlotExpr keyValue; aggregateSlotExpr valueValue]
            [aggregateSlotIsGcRoot keyValue.Shape; aggregateSlotIsGcRoot valueValue.Shape]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [keyId],
                    key.Expr,
                    HL.Let(
                        [valueId],
                        value.Expr,
                        fsharpListConsWithMask entry withoutKey.Expr true)))
        Shape = TypedMapValue(key.Shape, value.Shape)
    }

and lowerListContainsValue (item: LoweredExpr) (source: LoweredExpr) =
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var resultId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(valueId, listHeadValueForShape item.Shape cur),
                                            HL.Seq(
                                                HL.IfRawBool(eqExpr { Expr = HL.Var valueId; Shape = item.Shape } itemValue, HL.Set(resultId, intLit 1L), intLit 0L),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    HL.Var resultId))))))
        Shape = int32Shape
    }

and lowerSetAddValue (item: LoweredExpr) (source: LoweredExpr) =
    match sortedSetAddHook item source with
    | Some lowered -> lowered
    | None -> lowerSetAddUnorderedValue item source

and lowerSetAddUnorderedValue (item: LoweredExpr) (source: LoweredExpr) =
    let itemId = freshIdent "set_add_item"
    let sourceId = freshIdent "set_add_source"
    let elemShape = mergeValueShape item.Shape (arrayElementShape source.Shape)
    let itemValue = { item with Expr = HL.Var itemId; Shape = elemShape }
    let sourceValue = { source with Expr = HL.Var sourceId; Shape = ListValue elemShape }
    let contains = lowerListContainsValue itemValue sourceValue
    {
        Expr =
            HL.Let(
                [itemId],
                item.Expr,
                HL.Let(
                    [sourceId],
                    lowerToListValue source,
                    HL.IfRawBool(
                        contains.Expr,
                        HL.Var sourceId,
                        listConsWithHeadShape (HL.Var itemId) (HL.Var sourceId) elemShape)))
        Shape = ListValue elemShape
    }

and tryLowerSetAddValue (item: LoweredExpr) (source: LoweredExpr) =
    match tryLowerListToListConversionValue source with
    | Some _ -> Some(lowerSetAddValue item source)
    | None -> None

and lowerArrayContainsValue sourceShape sourceExpr (item: LoweredExpr) =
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
                                        HL.rawBoolWhileLoop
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

and lowerCollectionContainsValue isSetContains isListContains (item: LoweredExpr) (source: LoweredExpr) =
    if isSetContains || isListContains || isListShape source.Shape then
        lowerListContainsValue item source
    else
        lowerArrayContainsValue source.Shape source.Expr item

and tryLowerCollectionContainsValue isSetContains isListContains (item: LoweredExpr) (source: LoweredExpr) =
    if isSetContains || isListContains then
        match tryLowerListToListConversionValue source with
        | Some _ -> Some(lowerListContainsValue item source)
        | None -> None
    elif isListShape source.Shape then
        Some(lowerListContainsValue item source)
    elif isFSharpArrayShape source.Shape then
        Some(lowerArrayContainsValue source.Shape source.Expr item)
    else
        match tryLowerSeqToArrayConversionValue source with
        | Some expr -> Some(lowerArrayContainsValue (ArrayValue(arrayElementShape source.Shape)) expr item)
        | None -> None

and lowerDictionaryTryGetValue keyShape valueShape dictExpr (key: LoweredExpr) =
    let dictId = freshIdent "dict_get_source"
    let keyId = freshIdent "dict_get_key"
    let indexId = freshIdent "dict_get_i"
    let foundId = freshIdent "dict_get_found"
    let resultId = freshIdent "dict_get_result"
    let entryId = freshIdent "dict_get_entry"
    let i = HL.Var indexId
    let entry = HL.Var entryId
    // The key slot was written through aggregateSlotExprForShape; read it back the same way
    // (a raw-float or int64 key is not its slot bits).
    let entryKey = { Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet entry 0L); Shape = keyShape }
    let keyValue =
        { Expr = HL.Var keyId
          Shape = if key.Shape = UnknownValue then keyShape else mergeValueShape key.Shape keyShape }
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
                        HL.Op(ISub W64, [fsharpResizeArrayLengthRaw (HL.Var dictId); intLit 1L]),
                        HL.Let(
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (HL.Op(IAnd W64, [
                                            HL.Op(ICmp(W64, Ge), [i; intLit 0L])
                                            HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])
                                        ]))
                                        (HL.Let(
                                            [entryId],
                                            fsharpResizeArrayGetRaw (HL.Var dictId) i,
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

and lowerDictionaryGetValue keyShape valueShape dictExpr key =
    let found = lowerDictionaryTryGetValue keyShape valueShape dictExpr key
    {
        Expr = aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet found.Expr 1L)
        Shape = valueShape
    }

and lowerDictionarySetValue keyShape valueShape dictExpr (key: LoweredExpr) (value: LoweredExpr) =
    let dictId = freshIdent "dict_set_source"
    let keyId = freshIdent "dict_set_key"
    let valueId = freshIdent "dict_set_value"
    let entry =
        fsharpTupleNewWithMask
            [aggregateSlotExprForShape keyShape (HL.Var keyId); aggregateSlotExprForShape valueShape (HL.Var valueId)]
            [aggregateSlotIsGcRoot keyShape; aggregateSlotIsGcRoot valueShape]
    let store =
        if not (LayoutEmit.exactIntegerSlots ()) then
            // Legacy: every write appends; lookups scan from the end, so the latest entry wins,
            // but `Count` counts writes, not keys.
            emitIgnored (fsharpResizeArrayPush (HL.Var dictId) entry) (intLit 0L)
        else
            // One entry per key: overwrite the entry that already has this key, append otherwise.
            let indexId = freshIdent "dict_set_i"
            let foundId = freshIdent "dict_set_found"
            let entryId = freshIdent "dict_set_entry"
            let i = HL.Var indexId
            let existingKey =
                { Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet (HL.Var entryId) 0L); Shape = keyShape }
            let keyValue = { Expr = HL.Var keyId; Shape = keyShape }
            HL.Let(
                [indexId],
                HL.Op(ISub W64, [fsharpResizeArrayLengthRaw (HL.Var dictId); intLit 1L]),
                HL.Let(
                    [foundId],
                    intLit -1L,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (HL.Op(IAnd W64, [
                                HL.Op(ICmp(W64, Ge), [i; intLit 0L])
                                HL.Op(ICmp(W64, Lt), [HL.Var foundId; intLit 0L])
                            ]))
                            (HL.Let(
                                [entryId],
                                fsharpResizeArrayGetRaw (HL.Var dictId) i,
                                HL.Seq(
                                    HL.IfRawBool(eqExpr existingKey keyValue, HL.Set(foundId, i), intLit 0L),
                                    HL.Set(indexId, HL.Op(ISub W64, [i; intLit 1L]))))),
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Lt), [HL.Var foundId; intLit 0L]),
                            emitIgnored (fsharpResizeArrayPush (HL.Var dictId) entry) (intLit 0L),
                            emitIgnored (fsharpResizeArraySetRaw (HL.Var dictId) (HL.Var foundId) entry) (intLit 0L)))))
    HL.Let(
        [dictId],
        dictExpr,
        HL.Let(
            [keyId],
            key.Expr,
            HL.Let(
                [valueId],
                value.Expr,
                store)))

and lowerHashSetAdd elemShape setExpr (item: LoweredExpr) =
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
                            HL.Seq(resizeArrayPushValue elemShape (HL.Var setId) (HL.Var itemId), intLit 1L)))))
        Shape = int32Shape
    }

and lowerArrayCreateValue elemShape (length: LoweredExpr) (value: LoweredExpr) =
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
                                HL.rawBoolWhileLoop
                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                    (HL.Seq(
                                        fsharpArraySetRawForShape resultElemShape (HL.Var resultId) (HL.Var indexId) (HL.Var valueId),
                                        HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])))),
                                HL.Var resultId)))))
        Shape = ArrayValue resultElemShape
    }

and lowerArray2DCreateValue elemShape (rows: LoweredExpr) (cols: LoweredExpr) (value: LoweredExpr) =
    let rowsId = freshIdent "array2d_create_rows"
    let colsId = freshIdent "array2d_create_cols"
    let valueId = freshIdent "array2d_create_value"
    let dataId = freshIdent "array2d_create_data"
    let rowsValue = coerceIntExpr W64 (HL.Var rowsId) rows.Shape
    let colsValue = coerceIntExpr W64 (HL.Var colsId) cols.Shape
    let valueVar = { Expr = HL.Var valueId; Shape = value.Shape }
    let length = {
        Expr = HL.Op(IMul W64, [rowsValue; colsValue])
        Shape = int32Shape
    }
    let data = lowerArrayCreateValue elemShape length valueVar
    let dataElemShape = arrayElementShape data.Shape
    let colsField = { Expr = colsValue; Shape = int32Shape }
    {
        Expr =
            HL.Let(
                [rowsId],
                rows.Expr,
                HL.Let(
                    [colsId],
                    cols.Expr,
                    HL.Let(
                        [valueId],
                        value.Expr,
                        HL.Let(
                            [dataId],
                            data.Expr,
                            fsharpTupleNewWithMask
                                [aggregateSlotExpr colsField; aggregateSlotExpr { Expr = HL.Var dataId; Shape = data.Shape }]
                                [aggregateSlotIsGcRoot colsField.Shape; aggregateSlotIsGcRoot data.Shape]))))
        Shape = Array2DValue dataElemShape
    }

and parserStateFields stateRecord =
    let tokensField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Tokens")
    let posField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Pos")
    match tokensField, posField with
    | Some tokensField, Some posField -> Some(stateRecord, tokensField, posField)
    | _ -> None

and lexerStateFields stateRecord =
    let inputField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Input" && field.TypeName = "string")
    let posField = stateRecord.Fields |> List.tryFind (fun field -> field.Name = "Pos")
    match inputField, posField with
    | Some inputField, Some posField -> Some(stateRecord, inputField, posField)
    | _ -> None

and lexerInputLength input =
    fsharpStringLengthValue input

and parserTokensLength tokens =
    fsharpArrayLengthRaw tokens

and methodArgumentExprs argExprs =
    match argExprs with
    | [single] ->
        match tupleExprElements single with
        | [] -> argExprs
        | elems -> elems
    | _ -> argExprs

and jsBoolToRaw expr =
    HL.Op(ICmp(W64, Eq), [expr; intLit 5L])

and tryParsePayloadExprs isFloatTryParse valueShape parsed =
    let valueOnSuccess =
        if isFloatTryParse && valueShape = RawFloat64Value then parsed
        elif isFloatTryParse then parsed
        else convertIntegerRawToShape valueShape parsed
    let valueOnFailure =
        if isFloatTryParse && valueShape = RawFloat64Value then rawFloat64BitsLit 0.0
        elif isFloatTryParse then HL.Lit(HL.LFloat 0.0)
        else intLit 0L
    valueOnSuccess, valueOnFailure

and tryParseOkRawExpr explicitOkExpr isFloatTryParse valueShape parsed =
    if isFloatTryParse then
        match explicitOkExpr with
        | Some ok -> ok
        | None ->
            let raw =
                if valueShape = RawFloat64Value then
                    parsed
                else
                    fsharpBuiltin "fsharp_float_unbox_raw" [parsed]
            HL.Op(ICmp(W64, Eq), [HL.FSharpOp(HL.FSharpFloatPredicate HL.FloatIsNaN, [raw]); intLit 0L])
    else
        let syntaxOk = explicitOkExpr |> Option.defaultValue (intLit 0L)
        match integerParseRangeOkExpr valueShape parsed with
        | Some rangeOk -> rawBoolAnd syntaxOk rangeOk
        | None -> syntaxOk

and lowerIntegerParseFailureExpr () =
    HL.Throw(
        0,
        [ LayoutEmit.runtimeExceptionValue
              "|System.FormatException|System.SystemException|System.Exception|"
              "invalid numeric parse" ])

and lowerIntegerParseValue targetShape valueExpr radix =
    let sourceId = freshIdent "parse_source"
    let parsedId = freshIdent "parse_value"
    let okId = freshIdent "parse_ok"
    let source = HL.Var sourceId
    let parsed = HL.Var parsedId
    let ok = HL.Var okId

    let body radixExpr =
        let rawExpr = fsharpIntegerParseRawExpr source radixExpr
        let okExpr =
            tryParseOkRawExpr
                (Some(fsharpIntegerParseOkRawExpr targetShape source radixExpr))
                false
                targetShape
                parsed
        HL.Let(
            [parsedId],
            rawExpr,
            HL.Let(
                [okId],
                okExpr,
                HL.IfRawBool(
                    ok,
                    convertIntegerRawToShape targetShape parsed,
                    lowerIntegerParseFailureExpr ())))

    let bodyWithRadix =
        match radix with
        | Some radixExpr ->
            let radixId = freshIdent "parse_radix"
            HL.Let([radixId], radixExpr, body (Some(HL.Var radixId)))
        | None ->
            body None

    HL.Let([sourceId], valueExpr, bodyWithRadix)

and lowerFloatParseValue valueShape valueExpr =
    let sourceId = freshIdent "parse_float_source"
    let parsedId = freshIdent "parse_float_value"
    let okId = freshIdent "parse_float_ok"
    let source = HL.Var sourceId
    let parsed = HL.Var parsedId
    let ok = HL.Var okId
    let parsedRaw = fsharpValueToRawFloat64BitsExpr source
    let parsedValue =
        if valueShape = RawFloat64Value then parsed else boxRawFloat64Bits parsed
    HL.Let(
        [sourceId],
        valueExpr,
        HL.Let(
            [parsedId],
            parsedRaw,
            HL.Let(
                [okId],
                fsharpFloatParseOkRawExpr source,
                HL.IfRawBool(ok, parsedValue, lowerIntegerParseFailureExpr ()))))

and isFloatShape =
    function
    | FloatValue
    | RawFloat64Value -> true
    | _ -> false

and anyFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> isFloatShape value.Shape)

and anyRawFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> value.Shape = RawFloat64Value)

and taggedNumberToRawInt (value: LoweredExpr) =
    match value.Shape with
    | IntValue _ -> coerceIntExpr W64 value.Expr value.Shape
    | CharValue
    | EnumValue _ -> value.Expr
    | RawFloat64Value
    | FloatValue -> HL.FSharpOp(HL.FSharpFloatToInt64, [toRawFloat64Value value])
    | _ -> dwUntagInt value.Expr

and toFloatValue (value: LoweredExpr) =
    match value.Shape with
    | RawFloat64Value -> boxRawFloat64Bits value.Expr
    | FloatValue -> value.Expr
    | IntValue _ -> tagForHiddenSlot "int64" (coerceIntExpr W64 value.Expr value.Shape)
    | StringValue -> boxRawFloat64Bits (fsharpValueToRawFloat64BitsExpr value.Expr)
    | _ -> boxRawFloat64Bits (fsharpValueToRawFloat64BitsExpr value.Expr)

and toRawFloat64Value (value: LoweredExpr) =
    rawFloat64BitsExprForShape value.Shape value.Expr

and trySinglePrintfConversion (format: string) =
    let rec findPercent index =
        if index >= format.Length then
            None
        elif format.[index] = '%' then
            if index + 1 < format.Length && format.[index + 1] = '%' then
                findPercent (index + 2)
            else
                Some index
        else
            findPercent (index + 1)
    match findPercent 0 with
    | None -> None
    | Some percentIndex ->
        let mutable specIndex = percentIndex + 1
        while specIndex < format.Length
              && (format.[specIndex] = '-'
                  || format.[specIndex] = '+'
                  || format.[specIndex] = '0'
                  || format.[specIndex] = ' '
                  || format.[specIndex] = '#'
                  || System.Char.IsDigit format.[specIndex]
                  || format.[specIndex] = '.') do
            specIndex <- specIndex + 1
        if specIndex >= format.Length then
            None
        else
            let suffixStart = specIndex + 1
            let suffix = format.Substring(suffixStart)
            if suffix.Contains("%") then
                None
            else
                Some(format.Substring(0, percentIndex), format.[specIndex], suffix)

and lowerSimpleSprintf format (value: LoweredExpr) =
    match trySinglePrintfConversion format with
    | None -> None
    | Some(prefix, spec, suffix) ->
        let formatted =
            match spec with
            | 'd'
            | 'i'
            | 'u' ->
                let raw =
                    match value.Shape with
                    | IntValue(width, sign) -> coerceIntExpr W64 value.Expr (IntValue(width, sign))
                    | _ -> taggedNumberToRawInt value
                Some(call "fsharp_int64_to_string" [raw])
            | 's' ->
                tryFSharpStringOfValue value
            | 'f'
            | 'g'
            | 'G'
            | 'A'
            | 'O'
            | 'o' ->
                tryFSharpStringOfValue value
            | _ ->
                None
        formatted
        |> Option.map (fun valueText ->
            match prefix, suffix with
            | "", "" -> valueText
            | "", _ -> sharedAbiBuiltin "str_concat" [valueText; stringLit suffix]
            | _, "" -> sharedAbiBuiltin "str_concat" [stringLit prefix; valueText]
            | _ -> sharedAbiBuiltin "str_concat" [stringLit prefix; sharedAbiBuiltin "str_concat" [valueText; stringLit suffix]])

and lowerMathRoundValue (value: LoweredExpr) =
    if useFSharpRawFloatIntrinsics() then
        { Expr = HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathRound, [toRawFloat64Value value]); Shape = RawFloat64Value }
    else
        let rounded = call "fsharp_float_round" [toFloatValue value]
        { Expr = rounded; Shape = FloatValue }

and lowerMathTruncateValue (value: LoweredExpr) =
    if useFSharpRawFloatIntrinsics() then
        { Expr = HL.FSharpOp(HL.FSharpFloatUnaryMath HL.FloatMathTrunc, [toRawFloat64Value value]); Shape = RawFloat64Value }
    else
        let rawId = freshIdent "truncate_raw"
        let truncated =
            HL.Let(
                [rawId],
                toRawFloat64Value value,
                HL.IfRawBool(
                    rawFloatCompareBool 0L (HL.Var rawId) (rawFloat64BitsLit 0.0),
                    call "fsharp_float_ceil" [toFloatValue value],
                    call "fsharp_float_floor" [toFloatValue value]))
        { Expr = truncated; Shape = FloatValue }

and lowerUnaryFloatMathValue operation (value: LoweredExpr) =
    let builtinName =
        match operation with
        | HL.FloatMathAbs -> "fsharp_float_abs"
        | HL.FloatMathSqrt -> "fsharp_float_sqrt"
        | HL.FloatMathSin -> "fsharp_float_sin"
        | HL.FloatMathCos -> "fsharp_float_cos"
        | HL.FloatMathTan -> "fsharp_float_tan"
        | HL.FloatMathAsin -> "fsharp_float_asin"
        | HL.FloatMathAcos -> "fsharp_float_acos"
        | HL.FloatMathAtan -> "fsharp_float_atan"
        | HL.FloatMathLog -> "fsharp_float_log"
        | HL.FloatMathLog2 -> "fsharp_float_log2"
        | HL.FloatMathLog10 -> "fsharp_float_log10"
        | HL.FloatMathExp -> "fsharp_float_exp"
        | HL.FloatMathCbrt -> "fsharp_float_cbrt"
        | HL.FloatMathFloor -> "fsharp_float_floor"
        | HL.FloatMathCeil -> "fsharp_float_ceil"
        | HL.FloatMathRound -> "fsharp_float_round"
        | HL.FloatMathTrunc -> "fsharp_float_trunc"
    if useFSharpRawFloatIntrinsics() then
        { Expr = HL.FSharpOp(HL.FSharpFloatUnaryMath operation, [toRawFloat64Value value]); Shape = RawFloat64Value }
    else
        { Expr = call builtinName [toFloatValue value]; Shape = FloatValue }

and lowerBinaryFloatMathValue operation (left: LoweredExpr) (right: LoweredExpr) =
    let builtinName =
        match operation with
        | HL.FloatMathPow -> "fsharp_float_pow"
        | HL.FloatMathAtan2 -> "fsharp_float_atan2"
    if useFSharpRawFloatIntrinsics() then
        { Expr = HL.FSharpOp(HL.FSharpFloatBinaryMath operation, [toRawFloat64Value left; toRawFloat64Value right]); Shape = RawFloat64Value }
    else
        { Expr = call builtinName [toFloatValue left; toFloatValue right]; Shape = FloatValue }

and adaptCallArgumentForParamShape expectedShape (value: LoweredExpr) =
    match expectedShape with
    | RawFloat64Value -> toRawFloat64Value value
    | UnknownValue when value.Shape = RawFloat64Value -> boxRawFloat64Bits value.Expr
    | FloatValue when value.Shape = RawFloat64Value -> toFloatValue value
    | FloatValue when isFloatShape value.Shape -> toFloatValue value
    | _ -> value.Expr

and fsharpFloatBinaryOpForCode floatOp =
    match floatOp with
    | 0L -> Some HL.FloatAdd
    | 1L -> Some HL.FloatSub
    | 2L -> Some HL.FloatMul
    | 3L -> Some HL.FloatDiv
    | _ -> None

and fsharpFloatCompareOpForCode floatCmp =
    match floatCmp with
    | 0L -> Some Lt
    | 1L -> Some Le
    | 2L -> Some Gt
    | 3L -> Some Ge
    | 4L -> Some Eq
    | 5L -> Some Ne
    | _ -> None

/// The float-compare CODE that denotes the same predicate as the integer compare OP.
///
/// The numeric emitters take the predicate twice, once in each encoding (`intCmp` for the
/// integer leg, `floatCmp` for the float leg), and NOTHING made them agree. A `(Lt, Le)` pair
/// type-checks, compiles, and is correct on every integer key -- but on a float key it turns
/// `minBy` from "first minimum wins" (F# semantics) into "last minimum wins". That is a silent
/// wrong answer that only shows up on a tie. Derive the pair from one predicate; never hand-pair.
and floatCompareCodeForIntCmp intCmp =
    match intCmp with
    | ICmp(_, Lt) -> 0L
    | ICmp(_, Le) -> 1L
    | ICmp(_, Gt) -> 2L
    | ICmp(_, Ge) -> 3L
    | ICmp(_, Eq) -> 4L
    | ICmp(_, Ne) -> 5L
    | _ -> failwithf "floatCompareCodeForIntCmp: not an integer comparison op: %A" intCmp

/// Refuse a predicate pair whose two encodings disagree. Callers that still pass both must pass
/// the SAME predicate: a mismatch is a miscompile, so fail loudly rather than emit a wrong answer.
and checkNumericComparePair (site: string) intCmp floatCmp =
    let expected = floatCompareCodeForIntCmp intCmp
    if expected <> floatCmp then
        failwithf
            "%s: integer/float comparison predicates disagree - intCmp=%A implies floatCmp=%d but got %d (%A). \
             A mismatched pair silently changes tie-breaking (e.g. minBy would return the LAST minimum)."
            site
            intCmp
            expected
            floatCmp
            (fsharpFloatCompareOpForCode floatCmp)

and lowerFloatIsNaNValue value =
    { Expr = HL.FSharpOp(HL.FSharpFloatPredicate HL.FloatIsNaN, [toRawFloat64Value value]); Shape = int32Shape }

and lowerFloatIsInfinityValue value =
    { Expr = HL.FSharpOp(HL.FSharpFloatPredicate HL.FloatIsInfinity, [toRawFloat64Value value]); Shape = int32Shape }

and rawFloatCompareBool floatCmp aBits bBits =
    match fsharpFloatCompareOpForCode floatCmp with
    | Some cmp -> HL.FSharpOp(HL.FSharpFloatCompare cmp, [aBits; bBits])
    | None -> intLit 0L

and integerOperationWidth (values: LoweredExpr list) =
    values
    |> List.choose (fun value -> intShapeWidth value.Shape)
    |> function
       | [] -> W64
       | widths -> List.fold widenIntWidth W32 widths

and integerOperationShape (values: LoweredExpr list) =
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

and integerOperands targetWidth (values: LoweredExpr list) =
    values
    |> List.map (fun value -> coerceIntExpr targetWidth value.Expr value.Shape)

and numericBinary intOp floatOp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when useFSharpRawFloatIntrinsics() && anyFloatShape values ->
        match fsharpFloatBinaryOpForCode floatOp with
        | Some op ->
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
                            HL.FSharpOp(HL.FSharpFloatBinary op, [HL.Var aId; HL.Var bId])))
                Shape = RawFloat64Value
            }
        | None ->
            {
                Expr =
                    fsharpValueToRawFloat64BitsExpr (
                        call "fsharp_float_arith" [intLit floatOp; toFloatValue a; toFloatValue b])
                Shape = RawFloat64Value
            }
    | [a; b] when anyFloatShape values ->
        { Expr = call "fsharp_float_arith" [intLit floatOp; toFloatValue a; toFloatValue b]; Shape = FloatValue }
    | [a; b] ->
        let shape = integerOperationShape values
        let width = intShapeWidth shape |> Option.defaultValue W64
        match integerOperands width values with
        | [left; right] ->
            { Expr = fsharpIntBinaryForShape shape intOp left right; Shape = shape }
        | operands ->
            failwithf "numericBinary expected two coerced operands, got %d" operands.Length
    | _ -> failwithf "numeric operator expected two arguments, got %d" values.Length

and integerBinaryOp intOp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] ->
        let shape = integerOperationShape values
        let width = intShapeWidth shape |> Option.defaultValue W64
        match integerOperands width values with
        | [left; right] ->
            { Expr = fsharpIntBinaryForShape shape intOp left right; Shape = shape }
        | operands ->
            failwithf "integerBinaryOp expected two coerced operands, got %d" operands.Length
    | _ -> failwithf "integer operator expected two arguments, got %d" values.Length

and integerShiftOp intOp (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [value; count] ->
        let shape =
            match value.Shape with
            | IntValue _ -> value.Shape
            | CharValue -> IntValue(W32, Unsigned)
            | _ -> IntValue(W64, Signed)
        let width = intShapeWidth shape |> Option.defaultValue W64
        {
            Expr = fsharpIntBinaryForShape shape intOp (coerceIntExpr width value.Expr value.Shape) count.Expr
            Shape = shape
        }
    | _ -> failwithf "integer shift expected two arguments, got %d" values.Length

and numericPow (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when useFSharpRawFloatIntrinsics() ->
        { Expr = HL.FSharpOp(HL.FSharpFloatBinaryMath HL.FloatMathPow, [toRawFloat64Value a; toRawFloat64Value b]); Shape = RawFloat64Value }
    | [a; b] ->
        { Expr = call "fsharp_float_pow" [toFloatValue a; toFloatValue b]; Shape = FloatValue }
    | _ -> failwithf "op_Exponentiation expected two arguments, got %d" values.Length

and compare3WayPredicate compareKind compareExpr =
    match compareKind with
    | 0L -> HL.Op(ICmp(W64, Lt), [compareExpr; intLit 0L])
    | 1L -> HL.Op(ICmp(W64, Le), [compareExpr; intLit 0L])
    | 2L -> HL.Op(ICmp(W64, Gt), [compareExpr; intLit 0L])
    | 3L -> HL.Op(ICmp(W64, Ge), [compareExpr; intLit 0L])
    | 4L -> HL.Op(ICmp(W64, Eq), [compareExpr; intLit 0L])
    | 5L -> HL.Op(ICmp(W64, Ne), [compareExpr; intLit 0L])
    | _ -> intLit 0L

and tryTupleCompare3Way (left: LoweredExpr) (right: LoweredExpr) : LoweredExpr option =
    match left.Shape, right.Shape with
    | TupleValue leftElems, TupleValue rightElems when leftElems.Length = rightElems.Length ->
        let rec compareFields index =
            if index >= leftElems.Length then
                intLit 0L
            else
                let leftField =
                    { Expr = aggregateSlotLoadExprForShape leftElems.[index] (fsharpPackedFieldGet left.Expr (int64 index))
                      Shape = leftElems.[index] }
                let rightField =
                    { Expr = aggregateSlotLoadExprForShape rightElems.[index] (fsharpPackedFieldGet right.Expr (int64 index))
                      Shape = rightElems.[index] }
                let cmp = numericCompare3Way [leftField; rightField]
                let cmpId = freshIdent "tuple_cmp"
                HL.Let(
                    [cmpId],
                    cmp.Expr,
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Ne), [HL.Var cmpId; intLit 0L]),
                        HL.Var cmpId,
                        compareFields (index + 1)))
        Some { Expr = compareFields 0; Shape = int32Shape }
    | _ ->
        None

and numericCompare intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    checkNumericComparePair "numericCompare" intCmp floatCmp
    match values with
    | [a; b] when (structuralCompareHook a b).IsSome ->
        { Expr = compare3WayPredicate floatCmp (structuralCompareHook a b).Value; Shape = int32Shape }
    | [a; b] ->
        match tryTupleCompare3Way a b with
        | Some cmp ->
            { Expr = compare3WayPredicate floatCmp cmp.Expr; Shape = int32Shape }
        | None ->
            match values with
            | [a; b] when useFSharpRawFloatIntrinsics() && anyFloatShape values ->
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
                let cmp =
                    match intCmp with
                    | ICmp(_, cmp) | ICmpU(_, cmp) -> cmp
                    | _ -> failwithf "numericCompare expected integer comparison op, got %A" intCmp
                match integerOperands width values with
                | [left; right] ->
                    { Expr = fsharpIntCompareForShape shape cmp left right; Shape = int32Shape }
                | operands ->
                    failwithf "numericCompare expected two coerced operands, got %d" operands.Length
            | _ ->
                failwithf "numeric comparison expected two arguments, got %d" values.Length
    | _ -> failwithf "numeric comparison expected two arguments, got %d" values.Length

and numericCompare3Way (values: LoweredExpr list) : LoweredExpr =
    match values with
    | [a; b] when (structuralCompareHook a b).IsSome ->
        { Expr = (structuralCompareHook a b).Value; Shape = int32Shape }
    | [a; b] ->
        match tryTupleCompare3Way a b with
        | Some cmp -> cmp
        | None ->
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

and numericMinMax intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    checkNumericComparePair "numericMinMax" intCmp floatCmp
    match values with
    | [a; b] when (structuralCompareHook a b).IsSome ->
        // `max a b` / `min a b` over a structural type: pick by the generated comparison.
        let aId = freshIdent "structural_minmax_a"
        let bId = freshIdent "structural_minmax_b"
        let aValue = { a with Expr = HL.Var aId }
        let bValue = { b with Expr = HL.Var bId }
        let cmp = (structuralCompareHook aValue bValue).Value
        { Expr =
            HL.Let(
                [aId],
                a.Expr,
                HL.Let(
                    [bId],
                    b.Expr,
                    HL.IfRawBool(compare3WayPredicate floatCmp cmp, HL.Var aId, HL.Var bId)))
          Shape = a.Shape }
    | [a; b] when useFSharpRawFloatIntrinsics() && anyFloatShape values ->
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
        { Expr = fsharpIntMinMaxForShape shape intCmp operands.[0] operands.[1]; Shape = shape }
    | _ -> failwithf "min/max expected two arguments, got %d" values.Length

and numericUnaryNeg (value: LoweredExpr) : LoweredExpr =
    match value.Shape with
    | RawFloat64Value ->
        { Expr = HL.FSharpOp(HL.FSharpFloatUnary HL.FloatNeg, [value.Expr]); Shape = RawFloat64Value }
    | FloatValue ->
        if useFSharpRawFloatIntrinsics() then
            { Expr = HL.FSharpOp(HL.FSharpFloatUnary HL.FloatNeg, [toRawFloat64Value value]); Shape = RawFloat64Value }
        else
            { Expr = call "fsharp_float_arith" [intLit 1L; HL.Lit(HL.LFloat 0.0); toFloatValue value]; Shape = FloatValue }
    | IntValue(width, _) ->
        let shape = IntValue(width, Signed)
        { Expr = HL.FSharpOp(HL.FSharpIntUnary(width, false, HL.IntNeg), [coerceIntExpr width value.Expr value.Shape]); Shape = shape }
    | _ ->
        let shape = IntValue(W64, Signed)
        { Expr = HL.FSharpOp(HL.FSharpIntUnary(W64, false, HL.IntNeg), [coerceIntExpr W64 value.Expr value.Shape]); Shape = shape }

and numericAbs (value: LoweredExpr) : LoweredExpr =
    match value.Shape with
    | RawFloat64Value
    | FloatValue ->
        lowerUnaryFloatMathValue HL.FloatMathAbs value
    | _ ->
        let shape =
            match value.Shape with
            | IntValue _ -> value.Shape
            | _ -> int64Shape
        let width = intShapeWidth shape |> Option.defaultValue W64
        {
            Expr = HL.FSharpOp(HL.FSharpIntUnary(width, false, HL.IntAbs), [coerceIntExpr width value.Expr value.Shape])
            Shape = shape
        }

and hashCodeArgExpr (value: LoweredExpr) =
    match value.Shape with
    | IntValue _
    | CharValue
    | EnumValue _ ->
        coerceIntExpr W64 value.Expr value.Shape
    | RawFloat64Value ->
        value.Expr
    | FloatValue ->
        toRawFloat64Value value
    | _ ->
        value.Expr

and lowerHashCodeCombineValue values =
    let mixed =
        values
        |> List.fold
            (fun acc value ->
                let hash = hashCodeArgExpr value
                let acc33 = HL.Op(IAdd W64, [HL.Op(IShl W64, [acc; intLit 5L]); acc])
                HL.Op(IAnd W64, [HL.Op(IXor W64, [acc33; hash]); intLit 0x7FFFFFFFL]))
            (intLit 0x345678L)
    { Expr = mixed; Shape = int32Shape }

and lowerInvalidArgValue values =
    let payload =
        match values with
        | _param :: message :: _ -> message
        | message :: _ -> message
        | [] -> { Expr = stringLit "invalid argument"; Shape = StringValue }
    let payloadExpr =
        if payload.Shape = StringValue then payload.Expr else fsharpStringOfValue payload
    { Expr = HL.Throw(0, [payloadExpr]); Shape = UnknownValue }

and numericZeroExprForShape shape =
    match shape with
    | RawFloat64Value -> rawFloat64BitsLit 0.0
    | FloatValue -> HL.Lit(HL.LFloat 0.0)
    | _ -> intLit 0L

and numericAccumulatorShape elemShape =
    match elemShape with
    | FloatValue when useFSharpRawFloatIntrinsics() -> RawFloat64Value
    | shape -> shape

and lowerIndexedCollectionSumValue (source: LoweredExpr) =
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                            HL.Seq(
                                                HL.Set(resultId, sum.Expr),
                                                HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = sum.Shape
    }

and lowerListSumValue (source: LoweredExpr) =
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
            HL.Set(itemId, listHeadValueForShape elemShape cur),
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
                                HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                HL.Var resultId)))))
        Shape = sum.Shape
    }

and lowerCollectionSumValue (source: LoweredExpr) =
    if isListShape source.Shape then
        lowerListSumValue source
    else
        lowerIndexedCollectionSumValue source

and tryLowerCollectionSumValue (source: LoweredExpr) =
    match tryLowerSeqToListConversionValue source with
    | Some _ -> Some(lowerCollectionSumValue source)
    | None -> None

and lowerArrayMinMaxValue intCmp floatCmp (source: LoweredExpr) =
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
                                        HL.rawBoolWhileLoop
                                            (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                            (HL.Seq(
                                                HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                                HL.Seq(updateResult, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))),
                                        HL.Var resultId)))))))
        Shape = elemShape
    }

and lowerListMinMaxValue intCmp floatCmp (source: LoweredExpr) =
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
            HL.Set(itemId, listHeadValueForShape elemShape cur),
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
                                    HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                    HL.Var resultId))))))
        Shape = elemShape
    }

and tryLowerCollectionMinMaxValue intCmp floatCmp (source: LoweredExpr) =
    if isFSharpArrayShape source.Shape then
        Some(lowerArrayMinMaxValue intCmp floatCmp source)
    else
        match tryLowerListToListConversionValue source with
        | Some _ -> Some(lowerListMinMaxValue intCmp floatCmp source)
        | None -> None

and numericMinMaxOrPartialWithContext context intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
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
        let shapeSummary =
            values
            |> List.map (fun value -> sprintf "%A" value.Shape)
            |> String.concat ","
        failwithf "min/max expected one or two arguments, got %d; context=%s; shapes=[%s]" values.Length context shapeSummary

and numericMinMaxOrPartial intCmp floatCmp (values: LoweredExpr list) : LoweredExpr =
    numericMinMaxOrPartialWithContext "<unknown>" intCmp floatCmp values

and tryLowerUnicodeUcdCall callee loweredArgs =
    let resolvedOperation =
        tryResolvedUnicodeUcdCall callee
    let codePointArg value =
        coerceIntExpr W64 (taggedNumberToRawInt value) value.Shape
    let oneArg builtin shape =
        match loweredArgs with
        | [codePoint] -> Some { Expr = call builtin [codePointArg codePoint]; Shape = shape }
        | _ -> failwithf "Unicode.Ucd.%s expected one argument, got %d" callee.LastName loweredArgs.Length
    let oneArgEnum enumName builtin =
        oneArg builtin (EnumValue("Unicode." + enumName))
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
        | _ -> failwithf "Unicode.Ucd.%s expected two arguments, got %d" callee.LastName loweredArgs.Length
    match resolvedOperation with
    | Some UnicodeUcdGeneralCategory -> oneArgEnum "GeneralCategory" "fsharp_ucd_general_category"
    | Some UnicodeUcdBidiClass -> oneArgEnum "BidiClass" "fsharp_ucd_bidi_class"
    | Some UnicodeUcdCanonicalCombiningClass -> oneArgInt "fsharp_ucd_canonical_combining_class"
    | Some UnicodeUcdBidiPairedBracketType -> oneArgEnum "BidiPairedBracketType" "fsharp_ucd_bidi_paired_bracket_type"
    | Some UnicodeUcdBidiPairedBracket -> oneArgInt "fsharp_ucd_bidi_paired_bracket"
    | Some UnicodeUcdBidiMirroringGlyph -> oneArgInt "fsharp_ucd_bidi_mirroring_glyph"
    | Some UnicodeUcdScript -> oneArgEnum "Script" "fsharp_ucd_script"
    | Some UnicodeUcdJoiningType -> oneArgEnum "JoiningType" "fsharp_ucd_joining_type"
    | Some UnicodeUcdJoiningGroup -> oneArgEnum "JoiningGroup" "fsharp_ucd_joining_group"
    | Some UnicodeUcdIndicSyllabicCategory -> oneArgEnum "IndicSyllabicCategory" "fsharp_ucd_indic_syllabic_category"
    | Some UnicodeUcdIndicPositionalCategory -> oneArgEnum "IndicPositionalCategory" "fsharp_ucd_indic_positional_category"
    | Some UnicodeUcdGraphemeClusterBreak -> oneArgEnum "GraphemeClusterBreak" "fsharp_ucd_grapheme_cluster_break"
    | Some UnicodeUcdWordBreak -> oneArgEnum "WordBreak" "fsharp_ucd_word_break"
    | Some UnicodeUcdSentenceBreak -> oneArgEnum "SentenceBreak" "fsharp_ucd_sentence_break"
    | Some UnicodeUcdLineBreak -> oneArgEnum "LineBreak" "fsharp_ucd_line_break"
    | Some UnicodeUcdEastAsianWidth -> oneArgEnum "EastAsianWidth" "fsharp_ucd_east_asian_width"
    | Some UnicodeUcdVerticalOrientation -> oneArgEnum "VerticalOrientation" "fsharp_ucd_vertical_orientation"
    | Some UnicodeUcdIsEmoji -> oneArgBool "fsharp_ucd_is_emoji"
    | Some UnicodeUcdIsEmojiPresentation -> oneArgBool "fsharp_ucd_is_emoji_presentation"
    | Some UnicodeUcdIsEmojiModifier -> oneArgBool "fsharp_ucd_is_emoji_modifier"
    | Some UnicodeUcdIsEmojiModifierBase -> oneArgBool "fsharp_ucd_is_emoji_modifier_base"
    | Some UnicodeUcdIsEmojiComponent -> oneArgBool "fsharp_ucd_is_emoji_component"
    | Some UnicodeUcdIsExtendedPictographic -> oneArgBool "fsharp_ucd_is_extended_pictographic"
    | Some UnicodeUcdNfcQuickCheck -> oneArgEnum "QuickCheckResult" "fsharp_ucd_nfc_quick_check"
    | Some UnicodeUcdNfdQuickCheck -> oneArgEnum "QuickCheckResult" "fsharp_ucd_nfd_quick_check"
    | Some UnicodeUcdNfkcQuickCheck -> oneArgEnum "QuickCheckResult" "fsharp_ucd_nfkc_quick_check"
    | Some UnicodeUcdNfkdQuickCheck -> oneArgEnum "QuickCheckResult" "fsharp_ucd_nfkd_quick_check"
    | Some UnicodeUcdIsAlphabetic -> oneArgBool "fsharp_ucd_is_alphabetic"
    | Some UnicodeUcdIsWhiteSpace -> oneArgBool "fsharp_ucd_is_white_space"
    | Some UnicodeUcdIsDefaultIgnorable -> oneArgBool "fsharp_ucd_is_default_ignorable"
    | Some UnicodeUcdIsGraphemeBase -> oneArgBool "fsharp_ucd_is_grapheme_base"
    | Some UnicodeUcdIsGraphemeExtend -> oneArgBool "fsharp_ucd_is_grapheme_extend"
    | Some UnicodeUcdIsBidiControl -> oneArgBool "fsharp_ucd_is_bidi_control"
    | Some UnicodeUcdIsJoinControl -> oneArgBool "fsharp_ucd_is_join_control"
    | Some UnicodeUcdIsIdStart -> oneArgBool "fsharp_ucd_is_id_start"
    | Some UnicodeUcdIsIdContinue -> oneArgBool "fsharp_ucd_is_id_continue"
    | Some UnicodeUcdIsXidStart -> oneArgBool "fsharp_ucd_is_xid_start"
    | Some UnicodeUcdIsXidContinue -> oneArgBool "fsharp_ucd_is_xid_continue"
    | Some UnicodeUcdIsMath -> oneArgBool "fsharp_ucd_is_math"
    | Some UnicodeUcdIsUppercase -> oneArgBool "fsharp_ucd_is_uppercase"
    | Some UnicodeUcdIsLowercase -> oneArgBool "fsharp_ucd_is_lowercase"
    | Some UnicodeUcdIsNoncharacter -> oneArgBool "fsharp_ucd_is_noncharacter"
    | Some UnicodeUcdIsVariationSelector -> oneArgBool "fsharp_ucd_is_variation_selector"
    | Some UnicodeUcdCanonicalDecomposition -> oneArgArray "fsharp_ucd_canonical_decomposition"
    | Some UnicodeUcdCompatibilityDecomposition -> oneArgArray "fsharp_ucd_compatibility_decomposition"
    | Some UnicodeUcdCanonicalCompose -> twoArgValueOption "fsharp_ucd_canonical_compose"
    | Some UnicodeUcdSimpleUppercase -> oneArgInt "fsharp_ucd_simple_uppercase"
    | Some UnicodeUcdSimpleLowercase -> oneArgInt "fsharp_ucd_simple_lowercase"
    | Some UnicodeUcdSimpleTitlecase -> oneArgInt "fsharp_ucd_simple_titlecase"
    | _ -> None

and stripCallableExprWrapper (expr: obj) =
    match expr with
    | :? SynExpr as synExpr ->
        match synExpr with
        | SynExpr.Paren(expr = inner)
        | SynExpr.Typed(expr = inner)
        | SynExpr.TypeApp(expr = inner) ->
            stripCallableExprWrapper inner
        | _ ->
            expr
    | _ ->
        match caseName expr with
        | "Paren"
        | "Typed" ->
            stripCallableExprWrapper (firstExprField expr)
        | "TypeApp" ->
            let _, fields = unionCaseAndFields expr
            tryField "expr" fields
            |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            |> Option.map stripCallableExprWrapper
            |> Option.defaultValue expr
        | _ ->
            expr

and isCallableDotGet (expr: obj) =
    let stripped = stripCallableExprWrapper expr
    match stripped with
    | :? SynExpr as synExpr ->
        match synExpr with
        | SynExpr.DotGet _ -> true
        | _ -> false
    | _ ->
        caseName stripped = "DotGet"

and resolvedSourceConstructorCandidateNames (callee: ResolvedFSharpCallee) =
    let primary = [ callee.CanonicalName; callee.SourceName ] |> List.distinct
    let hasBareCandidate =
        primary
        |> List.exists (fun name -> not (name.Contains(".", StringComparison.Ordinal)))
    if hasBareCandidate then
        primary @ [ callee.LastName ]
    else
        primary
    |> List.distinct

and lowerUnionProjectionCopy target (record: RecordShape) (field: FieldShape) (unionShape: UnionShape) source result =
    let sourceId = freshIdent "union_projection_source"
    let sourceValue = HL.Var sourceId
    let sourceFieldValue (caseField: FieldShape) index =
        if isCompactPrivateUnion unionShape.Name then
            tagForHiddenSlot caseField.TypeName (compactUnionField sourceValue index)
        else
            hiddenSlotGet sourceValue caseField.Slot
    let stores =
        [ yield sharedAbiBuiltin "hidden_slot_set" [
                target
                intLit (DomSchema.unionProjectionTagSlot record.Name field.Name)
                unionTagValue unionShape.Name unionShape sourceValue
            ]
          for caseShape in unionShape.Cases do
              for i, caseField in caseShape.Fields |> List.indexed do
                  yield sharedAbiBuiltin "hidden_slot_set" [
                      target
                      intLit (DomSchema.unionProjectionFieldSlot record.Name field.Name caseShape.Name i)
                      sourceFieldValue caseField i
                  ] ]
    HL.Let([sourceId], source, List.foldBack emitIgnored stores result)

and lowerPatternTagEquals value slot tag =
    HL.Op(
        ICmp(W64, Eq),
        [
            hiddenSlotGet value slot
            intLit (smi tag)
        ])

and lowerPatternAnd left right =
    fsharpBoolIf left right (intLit 0L)

and lowerPatternOr left right =
    fsharpBoolIf left (intLit 1L) right

and lowerPatternTest tests =
    match tests with
    | [] -> intLit 1L
    | first :: rest -> rest |> List.fold lowerPatternAnd first

and lowerPatternOrTest tests =
    match tests with
    | [] -> intLit 0L
    | first :: rest -> rest |> List.fold lowerPatternOr first

and lowerListSliceValue source startIndex =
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
                fsharpResizeArrayLengthRaw (HL.Var sourceId),
                HL.Let(
                    [iId],
                    intLit startIndex,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                            (HL.Seq(
                                fsharpResizeArrayPush (HL.Var resultId) (fsharpResizeArrayGetRaw (HL.Var sourceId) i),
                                HL.Set(iId, HL.Op(IAdd W64, [i; intLit 1L])))),
                        HL.Var resultId)))))

and tryPatternTupleElements (pat: ParsedPattern) =
    match pat with
    | PatTuple elems -> Some elems
    | PatAnd [inner] -> tryPatternTupleElements inner
    | _ -> None

and expandPatternTupleArgs (expectedCount: int) (args: ParsedPattern list) : ParsedPattern list =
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

and combineLoweredPatterns patterns =
    {
        Tests = patterns |> List.collect _.Tests
        Bindings = patterns |> List.collect _.Bindings
    }

and generatedParamName bindingName index =
    let clean =
        bindingName
        |> Seq.map (fun ch -> if Char.IsLetterOrDigit ch then ch else '_')
        |> Seq.toArray
        |> String
    let clean = if String.IsNullOrWhiteSpace clean then "arg" else clean
    sprintf "__fsharp_%s_arg%d" clean index

and paramNameForPattern bindingName index pat =
    match pat with
    | PatNamed name when name <> "_" -> name
    | _ -> generatedParamName bindingName index

and parseParamPattern pat =
    let cname = caseName pat
    let _, fields = unionCaseAndFields pat
    match cname with
    | "Wild"
    | "Unit" ->
        None
    | "Const" ->
        let isUnitConst =
            tryField "constant" fields
            |> Option.orElseWith (fun () -> fields |> List.tryHead |> Option.map snd)
            |> Option.exists (fun constValue -> caseName constValue = "Unit")
        if isUnitConst then
            None
        else
            let parsed = parsePattern pat
            match parsed with
            | PatWild -> None
            | _ -> Some(parsed, None)
    | "Named" ->
        tryField "ident" fields
        |> Option.map collectIdentTexts
        |> Option.bind List.tryLast
        |> Option.map (fun name -> PatNamed name, None)
    | "Paren" ->
        immediatePatternFields fields |> List.tryHead |> Option.bind parseParamPattern
    | "Typed" ->
        let typeName = tryField "targetType" fields |> Option.map typeNameOfSynType
        let child =
            tryField "pat" fields
            |> Option.orElseWith (fun () -> immediatePatternFields fields |> List.tryHead)
        child
        |> Option.bind parseParamPattern
        |> Option.map (fun (pat, _) -> pat, typeName)
    | _ ->
        let parsed = parsePattern pat
        match parsed with
        | PatWild -> None
        | _ -> Some(parsed, None)

and parseBindingHead headPat =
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
        let paramPatterns = args |> List.map fst
        let paramInfos =
            args
            |> List.mapi (fun i (pat, typeName) -> paramNameForPattern name i pat, typeName)
        name, paramInfos, paramPatterns, None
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
        let name, args, paramPatterns, childReturnType = parseBindingHead child
        name, args, paramPatterns, typeName |> Option.orElse childReturnType
    | "Named" ->
        let name =
            tryField "ident" fields
            |> Option.map collectIdentTexts
            |> Option.bind List.tryLast
            |> Option.orElseWith (fun () -> collectIdentTexts headPat |> List.tryHead)
            |> Option.defaultWith (fun () -> failwith "Binding named head had no name")
        name, [], [], None
    | _ ->
        match collectIdentTexts headPat with
        | [] -> failwith "Binding had no identifier name"
        | name :: args ->
            let paramPatterns = args |> List.map PatNamed
            name, args |> List.map (fun arg -> arg, None), paramPatterns, None

and tryParseValueBindingHead headPat =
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

and bindingHeadIsFunction headPat =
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

and parseBinding (value: obj) : Binding =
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
    let rawName, rawParamInfos, rawParamPatterns, headReturnTypeName =
        if headIsFunction then
            parseBindingHead headPat
        else
            let valueName, valueParams, valueReturnType =
                tryParseValueBindingHead headPat
                |> Option.defaultValue ("_", [], None)
            valueName, valueParams, valueParams |> List.map (fst >> PatNamed), valueReturnType
    let paramInfos, paramPatterns =
        if isMatchLambdaFunction then
            let argName = rawName + "_arg"
            rawParamInfos @ [argName, None], rawParamPatterns @ [PatNamed argName]
        else
            rawParamInfos, rawParamPatterns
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
        ParamPatterns = paramPatterns
        ReturnTypeName = returnTypeName
        HeadPat = headPat
        Body = expr
        IsMutable = isMutable
        IsFunction = isFunction
        IsMatchLambdaFunction = isMatchLambdaFunction
    }

let sourceMemberNameFromFields fields =
    [ "longDotId"; "longId"; "lid"; "id"; "memberName"; "fieldName"; "name" ]
    |> List.tryPick (fun fieldName ->
        tryField fieldName fields
        |> Option.bind (collectIdentTexts >> List.tryLast))
    |> Option.orElseWith (fun () ->
        fields
        |> List.rev
        |> List.tryPick (fun (fieldName, value) ->
            if fieldName.IndexOf("id", StringComparison.OrdinalIgnoreCase) >= 0 then
                collectIdentTexts value |> List.tryLast
            else
                None))

let rec sourceDottedPathParts expr =
    if isNull expr || isPrimitiveLike expr || not (isUnion expr) then
        None
    else
        let cached =
            sourceDottedPathPartsCache.GetValue(
                expr,
                ConditionalWeakTable<obj, StringListOptionCache>.CreateValueCallback(fun expr ->
                    { CachedTexts = computeSourceDottedPathParts expr }))
        cached.CachedTexts

and computeSourceDottedPathParts expr =
    let cname, fields = unionCaseAndFields expr
    match cname with
        | "Paren"
        | "Typed" ->
            sourceDottedPathParts (firstExprField expr)
        | "TypeApp" ->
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
            let target =
                tryField "expr" fields
                |> Option.orElseWith (fun () -> exprChildFields expr |> List.tryHead |> Option.map snd)
            let prop =
                sourceMemberNameFromFields fields
                |> Option.orElseWith (fun () -> collectIdentTexts expr |> List.tryLast)
            match target |> Option.bind sourceDottedPathParts, prop with
            | Some targetParts, Some propName -> Some(targetParts @ [propName])
            | _ ->
                collectIdentTexts expr
                |> function
                   | [] -> None
                   | names -> Some names
        | _ ->
            None


// ---------------------------------------------------------------------------------------
// HIGHER-ORDER intrinsic emitters (List.map & co).
//
// These used to be reachable only from the untyped front-end, because they took the function
// ARGUMENT as a raw syntax node plus the LowerEnv needed to lower it. They now take an
// `Applier` instead: "given the expected result shape and these already-lowered arguments,
// give me the applied result". The legacy front-end passes a closure over (env, synExpr);
// the typed front-end passes a closure over the FSharpExpr lambda (inlining it, so the
// emitted loop body is identical). That callback is the ONE seam that made these
// untyped-AST-only; nothing else in them ever needed the environment.
// ---------------------------------------------------------------------------------------
type Applier = ValueShape -> LoweredExpr list -> LoweredExpr

let rec lowerListSortByValue (apply: Applier) (source: LoweredExpr) : LoweredExpr =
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
        apply UnknownValue [({ Expr = expr; Shape = elemShape } : LoweredExpr)]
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
                            HL.rawBoolWhileLoop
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
                                                        HL.rawBoolWhileLoop
                                                            (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                                            outerBody,
                                                        lowerArrayToListValue { Expr = arrayValue; Shape = arrayShape }))))))))))
        Shape = ListValue elemShape
    }

and lowerStringFilterValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "string_filter_source"
    let lenId = freshIdent "string_filter_len"
    let indexId = freshIdent "string_filter_index"
    let outId = freshIdent "string_filter_out"
    let charId = freshIdent "string_filter_char"
    let sourceValue = HL.Var sourceId
    let index = HL.Var indexId
    let charCode = HL.Var charId
    let charValue = { Expr = charCode; Shape = CharValue }
    let applied = apply UnknownValue [charValue]
    {
        Expr =
            HL.Let(
                [sourceId],
                source.Expr,
                HL.Let(
                    [lenId],
                    lowerLengthValue { source with Expr = sourceValue; Shape = StringValue },
                    HL.Let(
                        [indexId],
                        intLit 0L,
                        HL.Let(
                            [outId],
                            stringLit "",
                            HL.Let(
                                [charId],
                                intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(charId, lowerStringCharCodeAtValue sourceValue index),
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    applied.Expr,
                                                    HL.Set(outId, sharedAbiBuiltin "str_concat" [HL.Var outId; sharedAbiBuiltin "str_fromCharCode" [dwTaggedInt charCode]]),
                                                    intLit 0L),
                                                HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L]))))),
                                    HL.Var outId))))))
        Shape = StringValue
    }

and lowerOptionBindValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "option_bind_source"
    let elemShape = optionElementShape source.Shape
    let item =
        {
            Expr = aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue (HL.Var sourceId))
            Shape = elemShape
        }
    let applied = apply UnknownValue [item]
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

and lowerOptionMapValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "option_map_source"
    let mappedId = freshIdent "option_map_value"
    let elemShape = optionElementShape source.Shape
    let item =
        {
            Expr = aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue (HL.Var sourceId))
            Shape = elemShape
        }
    let mapped = apply UnknownValue [item]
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

and lowerListMapValueWithResultShape (apply: Applier) resultElemShape (source: LoweredExpr) =
    let sourceId = freshIdent "list_map_source"
    let curId = freshIdent "list_map_cur"
    let resultId = freshIdent "list_map_result"
    let itemId = freshIdent "list_map_item"
    let mappedId = freshIdent "list_map_mapped"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = apply resultElemShape [item]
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
                            HL.rawBoolWhileLoop
                                (listIsConsRaw cur)
                                (HL.Let(
                                    [itemId],
                                    listHeadValueForShape (arrayElementShape source.Shape) cur,
                                    HL.Let(
                                        [mappedId],
                                        mapped.Expr,
                                        HL.Seq(
                                            HL.Set(resultId, listConsWithHeadShape (HL.Var mappedId) (HL.Var resultId) mapped.Shape),
                                            HL.Set(curId, listTailUnchecked cur))))),
                            lowerListRevValueWithShape mapped.Shape (HL.Var resultId)))))
        Shape = ListValue mapped.Shape
    }

// (`source` was inferred from its call sites inside Program.fs's one big rec chain; out here the
// chain no longer contains them, and a bare `.Shape` would bind to the last-declared type that has
// one. Annotated, as every other emitter in this family already is.)
and lowerMapMapValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "map_map_source"
    let curId = freshIdent "map_map_cur"
    let resultId = freshIdent "map_map_result"
    let itemId = freshIdent "map_map_item"
    let mappedId = freshIdent "map_map_mapped"
    let cur = HL.Var curId
    let item = HL.Var itemId
    let keyShape, valueShape = mapKeyValueShapes source.Shape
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
    let mapped = apply UnknownValue [key; value]
    let mappedValue = { Expr = HL.Var mappedId; Shape = mapped.Shape }
    let entryShape = TupleValue [keyShape; mapped.Shape]
    let entry =
        fsharpTupleNewWithMask
            [aggregateSlotExpr key; aggregateSlotExpr mappedValue]
            [aggregateSlotIsGcRoot keyShape; aggregateSlotIsGcRoot mapped.Shape]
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
                            HL.rawBoolWhileLoop
                                (listIsConsRaw cur)
                                (HL.Let(
                                    [itemId],
                                    listHeadUnchecked cur,
                                    HL.Let(
                                        [mappedId],
                                        mapped.Expr,
                                        HL.Seq(
                                            HL.Set(resultId, listConsWithHeadShape entry (HL.Var resultId) entryShape),
                                            HL.Set(curId, listTailUnchecked cur))))),
                            lowerListRevValueWithShape entryShape (HL.Var resultId)))))
        Shape = TypedMapValue(keyShape, mapped.Shape)
    }

and lowerListMapiValueWithResultShape (apply: Applier) resultElemShape (source: LoweredExpr) =
    let sourceId = freshIdent "list_mapi_source"
    let curId = freshIdent "list_mapi_cur"
    let indexId = freshIdent "list_mapi_index"
    let resultId = freshIdent "list_mapi_result"
    let itemId = freshIdent "list_mapi_item"
    let mappedId = freshIdent "list_mapi_mapped"
    let cur = HL.Var curId
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = apply resultElemShape [index; item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadValueForShape (arrayElementShape source.Shape) cur,
            HL.Let(
                [mappedId],
                mapped.Expr,
                HL.Seq(
                    HL.Set(resultId, listConsWithHeadShape (HL.Var mappedId) (HL.Var resultId) mapped.Shape),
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
                                HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                lowerListRevValueWithShape mapped.Shape (HL.Var resultId))))))
        Shape = ListValue mapped.Shape
    }

and lowerListMap2Value (apply: Applier) (left: LoweredExpr) (right: LoweredExpr) =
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
    let mapped = apply UnknownValue [leftItem; rightItem]
    let loopCond =
        HL.Op(IAnd W64, [listIsConsRaw leftCur; listIsConsRaw rightCur])
    let loopBody =
        HL.Let(
            [leftItemId],
            listHeadValueForShape (arrayElementShape left.Shape) leftCur,
            HL.Let(
                [rightItemId],
                listHeadValueForShape (arrayElementShape right.Shape) rightCur,
                HL.Let(
                    [mappedId],
                    mapped.Expr,
                    HL.Seq(
                        HL.Set(resultId, listConsWithHeadShape (HL.Var mappedId) (HL.Var resultId) mapped.Shape),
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
                                    HL.rawBoolWhileLoop loopCond loopBody,
                                    lowerListRevValueWithShape mapped.Shape (HL.Var resultId)))))))
        Shape = ListValue mapped.Shape
    }

and lowerCollectionIterValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_iter_source"
    let curId = freshIdent "list_iter_cur"
    let itemId = freshIdent "list_iter_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadValueForShape (arrayElementShape source.Shape) cur,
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
                        HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                        intLit 0L)))
        Shape = int32Shape
    }

and lowerCollectionIteriValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_iteri_source"
    let curId = freshIdent "list_iteri_cur"
    let indexId = freshIdent "list_iteri_index"
    let itemId = freshIdent "list_iteri_item"
    let cur = HL.Var curId
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [index; item]
    let loopBody =
        HL.Let(
            [itemId],
            listHeadValueForShape (arrayElementShape source.Shape) cur,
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
                            HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                            intLit 0L))))
        Shape = int32Shape
    }

and lowerListCollectValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_collect_source"
    let outerCurId = freshIdent "list_collect_outer"
    let innerCurId = freshIdent "list_collect_inner"
    let resultId = freshIdent "list_collect_result"
    let itemId = freshIdent "list_collect_item"
    let mappedId = freshIdent "list_collect_mapped"
    let outerCur = HL.Var outerCurId
    let innerCur = HL.Var innerCurId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let mapped = apply UnknownValue [item]
    let innerLoop =
        HL.rawBoolWhileLoop
            (listIsConsRaw innerCur)
            (HL.Seq(
                HL.Set(resultId, listConsSlotBitsWithHeadShape (listHeadSlotForShape (arrayElementShape mapped.Shape) innerCur) (HL.Var resultId) (arrayElementShape mapped.Shape)),
                HL.Set(innerCurId, listTailUnchecked innerCur)))
    let loopBody =
        HL.Let(
            [itemId],
            listHeadValueForShape (arrayElementShape source.Shape) outerCur,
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
                            HL.rawBoolWhileLoop (listIsConsRaw outerCur) loopBody,
                            lowerListRevValueWithShape (arrayElementShape mapped.Shape) (HL.Var resultId)))))
        Shape = ListValue(arrayElementShape mapped.Shape)
    }

and lowerListCountByValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_countby_source"
    let curId = freshIdent "list_countby_cur"
    let resultId = freshIdent "list_countby_result"
    let itemId = freshIdent "list_countby_item"
    let keyId = freshIdent "list_countby_key"
    let scanId = freshIdent "list_countby_scan"
    let prefixId = freshIdent "list_countby_prefix_rev"
    let foundId = freshIdent "list_countby_found"
    let rebuiltId = freshIdent "list_countby_rebuilt"
    let pairId = freshIdent "list_countby_pair"
    let updatedPairId = freshIdent "list_countby_updated_pair"
    let cur = HL.Var curId
    let scan = HL.Var scanId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let key = apply UnknownValue [item]
    let keyShape = key.Shape
    let countShape = int32Shape
    let entryShape = TupleValue [keyShape; countShape]
    let keyValue = { Expr = HL.Var keyId; Shape = keyShape }
    let pair = HL.Var pairId
    let pairKey =
        {
            Expr = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGet pair 0L)
            Shape = keyShape
        }
    let pairCount =
        aggregateSlotLoadExprForShape countShape (fsharpPackedFieldGet pair 1L)
    let updatedPair =
        fsharpTupleNewWithMask
            [aggregateSlotExpr keyValue; aggregateSlotExprForShape countShape (HL.Op(IAdd W64, [pairCount; intLit 1L]))]
            [aggregateSlotIsGcRoot keyShape; false]
    let newPair =
        fsharpTupleNewWithMask
            [aggregateSlotExpr keyValue; aggregateSlotExprForShape countShape (intLit 1L)]
            [aggregateSlotIsGcRoot keyShape; false]
    let rebuiltWithUpdated =
        let prefix = { Expr = lowerListRevValueWithShape entryShape (HL.Var prefixId); Shape = ListValue entryShape }
        let suffix =
            {
                Expr = listConsWithHeadShape (HL.Var updatedPairId) (listTailUnchecked scan) entryShape
                Shape = ListValue entryShape
            }
        (lowerListAppendValues prefix suffix).Expr
    let appendNew =
        let result = { Expr = HL.Var resultId; Shape = ListValue entryShape }
        let singleton = { Expr = listConsWithHeadShape newPair listNilValue entryShape; Shape = ListValue entryShape }
        (lowerListAppendValues result singleton).Expr
    let innerLoop =
        HL.rawBoolWhileLoop
            (HL.Op(IAnd W64, [listIsConsRaw scan; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
            (HL.Seq(
                HL.Set(pairId, listHeadUnchecked scan),
                HL.IfRawBool(
                    eqExpr pairKey keyValue,
                    HL.Let(
                        [updatedPairId],
                        updatedPair,
                        HL.Seq(
                            HL.Set(rebuiltId, rebuiltWithUpdated),
                            HL.Set(foundId, intLit 1L))),
                    HL.Seq(
                        HL.Set(prefixId, listConsWithHeadShape pair (HL.Var prefixId) entryShape),
                        HL.Set(scanId, listTailUnchecked scan)))))
    let afterInner =
        HL.Seq(
            HL.Set(resultId, HL.IfRawBool(HL.Var foundId, HL.Var rebuiltId, appendNew)),
            HL.Set(curId, listTailUnchecked cur))
    let outerLoopBody =
        HL.Seq(
            HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
            HL.Let(
                [keyId],
                key.Expr,
                HL.Let(
                    [scanId],
                    HL.Var resultId,
                    HL.Let(
                        [prefixId],
                        listNilValue,
                        HL.Let(
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [rebuiltId],
                                HL.Var resultId,
                                HL.Let(
                                    [pairId],
                                    intLit 0L,
                                    HL.Seq(innerLoop, afterInner))))))))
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
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop (listIsConsRaw cur) outerLoopBody,
                                HL.Var resultId)))))
        Shape = ListValue entryShape
    }

and lowerArrayFilterValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "array_filter_source"
    let resultId = freshIdent "array_filter_result"
    let lenId = freshIdent "array_filter_len"
    let iId = freshIdent "array_filter_i"
    let itemId = freshIdent "array_filter_item"
    let i = HL.Var iId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
    let loopBody =
        HL.Let(
            [itemId],
            arrayGetForShape source.Shape (HL.Var sourceId) i,
            HL.Seq(
                HL.IfRawBool(applied.Expr, resizeArrayPushValue item.Shape (HL.Var resultId) (HL.Var itemId), intLit 0L),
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
                                HL.rawBoolWhileLoop (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId])) loopBody,
                                lowerArrayCopyValue { Expr = HL.Var resultId; Shape = ResizeArrayValue item.Shape })))))
        Shape = ArrayValue item.Shape
    }

and lowerArrayFilterToListValue (apply: Applier) (source: LoweredExpr) chooseMode =
    let sourceId = freshIdent "array_list_filter_source"
    let resultId = freshIdent "array_list_filter_result"
    let lenId = freshIdent "array_list_filter_len"
    let iId = freshIdent "array_list_filter_i"
    let itemId = freshIdent "array_list_filter_item"
    let chosenId = freshIdent "array_list_filter_chosen"
    let i = HL.Var iId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
            HL.IfRawBool(applied.Expr, HL.Set(resultId, listConsWithHeadShape (HL.Var itemId) (HL.Var resultId) resultElemShape), intLit 0L)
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
                                HL.rawBoolWhileLoop (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId])) loopBody,
                                lowerListRevValueWithShape resultElemShape (HL.Var resultId))))))
        Shape = ListValue resultElemShape
    }

and lowerListFilterValue (apply: Applier) (source: LoweredExpr) chooseMode =
    let sourceId = freshIdent "list_filter_source"
    let curId = freshIdent "list_filter_cur"
    let resultId = freshIdent "list_filter_result"
    let itemId = freshIdent "list_filter_item"
    let chosenId = freshIdent "list_filter_chosen"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
            HL.IfRawBool(applied.Expr, HL.Set(resultId, listConsWithHeadShape (HL.Var itemId) (HL.Var resultId) resultElemShape), intLit 0L)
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
                            HL.rawBoolWhileLoop
                                (listIsConsRaw cur)
                                (HL.Let(
                                    [itemId],
                                    listHeadValueForShape (arrayElementShape source.Shape) cur,
                                    HL.Seq(
                                        keepExpr,
                                        HL.Set(curId, listTailUnchecked cur)))),
                            lowerListRevValueWithShape resultElemShape (HL.Var resultId)))))
        Shape = ListValue resultElemShape
    }

and lowerListPartitionValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_partition_source"
    let curId = freshIdent "list_partition_cur"
    let trueId = freshIdent "list_partition_true"
    let falseId = freshIdent "list_partition_false"
    let itemId = freshIdent "list_partition_item"
    let cur = HL.Var curId
    let itemShape = arrayElementShape source.Shape
    let item = { Expr = HL.Var itemId; Shape = itemShape }
    let applied = apply UnknownValue [item]
    let push targetId =
        HL.Set(targetId, listConsWithHeadShape (HL.Var itemId) (HL.Var targetId) itemShape)
    {
        Expr =
            HL.Let(
                [sourceId],
                lowerToListValue source,
                HL.Let(
                    [curId],
                    HL.Var sourceId,
                    HL.Let(
                        [trueId],
                        listNilValue,
                        HL.Let(
                            [falseId],
                            listNilValue,
                            HL.Let(
                                [itemId],
                                intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (listIsConsRaw cur)
                                        (HL.Seq(
                                            HL.Set(itemId, listHeadValueForShape itemShape cur),
                                            HL.Seq(
                                                HL.IfRawBool(applied.Expr, push trueId, push falseId),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    fsharpTupleNewWithMask
                                        [lowerListRevValueWithShape itemShape (HL.Var trueId); lowerListRevValueWithShape itemShape (HL.Var falseId)]
                                        [true; true]))))))
        Shape = TupleValue [ListValue itemShape; ListValue itemShape]
    }

and lowerListPredicateFoldValue (apply: Applier) (source: LoweredExpr) wantExists =
    let sourceId = freshIdent "list_pred_source"
    let curId = freshIdent "list_pred_cur"
    let resultId = freshIdent "list_pred_result"
    let itemId = freshIdent "list_pred_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
                                HL.rawBoolWhileLoop
                                    loopCond
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                        HL.Seq(
                                            updateResult,
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var resultId)))))
        Shape = int32Shape
    }

and lowerCollectionFoldValue (apply: Applier) (state: LoweredExpr) (source: LoweredExpr) =
    let sourceId = freshIdent "list_fold_source"
    let curId = freshIdent "list_fold_cur"
    let accId = freshIdent "list_fold_acc"
    let itemId = freshIdent "list_fold_item"
    let cur = HL.Var curId
    let acc = { Expr = HL.Var accId; Shape = state.Shape }
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [acc; item]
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
                                HL.rawBoolWhileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                        HL.Seq(
                                            HL.Set(accId, applied.Expr),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var accId)))))
        Shape = resultShape
    }

and lowerMapFoldValue (apply: Applier) (state: LoweredExpr) (source: LoweredExpr) =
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
    let applied = apply UnknownValue [acc; key; value]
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
                                HL.rawBoolWhileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadUnchecked cur),
                                        HL.Seq(
                                            HL.Set(accId, applied.Expr),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var accId)))))
        Shape = resultShape
    }

and lowerListFindValue (apply: Applier) (source: LoweredExpr) tryFind =
    let sourceId = freshIdent "list_find_source"
    let curId = freshIdent "list_find_cur"
    let foundId = freshIdent "list_find_found"
    let resultId = freshIdent "list_find_result"
    let itemId = freshIdent "list_find_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                            HL.Seq(
                                                HL.IfRawBool(
                                                    applied.Expr,
                                                    HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, resultValue)),
                                                    intLit 0L),
                                                HL.Set(curId, listTailUnchecked cur)))),
                                    HL.Var resultId))))))
        Shape = if tryFind then OptionValue item.Shape else item.Shape
    }

and lowerListTryFindBackValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_tryfindback_source"
    let curId = freshIdent "list_tryfindback_cur"
    let resultId = freshIdent "list_tryfindback_result"
    let itemId = freshIdent "list_tryfindback_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
                        lowerOptionNone (),
                        HL.Let(
                            [itemId],
                            intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (listIsConsRaw cur)
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                        HL.Seq(
                                            HL.IfRawBool(
                                                applied.Expr,
                                                HL.Set(resultId, lowerOptionSomeValue item),
                                                intLit 0L),
                                            HL.Set(curId, listTailUnchecked cur)))),
                                HL.Var resultId)))))
        Shape = OptionValue item.Shape
    }

and lowerListTryFindIndexValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_tryfindindex_source"
    let curId = freshIdent "list_tryfindindex_cur"
    let indexId = freshIdent "list_tryfindindex_index"
    let foundId = freshIdent "list_tryfindindex_found"
    let resultId = freshIdent "list_tryfindindex_result"
    let itemId = freshIdent "list_tryfindindex_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
    let indexValue = { Expr = HL.Var indexId; Shape = int32Shape }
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
                            [foundId],
                            intLit 0L,
                            HL.Let(
                                [resultId],
                                lowerOptionNone (),
                                HL.Let(
                                    [itemId],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.rawBoolWhileLoop
                                            (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                            (HL.Seq(
                                                HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                                HL.Seq(
                                                    HL.IfRawBool(
                                                        applied.Expr,
                                                        HL.Seq(HL.Set(foundId, intLit 1L), HL.Set(resultId, lowerOptionSomeValue indexValue)),
                                                        intLit 0L),
                                                    HL.Seq(
                                                        HL.Set(curId, listTailUnchecked cur),
                                                        HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L])))))),
                                        HL.Var resultId)))))))
        Shape = OptionValue int32Shape
    }

and lowerListTryPickValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_trypick_source"
    let curId = freshIdent "list_trypick_cur"
    let foundId = freshIdent "list_trypick_found"
    let resultId = freshIdent "list_trypick_result"
    let itemId = freshIdent "list_trypick_item"
    let pickedId = freshIdent "list_trypick_picked"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let picked = apply UnknownValue [item]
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Op(ICmp(W64, Eq), [HL.Var foundId; intLit 0L])]))
                                        (HL.Seq(
                                            HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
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

and lowerListSkipWhileValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_skip_source"
    let curId = freshIdent "list_skip_cur"
    let skippingId = freshIdent "list_skip_skipping"
    let itemId = freshIdent "list_skip_item"
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = arrayElementShape source.Shape }
    let applied = apply UnknownValue [item]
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
                                HL.rawBoolWhileLoop
                                    (HL.Op(IAnd W64, [listIsConsRaw cur; HL.Var skippingId]))
                                    (HL.Seq(
                                        HL.Set(itemId, listHeadValueForShape (arrayElementShape source.Shape) cur),
                                        HL.IfRawBool(
                                            applied.Expr,
                                            HL.Set(curId, listTailUnchecked cur),
                                            HL.Set(skippingId, intLit 0L)))),
                                HL.Var curId)))))
        Shape = ListValue item.Shape
    }

and lowerDictionaryGetOrAddValue (apply: Applier) keyShape valueShape dictExpr (key: LoweredExpr) =
    let dictId = freshIdent "dict_get_or_add_source"
    let keyId = freshIdent "dict_get_or_add_key"
    let foundId = freshIdent "dict_get_or_add_found"
    let valueId = freshIdent "dict_get_or_add_value"
    let keyValue = { key with Expr = HL.Var keyId }
    let found = lowerDictionaryTryGetValue keyShape valueShape (HL.Var dictId) keyValue
    let computed = apply UnknownValue [keyValue]
    let existingValue =
        aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGet (HL.Var foundId) 1L)
    let computedValue = { computed with Expr = HL.Var valueId }
    let addAndReturn =
        HL.Let(
            [valueId],
            computed.Expr,
            emitIgnored
                (lowerDictionarySetValue keyShape valueShape (HL.Var dictId) keyValue computedValue)
                (HL.Var valueId))
    {
        Expr =
            HL.Let(
                [dictId],
                dictExpr,
                HL.Let(
                    [keyId],
                    key.Expr,
                    HL.Let(
                        [foundId],
                        found.Expr,
                        HL.IfRawBool(
                            fsharpPackedFieldGet (HL.Var foundId) 0L,
                            existingValue,
                            addAndReturn))))
        Shape = valueShape
    }

and lowerArrayInitValue (apply: Applier) elemShape length =
    let len = length.Expr
    let lenId = freshIdent "array_init_len"
    let resultId = freshIdent "array_init_result"
    let indexId = freshIdent "array_init_i"
    let valueId = freshIdent "array_init_value"
    let index = { Expr = HL.Var indexId; Shape = int32Shape }
    let value = apply UnknownValue [index]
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
                                HL.rawBoolWhileLoop
                                    (HL.Op(ICmp(W64, Lt), [HL.Var indexId; HL.Var lenId]))
                                    (HL.Seq(
                                        HL.Set(valueId, value.Expr),
                                        HL.Seq(
                                            fsharpArraySetRawForShape resultElemShape (HL.Var resultId) (HL.Var indexId) (HL.Var valueId),
                                            HL.Set(indexId, HL.Op(IAdd W64, [HL.Var indexId; intLit 1L]))))),
                                HL.Var resultId)))))
        Shape = ArrayValue resultElemShape
    }

and lowerArrayMapValueWithResultShape (apply: Applier) resultElemShape (source: LoweredExpr) =
    let sourceId = freshIdent "array_map_source"
    let lenId = freshIdent "array_map_len"
    let resultId = freshIdent "array_map_result"
    let indexId = freshIdent "array_map_i"
    let valueId = freshIdent "array_map_value"
    let i = HL.Var indexId
    let item = { Expr = arrayGetForShape source.Shape (HL.Var sourceId) i; Shape = arrayElementShape source.Shape }
    let mapped = apply resultElemShape [item]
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(valueId, mapped.Expr),
                                            HL.Seq(
                                                fsharpArraySetRawForShape mapped.Shape (HL.Var resultId) i (HL.Var valueId),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = ArrayValue mapped.Shape
    }

and lowerArrayMapiValueWithResultShape (apply: Applier) resultElemShape (source: LoweredExpr) =
    let sourceId = freshIdent "array_mapi_source"
    let lenId = freshIdent "array_mapi_len"
    let resultId = freshIdent "array_mapi_result"
    let indexId = freshIdent "array_mapi_i"
    let valueId = freshIdent "array_mapi_value"
    let i = HL.Var indexId
    let index = { Expr = i; Shape = int32Shape }
    let item = { Expr = arrayGetForShape source.Shape (HL.Var sourceId) i; Shape = arrayElementShape source.Shape }
    let mapped = apply resultElemShape [index; item]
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
                                    HL.rawBoolWhileLoop
                                        (HL.Op(ICmp(W64, Lt), [i; HL.Var lenId]))
                                        (HL.Seq(
                                            HL.Set(valueId, mapped.Expr),
                                            HL.Seq(
                                                fsharpArraySetRawForShape mapped.Shape (HL.Var resultId) i (HL.Var valueId),
                                                HL.Set(indexId, HL.Op(IAdd W64, [i; intLit 1L]))))),
                                    HL.Var resultId))))))
        Shape = ArrayValue mapped.Shape
    }

and lowerIndexedCollectionSumByValue (apply: Applier) (source: LoweredExpr) =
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
    let selected = apply UnknownValue [item]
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
                                        HL.rawBoolWhileLoop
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

and lowerListSumByValue (apply: Applier) (source: LoweredExpr) =
    let sourceId = freshIdent "list_sumby_source"
    let curId = freshIdent "list_sumby_cur"
    let resultId = freshIdent "list_sumby_result"
    let itemId = freshIdent "list_sumby_item"
    let valueId = freshIdent "list_sumby_value"
    let elemShape = arrayElementShape source.Shape
    let cur = HL.Var curId
    let item = { Expr = HL.Var itemId; Shape = elemShape }
    let selected = apply UnknownValue [item]
    let resultShape = numericAccumulatorShape selected.Shape
    let current = { Expr = HL.Var resultId; Shape = resultShape }
    let selectedValue = { Expr = HL.Var valueId; Shape = selected.Shape }
    let sum = numericBinary (IAdd W64) 0L [current; selectedValue]
    let loopBody =
        HL.Seq(
            HL.Set(itemId, listHeadValueForShape elemShape cur),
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
                                    HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                    HL.Var resultId))))))
        Shape = sum.Shape
    }

and lowerIndexedCollectionMinMaxByValue (apply: Applier) intCmp floatCmp (source: LoweredExpr) =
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
    let key = apply UnknownValue [item]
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
                                                HL.rawBoolWhileLoop
                                                    (HL.Op(ICmp(W64, Lt), [index; HL.Var lenId]))
                                                    (HL.Seq(
                                                        HL.Set(itemId, arrayGetForShape source.Shape sourceValue index),
                                                        HL.Seq(
                                                            HL.Set(keyId, key.Expr),
                                                            HL.Seq(updateResult, HL.Set(indexId, HL.Op(IAdd W64, [index; intLit 1L])))))),
                                                HL.Var resultId)))))))))
        Shape = elemShape
    }

and lowerListMinMaxByValue (apply: Applier) intCmp floatCmp (source: LoweredExpr) =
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
    let key = apply UnknownValue [item]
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
            HL.Set(itemId, listHeadValueForShape elemShape cur),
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
                                            HL.rawBoolWhileLoop (listIsConsRaw cur) loopBody,
                                            HL.Var resultId))))))))
        Shape = elemShape
    }


/// Char.ToUpper / Char.ToLower (and their Invariant forms): ASCII-range case folding.
/// Lifted out of the legacy front-end's local helpers so that both front-ends emit exactly the
/// same thing rather than each keeping a copy.
let lowerResolvedFSharpCharCaseConversionValue operation (value: LoweredExpr) : LoweredExpr =
    let raw = coerceIntExpr W64 value.Expr value.Shape
    let asciiRange low high =
        HL.Op(IAnd W64, [HL.Op(ICmp(W64, Ge), [raw; intLit low]); HL.Op(ICmp(W64, Le), [raw; intLit high])])
    let expr =
        match operation with
        | FSharpCharToUpper
        | FSharpCharToUpperInvariant -> HL.IfRawBool(asciiRange 97L 122L, HL.Op(ISub W64, [raw; intLit 32L]), raw)
        | FSharpCharToLower
        | FSharpCharToLowerInvariant -> HL.IfRawBool(asciiRange 65L 90L, HL.Op(IAdd W64, [raw; intLit 32L]), raw)
    { Expr = expr; Shape = CharValue }

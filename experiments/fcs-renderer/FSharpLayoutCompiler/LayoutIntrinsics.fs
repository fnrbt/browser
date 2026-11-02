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

// IntSign and ValueShape now live in LayoutShapes.fs (moved verbatim) so that the
// typed front-end, which is compiled before this file, can produce the same shapes.

let rec flattenCurriedFunctionShape =
    function
    | FunctionValue(paramShapes, returnShape) ->
        let tailParamShapes, finalReturnShape = flattenCurriedFunctionShape returnShape
        paramShapes @ tailParamShapes, finalReturnShape
    | shape ->
        [], shape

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

let unionFieldsCache =
    System.Collections.Generic.Dictionary<obj, UnionFieldCache>(System.Collections.Generic.ReferenceEqualityComparer.Instance)

let listItemsCache = ConditionalWeakTable<obj, ObjListCache>()

let childrenCache = ConditionalWeakTable<obj, ObjListCache>()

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

let caseName value =
    match unionFieldsCache.TryGetValue value with
    | true, cached -> cached.CaseName
    | false, _ ->
        if isUnion value then
            unionCaseAndFields value |> fst
        else
            value.GetType().Name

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

let optionValue value =
    match tryAsOption value with
    | Some null -> None
    | Some v -> Some v
    | None -> None

let simpleTypeName (typeName: string) =
    let dot = typeName.LastIndexOf('.')
    if dot >= 0 && dot + 1 < typeName.Length then
        typeName.Substring(dot + 1)
    else
        typeName

let sourceIntegerTypes =
    set [
        "sbyte"; "byte"; "int16"; "uint16"
        "int"; "int32"; "uint"; "uint32"
        "int64"; "uint64"; "nativeint"; "unativeint"
    ]

let sourceUnsignedIntegerTypes =
    set ["byte"; "uint16"; "uint"; "uint32"; "uint64"; "unativeint"]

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

let isUnitType typeName =
    typeName = "unit"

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

let rawFloat64BitsExprForShape shape expr =
    LayoutEmit.rawFloat64BitsExprForShape shape expr

let aggregateSlotExprForShape shape expr =
    LayoutEmit.aggregateSlotExprForShape shape expr

let aggregateSlotExpr (value: LoweredExpr) =
    aggregateSlotExprForShape value.Shape value.Expr

let aggregateSlotLoadExprForShape shape expr =
    LayoutEmit.aggregateSlotLoadExprForShape shape expr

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

let emitIgnored value body =
    HL.Let([freshIdent "ignore"], value, body)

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

type FSharpStringModuleOperation =
    | FSharpStringConcat
    | FSharpStringFilter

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

let rec array2DDataExpr elemShape arrayExpr =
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

and privateOptionSomeTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 1L)])

and privateOptionNoneTest value =
    if useFSharpPrivateUnionCaseTests() && useFSharpImmediateNullaryUnions() then
        HL.Op(ICmp(W64, Eq), [value; intLit (smi 0L)])
    else
        HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 0L)])

and privateResultOkTest value =
    HL.Op(ICmp(W64, Eq), [compactUnionTag value; intLit (smi 0L)])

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

and listNilValue =
    LayoutEmit.listNilValue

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

and listIsEmptyRaw listValue =
    LayoutEmit.listIsEmptyRaw listValue

and listIsConsRaw listValue =
    LayoutEmit.listIsConsRaw listValue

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

and isFloatShape =
    function
    | FloatValue
    | RawFloat64Value -> true
    | _ -> false

and anyFloatShape (values: LoweredExpr list) =
    values |> List.exists (fun value -> isFloatShape value.Shape)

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

let rec lowerStringFilterValue (apply: Applier) (source: LoweredExpr) =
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

/// T3: typed lowering skeleton. FSharpExpr (the FCS TYPED tree) -> HighLang.
///
/// The point of this file is `shapeOfFSharpType`: every expression node carries a real
/// `FSharpExpr.Type`, so shapes are READ off the checker instead of being inferred by the
/// legacy 43-case fixpoint (Program.fs `inferExprShape`, ~996 lines, iteration limit 4).
///
/// Gated behind JS_FSHARP_TYPED_FRONTEND=1. With the flag unset nothing in here runs and
/// the legacy front-end is byte-for-byte unchanged.
///
/// Scope (T3): correctness only, perf may regress. Calls go through the generic
/// HL.FSharpCall path; symbol-keyed intrinsics are T4. Anything not handled raises
/// `failwithf "typed-lower: unsupported ..."` - there are NO silent fallbacks, because a
/// silent fallback is exactly the bug factory this migration exists to kill.
module FSharpLayoutCompiler.TypedLower

open System
open System.Collections.Generic
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open Js.IR
open Js.IR.Types
open FSharpLayoutCompiler.LayoutShapes
open FSharpLayoutCompiler.LayoutEmit

module HL = Js.IR.HighLang

// ---------------------------------------------------------------------------
// Flag
// ---------------------------------------------------------------------------

let isEnabled () =
    match Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_FRONTEND" with
    | "1" | "true" | "TRUE" | "True" -> true
    | _ -> false

/// The source paths of the corpus currently being compiled. Recorded by the legacy
/// parse entry point so the typed front-end can re-run the checker over the same inputs.
let mutable private sourcePaths: string list = []

let setSourcePaths (paths: string list) = sourcePaths <- paths
let getSourcePaths () = sourcePaths

// ---------------------------------------------------------------------------
// shapeOfFSharpType : FSharpType -> ValueShape
//
// This single function replaces the legacy shape-inference layer. Element types are
// EXACT everywhere: 'a list -> ListValue elem, 'a[] -> ArrayValue elem,
// Map<k,v> -> TypedMapValue(k,v) (never the untyped MapValue).
// ---------------------------------------------------------------------------

/// bool and unit both lower to a 32-bit int, matching the legacy lattice
/// (Program.fs: `isBoolType || isUnitType -> int32Shape`).
let private int32Shape = IntValue(W32, Signed)

let private intShapeOf (fullName: string) =
    match fullName with
    | "System.SByte" -> Some(IntValue(W8, Signed))
    | "System.Byte" -> Some(IntValue(W8, Unsigned))
    | "System.Int16" -> Some(IntValue(W16, Signed))
    | "System.UInt16" -> Some(IntValue(W16, Unsigned))
    | "System.Int32" -> Some(IntValue(W32, Signed))
    | "System.UInt32" -> Some(IntValue(W32, Unsigned))
    | "System.Int64" -> Some(IntValue(W64, Signed))
    | "System.UInt64" -> Some(IntValue(W64, Unsigned))
    | "System.IntPtr" -> Some(IntValue(W64, Signed))
    | "System.UIntPtr" -> Some(IntValue(W64, Unsigned))
    | _ -> None

/// Set by Program.fs so the typed front-end honours the same raw-float switch as the
/// legacy one (`useFSharpRawFloatIntrinsics`).
let mutable rawFloatEnabled: unit -> bool = fun () -> false

let private floatShape () =
    if rawFloatEnabled () then RawFloat64Value else FloatValue

let rec shapeOfFSharpType (ty: FSharpType) : ValueShape =
    let ty = ty.StripAbbreviations()

    if ty.IsGenericParameter then
        // A type variable at this site: the checker knows no more than we do.
        UnknownValue
    elif ty.IsFunctionType then
        // Flatten the curried arrow chain so the arity is exact - this is what kills the
        // legacy curried-arity guessing.
        let rec flatten (t: FSharpType) =
            let t = t.StripAbbreviations()
            if t.IsFunctionType then
                let args = List.ofSeq t.GenericArguments
                match args with
                | [ dom; rng ] ->
                    let ps, ret = flatten rng
                    shapeOfFSharpType dom :: ps, ret
                | _ -> [], shapeOfFSharpType t
            else
                [], shapeOfFSharpType t
        let ps, ret = flatten ty
        FunctionValue(ps, ret)
    elif ty.IsTupleType || ty.IsStructTupleType then
        TupleValue(ty.GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq)
    elif ty.IsAnonRecordType then
        let details = ty.AnonRecordTypeDetails
        let names = List.ofSeq details.SortedFieldNames
        let shapes = ty.GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        AnonRecordValue(List.zip (List.truncate shapes.Length names) shapes)
    elif not ty.HasTypeDefinition then
        UnknownValue
    else

    let ent = ty.TypeDefinition
    let args () = ty.GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
    let arg0 () =
        match args () with
        | a :: _ -> a
        | [] -> UnknownValue

    let fullName =
        try ent.FullName
        with _ -> ent.CompiledName

    if ent.IsArrayType then
        match ent.ArrayRank with
        | 1 -> ArrayValue(arg0 ())
        | 2 -> Array2DValue(arg0 ())
        | n -> failwithf "typed-lower: unsupported array rank %d" n
    else

    match intShapeOf fullName with
    | Some shape -> shape
    | None ->

    match fullName with
    | "System.Double" | "System.Single" -> floatShape ()
    | "System.String" -> StringValue
    | "System.Char" -> CharValue
    // The legacy lattice has no Bool/Unit case: both are 32-bit ints.
    | "System.Boolean" | "System.Void" | "Microsoft.FSharp.Core.Unit" -> int32Shape
    | "Microsoft.FSharp.Core.FSharpOption`1" -> OptionValue(arg0 ())
    | "Microsoft.FSharp.Core.FSharpValueOption`1" -> ValueOptionValue(arg0 ())
    | "Microsoft.FSharp.Core.FSharpResult`2" ->
        match args () with
        | ok :: err :: _ -> ResultValue(ok, err)
        | _ -> ResultValue(UnknownValue, UnknownValue)
    | "Microsoft.FSharp.Core.FSharpChoice`2"
    | "Microsoft.FSharp.Core.FSharpChoice`3"
    | "Microsoft.FSharp.Core.FSharpChoice`4"
    | "Microsoft.FSharp.Core.FSharpChoice`5" -> ChoiceValue(args ())
    | "System.Lazy`1" | "Microsoft.FSharp.Control.Lazy`1" -> LazyValue(arg0 ())
    | "Microsoft.FSharp.Collections.FSharpList`1" -> ListValue(arg0 ())
    | "Microsoft.FSharp.Collections.FSharpMap`2" ->
        // Exact key/value types: the untyped MapValue is never produced here.
        match args () with
        | k :: v :: _ -> TypedMapValue(k, v)
        | _ -> MapValue
    | "Microsoft.FSharp.Collections.FSharpSet`1" -> HashSetValue(arg0 ())
    | "System.Collections.Generic.List`1" -> ResizeArrayValue(arg0 ())
    | "System.Collections.Generic.Dictionary`2"
    | "System.Collections.Concurrent.ConcurrentDictionary`2" ->
        match args () with
        | k :: v :: _ -> DictionaryValue(k, v)
        | _ -> DictionaryValue(UnknownValue, UnknownValue)
    | "System.Collections.Generic.HashSet`1" -> HashSetValue(arg0 ())
    | "System.Collections.Generic.Stack`1" -> StackValue(arg0 ())
    | "System.Collections.Generic.IEnumerable`1"
    | "System.Collections.Generic.IReadOnlyList`1"
    | "System.Collections.Generic.ICollection`1"
    | "Microsoft.FSharp.Collections.seq`1" -> ResizeArrayValue(arg0 ())
    | "System.Text.StringBuilder" -> StringBuilderValue
    | "System.IO.MemoryStream" -> MemoryStreamValue
    | _ ->

    if ent.IsEnum then EnumValue fullName
    elif ent.IsFSharpRecord then
        match args () with
        | [] -> RecordValue fullName
        | _ ->
            // GenericRecordValue carries the type-argument NAMES in the legacy lattice.
            GenericRecordValue(
                fullName,
                ty.GenericArguments
                |> Seq.map (fun a -> a.StripAbbreviations().Format(FSharpDisplayContext.Empty))
                |> List.ofSeq)
    elif ent.IsFSharpUnion then UnionValue fullName
    elif ent.IsValueType || ent.IsClass || ent.IsInterface then ClassValue(fullName, args ())
    else UnknownValue

// ---------------------------------------------------------------------------
// Identifiers
// ---------------------------------------------------------------------------

// NOTE on Ident: `Ident = string * int` and `Ident.gen name` is NOT fresh - it just tags the
// name with namespace 1, so two calls with the same name collide. Uniqueness has to come from
// the NAME, exactly as the legacy front-end does it (Program.fs:4065 freshIdent).
let mutable private freshCounter = 0

let private freshIdent (prefix: string) : Ident.Ident =
    freshCounter <- freshCounter + 1
    Js.IR.Ident.src (sprintf "__typed_%s_%d" prefix freshCounter)

/// We key the environment on the SYMBOL rather than on its name. That is the whole point of
/// the migration: two different `x`es are two different symbols, so no shadow gates are needed.
///
/// CAREFUL: symbol identity is NOT reference identity. FCS mints a fresh
/// FSharpMemberOrFunctionOrValue wrapper on every access, so the `i` in `let mutable i = 0`
/// and the `i` in `while i < n` are two different OBJECTS for the same binding. FCS defines
/// Equals/GetHashCode as "effectively the same symbol" (it compares the underlying Val by
/// reference), which still distinguishes two same-named locals in different scopes - so this
/// is symbol identity, just not object identity.
let private symbolIdentity = HashIdentity.Structural<FSharpMemberOrFunctionOrValue>

type private Env =
    { Vars: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident>
      /// Top-level corpus bindings, by symbol.
      Tops: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident>
      /// The enclosing DecisionTree's targets. T3 inlines a target at every
      /// DecisionTreeSuccess (duplicating it); sharing them as join points is T5.
      mutable Targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list }

// ---------------------------------------------------------------------------
// Entities, generic instantiation, and the SOURCE-level scalar classification
//
// The union-payload representation is keyed on the SOURCE type (legacy `tagForHiddenSlot`
// uses `isIntType typeName`, whose set contains sbyte..uint64 but NOT bool and NOT char), so
// `bool`/`char` union fields are stored raw while `int` fields are SMI-tagged. Record fields,
// by contrast, are keyed on the SHAPE, where bool IS IntValue(W32, Signed) and therefore IS
// tagged. Both are internally symmetric; we mirror each exactly.
// ---------------------------------------------------------------------------

let private entityName (ent: FSharpEntity) =
    try ent.FullName
    with _ -> ent.CompiledName

/// The type arguments of an instantiated record/union type, paired with the entity's
/// generic parameters, so a declared field type can be instantiated at the use site.
let private genericInstantiation (ty: FSharpType) =
    if not ty.HasTypeDefinition then
        []
    else
        let ps = ty.TypeDefinition.GenericParameters |> List.ofSeq
        let args = ty.GenericArguments |> List.ofSeq
        if ps.Length = args.Length && not ps.IsEmpty then List.zip ps args else []

let private instantiatedFieldType (ownerTy: FSharpType) (fieldTy: FSharpType) =
    match genericInstantiation ownerTy with
    | [] -> fieldTy
    | inst -> fieldTy.Instantiate inst

/// True iff the SOURCE type is one of F#'s integer types (bool and char are not).
let private sourceIntShapeOfType (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    if ty.IsGenericParameter || not ty.HasTypeDefinition then
        None
    else
        let name =
            try ty.TypeDefinition.FullName
            with _ -> ty.TypeDefinition.CompiledName
        match intShapeOf name with
        | Some(IntValue(w, s)) -> Some(w, s)
        | _ -> None

let private isSourceFloatType (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    if ty.IsGenericParameter || not ty.HasTypeDefinition then
        false
    else
        match (try ty.TypeDefinition.FullName with _ -> "") with
        | "System.Double" | "System.Single" -> true
        | _ -> false

/// Value -> union case slot. Mirrors the legacy `fieldSlotStoredValue`.
let private unionSlotStoredValue (fieldTy: FSharpType) (valueShape: ValueShape) (valueExpr: HL.Expr) =
    if isSourceFloatType fieldTy then
        match valueShape with
        | FloatValue -> valueExpr
        | _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape valueShape valueExpr)
    else
        match sourceIntShapeOfType fieldTy with
        | Some(w, s) -> tagIntForHiddenSlot w s valueExpr
        | None -> valueExpr

/// Union case slot -> value. The inverse of unionSlotStoredValue.
let private unionSlotLoadedValue (fieldTy: FSharpType) (fieldShape: ValueShape) (raw: HL.Expr) =
    if isSourceFloatType fieldTy then
        aggregateSlotLoadExprForShape fieldShape raw
    else
        match sourceIntShapeOfType fieldTy with
        | Some(w, s) -> untagIntFromHiddenSlot w s raw
        | None -> raw

// F# `list` and `option` are NOT generic unions: they have dedicated representations
// (fsharp_list_cons / __FSharpOption with an immediate-nullary fast path), and their payload
// slots use the RAW-int aggregate convention (aggregateSlotExprForShape) because that is what
// the runtime builtins (fsharp_list_head, ...) already assume.
let [<Literal>] private ListEntity = "Microsoft.FSharp.Collections.FSharpList`1"
let [<Literal>] private OptionEntity = "Microsoft.FSharp.Core.FSharpOption`1"
let [<Literal>] private ValueOptionEntity = "Microsoft.FSharp.Core.FSharpValueOption`1"
let [<Literal>] private ResultEntity = "Microsoft.FSharp.Core.FSharpResult`2"

let private fsharpOptionUnionName = "__FSharpOption"
let private fsharpResultUnionName = "__FSharpResult"

let private lowerOptionNone () =
    if useFSharpImmediateNullaryUnions () then
        intLit (smi 0L)
    else
        fsharpBuiltin (fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:None" fsharpOptionUnionName) [ false ]) [ intLit (smi 0L) ]

let private lowerOptionSome (valueShape: ValueShape) (valueExpr: HL.Expr) =
    fsharpBuiltin
        (fsharpAggregateCtorWithMask
            (sprintf "fsharp_union_new:%s:Some" fsharpOptionUnionName)
            [ false; aggregateSlotIsGcRoot valueShape ])
        [ intLit (smi 1L); aggregateSlotExprForShape valueShape valueExpr ]

let private lowerResultCase (caseName: string) (tag: int64) (valueShape: ValueShape) (valueExpr: HL.Expr) =
    fsharpBuiltin
        (fsharpAggregateCtorWithMask
            (sprintf "fsharp_union_new:%s:%s" fsharpResultUnionName caseName)
            [ false; aggregateSlotIsGcRoot valueShape ])
        [ intLit (smi tag); aggregateSlotExprForShape valueShape valueExpr ]

let private rawEq left right = HL.Op(ICmp(W64, Eq), [ left; right ])
let private rawNe left right = HL.Op(ICmp(W64, Ne), [ left; right ])

// ---------------------------------------------------------------------------
// Lowering
// ---------------------------------------------------------------------------

let rec stripDebugPoints (e: FSharpExpr) =
    match e with
    | DebugPoint(_, inner) -> stripDebugPoints inner
    | _ -> e

let private unsupported (what: string) (e: FSharpExpr) : HL.Expr =
    let r = e.Range
    failwithf "typed-lower: unsupported %s at %s(%d,%d)" what r.FileName r.StartLine r.StartColumn

// --- HL emission helpers, matching the legacy front-end's conventions exactly -------------
// (Program.fs: intLit :1034, stringLit :1043, fsharpBoolIf/fsharpBoolWhile :1037-1041)

/// bool and unit are 32-bit ints in this lattice; unit lowers to 0 (Program.fs:4060).
/// intLit / stringLit / the aggregate ctors / the GC-root-mask derivation all come from the
/// SHARED LayoutEmit module, so the two front-ends cannot drift apart on them.
let private unitLit = HL.Lit(HL.LInt 0L)
let private fsharpBoolIf cond thn els = HL.IfFSharpBool(cond, thn, els)
let private fsharpBoolWhile cond body =
    HL.Loop(fsharpBoolIf cond (HL.Seq(body, HL.Continue 0)) (HL.Break(0, [])))

let private widthOf shape =
    match shape with
    | IntValue(w, _) -> w
    | _ -> W32

let private isUnsignedShape shape =
    match shape with
    | IntValue(_, Unsigned) -> true
    | _ -> false

/// Arithmetic / comparison on the scalar types, keyed by the CHECKER-RESOLVED symbol
/// (entity + compiled name) rather than by a bare identifier name. Even in T3 a minimal
/// primitive table is unavoidable: `i + 1` arrives as a Call to
/// Microsoft.FSharp.Core.Operators.op_Addition, which has no corpus body to call.
let private intBinaryOps =
    dict [ "op_Addition", HL.IntAdd
           "op_Subtraction", HL.IntSub
           "op_Multiply", HL.IntMul
           "op_Division", HL.IntDiv
           "op_Modulus", HL.IntRem
           "op_BitwiseAnd", HL.IntAnd
           "op_BitwiseOr", HL.IntOr
           "op_ExclusiveOr", HL.IntXor
           "op_LeftShift", HL.IntShl
           "op_RightShift", HL.IntShr ]

let private compareOps =
    dict [ "op_LessThan", Lt
           "op_LessThanOrEqual", Le
           "op_GreaterThan", Gt
           "op_GreaterThanOrEqual", Ge
           "op_Equality", Eq
           "op_Inequality", Ne ]

/// Scalar conversions, again keyed by the FSharp.Core symbol. `float`/`int64`/... have no
/// corpus body, so they belong with the primitives rather than with the T4 intrinsic table.
/// The float target is resolved lazily because it depends on the raw-float flag.
let private scalarConversions: IDictionary<string, unit -> ValueShape> =
    dict [ "ToSByte", (fun () -> IntValue(W8, Signed))
           "ToByte", (fun () -> IntValue(W8, Unsigned))
           "ToInt16", (fun () -> IntValue(W16, Signed))
           "ToUInt16", (fun () -> IntValue(W16, Unsigned))
           "ToInt", (fun () -> IntValue(W32, Signed))
           "ToInt32", (fun () -> IntValue(W32, Signed))
           "ToUInt32", (fun () -> IntValue(W32, Unsigned))
           "ToInt64", (fun () -> IntValue(W64, Signed))
           "ToUInt64", (fun () -> IntValue(W64, Unsigned))
           "ToChar", (fun () -> CharValue)
           "ToDouble", (fun () -> floatShape ())
           "ToSingle", (fun () -> floatShape ()) ]

/// Convert a scalar between shapes. Ints are widened to W64 first and then narrowed into the
/// target's representation, so the source's sign decides the widening.
let private convertScalar (fromShape: ValueShape) (target: unit -> ValueShape) (expr: HL.Expr) : HL.Expr =
    let toShape = target ()
    match fromShape, toShape with
    | a, b when a = b -> expr
    | (IntValue _ | CharValue | EnumValue _), (IntValue _) ->
        convertIntegerRawToShape toShape (coerceIntExpr W64 expr fromShape)
    | (IntValue _ | CharValue | EnumValue _), CharValue ->
        convertIntegerRawToShape (IntValue(W16, Unsigned)) (coerceIntExpr W64 expr fromShape)
    | (IntValue _ | CharValue | EnumValue _), RawFloat64Value ->
        rawFloat64BitsExprForShape fromShape expr
    | (IntValue _ | CharValue | EnumValue _), FloatValue ->
        boxRawFloat64Bits (rawFloat64BitsExprForShape fromShape expr)
    | (FloatValue | RawFloat64Value), IntValue _ ->
        let bits = rawFloat64BitsExprForShape fromShape expr
        convertIntegerRawToShape toShape (HL.FSharpOp(HL.FSharpFloatToInt64, [ bits ]))
    | (FloatValue | RawFloat64Value), RawFloat64Value -> rawFloat64BitsExprForShape fromShape expr
    | (FloatValue | RawFloat64Value), FloatValue -> boxRawFloat64Bits (rawFloat64BitsExprForShape fromShape expr)
    | _ -> failwithf "typed-lower: unsupported scalar conversion %A -> %A" fromShape toShape

// ---------------------------------------------------------------------------
// Expression lowering
//
// T3 scope: the scalar / control-flow core, with every call routed through either the
// generic HL.FSharpCall path (corpus functions, resolved by SYMBOL) or the primitive table
// above. Aggregates (records, unions, lists) are deliberately NOT lowered here - see the
// note at the bottom of this file.
// ---------------------------------------------------------------------------

let rec private lower (env: Env) (expr: FSharpExpr) : HL.Expr =
    let e = stripDebugPoints expr
    match e with
    | Const(value, ty) -> lowerConst value ty e

    | Value v ->
        match env.Vars.TryGetValue v with
        | true, id -> HL.Var id
        | _ ->
            match env.Tops.TryGetValue v with
            | true, id -> HL.Var id
            | _ -> unsupported (sprintf "unbound value '%s'" v.FullName) e

    | Let((v, bind, _), body) ->
        let id = freshIdent v.CompiledName
        let bound = lower env bind
        env.Vars[v] <- id
        HL.Let([ id ], bound, lower env body)

    | Sequential(a, b) -> HL.Seq(lower env a, lower env b)

    | IfThenElse(cond, thn, els) ->
        fsharpBoolIf (lower env cond) (lower env thn) (lower env els)

    | Lambda _ ->
        // The legacy front-end emits a lambda as a single-binding LetRec projected out as a
        // Var (Program.fs lowerLambda), not as a bare HL.Lambda. Match that exactly.
        // The whole curried chain becomes ONE n-ary HL function, so its arity lines up with
        // the (fully applied) call sites. Partial application is not lowered in T3.
        match peelLambdas env e with
        | None -> unsupported "lambda" e
        | Some(paramIds, body) ->
            let fnId = freshIdent "lambda"
            HL.LetRec([ (fnId, paramIds, None, body) ], HL.Var fnId)

    | Application(f, _, args) ->
        HL.FSharpCall(lower env f, args |> List.map (lower env))

    | ValueSet(v, value) ->
        match env.Vars.TryGetValue v with
        | true, id -> HL.Set(id, lower env value)
        | _ -> unsupported (sprintf "assignment to unbound '%s'" v.FullName) e

    | WhileLoop(cond, body, _) -> fsharpBoolWhile (lower env cond) (lower env body)

    // A coercion is a no-op at this level: the value representation does not change.
    | Coerce(_, inner) -> lower env inner
    | TypeLambda(_, body) -> lower env body

    | Call(objOpt, mfv, _, _, args) -> lowerCall env e objOpt mfv args
    | CallWithWitnesses(objOpt, mfv, _, _, _, args) ->
        // The witness args are dropped: |Call| sees the same node without them, and for a
        // dynamically-typed target the runtime resolves the operation anyway.
        lowerCall env e objOpt mfv args

    // --- aggregates ---------------------------------------------------------------------
    // Every one of these allocates through a GC-root-MASKED constructor, and the mask is
    // DERIVED from each slot's ValueShape via LayoutEmit.aggregateSlotIsGcRoot. A wrong mask
    // is not a wrong answer - it is heap corruption that surfaces much later.

    | NewRecord(ty, args) -> lowerNewRecord env e ty args
    | FSharpFieldGet(objOpt, ty, field) -> lowerFieldGet env e objOpt ty field
    | FSharpFieldSet(objOpt, ty, field, value) -> lowerFieldSet env e objOpt ty field value
    | NewUnionCase(ty, case, args) -> lowerNewUnionCase env e ty case args
    | UnionCaseTest(target, ty, case) -> lowerUnionCaseTest env e target ty case
    | UnionCaseGet(target, ty, case, field) -> lowerUnionCaseGet env e target ty case field
    | UnionCaseTag(target, ty) -> lowerUnionCaseTag env e target ty

    | NewTuple(ty, args) ->
        let elemShapes = ty.GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        if elemShapes.Length <> args.Length then
            unsupported (sprintf "tuple arity %d vs %d element types" args.Length elemShapes.Length) e
        else
        let elems =
            List.map2 (fun shape arg -> aggregateSlotExprForShape shape (lower env arg)) elemShapes args
        fsharpTupleNewWithMask elems (elemShapes |> List.map aggregateSlotIsGcRoot)

    | TupleGet(ty, index, target) ->
        let elemShapes = ty.GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        match List.tryItem index elemShapes with
        | None -> unsupported (sprintf "tuple element %d out of range" index) e
        | Some elemShape ->
            aggregateSlotLoadExprForShape elemShape (fsharpPackedFieldGetUnchecked (lower env target) (int64 index))

    | NewArray(elemTy, args) ->
        let elemShape = shapeOfFSharpType elemTy
        let elems = args |> List.map (lower env)
        match elemShape with
        | IntValue(W8, Unsigned) ->
            // Byte arrays have their own (unmasked, never-root) packed representation.
            fsharpBuiltin "fsharp_byte_array_new" (elems |> List.map (fun x -> zeroExtend8 (coerceIntExpr W64 x elemShape)))
        | _ ->
            fsharpArrayNewWithMask
                (elems |> List.map (aggregateSlotExprForShape elemShape))
                (List.replicate elems.Length (aggregateSlotIsGcRoot elemShape))

    // --- binding / control flow ----------------------------------------------------------

    | LetRec(bindings, body) ->
        // Bind every name FIRST so the group can be mutually recursive, then lower the bodies.
        let ids =
            bindings
            |> List.map (fun (v, _, _) ->
                let id = freshIdent v.CompiledName
                env.Vars[v] <- id
                id)
        let fns =
            List.map2
                (fun id (v: FSharpMemberOrFunctionOrValue, rhs, _) ->
                    match peelLambdas env (stripDebugPoints rhs) with
                    | Some(paramIds, bodyExpr) -> id, paramIds, None, bodyExpr
                    | None ->
                        unsupported (sprintf "recursive binding '%s' is not a function" v.CompiledName) e
                        |> ignore
                        id, [], None, unitLit)
                ids
                bindings
        HL.LetRec(fns, lower env body)

    | FastIntegerForLoop(start, limit, consumer, isUp, _, _) ->
        match stripDebugPoints consumer with
        | Lambda(loopVar, loopBody) ->
            let iId = freshIdent loopVar.CompiledName
            env.Vars[loopVar] <- iId
            let limId = freshIdent "for_limit"
            let i = HL.Var iId
            // `for i = a to b` evaluates the limit exactly once, and the bound is inclusive.
            let cmp =
                HL.FSharpOp(
                    HL.FSharpIntCompare(W32, false, (if isUp then Le else Ge)),
                    [ i; HL.Var limId ])
            let step =
                HL.FSharpOp(
                    HL.FSharpIntBinary(W32, false, (if isUp then HL.IntAdd else HL.IntSub)),
                    [ i; intLit 1L ])
            HL.Let(
                [ iId ],
                lower env start,
                HL.Let(
                    [ limId ],
                    lower env limit,
                    HL.Loop(
                        fsharpBoolIf
                            cmp
                            (HL.Seq(lower env loopBody, HL.Seq(HL.Set(iId, step), HL.Continue 0)))
                            (HL.Break(0, [])))))
        | _ -> unsupported "for-loop consumer is not a lambda" e

    // --- decision trees (NAIVE: targets are duplicated at every success; T5 shares them) ---

    | DecisionTree(decision, targets) ->
        let saved = env.Targets
        env.Targets <- targets
        let result = lower env decision
        env.Targets <- saved
        result

    | DecisionTreeSuccess(index, targetArgs) ->
        match List.tryItem index env.Targets with
        | None -> unsupported (sprintf "decision-tree target %d out of range" index) e
        | Some(targetVars, targetBody) ->
            // Lower the args in the OUTER scope, then bind them, then re-lower the target body.
            // Re-lowering is what makes this naive: a shared target is emitted once per success.
            let loweredArgs = targetArgs |> List.map (lower env)
            if targetVars.Length <> loweredArgs.Length then
                unsupported
                    (sprintf "decision-tree target %d expects %d bindings, got %d" index targetVars.Length loweredArgs.Length)
                    e
            else
            let ids =
                targetVars
                |> List.map (fun v ->
                    let id = freshIdent v.CompiledName
                    env.Vars[v] <- id
                    id)
            let body = lower env targetBody
            List.foldBack2 (fun id arg acc -> HL.Let([ id ], arg, acc)) ids loweredArgs body

    | _ -> unsupported (nodeKindName e) e

/// Peel a curried lambda chain into (paramIdents, loweredBody).
/// The `unit` parameter of `fun () -> ...` is KEPT: the call site passes a unit literal, so
/// dropping it here would silently desynchronise the arity.
and private peelLambdas (env: Env) (expr: FSharpExpr) : (Ident.Ident list * HL.Expr) option =
    let rec peel acc e =
        match stripDebugPoints e with
        | Lambda(p, body) ->
            let id = freshIdent p.CompiledName
            env.Vars[p] <- id
            peel (acc @ [ id ]) body
        | body -> Some(acc, lower env body)
    match stripDebugPoints expr with
    | Lambda _ -> peel [] expr
    | _ -> None

// ---------------------------------------------------------------------------
// Records. Every ordinary F# record is a COMPACT record: index-addressed packed slots in
// declaration order. Only the shared DomNode uses the hidden-slot object model.
// ---------------------------------------------------------------------------

and private recordFieldsOf (e: FSharpExpr) (ty: FSharpType) =
    if not ty.HasTypeDefinition then
        unsupported "record type has no definition" e |> ignore
    let ent = ty.TypeDefinition
    if DomSchema.SharedContract.isSharedRecordType ent.CompiledName then
        unsupported (sprintf "shared DOM record '%s' (hidden-slot model, not in T3)" ent.CompiledName) e |> ignore
    ent,
    (ent.FSharpFields
     |> Seq.mapi (fun i f -> i, f, shapeOfFSharpType (instantiatedFieldType ty f.FieldType))
     |> List.ofSeq)

and private lowerNewRecord env (e: FSharpExpr) (ty: FSharpType) (args: FSharpExpr list) =
    let ent, fields = recordFieldsOf e ty
    if fields.Length <> args.Length then
        unsupported (sprintf "record '%s' has %d fields but %d args" (entityName ent) fields.Length args.Length) e
    else
    let elems =
        List.map2
            (fun (_, _, fieldShape) (arg: FSharpExpr) ->
                let argShape = shapeOfFSharpType (stripDebugPoints arg).Type
                compactRecordFieldStoredValue fieldShape argShape (lower env arg))
            fields
            args
    // THE MASK: derived, never guessed.
    fsharpRecordNewNamed (entityName ent) elems (fields |> List.map (fun (_, _, s) -> aggregateSlotIsGcRoot s))

and private lowerFieldGet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) =
    match objOpt with
    | None -> unsupported (sprintf "static field get '%s'" field.Name) e
    | Some target ->
        let _, fields = recordFieldsOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(index, f, fieldShape) ->
            compactRecordFieldGet fieldShape f.IsMutable (lower env target) (int64 index)

and private lowerFieldSet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) (value: FSharpExpr) =
    match objOpt with
    | None -> unsupported (sprintf "static field set '%s'" field.Name) e
    | Some target ->
        let _, fields = recordFieldsOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(index, _, fieldShape) ->
            let valueShape = shapeOfFSharpType (stripDebugPoints value).Type
            let stored = compactRecordFieldStoredValue fieldShape valueShape (lower env value)
            HL.Seq(compactRecordFieldSet fieldShape (lower env target) (int64 index) stored, unitLit)

// ---------------------------------------------------------------------------
// Unions. Slot 0 is ALWAYS the tag and is never a root; case field i lives at slot i+1.
// list / option / result have dedicated representations and are routed away from the
// generic union path.
// ---------------------------------------------------------------------------

and private unionEntityOf (e: FSharpExpr) (ty: FSharpType) =
    if not ty.HasTypeDefinition then
        unsupported "union type has no definition" e |> ignore
    ty.TypeDefinition

and private unionCaseTag (ent: FSharpEntity) (case: FSharpUnionCase) =
    ent.UnionCases
    |> Seq.tryFindIndex (fun c -> c.Name = case.Name)
    |> Option.map int64
    |> Option.defaultWith (fun () -> failwithf "typed-lower: union case '%s' not found in '%s'" case.Name (entityName ent))

and private lowerNewUnionCase env (e: FSharpExpr) (ty: FSharpType) (case: FSharpUnionCase) (args: FSharpExpr list) =
    let ent = unionEntityOf e ty
    let elemTyOf i =
        ty.GenericArguments |> Seq.tryItem i |> Option.map shapeOfFSharpType |> Option.defaultValue UnknownValue
    match entityName ent, case.Name, args with
    // F# list: `x :: xs` and `[]` are NOT generic union cases.
    // (`::` reports Name = "op_ColonColon" here, not "Cons".)
    | ListEntity, ("Cons" | "op_ColonColon"), [ head; tail ] ->
        listConsWithHeadShape (lower env head) (lower env tail) (elemTyOf 0)
    | ListEntity, ("Empty" | "op_Nil"), [] -> listNilValue
    | ListEntity, name, _ -> unsupported (sprintf "F# list case '%s'" name) e

    // F# option: __FSharpOption, with an immediate-nullary fast path for None.
    | (OptionEntity | ValueOptionEntity), "None", []
    | (OptionEntity | ValueOptionEntity), "ValueNone", [] -> lowerOptionNone ()
    | (OptionEntity | ValueOptionEntity), "Some", [ value ]
    | (OptionEntity | ValueOptionEntity), "ValueSome", [ value ] ->
        lowerOptionSome (elemTyOf 0) (lower env value)
    | (OptionEntity | ValueOptionEntity), name, _ -> unsupported (sprintf "F# option case '%s'" name) e

    | ResultEntity, "Ok", [ value ] -> lowerResultCase "Ok" 0L (elemTyOf 0) (lower env value)
    | ResultEntity, "Error", [ value ] -> lowerResultCase "Error" 1L (elemTyOf 1) (lower env value)
    | ResultEntity, name, _ -> unsupported (sprintf "F# result case '%s'" name) e

    | _ ->
        let tag = unionCaseTag ent case
        let caseFields = case.Fields |> List.ofSeq
        if caseFields.Length <> args.Length then
            unsupported (sprintf "union case '%s' has %d fields but %d args" case.Name caseFields.Length args.Length) e
        else
        if caseFields.IsEmpty && useFSharpImmediateNullaryUnions () then
            intLit (smi tag)
        else
            let fieldTys = caseFields |> List.map (fun f -> instantiatedFieldType ty f.FieldType)
            let elems =
                List.map2
                    (fun (fieldTy: FSharpType) (arg: FSharpExpr) ->
                        let argShape = shapeOfFSharpType (stripDebugPoints arg).Type
                        unionSlotStoredValue fieldTy argShape (lower env arg))
                    fieldTys
                    args
            fsharpUnionNewNamed
                (entityName ent)
                case.Name
                (intLit (smi tag) :: elems)
                (fieldTys |> List.map (shapeOfFSharpType >> aggregateSlotIsGcRoot))

and private lowerUnionCaseTest env (e: FSharpExpr) (target: FSharpExpr) (ty: FSharpType) (case: FSharpUnionCase) =
    let ent = unionEntityOf e ty
    let value = lower env target
    match entityName ent, case.Name with
    // The empty list is the immediate 0; a cons cell is a heap reference.
    | ListEntity, ("Empty" | "op_Nil") -> rawEq value listNilValue
    | ListEntity, ("Cons" | "op_ColonColon") -> rawNe value listNilValue
    | (OptionEntity | ValueOptionEntity), ("None" | "ValueNone") ->
        if useFSharpPrivateUnionCaseTests () && useFSharpImmediateNullaryUnions () then
            rawEq value (intLit (smi 0L))
        else
            rawEq (compactUnionTag value) (intLit (smi 0L))
    | (OptionEntity | ValueOptionEntity), ("Some" | "ValueSome") ->
        rawEq (compactUnionTag value) (intLit (smi 1L))
    | ResultEntity, "Ok" -> rawEq (compactUnionTag value) (intLit (smi 0L))
    | ResultEntity, "Error" -> rawEq (compactUnionTag value) (intLit (smi 1L))
    | _ ->
        let tag = unionCaseTag ent case
        if useFSharpPrivateUnionCaseTests ()
           && Seq.isEmpty case.Fields
           && useFSharpImmediateNullaryUnions () then
            // A nullary case IS the immediate smi, so no tag load is needed.
            rawEq value (intLit (smi tag))
        else
            rawEq (compactUnionTag value) (intLit (smi tag))

and private lowerUnionCaseGet env (e: FSharpExpr) (target: FSharpExpr) (ty: FSharpType) (case: FSharpUnionCase) (field: FSharpField) =
    let ent = unionEntityOf e ty
    let value = lower env target
    let elemTyOf i =
        ty.GenericArguments |> Seq.tryItem i |> Option.map shapeOfFSharpType |> Option.defaultValue UnknownValue
    match entityName ent, field.Name with
    | ListEntity, "Head" -> aggregateSlotLoadExprForShape (elemTyOf 0) (listHeadUnchecked value)
    | ListEntity, "Tail" -> listTailUnchecked value
    | ListEntity, name -> unsupported (sprintf "F# list field '%s'" name) e
    | (OptionEntity | ValueOptionEntity), _ ->
        aggregateSlotLoadExprForShape (elemTyOf 0) (compactUnionField value 0)
    | ResultEntity, _ ->
        let payload = if case.Name = "Error" then elemTyOf 1 else elemTyOf 0
        aggregateSlotLoadExprForShape payload (compactUnionField value 0)
    | _ ->
        let caseFields = case.Fields |> List.ofSeq
        match caseFields |> List.tryFindIndex (fun f -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown union field '%s.%s'" case.Name field.Name) e
        | Some index ->
            let fieldTy = instantiatedFieldType ty caseFields[index].FieldType
            unionSlotLoadedValue fieldTy (shapeOfFSharpType fieldTy) (compactUnionField value index)

and private lowerUnionCaseTag env (e: FSharpExpr) (target: FSharpExpr) (ty: FSharpType) =
    let _ = unionEntityOf e ty
    // The stored tag is SMI-tagged; the node's type is a plain int.
    untagIntFromHiddenSlot W32 Signed (compactUnionTag (lower env target))

and private nodeKindName (e: FSharpExpr) =
    match e with
    | NewRecord _ -> "NewRecord"
    | FSharpFieldGet _ -> "FSharpFieldGet"
    | FSharpFieldSet _ -> "FSharpFieldSet"
    | NewUnionCase _ -> "NewUnionCase"
    | UnionCaseGet _ -> "UnionCaseGet"
    | UnionCaseTest _ -> "UnionCaseTest"
    | UnionCaseTag _ -> "UnionCaseTag"
    | UnionCaseSet _ -> "UnionCaseSet"
    | DecisionTree _ -> "DecisionTree"
    | DecisionTreeSuccess _ -> "DecisionTreeSuccess"
    | LetRec _ -> "LetRec"
    | NewObject _ -> "NewObject"
    | NewArray _ -> "NewArray"
    | TryWith _ -> "TryWith"
    | TryFinally _ -> "TryFinally"
    | FastIntegerForLoop _ -> "FastIntegerForLoop"
    | ObjectExpr _ -> "ObjectExpr"
    | TraitCall _ -> "TraitCall"
    | ILAsm _ -> "ILAsm"
    | AddressOf _ -> "AddressOf"
    | AddressSet _ -> "AddressSet"
    | Quote _ -> "Quote"
    | _ -> "unknown-node"

and private lowerConst (value: obj) (ty: FSharpType) (e: FSharpExpr) : HL.Expr =
    match value with
    | null -> unitLit
    | :? bool as b -> intLit (if b then 1L else 0L)
    | :? int8 as v -> intLit (int64 v)
    | :? uint8 as v -> intLit (int64 v)
    | :? int16 as v -> intLit (int64 v)
    | :? uint16 as v -> intLit (int64 v)
    | :? int32 as v -> intLit (int64 v)
    | :? uint32 as v -> intLit (int64 v)
    | :? int64 as v -> intLit v
    | :? uint64 as v -> intLit (int64 v)
    | :? char as v -> intLit (int64 v)
    | :? string as v -> stringLit v
    | :? double as v -> HL.Lit(HL.LFloat v)
    | :? single as v -> HL.Lit(HL.LFloat(double v))
    | _ ->
        // unit arrives as a null/Unit const; anything else is a genuine gap
        if (shapeOfFSharpType ty) = int32Shape then unitLit
        else unsupported (sprintf "constant of type %O" (value.GetType())) e

and private lowerCall env (e: FSharpExpr) (objOpt: FSharpExpr option) (mfv: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) : HL.Expr =
    let loweredArgs = args |> List.map (lower env)

    // 1. A call to a corpus function: symbol-keyed, so shadowing is a non-issue.
    match env.Tops.TryGetValue mfv with
    | true, id ->
        let recv = objOpt |> Option.map (lower env) |> Option.toList
        HL.FSharpCall(HL.Var id, recv @ loweredArgs)
    | _ ->

    // 2. A primitive operator from FSharp.Core.
    let entity =
        try
            match mfv.DeclaringEntity with
            | Some ent -> ent.FullName
            | None -> ""
        with _ -> ""

    let name = mfv.CompiledName
    let isCoreOperators =
        entity = "Microsoft.FSharp.Core.Operators"
        || entity = "Microsoft.FSharp.Core.LanguagePrimitives"
        || entity = "Microsoft.FSharp.Core.Operators.Checked"

    let argShape =
        match args with
        | a :: _ -> shapeOfFSharpType (stripDebugPoints a).Type
        | [] -> UnknownValue

    if isCoreOperators && intBinaryOps.ContainsKey name && (match argShape with IntValue _ -> true | _ -> false) then
        HL.FSharpOp(HL.FSharpIntBinary(widthOf argShape, isUnsignedShape argShape, intBinaryOps[name]), loweredArgs)
    elif isCoreOperators && compareOps.ContainsKey name && (match argShape with IntValue _ | CharValue -> true | _ -> false) then
        HL.FSharpOp(HL.FSharpIntCompare(widthOf argShape, isUnsignedShape argShape, compareOps[name]), loweredArgs)
    elif isCoreOperators && intBinaryOps.ContainsKey name && (match argShape with FloatValue | RawFloat64Value -> true | _ -> false) then
        let op =
            match name with
            | "op_Addition" -> HL.FloatAdd
            | "op_Subtraction" -> HL.FloatSub
            | "op_Multiply" -> HL.FloatMul
            | "op_Division" -> HL.FloatDiv
            | _ -> failwithf "typed-lower: unsupported float operator %s" name
        HL.FSharpOp(HL.FSharpFloatBinary op, loweredArgs)
    elif isCoreOperators && compareOps.ContainsKey name && (match argShape with FloatValue | RawFloat64Value -> true | _ -> false) then
        HL.FSharpOp(HL.FSharpFloatCompare compareOps[name], loweredArgs)
    elif isCoreOperators && scalarConversions.ContainsKey name then
        // Scalar conversions (`int64 x`, `float x`, ...) belong with the primitives above:
        // like the operators they are FSharp.Core symbols with no corpus body to call.
        match loweredArgs with
        | [ arg ] -> convertScalar argShape scalarConversions[name] arg
        | _ -> unsupported (sprintf "conversion '%s' expects one argument" name) e
    else

    // 3. The first two entries of the T4 symbol table: `.Length`, dispatched on the RECEIVER's
    // checker-resolved shape rather than on the member's name. Both route into emitters that
    // now live in the shared LayoutEmit, so there is one definition, not a copy.
    let receiverShape =
        objOpt |> Option.map (fun o -> shapeOfFSharpType (stripDebugPoints o).Type)

    match name, receiverShape, objOpt |> Option.map (lower env) with
    | "get_Length", Some StringValue, Some recv -> fsharpStringLengthValue recv
    | "get_Length", Some(ListValue _), Some recv -> lowerListLengthValue recv
    | _ ->
        // 3. Everything else - FSharp.Core collections, BCL, printf, ... - is a T4 job:
        // one (entityFullName, compiledName) -> operation table routing into the existing
        // intrinsic emitters. Until then, fail loudly rather than miscompile.
        unsupported (sprintf "call to '%s.%s' (symbol-keyed intrinsics are T4)" entity name) e

// ---------------------------------------------------------------------------
// AGGREGATES - the conventions the code above implements, confirmed against the legacy
// front-end. (This supersedes an earlier note that claimed records/unions are hidden-slot
// addressed. They are NOT: `isCompactPrivateRecord r = not (SharedContract.isSharedRecordType r)`
// and `sharedRecordTypes = { DomNode }`, and `isCompactPrivateUnion _ = true`. So EVERY
// ordinary record and EVERY ordinary DU is a COMPACT, INDEX-addressed packed aggregate.
// Hidden slots are only for the one shared DOM record.)
//
// Allocation always goes through a GC-root-MASKED constructor. Bit i of the mask tells the
// collector to trace slot i; a wrong mask is not a wrong answer, it is heap corruption that
// surfaces much later. The mask is DERIVED, once, in LayoutEmit:
//     shapeIsGcRoot -> aggregateSlotIsGcRoot -> fsharpAggregateRootMask -> ...CtorWithMask
//
//   record : fsharp_record_new:<Name>:gc=<mask>   elems (declaration order)
//   union  : fsharp_union_new:<U>:<C>:gc=<mask>   (smi tag :: fields); slot 0 is the tag and
//            is NEVER a root; case field i lives at packed slot i+1
//   tuple  : fsharp_tuple_new:gc=<mask>           elems
//   list   : fsharp_list_cons:gc=<mask>           [head; tail]; nil is the immediate 0
//   array  : fsharp_array_new:gc=<mask>           elems (byte arrays have their own ctor)
//
// SLOT REPRESENTATION is per-family, and the store/load halves must agree:
//   record field  int -> SMI-tagged (unsigned -> raw), float -> boxed, ref -> as-is
//                 (keyed on the SHAPE, so `bool` is IntValue and IS tagged)
//   union field   int -> SMI-tagged, float -> boxed, ref -> as-is
//                 (keyed on the SOURCE TYPE, whose int set excludes bool/char, so those
//                  stay raw - see unionSlotStoredValue)
//   tuple/list/option/result   int -> RAW, raw-float -> boxed
//                 (aggregateSlotExprForShape: this is what fsharp_list_head and the existing
//                  intrinsic emitters already assume, so it is not ours to change)
//
// F# `list` and `option` are NOT generic unions - `x :: xs` / `[]` / `Some` / `None` have
// dedicated representations (with an immediate-nullary fast path), and NewUnionCase on those
// entities is routed away from fsharpUnionNewNamed.
//
// Still naive here, by design (T5): DecisionTree lowers to nested if-chains with the target
// duplicated at every DecisionTreeSuccess.
// ---------------------------------------------------------------------------

// ---------------------------------------------------------------------------
// Entry assembly
//
// Two jobs the legacy front-end also does, and which the typed front-end must not skip:
//
//  1. SOURCE DCE. Only the bindings reachable from the entry are lowered. Without this the
//     whole compilation unit has to lower, so one unimplemented node anywhere in the file
//     fails a row that never touches it.
//  2. TOP-LEVEL VALUES vs FUNCTIONS. A `let xs = set [...]` is a value: it is evaluated ONCE
//     and Let-bound, not turned into a nullary function. Functions that read a top value must
//     therefore be bound after it, so the function group is split in two around the values.
// ---------------------------------------------------------------------------

/// Every top-level symbol referenced (as a value or as a call target) anywhere under `expr`.
let private referencedTops (tops: HashSet<FSharpMemberOrFunctionOrValue>) (expr: FSharpExpr) =
    let found = HashSet<FSharpMemberOrFunctionOrValue>(symbolIdentity)
    let rec walk (e: FSharpExpr) =
        match e with
        | Value v when tops.Contains v -> found.Add v |> ignore
        | Call(_, mfv, _, _, _) when tops.Contains mfv -> found.Add mfv |> ignore
        | CallWithWitnesses(_, mfv, _, _, _, _) when tops.Contains mfv -> found.Add mfv |> ignore
        | _ -> ()
        for sub in e.ImmediateSubExpressions do
            walk sub
    walk expr
    found

/// Entry point used by Program.fs when JS_FSHARP_TYPED_FRONTEND=1.
let buildEntryMain (entryName: string) (args: HL.Expr list) : HL.Expr =
    let results = TypedFrontend.parseAndCheckFSharpMany (getSourcePaths ())
    let env = { Vars = Dictionary<_, _>(symbolIdentity)
                Tops = Dictionary<_, _>(symbolIdentity)
                Targets = [] }

    // Collect every top-level binding by SYMBOL.
    let tops = ResizeArray<FSharpMemberOrFunctionOrValue * FSharpMemberOrFunctionOrValue list list * FSharpExpr>()
    let rec collect (d: FSharpImplementationFileDeclaration) =
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do collect s
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) ->
            if not mfv.IsCompilerGenerated then
                env.Tops[mfv] <- Js.IR.Ident.src (mfv.FullName.Replace(".", "_"))
                tops.Add(mfv, ps, body)
        | FSharpImplementationFileDeclaration.InitAction _ -> ()

    for file in results.AssemblyContents.ImplementationFiles do
        for decl in file.Declarations do
            collect decl

    let entry =
        tops
        |> Seq.filter (fun (mfv, _, _) -> mfv.CompiledName = entryName || mfv.DisplayName = entryName)
        |> Seq.tryHead

    match entry with
    | None -> failwithf "typed-lower: no top-level binding named '%s' in the typed corpus" entryName
    | Some(entryMfv, _, _) ->

    let topSymbols = HashSet<FSharpMemberOrFunctionOrValue>(symbolIdentity)
    for (mfv, _, _) in tops do topSymbols.Add mfv |> ignore

    let deps = Dictionary<FSharpMemberOrFunctionOrValue, HashSet<_>>(symbolIdentity)
    for (mfv, _, body) in tops do
        deps[mfv] <- referencedTops topSymbols body

    // 1. DCE: close over the entry's dependencies.
    let live = HashSet<FSharpMemberOrFunctionOrValue>(symbolIdentity)
    let rec visit mfv =
        if live.Add mfv then
            match deps.TryGetValue mfv with
            | true, ds -> for d in ds do visit d
            | _ -> ()
    visit entryMfv

    let liveTops =
        tops
        |> Seq.filter (fun (mfv, _, _) -> live.Contains mfv)
        |> List.ofSeq

    // 2. Split into values (curried params empty) and functions.
    let isValueBinding (_, ps: FSharpMemberOrFunctionOrValue list list, _) =
        ps |> List.collect id |> List.isEmpty
    let valueBindings, functionBindings = liveTops |> List.partition isValueBinding
    let valueSymbols = HashSet<_>(symbolIdentity)
    for (mfv, _, _) in valueBindings do valueSymbols.Add mfv |> ignore

    // Functions that (transitively) read a top-level value must be bound AFTER the values.
    let late = HashSet<FSharpMemberOrFunctionOrValue>(symbolIdentity)
    for (mfv, _, _) in functionBindings do
        if deps[mfv] |> Seq.exists valueSymbols.Contains then late.Add mfv |> ignore
    let mutable changed = true
    while changed do
        changed <- false
        for (mfv, _, _) in functionBindings do
            if not (late.Contains mfv) && (deps[mfv] |> Seq.exists late.Contains) then
                late.Add mfv |> ignore
                changed <- true
    let lateFunctions, earlyFunctions =
        functionBindings |> List.partition (fun (mfv, _, _) -> late.Contains mfv)

    // A top-level value that needs a late function would be a cycle through the value layer.
    for (mfv, _, _) in valueBindings do
        if deps[mfv] |> Seq.exists late.Contains then
            failwithf
                "typed-lower: top-level value '%s' depends on a function that reads a top-level value (cycle)"
                mfv.FullName

    // Top-level values in dependency order among themselves.
    let orderedValues =
        let emitted = HashSet<_>(symbolIdentity)
        let ordered = ResizeArray<_>()
        let rec emit (mfv, ps, body) =
            if emitted.Add mfv then
                for d in deps[mfv] do
                    if valueSymbols.Contains d then
                        match valueBindings |> List.tryFind (fun (m, _, _) -> m = d) with
                        | Some b -> emit b
                        | None -> ()
                ordered.Add(mfv, ps, body)
        for b in valueBindings do emit b
        List.ofSeq ordered

    let lowerFunction (mfv: FSharpMemberOrFunctionOrValue, ps: FSharpMemberOrFunctionOrValue list list, body) =
        let ident = env.Tops[mfv]
        // Curried groups are flattened; the `unit` parameter is kept (the call site passes a
        // unit literal, so dropping it would desynchronise the arity).
        let paramIds =
            ps
            |> List.collect id
            |> List.map (fun p ->
                let id = freshIdent p.CompiledName
                env.Vars[p] <- id
                id)
        ident, paramIds, None, lower env body

    // LetRec(early) [ Let(values) [ LetRec(late) [ entry args ] ] ]
    let earlyFns = earlyFunctions |> List.map lowerFunction
    let valueLets = orderedValues |> List.map (fun (mfv, _, body) -> env.Tops[mfv], lower env body)
    let lateFns = lateFunctions |> List.map lowerFunction

    let call = HL.FSharpCall(HL.Var env.Tops[entryMfv], args)
    let withLate = if lateFns.IsEmpty then call else HL.LetRec(lateFns, call)
    let withValues = List.foldBack (fun (id, v) acc -> HL.Let([ id ], v, acc)) valueLets withLate
    if earlyFns.IsEmpty then withValues else HL.LetRec(earlyFns, withValues)

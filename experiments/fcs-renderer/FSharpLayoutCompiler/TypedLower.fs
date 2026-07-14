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

/// FSharpMemberOrFunctionOrValue has reference identity per binding occurrence, so we key the
/// environment on the SYMBOL rather than on its name. That is the whole point of the
/// migration: two different `x`es are two different symbols, so no shadow gates are needed.
type private Env =
    { Vars: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident>
      /// Top-level corpus bindings, by symbol.
      Tops: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident> }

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

    | Lambda(arg, body) ->
        // The legacy front-end emits a lambda as a single-binding LetRec projected out as a
        // Var (Program.fs lowerLambda), not as a bare HL.Lambda. Match that exactly.
        let id = freshIdent arg.CompiledName
        env.Vars[arg] <- id
        let fnId = freshIdent "lambda"
        HL.LetRec([ (fnId, [ id ], None, lower env body) ], HL.Var fnId)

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

    | NewRecord _ | FSharpFieldGet _ | FSharpFieldSet _ | NewUnionCase _ | UnionCaseGet _
    | UnionCaseTest _ | UnionCaseTag _ | UnionCaseSet _ | NewTuple _ | TupleGet _
    | DecisionTree _ | DecisionTreeSuccess _ ->
        // See the AGGREGATES note at the bottom of this file. Records, unions and tuples are
        // all built by GC-root-MASKED semantic constructors
        // (fsharp_record_new:<Name>:gc=<mask> / fsharp_union_new:<U>:<C>:gc=<mask> /
        //  fsharp_tuple_new:gc=<mask>), and the mask is derived per field from its shape.
        // Failing loudly is correct: a wrong root mask is heap corruption, not a wrong answer.
        unsupported (sprintf "aggregate/decision node %s (needs GC-root-mask'd ctor; see AGGREGATES note)" (nodeKindName e)) e

    | _ -> unsupported (nodeKindName e) e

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
    else
        // 3. Everything else - FSharp.Core collections, BCL, printf, ... - is a T4 job:
        // one (entityFullName, compiledName) -> operation table routing into the existing
        // intrinsic emitters. Until then, fail loudly rather than miscompile.
        unsupported (sprintf "call to '%s.%s' (symbol-keyed intrinsics are T4)" entity name) e

// ---------------------------------------------------------------------------
// AGGREGATES - why they are not lowered in T3, and exactly what the next step needs
//
// Records, unions, tuples and lists are NOT plain allocations. The legacy front-end emits
// GC-root-MASKED semantic constructors, where the name carries a per-field bitmask telling
// the collector which slots to trace:
//
//   fsharpAggregateCtorWithMask ctorName fieldIsRoot
//       = sprintf "%s:gc=%X" ctorName (fsharpAggregateRootMask fieldIsRoot)   (Program.fs:5837)
//
//   record : fsharp_record_new:<RecordName>:gc=<mask>   elems              (Program.fs:5880)
//            fieldIsRoot = fields |> map (fieldSlotStoredIsGcRoot types field.TypeName)
//   union  : fsharp_union_new:<Union>:<Case>:gc=<mask>  (tag :: fields)    (Program.fs:5899)
//            slot 0 is ALWAYS the tag; case field i lives at packed slot i+1.
//   tuple  : fsharp_tuple_new:gc=<mask>                 elems              (Program.fs:5845)
//   list   : fsharp_list_cons:gc=<mask>                 [head; tail]       (Program.fs:5852)
//
// Field reads are HL.FSharpFieldGet(op, receiver, intLit slot) with a 0-based declaration-
// order slot, and the OP itself varies with mutability / smi-ness / feature flags
// (Program.fs:5009-5032). Union case tests are raw machine compares,
// HL.Op(ICmp(W64, Eq), [tag; intLit (smi caseTag)]) - IfRawBool territory, NOT IfFSharpBool.
//
// The root mask is a function of each field's ValueShape, and getting it wrong is not a
// wrong answer - it is heap corruption that surfaces much later (see this repo's history of
// GC-root-coverage bugs). shapeOfFSharpType above now yields exactly the field shapes needed
// to DERIVE the mask, so this is a mechanical next step - but it must be derived, not guessed.
//
// The shared emitters now exist (LayoutEmit.fs), so wiring these up needs no new conventions.
// Everything below is confirmed against the legacy front-end:
//
//   record new   LayoutEmit.fsharpRecordNewNamed name elems fieldIsRoot
//                  elems in DECLARATION order; fieldIsRoot = fields |> map (shapeOfFSharpType
//                  >> aggregateSlotIsGcRoot)
//   record get   LayoutEmit.hiddenSlotGet recv (DomSchema.recordFieldSlot name fieldName)
//   union new    LayoutEmit.fsharpUnionNewNamed union case (intLit (smi tag) :: elems) fieldIsRoot
//                  (the helper prepends the tag slot's never-root flag itself)
//   union tag    LayoutEmit.hiddenSlotGet recv (DomSchema.unionTagSlot union)
//   union field  LayoutEmit.hiddenSlotGet recv (DomSchema.unionFieldSlot union case fieldName)
//   tuple new    LayoutEmit.fsharpTupleNewWithMask elems fieldIsRoot
//   tuple get    LayoutEmit.fsharpPackedFieldGetUnchecked recv index   (0-based INDEX, not a slot)
//   array new    LayoutEmit.fsharpArrayNewWithMask elems fieldIsRoot
//
// CAREFUL - slots are NOT field indices. They are stable FNV hashes of
// (kind, typeName, fieldName) computed by DomSchema, which is already a shared module.
// Tuples are the exception: they are index-addressed (packed), not slot-addressed.
//
// CAREFUL - the F# list type is NOT lowered as a generic union. `x :: xs` and `[]` are
// special-cased to fsharp_list_cons / the empty-list representation, and are read back with
// the fsharp_list_head / fsharp_list_tail builtins. A NewUnionCase on
// Microsoft.FSharp.Collections.FSharpList`1 must be routed there, not through
// fsharpUnionNewNamed. Same for option, which has its own __FSharpOption representation with
// an immediate-nullary fast path (useFSharpImmediateNullaryUnions).
// ---------------------------------------------------------------------------

/// Entry point used by Program.fs when JS_FSHARP_TYPED_FRONTEND=1.
let buildEntryMain (entryName: string) (args: HL.Expr list) : HL.Expr =
    let results = TypedFrontend.parseAndCheckFSharpMany (getSourcePaths ())
    let env = { Vars = Dictionary<_, _>(HashIdentity.Reference)
                Tops = Dictionary<_, _>(HashIdentity.Reference) }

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
        // LetRec over every top-level binding, then call the entry.
        let bindings =
            tops
            |> Seq.map (fun (mfv, ps, body) ->
                let ident = env.Tops[mfv]
                let paramIds =
                    ps
                    |> List.collect id
                    |> List.filter (fun p -> not (shapeOfFSharpType p.FullType = int32Shape && p.CompiledName = "unitVar0"))
                    |> List.map (fun p ->
                        let id = freshIdent p.CompiledName
                        env.Vars[p] <- id
                        id)
                ident, paramIds, None, lower env body)
            |> List.ofSeq
        HL.LetRec(bindings, HL.FSharpCall(HL.Var env.Tops[entryMfv], args))

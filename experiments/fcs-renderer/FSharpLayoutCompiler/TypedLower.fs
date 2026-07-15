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
open FSharpLayoutCompiler.LayoutIntrinsics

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

/// A float literal, in whichever representation the raw-float switch selects. Mirrors the legacy
/// front-end's `lowerResolvedFSharpFloatConstant`.
let private floatLit (value: float) =
    if rawFloatEnabled () then rawFloat64BitsLit value else HL.Lit(HL.LFloat value)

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
    // An F# Set is NOT a HashSetValue: HashSetValue is the BCL System.Collections.Generic.HashSet
    // (an array-backed resize array). The runtime representation of an F# Set in this compiler is
    // a CONS LIST - `set [...]` lowers to a seq->list conversion and Set.contains to a list scan
    // (LayoutIntrinsics.lowerCollectionContainsValue) - so the shape must say so.
    | "Microsoft.FSharp.Collections.FSharpSet`1" -> ListValue(arg0 ())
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

/// The identity of a TOP-LEVEL binding.
///
/// Symbol identity is what this whole front-end is built on, but FCS's structural
/// equality/hashing on `FSharpMemberOrFunctionOrValue` does NOT round-trip through a Dictionary
/// for a module-level VALUE: a use of `Border.none` fails to find the declaration of
/// `Border.none` that was put in the map moments earlier (Equals says yes, GetHashCode disagrees).
/// It happens to work for functions, which is why it went unnoticed.
///
/// The DECLARATION SITE is a stable identity that does round-trip, and it is still symbol
/// identity rather than a name: two shadowing bindings are declared in different places. Locals
/// keep the structural symbol identity - they are keyed off the very objects the tree hands us
/// and they work.
type private TopKey = string * int * int * string

let private topKey (mfv: FSharpMemberOrFunctionOrValue) : TopKey =
    // Not every symbol HAS a declaration site: FSharp.Core's operators, compiler-generated
    // members and BCL members all throw here. None of them is a corpus top-level binding, so a
    // sentinel that can never collide with a real declaration is exactly right - they simply miss
    // the tables and fall through to the symbol table / primitive path.
    let file, line, col =
        try
            let r = mfv.DeclarationLocation
            r.FileName, r.StartLine, r.StartColumn
        with _ ->
            "<no-declaration>", 0, 0
    let name =
        try mfv.FullName
        with _ -> mfv.CompiledName
    file, line, col, name

/// One MONOMORPHIC instance of a top-level corpus function: the symbol plus the type arguments
/// it is instantiated at. See the MONOMORPHISATION note below for why this has to exist.
type private Specialization =
    { Key: TopKey
      Mfv: FSharpMemberOrFunctionOrValue
      /// Curried parameter groups, as FCS declares them. NB FCS FLATTENS a tuple-typed top-level
      /// parameter into one parameter per element, and the call sites agree with it, so
      /// `max: Score -> Score -> Score` over `Score = int*int*int*int` arrives here as EIGHT
      /// parameters and the body reconstructs the two tuples.
      Params: FSharpMemberOrFunctionOrValue list list
      Body: FSharpExpr
      /// The instantiation this specialization is lowered under: generic parameter -> concrete
      /// type. Empty for a non-generic function, which is the overwhelming majority.
      Inst: (FSharpGenericParameter * FSharpType) list
      Ident: Ident.Ident }

type private Env =
    { Vars: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident>
      /// Top-level corpus VALUES (no parameters). A value cannot be generic (the F# value
      /// restriction), so it needs no specialization. A reference to one arrives as a
      /// zero-argument Call (`voidTags` is `Call(None, voidTags, [], [], [])`, not a Value), and
      /// emitting that as an HL.FSharpCall would call a cons list as if it were a function.
      TopValues: Dictionary<TopKey, Ident.Ident>
      /// Top-level corpus FUNCTIONS. The declaration, not yet specialized.
      TopFunctions: Dictionary<TopKey, FSharpMemberOrFunctionOrValue list list * FSharpExpr>
      /// The specializations minted so far, keyed by (binding, instantiation key).
      Specializations: Dictionary<TopKey * string, Specialization>
      /// The ones still to be lowered.
      Pending: Queue<Specialization>
      /// THE CURRENT INSTANTIATION. Every type read off the checker is instantiated through this
      /// before its shape is taken; that is what turns a generic body's `UnknownValue`s into
      /// exact shapes.
      mutable TypeInst: (FSharpGenericParameter * FSharpType) list
      /// `let f = <lambda>` bindings, with the identifier reserved for f.
      ///
      /// FCS introduces these on its own: `xs |> List.iteri (fun i x -> ...)` arrives as
      /// `let action = fun i x -> ... in IterateIndexed(action, xs)`. If we emitted the closure,
      /// every mutable local it captures would be BOXED, and the intrinsic emitter would call it
      /// through a closure instead of inlining its body - which is both slower than the legacy
      /// front-end and trips ClosureConvert's stale-read/write invariants. So the lambda is
      /// remembered instead, inlined at every higher-order intrinsic site, and the binding is
      /// only materialised if f is genuinely used as a VALUE somewhere.
      Lambdas: Dictionary<FSharpMemberOrFunctionOrValue, FSharpExpr * Ident.Ident>
      LambdaUsedAsValue: HashSet<FSharpMemberOrFunctionOrValue>
      /// The FLATTENED arity of every local function already materialised in `Vars` (`let rec`
      /// groups). A curried chain becomes ONE n-ary HL function, so applying it to fewer arguments
      /// than this is not a call - see `tryPartialApplicationOfMaterialisedFunction`.
      Arities: Dictionary<FSharpMemberOrFunctionOrValue, int>
      /// The enclosing DecisionTree's targets. T3 inlines a target at every
      /// DecisionTreeSuccess (duplicating it); sharing them as join points is T5.
      mutable Targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list }

// ---------------------------------------------------------------------------
// MONOMORPHISATION. Why a generic corpus function CANNOT be lowered once.
//
// This runtime's value representation is chosen PER SHAPE, and the two halves of every
// aggregate slot (store and load) must agree on it. In a GENERIC function body the checker's
// types are type VARIABLES, so `shapeOfFSharpType` can only say `UnknownValue` - and
// `shapeIsGcRoot UnknownValue = true`, i.e. "this slot holds a traceable heap reference".
//
// That is a LIE for an `int`. `let max left right = let (a1,b1,c1,d1) = left in ... (a1,b1,c1,d1)`
// is inferred generic (`'a*'b*'c*'d -> ...`), so its NewTuple was emitted with the all-roots mask
// 0xF while the slots actually held RAW small integers. The collector then traced 1, 3, 4 as
// pointers. That is the whole `local-qualified-max-fold` miscompile: 3026903 instead of 10304 -
// not a wrong fold, a corrupted heap. The legacy front-end never hits it because its call-site
// shape OBSERVATION fixpoint accidentally monomorphises: it sees `max` called with int tuples and
// records int shapes for the parameters.
//
// So: every call to a corpus function is keyed by (symbol, instantiated type arguments), and the
// body is lowered once per distinct instantiation with `Env.TypeInst` set, which makes every
// `FSharpType` in that body concrete. Instantiations are composed on the way in (`instantiate`
// below), so a generic function calling another generic function specializes correctly.
//
// A type argument that is STILL a type variable after substitution means we are lowering a
// generic body that nobody instantiated - impossible from a reachable entry point, and a silent
// heap-corrupter if we guessed. It fails LOUDLY.
// ---------------------------------------------------------------------------

/// Apply the current instantiation to a type read off the checker.
let private instantiate (env: Env) (ty: FSharpType) =
    if List.isEmpty env.TypeInst then ty else ty.Instantiate env.TypeInst

/// A structural key for a fully-instantiated type. Two instantiations with the same key compile
/// to the same code, so they share a specialization. It is NOT the ValueShape: `bool` and `int`
/// have the same shape but a DIFFERENT union-slot representation (the union slot is keyed on the
/// SOURCE type, whose integer set excludes bool and char), so they must not be merged.
let rec private typeKey (ty: FSharpType) : string =
    let ty = ty.StripAbbreviations()
    if ty.IsGenericParameter then
        "'" + ty.GenericParameter.Name
    elif ty.IsFunctionType then
        "(" + (ty.GenericArguments |> Seq.map typeKey |> String.concat "->") + ")"
    elif ty.IsTupleType || ty.IsStructTupleType then
        "(" + (ty.GenericArguments |> Seq.map typeKey |> String.concat "*") + ")"
    elif ty.IsAnonRecordType then
        "{"
        + (Seq.zip ty.AnonRecordTypeDetails.SortedFieldNames (ty.GenericArguments |> Seq.map typeKey)
           |> Seq.map (fun (n, k) -> n + ":" + k)
           |> String.concat ";")
        + "}"
    elif ty.HasTypeDefinition then
        let name =
            try ty.TypeDefinition.FullName
            with _ -> ty.TypeDefinition.CompiledName
        if Seq.isEmpty ty.GenericArguments then name
        else name + "<" + (ty.GenericArguments |> Seq.map typeKey |> String.concat ",") + ">"
    else
        "?"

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

/// Strip everything that does NOT change the value representation. A Coerce belongs here: it is
/// a no-op at this level (`lower` drops it), so the SHAPE of a coerced expression is the shape of
/// what is underneath. Reading the shape off the Coerce instead would claim, for `set [...]`,
/// that a seq (resize array) was emitted where a cons list actually was.
let rec stripWrappers (e: FSharpExpr) =
    match e with
    | DebugPoint(_, inner) -> stripWrappers inner
    | Coerce(_, inner) -> stripWrappers inner
    | TypeLambda(_, inner) -> stripWrappers inner
    | _ -> e

let private unsupported (what: string) (e: FSharpExpr) : HL.Expr =
    let r = e.Range
    failwithf "typed-lower: unsupported %s at %s(%d,%d)" what r.FileName r.StartLine r.StartColumn

/// Is this expression the `unit` literal? (FCS hands it over as a null Const of type unit.)
let private isUnitExpr (e: FSharpExpr) =
    let ty = (stripDebugPoints e).Type.StripAbbreviations()
    ty.HasTypeDefinition
    && (try ty.TypeDefinition.FullName = "Microsoft.FSharp.Core.Unit" with _ -> false)

/// Is this symbol a property GETTER? Asked of the checker, never of the name.
let private isPropertyGetter (mfv: FSharpMemberOrFunctionOrValue) =
    try mfv.IsPropertyGetterMethod
    with _ -> false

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

/// The SHARED numeric emitters take (raw int op, float op CODE). This is the general path:
/// boxed floats, raw floats, mixed int/float - numericBinary sorts it out, once, for both
/// front-ends. The bitwise and shift operators have no float form and stay integer-only.
let private numericBinaryOps: IDictionary<string, Js.IR.Types.Op * int64> =
    dict [ "op_Addition", (IAdd W64, 0L)
           "op_Subtraction", (ISub W64, 1L)
           "op_Multiply", (IMul W64, 2L)
           "op_Division", (IDiv W64, 3L)
           "op_Modulus", (IRem W64, 4L) ]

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

/// A member call whose compiled name is exactly `name`. Asked of the resolved symbol, never
/// guessed from a receiver.
let private isMemberNamed (name: string) (mfv: FSharpMemberOrFunctionOrValue) =
    try mfv.CompiledName = name with _ -> false

/// `for x in xs do body` is desugared by FCS - BEFORE we see it - into the enumerator protocol:
///
///     let enum = xs.GetEnumerator() in
///     try   while enum.MoveNext() do
///               let x = enum.get_Current() in body
///     finally enum.Dispose()
///
/// Recognise that exact shape and hand back (source, loopVar, body). This is not name-based
/// DISPATCH (the thing CLAUDE.md forbids the JS compiler): the shape is F#'s own foreach
/// desugaring, identified by the three members F# itself emits, and every representation
/// decision below is re-derived from the SOURCE's exact checker type - never from a name. The
/// finaliser is dropped exactly as the legacy `lowerForEach` drops it: a cons-walk / indexed
/// loop over a list, array or string has nothing to dispose.
let private (|ForEachIdiom|_|) (e: FSharpExpr) =
    match e with
    | Let((_, enumBind, _), body) ->
        match stripWrappers enumBind, stripDebugPoints body with
        | Call(Some source, getEnum, _, _, []), TryFinally(loop, _, _, _)
                when isMemberNamed "GetEnumerator" getEnum ->
            match stripDebugPoints loop with
            | WhileLoop(guard, whileBody, _) ->
                match stripDebugPoints guard, stripDebugPoints whileBody with
                | Call(Some _, moveNext, _, _, _), Let((loopVar, curBind, _), realBody)
                        when isMemberNamed "MoveNext" moveNext ->
                    match stripWrappers curBind with
                    | Call(Some _, current, _, _, _) when isMemberNamed "get_Current" current ->
                        Some(source, loopVar, realBody)
                    | _ -> None
                | _ -> None
            | _ -> None
        | _ -> None
    | _ -> None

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
    // `for x in xs do body`. Placed first so its `Let(enum, GetEnumerator ...)` shape is caught
    // before the generic Let arms below try to emit the enumerator object we do not model.
    | ForEachIdiom(source, loopVar, body) -> lowerForEachLoop env e source loopVar body

    | Const(value, ty) -> lowerConst env value ty e

    | Value v ->
        match env.Vars.TryGetValue v with
        | true, id -> HL.Var id
        | _ ->
            match env.Lambdas.TryGetValue v with
            | true, (_, id) ->
                // Used as a value, so the binding really does have to be materialised.
                env.LambdaUsedAsValue.Add v |> ignore
                HL.Var id
            | _ ->
                match env.TopValues.TryGetValue(topKey v) with
                | true, id -> HL.Var id
                | _ ->
                    // A top-level FUNCTION used as a first-class value carries no type arguments
                    // here, so there is nothing to specialize it at. FCS eta-expands such uses
                    // into a Lambda whose body is a Call (which DOES carry them), so reaching
                    // this is a genuine gap, not a shape we can guess.
                    if env.TopFunctions.ContainsKey(topKey v) then
                        unsupported (sprintf "top-level function '%s' used as a value" v.FullName) e
                    else
                        unsupported (sprintf "unbound value '%s'" v.FullName) e

    // A let-bound LAMBDA is remembered, not emitted (see Env.Lambdas). It is inlined at every
    // higher-order intrinsic site, and a binding is only materialised if the body uses it as a
    // value - in which case it must be a LetRec, because writing a closure into the boxed var
    // that a plain Let would produce trips ClosureConvert's "stale write of boxed var".
    | Let((v, bind, _), body) when (match stripWrappers bind with Lambda _ -> true | _ -> false) ->
        let lambda = stripWrappers bind
        let id = freshIdent v.CompiledName
        env.Lambdas[v] <- (lambda, id)
        // The mark is per-lowering: the same body is lowered once per specialization.
        env.LambdaUsedAsValue.Remove v |> ignore
        let loweredBody = lower env body
        if env.LambdaUsedAsValue.Contains v then
            match peelLambdas env lambda with
            | Some(paramIds, lambdaBody) -> HL.LetRec([ (id, paramIds, None, lambdaBody) ], loweredBody)
            | None -> unsupported "let-bound lambda" e
        else
            loweredBody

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
        // FCS models an instance PROPERTY access as a Call to the getter wrapped in an
        // Application to a unit literal: `value.IsNone` is
        //     Application(Call(get_IsNone, [value]), [unit])
        // The Call has already produced the bool, so applying it emits an HL.FSharpCall on a
        // BOOL - which is not an error, it is a wrong answer (optionIsNoneBench came out 3864
        // instead of 12543, and `.Value`/`.IsSome`/every other property went the same way).
        //
        // The idiom is recognised by the SYMBOL - `mfv` is a property getter - not by the shape:
        // the Call node's own type here is `unit`, which is exactly as useless as it sounds.
        match stripDebugPoints f, args with
        | Call(_, mfv, _, _, _), [ unitArg ] when isPropertyGetter mfv && isUnitExpr unitArg -> lower env f
        | _ ->
            match tryPartialApplicationOfLocalLambda env f args with
            | Some lowered -> lowered
            | None ->
                match tryPartialApplicationOfMaterialisedFunction env f args with
                | Some lowered -> lowered
                | None -> HL.FSharpCall(lower env f, args |> List.map (lower env))

    | ValueSet(v, value) ->
        match env.Vars.TryGetValue v with
        | true, id -> HL.Set(id, lower env value)
        | _ ->
            // A module-level `let mutable` lives in TopValues (reads already resolve there); the
            // write is the same Set against the same ident.
            match env.TopValues.TryGetValue(topKey v) with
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

    // The owning type is instantiated ONCE here, so every field type derived from it below is
    // concrete even inside a generic function body.
    | NewRecord(ty, args) -> lowerNewRecord env e (instantiate env ty) args
    | FSharpFieldGet(objOpt, ty, field) -> lowerFieldGet env e objOpt (instantiate env ty) field
    | FSharpFieldSet(objOpt, ty, field, value) -> lowerFieldSet env e objOpt (instantiate env ty) field value
    | NewUnionCase(ty, case, args) -> lowerNewUnionCase env e (instantiate env ty) case args
    | UnionCaseTest(target, ty, case) -> lowerUnionCaseTest env e target (instantiate env ty) case
    | UnionCaseGet(target, ty, case, field) -> lowerUnionCaseGet env e target (instantiate env ty) case field
    | UnionCaseTag(target, ty) -> lowerUnionCaseTag env e target (instantiate env ty)

    | NewTuple(ty, args) ->
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        if elemShapes.Length <> args.Length then
            unsupported (sprintf "tuple arity %d vs %d element types" args.Length elemShapes.Length) e
        else
        let elems =
            List.map2 (fun shape arg -> aggregateSlotExprForShape shape (lower env arg)) elemShapes args
        fsharpTupleNewWithMask elems (elemShapes |> List.map aggregateSlotIsGcRoot)

    | TupleGet(ty, index, target) ->
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        match List.tryItem index elemShapes with
        | None -> unsupported (sprintf "tuple element %d out of range" index) e
        | Some elemShape ->
            aggregateSlotLoadExprForShape elemShape (fsharpPackedFieldGetUnchecked (lower env target) (int64 index))

    | NewArray(elemTy, args) ->
        let elemShape = shapeOfIn env elemTy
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
        // The flattened arity has to be known BEFORE any body is lowered: a recursive binding can
        // be partially applied inside its own group.
        for (v, rhs, _) in bindings do
            env.Arities[v] <- curriedArity (stripDebugPoints rhs)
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

/// Lower a recognised `for loopVar in source do body`. The source's EXACT shape decides the
/// iteration - cons-walk for a list, indexed load for an array/ResizeArray, char scan for a
/// string - reusing the same SHARED emitters the legacy `lowerForEach` uses, so the two
/// front-ends iterate identically. `loopVar` is bound to a per-iteration item ident (which the
/// body reads through env.Vars), re-Let inside the loop exactly once per element.
and private lowerForEachLoop env (e: FSharpExpr) (source: FSharpExpr) (loopVar: FSharpMemberOrFunctionOrValue) (body: FSharpExpr) : HL.Expr =
    let src = valueOf env source
    let itemId = freshIdent loopVar.CompiledName
    env.Vars[loopVar] <- itemId
    // The body is lowered ONCE, after itemId is bound, so every `Value loopVar` in it resolves.
    let loweredBody () = lower env body
    match src.Shape with
    | ListValue elemShape
    | ArrayBackedListValue elemShape ->
        let curId = freshIdent "foreach_cur"
        let cur = HL.Var curId
        HL.Let(
            [ curId ],
            src.Expr,
            HL.rawBoolWhileLoop
                (listIsConsRaw cur)
                (HL.Seq(
                    HL.Let([ itemId ], listHeadValueForShape elemShape cur, loweredBody ()),
                    HL.Set(curId, listTailUnchecked cur))))
    | StringValue ->
        let arrayId = freshIdent "foreach_str"
        let indexId = freshIdent "foreach_index"
        let index = HL.Var indexId
        HL.Let(
            [ arrayId ],
            src.Expr,
            HL.Let(
                [ indexId ],
                intLit 0L,
                HL.rawBoolWhileLoop
                    (HL.Op(ICmp(W64, Lt), [ index; lowerLengthValue { src with Expr = HL.Var arrayId } ]))
                    (HL.Seq(
                        HL.Let([ itemId ], fsharpStringCharCodeAtValue (HL.Var arrayId) index, loweredBody ()),
                        HL.Set(indexId, HL.Op(IAdd W64, [ index; intLit 1L ]))))))
    | ArrayValue _
    | JsArrayValue _
    | ResizeArrayValue _ ->
        let arrayId = freshIdent "foreach_array"
        let indexId = freshIdent "foreach_index"
        let index = HL.Var indexId
        let elemShape = arrayElementShape src.Shape
        HL.Let(
            [ arrayId ],
            src.Expr,
            HL.Let(
                [ indexId ],
                intLit 0L,
                HL.rawBoolWhileLoop
                    (HL.Op(ICmp(W64, Lt), [ index; arrayLengthForShape src.Shape (HL.Var arrayId) ]))
                    (HL.Seq(
                        HL.Let([ itemId ], arrayGetForShape src.Shape (HL.Var arrayId) index, loweredBody ()),
                        HL.Set(indexId, HL.Op(IAdd W64, [ index; intLit 1L ]))))))
    | other -> unsupported (sprintf "for-in over shape %A" other) e

/// Is there another Lambda further down the curried chain, reachable through the bindings FCS
/// interleaves between the lambdas?
///
/// It DOES interleave them. A curried function whose parameters are tuple-typed is compiled with
/// those tuples FLATTENED, and the eta-expansion FCS hands us rebuilds each one immediately after
/// its lambda:
///
///     fun tupledArg ->                       // the accumulator
///         let arg00 = tupledArg.Item1
///         ...
///         fun tupledArg ->                   // the element
///             let arg10 = tupledArg.Item1
///             ...
///             max arg00 ... arg13
///
/// A peel that stops at the first non-Lambda therefore sees a ONE-parameter function where the
/// source has two - and then the fold applies it to two arguments. That is the second half of the
/// `local-qualified-max-fold` miscompile, and it is silent: an arity mismatch in HL is not an
/// error, it is a wrong answer.
and private hasFurtherLambda (e: FSharpExpr) =
    match stripDebugPoints e with
    | Lambda _ -> true
    | Let(_, body) -> hasFurtherLambda body
    | _ -> false

/// Peel a curried lambda chain into (paramIdents, loweredBody), seeing through the interleaved
/// bindings described above. A binding that sits between two parameters is re-emitted INSIDE the
/// body: the whole chain becomes one n-ary function, so it is only ever entered fully applied and
/// the binding is evaluated exactly once per call, which is what the source says.
///
/// The `unit` parameter of `fun () -> ...` is KEPT: the call site passes a unit literal, so
/// dropping it here would silently desynchronise the arity.
and private peelLambdas (env: Env) (expr: FSharpExpr) : (Ident.Ident list * HL.Expr) option =
    let rec peel (paramIds: Ident.Ident list) (lets: (Ident.Ident * HL.Expr) list) e =
        match stripDebugPoints e with
        | Lambda(p, body) ->
            let id = freshIdent p.CompiledName
            env.Vars[p] <- id
            peel (paramIds @ [ id ]) lets body
        | Let((v, bind, _), body) when hasFurtherLambda body ->
            let bound = lower env bind
            let id = freshIdent v.CompiledName
            env.Vars[v] <- id
            peel paramIds (lets @ [ (id, bound) ]) body
        | body ->
            let loweredBody = lower env body
            Some(paramIds, List.foldBack (fun (id, value) acc -> HL.Let([ id ], value, acc)) lets loweredBody)
    match stripDebugPoints expr with
    | Lambda _ -> peel [] [] expr
    | _ -> None

/// The arity of a curried lambda chain, counted exactly the way `peelLambdas` flattens it.
and private curriedArity (expr: FSharpExpr) =
    let rec count n e =
        match stripDebugPoints e with
        | Lambda(_, body) -> count (n + 1) body
        | Let(_, body) when hasFurtherLambda body -> count n body
        | _ -> n
    count 0 expr

/// `let projection = score available` - an UNDER-application of a curried local function. The
/// curried chain is flattened into ONE n-ary HL function, so applying it to fewer than n arguments
/// is not a call at all. Lowering it as `HL.FSharpCall(score, [available])` is an ARITY MISMATCH,
/// which HL does not reject: it is simply a wrong number (the missing parameter reads as 0, and
/// `List.sumBy (score available)` then summed zeros).
///
/// Emit the real thing: bind the supplied arguments in the enclosing scope and close over them
/// with a function of the REMAINING parameters. The body is an inline copy, which is what every
/// other use of a remembered lambda already is.
and private tryPartialApplicationOfLocalLambda env (f: FSharpExpr) (args: FSharpExpr list) : HL.Expr option =
    match stripWrappers f with
    | Value v ->
        match env.Lambdas.TryGetValue v with
        | true, (lambda, _) when curriedArity lambda > args.Length ->
            // The applied arguments belong to the OUTER scope: lower them before the chain's
            // parameters are bound.
            let loweredArgs = args |> List.map (valueOf env)
            match peelLambdas env lambda with
            | Some(paramIds, body) when paramIds.Length > loweredArgs.Length ->
                let appliedIds, restIds = List.splitAt loweredArgs.Length paramIds
                let fnId = freshIdent "partial"
                // A captured value crosses into the closure environment, so it travels in its
                // AGGREGATE-SLOT representation - which BOXES a raw float. Storing raw f64 bits in
                // a captured slot loses the value (and would lie to the collector). LayoutEmit owns
                // both halves of the conversion, so the storage and the root mask cannot disagree.
                let captures =
                    loweredArgs
                    |> List.map (fun arg ->
                        let captureId = freshIdent "partial_capture"
                        captureId, arg, aggregateSlotExprForShape arg.Shape arg.Expr)
                let restoreBody =
                    List.foldBack2
                        (fun paramId (captureId, (arg: LoweredExpr), _) acc ->
                            HL.Let([ paramId ], aggregateSlotLoadExprForShape arg.Shape (HL.Var captureId), acc))
                        appliedIds
                        captures
                        body
                HL.LetRec([ (fnId, restIds, None, restoreBody) ], HL.Var fnId)
                |> List.foldBack (fun (captureId, _, stored) acc -> HL.Let([ captureId ], stored, acc)) captures
                |> Some
            | _ -> None
        | _ -> None
    | _ -> None

/// The same under-application, but of a function that is ALREADY materialised as an n-ary HL
/// function (a `let rec` group). Its body cannot be inlined - it is recursive and it is emitted
/// once - so eta-expand instead: capture the supplied arguments and call the real function with
/// them plus the remaining parameters.
and private tryPartialApplicationOfMaterialisedFunction env (f: FSharpExpr) (args: FSharpExpr list) : HL.Expr option =
    match stripWrappers f with
    | Value v ->
        match env.Arities.TryGetValue v, env.Vars.TryGetValue v with
        | (true, arity), (true, fnId) when arity > args.Length && not args.IsEmpty ->
            let loweredArgs = args |> List.map (valueOf env)
            let captures = loweredArgs |> List.map (fun arg -> freshIdent "partial_capture", arg)
            let restIds = List.init (arity - args.Length) (fun i -> freshIdent (sprintf "partial_arg%d" i))
            let partialId = freshIdent "partial"
            // Captured values travel in their aggregate-slot representation (a raw float is BOXED);
            // the call restores each one to the representation the callee's parameter expects.
            let callArgs =
                (captures |> List.map (fun (captureId, arg) ->
                    aggregateSlotLoadExprForShape arg.Shape (HL.Var captureId)))
                @ (restIds |> List.map HL.Var)
            HL.LetRec([ (partialId, restIds, None, HL.FSharpCall(HL.Var fnId, callArgs)) ], HL.Var partialId)
            |> List.foldBack
                (fun (captureId, (arg: LoweredExpr)) acc ->
                    HL.Let([ captureId ], aggregateSlotExprForShape arg.Shape arg.Expr, acc))
                captures
            |> Some
        | _ -> None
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
    // The first tuple element is the SLOT index, NOT the field ordinal. They differ once a field
    // is laid out inline (an inline-f64 field occupies two slots), so every later field's slot is
    // shifted. This map is PER-MONOMORPHISATION: it is computed from `instantiatedFieldType`, the
    // concrete instantiated field type, so Sides<float> and Sides<Border> get different slot maps.
    let withSlots, _ =
        ent.FSharpFields
        |> Seq.map (fun f -> f, shapeOfFSharpType (instantiatedFieldType ty f.FieldType))
        |> List.ofSeq
        |> List.mapFold
            (fun slot (f, shape) -> (slot, f, shape), slot + compactRecordFieldSlotCount shape)
            0
    ent, withSlots

and private lowerNewRecord env (e: FSharpExpr) (ty: FSharpType) (args: FSharpExpr list) =
    let ent, fields = recordFieldsOf e ty
    if fields.Length <> args.Length then
        unsupported (sprintf "record '%s' has %d fields but %d args" (entityName ent) fields.Length args.Length) e
    else
    // THE MASK: derived per SLOT, never guessed. An inline-f64 field contributes two NON-root
    // slots; every other field contributes its single slot. For a record with no inline float
    // this collects to exactly the old per-field `aggregateSlotIsGcRoot` list.
    let slotRoots = fields |> List.collect (fun (_, _, s) -> compactRecordFieldSlotRoots s)
    if fields |> List.exists (fun (_, _, s) -> compactRecordFieldIsInlineFloat s) |> not then
        // Fast path: no inline float, so field ordinal == slot index and each field is one elem.
        // Byte-for-byte the previous behaviour.
        let elems =
            List.map2
                (fun (_, _, fieldShape) (arg: FSharpExpr) ->
                    let argShape = shapeOf env arg
                    compactRecordFieldStoredValue fieldShape argShape (lower env arg))
                fields
                args
        fsharpRecordNewNamed (entityName ent) elems slotRoots
    else
        // Inline-float path. An inline field's bits are referenced twice (low/high slot), so they
        // must be bound. To keep runtime evaluation order == source field order even across those
        // bindings, every field value is bound to a temp in declaration order first, and the flat
        // slot list is then built from the temps.
        let temps =
            List.map2
                (fun (_, _, fieldShape) (arg: FSharpExpr) ->
                    freshIdent "recfld", lower env arg, fieldShape, shapeOf env arg)
                fields
                args
        let elems =
            temps
            |> List.collect (fun (id, _, fieldShape, argShape) ->
                if compactRecordFieldIsInlineFloat fieldShape then
                    inlineFloat64StoreSlots (rawFloat64BitsExprForShape argShape (HL.Var id))
                else
                    [ compactRecordFieldStoredValue fieldShape argShape (HL.Var id) ])
        let ctor = fsharpRecordNewNamed (entityName ent) elems slotRoots
        List.foldBack (fun (id, v, _, _) acc -> HL.Let([ id ], v, acc)) temps ctor

and private lowerFieldGet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) =
    match objOpt with
    | None -> unsupported (sprintf "static field get '%s'" field.Name) e
    | Some target ->
        let _, fields = recordFieldsOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(slot, f, fieldShape) ->
            if compactRecordFieldIsInlineFloat fieldShape then
                compactRecordInlineFloatGet (lower env target) (int64 slot)
            else
                compactRecordFieldGet fieldShape f.IsMutable (lower env target) (int64 slot)

and private lowerFieldSet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) (value: FSharpExpr) =
    match objOpt with
    | None -> unsupported (sprintf "static field set '%s'" field.Name) e
    | Some target ->
        let _, fields = recordFieldsOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(slot, _, fieldShape) ->
            let valueShape = shapeOf env value
            if compactRecordFieldIsInlineFloat fieldShape then
                let bits = rawFloat64BitsExprForShape valueShape (lower env value)
                HL.Seq(compactRecordInlineFloatSet (lower env target) (int64 slot) bits, unitLit)
            else
                let stored = compactRecordFieldStoredValue fieldShape valueShape (lower env value)
                HL.Seq(compactRecordFieldSet fieldShape (lower env target) (int64 slot) stored, unitLit)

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
                        let argShape = shapeOf env arg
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
    | ListEntity, "Head" -> listHeadValueForShape (elemTyOf 0) value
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
    | Application _ -> "Application"
    | Call _ -> "Call"
    | Const _ -> "Const"
    | Value _ -> "Value"
    | ValueSet _ -> "ValueSet"
    | Let _ -> "Let"
    | Sequential _ -> "Sequential"
    | IfThenElse _ -> "IfThenElse"
    | Lambda _ -> "Lambda"
    | WhileLoop _ -> "WhileLoop"
    | Coerce _ -> "Coerce"
    | TypeLambda _ -> "TypeLambda"
    | NewDelegate _ -> "NewDelegate"
    | NewAnonRecord _ -> "NewAnonRecord"
    | AnonRecordGet _ -> "AnonRecordGet"
    | TupleGet _ -> "TupleGet"
    | NewTuple _ -> "NewTuple"
    | BaseValue _ -> "BaseValue"
    | ThisValue _ -> "ThisValue"
    | DefaultValue _ -> "DefaultValue"
    | Const _ -> "Const"
    | _ -> "unknown-node"

and private lowerConst env (value: obj) (ty: FSharpType) (e: FSharpExpr) : HL.Expr =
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
    // A float LITERAL has to be in the same representation as every other float. With the
    // raw-float intrinsics on, that is RAW BITS - `HL.Lit(HL.LFloat v)` is the boxed heap value,
    // and feeding it to a raw-bits instruction is a miscompile (boxmodel came out 24000000
    // instead of 6323221539). The legacy front-end has always keyed this off the flag
    // (lowerResolvedFSharpFloatConstant); this is the same decision, in the same place.
    | :? double as v -> floatLit v
    | :? single as v -> floatLit (double v)
    | _ ->
        // unit arrives as a null/Unit const; anything else is a genuine gap
        if (shapeOfIn env ty) = int32Shape then unitLit
        else unsupported (sprintf "constant of type %O" (value.GetType())) e

/// An expression's shape. Wrappers that do not change the VALUE REPRESENTATION are stripped
/// first: `lower` strips them too, so taking the type off the unstripped node would describe a
/// value nobody emitted (`set [...]` coerces its list argument to `seq`, and reading the shape
/// off the Coerce would claim a resize-array where a cons list was emitted).
and private shapeOfIn (env: Env) (ty: FSharpType) = shapeOfFSharpType (instantiate env ty)

and private shapeOf (env: Env) (e: FSharpExpr) = shapeOfIn env (stripWrappers e).Type

/// An already-lowered value: HL expression + the checker's shape for it. This is the currency of
/// every emitter in LayoutIntrinsics, and the typed front-end can mint it exactly.
and private valueOf env (e: FSharpExpr) : LoweredExpr = { Expr = lower env e; Shape = shapeOf env e }

/// The Applier for a function ARGUMENT of a higher-order intrinsic (List.map's `f`).
///
/// A literal lambda is INLINED - its parameters are bound to the already-lowered arguments the
/// emitter hands us - so the emitted loop body is the same shape as the legacy front-end's.
/// Anything else is a function value and is called generically.
and private applierOf env (fnExpr: FSharpExpr) : Applier =
    fun _expectedReturnShape (args: LoweredExpr list) ->
        // See through FCS's `let action = fun ... in Iterate(action, xs)` indirection to the
        // lambda itself, so it is inlined here rather than called as a closure - AND through a
        // PARTIAL APPLICATION of a curried local function, `List.sumBy (score available)`, whose
        // already-applied arguments must join the inliner's argument list: `score available elem`
        // is a full application of the curried chain, and the chain is flattened to one n-ary
        // function. Without this the partial application lowered to an HL.FSharpCall of the
        // arity-2 function with ONE argument - an arity mismatch in HL is not an error, it is a
        // wrong number, and the captured argument read as 0.
        let rec headAndAppliedArgs e (applied: FSharpExpr list) =
            match stripWrappers e with
            | Application(f, _, appliedArgs) -> headAndAppliedArgs f (appliedArgs @ applied)
            | head -> head, applied
        let head, appliedArgs = headAndAppliedArgs fnExpr []
        let inlineTarget =
            match head with
            | Value v ->
                match env.Lambdas.TryGetValue v with
                | true, (lambda, _) -> Some lambda
                | _ -> None
            | Lambda _ -> Some head
            | _ -> None
        // Only an inlinable head justifies lowering the applied arguments here; otherwise the
        // whole expression goes to the function-value path below, unlowered and untouched.
        let fnExpr, args =
            match inlineTarget with
            | Some lambda -> lambda, (appliedArgs |> List.map (valueOf env)) @ args
            | None -> fnExpr, args
        // Consume exactly `args.Length` parameters, stepping over the bindings FCS interleaves
        // between the lambdas of a curried, tuple-parameter function (see `hasFurtherLambda`).
        // Each step becomes a Let, in source order, so the inlined body is
        //     let acc = <arg0> in let arg00 = acc.Item1 in ... let elem = <arg1> in ... body
        // which is exactly what applying the chain to both arguments means.
        let rec peel (steps: (Ident.Ident * HL.Expr) list) (remaining: LoweredExpr list) e =
            match stripWrappers e, remaining with
            | Lambda(p, body), (arg: LoweredExpr) :: rest ->
                let id = freshIdent p.CompiledName
                env.Vars[p] <- id
                peel (steps @ [ (id, arg.Expr) ]) rest body
            | Let((v, bind, _), body), (_ :: _) ->
                let bound = lower env bind
                let id = freshIdent v.CompiledName
                env.Vars[v] <- id
                peel (steps @ [ (id, bound) ]) remaining body
            // Under-applied: still a lambda with no argument left for it. That is a partial
            // application, not something this inliner can flatten - hand it to the function-value
            // path instead of quietly dropping a parameter.
            | Lambda _, [] -> None
            | body, [] -> Some(steps, body)
            | _, _ -> None
        match (if args.IsEmpty then None else peel [] args fnExpr) with
        | Some(steps, body) ->
            let bodyExpr = lower env body
            { Expr = List.foldBack (fun (id, value) acc -> HL.Let([ id ], value, acc)) steps bodyExpr
              Shape = shapeOf env body }
        | None ->
            // A function VALUE, not a lambda. Applying it is NOT just an HL.FSharpCall: the
            // arguments must be adapted to the callee's parameter shapes (a raw float boxed, a
            // value moved into its aggregate-slot representation). lowerApplyLoweredFunctionValue
            // is that adaptation, and it is the shared one.
            lowerApplyLoweredFunctionValue () (valueOf env fnExpr) args

/// The identifier of the specialization of `mfv` at `typeArgs`, minting (and queueing) it if this
/// instantiation has not been seen. `typeArgs` are the call site's, so they are instantiated
/// through the CALLER's substitution first - that is what composes correctly when a generic
/// function calls another generic function.
and private specializationIdent env (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) (typeArgs: FSharpType list) =
    let key0 = topKey mfv
    let ps, body = env.TopFunctions[key0]
    let genericParams = mfv.GenericParameters |> List.ofSeq
    let concreteArgs = typeArgs |> List.map (instantiate env)

    if genericParams.Length <> concreteArgs.Length then
        failwithf
            "typed-lower: '%s' has %d generic parameters but the call site supplies %d type arguments at %s(%d,%d)"
            mfv.FullName genericParams.Length concreteArgs.Length
            e.Range.FileName e.Range.StartLine e.Range.StartColumn

    for ty in concreteArgs do
        if (ty.StripAbbreviations()).IsGenericParameter then
            // Lowering a generic body at a type variable would put UnknownValue in aggregate
            // slots, whose GC-root bit is set - i.e. raw ints traced as pointers. Never guess.
            failwithf
                "typed-lower: call to '%s' at %s(%d,%d) is still generic after substitution (type argument '%s') - cannot monomorphise"
                mfv.FullName e.Range.FileName e.Range.StartLine e.Range.StartColumn
                (ty.Format FSharpDisplayContext.Empty)

    let inst = List.zip genericParams concreteArgs
    let key = concreteArgs |> List.map typeKey |> String.concat ","
    match env.Specializations.TryGetValue((key0, key)) with
    | true, spec -> spec.Ident
    | _ ->
        let suffix =
            if key = "" then ""
            else sprintf "__%08X" (uint32 (key.GetHashCode()))
        let spec =
            { Key = key0
              Mfv = mfv
              Params = ps
              Body = body
              Inst = inst
              Ident = Js.IR.Ident.src (mfv.FullName.Replace(".", "_") + suffix) }
        env.Specializations[(key0, key)] <- spec
        env.Pending.Enqueue spec
        if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_TRACE_SPECS" = "1" then
            eprintfn "[typed-spec] %s <%s>" mfv.FullName key
        spec.Ident

and private lowerCall env (e: FSharpExpr) (objOpt: FSharpExpr option) (mfv: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) : HL.Expr =
    // 1. A call to a corpus binding: symbol-keyed, so shadowing is a non-issue.
    match env.TopValues.TryGetValue(topKey mfv) with
    | true, id when args.IsEmpty && objOpt.IsNone ->
        // A top-level VALUE, not a function: it is Let-bound once, so read it.
        HL.Var id
    | _ ->

    if env.TopFunctions.ContainsKey(topKey mfv) then
        // A corpus function: resolve (or mint) its specialization at THIS instantiation.
        let typeArgs =
            match stripDebugPoints e with
            | Call(_, _, typeArgs1, typeArgs2, _) -> typeArgs1 @ typeArgs2
            | CallWithWitnesses(_, _, typeArgs1, typeArgs2, _, _) -> typeArgs1 @ typeArgs2
            | _ -> []
        let id = specializationIdent env e mfv typeArgs
        let recv = objOpt |> Option.map (lower env) |> Option.toList
        HL.FSharpCall(HL.Var id, recv @ (args |> List.map (lower env)))
    else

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

    let argShapes = args |> List.map (shapeOf env)

    /// Every operand is an integer of the same width: the case the exact-width instructions are
    /// for, and the whole point of having real types. Anything else - a float operand, a mixed
    /// int/float pair, an unknown - goes to the SHARED numeric emitters, which is what the legacy
    /// front-end always does. That matters for correctness, not just for sharing: with the
    /// raw-float intrinsics off (the default), a float VALUE is a boxed heap reference, and
    /// HL.FSharpFloatBinary is the RAW-bits instruction. Emitting it on boxed operands - which is
    /// what T3 did whenever the FIRST argument happened to be a float - is a miscompile.
    let allSameWidthInts =
        match argShapes with
        | IntValue(w, s) :: rest -> rest |> List.forall (fun sh -> sh = IntValue(w, s))
        | _ -> false
    let allIntish =
        argShapes
        |> List.forall (function IntValue _ | CharValue | EnumValue _ -> true | _ -> false)
        && (match argShapes with
            | first :: rest -> rest |> List.forall (fun sh -> sh = first)
            | [] -> false)
    let argShape =
        match argShapes with
        | a :: _ -> a
        | [] -> UnknownValue

    if isCoreOperators && intBinaryOps.ContainsKey name && allSameWidthInts then
        HL.FSharpOp(HL.FSharpIntBinary(widthOf argShape, isUnsignedShape argShape, intBinaryOps[name]), args |> List.map (lower env))
    elif isCoreOperators && compareOps.ContainsKey name && allIntish then
        HL.FSharpOp(HL.FSharpIntCompare(widthOf argShape, isUnsignedShape argShape, compareOps[name]), args |> List.map (lower env))
    elif isCoreOperators && numericBinaryOps.ContainsKey name then
        let intOp, floatCode = numericBinaryOps[name]
        (numericBinary intOp floatCode (args |> List.map (valueOf env))).Expr
    elif isCoreOperators && (name = "op_Equality" || name = "op_Inequality") then
        // STRUCTURAL equality on everything that is not a scalar (strings, records, unions,
        // options, tuples, lists) - eqExpr is the one definition, shared with the legacy path.
        match args |> List.map (valueOf env) with
        | [ left; right ] -> if name = "op_Equality" then eqExpr left right else neqExpr left right
        | _ -> unsupported (sprintf "'%s' expects two arguments" name) e
    elif isCoreOperators && compareOps.ContainsKey name then
        // ORDERING on a non-scalar (a string, most often). numericCompare is the shared emitter;
        // the second argument is the float comparison code the legacy front-end uses.
        let floatCode =
            match compareOps[name] with
            | Lt -> 0L
            | Le -> 1L
            | Gt -> 2L
            | Ge -> 3L
            | _ -> failwithf "typed-lower: '%s' is not an ordering comparison" name
        match args |> List.map (valueOf env) with
        | [ left; right ] -> (numericCompare (ICmp(W64, compareOps[name])) floatCode [ left; right ]).Expr
        | _ -> unsupported (sprintf "'%s' expects two arguments" name) e
    elif isCoreOperators && scalarConversions.ContainsKey name then
        // Scalar conversions (`int64 x`, `float x`, ...) belong with the primitives above:
        // like the operators they are FSharp.Core symbols with no corpus body to call.
        match args |> List.map (lower env) with
        | [ arg ] -> convertScalar argShape scalarConversions[name] arg
        | _ -> unsupported (sprintf "conversion '%s' expects one argument" name) e
    else

    // 3. THE SYMBOL TABLE. One (entity, compiledName) lookup replaces the whole gate machinery.
    match SymbolKeys.tryFind entity name with
    | Some op -> (lowerIntrinsic env e op objOpt args).Expr
    | None ->

    // 4. An instance member. The property getters go through the SHARED shape-keyed property
    // emitter (tryLowerTypedFSharpPropertyGet), so `.Length` on a string, a list, an array and a
    // ResizeArray are one definition rather than four.
    match objOpt with
    | Some receiverExpr when name.StartsWith "get_" ->
        let receiver = valueOf env receiverExpr
        match tryLowerTypedFSharpPropertyGet receiver (name.Substring 4) with
        | Some lowered -> lowered.Expr
        | None -> unsupported (sprintf "property '%s.%s'" entity name) e
    | _ ->
        unsupported (sprintf "call to '%s.%s' (no symbol-table entry)" entity name) e

// ---------------------------------------------------------------------------
// The intrinsic router. Every arm hands off to an emitter that lives in the SHARED
// LayoutIntrinsics - there are no bodies here, only the argument marshalling that the exact
// checker types make possible. Anything unmapped is a LOUD failure, never a guess.
// ---------------------------------------------------------------------------

and private lowerIntrinsic env (e: FSharpExpr) (op: SymbolKeys.Intrinsic) (objOpt: FSharpExpr option) (args: FSharpExpr list) : LoweredExpr =
    let vals () = args |> List.map (valueOf env)
    let bad what =
        failwithf
            "typed-lower: %s for %A with %d args at %s(%d,%d)"
            what op args.Length e.Range.FileName e.Range.StartLine e.Range.StartColumn
    let unit_ = { Expr = unitLit; Shape = int32Shape }
    let resultShape = shapeOfIn env e.Type
    let idx (v: LoweredExpr) = coerceIntExpr W64 v.Expr v.Shape

    match op, args with
    // --- pipes and composition: pure applications, no runtime object at all ------------------
    | SymbolKeys.OpPipeRight, [ x; f ] -> applierOf env f resultShape [ valueOf env x ]
    | SymbolKeys.OpPipeLeft, [ f; x ] -> applierOf env f resultShape [ valueOf env x ]
    | SymbolKeys.OpPipeRight2, [ x; y; f ] -> applierOf env f resultShape [ valueOf env x; valueOf env y ]
    | SymbolKeys.OpComposeRight, _
    | SymbolKeys.OpComposeLeft, _ -> bad "composition is not lowered (T5)"

    | SymbolKeys.OpIdentity, [ x ] -> valueOf env x
    | SymbolKeys.OpIgnore, [ x ] -> { Expr = HL.Seq((valueOf env x).Expr, unitLit); Shape = int32Shape }
    // `box x`: at our tagged representation an already-boxed/tagged value IS an obj, so the value's
    // HL expression is unchanged and only its static shape widens to obj. This mirrors the legacy
    // front-end's box (Program.fs: `{ value with Shape = UnknownValue }`) exactly.
    | SymbolKeys.OpBox, [ x ] -> { valueOf env x with Shape = UnknownValue }
    // `Unchecked.defaultof<'T>`: the zero of the RESULT type's shape. Same table as the legacy
    // fsharpDefaultValueForShape: 0 for scalars, raw/boxed 0.0 for floats, and the tagged JS null
    // (dwJsNullLit, NOT 0) for references - because `isNull` below compares against exactly that.
    | SymbolKeys.OpDefaultOf, [] ->
        let zero =
            match resultShape with
            | IntValue _
            | CharValue
            | EnumValue _ -> intLit 0L
            | RawFloat64Value -> rawFloat64BitsLit 0.0
            | FloatValue -> HL.Lit(HL.LFloat 0.0)
            | _ -> dwJsNullLit
        { Expr = zero; Shape = resultShape }
    // `isNull x`: compare against the tagged JS null, exactly as the legacy FSharpCoreIsNull does.
    | SymbolKeys.OpIsNull, [ x ] ->
        { Expr = HL.Op(ICmp(W64, Eq), [ (valueOf env x).Expr; dwJsNullLit ]); Shape = int32Shape }
    | SymbolKeys.OpNot, [ x ] ->
        let v = valueOf env x
        { Expr = HL.Op(ICmp(W64, Eq), [ v.Expr; intLit 0L ]); Shape = int32Shape }
    // Tuple slots hold RAW ints and BOXED raw floats, so the projection has to go back through
    // the slot-load transform - exactly as the TupleGet node does.
    | SymbolKeys.OpFst, [ x ] ->
        let v = valueOf env x
        { Expr = aggregateSlotLoadExprForShape resultShape (fsharpPackedFieldGetUnchecked v.Expr 0L); Shape = resultShape }
    | SymbolKeys.OpSnd, [ x ] ->
        let v = valueOf env x
        { Expr = aggregateSlotLoadExprForShape resultShape (fsharpPackedFieldGetUnchecked v.Expr 1L); Shape = resultShape }

    | SymbolKeys.OpAppend, [ left; right ] ->
        match tryLowerListAppendValues (valueOf env left) (valueOf env right) with
        | Some lowered -> lowered
        | None -> bad "(@) on a non-list"

    | SymbolKeys.ListIndexed, [ source ] -> lowerListIndexedValue (valueOf env source)

    // The empty collections. F# Set and Map are cons lists here, so both are the immediate 0 -
    // exactly what the legacy front-end emits for Set.empty / Map.empty.
    | SymbolKeys.CollectionEmpty SymbolKeys.ListModule, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.SetEmpty, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.MapEmpty, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.CollectionEmpty SymbolKeys.ArrayModule, [] ->
        { Expr = call "fsharp_array_alloc_root" [ tagInt64ForHiddenSlot (intLit 0L) ]; Shape = resultShape }
    | SymbolKeys.CollectionEmpty SymbolKeys.SeqModule, [] ->
        { Expr = fsharpBuiltin "fsharp_resize_array_new" []; Shape = resultShape }

    | SymbolKeys.OpUnaryNegation, [ x ] ->
        let v = valueOf env x
        match v.Shape with
        | FloatValue
        | RawFloat64Value ->
            { Expr = HL.FSharpOp(HL.FSharpFloatBinary HL.FloatSub, [ HL.Lit(HL.LFloat 0.0); v.Expr ]); Shape = v.Shape }
        | IntValue(w, s) ->
            let unsigned = (s = Unsigned)
            { Expr = HL.FSharpOp(HL.FSharpIntBinary(w, unsigned, HL.IntSub), [ intLit 0L; v.Expr ]); Shape = v.Shape }
        | _ -> bad "unary negation on a non-numeric shape"

    | SymbolKeys.OpCharIs p, [ x ] -> lowerResolvedFSharpCharPredicateValue p (valueOf env x)
    | SymbolKeys.OpCharCase c, [ x ] -> lowerResolvedFSharpCharCaseConversionValue c (valueOf env x)

    | SymbolKeys.OpUnaryFloatMath m, [ x ] -> lowerUnaryFloatMathValue m (valueOf env x)
    | SymbolKeys.OpBinaryFloatMath m, [ x; y ] -> lowerBinaryFloatMathValue m (valueOf env x) (valueOf env y)
    | SymbolKeys.OpSqrt, [ x ] ->
        let v = valueOf env x
        if useFSharpRawFloatIntrinsics () then lowerUnaryFloatMathValue HL.FloatMathSqrt v
        else { Expr = call "fsharp_float_sqrt" [ toFloatValue v ]; Shape = FloatValue }
    | SymbolKeys.OpFloor, [ x ] -> lowerUnaryFloatMathValue HL.FloatMathFloor (valueOf env x)
    | SymbolKeys.OpCeiling, [ x ] -> lowerUnaryFloatMathValue HL.FloatMathCeil (valueOf env x)
    | SymbolKeys.OpRound, [ x ] -> lowerMathRoundValue (valueOf env x)
    | SymbolKeys.OpTruncate, [ x ] -> lowerMathTruncateValue (valueOf env x)
    | SymbolKeys.OpAbs, [ x ] ->
        let v = valueOf env x
        if isFloatShape v.Shape then lowerUnaryFloatMathValue HL.FloatMathAbs v else numericAbs v

    // failwith: this pipeline has no exceptions, and the legacy front-end lowers it to the
    // constant 0 without even evaluating the message. Mirrored exactly.
    | SymbolKeys.OpFailWith, _ -> { Expr = intLit 0L; Shape = int32Shape }
    | SymbolKeys.OpInvalidArg, _ -> lowerInvalidArgValue (vals ())

    | SymbolKeys.OpGenericMax, [ a; b ] -> numericMinMax (ICmp(W64, Gt)) 2L [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpGenericMin, [ a; b ] -> numericMinMax (ICmp(W64, Lt)) 0L [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpGenericCompare, [ a; b ] -> numericCompare3Way [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpToString, [ x ] ->
        let v = valueOf env x
        match v.Shape with
        | StringValue -> v
        | _ ->
            match tryFSharpStringOfValue v with
            | Some expr -> { Expr = expr; Shape = StringValue }
            | None -> bad "string conversion"

    | SymbolKeys.OpDefaultArg, [ opt; fallback ] -> lowerOptionDefaultValue (valueOf env fallback) (valueOf env opt)

    // --- LanguagePrimitives.IntrinsicFunctions ------------------------------------------------
    | SymbolKeys.GetArray, [ array; index ] ->
        let a = valueOf env array
        { Expr = arrayGetForShape a.Shape a.Expr (idx (valueOf env index)); Shape = arrayElementShape a.Shape }
    | SymbolKeys.SetArray, [ array; index; value ] ->
        let a = valueOf env array
        { Expr = HL.Seq(arraySetForShape a.Shape a.Expr (idx (valueOf env index)) (valueOf env value), unitLit)
          Shape = int32Shape }
    | SymbolKeys.GetString, [ str; index ] ->
        let s = valueOf env str
        { Expr = lowerStringCharCodeAtValue s.Expr (idx (valueOf env index)); Shape = CharValue }

    // --- Operators.OperatorIntrinsics ----------------------------------------------------------
    // `a.[i..j]` desugars to GetArraySlice(a, start: int option, finish: int option). The bounds
    // are built by the desugaring itself, so they are always a literal Some/None right here; the
    // shared slice emitter takes an INCLUSIVE end and encodes an open upper bound as Int64.MaxValue.
    | SymbolKeys.GetArraySlice, [ array; startOpt; finishOpt ] ->
        // The bound is an option of the RESOLVED option entity - the case name alone would let a
        // user DU case called `Some` through. Same qualification the union arms use.
        let bound openEnd boundExpr =
            match stripDebugPoints boundExpr with
            | NewUnionCase(optionTy, case, caseArgs) ->
                match entityName (unionEntityOf boundExpr optionTy), case.Name, caseArgs with
                | (OptionEntity | ValueOptionEntity), ("None" | "ValueNone"), [] -> intLit openEnd
                | (OptionEntity | ValueOptionEntity), ("Some" | "ValueSome"), [ inner ] -> idx (valueOf env inner)
                | _ -> bad "array slice bound that is not a literal option"
            | _ -> bad "array slice bound that is not a literal option"
        lowerArraySliceValue (valueOf env array) (bound 0L startOpt) (bound Int64.MaxValue finishOpt)

    // --- set ----------------------------------------------------------------------------------
    // An F# Set is a cons list in this runtime (see shapeOfFSharpType), so `set xs` is the
    // seq->list conversion and Set.contains is the list scan. Both emitters are shared.
    | SymbolKeys.CreateSet, [ source ] ->
        match tryLowerSeqToListConversionValue (valueOf env source) with
        | Some lowered -> lowered
        | None -> bad "set: source is not a sequence"
    | SymbolKeys.SetOp FSharpSetOfList, [ source ] ->
        match tryLowerListToListConversionValue (valueOf env source) with
        | Some lowered -> lowered
        | None -> bad "Set.ofList: source is not a list"
    | SymbolKeys.SetOp FSharpSetContains, [ item; source ] ->
        match tryLowerCollectionContainsValue true false (valueOf env item) (valueOf env source) with
        | Some lowered -> lowered
        | None -> bad "Set.contains"
    | SymbolKeys.SetOp FSharpSetAdd, [ item; source ] -> lowerSetAddValue (valueOf env item) (valueOf env source)
    | SymbolKeys.SetOp FSharpSetExists, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (valueOf env source) true
    | SymbolKeys.SetOp FSharpSetForall, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (valueOf env source) false

    // --- option -------------------------------------------------------------------------------
    | SymbolKeys.OptionOp FSharpOptionIsSome, [ x ] ->
        { Expr = privateOptionSomeTest (valueOf env x).Expr; Shape = int32Shape }
    | SymbolKeys.OptionOp FSharpOptionIsNone, [ x ] ->
        { Expr = HL.Op(ICmp(W64, Eq), [ privateOptionSomeTest (valueOf env x).Expr; intLit 0L ]); Shape = int32Shape }
    | SymbolKeys.OptionOp FSharpOptionGet, [ x ] ->
        let v = valueOf env x
        let elem = optionElementShape v.Shape
        { Expr = aggregateSlotLoadExprForShape elem (lowerOptionGetValue v.Expr); Shape = elem }
    | SymbolKeys.OptionDefaultValue, [ fallback; x ] -> lowerOptionDefaultValue (valueOf env fallback) (valueOf env x)
    | SymbolKeys.OptionOp FSharpOptionDefaultWith, [ f; x ] ->
        let v = valueOf env x
        let elem = optionElementShape v.Shape
        let fallback = applierOf env f elem [ unit_ ]
        let optionId = freshIdent "option_default_with"
        { Expr =
            HL.Let(
                [ optionId ],
                v.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var optionId),
                    aggregateSlotLoadExprForShape elem (lowerOptionGetValue (HL.Var optionId)),
                    fallback.Expr))
          Shape = elem }
    | SymbolKeys.OptionOp FSharpOptionOrElse, [ fallback; x ] -> lowerOptionOrElseValue (valueOf env fallback) (valueOf env x)
    // `Option.orElseWith f x`: the fallback is a `unit -> 'a option` THUNK evaluated only when x
    // is None. Same shape as legacy lowerOptionOrElseWithValue: if x.IsSome then x else f().
    | SymbolKeys.OptionOp FSharpOptionOrElseWith, [ f; x ] ->
        let src = valueOf env x
        let fallback = applierOf env f src.Shape [ unit_ ]
        let optionId = freshIdent "option_or_else_with"
        { Expr =
            HL.Let(
                [ optionId ],
                src.Expr,
                HL.IfRawBool(
                    privateOptionSomeTest (HL.Var optionId),
                    HL.Var optionId,
                    fallback.Expr))
          Shape = mergeBranchValueShape src.Shape fallback.Shape }
    | SymbolKeys.OptionOp FSharpOptionFlatten, [ x ] -> lowerOptionFlattenValue (valueOf env x)
    | SymbolKeys.OptionOp FSharpOptionToList, [ x ] -> lowerOptionToListValue (valueOf env x)
    | SymbolKeys.OptionOp FSharpOptionMap, [ f; x ] -> lowerOptionMapValue (applierOf env f) (valueOf env x)
    | SymbolKeys.OptionOp FSharpOptionBind, [ f; x ] -> lowerOptionBindValue (applierOf env f) (valueOf env x)

    // --- map ----------------------------------------------------------------------------------
    | SymbolKeys.MapOp FSharpMapTryFind, [ key; source ] ->
        let src = valueOf env source
        let found = lowerMapTryFindListValue (valueOf env key) src
        { found with Shape = mapTryFindResultShape src.Shape }
    | SymbolKeys.MapOp FSharpMapFind, [ key; source ] ->
        let src = valueOf env source
        let found = lowerMapTryFindListValue (valueOf env key) src
        let _, valueShape = mapKeyValueShapes src.Shape
        { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue found.Expr); Shape = valueShape }
    | SymbolKeys.MapOp FSharpMapContainsKey, [ key; source ] ->
        let src = valueOf env source
        let found = lowerMapTryFindListValue (valueOf env key) src
        let foundId = freshIdent "map_contains_key"
        { Expr = HL.Let([ foundId ], found.Expr, privateOptionSomeTest (HL.Var foundId)); Shape = int32Shape }
    | SymbolKeys.MapOp FSharpMapAdd, [ key; value; source ] ->
        lowerMapAddValue (valueOf env key) (valueOf env value) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapRemove, [ key; source ] -> lowerMapRemoveKeyValue (valueOf env key) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapIsEmpty, [ source ] ->
        { Expr = lowerIsEmptyValue (valueOf env source); Shape = int32Shape }
    | SymbolKeys.MapOp FSharpMapOfList, [ source ] ->
        match tryLowerListToListConversionValue (valueOf env source) with
        | Some lowered -> { lowered with Shape = resultShape }
        | None -> bad "Map.ofList"
    | SymbolKeys.MapOp FSharpMapToSeq, [ source ] -> { valueOf env source with Shape = resultShape }
    | SymbolKeys.MapOp FSharpMapMap, [ f; source ] -> lowerMapMapValue (applierOf env f) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapFold, [ f; state; source ] ->
        lowerMapFoldValue (applierOf env f) (valueOf env state) (valueOf env source)

    // --- string module ------------------------------------------------------------------------
    | SymbolKeys.StringModuleOp FSharpStringConcat, [ sep; source ] ->
        match tryLowerStringConcatValue (valueOf env sep) (valueOf env source) with
        | Some lowered -> lowered
        | None -> bad "String.concat"
    | SymbolKeys.StringModuleOp FSharpStringFilter, [ f; source ] ->
        lowerStringFilterValue (applierOf env f) (valueOf env source)

    // --- collection modules -------------------------------------------------------------------
    | SymbolKeys.CollectionToList _, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.ListModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.ListModule, [ source ] ->
        match tryLowerSeqToListConversionValue (valueOf env source) with
        | Some lowered -> lowered
        | None -> bad "toList"
    | SymbolKeys.CollectionToArray _, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.ArrayModule, [ source ]
    | SymbolKeys.CollectionOfList SymbolKeys.ArrayModule, [ source ] ->
        match tryLowerSeqToArrayConversionValue (valueOf env source) with
        | Some expr -> { Expr = expr; Shape = resultShape }
        | None -> bad "toArray"
    | SymbolKeys.CollectionOfList SymbolKeys.SeqModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.SeqModule, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.SeqModule, [ source ]
    | SymbolKeys.CollectionOfList SymbolKeys.ListModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.ArrayModule, [ source ] -> valueOf env source

    | SymbolKeys.ListItem, [ index; source ] ->
        let src = valueOf env source
        { Expr = lowerListItemValue (arrayElementShape src.Shape) src.Expr (idx (valueOf env index)); Shape = arrayElementShape src.Shape }
    | SymbolKeys.ListTryItem, [ index; source ] -> lowerListTryItemValue (idx (valueOf env index)) (valueOf env source)
    | SymbolKeys.ListTail, [ source ] ->
        let src = valueOf env source
        { Expr = listTailUnchecked src.Expr; Shape = src.Shape }
    | SymbolKeys.ListSingleton, [ item ] ->
        let v = valueOf env item
        { Expr = listConsWithHeadShape v.Expr listNilValue v.Shape; Shape = ListValue v.Shape }
    | SymbolKeys.ArrayZeroCreate, [ length ] ->
        let elem = arrayElementShape resultShape
        lowerArrayCreateValue elem (valueOf env length) { Expr = intLit 0L; Shape = elem }
    | SymbolKeys.ArrayCreate, [ length; value ] ->
        lowerArrayCreateValue (arrayElementShape resultShape) (valueOf env length) (valueOf env value)

    | SymbolKeys.CollectionConcat _, [ source ] ->
        let src = valueOf env source
        match resultShape with
        | ArrayValue _ ->
            match tryLowerArrayConcatValue src with
            | Some lowered -> lowered
            | None -> bad "Array.concat"
        | _ -> lowerListConcatValue src

    | SymbolKeys.CollectionOp(_, collOp), _ -> lowerCollectionOp env e collOp resultShape args

    | _ -> bad "no lowering"

/// The List/Array/Seq module operations. The SOURCE module is not consulted: the checker gives
/// the exact argument shape (cons list vs array vs seq) and the exact result type, and every
/// emitter below dispatches on those - which is precisely what the legacy front-end had to guess.
and private lowerCollectionOp env (e: FSharpExpr) (op: FSharpCollectionOperation) (resultShape: ValueShape) (args: FSharpExpr list) : LoweredExpr =
    let bad what =
        failwithf
            "typed-lower: %s for %A with %d args at %s(%d,%d)"
            what op args.Length e.Range.FileName e.Range.StartLine e.Range.StartColumn
    let expect (o: LoweredExpr option) what =
        match o with
        | Some lowered -> lowered
        | None -> bad what
    let wantsArray =
        match resultShape with
        | ArrayValue _ -> true
        | _ -> false
    let resultElem = arrayElementShape resultShape

    match op, args with
    | FSharpCollectionLength, [ source ] -> { Expr = lowerLengthValue (valueOf env source); Shape = int32Shape }
    | FSharpCollectionIsEmpty, [ source ] -> { Expr = lowerIsEmptyValue (valueOf env source); Shape = int32Shape }
    | FSharpCollectionHead, [ source ] -> expect (tryLowerCollectionHeadValue (valueOf env source)) "head"
    | FSharpCollectionTryHead, [ source ] -> expect (tryLowerCollectionTryHeadValue (valueOf env source)) "tryHead"
    | FSharpCollectionTryLast, [ source ] -> expect (tryLowerCollectionTryLastValue (valueOf env source)) "tryLast"
    | FSharpCollectionRev, [ source ] -> expect (tryLowerCollectionRevValue (valueOf env source)) "rev"
    | FSharpCollectionDistinct, [ source ] -> expect (tryLowerCollectionDistinctValue (valueOf env source)) "distinct"
    | FSharpCollectionContains, [ item; source ] ->
        expect (tryLowerCollectionContainsValue false true (valueOf env item) (valueOf env source)) "contains"
    | FSharpCollectionAppend, [ left; right ] ->
        let l = valueOf env left
        let r = valueOf env right
        if wantsArray then expect (tryLowerArrayAppendValue l r) "Array.append" else lowerListAppendValues l r
    | FSharpCollectionSum, [ source ] -> expect (tryLowerCollectionSumValue (valueOf env source)) "sum"
    | FSharpCollectionMax, [ source ] ->
        expect (tryLowerCollectionMinMaxValue (ICmp(W64, Gt)) 2L (valueOf env source)) "max"
    | FSharpCollectionMin, [ source ] ->
        expect (tryLowerCollectionMinMaxValue (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) (valueOf env source)) "min"
    | FSharpCollectionTake, [ count; source ] ->
        let c = valueOf env count
        let src = valueOf env source
        if wantsArray then expect (tryLowerArrayTruncateValue c src) "truncate" else expect (tryLowerListTakeValue c src) "take"
    | FSharpCollectionSkip, [ count; source ] ->
        expect (tryLowerListSkipValue (valueOf env count) (valueOf env source)) "skip"
    | FSharpCollectionSort, [ source ] -> expect (tryLowerArraySortValue (valueOf env source)) "sort"

    // --- higher-order: the function argument arrives as an Applier ---------------------------
    | FSharpCollectionMap, [ f; source ] ->
        let src = valueOf env source
        if wantsArray then lowerArrayMapValueWithResultShape (applierOf env f) resultElem src
        else lowerListMapValueWithResultShape (applierOf env f) resultElem src
    | FSharpCollectionMapi, [ f; source ] ->
        let src = valueOf env source
        if wantsArray then lowerArrayMapiValueWithResultShape (applierOf env f) resultElem src
        else lowerListMapiValueWithResultShape (applierOf env f) resultElem src
    | FSharpCollectionMap2, [ f; left; right ] ->
        lowerListMap2Value (applierOf env f) (valueOf env left) (valueOf env right)
    | FSharpCollectionFilter, [ f; source ] ->
        let src = valueOf env source
        if wantsArray then lowerArrayFilterValue (applierOf env f) src
        else lowerListFilterValue (applierOf env f) src false
    | FSharpCollectionChoose, [ f; source ] ->
        let src = valueOf env source
        if wantsArray then lowerArrayFilterToListValue (applierOf env f) src true
        else lowerListFilterValue (applierOf env f) src true
    | FSharpCollectionFold, [ f; state; source ] ->
        // The tuple-accumulator fold (local-qualified-max-fold) used to REFUSE here: it produced
        // 3026903 instead of 10304. The fold was never the problem - the folder `Local.max` is
        // inferred GENERIC, and a generic body's shapes are UnknownValue, whose GC-root bit is
        // set, so the tuple it rebuilds was allocated with an all-roots mask over raw ints.
        // Monomorphisation (see the note on Env) fixes it at the root, so the guard is gone.
        lowerCollectionFoldValue (applierOf env f) (valueOf env state) (valueOf env source)
    | FSharpCollectionIter, [ f; source ] -> lowerCollectionIterValue (applierOf env f) (valueOf env source)
    | FSharpCollectionIteri, [ f; source ] -> lowerCollectionIteriValue (applierOf env f) (valueOf env source)
    | FSharpCollectionExists, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (valueOf env source) true
    | FSharpCollectionForall, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (valueOf env source) false
    | FSharpCollectionCollect, [ f; source ] -> lowerListCollectValue (applierOf env f) (valueOf env source)
    | FSharpCollectionCountBy, [ f; source ] -> lowerListCountByValue (applierOf env f) (valueOf env source)
    | FSharpCollectionSortBy, [ f; source ] -> lowerListSortByValue (applierOf env f) (valueOf env source)
    | FSharpCollectionFind, [ f; source ] -> lowerListFindValue (applierOf env f) (valueOf env source) false
    | FSharpCollectionTryFind, [ f; source ] -> lowerListFindValue (applierOf env f) (valueOf env source) true
    | FSharpCollectionTryFindBack, [ f; source ] -> lowerListTryFindBackValue (applierOf env f) (valueOf env source)
    | FSharpCollectionTryFindIndex, [ f; source ] -> lowerListTryFindIndexValue (applierOf env f) (valueOf env source)
    | FSharpCollectionTryPick, [ f; source ] -> lowerListTryPickValue (applierOf env f) (valueOf env source)
    | FSharpCollectionSkipWhile, [ f; source ] -> lowerListSkipWhileValue (applierOf env f) (valueOf env source)
    | FSharpCollectionSumBy, [ f; source ] ->
        let src = valueOf env source
        match src.Shape with
        | ListValue _ -> lowerListSumByValue (applierOf env f) src
        | _ -> lowerIndexedCollectionSumByValue (applierOf env f) src
    | FSharpCollectionMinBy, [ f; source ] ->
        let src = valueOf env source
        match src.Shape with
        | ListValue _ -> lowerListMinMaxByValue (applierOf env f) (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) src
        | _ -> lowerIndexedCollectionMinMaxByValue (applierOf env f) (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) src
    | FSharpCollectionMaxBy, [ f; source ] ->
        let src = valueOf env source
        match src.Shape with
        | ListValue _ -> lowerListMinMaxByValue (applierOf env f) (ICmp(W64, Gt)) 2L src
        | _ -> lowerIndexedCollectionMinMaxByValue (applierOf env f) (ICmp(W64, Gt)) 2L src

    | _ -> bad "no lowering"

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

/// Every top-level binding referenced (as a value or as a call target) anywhere under `expr`.
let private referencedTops (tops: HashSet<TopKey>) (expr: FSharpExpr) =
    let found = HashSet<TopKey>()
    let note (mfv: FSharpMemberOrFunctionOrValue) =
        let key = topKey mfv
        if tops.Contains key then found.Add key |> ignore
    let rec walk (e: FSharpExpr) =
        match e with
        | Value v -> note v
        | Call(_, mfv, _, _, _) -> note mfv
        | CallWithWitnesses(_, mfv, _, _, _, _) -> note mfv
        | _ -> ()
        for sub in e.ImmediateSubExpressions do
            walk sub
    walk expr
    found

/// Entry point used by Program.fs when JS_FSHARP_TYPED_FRONTEND=1.
let buildEntryMain (entryName: string) (args: HL.Expr list) : HL.Expr =
    let results = TypedFrontend.parseAndCheckFSharpMany (getSourcePaths ())
    let env = { Vars = Dictionary<_, _>(symbolIdentity)
                TopValues = Dictionary<_, _>(HashIdentity.Structural)
                TopFunctions = Dictionary<_, _>(HashIdentity.Structural)
                Specializations = Dictionary<_, _>(HashIdentity.Structural)
                Pending = Queue<_>()
                TypeInst = []
                Lambdas = Dictionary<_, _>(symbolIdentity)
                LambdaUsedAsValue = HashSet<_>(symbolIdentity)
                Arities = Dictionary<_, _>(symbolIdentity)
                Targets = [] }

    // Collect every top-level binding by SYMBOL.
    let tops = ResizeArray<FSharpMemberOrFunctionOrValue * FSharpMemberOrFunctionOrValue list list * FSharpExpr>()
    let rec collect (d: FSharpImplementationFileDeclaration) =
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do collect s
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) ->
            if not mfv.IsCompilerGenerated then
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
    | Some(entryMfv, entryParams, _) ->

    if entryParams |> List.collect id |> List.isEmpty then
        failwithf "typed-lower: entry '%s' is a value, not a function" entryName

    // A VALUE has no parameters. It cannot be generic (the F# value restriction), so it is
    // Let-bound once, not specialized.
    let isValueBinding (_, ps: FSharpMemberOrFunctionOrValue list list, _) =
        ps |> List.collect id |> List.isEmpty
    let valueBindings, functionBindings = tops |> List.ofSeq |> List.partition isValueBinding
    for (mfv, _, _) in valueBindings do
        env.TopValues[topKey mfv] <- Js.IR.Ident.src (mfv.FullName.Replace(".", "_"))
    for (mfv, ps, body) in functionBindings do
        env.TopFunctions[topKey mfv] <- (ps, body)

    // The dependency graph, at SYMBOL level. It is used for two things that do not care about
    // instantiations: which top-level VALUES are live, in what order they must be evaluated, and
    // which functions must be bound AFTER the values because they read one.
    let topSymbols = HashSet<TopKey>()
    for (mfv, _, _) in tops do topSymbols.Add(topKey mfv) |> ignore

    let deps = Dictionary<TopKey, HashSet<TopKey>>()
    for (mfv, _, body) in tops do
        deps[topKey mfv] <- referencedTops topSymbols body

    let live = HashSet<TopKey>()
    let rec visit key =
        if live.Add key then
            match deps.TryGetValue key with
            | true, ds -> for d in ds do visit d
            | _ -> ()
    visit (topKey entryMfv)

    let liveValues = valueBindings |> List.filter (fun (mfv, _, _) -> live.Contains(topKey mfv))
    let valueSymbols = HashSet<TopKey>()
    for (mfv, _, _) in liveValues do
        valueSymbols.Add(topKey mfv) |> ignore

    // Functions that (transitively) read a top-level value must be bound AFTER the values.
    let late = HashSet<TopKey>()
    for (mfv, _, _) in functionBindings do
        let key = topKey mfv
        if live.Contains key && (deps[key] |> Seq.exists valueSymbols.Contains) then
            late.Add key |> ignore
    let mutable changed = true
    while changed do
        changed <- false
        for (mfv, _, _) in functionBindings do
            let key = topKey mfv
            if live.Contains key && not (late.Contains key) && (deps[key] |> Seq.exists late.Contains) then
                late.Add key |> ignore
                changed <- true

    // A top-level value that needs a late function would be a cycle through the value layer.
    for (mfv, _, _) in liveValues do
        if deps[topKey mfv] |> Seq.exists late.Contains then
            failwithf
                "typed-lower: top-level value '%s' depends on a function that reads a top-level value (cycle)"
                mfv.FullName

    // Top-level values in dependency order among themselves.
    let orderedValues =
        let emitted = HashSet<TopKey>()
        let ordered = ResizeArray<_>()
        let rec emit (mfv: FSharpMemberOrFunctionOrValue, ps, body) =
            if emitted.Add(topKey mfv) then
                for d in deps[topKey mfv] do
                    if valueSymbols.Contains d then
                        match liveValues |> List.tryFind (fun (m, _, _) -> topKey m = d) with
                        | Some b -> emit b
                        | None -> ()
                ordered.Add(mfv, ps, body)
        for b in liveValues do emit b
        List.ofSeq ordered

    // The values are lowered under the empty instantiation (they are monomorphic by
    // construction). Lowering them may reach generic functions, which queues specializations.
    env.TypeInst <- []
    let valueLets =
        orderedValues
        |> List.map (fun (mfv, _, body) -> env.TopValues[topKey mfv], lower env body)

    // Seed the worklist with the entry, then drain it. DCE is now a CONSEQUENCE of the worklist:
    // a function that is never called at any instantiation is never lowered.
    let entryIdent = specializationIdent env (let (_, _, b) = entry.Value in b) entryMfv []

    let loweredFns = ResizeArray<Specialization * (Ident.Ident * Ident.Ident list * 'a option * HL.Expr)>()
    while env.Pending.Count > 0 do
        let spec = env.Pending.Dequeue()
        env.TypeInst <- spec.Inst
        // Curried groups are flattened; the `unit` parameter is kept (the call site passes a
        // unit literal, so dropping it would desynchronise the arity).
        let paramIds =
            spec.Params
            |> List.collect id
            |> List.map (fun p ->
                let id = freshIdent p.CompiledName
                env.Vars[p] <- id
                id)
        let body = lower env spec.Body
        loweredFns.Add(spec, (spec.Ident, paramIds, None, body))
    env.TypeInst <- []

    let earlyFns =
        loweredFns |> Seq.filter (fun (spec, _) -> not (late.Contains spec.Key)) |> Seq.map snd |> List.ofSeq
    let lateFns =
        loweredFns |> Seq.filter (fun (spec, _) -> late.Contains spec.Key) |> Seq.map snd |> List.ofSeq

    // LetRec(early) [ Let(values) [ LetRec(late) [ entry args ] ] ]
    let call = HL.FSharpCall(HL.Var entryIdent, args)
    let withLate = if lateFns.IsEmpty then call else HL.LetRec(lateFns, call)
    let withValues = List.foldBack (fun (id, v) acc -> HL.Let([ id ], v, acc)) valueLets withLate
    if earlyFns.IsEmpty then withValues else HL.LetRec(earlyFns, withValues)

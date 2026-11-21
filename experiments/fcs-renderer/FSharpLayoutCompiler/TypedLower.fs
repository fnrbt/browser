/// T3: typed lowering skeleton. FSharpExpr (the FCS TYPED tree) -> HighLang.
///
/// The point of this file is `shapeOfFSharpType`: every expression node carries a real
/// `FSharpExpr.Type`, so shapes are READ off the checker instead of being inferred by the
/// legacy 43-case fixpoint (Program.fs `inferExprShape`, ~996 lines, iteration limit 4).
///
/// This is the front-end of every path (Program.fs `buildHighLangEntry`, `buildTypedWholeFile`).
///
/// Anything not handled raises `failwithf "typed-lower: unsupported ..."` - there are NO silent
/// fallbacks, because a silent fallback is exactly the bug factory this migration exists to
/// kill. JS_FSHARP_TYPED_COLLECT_GAPS=1 lists every unsupported construct reachable from an
/// entry in one run instead of stopping at the first.
///
/// Beyond the scalar/aggregate/intrinsic core this file lowers: exceptions (try/with,
/// try/finally, failwith/raise/reraise, `:? T` on an exception - see EXCEPTION VALUES), classes
/// with a primary constructor (see Classes), `lazy`, ref cells (see CELLS), closures and
/// module-level values that hold raw scalars (see CAPTURES, MODULE-LEVEL VALUES), structural
/// equality / comparison (see STRUCTURAL EQUALITY AND COMPARISON), Set and Map (see SETS AND
/// MAPS), structural `hash` and identity `PhysicalHash` (see HASHING), and `sprintf` /
/// `failwithf` (see PRINTF).
///
/// The whole lowering runs in LayoutEmit's exact-integer mode: every F# integer type keeps
/// every bit in every container (LayoutEmit: EXACT INTEGERS).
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
module Ops = Js.FSharpBackend.Ops
module StringOps = Js.FSharpBackend.StringOps
module FieldOps = Js.FSharpBackend.FieldOps

/// The source paths of the corpus currently being compiled (Program.fs `setFSharpSources`).
let mutable private sourcePaths: string list = []

let setSourcePaths (paths: string list) = sourcePaths <- paths
let getSourcePaths () = sourcePaths

let mutable private jsInteropUsed = false
let usedJsInterop () = jsInteropUsed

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

let private floatShape () =
    RawFloat64Value

/// A float literal: its raw bits.
let private floatLit (value: float) =
    rawFloat64BitsLit value

/// A structural key for a fully-instantiated type. Two instantiations with the same key compile
/// to the same code, so they share a specialization. It is NOT the ValueShape: `bool` and `int`
/// have the same shape but are different types to the checker (overload resolution, printf),
/// so they are not merged.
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

/// The checker type behind each NOMINAL shape (record / union / class / Choice), recorded when
/// the shape is taken. Structural equality, comparison and the Set / Map order are generated from
/// shapes - that is what the shared emitters hand over - and need the fields, which only the type
/// has. A generic union's shape carries its instantiation in the name, so two instantiations are
/// two entries.
let private nominalTypes = Dictionary<ValueShape, FSharpType>(HashIdentity.Structural)

let private rememberNominal (ty: FSharpType) (shape: ValueShape) : ValueShape =
    if not (nominalTypes.ContainsKey shape) then nominalTypes[shape] <- ty
    shape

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
    | "Microsoft.FSharp.Core.FSharpChoice`5" -> ChoiceValue(args ()) |> rememberNominal ty
    | "System.Lazy`1" | "Microsoft.FSharp.Control.Lazy`1" -> LazyValue(arg0 ())
    | "Microsoft.FSharp.Collections.FSharpList`1" -> ListValue(arg0 ())
    | "Microsoft.FSharp.Collections.FSharpMap`2" ->
        // Exact key/value types: the untyped MapValue is never produced here.
        match args () with
        | k :: v :: _ -> TypedMapValue(k, v)
        | _ -> MapValue
    // An F# Set is a balanced tree, as a Map is (see SETS AND MAPS).
    | "Microsoft.FSharp.Collections.FSharpSet`1" -> TypedSetValue(arg0 ())
    | "System.Collections.Generic.List`1" -> ResizeArrayValue(arg0 ())
    | "System.Collections.Generic.Dictionary`2"
    | "System.Collections.Generic.IDictionary`2"
    | "System.Collections.Generic.IReadOnlyDictionary`2"
    | "System.Collections.Concurrent.ConcurrentDictionary`2" ->
        match args () with
        | k :: v :: _ -> DictionaryValue(k, v)
        | _ -> DictionaryValue(UnknownValue, UnknownValue)
    | "System.Collections.Generic.HashSet`1" -> HashSetValue(arg0 ())
    | "System.Collections.Generic.Stack`1" -> StackValue(arg0 ())
    // A bare `seq<'T>` / IEnumerable (after StripAbbreviations `seq` IS IEnumerable`1) is
    // represented as a CONS LIST, because the Seq module's transforming emitters (Seq.map, mapi,
    // filter, choose, ...) all build cons lists, and op_Range / the list-comprehension desugaring
    // do too. An array-backed value can be consumed directly where its shape is known. An
    // escaping coercion to seq is refused: a cons-list snapshot would lose the live view of
    // the array. IReadOnlyList/ICollection keep their indexed (ResizeArray) representation.
    | "System.Collections.Generic.IReadOnlyList`1"
    | "System.Collections.Generic.ICollection`1" -> ResizeArrayValue(arg0 ())
    | "System.Collections.Generic.IEnumerable`1"
    | "Microsoft.FSharp.Collections.seq`1" -> ListValue(arg0 ())
    // `d.Keys` / `d.Values`: a snapshot, as a cons list (see the instance members).
    | "System.Collections.Generic.Dictionary`2.KeyCollection" ->
        (match args () with k :: _ -> ListValue k | [] -> ListValue UnknownValue)
    | "System.Collections.Generic.Dictionary`2.ValueCollection" ->
        (match args () with [ _; v ] -> ListValue v | _ -> ListValue UnknownValue)
    | "System.Text.StringBuilder" -> StringBuilderValue
    | "System.IO.MemoryStream" -> MemoryStreamValue
    | "System.Reflection.Assembly" -> AssemblyValue
    | "System.IO.Compression.DeflateStream"
    | "System.IO.Compression.GZipStream"
    | "System.IO.Compression.ZLibStream"
    | "System.IO.Compression.BrotliStream" -> CompressionStreamValue
    // The only producer of a bare `Stream` this pipeline models is
    // Assembly.GetManifestResourceStream (the embedded UCD table).
    | "System.IO.Stream"
    | "System.IO.UnmanagedMemoryStream" -> ResourceStreamValue
    | _ ->

    if ent.IsEnum then EnumValue fullName
    elif ent.IsFSharpRecord then
        match args () with
        | [] -> RecordValue fullName |> rememberNominal ty
        | _ ->
            // GenericRecordValue carries the type-argument NAMES in the legacy lattice; here they
            // are the type KEYS, so each instantiation is its own shape.
            GenericRecordValue(fullName, ty.GenericArguments |> Seq.map typeKey |> List.ofSeq)
            |> rememberNominal ty
    elif ent.IsFSharpUnion then
        // The instantiation is part of the shape: `Tree<int>` and `Tree<string>` have different
        // payload layouts and different equality.
        UnionValue(if Seq.isEmpty ty.GenericArguments then fullName else typeKey ty) |> rememberNominal ty
    elif ent.IsValueType || ent.IsClass || ent.IsInterface then ClassValue(fullName, args ()) |> rememberNominal ty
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

/// A fresh identifier for a binder of `shape`: a parameter, a variable, or a function definition's
/// name (then `shape` is what calls of the function return). It states the kind of a value of the
/// shape (`shapeValueKind`).
let private freshOfShape (prefix: string) (shape: ValueShape) : Ident.Ident =
    freshIdent prefix |> Ident.withKind (shapeValueKind shape)

/// `fn` naming a function definition whose calls return a value of `shape`.
let private returning (shape: ValueShape) (fn: Ident.Ident) : Ident.Ident =
    Ident.withKind (shapeValueKind shape) fn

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
    // FullName alone does not separate a property's getter from its setter
    // (`member _.pos with get() = .. and set v = ..`): both report `R.pos` and both are declared
    // at the `pos` identifier. The COMPILED name (`get_pos` / `set_pos`) does.
    let name =
        (try mfv.FullName with _ -> "")
        + "/"
        + (try mfv.CompiledName with _ -> "")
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
      /// Parameters known to hold a value of exactly this type (by flattened index), whatever
      /// their declared type says: see KNOWN ARGUMENT TYPES.
      KnownParams: (int * FSharpType) list
      Ident: Ident.Ident }

type private Env =
    { Vars: Dictionary<FSharpMemberOrFunctionOrValue, Ident.Ident>
      /// Top-level corpus VALUES (no parameters). A value cannot be generic (the F# value
      /// restriction), so it needs no specialization. A reference to one arrives as a
      /// zero-argument Call (`voidTags` is `Call(None, voidTags, [], [], [])`, not a Value), and
      /// emitting that as an HL.PlainClosureCall would call a cons list as if it were a function.
      TopValues: Dictionary<TopKey, int>
      /// The module record: one slot per live module-level value (see MODULE-LEVEL VALUES in
      /// `buildEntryMain`). `TopValues` maps a value to its slot.
      Globals: Ident.Ident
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
      mutable Targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list
      /// The object under construction, inside a class CONSTRUCTOR body (FCS's `ThisValue` node).
      /// An instance MEMBER does not use this: its `this` is an ordinary first parameter.
      mutable This: Ident.Ident option
      /// The exception bound by each enclosing `try .. with` handler, innermost first. `reraise ()`
      /// (and the rethrow FCS synthesises for an incomplete handler match) throws the head again.
      mutable Handlers: Ident.Ident list
      /// `let mutable` locals that live in an explicit REF CELL (see the CELLS note).
      /// Identifier names already given to a specialization (see `specializationIdent`).
      SpecNames: HashSet<string>
      /// Temporaries (not source variables) a closure may capture, with their shapes - the
      /// applied arguments of a partial application. See `closureCaptures`.
      CaptureShapes: Dictionary<Ident.Ident, ValueShape>
      Cells: HashSet<FSharpMemberOrFunctionOrValue>
      /// Mutable locals the current lowering pass found captured by a closure VALUE, and which
      /// are not cells yet: the body is lowered again with them added to `Cells`.
      CellRequests: HashSet<FSharpMemberOrFunctionOrValue>
      /// The current specialization's parameters known to hold exactly a type (KnownParams).
      KnownTypes: Dictionary<FSharpMemberOrFunctionOrValue, FSharpType> }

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

/// The type variables a type mentions.
let rec private typeVariablesOf (ty: FSharpType) : FSharpGenericParameter list =
    let ty = ty.StripAbbreviations()
    if ty.IsGenericParameter then [ ty.GenericParameter ]
    else ty.GenericArguments |> Seq.collect typeVariablesOf |> List.ofSeq

/// Apply the current instantiation to a type read off the checker.
///
/// FCS does not always hand out one generic-parameter object per type variable: in the body of an
/// inferred generic function (`let expect (state: ParserState<'Token>) tok = ... matchTok state tok`)
/// the type argument of an inner call can be a variable that is not the very object the function's
/// GenericParameters list holds, and Instantiate leaves it alone. A variable left over is mapped
/// by its name, which is the function's own: two type variables of one function have two names.
let private instantiate (env: Env) (ty: FSharpType) =
    if List.isEmpty env.TypeInst then ty else
    let first = ty.Instantiate env.TypeInst
    match typeVariablesOf first with
    | [] -> first
    | leftovers ->
        let byName =
            leftovers
            |> List.choose (fun gp ->
                env.TypeInst |> List.tryFind (fun (p, _) -> p.Name = gp.Name) |> Option.map (fun (_, t) -> gp, t))
        if byName.IsEmpty then first else first.Instantiate byName

// ---------------------------------------------------------------------------
// Entities and generic instantiation.
//
// A record's or a union case's field representation is keyed on the field's SHAPE under the
// owning type's instantiation (see RECORD / CLASS / UNION-CASE LAYOUT): `bool` is a 32-bit
// integer shape and is stored as one, in a record and in a union alike. (The legacy front-end
// keys union payloads on the source type name and record fields on the shape, and tags
// integers in both.)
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
    intLit (smi 0L)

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

/// The default/zero value for a shape: 0 for scalars, raw/boxed 0.0 for floats, and the tagged
/// JS null (dwJsNullLit, NOT 0) for references - because `isNull` compares against exactly that.
/// Shared by `Unchecked.defaultof<'T>` (OpDefaultOf) and FCS's `DefaultValue` node, which stands
/// for both `Unchecked.defaultof` and the default initialisation of an out-parameter / mutable.
let private zeroValueForShape (shape: ValueShape) : HL.Expr =
    match shape with
    | IntValue _
    | CharValue
    | EnumValue _ -> intLit 0L
    | RawFloat64Value -> rawFloat64BitsLit 0.0
    | FloatValue -> HL.Lit(HL.LFloat 0.0)
    | _ -> dwJsNullLit

// ---------------------------------------------------------------------------
// CELLS: small heap records the front-end itself introduces - the cell behind `lazy`, and the
// ref cell of a captured `let mutable`. They are ordinary compact records (same slot
// representation, same per-slot GC-root mask, same MUTABLE field instructions as a record with
// `mutable` fields), built from a list of field shapes instead of an FSharpEntity.
// ---------------------------------------------------------------------------

let private cellSlots (shapes: ValueShape list) =
    shapes |> List.mapFold (fun slot shape -> (slot, shape), slot + compactRecordFieldSlotCount shape) 0 |> fst

/// Allocate a cell. `values` are already-lowered, each in the representation of its shape, and
/// must be cheap to duplicate (a literal or a variable): a two-slot field stores its value twice.
let private cellNew (name: string) (shapes: ValueShape list) (values: HL.Expr list) =
    let elems =
        List.map2
            (fun shape value ->
                if compactRecordFieldIsTwoSlot shape then
                    inlineFloat64StoreSlots (twoSlotFieldBits shape shape value)
                else
                    [ compactRecordFieldStoredValue shape shape value ])
            shapes
            values
        |> List.concat
    fsharpRecordNewNamed name elems (shapes |> List.collect compactRecordFieldSlotRoots)

/// Read field `index` of a cell. `isMutable` picks the load instruction: a cell that is written
/// after it is built (a ref cell, a lazy) must be read with the mutable one.
let private cellGetWith (isMutable: bool) (shapes: ValueShape list) (index: int) (cell: HL.Expr) =
    let slot, shape = (cellSlots shapes)[index]
    if compactRecordFieldIsTwoSlot shape then compactRecordTwoSlotGet shape isMutable cell (int64 slot)
    else compactRecordFieldGet shape isMutable cell (int64 slot)

let private cellGet (shapes: ValueShape list) (index: int) (cell: HL.Expr) = cellGetWith true shapes index cell

let private cellSet (shapes: ValueShape list) (index: int) (cell: HL.Expr) (value: HL.Expr) =
    let slot, shape = (cellSlots shapes)[index]
    if compactRecordFieldIsTwoSlot shape then
        compactRecordTwoSlotSet cell (int64 slot) (twoSlotFieldBits shape shape value)
    else
        compactRecordFieldSet shape cell (int64 slot) (compactRecordFieldStoredValue shape shape value)

/// The cell behind `lazy e`: [forced flag; value; thunk].
let private lazyCellShapes (valueShape: ValueShape) =
    [ IntValue(W32, Signed); valueShape; FunctionValue([ IntValue(W32, Signed) ], valueShape) ]

// ---------------------------------------------------------------------------
// RECORD / CLASS / UNION-CASE LAYOUT. One derivation of "which slot, how many slots, is it a
// root" for every nominal aggregate the typed front-end builds: LayoutEmit.aggregateSlotOrder
// over the INSTANTIATED field types. Construction, field access, structural equality /
// comparison and hashing all read the layout from here, so they cannot disagree about it.
// ---------------------------------------------------------------------------

/// Explicit representation metadata; unrelated records retain the compact F# layout.
let private isSharedJsObjectRecord (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    ty.HasTypeDefinition && ty.TypeDefinition.IsFSharpRecord
    && (ty.TypeDefinition.Attributes
        |> Seq.exists (fun a ->
            (try a.AttributeType.FullName with _ -> "") = "Browser.SharedJsObjectAttribute"))

// Outside the hashed field-slot range. The string is a closed nominal type key, not a
// property, and is inaccessible to JavaScript enumeration or expando writes.
let private sharedRecordTypeSlot = 0x400000000L

let private sharedRecordTypeKey (ty: FSharpType) =
    typeKey (ty.StripAbbreviations())

let private sharedRecordSlot (ty: FSharpType) (field: FSharpField) =
    let name = ty.TypeDefinition.FullName
    let slot = DomSchema.recordFieldSlot name field.Name
    let collisions =
        ty.TypeDefinition.FSharpFields
        |> Seq.filter (fun f -> not f.IsStatic && DomSchema.recordFieldSlot name f.Name = slot)
        |> Seq.length
    if collisions <> 1 then
        failwithf "typed-lower: hidden-slot collision for shared record field '%s.%s'" name field.Name
    slot

let private sharedRecordLoad (ty: FSharpType) (field: FSharpField) shape receiver =
    let word = hiddenSlotGet receiver (sharedRecordSlot ty field)
    if isRawIntegerShape shape then scannedSlotIntLoad shape word
    else compactRecordFieldLoadedValue shape word

let private sharedRecordStore (ty: FSharpType) (field: FSharpField) shape receiver value =
    hiddenSlotSet receiver (sharedRecordSlot ty field) (scannedFieldStoredValue shape shape value)

/// The instance fields of a record / class type with their slots and per-slot GC flags.
/// This is computed per monomorphisation, because field shapes can differ by type arguments.
let private recordLayoutOfType (ty: FSharpType) =
    let ent = ty.TypeDefinition
    let fields =
        ent.FSharpFields
        |> Seq.filter (fun f -> not f.IsStatic)
        |> Seq.map (fun f -> f, shapeOfFSharpType (instantiatedFieldType ty f.FieldType))
        |> List.ofSeq
    let withSlots, slotRoots, scanned = aggregateSlotOrder 0 fields
    ent, withSlots, slotRoots, scanned

/// Read the record / class / union-case field that starts at `slot`. `scanned` is the
/// aggregate's layout (LayoutEmit: SLOT ORDER).
let private recordFieldLoad (scanned: bool) (fieldShape: ValueShape) (isMutable: bool) (receiver: HL.Expr) (slot: int) =
    if scanned then scannedFieldGet fieldShape receiver (int64 slot)
    elif compactRecordFieldIsTwoSlot fieldShape then compactRecordTwoSlotGet fieldShape isMutable receiver (int64 slot)
    else compactRecordFieldGet fieldShape isMutable receiver (int64 slot)

let private recordRepresentationLoad ty scanned shape isMutable receiver slot field =
    if isSharedJsObjectRecord ty then sharedRecordLoad ty field shape receiver
    else recordFieldLoad scanned shape isMutable receiver slot

/// The slot value(s) a field stores for `value` (a variable or literal: a two-slot field reads
/// it twice), in slot order.
let private recordFieldStoreSlots (scanned: bool) (fieldShape: ValueShape) (valueShape: ValueShape) (value: HL.Expr) : HL.Expr list =
    if scanned then [ scannedFieldStoredValue fieldShape valueShape value ]
    elif compactRecordFieldIsTwoSlot fieldShape then inlineFloat64StoreSlots (twoSlotFieldBits fieldShape valueShape value)
    else [ compactRecordFieldStoredValue fieldShape valueShape value ]

/// The fields of one union case with their slots (slot 0 is the tag), and the root flags of the
/// field slots in slot order.
let private unionCaseLayoutOf (ty: FSharpType) (case: FSharpUnionCase) =
    let fields =
        case.Fields
        |> Seq.map (fun f -> f, shapeOfFSharpType (instantiatedFieldType ty f.FieldType))
        |> List.ofSeq
    aggregateSlotOrder 1 fields

// ---------------------------------------------------------------------------
// EXCEPTION VALUES. A thrown F#/.NET exception is a two-field cell: [type chain; message].
// The type chain is the exception class and its base classes, each between bars -
// "|System.ArgumentException|System.SystemException|System.Exception|" - computed from the
// checker's entity when the exception is constructed, so a handler's `:? T` test is a substring
// test for "|T|" and `ex.Message` is a field load. This runtime carries no type identity on its
// values; the chain is the one place where it is needed and it is carried explicitly.
//
// LIMIT: only exceptions THIS front-end throws have that representation (failwith, failwithf,
// invalidArg, raise (SomeException ..)). A value thrown by a runtime builtin is whatever the
// builtin threw; a catch-all handler (`with _ ->`) is correct for it, a handler that inspects it
// is not.
// ---------------------------------------------------------------------------

let private baseTypeOf (ent: FSharpEntity) : FSharpEntity option =
    // The base type can be an ABBREVIATION (`exn`, `obj`), whose entity is the abbreviation.
    match (try ent.BaseType |> Option.map (fun t -> t.StripAbbreviations()) with _ -> None) with
    | Some baseTy when (try baseTy.HasTypeDefinition with _ -> false) -> Some baseTy.TypeDefinition
    | _ -> None

/// The class and its base classes, most derived first, by full name. Stops at System.Object.
let private classChainOf (ent: FSharpEntity) : string list =
    let rec go (ent: FSharpEntity) depth =
        let name = try ent.FullName with _ -> ent.CompiledName
        if name = "System.Object" || depth > 32 then []
        else
            match baseTypeOf ent with
            | Some b -> name :: go b (depth + 1)
            | None -> [ name ]
    go ent 0

let private exnShapes = [ StringValue; StringValue ]

let private exceptionChainOf (ent: FSharpEntity) : string =
    "|" + String.concat "|" (classChainOf ent) + "|"

let private exnNew (chain: string) (message: HL.Expr) =
    cellNew "__FSharpExn" exnShapes [ stringLit chain; message ]

let private throwExn (chain: string) (message: HL.Expr) = HL.Throw(0, [ exnNew chain message ])

/// What a handler binds for a thrown value. Everything this front-end throws is an exception
/// cell; a runtime builtin throws whatever it throws - a string, a JS error object. A handler
/// that reads `ex.Message` or tests `:? T` would read slots of something that is not a cell, so
/// a foreign value is wrapped: a thrown string becomes the message of a System.Exception,
/// anything else a System.Exception that says a runtime error occurred.
let private caughtAsException (caught: HL.Expr) : HL.Expr =
    let aggregateTag = int64 Js.QuoteLang.TypedPtr.Offsets.FSharpAggregateTag
    let stringTag = Js.IR.Types.HeapTag.String
    let tagId = freshIdent "caught_tag"
    let tag = HL.Var tagId
    let isHeapReference =
        HL.Op(
            IAnd W64,
            [ HL.Op(ICmp(W64, Eq), [ HL.Op(IAnd W64, [ caught; intLit 7L ]); intLit 0L ])
              HL.Op(ICmp(W64, Ne), [ caught; intLit 0L ]) ])
    let wrap (message: HL.Expr) = cellNew "__FSharpExn" [ StringValue; StringValue ] [ stringLit "|System.Exception|"; message ]
    let foreign = wrap (stringLit "A runtime error occurred.")
    HL.IfRawBool(
        isHeapReference,
        HL.Let(
            [ tagId ],
            // The first byte of a heap object is its type tag. The address is used at once and
            // not kept: nothing between computing it and the load can move the object.
            HL.Load(W8, LoadKind.stated ValueKind.Int, HL.Op(IAdd W64, [ HL.HeapBase; caught ])),
            HL.IfRawBool(
                HL.Op(ICmp(W64, Eq), [ tag; intLit aggregateTag ]),
                caught,
                HL.IfRawBool(HL.Op(ICmp(W64, Eq), [ tag; intLit stringTag ]), wrap caught, foreign))),
        foreign)

let [<Literal>] private PlainExceptionChain = "|System.Exception|"
let [<Literal>] private ArgumentExceptionChain = "|System.ArgumentException|System.SystemException|System.Exception|"
let [<Literal>] private InvalidOperationExceptionChain = "|System.InvalidOperationException|System.SystemException|System.Exception|"
let [<Literal>] private NotSupportedChain = "|System.NotSupportedException|System.SystemException|System.Exception|"
let [<Literal>] private KeyNotFoundChain = "|System.Collections.Generic.KeyNotFoundException|System.SystemException|System.Exception|"
let [<Literal>] private ArgumentOutOfRangeChain = "|System.ArgumentOutOfRangeException|System.ArgumentException|System.SystemException|System.Exception|"
let [<Literal>] private ArgumentChain = "|System.ArgumentException|System.SystemException|System.Exception|"
let [<Literal>] private IndexOutOfRangeChain = "|System.IndexOutOfRangeException|System.SystemException|System.Exception|"

// ---------------------------------------------------------------------------
// BOUNDS. `a.[i]` and `a.[i] <- v` on an F# array, and `s.[i]` on a string, throw IndexOutOfRangeException when `i`
// is outside 0 .. a.Length - 1, as in .NET (the unchecked read returned a sentinel, and the
// unchecked write stored past the array). The test is one unsigned comparison: the index is a
// sign-extended int32, so its low 32 bits read as unsigned are >= any length exactly when it
// is negative or too large. The length is an inline header load.
// ---------------------------------------------------------------------------

/// `access array index`, preceded by the bounds check when `shape` is an F# array.
/// `operands` are bound after the index and before the check (the stored value of a write: F#
/// evaluates all three operands before the store can fail).
let private withArrayBoundsCheck (shape: ValueShape) (array: HL.Expr) (index: HL.Expr) (operands: (Ident.Ident * HL.Expr) list) (access: HL.Expr -> HL.Expr -> HL.Expr) : HL.Expr =
    match shape with
    | ArrayValue _ ->
        let arrayId = freshIdent "bounds_array"
        let indexId = freshIdent "bounds_index"
        let a, i = HL.Var arrayId, HL.Var indexId
        let outOfRange =
            HL.Op(ICmp(W64, Ge), [ HL.Op(IAnd W64, [ i; intLit 0xFFFFFFFFL ]); arrayLengthForShape shape a ])
        HL.Let(
            [ arrayId ],
            array,
            HL.Let(
                [ indexId ],
                index,
                List.foldBack
                    (fun (id, value) body -> HL.Let([ id ], value, body))
                    operands
                    (HL.IfRawBool(
                        outOfRange,
                        throwExn IndexOutOfRangeChain (stringLit "Index was outside the bounds of the array."),
                        access a i))))
    | _ -> List.foldBack (fun (id, value) body -> HL.Let([ id ], value, body)) operands (access array index)

/// `s.[i]`, with the same test as an array. The exception is .NET's too: IndexOutOfRangeException
/// with the array message.
let private stringCharChecked (source: HL.Expr) (index: HL.Expr) : HL.Expr =
    let sourceId = freshIdent "bounds_string"
    let indexId = freshIdent "bounds_index"
    let s, i = HL.Var sourceId, HL.Var indexId
    let outOfRange =
        HL.Op(ICmp(W64, Ge), [ HL.Op(IAnd W64, [ i; intLit 0xFFFFFFFFL ]); lowerLengthValue { Expr = s; Shape = StringValue } ])
    HL.Let(
        [ sourceId ],
        source,
        HL.Let(
            [ indexId ],
            index,
            HL.IfRawBool(
                outOfRange,
                throwExn IndexOutOfRangeChain (stringLit "Index was outside the bounds of the array."),
                lowerStringCharCodeAtValue s i)))

// ---------------------------------------------------------------------------
// CAPTURES. A closure environment, a ClosureConvert box and the variable behind a module-level
// value (which the functions that read it capture) are all slots the collector SCANS, and they
// are 32 bits wide. A raw scalar must not go there as it is: an int64 or an f64 would lose its
// high half, and a raw int32 that happens to equal the offset of a young object would be
// "forwarded" by the collector. What crosses is always a REFERENCE to a compact record with an
// exact layout (raw slots, mask bits clear - see CELLS):
//
//   the IMMUTABLE raw scalars a closure (or a `let rec` group) captures are copied into one
//       CAPTURE RECORD when the closure is built, and read back out of it at the top of each
//       function body (`closureCaptures`). A snapshot is the right meaning: the local cannot
//       change. (Not a tagged-or-boxed word per variable: the variable a closure captures must
//       not be the join of a conditional - ClosureConvert treats such a variable as assigned,
//       boxes it, and hands the closure a second box that still holds the value from before the
//       assignment.)
//   a MUTABLE raw scalar a closure captures lives in a REF CELL from its `let` onwards, so the
//       closure and the enclosing function share one variable. (A captured mutable of a
//       reference type is left to ClosureConvert's box, which is right for a reference.)
//   a module-level scalar - mutable or not - is a one-field cell (`scalarCellNew`); so is a
//       scalar boxed to `obj`.
// ---------------------------------------------------------------------------

// ---------------------------------------------------------------------------
// STRUCTURAL EQUALITY AND COMPARISON, generated from the type.
//
// F# `=`, `compare`, `<`, `max`, and everything keyed on them (`Set`, `Map`, `List.contains`,
// `distinct`, `sort`, `Dictionary` lookup) are STRUCTURAL on records, unions, tuples, lists,
// arrays, options and strings. The shared emitters decide from the ValueShape alone and so
// compared records and lists by reference, unions by tag only (`Tag 1u = Tag 2u` was true) and
// strings by address when ordering. Here every composite shape gets ONE generated function per
// operation - `eq(a, b)` returning a raw bool, `cmp(a, b)` returning -1 / 0 / 1 - which walks the
// value with the same layout derivation construction uses (`recordLayoutOfType`,
// `unionCaseLayoutOf`, the aggregate-slot conversions) and recurses through the functions of its
// parts, so a recursive type (a list, a tree) terminates. Scalars are compared inline.
//
// The generators are driven by the SHAPE, because that is what the shared emitters hand over;
// the checker type a record / union / class shape came from is recorded when the shape is taken
// (`nominalTypes`), and its fields are read from there.
//
// What F# says, and what is done:
//   int / char / enum / bool   by value, at the type's width and signedness
//   float                      `=` is IEEE (nan <> nan); `compare` orders nan below everything
//   string                     ordinal (String.CompareOrdinal); the result is -1 / 0 / 1
//   tuple, record              field by field, in declaration order
//   union                      case index first, then the case's fields in order
//   option                     None < Some
//   list                       element by element; a proper prefix is smaller
//   array                      `=` element-wise; `compare` by LENGTH first, then element-wise
//   Set / Map                  as their sorted element lists (see SETS AND MAPS)
//   class                      reference identity for `=`; refused for `compare`
//
// REFUSED, loudly: [<CustomEquality>] / [<CustomComparison>] / a class overriding Equals (the
// user's method would have to be called; the corpus has none), [<NoEquality>] /
// [<NoComparison>], struct classes, functions. [<ReferenceEquality>] is reference identity.
// ---------------------------------------------------------------------------

type private GeneratedFn = Ident.Ident * HL.Params * Ident.Ident option * HL.Expr

/// The functions generated for one (key, value) instantiation of a hash table (see HASH TABLES).
type private HashTableFns =
    { /// (table, key) -> the entry, or 0.
      Find: Ident.Ident
      /// (table, key, hash) -> the entry, or 0.
      FindHashed: Ident.Ident
      /// (table, key, value, hash): add a key that is not present.
      AddNew: Ident.Ident
      /// (table, key, value): add, or replace the value of a key that is present.
      Set: Ident.Ident
      /// (table, key) -> raw bool: remove, answering whether the key was present.
      Remove: Ident.Ident }

/// The functions generated for one instantiation of a balanced tree (see SETS AND MAPS).
type private AvlFns =
    { Find: Ident.Ident
      Add: Ident.Ident
      Remove: Ident.Ident
      ToList: Ident.Ident }

type private StructuralState =
    { EqFns: Dictionary<ValueShape, Ident.Ident>
      CmpFns: Dictionary<ValueShape, Ident.Ident>
      HashFns: Dictionary<ValueShape, Ident.Ident>
      HashTableFns: Dictionary<ValueShape * ValueShape, HashTableFns>
      /// The identity table's instance: its entries are weak-key records (see the identity table).
      mutable IdentityTableFns: HashTableFns option
      TreeFns: Dictionary<ValueShape * ValueShape, AvlFns>
      /// The function behind `PhysicalHash` (see HASHING), minted on first use.
      mutable PhysicalHashFn: Ident.Ident option
      mutable StringCompareFn: Ident.Ident option
      /// The text helpers behind `sprintf` (see PRINTF), by name.
      TextFns: Dictionary<string, Ident.Ident>
      Defs: ResizeArray<GeneratedFn> }

let private newStructuralState () =
    { EqFns = Dictionary<_, _>(HashIdentity.Structural)
      CmpFns = Dictionary<_, _>(HashIdentity.Structural)
      HashFns = Dictionary<_, _>(HashIdentity.Structural)
      HashTableFns = Dictionary<_, _>(HashIdentity.Structural)
      IdentityTableFns = None
      TreeFns = Dictionary<_, _>(HashIdentity.Structural)
      PhysicalHashFn = None
      StringCompareFn = None
      TextFns = Dictionary<_, _>()
      Defs = ResizeArray<_>() }

/// The functions generated for the entry being lowered. Reset by `buildEntryMain`.
let mutable private structural = newStructuralState ()

/// Module-level values that are integer LITERALS (`let displayBase = 0x560000000000L`): they take
/// no slot of the module record, a read is the literal (see MODULE-LEVEL VALUES). Keyed by the
/// negative pseudo-slot `TopValues` gives them.
let private topConstantBodies = Dictionary<int, FSharpExpr>()

/// Is this the shape of a raw scalar (no reference, no tag)?
let private isRawScalarShape (shape: ValueShape) = isRawIntegerShape shape || shape = RawFloat64Value

/// A raw scalar as a one-field cell: what an `obj` holds for `box 5`, and what the variable of
/// a module-level scalar holds. Exact layout (raw slot(s), mask bit clear), one allocation.
let private scalarCellNew (shape: ValueShape) (value: HL.Expr) : HL.Expr =
    let valueId = freshIdent "scalar"
    HL.Let([ valueId ], value, cellNew "__FSharpScalar" [ shape ] [ HL.Var valueId ])

let private nominalTypeOf (what: string) (shape: ValueShape) : FSharpType =
    match nominalTypes.TryGetValue shape with
    | true, ty -> ty
    | _ -> failwithf "typed-lower: %s over a value of shape %A, whose type was never seen" what shape

let private hasAttribute (ent: FSharpEntity) (attributeFullName: string) =
    try ent.Attributes |> Seq.exists (fun a -> (try a.AttributeType.FullName with _ -> "") = attributeFullName)
    with _ -> false

let private overridesMember (ent: FSharpEntity) (compiledName: string) =
    try
        ent.MembersFunctionsAndValues
        |> Seq.exists (fun m -> (try m.CompiledName = compiledName && m.IsOverrideOrExplicitInterfaceImplementation with _ -> false))
    with _ -> false

/// Does this type define its own Equals ([<CustomEquality>], or an override)? Its equality and hash
/// are then the user's methods (`customEqualityCall`, `customHashCall`).
let private hasCustomEquality (ent: FSharpEntity) =
    hasAttribute ent "Microsoft.FSharp.Core.CustomEqualityAttribute" || overridesMember ent "Equals"

/// USER-DEFINED EQUALITY. `a = b` over a type with its own Equals calls it, and its hash calls the
/// type's GetHashCode. Both are corpus members; the lowering installs these (they need its
/// environment) for the entry being compiled.
let private equalityOutsideLowering (ty: FSharpType) (_: HL.Expr) (_: HL.Expr) : HL.Expr =
    failwithf "typed-lower: user-defined equality of '%s' outside a lowering" (entityName ty.TypeDefinition)
let private hashOutsideLowering (ty: FSharpType) (_: HL.Expr) : HL.Expr =
    failwithf "typed-lower: user-defined hash of '%s' outside a lowering" (entityName ty.TypeDefinition)
let mutable private customEqualityCall = equalityOutsideLowering
let mutable private customHashCall = hashOutsideLowering

/// Is equality on this record / union type reference identity ([<ReferenceEquality>])? Refuses
/// the equality attributes that are not lowered.
let private isReferenceEqualityEntity (ent: FSharpEntity) =
    let name = entityName ent
    if hasAttribute ent "Microsoft.FSharp.Core.NoEqualityAttribute" then
        failwithf "typed-lower: equality over '%s', which is [<NoEquality>]" name
    hasAttribute ent "Microsoft.FSharp.Core.ReferenceEqualityAttribute"

let private refuseUnlessStructurallyComparable (ent: FSharpEntity) =
    let name = entityName ent
    if hasAttribute ent "Microsoft.FSharp.Core.CustomComparisonAttribute" || overridesMember ent "CompareTo" then
        failwithf "typed-lower: comparison over '%s', which defines its own CompareTo ([<CustomComparison>]): a user-defined comparison is not lowered" name
    if hasAttribute ent "Microsoft.FSharp.Core.NoComparisonAttribute"
       || hasAttribute ent "Microsoft.FSharp.Core.ReferenceEqualityAttribute" then
        failwithf "typed-lower: comparison over '%s', which has no structural comparison ([<NoComparison>] / [<ReferenceEquality>])" name

/// Shapes whose equality / comparison is a generated function.
let private isCompositeShape (shape: ValueShape) =
    match shape with
    | TupleValue _
    | AnonRecordValue _
    | OptionValue _
    | ValueOptionValue _
    | ResultValue _
    | ChoiceValue _
    | ListValue _
    | ArrayValue _
    | RecordValue _
    | GenericRecordValue _
    | UnionValue _
    | TypedSetValue _
    | TypedMapValue _ -> true
    | _ -> false

let private tupleElementShapes (shape: ValueShape) =
    match shape with
    | TupleValue elems -> elems
    | AnonRecordValue fields -> fields |> List.map snd
    | other -> failwithf "typed-lower: %A is not a tuple shape" other

let private tupleSlotValue (elemShape: ValueShape) (tuple: HL.Expr) (index: int) =
    aggregateSlotLoadExprForShape elemShape (fsharpPackedFieldGetUnchecked tuple (int64 index))

let private optionPayload (elemShape: ValueShape) (option: HL.Expr) =
    aggregateSlotLoadExprForShape elemShape (lowerOptionGetValue option)

let private rawAnd (left: HL.Expr) (right: HL.Expr) = HL.Op(IAnd W64, [ left; right ])
let private rawIsZero (value: HL.Expr) = HL.Op(ICmp(W64, Eq), [ value; intLit 0L ])
let private rawNonZero (value: HL.Expr) = HL.Op(ICmp(W64, Ne), [ value; intLit 0L ])
let private rawSame (left: HL.Expr) (right: HL.Expr) = HL.Op(ICmp(W64, Eq), [ left; right ])
let private rawLt (a: HL.Expr) (b: HL.Expr) = HL.Op(ICmp(W64, Lt), [ a; b ])
let private rawGe (a: HL.Expr) (b: HL.Expr) = HL.Op(ICmp(W64, Ge), [ a; b ])
let private rawAdd (a: HL.Expr) (b: HL.Expr) = HL.Op(IAdd W64, [ a; b ])
let private rawSub (a: HL.Expr) (b: HL.Expr) = HL.Op(ISub W64, [ a; b ])

/// The case index of a union value (the stored tag is an SMI; an immediate nullary case is one too).
let private unionCaseIndexOf (value: HL.Expr) = untagIntFromHiddenSlot W32 Signed (compactUnionTag value)

/// Bind both operands so each is evaluated once, whatever the emitter handed over.
let private bindOperands (prefix: string) (a: HL.Expr) (b: HL.Expr) (body: HL.Expr -> HL.Expr -> HL.Expr) =
    let aId = freshIdent (prefix + "_a")
    let bId = freshIdent (prefix + "_b")
    HL.Let([ aId ], a, HL.Let([ bId ], b, body (HL.Var aId) (HL.Var bId)))

let private intCompareFor (shape: ValueShape) (cmp: CmpOp) (a: HL.Expr) (b: HL.Expr) =
    match shape with
    | IntValue(w, sign) -> Ops.op(Ops.FSharpIntCompare(w, (sign = Unsigned), cmp), [ a; b ])
    | CharValue -> Ops.op(Ops.FSharpIntCompare(W32, true, cmp), [ a; b ])
    | _ -> Ops.op(Ops.FSharpIntCompare(W32, false, cmp), [ a; b ])

// --- equality -----------------------------------------------------------------------------

/// `a = b` for two values of `shape`, as a raw bool.
let rec private structuralEq (shape: ValueShape) (a: HL.Expr) (b: HL.Expr) : HL.Expr =
    match shape with
    | IntValue _
    | CharValue
    | EnumValue _ -> intCompareFor shape Eq a b
    | FloatValue
    | RawFloat64Value
    | StringValue -> eqExprShapeDriven { Expr = a; Shape = shape } { Expr = b; Shape = shape }
    | FunctionValue _ -> failwith "typed-lower: equality over a function value"
    | ClassValue(name, _) ->
        // A class instance is equal to itself, unless the class says otherwise.
        match nominalTypes.TryGetValue shape with
        | true, ty when ty.HasTypeDefinition ->
            let ent = ty.TypeDefinition
            if hasAttribute ent "Microsoft.FSharp.Core.CustomEqualityAttribute" || overridesMember ent "Equals" then
                failwithf "typed-lower: equality over '%s', which overrides Equals: a user-defined equality is not lowered" name
            if ent.IsValueType then
                failwithf "typed-lower: equality over the struct type '%s' is not lowered" name
        | _ -> ()
        rawSame a b
    | _ when isCompositeShape shape -> HL.PlainClosureCall(HL.Var(eqFnOf shape), [ a; b ])
    // Everything else (the BCL collections, `obj`, a lazy) is reference identity.
    | _ -> rawSame a b

and private eqFnOf (shape: ValueShape) : Ident.Ident =
    match structural.EqFns.TryGetValue shape with
    | true, id -> id
    | _ ->
        let id = freshOfShape "eq_fn" int32Shape
        // Registered BEFORE the body is generated: a recursive type refers back to it.
        structural.EqFns[shape] <- id
        let aId = freshOfShape "eq_a" shape
        let bId = freshOfShape "eq_b" shape
        let body = eqBodyOf shape (HL.Var aId) (HL.Var bId)
        structural.Defs.Add(id, HL.Params.plain [ aId; bId ], None, body)
        id

and private eqBodyOf (shape: ValueShape) (a: HL.Expr) (b: HL.Expr) : HL.Expr =
    let allOf (tests: HL.Expr list) = List.foldBack (fun test rest -> HL.IfRawBool(test, rest, intLit 0L)) tests (intLit 1L)
    /// The same object is equal to itself; this is also what makes comparing a shared tail cheap.
    let unlessSame (body: HL.Expr) = HL.IfRawBool(rawSame a b, intLit 1L, body)
    let listsEqual (elemShape: ValueShape) (a: HL.Expr) (b: HL.Expr) =
        let curAId = freshIdent "eq_cur_a"
        let curBId = freshIdent "eq_cur_b"
        let resultId = freshIdent "eq_result"
        let curA, curB, result = HL.Var curAId, HL.Var curBId, HL.Var resultId
        HL.Let(
            [ curAId ],
            a,
            HL.Let(
                [ curBId ],
                b,
                HL.Let(
                    [ resultId ],
                    intLit 1L,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (rawAnd (rawAnd (listIsConsRaw curA) (listIsConsRaw curB)) (rawNonZero result))
                            (HL.IfRawBool(
                                structuralEq elemShape (listHeadValueForShape elemShape curA) (listHeadValueForShape elemShape curB),
                                HL.Seq(HL.Set(curAId, listTailUnchecked curA), HL.Set(curBId, listTailUnchecked curB)),
                                HL.Set(resultId, intLit 0L))),
                        // Equal so far, and both ran out together.
                        rawAnd (rawNonZero result) (rawAnd (listIsEmptyRaw curA) (listIsEmptyRaw curB))))))
    match shape with
    | TupleValue _
    | AnonRecordValue _ ->
        tupleElementShapes shape
        |> List.mapi (fun i elemShape -> structuralEq elemShape (tupleSlotValue elemShape a i) (tupleSlotValue elemShape b i))
        |> allOf
    | OptionValue elemShape
    | ValueOptionValue elemShape ->
        HL.IfRawBool(
            privateOptionSomeTest a,
            HL.IfRawBool(privateOptionSomeTest b, structuralEq elemShape (optionPayload elemShape a) (optionPayload elemShape b), intLit 0L),
            HL.IfRawBool(privateOptionSomeTest b, intLit 0L, intLit 1L))
    | ResultValue(okShape, errorShape) ->
        let payload s v = aggregateSlotLoadExprForShape s (compactUnionField v 0)
        HL.IfRawBool(
            privateResultOkTest a,
            HL.IfRawBool(privateResultOkTest b, structuralEq okShape (payload okShape a) (payload okShape b), intLit 0L),
            HL.IfRawBool(privateResultOkTest b, intLit 0L, structuralEq errorShape (payload errorShape a) (payload errorShape b)))
    | ListValue elemShape -> unlessSame (listsEqual elemShape a b)
    // Two trees with equal elements can have different shapes: the sorted lists are compared.
    | TypedSetValue elemShape ->
        unlessSame (listsEqual elemShape (treeToListHook { Expr = a; Shape = shape }).Expr (treeToListHook { Expr = b; Shape = shape }).Expr)
    | TypedMapValue(keyShape, valueShape) ->
        unlessSame (
            listsEqual
                (TupleValue [ keyShape; valueShape ])
                (treeToListHook { Expr = a; Shape = shape }).Expr
                (treeToListHook { Expr = b; Shape = shape }).Expr)
    | ArrayValue elemShape ->
        let lenId = freshIdent "eq_len"
        let iId = freshIdent "eq_i"
        let resultId = freshIdent "eq_result"
        let len, i, result = HL.Var lenId, HL.Var iId, HL.Var resultId
        unlessSame (
            HL.Let(
                [ lenId ],
                arrayLengthForShape shape a,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Ne), [ len; arrayLengthForShape shape b ]),
                    intLit 0L,
                    HL.Let(
                        [ iId ],
                        intLit 0L,
                        HL.Let(
                            [ resultId ],
                            intLit 1L,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (rawAnd (HL.Op(ICmp(W64, Lt), [ i; len ])) (rawNonZero result))
                                    (HL.IfRawBool(
                                        structuralEq elemShape (arrayGetForShape shape a i) (arrayGetForShape shape b i),
                                        HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])),
                                        HL.Set(resultId, intLit 0L))),
                                result))))))
    | RecordValue _
    | GenericRecordValue _ ->
        let ty = nominalTypeOf "equality" shape
        if hasCustomEquality ty.TypeDefinition then customEqualityCall ty a b
        elif isReferenceEqualityEntity ty.TypeDefinition then rawSame a b
        else
            let _, fields, _, scanned = recordLayoutOfType ty
            fields
            |> List.map (fun (slot, f, fieldShape) ->
                structuralEq fieldShape (recordRepresentationLoad ty scanned fieldShape f.IsMutable a slot f) (recordRepresentationLoad ty scanned fieldShape f.IsMutable b slot f))
            |> allOf
            |> unlessSame
    | UnionValue _
    | ChoiceValue _ ->
        let ty = nominalTypeOf "equality" shape
        let ent = ty.TypeDefinition
        if hasCustomEquality ent then customEqualityCall ty a b
        elif isReferenceEqualityEntity ent then rawSame a b
        else
            let tagId = freshIdent "eq_tag"
            let tag = HL.Var tagId
            let cases =
                ent.UnionCases
                |> Seq.mapi (fun index case ->
                    let fields, _, scanned = unionCaseLayoutOf ty case
                    index, (fields, scanned))
                |> Seq.filter (fun (_, (fields, _)) -> not fields.IsEmpty)
                |> List.ofSeq
            let byCase =
                List.foldBack
                    (fun (index: int, (fields, scanned)) rest ->
                        let fieldsEqual =
                            fields
                            |> List.map (fun (slot, _, fieldShape) ->
                                structuralEq fieldShape (recordFieldLoad scanned fieldShape false a slot) (recordFieldLoad scanned fieldShape false b slot))
                            |> allOf
                        HL.IfRawBool(rawSame tag (intLit (int64 index)), fieldsEqual, rest))
                    cases
                    // A case with no fields: the same case is the same value.
                    (intLit 1L)
            unlessSame (
                HL.IfRawBool(
                    rawSame (compactUnionTag a) (compactUnionTag b),
                    HL.Let([ tagId ], unionCaseIndexOf a, byCase),
                    intLit 0L))
    | other -> failwithf "typed-lower: no structural equality for a value of shape %A" other

// --- comparison ---------------------------------------------------------------------------

/// -1 / 0 / 1 from `less` and `greater` tests.
let private threeWay (less: HL.Expr) (greater: HL.Expr) =
    HL.IfRawBool(less, intLit -1L, HL.IfRawBool(greater, intLit 1L, intLit 0L))

/// `first`, unless it is 0, in which case `next ()`: the lexicographic step.
let private orElseCompare (first: HL.Expr) (next: unit -> HL.Expr) =
    let cId = freshIdent "cmp_step"
    HL.Let([ cId ], first, HL.IfRawBool(rawNonZero (HL.Var cId), HL.Var cId, next ()))

let private lexicographic (steps: (unit -> HL.Expr) list) =
    let rec go (remaining: (unit -> HL.Expr) list) =
        match remaining with
        | [] -> intLit 0L
        | [ last ] -> last ()
        | step :: rest -> orElseCompare (step ()) (fun () -> go rest)
    go steps

/// String.CompareOrdinal, which is what F# `compare` is on strings - its VALUE, not just its sign:
/// the difference of the first differing UTF-16 units, else the difference of the lengths. As in
/// .NET, an empty string's "first unit" is 0 (`compare "" "x"` is -120, not -1).
let private stringCompareFn () : Ident.Ident =
    match structural.StringCompareFn with
    | Some id -> id
    | None ->
        let id = freshOfShape "string_cmp_fn" int32Shape
        structural.StringCompareFn <- Some id
        let aId, bId = freshOfShape "str_a" StringValue, freshOfShape "str_b" StringValue
        let lenAId, lenBId = freshIdent "str_len_a", freshIdent "str_len_b"
        let iId, resultId = freshIdent "str_i", freshIdent "str_result"
        let caId, cbId = freshIdent "str_ca", freshIdent "str_cb"
        let a, b, lenA, lenB = HL.Var aId, HL.Var bId, HL.Var lenAId, HL.Var lenBId
        let i, result, ca, cb = HL.Var iId, HL.Var resultId, HL.Var caId, HL.Var cbId
        let lt x y = HL.Op(ICmp(W64, Lt), [ x; y ])
        let step =
            HL.Let(
                [ caId ],
                lowerStringCharCodeAtValue a i,
                HL.Let(
                    [ cbId ],
                    lowerStringCharCodeAtValue b i,
                    HL.IfRawBool(
                        rawSame ca cb,
                        HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])),
                        HL.Set(resultId, HL.Op(ISub W64, [ ca; cb ])))))
        let body =
            HL.Let(
                [ lenAId ],
                fsharpStringLengthValue a,
                HL.Let(
                    [ lenBId ],
                    fsharpStringLengthValue b,
                    HL.Let(
                        [ iId ],
                        intLit 0L,
                        HL.Let(
                            [ resultId ],
                            intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop (rawAnd (rawAnd (lt i lenA) (lt i lenB)) (rawIsZero result)) step,
                                HL.IfRawBool(
                                    rawNonZero result,
                                    result,
                                    // Equal over the common prefix. With one side empty, .NET
                                    // compares the other's first unit with 0 first.
                                    HL.IfRawBool(
                                        rawAnd (rawIsZero lenA) (rawNonZero lenB),
                                        HL.Let([ cbId ], lowerStringCharCodeAtValue b (intLit 0L),
                                            HL.IfRawBool(rawNonZero cb, HL.Op(ISub W64, [ intLit 0L; cb ]), HL.Op(ISub W64, [ lenA; lenB ]))),
                                        HL.IfRawBool(
                                            rawAnd (rawIsZero lenB) (rawNonZero lenA),
                                            HL.Let([ caId ], lowerStringCharCodeAtValue a (intLit 0L),
                                                HL.IfRawBool(rawNonZero ca, ca, HL.Op(ISub W64, [ lenA; lenB ]))),
                                            HL.Op(ISub W64, [ lenA; lenB ])))))))))
        // A null string sorts before every string (String.CompareOrdinal): -1 or 1, and 0 for
        // two nulls. The length reads above must not see one.
        let body =
            HL.IfRawBool(
                rawSame a b,
                intLit 0L,
                HL.IfRawBool(
                    rawSame a dwJsNullLit,
                    intLit -1L,
                    HL.IfRawBool(rawSame b dwJsNullLit, intLit 1L, body)))
        structural.Defs.Add(id, HL.Params.plain [ aId; bId ], None, body)
        id

/// String equality: one generated function. The same reference, a null, or a different length
/// answer without the runtime call, which is what most comparisons of unequal strings need.
let private stringEqFn () : Ident.Ident =
    match structural.TextFns.TryGetValue "string_eq" with
    | true, id -> id
    | _ ->
        let id = freshOfShape "string_eq_fn" int32Shape
        structural.TextFns["string_eq"] <- id
        let aId, bId = freshOfShape "streq_a" StringValue, freshOfShape "streq_b" StringValue
        let lenId, iId, sameId = freshIdent "streq_len", freshIdent "streq_i", freshIdent "streq_same"
        let a, b, len, i, same = HL.Var aId, HL.Var bId, HL.Var lenId, HL.Var iId, HL.Var sameId
        let body =
            HL.IfRawBool(
                rawSame a b,
                intLit 1L,
                HL.IfRawBool(
                    rawAnd (rawNe a dwJsNullLit) (rawNe b dwJsNullLit),
                    HL.Let(
                        [ lenId ],
                        fsharpStringLengthValue a,
                        HL.IfRawBool(
                            rawSame len (fsharpStringLengthValue b),
                            // Short strings (tags, keywords, attribute names) are compared here:
                            // the unit-by-unit loop costs less than a runtime call.
                            HL.IfRawBool(
                                rawLt len (intLit 17L),
                                HL.Let(
                                    [ iId ],
                                    intLit 0L,
                                    HL.Let(
                                        [ sameId ],
                                        intLit 1L,
                                        HL.Seq(
                                            HL.rawBoolWhileLoop
                                                (rawAnd (rawLt i len) (rawNonZero same))
                                                (HL.IfRawBool(
                                                    rawSame (lowerStringCharCodeAtValue a i) (lowerStringCharCodeAtValue b i),
                                                    HL.Set(iId, rawAdd i (intLit 1L)),
                                                    HL.Set(sameId, intLit 0L))),
                                            same))),
                                rawSame (strEq a b) (intLit 5L)),
                            intLit 0L)),
                    intLit 0L))
        structural.Defs.Add(id, HL.Params.plain [ aId; bId ], None, body)
        id

/// `compare a b` for two values of `shape`: -1, 0 or 1.
let rec private structuralCompare (shape: ValueShape) (a: HL.Expr) (b: HL.Expr) : HL.Expr =
    match shape with
    | IntValue _
    | CharValue
    | EnumValue _ ->
        bindOperands "cmp" a b (fun a b -> threeWay (intCompareFor shape Lt a b) (intCompareFor shape Gt a b))
    | FloatValue
    | RawFloat64Value ->
        // F#'s generic comparison on floats: the IEEE order, with nan below every number and
        // equal to itself (so that sorting and Set / Map are total).
        bindOperands "cmp" a b (fun a b ->
            let test intCmp code x y =
                (numericCompare (ICmp(W64, intCmp)) code [ { Expr = x; Shape = shape }; { Expr = y; Shape = shape } ]).Expr
            let eq x y = eqExprShapeDriven { Expr = x; Shape = shape } { Expr = y; Shape = shape }
            HL.IfRawBool(
                test Lt 0L a b,
                intLit -1L,
                HL.IfRawBool(
                    test Gt 2L a b,
                    intLit 1L,
                    HL.IfRawBool(
                        eq a b,
                        intLit 0L,
                        // At least one is nan.
                        HL.IfRawBool(eq b b, intLit -1L, HL.IfRawBool(eq a a, intLit 1L, intLit 0L))))))
    | StringValue -> HL.PlainClosureCall(HL.Var(stringCompareFn ()), [ a; b ])
    | _ when isCompositeShape shape -> HL.PlainClosureCall(HL.Var(cmpFnOf shape), [ a; b ])
    | other -> failwithf "typed-lower: comparison over a value of shape %A is not lowered (no structural order)" other

and private cmpFnOf (shape: ValueShape) : Ident.Ident =
    match structural.CmpFns.TryGetValue shape with
    | true, id -> id
    | _ ->
        let id = freshOfShape "cmp_fn" int32Shape
        structural.CmpFns[shape] <- id
        let aId = freshOfShape "cmp_a" shape
        let bId = freshOfShape "cmp_b" shape
        let body = cmpBodyOf shape (HL.Var aId) (HL.Var bId)
        structural.Defs.Add(id, HL.Params.plain [ aId; bId ], None, body)
        id

and private cmpBodyOf (shape: ValueShape) (a: HL.Expr) (b: HL.Expr) : HL.Expr =
    let unlessSame (body: HL.Expr) = HL.IfRawBool(rawSame a b, intLit 0L, body)
    let listsCompare (elemShape: ValueShape) (a: HL.Expr) (b: HL.Expr) =
        let curAId = freshIdent "cmp_cur_a"
        let curBId = freshIdent "cmp_cur_b"
        let resultId = freshIdent "cmp_result"
        let stepId = freshIdent "cmp_elem"
        let curA, curB, result = HL.Var curAId, HL.Var curBId, HL.Var resultId
        HL.Let(
            [ curAId ],
            a,
            HL.Let(
                [ curBId ],
                b,
                HL.Let(
                    [ resultId ],
                    intLit 0L,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (rawAnd (rawAnd (listIsConsRaw curA) (listIsConsRaw curB)) (rawIsZero result))
                            (HL.Let(
                                [ stepId ],
                                structuralCompare elemShape (listHeadValueForShape elemShape curA) (listHeadValueForShape elemShape curB),
                                HL.IfRawBool(
                                    rawNonZero (HL.Var stepId),
                                    HL.Set(resultId, HL.Var stepId),
                                    HL.Seq(HL.Set(curAId, listTailUnchecked curA), HL.Set(curBId, listTailUnchecked curB))))),
                        HL.IfRawBool(
                            rawNonZero result,
                            result,
                            // A proper prefix is smaller.
                            HL.IfRawBool(
                                listIsEmptyRaw curA,
                                HL.IfRawBool(listIsEmptyRaw curB, intLit 0L, intLit -1L),
                                intLit 1L))))))
    match shape with
    | TupleValue _
    | AnonRecordValue _ ->
        tupleElementShapes shape
        |> List.mapi (fun i elemShape ->
            fun () -> structuralCompare elemShape (tupleSlotValue elemShape a i) (tupleSlotValue elemShape b i))
        |> lexicographic
    | OptionValue elemShape
    | ValueOptionValue elemShape ->
        HL.IfRawBool(
            privateOptionSomeTest a,
            HL.IfRawBool(privateOptionSomeTest b, structuralCompare elemShape (optionPayload elemShape a) (optionPayload elemShape b), intLit 1L),
            HL.IfRawBool(privateOptionSomeTest b, intLit -1L, intLit 0L))
    | ResultValue(okShape, errorShape) ->
        let payload s v = aggregateSlotLoadExprForShape s (compactUnionField v 0)
        HL.IfRawBool(
            privateResultOkTest a,
            HL.IfRawBool(privateResultOkTest b, structuralCompare okShape (payload okShape a) (payload okShape b), intLit -1L),
            HL.IfRawBool(privateResultOkTest b, intLit 1L, structuralCompare errorShape (payload errorShape a) (payload errorShape b)))
    | ListValue elemShape -> unlessSame (listsCompare elemShape a b)
    | TypedSetValue elemShape ->
        unlessSame (listsCompare elemShape (treeToListHook { Expr = a; Shape = shape }).Expr (treeToListHook { Expr = b; Shape = shape }).Expr)
    | TypedMapValue(keyShape, valueShape) ->
        unlessSame (
            listsCompare
                (TupleValue [ keyShape; valueShape ])
                (treeToListHook { Expr = a; Shape = shape }).Expr
                (treeToListHook { Expr = b; Shape = shape }).Expr)
    | ArrayValue elemShape ->
        let lenAId, lenBId = freshIdent "cmp_len_a", freshIdent "cmp_len_b"
        let iId, resultId, stepId = freshIdent "cmp_i", freshIdent "cmp_result", freshIdent "cmp_elem"
        let lenA, lenB, i, result = HL.Var lenAId, HL.Var lenBId, HL.Var iId, HL.Var resultId
        let lt x y = HL.Op(ICmp(W64, Lt), [ x; y ])
        unlessSame (
            HL.Let(
                [ lenAId ],
                arrayLengthForShape shape a,
                HL.Let(
                    [ lenBId ],
                    arrayLengthForShape shape b,
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Ne), [ lenA; lenB ]),
                        threeWay (lt lenA lenB) (lt lenB lenA),
                        HL.Let(
                            [ iId ],
                            intLit 0L,
                            HL.Let(
                                [ resultId ],
                                intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (rawAnd (lt i lenA) (rawIsZero result))
                                        (HL.Let(
                                            [ stepId ],
                                            structuralCompare elemShape (arrayGetForShape shape a i) (arrayGetForShape shape b i),
                                            HL.IfRawBool(
                                                rawNonZero (HL.Var stepId),
                                                HL.Set(resultId, HL.Var stepId),
                                                HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ]))))),
                                    result)))))))
    | RecordValue _
    | GenericRecordValue _ ->
        let ty = nominalTypeOf "comparison" shape
        refuseUnlessStructurallyComparable ty.TypeDefinition
        let _, fields, _, scanned = recordLayoutOfType ty
        fields
        |> List.map (fun (slot, f, fieldShape) ->
            fun () ->
                structuralCompare fieldShape (recordRepresentationLoad ty scanned fieldShape f.IsMutable a slot f) (recordRepresentationLoad ty scanned fieldShape f.IsMutable b slot f))
        |> lexicographic
        |> unlessSame
    | UnionValue _
    | ChoiceValue _ ->
        let ty = nominalTypeOf "comparison" shape
        let ent = ty.TypeDefinition
        refuseUnlessStructurallyComparable ent
        let tagAId, tagBId = freshIdent "cmp_tag_a", freshIdent "cmp_tag_b"
        let tagA, tagB = HL.Var tagAId, HL.Var tagBId
        let cases =
            ent.UnionCases
            |> Seq.mapi (fun index case ->
                let fields, _, scanned = unionCaseLayoutOf ty case
                index, (fields, scanned))
            |> Seq.filter (fun (_, (fields, _)) -> not fields.IsEmpty)
            |> List.ofSeq
        let byCase =
            List.foldBack
                (fun (index: int, (fields, scanned)) rest ->
                    let fieldsCompare =
                        fields
                        |> List.map (fun (slot, _, fieldShape) ->
                            fun () ->
                                structuralCompare fieldShape (recordFieldLoad scanned fieldShape false a slot) (recordFieldLoad scanned fieldShape false b slot))
                        |> lexicographic
                    HL.IfRawBool(rawSame tagA (intLit (int64 index)), fieldsCompare, rest))
                cases
                (intLit 0L)
        let lt x y = HL.Op(ICmp(W64, Lt), [ x; y ])
        unlessSame (
            HL.Let(
                [ tagAId ],
                unionCaseIndexOf a,
                HL.Let(
                    [ tagBId ],
                    unionCaseIndexOf b,
                    HL.IfRawBool(HL.Op(ICmp(W64, Ne), [ tagA; tagB ]), threeWay (lt tagA tagB) (lt tagB tagA), byCase))))
    | other -> failwithf "typed-lower: no structural comparison for a value of shape %A" other

// ---------------------------------------------------------------------------
// SETS AND MAPS.
//
// An F# Set is a cons list of its elements and a Map a cons list of (key, value) tuples - that
// is the representation every shared emitter iterates. What makes such a list a Set / Map is an
// invariant the list has to keep: STRICTLY ASCENDING in the element's (key's) structural order,
// so no duplicates. Then iteration, `Set.toList`, `Map.fold`, `minElement` come out in F#'s
// order, and two equal sets are equal lists. (Before this, `Set.ofList` was the identity and a
// set iterated in insertion order with its duplicates.) Insertion is a linear walk: these are
// the small sets and maps of the layout engine, not a general-purpose balanced tree.
// ---------------------------------------------------------------------------

// ---------------------------------------------------------------------------
// SETS AND MAPS: a persistent balanced tree, an AVL tree as in FSharp.Core.
//
// The empty tree is 0 (the empty list's value, so `isEmpty` needs no tree-specific code). A node is
// a heap record [key; value; left; right; height; size] whose first two slots follow the tuple
// convention, so a node can be read as a (key, value) tuple and a Map's entry list is a list of
// its nodes. A Set is a tree whose value is the int 0.
//
// `size` is why `count` is O(1). Add and remove copy one path. Everything that walks the elements
// walks the sorted list `treeToList` builds, which is what comparison, hashing and enumeration
// need anyway: two trees with equal elements can have different shapes.
//
// GC: slots travel as SLOT BITS (no re-boxing of a float or int64), and the backend knows such a
// value is a reference only from its use. So no slot bits are held across a call: each function
// reads the fields of a node AFTER the calls it makes, from the node itself, and a key or value
// parameter is passed on before anything is allocated.
// ---------------------------------------------------------------------------

/// The bits of a slot of `shape`, unconverted. The getter is chosen from the same bit as the root
/// mask: a raw integer read with a getter the backend may root is rewritten by the collector
/// whenever it equals the offset of a young object.
let private slotBitsOf (shape: ValueShape) (record: HL.Expr) (slot: int64) =
    if aggregateSlotIsGcRoot shape then fsharpFieldGet FieldOps.FSharpPrivateImmutableFieldGet record slot
    else fsharpFieldGet FieldOps.FSharpPrivateImmutableFieldGetSmi record slot

let private treeNodeShape = UnknownValue
/// The value "shape" of a Set's tree: a raw 0, and not any type a Map could have, so a Set and a
/// Map<_, int> over one key type do not share functions (they enumerate differently).
let private TreeSetValueShape = EnumValue "__FSharpSetNoValue"
let private treeLeft (node: HL.Expr) = compactRecordFieldGet treeNodeShape false node 2L
let private treeRight (node: HL.Expr) = compactRecordFieldGet treeNodeShape false node 3L
let private treeHeightOfNode (node: HL.Expr) = compactRecordFieldGet hashTableCountShape false node 4L
/// The height of a tree, 0 for the empty one. `tree` is read several times: a variable.
let private treeHeight (tree: HL.Expr) = HL.IfRawBool(rawNonZero tree, treeHeightOfNode tree, intLit 0L)

let private avlFnsOf (keyShape: ValueShape) (valueShape: ValueShape) : AvlFns =
    let instance = keyShape, valueShape
    match structural.TreeFns.TryGetValue instance with
    | true, fns -> fns
    | _ ->
        // A tree is a node or 0, a node a heap record: every tree function returns a tagged value,
        // as its tree parameters are. The key and value slots of a node travel as slot bits.
        let tree prefix = Ident.withKind ValueKind.Value (freshIdent prefix)
        let slotBits prefix shape = Ident.withKind (aggregateSlotBitsKind shape) (freshIdent prefix)
        let fns =
            { Find = tree "tree_find"
              Add = tree "tree_add"
              Remove = tree "tree_remove"
              ToList = tree "tree_to_list" }
        structural.TreeFns[instance] <- fns
        let mkId, balId, removeMinId = tree "tree_mk", tree "tree_bal", tree "tree_remove_min"
        let mk k v l r = HL.PlainClosureCall(HL.Var mkId, [ k; v; l; r ])
        let bal k v l r = HL.PlainClosureCall(HL.Var balId, [ k; v; l; r ])
        let treeKeySlot (node: HL.Expr) = slotBitsOf keyShape node 0L
        let treeValueSlot (node: HL.Expr) = slotBitsOf valueShape node 1L
        let keyValue (slot: HL.Expr) = aggregateSlotLoadExprForShape keyShape slot
        let rawGt (a: HL.Expr) (b: HL.Expr) = HL.Op(ICmp(W64, Gt), [ a; b ])
        let let1 (id: Ident.Ident) value body = HL.Let([ id ], value, body)

        // mk (key slot, value slot, left, right)
        let () =
            let kId, vId, lId, rId = slotBits "mk_k" keyShape, slotBits "mk_v" valueShape, tree "mk_l", tree "mk_r"
            let hlId, hrId = freshIdent "mk_hl", freshIdent "mk_hr"
            let l, r, hl, hr = HL.Var lId, HL.Var rId, HL.Var hlId, HL.Var hrId
            let body =
                let1 hlId (treeHeight l) (
                    let1 hrId (treeHeight r) (
                        fsharpTupleNewWithMask
                            [ HL.Var kId
                              HL.Var vId
                              l
                              r
                              rawAdd (HL.IfRawBool(rawGt hl hr, hl, hr)) (intLit 1L)
                              rawAdd (rawAdd (treeCount l) (treeCount r)) (intLit 1L) ]
                            [ aggregateSlotIsGcRoot keyShape; aggregateSlotIsGcRoot valueShape; true; true; false; false ]))
            structural.Defs.Add(mkId, HL.Params.plain [ kId; vId; lId; rId ], None, body)

        // bal: mk, rotating when the two sides differ by more than one.
        let () =
            let kId, vId, lId, rId = slotBits "bal_k" keyShape, slotBits "bal_v" valueShape, tree "bal_l", tree "bal_r"
            let hlId, hrId, innerId, aId, bId =
                freshIdent "bal_hl", freshIdent "bal_hr", freshIdent "bal_inner", freshIdent "bal_a", freshIdent "bal_b"
            let k, v, l, r, hl, hr = HL.Var kId, HL.Var vId, HL.Var lId, HL.Var rId, HL.Var hlId, HL.Var hrId
            let inner, a, b = HL.Var innerId, HL.Var aId, HL.Var bId
            let leftHeavy =
                let1 innerId (treeRight l) (
                    HL.IfRawBool(
                        rawGe (treeHeight (treeLeft l)) (treeHeight inner),
                        // single rotation
                        let1 bId (mk k v inner r) (mk (treeKeySlot l) (treeValueSlot l) (treeLeft l) b),
                        // double rotation
                        let1 bId (mk k v (treeRight inner) r) (
                            let1 aId (mk (treeKeySlot l) (treeValueSlot l) (treeLeft l) (treeLeft inner)) (
                                mk (treeKeySlot inner) (treeValueSlot inner) a b))))
            let rightHeavy =
                let1 innerId (treeLeft r) (
                    HL.IfRawBool(
                        rawGe (treeHeight (treeRight r)) (treeHeight inner),
                        let1 aId (mk k v l inner) (mk (treeKeySlot r) (treeValueSlot r) a (treeRight r)),
                        let1 aId (mk k v l (treeLeft inner)) (
                            let1 bId (mk (treeKeySlot r) (treeValueSlot r) (treeRight inner) (treeRight r)) (
                                mk (treeKeySlot inner) (treeValueSlot inner) a b))))
            let body =
                let1 hlId (treeHeight l) (
                    let1 hrId (treeHeight r) (
                        HL.IfRawBool(
                            rawGt hl (rawAdd hr (intLit 1L)),
                            leftHeavy,
                            HL.IfRawBool(rawGt hr (rawAdd hl (intLit 1L)), rightHeavy, mk k v l r))))
            structural.Defs.Add(balId, HL.Params.plain [ kId; vId; lId; rId ], None, body)

        // Find (key, tree) -> the node, or 0
        let () =
            let keyId, treeId, curId, resultId, cmpId =
                freshOfShape "find_key" keyShape, tree "find_tree", freshIdent "find_cur", freshIdent "find_result", freshIdent "find_cmp"
            let cur, result, c = HL.Var curId, HL.Var resultId, HL.Var cmpId
            let body =
                let1 curId (HL.Var treeId) (
                    let1 resultId (intLit 0L) (
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (rawNonZero cur)
                                (let1 cmpId (structuralCompare keyShape (HL.Var keyId) (keyValue (treeKeySlot cur))) (
                                    HL.IfRawBool(
                                        rawIsZero c,
                                        HL.Seq(HL.Set(resultId, cur), HL.Set(curId, intLit 0L)),
                                        HL.IfRawBool(rawLt c (intLit 0L), HL.Set(curId, treeLeft cur), HL.Set(curId, treeRight cur))))),
                            result)))
            structural.Defs.Add(fns.Find, HL.Params.plain [ keyId; treeId ], None, body)

        // Add (key slot, value slot, tree)
        let () =
            let kId, vId, treeId, cmpId, subId =
                slotBits "add_k" keyShape, slotBits "add_v" valueShape, tree "add_tree", freshIdent "add_cmp", freshIdent "add_sub"
            let k, v, t, c, sub = HL.Var kId, HL.Var vId, HL.Var treeId, HL.Var cmpId, HL.Var subId
            let recur child = HL.PlainClosureCall(HL.Var fns.Add, [ k; v; child ])
            let body =
                HL.IfRawBool(
                    rawIsZero t,
                    mk k v (intLit 0L) (intLit 0L),
                    let1 cmpId (structuralCompare keyShape (keyValue k) (keyValue (treeKeySlot t))) (
                        HL.IfRawBool(
                            rawLt c (intLit 0L),
                            let1 subId (recur (treeLeft t)) (bal (treeKeySlot t) (treeValueSlot t) sub (treeRight t)),
                            HL.IfRawBool(
                                rawIsZero c,
                                // An equal key replaces the stored one, as in F#'s Map.
                                mk k v (treeLeft t) (treeRight t),
                                let1 subId (recur (treeRight t)) (bal (treeKeySlot t) (treeValueSlot t) (treeLeft t) sub)))))
            structural.Defs.Add(fns.Add, HL.Params.plain [ kId; vId; treeId ], None, body)

        // removeMin (tree)
        let () =
            let treeId, subId = tree "rmin_tree", freshIdent "rmin_sub"
            let t, sub = HL.Var treeId, HL.Var subId
            let body =
                HL.IfRawBool(
                    rawIsZero (treeLeft t),
                    treeRight t,
                    let1 subId (HL.PlainClosureCall(HL.Var removeMinId, [ treeLeft t ])) (
                        bal (treeKeySlot t) (treeValueSlot t) sub (treeRight t)))
            structural.Defs.Add(removeMinId, HL.Params.plain [ treeId ], None, body)

        // Remove (key, tree)
        let () =
            let keyId, treeId, cmpId, subId, minId =
                freshOfShape "rem_key" keyShape, tree "rem_tree", freshIdent "rem_cmp", freshIdent "rem_sub", freshIdent "rem_min"
            let key, t, c, sub, m = HL.Var keyId, HL.Var treeId, HL.Var cmpId, HL.Var subId, HL.Var minId
            let recur child = HL.PlainClosureCall(HL.Var fns.Remove, [ key; child ])
            let minLoop =
                HL.rawBoolWhileLoop (rawNonZero (treeLeft m)) (HL.Set(minId, treeLeft m))
            let body =
                HL.IfRawBool(
                    rawIsZero t,
                    intLit 0L,
                    let1 cmpId (structuralCompare keyShape key (keyValue (treeKeySlot t))) (
                        HL.IfRawBool(
                            rawLt c (intLit 0L),
                            let1 subId (recur (treeLeft t)) (bal (treeKeySlot t) (treeValueSlot t) sub (treeRight t)),
                            HL.IfRawBool(
                                HL.Op(ICmp(W64, Gt), [ c; intLit 0L ]),
                                let1 subId (recur (treeRight t)) (bal (treeKeySlot t) (treeValueSlot t) (treeLeft t) sub),
                                HL.IfRawBool(
                                    rawIsZero (treeLeft t),
                                    treeRight t,
                                    HL.IfRawBool(
                                        rawIsZero (treeRight t),
                                        treeLeft t,
                                        let1 minId (treeRight t) (
                                            HL.Seq(
                                                minLoop,
                                                let1 subId (HL.PlainClosureCall(HL.Var removeMinId, [ treeRight t ])) (
                                                    bal (treeKeySlot m) (treeValueSlot m) (treeLeft t) sub)))))))))
            structural.Defs.Add(fns.Remove, HL.Params.plain [ keyId; treeId ], None, body)

        // ToList (tree, tail): the elements, ascending, in front of `tail`.
        let () =
            let treeId, tailId = tree "tolist_tree", tree "tolist_tail"
            let t, tail = HL.Var treeId, HL.Var tailId
            let body (element: HL.Expr) =
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (rawNonZero t)
                        (HL.Seq(
                            HL.Set(tailId, HL.PlainClosureCall(HL.Var fns.ToList, [ treeRight t; tail ])),
                            HL.Seq(HL.Set(tailId, element), HL.Set(treeId, treeLeft t)))),
                    tail)
            let element =
                if valueShape = TreeSetValueShape then
                    listConsSlotBitsWithHeadShape (treeKeySlot t) tail keyShape
                else
                    listConsWithHeadShape t tail (TupleValue [ keyShape; valueShape ])
            structural.Defs.Add(fns.ToList, HL.Params.plain [ treeId; tailId ], None, body element)
        fns

/// The sorted list of a tree: of keys for a Set, of (key, value) entries (its nodes) for a Map.
let private treeToList (tree: LoweredExpr) : LoweredExpr =
    match tree.Shape with
    | TypedSetValue elemShape ->
        { Expr = HL.PlainClosureCall(HL.Var (avlFnsOf elemShape TreeSetValueShape).ToList, [ tree.Expr; listNilValue ]); Shape = ListValue elemShape }
    | TypedMapValue(keyShape, valueShape) ->
        { Expr = HL.PlainClosureCall(HL.Var (avlFnsOf keyShape valueShape).ToList, [ tree.Expr; listNilValue ])
          Shape = ListValue(TupleValue [ keyShape; valueShape ]) }
    | other -> failwithf "typed-lower: a set or map is a tree, not a value of shape %A" other

/// A `SortedSet<T>` is a one-slot cell holding a Set's tree (SETS AND MAPS): the same order, the
/// same functions, and the set replaced on each change.
let private sortedSetElementShape (shape: ValueShape) =
    match shape with
    | ClassValue("System.Collections.Generic.SortedSet`1", [ elem ]) -> Some elem
    | _ -> None

let private sortedSetTree (set: LoweredExpr) : LoweredExpr =
    match sortedSetElementShape set.Shape with
    | Some elem -> { Expr = cellGet [ TypedSetValue elem ] 0 set.Expr; Shape = TypedSetValue elem }
    | None -> failwithf "typed-lower: not a SortedSet: a value of shape %A" set.Shape

let private setElementShapeOf (shape: ValueShape) =
    match shape with
    | TypedSetValue elem -> elem
    | other -> failwithf "typed-lower: a set is a tree here, not a value of shape %A" other

let private setAddValue (item: LoweredExpr) (set: LoweredExpr) : LoweredExpr =
    let elemShape = setElementShapeOf set.Shape
    let fns = avlFnsOf elemShape TreeSetValueShape
    { Expr = HL.PlainClosureCall(HL.Var fns.Add, [ aggregateSlotExprForShape elemShape item.Expr; intLit 0L; set.Expr ]); Shape = set.Shape }

let private setRemoveValue (item: LoweredExpr) (set: LoweredExpr) : LoweredExpr =
    let elemShape = setElementShapeOf set.Shape
    { Expr = HL.PlainClosureCall(HL.Var (avlFnsOf elemShape TreeSetValueShape).Remove, [ item.Expr; set.Expr ]); Shape = set.Shape }

/// `Set.contains`: a raw bool.
let private setContainsValue (item: LoweredExpr) (set: LoweredExpr) : LoweredExpr =
    let elemShape = setElementShapeOf set.Shape
    { Expr = rawNonZero (HL.PlainClosureCall(HL.Var (avlFnsOf elemShape TreeSetValueShape).Find, [ item.Expr; set.Expr ])); Shape = int32Shape }

let private mapShapesOf (shape: ValueShape) =
    match shape with
    | TypedMapValue(k, v) -> k, v
    | ListValue(TupleValue [ k; v ]) -> k, v
    | other -> failwithf "typed-lower: a map is a tree of (key, value) here, not a value of shape %A" other

let private mapAddValue (key: LoweredExpr) (value: LoweredExpr) (map: LoweredExpr) : LoweredExpr =
    let keyShape, valueShape = mapShapesOf map.Shape
    let fns = avlFnsOf keyShape valueShape
    { Expr =
        HL.PlainClosureCall(
            HL.Var fns.Add,
            [ aggregateSlotExprForShape keyShape key.Expr; aggregateSlotExprForShape valueShape value.Expr; map.Expr ])
      Shape = TypedMapValue(keyShape, valueShape) }

let private mapRemoveValue (key: LoweredExpr) (map: LoweredExpr) : LoweredExpr =
    let keyShape, valueShape = mapShapesOf map.Shape
    { Expr = HL.PlainClosureCall(HL.Var (avlFnsOf keyShape valueShape).Remove, [ key.Expr; map.Expr ])
      Shape = TypedMapValue(keyShape, valueShape) }

/// The node of `key` in a map, or 0.
let private mapFindNode (key: LoweredExpr) (map: LoweredExpr) =
    let keyShape, valueShape = mapShapesOf map.Shape
    HL.PlainClosureCall(HL.Var (avlFnsOf keyShape valueShape).Find, [ key.Expr; map.Expr ])

/// `Map.tryFind`: an option.
let private mapTryFindValue (key: LoweredExpr) (map: LoweredExpr) : LoweredExpr =
    let _, valueShape = mapShapesOf map.Shape
    let nodeId = freshIdent "map_found"
    { Expr =
        HL.Let(
            [ nodeId ],
            mapFindNode key map,
            HL.IfRawBool(
                rawNonZero (HL.Var nodeId),
                lowerOptionSome valueShape (aggregateSlotLoadExprForShape valueShape (slotBitsOf valueShape (HL.Var nodeId) 1L)),
                lowerOptionNone ()))
      Shape = OptionValue valueShape }

/// `Map.find` / `m.[key]`: a missing key throws, as in .NET.
let private mapFindValue (key: LoweredExpr) (map: LoweredExpr) : LoweredExpr =
    let _, valueShape = mapShapesOf map.Shape
    let nodeId = freshIdent "map_found"
    { Expr =
        HL.Let(
            [ nodeId ],
            mapFindNode key map,
            HL.IfRawBool(
                rawNonZero (HL.Var nodeId),
                aggregateSlotLoadExprForShape valueShape (slotBitsOf valueShape (HL.Var nodeId) 1L),
                throwExn KeyNotFoundChain (stringLit "The given key was not present in the dictionary.")))
      Shape = valueShape }

/// The entry shape of a map value, and the same value as the sorted list of its entries.
let private mapEntryShapeOf (shape: ValueShape) =
    match shape with
    | TypedMapValue(k, v) -> TupleValue [ k; v ]
    | ListValue(TupleValue [ _; _ ] as entry) -> entry
    | other -> failwithf "typed-lower: not a map: a value of shape %A" other

let private mapAsEntryList (map: LoweredExpr) : LoweredExpr =
    match map.Shape with
    | TypedMapValue _ -> treeToList map
    | _ -> map

/// The (key, value) of a map entry. `entry.Expr` is read twice, so it must be a variable - which
/// is what the iterating emitters hand an Applier.
let private mapEntryParts (entry: LoweredExpr) : LoweredExpr * LoweredExpr =
    match entry.Shape with
    | TupleValue [ keyShape; valueShape ] ->
        { Expr = tupleSlotValue keyShape entry.Expr 0; Shape = keyShape },
        { Expr = tupleSlotValue valueShape entry.Expr 1; Shape = valueShape }
    | other -> failwithf "typed-lower: a map entry is a (key, value) tuple, not a value of shape %A" other

/// `Set.ofList` / `Set.ofSeq` / `set`: every element of `source` added in turn (so the result is
/// sorted and duplicate-free whatever the source's order).
let private setOfSequence (resultShape: ValueShape) (source: LoweredExpr) : LoweredExpr =
    let add : Applier =
        fun _ args ->
            match args with
            | [ acc; item ] -> setAddValue item acc
            | _ -> failwith "typed-lower: Set.ofSeq step expects (set, item)"
    { lowerCollectionFoldValue add { Expr = listNilValue; Shape = resultShape } source with Shape = resultShape }

/// `Map.ofList` / `Map.ofSeq`: every (key, value) of `source` added in turn - a later entry for
/// the same key replaces the earlier one, as in F#.
let private mapOfSequence (resultShape: ValueShape) (source: LoweredExpr) : LoweredExpr =
    let add : Applier =
        fun _ args ->
            match args with
            | [ acc; entry ] ->
                let key, value = mapEntryParts entry
                mapAddValue key value acc
            | _ -> failwith "typed-lower: Map.ofSeq step expects (map, entry)"
    { lowerCollectionFoldValue add { Expr = listNilValue; Shape = resultShape } source with Shape = resultShape }

/// `Map.filter`-style results: a sorted entry list as a map.
let private mapOfEntryList (resultShape: ValueShape) (entries: LoweredExpr) = mapOfSequence resultShape entries

/// The hooks the shared emitters consult (LayoutIntrinsics: HOOKS). Installed for one lowering.
let private withStructuralHooks (f: unit -> 'T) : 'T =
    /// The shape two operands are compared at. The checker gives both sides one type; the
    /// emitters occasionally hand over a less precise shape for one of them.
    let commonShape (what: string) (left: LoweredExpr) (right: LoweredExpr) : ValueShape option =
        if left.Shape = right.Shape then Some left.Shape
        else
            match mergeValueShape left.Shape right.Shape with
            | UnknownValue when isCompositeShape left.Shape || isCompositeShape right.Shape ->
                // Guessing here is how records came to be compared by reference.
                failwithf "typed-lower: %s between values of different shapes (%A and %A)" what left.Shape right.Shape
            | UnknownValue -> None
            | merged -> Some merged
    let savedEq, savedCmp = structuralEqualityHook, structuralCompareHook
    let savedStringEq = stringEqualHook
    let savedToList = treeToListHook
    structuralEqualityHook <-
        fun left right ->
            let claimed shape =
                match shape with
                | EnumValue _ | CharValue | ClassValue _ | FunctionValue _ -> true
                | _ -> isCompositeShape shape
            if claimed left.Shape || claimed right.Shape then
                commonShape "equality" left right |> Option.map (fun shape -> structuralEq shape left.Expr right.Expr)
            else None
    structuralCompareHook <-
        fun left right ->
            let claimed shape =
                match shape with
                | StringValue | EnumValue _ -> true
                | _ -> isCompositeShape shape
            if claimed left.Shape || claimed right.Shape then
                commonShape "comparison" left right |> Option.map (fun shape -> structuralCompare shape left.Expr right.Expr)
            else None
    stringEqualHook <- fun left right -> HL.PlainClosureCall(HL.Var(stringEqFn ()), [ left; right ])
    treeToListHook <- treeToList
    try f ()
    finally
        structuralEqualityHook <- savedEq
        structuralCompareHook <- savedCmp
        stringEqualHook <- savedStringEq
        treeToListHook <- savedToList

// ---------------------------------------------------------------------------
// HASHING.
//
// The collector MOVES every object, so an address is neither a structural hash (two equal values
// live at two addresses) nor an identity (the address changes at the next collection).
//
//   hash x          generated from x's shape, one function per composite shape, combining the
//                   hashes of its parts, so structurally equal values hash equal. (The numbers
//                   are not .NET's for composites; no portable program depends on them.)
//   PhysicalHash x  1 + the position of x in the identity table: a hash table keyed on the
//                   reference (see `physicalHashBody`). The table is a GC root like any other
//                   value, so the collector keeps its entries pointing at the moved objects, and
//                   the answer is stable for the object's life and distinct between objects.
//
// A value with no structural hash (a class instance, a BCL object: their equality is reference
// identity) hashes as PhysicalHash does, which is what makes such a value a Dictionary key.
// ---------------------------------------------------------------------------

/// The case fold of an IgnoreCase comparison (StringComparison mode: 1 CurrentCultureIgnoreCase,
/// 3 InvariantCultureIgnoreCase, 5 OrdinalIgnoreCase). Ordinal ignore-case is .NET's: both sides
/// upper-cased with the invariant simple mapping, except U+017F and U+16EBB..16ED3 (the Kelvin sign is not 'k'
/// there, nor long s 'S'): fsharp_string_ordinal_ignore_case_fold. The culture modes compare by
/// collation in .NET, which this does not implement; folding to lower case is the closer
/// approximation (the Kelvin sign IS 'k' there) and the known divergence.
let private ignoreCaseFold (mode: int64) (e: HL.Expr) : HL.Expr =
    if mode = 5L then call "fsharp_string_ordinal_ignore_case_fold" [ e ]
    else StringOps.caseConversion StringOps.FSharpStringToLower e

let private hashCombine (acc: HL.Expr) (item: HL.Expr) : HL.Expr =
    // acc * 33 ^ item, kept non-negative in 31 bits. `acc` is used twice, so a compound one is
    // bound first: folded over n parts, the expression would otherwise have 2^n copies of the
    // first part (a record of 18 fields gave a hash function of 300 000 nodes).
    let combine acc =
        let acc33 = HL.Op(IAdd W64, [ HL.Op(IShl W64, [ acc; intLit 5L ]); acc ])
        HL.Op(IAnd W64, [ HL.Op(IXor W64, [ acc33; item ]); intLit 0x7FFFFFFFL ])
    match acc with
    | HL.Var _ | HL.Lit _ -> combine acc
    | _ ->
        let accId = freshIdent "hash_part"
        HL.Let([ accId ], acc, combine (HL.Var accId))

let private physicalHashFn () : Ident.Ident =
    match structural.PhysicalHashFn with
    | Some id -> id
    | None ->
        let id = freshOfShape "physical_hash" int32Shape
        structural.PhysicalHashFn <- Some id
        id

/// The hash of a value of `shape`. Scalars are hashed inline; every composite shape gets one
/// generated function (so recursive types - a list, a tree - recurse through it).
let rec private structuralHash (shape: ValueShape) (value: HL.Expr) : HL.Expr =
    match shape with
    // The integer types hash exactly as FSharp.Core's `hash` does (prim-types.fs HashSByte,
    // HashInt16, HashChar, HashInt64, ...): the value itself up to 32 bits, the two halves
    // xor-ed for 64.
    | IntValue(W8, Signed) ->
        let vId = freshIdent "hash_v"
        HL.Let([ vId ], value, HL.Op(IXor W64, [ HL.Op(IShl W64, [ HL.Var vId; intLit 8L ]); HL.Var vId ]))
    | IntValue(W16, Signed) ->
        let vId = freshIdent "hash_v"
        HL.Let(
            [ vId ],
            value,
            HL.Op(IOr W64, [ HL.Op(IAnd W64, [ HL.Var vId; intLit 0xFFFFL ]); HL.Op(IShl W64, [ HL.Var vId; intLit 16L ]) ]))
    | CharValue ->
        let vId = freshIdent "hash_v"
        HL.Let([ vId ], value, HL.Op(IOr W64, [ HL.Op(IShl W64, [ HL.Var vId; intLit 16L ]); HL.Var vId ]))
    | IntValue(W64, _) ->
        let vId = freshIdent "hash_v"
        HL.Let([ vId ], value, HL.Op(IXor W64, [ HL.Var vId; HL.Op(IShrU W64, [ HL.Var vId; intLit 32L ]) ]))
    | IntValue _ | EnumValue _ -> value
    | FloatValue | RawFloat64Value ->
        let bitsId = freshIdent "hash_bits"
        HL.Let(
            [ bitsId ],
            rawFloat64BitsExprForShape shape value,
            HL.Op(
                IAnd W64,
                [ HL.Op(IXor W64, [ HL.Var bitsId; HL.Op(IShrU W64, [ HL.Var bitsId; intLit 32L ]) ]); intLit 0x7FFFFFFFL ]))
    | _ when shape = StringValue || isCompositeShape shape ->
        HL.PlainClosureCall(HL.Var(hashFnOf shape), [ value ])
    | _ -> HL.PlainClosureCall(HL.Var(physicalHashFn ()), [ value ])

and private hashFnOf (shape: ValueShape) : Ident.Ident =
    match structural.HashFns.TryGetValue shape with
    | true, id -> id
    | _ ->
        let id = freshOfShape "hash_fn" int32Shape
        // Registered BEFORE the body is generated: a recursive type refers back to it.
        structural.HashFns[shape] <- id
        let argId = freshOfShape "hash_arg" shape
        let body = hashBodyOf shape (HL.Var argId)
        structural.Defs.Add(id, HL.Params.plain [ argId ], None, body)
        id

and private hashBodyOf (shape: ValueShape) (v: HL.Expr) : HL.Expr =
    let accId = freshIdent "hash_acc"
    let acc = HL.Var accId
    /// Fold the hash of each element of the cons list `source` into `seed`.
    let overList (elemShape: ValueShape) (seed: int64) (source: HL.Expr) =
        let curId = freshIdent "hash_cur"
        let cur = HL.Var curId
        let item = structuralHash elemShape (listHeadValueForShape elemShape cur)
        HL.Let(
            [ accId ],
            intLit seed,
            HL.Let(
                [ curId ],
                source,
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(HL.Set(accId, hashCombine acc item), HL.Set(curId, listTailUnchecked cur))),
                    acc)))
    let combineAll (seed: int64) (parts: HL.Expr list) =
        parts |> List.fold hashCombine (intLit seed)
    match shape with
    | StringValue ->
        let iId = freshIdent "hash_i"
        let lenId = freshIdent "hash_len"
        let i = HL.Var iId
        // `hash (null: string)` is 0.
        HL.IfRawBool(
            rawSame v dwJsNullLit,
            intLit 0L,
            HL.Let(
                [ accId ],
                intLit 5381L,
                HL.Let(
                    [ lenId ],
                    fsharpStringLengthValue v,
                    HL.Let(
                        [ iId ],
                        intLit 0L,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (HL.Op(ICmp(W64, Lt), [ i; HL.Var lenId ]))
                                (HL.Seq(
                                    HL.Set(accId, hashCombine acc (lowerStringCharCodeAtValue v i)),
                                    HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])))),
                            acc)))))
    | TupleValue _
    | AnonRecordValue _ ->
        tupleElementShapes shape
        |> List.mapi (fun i elemShape -> structuralHash elemShape (tupleSlotValue elemShape v i))
        |> combineAll 23L
    | OptionValue elemShape
    | ValueOptionValue elemShape ->
        HL.IfRawBool(privateOptionSomeTest v, hashCombine (intLit 1L) (structuralHash elemShape (optionPayload elemShape v)), intLit 0L)
    | ResultValue(okShape, errorShape) ->
        let payload s = aggregateSlotLoadExprForShape s (compactUnionField v 0)
        HL.IfRawBool(
            privateResultOkTest v,
            hashCombine (intLit 1L) (structuralHash okShape (payload okShape)),
            hashCombine (intLit 2L) (structuralHash errorShape (payload errorShape)))
    | ListValue elemShape -> overList elemShape 17L v
    // A Set / Map hashes as its sorted list, so equal sets hash equal.
    | TypedSetValue elemShape -> overList elemShape 13L (treeToList { Expr = v; Shape = shape }).Expr
    | TypedMapValue(keyShape, valueShape) -> overList (TupleValue [ keyShape; valueShape ]) 19L (treeToList { Expr = v; Shape = shape }).Expr
    | ArrayValue elemShape ->
        let iId = freshIdent "hash_i"
        let i = HL.Var iId
        HL.Let(
            [ accId ],
            intLit 29L,
            HL.Let(
                [ iId ],
                intLit 0L,
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (HL.Op(ICmp(W64, Lt), [ i; arrayLengthForShape shape v ]))
                        (HL.Seq(
                            HL.Set(accId, hashCombine acc (structuralHash elemShape (arrayGetForShape shape v i))),
                            HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])))),
                    acc)))
    | RecordValue _
    | GenericRecordValue _ ->
        let ty = nominalTypeOf "hashing" shape
        if hasCustomEquality ty.TypeDefinition then customHashCall ty v
        elif isReferenceEqualityEntity ty.TypeDefinition then HL.PlainClosureCall(HL.Var(physicalHashFn ()), [ v ])
        else
            let _, fields, _, scanned = recordLayoutOfType ty
            fields
            |> List.map (fun (slot, f, fieldShape) -> structuralHash fieldShape (recordRepresentationLoad ty scanned fieldShape f.IsMutable v slot f))
            |> combineAll 31L
    | UnionValue _
    | ChoiceValue _ ->
        let ty = nominalTypeOf "hashing" shape
        let ent = ty.TypeDefinition
        if hasCustomEquality ent then customHashCall ty v
        elif isReferenceEqualityEntity ent then HL.PlainClosureCall(HL.Var(physicalHashFn ()), [ v ])
        else
            let tagId = freshIdent "hash_tag"
            let tag = HL.Var tagId
            let cases =
                ent.UnionCases
                |> Seq.mapi (fun index case ->
                    let fields, _, scanned = unionCaseLayoutOf ty case
                    let parts =
                        fields
                        |> List.map (fun (slot, _, fieldShape) -> structuralHash fieldShape (recordFieldLoad scanned fieldShape false v slot))
                    index, combineAll (int64 index + 37L) parts)
                |> List.ofSeq
            HL.Let(
                [ tagId ],
                unionCaseIndexOf v,
                List.foldBack
                    (fun (index: int, body) rest -> HL.IfRawBool(rawSame tag (intLit (int64 index)), body, rest))
                    cases
                    (intLit 0L))
    | other -> failwithf "typed-lower: structural hash of a value of shape %A" other

// ---------------------------------------------------------------------------
// HASH TABLES: Dictionary, HashSet, the identity table.
//
// A table is a cell [entries; buckets; count; free head; shift]:
//
//   entries  a resize array of entries, in SLOT order. It is what enumeration walks.
//   buckets  a compact array of chain heads (an entry, or 0).
//   count    live entries.
//   free     the slot of the last removed entry, or -1; the removed entries chain through their
//            index slot.
//   shift    a hash selects bucket (hash * golden ratio, low 32 bits) >>> shift. Keys are often
//            multiples of something (an int key is its own hash), and a power-of-two table that
//            took the low bits of the hash would pile them into a few buckets.
//
// An entry is a heap record [key; value; hash; next; index], which a (key, value) tuple reader can
// read as a tuple: the first two slots follow the tuple convention (`aggregateSlotExprForShape`).
// `next` is a direct reference, so a lookup follows no array. `hash` is negative in a removed
// entry. A HashSet is a table whose value is the int 0.
//
// ENUMERATION ORDER is .NET's, which programs can see: slots in order, a removed entry's slot taken
// (last removed first) by the next addition, and order untouched by growth.
//
// EQUALITY is what .NET's default comparer says: `structuralEq`, except that a float key equals
// itself when it is nan (Double.Equals), and 0.0 and -0.0 are one key.
//
// Not matched: a null key does not throw ArgumentNullException, and changing a collection while
// enumerating it does not throw (enumeration runs over a snapshot list of its entries).
//
// LIMIT: the bucket array stops at 2^15 (set when a compact array held at most 65534 elements; F#
// arrays now have 32-bit lengths, and raising it is a separate change to measure). Past
// that a table keeps working and its chains lengthen (about 3 at 10^5 entries, 30 at 10^6).
// ---------------------------------------------------------------------------

/// Store the bits of a slot of `shape`. The store, like the load (`slotBitsOf`), is chosen from the
/// root bit: a raw integer stored with the reference store makes the backend treat the value, and
/// every caller's argument it came from, as a reference, which the collector then rewrites.
let private slotSetOf (shape: ValueShape) (record: HL.Expr) (slot: int64) (bits: HL.Expr) =
    if aggregateSlotIsGcRoot shape then fsharpPackedFieldSet record slot bits
    else FieldOps.fieldSet FieldOps.FSharpPrivateFieldSetSmiUnchecked record (intLit slot) bits

let private hashEntrySlotShape = UnknownValue
let private hashBucketsShape = ArrayValue UnknownValue
let private hashTableShapes =
    [ hashTableEntriesShape; hashBucketsShape; hashTableCountShape; hashTableCountShape; hashTableCountShape ]
let [<Literal>] private InitialBuckets = 8L
let [<Literal>] private InitialShift = 29L
let [<Literal>] private MaxBuckets = 32768L

let private hashEntryNext (entry: HL.Expr) = compactRecordFieldGet hashEntrySlotShape true entry 3L
let private hashEntrySetNext (entry: HL.Expr) (next: HL.Expr) = compactRecordFieldSet hashEntrySlotShape entry 3L next
let private hashEntryIndex (entry: HL.Expr) = compactRecordFieldGet hashTableCountShape true entry 4L
let private hashEntrySetInt (entry: HL.Expr) (slot: int64) (value: HL.Expr) =
    compactRecordFieldSet hashTableCountShape entry slot (compactRecordFieldStoredValue hashTableCountShape hashTableCountShape value)

let private hashBucketOf (hash: HL.Expr) (shift: HL.Expr) =
    HL.Op(IShrU W64, [ HL.Op(IAnd W64, [ HL.Op(IMul W64, [ hash; intLit 0x9E3779B1L ]); intLit 0xFFFFFFFFL ]); shift ])

let private hashTableNew () =
    let entriesId = freshIdent "hash_table_entries"
    let bucketsId = freshIdent "hash_table_buckets"
    HL.Let(
        [ entriesId ],
        fsharpResizeArrayNew (),
        HL.Let(
            [ bucketsId ],
            fsharpFixedArrayAlloc UnknownValue (intLit InitialBuckets),
            cellNew
                "__FSharpHashTable"
                hashTableShapes
                [ HL.Var entriesId; HL.Var bucketsId; intLit 0L; intLit -1L; intLit InitialShift ]))

/// The hash a table stores for a key: non-negative, and equal for keys its equality calls equal.
let private tableKeyHash (keyShape: ValueShape) (key: HL.Expr) =
    let raw =
        match keyShape with
        | FloatValue
        | RawFloat64Value ->
            HL.IfRawBool(
                eqExprShapeDriven { Expr = key; Shape = keyShape } { Expr = zeroValueForShape keyShape; Shape = keyShape },
                intLit 0L,
                structuralHash keyShape key)
        | _ -> structuralHash keyShape key
    HL.Op(IAnd W64, [ raw; intLit 0x7FFFFFFFL ])

let private tableKeyEq (keyShape: ValueShape) (a: HL.Expr) (b: HL.Expr) =
    match keyShape with
    | FloatValue
    | RawFloat64Value ->
        let eq x y = eqExprShapeDriven { Expr = x; Shape = keyShape } { Expr = y; Shape = keyShape }
        HL.IfRawBool(eq a b, intLit 1L, HL.IfRawBool(eq a a, intLit 0L, HL.IfRawBool(eq b b, intLit 0L, intLit 1L)))
    | _ -> structuralEq keyShape a b

/// Rebuild the buckets from the entries, at `shift` (a table of 2^(32 - shift) buckets). The new
/// array is allocated first: a collection moves the table, not its meaning.
let private hashTableRehashFn () : Ident.Ident =
    match structural.TextFns.TryGetValue "hash_table_rehash" with
    | true, id -> id
    | _ ->
        let id = freshOfShape "hash_table_rehash" int32Shape
        structural.TextFns["hash_table_rehash"] <- id
        let tableId, shiftId, bucketsId =
            Ident.withKind ValueKind.Value (freshIdent "rehash_table"), freshOfShape "rehash_shift" int64Shape, freshIdent "rehash_buckets"
        let entriesId, lenId, iId = freshIdent "rehash_entries", freshIdent "rehash_len", freshIdent "rehash_i"
        let entryId, bucketId = freshIdent "rehash_entry", freshIdent "rehash_bucket"
        let table, shift, buckets = HL.Var tableId, HL.Var shiftId, HL.Var bucketsId
        let entries, len, i, entry, bucket = HL.Var entriesId, HL.Var lenId, HL.Var iId, HL.Var entryId, HL.Var bucketId
        let reinsert =
            HL.Let(
                [ entryId ],
                fsharpResizeArrayGetRaw entries i,
                HL.IfRawBool(
                    rawGe (hashEntryHash entry) (intLit 0L),
                    HL.Let(
                        [ bucketId ],
                        hashBucketOf (hashEntryHash entry) shift,
                        HL.Seq(
                            hashEntrySetNext entry (arrayGetForShape hashBucketsShape buckets bucket),
                            emitIgnored (fsharpArraySetRawForShape UnknownValue buckets bucket entry) (intLit 0L))),
                    intLit 0L))
        let body =
            HL.Let(
                [ bucketsId ],
                fsharpFixedArrayAlloc UnknownValue (HL.Op(IShl W64, [ intLit 1L; rawSub (intLit 32L) shift ])),
                HL.Let(
                    [ entriesId ],
                    hashTableEntries table,
                    HL.Let(
                        [ lenId ],
                        fsharpResizeArrayLengthRaw entries,
                        HL.Let(
                            [ iId ],
                            intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (rawLt i len)
                                    (HL.Seq(reinsert, HL.Set(iId, rawAdd i (intLit 1L)))),
                                HL.Seq(
                                    cellSet hashTableShapes 1 table buckets,
                                    HL.Seq(cellSet hashTableShapes 4 table shift, intLit 0L)))))))
        structural.Defs.Add(id, HL.Params.plain [ tableId; shiftId ], None, body)
        id

/// The functions of one instantiation. `weakKeys`: the entries are weak-key records (the identity
/// table's), [key; value; hash; next; index; link], whose key the collector clears when it dies.
let rec private hashTableFnsOf (keyShape: ValueShape) (valueShape: ValueShape) : HashTableFns =
    let instance = keyShape, valueShape
    match structural.HashTableFns.TryGetValue instance with
    | true, fns -> fns
    | _ ->
        let fns = hashTableFnsNew false keyShape valueShape
        structural.HashTableFns[instance] <- fns
        fns

and private identityTableFns () : HashTableFns =
    match structural.IdentityTableFns with
    | Some fns -> fns
    | None ->
        let fns = hashTableFnsNew true UnknownValue int32Shape
        structural.IdentityTableFns <- Some fns
        fns

and private hashTableFnsNew (weakKeys: bool) (keyShape: ValueShape) (valueShape: ValueShape) : HashTableFns =
        // A table is a heap record and an entry one or 0: tagged values. Keys and values are
        // values of their shapes, a hash a raw integer; adding, setting and removing return one.
        let table prefix = Ident.withKind ValueKind.Value (freshIdent prefix)
        let key prefix = freshOfShape prefix keyShape
        let hash prefix = freshOfShape prefix int64Shape
        let fns =
            { Find = table "hash_find"
              FindHashed = table "hash_find_hashed"
              AddNew = hash "hash_add_new"
              Set = hash "hash_set"
              Remove = hash "hash_remove" }
        let entryKey (entry: HL.Expr) = aggregateSlotLoadExprForShape keyShape (fsharpPackedFieldGetUnchecked entry 0L)
        let bucketHead (table: HL.Expr) (hash: HL.Expr) =
            arrayGetForShape hashBucketsShape (cellGet hashTableShapes 1 table) (hashBucketOf hash (cellGet hashTableShapes 4 table))

        // FindHashed (table, key, hash)
        let () =
            let tableId, keyId, hashId, curId, resultId =
                table "find_table", key "find_key", hash "find_hash", freshIdent "find_cur", freshIdent "find_result"
            let cur, result = HL.Var curId, HL.Var resultId
            let body =
                HL.Let(
                    [ curId ],
                    bucketHead (HL.Var tableId) (HL.Var hashId),
                    HL.Let(
                        [ resultId ],
                        intLit 0L,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (rawNonZero cur)
                                (HL.IfRawBool(
                                    HL.IfRawBool(
                                        rawSame (hashEntryHash cur) (HL.Var hashId),
                                        tableKeyEq keyShape (entryKey cur) (HL.Var keyId),
                                        intLit 0L),
                                    HL.Seq(HL.Set(resultId, cur), HL.Set(curId, intLit 0L)),
                                    HL.Set(curId, hashEntryNext cur))),
                            result)))
            structural.Defs.Add(fns.FindHashed, HL.Params.plain [ tableId; keyId; hashId ], None, body)

        // Find (table, key)
        let () =
            let tableId, keyId = table "find_table", key "find_key"
            structural.Defs.Add(
                fns.Find,
                HL.Params.plain [ tableId; keyId ],
                None,
                HL.PlainClosureCall(HL.Var fns.FindHashed, [ HL.Var tableId; HL.Var keyId; tableKeyHash keyShape (HL.Var keyId) ]))

        // AddNew (table, key, value, hash)
        let () =
            let tableId, keyId, valueId, hashId = table "add_table", key "add_key", freshOfShape "add_value" valueShape, hash "add_hash"
            let shiftId, slotId, freeId, entryId, bucketId, deadId =
                freshIdent "add_shift", freshIdent "add_slot", freshIdent "add_free", freshIdent "add_entry", freshIdent "add_bucket", freshIdent "add_dead"
            let table, slot, free, entry, bucket, dead =
                HL.Var tableId, HL.Var slotId, HL.Var freeId, HL.Var entryId, HL.Var bucketId, HL.Var deadId
            let grow =
                // One bucket per entry (after this one), until the bucket array can grow no further.
                HL.Let(
                    [ shiftId ],
                    cellGet hashTableShapes 4 table,
                    HL.IfRawBool(
                        rawAnd
                            (HL.Op(ICmp(W64, Gt), [ HL.Var shiftId; intLit 17L ]))
                            (HL.Op(ICmp(W64, Gt), [ hashTableCount table; HL.Op(IShl W64, [ intLit 1L; rawSub (intLit 32L) (HL.Var shiftId) ]) ])),
                        emitIgnored (HL.PlainClosureCall(HL.Var(hashTableRehashFn ()), [ table; rawSub (HL.Var shiftId) (intLit 1L) ])) (intLit 0L),
                        intLit 0L))
            let newEntry =
                let fields =
                    [ aggregateSlotExprForShape keyShape (HL.Var keyId)
                      aggregateSlotExprForShape valueShape (HL.Var valueId)
                      HL.Var hashId
                      intLit 0L
                      intLit 0L ]
                let roots = [ aggregateSlotIsGcRoot keyShape; aggregateSlotIsGcRoot valueShape; false; true; false ]
                if weakKeys then fsharpWeakRecordNewNamed "__FSharpIdentityEntry" (fields @ [ intLit 0L ]) (roots @ [ false ])
                else fsharpTupleNewWithMask fields roots
            // GC: no raw integer is carried across an allocation in a variable. The entry is
            // allocated first, from the parameters; everything after it reads what it needs from
            // the entry or the table again; growing, which allocates, comes last. (A raw key or
            // hash that the backend takes for a reference is rewritten by the collector whenever
            // it equals the offset of a young object: keys like 0, 7, 14 did exactly that.)
            let body =
                HL.Let(
                    [ entryId ],
                    newEntry,
                    HL.Let(
                        [ freeId ],
                        cellGet hashTableShapes 3 table,
                        HL.Let(
                            [ slotId ],
                            HL.IfRawBool(
                                rawGe free (intLit 0L),
                                free,
                                fsharpResizeArrayLengthRaw (hashTableEntries table)),
                            HL.Seq(
                                hashEntrySetInt entry 4L slot,
                                HL.Let(
                                    [ bucketId ],
                                    hashBucketOf (hashEntryHash entry) (cellGet hashTableShapes 4 table),
                                    HL.Seq(
                                        hashEntrySetNext entry (arrayGetForShape hashBucketsShape (cellGet hashTableShapes 1 table) bucket),
                                        HL.Seq(
                                            emitIgnored (fsharpArraySetRawForShape UnknownValue (cellGet hashTableShapes 1 table) bucket entry) (intLit 0L),
                                            HL.Seq(
                                                cellSet hashTableShapes 2 table (rawAdd (hashTableCount table) (intLit 1L)),
                                                HL.Seq(
                                                    HL.IfRawBool(
                                                        rawGe free (intLit 0L),
                                                        HL.Let(
                                                            [ deadId ],
                                                            fsharpResizeArrayGetRaw (hashTableEntries table) slot,
                                                            HL.Seq(
                                                                cellSet hashTableShapes 3 table (hashEntryIndex dead),
                                                                emitIgnored (fsharpResizeArraySetRaw (hashTableEntries table) slot entry) (intLit 0L))),
                                                        emitIgnored (fsharpResizeArrayPush (hashTableEntries table) entry) (intLit 0L)),
                                                    grow)))))))))
            structural.Defs.Add(fns.AddNew, HL.Params.plain [ tableId; keyId; valueId; hashId ], None, body)

        // Set (table, key, value)
        let () =
            let tableId, keyId, valueId, hashId, foundId =
                table "set_table", key "set_key", freshOfShape "set_value" valueShape, freshIdent "set_hash", freshIdent "set_found"
            let args = [ HL.Var tableId; HL.Var keyId; HL.Var valueId; HL.Var hashId ]
            let body =
                HL.Let(
                    [ hashId ],
                    tableKeyHash keyShape (HL.Var keyId),
                    HL.Let(
                        [ foundId ],
                        HL.PlainClosureCall(HL.Var fns.FindHashed, [ HL.Var tableId; HL.Var keyId; HL.Var hashId ]),
                        HL.IfRawBool(
                            rawNonZero (HL.Var foundId),
                            HL.Seq(
                                slotSetOf valueShape (HL.Var foundId) 1L (aggregateSlotExprForShape valueShape (HL.Var valueId)),
                                intLit 0L),
                            emitIgnored (HL.PlainClosureCall(HL.Var fns.AddNew, args)) (intLit 0L))))
            structural.Defs.Add(fns.Set, HL.Params.plain [ tableId; keyId; valueId ], None, body)

        // Remove (table, key)
        let () =
            let tableId, keyId, hashId, bucketId = table "remove_table", key "remove_key", freshIdent "remove_hash", freshIdent "remove_bucket"
            let prevId, curId, foundId, nextId = freshIdent "remove_prev", freshIdent "remove_cur", freshIdent "remove_found", freshIdent "remove_next"
            let indexId = freshIdent "remove_index"
            let table, prev, cur, found, next, bucket =
                HL.Var tableId, HL.Var prevId, HL.Var curId, HL.Var foundId, HL.Var nextId, HL.Var bucketId
            let hash = HL.Var hashId
            let matches =
                HL.IfRawBool(rawSame (hashEntryHash cur) hash, tableKeyEq keyShape (entryKey cur) (HL.Var keyId), intLit 0L)
            let unlink =
                HL.Let(
                    [ nextId ],
                    hashEntryNext cur,
                    HL.Seq(
                        HL.IfRawBool(
                            rawNonZero prev,
                            hashEntrySetNext prev next,
                            emitIgnored (fsharpArraySetRawForShape UnknownValue (cellGet hashTableShapes 1 table) bucket next) (intLit 0L)),
                        HL.Seq(
                            // The dead entry stays in its slot and chains the free slots; it holds
                            // no reference to the key or value any more.
                            hashEntrySetInt cur 2L (intLit -1L),
                            HL.Seq(
                                fsharpPackedFieldSet cur 0L (intLit 0L),
                                HL.Seq(
                                    fsharpPackedFieldSet cur 1L (intLit 0L),
                                    HL.Seq(
                                        hashEntrySetNext cur (intLit 0L),
                                        HL.Let(
                                            [ indexId ],
                                            hashEntryIndex cur,
                                            HL.Seq(
                                                hashEntrySetInt cur 4L (cellGet hashTableShapes 3 table),
                                                HL.Seq(
                                                    cellSet hashTableShapes 3 table (HL.Var indexId),
                                                    HL.Seq(
                                                        cellSet hashTableShapes 2 table (rawSub (hashTableCount table) (intLit 1L)),
                                                        HL.Set(foundId, intLit 1L)))))))))))
            let body =
                HL.Let(
                    [ hashId ],
                    tableKeyHash keyShape (HL.Var keyId),
                    HL.Let(
                        [ bucketId ],
                        hashBucketOf hash (cellGet hashTableShapes 4 table),
                        HL.Let(
                            [ prevId ],
                            intLit 0L,
                            HL.Let(
                                [ curId ],
                                arrayGetForShape hashBucketsShape (cellGet hashTableShapes 1 table) bucket,
                                HL.Let(
                                    [ foundId ],
                                    intLit 0L,
                                    HL.Seq(
                                        HL.rawBoolWhileLoop
                                            (rawNonZero cur)
                                            (HL.IfRawBool(
                                                matches,
                                                HL.Seq(unlink, HL.Set(curId, intLit 0L)),
                                                HL.Seq(HL.Set(prevId, cur), HL.Set(curId, hashEntryNext cur)))),
                                        found))))))
            structural.Defs.Add(fns.Remove, HL.Params.plain [ tableId; keyId ], None, body)
        fns

let private hashValueOfEntry (valueShape: ValueShape) (entry: HL.Expr) =
    aggregateSlotLoadExprForShape valueShape (fsharpPackedFieldGetUnchecked entry 1L)

/// `t.[key]`, `d.TryGetValue` & co: the entry of `key`, or 0.
let private hashFind (keyShape: ValueShape) (valueShape: ValueShape) (table: HL.Expr) (key: HL.Expr) =
    HL.PlainClosureCall(HL.Var (hashTableFnsOf keyShape valueShape).Find, [ table; key ])

/// `d.[key] <- value`.
let private hashSet (keyShape: ValueShape) (valueShape: ValueShape) (table: HL.Expr) (key: HL.Expr) (value: HL.Expr) =
    HL.PlainClosureCall(HL.Var (hashTableFnsOf keyShape valueShape).Set, [ table; key; value ])

/// (key, value) operands evaluated once, in order.
let private withHashOperands (table: HL.Expr) (key: HL.Expr) (body: HL.Expr -> HL.Expr -> HL.Expr) =
    let tableId, keyId = freshIdent "hash_op_table", freshIdent "hash_op_key"
    HL.Let([ tableId ], table, HL.Let([ keyId ], key, body (HL.Var tableId) (HL.Var keyId)))

let private concat (left: HL.Expr) (right: HL.Expr) = strConcat left right

let private keyText (key: LoweredExpr) =
    match tryFSharpStringOfValue key with
    | Some text -> text
    | None -> stringLit "(key)"

/// `h.Add x`: add `key` unless present, answering whether it was added.
let private hashSetAdd (elemShape: ValueShape) (table: HL.Expr) (key: HL.Expr) =
    let fns = hashTableFnsOf elemShape int32Shape
    let hashId, foundId = freshIdent "hashset_add_hash", freshIdent "hashset_add_found"
    withHashOperands table key (fun table key ->
        HL.Let(
            [ hashId ],
            tableKeyHash elemShape key,
            HL.Let(
                [ foundId ],
                HL.PlainClosureCall(HL.Var fns.FindHashed, [ table; key; HL.Var hashId ]),
                HL.IfRawBool(
                    rawNonZero (HL.Var foundId),
                    intLit 0L,
                    emitIgnored (HL.PlainClosureCall(HL.Var fns.AddNew, [ table; key; intLit 0L; HL.Var hashId ])) (intLit 1L)))))

/// `d.Add(key, value)`: a key that is present throws, as in .NET.
let private dictionaryAdd (keyShape: ValueShape) (valueShape: ValueShape) (table: HL.Expr) (key: LoweredExpr) (value: HL.Expr) =
    let fns = hashTableFnsOf keyShape valueShape
    let hashId, valueId = freshIdent "dict_add_hash", freshIdent "dict_add_value"
    withHashOperands table key.Expr (fun table keyVar ->
        HL.Let(
            [ valueId ],
            value,
            HL.Let(
                [ hashId ],
                tableKeyHash keyShape keyVar,
                HL.IfRawBool(
                    rawNonZero (HL.PlainClosureCall(HL.Var fns.FindHashed, [ table; keyVar; HL.Var hashId ])),
                    throwExn
                        ArgumentChain
                        (concat (stringLit "An item with the same key has already been added. Key: ") (keyText { key with Expr = keyVar })),
                    emitIgnored (HL.PlainClosureCall(HL.Var fns.AddNew, [ table; keyVar; HL.Var valueId; HL.Var hashId ])) (intLit 0L)))))

/// `d.[key]`: a missing key throws, as in .NET.
let private dictionaryGet (keyShape: ValueShape) (valueShape: ValueShape) (table: HL.Expr) (key: LoweredExpr) =
    let entryId = freshIdent "dict_get_entry"
    withHashOperands table key.Expr (fun table keyVar ->
        HL.Let(
            [ entryId ],
            hashFind keyShape valueShape table keyVar,
            HL.IfRawBool(
                rawNonZero (HL.Var entryId),
                hashValueOfEntry valueShape (HL.Var entryId),
                throwExn
                    KeyNotFoundChain
                    (concat (concat (stringLit "The given key '") (keyText { key with Expr = keyVar })) (stringLit "' was not present in the dictionary.")))))

/// The tuple `d.TryGetValue key` returns when its out parameter is tupled.
let private dictionaryTryGetTuple (keyShape: ValueShape) (valueShape: ValueShape) (table: HL.Expr) (key: HL.Expr) =
    let entryId = freshIdent "dict_try_entry"
    let entry = HL.Var entryId
    HL.Let(
        [ entryId ],
        hashFind keyShape valueShape table key,
        HL.IfRawBool(
            rawNonZero entry,
            fsharpTupleNewWithMask
                [ intLit 1L; slotBitsOf valueShape entry 1L ]
                [ false; aggregateSlotIsGcRoot valueShape ],
            fsharpTupleNewWithMask
                [ intLit 0L; aggregateSlotExprForShape valueShape (zeroValueForShape valueShape) ]
                [ false; aggregateSlotIsGcRoot valueShape ]))

// The identity table behind `PhysicalHash`: a hash table keyed on the reference, in a cell
// [table; collection count at the last refresh; next id]. A collection moves the keys, and the
// buckets go stale with them, so the first lookup after a collection takes each entry's hash again
// from the reference the collector has updated and rebuilds the buckets. That is one pass over the
// table per collection in which it is used; the collection itself copied the young entries.
//
// The table is WEAK: its entries are weak-key records (BuiltinMetadata.WeakKeyRecord), so an entry
// does not keep its object alive, and the collector clears the key of an entry whose object died.
// The refresh drops those entries (their slots are reused, as a removed entry's are). A document
// world keeps the table for its life, and every object ever hashed (a cascade cache's keys, which
// the cache itself drops) stayed in it. The answer is an id from a counter, not the entry's slot:
// it is stable for the object's life and distinct between objects even when slots are reused.
// `PhysicalHash null` is 0, as in .NET (and a null key could not be told from a cleared one).
let private physicalHashShapes = [ UnknownValue; IntValue(W64, Signed); IntValue(W64, Signed) ]

let private physicalHashCellNew () =
    let tableId = freshIdent "physical_hash_table"
    HL.Let([ tableId ], hashTableNew (), cellNew "__FSharpIdentityTable" physicalHashShapes [ HL.Var tableId; intLit -1L; intLit 1L ])

let private physicalHashBody (cell: HL.Expr) (objId: Ident.Ident) =
    let fns = identityTableFns ()
    let obj = HL.Var objId
    let tableId, entriesId, lenId, iId, entryId, foundId, hashId =
        freshIdent "identity_table", freshIdent "identity_entries", freshIdent "identity_len", freshIdent "identity_i",
        freshIdent "identity_entry", freshIdent "identity_found", freshIdent "identity_hash"
    let stampId = freshIdent "identity_stamp"
    let table, entries, len, i, entry, found, hash =
        HL.Var tableId, HL.Var entriesId, HL.Var lenId, HL.Var iId, HL.Var entryId, HL.Var foundId, HL.Var hashId
    // A live entry takes its hash again; an entry whose key the collector cleared goes on the free
    // list (as `Remove` leaves one: hash -1, no value, its index slot chaining the free slots).
    let refreshEntry =
        HL.IfRawBool(
            rawGe (hashEntryHash entry) (intLit 0L),
            HL.IfRawBool(
                rawEq (slotBitsOf UnknownValue entry 0L) (intLit 0L),
                HL.Seq(
                    hashEntrySetInt entry 2L (intLit -1L),
                    HL.Seq(
                        fsharpPackedFieldSet entry 1L (intLit 0L),
                        HL.Seq(
                            hashEntrySetNext entry (intLit 0L),
                            HL.Seq(
                                hashEntrySetInt entry 4L (cellGet hashTableShapes 3 table),
                                HL.Seq(
                                    cellSet hashTableShapes 3 table i,
                                    HL.Seq(cellSet hashTableShapes 2 table (rawSub (hashTableCount table) (intLit 1L)), intLit 0L)))))),
                HL.Seq(
                    hashEntrySetInt entry 2L (HL.Op(IAnd W64, [ slotBitsOf UnknownValue entry 0L; intLit 0x7FFFFFFFL ])),
                    intLit 0L)),
            intLit 0L)
    let refresh =
        HL.Let(
            [ entriesId ],
            hashTableEntries table,
            HL.Let(
                [ lenId ],
                fsharpResizeArrayLengthRaw entries,
                HL.Let(
                    [ iId ],
                    intLit 0L,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (rawLt i len)
                            (HL.Let(
                                [ entryId ],
                                fsharpResizeArrayGetRaw entries i,
                                HL.Seq(refreshEntry, HL.Set(iId, rawAdd i (intLit 1L))))),
                        emitIgnored
                            (HL.PlainClosureCall(HL.Var(hashTableRehashFn ()), [ table; cellGet hashTableShapes 4 table ]))
                            (intLit 0L)))))
    // The rehash allocates, so it can itself be overtaken by a collection: the stamp is the count
    // from BEFORE the pass, and the pass repeats until no collection has happened since.
    HL.IfRawBool(
        rawEq obj (intLit 0L),
        intLit 0L,
        HL.Let(
            [ tableId ],
            cellGet physicalHashShapes 0 cell,
            HL.Seq(
                HL.rawBoolWhileLoop
                    (rawNe (cellGet physicalHashShapes 1 cell) (call "fsharp_gc_count" [ intLit 0L ]))
                    (HL.Let(
                        [ stampId ],
                        call "fsharp_gc_count" [ intLit 0L ],
                        HL.Seq(refresh, cellSet physicalHashShapes 1 cell (HL.Var stampId)))),
                HL.Let(
                    [ hashId ],
                    HL.Op(IAnd W64, [ obj; intLit 0x7FFFFFFFL ]),
                    HL.Let(
                        [ foundId ],
                        HL.PlainClosureCall(HL.Var fns.FindHashed, [ table; obj; hash ]),
                        HL.IfRawBool(
                            rawNonZero found,
                            slotBitsOf int32Shape found 1L,
                            // The answer is taken before the table can move anything.
                            HL.Let(
                                [ iId ],
                                cellGet physicalHashShapes 2 cell,
                                HL.Seq(
                                    cellSet physicalHashShapes 2 cell (rawAdd i (intLit 1L)),
                                    emitIgnored (HL.PlainClosureCall(HL.Var fns.AddNew, [ table; obj; i; hash ])) i))))))))

/// `t.Clear()`: empty, and back to the initial bucket array.
let private hashTableClear (table: HL.Expr) =
    let tableId, entriesId, bucketsId = freshIdent "clear_table", freshIdent "clear_entries", freshIdent "clear_buckets"
    let t, entries = HL.Var tableId, HL.Var entriesId
    HL.Let(
        [ tableId ],
        table,
        HL.Let(
            [ bucketsId ],
            fsharpFixedArrayAlloc UnknownValue (intLit InitialBuckets),
            HL.Let(
                [ entriesId ],
                hashTableEntries t,
                HL.Seq(
                    emitIgnored
                        (fsharpResizeArraySplice entries (dwTaggedInt (intLit 0L)) (call "fsharp_resize_array_len_smi" [ entries ]))
                        (intLit 0L),
                    HL.Seq(
                        cellSet hashTableShapes 1 t (HL.Var bucketsId),
                        HL.Seq(
                            cellSet hashTableShapes 2 t (intLit 0L),
                            HL.Seq(
                                cellSet hashTableShapes 3 t (intLit -1L),
                                HL.Seq(cellSet hashTableShapes 4 t (intLit InitialShift), intLit 0L))))))))

// ---------------------------------------------------------------------------
// STOPWATCH. A cell [start ms; accumulated ms; running]. The clock is the runtime's monotonic
// host clock, which has millisecond resolution; ticks are nanoseconds, the
// value of `Stopwatch.Frequency` on this platform, so tick arithmetic means the same as on .NET.
// ---------------------------------------------------------------------------

let private stopwatchShapes = [ IntValue(W64, Signed); IntValue(W64, Signed); int32Shape ]
let private clockMs () = untagFromHiddenSlot "int64" (sharedAbiValue "runtime_host_now_ms" [])
let private stopwatchNew (running: bool) =
    let startId = freshIdent "stopwatch_start"
    HL.Let(
        [ startId ],
        clockMs (),
        cellNew "__FSharpStopwatch" stopwatchShapes [ HL.Var startId; intLit 0L; intLit (if running then 1L else 0L) ])

/// The milliseconds a stopwatch has measured, running or not.
let private stopwatchElapsedMs (watch: HL.Expr) =
    HL.Op(
        IAdd W64,
        [ cellGet stopwatchShapes 1 watch
          HL.IfRawBool(
              rawNonZero (cellGet stopwatchShapes 2 watch),
              HL.Op(ISub W64, [ clockMs (); cellGet stopwatchShapes 0 watch ]),
              intLit 0L) ])

// ---------------------------------------------------------------------------
// PRINTF. `sprintf` / `failwithf` formats with any number of conversions, expanded at compile
// time into string concatenations: the format text is a literal, so each conversion is known and
// each argument's type is the checker's.
//
//   %d %i %u      decimal, signed or unsigned as the argument's type says
//   %x %X         hexadecimal of the argument's bits at its own width (-1 is "ffffffff")
//   %s %c %b      a string, a char, "true" / "false"
//   %f %F %.Nf    fixed notation, N decimals (6 by default), from the EXACT value of the double,
//                 rounded to nearest with a tie to even - what .NET's "F" format does
//   %g            six significant digits, trailing zeros dropped, for magnitudes that print
//                 without an exponent; outside that range it THROWS (NotSupported)
//   %A %O         an integer, bool, char (%A quotes it), string (%A quotes it) or float
//   flags         `0` (zero-pad a number), `-` (left-justify), a width
//
// Anything else - %e, `*` widths, `+`, a record or union under %A - is not formatted. `sprintf`
// REFUSES such a format at compile time: its text is a value the program computes with.
// `failwithf` still throws its exception, with the unformattable conversion left in the message
// as written (`%A`): refusing would refuse every function that can fail.
// ---------------------------------------------------------------------------

type private PrintfPiece =
    | PrintfText of string
    | PrintfConversion of flags: string * width: int option * precision: int option * spec: char

let private parsePrintfFormat (format: string) : PrintfPiece list option =
    let pieces = ResizeArray<PrintfPiece>()
    let text = System.Text.StringBuilder()
    let flush () =
        if text.Length > 0 then
            pieces.Add(PrintfText(text.ToString()))
            text.Clear() |> ignore
    let mutable i = 0
    let mutable ok = true
    while ok && i < format.Length do
        if format[i] <> '%' then
            text.Append(format[i]) |> ignore
            i <- i + 1
        elif i + 1 < format.Length && format[i + 1] = '%' then
            text.Append('%') |> ignore
            i <- i + 2
        else
            let mutable j = i + 1
            let flagStart = j
            while j < format.Length && "0-+ #".Contains(format[j]) do j <- j + 1
            let flags = format.Substring(flagStart, j - flagStart)
            let widthStart = j
            while j < format.Length && Char.IsDigit format[j] do j <- j + 1
            let width = if j > widthStart then Some(int (format.Substring(widthStart, j - widthStart))) else None
            let precision =
                if j < format.Length && format[j] = '.' then
                    let precisionStart = j + 1
                    j <- precisionStart
                    while j < format.Length && Char.IsDigit format[j] do j <- j + 1
                    Some(if j > precisionStart then int (format.Substring(precisionStart, j - precisionStart)) else 0)
                else None
            if j < format.Length && Char.IsLetter format[j] then
                flush ()
                pieces.Add(PrintfConversion(flags, width, precision, format[j]))
                i <- j + 1
            else
                ok <- false
    flush ()
    if ok then Some(List.ofSeq pieces) else None

let private strOfInt (value: HL.Expr) = call "fsharp_int64_to_string" [ value ]
let private strOfChar (code: HL.Expr) = call "fsharp_char_to_string" [ code ]
let private strSub (s: HL.Expr) (start: HL.Expr) (stop: HL.Expr) =
    call "fsharp_string_substring" [ s; dwTaggedInt start; dwTaggedInt stop ]

let private generatedFn (key: string) (prefix: string) (resultShape: ValueShape) (parameters: (string * ValueShape) list)
                        (body: HL.Expr list -> HL.Expr) : Ident.Ident =
    match structural.TextFns.TryGetValue key with
    | true, id -> id
    | _ ->
        let id = freshOfShape prefix resultShape
        structural.TextFns[key] <- id
        let paramIds = parameters |> List.map (fun (name, shape) -> freshOfShape name shape)
        structural.Defs.Add(id, HL.Params.plain paramIds, None, body (paramIds |> List.map HL.Var))
        id

/// `repeat(code, count)`: the character `code`, `count` times.
let private repeatCharFn () =
    generatedFn "repeat" "text_repeat_fn" StringValue [ "code", int64Shape; "count", int64Shape ] (fun ps ->
        let code, count = ps[0], ps[1]
        let resultId, iId = freshIdent "repeat_result", freshIdent "repeat_i"
        let result, i = HL.Var resultId, HL.Var iId
        // A builder of tagged char codes, joined once: linear in `count`.
        HL.Let(
            [ resultId ],
            fsharpResizeArrayNew (),
            HL.Let(
                [ iId ],
                intLit 0L,
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (HL.Op(ICmp(W64, Lt), [ i; count ]))
                        (HL.Seq(fsharpResizeArrayPush result (dwTaggedInt code), HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])))),
                    call "fsharp_string_builder_to_string" [ result ]))))

/// `pad(text, width, mode)`: mode 0 pads on the left with spaces, 1 on the right with spaces,
/// 2 on the left with zeros AFTER a leading minus sign.
let private padFn () =
    generatedFn "pad" "text_pad_fn" StringValue [ "text", StringValue; "width", int64Shape; "mode", int64Shape ] (fun ps ->
        let text, width, mode = ps[0], ps[1], ps[2]
        let lenId, fillId = freshIdent "pad_len", freshIdent "pad_fill"
        let len, fill = HL.Var lenId, HL.Var fillId
        let repeat code = HL.PlainClosureCall(HL.Var(repeatCharFn ()), [ intLit code; fill ])
        let isNegative =
            rawAnd (HL.Op(ICmp(W64, Gt), [ len; intLit 0L ])) (rawSame (lowerStringCharCodeAtValue text (intLit 0L)) (intLit 45L))
        HL.Let(
            [ lenId ],
            fsharpStringLengthValue text,
            HL.IfRawBool(
                HL.Op(ICmp(W64, Ge), [ len; width ]),
                text,
                HL.Let(
                    [ fillId ],
                    HL.Op(ISub W64, [ width; len ]),
                    HL.IfRawBool(
                        rawSame mode (intLit 1L),
                        strConcat text (repeat 32L),
                        HL.IfRawBool(
                            rawSame mode (intLit 2L),
                            HL.IfRawBool(
                                isNegative,
                                strConcat (stringLit "-") (strConcat (repeat 48L) (strSub text (intLit 1L) len)),
                                strConcat (repeat 48L) text),
                            strConcat (repeat 32L) text))))))

/// `hex(bits, upper)`: the hexadecimal digits of an unsigned 64-bit pattern.
let private hexFn () =
    generatedFn "hex" "text_hex_fn" StringValue [ "bits", int64Shape; "upper", int64Shape ] (fun ps ->
        let bits, upper = ps[0], ps[1]
        let curId, resultId, digitId = freshIdent "hex_cur", freshIdent "hex_result", freshIdent "hex_digit"
        let cur, result, digit = HL.Var curId, HL.Var resultId, HL.Var digitId
        let letterBase = HL.IfRawBool(rawNonZero upper, intLit 55L, intLit 87L)
        let code =
            HL.IfRawBool(
                HL.Op(ICmp(W64, Lt), [ digit; intLit 10L ]),
                HL.Op(IAdd W64, [ digit; intLit 48L ]),
                HL.Op(IAdd W64, [ digit; letterBase ]))
        HL.IfRawBool(
            rawIsZero bits,
            stringLit "0",
            HL.Let(
                [ curId ],
                bits,
                HL.Let(
                    [ resultId ],
                    stringLit "",
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (rawNonZero cur)
                            (HL.Let(
                                [ digitId ],
                                HL.Op(IAnd W64, [ cur; intLit 15L ]),
                                HL.Seq(
                                    HL.Set(resultId, strConcat (strOfChar code) result),
                                    HL.Set(curId, HL.Op(IShrU W64, [ cur; intLit 4L ]))))),
                        result)))))

/// `fixed(bits, decimals)`: a double in fixed notation with `decimals` (0..15) digits after the
/// point, computed from its exact value: the integer part directly, the fraction as
/// floor(mantissa * 10^decimals / 2^k) in 128-bit arithmetic with the remainder deciding the
/// rounding (to nearest, a tie to even). Magnitudes of 2^63 and above are not formatted.
let private fixedFn () =
    generatedFn "fixed" "text_fixed_fn" StringValue [ "bits", int64Shape; "decimals", int64Shape ] (fun ps ->
        let bits, decimals = ps[0], ps[1]
        let v name = freshIdent ("fixed_" + name)
        let absId, intId, fracId, expId, mantId, kId = v "abs", v "int", v "frac", v "exp", v "mant", v "k"
        let powId, pId, loId, hiId, midId, nId, remHiId, remLoId = v "pow", v "p", v "lo", v "hi", v "mid", v "n", v "rem_hi", v "rem_lo"
        let halfHiId, halfLoId, textId, digitsId = v "half_hi", v "half_lo", v "text", v "digits"
        let quotientId = v "quotient"
        let quotient = HL.Var quotientId
        let abs', int', frac, exp', mant, k = HL.Var absId, HL.Var intId, HL.Var fracId, HL.Var expId, HL.Var mantId, HL.Var kId
        let pow, p, lo, hi, mid, n = HL.Var powId, HL.Var pId, HL.Var loId, HL.Var hiId, HL.Var midId, HL.Var nId
        let remHi, remLo, halfHi, halfLo, text, digits = HL.Var remHiId, HL.Var remLoId, HL.Var halfHiId, HL.Var halfLoId, HL.Var textId, HL.Var digitsId
        let op o args = HL.Op(o, args)
        let shl a b = op (IShl W64) [ a; b ]
        let shr a b = op (IShrU W64) [ a; b ]
        let band a b = op (IAnd W64) [ a; b ]
        let add a b = op (IAdd W64) [ a; b ]
        let sub a b = op (ISub W64) [ a; b ]
        let mul a b = op (IMul W64) [ a; b ]
        let ltU a b = op (ICmpU(W64, Lt)) [ a; b ]
        let lt a b = op (ICmp(W64, Lt)) [ a; b ]
        let low32 a = band a (intLit 0xFFFFFFFFL)
        let negative = rawNonZero (shr bits (intLit 63L))
        let signed (body: HL.Expr) = HL.IfRawBool(negative, strConcat (stringLit "-") body, body)
        let floatOf (x: HL.Expr) = Ops.op(Ops.FSharpIntToFloat64(W64, false), [ x ])
        // 10^decimals, by repeated multiplication (decimals <= 15, so it stays below 2^50).
        let powLoop =
            HL.Seq(
                HL.rawBoolWhileLoop (lt p decimals) (HL.Seq(HL.Set(powId, mul pow (intLit 10L)), HL.Set(pId, add p (intLit 1L)))),
                intLit 0L)
        // (hi:lo) = mant * pow, from 32-bit halves. mant < 2^53 and pow < 2^50.
        let mantHi, mantLo, powHi, powLo = shr mant (intLit 32L), low32 mant, shr pow (intLit 32L), low32 pow
        // (hi:lo) >> k for 0 < k < 128, and the remainder (hi:lo) mod 2^k as (remHi:remLo).
        let shifted =
            HL.IfRawBool(
                lt k (intLit 64L),
                op (IOr W64) [ shr lo k; shl hi (sub (intLit 64L) k) ],
                shr hi (sub k (intLit 64L)))
        let maskBelow bitsCount = sub (shl (intLit 1L) bitsCount) (intLit 1L)
        let remainderHi =
            HL.IfRawBool(lt k (intLit 64L), intLit 0L, HL.IfRawBool(rawSame k (intLit 64L), intLit 0L, band hi (maskBelow (sub k (intLit 64L)))))
        let remainderLo = HL.IfRawBool(lt k (intLit 64L), band lo (maskBelow k), lo)
        // half = 2^(k-1) as (halfHi:halfLo).
        let halfHiExpr = HL.IfRawBool(lt k (intLit 65L), intLit 0L, shl (intLit 1L) (sub k (intLit 65L)))
        let halfLoExpr = HL.IfRawBool(lt k (intLit 65L), shl (intLit 1L) (sub k (intLit 1L)), intLit 0L)
        // Round to nearest; an exact tie goes to the EVEN digit (what .NET's "F" format does:
        // 0.25 is "0.2" at one decimal, 0.5 is "0" at none, 1.5 is "2"). 128-bit unsigned compare.
        let roundsUp (quotient: HL.Expr) =
            HL.IfRawBool(
                rawSame remHi halfHi,
                HL.IfRawBool(
                    rawSame remLo halfLo,
                    // The digit that would be rounded: the last decimal, or - with no decimals -
                    // the units digit of the integer part.
                    band (HL.IfRawBool(rawIsZero decimals, int', quotient)) (intLit 1L),
                    ltU halfLo remLo),
                ltU halfHi remHi)
        let bind (bindings: (Ident.Ident * HL.Expr) list) (body: HL.Expr) =
            List.foldBack (fun (id, value) acc -> HL.Let([ id ], value, acc)) bindings body
        // floor(mant * pow / 2^k), plus one if the remainder is half or more.
        let scaled =
            bind
                [ midId, add (mul mantHi powLo) (mul mantLo powHi)
                  loId, add (mul mantLo powLo) (shl mid (intLit 32L))
                  // The last term is the carry out of the low word.
                  hiId, add (add (mul mantHi powHi) (shr mid (intLit 32L))) (ltU lo (mul mantLo powLo))
                  remHiId, remainderHi
                  remLoId, remainderLo
                  halfHiId, halfHiExpr
                  halfLoId, halfLoExpr
                  quotientId, shifted ]
                (add quotient (roundsUp quotient))
        let significand = band frac (intLit 0xFFFFFFFFFFFFFL)
        let fractionDigits =
            // The fraction is frac = m * 2^-k with m the 53-bit significand: k = 1075 - exponent.
            HL.IfRawBool(
                rawIsZero frac,
                intLit 0L,
                bind
                    [ expId, band (shr frac (intLit 52L)) (intLit 0x7FFL)
                      mantId, HL.IfRawBool(rawIsZero exp', significand, op (IOr W64) [ significand; intLit 0x10000000000000L ])
                      kId, HL.IfRawBool(rawIsZero exp', intLit 1074L, sub (intLit 1075L) exp') ]
                    // The product is below 2^103: shifted right by 128 or more it is 0, and so
                    // is its rounding.
                    (HL.IfRawBool(lt (intLit 127L) k, intLit 0L, scaled)))
        let withDigits =
            // n = the rounded fraction digits as an integer; a carry out of them goes to the
            // integer part.
            HL.Let(
                [ nId ],
                fractionDigits,
                HL.Let(
                    [ textId ],
                    HL.IfRawBool(lt n pow, strOfInt int', strOfInt (add int' (intLit 1L))),
                    HL.IfRawBool(
                        rawIsZero decimals,
                        signed text,
                        HL.Let(
                            [ digitsId ],
                            strOfInt (HL.IfRawBool(lt n pow, n, intLit 0L)),
                            signed (
                                strConcat
                                    text
                                    (strConcat
                                        (stringLit ".")
                                        (HL.PlainClosureCall(HL.Var(padFn ()), [ digits; decimals; intLit 2L ]))))))))
        let finite =
            HL.Let(
                [ absId ],
                band bits (intLit 0x7FFFFFFFFFFFFFFFL),
                HL.IfRawBool(
                    // |v| >= 2^63: the integer part does not fit the integer formatter.
                    Ops.op(Ops.FSharpBoolUnary Ops.BoolNot, [ ltU abs' (rawFloat64BitsLit 9223372036854775808.0) ]),
                    throwExn NotSupportedChain (stringLit "fixed-point formatting of a float of magnitude 2^63 or more is not supported by this runtime"),
                    HL.Let(
                        [ intId ],
                        Ops.op(Ops.FSharpFloatToInt64, [ abs' ]),
                        HL.Let(
                            [ fracId ],
                            Ops.op(Ops.FSharpFloatBinary Ops.FloatSub, [ abs'; floatOf int' ]),
                            HL.Let([ powId ], intLit 1L, HL.Let([ pId ], intLit 0L, HL.Seq(powLoop, withDigits)))))))
        HL.IfRawBool(
            rawSame (band (shr bits (intLit 52L)) (intLit 0x7FFL)) (intLit 0x7FFL),
            HL.IfRawBool(
                rawNonZero (band bits (intLit 0xFFFFFFFFFFFFFL)),
                stringLit "NaN",
                HL.IfRawBool(negative, stringLit "-Infinity", stringLit "Infinity")),
            finite))

/// `general(bits)`: `%g` - six significant digits, trailing zeros dropped - for a magnitude that
/// prints without an exponent (zero, or 1e-5 <= |v| < 1e6 after rounding). Others throw.
let private generalFn () =
    generatedFn "general" "text_general_fn" StringValue [ "bits", int64Shape ] (fun ps ->
        let bits = ps[0]
        let absId, decimalsId, textId, endId = freshIdent "general_abs", freshIdent "general_decimals", freshIdent "general_text", freshIdent "general_end"
        let abs', decimals, text, stop = HL.Var absId, HL.Var decimalsId, HL.Var textId, HL.Var endId
        let below (limit: float) = HL.Op(ICmpU(W64, Lt), [ abs'; rawFloat64BitsLit limit ])
        // Decimals that leave six significant digits: 5 for [1, 10), 4 for [10, 100), ...,
        // and 6 + the leading zeros for a fraction.
        let decimalsFor =
            [ 1e-4, 10L; 1e-3, 9L; 1e-2, 8L; 1e-1, 7L; 1.0, 6L; 10.0, 5L; 100.0, 4L; 1000.0, 3L; 10000.0, 2L; 100000.0, 1L ]
            |> List.rev
            |> List.fold (fun acc (limit, d) -> HL.IfRawBool(below limit, intLit d, acc)) (intLit 0L)
        let charAt index = lowerStringCharCodeAtValue text index
        // Drop trailing zeros after the point, and the point itself if nothing is left after it.
        let trimmed =
            HL.Let(
                [ endId ],
                fsharpStringLengthValue text,
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (rawSame (charAt (HL.Op(ISub W64, [ stop; intLit 1L ]))) (intLit 48L))
                        (HL.Set(endId, HL.Op(ISub W64, [ stop; intLit 1L ]))),
                    HL.Seq(
                        HL.IfRawBool(
                            rawSame (charAt (HL.Op(ISub W64, [ stop; intLit 1L ]))) (intLit 46L),
                            HL.Set(endId, HL.Op(ISub W64, [ stop; intLit 1L ])),
                            intLit 0L),
                        strSub text (intLit 0L) stop)))
        let unsupported' =
            throwExn NotSupportedChain (stringLit "%g of a float that needs an exponent is not supported by this runtime")
        HL.Let(
            [ absId ],
            HL.Op(IAnd W64, [ bits; intLit 0x7FFFFFFFFFFFFFFFL ]),
            HL.IfRawBool(
                rawIsZero abs',
                HL.IfRawBool(rawNonZero (HL.Op(IShrU W64, [ bits; intLit 63L ])), stringLit "-0", stringLit "0"),
                HL.IfRawBool(
                    rawSame (HL.Op(IAnd W64, [ HL.Op(IShrU W64, [ bits; intLit 52L ]); intLit 0x7FFL ])) (intLit 0x7FFL),
                    HL.PlainClosureCall(HL.Var(fixedFn ()), [ bits; intLit 0L ]),
                    HL.IfRawBool(
                        // Below 1e-5 (0.0000099999995 already rounds up to it) or at / above
                        // 999999.5 (which rounds to 1e+06): exponent notation.
                        HL.Op(IOr W64, [ below 0.0000099999995; Ops.op(Ops.FSharpBoolUnary Ops.BoolNot, [ below 999999.5 ]) ]),
                        unsupported',
                        HL.Let(
                            [ decimalsId ],
                            decimalsFor,
                            HL.Let(
                                [ textId ],
                                HL.PlainClosureCall(HL.Var(fixedFn ()), [ bits; decimals ]),
                                HL.IfRawBool(rawIsZero decimals, text, trimmed))))))))

/// One conversion applied to its argument: `Some text`, or `None` if it is not formatted.
let private formatConversion (flags: string) (width: int option) (precision: int option) (spec: char) (arg: LoweredExpr) : HL.Expr option =
    let zeroPad = flags.Contains '0'
    let leftJustify = flags.Contains '-'
    if flags |> Seq.exists (fun c -> c <> '0' && c <> '-') then None else
    let padded (isNumber: bool) (text: HL.Expr) =
        match width with
        | None -> text
        | Some w ->
            let mode = if leftJustify then 1L elif zeroPad && isNumber then 2L else 0L
            HL.PlainClosureCall(HL.Var(padFn ()), [ text; intLit (int64 w); intLit mode ])
    let floatBits () =
        match arg.Shape with
        | RawFloat64Value | FloatValue -> Some(rawFloat64BitsExprForShape arg.Shape arg.Expr)
        | _ -> None
    let boolText () = HL.IfRawBool(rawNonZero arg.Expr, stringLit "true", stringLit "false")
    match spec, arg.Shape with
    | ('d' | 'i' | 'u'), IntValue _ when precision.IsNone -> tryFSharpStringOfValue arg |> Option.map (padded true)
    | ('x' | 'X'), IntValue(w, _) when precision.IsNone ->
        let bits =
            match w with
            | W8 -> HL.Op(IAnd W64, [ arg.Expr; intLit 0xFFL ])
            | W16 -> HL.Op(IAnd W64, [ arg.Expr; intLit 0xFFFFL ])
            | W32 -> zeroExtend32 arg.Expr
            | W64 -> arg.Expr
        Some(padded true (HL.PlainClosureCall(HL.Var(hexFn ()), [ bits; intLit (if spec = 'X' then 1L else 0L) ])))
    | 's', StringValue when precision.IsNone -> Some(padded false arg.Expr)
    | 'c', CharValue when precision.IsNone -> Some(padded false (strOfChar arg.Expr))
    // bool has no shape of its own (it is a 32-bit int); `%b` only type-checks on a bool.
    | 'b', IntValue _ when precision.IsNone -> Some(padded false (boolText ()))
    | ('f' | 'F'), _ ->
        match floatBits (), defaultArg precision 6 with
        | Some bits, decimals when decimals <= 15 ->
            Some(padded true (HL.PlainClosureCall(HL.Var(fixedFn ()), [ bits; intLit (int64 decimals) ])))
        | _ -> None
    | 'g', _ when precision.IsNone ->
        floatBits () |> Option.map (fun bits -> padded true (HL.PlainClosureCall(HL.Var(generalFn ()), [ bits ])))
    | ('A' | 'O'), IntValue _ when precision.IsNone && width.IsNone -> tryFSharpStringOfValue arg
    | 'A', StringValue when precision.IsNone && width.IsNone ->
        Some(strConcat (stringLit "\"") (strConcat arg.Expr (stringLit "\"")))
    | 'O', StringValue when precision.IsNone && width.IsNone -> Some arg.Expr
    | 'A', CharValue when precision.IsNone && width.IsNone ->
        Some(strConcat (stringLit "'") (strConcat (strOfChar arg.Expr) (stringLit "'")))
    | 'O', CharValue when precision.IsNone && width.IsNone -> Some(strOfChar arg.Expr)
    | _ -> None

/// The text of `format` applied to `args` (each bound once, in order). `strict` makes an
/// unformattable conversion a `None`; otherwise it is left in the text as written.
let private formatPrintf (strict: bool) (format: string) (args: LoweredExpr list) : HL.Expr option =
    match parsePrintfFormat format with
    | None -> None
    | Some pieces ->
        let conversions = pieces |> List.sumBy (function PrintfConversion _ -> 1 | PrintfText _ -> 0)
        if conversions <> args.Length then None
        else
            let bound = args |> List.map (fun arg -> freshIdent "printf_arg", arg)
            let mutable remaining = bound
            let mutable failed = false
            let parts =
                pieces
                |> List.map (fun piece ->
                    match piece with
                    | PrintfText text -> stringLit text
                    | PrintfConversion(flags, width, precision, spec) ->
                        let id, arg = remaining.Head
                        remaining <- remaining.Tail
                        match formatConversion flags width precision spec { arg with Expr = HL.Var id } with
                        | Some text -> text
                        | None ->
                            failed <- true
                            stringLit (sprintf "%%%s%c" flags spec))
            if failed && strict then None
            else
                let text =
                    match parts with
                    | [] -> stringLit ""
                    | first :: rest -> rest |> List.fold strConcat first
                Some(List.foldBack (fun (id, (arg: LoweredExpr)) acc -> HL.Let([ id ], arg.Expr, acc)) bound text)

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

/// A type-only application - `Application(f, typeArgs, [])` with NO value arguments - is how FCS
/// represents INSTANTIATING a generic value: a polymorphic `let rec loop` that refers to itself
/// as `loop<'a>` produces `Application(Value loop, [ 'a ], [])`. It changes nothing at this
/// untyped IR level, so peel it and use the callee underneath.
///
/// Why this matters: it only appears when the function is generic. `let rec loop remaining acc =
/// match remaining with [] -> acc | _ :: rest -> loop rest (acc + 1L)` leaves the element type
/// UNCONSTRAINED (the head is dead), so `loop` generalises to `'a list -> ...` and the recursive
/// reference is wrapped in this type application. If left in place it lowers to an under-applied
/// `fsharp_call(loop)()`, and the enclosing application then wraps `fsharp_call(_)(rest, acc+1)`
/// AROUND that under-applied value - a malformed double-call that, for a self-recursive function,
/// never terminates (stack overflow, input-independent). The monomorphic sibling (`h :: rest`,
/// head used) carries no type application and lowers to a clean single call.
let rec stripTypeInstantiation (e: FSharpExpr) =
    match stripDebugPoints e with
    | Application(inner, _, []) -> stripTypeInstantiation inner
    | other -> other

/// JS_FSHARP_TYPED_COLLECT_GAPS=1: a DIAGNOSTIC mode. Instead of stopping at the first construct
/// this front-end does not lower, every one reachable from the entry is recorded (a placeholder
/// stands in for it) and `buildEntryMain` then reports the whole list and fails. Nothing is ever
/// compiled or run from a tree that contains a placeholder.
let private collectGaps = Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_COLLECT_GAPS" = "1"
let private gaps = ResizeArray<string>()

/// `try body with exn -> handler` as a VALUE.
///
/// The HL.Try node itself is used as a STATEMENT and the result is carried by a variable that
/// both arms assign - the completion-variable form the JS front-end uses. Using the node as the
/// value looked right and passed every small test, but a 64-bit result came out with only its
/// low 32 bits (`recursive-depth-score-pack` returned 3648266144 instead of 361500361501188000
/// when the harness wrapped an entry in a bare HL.Try).
let private tryValue (resultShape: ValueShape) (body: HL.Expr) (exnId: Ident.Ident) (handler: HL.Expr) : HL.Expr =
    let resultId = freshOfShape "try_result" resultShape
    HL.Let(
        [ resultId ],
        HL.Lit(HL.LInt 0L),
        HL.Seq(
            HL.Try(
                HL.Seq(HL.Set(resultId, body), HL.Lit(HL.LInt 0L)),
                [ 0, [ exnId ], HL.Seq(HL.Set(resultId, handler), HL.Lit(HL.LInt 0L)) ],
                None),
            HL.Var resultId))

/// `&x` used only to READ through it: FCS takes the address of a struct value before projecting
/// a tuple element / field out of it or calling a member on it (`let struct (a, b) = f ()`).
/// Every value here is already a word or a reference, so reading through the address is reading
/// the value. An address passed as an ARGUMENT (an out-parameter) is a different thing and is
/// not peeled - see `tryLowerByrefOutParamCall`.
let rec private peelAddress (e: FSharpExpr) =
    match stripDebugPoints e with
    | AddressOf inner -> peelAddress inner
    | _ -> e

let private unsupported (what: string) (e: FSharpExpr) : HL.Expr =
    let r = e.Range
    let message = sprintf "typed-lower: unsupported %s at %s(%d,%d)" what r.FileName r.StartLine r.StartColumn
    if collectGaps then
        gaps.Add message
        HL.Lit(HL.LInt 0L)
    else
        failwith message

/// The NumberStyles of a Double.Parse / TryParse call from the arguments after the text: the
/// first one of type NumberStyles (raw, as every enum value is), else the default
/// Float ||| AllowThousands. A format provider is not read: number text is culture-invariant here.
let private floatParseStylesOf (rest: LoweredExpr list) : HL.Expr =
    rest
    |> List.tryPick (fun a ->
        match a.Shape with
        | EnumValue "System.Globalization.NumberStyles" -> Some a.Expr
        | _ -> None)
    |> Option.defaultValue (intLit floatParseDefaultStyles)

/// The full name of a type's definition after abbreviations ("System.Int32" for `int`), with
/// "[]" after the element type's for an array; "" for a type variable.
let rec private typeDefinitionName (ty: FSharpType) : string =
    let ty = ty.StripAbbreviations()
    if ty.IsGenericParameter || not ty.HasTypeDefinition then ""
    elif ty.TypeDefinition.IsArrayType then
        (match List.ofSeq ty.GenericArguments with
         | [ elem ] -> typeDefinitionName elem
         | _ -> "")
        + "[]"
    else
        try ty.TypeDefinition.FullName with _ -> ""

/// The parameter types of a resolved method or function, flattened over its groups.
let private parameterTypeNames (mfv: FSharpMemberOrFunctionOrValue) : string list =
    try
        mfv.CurriedParameterGroups
        |> Seq.collect id
        |> Seq.map (fun p -> typeDefinitionName p.Type)
        |> List.ofSeq
    with _ -> []

let private isNumberStylesExpr (e: FSharpExpr) =
    typeDefinitionName e.Type = "System.Globalization.NumberStyles"

let private isUnitType (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    (not ty.IsGenericParameter)
    && ty.HasTypeDefinition
    && (try ty.TypeDefinition.FullName = "Microsoft.FSharp.Core.Unit" with _ -> false)

/// Is this expression the `unit` literal? (FCS hands it over as a null Const of type unit.)
let private isUnitExpr (e: FSharpExpr) = isUnitType (stripDebugPoints e).Type

/// Is this entity System.Exception or derived from it? Asked of the checker's base-type chain.
let private isExceptionEntity (ent: FSharpEntity) =
    let chain = classChainOf ent
    if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_TRACE_EXN" = "1" then
        eprintfn "[typed-exn] %s chain=%A" (try ent.FullName with _ -> "?") chain
    List.contains "System.Exception" chain

let private isDisposableInterface (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    (not ty.IsGenericParameter)
    && ty.HasTypeDefinition
    && (try ty.TypeDefinition.FullName = "System.IDisposable" with _ -> false)

let private implementsDisposable (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    (not ty.IsGenericParameter)
    && ty.HasTypeDefinition
    && (isDisposableInterface ty
        || (try ty.AllInterfaces |> Seq.exists isDisposableInterface with _ -> false))

let private isRefCellType (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    (not ty.IsGenericParameter)
    && ty.HasTypeDefinition
    && (try ty.TypeDefinition.FullName = "Microsoft.FSharp.Core.FSharpRef`1" with _ -> false)

let private isExceptionType (ty: FSharpType) =
    let ty = ty.StripAbbreviations()
    (not ty.IsGenericParameter) && ty.HasTypeDefinition && isExceptionEntity ty.TypeDefinition

// ---------------------------------------------------------------------------
// Rbt.Unicode.Ucd: RUNTIME INTRINSICS, keyed by the resolved symbol.
//
// The Unicode property lookups are not compiled from `Ucd.fs`. That module reads its tables
// out of `TrieReader.data`, a byte[] holding the whole embedded ucd.dat - 815 KB, a copy the
// runtime does not need (it could not even hold one before arrays had 32-bit lengths). The runtime already has the same
// table pinned (it is what the JS engine's regex Unicode support reads) and a `fsharp_ucd_*`
// builtin for every public lookup, so a call to one of these functions is a call to that
// builtin. The legacy front-end did the same by NAME ("Unicode.Ucd.x"), which silently stopped
// matching when the namespace became `Rbt.Unicode`.
// ---------------------------------------------------------------------------

let [<Literal>] private UnicodeUcdEntity = "Rbt.Unicode.Ucd"

let private unicodeUcdMembers =
    HashSet<string>(
        [ "generalCategory"; "bidiClass"; "canonicalCombiningClass"; "bidiPairedBracketType"; "bidiPairedBracket"
          "bidiMirroringGlyph"; "script"; "joiningType"; "joiningGroup"; "indicSyllabicCategory"
          "indicPositionalCategory"; "graphemeClusterBreak"; "wordBreak"; "sentenceBreak"; "lineBreak"
          "eastAsianWidth"; "verticalOrientation"; "isEmoji"; "isEmojiPresentation"; "isEmojiModifier"
          "isEmojiModifierBase"; "isEmojiComponent"; "isExtendedPictographic"; "nfcQuickCheck"; "nfdQuickCheck"
          "nfkcQuickCheck"; "nfkdQuickCheck"; "isAlphabetic"; "isWhiteSpace"; "isDefaultIgnorable"; "isGraphemeBase"
          "isGraphemeExtend"; "isBidiControl"; "isJoinControl"; "isIdStart"; "isIdContinue"; "isXidStart"
          "isXidContinue"; "isMath"; "isUppercase"; "isLowercase"; "isNoncharacter"; "isVariationSelector"
          "canonicalDecomposition"; "compatibilityDecomposition"; "canonicalCompose"; "simpleUppercase"
          "simpleLowercase"; "simpleTitlecase" ])

/// The `fsharp_ucd_*` builtin behind a `Rbt.Unicode.Ucd` function, if it is one of the lookups.
let private tryUnicodeUcdBuiltin (mfv: FSharpMemberOrFunctionOrValue) : string option =
    try
        match mfv.DeclaringEntity with
        | Some ent when ent.FullName = UnicodeUcdEntity && unicodeUcdMembers.Contains mfv.CompiledName ->
            let snake =
                mfv.CompiledName
                |> Seq.collect (fun c -> if Char.IsUpper c then [ '_'; Char.ToLowerInvariant c ] else [ c ])
                |> Array.ofSeq
                |> String
            Some("fsharp_ucd_" + snake)
        | _ -> None
    with _ -> None

let private isFailWithFormat (mfv: FSharpMemberOrFunctionOrValue) =
    try
        mfv.CompiledName = "PrintFormatToStringThenFail"
        && (match mfv.DeclaringEntity with
            | Some ent -> ent.FullName = "Microsoft.FSharp.Core.ExtraTopLevelOperators"
            | None -> false)
    with _ -> false

let private isSprintf (mfv: FSharpMemberOrFunctionOrValue) =
    try
        mfv.CompiledName = "PrintFormatToString"
        && (match mfv.DeclaringEntity with
            | Some ent -> ent.FullName = "Microsoft.FSharp.Core.ExtraTopLevelOperators"
            | None -> false)
    with _ -> false

/// The literal text of a printf-style format argument (`NewObject(PrintfFormat, [Const text])`).
let rec private formatLiteralOf (e: FSharpExpr) : string option =
    match e with
    | Const((:? string as text), _) -> Some text
    | _ -> e.ImmediateSubExpressions |> Seq.tryPick formatLiteralOf

/// The head of a printf-family application: `(function, format argument)`.
///
/// FCS hands `sprintf fmt a b` over in one of two shapes: the call applied directly,
///     Application(Call(sprintf, [fmt]), [a; b])
/// or - the usual one - eta-expanded through a binding of the partially applied function,
///     Application(Let(clo = Call(sprintf, [fmt]), fun x y -> clo x y), [a; b])
/// Both mean "sprintf fmt, applied to these arguments".
let private (|PrintfHead|_|) (f: FSharpExpr) : (FSharpMemberOrFunctionOrValue * FSharpExpr) option =
    let isPrintfFamily (mfv: FSharpMemberOrFunctionOrValue) =
        try
            (match mfv.DeclaringEntity with
             | Some ent -> ent.FullName = "Microsoft.FSharp.Core.ExtraTopLevelOperators"
             | None -> false)
            && mfv.CompiledName.StartsWith "PrintFormat"
        with _ -> false
    // With several arguments the eta-expansion applies them one at a time:
    //     fun a -> let clo2 = clo1 a in fun b -> clo2 b
    let rec appliesClosure (clo: FSharpMemberOrFunctionOrValue) (body: FSharpExpr) =
        match stripWrappers body with
        | Lambda(_, inner) -> appliesClosure clo inner
        | Application(Value v, _, _) -> v.Equals clo
        | Let((next, bind, _), inner) ->
            match stripWrappers bind with
            | Application(Value v, _, _) when v.Equals clo -> appliesClosure next inner
            | _ -> false
        | _ -> false
    match stripWrappers f with
    | Call(None, mfv, _, _, [ format ]) when isPrintfFamily mfv -> Some(mfv, format)
    | Let((clo, bind, _), body) ->
        match stripWrappers bind with
        | Call(None, mfv, _, _, [ format ]) when isPrintfFamily mfv && appliesClosure clo body -> Some(mfv, format)
        | _ -> None
    | _ -> None

let private isPrintLine (mfv: FSharpMemberOrFunctionOrValue) =
    try
        (mfv.CompiledName = "PrintFormatLine" || mfv.CompiledName = "PrintFormat"
         || mfv.CompiledName = "PrintFormatLineToError" || mfv.CompiledName = "PrintFormatToError")
        && (match mfv.DeclaringEntity with
            | Some ent -> ent.FullName = "Microsoft.FSharp.Core.ExtraTopLevelOperators"
            | None -> false)
    with _ -> false

/// `failwithf` whose format and arguments could not be lined up (see PRINTF): the exception is
/// still thrown, with the format text as its message.
let private throwFormatted (format: FSharpExpr) : HL.Expr =
    let rec literal (e: FSharpExpr) =
        match e with
        | Const((:? string as text), _) -> Some text
        | _ -> e.ImmediateSubExpressions |> Seq.tryPick literal
    throwExn PlainExceptionChain (stringLit (literal format |> Option.defaultValue "failwithf"))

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
let private fsharpBoolIf cond thn els = HL.IfRawBool(cond, thn, els)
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
    dict [ "op_Addition", Ops.IntAdd
           "op_Subtraction", Ops.IntSub
           "op_Multiply", Ops.IntMul
           "op_Division", Ops.IntDiv
           "op_Modulus", Ops.IntRem
           "op_BitwiseAnd", Ops.IntAnd
           "op_BitwiseOr", Ops.IntOr
           "op_ExclusiveOr", Ops.IntXor
           "op_LeftShift", Ops.IntShl
           "op_RightShift", Ops.IntShr ]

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
        convertIntegerRawToShape toShape (Ops.op(Ops.FSharpFloatToInt64, [ bits ]))
    | (FloatValue | RawFloat64Value), RawFloat64Value -> rawFloat64BitsExprForShape fromShape expr
    | (FloatValue | RawFloat64Value), FloatValue -> boxRawFloat64Bits (rawFloat64BitsExprForShape fromShape expr)
    // `int s` / `int64 s` / `float s` of a string: parsing, culture-invariant, a malformed number
    // throws (FormatException), as F#'s ParseInt32 / Double.Parse do.
    | StringValue, IntValue _ -> lowerIntegerParseValue toShape expr None
    // `float s` is FSharp.Core's ParseDouble: every '_' dropped, then Double.Parse with
    // NumberStyles.Float in the invariant culture (no thousands separators).
    | StringValue, RawFloat64Value ->
        lowerFloatParseValue
            (call "fsharp_string_replace" [ expr; stringLit "_"; stringLit "" ])
            (intLit floatParseFloatStyles)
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
/// The compiler-generated inputSequence binding of a foreach must not be observable in
/// the loop body before we substitute the original collection expression for it.
let rec private usesValue (v: FSharpMemberOrFunctionOrValue) (e: FSharpExpr) =
    match stripDebugPoints e with
    | Value other when other = v -> true
    | ValueSet(other, _) when other = v -> true
    | other -> other.ImmediateSubExpressions |> Seq.exists (usesValue v)


/// An integer operation at the width and sign of `shape`. The 8- and 16-bit types are computed
/// at 32 bits and narrowed afterwards: locals hold them canonical (sign- or zero-extended), and
/// `100y + 100y` has to wrap to -56y, which a wider add does not do by itself.
let private intBinaryForShape (shape: ValueShape) (op: Ops.FSharpIntBinaryOp) (left: HL.Expr) (right: HL.Expr) : HL.Expr =
    match shape with
    | IntValue((W8 | W16), sign) ->
        convertIntegerRawToShape shape (Ops.op(Ops.FSharpIntBinary(W32, (sign = Unsigned), op), [ left; right ]))
    | IntValue(width, sign) -> Ops.op(Ops.FSharpIntBinary(width, (sign = Unsigned), op), [ left; right ])
    | other -> failwithf "typed-lower: integer operation on a value of shape %A" other

// ---------------------------------------------------------------------------
// Expression lowering
//
// T3 scope: the scalar / control-flow core, with every call routed through either the
// generic HL.PlainClosureCall path (corpus functions, resolved by SYMBOL) or the primitive table
// above. Aggregates (records, unions, lists) are deliberately NOT lowered here - see the
// note at the bottom of this file.
// ---------------------------------------------------------------------------

let rec private lower (env: Env) (expr: FSharpExpr) : HL.Expr =
    let e = stripDebugPoints expr
    match e with
    // FCS first binds an enumerable input to a synthetic local, then gets its enumerator.
    // Keep this a direct collection traversal only when that local cannot escape the loop.
    | Let((v, bind, _), ForEachIdiom(source, loopVar, body))
        when isArrayToSeqCoercion env bind
             && (match stripWrappers source with Value sourceVar -> sourceVar = v | _ -> false)
             && not (usesValue v body) ->
        lowerForEachLoop env e bind loopVar body

    // `for x in xs do body`. Placed first so its `Let(enum, GetEnumerator ...)` shape is caught
    // before the generic Let arms below try to emit the enumerator object we do not model.
    | ForEachIdiom(source, loopVar, body) -> lowerForEachLoop env e source loopVar body

    | Const(value, ty) -> lowerConst env value ty e

    | Value v when env.Cells.Contains v && env.Vars.ContainsKey v ->
        cellGet [ shapeOfIn env v.FullType ] 0 (HL.Var env.Vars[v])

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
                | true, slot -> topValueRead env v slot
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
            | Some(paramIds, lambdaBody, resultShape) -> materialiseClosure env id paramIds resultShape lambdaBody loweredBody
            | None -> unsupported "let-bound lambda" e
        else
            loweredBody

    // A `let mutable` that a closure VALUE captures lives in a ref cell: F# itself turns such a
    // local into a `ref` (the closure and the enclosing function must see one variable), and
    // this front-end has to do it explicitly - ClosureConvert only boxes a captured mutable when
    // the closure is bound at statement level, and refuses ("stale read of boxed var") when it is
    // built inside an expression, which is where `lazy (.. x <- x + 1 ..)` puts it. Which locals
    // need one is discovered while lowering (`materialiseClosure`); see `lowerWithCells`.
    | Let((v, bind, _), body) when env.Cells.Contains v ->
        let shape = shapeOfIn env v.FullType
        let initId = freshOfShape (v.CompiledName + "_init") shape
        let cellId = freshIdent (v.CompiledName + "_cell") |> Ident.withKind ValueKind.Ref
        let bound = lower env bind
        env.Vars[v] <- cellId
        HL.Let(
            [ initId ],
            bound,
            HL.Let([ cellId ], cellNew "__FSharpRef" [ shape ] [ HL.Var initId ], lower env body))

    | Let((v, bind, _), body) ->
        let bound = lower env bind
        let id = bindSourceValue env v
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
        | Some(paramIds, body, resultShape) ->
            let fnId = freshIdent "lambda"
            materialiseClosure env fnId paramIds resultShape body (HL.Var fnId)

    | Application(f, _, args) ->
        // FCS models an instance PROPERTY access as a Call to the getter wrapped in an
        // Application to a unit literal: `value.IsNone` is
        //     Application(Call(get_IsNone, [value]), [unit])
        // The Call has already produced the bool, so applying it emits an HL.PlainClosureCall on a
        // BOOL - which is not an error, it is a wrong answer (optionIsNoneBench came out 3864
        // instead of 12543, and `.Value`/`.IsSome`/every other property went the same way).
        //
        // The idiom is recognised by the SYMBOL - `mfv` is a property getter - not by the shape:
        // the Call node's own type here is `unit`, which is exactly as useless as it sounds.
        match stripDebugPoints f, args with
        | Call(_, mfv, _, _, _), [ unitArg ] when isPropertyGetter mfv && isUnitExpr unitArg -> lower env f
        // The printf family applied to its format arguments: `failwithf "format %d" a b`,
        // `sprintf "x%s" v`, `printfn "..." a`. See `printfHead` for the two shapes FCS uses.
        // `failwithf "format %d" a b`: the formatted message, thrown (see PRINTF). A conversion
        // that is not formatted stays in the message as written; the exception is thrown all the
        // same.
        | PrintfHead(mfv, format), _ when isFailWithFormat mfv ->
            let loweredArgs = args |> List.map (valueOf env)
            match formatLiteralOf format |> Option.bind (fun text -> formatPrintf false text loweredArgs) with
            | Some message ->
                let messageId = freshIdent "failwithf_message"
                HL.Let([ messageId ], message, throwExn PlainExceptionChain (HL.Var messageId))
            | None ->
                // The format and the arguments do not line up: evaluate the arguments, then throw
                // with the format text.
                List.foldBack (fun (arg: LoweredExpr) acc -> HL.Seq(arg.Expr, acc)) loweredArgs (throwFormatted format)
        // `sprintf "x=%d y=%s" a b`: the formatted text (see PRINTF). A format it cannot render
        // exactly is refused.
        | PrintfHead(mfv, format), _ when isSprintf mfv ->
            let literal = formatLiteralOf format
            match literal |> Option.bind (fun text -> formatPrintf true text (args |> List.map (valueOf env))) with
            | Some formatted -> formatted
            | None -> unsupported (sprintf "sprintf format %A" literal) e
        // `printfn "format %d" a b`: there is no console here. The arguments are evaluated (they
        // may have effects) and the text is dropped; nothing a program computes depends on it.
        | PrintfHead(mfv, _), _ when isPrintLine mfv ->
            List.foldBack (fun arg acc -> HL.Seq(lower env arg, acc)) args unitLit
        | _ ->
            // Peel any transparent type-only application (generic instantiation) off the callee so
            // partial-application detection and the final call see the REAL function. Without this,
            // a polymorphic self-recursive `let rec` (e.g. a dead-head cons loop) would be called
            // through `fsharp_call(loop)()` and double-applied - see stripTypeInstantiation.
            let f = stripTypeInstantiation f
            match args with
            // No value args left: this was a pure type instantiation. It is just its callee.
            | [] -> lower env f
            | _ ->
                match tryPartialApplicationOfLocalLambda env f args with
                | Some lowered -> lowered
                | None ->
                    match tryPartialApplicationOfMaterialisedFunction env f args with
                    | Some lowered -> lowered
                    | None ->
                        match tryApplyUnknownFunctionValue env f args with
                        | Some lowered -> lowered
                        | None ->
                            let callee = lower env f
                            let args = args |> List.map (lower env)
                            // A local function defined by name is called directly; anything else
                            // is a closure value.
                            if Option.isSome (knownFunctionArity env f) then HL.PlainClosureCall(callee, args)
                            else closureValueCall (shapeOf env e) callee args

    | ValueSet(v, value) when env.Cells.Contains v && env.Vars.ContainsKey v ->
        let valueId = freshIdent (v.CompiledName + "_new")
        HL.Let(
            [ valueId ],
            lower env value,
            HL.Seq(cellSet [ shapeOfIn env v.FullType ] 0 (HL.Var env.Vars[v]) (HL.Var valueId), unitLit))

    | ValueSet(v, value) ->
        match env.Vars.TryGetValue v with
        | true, id -> HL.Set(id, lower env value)
        | _ ->
            // A module-level `let mutable` lives in TopValues (reads already resolve there); the
            // write is the same Set against the same ident.
            match env.TopValues.TryGetValue(topKey v) with
            | true, slot ->
                let shape = shapeOfIn env v.FullType
                if isRawScalarShape shape then
                    // A module-level scalar lives in a one-field cell (see CAPTURES): the write
                    // goes into the cell the slot holds.
                    let valueId = freshIdent (v.CompiledName + "_new")
                    HL.Let(
                        [ valueId ],
                        lower env value,
                        HL.Seq(cellSet [ shape ] 0 (moduleSlotGet env slot) (HL.Var valueId), unitLit))
                else
                    HL.Seq(moduleSlotSet env slot (lower env value), unitLit)
            | _ -> unsupported (sprintf "assignment to unbound '%s'" v.FullName) e

    | WhileLoop(cond, body, _) -> fsharpBoolWhile (lower env cond) (lower env body)

    // A coercion is a no-op at this level: the value representation does not change.
    // `Stopwatch.Frequency`: ticks are nanoseconds (see STOPWATCH).
    | ILFieldGet(None, ty, "Frequency") when (try ty.TypeDefinition.FullName = "System.Diagnostics.Stopwatch" with _ -> false) ->
        intLit 1000000000L
    | Coerce(_, inner) when isSeqOfNonListCollection env e ->
        let v = valueOf env inner
        lowerToListValue (if (sortedSetElementShape v.Shape).IsSome then sortedSetTree v else v)
    | Coerce(_, _) when isArrayToSeqCoercion env e ->
        unsupported "escaping array-backed collection coerced to seq (live sequence views are not supported)" e
    | Coerce(_, inner) -> lower env inner
    | TypeLambda(_, body) -> lower env body

    | Call(objOpt, mfv, _, _, args) -> lowerCall env e (objOpt |> Option.map peelAddress) mfv args
    | CallWithWitnesses(objOpt, mfv, _, _, _, args) ->
        // The witness args are dropped: |Call| sees the same node without them, and for a
        // dynamically-typed target the runtime resolves the operation anyway.
        lowerCall env e (objOpt |> Option.map peelAddress) mfv args

    // --- aggregates ---------------------------------------------------------------------
    // Every one of these allocates through a GC-root-MASKED constructor, and the mask is
    // DERIVED from each slot's ValueShape via LayoutEmit.aggregateSlotIsGcRoot. A wrong mask
    // is not a wrong answer - it is heap corruption that surfaces much later.

    // The owning type is instantiated ONCE here, so every field type derived from it below is
    // concrete even inside a generic function body.
    | NewRecord(ty, args) -> lowerNewRecord env e (instantiate env ty) args
    | FSharpFieldGet(objOpt, ty, field) -> lowerFieldGet env e (objOpt |> Option.map peelAddress) (instantiate env ty) field
    | FSharpFieldSet(objOpt, ty, field, value) -> lowerFieldSet env e (objOpt |> Option.map peelAddress) (instantiate env ty) field value
    | NewUnionCase(ty, case, args) -> lowerNewUnionCase env e (instantiate env ty) case args
    | UnionCaseTest(target, ty, case) -> lowerUnionCaseTest env e (peelAddress target) (instantiate env ty) case
    | UnionCaseGet(target, ty, case, field) -> lowerUnionCaseGet env e (peelAddress target) (instantiate env ty) case field
    | UnionCaseTag(target, ty) -> lowerUnionCaseTag env e (peelAddress target) (instantiate env ty)

    | NewTuple(ty, args) ->
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        if elemShapes.Length <> args.Length then
            unsupported (sprintf "tuple arity %d vs %d element types" args.Length elemShapes.Length) e
        else
        let elems =
            List.map2 (fun shape arg -> aggregateSlotExprForShape shape (lower env arg)) elemShapes args
        fsharpTupleNewWithMask elems (elemShapes |> List.map aggregateSlotIsGcRoot)

    | TupleGet(ty, index, target) ->
        let target = peelAddress target
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        match List.tryItem index elemShapes with
        | None -> unsupported (sprintf "tuple element %d out of range" index) e
        | Some elemShape ->
            aggregateSlotLoadExprForShape elemShape (fsharpPackedFieldGetUnchecked (lower env target) (int64 index))

    // An anonymous record `{| A = ..; B = .. |}` is a tuple of its fields in SORTED-name order,
    // which is the order FCS reports both the field types and the arguments in.
    | NewAnonRecord(ty, args) ->
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        if elemShapes.Length <> args.Length then
            unsupported (sprintf "anonymous record with %d fields but %d values" elemShapes.Length args.Length) e
        else
        let elems =
            List.map2 (fun shape arg -> aggregateSlotExprForShape shape (lower env arg)) elemShapes args
        fsharpTupleNewWithMask elems (elemShapes |> List.map aggregateSlotIsGcRoot)

    | AnonRecordGet(target, ty, index) ->
        let elemShapes = (instantiate env ty).GenericArguments |> Seq.map shapeOfFSharpType |> List.ofSeq
        match List.tryItem index elemShapes with
        | None -> unsupported (sprintf "anonymous record field %d out of range" index) e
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
        let peeled =
            List.map2
                (fun id (v: FSharpMemberOrFunctionOrValue, rhs, _) ->
                    match peelLambdas env (stripDebugPoints rhs) with
                    | Some(paramIds, bodyExpr, resultShape) -> returning resultShape id, paramIds, bodyExpr
                    | None ->
                        unsupported (sprintf "recursive binding '%s' is not a function" v.CompiledName) e
                        |> ignore
                        id, [], unitLit)
                ids
                bindings
        // What the group captures crosses into its environment (see CAPTURES).
        let wrap, bodies = closureCaptures env ids (peeled |> List.map (fun (_, paramIds, bodyExpr) -> paramIds, bodyExpr)) false
        let fns = List.map2 (fun (id, paramIds, _) bodyExpr -> id, HL.Params.plain paramIds, None, bodyExpr) peeled bodies
        wrap (HL.LetRec(fns, lower env body))

    | FastIntegerForLoop(start, limit, consumer, isUp, _, _) ->
        match stripDebugPoints consumer with
        | Lambda(loopVar, loopBody) ->
            let iId = bindSourceValue env loopVar
            let limId = freshIdent "for_limit"
            let i = HL.Var iId
            // `for i = a to b` evaluates the limit exactly once, and the bound is inclusive.
            let cmp =
                Ops.op(
                    Ops.FSharpIntCompare(W32, false, (if isUp then Le else Ge)),
                    [ i; HL.Var limId ])
            let step =
                Ops.op(
                    Ops.FSharpIntBinary(W32, false, (if isUp then Ops.IntAdd else Ops.IntSub)),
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
                |> List.map (bindSourceValue env)
            let body = lower env targetBody
            List.foldBack2 (fun id arg acc -> HL.Let([ id ], arg, acc)) ids loweredArgs body

    // `Unchecked.defaultof<'T>` and the default initialisation FCS emits for a mutable/out-param.
    // FCS lowers `Unchecked.defaultof` to this node directly (not a Call), so it lands here.
    | DefaultValue ty -> zeroValueForShape (shapeOfIn env ty)

    // An object constructor: a corpus class (allocate, then run its constructor body), an
    // exception (its message), or one of the BCL collections this pipeline models.
    | NewObject(ctor, typeArgs, args) -> lowerNewObject env e ctor typeArgs args

    // `use x = e` desugars to `try .. finally (if (x :> obj) :? IDisposable then x.Dispose())`.
    // The test is how F# spells "x is not null" there: the static type already implements
    // IDisposable, or `use` would not have type-checked. No other type test is modelled - this
    // runtime carries no type identity on its values - so every other one is refused.
    | TypeTest(ty, inner) when isDisposableInterface ty && implementsDisposable (stripWrappers inner).Type ->
        rawNe (lower env inner) dwJsNullLit

    // A type test of a parameter whose type is known in this specialization (KNOWN ARGUMENT TYPES).
    | TypeTest(ty, inner) when (match stripWrappers inner with Value v -> env.KnownTypes.ContainsKey v | _ -> false) ->
        let known = match stripWrappers inner with Value v -> env.KnownTypes[v] | _ -> failwith "unreachable"
        if typeKey (instantiate env ty) = typeKey known then intLit 1L else intLit 0L

    // `:? SomeException` on an exception value: is "|SomeException|" in its type chain?
    | TypeTest(ty, inner) when isExceptionType ty && isExceptionType (stripWrappers inner).Type ->
        let name = (ty.StripAbbreviations()).TypeDefinition.FullName
        jsBoolToRaw (call "fsharp_string_contains" [ cellGet exnShapes 0 (lower env inner); stringLit ("|" + name + "|") ])

    // `this` inside a class CONSTRUCTOR body. (Inside an instance member `this` is an ordinary
    // parameter and arrives as a Value.)
    | ThisValue _ ->
        match env.This with
        | Some id -> HL.Var id
        | None -> unsupported "ThisValue outside a constructor body" e

    // --- exceptions ------------------------------------------------------------------------
    // An exception is a THROWN VALUE (HL.Throw tag 0, one payload), exactly as on the JS side.
    // `try body with <handler>`: FCS hands the handler over as ONE expression over the caught
    // exception - the source's pattern match, already compiled to a decision tree whose
    // fall-through rethrows. So the lowering is a single catch clause that binds the exception
    // and evaluates that expression; the filter expression FCS also supplies (a pre-test of the
    // same patterns, for two-pass unwinding) decides nothing the handler does not decide again.
    // The RESULT travels in a variable that both arms assign (`tryValue`), as on the JS side.
    | TryWith(body, _, _, catchVar, handler, _, _) ->
        // What is thrown, and the exception value the handler sees, are tagged values.
        let caughtId = freshOfShape "caught" UnknownValue
        let exnId = freshOfShape "exn" UnknownValue
        env.Vars[catchVar] <- exnId
        let loweredBody = lower env body
        let saved = env.Handlers
        env.Handlers <- exnId :: saved
        let loweredHandler = lower env handler
        env.Handlers <- saved
        // The handler sees an EXCEPTION VALUE whatever was thrown (see `caughtAsException`).
        tryValue (shapeOf env e) loweredBody caughtId (HL.Let([ exnId ], caughtAsException (HL.Var caughtId), loweredHandler))

    // `try body finally fin` (and `use x = ..`, which is this plus a null-guarded Dispose).
    // There is no early exit in F# (no break / return), so a completion record is not needed:
    // the finaliser runs once on the normal path, after the body's value is bound, and once on
    // the exceptional path, before the exception is thrown again.
    | TryFinally(body, finalizer, _, _) ->
        let exnId = freshOfShape "finally_exn" UnknownValue
        let resultId = freshIdent "finally_result"
        let loweredBody = lower env body
        let onThrow = lower env finalizer
        let onNormal = lower env finalizer
        HL.Let(
            [ resultId ],
            tryValue (shapeOf env e) loweredBody exnId (HL.Seq(onThrow, HL.Throw(0, [ HL.Var exnId ]))),
            HL.Seq(onNormal, HL.Var resultId))

    | _ -> unsupported (nodeKindName e) e

// ---------------------------------------------------------------------------
// Classes. An instance of a corpus class is a COMPACT record of its instance fields - the
// captured constructor parameters and `let` bindings, which is exactly what FCS reports as the
// entity's FSharpFields - so `FSharpFieldGet`/`FSharpFieldSet` on it are the ordinary record
// paths. Construction allocates the instance with every field zeroed and then calls the
// constructor BODY (a corpus function like any other, specialised per instantiation) with the
// new object as `this`. Instance members are corpus functions whose first parameter is `this`.
//
// Not modelled, and refused loudly: inheritance from anything but System.Object, explicit
// (non-primary) constructors, virtual dispatch (an abstract slot has no body to call).
// ---------------------------------------------------------------------------

and private lowerNewObject env (e: FSharpExpr) (ctor: FSharpMemberOrFunctionOrValue) (typeArgs: FSharpType list) (args: FSharpExpr list) : HL.Expr =
    let declaring =
        try ctor.DeclaringEntity
        with _ -> None
    if env.TopFunctions.ContainsKey(topKey ctor) then
        if not ctor.IsImplicitConstructor then
            unsupported (sprintf "explicit constructor of '%s'" (declaring |> Option.map entityName |> Option.defaultValue "?")) e
        else
        let ty = instantiate env e.Type
        let ent, fields, slotRoots, scanned = recordLayoutOf e ty
        let zeroSlots =
            fields
            |> List.sortBy (fun (slot, _, _) -> slot)
            |> List.collect (fun (_, _, s) -> recordFieldStoreSlots scanned s s (zeroValueForShape s))
        // A class that captures nothing still needs an identity: one non-root slot.
        let zeroSlots, slotRoots =
            if zeroSlots.IsEmpty then [ intLit 0L ], [ false ] else zeroSlots, slotRoots
        let ctorId = specializationIdent env e ctor typeArgs
        let ps, _ = env.TopFunctions[topKey ctor]
        let objId = freshIdent "obj"
        let ctorArgs = corpusCallArgs env e ctor (List.concat ps) args
        HL.Let(
            [ objId ],
            fsharpRecordNewNamed (entityName ent) zeroSlots slotRoots,
            HL.Seq(HL.PlainClosureCall(HL.Var ctorId, HL.Var objId :: ctorArgs), HL.Var objId))
    else
    match declaring |> Option.map entityName with
    // The base-constructor call every class constructor body opens with.
    | Some "System.Object" -> unitLit
    | _ ->
    if declaring |> Option.exists isExceptionEntity then
        // See the EXCEPTION VALUES note: [type chain; message].
        let chain = exceptionChainOf declaring.Value
        match args |> List.filter (isUnitExpr >> not) with
        | [] -> exnNew chain (stringLit "")
        | message :: _ when shapeOf env message = StringValue ->
            let messageId = freshIdent "exn_message"
            HL.Let([ messageId ], lower env message, exnNew chain (HL.Var messageId))
        | _ -> unsupported "exception constructor whose first argument is not a message string" e
    else
    match shapeOfIn env e.Type with
    | ClassValue("System.Diagnostics.Stopwatch", _) -> stopwatchNew false
    | ClassValue("System.Collections.Generic.SortedSet`1", [ elem ]) when (args |> List.filter (isUnitExpr >> not)).IsEmpty ->
        cellNew "__FSharpSortedSet" [ TypedSetValue elem ] [ listNilValue ]
    // Decompression (DeflateStream / BrotliStream / ...) is a runtime capability this pipeline
    // does not have. It is not a front-end gap, so it does not stop the compilation of code
    // that merely CONTAINS a decompression path; it is an exception if that path ever runs.
    | CompressionStreamValue ->
        throwExn NotSupportedChain (stringLit "decompression streams are not supported by this runtime")
    | _ ->
    // Every BCL collection this pipeline models (Dictionary, ResizeArray, HashSet, Stack,
    // StringBuilder, MemoryStream) shares ONE array-backed runtime representation minted by
    // fsharp_resize_array_new - exactly as the legacy front-end does. Constructor arguments
    // (capacities, comparers) are irrelevant to that representation.
    // A constructor argument that is a COLLECTION fills the new one (`ResizeArray(xs)`,
    // `HashSet(xs)`, `Stack(xs)`); a capacity is irrelevant to the representation; anything else
    // (an equality comparer, a dictionary to copy) changes semantics and is refused.
    // An equality comparer the table's own equality already is: `HashIdentity.Reference` for a key
    // whose equality here is reference identity (a class, `obj`), `StringComparer.Ordinal` for a
    // string key. Any other comparer changes the semantics and is refused below.
    let isSameComparer (a: FSharpExpr) =
        let keyShape =
            match shapeOfIn env e.Type with
            | DictionaryValue(k, _) -> Some k
            | HashSetValue k -> Some k
            | _ -> None
        let called =
            match stripWrappers a with
            | Call(None, mfv, _, _, _) ->
                (try (match mfv.DeclaringEntity with Some ent -> ent.FullName | None -> "") with _ -> ""), mfv.CompiledName
            | _ -> "", ""
        match keyShape, called with
        | Some(ClassValue _ | UnknownValue), ("Microsoft.FSharp.Collections.HashIdentity", "Reference") -> true
        | Some StringValue, ("System.StringComparer", "get_Ordinal") -> true
        | _ -> false
    let collectionSource =
        args
        |> List.filter (isUnitExpr >> not)
        |> List.filter (isSameComparer >> not)
        |> List.tryPick (fun a ->
            match shapeOf env a with
            | IntValue _ -> None
            | _ -> Some a)
    match shapeOfIn env e.Type, collectionSource with
    | (ResizeArrayValue elemShape | HashSetValue elemShape | StackValue elemShape) as shape, Some source ->
        match tryLowerSeqToListConversionValue (immediateSequenceValue env source) with
        | None -> unsupported (sprintf "constructor of %A from an argument of shape %A" shape (shapeOf env source)) e
        | Some list when arrayElementShape list.Shape <> elemShape ->
            unsupported (sprintf "constructor of %A from %A (an equality comparer or another element type)" shape list.Shape) e
        | Some list ->
            let resultId = freshIdent "ctor_collection"
            let curId = freshIdent "ctor_cur"
            let cur = HL.Var curId
            let result = HL.Var resultId
            let item = { Expr = listHeadValueForShape elemShape cur; Shape = elemShape }
            let add =
                match shape with
                | HashSetValue _ -> hashSetAdd elemShape result item.Expr
                | _ -> resizeArrayPushValue elemShape result item.Expr
            HL.Let(
                [ resultId ],
                (match shape with
                 | HashSetValue _ -> hashTableNew ()
                 | _ -> fsharpResizeArrayNew ()),
                HL.Let(
                    [ curId ],
                    list.Expr,
                    HL.Seq(
                        HL.rawBoolWhileLoop (listIsConsRaw cur) (HL.Seq(emitIgnored add unitLit, HL.Set(curId, listTailUnchecked cur))),
                        result)))
    // `MemoryStream(bytes)` / `MemoryStream(bytes, offset, count)`: a stream over those bytes.
    | MemoryStreamValue, Some _ ->
        let realArgs = args |> List.filter (isUnitExpr >> not) |> List.map (valueOf env)
        let bytes =
            match realArgs with
            | [ src ] when isFSharpByteArrayElementShape (arrayElementShape src.Shape) -> Some src
            | [ src; offset; count ] when isFSharpByteArrayElementShape (arrayElementShape src.Shape) ->
                let srcId = freshIdent "ms_source"
                let startId = freshIdent "ms_start"
                let start = HL.Var startId
                let sliced =
                    lowerArraySliceValue { src with Expr = HL.Var srcId } start
                        (HL.Op(ISub W64, [ HL.Op(IAdd W64, [ start; coerceIntExpr W64 count.Expr count.Shape ]); intLit 1L ]))
                Some { sliced with Expr = HL.Let([ srcId ], src.Expr, HL.Let([ startId ], coerceIntExpr W64 offset.Expr offset.Shape, sliced.Expr)) }
            | _ -> None
        match bytes |> Option.bind tryLowerSeqToListConversionValue with
        | Some list ->
            let msId = freshIdent "ctor_ms"
            let curId = freshIdent "ctor_ms_cur"
            let cur = HL.Var curId
            let elemShape = arrayElementShape list.Shape
            HL.Let(
                [ msId ],
                fsharpResizeArrayNew (),
                HL.Let(
                    [ curId ],
                    list.Expr,
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (listIsConsRaw cur)
                            (HL.Seq(emitIgnored (resizeArrayPushValue elemShape (HL.Var msId) (listHeadValueForShape elemShape cur)) unitLit, HL.Set(curId, listTailUnchecked cur))),
                        HL.Var msId)))
        | None -> unsupported (sprintf "MemoryStream constructor with %d argument(s)" realArgs.Length) e
    | (DictionaryValue _ | StringBuilderValue | MemoryStreamValue) as shape, Some source when (match shapeOf env source with StringValue -> false | _ -> true) ->
        unsupported (sprintf "constructor of %A from an argument of shape %A" shape (shapeOf env source)) e
    | StringBuilderValue, Some source ->
        // `StringBuilder(text)`: starts with the text.
        let sbId = freshIdent "ctor_sb"
        HL.Let([ sbId ], fsharpResizeArrayNew (), HL.Seq(emitIgnored (fsharpResizeArrayPush (HL.Var sbId) (lower env source)) unitLit, HL.Var sbId))
    | (DictionaryValue _ | HashSetValue _), _ -> hashTableNew ()
    | (ResizeArrayValue _ | StackValue _ | StringBuilderValue | MemoryStreamValue), _ -> fsharpResizeArrayNew ()
    | shapeAndSource ->
    match fst shapeAndSource with
    // `String(chars)`.
    | StringValue ->
        match args |> List.map (valueOf env) with
        // A compact `char[]` (one raw code unit per slot) becomes a string in ONE runtime call
        // (`fsharp_string_from_char_array`, an F#-pack builtin). The generic emitter below makes
        // two calls per character and is kept for the array-backed collections.
        | [ chars ] when chars.Shape = ArrayValue CharValue ->
            call "fsharp_string_from_char_array" [ chars.Expr ]
        | [ chars ] when arrayElementShape chars.Shape = CharValue && chars.Shape <> StringValue ->
            lowerCharArrayToStringValue chars
        | _ -> unsupported "String constructor other than String(char[])" e
    | other -> unsupported (sprintf "NewObject producing shape %A" other) e

/// The arguments of a call to a corpus function, lined up with its DECLARED parameters.
///
/// The two agree except about `unit`: `member _.u8() = ..` declares a unit parameter that the
/// call site `r.u8()` may or may not pass, and a parameterless property getter is declared with
/// none while its call may carry a unit literal. An arity mismatch in HL is not an error - the
/// missing parameter silently reads as 0 - so the two sides are reconciled HERE, and anything
/// that is not a unit discrepancy is refused.
and private corpusCallArgs env (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) (declared: FSharpMemberOrFunctionOrValue list) (args: FSharpExpr list) : HL.Expr list =
    if declared.Length = args.Length then
        args |> List.map (lower env)
    else
        let isUnitParam (p: FSharpMemberOrFunctionOrValue) = isUnitType p.FullType
        let realArgs = args |> List.filter (isUnitExpr >> not)
        let realParams = declared |> List.filter (isUnitParam >> not)
        if realArgs.Length <> realParams.Length then
            failwithf
                "typed-lower: call to '%s' passes %d argument(s) but it declares %d parameter(s) at %s(%d,%d)"
                mfv.FullName args.Length declared.Length e.Range.FileName e.Range.StartLine e.Range.StartColumn
        let mutable remaining = realArgs
        declared
        |> List.map (fun p ->
            if isUnitParam p then unitLit
            else
                let arg = remaining.Head
                remaining <- remaining.Tail
                lower env arg)

/// Lower a recognised `for loopVar in source do body`. The source's EXACT shape decides the
/// iteration - cons-walk for a list, indexed load for an array/ResizeArray, char scan for a
/// string - reusing the same SHARED emitters the legacy `lowerForEach` uses, so the two
/// front-ends iterate identically. `loopVar` is bound to a per-iteration item ident (which the
/// body reads through env.Vars), re-Let inside the loop exactly once per element.
and private lowerForEachLoop env (e: FSharpExpr) (source: FSharpExpr) (loopVar: FSharpMemberOrFunctionOrValue) (body: FSharpExpr) : HL.Expr =
    let src = immediateSequenceValue env source
    let itemId = bindSourceValue env loopVar
    // The body is lowered ONCE, after itemId is bound, so every `Value loopVar` in it resolves.
    let loweredBody () = lower env body
    // A map iterates as the list of its (key, value) entries, in key order.
    let src =
        match src.Shape with
        | TypedMapValue _ | TypedSetValue _ -> treeToList src
        | shape when (sortedSetElementShape shape).IsSome -> treeToList (sortedSetTree src)
        | DictionaryValue _ | HashSetValue _ -> hashTableToListValue src
        | _ -> src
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
    | StackValue _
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
    | TypeLambda(_, inner) -> hasFurtherLambda inner
    | Let(_, body) -> hasFurtherLambda body
    | _ -> false

/// Peel a curried lambda chain into (paramIdents, loweredBody), seeing through the interleaved
/// bindings described above. A binding that sits between two parameters is re-emitted INSIDE the
/// body: the whole chain becomes one n-ary function, so it is only ever entered fully applied and
/// the binding is evaluated exactly once per call, which is what the source says.
///
/// The `unit` parameter of `fun () -> ...` is KEPT: the call site passes a unit literal, so
/// dropping it here would silently desynchronise the arity.
and private peelLambdas (env: Env) (expr: FSharpExpr) : (Ident.Ident list * HL.Expr * ValueShape) option =
    let rec peel (paramIds: Ident.Ident list) (lets: (Ident.Ident * HL.Expr) list) e =
        match stripDebugPoints e with
        // A generic local function abstracts its type parameters in a TypeLambda before the value
        // lambdas; we monomorphise, so the type abstraction is erased and we peel straight through.
        | TypeLambda(_, inner) -> peel paramIds lets inner
        | Lambda(p, body) ->
            let id = bindSourceValue env p
            peel (paramIds @ [ id ]) lets body
        | Let((v, bind, _), body) when hasFurtherLambda body ->
            let bound = lower env bind
            let id = bindSourceValue env v
            peel paramIds (lets @ [ (id, bound) ]) body
        | body ->
            let loweredBody = lower env body
            let loweredBody = List.foldBack (fun (id, value) acc -> HL.Let([ id ], value, acc)) lets loweredBody
            Some(paramIds, loweredBody, shapeOf env body)
    match stripDebugPoints expr with
    | Lambda _ -> peel [] [] expr
    // Generic local function: a TypeLambda wrapping the value lambdas. Peel only when it actually
    // wraps a function - a generic VALUE binding (TypeLambda over a non-lambda) is not peelable.
    | TypeLambda _ ->
        match stripWrappers expr with
        | Lambda _ -> peel [] [] expr
        | _ -> None
    | _ -> None

/// The arity of a curried lambda chain, counted exactly the way `peelLambdas` flattens it.
and private curriedArity (expr: FSharpExpr) =
    let rec count n e =
        match stripDebugPoints e with
        | TypeLambda(_, inner) -> count n inner
        | Lambda(_, body) -> count (n + 1) body
        | Let(_, body) when hasFurtherLambda body -> count n body
        | _ -> n
    count 0 expr

/// `let projection = score available` - an UNDER-application of a curried local function. The
/// curried chain is flattened into ONE n-ary HL function, so applying it to fewer than n arguments
/// is not a call at all. Lowering it as `HL.PlainClosureCall(score, [available])` is an ARITY MISMATCH,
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
            | Some(paramIds, body, resultShape) when paramIds.Length > loweredArgs.Length ->
                let appliedIds, restIds = List.splitAt loweredArgs.Length paramIds
                let fnId = freshIdent "partial"
                // A captured value crosses into the closure environment, so it travels in its
                // AGGREGATE-SLOT representation - which BOXES a raw float. Storing raw f64 bits in
                // a captured slot loses the value (and would lie to the collector). LayoutEmit owns
                // both halves of the conversion, so the storage and the root mask cannot disagree.
                // The applied arguments are captured by the rest-closure; `closureCaptures` carries
                // the raw scalars among them across (they are registered with their shapes).
                let captures =
                    loweredArgs
                    |> List.map (fun arg ->
                        let captureId = freshIdent "partial_capture"
                        env.CaptureShapes[captureId] <- arg.Shape
                        captureId, arg, arg.Expr)
                let restoreBody =
                    List.foldBack2
                        (fun paramId (captureId, (_: LoweredExpr), _) acc ->
                            HL.Let([ paramId ], HL.Var captureId, acc))
                        appliedIds
                        captures
                        body
                // The rest-closure ALSO captures the lambda's natural free variables (e.g. an outer
                // `maxWidth`); those cross the env boundary too, so box the raw-f64 ones. A bare
                // eta-expansion (0 applied args) reaches here and is exactly this case.
                materialiseClosure env fnId restIds resultShape restoreBody (HL.Var fnId)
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
            let captures =
                loweredArgs
                |> List.map (fun arg ->
                    let captureId = freshIdent "partial_capture"
                    env.CaptureShapes[captureId] <- arg.Shape
                    captureId, arg)
            let parameterShapes, resultShape = calledShapes arity (shapeOfIn env v.FullType)
            let restIds =
                parameterShapes |> List.skip args.Length |> List.mapi (fun i shape -> freshOfShape (sprintf "partial_arg%d" i) shape)
            let partialId = freshIdent "partial"
            // Captured values travel in their aggregate-slot representation (a raw float is BOXED);
            // the call restores each one to the representation the callee's parameter expects.
            let callArgs =
                (captures |> List.map (fun (captureId, _) -> HL.Var captureId))
                @ (restIds |> List.map HL.Var)
            materialiseClosure env partialId restIds resultShape (HL.PlainClosureCall(HL.Var fnId, callArgs)) (HL.Var partialId)
            |> List.foldBack
                (fun (captureId, (arg: LoweredExpr)) acc ->
                    HL.Let([ captureId ], arg.Expr, acc))
                captures
            |> Some
        | _ -> None
    | _ -> None

/// A function type describes the logical arrow chain, not the number of arguments accepted by
/// its current closure. A closure may run effects and return another closure after any arrow.
/// Unknown function values therefore use the closure's physical arity in call metadata.
and private knownFunctionArity env (f: FSharpExpr) =
    match stripWrappers f with
    | Value v ->
        match env.Lambdas.TryGetValue v, env.Arities.TryGetValue v with
        | (true, (lambda, _)), _ -> Some (curriedArity lambda)
        | _, (true, arity) -> Some arity
        | _ -> None
    | _ -> None

and private applyUnknownFunctionValue env (fn: LoweredExpr) (args: LoweredExpr list) : HL.Expr =
    let shapes, resultShape = flattenCurriedFunctionShape fn.Shape
    let fnId = freshOfShape "apply_function" fn.Shape
    env.CaptureShapes[fnId] <- fn.Shape
    // An FCS Application evaluates all its supplied arguments before entering its callee.
    // A separately written partial application is a separate Application and returns sooner.
    let boundArgs =
        args |> List.map (fun value ->
            let id = freshOfShape "apply_argument" value.Shape
            env.CaptureShapes[id] <- value.Shape
            id, value)
    let argValues =
        boundArgs |> List.map (fun (id, value) -> { Expr = HL.Var id; Shape = value.Shape })
    // There is one shared continuation for each remaining argument suffix. The old recursive
    // expression builder expanded every partition of an arity-n call (2^(n-1) copies). Passing
    // the remaining values as parameters keeps those continuations direct and allocation-free.
    let suffixIds = Array.init args.Length (fun _ -> freshIdent "apply_suffix")
    let dispatch start (callee: Ident.Ident) (parameters: ValueShape list) (supplied: LoweredExpr list) =
        let count = List.length supplied
        let calleeShape = FunctionValue(parameters, resultShape)
        let arityId = freshIdent "closure_arity"
        // Modern closures store a negative Smi: -(2*arity + hasEnv + 1).
        let meta =
            HL.Load(W32, LoadKind.stated ValueKind.Int,
                HL.Op(IAdd W64,
                    [ HL.Op(IAdd W64, [ HL.HeapBase; HL.Var callee ])
                      intLit Js.IR.LowerToLowIR.ClosureLayout.CallMetaOffset ]))
        let signedMeta = signExtend32 meta
        let payload = HL.Op(ISub W64, [ intLit -1L; HL.Op(IShr W64, [ signedMeta; intLit 3L ]) ])
        let arity = HL.Op(IShrU W64, [ payload; intLit 1L ])
        let case physical =
            let takeCount = min count physical
            let prefixArgs, laterArgs = List.splitAt takeCount supplied
            // A call of the closure value: it returns what a function of `parameters` returns
            // after `physical` of them.
            let makeCall values =
                let expected = parameters |> List.take physical
                let adapted = List.map2 adaptCallArgumentForParamShape expected values
                statedShape (snd (calledShapes physical calleeShape)) (HL.PlainClosureCall(HL.Var callee, adapted))
            let body =
                if physical > count then
                    let remaining =
                        parameters |> List.skip count |> List.take (physical - count)
                        |> List.map (fun shape -> freshOfShape "apply_remaining" shape, shape)
                    let restValues = remaining |> List.map (fun (id, shape) -> { Expr = HL.Var id; Shape = shape })
                    let partialId = freshIdent "partial_value"
                    materialiseClosure env partialId (remaining |> List.map fst)
                        (snd (calledShapes physical calleeShape))
                        (makeCall (prefixArgs @ restValues)) (HL.Var partialId)
                else
                    let call = makeCall prefixArgs
                    if laterArgs.IsEmpty then call
                    else
                        HL.PlainClosureCall(
                            HL.Var suffixIds.[start + physical],
                            call :: (laterArgs |> List.map (fun value -> value.Expr)))
            body
        let invalid = throwExn PlainExceptionChain (stringLit "Invalid F# function arity")
        let cases =
            List.foldBack (fun physical rest ->
                HL.IfRawBool(rawEq (HL.Var arityId) (intLit (int64 physical)), case physical, rest))
                [ 1 .. List.length parameters ] invalid
        HL.Let([ arityId ], arity, cases)
    let suffixes =
        [ for start in 1 .. args.Length - 1 do
            let parameters = List.skip start shapes
            let calleeShape = FunctionValue(parameters, resultShape)
            let callee = freshOfShape "apply_suffix_function" calleeShape
            env.CaptureShapes[callee] <- calleeShape
            let suffixArgs =
                argValues |> List.skip start |> List.map (fun value ->
                    let id = freshOfShape "apply_suffix_argument" value.Shape
                    env.CaptureShapes[id] <- value.Shape
                    id, value.Shape)
            let supplied = suffixArgs |> List.map (fun (id, shape) -> { Expr = HL.Var id; Shape = shape })
            let body = dispatch start callee parameters supplied
            yield returning resultShape suffixIds.[start], HL.Params.plain (callee :: (suffixArgs |> List.map fst)), None, body ]
    let body = dispatch 0 fnId shapes argValues
    let body = if suffixes.IsEmpty then body else HL.LetRec(suffixes, body)
    let body = List.foldBack (fun (id, value) rest -> HL.Let([ id ], value.Expr, rest)) boundArgs body
    HL.Let([ fnId ], fn.Expr, body)

and private tryApplyUnknownFunctionValue env (f: FSharpExpr) (args: FSharpExpr list) : HL.Expr option =
    // A saturated local call already has an exact physical signature. In particular,
    // its erased generic callee need not have an inspectable monomorphic FCS type.
    if args.IsEmpty || knownFunctionArity env f = Some args.Length then None
    else
        let shape = shapeOf env f
        match shape with
        | FunctionValue _ ->
            let parameters, _ = flattenCurriedFunctionShape shape
            if parameters.Length <= 1 || args.Length > parameters.Length then None
            else Some (applyUnknownFunctionValue env (valueOf env f) (args |> List.map (valueOf env)))
        | _ -> None

/// Materialise a local closure (`fnId`, `paramIds`, `body`) followed by `cont`, BOXING every
/// raw-f64 free variable it captures.
///
/// A materialised (non-inlined) closure carries its free variables into the ClosureConvert
/// environment. The typed front-end keeps floats as RAW f64 bits in locals; a raw f64 stored into
/// an env slot is truncated by the 32-bit slot (the same hazard 082481fc fixed for boxed mutables)
/// and reads back 0.0 - a SILENT wrong answer. It surfaced in engine/TextLayout.fs
/// `layoutSegmentsWithBreak`, whose `widthAtConst _ _ = (maxWidth, 0.0)` is passed to
/// `breakIntoLines`: `maxWidth` came back 0, so `currentX + w > 0` fired on every item and every
/// word wrapped onto its own line (8021755 vs 8079794; the wrap-before-newline variant 17069400 vs
/// 8210500). Arity is irrelevant - even a 0-arg `fun () -> maxWidth` captures the same way; the
/// closures that "worked" were simply inlined before materialisation.
///
/// The partial-application paths above already box their captures via `aggregateSlotExprForShape`;
/// the plain materialisation did not. Box each raw-f64 capture into its tagged aggregate-slot
/// representation OUTSIDE the closure and untag it on entry (rebinding the same ident, so the body
/// is unchanged), so only a tagged value crosses the env boundary - exactly what ClosureConvert's
/// raw-f64 note prescribes ("a value gets tagged when it crosses into a closure capture").
/// Non-raw-float captures (ints, refs, already-tagged floats) are untouched: they cross the env
/// boundary correctly on their own.
and private materialiseClosure (env: Env) (fnId: Ident.Ident) (paramIds: Ident.Ident list) (resultShape: ValueShape)
                               (body: HL.Expr) (cont: HL.Expr) : HL.Expr =
    // A closure that is the VALUE of an expression (`cont` is just the closure): every mutable
    // local it captures has to be a ref cell (see `closureCaptures`).
    let asValue =
        match cont with
        | HL.Var id when id = fnId -> true
        | _ -> false
    let wrap, bodies = closureCaptures env [ fnId ] [ (paramIds, body) ] asValue
    wrap (HL.LetRec([ (returning resultShape fnId, HL.Params.plain paramIds, None, List.head bodies) ], cont))

/// What a group of local functions captures, made safe for the environment it crosses into
/// (see CAPTURES). `fns` are (parameters, lowered body) of the functions `groupIds` name; the
/// result is a wrapper for the LetRec that binds the encoded captures in the ENCLOSING scope, and
/// each body with its captures restored on entry (rebinding the ORIGINAL identifiers, so the body
/// itself is unchanged).
///
/// A captured `let mutable` cannot be snapshotted - the closure and the enclosing function share
/// one variable - so it has to be a ref cell from its `let` onwards: the enclosing body is
/// lowered again with it marked (`Env.CellRequests`, `lowerWithCells`). That is requested for a
/// raw scalar always, and for every captured mutable when the closure is built inside an
/// expression (`asValue`): ClosureConvert boxes a captured mutable only when the closure is bound
/// at statement level, and refuses ("stale read of boxed var") otherwise - which is where
/// `lazy (.. x <- x + 1 ..)` puts it.
and private closureCaptures (env: Env) (groupIds: Ident.Ident list) (fns: (Ident.Ident list * HL.Expr) list)
                            (asValue: bool) : (HL.Expr -> HL.Expr) * HL.Expr list =
    let group = Set.ofList groupIds
    // A body is the function WITHOUT its enclosing LetRec, so its own parameters and the group's
    // functions read as free here - subtract them: they are bound, not captured.
    let frees =
        fns |> List.map (fun (paramIds, body) -> Set.difference (Set.difference (HL.freeVars body) (Set.ofList paramIds)) group)
    let free = Set.unionMany frees
    if Set.isEmpty free then
        id, (fns |> List.map snd)
    else
        let captured =
            [ for kv in env.Vars do
                if Set.contains kv.Value free then
                    yield kv.Key, kv.Value, (try shapeOfIn env kv.Key.FullType with _ -> UnknownValue) ]
        for (v, _, shape) in captured do
            if v.IsMutable && not (env.Cells.Contains v) && (asValue || isRawScalarShape shape) then
                env.CellRequests.Add v |> ignore
        // The immutable raw scalars: source locals, and the temporaries a partial application
        // binds its applied arguments to. (A cell is a reference and crosses as it is.)
        let scalars =
            [ for (v, id, shape) in captured do
                if not v.IsMutable && not (env.Cells.Contains v) && isRawScalarShape shape then yield id, shape
              for id in free do
                match env.CaptureShapes.TryGetValue id with
                | true, shape when isRawScalarShape shape -> yield id, shape
                | _ -> () ]
            |> List.distinctBy fst
        if scalars.IsEmpty then
            id, (fns |> List.map snd)
        else
            let recordId = freshIdent "captures" |> Ident.withKind ValueKind.Ref
            let shapes = scalars |> List.map snd
            let restore (freeHere: Set<Ident.Ident>) (body: HL.Expr) =
                scalars
                |> List.indexed
                |> List.fold
                    (fun acc (index, (origId, _)) ->
                        if Set.contains origId freeHere then
                            HL.Let([ origId ], cellGetWith false shapes index (HL.Var recordId), acc)
                        else acc)
                    body
            let wrap (inner: HL.Expr) =
                HL.Let([ recordId ], cellNew "__FSharpCaptures" shapes (scalars |> List.map (fun (origId, _) -> HL.Var origId)), inner)
            wrap, List.map2 (fun (_, body) freeHere -> restore freeHere body) fns frees

/// Slot `slot` of the module record. The record is built empty and filled as the module's values
/// are initialised, so its slots are read with the getter that is right for a MUTABLE reference
/// field (an "immutable" read in the block that built the record would be forwarded to the
/// constructor's zero).
and private moduleSlotGet (env: Env) (slot: int) : HL.Expr =
    FieldOps.fieldGet FieldOps.FSharpCompactFieldGet (HL.Var env.Globals) (intLit (int64 slot))

and private moduleSlotSet (env: Env) (slot: int) (value: HL.Expr) : HL.Expr =
    FieldOps.fieldSet FieldOps.FSharpPrivateFieldSetUnchecked (HL.Var env.Globals) (intLit (int64 slot)) value

/// Read a module-level value: its slot of the module record, and - for a scalar - the one-field
/// cell that slot holds (see CAPTURES).
and private topValueRead (env: Env) (v: FSharpMemberOrFunctionOrValue) (slot: int) : HL.Expr =
    if slot < 0 then lower env topConstantBodies[slot] else
    let shape = shapeOfIn env v.FullType
    if isRawScalarShape shape then cellGetWith v.IsMutable [ shape ] 0 (moduleSlotGet env slot)
    else moduleSlotGet env slot

// ---------------------------------------------------------------------------
// Ordinary records use compact slots. Records selected by SharedJsObjectAttribute use the
// generic hidden-slot representation above instead.
// ---------------------------------------------------------------------------

/// A record's (or class instance's) fields with their slots, plus the per-slot root flags in
/// slot order - the GC mask. See `recordLayoutOfType`.
and private recordLayoutOf (e: FSharpExpr) (ty: FSharpType) =
    if not ty.HasTypeDefinition then
        unsupported "record type has no definition" e |> ignore
    recordLayoutOfType ty

// ---------------------------------------------------------------------------
// DOCUMENT-WORLD INTRINSICS. The fixtures declare a module `Native` whose functions have no
// implementation (`failwith "offline compiler intrinsic"`); they are the experiment's boundary to
// the JS DOM surface and the display list. A call to one is keyed on the checker's symbol: the
// declaring entity is an F# module whose name is `Native`, and the member is one of these.
// ---------------------------------------------------------------------------

and private tryDocumentWorldNative (mfv: FSharpMemberOrFunctionOrValue) : string option =
    match mfv.DeclaringEntity with
    | Some ent when ent.IsFSharpModule && ent.DisplayName = "Native" ->
        match mfv.CompiledName with
        | "store64" | "dwIndexOf" | "dwSubstring" | "dwStringEquals" | "dwObjectStringEquals"
        | "dwCreateElement" | "dwCreateTextNode" | "dwAppendChild" | "dwIsNull"
        | "hostBufferLength" | "hostBufferBytes" | "hostBuilderBegin" | "hostBuilderCodeUnit"
        | "hostBuilderCommit" | "hostBuilderAbort" | "hostBuilderByte" | "hostBuilderBytes" | "hostBufferRelease" | "hostQuery"
        | "loadDocumentState" | "storeDocumentState" as name -> Some name
        | _ -> None
    | _ -> None

and private lowerDocumentWorldNative env (e: FSharpExpr) (name: string) (args: FSharpExpr list) : HL.Expr =
    let int64Of (a: FSharpExpr) = let v = valueOf env a in coerceIntExpr W64 v.Expr v.Shape
    let isTrueJs (value: HL.Expr) = rawEq value (intLit 5L)
    match name, args with
    | "store64", [ addr; value ] -> HL.Seq(HL.Store(W64, int64Of addr, int64Of value), intLit 0L)
    | "dwIndexOf", [ source; needle; fromIndex ] ->
        dwUntagInt (javaScriptValueBuiltin "method_str_indexOf" [ lower env source; lower env needle; dwTaggedInt (int64Of fromIndex) ])
    | "dwSubstring", [ source; startIndex; endIndex ] ->
        javaScriptValueBuiltin "method_str_substring" [ lower env source; dwTaggedInt (int64Of startIndex); dwTaggedInt (int64Of endIndex) ]
    | "dwStringEquals", [ left; right ] -> isTrueJs (strEq (lower env left) (lower env right))
    | "dwObjectStringEquals", [ node; propertyName; expected ] ->
        let valueId = freshIdent "dw_object_property"
        let value = HL.Var valueId
        let expectedId = freshIdent "dw_object_expected"
        HL.Let(
            [ valueId ],
            javaScriptInteropBuiltin "obj_get_by_val" [ lower env node; lower env propertyName ],
            HL.Let(
                [ expectedId ],
                lower env expected,
                HL.IfRawBool(
                    rawEq value (intLit (int64 Js.Value.Tagged.jsUndefined)),
                    intLit 0L,
                    HL.IfRawBool(
                        rawEq value (intLit (int64 Js.Value.Tagged.jsNull)),
                        intLit 0L,
                        isTrueJs (strEq value (HL.Var expectedId))))))
    | "dwCreateElement", [ tagName ] ->
        DomLowering.createNode DomSchema.Globals.elementPrototype 1L DomSchema.NodeKind.elementCase (lower env tagName) (stringLit "")
    | "dwCreateTextNode", [ text ] ->
        DomLowering.createNode DomSchema.Globals.textPrototype 3L DomSchema.NodeKind.textCase (stringLit "#text") (lower env text)
    | "dwAppendChild", [ parent; child ] ->
        let parentId = freshIdent "dw_parent"
        let childId = freshIdent "dw_child"
        HL.Let([ parentId ], lower env parent, HL.Let([ childId ], lower env child, DomLowering.appendChild (HL.Var parentId) (HL.Var childId)))
    // An absent node link is the JS null the DOM surface stores (or undefined, or 0).
    | "dwIsNull", [ node ] ->
        let nodeId = freshIdent "dw_is_null"
        let v = HL.Var nodeId
        HL.Let(
            [ nodeId ],
            lower env node,
            HL.Op(
                IOr W64,
                [ rawEq v (intLit (int64 Js.Value.Tagged.jsNull))
                  HL.Op(IOr W64, [ rawEq v (intLit (int64 Js.Value.Tagged.jsUndefined)); rawEq v (intLit 0L) ]) ]))
    // The engine's VM entry points (engine/vm/VmEntry.fs) read their input from a host buffer chain
    // and write their output into one: the host's buffer primitives (shared ABI; small integers in
    // and out, tagged as JS Smis).
    | "hostBufferLength", [ chain ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_length" [ dwTaggedInt (int64Of chain) ])
    // `length` bytes of the chain from `offset`, as a fresh byte[] (the checked allocator), filled
    // by one host copy; past the chain's end the array stays zero.
    | "hostBufferBytes", [ chain; offset; length ] ->
        let chainId, offsetId, bytesId = freshIdent "host_chain", freshIdent "host_offset", freshIdent "host_bytes"
        HL.Let(
            [ chainId ], int64Of chain,
            HL.Let(
                [ offsetId ], int64Of offset,
                HL.Let(
                    [ bytesId ], fsharpFixedArrayAlloc (IntValue(W8, Unsigned)) (int64Of length),
                    emitIgnored
                        (sharedAbiValue "browser_buffer_copy_bytes"
                            [ dwTaggedInt (HL.Var chainId); HL.Var bytesId; dwTaggedInt (HL.Var offsetId) ])
                        (HL.Var bytesId))))
    | "hostBuilderBegin", ([] | [ _ ]) -> dwUntagInt (sharedAbiValue "browser_buffer_builder_begin" [])
    | "hostBuilderCodeUnit", [ builder; codeUnit ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_builder_code_unit" [ dwTaggedInt (int64Of builder); dwTaggedInt (int64Of codeUnit) ])
    | "hostBuilderCommit", [ builder ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_builder_commit" [ dwTaggedInt (int64Of builder) ])
    | "hostBuilderByte", [ builder; value ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_builder_byte" [ dwTaggedInt (int64Of builder); dwTaggedInt (int64Of value) ])
    // The first `count` bytes of a byte[] appended with one host copy (the array is the
    // reference of a bytes block; the host reads it and neither allocates nor collects).
    | "hostBuilderBytes", [ builder; bytes; count ] ->
        let builderId, bytesId = freshIdent "host_builder", freshIdent "host_bytes"
        HL.Let(
            [ builderId ], int64Of builder,
            HL.Let(
                [ bytesId ], lower env bytes,
                dwUntagInt
                    (sharedAbiValue "browser_buffer_builder_bytes"
                        [ dwTaggedInt (HL.Var builderId); HL.Var bytesId; dwTaggedInt (int64Of count) ])))
    | "hostBuilderAbort", [ builder ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_builder_abort" [ dwTaggedInt (int64Of builder) ])
    | "hostBufferRelease", [ chain ] ->
        dwUntagInt (sharedAbiValue "browser_buffer_release" [ dwTaggedInt (int64Of chain) ])
    | "hostQuery", [ chain ] ->
        dwUntagInt (sharedAbiValue "browser_engine_query" [ dwTaggedInt (int64Of chain) ])
    | "loadDocumentState", ([] | [ _ ]) ->
        // The empty native slot is zero; F# None is a tagged immediate.
        let slot = HL.Op(IAdd W64, [ runtimeBuiltin "CtxPtr" []; intLit Js.IR.RuntimeContextLayout.EmbedderStateRoot ])
        let id = freshIdent "embedder_state"
        HL.Let([ id ], HL.Load(W32, LoadKind.stated ValueKind.Value, slot),
            HL.IfRawBool(rawEq (HL.Var id) (intLit 0L), lowerOptionNone (), HL.Var id))
    | "storeDocumentState", [ state ] ->
        let slot = HL.Op(IAdd W64, [ runtimeBuiltin "CtxPtr" []; intLit Js.IR.RuntimeContextLayout.EmbedderStateRoot ])
        let id = freshIdent "embedder_state"
        HL.Let([ id ], lower env state,
            HL.Seq(
                HL.Store(W64, slot,
                    HL.IfRawBool(rawEq (HL.Var id) (lowerOptionNone ()), intLit 0L, HL.Var id)),
                intLit 0L))
    | _ -> unsupported (sprintf "Native.%s with %d argument(s)" name args.Length) e

and private lowerNewRecord env (e: FSharpExpr) (ty: FSharpType) (args: FSharpExpr list) =
    if isSharedJsObjectRecord ty then
        let fields = ty.TypeDefinition.FSharpFields |> Seq.filter (fun f -> not f.IsStatic) |> List.ofSeq
        if fields.Length <> args.Length then
            unsupported (sprintf "shared record has %d fields but %d args" fields.Length args.Length) e
        else
            // A JS object.
            let objId = freshOfShape "shared_record" UnknownValue
            let values =
                List.map2 (fun (field: FSharpField) arg ->
                    let shape = shapeOfFSharpType (instantiatedFieldType ty field.FieldType)
                    field, shape, freshIdent "shared_field", lower env arg) fields args
            let stores =
                values |> List.map (fun (field, shape, id, _) ->
                    sharedRecordStore ty field shape (HL.Var objId) (HL.Var id))
            let marker = hiddenSlotSet (HL.Var objId) sharedRecordTypeSlot (stringLit (sharedRecordTypeKey ty))
            let body = HL.Let([ objId ], sharedAbiBuiltin "obj_alloc_default" [ intLit 0L ], emitIgnored marker (List.foldBack emitIgnored stores (HL.Var objId)))
            List.foldBack (fun (_, _, id, value) acc -> HL.Let([ id ], value, acc)) values body
    else
    if ty.HasTypeDefinition && ty.TypeDefinition.IsFSharpExceptionDeclaration then lowerNewFSharpException env e ty args else
    let ent, fields, slotRoots, scanned = recordLayoutOf e ty
    if fields.Length <> args.Length then
        unsupported (sprintf "record '%s' has %d fields but %d args" (entityName ent) fields.Length args.Length) e
    else
    // THE MASK: derived per SLOT, never guessed (`aggregateSlotOrder`). A two-slot field (inline
    // f64, int64) contributes two NON-root slots; every other field contributes its single slot.
    let inDeclarationOrder = fields |> List.map (fun (slot, _, _) -> slot) |> fun slots -> slots = List.sort slots
    if inDeclarationOrder && not scanned && (fields |> List.exists (fun (_, _, s) -> compactRecordFieldIsTwoSlot s) |> not) then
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
        // Two-slot / reordered path. A two-slot field's bits are referenced twice (low/high
        // slot), so they must be bound. To keep runtime evaluation order == source field order
        // even across those bindings, every field value is bound to a temp in declaration order
        // first, and the flat slot list is then built from the temps IN SLOT ORDER.
        let temps =
            List.map2
                (fun (slot, _, fieldShape) (arg: FSharpExpr) ->
                    slot, freshIdent "recfld", lower env arg, fieldShape, shapeOf env arg)
                fields
                args
        let elems =
            temps
            |> List.sortBy (fun (slot, _, _, _, _) -> slot)
            |> List.collect (fun (_, id, _, fieldShape, argShape) -> recordFieldStoreSlots scanned fieldShape argShape (HL.Var id))
        let ctor = fsharpRecordNewNamed (entityName ent) elems slotRoots
        List.foldBack (fun (_, id, v, _, _) acc -> HL.Let([ id ], v, acc)) temps ctor

/// `exception ParseFailure of position: int * reason: string`: an exception value (see EXCEPTION
/// VALUES) - [type chain; message] - followed by the declared fields, laid out like a record's
/// from slot 2. A handler's `ParseFailure(p, r)` pattern is the type test on the chain and then
/// field reads.
and private fsharpExceptionLayoutOf (ty: FSharpType) =
    let ent = ty.TypeDefinition
    let fields =
        ent.FSharpFields
        |> Seq.filter (fun f -> not f.IsStatic)
        |> Seq.map (fun f -> f, shapeOfFSharpType (instantiatedFieldType ty f.FieldType))
        |> List.ofSeq
    aggregateSlotOrder 2 fields

and private lowerNewFSharpException env (e: FSharpExpr) (ty: FSharpType) (args: FSharpExpr list) =
    let ent = ty.TypeDefinition
    let fields, slotRoots, scanned = fsharpExceptionLayoutOf ty
    if fields.Length <> args.Length then
        unsupported (sprintf "exception '%s' has %d fields but %d args" (entityName ent) fields.Length args.Length) e
    else
    let temps =
        List.map2
            (fun (slot, _, fieldShape) (arg: FSharpExpr) -> slot, freshIdent "exnfld", lower env arg, fieldShape, shapeOf env arg)
            fields
            args
    let elems =
        temps
        |> List.sortBy (fun (slot, _, _, _, _) -> slot)
        |> List.collect (fun (_, id, _, fieldShape, argShape) -> recordFieldStoreSlots scanned fieldShape argShape (HL.Var id))
    // What System.Exception.Message says when no message was given.
    let message = sprintf "Exception of type '%s' was thrown." (entityName ent)
    let ctor =
        fsharpRecordNewNamed
            (entityName ent)
            (stringLit (exceptionChainOf ent) :: stringLit message :: elems)
            (true :: true :: slotRoots)
    List.foldBack (fun (_, id, v, _, _) acc -> HL.Let([ id ], v, acc)) temps ctor

and private lowerFieldGet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) =
    match objOpt with
    | None -> unsupported (sprintf "static field get '%s'" field.Name) e
    | Some target when isSharedJsObjectRecord ty ->
        let shape = shapeOfFSharpType (instantiatedFieldType ty field.FieldType)
        sharedRecordLoad ty field shape (lower env target)
    | Some target when ty.HasTypeDefinition && ty.TypeDefinition.IsFSharpExceptionDeclaration ->
        let fields, _, scanned = fsharpExceptionLayoutOf ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown exception field '%s'" field.Name) e
        | Some(slot, _, fieldShape) -> recordFieldLoad scanned fieldShape false (lower env target) slot
    | Some target ->
        let _, fields, _, scanned = recordLayoutOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(slot, f, fieldShape) ->
            // A class instance is allocated zeroed and then written by its constructor, so
            // NONE of its fields is immutable in the sense the load instruction means.
            let isMutable = f.IsMutable || not ty.TypeDefinition.IsFSharpRecord
            recordFieldLoad scanned fieldShape isMutable (lower env target) slot

and private lowerFieldSet env (e: FSharpExpr) (objOpt: FSharpExpr option) (ty: FSharpType) (field: FSharpField) (value: FSharpExpr) =
    match objOpt with
    | None -> unsupported (sprintf "static field set '%s'" field.Name) e
    | Some target when isSharedJsObjectRecord ty ->
        let shape = shapeOfFSharpType (instantiatedFieldType ty field.FieldType)
        HL.Seq(sharedRecordStore ty field shape (lower env target) (lower env value), unitLit)
    | Some target ->
        let _, fields, _, scanned = recordLayoutOf e ty
        match fields |> List.tryFind (fun (_, f, _) -> f.Name = field.Name) with
        | None -> unsupported (sprintf "unknown record field '%s'" field.Name) e
        | Some(slot, _, fieldShape) ->
            let valueShape = shapeOf env value
            if scanned then
                let stored = scannedFieldStoredValue fieldShape valueShape (lower env value)
                HL.Seq(scannedFieldSet (lower env target) (int64 slot) stored, unitLit)
            elif compactRecordFieldIsTwoSlot fieldShape then
                let bits = twoSlotFieldBits fieldShape valueShape (lower env value)
                HL.Seq(compactRecordTwoSlotSet (lower env target) (int64 slot) bits, unitLit)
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
        if caseFields.IsEmpty then
            intLit (smi tag)
        else
            // Same layout rules as a record (see `unionCaseLayoutOf`): a raw slot per integer /
            // enum / char / bool field, two per int64 or inline f64, a reference otherwise. The
            // field values are bound in source order and the slot list is built in slot order.
            let fields, slotRoots, scanned = unionCaseLayoutOf ty case
            let temps =
                List.map2
                    (fun (slot, _, fieldShape) (arg: FSharpExpr) ->
                        slot, freshIdent "unionfld", lower env arg, fieldShape, shapeOf env arg)
                    fields
                    args
            let elems =
                temps
                |> List.sortBy (fun (slot, _, _, _, _) -> slot)
                |> List.collect (fun (_, id, _, fieldShape, argShape) -> recordFieldStoreSlots scanned fieldShape argShape (HL.Var id))
            let ctor = fsharpUnionNewNamed (entityName ent) case.Name (intLit (smi tag) :: elems) slotRoots
            List.foldBack (fun (_, id, v, _, _) acc -> HL.Let([ id ], v, acc)) temps ctor

and private lowerUnionCaseTest env (e: FSharpExpr) (target: FSharpExpr) (ty: FSharpType) (case: FSharpUnionCase) =
    let ent = unionEntityOf e ty
    let value = lower env target
    match entityName ent, case.Name with
    // The empty list is the immediate 0; a cons cell is a heap reference.
    | ListEntity, ("Empty" | "op_Nil") -> rawEq value listNilValue
    | ListEntity, ("Cons" | "op_ColonColon") -> rawNe value listNilValue
    | (OptionEntity | ValueOptionEntity), ("None" | "ValueNone") ->
        rawEq value (intLit (smi 0L))
    | (OptionEntity | ValueOptionEntity), ("Some" | "ValueSome") ->
        rawEq (compactUnionTag value) (intLit (smi 1L))
    | ResultEntity, "Ok" -> rawEq (compactUnionTag value) (intLit (smi 0L))
    | ResultEntity, "Error" -> rawEq (compactUnionTag value) (intLit (smi 1L))
    | _ ->
        let tag = unionCaseTag ent case
        if Seq.isEmpty case.Fields then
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
            let fields, _, scanned = unionCaseLayoutOf ty case
            let slot, _, fieldShape = fields[index]
            recordFieldLoad scanned fieldShape false value slot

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
    | TypeTest(ty, inner) ->
        sprintf "TypeTest of a '%s' against '%s'"
            ((stripWrappers inner).Type.Format FSharpDisplayContext.Empty)
            (ty.Format FSharpDisplayContext.Empty)
    | ILFieldGet _ -> "ILFieldGet"
    | ILFieldSet _ -> "ILFieldSet"
    | UnionCaseSet _ -> "UnionCaseSet"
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
    // F# compiles a literal array of a primitive type to a constant blob, and FCS hands it over
    // as ONE Const of array type. It is the same value as the NewArray it was written as.
    | :? (byte[]) as bytes ->
        fsharpBuiltin "fsharp_byte_array_new" (bytes |> Array.map (fun b -> intLit (int64 b)) |> List.ofArray)
    | :? System.Array as items when (items.Rank = 1 && items.GetType().GetElementType().IsPrimitive) ->
        let elemShape = arrayElementShape (shapeOfIn env ty)
        let elems =
            [ for item in items ->
                match item with
                | :? bool as b -> intLit (if b then 1L else 0L)
                | :? char as c -> intLit (int64 c)
                | :? double as d -> floatLit d
                | :? single as f -> floatLit (double f)
                | :? uint64 as u -> intLit (int64 u)
                | other -> intLit (System.Convert.ToInt64 other) ]
        fsharpArrayNewWithMask
            (elems |> List.map (aggregateSlotExprForShape elemShape))
            (List.replicate elems.Length (aggregateSlotIsGcRoot elemShape))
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

/// The identifier a source variable `v` (a parameter, a `let`, a pattern or loop variable) is bound
/// to: fresh, stating the kind of a value of `v`'s type, and entered in `env.Vars`.
and private bindSourceValue (env: Env) (v: FSharpMemberOrFunctionOrValue) : Ident.Ident =
    let id = freshOfShape v.CompiledName (shapeOfIn env v.FullType)
    env.Vars[v] <- id
    id

and private shapeOf (env: Env) (e: FSharpExpr) =
    let inner = stripWrappers e
    match e with
    | _ when isSeqOfNonListCollection env e -> shapeOfIn env e.Type
    | _ -> shapeOfIn env inner.Type

/// A seq-typed value is represented as a list, but an array-backed collection is not.
/// Converting it eagerly would also discard subsequent mutations through the original array.
and private isArrayToSeqCoercion (env: Env) (e: FSharpExpr) =
    match stripDebugPoints e with
    | Coerce(ty, inner) ->
        match shapeOfIn env ty, shapeOfIn env (stripWrappers inner).Type with
        | ListValue _, (ArrayValue _ | JsArrayValue _ | ResizeArrayValue _) -> true
        | _ -> false
    | _ -> false

/// Only use for a source whose concrete representation is consumed by the selected emitter.
and private immediateSequenceValue env (e: FSharpExpr) =
    if isArrayToSeqCoercion env e then valueOf env (stripWrappers e)
    else valueOf env e

/// Is `e` a tree or hash table widened to `seq`? A value whose static type is `seq` is a cons list
/// (see `shapeOfFSharpType`), and these are not, so the widening is a conversion.
and private isSeqOfNonListCollection (env: Env) (e: FSharpExpr) =
    match e with
    | Coerce(ty, inner) ->
        match shapeOfIn env ty, shapeOfIn env (stripWrappers inner).Type with
        | ListValue _, (TypedMapValue _ | TypedSetValue _ | DictionaryValue _ | HashSetValue _) -> true
        | ListValue _, shape when (sortedSetElementShape shape).IsSome -> true
        | _ -> false
    | _ -> false

/// An already-lowered value: HL expression + the checker's shape for it. This is the currency of
/// every emitter in LayoutIntrinsics, and the typed front-end can mint it exactly.
and private valueOf env (e: FSharpExpr) : LoweredExpr = { Expr = lower env e; Shape = shapeOf env e }

/// The Applier for a function ARGUMENT of a higher-order intrinsic (List.map's `f`).
///
/// A literal lambda is INLINED - its parameters are bound to the already-lowered arguments the
/// emitter hands us - so the emitted loop body is the same shape as the legacy front-end's.
/// Anything else is a function value and is called generically.
and private composeParts (fnExpr: FSharpExpr) : (FSharpExpr * FSharpExpr) option =
    // `f >> g` -> Some(f, g); `g << f` -> Some(f, g). The applied function is always (fun x -> g (f x)).
    match stripWrappers fnExpr with
    | Call(_, mfv, _, _, [ a; b ]) ->
        let entity =
            try match mfv.DeclaringEntity with Some ent -> ent.FullName | None -> ""
            with _ -> ""
        match SymbolKeys.tryFind entity mfv.CompiledName with
        | Some SymbolKeys.OpComposeRight -> Some(a, b)
        | Some SymbolKeys.OpComposeLeft -> Some(b, a)
        | _ -> None
    | _ -> None

and private applierOf env (fnExpr: FSharpExpr) : Applier =
    fun _expectedReturnShape (args: LoweredExpr list) ->
        // Function composition applied to its argument: `(f >> g) x = g (f x)`. Inlined so the shapes
        // flow through - no materialised closure, and no UnknownValue intermediate.
        match composeParts fnExpr, args with
        | Some(f, g), [ x ] -> applierOf env g _expectedReturnShape [ applierOf env f UnknownValue [ x ] ]
        | _ ->
        // See through FCS's `let action = fun ... in Iterate(action, xs)` indirection to the
        // lambda itself, so it is inlined here rather than called as a closure - AND through a
        // PARTIAL APPLICATION of a curried local function, `List.sumBy (score available)`, whose
        // already-applied arguments must join the inliner's argument list: `score available elem`
        // is a full application of the curried chain, and the chain is flattened to one n-ary
        // function. Without this the partial application lowered to an HL.PlainClosureCall of the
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
                let id = bindSourceValue env p
                peel (steps @ [ (id, arg.Expr) ]) rest body
            | Let((v, bind, _), body), (_ :: _) ->
                let bound = lower env bind
                let id = bindSourceValue env v
                peel (steps @ [ (id, bound) ]) remaining body
            // Every argument is consumed. What is left is the VALUE of the application - which
            // may itself be a lambda (`List.map (fun k -> fun x -> x * k) ks`, a curried function
            // applied to its first argument): it is lowered as the closure it is, capturing the
            // parameters bound above. (Handing the whole chain to the function-value path instead
            // flattened it into one n-ary function and then called it with fewer arguments.)
            | body, [] -> Some(steps, body)
            | _, _ -> None
        match (if args.IsEmpty then None else peel [] args fnExpr) with
        | Some(steps, body) ->
            let bodyExpr = lower env body
            { Expr = List.foldBack (fun (id, value) acc -> HL.Let([ id ], value, acc)) steps bodyExpr
              Shape = shapeOf env body }
        | None ->
            let fn = valueOf env fnExpr
            match fn.Shape with
            | FunctionValue _ ->
                let parameters, result = flattenCurriedFunctionShape fn.Shape
                if not args.IsEmpty && args.Length <= parameters.Length then
                    let remaining = List.skip args.Length parameters
                    let shape = if remaining.IsEmpty then result else FunctionValue(remaining, result)
                    let knownExact = knownFunctionArity env fnExpr = Some args.Length
                    let call =
                        if parameters.Length > 1 && not knownExact then
                            applyUnknownFunctionValue env fn args
                        else
                            let adapted = List.map2 adaptCallArgumentForParamShape (List.take args.Length parameters) args
                            // A local function defined by name is called directly; anything else
                            // is a closure value.
                            if Option.isSome (knownFunctionArity env fnExpr) then HL.PlainClosureCall(fn.Expr, adapted)
                            else closureValueCall shape fn.Expr adapted
                    { Expr = call; Shape = shape }
                else lowerApplyLoweredFunctionValue () fn args
            | _ -> lowerApplyLoweredFunctionValue () fn args

/// The identifier of the specialization of `mfv` at `typeArgs`, minting (and queueing) it if this
/// instantiation has not been seen. `typeArgs` are the call site's, so they are instantiated
/// through the CALLER's substitution first - that is what composes correctly when a generic
/// function calls another generic function.
and private specializationIdent env (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) (typeArgs: FSharpType list) =
    specializationIdentKnown env e mfv typeArgs []

/// KNOWN ARGUMENT TYPES. A specialization in which some parameters are known to hold a value of
/// exactly one type: a type test of such a parameter is decided when it is lowered. This runtime
/// carries no type identity on records and unions, so `match (other: obj) with :? T as o` cannot be
/// tested at run time; but the calls the lowering generates itself - a user-defined Equals called
/// from structural equality, where both operands are of the key's type - know the answer.
and private specializationIdentKnown env (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) (typeArgs: FSharpType list) (known: (int * FSharpType) list) =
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
    let key =
        (concreteArgs |> List.map typeKey |> String.concat ",")
        + (if known.IsEmpty then "" else "|known:" + (known |> List.map (fun (i, t) -> sprintf "%d=%s" i (typeKey t)) |> String.concat ";"))
    match env.Specializations.TryGetValue((key0, key)) with
    | true, spec -> spec.Ident
    | _ ->
        let suffix =
            if key = "" then ""
            else sprintf "__%08X" (uint32 (key.GetHashCode()))
        // FullName does not identify a binding: a property's getter and setter share it, and so
        // do the overloads of a method. Two specializations with one identifier are ONE function
        // to HighLang (the later definition wins, silently), so the name is made unique here.
        let baseName = mfv.FullName.Replace(".", "_") + suffix
        let mutable name = baseName
        let mutable n = 1
        while not (env.SpecNames.Add name) do
            n <- n + 1
            name <- sprintf "%s__%d" baseName n
        let spec =
            { Key = key0
              Mfv = mfv
              Params = ps
              Body = body
              Inst = inst
              KnownParams = known
              Ident = Js.IR.Ident.src name }
        env.Specializations[(key0, key)] <- spec
        env.Pending.Enqueue spec
        if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_TRACE_SPECS" = "1" then
            eprintfn "[typed-spec] %s <%s>" mfv.FullName key
        spec.Ident

/// The interop module is an explicit language boundary. Its Value is an erased JS word;
/// the nominal F# reference shape keeps heap-valued words in the normal root sets.
and private lowerJsInterop env (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) =
    let js name values = javaScriptInteropBuiltin name values
    let jsValue name values = javaScriptValueBuiltin name values
    let v x = lower env x
    let jsTrue x = rawEq x (intLit 5L)
    let intBits x =
        let value = valueOf env x
        coerceIntExpr W64 value.Expr value.Shape
    let numberOfInt x = js "num_from_f64_bits" [ Ops.op(Ops.FSharpIntToFloat64(W64, false), [ intBits x ]) ]
    let toInt value =
        let number = jsValue "js_bitor" [ value; intLit (smi 0L) ]
        js "number_to_int_raw" [ number ]
    let genericType () =
        let tys =
            match stripDebugPoints e with
            | Call(_, _, a, b, _) -> a @ b
            | CallWithWitnesses(_, _, a, b, _, _) -> a @ b
            | _ -> []
        match tys |> List.map (instantiate env) with
        | [ ty ] when isSharedJsObjectRecord ty -> ty
        | _ ->
            unsupported "JsInterop shared conversion requires a concrete SharedJsObject record type" e |> ignore
            failwith "unreachable"
    let unitArg body =
        match args with
        | [] -> body
        | [ arg ] -> emitIgnored (v arg) body
        | _ -> unsupported "JsInterop intrinsic unit argument" e
    match mfv.CompiledName, args with
    | "ofShared", [ value ] ->
        genericType () |> ignore
        v value
    | "tryShared", [ value ] ->
        let ty = genericType ()
        let valueId, markerId = freshIdent "shared_checked_value", freshIdent "shared_type_marker"
        let candidate, marker = HL.Var valueId, HL.Var markerId
        let sameType = jsTrue (strEq marker (stringLit (sharedRecordTypeKey ty)))
        HL.Let([ valueId ], v value,
            HL.Let([ markerId ], hiddenSlotGet candidate sharedRecordTypeSlot,
                HL.IfRawBool(rawEq marker (intLit (int64 Js.Value.Tagged.jsUndefined)), lowerOptionNone (),
                    HL.IfRawBool(sameType, lowerOptionSome (shapeOfFSharpType ty) candidate, lowerOptionNone ()))))
    | "undefined", _ -> unitArg (intLit (int64 Js.Value.Tagged.jsUndefined))
    | "nullValue", _ -> unitArg dwJsNullLit
    | "globalThis", _ -> unitArg (jsValue "load_global_this" [])
    | "newObject", _ -> unitArg (js "obj_create_default" [ intLit (int64 Js.Value.Tagged.jsUndefined) ])
    | "isNullOrUndefined", [ value ] ->
        let id = freshIdent "js_nullish"
        HL.Let([ id ], v value, HL.Op(IOr W64, [ rawEq (HL.Var id) dwJsNullLit; rawEq (HL.Var id) (intLit (int64 Js.Value.Tagged.jsUndefined)) ]))
    | "isCallable", [ value ] -> rawEq (js "js_value_kind" [ v value ]) (intLit 8L)
    | "strictEquals", [ left; right ] -> jsTrue (HL.JsOp(JsStrictEq, [ v left; v right ]))
    | "ofBoolean", [ value ] -> HL.IfRawBool(v value, intLit 5L, intLit 4L)
    | "toBoolean", [ value ] -> rawEq (jsValue "js_not" [ v value ]) (intLit 4L)
    | "ofInt", [ value ] -> numberOfInt value
    | "toInt", [ value ] -> toInt (v value)
    | "ofNumber", [ value ] ->
        let x = valueOf env value
        js "num_from_f64_bits" [ rawFloat64BitsExprForShape x.Shape x.Expr ]
    | "toNumber", [ value ] ->
        let number = js "to_number" [ v value ]
        match shapeOfIn env e.Type with
        | RawFloat64Value -> fsharpValueToRawFloat64BitsExpr number
        | _ -> number
    | "ofString", [ value ] -> v value
    | "toString", [ value ] -> js "to_string" [ v value ]
    | "get", [ target; name ] -> HL.JsPropGetDyn(v target, v name)
    | "set", [ target; name; value ] -> emitIgnored (HL.JsPropSetDyn(v target, v name, v value)) unitLit
    | "has", [ target; name ] ->
        let targetId, nameId = freshIdent "js_has_target", freshIdent "js_has_name"
        HL.Let([ targetId ], v target, HL.Let([ nameId ], v name,
            jsTrue (jsValue "js_in" [ HL.Var nameId; HL.Var targetId ])))
    | "delete", [ target; name ] -> jsTrue (jsValue "reflect_delete_property" [ v target; v name ])
    | "newArray", [ length ] -> fsharpBuiltin "fsharp_js_new_array" [ intBits length ]
    | "arrayLength", [ array ] -> toInt (HL.JsPropGetDyn(v array, stringLit "length"))
    | "getIndex", [ array; index ] -> HL.JsPropGetDyn(v array, numberOfInt index)
    | "setIndex", [ array; index; value ] -> emitIgnored (HL.JsPropSetDyn(v array, numberOfInt index, v value)) unitLit
    | "throwValue", [ value ] -> HL.Throw(0, [ v value ])
    | "typeError", [ message ] ->
        let messageId, errorId = freshIdent "js_type_error_message", freshIdent "js_type_error"
        let offset = Js.IR.RuntimeContextLayout.RuntimeContextHeapSlotsBase + Js.QuoteLang.CoroutineLayout.ContextSlot.typeErrorPrototype * 8L
        let prototype = HL.Load(W32, LoadKind.stated ValueKind.Value, HL.Op(IAdd W64, [ runtimeBuiltin "CtxPtr" []; intLit offset ]))
        HL.Let([ messageId ], v message, HL.Let([ errorId ], js "obj_create" [ prototype ],
            emitIgnored (jsValue "obj_define_own_data_by_name" [ HL.Var errorId; stringLit "message"; HL.Var messageId ])
                (HL.Throw(0, [ HL.Var errorId ]))))
    | "invoke", [ fn; receiver; arguments ] -> js "fn_apply" [ v fn; v receiver; v arguments ]
    | "export", [ name; arity; callback ] ->
        let nameId, arityId, callbackId = freshIdent "js_export_name", freshIdent "js_export_arity", freshIdent "js_export_callback"
        let n = HL.Var arityId
        let invalid = HL.Op(IOr W64, [ rawLt n (intLit 0L); HL.Op(ICmp(W64, Gt), [ n; intLit 134217726L ]) ])
        HL.Let([ nameId ], v name, HL.Let([ arityId ], intBits arity, HL.Let([ callbackId ], v callback,
            HL.IfRawBool(invalid, jsValue "js_throw_range_error" [],
                fsharpBuiltin "fsharp_js_export" [ HL.Var nameId; dwTaggedInt n; HL.Var callbackId ]))))
    | _ -> unsupported (sprintf "JsInterop.%s with %d argument(s)" mfv.CompiledName args.Length) e

and private lowerCall env (e: FSharpExpr) (objOpt: FSharpExpr option) (mfv: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) : HL.Expr =
    // 0. A call with an out-parameter desugared to `AddressOf` (TryParse / TryGetValue). Handled
    // first, since the AddressOf argument is meaningless to every path below.
    match (if args |> List.exists (fun a -> match stripWrappers a with AddressOf _ -> true | _ -> false)
           then tryLowerByrefOutParamCall env objOpt mfv.CompiledName args
           else None) with
    | Some lowered -> lowered.Expr
    | None ->

    // 0b. A Unicode property lookup: a runtime builtin (see the Rbt.Unicode.Ucd note).
    match tryUnicodeUcdBuiltin mfv with
    | Some builtin ->
        let codePoints = args |> List.map (fun a -> let v = valueOf env a in coerceIntExpr W64 v.Expr v.Shape)
        match shapeOfIn env e.Type, codePoints with
        // canonicalCompose: the builtin answers -1 for "no composition".
        | ValueOptionValue elemShape, [ _; _ ] ->
            let resultId = freshIdent "ucd_compose"
            HL.Let(
                [ resultId ],
                call builtin codePoints,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Lt), [ HL.Var resultId; intLit 0L ]),
                    lowerOptionNone (),
                    lowerOptionSome elemShape (HL.Var resultId)))
        | (IntValue _ | EnumValue _ | ArrayValue(IntValue(W32, Signed))), [ _ ] -> call builtin codePoints
        | shape, _ ->
            unsupported (sprintf "Rbt.Unicode.Ucd.%s with result shape %A and %d argument(s)" mfv.CompiledName shape args.Length) e
    | None ->

    // 0c. A document-world `Native.*` intrinsic (see DOCUMENT-WORLD INTRINSICS).
    match tryDocumentWorldNative mfv with
    | Some name -> lowerDocumentWorldNative env e name args
    | None ->
    match mfv.DeclaringEntity with
    | Some ent when ent.IsFSharpModule && (try ent.FullName with _ -> "") = "Browser.JsInterop" ->
        jsInteropUsed <- true
        lowerJsInterop env e mfv args
    | _ ->


    // 1. A call to a corpus binding: symbol-keyed, so shadowing is a non-issue.
    match env.TopValues.TryGetValue(topKey mfv) with
    | true, slot when args.IsEmpty && objOpt.IsNone ->
        // A top-level VALUE, not a function: it is initialised once, so read it.
        topValueRead env mfv slot
    | _ ->

    if env.TopFunctions.ContainsKey(topKey mfv) then
        // A corpus function: resolve (or mint) its specialization at THIS instantiation.
        let typeArgs =
            match stripDebugPoints e with
            | Call(_, _, typeArgs1, typeArgs2, _) -> typeArgs1 @ typeArgs2
            | CallWithWitnesses(_, _, typeArgs1, typeArgs2, _, _) -> typeArgs1 @ typeArgs2
            | _ -> []
        let id = specializationIdent env e mfv typeArgs
        let ps, _ = env.TopFunctions[topKey mfv]
        HL.PlainClosureCall(HL.Var id, corpusCallArgs env e mfv (List.concat ps) (Option.toList objOpt @ args))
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
        // `uint8` / `int8` / `double` / ... : the conversion functions that live here.
        || entity = "Microsoft.FSharp.Core.ExtraTopLevelOperators"

    let argShapes = args |> List.map (shapeOf env)

    /// Every operand is an integer of the same width: the case the exact-width instructions are
    /// for, and the whole point of having real types. Anything else - a float operand, a mixed
    /// int/float pair, an unknown - goes to the SHARED numeric emitters, which is what the legacy
    /// front-end always does. That matters for correctness, not just for sharing: with the
    /// raw-float intrinsics off (the default), a float VALUE is a boxed heap reference, and
    /// Ops.FSharpFloatBinary is the RAW-bits instruction. Emitting it on boxed operands - which is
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

    let isShift = (name = "op_LeftShift" || name = "op_RightShift")
    let isBitwise = (name = "op_BitwiseAnd" || name = "op_BitwiseOr" || name = "op_ExclusiveOr")
    let bothSameEnum =
        match argShapes with
        | [ EnumValue a; EnumValue b ] -> a = b
        | _ -> false
    if isCoreOperators && isBitwise && bothSameEnum then
        // Flags enums: an enum value is its underlying integer.
        Ops.op(Ops.FSharpIntBinary(W32, false, intBinaryOps[name]), args |> List.map (lower env))
    else
    if isCoreOperators && isShift && not allSameWidthInts then
        // `value <<< count`: the count is always an int32, whatever the value's type, so the two
        // operands only have the same shape when the value is an int32 too. The operation is at
        // the VALUE's width and sign.
        match args |> List.map (valueOf env) with
        | [ value; count ] ->
            match value.Shape, count.Shape with
            | IntValue _, IntValue _ ->
                intBinaryForShape value.Shape intBinaryOps[name] value.Expr (coerceIntExpr W64 count.Expr count.Shape)
            | _ -> unsupported (sprintf "shift of a value of shape %A" value.Shape) e
        | _ -> unsupported "shift expects two arguments" e
    elif isCoreOperators && intBinaryOps.ContainsKey name && allSameWidthInts then
        match args |> List.map (lower env) with
        | [ left; right ] -> intBinaryForShape argShape intBinaryOps[name] left right
        | _ -> unsupported (sprintf "operator '%s' expects two arguments" name) e
    elif isCoreOperators && name = "op_LogicalNot" then
        // `~~~x`: every bit flipped, at the operand's width.
        match args |> List.map (valueOf env) with
        | [ value ] ->
            match value.Shape with
            | IntValue _ -> intBinaryForShape value.Shape Ops.IntXor value.Expr (intLit -1L)
            | other -> unsupported (sprintf "'~~~' on a value of shape %A" other) e
        | _ -> unsupported "'~~~' expects one argument" e
    elif isCoreOperators && compareOps.ContainsKey name && allIntish then
        Ops.op(Ops.FSharpIntCompare(widthOf argShape, isUnsignedShape argShape, compareOps[name]), args |> List.map (lower env))
    elif isCoreOperators && name = "op_Addition" && argShapes |> List.contains StringValue then
        // String concatenation. It used to fall into the numeric emitter below, which has no
        // string case and ADDED THE TWO REFERENCES AS INTEGERS - a wild pointer, not a refusal.
        match args |> List.map (valueOf env) with
        | [ left; right ] when left.Shape = StringValue && right.Shape = StringValue ->
            strConcat left.Expr right.Expr
        | _ -> unsupported "string '+' with a non-string operand" e
    elif isCoreOperators && numericBinaryOps.ContainsKey name then
        // The numeric emitter treats every non-float shape as an integer, so anything that is
        // not a number must not reach it.
        for shape in argShapes do
            match shape with
            | IntValue _ | CharValue | EnumValue _ | FloatValue | RawFloat64Value -> ()
            | other -> unsupported (sprintf "operator '%s' on an operand of shape %A" name other) e |> ignore
        let intOp, floatCode = numericBinaryOps[name]
        (numericBinary intOp floatCode (args |> List.map (valueOf env))).Expr
    elif isCoreOperators && (name = "op_Equality" || name = "op_Inequality") then
        // STRUCTURAL equality on everything that is not a scalar (strings, records, unions,
        // options, tuples, lists) - eqExpr is the one definition, shared with the legacy path.
        // Comparing against a case that carries no data (`tok = TEof`) IS a tag comparison, so
        // the shared emitter is exact there whatever the other cases of the union look like.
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
    | Some op -> conformToResultShape (shapeOfIn env e.Type) (lowerIntrinsic env e op objOpt args)
    | None ->

    // 4. An instance member. Instance METHODS (Dictionary.TryGetValue, ResizeArray.Add, the
    // System.String methods, the indexer get_Item/set_Item, ...) go through the shared shape-keyed
    // dispatcher; property GETTERS (`.Length`, `.IsNone`) through tryLowerTypedFSharpPropertyGet -
    // both reuse the SAME emitter bodies as the legacy front-end.
    match objOpt with
    | Some receiverExpr when name = "get_Value" && (match shapeOf env receiverExpr with LazyValue _ -> true | _ -> false) ->
        (lowerLazyForce (valueOf env receiverExpr)).Expr
    // `Dispose` through IDisposable (the `use` desugaring). The BCL objects this pipeline models
    // own nothing: disposing one evaluates the receiver and does nothing else. Disposing a
    // CORPUS class would be interface dispatch to its own Dispose, which is not modelled.
    | Some receiverExpr when name = "Dispose" && entity = "System.IDisposable" ->
        let rec underlying (x: FSharpExpr) =
            match stripWrappers x with
            | Call(None, m, _, _, [ inner ]) when (try m.CompiledName = "UnboxGeneric" with _ -> false) -> underlying inner
            | other -> other
        match shapeOf env (underlying receiverExpr) with
        | ResizeArrayValue _ | DictionaryValue _ | HashSetValue _ | StackValue _
        | StringBuilderValue | MemoryStreamValue | CompressionStreamValue | ResourceStreamValue ->
            HL.Seq(lower env receiverExpr, unitLit)
        | other -> unsupported (sprintf "Dispose on a value of shape %A" other) e
    // `cell.Value` / `cell.Value <- v` on a ref cell (see OpRef).
    | Some receiverExpr when name = "get_Value" && isRefCellType (stripWrappers receiverExpr).Type ->
        cellGet [ shapeOfIn env e.Type ] 0 (lower env receiverExpr)
    | Some receiverExpr when name = "set_Value" && isRefCellType (stripWrappers receiverExpr).Type ->
        match args |> List.filter (isUnitExpr >> not) with
        | [ value ] ->
            let v = valueOf env value
            let valueId = freshIdent "ref_value"
            HL.Let([ valueId ], v.Expr, HL.Seq(cellSet [ v.Shape ] 0 (lower env receiverExpr) (HL.Var valueId), unitLit))
        | _ -> unsupported "ref cell assignment" e
    // `ex.Message` (see the EXCEPTION VALUES note).
    | Some receiverExpr when name = "get_Message" && isExceptionType (stripWrappers receiverExpr).Type ->
        cellGet exnShapes 1 (lower env receiverExpr)
    | Some receiverExpr ->
        let receiver = valueOf env receiverExpr
        let realArgs = args |> List.filter (isUnitExpr >> not)
        // `xs.AddRange(array)` consumes its source at once: an array widened to seq is read in
        // place, not kept as a live view (see isArrayToSeqCoercion).
        let loweredArgs =
            if name = "AddRange" then realArgs |> List.map (immediateSequenceValue env)
            else realArgs |> List.map (valueOf env)
        let parameterTypes = parameterTypeNames mfv |> List.filter (fun t -> t <> "Microsoft.FSharp.Core.Unit")
        match tryLowerTypedInstanceMethod env receiver name parameterTypes loweredArgs realArgs with
        | Some lowered -> lowered.Expr
        | None when name.StartsWith "get_" ->
            match tryLowerTypedFSharpPropertyGet receiver (name.Substring 4) with
            | Some lowered -> lowered.Expr
            | None -> unsupported (sprintf "property '%s.%s'" entity name) e
        | None -> unsupported (sprintf "instance member '%s.%s'" entity name) e
    | None ->
        // A STATIC method with no symbol-table entry. Recover the numeric TryParse auto-tuple
        // (`System.Int32.TryParse s : bool * int`) and String.Join, reusing the shared emitters.
        // Everything else is a genuine gap and fails LOUDLY.
        match tryLowerTypedNumericTryParse env e name args with
        | Some lowered -> lowered.Expr
        | None ->
            match tryLowerTypedStaticMethod env entity name args with
            | Some lowered -> lowered.Expr
            | None -> unsupported (sprintf "static call to '%s.%s' (no symbol-table entry)" entity name) e

/// An intrinsic's result, in the representation its TYPE says it has. Everything downstream reads
/// a value's shape off the checker's type, but a shared emitter returns whatever collection it
/// happened to build: `List.distinct` hands back the resize array it accumulated into, and
/// reading that as the cons list its type promises is reading garbage. The emitter's own shape
/// says what was built; convert when the two disagree about the collection kind.
and private conformToResultShape (resultShape: ValueShape) (lowered: LoweredExpr) : HL.Expr =
    match resultShape, lowered.Shape with
    | ListValue _, (ResizeArrayValue _ | ArrayValue _ | ArrayBackedListValue _ | StackValue _) ->
        lowerArrayToListValue lowered
    | ListValue _, (HashSetValue _ | DictionaryValue _ | TypedMapValue _ | TypedSetValue _) -> lowerToListValue lowered
    | ArrayValue _, (ListValue elemShape) -> lowerListToArrayValue elemShape lowered.Expr
    | ArrayValue _, (ResizeArrayValue _ | ArrayBackedListValue _ | HashSetValue _ | StackValue _) -> lowerToArrayValue lowered
    | _ -> lowered.Expr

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
    // `x |> f`. When `f` is an under-applied FSharp.Core intrinsic (`List.iteri g`, `Map.change k g`),
    // re-dispatch through the intrinsic router with the piped argument appended, so the function
    // argument `g` is INLINED into the loop rather than materialised into a closure. A materialised
    // closure that captures the surrounding `let mutable` (checksum / i) forces that var to be boxed,
    // and the outer bare reads then trip ClosureConvert's stale-boxed-var invariant.
    | SymbolKeys.OpPipeRight, [ x; f ] ->
        match tryPipeIntoIntrinsic env e f [ x ] with
        | Some lowered -> lowered
        | None -> applierOf env f resultShape [ valueOf env x ]
    | SymbolKeys.OpPipeLeft, [ f; x ] ->
        match tryPipeIntoIntrinsic env e f [ x ] with
        | Some lowered -> lowered
        | None -> applierOf env f resultShape [ valueOf env x ]
    | SymbolKeys.OpPipeLeft2, [ f; x; y ] ->
        match tryPipeIntoIntrinsic env e f [ x; y ] with
        | Some lowered -> lowered
        | None -> applierOf env f resultShape [ valueOf env x; valueOf env y ]
    | SymbolKeys.OpPipeRight2, [ x; y; f ] ->
        match tryPipeIntoIntrinsic env e f [ x; y ] with
        | Some lowered -> lowered
        | None -> applierOf env f resultShape [ valueOf env x; valueOf env y ]
    // `f >> g` / `g << f` used as a VALUE (not directly applied - applierOf inlines that case).
    // Materialise `fun x -> g (f x)`.
    | SymbolKeys.OpComposeRight, [ f; g ]
    | SymbolKeys.OpComposeLeft, [ g; f ] ->
        let argShapes, _ = calledShapes 1 resultShape
        let argId = freshOfShape "compose_arg" (List.head argShapes)
        let arg = { Expr = HL.Var argId; Shape = UnknownValue }
        let applied = applierOf env g UnknownValue [ applierOf env f UnknownValue [ arg ] ]
        let fnId = freshIdent "compose_fn"
        // The composed closure captures f's / g's free variables; box the raw-f64 ones (same
        // immutable-capture hazard as widthAtConst) so they survive the env crossing.
        { Expr = materialiseClosure env fnId [ argId ] applied.Shape applied.Expr (HL.Var fnId); Shape = resultShape }

    | SymbolKeys.OpIdentity, [ x ] -> valueOf env x
    | SymbolKeys.OpIgnore, [ x ] -> { Expr = HL.Seq((valueOf env x).Expr, unitLit); Shape = int32Shape }
    // `box x`: at our tagged representation an already-boxed/tagged value IS an obj, so the value's
    // HL expression is unchanged and only its static shape widens to obj. This mirrors the legacy
    // front-end's box (Program.fs: `{ value with Shape = UnknownValue }`) exactly.
    // A raw scalar becomes something an `obj` slot may hold - every such slot is scanned by the
    // collector (see CAPTURES): a reference to a one-field cell.
    | SymbolKeys.OpBox, [ x ] ->
        let v = valueOf env x
        { Expr = (if isRawScalarShape v.Shape then scalarCellNew v.Shape v.Expr else v.Expr); Shape = UnknownValue }
    // The inverse: of an `obj`, the scalar it carries; of anything else (FCS also uses this node
    // for casts between reference types) the same value at the type the checker gives it now.
    | SymbolKeys.OpUnbox, [ x ] ->
        let v = valueOf env x
        let isObj =
            match v.Shape with
            | UnknownValue
            | ClassValue("System.Object", _) -> true
            | _ -> false
        if isObj && isRawScalarShape resultShape then
            { Expr = cellGetWith false [ resultShape ] 0 v.Expr; Shape = resultShape }
        else { v with Shape = resultShape }
    // `Unchecked.defaultof<'T>`: the zero of the RESULT type's shape. Same table as the legacy
    // fsharpDefaultValueForShape: 0 for scalars, raw/boxed 0.0 for floats, and the tagged JS null
    // (dwJsNullLit, NOT 0) for references - because `isNull` below compares against exactly that.
    | SymbolKeys.OpDefaultOf, [] ->
        { Expr = zeroValueForShape resultShape; Shape = resultShape }
    // `isNull x`: compare against the tagged JS null, exactly as the legacy FSharpCoreIsNull does.
    | SymbolKeys.OpIsNull, [ x ] ->
        { Expr = HL.Op(ICmp(W64, Eq), [ (valueOf env x).Expr; dwJsNullLit ]); Shape = int32Shape }
    | SymbolKeys.CheckThis, [ x ] ->
        let valueId = freshIdent "initialized_this"
        let value = HL.Var valueId
        { Expr =
            HL.Let([ valueId ], (valueOf env x).Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Eq), [ value; dwJsNullLit ]),
                    throwExn InvalidOperationExceptionChain
                        (stringLit "The initialization of an object or value resulted in an object or value being accessed recursively before it was fully initialized."),
                    value))
          Shape = resultShape }
    // The typed HL node, as the legacy front-end emits it: HLToCore lowers it to the very same
    // `ICmp(W64, Eq) [value; 0]`, but the HighLang keeps saying "F# bool negation", which is what
    // --check-fsharp-condition-semantics asserts.
    | SymbolKeys.OpNot, [ x ] ->
        let v = valueOf env x
        { Expr = Ops.op(Ops.FSharpBoolUnary Ops.BoolNot, [ v.Expr ]); Shape = int32Shape }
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

    | SymbolKeys.ListIndexed, [ source ] -> lowerListIndexedValue (immediateSequenceValue env source)

    // The empty collections. F# Set and Map are cons lists here, so both are the immediate 0 -
    // exactly what the legacy front-end emits for Set.empty / Map.empty.
    | SymbolKeys.CollectionEmpty SymbolKeys.ListModule, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.SetEmpty, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.MapEmpty, [] -> { Expr = listNilValue; Shape = resultShape }
    | SymbolKeys.CollectionEmpty SymbolKeys.ArrayModule, [] ->
        { Expr = call "fsharp_array_alloc_root" [ tagInt64ForHiddenSlot (intLit 0L) ]; Shape = resultShape }
    | SymbolKeys.CollectionEmpty SymbolKeys.SeqModule, [] -> { Expr = listNilValue; Shape = resultShape }

    // `start .. end`. The result type is `seq<'T>`, which is a cons list here (see shapeOfFSharpType),
    // so the counted range is materialised straight into one - matching the legacy front-end's
    // `tryLowerIndexRangeArrayOrList` result (a list), and letting the enclosing Seq.toList of a
    // comprehension be a no-op. Built back-to-front (i from `end` downTo `start`, consing) so the
    // list reads `[start; start+1; ...; end]`; an empty range (start > end) yields nil.
    | SymbolKeys.OpRange, [ startE; endE ] ->
        let elemShape = arrayElementShape resultShape
        let startV = valueOf env startE
        let endV = valueOf env endE
        let resultId = freshIdent "range_result"
        let iId = freshIdent "range_i"
        let startId = freshIdent "range_start"
        let i = HL.Var iId
        let result = HL.Var resultId
        { Expr =
            HL.Let(
                [ startId ],
                coerceIntExpr W64 startV.Expr startV.Shape,
                HL.Let(
                    [ resultId ],
                    listNilValue,
                    HL.Let(
                        [ iId ],
                        coerceIntExpr W64 endV.Expr endV.Shape,
                        HL.Seq(
                            HL.rawBoolWhileLoop
                                (HL.Op(ICmp(W64, Ge), [ i; HL.Var startId ]))
                                (HL.Seq(
                                    HL.Set(resultId, listConsWithHeadShape i result elemShape),
                                    HL.Set(iId, HL.Op(ISub W64, [ i; intLit 1L ])))),
                            result))))
          Shape = ListValue elemShape }

    // `Seq.delay (fun () -> body)`: eager seqs, so force the thunk now by applying it to unit. The
    // applier inlines the literal lambda's body (binding its unit parameter), so no closure is built.
    | SymbolKeys.SeqDelay, [ thunk ] -> applierOf env thunk resultShape [ unit_ ]

    | SymbolKeys.OpUnaryNegation, [ x ] ->
        let v = valueOf env x
        match v.Shape with
        // The sign bit is flipped: `0.0 - x` is +0.0 for x = 0.0, and `-x` is -0.0.
        | FloatValue
        | RawFloat64Value -> numericUnaryNeg v
        | IntValue _ -> { Expr = intBinaryForShape v.Shape Ops.IntSub (intLit 0L) v.Expr; Shape = v.Shape }
        | _ -> bad "unary negation on a non-numeric shape"

    | SymbolKeys.OpCharIs p, [ x ] -> lowerResolvedFSharpCharPredicateValue p (valueOf env x)
    | SymbolKeys.OpCharCase c, [ x ] -> lowerResolvedFSharpCharCaseConversionValue c (valueOf env x)

    | SymbolKeys.OpUnaryFloatMath m, [ x ] -> lowerUnaryFloatMathValue m (valueOf env x)
    | SymbolKeys.OpBinaryFloatMath m, [ x; y ] -> lowerBinaryFloatMathValue m (valueOf env x) (valueOf env y)
    | SymbolKeys.OpSqrt, [ x ] ->
        let v = valueOf env x
        lowerUnaryFloatMathValue Ops.FloatMathSqrt v
    | SymbolKeys.OpFloor, [ x ] -> lowerUnaryFloatMathValue Ops.FloatMathFloor (valueOf env x)
    | SymbolKeys.OpCeiling, [ x ] -> lowerUnaryFloatMathValue Ops.FloatMathCeil (valueOf env x)
    | SymbolKeys.OpRound, [ x ] -> lowerMathRoundValue (valueOf env x)
    // `Math.Round(x, digits)` / `(x, mode)` / `(x, digits, mode)` on a double. The overload is the
    // one the checker resolved, told apart by its parameter types (an int digits argument and a
    // MidpointRounding constant are both small integers). As .NET's Math.Round(double, int,
    // MidpointRounding): below 1e16 in magnitude, scale by 10^digits, round by the mode, scale back.
    | SymbolKeys.OpRound, x :: more when not more.IsEmpty ->
        let parameterTypes =
            match stripWrappers e with
            | Call(_, mfv, _, _, callArgs) when callArgs.Length = args.Length -> parameterTypeNames mfv
            | _ -> args |> List.map (fun a -> typeDefinitionName a.Type)
        let digitsOf (d: FSharpExpr) =
            match stripWrappers d with
            | Const((:? int as n), _) when n >= 0 && n <= 15 -> n
            | _ -> bad "Math.Round with a digits argument that is not a constant 0..15"
        let modeOf (m: FSharpExpr) = (valueOf env m).Expr
        let digits, mode =
            match parameterTypes, more with
            | [ "System.Double"; "System.Int32" ], [ d ] -> digitsOf d, intLit 0L
            | [ "System.Double"; "System.MidpointRounding" ], [ m ] -> 0, modeOf m
            | [ "System.Double"; "System.Int32"; "System.MidpointRounding" ], [ d; m ] -> digitsOf d, modeOf m
            | _ -> bad (sprintf "Math.Round overload (%s)" (String.concat ", " parameterTypes))
        lowerMathRoundModeValue (valueOf env x) digits mode
    | SymbolKeys.OpFloatIsNaN, [ x ] -> lowerFloatIsNaNValue (valueOf env x)
    | SymbolKeys.OpFloatIsInfinity, [ x ] -> lowerFloatIsInfinityValue (valueOf env x)
    | SymbolKeys.OpTruncate, [ x ] -> lowerMathTruncateValue (valueOf env x)
    | SymbolKeys.OpAbs, [ x ] ->
        let v = valueOf env x
        if isFloatShape v.Shape then lowerUnaryFloatMathValue Ops.FloatMathAbs v else numericAbs v

    // `failwith message`: throw the message. (The legacy front-end lowers failwith to the
    // constant 0 without evaluating the message, i.e. it carries on with a wrong value; a
    // `try .. with` around it could then never fire.)
    | SymbolKeys.OpFailWith, [ message ] ->
        let messageId = freshIdent "failwith_message"
        { Expr = HL.Let([ messageId ], (valueOf env message).Expr, throwExn PlainExceptionChain (HL.Var messageId))
          Shape = resultShape }
    // `failwithf "text"` with no format arguments: the text is the message ("%%" is "%").
    | SymbolKeys.OpFailWithFormat, [ format ] ->
        let message =
            match formatLiteralOf format |> Option.bind (fun text -> formatPrintf false text []) with
            | Some text -> throwExn PlainExceptionChain text
            | None -> throwFormatted format
        { Expr = message; Shape = resultShape }
    // `printfn "text"` with no format arguments (see the Application arm for the general case).
    | SymbolKeys.OpPrintLine, [ _ ] -> unit_
    // `hash x`: STRUCTURAL, generated from the value's shape (see HASHING).
    | SymbolKeys.OpHash, [ x ] ->
        { Expr = structuralHash (shapeOfIn env (stripWrappers x).Type) (lower env x); Shape = int32Shape }
    // `LanguagePrimitives.PhysicalHash x`: object IDENTITY (see HASHING).
    | SymbolKeys.OpPhysicalHash, [ x ] -> { Expr = HL.PlainClosureCall(HL.Var(physicalHashFn ()), [ lower env x ]); Shape = int32Shape }
    // `lock obj (fun () -> body)`: compiled code is single-threaded, so this is the body.
    | SymbolKeys.OpLock, [ _; body ] -> applierOf env body resultShape [ unit_ ]
    // `invalidArg name message`: an ArgumentException whose Message is .NET's
    // "<message> (Parameter '<name>')".
    | SymbolKeys.OpInvalidArg, [ name; message ] ->
        let text =
            strConcat
                (strConcat (valueOf env message).Expr (stringLit " (Parameter '"))
                (strConcat (valueOf env name).Expr (stringLit "')"))
        let messageId = freshIdent "invalid_arg_message"
        { Expr = HL.Let([ messageId ], text, throwExn ArgumentExceptionChain (HL.Var messageId)); Shape = resultShape }
    | SymbolKeys.OpInvalidOp, [ message ] ->
        let messageId = freshIdent "invalid_operation_message"
        { Expr = HL.Let([ messageId ], (valueOf env message).Expr,
                       throwExn InvalidOperationExceptionChain (HL.Var messageId))
          Shape = resultShape }
    // `raise e`: throw the exception value.
    | SymbolKeys.OpRaise, [ exn ] -> { Expr = HL.Throw(0, [ (valueOf env exn).Expr ]); Shape = resultShape }

    // int <-> enum. An enum value IS its underlying integer.
    | SymbolKeys.OpEnumConvert, [ x ] ->
        let v = valueOf env x
        match v.Shape, resultShape with
        | (IntValue _ | CharValue | EnumValue _), EnumValue _ -> { Expr = coerceIntExpr W64 v.Expr v.Shape; Shape = resultShape }
        | EnumValue _, IntValue _ ->
            { Expr = convertIntegerRawToShape resultShape (coerceIntExpr W64 v.Expr v.Shape); Shape = resultShape }
        | _ -> bad (sprintf "enum conversion %A -> %A" v.Shape resultShape)

    // `start .. step .. finish`: a cons list, like op_Range. Empty when the step points away from
    // `finish`; otherwise built back to front from the last element reached.
    | SymbolKeys.OpRangeStep, [ startE; stepE; endE ] ->
        let elemShape = arrayElementShape resultShape
        let startId = freshIdent "range_start"
        let stepId = freshIdent "range_step"
        let endId = freshIdent "range_end"
        let countId = freshIdent "range_count"
        let iId = freshIdent "range_i"
        let resultId = freshIdent "range_result"
        let start, step, finish = HL.Var startId, HL.Var stepId, HL.Var endId
        let count, i, result = HL.Var countId, HL.Var iId, HL.Var resultId
        let cmp op a b = HL.Op(ICmp(W64, op), [ a; b ])
        let nonEmpty =
            HL.Op(
                IOr W64,
                [ rawBoolAnd (cmp Gt step (intLit 0L)) (cmp Le start finish)
                  rawBoolAnd (cmp Lt step (intLit 0L)) (cmp Ge start finish) ])
        let fill =
            HL.Let(
                [ countId ],
                HL.Op(IDiv W64, [ HL.Op(ISub W64, [ finish; start ]); step ]),
                HL.Let(
                    [ iId ],
                    HL.Op(IAdd W64, [ start; HL.Op(IMul W64, [ count; step ]) ]),
                    HL.rawBoolWhileLoop
                        (cmp Ge count (intLit 0L))
                        (HL.Seq(
                            HL.Set(resultId, listConsWithHeadShape i result elemShape),
                            HL.Seq(
                                HL.Set(iId, HL.Op(ISub W64, [ i; step ])),
                                HL.Set(countId, HL.Op(ISub W64, [ count; intLit 1L ])))))))
        let bind id (v: LoweredExpr) body = HL.Let([ id ], coerceIntExpr W64 v.Expr v.Shape, body)
        { Expr =
            bind startId (valueOf env startE)
                (bind stepId (valueOf env stepE)
                    (bind endId (valueOf env endE)
                        (HL.Let(
                            [ resultId ],
                            listNilValue,
                            HL.Seq(HL.IfRawBool(nonEmpty, HL.Seq(fill, unitLit), unitLit), result)))))
          Shape = ListValue elemShape }

    // `Array.blit source sourceIndex target targetIndex count`
    | SymbolKeys.ArrayBlit, [ source; sourceIndex; target; targetIndex; count ] ->
        { Expr =
            HL.Seq(
                lowerArrayBlitValue
                    (valueOf env source) (idx (valueOf env sourceIndex))
                    (valueOf env target) (idx (valueOf env targetIndex))
                    (idx (valueOf env count)),
                unitLit)
          Shape = int32Shape }

    // `List.sortByDescending key xs`: the stable insertion sort of sortWith, comparing keys in
    // reverse. (Reversing an ascending sort would also reverse the order of EQUAL keys.)
    | SymbolKeys.ListSortByDescending, [ key; source ] ->
        let keyOf = applierOf env key
        let compare : Applier =
            fun _ args ->
                match args with
                | [ left; right ] -> numericCompare3Way [ keyOf UnknownValue [ right ]; keyOf UnknownValue [ left ] ]
                | _ -> bad "sortByDescending comparison"
        lowerSortWith compare (valueOf env source) false

    | SymbolKeys.CollectionSortDescending m, [ source ] ->
        let compare : Applier =
            fun _ pair ->
                match pair with
                | [ left; right ] -> numericCompare3Way [ right; left ]
                | _ -> bad "sortDescending comparison"
        lowerSortWith compare (valueOf env source) (m = SymbolKeys.ArrayModule)

    // `Set.union a b`: every element of `b` added to `a` (a set is a duplicate-free cons list).
    | SymbolKeys.SetOp FSharpSetUnion, [ left; right ] ->
        let add : Applier =
            fun _ args ->
                match args with
                | [ acc; item ] -> setAddValue item acc
                | _ -> bad "Set.union step"
        let l = valueOf env left
        { lowerCollectionFoldValue add l (valueOf env right) with Shape = l.Shape }
    | SymbolKeys.OpReraise, _ -> { Expr = rethrowCurrent env e; Shape = resultShape }

    // `ref v`: FSharpRef<'T> is the record `{ mutable contents: 'T }`, built here exactly as
    // NewRecord would build it, so `.Value` / `.contents` / `!` / `:=` are its field accesses.
    | SymbolKeys.OpRef, [ x ] ->
        let v = valueOf env x
        let initId = freshIdent "ref_init"
        { Expr = HL.Let([ initId ], v.Expr, cellNew "__FSharpRef" [ v.Shape ] [ HL.Var initId ]); Shape = resultShape }
    | SymbolKeys.OpDeref, [ cell ] -> { Expr = cellGet [ resultShape ] 0 (lower env cell); Shape = resultShape }
    | SymbolKeys.OpRefAssign, [ cell; value ] ->
        let v = valueOf env value
        let valueId = freshIdent "ref_value"
        { Expr = HL.Let([ valueId ], v.Expr, HL.Seq(cellSet [ v.Shape ] 0 (lower env cell) (HL.Var valueId), unitLit))
          Shape = int32Shape }

    // `lazy e`: a three-slot cell [forced flag; value; thunk]. The first force runs the thunk
    // and stores its result, every later one reads the slot - so the body runs AT MOST ONCE,
    // which is what Lazy<'T> means and what `let coreOff = lazy (findTable "CORE")` relies on.
    | SymbolKeys.LazyCreate, [ thunk ] ->
        let valueShape =
            match resultShape with
            | LazyValue inner -> inner
            | other -> bad (sprintf "lazy whose type has shape %A" other)
        let thunkId = freshIdent "lazy_thunk"
        { Expr =
            HL.Let(
                [ thunkId ],
                lower env thunk,
                cellNew
                    "__FSharpLazy"
                    (lazyCellShapes valueShape)
                    [ intLit 0L; zeroValueForShape valueShape; HL.Var thunkId ])
          Shape = resultShape }
    // `cell.Force()` is an extension member: the receiver is the first argument, then unit.
    | SymbolKeys.LazyForce, _ ->
        match Option.toList objOpt @ args |> List.filter (isUnitExpr >> not) with
        | [ cell ] -> lowerLazyForce (valueOf env cell)
        | _ -> bad "Lazy.Force"

    | SymbolKeys.CollectionInit m, [ length; f ] ->
        let elem = arrayElementShape resultShape
        let array = lowerArrayInitValue (applierOf env f) elem (valueOf env length)
        match m with
        | SymbolKeys.ArrayModule -> { array with Shape = resultShape }
        | _ -> { Expr = lowerArrayToListValue array; Shape = resultShape }

    | SymbolKeys.OpGenericMax, [ a; b ] -> numericMinMax (ICmp(W64, Gt)) 2L [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpGenericMin, [ a; b ] -> numericMinMax (ICmp(W64, Lt)) 0L [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpGenericCompare, [ a; b ] -> numericCompare3Way [ valueOf env a; valueOf env b ]
    | SymbolKeys.OpToString, [ x ] ->
        let v = valueOf env x
        let isBool =
            let ty = (stripWrappers x).Type.StripAbbreviations()
            ty.HasTypeDefinition && (try ty.TypeDefinition.FullName = "System.Boolean" with _ -> false)
        match v.Shape with
        | StringValue -> v
        // A bool is a raw 0/1 int here; `string true` is "True" in .NET.
        | _ when isBool -> { Expr = HL.IfRawBool(rawNonZero v.Expr, stringLit "True", stringLit "False"); Shape = StringValue }
        | _ ->
            match tryFSharpStringOfValue v with
            | Some expr -> { Expr = expr; Shape = StringValue }
            | None -> bad "string conversion"

    | SymbolKeys.OpDefaultArg, [ opt; fallback ] -> lowerOptionDefaultValue (valueOf env fallback) (valueOf env opt)

    // --- LanguagePrimitives.IntrinsicFunctions ------------------------------------------------
    | SymbolKeys.GetArray, [ array; index ] ->
        let a = valueOf env array
        { Expr = withArrayBoundsCheck a.Shape a.Expr (idx (valueOf env index)) [] (arrayGetForShape a.Shape)
          Shape = arrayElementShape a.Shape }
    | SymbolKeys.SetArray, [ array; index; value ] ->
        let a = valueOf env array
        let v = valueOf env value
        let valueId = freshIdent "bounds_value"
        let checked =
            match a.Shape with
            | ArrayValue _ ->
                withArrayBoundsCheck a.Shape a.Expr (idx (valueOf env index)) [ valueId, v.Expr ] (fun arr i ->
                    arraySetForShape a.Shape arr i { v with Expr = HL.Var valueId })
            | _ -> arraySetForShape a.Shape a.Expr (idx (valueOf env index)) v
        { Expr = HL.Seq(checked, unitLit)
          Shape = int32Shape }
    | SymbolKeys.GetString, [ str; index ] ->
        let s = valueOf env str
        { Expr = stringCharChecked s.Expr (idx (valueOf env index)); Shape = CharValue }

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
    // Building a Set from a sequence adds its elements one by one (see SETS AND MAPS).
    | SymbolKeys.CreateSet, [ source ]
    | SymbolKeys.SetOp FSharpSetOfList, [ source ]
    | SymbolKeys.SetOfSeq, [ source ] -> setOfSequence resultShape (immediateSequenceValue env source)
    // `Set.toList s` / `Set.toSeq s`: the sorted list.
    | SymbolKeys.SetToList, [ source ] -> { treeToList (valueOf env source) with Shape = resultShape }
    | SymbolKeys.SetToArray, [ source ] ->
        match tryLowerSeqToArrayConversionValue (valueOf env source) with
        | Some expr -> { Expr = expr; Shape = resultShape }
        | None -> bad "Set.toArray"
    | SymbolKeys.SetCount, [ source ] -> { Expr = lowerLengthValue (valueOf env source); Shape = int32Shape }
    | SymbolKeys.SetIsEmpty, [ source ] -> { Expr = lowerIsEmptyValue (valueOf env source); Shape = int32Shape }
    | SymbolKeys.SetSingleton, [ item ] ->
        let v = valueOf env item
        setAddValue v { Expr = listNilValue; Shape = resultShape }
    // The smallest element is the head of the sorted list, the largest the last.
    | SymbolKeys.SetMinElement, [ source ] ->
        match tryLowerCollectionHeadValue (treeToList (valueOf env source)) with
        | Some lowered -> lowered
        | None -> bad "Set.minElement"
    | SymbolKeys.SetMaxElement, [ source ] ->
        match tryLowerCollectionTryLastValue (treeToList (valueOf env source)) with
        | Some last -> { Expr = aggregateSlotLoadExprForShape resultShape (lowerOptionGetValue last.Expr); Shape = resultShape }
        | None -> bad "Set.maxElement"
    | SymbolKeys.SetRemove, [ item; source ] ->
        { setRemoveValue (valueOf env item) (valueOf env source) with Shape = resultShape }
    | SymbolKeys.SetFilter, [ f; source ] ->
        setOfSequence resultShape (lowerListFilterValue (applierOf env f) (treeToList (valueOf env source)) false)
    | SymbolKeys.SetMap, [ f; source ] ->
        let apply = applierOf env f
        let elemShape = arrayElementShape resultShape
        let add : Applier =
            fun _ args ->
                match args with
                | [ acc; item ] -> setAddValue (apply elemShape [ item ]) acc
                | _ -> bad "Set.map step"
        { lowerCollectionFoldValue add { Expr = listNilValue; Shape = resultShape } (valueOf env source) with Shape = resultShape }
    | SymbolKeys.SetFold, [ f; state; source ] ->
        lowerCollectionFoldValue (applierOf env f) (valueOf env state) (valueOf env source)
    | SymbolKeys.SetIter, [ f; source ] -> lowerCollectionIterValue (applierOf env f) (valueOf env source)
    // `Set.difference a b` / `Set.intersect a b`: the elements of `a` that are not / are in `b`
    // (a filter keeps the order). `Set.isSubset a b`: every element of `a` is in `b`.
    | (SymbolKeys.SetDifference | SymbolKeys.SetIntersect | SymbolKeys.SetIsSubset), [ left; right ] ->
        let r = valueOf env right
        let rightId = freshIdent "set_other"
        let inRight (x: LoweredExpr) = setContainsValue x { r with Expr = HL.Var rightId }
        let test : Applier =
            fun _ args ->
                match args with
                | [ x ] when op = SymbolKeys.SetDifference ->
                    { Expr = Ops.op(Ops.FSharpBoolUnary Ops.BoolNot, [ (inRight x).Expr ]); Shape = int32Shape }
                | [ x ] -> inRight x
                | _ -> bad "set operation step"
        let l = treeToList (valueOf env left)
        let lowered =
            if op = SymbolKeys.SetIsSubset then lowerListPredicateFoldValue test l false
            else setOfSequence resultShape (lowerListFilterValue test l false)
        { lowered with Expr = HL.Let([ rightId ], r.Expr, lowered.Expr) }
    | SymbolKeys.SetOp FSharpSetContains, [ item; source ] -> setContainsValue (valueOf env item) (valueOf env source)
    | SymbolKeys.SetOp FSharpSetAdd, [ item; source ] -> setAddValue (valueOf env item) (valueOf env source)
    | SymbolKeys.SetOp FSharpSetExists, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (treeToList (valueOf env source)) true
    | SymbolKeys.SetOp FSharpSetForall, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (treeToList (valueOf env source)) false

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
    // Option.forall / exists / iter / filter / count: one test of the case, the function applied to
    // the payload.
    | (SymbolKeys.OptionForAll | SymbolKeys.OptionExists | SymbolKeys.OptionIter | SymbolKeys.OptionFilter | SymbolKeys.OptionCount), _ ->
        let f, x =
            match args with
            | [ x ] -> None, x
            | [ f; x ] -> Some f, x
            | _ -> bad "Option operation"
        let opt = valueOf env x
        let elemShape =
            match opt.Shape with
            | OptionValue elemShape -> elemShape
            | other -> bad (sprintf "Option operation over a value of shape %A" other)
        let optId = freshIdent "option_op"
        let o = HL.Var optId
        let payload = { Expr = optionPayload elemShape o; Shape = elemShape }
        let applied (expected: ValueShape) = (applierOf env f.Value) expected [ payload ]
        let body =
            match op with
            | SymbolKeys.OptionForAll -> HL.IfRawBool(privateOptionSomeTest o, (applied int32Shape).Expr, intLit 1L)
            | SymbolKeys.OptionExists -> HL.IfRawBool(privateOptionSomeTest o, (applied int32Shape).Expr, intLit 0L)
            | SymbolKeys.OptionIter -> HL.IfRawBool(privateOptionSomeTest o, HL.Seq((applied int32Shape).Expr, unitLit), unitLit)
            | SymbolKeys.OptionCount -> HL.IfRawBool(privateOptionSomeTest o, intLit 1L, intLit 0L)
            | _ -> HL.IfRawBool(privateOptionSomeTest o, HL.IfRawBool((applied int32Shape).Expr, o, lowerOptionNone ()), lowerOptionNone ())
        { Expr = HL.Let([ optId ], opt.Expr, body)
          Shape = (match op with SymbolKeys.OptionFilter -> opt.Shape | _ -> int32Shape) }
    // `String.replicate n s`: a negative count throws, as in .NET.
    | SymbolKeys.StringReplicate, [ count; text ] ->
        let n, t = valueOf env count, valueOf env text
        let nId, tId, accId, iId = freshIdent "replicate_n", freshIdent "replicate_s", freshIdent "replicate_acc", freshIdent "replicate_i"
        let nv, i = HL.Var nId, HL.Var iId
        { Expr =
            HL.Let(
                [ nId ], coerceIntExpr W64 n.Expr n.Shape,
                HL.Let(
                    [ tId ], t.Expr,
                    HL.IfRawBool(
                        rawLt nv (intLit 0L),
                        throwExn ArgumentChain (stringLit "The input must be non-negative. (Parameter 'count')"),
                        // The copies go onto a builder, joined once: linear in the result.
                        HL.Let(
                            [ accId ], fsharpResizeArrayNew (),
                            HL.Let(
                                [ iId ], intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (rawLt i nv)
                                        (HL.Seq(
                                            fsharpResizeArrayPush (HL.Var accId) (HL.Var tId),
                                            HL.Set(iId, rawAdd i (intLit 1L)))),
                                    call "fsharp_string_builder_to_string" [ HL.Var accId ]))))))
          Shape = StringValue }
    // A comparer is only ever an argument of a collection constructor (see lowerNewObject).
    | SymbolKeys.HashIdentityReference, _ -> { Expr = intLit 0L; Shape = UnknownValue }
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
    | SymbolKeys.MapOp FSharpMapTryFind, [ key; source ] -> mapTryFindValue (valueOf env key) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapFind, [ key; source ] -> mapFindValue (valueOf env key) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapContainsKey, [ key; source ] ->
        { Expr = rawNonZero (mapFindNode (valueOf env key) (valueOf env source)); Shape = int32Shape }
    | SymbolKeys.MapOp FSharpMapAdd, [ key; value; source ] ->
        mapAddValue (valueOf env key) (valueOf env value) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapRemove, [ key; source ] -> mapRemoveValue (valueOf env key) (valueOf env source)
    | SymbolKeys.MapOp FSharpMapIsEmpty, [ source ] ->
        { Expr = lowerIsEmptyValue (valueOf env source); Shape = int32Shape }
    // A Map is a balanced tree (see SETS AND MAPS).
    | SymbolKeys.MapOp FSharpMapOfList, [ source ]
    | SymbolKeys.MapOfSeq, [ source ] -> mapOfSequence resultShape (immediateSequenceValue env source)
    | SymbolKeys.MapCount, [ source ] -> { Expr = lowerLengthValue (valueOf env source); Shape = int32Shape }
    | SymbolKeys.MapToList, [ source ] -> { mapAsEntryList (valueOf env source) with Shape = resultShape }
    | SymbolKeys.MapToArray, [ source ] ->
        match tryLowerSeqToArrayConversionValue (mapAsEntryList (valueOf env source)) with
        | Some expr -> { Expr = expr; Shape = resultShape }
        | None -> bad "Map.toArray"
    // The function argument of these takes the key and the value as two (curried) arguments.
    | (SymbolKeys.MapIter | SymbolKeys.MapFilter | SymbolKeys.MapExists | SymbolKeys.MapForAll), [ f; source ] ->
        let apply = applierOf env f
        let onEntry : Applier =
            fun expected args ->
                match args with
                | [ entry ] ->
                    let key, value = mapEntryParts entry
                    apply expected [ key; value ]
                | _ -> bad "map operation step"
        let entries = mapAsEntryList (valueOf env source)
        match op with
        | SymbolKeys.MapIter -> lowerCollectionIterValue onEntry entries
        | SymbolKeys.MapFilter -> mapOfEntryList resultShape (lowerListFilterValue onEntry entries false)
        | SymbolKeys.MapExists -> lowerListPredicateFoldValue onEntry entries true
        | _ -> lowerListPredicateFoldValue onEntry entries false
    | SymbolKeys.KeyValuePattern, [ entry ] -> { valueOf env entry with Shape = resultShape }
    | SymbolKeys.MapOp FSharpMapToSeq, [ source ] -> { mapAsEntryList (valueOf env source) with Shape = resultShape }
    | SymbolKeys.MapOp FSharpMapMap, [ f; source ] ->
        let apply = applierOf env f
        let resultValueShape = snd (mapShapesOf resultShape)
        let add : Applier =
            fun _ args ->
                match args with
                | [ acc; entry ] ->
                    let key, value = mapEntryParts entry
                    mapAddValue key (apply resultValueShape [ key; value ]) acc
                | _ -> bad "Map.map step"
        { lowerCollectionFoldValue add { Expr = listNilValue; Shape = resultShape } (mapAsEntryList (valueOf env source)) with Shape = resultShape }
    | SymbolKeys.MapOp FSharpMapFold, [ f; state; source ] ->
        lowerMapFoldValue (applierOf env f) (valueOf env state) (mapAsEntryList (valueOf env source))
    | SymbolKeys.MapOp FSharpMapChange, [ key; f; source ] ->
        lowerMapChangeApplier env (valueOf env key) f (valueOf env source)

    // --- string module ------------------------------------------------------------------------
    | SymbolKeys.StringModuleOp FSharpStringConcat, [ sep; source ] ->
        match tryLowerStringConcatValue (valueOf env sep) (immediateSequenceValue env source) with
        | Some lowered -> lowered
        | None -> bad "String.concat"
    // `String.map f s`: each unit mapped, the results joined (a builder: linear in the length).
    | SymbolKeys.StringMap, [ f; source ] ->
        let src = valueOf env source
        let apply = applierOf env f
        let sId, partsId, iId, lenId = freshIdent "strmap_s", freshIdent "strmap_parts", freshIdent "strmap_i", freshIdent "strmap_len"
        let sv, i = HL.Var sId, HL.Var iId
        let mapped = apply CharValue [ { Expr = lowerStringCharCodeAtValue sv i; Shape = CharValue } ]
        { Expr =
            HL.Let(
                [ sId ], src.Expr,
                HL.Let(
                    [ partsId ], fsharpResizeArrayNew (),
                    HL.Let(
                        [ lenId ], fsharpStringLengthValue sv,
                        HL.Let(
                            [ iId ], intLit 0L,
                            HL.Seq(
                                HL.rawBoolWhileLoop
                                    (rawLt i (HL.Var lenId))
                                    (HL.Seq(
                                        fsharpResizeArrayPush
                                            (HL.Var partsId)
                                            (strFromCharCode (dwTaggedInt (coerceIntExpr W64 mapped.Expr mapped.Shape))),
                                        HL.Set(iId, rawAdd i (intLit 1L)))),
                                call "fsharp_string_builder_to_string" [ HL.Var partsId ])))))
          Shape = StringValue }
    | SymbolKeys.StringModuleOp FSharpStringFilter, [ f; source ] ->
        lowerStringFilterValue (applierOf env f) (valueOf env source)

    // --- collection modules -------------------------------------------------------------------
    | SymbolKeys.CollectionToList _, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.ListModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.ListModule, [ source ] ->
        match tryLowerSeqToListConversionValue (immediateSequenceValue env source) with
        | Some lowered -> lowered
        | None -> bad "toList"
    | SymbolKeys.CollectionToArray _, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.ArrayModule, [ source ]
    | SymbolKeys.CollectionOfList SymbolKeys.ArrayModule, [ source ] ->
        match tryLowerSeqToArrayConversionValue (immediateSequenceValue env source) with
        | Some expr -> { Expr = expr; Shape = resultShape }
        | None -> bad "toArray"
    // Seq.ofList / Seq.ofArray / Seq.ofSeq: a seq IS a cons list here, so materialise the source
    // into one (identity when it already is a list, array-walk when it is array-backed).
    | SymbolKeys.CollectionOfList SymbolKeys.SeqModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.SeqModule, [ source ]
    | SymbolKeys.CollectionOfSeq SymbolKeys.SeqModule, [ source ] ->
        match tryLowerSeqToListConversionValue (immediateSequenceValue env source) with
        | Some lowered -> lowered
        | None -> bad "Seq.ofX"
    // List.ofList / Array.ofArray: genuine no-ops.
    | SymbolKeys.CollectionOfList SymbolKeys.ListModule, [ source ]
    | SymbolKeys.CollectionOfArray SymbolKeys.ArrayModule, [ source ] -> valueOf env source

    | SymbolKeys.ListItem, [ index; source ] ->
        let src = valueOf env source
        { Expr = lowerListItemValue (arrayElementShape src.Shape) src.Expr (idx (valueOf env index)); Shape = arrayElementShape src.Shape }
    | SymbolKeys.ListTryItem, [ index; source ] -> lowerListTryItemValue (idx (valueOf env index)) (valueOf env source)
    | SymbolKeys.ListTail, [ source ] ->
        let src = valueOf env source
        { Expr = listNonEmptyOrThrow EmptyListModuleFunction src.Expr listTailUnchecked; Shape = src.Shape }
    | SymbolKeys.ListSingleton, [ item ] ->
        let v = valueOf env item
        { Expr = listConsWithHeadShape v.Expr listNilValue v.Shape; Shape = ListValue v.Shape }
    | SymbolKeys.ArrayZeroCreate, [ length ] ->
        let elem = arrayElementShape resultShape
        lowerArrayCreateValue elem (valueOf env length) { Expr = intLit 0L; Shape = elem }
    // `Array.sub source start count`: the slice [start .. start + count - 1].
    | SymbolKeys.ArraySub, [ source; start; count ] ->
        let src = valueOf env source
        let sourceId = freshIdent "array_sub_source"
        let startId = freshIdent "array_sub_start"
        let s = HL.Var startId
        let sliced =
            lowerArraySliceValue
                { src with Expr = HL.Var sourceId }
                s
                (HL.Op(ISub W64, [ HL.Op(IAdd W64, [ s; idx (valueOf env count) ]); intLit 1L ]))
        { sliced with
            Expr = HL.Let([ sourceId ], src.Expr, HL.Let([ startId ], idx (valueOf env start), sliced.Expr)) }
    | SymbolKeys.ArrayCreate, [ length; value ] ->
        lowerArrayCreateValue (arrayElementShape resultShape) (valueOf env length) (valueOf env value)

    | SymbolKeys.CollectionConcat _, [ source ] ->
        let src = immediateSequenceValue env source
        match resultShape with
        | ArrayValue _ ->
            match tryLowerArrayConcatValue src with
            | Some lowered -> lowered
            | None -> bad "Array.concat"
        | _ -> lowerListConcatValue src

    // `List.truncate n xs` / `Array.truncate n a`: at most n elements; never throws.
    | SymbolKeys.CollectionTruncate SymbolKeys.ArrayModule, [ count; source ] ->
        lowerArrayTruncateValue (valueOf env count) (valueOf env source)
    | SymbolKeys.CollectionTruncate SymbolKeys.ListModule, [ count; source ] ->
        let src = valueOf env source
        let sourceId = freshIdent "list_truncate_source"
        let countId = freshIdent "list_truncate_count"
        let lenId = freshIdent "list_truncate_len"
        let srcVar = { src with Expr = HL.Var sourceId }
        let taken = lowerListTakeValue { Expr = HL.Var countId; Shape = int32Shape } srcVar
        { taken with
            Expr =
                HL.Let(
                    [ sourceId ],
                    src.Expr,
                    HL.Let(
                        [ countId ],
                        idx (valueOf env count),
                        HL.Let(
                            [ lenId ],
                            lowerLengthValue srcVar,
                            HL.Seq(
                                HL.IfRawBool(
                                    HL.Op(ICmp(W64, Gt), [ HL.Var countId; HL.Var lenId ]),
                                    HL.Set(countId, HL.Var lenId),
                                    HL.IfRawBool(HL.Op(ICmp(W64, Lt), [ HL.Var countId; intLit 0L ]), HL.Set(countId, intLit 0L), unitLit)),
                                taken.Expr)))) }
    | SymbolKeys.ListPartition, [ predicate; source ] ->
        { lowerListPartitionValue (applierOf env predicate) (valueOf env source) with Shape = resultShape }
    | SymbolKeys.ArrayCopy, [ source ] -> { Expr = lowerArrayCopyValue (valueOf env source); Shape = resultShape }
    // A seq is a cons list here: Array.toSeq materialises one.
    | SymbolKeys.ArrayToSeq, [ source ] ->
        match tryLowerSeqToListConversionValue (valueOf env source) with
        | Some lowered -> { lowered with Shape = resultShape }
        | None -> bad "Array.toSeq"
    // `Seq.cast<'T> xs` where the elements already are 'T values: the same list.
    | SymbolKeys.SeqCast, [ source ] ->
        let src = valueOf env source
        if arrayElementShape src.Shape = arrayElementShape resultShape then { src with Shape = resultShape }
        else bad (sprintf "Seq.cast from %A to %A (a representation change)" src.Shape resultShape)
    | SymbolKeys.Array2DCreate, [ rows; cols; value ] ->
        lowerArray2DCreateValue (match resultShape with Array2DValue elem -> elem | _ -> UnknownValue) (valueOf env rows) (valueOf env cols) (valueOf env value)
    | SymbolKeys.GetArray2D, [ array; row; col ] ->
        let a = valueOf env array
        let elem = match a.Shape with Array2DValue elem -> elem | _ -> UnknownValue
        let arrayId = freshIdent "array2d_get"
        { Expr = HL.Let([ arrayId ], a.Expr, lowerArray2DGet elem (HL.Var arrayId) (valueOf env row) (valueOf env col)); Shape = elem }
    | SymbolKeys.SetArray2D, [ array; row; col; value ] ->
        let a = valueOf env array
        let elem = match a.Shape with Array2DValue elem -> elem | _ -> UnknownValue
        let arrayId = freshIdent "array2d_set"
        { Expr = HL.Let([ arrayId ], a.Expr, HL.Seq(lowerArray2DSet elem (HL.Var arrayId) (valueOf env row) (valueOf env col) (valueOf env value), unitLit))
          Shape = int32Shape }
    // Array2D: [cols; data] (lowerArray2DCreateValue). Length2 is the column count, Length1 the
    // data length divided by it.
    | SymbolKeys.Array2DLength dimension, [ array ] ->
        let a = valueOf env array
        let elem = match a.Shape with Array2DValue elem -> elem | _ -> UnknownValue
        let arrayId = freshIdent "array2d_len"
        let arr = HL.Var arrayId
        let cols = fsharpPackedFieldGetSmi arr 0L
        let body =
            if dimension = 2 then cols
            else
                let colsId = freshIdent "array2d_cols"
                HL.Let(
                    [ colsId ],
                    cols,
                    HL.IfRawBool(
                        rawEq (HL.Var colsId) (intLit 0L),
                        intLit 0L,
                        HL.Op(IDiv W64, [ arrayLengthForShape (ArrayValue elem) (array2DDataExpr elem arr); HL.Var colsId ])))
        { Expr = HL.Let([ arrayId ], a.Expr, body); Shape = int32Shape }
    // `dict pairs`: a Dictionary filled from the (key, value) pairs, later keys replacing earlier.
    | SymbolKeys.CreateDictionary, [ pairs ] ->
        match resultShape, tryLowerSeqToListConversionValue (immediateSequenceValue env pairs) with
        | DictionaryValue(keyShape, valueShape), Some list ->
            let pairShape = TupleValue [ keyShape; valueShape ]
            let dictId = freshIdent "dict_result"
            let curId = freshIdent "dict_cur"
            let pairId = freshIdent "dict_pair"
            let cur = HL.Var curId
            let pair = HL.Var pairId
            let store =
                hashSet keyShape valueShape (HL.Var dictId) (tupleSlotValue keyShape pair 0) (tupleSlotValue valueShape pair 1)
            let loop =
                HL.rawBoolWhileLoop
                    (listIsConsRaw cur)
                    (HL.Let(
                        [ pairId ],
                        listHeadValueForShape pairShape cur,
                        HL.Seq(store, HL.Set(curId, listTailUnchecked cur))))
            { Expr = HL.Let([ dictId ], hashTableNew (), HL.Let([ curId ], list.Expr, HL.Seq(loop, HL.Var dictId))); Shape = resultShape }
        | _ -> bad "dict"

    | SymbolKeys.CollectionOp(_, collOp), _ -> lowerCollectionOp env e collOp resultShape args

    | _ -> bad "no lowering"

/// Force a `lazy` cell (see LazyCreate): run the thunk on the first force, read the slot after.
and private lowerLazyForce (cell: LoweredExpr) : LoweredExpr =
    let valueShape =
        match cell.Shape with
        | LazyValue inner -> inner
        | other -> failwithf "typed-lower: forcing a value of shape %A, not a lazy" other
    let shapes = lazyCellShapes valueShape
    let cellId = freshIdent "lazy_cell"
    // What the thunk returns.
    let valueId = freshOfShape "lazy_value" valueShape
    let c = HL.Var cellId
    { Expr =
        HL.Let(
            [ cellId ],
            cell.Expr,
            HL.IfRawBool(
                HL.Op(ICmp(W64, Ne), [ cellGet shapes 0 c; intLit 0L ]),
                cellGet shapes 1 c,
                HL.Let(
                    [ valueId ],
                    HL.PlainClosureCall(cellGet shapes 2 c, [ unitLit ]),
                    HL.Seq(
                        cellSet shapes 1 c (HL.Var valueId),
                        HL.Seq(cellSet shapes 0 c (intLit 1L), HL.Var valueId)))))
      Shape = valueShape }

/// Throw the exception bound by the innermost enclosing `with` handler again.
and private rethrowCurrent env (e: FSharpExpr) : HL.Expr =
    match env.Handlers with
    | exnId :: _ -> HL.Throw(0, [ HL.Var exnId ])
    | [] -> unsupported "rethrow outside a `with` handler" e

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
    | FSharpCollectionLength, [ source ] -> { Expr = lowerLengthValue (immediateSequenceValue env source); Shape = int32Shape }
    | FSharpCollectionIsEmpty, [ source ] -> { Expr = lowerIsEmptyValue (immediateSequenceValue env source); Shape = int32Shape }
    | FSharpCollectionHead, [ source ] -> expect (tryLowerCollectionHeadValue (immediateSequenceValue env source)) "head"
    | FSharpCollectionTryHead, [ source ] -> expect (tryLowerCollectionTryHeadValue (immediateSequenceValue env source)) "tryHead"
    | FSharpCollectionTryLast, [ source ] -> expect (tryLowerCollectionTryLastValue (immediateSequenceValue env source)) "tryLast"
    | FSharpCollectionRev, [ source ] -> expect (tryLowerCollectionRevValue (immediateSequenceValue env source)) "rev"
    | FSharpCollectionDistinct, [ source ] -> expect (tryLowerCollectionDistinctValue (immediateSequenceValue env source)) "distinct"
    | FSharpCollectionContains, [ item; source ] ->
        // List.contains, Array.contains and Seq.contains: the emitter dispatches on the source.
        expect (tryLowerCollectionContainsValue false false (valueOf env item) (immediateSequenceValue env source)) "contains"
    | FSharpCollectionAppend, [ left; right ] ->
        let l = immediateSequenceValue env left
        let r = immediateSequenceValue env right
        if wantsArray then expect (tryLowerArrayAppendValue l r) "Array.append" else lowerListAppendValues l r
    | FSharpCollectionSum, [ source ] -> expect (tryLowerCollectionSumValue (immediateSequenceValue env source)) "sum"
    | FSharpCollectionMax, [ source ] ->
        expect (tryLowerCollectionMinMaxValue (ICmp(W64, Gt)) 2L (immediateSequenceValue env source)) "max"
    | FSharpCollectionMin, [ source ] ->
        expect (tryLowerCollectionMinMaxValue (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) (immediateSequenceValue env source)) "min"
    | FSharpCollectionTake, [ count; source ] ->
        let c = valueOf env count
        let src = immediateSequenceValue env source
        if wantsArray then expect (tryLowerArrayTruncateValue c src) "truncate" else expect (tryLowerListTakeValue c src) "take"
    | FSharpCollectionSkip, [ count; source ] ->
        expect (tryLowerListSkipValue (valueOf env count) (immediateSequenceValue env source)) "skip"
    // `sort` is F#'s structural order - signed / unsigned as the element type says, strings
    // ordinal, records field by field (see STRUCTURAL EQUALITY AND COMPARISON) - through the
    // same stable insertion sort `sortWith` uses.
    | FSharpCollectionSort, [ source ] ->
        let compare : Applier = fun _ pair -> numericCompare3Way pair
        lowerSortWith compare (immediateSequenceValue env source) wantsArray

    // --- higher-order: the function argument arrives as an Applier ---------------------------
    | FSharpCollectionMap, [ f; source ] ->
        let src = immediateSequenceValue env source
        if wantsArray then lowerArrayMapValueWithResultShape (applierOf env f) resultElem src
        else lowerListMapValueWithResultShape (applierOf env f) resultElem src
    | FSharpCollectionMapi, [ f; source ] ->
        let src = immediateSequenceValue env source
        if wantsArray then lowerArrayMapiValueWithResultShape (applierOf env f) resultElem src
        else lowerListMapiValueWithResultShape (applierOf env f) resultElem src
    | FSharpCollectionMap2, [ f; left; right ] ->
        lowerListMap2Value (applierOf env f) (immediateSequenceValue env left) (immediateSequenceValue env right)
    | FSharpCollectionFilter, [ f; source ] ->
        let src = immediateSequenceValue env source
        if wantsArray then lowerArrayFilterValue (applierOf env f) src
        else lowerListFilterValue (applierOf env f) src false
    | FSharpCollectionChoose, [ f; source ] ->
        let src = immediateSequenceValue env source
        if wantsArray then lowerArrayFilterToListValue (applierOf env f) src true
        else lowerListFilterValue (applierOf env f) src true
    | FSharpCollectionFold, [ f; state; source ] ->
        // The tuple-accumulator fold (local-qualified-max-fold) used to REFUSE here: it produced
        // 3026903 instead of 10304. The fold was never the problem - the folder `Local.max` is
        // inferred GENERIC, and a generic body's shapes are UnknownValue, whose GC-root bit is
        // set, so the tuple it rebuilds was allocated with an all-roots mask over raw ints.
        // Monomorphisation (see the note on Env) fixes it at the root, so the guard is gone.
        lowerCollectionFoldValue (applierOf env f) (valueOf env state) (immediateSequenceValue env source)
    | FSharpCollectionIter, [ f; source ] -> lowerCollectionIterValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionIteri, [ f; source ] -> lowerCollectionIteriValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionExists, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (immediateSequenceValue env source) true
    | FSharpCollectionForall, [ f; source ] -> lowerListPredicateFoldValue (applierOf env f) (immediateSequenceValue env source) false
    | FSharpCollectionCollect, [ f; source ] -> lowerListCollectValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionCountBy, [ f; source ] -> lowerListCountByValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionSortBy, [ f; source ] ->
        let keyOf = applierOf env f
        let compare : Applier =
            fun _ pair ->
                match pair with
                | [ left; right ] -> numericCompare3Way [ keyOf UnknownValue [ left ]; keyOf UnknownValue [ right ] ]
                | _ -> bad "sortBy comparison"
        lowerSortWith compare (immediateSequenceValue env source) wantsArray
    | FSharpCollectionSortWith, [ f; source ] -> lowerCollectionSortWithApplier env f (immediateSequenceValue env source) wantsArray
    | FSharpCollectionFind, [ f; source ] -> lowerListFindValue (applierOf env f) (immediateSequenceValue env source) false
    | FSharpCollectionTryFind, [ f; source ] -> lowerListFindValue (applierOf env f) (immediateSequenceValue env source) true
    | FSharpCollectionTryFindBack, [ f; source ] -> lowerListTryFindBackValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionTryFindIndex, [ f; source ] -> lowerListTryFindIndexValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionTryPick, [ f; source ] -> lowerListTryPickValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionSkipWhile, [ f; source ] -> lowerListSkipWhileValue (applierOf env f) (immediateSequenceValue env source)
    | FSharpCollectionSumBy, [ f; source ] ->
        let src = immediateSequenceValue env source
        match src.Shape with
        | ListValue _ -> lowerListSumByValue (applierOf env f) src
        | _ -> lowerIndexedCollectionSumByValue (applierOf env f) src
    | FSharpCollectionMinBy, [ f; source ] ->
        let src = immediateSequenceValue env source
        match src.Shape with
        | ListValue _ -> lowerListMinMaxByValue (applierOf env f) (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) src
        | _ -> lowerIndexedCollectionMinMaxByValue (applierOf env f) (ICmp(W64, Lt)) (floatCompareCodeForIntCmp (ICmp(W64, Lt))) src
    | FSharpCollectionMaxBy, [ f; source ] ->
        let src = immediateSequenceValue env source
        match src.Shape with
        | ListValue _ -> lowerListMinMaxByValue (applierOf env f) (ICmp(W64, Gt)) 2L src
        | _ -> lowerIndexedCollectionMinMaxByValue (applierOf env f) (ICmp(W64, Gt)) 2L src

    | _ -> bad "no lowering"

// ---------------------------------------------------------------------------
// INSTANCE MEMBERS on .NET / BCL objects (Dictionary, ResizeArray, HashSet, Stack,
// StringBuilder, F# Map instance members, and the System.String methods). Dispatch is by the
// checker-resolved (method compiled name, receiver ValueShape) - the receiver's static type IS
// its resolved identity, so this is the same symbol discipline as the intrinsic table above and
// mirrors the legacy front-end's `tryTypedFSharpInstanceMemberSemantic`. Every arm hands off to a
// SHARED LayoutIntrinsics emitter; there are no bodies here, only argument marshalling.
// ---------------------------------------------------------------------------

and private lowerCollectionSortWithApplier env (compareExpr: FSharpExpr) (source: LoweredExpr) (returnArray: bool) : LoweredExpr =
    lowerSortWith (applierOf env compareExpr) source returnArray

and private lowerSortWith (apply: Applier) (source: LoweredExpr) (returnArray: bool) : LoweredExpr =
    // A direct port of the legacy `lowerCollectionSortWithArrayValue`: an insertion sort whose
    // comparison is the (2-argument) comparer inlined at each step through the Applier. Every
    // primitive it uses is a shared, env-free LayoutIntrinsics emitter.
    let arrayId = freshIdent "sortwith_array"
    let lenId = freshIdent "sortwith_len"
    let iId = freshIdent "sortwith_i"
    let jId = freshIdent "sortwith_j"
    let scanningId = freshIdent "sortwith_scanning"
    let keyValueId = freshIdent "sortwith_key_value"
    let jValueId = freshIdent "sortwith_j_value"
    let compareId = freshIdent "sortwith_compare"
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
        apply int32Shape [ { Expr = jValue; Shape = elemShape }; { Expr = keyValue; Shape = elemShape } ]
    let comparisonRaw = coerceIntExpr W64 (HL.Var compareId) comparison.Shape
    let innerBody =
        HL.Seq(
            HL.Set(jValueId, get j),
            HL.Let(
                [ compareId ],
                comparison.Expr,
                HL.IfRawBool(
                    HL.Op(ICmp(W64, Gt), [ comparisonRaw; intLit 0L ]),
                    HL.Seq(
                        set (HL.Op(IAdd W64, [ j; intLit 1L ])) jValue,
                        HL.Set(jId, HL.Op(ISub W64, [ j; intLit 1L ]))),
                    HL.Set(scanningId, intLit 0L))))
    let outerBody =
        HL.Seq(
            HL.Set(keyValueId, get i),
            HL.Seq(
                HL.Set(jId, HL.Op(ISub W64, [ i; intLit 1L ])),
                HL.Seq(
                    HL.Set(scanningId, intLit 1L),
                    HL.Seq(
                        HL.rawBoolWhileLoop
                            (HL.Op(IAnd W64, [ HL.Op(ICmp(W64, Ge), [ j; intLit 0L ]); scanning ]))
                            innerBody,
                        HL.Seq(
                            set (HL.Op(IAdd W64, [ j; intLit 1L ])) keyValue,
                            HL.Set(iId, HL.Op(IAdd W64, [ i; intLit 1L ])))))))
    { Expr =
        HL.Let(
            [ arrayId ], lowerToArrayValue source,
            HL.Let(
                [ lenId ], arrayLengthForShape arrayShape arrayValue,
                HL.Let(
                    [ iId ], intLit 1L,
                    HL.Let(
                        [ jId ], intLit 0L,
                        HL.Let(
                            [ scanningId ], intLit 0L,
                            HL.Let(
                                [ keyValueId ], intLit 0L,
                                HL.Let(
                                    [ jValueId ], intLit 0L,
                                    HL.Seq(
                                        HL.rawBoolWhileLoop (HL.Op(ICmp(W64, Lt), [ i; HL.Var lenId ])) outerBody,
                                        (if returnArray then arrayValue
                                         else lowerArrayToListValue { Expr = arrayValue; Shape = arrayShape })))))))))
      Shape = if returnArray then arrayShape else ListValue elemShape }

/// `Map.change key f m` - a direct port of the legacy `lowerMapChangeValue`, with the changer
/// function `f: 'v option -> 'v option` inlined through the Applier. Every step reuses a shared
/// map emitter.
and private lowerMapChangeApplier env (key: LoweredExpr) (fnExpr: FSharpExpr) (source: LoweredExpr) : LoweredExpr =
    let apply = applierOf env fnExpr
    let sourceId = freshIdent "map_change_source"
    let keyId = freshIdent "map_change_key"
    let currentId = freshIdent "map_change_current"
    let changedId = freshIdent "map_change_changed"
    let baseId = freshIdent "map_change_base"
    let keyShape, valueShape = mapKeyValueShapes source.Shape
    let entryShape = TupleValue [ keyShape; valueShape ]
    let keyValue = { key with Expr = HL.Var keyId }
    let sourceValue = { source with Expr = HL.Var sourceId }
    let current = mapTryFindValue keyValue sourceValue
    let changed = apply (OptionValue valueShape) [ { Expr = HL.Var currentId; Shape = OptionValue valueShape } ]
    let withoutKey = mapRemoveValue keyValue sourceValue
    let newValue =
        { Expr = aggregateSlotLoadExprForShape valueShape (lowerOptionGetValue (HL.Var changedId)); Shape = valueShape }
    let baseMap = { Expr = HL.Var baseId; Shape = TypedMapValue(keyShape, valueShape) }
    let added = mapAddValue keyValue newValue baseMap
    let body = HL.IfRawBool(privateOptionSomeTest (HL.Var changedId), added.Expr, HL.Var baseId)
    { Expr =
        HL.Let(
            [ sourceId ], source.Expr,
            HL.Let(
                [ keyId ], key.Expr,
                HL.Let(
                    [ currentId ], current.Expr,
                    HL.Let(
                        [ changedId ], changed.Expr,
                        HL.Let([ baseId ], withoutKey.Expr, body)))))
      Shape = TypedMapValue(keyShape, valueShape) }

/// `x |> f` / `f <| x` where `f` is an under-applied FSharp.Core intrinsic. Re-dispatch through the
/// intrinsic router with the piped arguments appended. `e` is the PIPE expression, so its type is the
/// application's result type - which is exactly what lowerIntrinsic needs for `resultShape`.
and private tryPipeIntoIntrinsic env (e: FSharpExpr) (f: FSharpExpr) (pipedArgs: FSharpExpr list) : LoweredExpr option =
    let symbolOf (mfv: FSharpMemberOrFunctionOrValue) =
        let entity =
            try match mfv.DeclaringEntity with Some ent -> ent.FullName | None -> ""
            with _ -> ""
        SymbolKeys.tryFind entity mfv.CompiledName
    // Resolve the head of `f` to a symbol-table intrinsic, gathering the args already applied to it.
    // `e` is the PIPE expression, so lowerIntrinsic reads the correct result type from `e.Type`.
    // `remainingPiped` is the piped args still to append (those an eta-expansion lambda has NOT
    // already bound as source parameters).
    let rec resolveHead (headExpr: FSharpExpr) (gathered: FSharpExpr list) (remainingPiped: FSharpExpr list) : LoweredExpr option =
        match stripWrappers headExpr with
        | Application(h, _, appArgs) -> resolveHead h (appArgs @ gathered) remainingPiped
        | Call(objOpt, mfv, _, _, callArgs) ->
            match symbolOf mfv with
            | Some op -> Some(lowerIntrinsic env e op objOpt (callArgs @ gathered @ remainingPiped))
            | None -> None
        | Value mfv ->
            match symbolOf mfv with
            | Some op -> Some(lowerIntrinsic env e op None (gathered @ remainingPiped))
            | None -> None
        | _ -> None
    // Peel two FCS indirections that would otherwise force the projection into a mutable-capturing
    // closure: (1) `let action = fun ... in ...` - register the lambda in env.Lambdas so it INLINES;
    // (2) the eta-expansion `fun src -> List.iteri action src` - bind the parameter to the piped
    // source argument. What is left is the intrinsic call itself.
    let rec go (g: FSharpExpr) (remainingPiped: FSharpExpr list) : LoweredExpr option =
        match stripWrappers g with
        | Let((v, bind, _), body) when (match stripWrappers bind with Lambda _ -> true | _ -> false) ->
            let id = freshIdent v.CompiledName
            env.Lambdas[v] <- (stripWrappers bind, id)
            env.LambdaUsedAsValue.Remove v |> ignore
            go body remainingPiped
        | Let((v, bind, _), body) ->
            let bound = lower env bind
            let id = bindSourceValue env v
            match go body remainingPiped with
            | Some lowered -> Some { lowered with Expr = HL.Let([ id ], bound, lowered.Expr) }
            | None -> None
        | Lambda(p, lambdaBody) when not remainingPiped.IsEmpty ->
            let arg = valueOf env remainingPiped.Head
            let id = bindSourceValue env p
            match go lambdaBody remainingPiped.Tail with
            | Some lowered -> Some { lowered with Expr = HL.Let([ id ], arg.Expr, lowered.Expr) }
            | None -> None
        | other -> resolveHead other [] remainingPiped
    go f pipedArgs

/// A call whose out-parameter has been desugared to `AddressOf`: `Int32.TryParse(s, &out)` and
/// `dict.TryGetValue(k, &out)`. FCS lowers the tuple-pattern idiom to a mutable temp + this call,
/// so in the TYPED tree there is no clean tuple - the out value is written through the byref. We
/// model a byref as the target local's own ident: the parse/lookup result is bound, the value slot
/// written into that ident, and the boolean returned.
and private tryLowerByrefOutParamCall env (objOpt: FSharpExpr option) (name: string) (args: FSharpExpr list) : LoweredExpr option =
    let outIdentAndShape =
        args
        |> List.tryPick (fun a ->
            match stripWrappers a with
            | AddressOf(Value v) when env.Cells.Contains v ->
                failwithf "typed-lower: address of '%s', a mutable local captured by a closure (ref cell), is not supported" v.CompiledName
            | AddressOf(Value v) ->
                match env.Vars.TryGetValue v with
                | true, id -> Some(id, shapeOfIn env v.FullType)
                | _ -> None
            | _ -> None)
    match outIdentAndShape with
    | None -> None
    | Some(outId, outShape) ->
        let plainArgs =
            args
            |> List.filter (fun a ->
                match stripWrappers a with
                | AddressOf _ -> false
                | _ -> not (isUnitExpr a))
        match name, objOpt, plainArgs with
        | "TryGetValue", Some dictExpr, [ keyExpr ] ->
            let dict = valueOf env dictExpr
            match dict.Shape with
            | DictionaryValue(keyShape, valueShape) ->
                let entryId = freshIdent "tryget_entry"
                let entry = HL.Var entryId
                Some
                    { Expr =
                        HL.Let(
                            [ entryId ], hashFind keyShape valueShape dict.Expr (valueOf env keyExpr).Expr,
                            HL.IfRawBool(
                                rawNonZero entry,
                                HL.Seq(HL.Set(outId, hashValueOfEntry valueShape entry), intLit 1L),
                                HL.Seq(HL.Set(outId, zeroValueForShape valueShape), intLit 0L)))
                      Shape = int32Shape }
            | _ -> None
        | "TryParse", None, (strExpr :: rest) when outShape = FloatValue || outShape = RawFloat64Value ->
            let strArg = valueOf env strExpr
            let styles = floatParseStylesOf (rest |> List.filter isNumberStylesExpr |> List.map (valueOf env))
            Some
                { Expr =
                    lowerFloatTryParseValue strArg.Expr styles outShape (fun ok value ->
                        HL.Seq(HL.Set(outId, value), ok))
                  Shape = int32Shape }
        | "TryParse", None, (strExpr :: _) ->
            let strArg = valueOf env strExpr
            let isFloat = (outShape = FloatValue || outShape = RawFloat64Value)
            let radix = if (not isFloat) && plainArgs.Length >= 3 then Some(intLit 16L) else None
            let parsedValue =
                if isFloat then
                    let raw = fsharpValueToRawFloat64BitsExpr strArg.Expr
                    if outShape = RawFloat64Value then raw else boxRawFloat64Bits raw
                else fsharpIntegerParseRawExpr strArg.Expr radix
            let explicitOk =
                if isFloat then Some(fsharpFloatParseOkRawExpr strArg.Expr)
                else Some(fsharpIntegerParseOkRawExpr outShape strArg.Expr radix)
            let parsedId = freshIdent "try_parse_value"
            let okId = freshIdent "try_parse_ok"
            let parsed = HL.Var parsedId
            let ok = HL.Var okId
            let okExpr = tryParseOkRawExpr explicitOk isFloat outShape parsed
            let valueOnSuccess, valueOnFailure = tryParsePayloadExprs isFloat outShape parsed
            Some
                { Expr =
                    HL.Let(
                        [ parsedId ], parsedValue,
                        HL.Let(
                            [ okId ], okExpr,
                            HL.Seq(
                                HL.Set(outId, HL.IfRawBool(ok, valueOnSuccess, valueOnFailure)),
                                ok)))
                  Shape = int32Shape }
        | _ -> None

/// Static BCL methods that reuse existing shared emitters. `String.Join(sep, values)` is exactly
/// `String.concat`, so it routes to the same emitter.
and private tryLowerTypedStaticMethod env (entity: string) (name: string) (args: FSharpExpr list) : LoweredExpr option =
    // NOTE: System.Text.RegularExpressions.Regex.* is deliberately NOT routed here. It would lower
    // to JAVASCRIPT-domain builtins (regex_compile, regex_match_all), which the layout-entry
    // semantic validator rejects (DisallowedSemanticDomain/javascript). Anything
    // reachable-through-Regex (e.g. cascade-value-style's valueToStyle) cannot be brought up in
    // this harness at all; it fails loudly instead of miscompiling.
    match entity, name, (args |> List.filter (isUnitExpr >> not) |> List.map (valueOf env)) with
    // F# floats already travel as raw IEEE-754 bits in this front-end.
    | "System.BitConverter", "DoubleToInt64Bits", [ value ] ->
        Some { Expr = rawFloat64BitsExprForShape value.Shape value.Expr; Shape = IntValue(W64, Signed) }
    | "System.BitConverter", "Int64BitsToDouble", [ value ] ->
        Some { Expr = coerceIntExpr W64 value.Expr value.Shape; Shape = RawFloat64Value }
    // The executing assembly is only ever asked for its embedded resources, so it has no
    // representation of its own (legacy: the same constant).
    | "System.Reflection.Assembly", "GetExecutingAssembly", [] -> Some { Expr = intLit 0L; Shape = AssemblyValue }
    // `Char.ConvertFromUtf32 codePoint`: the one-character string (same emitter as legacy).
    | "System.Char", "ConvertFromUtf32", [ codePoint ] ->
        Some { Expr = strFromCharCode (dwTaggedInt (coerceIntExpr W64 codePoint.Expr codePoint.Shape)); Shape = StringValue }
    | "System.Net.WebUtility", "HtmlDecode", [ text ] -> Some(lowerHtmlDecodeValue { text with Shape = StringValue })
    // `Int32.Parse s` / `Convert.ToInt32(s, radix)`: a malformed number THROWS, as in .NET.
    // `Byte.Parse(s, NumberStyles.HexNumber)` & co: hexadecimal when AllowHexSpecifier (512) is set.
    | ("System.Byte" | "System.Int32" | "System.Int64" | "System.UInt16" | "System.UInt32" | "System.Int16" | "System.SByte" | "System.UInt64"), "Parse",
      (text :: styleArgs)
        when text.Shape = StringValue
             && (match styleArgs with
                 | [] -> true
                 | [ { Expr = HL.Lit(HL.LInt _); Shape = EnumValue "System.Globalization.NumberStyles" } ] -> true
                 | _ -> false) ->
        let styles =
            match styleArgs with
            | [ { Expr = HL.Lit(HL.LInt n) } ] -> n
            | _ -> 0L
        let target =
            match entity with
            | "System.Byte" -> IntValue(W8, Unsigned)
            | "System.SByte" -> IntValue(W8, Signed)
            | "System.Int16" -> IntValue(W16, Signed)
            | "System.UInt16" -> IntValue(W16, Unsigned)
            | "System.UInt32" -> IntValue(W32, Unsigned)
            | "System.Int64" -> IntValue(W64, Signed)
            | "System.UInt64" -> IntValue(W64, Unsigned)
            | _ -> int32Shape
        let radix = if styles &&& 512L <> 0L then Some(intLit 16L) else None
        Some { Expr = lowerIntegerParseValue target text.Expr radix; Shape = target }
    | "System.Int32", "Parse", [ text ] when text.Shape = StringValue ->
        Some { Expr = lowerIntegerParseValue int32Shape text.Expr None; Shape = int32Shape }
    | "System.Convert", ("ToInt32" | "ToInt64" | "ToUInt32" | "ToUInt64" | "ToInt16" | "ToUInt16" | "ToByte" | "ToSByte"), [ text; radix ]
        when text.Shape = StringValue ->
        let target =
            match name with
            | "ToInt32" -> int32Shape
            | "ToInt64" -> IntValue(W64, Signed)
            | "ToUInt32" -> IntValue(W32, Unsigned)
            | "ToUInt64" -> IntValue(W64, Unsigned)
            | "ToInt16" -> IntValue(W16, Signed)
            | "ToUInt16" -> IntValue(W16, Unsigned)
            | "ToByte" -> IntValue(W8, Unsigned)
            | _ -> IntValue(W8, Signed)
        Some { Expr = lowerIntegerParseValue target text.Expr (Some(coerceIntExpr W64 radix.Expr radix.Shape)); Shape = target }
    // `String.Equals(a, b)` / `String.Equals(a, b, comparison)`. StringComparison's IgnoreCase
    // members are exactly its odd values (CurrentCultureIgnoreCase = 1, InvariantCultureIgnoreCase
    // = 3, OrdinalIgnoreCase = 5); the comparison must be a constant for this to be decided.
    | "System.String", "Equals", [ left; right ] when left.Shape = StringValue && right.Shape = StringValue ->
        Some { Expr = eqExpr left right; Shape = int32Shape }
    | "System.String", "Equals", [ left; right; comparison ] when left.Shape = StringValue && right.Shape = StringValue ->
        match comparison.Shape, comparison.Expr with
        | EnumValue "System.StringComparison", HL.Lit(HL.LInt mode) when mode &&& 1L = 0L ->
            Some { Expr = eqExpr left right; Shape = int32Shape }
        | EnumValue "System.StringComparison", HL.Lit(HL.LInt mode) ->
            let lower (v: LoweredExpr) = { v with Expr = ignoreCaseFold mode v.Expr }
            Some { Expr = eqExpr (lower left) (lower right); Shape = int32Shape }
        | _ -> None
    // `Object.ReferenceEquals(a, b)`: the same object.
    | "System.Object", "ReferenceEquals", [ left; right ] ->
        Some { Expr = HL.Op(ICmp(W64, Eq), [ left.Expr; right.Expr ]); Shape = int32Shape }
    // Number formatting/parsing here is culture-invariant, so the culture object is never read.
    | "System.Globalization.CultureInfo", "get_InvariantCulture", [] -> Some { Expr = intLit 0L; Shape = UnknownValue }
    | "Microsoft.FSharp.Core.Operators", "get_NaN", [] -> Some { Expr = floatLit nan; Shape = RawFloat64Value }
    | "Microsoft.FSharp.Core.Operators", "NaN", [] -> Some { Expr = floatLit nan; Shape = RawFloat64Value }
    | "Microsoft.FSharp.Core.Operators", ("get_Infinity" | "Infinity"), [] -> Some { Expr = floatLit infinity; Shape = RawFloat64Value }
    // `Double.Parse(s)` / `(s, provider)` / `(s, styles)` / `(s, styles, provider)`: .NET's rules
    // (fsharp_float_parse_dotnet_raw), text that is not a number throws FormatException.
    | "System.Double", "Parse", (text :: rest) when text.Shape = StringValue ->
        Some { Expr = lowerFloatParseValue text.Expr (floatParseStylesOf rest); Shape = RawFloat64Value }
    // Array.Copy(source, target, count) / Array.Copy(source, sourceIndex, target, targetIndex, count)
    | "System.Array", "Copy", [ source; target; count ] ->
        let n = coerceIntExpr W64 count.Expr count.Shape
        Some { Expr = HL.Seq(lowerArrayBlitValue source (intLit 0L) target (intLit 0L) n, unitLit); Shape = int32Shape }
    | "System.Array", "Copy", [ source; sourceIndex; target; targetIndex; count ] ->
        let raw (v: LoweredExpr) = coerceIntExpr W64 v.Expr v.Shape
        Some { Expr = HL.Seq(lowerArrayBlitValue source (raw sourceIndex) target (raw targetIndex) (raw count), unitLit); Shape = int32Shape }
    // Code in the VM has no process environment: the engine ships as a precompiled image and the
    // environment does not cross the VM boundary (docs/ARCHITECTURE-BOUNDARY.md). Every variable
    // reads as unset. This differs from .NET for a variable that IS set.
    | "System.Environment", "GetEnvironmentVariable", [ name ] ->
        Some { Expr = HL.Seq(name.Expr, dwJsNullLit); Shape = StringValue }
    | "System.Diagnostics.Stopwatch", "StartNew", [] ->
        Some { Expr = stopwatchNew true; Shape = ClassValue("System.Diagnostics.Stopwatch", []) }
    | "System.Diagnostics.Stopwatch", "GetTimestamp", [] ->
        Some { Expr = HL.Op(IMul W64, [ clockMs (); intLit 1000000L ]); Shape = IntValue(W64, Signed) }
    | "System.String", "Join", [ sep; values ] -> tryLowerStringConcatValue sep values
    // `HashCode.Combine(a, b, ...)`: the parts' hashes combined (the numbers are not .NET's, which
    // are randomised per process).
    | "System.HashCode", "Combine", parts when not parts.IsEmpty ->
        Some { Expr = parts |> List.fold (fun acc p -> hashCombine acc (structuralHash p.Shape p.Expr)) (intLit 41L); Shape = int32Shape }
    // `RuntimeHelpers.GetHashCode x`: identity, as PhysicalHash.
    | "System.Runtime.CompilerServices.RuntimeHelpers", "GetHashCode", [ x ] ->
        Some { Expr = HL.PlainClosureCall(HL.Var(physicalHashFn ()), [ x.Expr ]); Shape = int32Shape }
    | "System.String", "IsNullOrEmpty", [ s ] -> Some { Expr = lowerStringIsNullOrEmptyValue { s with Shape = StringValue }; Shape = int32Shape }
    | "System.String", "IsNullOrWhiteSpace", [ s ] -> Some { Expr = lowerStringIsNullOrWhiteSpaceValue { s with Shape = StringValue }; Shape = int32Shape }
    | _ -> None

/// `parameterTypes`: the resolved method's parameter types (typeDefinitionName), which tell its
/// overloads apart.
and private tryLowerTypedInstanceMethod env (receiver: LoweredExpr) (name: string) (parameterTypes: string list) (args: LoweredExpr list) (rawArgExprs: FSharpExpr list) : LoweredExpr option =
    let idx (v: LoweredExpr) = coerceIntExpr W64 v.Expr v.Shape
    // char -> string coercion for the methods that accept "char or string" (Split / Replace /
    // Contains / IndexOf), exactly as the legacy front-end's local `charOrString`.
    let charOrString (v: LoweredExpr) =
        match v.Shape with
        | CharValue -> strFromCharCode (dwTaggedInt v.Expr)
        | _ -> v.Expr
    // The `char[]`/`char` separator codes of a String.Split, read straight off the TYPED args.
    let tryCharSeparatorCodes (e: FSharpExpr) =
        match stripWrappers e with
        | NewArray(_, elems) ->
            let codes =
                elems
                |> List.choose (fun el ->
                    match stripWrappers el with
                    | Const((:? char as c), _) -> Some(int64 (uint16 c))
                    | _ -> None)
            if not elems.IsEmpty && codes.Length = elems.Length then Some codes else None
        | Const((:? char as c), _) -> Some [ int64 (uint16 c) ]
        | _ -> None
    let stringBuilderAppendPart (v: LoweredExpr) =
        match v.Shape with
        | StringValue -> v.Expr
        | CharValue -> charOrString v
        | _ -> fsharpStringOfValue v
    match name, receiver.Shape, args with
    // --- embedded resources ---------------------------------------------------------------------
    // The one resource this runtime carries is the Unicode character database; its stream is a
    // one-slot cell holding the read position. Any other name is "not found", i.e. null.
    | "GetManifestResourceStream", AssemblyValue, [ resourceName ] ->
        match tryStringLiteral resourceName.Expr with
        | Some "ucd.dat" -> Some { Expr = fsharpTupleNewWithMask [ intLit 0L ] [ false ]; Shape = ResourceStreamValue }
        | Some _ -> Some { Expr = dwJsNullLit; Shape = ResourceStreamValue }
        | None -> None
    | "Read", ResourceStreamValue, [ target; offset; count ] ->
        Some(lowerUcdResourceStreamRead receiver target offset count)
    // --- SortedSet: a cell holding a Set's tree ----------------------------------------------------
    | _, ClassValue("System.Collections.Generic.SortedSet`1", [ elem ]), _ ->
        let setId = freshIdent "sorted_set"
        let set = { receiver with Expr = HL.Var setId }
        let tree () = sortedSetTree set
        let bound (body: HL.Expr) = HL.Let([ setId ], receiver.Expr, body)
        match name, args with
        | "Add", [ item ] ->
            // Adds unless present, and answers whether it did.
            let beforeId = freshIdent "sorted_set_count"
            Some
                { Expr =
                    bound (
                        HL.Let(
                            [ beforeId ], lowerLengthValue (tree ()),
                            HL.Seq(
                                cellSet [ TypedSetValue elem ] 0 set.Expr (setAddValue item (tree ())).Expr,
                                rawNe (lowerLengthValue (tree ())) (HL.Var beforeId))))
                  Shape = int32Shape }
        | "Remove", [ item ] ->
            let beforeId = freshIdent "sorted_set_count"
            Some
                { Expr =
                    bound (
                        HL.Let(
                            [ beforeId ], lowerLengthValue (tree ()),
                            HL.Seq(
                                cellSet [ TypedSetValue elem ] 0 set.Expr (setRemoveValue item (tree ())).Expr,
                                rawNe (lowerLengthValue (tree ())) (HL.Var beforeId))))
                  Shape = int32Shape }
        | "Contains", [ item ] -> Some { setContainsValue item (tree ()) with Expr = bound (setContainsValue item (tree ())).Expr }
        | "get_Count", [] -> Some { Expr = bound (lowerLengthValue (tree ())); Shape = int32Shape }
        | "Clear", [] -> Some { Expr = bound (HL.Seq(cellSet [ TypedSetValue elem ] 0 set.Expr listNilValue, unitLit)); Shape = int32Shape }
        | _ -> None
    // --- Stopwatch (see STOPWATCH) -----------------------------------------------------------------
    | _, ClassValue("System.Diagnostics.Stopwatch", _), _ ->
        let watchId = freshIdent "stopwatch"
        let watch = HL.Var watchId
        let bound (body: HL.Expr) = HL.Let([ watchId ], receiver.Expr, body)
        let unitOf (body: HL.Expr) = Some { Expr = bound (HL.Seq(body, unitLit)); Shape = int32Shape }
        let int64Shape = IntValue(W64, Signed)
        let stop = cellSet stopwatchShapes 1 watch (stopwatchElapsedMs watch)
        let restart running =
            let startId = freshIdent "stopwatch_now"
            HL.Let(
                [ startId ],
                clockMs (),
                HL.Seq(
                    cellSet stopwatchShapes 0 watch (HL.Var startId),
                    HL.Seq(cellSet stopwatchShapes 1 watch (intLit 0L), cellSet stopwatchShapes 2 watch (intLit running))))
        match name, args with
        | "get_ElapsedMilliseconds", [] -> Some { Expr = bound (stopwatchElapsedMs watch); Shape = int64Shape }
        | "get_ElapsedTicks", [] ->
            Some { Expr = bound (HL.Op(IMul W64, [ stopwatchElapsedMs watch; intLit 1000000L ])); Shape = int64Shape }
        | "get_IsRunning", [] -> Some { Expr = bound (cellGet stopwatchShapes 2 watch); Shape = int32Shape }
        | "Start", [] ->
            unitOf (
                HL.IfRawBool(
                    rawNonZero (cellGet stopwatchShapes 2 watch),
                    intLit 0L,
                    HL.Seq(cellSet stopwatchShapes 0 watch (clockMs ()), HL.Seq(cellSet stopwatchShapes 2 watch (intLit 1L), intLit 0L))))
        | "Stop", [] -> unitOf (HL.Seq(stop, cellSet stopwatchShapes 2 watch (intLit 0L)))
        | "Reset", [] -> unitOf (restart 0L)
        | "Restart", [] -> unitOf (restart 1L)
        | _ -> None
    // --- Dictionary -----------------------------------------------------------------------------
    | "TryGetValue", DictionaryValue(keyShape, valueShape), [ key ] ->
        Some { Expr = dictionaryTryGetTuple keyShape valueShape receiver.Expr key.Expr; Shape = TupleValue [ int32Shape; valueShape ] }
    | "ContainsKey", DictionaryValue(keyShape, valueShape), [ key ] ->
        Some { Expr = rawNonZero (hashFind keyShape valueShape receiver.Expr key.Expr); Shape = int32Shape }
    | "Add", DictionaryValue(keyShape, valueShape), [ key; value ] ->
        Some { Expr = dictionaryAdd keyShape valueShape receiver.Expr key value.Expr; Shape = int32Shape }
    | ("get_Item" | "Item"), DictionaryValue(keyShape, valueShape), [ key ] ->
        Some { Expr = dictionaryGet keyShape valueShape receiver.Expr key; Shape = valueShape }
    | "set_Item", DictionaryValue(keyShape, valueShape), [ key; value ] ->
        Some { Expr = hashSet keyShape valueShape receiver.Expr key.Expr value.Expr; Shape = int32Shape }
    | "Remove", DictionaryValue(keyShape, valueShape), [ key ] ->
        Some { Expr = HL.PlainClosureCall(HL.Var (hashTableFnsOf keyShape valueShape).Remove, [ receiver.Expr; key.Expr ]); Shape = int32Shape }
    | "get_Keys", DictionaryValue(keyShape, _), [] ->
        Some(hashTableToListValue { receiver with Shape = HashSetValue keyShape })
    | "get_Values", DictionaryValue(_, valueShape), [] ->
        // The (key, value) entries in slot order, then the value of each.
        let list = hashTableToListValue receiver
        let apply : Applier =
            fun _ args ->
                match args with
                | [ entry ] -> { Expr = tupleSlotValue valueShape entry.Expr 1; Shape = valueShape }
                | _ -> failwith "typed-lower: Dictionary.Values step expects one entry"
        Some(lowerListMapValueWithResultShape apply valueShape list)
    // --- HashSet ----------------------------------------------------------------------------------
    // `HashSet.Add` adds an element at most once and answers whether it did.
    | "Add", HashSetValue elemShape, [ value ] -> Some { Expr = hashSetAdd elemShape receiver.Expr value.Expr; Shape = int32Shape }
    | "Contains", HashSetValue elemShape, [ item ] ->
        Some { Expr = rawNonZero (hashFind elemShape int32Shape receiver.Expr item.Expr); Shape = int32Shape }
    | "Remove", HashSetValue elemShape, [ item ] ->
        Some { Expr = HL.PlainClosureCall(HL.Var (hashTableFnsOf elemShape int32Shape).Remove, [ receiver.Expr; item.Expr ]); Shape = int32Shape }
    | "Clear", (HashSetValue _ | DictionaryValue _), [] -> Some { Expr = hashTableClear receiver.Expr; Shape = int32Shape }
    // --- ResizeArray / Stack (array-backed) --------------------------------------------------------
    | "Add", (ResizeArrayValue elemShape | StackValue elemShape), [ value ] ->
        Some { Expr = resizeArrayPushValue elemShape receiver.Expr value.Expr; Shape = int32Shape }
    // F# Map / Set instance members (the receiver is the sorted list).
    | "Add", TypedMapValue _, [ key; value ] -> Some(mapAddValue key value receiver)
    | "Add", TypedSetValue _, [ item ] -> Some(setAddValue item receiver)
    | "Remove", TypedMapValue _, [ key ] -> Some(mapRemoveValue key receiver)
    | "Remove", TypedSetValue _, [ item ] -> Some(setRemoveValue item receiver)
    | "Contains", TypedSetValue _, [ item ] -> Some(setContainsValue item receiver)
    | ("get_Count" | "Count"), (TypedMapValue _ | TypedSetValue _), [] -> Some { Expr = lowerLengthValue receiver; Shape = int32Shape }
    | "get_IsEmpty", (TypedMapValue _ | TypedSetValue _), [] -> Some { Expr = lowerIsEmptyValue receiver; Shape = int32Shape }
    // A map entry (`KeyValuePair`) is the (key, value) tuple.
    | "get_Key", ClassValue("System.Collections.Generic.KeyValuePair`2", [ keyShape; _ ]), [] ->
        Some { Expr = tupleSlotValue keyShape receiver.Expr 0; Shape = keyShape }
    | "get_Value", ClassValue("System.Collections.Generic.KeyValuePair`2", [ _; valueShape ]), [] ->
        Some { Expr = tupleSlotValue valueShape receiver.Expr 1; Shape = valueShape }
    | ("Push"), (ResizeArrayValue elemShape | StackValue elemShape), [ value ] ->
        Some { Expr = resizeArrayPushValue elemShape receiver.Expr value.Expr; Shape = int32Shape }
    | ("get_Item" | "Item"), (ResizeArrayValue elemShape), [ index ] ->
        Some { Expr = arrayGetForShape receiver.Shape receiver.Expr (idx index); Shape = elemShape }
    | "set_Item", (ResizeArrayValue _), [ index; value ] ->
        Some { Expr = HL.Seq(arraySetForShape receiver.Shape receiver.Expr (idx index) value, unitLit); Shape = int32Shape }
    | "Pop", (ResizeArrayValue elemShape | StackValue elemShape), [] ->
        Some { Expr = jsArrayLoadValue elemShape (fsharpArrayBackedPop receiver.Expr); Shape = elemShape }
    | "Peek", (ResizeArrayValue elemShape | StackValue elemShape), [] ->
        let len = arrayLengthForShape receiver.Shape receiver.Expr
        Some { Expr = arrayGetForShape receiver.Shape receiver.Expr (HL.Op(ISub W64, [ len; intLit 1L ])); Shape = elemShape }
    | "RemoveAt", (ResizeArrayValue _ | StackValue _), [ index ] ->
        Some { Expr = emitIgnored (fsharpResizeArraySplice receiver.Expr (dwTaggedInt (idx index)) (dwTaggedInt (intLit 1L))) (intLit 0L)
               Shape = int32Shape }
    | "RemoveRange", (ResizeArrayValue _ | StackValue _), [ index; count ] ->
        Some { Expr = emitIgnored (fsharpResizeArraySplice receiver.Expr (dwTaggedInt (idx index)) (dwTaggedInt (idx count))) (intLit 0L)
               Shape = int32Shape }
    | "Insert", (ResizeArrayValue elemShape), [ index; value ] ->
        Some(lowerResizeArrayInsertValue elemShape receiver index value)
    | "AddRange", (ResizeArrayValue elemShape), [ source ] ->
        tryLowerResizeArrayAddRangeValue elemShape receiver source
    | "ToArray", MemoryStreamValue, [] ->
        let bytes = IntValue(W8, Unsigned)
        Some { Expr = lowerArrayCopyValue { receiver with Shape = ResizeArrayValue bytes }; Shape = ArrayValue bytes }
    // `stream.CopyTo(target)` from a decompression stream. Constructing one throws (see
    // `lowerNewObject`), so this is never reached with a live stream; it evaluates its operands.
    | "CopyTo", CompressionStreamValue, [ target ] ->
        Some { Expr = HL.Seq(receiver.Expr, HL.Seq(target.Expr, unitLit)); Shape = int32Shape }
    // `flags.HasFlag flag`
    | "HasFlag", EnumValue _, [ flag ] ->
        let receiverRaw = coerceIntExpr W64 receiver.Expr receiver.Shape
        let flagId = freshIdent "has_flag"
        Some { Expr =
                HL.Let(
                    [ flagId ],
                    coerceIntExpr W64 flag.Expr flag.Shape,
                    HL.Op(ICmp(W64, Eq), [ HL.Op(IAnd W64, [ receiverRaw; HL.Var flagId ]); HL.Var flagId ]))
               Shape = int32Shape }
    // `xs.[i]` / `xs.Item i` on an F# list.
    | ("get_Item" | "Item"), ListValue elemShape, [ index ] ->
        Some { Expr = lowerListItemValue elemShape receiver.Expr (idx index); Shape = elemShape }
    | "ToArray", HashSetValue elemShape, [] -> Some { Expr = lowerToArrayValue receiver; Shape = ArrayValue elemShape }
    | "ToArray", (ResizeArrayValue elemShape | StackValue elemShape), [] ->
        Some { Expr = lowerArrayCopyValue { receiver with Shape = ResizeArrayValue elemShape }; Shape = ArrayValue elemShape }
    | "Contains", ResizeArrayValue _, [ item ] ->
        Some(lowerArrayContainsValue receiver.Shape receiver.Expr item)
    | "Contains", ListValue _, [ item ] -> Some(lowerListContainsValue item receiver)
    // --- StringBuilder --------------------------------------------------------------------------
    // The receiver is evaluated once: in `sb.Append(a).Append(b)` it is the inner Append.
    | "Append", StringBuilderValue, [ value ] ->
        let sbId = freshIdent "sb_append"
        Some { Expr = HL.Let([ sbId ], receiver.Expr, emitIgnored (fsharpResizeArrayPush (HL.Var sbId) (stringBuilderAppendPart value)) (HL.Var sbId)); Shape = StringBuilderValue }
    // `sb.[i]`: the unit at i of the parts (a builder is a list of parts here), read without
    // joining them; out of range throws as for a string.
    | ("get_Chars" | "get_Item"), StringBuilderValue, [ index ] ->
        let sbId, iId = freshIdent "sb_chars", freshIdent "sb_chars_index"
        let sb, i = HL.Var sbId, HL.Var iId
        Some
            { Expr =
                HL.Let(
                    [ sbId ], receiver.Expr,
                    HL.Let(
                        [ iId ], idx index,
                        HL.IfRawBool(
                            HL.Op(ICmp(W64, Ge), [ HL.Op(IAnd W64, [ i; intLit 0xFFFFFFFFL ]); call "fsharp_string_builder_length" [ sb ] ]),
                            throwExn IndexOutOfRangeChain (stringLit "Index was outside the bounds of the array."),
                            call "fsharp_string_builder_char_at" [ sb; i ])))
              Shape = CharValue }
    | "get_Length", StringBuilderValue, [] ->
        Some { Expr = call "fsharp_string_builder_length" [ receiver.Expr ]; Shape = int32Shape }
    // `sb.Append(s, start, count)`: that part of s.
    | "Append", StringBuilderValue, [ text; start; count ] when text.Shape = StringValue ->
        let sbId, startId = freshIdent "sb_append_part", freshIdent "sb_append_start"
        Some
            { Expr =
                HL.Let(
                    [ sbId ], receiver.Expr,
                    HL.Let(
                        [ startId ], idx start,
                        HL.Seq(
                            fsharpResizeArrayPush
                                (HL.Var sbId)
                                (call "fsharp_string_substring" [ text.Expr; dwTaggedInt (HL.Var startId); dwTaggedInt (rawAdd (HL.Var startId) (idx count)) ]),
                            HL.Var sbId)))
              Shape = StringBuilderValue }
    // `sb.Append(c, n)`: the character n times.
    | "Append", StringBuilderValue, [ value; count ] when value.Shape = CharValue ->
        let sbId, iId, nId, cId = freshIdent "sb_append_n", freshIdent "sb_append_i", freshIdent "sb_append_count", freshIdent "sb_append_c"
        Some
            { Expr =
                HL.Let(
                    [ sbId ], receiver.Expr,
                    HL.Let(
                        [ cId ], charOrString value,
                        HL.Let(
                            [ nId ], idx count,
                            HL.Let(
                                [ iId ], intLit 0L,
                                HL.Seq(
                                    HL.rawBoolWhileLoop
                                        (rawLt (HL.Var iId) (HL.Var nId))
                                        (HL.Seq(fsharpResizeArrayPush (HL.Var sbId) (HL.Var cId), HL.Set(iId, rawAdd (HL.Var iId) (intLit 1L)))),
                                    HL.Var sbId)))))
              Shape = StringBuilderValue }
    | "ToString", StringBuilderValue, [] ->
        Some { Expr = call "fsharp_string_builder_to_string" [ receiver.Expr ]; Shape = StringValue }
    | "Clear", StringBuilderValue, [] ->
        let sbId = freshIdent "sb_clear"
        let sb = HL.Var sbId
        Some { Expr = HL.Let([ sbId ], receiver.Expr, emitIgnored (fsharpResizeArraySplice sb (dwTaggedInt (intLit 0L)) (call "fsharp_resize_array_len_smi" [ sb ])) sb); Shape = StringBuilderValue }
    | "Clear", (ResizeArrayValue _ | StackValue _), [] ->
        let arrId = freshIdent "collection_clear"
        let arr = HL.Var arrId
        Some { Expr = HL.Let([ arrId ], receiver.Expr, emitIgnored (fsharpResizeArraySplice arr (dwTaggedInt (intLit 0L)) (call "fsharp_resize_array_len_smi" [ arr ])) (intLit 0L)); Shape = int32Shape }
    // --- F# Map instance members ----------------------------------------------------------------
    | "TryFind", TypedMapValue _, [ key ] -> Some(mapTryFindValue key receiver)
    | "ContainsKey", TypedMapValue _, [ key ] ->
        Some { Expr = rawNonZero (mapFindNode key receiver); Shape = int32Shape }
    | ("Find" | "get_Item" | "Item"), TypedMapValue _, [ key ] -> Some(mapFindValue key receiver)
    // --- System.String methods ------------------------------------------------------------------
    // `s.TrimEnd()` arrives with its (empty) params array: white space, as with no argument.
    | ("Trim" | "TrimStart" | "TrimEnd"), StringValue, [ _ ]
        when (match rawArgExprs |> List.map stripWrappers with [ NewArray(_, []) ] -> true | _ -> false) ->
        let builtin = match name with "Trim" -> "fsharp_string_trim" | "TrimStart" -> "fsharp_string_trim_start" | _ -> "fsharp_string_trim_end"
        Some { Expr = call builtin [ receiver.Expr ]; Shape = StringValue }
    // Trim / TrimStart / TrimEnd with characters (a char or a constant char array).
    | ("Trim" | "TrimStart" | "TrimEnd"), StringValue, (_ :: _) when (rawArgExprs |> List.tryHead |> Option.bind tryCharSeparatorCodes).IsSome ->
        let codes = (tryCharSeparatorCodes rawArgExprs.Head).Value
        let front, back = (name <> "TrimEnd"), (name <> "TrimStart")
        let sId, lenId, iId, jId = freshIdent "trim_s", freshIdent "trim_len", freshIdent "trim_i", freshIdent "trim_j"
        let sv, len, i, j = HL.Var sId, HL.Var lenId, HL.Var iId, HL.Var jId
        let isIn (c: HL.Expr) =
            codes |> List.map (fun code -> rawSame c (intLit code)) |> List.reduce (fun x y -> HL.Op(IOr W64, [ x; y ]))
        let unitAt (k: HL.Expr) = lowerStringCharCodeAtValue sv k
        Some
            { Expr =
                HL.Let(
                    [ sId ], receiver.Expr,
                    HL.Let(
                        [ lenId ], fsharpStringLengthValue sv,
                        HL.Let(
                            [ iId ], intLit 0L,
                            HL.Let(
                                [ jId ], len,
                                HL.Seq(
                                    (if front then
                                        HL.rawBoolWhileLoop
                                            (HL.IfRawBool(rawLt i len, isIn (unitAt i), intLit 0L))
                                            (HL.Set(iId, rawAdd i (intLit 1L)))
                                     else unitLit),
                                    HL.Seq(
                                        (if back then
                                            HL.rawBoolWhileLoop
                                                (HL.IfRawBool(HL.Op(ICmp(W64, Gt), [ j; i ]), isIn (unitAt (rawSub j (intLit 1L))), intLit 0L))
                                                (HL.Set(jId, rawSub j (intLit 1L)))
                                         else unitLit),
                                        call "fsharp_string_substring" [ sv; dwTaggedInt i; dwTaggedInt j ]))))))
              Shape = StringValue }
    // `a.Equals(b)` / `a.Equals(b, comparison)`: as String.Equals.
    | "Equals", StringValue, [ other ] when other.Shape = StringValue -> Some { Expr = eqExpr receiver other; Shape = int32Shape }
    | "Equals", StringValue, [ other; { Expr = HL.Lit(HL.LInt mode); Shape = EnumValue "System.StringComparison" } ] when other.Shape = StringValue ->
        if mode &&& 1L = 0L then Some { Expr = eqExpr receiver other; Shape = int32Shape }
        else
            let lower (v: LoweredExpr) = { v with Expr = ignoreCaseFold mode v.Expr }
            Some { Expr = eqExpr (lower receiver) (lower other); Shape = int32Shape }
    // StartsWith / EndsWith / IndexOf with a StringComparison: the ordinal ones are the plain
    // calls; the IgnoreCase ones (odd values) compare lower-cased.
    | ("StartsWith" | "EndsWith" | "IndexOf"), StringValue, [ needle; { Expr = HL.Lit(HL.LInt mode); Shape = EnumValue "System.StringComparison" } ] ->
        let lower (e: HL.Expr) = if mode &&& 1L = 1L then ignoreCaseFold mode e else e
        let r, n = lower receiver.Expr, lower (charOrString needle)
        match name with
        | "StartsWith" -> Some { Expr = call "fsharp_string_starts_with" [ r; n ]; Shape = int32Shape }
        | "EndsWith" -> Some { Expr = call "fsharp_string_ends_with" [ r; n ]; Shape = int32Shape }
        | _ -> Some { Expr = untagFromHiddenSlot "int64" (call "fsharp_string_index_of" [ r; n; dwTaggedInt (intLit 0L) ]); Shape = int32Shape }
    | "IndexOf", StringValue, [ needle; start; { Expr = HL.Lit(HL.LInt mode); Shape = EnumValue "System.StringComparison" } ] ->
        let lower (e: HL.Expr) = if mode &&& 1L = 1L then ignoreCaseFold mode e else e
        Some
            { Expr = untagFromHiddenSlot "int64" (call "fsharp_string_index_of" [ lower receiver.Expr; lower (charOrString needle); dwTaggedInt (idx start) ])
              Shape = int32Shape }
    // Insert / Remove: an index outside the string throws, as in .NET.
    | ("Insert" | "Remove"), StringValue, (first :: rest)
        when (match name, rest with
              | "Insert", [ t ] -> t.Shape = StringValue
              | "Remove", ([] | [ _ ]) -> true
              | _ -> false) ->
        let sId, aId, bId = freshIdent "edit_s", freshIdent "edit_a", freshIdent "edit_b"
        let sv, a, b = HL.Var sId, HL.Var aId, HL.Var bId
        let len = fsharpStringLengthValue sv
        let sub x y = call "fsharp_string_substring" [ sv; dwTaggedInt x; dwTaggedInt y ]
        let outOfRange = throwExn ArgumentOutOfRangeChain (stringLit "Index and count must refer to a location within the string.")
        let body, test =
            match name, rest with
            | "Insert", _ ->
                strConcat (strConcat (sub (intLit 0L) a) b) (sub a len), HL.Op(ICmp(W64, Gt), [ a; len ])
            | _, [] -> sub (intLit 0L) a, HL.Op(ICmp(W64, Ge), [ a; len ])
            | _ -> strConcat (sub (intLit 0L) a) (sub (rawAdd a b) len), HL.Op(ICmp(W64, Gt), [ rawAdd a b; len ])
        let second =
            match name, rest with
            | "Insert", [ text ] -> text.Expr
            | _, [ count ] -> idx count
            | _ -> intLit 0L
        Some
            { Expr =
                HL.Let(
                    [ sId ], receiver.Expr,
                    HL.Let(
                        [ aId ], idx first,
                        HL.Let(
                            [ bId ], second,
                            HL.IfRawBool(
                                HL.Op(IOr W64, [ rawLt a (intLit 0L); HL.Op(IOr W64, [ (if name = "Remove" && not rest.IsEmpty then rawLt b (intLit 0L) else intLit 0L); test ]) ]),
                                outOfRange,
                                body))))
              Shape = StringValue }
    | "Substring", StringValue, [ start ] ->
        Some { Expr = call "fsharp_string_substring" [ receiver.Expr; dwTaggedInt start.Expr; dwTaggedInt (fsharpStringLengthValue receiver.Expr) ]; Shape = StringValue }
    | "Substring", StringValue, [ start; len ] ->
        let endIndex = HL.Op(IAdd W64, [ start.Expr; len.Expr ])
        Some { Expr = call "fsharp_string_substring" [ receiver.Expr; dwTaggedInt start.Expr; dwTaggedInt endIndex ]; Shape = StringValue }
    | "ToCharArray", StringValue, [] -> Some { Expr = lowerStringToArrayValue receiver; Shape = ArrayValue CharValue }
    | ("ToLower" | "ToLowerInvariant"), StringValue, [] ->
        Some { Expr = StringOps.caseConversion StringOps.FSharpStringToLower receiver.Expr; Shape = StringValue }
    | ("ToUpper" | "ToUpperInvariant"), StringValue, [] ->
        Some { Expr = StringOps.caseConversion StringOps.FSharpStringToUpper receiver.Expr; Shape = StringValue }
    | "Trim", StringValue, [] -> Some { Expr = call "fsharp_string_trim" [ receiver.Expr ]; Shape = StringValue }
    | "TrimStart", StringValue, [] -> Some { Expr = call "fsharp_string_trim_start" [ receiver.Expr ]; Shape = StringValue }
    | "TrimEnd", StringValue, [] -> Some { Expr = call "fsharp_string_trim_end" [ receiver.Expr ]; Shape = StringValue }
    | "StartsWith", StringValue, [ prefix ] ->
        Some { Expr = call "fsharp_string_starts_with" [ receiver.Expr; charOrString prefix ]; Shape = int32Shape }
    | "EndsWith", StringValue, [ suffix ] ->
        Some { Expr = call "fsharp_string_ends_with" [ receiver.Expr; charOrString suffix ]; Shape = int32Shape }
    | "Contains", StringValue, [ needle ] ->
        Some { Expr = jsBoolToRaw (call "fsharp_string_contains" [ receiver.Expr; charOrString needle ]); Shape = int32Shape }
    | "Replace", StringValue, [ search; replacement ] ->
        Some { Expr = call "fsharp_string_replace" [ receiver.Expr; charOrString search; charOrString replacement ]; Shape = StringValue }
    | "IndexOf", StringValue, [ needle ] ->
        Some { Expr = untagFromHiddenSlot "int64" (call "fsharp_string_index_of" [ receiver.Expr; charOrString needle; dwTaggedInt (intLit 0L) ]); Shape = int32Shape }
    | "IndexOf", StringValue, [ needle; start ] ->
        Some { Expr = untagFromHiddenSlot "int64" (call "fsharp_string_index_of" [ receiver.Expr; charOrString needle; dwTaggedInt start.Expr ]); Shape = int32Shape }
    | "ToString", StringValue, [] -> Some receiver
    // `x.ToString(CultureInfo.InvariantCulture)` on a float is the same text as F#'s `string x`
    // (both are .NET's shortest round-trip "G" in the invariant culture).
    | "ToString", (FloatValue | RawFloat64Value), [ _ ]
        when (match rawArgExprs |> List.map stripWrappers with
              | [ Call(None, m, _, _, []) ] ->
                  m.CompiledName = "get_InvariantCulture"
                  && (m.DeclaringEntity |> Option.exists (fun e -> e.FullName = "System.Globalization.CultureInfo"))
              | _ -> false) ->
        match tryFSharpStringOfValue receiver with
        | Some expr -> Some { Expr = expr; Shape = StringValue }
        | None -> None
    | "ToString", _, [] ->
        match tryFSharpStringOfValue receiver with
        | Some expr -> Some { Expr = expr; Shape = StringValue }
        | None -> None
    // String.Split, every overload: the separator is a char, a char[], a string or a string[]
    // (the resolved overload's first parameter), then an optional count and StringSplitOptions.
    // fsharp_string_split_dotnet does what .NET does; a constant char set with neither a count nor
    // TrimEntries keeps the inline loop of lowerStringSplitCharsValue.
    | "Split", StringValue, _ when not rawArgExprs.IsEmpty ->
        let types =
            if parameterTypes.Length = args.Length then parameterTypes
            else rawArgExprs |> List.map (fun a -> typeDefinitionName a.Type)
        let typed = List.zip types (List.zip args rawArgExprs)
        let argOf (typeName: string) = typed |> List.tryPick (fun (t, a) -> if t = typeName then Some a else None)
        let count = argOf "System.Int32" |> Option.map fst
        let options = argOf "System.StringSplitOptions" |> Option.map fst
        let optionsLit =
            match options with
            | None -> Some 0L
            | Some { Expr = HL.Lit(HL.LInt n) } -> Some n
            | Some _ -> None
        let separator =
            match types, rawArgExprs with
            | ("System.Char[]" | "System.Char") :: _, sepExpr :: _ ->
                match tryCharSeparatorCodes sepExpr with
                | Some codes when count.IsNone && (optionsLit = Some 0L || optionsLit = Some 1L) -> Choice1Of2 codes
                | Some codes ->
                    let text = String(codes |> List.map (fun c -> char c) |> Array.ofList)
                    Choice2Of2(Some(2L, stringLit text))
                | None when types.Head = "System.Char" -> Choice2Of2(Some(2L, charOrString args.Head))
                | None -> Choice2Of2(Some(2L, call "fsharp_string_from_char_array" [ args.Head.Expr ]))
            | "System.String" :: _, _ -> Choice2Of2(Some(0L, args.Head.Expr))
            | "System.String[]" :: _, _ when args.Head.Shape = ArrayValue StringValue -> Choice2Of2(Some(1L, args.Head.Expr))
            | _ -> Choice2Of2 None
        match separator with
        | Choice1Of2 codes -> Some(lowerStringSplitCharsValue receiver codes (optionsLit = Some 1L))
        | Choice2Of2 None -> None
        | Choice2Of2(Some(mode, sepExpr)) ->
            let countId, optionsId = freshIdent "split_count", freshIdent "split_options"
            let countExpr = count |> Option.map idx |> Option.defaultValue (intLit (int64 Int32.MaxValue))
            let optionsExpr = options |> Option.map (fun o -> o.Expr) |> Option.defaultValue (intLit 0L)
            let split =
                copyStringArrayResultToFSharpArrayValue
                    (call "fsharp_string_split_dotnet"
                        [ receiver.Expr
                          sepExpr
                          HL.Op(IOr W64, [ intLit (mode <<< 4); HL.Var optionsId ])
                          HL.Var countId ])
                    (JsArrayValue StringValue)
            // .NET's argument checks: a negative count, options other than None /
            // RemoveEmptyEntries / TrimEntries.
            let checkedSplit =
                HL.IfRawBool(
                    rawLt (HL.Var countId) (intLit 0L),
                    throwExn ArgumentOutOfRangeChain (stringLit "Count cannot be less than zero. (Parameter 'count')"),
                    HL.IfRawBool(
                        HL.Op(ICmp(W64, Ne), [ HL.Op(IAnd W64, [ HL.Var optionsId; intLit -4L ]); intLit 0L ]),
                        throwExn ArgumentChain (stringLit "Value of flags is invalid. (Parameter 'options')"),
                        split.Expr))
            Some
                { Expr = HL.Let([ countId ], countExpr, HL.Let([ optionsId ], optionsExpr, checkedSplit))
                  Shape = split.Shape }
    | _ -> None

/// `System.{Int32,Int64,Double,...}.TryParse s` used in a tuple context. F#'s auto-tupling of the
/// out parameter makes the call's TYPE `bool * T`, which is exactly how the checker reports it -
/// so the recovery is entirely type-driven, and it hands off to the SAME shared parse emitters the
/// legacy front-end's `tryLowerTryParseParts` uses.
and private tryLowerTypedNumericTryParse env (e: FSharpExpr) (name: string) (args: FSharpExpr list) : LoweredExpr option =
    if name <> "TryParse" then None else
    match shapeOf env e with
    | TupleValue [ okShape; valueShape ] when okShape = int32Shape ->
        match args |> List.filter (isUnitExpr >> not) with
        | strExpr :: rest when valueShape = FloatValue || valueShape = RawFloat64Value ->
            let strArg = valueOf env strExpr
            let styles = floatParseStylesOf (rest |> List.filter isNumberStylesExpr |> List.map (valueOf env))
            Some
                { Expr =
                    lowerFloatTryParseValue strArg.Expr styles valueShape (fun ok value ->
                        fsharpTupleNewWithMask
                            [ ok; aggregateSlotExprForShape valueShape value ]
                            [ false; aggregateSlotIsGcRoot valueShape ])
                  Shape = TupleValue [ int32Shape; valueShape ] }
        | (strExpr :: _) as realArgs ->
            let strArg = valueOf env strExpr
            let isFloat = (valueShape = FloatValue || valueShape = RawFloat64Value)
            // Legacy convention: a 3-argument integer TryParse (value, NumberStyles, culture) is
            // the HexNumber idiom and parses base 16.
            let radix = if (not isFloat) && realArgs.Length >= 3 then Some(intLit 16L) else None
            let parsedValue =
                if isFloat then
                    let raw = fsharpValueToRawFloat64BitsExpr strArg.Expr
                    if valueShape = RawFloat64Value then raw else boxRawFloat64Bits raw
                else fsharpIntegerParseRawExpr strArg.Expr radix
            let explicitOk =
                if isFloat then Some(fsharpFloatParseOkRawExpr strArg.Expr)
                else Some(fsharpIntegerParseOkRawExpr valueShape strArg.Expr radix)
            let parsedId = freshIdent "try_parse_value"
            let okId = freshIdent "try_parse_ok"
            let parsed = HL.Var parsedId
            let ok = HL.Var okId
            let okExpr = tryParseOkRawExpr explicitOk isFloat valueShape parsed
            let valueOnSuccess, valueOnFailure = tryParsePayloadExprs isFloat valueShape parsed
            Some
                { Expr =
                    HL.Let(
                        [ parsedId ], parsedValue,
                        HL.Let(
                            [ okId ], okExpr,
                            fsharpTupleNewWithMask
                                [ ok; aggregateSlotExprForShape valueShape (HL.IfRawBool(ok, valueOnSuccess, valueOnFailure)) ]
                                [ false; aggregateSlotIsGcRoot valueShape ]))
                  Shape = TupleValue [ int32Shape; valueShape ] }
        | [] -> None
    | _ -> None

// ---------------------------------------------------------------------------
// AGGREGATES - the conventions the code above implements.
//
// Every ordinary record and every ordinary DU is a COMPACT, INDEX-addressed packed aggregate
// (hidden slots are only for the one shared DOM record, which this front-end refuses).
// Allocation always goes through a GC-root-MASKED constructor. Bit i of the mask tells the
// collector to trace slot i; a wrong mask is not a wrong answer, it is heap corruption that
// surfaces much later. The mask is DERIVED, once, in LayoutEmit:
//     shapeIsGcRoot -> aggregateSlotIsGcRoot / compactRecordFieldSlotRoots -> aggregateSlotOrder
//       -> fsharpAggregateRootMask -> ...CtorWithMask
//
//   record : fsharp_record_new:<Name>:gc=<mask>   slots in `recordLayoutOfType` order
//   union  : fsharp_union_new:<U>:<C>:gc=<mask>   (smi tag :: slots); slot 0 is the tag and is
//            NEVER a root; the case's fields follow in `unionCaseLayoutOf` order
//   tuple  : fsharp_tuple_new:gc=<mask>           elems
//   list   : fsharp_list_cons:gc=<mask>           [head; tail]; nil is the immediate 0
//   array  : fsharp_array_new:gc=<mask>           elems (byte arrays have their own ctor)
//
// SLOT REPRESENTATION (LayoutEmit: EXACT INTEGERS states the invariant behind it):
//   record / union / class field, and the cells this front-end introduces
//       int / enum / char / bool up to 32 bits   one RAW slot (not a root)
//       int64 / uint64, raw float                two RAW slots, low half first (not roots)
//       tagged float                             a boxed number (a root)
//       reference                                as it is (a root)
//     a record too wide for the 32-bit mask is laid out references first, or - with more than
//     31 references - with every slot scanned and its scalars in scanned-slot form
//   tuple / list / option / result / array element
//       int up to 32 bits   RAW slot;   int64 -> `scannedSlotInt`, raw float -> boxed (roots)
//   ResizeArray / Dictionary / HashSet / Stack element (a JS array: every slot scanned)
//       any integer -> `scannedSlotInt`; raw float -> boxed
//   closure capture, module-level value, `obj`   see CAPTURES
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
//     therefore be bound after it, and a value whose initialiser calls such a function after
//     THAT - so the bindings are emitted in alternating function/value layers (see LAYERING in
//     `buildEntryMain`).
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
        // A write keeps the value too: a `do` (or a function) may be all that assigns it, and the
        // assignment needs its slot even where nothing reachable reads it.
        | ValueSet(v, _) -> note v
        | Call(_, mfv, _, _, _) -> note mfv
        | CallWithWitnesses(_, mfv, _, _, _, _) -> note mfv
        | _ -> ()
        for sub in e.ImmediateSubExpressions do
            walk sub
    walk expr
    found

/// One step of a file's static initialisation, in source order: a module-level value binding
/// (its initialiser is the binding's body) or a `do`.
type private ModuleInitItem =
    | InitValue of FSharpMemberOrFunctionOrValue
    | InitDo of FSharpExpr

/// Can evaluating this module-level initialiser have an effect besides allocating its result?
/// Conservative: constants, reads, lambdas (their bodies do not run) and constructors of such
/// are pure; any call, application, object construction or assignment may not be.
let rec private initialiserIsPure (e: FSharpExpr) : bool =
    match e with
    | DebugPoint(_, inner) | Coerce(_, inner) -> initialiserIsPure inner
    | Const _ | Value _ | Lambda _ | TypeLambda _ | DefaultValue _ | BaseValue _ | ThisValue _ -> true
    | NewTuple(_, args) | NewRecord(_, args) | NewUnionCase(_, _, args) | NewArray(_, args)
    | NewAnonRecord(_, args) -> List.forall initialiserIsPure args
    | Let((_, bound, _), body) -> initialiserIsPure bound && initialiserIsPure body
    | _ -> false

let private buildEntryMainCore (persistentModule: bool) (entryName: string) (args: HL.Expr list) : HL.Expr =
    let results = TypedFrontend.parseAndCheckFSharpMany (getSourcePaths ())
    // Entry-local shape metadata and generated functions are owned by buildEntryMain.
    let env = { Vars = Dictionary<_, _>(symbolIdentity)
                TopValues = Dictionary<_, _>(HashIdentity.Structural)
                // The module record: a heap record (built here or kept in the world).
                Globals = freshIdent "module_values" |> Ident.withKind ValueKind.Value
                TopFunctions = Dictionary<_, _>(HashIdentity.Structural)
                Specializations = Dictionary<_, _>(HashIdentity.Structural)
                Pending = Queue<_>()
                TypeInst = []
                Lambdas = Dictionary<_, _>(symbolIdentity)
                LambdaUsedAsValue = HashSet<_>(symbolIdentity)
                Arities = Dictionary<_, _>(symbolIdentity)
                Targets = []
                This = None
                Handlers = []
                SpecNames = HashSet<string>()
                CaptureShapes = Dictionary<_, _>()
                Cells = HashSet<_>(symbolIdentity)
                CellRequests = HashSet<_>(symbolIdentity)
                KnownTypes = Dictionary<_, _>(symbolIdentity) }
    // USER-DEFINED EQUALITY: the type's own Equals / GetHashCode, called as corpus members. In the
    // Equals call the argument is known to be of the type itself (KNOWN ARGUMENT TYPES), which is
    // how its `match other with :? T as o` is decided.
    let userMember (ty: FSharpType) (name: string) (argCount: int) =
        let ent = ty.TypeDefinition
        let candidates =
            ent.MembersFunctionsAndValues
            |> Seq.filter (fun m ->
                (try m.CompiledName = name && m.IsOverrideOrExplicitInterfaceImplementation && m.IsInstanceMember with _ -> false)
                && (m.CurriedParameterGroups |> Seq.sumBy (fun g -> g |> Seq.filter (fun p -> not (isUnitType p.Type)) |> Seq.length)) = argCount)
            |> List.ofSeq
        match candidates with
        | [ m ] when env.TopFunctions.ContainsKey(topKey m) -> m, env.TopFunctions[topKey m]
        | [ _ ] -> failwithf "typed-lower: %s.%s has no body this lowering can see" (entityName ent) name
        | _ -> failwithf "typed-lower: %s defines its own equality, but no single %s override to call" (entityName ent) name
    let userCall (ty: FSharpType) (m: FSharpMemberOrFunctionOrValue) (ps: FSharpMemberOrFunctionOrValue list list, body: FSharpExpr) (values: HL.Expr list) (known: (int * FSharpType) list) =
        let typeArgs = if m.GenericParameters.Count = ty.GenericArguments.Count then List.ofSeq ty.GenericArguments else []
        let spec = specializationIdentKnown env body m typeArgs known
        let mutable remaining = values
        let args =
            ps |> List.collect id |> List.map (fun p ->
                if isUnitType p.FullType then unitLit
                else
                    let v = remaining.Head
                    remaining <- remaining.Tail
                    v)
        HL.PlainClosureCall(HL.Var spec, args)
    customEqualityCall <- fun ty a b ->
        let m, decl = userMember ty "Equals" 1
        let flat = fst decl |> List.collect id
        let otherIndex = flat |> List.findIndexBack (fun p -> not (isUnitType p.FullType))
        userCall ty m decl [ a; b ] [ (otherIndex, ty) ]
    customHashCall <- fun ty v ->
        let m, decl = userMember ty "GetHashCode" 0
        HL.Op(IAnd W64, [ userCall ty m decl [ v ] []; intLit 0x7FFFFFFFL ])

    // Collect every top-level binding by SYMBOL, and the module's initialisation in FILE order:
    // each value binding and each `do` (an InitAction) with the index of the file it is in.
    let tops = ResizeArray<FSharpMemberOrFunctionOrValue * FSharpMemberOrFunctionOrValue list list * FSharpExpr>()
    let initOrder = ResizeArray<int * ModuleInitItem>()
    let fileOfTop = Dictionary<TopKey, int>(HashIdentity.Structural)
    let rec collect (fileIndex: int) (d: FSharpImplementationFileDeclaration) =
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do collect fileIndex s
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) ->
            if not mfv.IsCompilerGenerated then
                tops.Add(mfv, ps, body)
                fileOfTop[topKey mfv] <- fileIndex
                initOrder.Add(fileIndex, InitValue mfv)
        | FSharpImplementationFileDeclaration.InitAction e -> initOrder.Add(fileIndex, InitDo e)

    results.AssemblyContents.ImplementationFiles
    |> Seq.iteri (fun fileIndex file ->
        for decl in file.Declarations do
            collect fileIndex decl)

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
    //    // A module-level `let x = ..` with no parameters. A parameterless MEMBER (a static property)
    // is not one: it is re-evaluated at every use, so it stays a (nullary) function.
    let isValueBinding (mfv: FSharpMemberOrFunctionOrValue, ps: FSharpMemberOrFunctionOrValue list list, _) =
        (ps |> List.collect id |> List.isEmpty) && not mfv.IsMember
    let valueBindings, functionBindings = tops |> List.ofSeq |> List.partition isValueBinding
    for (mfv, ps, body) in functionBindings do
        env.TopFunctions[topKey mfv] <- (ps, body)

    // The dependency graph, at SYMBOL level. It is used for two things that do not care about
    // instantiations: which top-level VALUES are live, and where each binding has to be bound.
    let topSymbols = HashSet<TopKey>()
    for (mfv, _, _) in tops do topSymbols.Add(topKey mfv) |> ignore

    let deps = Dictionary<TopKey, HashSet<TopKey>>()
    for (mfv, _, body) in tops do
        // A function that is lowered as a runtime builtin has no body as far as this
        // compilation is concerned, so nothing it mentions is kept alive by it.
        deps[topKey mfv] <-
            if (tryUnicodeUcdBuiltin mfv).IsSome then HashSet<TopKey>()
            else referencedTops topSymbols body

    let live = HashSet<TopKey>()
    let rec visit key =
        if live.Add key then
            match deps.TryGetValue key with
            | true, ds -> for d in ds do visit d
            | _ -> ()
    visit (topKey entryMfv)

    // MODULE INITIALISATION (FILE TRIGGERS). The corpus is a library, and .NET initialises a
    // library file as a whole - every value binding and every `do` of the file, in source order -
    // the first time one of the file's values is read. Calling one of its functions does not.
    // So a file whose values the entry reaches is TRIGGERED: its `do` bindings run, and so does
    // every value initialiser of it that can have an effect, whether or not anything reads the
    // value (a `do` that fills a mutable function slot, as Paint.fs does for SVG rendering, is
    // the case that matters). What they reach is live in turn and may trigger further files, so
    // this runs to a fixed point. A value initialiser that cannot have an effect (constants,
    // lambdas, constructors of such) is still left out when nothing reads it.
    let isStoredValue (mfv: FSharpMemberOrFunctionOrValue, _, body: FSharpExpr) =
        not (not mfv.IsMutable
             && (match stripWrappers body with
                 | Const(value, ty) -> not (isNull value) && isRawIntegerShape (shapeOfFSharpType ty)
                 | _ -> false))
    let valueByKey = Dictionary<TopKey, _>(HashIdentity.Structural)
    for (mfv, _, _) as b in valueBindings do valueByKey[topKey mfv] <- b
    let liveFromEntry = HashSet<TopKey>(live, HashIdentity.Structural)
    let triggered = HashSet<int>()
    let mutable changed = true
    while changed do
        changed <- false
        let newlyTriggered =
            valueBindings
            |> List.choose (fun ((mfv, _, _) as b) ->
                let key = topKey mfv
                if live.Contains key && isStoredValue b then
                    match fileOfTop.TryGetValue key with
                    | true, f when not (triggered.Contains f) -> Some f
                    | _ -> None
                else None)
            |> List.distinct
        for f in newlyTriggered do
            triggered.Add f |> ignore
            changed <- true
            for (fileIndex, item) in initOrder do
                if fileIndex = f then
                    match item with
                    | InitDo e -> for d in referencedTops topSymbols e do visit d
                    | InitValue mfv ->
                        match valueByKey.TryGetValue(topKey mfv) with
                        | true, (_, _, body) when not (initialiserIsPure body) -> visit (topKey mfv)
                        | _ -> ()
    if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_INIT_REPORT" = "1" then
        let files = results.AssemblyContents.ImplementationFiles |> Seq.map (fun f -> f.FileName) |> Array.ofSeq
        let where (r: FSharp.Compiler.Text.range) = sprintf "%s:%d" (System.IO.Path.GetFileName r.FileName) r.StartLine
        for (fileIndex, item) in initOrder do
            let state = if triggered.Contains fileIndex then "triggered" else "not-triggered"
            match item with
            | InitDo e -> eprintfn "[typed-init] do %s file=%s %s" (where e.Range) (System.IO.Path.GetFileName files[fileIndex]) state
            | InitValue mfv ->
                match valueByKey.TryGetValue(topKey mfv) with
                | true, (_, _, body) ->
                    eprintfn "[typed-init] value %s %s file=%s %s live=%b read-from-entry=%b pure=%b mutable=%b"
                        mfv.FullName (where mfv.DeclarationLocation) (System.IO.Path.GetFileName files[fileIndex]) state
                        (live.Contains(topKey mfv)) (liveFromEntry.Contains(topKey mfv)) (initialiserIsPure body) mfv.IsMutable
                | _ -> ()

    // `tops` is in FILE order (ImplementationFiles and their declarations both are), and file
    // order is the order F# initialises module-level values in.
    let liveValues = valueBindings |> List.filter (fun (mfv, _, _) -> live.Contains(topKey mfv))

    // MODULE-LEVEL VALUES. Every live value has a slot in ONE record, the module record, which is
    // built empty before anything else; the corpus functions - all of them one LetRec group - read
    // a value from its slot; and the values are initialised by statements that run after the
    // functions are bound, in FILE order, which is the order F# initialises a module in (`tops`
    // is in file order: ImplementationFiles and their declarations both are).
    //
    //     let module_values = record of N empty slots
    //     let rec <every corpus function, every generated function>
    //     module_values.[0] <- <initialiser 0>      // may call any function
    //     module_values.[1] <- <initialiser 1>      // may read value 0
    //     ...
    //     <entry call>
    //
    // This replaces alternating function / value LAYERS (a function's layer was the highest
    // layer of any value it read). Layers put functions in nested LetRec groups, and a closure
    // inside a function of an inner group that referred to a function of an outer group could
    // not be closure-converted ("..._closbox used but not defined"): the four shaper rows. With
    // one group there is no inner and outer; a function captures one variable, the record,
    // whatever it reads; and a mutable module-level value is a slot write, not a boxed variable.
    //
    // An immutable value whose initialiser is an integer literal is not stored at all: every read
    // is the literal. (Code with only such values - a display-list `render` - then needs no module
    // record, and therefore no allocation and no runtime: the artifact path runs it bare.)
    let isLiteralConstant (mfv: FSharpMemberOrFunctionOrValue, _, body: FSharpExpr) =
        not mfv.IsMutable
        && (match stripWrappers body with
            | Const(value, ty) -> not (isNull value) && isRawIntegerShape (shapeOfFSharpType ty)
            | _ -> false)
    let constantValues, liveValues = liveValues |> List.partition isLiteralConstant
    // The slot-to-body map is reset at the entry boundary, including after a failed lowering.
    constantValues
    |> List.iteri (fun i (mfv, _, body) ->
        env.TopValues[topKey mfv] <- -1 - i
        topConstantBodies[-1 - i] <- body)
    liveValues |> List.iteri (fun i (mfv, _, _) -> env.TopValues[topKey mfv] <- i)

    // The values are lowered under the empty instantiation (they are monomorphic by
    // construction). Lowering them may reach generic functions, which queues specializations.
    // Lower one body. If the pass finds a mutable local captured by a closure value, the local
    // has to be a ref cell from its `let` onwards, so the whole body is lowered again with it
    // marked (`Env.Cells` only grows, so this terminates). Re-lowering is what every generic
    // function already goes through, once per instantiation.
    let rec lowerWithCells (body: FSharpExpr) =
        env.CellRequests.Clear()
        let lowered = lower env body
        if env.CellRequests.Count = 0 then lowered
        else
            for v in List.ofSeq env.CellRequests do
                env.Cells.Add v |> ignore
            lowerWithCells body

    env.TypeInst <- []
    // The initialisation statements in FILE order: a stored value's slot write, or a `do` of a
    // triggered file, which runs for its effect (it may write any slot, read any earlier value
    // and call any function).
    let storedValues = HashSet<TopKey>(liveValues |> Seq.map (fun (mfv, _, _) -> topKey mfv), HashIdentity.Structural)
    let initStatements =
        initOrder
        |> Seq.choose (fun (fileIndex, item) ->
            match item with
            | InitValue mfv when storedValues.Contains(topKey mfv) ->
                let (_, _, body) = valueByKey[topKey mfv]
                let shape = shapeOfIn env mfv.FullType
                let lowered = lowerWithCells body
                // The variable is captured by every function that reads the value (see CAPTURES).
                let stored = if isRawScalarShape shape then scalarCellNew shape lowered else lowered
                Some(moduleSlotSet env env.TopValues[topKey mfv] stored)
            | InitDo e when triggered.Contains fileIndex -> Some(HL.Seq(lowerWithCells e, unitLit))
            | _ -> None)
        |> List.ofSeq

    // Seed the worklist with the entry, then drain it. DCE is now a CONSEQUENCE of the worklist:
    // a function that is never called at any instantiation is never lowered.
    let entryIdent = specializationIdent env (let (_, _, b) = entry.Value in b) entryMfv []

    let loweredFns = ResizeArray<Specialization * (Ident.Ident * HL.Params * 'a option * HL.Expr)>()
    while env.Pending.Count > 0 do
        let spec = env.Pending.Dequeue()
        if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_TRACE_SPECS" = "1" then
            eprintfn "[typed-lower-spec] %s" (Ident.toLabel spec.Ident)
        env.TypeInst <- spec.Inst
        // Curried groups are flattened; the `unit` parameter is kept (call sites are lined up
        // with the declaration by `corpusCallArgs`).
        let paramIds =
            spec.Params
            |> List.collect id
            |> List.map (bindSourceValue env)
        // A constructor body runs against the object `lowerNewObject` allocated, which it
        // receives as an extra leading parameter and sees as FCS's `ThisValue`.
        let paramIds =
            if spec.Mfv.IsConstructor then
                let thisId = freshOfShape "this" (ClassValue("", []))
                env.This <- Some thisId
                thisId :: paramIds
            else
                env.This <- None
                paramIds
        env.KnownTypes.Clear()
        let flatParams = spec.Params |> List.collect id
        for (i, t) in spec.KnownParams do env.KnownTypes[flatParams[i]] <- t
        let body = lowerWithCells spec.Body
        env.This <- None
        env.KnownTypes.Clear()
        loweredFns.Add(spec, (returning (shapeOfIn env spec.Body.Type) spec.Ident, HL.Params.plain paramIds, None, body))
    env.TypeInst <- []

    if gaps.Count > 0 then
        let distinct = gaps |> Seq.distinct |> List.ofSeq
        eprintfn "[typed-gaps] %d unsupported construct(s) reachable from '%s':" distinct.Length entryName
        for g in distinct do
            eprintfn "[typed-gaps]   %s" g
        failwithf "typed-lower: %d unsupported construct(s) (JS_FSHARP_TYPED_COLLECT_GAPS=1)" distinct.Length

    // The entry call, after the module's values have been initialised in file order.
    let mutable slotCount = liveValues.Length
    let initialiseThen (rest: HL.Expr) =
        List.foldBack (fun statement acc -> HL.Seq(statement, acc)) initStatements rest
    let entryCall = HL.PlainClosureCall(HL.Var entryIdent, args)
    // What the entry returns, as its definition's name states it.
    let entryResultKind =
        loweredFns
        |> Seq.tryPick (fun (spec, (name, _, _, _)) -> if spec.Ident = entryIdent then Some (Ident.kind name) else None)
        |> Option.defaultValue ValueNone
    // `PhysicalHash`: the identity table is one more slot of the module record, its lookup one
    // more function of the group.
    let tableInit =
        match structural.PhysicalHashFn with
        | None -> id
        | Some fnId ->
            let tableSlot = slotCount
            slotCount <- slotCount + 1
            let objId, cellId = freshOfShape "physical_hash_obj" UnknownValue, freshIdent "physical_hash_cell"
            let lookup = HL.Let([ cellId ], moduleSlotGet env tableSlot, physicalHashBody (HL.Var cellId) objId)
            structural.Defs.Add(fnId, HL.Params.plain [ objId ], None, lookup)
            fun (rest: HL.Expr) -> HL.Seq(moduleSlotSet env tableSlot (physicalHashCellNew ()), rest)
    // ONE group: the corpus functions, and the generated hash / equality / comparison / Set /
    // Map functions (which read nothing but their arguments).
    let fns = (loweredFns |> Seq.map snd |> List.ofSeq) @ List.ofSeq structural.Defs
    // Every slot of the module record is a reference (a scalar's slot holds its cell). With no
    // slot nothing reads the record, and it is not built.
    if slotCount = 0 && not persistentModule then HL.LetRec(fns, initialiseThen entryCall) else
    if not persistentModule then
        HL.Let(
            [ env.Globals ],
            fsharpRecordNewNamed "__FSharpModule" (List.replicate slotCount (intLit 0L)) (List.replicate slotCount true),
            HL.LetRec(fns, tableInit (initialiseThen entryCall)))
    else
    // PERSISTENT MODULE STATE. As in .NET, where a module's values live for the process, the
    // module record lives for the WORLD: it is kept in a context root (`EmbedderModuleRoot`, traced
    // by the collector and carried by world checkpoints), and the initialisers run at the world's
    // first call only. Later calls bind the same record; their mutable module values keep what
    // earlier calls wrote. The record is published only after every initialiser has run, so a
    // call whose initialisation throws leaves the world uninitialised and the next call starts
    // over. Its last slot holds a stamp of this entry (its name and its values): a record that
    // another compiled entry left in the same world is not this entry's, and is replaced.
    //
    // The functions live in the world too. The group's closures (one per function that is used
    // as a value, with what each captures: the module record, the others) are built at the first
    // call, and the entry's closure, which reaches all of them, is kept in the slot before the
    // stamp. A later call calls that closure and builds nothing; rebuilding the group was most of
    // what a call cost before its first statement.
    //
    //     let saved = ctx[EmbedderModuleRoot]
    //     let fresh = saved = 0 || saved.[stamp] <> STAMP
    //     if fresh then
    //         let module_values = <record of N + 1 empty slots + STAMP>
    //         let rec <every function>
    //         <initialisers>; module_values.[N] <- entry; ctx[EmbedderModuleRoot] <- module_values
    //         <entry call>
    //     else saved.[N] <args>
    let entrySlot = slotCount
    let slotCount = slotCount + 1
    let stampSlot = slotCount
    let stamp =
        let text =
            String.concat "\n"
                (entryName :: string slotCount
                 :: (liveValues |> List.map (fun (mfv, _, _) ->
                        let r = mfv.DeclarationLocation
                        sprintf "%s@%s:%d" mfv.FullName (System.IO.Path.GetFileName r.FileName) r.StartLine)))
        let mutable h = 2166136261u
        for c in text do
            h <- (h ^^^ uint32 c) * 16777619u
        int64 (h &&& 0x0FFFFFFFu) ||| 1L
    let stampValue = intLit (smi stamp)
    let rootSlot () = HL.Op(IAdd W64, [ runtimeBuiltin "CtxPtr" []; intLit Js.IR.RuntimeContextLayout.EmbedderModuleRoot ])
    let savedId = freshIdent "module_values_saved"
    let freshId = freshIdent "module_values_fresh"
    let saved = HL.Var savedId
    let isFresh =
        HL.IfRawBool(
            rawEq saved (intLit 0L),
            intLit 1L,
            HL.IfRawBool(
                rawEq (FieldOps.fieldGet FieldOps.FSharpCompactFieldGet saved (intLit (int64 stampSlot))) stampValue,
                intLit 0L,
                intLit 1L))
    let record =
        fsharpRecordNewNamed "__FSharpModule"
            (List.replicate slotCount (intLit 0L) @ [ stampValue ])
            (List.replicate (slotCount + 1) true)
    let publish =
        HL.Seq(
            moduleSlotSet env entrySlot (HL.Var entryIdent),
            HL.Seq(HL.Store(W64, rootSlot (), HL.Var env.Globals), intLit 0L))
    let savedEntryId = freshIdent "module_entry_saved"
    HL.Let(
        [ savedId ], HL.Load(W32, LoadKind.stated ValueKind.Value, rootSlot ()),
        HL.Let(
            [ freshId ], isFresh,
            HL.IfRawBool(
                rawEq (HL.Var freshId) (intLit 1L),
                HL.Let(
                    [ env.Globals ],
                    record,
                    HL.LetRec(fns, HL.Seq(tableInit (initialiseThen publish), entryCall))),
                HL.Let(
                    [ savedEntryId ],
                    FieldOps.fieldGet FieldOps.FSharpCompactFieldGet saved (intLit (int64 entrySlot)),
                    // A call of the entry's closure as a value: its result is what the entry's
                    // definition states it returns.
                    match entryResultKind with
                    | ValueSome kind -> statedAs kind (HL.PlainClosureCall(HL.Var savedEntryId, args))
                    | ValueNone -> HL.PlainClosureCall(HL.Var savedEntryId, args)))))

/// Entry point used by Program.fs `buildHighLangEntry`. Generated functions, FCS type
/// metadata, and custom-method dispatch are only needed while building the returned HL tree.
/// The shared emitter hooks restore themselves in withStructuralHooks, even on failure.
let rec buildEntryMain (entryName: string) (args: HL.Expr list) : HL.Expr =
    buildEntryMainWith false entryName args

/// `buildEntryMain`, with the module's values kept in the world across calls when
/// `persistentModule` (see PERSISTENT MODULE STATE): the module initialisers run at the world's
/// first call, as .NET runs them once per process.
and buildEntryMainWith (persistentModule: bool) (entryName: string) (args: HL.Expr list) : HL.Expr =
    jsInteropUsed <- false
    nominalTypes.Clear()
    topConstantBodies.Clear()
    gaps.Clear()
    structural <- newStructuralState ()
    customEqualityCall <- equalityOutsideLowering
    customHashCall <- hashOutsideLowering
    try withStructuralHooks (fun () -> buildEntryMainCore persistentModule entryName args)
    finally
        customEqualityCall <- equalityOutsideLowering
        customHashCall <- hashOutsideLowering
        nominalTypes.Clear()
        topConstantBodies.Clear()
        gaps.Clear()
        structural <- newStructuralState ()

// ---------------------------------------------------------------------------
// The whole-file harness (Program.fs WHOLE-FILE PATHS) needs two facts about the corpus besides
// the entry's code: which entry a file has, and its display-list constants.
// ---------------------------------------------------------------------------

let private topLevelDeclarations () =
    let results = TypedFrontend.parseAndCheckFSharpMany (getSourcePaths ())
    let found = ResizeArray<FSharpMemberOrFunctionOrValue * FSharpMemberOrFunctionOrValue list list * FSharpExpr>()
    let rec collect (d: FSharpImplementationFileDeclaration) =
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do collect s
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) ->
            if not mfv.IsCompilerGenerated then found.Add(mfv, ps, body)
        | FSharpImplementationFileDeclaration.InitAction _ -> ()
    for file in results.AssemblyContents.ImplementationFiles do
        for decl in file.Declarations do collect decl
    List.ofSeq found

/// Is there a top-level function (a binding with parameters) of this name?
let hasTopLevelFunction (name: string) =
    topLevelDeclarations ()
    |> List.exists (fun (mfv, ps, _) -> (mfv.CompiledName = name || mfv.DisplayName = name) && not (ps |> List.collect id |> List.isEmpty))

/// The value of a top-level `let name = <int64 literal>`, if the corpus has one.
let topLevelInt64Constant (name: string) : int64 option =
    topLevelDeclarations ()
    |> List.tryPick (fun (mfv, ps, body) ->
        if mfv.DisplayName = name && (ps |> List.collect id |> List.isEmpty) then
            match stripWrappers body with
            | Const((:? int64 as value), _) -> Some value
            | _ -> None
        else None)

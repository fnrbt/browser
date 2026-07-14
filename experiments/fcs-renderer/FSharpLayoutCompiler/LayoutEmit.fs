/// Shared HighLang emission for BOTH F# front-ends (the legacy untyped one in Program.fs and
/// the typed FCS one in TypedLower.fs).
///
/// This is a PURE EXTRACTION from Program.fs - every function below was moved verbatim, and
/// Program.fs now calls these rather than keeping copies. The point is the GC ROOT MASK:
/// aggregates are allocated by mask-carrying constructors (`fsharp_record_new:<N>:gc=<mask>`),
/// where bit i of the mask tells the collector to trace slot i. A wrong mask is not a wrong
/// answer, it is heap corruption that surfaces much later. Having exactly ONE derivation
/// (`aggregateSlotIsGcRoot` -> `fsharpAggregateRootMask` -> `fsharpAggregateCtorWithMask`)
/// used by both front-ends makes it structurally impossible for them to drift apart on it.
module FSharpLayoutCompiler.LayoutEmit

open Js.IR
open Js.IR.Types
open FSharpLayoutCompiler.LayoutShapes

module HL = Js.IR.HighLang

// ---------------------------------------------------------------------------
// Literals and builtin wrappers
// ---------------------------------------------------------------------------

/// Tagged small integer.
let smi (value: int64) = (value <<< 3) ||| Js.IR.Types.Tag.Smi

let intLit value = HL.Lit(HL.LInt value)
let stringLit value = HL.Lit(HL.LString value)

let call name args = HL.fsharpFrontendBuiltin name args
let fsharpBuiltin name args = HL.fsharpBuiltin name args
let javaScriptInteropBuiltin name args = HL.javaScriptFrontendBuiltin name args
let sharedAbiBuiltin name args = HL.sharedAbiBuiltin name args
let runtimeBuiltin name args = HL.runtimeBuiltin name args

let fsharpFieldGet op receiver index = HL.fsharpFieldGet op receiver (intLit index)
let fsharpFieldSet op receiver index value = HL.fsharpFieldSet op receiver (intLit index) value

// ---------------------------------------------------------------------------
// Hidden-slot access (inline-cache indices are allocated from one global counter)
// ---------------------------------------------------------------------------

let mutable hiddenSlotICNextIndex = -1L

let hiddenSlotGet obj slot =
    hiddenSlotICNextIndex <- hiddenSlotICNextIndex + 1L
    if hiddenSlotICNextIndex < 65536L then
        sharedAbiBuiltin "hidden_slot_get_ic" [ obj; intLit slot; intLit hiddenSlotICNextIndex ]
    else
        sharedAbiBuiltin "hidden_slot_get" [ obj; intLit slot ]

let hiddenSlotSet obj slot value =
    sharedAbiBuiltin "hidden_slot_set" [ obj; intLit slot; value ]

// ---------------------------------------------------------------------------
// THE GC ROOT MASK. One derivation, used by both front-ends.
// ---------------------------------------------------------------------------

/// Does a value of this shape need to be traced by the collector?
/// Scalars stored unboxed (ints, enums, chars, raw float bits) do not; everything that is a
/// heap reference does.
let shapeIsGcRoot =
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
    | ResultValue _
    | ChoiceValue _
    | LazyValue _
    | TupleValue _
    | ArrayValue _
    | Array2DValue _
    | JsArrayValue _
    | ResizeArrayValue _
    | DictionaryValue _
    | HashSetValue _
    | StackValue _
    | StringBuilderValue
    | AssemblyValue
    | MemoryStreamValue
    | CompressionStreamValue
    | ResourceStreamValue
    | ClassValue _
    | ArrayBackedListValue _
    | ListValue _
    | MapValue
    | TypedMapValue _
    | StaticStringMapValue _
    | FunctionValue _
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue
    | RegexMatchValue
    | RegexGroupValue -> true

/// Root-ness of a value once it is STORED IN AN AGGREGATE SLOT.
/// Note the RawFloat64Value case: raw float bits are not a root as a bare value, but they are
/// BOXED on the way into an aggregate slot, so the slot does hold a traceable reference.
let aggregateSlotIsGcRoot shape =
    match shape with
    | RawFloat64Value -> true
    | _ -> shapeIsGcRoot shape

/// Pack per-field root flags into the mask: bit i is set iff slot i must be traced.
let fsharpAggregateRootMask (fieldIsRoot: bool list) =
    fieldIsRoot
    |> List.mapi (fun i isRoot -> if isRoot then 1L <<< i else 0L)
    |> List.fold (|||) 0L

/// Append the mask to the constructor name, e.g. "fsharp_record_new:Box:gc=5".
let fsharpAggregateCtorWithMask ctorName fieldIsRoot =
    sprintf "%s:gc=%X" ctorName (fsharpAggregateRootMask fieldIsRoot)

// ---------------------------------------------------------------------------
// Aggregate constructors, keyed by NAME so both front-ends can reach them.
// (Program.fs keeps thin wrappers that pull the name/fields out of its syntax-derived
//  RecordShape/UnionShape; TypedLower gets them from FSharpEntity.)
// ---------------------------------------------------------------------------

let fsharpTupleNewWithMask elems fieldIsRoot =
    fsharpBuiltin (fsharpAggregateCtorWithMask "fsharp_tuple_new" fieldIsRoot) elems

let fsharpTupleNew elems =
    fsharpTupleNewWithMask elems (List.replicate (List.length elems) true)

let fsharpListConsWithMask head tail headIsRoot =
    fsharpBuiltin (fsharpAggregateCtorWithMask "fsharp_list_cons" [ headIsRoot; true ]) [ head; tail ]

let fsharpListCons head tail = fsharpListConsWithMask head tail true

let fsharpArrayNewWithMask elems fieldIsRoot =
    fsharpBuiltin (fsharpAggregateCtorWithMask "fsharp_array_new" fieldIsRoot) elems

/// Record allocation. `elems` are in declaration order; `fieldIsRoot` must line up with them.
let fsharpRecordNewNamed (recordName: string) elems fieldIsRoot =
    fsharpBuiltin (fsharpAggregateCtorWithMask (sprintf "fsharp_record_new:%s" recordName) fieldIsRoot) elems

/// Union allocation. Slot 0 is ALWAYS the tag (never a root), case fields follow.
/// `elems` must already be (tag :: fields); `fieldIsRoot` is the per-FIELD list, without the tag.
let fsharpUnionNewNamed (unionName: string) (caseName: string) elems fieldIsRoot =
    fsharpBuiltin
        (fsharpAggregateCtorWithMask (sprintf "fsharp_union_new:%s:%s" unionName caseName) (false :: fieldIsRoot))
        elems

/// Packed (index-addressed) field read - how tuple elements are projected.
let fsharpPackedFieldGetUnchecked value index =
    fsharpFieldGet HL.FSharpPrivateImmutableFieldGetUnchecked value index

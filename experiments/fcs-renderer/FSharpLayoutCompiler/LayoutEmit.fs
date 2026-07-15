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

// ---------------------------------------------------------------------------
// SLOT REPRESENTATION. Extracted from Program.fs; Program.fs now delegates here.
//
// A packed aggregate slot is a 32-bit JS value. Getting a value INTO a slot and back OUT
// again is a per-shape pair of transforms, and the two halves must agree or the value is
// silently corrupted:
//
//   int (signed)   SMI-tagged   (v <<< 3) ||| Tag.Smi     <-> arithmetic shift right 3
//   int (unsigned) raw          (compact records only)    <-> read back as-is
//   char / enum    raw                                    <-> raw
//   float (boxed)  heap ref                               <-> heap ref
//   float (raw)    boxed on the way in                    <-> unboxed on the way out
//   everything else                                       <-> heap ref, unchanged
//
// Tuples / lists / options / results / choices are the exception: their slots hold RAW ints
// (aggregateSlotExprForShape), because that is the representation the runtime builtins
// (fsharp_list_head, ...) and the intrinsic emitters already assume.
// ---------------------------------------------------------------------------

let signExtend32 expr = HL.Op(IShr W64, [ HL.Op(IShl W64, [ expr; intLit 32L ]); intLit 32L ])
let signExtend16 expr = HL.Op(IShr W64, [ HL.Op(IShl W64, [ expr; intLit 48L ]); intLit 48L ])
let signExtend8 expr = HL.Op(IShr W64, [ HL.Op(IShl W64, [ expr; intLit 56L ]); intLit 56L ])
let zeroExtend32 expr = HL.Op(IAnd W64, [ expr; intLit 0xFFFFFFFFL ])
let zeroExtend16 expr = HL.Op(IAnd W64, [ expr; intLit 0xFFFFL ])
let zeroExtend8 expr = HL.Op(IAnd W64, [ expr; intLit 0xFFL ])

let coerceIntExpr targetWidth (value: HL.Expr) shape =
    match targetWidth, shape with
    | W64, IntValue(W32, Signed) -> signExtend32 value
    | W64, IntValue(W32, Unsigned) -> zeroExtend32 value
    | _ -> value

/// Narrow a W64 raw integer back into the representation of `targetShape`.
let convertIntegerRawToShape targetShape raw =
    match targetShape with
    | IntValue(W8, Unsigned) -> zeroExtend8 raw
    | IntValue(W8, Signed) -> signExtend8 raw
    | IntValue(W16, Unsigned) -> zeroExtend16 raw
    | IntValue(W16, Signed) -> signExtend16 raw
    | IntValue(W32, Unsigned) -> zeroExtend32 raw
    | IntValue(W32, Signed) -> signExtend32 raw
    | _ -> raw

let boxRawFloat64Bits expr = fsharpBuiltin "fsharp_float_box_raw" [ expr ]
let unboxRawFloat64Bits expr = fsharpBuiltin "fsharp_float_unbox_raw" [ expr ]

let fsharpIntToRawFloat64BitsExpr width sign expr =
    HL.FSharpOp(HL.FSharpIntToFloat64(width, sign = Unsigned), [ coerceIntExpr W64 expr (IntValue(width, sign)) ])

let fsharpValueToRawFloat64BitsExpr value = fsharpBuiltin "fsharp_float_from_value_raw" [ value ]

let rawFloat64BitsExprForShape shape expr =
    match shape with
    | RawFloat64Value -> expr
    | FloatValue -> unboxRawFloat64Bits expr
    | IntValue(width, sign) -> fsharpIntToRawFloat64BitsExpr width sign expr
    | CharValue -> HL.FSharpOp(HL.FSharpIntToFloat64(W16, true), [ coerceIntExpr W64 expr CharValue ])
    | EnumValue _ -> HL.FSharpOp(HL.FSharpIntToFloat64(W32, false), [ coerceIntExpr W64 expr shape ])
    | _ -> fsharpValueToRawFloat64BitsExpr expr

/// Value -> aggregate slot, for the RAW-int aggregates (tuple / list / option / result).
let aggregateSlotExprForShape shape expr =
    match shape with
    | RawFloat64Value -> boxRawFloat64Bits expr
    | _ -> expr

/// Aggregate slot -> value, for the same family.
let aggregateSlotLoadExprForShape shape expr =
    match shape with
    | RawFloat64Value -> unboxRawFloat64Bits expr
    | _ -> expr

let tagIntForHiddenSlot width sign value =
    let raw = coerceIntExpr W64 value (IntValue(width, sign))
    HL.Op(IOr W64, [ HL.Op(IShl W64, [ raw; intLit 3L ]); intLit Js.IR.Types.Tag.Smi ])

let untagIntFromHiddenSlot width sign value =
    let raw =
        match sign with
        | Signed -> HL.Op(IShr W64, [ value; intLit 3L ])
        | Unsigned -> HL.Op(IShrU W64, [ value; intLit 3L ])
    coerceIntExpr width raw (IntValue(width, sign))

/// The int64-index tagging used by the array/resize-array builtins.
let tagInt64ForHiddenSlot value = tagIntForHiddenSlot W64 Signed value

// ---------------------------------------------------------------------------
// Feature flags that select the packed-field instruction family. Default ON.
// ---------------------------------------------------------------------------

let private flagDefaultOn name =
    match System.Environment.GetEnvironmentVariable(name: string) with
    | "0" | "false" | "FALSE" -> false
    | _ -> true

let useFSharpFastPackedFieldBuiltins () = flagDefaultOn "JS_FSHARP_FAST_PACKED_FIELDS"
let useFSharpImmediateNullaryUnions () = flagDefaultOn "JS_FSHARP_IMMEDIATE_NULLARY_UNIONS"
let useFSharpFastPrivateRecordSmiFields () = flagDefaultOn "JS_FSHARP_FAST_PRIVATE_RECORD_SMI_FIELDS"
let useFSharpUncheckedPrivateRecordSmiSet () = flagDefaultOn "JS_FSHARP_UNCHECKED_PRIVATE_RECORD_SMI_SET"
let useFSharpUncheckedPrivateRecordSmiGet () = flagDefaultOn "JS_FSHARP_UNCHECKED_PRIVATE_RECORD_SMI_GET"
let useFSharpPrivateUnionCaseTests () = flagDefaultOn "JS_FSHARP_PRIVATE_UNION_CASE_TESTS"
let useFSharpFastListFields () = flagDefaultOn "JS_FSHARP_FAST_LIST_FIELDS"

// ---------------------------------------------------------------------------
// Packed (index-addressed) field access
// ---------------------------------------------------------------------------

let arrayGetRaw arrayExpr indexExpr =
    javaScriptInteropBuiltin "arr_get_index" [ arrayExpr; indexExpr ]

let arraySetRaw arrayExpr indexExpr valueExpr =
    javaScriptInteropBuiltin "arr_set" [ arrayExpr; tagInt64ForHiddenSlot indexExpr; valueExpr ]

let fsharpPackedFieldGet value index =
    if useFSharpFastPackedFieldBuiltins () then
        fsharpFieldGet HL.FSharpPrivateImmutableFieldGetUnchecked value index
    else
        arrayGetRaw value (intLit index)

let fsharpPackedFieldGetSmi value index =
    if useFSharpFastPackedFieldBuiltins () then
        fsharpFieldGet HL.FSharpPrivateImmutableFieldGetSmi value index
    else
        arrayGetRaw value (intLit index)

let fsharpPackedFieldSet value index storedValue =
    if useFSharpFastPackedFieldBuiltins () then
        fsharpFieldSet HL.FSharpPrivateFieldSetUnchecked value index storedValue
    else
        arraySetRaw value (intLit index) storedValue

// ---------------------------------------------------------------------------
// Compact unions (every ordinary F# DU) and F# lists.
// Slot 0 is the tag; case field i lives at packed slot i+1.
// ---------------------------------------------------------------------------

let compactUnionTag value =
    if useFSharpFastPackedFieldBuiltins () then call "fsharp_private_union_tag" [ value ]
    elif useFSharpImmediateNullaryUnions () then call "fsharp_union_tag" [ value ]
    else fsharpPackedFieldGetSmi value 0L

let compactUnionField value index = fsharpPackedFieldGet value (int64 index + 1L)

/// The empty list is the immediate 0, not a heap cell.
let listNilValue = intLit 0L

/// Cons from a head VALUE: applies the store-side slot conversion, and derives the mask bit from
/// the same shape. This is the form to use everywhere a real value is being pushed onto a list.
let listConsWithHeadShape head tail headShape =
    fsharpListConsWithMask (aggregateSlotExprForShape headShape head) tail (aggregateSlotIsGcRoot headShape)

/// Cons from head SLOT BITS that are ALREADY in slot representation -- e.g. bits read straight out
/// of another cons cell by `listHeadSlotForShape` and copied across without ever being inspected
/// (List.rev, @, List.concat...). The store-side conversion MUST NOT be applied a second time:
/// `aggregateSlotExprForShape RawFloat64Value` BOXES, so re-applying it would box an already-boxed
/// reference and hand back a "float" whose payload is a pointer. Root-ness still comes from the
/// one derivation, so the mask stays correct.
let listConsSlotBitsWithHeadShape headSlotBits tail headShape =
    fsharpListConsWithMask headSlotBits tail (aggregateSlotIsGcRoot headShape)

/// READ THE HEAD SLOT. The head slot's REPRESENTATION is chosen by `aggregateSlotIsGcRoot
/// headShape` -- the same derivation that builds the cons cell's GC mask -- so the read must be
/// chosen from that same bit, or the two silently drift apart:
///
///   root slot (heap reference)  -> `fsharp_list_head`. It validates the cell and chases
///       forwarding pointers on the LOADED VALUE, which a moved heap reference needs.
///
///   raw slot (int / char / enum) -> a plain packed load. `fsharp_list_head` MUST NOT be used
///       here: it interprets the loaded payload as a tagged JS value, so
///         * a raw payload of exactly 7 aliases `HeapTagI64.Forwarded` and is reported as an
///           invalid cell -- the getter then hands back its sentinel, 3; and
///         * a raw payload that is a nonzero multiple of 8 looks like an aligned heap pointer
///           and gets DEREFERENCED (heapBase + payload) to test for forwarding.
///       `[7]` read back as `3` is exactly the bug this pairing fixes.
///
/// `fsharp_private_immutable_field_get_unchecked` still chases forwarding on the CONS CELL
/// itself; it only omits the value-side interpretation, which is what a raw slot requires.
/// It is the same primitive record/tuple/union fields already use for their raw slots.
let listHeadSlotForShape headShape listValue =
    if aggregateSlotIsGcRoot headShape then call "fsharp_list_head" [ listValue ]
    else fsharpPackedFieldGetUnchecked listValue 0L

/// Head slot -> value, for a known element shape. Pairs `listHeadSlotForShape` (which picks the
/// getter) with `aggregateSlotLoadExprForShape` (which undoes the store-side conversion).
let listHeadValueForShape headShape listValue =
    aggregateSlotLoadExprForShape headShape (listHeadSlotForShape headShape listValue)

/// Shape-unknown head read. `UnknownValue` is a GC root, so this is the checked getter --
/// i.e. exactly `listHeadSlotForShape UnknownValue`.
let listHeadUnchecked listValue = listHeadSlotForShape UnknownValue listValue

let listTailUnchecked listValue = call "fsharp_list_tail" [ listValue ]
let listIsEmptyRaw listValue = HL.Op(ICmp(W64, Eq), [ listValue; listNilValue ])
let listIsConsRaw listValue = HL.Op(ICmp(W64, Ne), [ listValue; listNilValue ])

// ---------------------------------------------------------------------------
// Length. Both front-ends need these and neither should own a private copy.
// ---------------------------------------------------------------------------

let private useFSharpUncheckedStringBuiltins () = flagDefaultOn "JS_FSHARP_UNCHECKED_STRING_BUILTINS"

let fsharpStringScalarBoundsMode () =
    if useFSharpUncheckedStringBuiltins () then BuiltinMetadata.StringUncheckedBounds
    else BuiltinMetadata.StringCheckedBounds

let fsharpStringLengthBuiltinName () =
    BuiltinMetadata.fSharpStringLengthBuiltinName (fsharpStringScalarBoundsMode ())

let fsharpStringLengthValue value =
    call (fsharpStringLengthBuiltinName ()) [ value ]

let mutable private lengthCounter = 0

let private lengthIdent (prefix: string) =
    lengthCounter <- lengthCounter + 1
    Js.IR.Ident.src (sprintf "__layout_%s_%d" prefix lengthCounter)

/// The length of a cons list: walk the spine.
let lowerListLengthValue listValue =
    let sourceId = lengthIdent "list_len_source"
    let curId = lengthIdent "list_len_cur"
    let lenId = lengthIdent "list_len"
    let cur = HL.Var curId
    HL.Let(
        [ sourceId ],
        listValue,
        HL.Let(
            [ curId ],
            HL.Var sourceId,
            HL.Let(
                [ lenId ],
                intLit 0L,
                HL.Seq(
                    HL.rawBoolWhileLoop
                        (listIsConsRaw cur)
                        (HL.Seq(
                            HL.Set(lenId, HL.Op(IAdd W64, [ HL.Var lenId; intLit 1L ])),
                            HL.Set(curId, listTailUnchecked cur))),
                    HL.Var lenId))))

// ---------------------------------------------------------------------------
// Compact records (every ordinary F# record; the shared DomNode is the sole exception and
// stays on hidden slots). Fields are INDEX-addressed, in declaration order.
// ---------------------------------------------------------------------------

/// Unsigned int fields of a compact record are stored unboxed and untagged.
let compactRecordFieldStoresRaw fieldShape =
    match fieldShape with
    | IntValue(_, Unsigned) -> true
    | _ -> false

/// Coerce a value of `valueShape` into the slot representation of a field of `fieldShape`.
let compactRecordFieldStoredValue fieldShape valueShape (valueExpr: HL.Expr) =
    match fieldShape with
    | FloatValue
    | RawFloat64Value ->
        match valueShape with
        | FloatValue -> valueExpr
        | _ -> boxRawFloat64Bits (rawFloat64BitsExprForShape valueShape valueExpr)
    | IntValue(width, Unsigned) -> coerceIntExpr W64 valueExpr (IntValue(width, Unsigned))
    | IntValue(width, sign) -> tagIntForHiddenSlot width sign valueExpr
    | _ -> valueExpr

/// The inverse of compactRecordFieldStoredValue.
let compactRecordFieldLoadedValue fieldShape (raw: HL.Expr) =
    match fieldShape with
    | IntValue(_, Unsigned) -> raw
    | IntValue(width, sign) -> untagIntFromHiddenSlot width sign raw
    | FloatValue
    | RawFloat64Value -> aggregateSlotLoadExprForShape fieldShape raw
    | _ -> raw

let compactRecordFieldGet fieldShape fieldIsMutable receiver index =
    let op =
        if compactRecordFieldStoresRaw fieldShape then
            HL.FSharpPrivateImmutableFieldGet
        else
            match fieldShape with
            | IntValue _ ->
                if not fieldIsMutable then HL.FSharpPrivateImmutableFieldGetSmi
                elif useFSharpFastPrivateRecordSmiFields () then
                    if useFSharpUncheckedPrivateRecordSmiGet () then HL.FSharpPrivateFieldGetSmiUnchecked
                    else HL.FSharpPrivateFieldGetSmi
                else HL.FSharpCompactFieldGetSmi
            | _ ->
                if aggregateSlotIsGcRoot fieldShape then HL.FSharpPrivateImmutableFieldGet
                else HL.FSharpPrivateImmutableFieldGetUnchecked
    compactRecordFieldLoadedValue fieldShape (fsharpFieldGet op receiver index)

let compactRecordFieldSet fieldShape receiver index storedValue =
    let op =
        if compactRecordFieldStoresRaw fieldShape then
            HL.FSharpPrivateFieldSetUnchecked
        else
            match fieldShape with
            | IntValue _ ->
                if useFSharpFastPrivateRecordSmiFields () then
                    if useFSharpUncheckedPrivateRecordSmiSet () then HL.FSharpPrivateFieldSetSmiUnchecked
                    else HL.FSharpPrivateFieldSetSmi
                else HL.FSharpCompactFieldSetSmi
            | _ -> HL.FSharpPrivateFieldSetUnchecked
    fsharpFieldSet op receiver index storedValue

// ---------------------------------------------------------------------------
// INLINE f64 record slots (TYPED front-end only).
//
// A RawFloat64Value record field is stored as its 64 raw bits SPLIT across two adjacent 32-bit
// slots -- low half at slot i, high half at slot i+1 -- with NO heap number. The construction
// box alloc disappears, and every read becomes two raw slot loads + a recombine instead of a
// checked heap-reference load + a pointer-chase + an unbox.
//
// This is TYPED-ONLY by construction: only TypedLower.fs calls these helpers, and it has the
// exact per-monomorphisation field types, so the slot index of every field AFTER an inline
// float is computed from the concrete instantiation (Sides<float> lays Top at 0/1, Right at
// 2/3, ...; Sides<Border> lays Top at 0, Right at 1, ...) rather than guessed. The legacy
// front-end keeps boxing floats (it calls compactRecordFieldStoredValue / compactRecordFieldGet,
// which are unchanged).
//
// Only RawFloat64Value is inlined. A tagged FloatValue field's consumers expect a heap-number
// reference, so inlining it would force a box on every read -- the opposite of the point.
// RawFloat64Value therefore also requires the raw-float intrinsics (already default-on).
// ---------------------------------------------------------------------------

let useFSharpInlineFloatRecordSlots () = flagDefaultOn "JS_FSHARP_INLINE_F64_SLOTS"

/// Does a field of this shape take the inline two-slot raw-f64 representation?
let compactRecordFieldIsInlineFloat fieldShape =
    match fieldShape with
    | RawFloat64Value -> useFSharpInlineFloatRecordSlots ()
    | _ -> false

/// Number of 32-bit slots a field of this shape occupies. Inline f64 = 2, everything else = 1.
let compactRecordFieldSlotCount fieldShape =
    if compactRecordFieldIsInlineFloat fieldShape then 2 else 1

/// THE GC MASK, per slot, for one field -- in slot order. This is the ONE place the inline-f64
/// mask contribution is derived: an inline float contributes its TWO raw, NON-root slots; every
/// other shape contributes its single slot's root-ness from `aggregateSlotIsGcRoot`. A wrong bit
/// here would trace half a double as a pointer, so it stays welded to the store/load layout.
/// For a non-inline field this is exactly `[ aggregateSlotIsGcRoot fieldShape ]`, so a record
/// with no inline float produces a byte-for-byte identical mask.
let compactRecordFieldSlotRoots fieldShape =
    if compactRecordFieldIsInlineFloat fieldShape then [ false; false ]
    else [ aggregateSlotIsGcRoot fieldShape ]

let mutable private inlineF64Counter = 0

let private inlineF64Ident (prefix: string) =
    inlineF64Counter <- inlineF64Counter + 1
    Js.IR.Ident.src (sprintf "__inlf64_%s_%d" prefix inlineF64Counter)

/// Split raw f64 bits (a W64 value) into the two 32-bit slot values, low half first. The 32-bit
/// aggregate store truncates each register to its low half, so the low slot receives bits[0..31]
/// and the high slot receives bits[32..63]. `bitsExpr` MUST be duplication-safe (a Var/Lit) --
/// it is referenced twice -- which the callers guarantee by binding it first.
let inlineFloat64StoreSlots (bitsExpr: HL.Expr) : HL.Expr list =
    [ bitsExpr; HL.Op(IShrU W64, [ bitsExpr; intLit 32L ]) ]

/// Read an inline-f64 field back into raw f64 bits. `slot` is the LOW slot; the high half is at
/// slot+1. The unchecked getter zero-extends its 32-bit load into the register, so
/// `low ||| (high <<< 32)` reconstructs the 64 bits exactly (pairs with inlineFloat64StoreSlots).
/// The receiver is bound once so a compound receiver expression is not evaluated twice.
let compactRecordInlineFloatGet (receiver: HL.Expr) (slot: int64) =
    let recvId = inlineF64Ident "get_recv"
    let recv = HL.Var recvId
    HL.Let(
        [ recvId ],
        receiver,
        HL.Op(
            IOr W64,
            [ fsharpPackedFieldGetUnchecked recv slot
              HL.Op(IShl W64, [ fsharpPackedFieldGetUnchecked recv (slot + 1L); intLit 32L ]) ]))

/// Write an inline-f64 field (a `mutable` float record field). Both the receiver and the raw
/// bits are bound once, then the low and high halves are stored to slots i and i+1.
let compactRecordInlineFloatSet (receiver: HL.Expr) (slot: int64) (bitsExpr: HL.Expr) =
    let recvId = inlineF64Ident "set_recv"
    let bitsId = inlineF64Ident "set_bits"
    let recv = HL.Var recvId
    let bits = HL.Var bitsId
    HL.Let(
        [ recvId ],
        receiver,
        HL.Let(
            [ bitsId ],
            bitsExpr,
            HL.Seq(
                fsharpPackedFieldSet recv slot bits,
                fsharpPackedFieldSet recv (slot + 1L) (HL.Op(IShrU W64, [ bits; intLit 32L ])))))

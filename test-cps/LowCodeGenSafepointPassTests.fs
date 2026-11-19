module TestCps.LowCodeGenSafepointPassTests

// The LowIR safepoint passes of compiler/CodeGen/LowCodeGen.fs:
//   - rematerialisation of raw heap addresses across safepoints;
//   - "raw integers are not roots" (integer-use refinement);
//   - references by use (a dereferenced or stored parameter is a root), with the
//     heap base read through the context recognised as the heap base.
// The collector moves every object: each of these is what keeps a class of value
// correct across a collection, so each rule has a test that states it.

open Js.IR.LowIR
open Js.IR.Types
open Js.Runtime.Context
open TestRegs

let private smi (n: int64) = (n <<< 3) ||| 1L

let private require condition message =
    if not condition then failwith message

let private registry () =
    Js.Program.ensureJitInitialized() |> ignore
    Js.Compile.Compile.getBuiltinRegistry()

let private func name (pars: int) body : FunDef =
    { Name = name; Params = ps pars; ThisParam = false; EnvParam = false; DirectCallAbi = false; Body = body }

/// Names of the primitive operations of a straight-line body, in order.
let rec private opNames (expr: Expr) : string list =
    match expr with
    | LetPrim(_, LowBuiltin name, _, b) -> name :: opNames b
    | LetPrim(_, LowOp (IAdd _), _, b) -> "add" :: opNames b
    | LetPrim(_, LowOp (ISub _), _, b) -> "sub" :: opNames b
    | LetPrim(_, _, _, b) -> "prim" :: opNames b
    | LetAllocPtr(_, b) -> "AllocPtr" :: opNames b
    | LetLoad(_, _, _, b) -> "load" :: opNames b
    | LetAtom(_, _, b) -> opNames b
    | Store(_, _, _, b) -> "store" :: opNames b
    | Call(_, name, _, b) -> ("call " + name) :: opNames b
    | Return _ -> [ "return" ]
    | _ -> [ "?" ]

let private rematMain (main: Expr) : Expr =
    (Js.IR.LowCodeGen.rematerializeAddressesForTesting (registry ()) { Functions = []; Main = main }).Main

let private ctxHeapBaseAddr () =
    let ctx = Js.IR.LowCodeGen.getRuntimeContextAddress ()
    require (ctx <> 0L) "the engine did not tell the backend where the runtime context is"
    ctx + ContextOffsets.HeapBase

/// Run `f` with the backend not knowing the context address (the state before the fix).
let private withoutContextAddress (f: unit -> 'a) : 'a =
    let saved = Js.IR.LowCodeGen.getRuntimeContextAddress ()
    Js.IR.LowCodeGen.setRuntimeContextAddress 0L
    try f () finally Js.IR.LowCodeGen.setRuntimeContextAddress saved

let private pass name = printfn "  [safepoint-pass] %-58s ok" name

// ---- rematerialisation ------------------------------------------------------

let private testObjectAddressAcrossAllocation () =
    // a = address of the object r; <allocation: may collect>; load [a]
    let main =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetPrim(r 1, LowBuiltin "heap_abs_from_ref", [Vreg (r 0)],
                LetAllocPtr(r 2,
                    LetLoad(r 3, W32, Vreg (r 1),
                        Return(Vreg (r 3))))))
    match rematMain main with
    | LetJsNewArray(_, _, rest) ->
        let ops = opNames rest
        require (ops = [ "heap_abs_from_ref"; "gc_addr_to_ref"; "AllocPtr"; "gc_ref_to_addr"; "load"; "return" ])
            (sprintf "object address: expected ref/rebuild around the allocation, got %A" ops)
        // The SAME vreg is rebound after the safepoint (uses through loops see it).
        let rec rebound e =
            match e with
            | LetPrim(v, LowBuiltin "gc_ref_to_addr", [Vreg _; Vreg old], _) -> v.Id = 1 && old.Id = 1
            | LetPrim(_, _, _, b) | LetAllocPtr(_, b) -> rebound b
            | _ -> false
        require (rebound rest) "object address: the address vreg is not rebound in place"
    | other -> failwithf "object address: unexpected shape %A" other
    pass "object address is rebuilt after an allocation"

let private testInteriorAddressAcrossAllocation () =
    // d = a + 8 (interior of a); <allocation>; load [d]
    let main =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetPrim(r 1, LowBuiltin "heap_abs_from_ref", [Vreg (r 0)],
                LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 1); Lit 8L],
                    LetAllocPtr(r 3,
                        LetLoad(r 4, W32, Vreg (r 2),
                            Return(Vreg (r 4)))))))
    match rematMain main with
    | LetJsNewArray(_, _, rest) ->
        let ops = opNames rest
        // off = d - a ; r = ref(a) ; <safepoint> ; a = addr(r) ; d = a + off
        require (ops = [ "heap_abs_from_ref"; "add"; "sub"; "gc_addr_to_ref"; "AllocPtr"; "gc_ref_to_addr"; "add"; "load"; "return" ])
            (sprintf "interior address: got %A" ops)
    | other -> failwithf "interior address: unexpected shape %A" other
    pass "interior address is rebuilt as base + offset"

let private testAddressNotLiveIsUntouched () =
    let main =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetPrim(r 1, LowBuiltin "heap_abs_from_ref", [Vreg (r 0)],
                LetLoad(r 2, W32, Vreg (r 1),
                    LetAllocPtr(r 3,
                        Return(Vreg (r 2))))))
    require (rematMain main = main) "an address that is dead at the safepoint must not be touched"
    pass "address dead at the safepoint: no code added"

let private testUnknownBaseIsReported () =
    // heapBase + (ref + 8): an address whose object is not known.
    let main =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetPrim(r 1, LowBuiltin "HeapBase", [],
                LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 0); Lit 8L],
                    LetPrim(r 3, LowOp (IAdd W64), [Vreg (r 1); Vreg (r 2)],
                        LetAllocPtr(r 4,
                            LetLoad(r 5, W32, Vreg (r 3),
                                Return(Vreg (r 5))))))))
    let before = Js.IR.LowCodeGen.rawHeapPointerFindings.Count
    rematMain main |> ignore
    let findings = Js.IR.LowCodeGen.rawHeapPointerFindings
    require (findings.Count = before + 1) "an address with no known base live across a safepoint must be a lint finding"
    let last = findings.[findings.Count - 1]
    require (last.Live |> List.exists (fun (v, _) -> v.Id = 3)) (sprintf "the finding must name v3, got %A" last.Live)
    pass "address with unknown base is a lint finding"

let private testContextLoadedHeapBaseIsTheHeapBase () =
    // The older runtime builtins: hb = load64 [ctx + HeapBase]; a = ref + hb.
    let body hbAddr =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetLoad(r 1, W64, Lit hbAddr,
                LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 1)],
                    LetAllocPtr(r 3,
                        LetLoad(r 4, W32, Vreg (r 2),
                            Return(Vreg (r 4)))))))
    let main = body (ctxHeapBaseAddr ())
    let ops = match rematMain main with LetJsNewArray(_, _, rest) -> opNames rest | _ -> []
    require (ops = [ "load"; "add"; "gc_addr_to_ref"; "AllocPtr"; "gc_ref_to_addr"; "load"; "return" ])
        (sprintf "context-loaded heap base: got %A" ops)
    // Without the context address the same code is an unknown integer (the old behaviour).
    let untouched = withoutContextAddress (fun () -> rematMain main = main)
    require untouched "without the context address the load must not be recognised"
    // Through a computed address too: ctx literal + field offset.
    let ctx = Js.IR.LowCodeGen.getRuntimeContextAddress ()
    let viaSum =
        LetJsNewArray(r 0, [Lit (smi 1L)],
            LetAtom(r 5, Lit ctx,
                LetPrim(r 6, LowOp (IAdd W64), [Vreg (r 5); Lit ContextOffsets.HeapBase],
                    LetLoad(r 1, W64, Vreg (r 6),
                        LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 1)],
                            LetAllocPtr(r 3,
                                LetLoad(r 4, W32, Vreg (r 2),
                                    Return(Vreg (r 4)))))))))
    let ops2 = match rematMain viaSum with LetJsNewArray(_, _, rest) -> opNames rest | _ -> []
    require (List.contains "gc_addr_to_ref" ops2) (sprintf "heap base through a computed context address: got %A" ops2)
    pass "heap base read through the context is the heap base"

// ---- raw integers are not roots ----------------------------------------------

let private testRawIntegerRefinement () =
    // v0 = parameter (an object reference)
    let body =
        LetPrim(r 1, LowBuiltin "HeapBase", [],
            LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 1)],
                LetLoad(r 3, W32, Vreg (r 2),                                 // a length: only multiplied / compared
                    LetPrim(r 4, LowOp (IMul W64), [Vreg (r 3); Lit 4L],
                        LetPrim(r 5, LowOp (ICmp(W64, Lt)), [Vreg (r 3); Lit 10L],
                            LetLoad(r 6, W32, Vreg (r 2),                     // passed to a call: a JS value
                                Call(r 7, "callee$1", [Vreg (r 6)],
                                    LetLoad(r 8, W32, Vreg (r 2),             // dereferenced: a reference
                                        LetPrim(r 9, LowOp (IAdd W64), [Vreg (r 8); Vreg (r 1)],
                                            LetLoad(r 10, W32, Vreg (r 2),    // stored into an object: a JS value
                                                Store(W32, Vreg (r 9), Vreg (r 10),
                                                    Return(Vreg (r 4)))))))))))))
    let raw = ids (Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 1) body)
    require (Set.contains 3 raw) "a 32-bit load that is only multiplied and compared for order is a raw integer"
    require (not (Set.contains 6 raw)) "a value passed to a call is not a raw integer"
    require (not (Set.contains 8 raw)) "a value added to the heap base is not a raw integer"
    require (not (Set.contains 10 raw)) "a value stored with a 32-bit store is not a raw integer"
    require (not (Set.contains 0 raw)) "a parameter is never classified as a raw integer"
    pass "integer-only uses make a 32-bit load a raw integer"

let private testRawIntegerRefinementSeesContextHeapBase () =
    // companion = load32 [...]; abs = companion + hb, hb read through the context.
    // Before, `companion` was "an integer that is only added to something" and
    // stopped being a root (objGetFunctionPrototype).
    let body =
        LetLoad(r 1, W64, Lit (ctxHeapBaseAddr ()),
            LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 1)],
                LetLoad(r 3, W32, Vreg (r 2),
                    LetPrim(r 4, LowOp (IAdd W64), [Vreg (r 3); Vreg (r 1)],
                        LetLoad(r 5, W32, Vreg (r 4),
                            Return(Vreg (r 5)))))))
    let raw = ids (Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 1) body)
    require (not (Set.contains 3 raw)) "a reference added to the context-loaded heap base must stay a root"
    let rawBefore = ids (withoutContextAddress (fun () -> Js.IR.LowCodeGen.rawIntegerVRegsForTesting (ps 1) body))
    require (Set.contains 3 rawBefore) "(control) without the context address the reference is misread as an integer"
    pass "reference + context-loaded heap base is not a raw integer"

// ---- references by use ---------------------------------------------------------

let private testKnownReferences () =
    let hb = ctxHeapBaseAddr ()
    // p0 dereferenced; p1 stored into a fresh object; p2 a length (compared, stored);
    // v20 an arithmetic result stored (a header word).
    let body =
        LetLoad(r 10, W64, Lit hb,
            LetPrim(r 11, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 10)],
                LetAllocPtr(r 12,
                    LetPrim(r 13, LowOp (IAdd W64), [Vreg (r 12); Lit 4L],
                        Store(W32, Vreg (r 13), Vreg (r 1),
                            LetPrim(r 14, LowOp (ICmp(W64, Lt)), [Vreg (r 2); Lit 100L],
                                LetPrim(r 15, LowOp (IAdd W64), [Vreg (r 12); Lit 8L],
                                    Store(W32, Vreg (r 15), Vreg (r 2),
                                        LetPrim(r 20, LowOp (IOr W64), [Vreg (r 2); Lit 0x4200L],
                                            Store(W32, Vreg (r 12), Vreg (r 20),
                                                LetPrim(r 16, LowOp (ISub W64), [Vreg (r 12); Vreg (r 10)],
                                                    LetLoad(r 17, W32, Vreg (r 11),
                                                        Return(Vreg (r 16))))))))))))))
    let refs = ids (Js.IR.LowCodeGen.knownReferenceVRegsForTesting body)
    require (Set.contains 0 refs) "a parameter added to the heap base (dereferenced) is a reference"
    require (Set.contains 1 refs) "a parameter stored with a 32-bit store into an object is a reference"
    require (not (Set.contains 2 refs)) "a value compared for order is an integer even if it is stored into an object"
    require (not (Set.contains 20 refs)) "an arithmetic result stored into an object (a header) is not a reference"
    require (Set.contains 16 refs) "object address - heap base is a reference"
    require (not (Set.contains 10 refs)) "the heap base is not a reference"
    pass "dereferenced / stored values are references; lengths and headers are not"

/// The object operand of a heap load / heap store node is dereferenced by the node.
/// The shape of a lambda-lifted local function of the QuoteLang runtime: parameter 0
/// is the closure environment, read with heap loads before and after a call that
/// collects, and parameter 1 is a raw count that is only compared.
let private testHeapNodeOperandsAreReferences () =
    let body =
        LetHeapLoad(r 2, W32, Vreg (r 0), 20L,
            LetHeapLoad(r 3, W32, Vreg (r 2), 4L,
                LetPrim(r 4, LowOp (ICmp(W64, Gt)), [Vreg (r 1); Lit 0L],
                    LetAllocPtr(r 5,
                        LetHeapLoad(r 6, W32, Vreg (r 0), 24L,
                            HeapStore(W32, Vreg (r 6), 4L, Vreg (r 3),
                                Return(Lit 0L)))))))
    let refs = ids (Js.IR.LowCodeGen.knownReferenceVRegsForTesting body)
    require (Set.contains 0 refs) "the object operand of a heap load (a closure environment parameter) is a reference"
    require (Set.contains 6 refs) "the object operand of a heap store is a reference"
    require (not (Set.contains 1 refs)) "a parameter that is only compared is not a reference"
    let f = { func "local_closure$1" 2 body with DirectCallAbi = true }
    let prog = { Functions = [ f ]; Main = Return(Lit 0L) }
    let mask = Js.IR.LowCodeGen.paramRootsForTesting (registry ()) prog "local_closure$1"
    require (mask = [| true; false |]) (sprintf "direct-call function: expected the environment rooted and the count not, got %A" mask)
    pass "heap load / heap store object operands are references (closure environments)"

/// A packed aggregate's constructor operands are roots only where the constructor's
/// field root mask says the field is traced. f(count, text) builds a record with a raw
/// int field and a reference field (mask 0b10) after an allocation: the count must
/// stay an integer (it is also compared), the text is a root. With every operand a
/// root, a loop counter stored in an exception record was "forwarded" by the first
/// collection that found it equal to an object's heap offset.
let private testAggregateOperandsFollowTheFieldRootMask () =
    let body ctor =
        LetAllocPtr(r 10,
            LetPrim(r 11, LowOp (ICmp(W32, Lt)), [Vreg (r 0); Lit 100L],
                LetHeapRecord(r 12, heapRecord ctor, [Vreg (r 0); Vreg (r 1)],
                    Return(Vreg (r 12)))))
    let maskOf ctor =
        let prog = { Functions = [ func "make_record$1" 2 (body ctor) ]; Main = Return(Lit 0L) }
        Js.IR.LowCodeGen.paramRootsForTesting (registry ()) prog "make_record$1"
    let masked = maskOf "fsharp_record_new:Test.Rec:gc=2"
    require (masked = [| false; true |]) (sprintf "mask 0b10: expected only the reference field's operand rooted, got %A" masked)
    let unmasked = maskOf "fsharp_record_new:Test.Rec"
    require (unmasked = [| true; true |]) (sprintf "no mask: every operand is a root, got %A" unmasked)
    pass "packed aggregate operands are roots only for traced fields"

let private testParameterRootMask () =
    let hb = ctxHeapBaseAddr ()
    // An int64-style builtin: f(obj, proto, hash). obj is dereferenced after an
    // allocation, proto is stored into the new object, hash is only compared.
    let f =
        func "builtin_like$1" 3
            (LetAllocPtr(r 10,
                LetLoad(r 11, W64, Lit hb,
                    LetPrim(r 12, LowOp (IAdd W64), [Vreg (r 0); Vreg (r 11)],
                        LetLoad(r 13, W32, Vreg (r 12),
                            LetPrim(r 14, LowOp (IAdd W64), [Vreg (r 10); Lit 4L],
                                Store(W32, Vreg (r 14), Vreg (r 1),
                                    LetPrim(r 15, LowOp (ICmp(W64, Eq)), [Vreg (r 2); Lit 77L],
                                        Return(Vreg (r 13))))))))))
    let prog = { Functions = [ f ]; Main = Return(Lit 0L) }
    let mask = Js.IR.LowCodeGen.paramRootsForTesting (registry ()) prog "builtin_like$1"
    require (mask = [| true; true; false |]) (sprintf "parameter roots: expected [obj; proto] rooted and hash not, got %A" mask)
    let before = withoutContextAddress (fun () -> Js.IR.LowCodeGen.paramRootsForTesting (registry ()) prog "builtin_like$1")
    require (before = [| false; false; false |]) (sprintf "(control) without the context address nothing is rooted, got %A" before)
    pass "a builtin's dereferenced / stored parameters are GC roots"

// ---- executed: the address really is rebuilt --------------------------------------

let private testAddressSurvivesARealCollection () =
    let jit = Js.Program.ensureJitInitialized()
    // arr = [41]; a = address of arr; force a collection; read arr[0] through a.
    let main =
        LetJsNewArray(r 0, [Lit (smi 41L)],
            LetPrim(r 1, LowBuiltin "heap_abs_from_ref", [Vreg (r 0)],
                LetPrim(r 2, LowOp (IAdd W64), [Vreg (r 1); Lit 8L],
                    LetAllocPtr(r 100,
                        LetPrim(r 101, LowBuiltin "CtxPtr", [],
                            LetPtrAdd(r 102, Vreg (r 101), Lit ContextOffsets.AllocEnd,
                                Store(W64, Vreg (r 102), Vreg (r 100),
                                    LetAllocPtr(r 3,
                                        LetLoad(r 4, W32, Vreg (r 2),
                                            Return(Vreg (r 4)))))))))))
    let func, _ = Js.Compile.Compile.compileLowProgramForTesting jit { Functions = []; Main = main }
    let poisonBefore = Js.Runtime.Builtins.setGcPoison true
    try
        let gcBefore = Js.Runtime.Builtins.gcMinorCount()
        let result = Js.Compile.Compile.runWithHeapNamed "safepoint-pass-address-survives" func
        require (Js.Runtime.Builtins.gcMinorCount() > gcBefore) "the allocation was meant to collect"
        require ((result &&& 0xFFFFFFFFL) = smi 41L)
            (sprintf "an interior address read after a collection: expected 0x%X, got 0x%X" (smi 41L) result)
    finally
        Js.Runtime.Builtins.setGcPoison poisonBefore |> ignore
    pass "interior address is valid after a real collection (poisoned)"

let runAll () =
    printfn ""
    printfn "=============================================="
    printfn "      LOWIR SAFEPOINT PASS TEST SUITE"
    printfn "=============================================="
    let tests =
        [ "object address", testObjectAddressAcrossAllocation
          "interior address", testInteriorAddressAcrossAllocation
          "dead address", testAddressNotLiveIsUntouched
          "unknown base", testUnknownBaseIsReported
          "context heap base", testContextLoadedHeapBaseIsTheHeapBase
          "raw integers", testRawIntegerRefinement
          "raw integers / context heap base", testRawIntegerRefinementSeesContextHeapBase
          "known references", testKnownReferences
          "heap node operands", testHeapNodeOperandsAreReferences
          "aggregate operand roots", testAggregateOperandsFollowTheFieldRootMask
          "parameter root mask", testParameterRootMask
          "real collection", testAddressSurvivesARealCollection ]
    let mutable failures = 0
    for (name, test) in tests do
        try test ()
        with ex ->
            failures <- failures + 1
            printfn "  [safepoint-pass] FAIL %s: %s" name ex.Message
    printfn "  safepoint passes: %d tests, %d FAIL" tests.Length failures
    failures

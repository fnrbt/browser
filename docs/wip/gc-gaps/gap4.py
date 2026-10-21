import re
R='/home/dave/Dev/browser-suspend/'
def edit(path, fn):
    s=open(R+path).read(); s2=fn(s); assert s2!=s, path; open(R+path,'w').write(s2)
def rep(s,old,new,count=1):
    c=s.count(old); assert c==count,(c,old[:120]); return s.replace(old,new)

def builtins(s):
    # --- new builtins replace the three dyn_prop ones
    i=s.index('let createDynPropGetBuiltin (ctxAddr: int64) : Builtin =')
    j=s.index('let createHiddenSlotGetBuiltin (ctxAddr: int64) : Builtin =')
    new='''/// Internal properties (JsHeap.internalGet / internalSet: the index tables of a
/// large Map / Set) and the expando properties of a RegExp object live in the
/// object's own storage: the dyn map of an ordinary object; for a RegExp, the dyn
/// map of its expando object - a plain object with a null prototype that the
/// RegExp's expando slot (after its bytecode, see regexpExpandoSlotOffset) refers
/// to, created by the first write. (They used to be in a process-wide side table
/// whose entries were GC roots that were never removed.) Sets PropertyLookupFound.
let createInternalPropGetBuiltin (ctxAddr: int64) : Builtin =
    let propertyLookupFoundOffset = int64 (Marshal.OffsetOf<RuntimeContext>("PropertyLookupFound"))
    let quot = <@
        fun (obj: int64) (keyStr: int64) ->
            store64i(ctxAddr + propertyLookupFoundOffset) 0L |> ignore
            if obj = 0L || (obj &&& 7L) <> 0L || keyStr = 0L || (keyStr &&& 7L) <> 0L then
                3L
            else
                let mutable live = obj
                let mutable abs = toAbsolute (int32 live)
                let mutable tag = int64 (load32i abs) &&& 0xFFL
                while tag = 7L do
                    live <- int64 (load32i (abs + 4L))
                    abs <- toAbsolute (int32 live)
                    tag <- int64 (load32i abs) &&& 0xFFL
                if tag = 2L then
                    objDynMapGet live keyStr
                elif tag = 6L then
                    let bcLen = int64 (load32i (abs + 8L))
                    let expando = int64 (load32i (abs + ((16L + bcLen + 7L) &&& ~~~7L)))
                    if expando = 0L then 3L else objDynMapGet expando keyStr
                else
                    3L
    @>
    defineBuiltin "internal_prop_get" quot.Raw

let createInternalPropSetBuiltin (ctxAddr: int64) : Builtin =
    let _ = ctxAddr
    let quot = <@
        fun (obj: int64) (keyStr: int64) (value: int64) ->
            if obj = 0L || (obj &&& 7L) <> 0L || keyStr = 0L || (keyStr &&& 7L) <> 0L then
                value
            else
                let mutable live = obj
                let mutable abs = toAbsolute (int32 live)
                let mutable tag = int64 (load32i abs) &&& 0xFFL
                while tag = 7L do
                    live <- int64 (load32i (abs + 4L))
                    abs <- toAbsolute (int32 live)
                    tag <- int64 (load32i abs) &&& 0xFFL
                if tag = 2L then
                    objDynMapSet live keyStr value |> ignore
                    value
                elif tag = 6L then
                    let bcLen = int64 (load32i (abs + 8L))
                    let slotOff = (16L + bcLen + 7L) &&& ~~~7L
                    let existing = int64 (load32i (abs + slotOff))
                    let expando =
                        if existing <> 0L then existing
                        else
                            let created = obj_create 2L   // null prototype
                            // obj_create can collect: the RegExp is re-read from its reference.
                            let reAbs = toAbsolute (int32 live)
                            writeBarrier (ptr<JsObjectHeader> reAbs) created
                            store32i (reAbs + slotOff) (int32 created) |> ignore
                            created
                    objDynMapSet expando keyStr value |> ignore
                    value
                else
                    value
    @>
    defineBuiltin "internal_prop_set" quot.Raw

'''
    s=s[:i]+new+s[j:]
    s=rep(s,'''let dyn_prop_get (obj: int64) (keyStr: int64) : int64 = builtinStub "dyn_prop_get"
let dyn_prop_set_direct (obj: int64) (keyStr: int64) (value: int64) : int64 = builtinStub "dyn_prop_set_direct"
let dyn_prop_set (obj: int64) (keyStr: int64) (value: int64) : int64 = builtinStub "dyn_prop_set"
''','''let internal_prop_get (obj: int64) (keyStr: int64) : int64 = builtinStub "internal_prop_get"
let internal_prop_set (obj: int64) (keyStr: int64) (value: int64) : int64 = builtinStub "internal_prop_set"
''')
    s=rep(s,'''    QLang.registerBuiltinMethod (Js.Runtime.BuiltinRegistry.getMethodInfo <@ dyn_prop_get @>)
    QLang.registerBuiltinMethod (Js.Runtime.BuiltinRegistry.getMethodInfo <@ dyn_prop_set_direct @>)
    QLang.registerBuiltinMethod (Js.Runtime.BuiltinRegistry.getMethodInfo <@ dyn_prop_set @>)
''','''    QLang.registerBuiltinMethod (Js.Runtime.BuiltinRegistry.getMethodInfo <@ internal_prop_get @>)
    QLang.registerBuiltinMethod (Js.Runtime.BuiltinRegistry.getMethodInfo <@ internal_prop_set @>)
''')
    s=rep(s,'dyn_prop_set_direct liveObjOff liveNameStr value','internal_prop_set liveObjOff liveNameStr value')
    s=rep(s,'dyn_prop_set_direct liveObjOff nameStr value','internal_prop_set liveObjOff nameStr value')
    s=rep(s,'let reDyn = dyn_prop_get liveObj liveNameStr','let reDyn = internal_prop_get liveObj liveNameStr')
    s=rep(s,'let customProto = dyn_prop_get liveObj protoName','let customProto = internal_prop_get liveObj protoName')
    # global-object fallbacks: the table never held an entry for the global object
    s=rep(s,'''                            if load64i(ctxAddr + propertyLookupFoundOffset3) = 0L then
                                dyn_prop_get liveObj liveNameStr
                            else
                                result''','''                            result''')
    s=rep(s,'''                            else dyn_prop_get liveObj liveNameStr''','''                            else
                                store64i(ctxAddr + propertyLookupFoundOffset3) 0L |> ignore
                                3L''')
    s=rep(s,'''                                if load64i(ctxAddr + propertyLookupFoundOffset) = 0L then
                                    dyn_prop_get (load64i rootObj) (load64i rootKey)
                                else
                                    named''','''                                named''')
    # GC: no dyn-prop roots
    s=rep(s,'''            let dynEntriesBase = load64i (ctxAddr + dynPropEntriesBaseOffset)
            let dynEntryCount = load64i (ctxAddr + dynPropCountOffset)
            let mutable dynIdx = 0L
            while dynIdx < dynEntryCount do
                let dynEntry = dynEntriesBase + dynIdx * int64 NativeDynamicPropEntrySize
                rewriteRoot64 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (dynEntry + 8L)
                rewriteRoot64 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (dynEntry + 16L)
                rewriteRoot64 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (dynEntry + 24L)
                dynIdx <- dynIdx + 1L

''','')
    s=rep(s,'''    let dynPropEntriesBaseOffset = int64 (Marshal.OffsetOf<RuntimeContext>("DynPropEntriesBase"))
    let dynPropCountOffset = int64 (Marshal.OffsetOf<RuntimeContext>("DynPropCount"))
''','')
    # GC: RegExp size and expando slot
    s=rep(s,'''                elif tag = 6L then
                    let bcLen = int64 (load32i (absPtr + 8L))
                    (16L + bcLen + 7L) &&& ~~~7L''','''                elif tag = 6L then
                    // [header 16][bytecode][pad to 8][expando slot 4][pad 4]
                    let bcLen = int64 (load32i (absPtr + 8L))
                    ((16L + bcLen + 7L) &&& ~~~7L) + 8L''')
    s=rep(s,'''                elif tag = 6L then
                    rewriteRoot32 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (scanPtr + 12L)''','''                elif tag = 6L then
                    rewriteRoot32 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (scanPtr + 12L)
                    let bcLen = int64 (load32i (scanPtr + 8L))
                    rewriteRoot32 heapBase youngFromBase youngFromEnd freePtrAddr youngToEnd oldAllocPtrAddr oldGenEnd (scanPtr + ((16L + bcLen + 7L) &&& ~~~7L))''')
    s=rep(s,'''      "objSetNamedObjectPropNewShape", [ 0; 1; 2 ]
''','''      "objSetNamedObjectPropNewShape", [ 0; 1; 2 ]
      "internal_prop_set", [ 0; 1; 2 ]          // obj, key, value (passed on across obj_create)
''')
    return s
edit('js/Runtime/Builtins.fs', builtins)

def registry(s):
    s=rep(s,'''            store32i (regexpAddr + 12L) (toOffset patStr) |> ignore  // sourceOffset (as compressed ptr)

            // Finalize: align and bump alloc pointer
            let totalSize = (bpos + 7L) &&& ~~~7L
''','''            store32i (regexpAddr + 12L) (toOffset patStr) |> ignore  // sourceOffset (as compressed ptr)
            // The expando slot after the bytecode: the RegExp's own properties
            // (internal_prop_set), 0 until the first one is written.
            let expandoSlot = (bpos + 7L) &&& ~~~7L
            store64i (regexpAddr + expandoSlot) 0L |> ignore

            // Finalize: align and bump alloc pointer
            let totalSize = expandoSlot + 8L
''')
    s=rep(s,'''        // RegExp layout: [tag=6:1][flags:1][numGroups:2][lastIndex:4][bytecodeLen:4][sourceOff:4] = 16 bytes header''','''        // RegExp layout: [tag=6:1][flags:1][numGroups:2][lastIndex:4][bytecodeLen:4][sourceOff:4] = 16 bytes header,
        // the bytecode, padding to 8, then the expando slot (a reference, 4 bytes) and 4 bytes of padding''')
    return s
edit('js/Runtime/BuiltinRegistry.fs', registry)

def qcompile(s):
    s=s.replace('jsBuiltin "dyn_prop_get"','jsBuiltin "internal_prop_get"').replace('jsBuiltin "dyn_prop_set_direct"','jsBuiltin "internal_prop_set"')
    return s
edit('compiler/QuoteLang/Compile.fs', qcompile)
def meta(s):
    return rep(s,'''        "dyn_prop_get"
        "dyn_prop_set"
        "dyn_prop_set_direct"
''','''        "internal_prop_get"
        "internal_prop_set"
''')
edit('compiler/IR/BuiltinMetadata.fs', meta)
def comp(s):
    s=rep(s,'''    compileSingleBuiltin jit (createDynPropGetBuiltin ctxAddr) 2 |> ignore
    compileSingleBuiltin jit (createDynPropSetDirectBuiltin ctxAddr) 3 |> ignore
''','''    compileSingleBuiltin jit (createInternalPropGetBuiltin ctxAddr) 2 |> ignore
    compileSingleBuiltin jit (createInternalPropSetBuiltin ctxAddr) 3 |> ignore
''')
    s=rep(s,'''    compileSingleBuiltin jit (createDynPropSetBuiltin ctxAddr) 3 |> ignore
''','')
    return s
edit('js/Compile/Compile.fs', comp)
print("ok")

def context(s):
    s=rep(s,'''    if nativeDynPropBuckets = 0n then
        nativeDynPropBuckets <-
            NativeVirtualMemory.allocateZeroed
                (int64 NativeDynamicPropBucketCapacity * int64 NativeDynamicPropBucketSize)
    else
        NativeVirtualMemory.clear
            nativeDynPropBuckets
            (int64 NativeDynamicPropBucketCapacity * int64 NativeDynamicPropBucketSize)

    if nativeDynPropEntries = 0n then
        nativeDynPropEntries <-
            NativeVirtualMemory.allocateZeroed
                (int64 NativeDynamicPropEntryCapacity * int64 NativeDynamicPropEntrySize)

    Marshal.WriteInt64(contextPtr + nativeint (int ContextOffsets.DynPropBucketsBase), int64 nativeDynPropBuckets)
    Marshal.WriteInt64(contextPtr + nativeint (int ContextOffsets.DynPropBucketCapacity), int64 NativeDynamicPropBucketCapacity)
    Marshal.WriteInt64(contextPtr + nativeint (int ContextOffsets.DynPropEntriesBase), int64 nativeDynPropEntries)
    Marshal.WriteInt64(contextPtr + nativeint (int ContextOffsets.DynPropEntryCapacity), int64 NativeDynamicPropEntryCapacity)
    Marshal.WriteInt64(contextPtr + nativeint (int ContextOffsets.DynPropCount), 0L)

''','')
    s=rep(s,'''let mutable private nativeDynPropBuckets = 0n
let mutable private nativeDynPropEntries = 0n
''','')
    s=rep(s,'''       int ContextOffsets.DynPropCount, nativeDynPropEntries, NativeDynamicPropEntrySize,
       nativeDynPropBuckets, NativeDynamicPropBucketCapacity
''','')
    s=rep(s,'/// transitions, dyn-props and the accessor-setter overflow.','/// transitions and the accessor-setter overflow.')
    return s
edit('js/Runtime/Context.fs', context)
def program(s):
    s=rep(s,'shape-transitions=%d dyn-props=%d accessor-overflow=%d','shape-transitions=%d accessor-overflow=%d')
    s=rep(s,'''            (c Js.Runtime.Context.ContextOffsets.DynPropCount)
''','')
    return s
edit('js/Program.fs', program)
def summary(s):
    s=rep(s,'printfn " side tables at the end: accessor-setter overflow=%d dyn-prop=%d"','printfn " side tables at the end: accessor-setter overflow=%d"')
    s=rep(s,'''        (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.DynPropCount))
''','')
    return s
edit('app/src/Sim/SuspendConformanceTests.fs', summary)
print("ok2")

def context2(s):
    s=rep(s,'''    // Native dynamic-property side table. Shape/prototype lookup is authoritative;
    // this table is consulted only after an explicit miss.
    val mutable DynPropBucketsBase: int64         // [560:8] int64 bucket heads (1-based entry indexes)
    val mutable DynPropBucketCapacity: int64      // [568:8] power-of-two bucket count
    val mutable DynPropEntriesBase: int64         // [576:8] dense DynamicPropEntry array
    val mutable DynPropEntryCapacity: int64       // [584:8] entry capacity
    val mutable DynPropCount: int64               // [592:8] used entry count
''','''    val mutable Unused560: int64                  // [560:8] unused
    val mutable Unused568: int64                  // [568:8] unused
    val mutable Unused576: int64                  // [576:8] unused
    val mutable Unused584: int64                  // [584:8] unused
    val mutable Unused592: int64                  // [592:8] unused
''')
    s=rep(s,'''    let DynPropBucketsBase = 560L
    let DynPropBucketCapacity = 568L
    let DynPropEntriesBase = 576L
    let DynPropEntryCapacity = 584L
    let DynPropCount = 592L
''','')
    s=rep(s,'''[<Literal>]
let NativeDynamicPropBucketCapacity = 1 <<< 22

[<Literal>]
let NativeDynamicPropEntryCapacity = 1 <<< 24

[<Literal>]
let NativeDynamicPropBucketSize = 8

[<Literal>]
let NativeDynamicPropEntrySize = 40
''','''[<Literal>]
let NativeSideTableBucketSize = 8

[<Literal>]
let NativeSideTableEntrySize = 40
''')
    s=rep(s,'let NativeAccessorSetterOverflowBucketSize = NativeDynamicPropBucketSize','let NativeAccessorSetterOverflowBucketSize = NativeSideTableBucketSize')
    s=rep(s,'let NativeAccessorSetterOverflowEntrySize = NativeDynamicPropEntrySize','let NativeAccessorSetterOverflowEntrySize = NativeSideTableEntrySize')
    return s
edit('js/Runtime/Context.fs', context2)
print("ok3")

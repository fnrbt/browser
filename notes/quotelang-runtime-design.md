# QuoteLang Runtime Separation Design

## Rule

Managed code does not know JIT value representation, object layout, prototype
layout, heap layout, or JavaScript semantics.

Managed/JIT communication uses only:

- primitive integers, booleans, and enum-like codes
- opaque handles with explicit ownership/lifetime rules
- ring-buffer messages
- immutable shared buffers, including linked/scatter-gather buffers
- managed callbacks that accept and return only primitive values/handles

No runtime feature is implemented by compiling JavaScript source strings. Engine
runtime behavior is QuoteLang or native JIT runtime code. JavaScript source text
belongs in tests, fixtures, and user pages, not in the engine implementation.

## Ownership Boundaries

Managed side owns host services:

- networking, TLS, HTTP parsing/serialization where already present
- sockets and WebSockets transport
- file/device/platform APIs
- shared buffer allocation/reference counting
- event loop blocking/wakeup at the primitive message level

JIT/QuoteLang side owns language/runtime semantics:

- JS value representation and object/prototype layout
- class/prototype construction and instance allocation
- Promise, event, callback, and microtask semantics
- JSON parse/stringify semantics
- conversion between runtime values and host handles
- materialization of host responses into runtime-visible JS values

Managed may deliver "HTTP response completed with status/header/body handles".
QuoteLang decides how that becomes a `Response`, how promises settle, what
callbacks run, and what JS values are produced.

## JIT-Owned Bootstrap And Cache

The runtime bootstrap is moving to the same ownership model as ordinary
runtime execution: registration, object construction, prototype construction,
global publication, and builtin installation run from JIT/QuoteLang code.
Managed code may compile the bootstrap and start it, but it must not allocate
runtime objects, inspect runtime objects, thread constructors by hand, or
publish globals by writing heap state directly.

The eventual cache artifact should be the initialized JIT-owned runtime image:

- compiled builtin code
- initialized heap objects produced by QuoteLang bootstrap
- context/native tables needed by the JIT runtime
- symbol/name tables and shape metadata populated by JIT-owned operations

Restoring that image should not require replaying managed semantic setup. The
managed side can map memory, provide host services, and resume execution; the
runtime state itself is a JIT artifact.

Current implementation is split into two artifacts:

- Disk snapshot: compiled builtin/stub machine code plus builtin registry
  metadata. It deliberately does not contain heap, context, shape-table, or
  validity-cell bytes. Loading it reruns the cheap bootstrap/prelude on a fresh
  heap so heap objects and their shape ids are rebuilt together.
- In-memory `runtimeImage`: initialized heap/context bytes plus the matching
  shape-table prefix and validity-cell bytes. Page worlds clone this mutable
  runtime state while sharing compiled machine code.

Heap object headers contain shape ids whose meaning is relative to the active
`ShapeTableBase`/`ShapeCount`. Any future disk format that persists heap bytes
must persist the matching shape table, validity cells, name-symbol tables,
permanent-space prefix, and any remaining side tables in the same image. A heap
image without its shape image is invalid. Mutable shape pages are per-world
state; sharing is only safe for an explicitly immutable base-shape prefix with
per-world mutable suffixes and per-world validity cells.

Wrappers and trampolines that understand JIT values are temporary migration
blockers. A valid bridge accepts primitive values or opaque handles only.
Anything that decodes tags, object layout, strings, shapes, prototypes, or
property semantics on the managed side must move behind QuoteLang/JIT runtime
APIs or be removed.

## QuoteLang Modes

QuoteLang has two intended capability profiles plus a quarantined migration path:

- `gc`: ordinary managed-shape QuoteLang. Can allocate records, tuples, DUs, and
  other GC-managed runtime objects. Cannot use raw memory or typed pointer APIs.
- `typed-unsafe`: may use typed pointers/typed arrays for low-level runtime
  structures. Cannot use raw byte pointer arithmetic or raw load/store.
- `raw-migration`: temporary quarantine mode for runtime builtins that still
  use raw pointer arithmetic or raw heap layout.

New runtime code starts in `gc`. It only moves to `typed-unsafe` for a measured
layout or performance reason.

## Stdlib Authoring Rule

Alloc-allowed QuoteLang is the default language for engine stdlib semantics.
The target style is "JavaScript written in F#": allocate ordinary JS objects
and arrays through `JsHeap`, call user callbacks with `JsHeap.call*`, define
prototype methods with `JsObjectDef`/`JsClass`, and publish globals from small
registration quotations. Managed code may compile and enter that bootstrap; it
does not supply function-table indexes, wrapper objects, source snippets, JS
strings, tagged values, or heap pointers.

Low-level raw builtins are reserved for primitives beneath that surface, such
as allocation, property lookup/set, string access, and typed unsafe runtime
operations. User-visible stdlib behavior should not be written in raw
tag/layout code when it can be expressed in GC-mode QuoteLang.

The first non-JSON stdlib slice following this rule is `Array.prototype`.
Callback methods plus `sort`, `concat`, `indexOf`, `includes`, `join`, `fill`,
`slice`, `reverse`, `flat`, `unshift`, and `splice` are installed by
`Js.QuoteLang.ArrayRuntime` using the piped object-definition DSL and opaque
`JsHeap.Value` operations. The old raw `array_*` callback builtins were removed
instead of kept as an overridden fallback. Methods that are truly vararg
semantics use the opaque `JsArgs` API, so QuoteLang code can see the current
call's argument count and values without managed wrappers or fixed-arity
compatibility shims.

## Opaque JS API

QuoteLang code should consume and produce JS values through opaque APIs, not by
inspecting tags or heap layout directly:

```fsharp
module Js =
    type Val
    type Args
    type Obj<'brand>
    type Class<'brand>

    val undefined : Val
    val null_ : Val
    val bool : bool -> Val
    val int : int64 -> Val
    val intValue : Val -> int64
    val stringFromBuffer : BufferSlice -> Val
    val concat : Val -> Val -> Val

    val typeof_ : Val -> JsType
    val get : Val -> Name -> Val
    val set : Val -> Name -> Val -> unit
    val call : Val -> thisArg: Val -> Args -> Val
    val construct : Val -> Args -> Val

    val newObject : Class<'brand> -> Obj<'brand>
    val upcast : Obj<'brand> -> Val
```

This API is allowed to be implemented by typed-unsafe runtime internals. Callers
should still see opaque values and handles.

The implemented current-call argument subset is `Js.QuoteLang.JsArgs`:

```fsharp
val current : unit -> Args
val count : Args -> int64
val at : Args -> int64 -> Val
```

`current` is an opaque marker. `count` and `at` lower to JIT call-frame reads;
out-of-range reads return `undefined`. Managed code never receives the argument
array, tagged values, or frame pointers.

## Host Buffers And Fetch

Host-owned response and WebSocket bytes cross as primitive immutable-buffer-chain
handles, not as JS values. QuoteLang sees them through `HostBuffer.Chain`:

```fsharp
val HostBuffer.length : Chain -> int64
val HostBuffer.byteAt : Chain -> int64 -> int64
val HostBuffer.retain : Chain -> int64
val HostBuffer.release : Chain -> int64
```

Managed code owns transport, allocation of immutable buffer chains, and
reference counts. QuoteLang/JIT owns decoding, object materialization, promise
settlement, events, and callback dispatch.

Fetch request emission has the same rule. The current compatibility bridge is
exposed as `HostFetch.RequestId` plus primitive code-unit writers. That keeps
the migration honest while the later request format moves to ring-buffer
records and shared/linked request-body buffers.

The installed fetch/XHR/WebSocket surface lives in
`Js.QuoteLang.BrowserNetworkRuntime` and compiles in GC mode. It builds
JS-visible request/response/socket objects from primitive ids plus immutable
buffer-chain handles. Its `text`/`json` methods decode from `HostBuffer` bytes
in QuoteLang and resolve through ordinary JIT-side calls; managed transport code
does not receive JS values or inspect heap layout.

Fetch/WebSocket ring completions use the same module's GC-mode event dispatcher.
`HostEvent` exposes only primitive reads from the current payload; the dispatcher
materializes strings/events and invokes JIT-owned handlers without JS source.

## Class/Prototype DSL

The existing `JsEntityDef`/`ObjectDef` shape is a useful scaffold, but the safe
path must remove managed method bodies and source methods.

Desired safe surface:

```fsharp
let responseClass =
    jsClass "Response" {
        internalSlots [ slot<ResponseState> "state" ]
        constructor responseCtor
        prototype [
            getter "ok" responseOk
            getter "status" responseStatus
            method "text" 0 responseText
            method "json" 0 responseJson
            method "arrayBuffer" 0 responseArrayBuffer
        ]
        static [
            method "redirect" 2 responseRedirect
        ]
    }
```

Methods, getters, setters, and constructors are QuoteLang functions. They take
opaque `this`/`Args` values and return opaque `Js.Val` or branded object handles.
Class descriptors are metadata. Realization happens in JIT-owned runtime code.

Initial implemented surface:

- `Js.QuoteLang.JsHeap.Value` and `Name` are opaque handles.
- `Js.QuoteLang.JsHeap` provides markers for primitives, property access,
  arrays, strings, `globalThis`, object creation, global publication, and JSON
  stringify.
- `Js.QuoteLang.JsObjectDef` provides branded object handles and descriptor
  helpers for shape-aware assignment plus data, method, frozen, and accessor
  properties.
- `Js.QuoteLang.JsClass` provides branded `Prototype<'brand>`,
  `Instance<'brand>`, and `Class<'brand>` handles.
- Class/prototype realization lowers to JIT object operations:
  `obj_create`, `obj_create_default`, `obj_set_by_val`, and
  `js_object_define_property`.
- Prototype methods and constructor/prototype links are installed as
  non-enumerable method-style descriptors (`writable`, not `enumerable`,
  `configurable`).

This is intentionally not the old `ObjectDef` realization model. The managed
side can compile QuoteLang, but it does not allocate, inspect, or wire live JS
heap objects for this path.

Property names cross the QuoteLang surface as opaque `JsHeap.Name` handles.
QuoteLang assignment helpers lower to `obj_set_by_val`, which goes through the
shape transition path. The codegen string-literal allocator returns name-table
strings, so literal `Name` handles can populate `CurrentNameSymbol` and stamp
`PropDescriptor.NameSymbol` when new shapes are created. Heap setup code should
separate object construction from publication: runtime modules build objects in
QuoteLang, while thin registration quotations publish them with
`JsHeap.setGlobal`. Global publication therefore stays on `globalThis` and goes
through the same shape-aware path as ordinary property writes.

For runtime materialization that must create ordinary own data properties
without observing prototype setters, QuoteLang uses `JsHeap.defineOwnData`.
Lowering maps this to the JIT-owned `obj_define_own_data_by_name` primitive,
which updates shapes, stores `NameSymbol` when available, maintains write
barriers, and returns the live object handle if capacity growth moves it.
Default object creation for this path uses the JIT-owned `obj_alloc_default`
primitive. These are object/heap primitives, not JSON-specific helpers.

The old managed `ObjectDef`/`JsEntityDef` model remains migration scaffolding
only. Its unsafe pieces are:

- `defineObjectRaw` / `definePrototypeRaw` live heap allocation from managed
- `defineProperty` live heap mutation from managed
- method-body callbacks and source-method JavaScript snippets, which are now
  deleted from the product object-definition surface

The replacement shape is QuoteLang code that creates an object/prototype handle,
chains descriptor installs, and returns an opaque value:

```fsharp
let responseProto objectProto textMethod jsonMethod =
    JsObjectDef.create<ResponseBrand> objectProto
    |> JsObjectDef.defineMethod (JsHeap.nameLiteral "text") textMethod
    |> JsObjectDef.defineMethod (JsHeap.nameLiteral "json") jsonMethod
    |> JsObjectDef.asPrototype
```

## JSON Experiment

JSON is the first migration experiment because the current runtime has managed
JSON parse/stringify logic, and JSON exercises:

- recursive DUs
- record allocation
- string slices over immutable buffers
- arrays and object/member lists
- number tokens that can remain text-backed until materialization
- eventual conversion into real JS values without managed heap reads

The first target is a QuoteLang-owned JSON AST:

- parse an immutable buffer handle into `JsonValue`
- preserve strings/numbers as buffer slices where possible
- allocate AST nodes as QuoteLang DUs/records in GC mode
- materialize AST to opaque `Js.Val` through QuoteLang JS APIs
- remove managed `System.Text.Json` runtime semantics from `ObjectDef`

The parser should not copy the source by default. Strings and numbers start as
buffer slices. Unescaping and numeric conversion happen only when materializing
or stringifying requires it.

## QuoteLang Builtin Modes

New runtime builtins must be declared in one of two modes:

- `RuntimeGc`: may allocate and may use ordinary QuoteLang data structures,
  including DUs/records. It must not use raw pointer/array markers or
  load/store. Interaction with JS heap values goes through opaque `JsHeap`
  accessors.
- `LowLevelNoGc`: may use typed pointers/arrays for GC and other low-level
  runtime code. It must not allocate. Pointer byte arithmetic and untyped
  load/store stay outside this mode; use typed field/element accessors instead.

The old raw-memory compiler path is migration-only. It exists for current
raw-layout builtins that still need conversion, not as a third supported
builtin class.

Current production JSON direction:

- `JSON` is installed by QuoteLang object-definition code. `parse` and
  `stringify` are ordinary QuoteLang-created function objects whose bodies call
  the JIT-side JSON builtins; managed no longer passes function-table indexes
  into the JSON DSL, and the QuoteLang heap API no longer exposes a
  `functionFromIndex` constructor.
- QuoteLang function names for runtime object definitions are pre-seeded into the
  closure lowering metadata, so function objects are named at allocation time
  instead of through a post-allocation heap mutation helper.
- `JSON.parse` runs as JIT-compiled builtins and keeps parser temporaries in the
  native root table.
- JSON object materialization calls generic JIT heap primitives:
  `obj_alloc_default` for object creation and `obj_define_own_data_by_name` for
  own data properties. JSON parser code no longer carries shape-transition
  property writer logic.
- `JSON.stringify` runs as JIT-compiled builtins over semantic helper
  primitives: `js_value_kind`, `js_string_length_value`,
  `js_string_char_code_at`, `js_array_length_value`, `js_array_get_index`,
  `obj_keys_enum`, and `js_object_own_value_by_key`. The stringify logic no
  longer decodes JS value tags, array layout, string layout, or object shapes
  inline.
- The stringify writer roots its output string and passes a root slot through
  recursive writer calls. Any helper that allocates while enumerating object
  state must root live heap inputs and refresh absolute addresses after
  allocation.
- The QuoteLang heap API now exposes the matching opaque operations:
  `JsHeap.kind`, string length/char access, array length/index access,
  `ownEnumerableStringKeys`, and `getOwnValueByKey`.

## GC Safepoints

There are currently two different safepoint shapes:

- CPS/optimizing code computes exact allocation safepoint liveness and
  publishes a compact exact root frame around `LetAllocPtr` slow paths. Forced
  collection probes that keep heap objects live across collection pass on this
  path.
- CPS registered builtin calls use the QuoteLang builtin mode metadata.
  `LowLevelNoGc` calls preserve normal caller-save registers but do not publish
  a GC root frame; `RuntimeGc` and unannotated calls are conservative and
  publish roots.
- Baseline V4 publishes an activation frame rooted from its value stack, an
  explicit table of tagged local slots, and its environment around raw builtin
  calls. This preserves the Baseline V3 contract: tagged JS locals are walked,
  raw/intermediate frame storage is not.

The attempted exact root-frame wrapper around current direct calls and
`JsCall` wrappers was intentionally not kept: it corrupts the current mixed ABI.
That is another signal that wrapper/trampoline paths are not a foundation for
the final runtime model. Direct call safepoints need to be designed for the
JIT-owned ABI after managed semantic wrappers are removed, not patched around
the existing wrapper shape.

`__forceMinorGC()` (the runtime builtin `force_minor_gc`, an ordinary global function) uses the same native GC trampoline as the
CPS/optimizing path when it is available, then reloads the allocation pointer
from context. The targeted B4 forced-GC probes now keep locals and object
properties alive across collection.

The remaining IC/GC rule is that cache payloads are invalidated as cache data,
not as property identity metadata. The native IC arena stride is larger than
`PolyICData`; GC must walk by the arena slot size and preserve per-name metadata
stored in the slot tail.

## Transition Tracker

- Make runtime bootstrap JIT-owned: module code constructs runtime objects and
  separate registration code publishes them with `setGlobal`.
- Cache the initialized JIT heap plus compiled builtin/bootstrap code as the
  runtime image.
- Keep JSON as the clean test case: no managed JSON semantics, no managed heap
  reads, object materialization through opaque QuoteLang heap APIs.
- Move fetch and WebSocket materialization to ring-buffer messages plus
  immutable/shared buffer handles; managed handles transport only.
- Use `HostBuffer`/`HostFetch` as the first explicit network boundary while
  replacing source-prelude fetch/XHR code with QuoteLang runtime modules.
- Replace managed semantic wrappers with QuoteLang/JIT builtins or primitive
  host callbacks.
- Keep baseline-v4 and CPS GC contracts explicit: B4 walks tagged frame slots
  from its local-root table; CPS/optimizing uses exact stack maps.

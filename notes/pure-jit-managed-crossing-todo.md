# Pure-JIT Managed Crossing Migration Todo

## Goal

Remove ordinary JS semantics from managed callback paths. Page JS must not call
into F# for core language/runtime behavior, and managed runtime code must not
re-enter JS through ad-hoc invocation helpers for semantic callbacks.

## Disallowed Paths

- JIT JS -> `registerJsCallTrampoline` -> F# callback.
- JIT JS -> F# runtime method -> `invokeFnApplyManaged` -> JIT.
- F# runtime -> `invokeMethod` -> JS function for page callback semantics.

## Allowed Paths

- JIT JS -> generated adapter -> native/JIT builtin.
- JIT JS -> source/runtime JS method -> native/JIT builtin.
- Managed host -> explicit host boundary entrypoint -> JIT job, for browser events/IO only.
- JIT/managed IPC -> `ManagedBoundary` primitives, generation-checked object handles,
  refcounted shared buffers, and ring-buffer payloads. Raw tagged JS values and
  JIT heap pointers are legacy-only and fail when `JS_MANAGED_BOUNDARY_STRICT=1`.

## Boundary API

- `js/Runtime/ManagedBoundary.fs` owns primitive payload types, refcounted
  shared buffers, callback surface classification, and generation-checked
  handle tables.
- `engine/NativeBridge.fs` node handles are now slot/generation ids in an `int`
  wire format, with refcount hooks and stale-handle invalidation.
- `js/Runtime/LegacyManagedRuntime.fs` is the quarantine for pre-migration
  global/heap/value helpers. Do not add new crossings there.

## Phase 1: Inventory And Guardrails

- Inventory `defineMethodValue`, `defineMethodProperty`, `p.Method`, `RuntimeMethod`, and `registerJsCallTrampoline`.
- Inventory `invokeMethod`, `invokeFnApplyManaged`, and `JsReceiver.Apply` callsites.
- Inventory `registerDomBuiltin*` and classify host-boundary-only calls.
- Add a debug/fatal guard for page JS entering managed JS-call trampolines.
- Keep a short allowlist for explicit host-boundary DOM operations only.

Status: basic guardrails are installed. `registerDomBuiltin*`,
`registerJsCallTrampoline`, `domValueTo*`, managed value-return helpers,
`num_to_string`, and `invokeFnApplyManaged` are now classified as legacy raw
crossings and are blocked by strict boundary mode.

## Phase 2: Function Prototype

- [x] Convert `Function.prototype.apply` from `p.Method` to a generated/native adapter over `fn_apply`.
- [x] Convert `Function.prototype.call` away from `p.CallMethod` and `invokeMethod`.
- [x] Convert `Function.prototype.bind` away from managed callback allocation/invocation.

Required apply subcases:

- `f.apply(null, [])`.
- `f.apply(null, null)` and `f.apply(null, undefined)`.
- `f.apply(null, arguments)`.
- Nested `return f.apply(...)` inside caller `try/catch`.
- Non-callable receiver throws `TypeError` through JS unwind.

## Phase 3: Remove Managed Callback Runtime Methods

- Rename or restrict `p.Method`/`defineMethodValue` to host-boundary-only APIs.
- Convert core prototypes to source methods or native/JIT builtins.
- Prioritize `Object`, `Array`, `Promise`, `Map`, `Set`, `Reflect`, `JSON`, and primitive prototypes.

## Phase 4: Remove Managed Re-entry Helpers

- Ban `invokeFnApplyManaged` for JS-visible behavior.
- Replace `invokeMethod` callback dispatch with queued JIT jobs.
- Create one explicit host-to-JIT job entrypoint for timers, events, fetch/XHR/IDB, and custom elements.

## Phase 5: Enforce

- Make page JS tests fail on unapproved `registerJsCallTrampoline` entry.
- Make core runtime fail if `p.Method` is used outside explicit host-boundary code.
- Remove or quarantine old managed invocation helpers.

## Current First Slice

- Function prototype `call`/`apply`/`bind` is no longer the first blocker.
- `Array.isArray`, `Array.from`, `Array.of`, `Array.prototype.push`,
  Array callback methods, Array `sort`/`concat/indexOf/includes/join/fill/
  slice/reverse/flat/unshift/splice`, `Reflect.ownKeys`, `Reflect.getPrototypeOf`,
  `Reflect.get`, and Function `call`/bound-arg `bind` have strict-mode probes.
- `Reflect.has`, `Reflect.set`, `Reflect.deleteProperty`,
  `Reflect.apply`, `Reflect.construct`, `Reflect.defineProperty`,
  `Reflect.setPrototypeOf`, `Reflect.isExtensible`,
  `Reflect.preventExtensions`, and Object freeze/seal/extensibility statics
  have been moved off managed methods for the converted paths and have a
  strict-mode focused probe. The old public delete compatibility helpers now
  share the same JIT-owned delete builtin instead of allocating managed
  callback functions, and that builtin writes the same deleted sentinel used
  by ordinary JIT `delete`. The public `jsInstanceOfOp` helper now shares the
  JIT-owned `js_instanceof` builtin instead of prototype walking in managed
  code. The public `forInKeysIter` helper now always uses the JIT-owned
  `obj_keys_enum_proto` builtin instead of managed prototype enumeration, and
  the dead managed prototype-enumeration helper has been removed. The
  baseline-v4 `Proxy` compatibility placeholder is also now a JIT builtin
  instead of a managed target-returning callback. The baseline-v4 source-method
  compatibility hook for `Event.preventDefault` now installs a JIT builtin, and
  the unsupported source-method fallback uses the JIT legacy no-op stub instead
  of registering a managed callback. The core `dynamicImportImpl` wrapper now
  comes from GC-mode QuoteLang beside `Promise` and resolves on the JIT side;
  the old managed wrapper that invoked `dynamic_import` and `Promise.resolve`
  with raw tagged values is gone. Real host-backed module loading remains a
  separate IPC/buffer migration item. The internal TypeError/ReferenceError
  sentinels now use the constructor/prototype handles kept from bootstrap
  construction instead of doing their own extra managed global/prototype lookup;
  Baseline v4 missing-global reads now perform the binding-existence check and
  ReferenceError sentinel load on the JIT side. Bootstrap
  `Error.prototype.toString` is now a GC-mode QuoteLang/JIT builtin, the
  bootstrap `RegExp` constructor is only a JIT `regex_compile` placeholder
  until `Js.QuoteLang.RegExpRuntime` installs the real surface, and the dead
  managed regex heap readers/writers have been removed. Bootstrap `Symbol`
  now uses the GC-mode QuoteLang installer directly; the managed Symbol
  constructor/registry/prototype-method scaffold has been deleted. Bootstrap
  `Array`, typed-array constructors, and `Number` now point at temporary
  JIT-owned bootstrap builtins instead of managed callbacks/RuntimeMethod
  bodies. `ArrayRuntime` owns the real `Array.isArray`/`Array.from`/`Array.of`
  statics directly, so it no longer copies functions back from the bootstrap
  constructor. The typed-array bootstrap object shape is still a stopgap, but
  managed code no longer decodes constructor arguments or writes the heap
  representation for that path. The legacy `Function` constructor callback has
  been replaced by a JIT bootstrap stub plus a GC-mode QuoteLang public
  constructor that returns an inert generated function without dynamic source
  compilation. The old `dynCompileNative` helper is no longer published as a
  global; real `Function` dynamic compilation is blocked on a future primitive
  buffer IPC design. The legacy Error republish/prototype-repair loop remains
  quarantined.
- Spread calls no longer route through the managed `fnApplyNative` trampoline
  or `arraySpreadNative`; the non-standard globals are removed. JsIR
  spread-array construction uses internal builtins and `array_spread_append`
  is compiled as a JIT builtin. `Array.from` now uses the native
  `js_array_from_static` path for the converted surface.
- The generic native function adapter path is unblocked. Raw-call cleanup now
  avoids restoring `RSP` from JIT-owned `R15`, Object/Function/Array adapters
  use stable stack homes, and the shared x64 SIB encoder handles RBP/R13 bases.
- Array callback APIs are the first stdlib slice using the intended GC-mode
  QuoteLang style: methods are installed from `Js.QuoteLang.ArrayRuntime`,
  callbacks are invoked with JIT-side `JsHeap.call*`, and the old raw
  `array_*` callback builtins/prototype registrations are gone.
- The same `ArrayRuntime` module now owns the practical non-callback array
  prototype surface (`indexOf/includes/join/fill/slice/reverse/flat/unshift/
  splice`) for the converted path. `unshift`, `splice`, and `concat` read the
  actual current call arguments with opaque `JsArgs.current/count/at`, so these
  methods no longer rely on fixed compatibility arities or managed vararg
  wrappers. The old bootstrap `Array.prototype.@@1` managed iterator factory
  and managed `Array.iterator.next` path have been deleted; array iterators are
  now provided by `ArrayRuntime` only.
- `StringRuntime` now owns the practical String prototype surface in GC-mode
  QuoteLang. Baseline V4 direct named reads use a primitive property-hash
  lookup on the non-IC path, and default global binding reads use the same hash
  lookup. Direct String method calls and ordinary global reads no longer read
  managed-owned heap strings from the name table; the strict String probe covers
  string literals, variable receivers, direct `String.prototype` reads, and the
  opt-in mono-IC slow path.
- The old opt-in `JS_OBJECTDEF_ERGONOMIC` and `JS_OBJECTDEF_NATIVE` prototype
  experiments are gone; they installed non-standard Object/Array prototype
  methods backed by managed callbacks or raw QuoteLang experiments.
- Full-browser QuoteLang DOM now owns the window platform hooks for viewport
  dimensions, scroll functions, location navigation/reload, and history
  navigation/state publication. The host side sees only primitive arguments
  and text-slot ids; Baseline V4 global binding reads invoke accessors on the
  JIT side, and the legacy global dynamic mirror no longer masks JIT-owned
  accessor properties.
- Full-browser `matchMedia` now uses HostDom text-slot IPC and a primitive
  boolean return instead of the legacy `bc_match_media` callback that decoded
  a JS string in managed code.
- Next burn-down order:
  1. Convert remaining small `ObjectDef`/`Object` managed methods that map
     directly to existing JIT builtins.
  2. Convert callback-heavy APIs (`Promise`, `Map`, `Set`) to JIT-owned
     `fn_apply` dispatch or queued JIT jobs.
  3. Continue DOM/browser bootstrap migration from managed wrappers to
     QuoteLang classes over primitive host handles and buffers.

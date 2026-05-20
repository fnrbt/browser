# QuoteLang Runtime Transition Tracker

## Invariants

- [ ] Managed code never reads JIT heap memory.
- [ ] Managed code never writes JIT heap memory.
- [ ] Managed code never branches on JS value representation.
- [ ] Managed code never implements JS runtime semantics.
- [ ] Managed/JIT crossings use only primitives, handles, callbacks, ring-buffer messages, and immutable buffers.
- [ ] Runtime implementation contains no JavaScript source snippets.
- [ ] New QuoteLang code uses `gc` mode by default.
- [ ] Raw pointer arithmetic/load/store is quarantined to `legacy-raw` migration code.

## Live Boundary Burn-Down

Use this section as the concrete work queue for removing managed boundary
violations. The invariant is stricter than "strict tests pass": managed code
must not inspect tagged values, JIT heap layout, object shapes, JS strings, or
closure/function representation. Host/browser code may only cross through
primitive values, opaque handles, ring-buffer messages, managed callbacks that
do not receive JS values, and immutable/refcounted buffers.

Audit commands:

```sh
rg -n "invokeFnApplyManaged|recordLegacyRawJsValueUse|recordLegacyManagedToJitUse|registerManagedCallbackSurface|LegacyRawJsValueCompatibility|LegacyManagedToJitCompatibility|defineMethodProperty jit|MethodV\\(" js app compiler engine -g'*.fs'
rg -n "LegacyManagedRuntime\\.|JsValue\\.FromBits|Tagged\\.isHeap|Tagged\\.isSmi|objectPtrFromVal|heapAbsolute|Marshal\\.(Read|Write)" js app compiler engine -g'*.fs'
```

Current high-level counts from the audit are dominated by
`app/src/BrowserDomBridge.fs` and `js/Runtime/ObjectDef.fs`. Treat those as the
primary burn-down files; `Compile.fs` owns the compatibility machinery and
should shrink as call sites disappear.

- [x] **Adapter correctness blocker.**
      Generic function/method adapters now use the strict raw-call pattern
      without restoring `RSP` from the JIT-owned `R15`, and the hand-written
      Object/Function/Array adapters have strict arity smoke coverage. The
      `Reflect.get -> obj_get_by_val` conversion and bound-argument
      `Function.prototype.bind` probe both pass strict mode. Also fixed the
      x64 `leaRegSib` encoder so RBP/R13 SIB bases use the required disp0 form.
- [ ] **`ObjectDef` managed method surface.**
      Remaining managed callbacks include primitive and legacy browser
      helpers. Promise construction, reactions, handler throws, static
      combinators, and unhandled-rejection dispatch are now QuoteLang/JIT-owned;
      the old managed Promise scaffold has been removed from `ObjectDef`.
      Convert remaining surfaces to
      QuoteLang/JIT builtins or JIT-owned queued jobs; do not replace one
      managed wrapper with another. The overwritten managed Map/Set/WeakMap/
      WeakSet bootstrap surface has been removed; collections are published by
      `Js.QuoteLang.CollectionRuntime`. `Object.getPrototypeOf` and
      `Object.create` are now JIT builtin functions even during bootstrap, so
      the later registered-prototype repair no longer has to overwrite managed
      callbacks for those statics. `Array.of` bootstrap now uses the same
      JIT-owned varargs adapter as the registered-prototype path instead of a
      managed argument-packaging callback. The public `Array` constructor is
      now overlaid by GC-mode QuoteLang and reuses the existing JIT-owned
      statics/prototype from the bootstrap scaffold. `Object` construction is
      now a JIT builtin as well, so `Object()`/`new Object()` no longer enter
      managed value decoding. `String` and `Boolean` constructors are also JIT
      builtins now; the GC-mode `String`/`Number` constructors use
      `JsArgs.current()` so no-arg calls remain distinguishable from explicit
      `undefined`. `String.fromCharCode` is no longer a bootstrap managed
      method and is installed from GC-mode QuoteLang. The modern `Symbol`
      surface is now overlaid from GC-mode QuoteLang as well: construction,
      `Symbol.for`/`Symbol.keyFor`, well-known static values, and prototype
      methods are JIT-owned, with only primitive context-slot publication.
      `encodeURI`/`encodeURIComponent`/`decodeURI`/`decodeURIComponent` are
      now installed from GC-mode QuoteLang instead of managed identity stubs or
      an inline JavaScript source snippet.
      `Object.keys`/`Object.values`/`Object.entries` no longer allocate
      bootstrap managed callback functions; initial Object construction uses
      JIT builtin functions and the final runtime surface is overlaid from
      GC-mode QuoteLang. Dead managed installer factories for
      `Object.setPrototypeOf`, `Object.create`, and `Object.defineProperties`
      have been removed; the legacy reference path keeps only the lower-level
      helper functions it still calls. The unused `ObjectDef` wrapper DSL
      (`JsVal`/`JsArgs`/`JsReceiver`/`JsArrayHandle` plus managed/source method
      definer entry points) has been removed from the prototype registration
      scaffold. The old `defineMethodValueFromSource` adapter for the
      JavaScript-snippet Promise unhandled-rejection queue has also been
      deleted; unhandled rejection event delivery is owned by
      `BrowserPromiseRuntime`. The dead managed `enqueueMicrotaskViaBuiltin`
      helper has been removed after the last managed thenable wrapper user was
      deleted. The public `objDeleteByNameOp`/`objDeleteByKeyOp` compatibility
      helpers now point at the JIT-owned `reflect_delete_property` builtin
      instead of managed callbacks that return a tagged boolean; the builtin
      now writes the same deleted sentinel used by ordinary JIT `delete`.
      `jsInstanceOfOp` now points at the JIT-owned `js_instanceof` builtin, and
      the old managed prototype-walking callback plus the dead managed `jsIn`
      shim were removed. `forInKeysIter` now always points at the JIT-owned
      `obj_keys_enum_proto` builtin instead of managed prototype enumeration,
      and the dead managed prototype-enumeration helper has been removed. The
      baseline-v4 `Proxy` compatibility placeholder now points at a JIT-owned
      builtin instead of allocating a managed target-returning callback. The
      baseline-v4 source-method compatibility hook for `Event.preventDefault`
      now points at a JIT builtin, and unsupported source-method fallback uses
      the JIT legacy no-op stub instead of registering a managed callback.
      The core `dynamicImportImpl` global is now installed from GC-mode
      QuoteLang next to `Promise`, and the old managed wrapper that called
      back into JIT with raw tagged values has been removed. Real dynamic
      module loading still needs a primitive/buffer IPC design before it can be
      re-enabled on the strict path. The internal TypeError/ReferenceError
      sentinels now use the constructor/prototype handles kept from bootstrap
      construction instead of doing their own extra
      `LegacyManagedRuntime.getGlobalProperty`/`getNamedProperty "prototype"`
      lookup. Baseline v4 missing-global reads now perform the
      binding-existence check and ReferenceError sentinel load on the JIT side.
      Bootstrap `Error.prototype.toString` is now a GC-mode QuoteLang/JIT
      builtin. The bootstrap `RegExp` constructor is only a temporary
      JIT-owned `regex_compile` function shell so `RegExpRuntime` can recover
      the prototype; the old managed regex state reader and raw RegExp object
      allocator have been deleted. The legacy bootstrap Array iterator factory
      and `Array.iterator.next` managed method have also been removed because
      `Js.QuoteLang.ArrayRuntime` owns `Array.prototype[Symbol.iterator]`.
      Bootstrap `Symbol` now runs the GC-mode QuoteLang installer directly,
      and the managed Symbol constructor/registry/prototype-method scaffold
      has been deleted. Bootstrap `Array`, typed-array constructors, and
      `Number` now use temporary JIT-owned bootstrap builtins instead of
      managed callbacks/RuntimeMethod bodies. `ArrayRuntime` owns
      `Array.isArray`/`Array.from`/`Array.of` directly instead of copying
      statics from the bootstrap constructor. The typed-array bootstrap shape
      is still a stopgap ordinary JIT object, but managed code no longer
      decodes the constructor arguments or writes typed-array heap state.
      `Function` now uses a JIT bootstrap stub and the public constructor is
      overlaid from GC-mode QuoteLang. It returns an inert generated function
      without entering managed dynamic compilation; the old `dynCompileNative`
      helper global has been removed. Real dynamic `Function` source
      compilation is deferred until source text can cross as primitive
      buffers/handles instead of managed heap reads. The legacy Error
      republish/prototype-repair loop remains quarantined until the bootstrap
      scaffold is removed.
- [ ] **Managed-to-JIT re-entry.**
      `Compile.invokeFnApplyManaged` remains the banned dispatch mechanism.
      QuoteLang Promise `then`/`catch` handler dispatch now queues and drains
      JIT-owned reactions through `fn_apply_protected`, so handler throws are
      captured on the JIT side and child promises are rejected without managed
      re-entry. The legacy `ObjectDef` Promise implementation that used
      managed `invokeMethod`/`invokeFnApplyManaged` has been deleted, along
      with the Promise source-snippet unhandled-rejection dispatch adapter.
      Remaining users include other host/bootstrap callbacks. Replace
      them with JIT calls through `fn_apply`/`fn_apply_protected` from JIT-owned
      runtime code or queued JIT jobs. Spread-call lowering no longer uses the
      old managed `fnApplyNative` trampoline, the non-standard helper global
      has been removed, and lowered `for...of` materialization now uses a
      GC-mode QuoteLang helper instead of managed iterator re-entry. The dead
      managed bound-function factory and its managed argument-array packaging
      path have been deleted; live `Function.prototype.bind` uses the
      JIT-owned `bound_call_invoker`.
- [ ] **Browser DOM bridge legacy shims.**
      `BrowserDomBridge.fs` still installs managed methods for custom
      elements, IndexedDB, typed arrays/DataView, URL legacy aliases,
      EventTarget, MediaSource, Date, and the legacy full-browser DOM
      bootstrap. These must move to QuoteLang classes backed by primitive host
      handles/buffers, with host queries exposed as primitive callbacks only.
      The modern DOM surface now publishes Blob, File, and FileReader from
      GC-mode QuoteLang; FileReader completion is queued as JIT microtasks, and
      fixture coverage exercises Blob text, File metadata, FileReader
      text/data URL/array-buffer reads, and abort without managed value
      wrappers. URLSearchParams is now published from the same JIT-owned DOM
      runtime with parse, mutation, sort, enumeration-array, encoding/decoding,
      and URL.searchParams fixture coverage; lookups compare string contents
      through opaque `JsHeap` string accessors instead of managed heap strings
      or value representation. FormData is also published from GC-mode
      QuoteLang; its entries live as JIT heap arrays behind a non-enumerable
      internal property, `new FormData(form)` scans host controls through
      primitive DOM handle traversal, callbacks run through `JsHeap.call3`,
      and fixture coverage exercises mutation, enumeration, `forEach`, and
      form-backed construction. The legacy BrowserDomBridge FormData installer
      has been deleted, so FormData has no reachable managed wrapper path.
      Dead top-level IndexedDB helper functions that decoded tagged values and
      walked heap arrays have also been removed from `BrowserDomBridge.fs`.
- [ ] **Raw JS value conversion helpers.**
      `Compile.domValueTo*`, `domFloat`, `MethodFrame`, dynamic compile/import,
      Baseline V3 OSR callbacks, and trace callbacks are still instrumented as
      legacy raw crossings. Keep them failing under
      `JS_MANAGED_BOUNDARY_STRICT=1`; shrink their reachable use.
- [ ] **Legacy/reference quarantine.**
      `js/Compile/reference/baseline-legacy/*`, baseline compatibility probes,
      and tests may still decode tagged values. Mark as non-modern runtime or
      remove from the product path before enforcing the invariant globally.

Strict-mode verification gates:

- [x] JSON parse/stringify modernized: no managed JSON semantics.
- [x] Fetch/XHR/WebSocket network suite passes with `JS_MANAGED_BOUNDARY_STRICT=1`.
- [x] Modern DOM core/network strict suites pass for the converted paths.
- [x] Modern DOM fixture covers Blob/File/FileReader and promise-only
      microtask draining through `__browserRuntimeRunFor`.
- [x] Modern DOM fixture covers URLSearchParams parsing, duplicate keys,
      mutation, sorting, serialization, and URL.searchParams construction in
      the GC-mode QuoteLang DOM runtime.
- [x] Modern DOM fixture covers `customElements.define/get/whenDefined`,
      constructor/prototype upgrade, connected/disconnected lifecycle
      callbacks, and observed-attribute callbacks in the GC-mode QuoteLang DOM
      runtime. The registry resolves names by opaque JIT string contents, so
      host tag-name buffers do not require managed heap inspection.
- [x] `Array.isArray`, `Array.from`, `Array.of`, and `Array.prototype.push`
      pass strict probes; the bootstrap statics and temporary constructor are
      JIT-owned, with the final public `Array` surface overlaid from GC-mode
      QuoteLang.
- [x] Typed-array bootstrap constructors are temporary JIT-owned ordinary-object
      constructors for the reachable strict surface; managed code no longer
      decodes constructor arguments or writes typed-array heap fields.
- [x] `Array.prototype.keys/values/entries/forEach/map/filter/flatMap/reduce/
      reduceRight/find/findIndex/findLast/findLastIndex/every/some/sort/concat/indexOf/
      includes/join/fill/slice/reverse/flat/unshift/splice` are installed from
      GC-mode QuoteLang (`Js.QuoteLang.ArrayRuntime`) using opaque `JsHeap`
      calls; the raw `array_*` callback builtins and legacy callback prototype
      registrations were removed. `unshift`, `splice`, and `concat` now read
      the actual current call arguments through opaque `JsArgs` lowering
      instead of fixed compatibility arities.
- [x] `Array.prototype[Symbol.iterator]` is installed from GC-mode QuoteLang
      with JIT-owned iterator state and result objects. The old bootstrap
      managed iterator factory/`next` path has been deleted.
- [x] `Map` and `Set` are published from GC-mode QuoteLang
      (`Js.QuoteLang.CollectionRuntime`) with JIT-side callback invocation and
      iterator consumption.
- [x] `WeakMap` and `WeakSet` are published from GC-mode QuoteLang
      (`Js.QuoteLang.CollectionRuntime`) with object-key storage owned by the
      JIT heap; the legacy managed WeakMap prototype relink is disabled.
- [x] `MessageChannel`/port delivery is published from GC-mode QuoteLang
      (`Js.QuoteLang.BrowserMessageRuntime`) with queued message records and
      handler invocation on the JIT side.
- [x] Core `Promise` construction, pending resolution, `then`, `catch`, and
      `Promise.all/race/allSettled/any` strict dispatch are installed from
      GC-mode QuoteLang (`Js.QuoteLang.BrowserPromiseRuntime`) with JIT-owned
      reaction queues.
- [x] Promise handler exceptions and browser `unhandledrejection` dispatch are
      handled inside QuoteLang/JIT-owned Promise jobs. Full QuoteLang DOM
      coverage exercises thrown handlers, handled rejection suppression, and
      `preventDefault`.
- [x] Error constructors (`Error`, `TypeError`, `RangeError`, `SyntaxError`,
      `ReferenceError`, `URIError`, `EvalError`) are installed from GC-mode
      QuoteLang with ordinary heap objects and prototypes.
- [x] `Object.prototype.toString`, `Boolean.prototype.toString`, and
      `Boolean.prototype.valueOf` are installed from GC-mode QuoteLang for the
      strict modern path; the old source/managed fallback remains legacy
      quarantine only.
- [x] `Function` construction is installed from GC-mode QuoteLang for the
      strict modern path. It currently returns an inert generated function
      instead of dynamically compiling source; dynamic source compilation is
      quarantined until it can use primitive buffer IPC.
- [x] `String.fromCharCode` and `String.prototype.at/charAt/charCodeAt/codePointAt/substring/slice/
      substr/indexOf/lastIndexOf/startsWith/endsWith/includes/toUpperCase/
      toLowerCase/trim/trimStart/trimEnd/replace/match/search/split/concat/
      repeat/padStart/padEnd` are installed from GC-mode QuoteLang
      (`Js.QuoteLang.StringRuntime`) using opaque `JsHeap` helpers. Baseline
      V4 direct named reads now use a primitive property-hash lookup for the
      non-IC path, and default global binding reads use the same hash path, so
      managed name-table heap strings are not consulted for String runtime
      dispatch or ordinary global reads.
- [x] `Number`, `Number.isNaN/isFinite/isInteger/isSafeInteger`,
      `Number.prototype.toString/toLocaleString/toFixed/valueOf`, and global
      `parseFloat`/`parseInt`/`isNaN`/`isFinite` are installed from GC-mode
      QuoteLang (`Js.QuoteLang.NumberRuntime`) over opaque numeric helpers and
      strict v4 coverage. The bootstrap `Number` constructor is also a
      JIT-owned builtin instead of a managed `RuntimeMethod`.
- [x] `Math` constants and methods are installed from GC-mode QuoteLang
      (`Js.QuoteLang.MathRuntime`) over opaque numeric helpers/JIT intrinsics,
      with no JS-visible managed callbacks and strict v4 coverage.
- [x] `console` methods are installed from GC-mode QuoteLang
      (`Js.QuoteLang.ConsoleRuntime`) and write through JIT console-buffer
      builtins; the DOM QuoteLang console uses the same path, so managed code
      only flushes bytes.
- [x] `performance` and `performance.timing` are installed from GC-mode
      QuoteLang (`Js.QuoteLang.PerformanceRuntime`) over a primitive monotonic
      host-clock callback; the legacy browser bridge no longer overwrites it
      with managed JS-visible methods.
- [x] `Date`, `Date.prototype`, and the reachable Date statics are installed
      from GC-mode QuoteLang (`Js.QuoteLang.DateRuntime`) over a primitive Unix
      millisecond host-clock callback; the legacy browser bridge no longer
      installs managed Date wrappers or source-snippet Date methods.
- [x] Spread call/argument-array construction uses JIT-owned helpers:
      JsIR lowering builds the temporary array with internal builtins,
      `array_spread_append` is a QuoteLang/JIT builtin, and the old
      JS-visible `arraySpreadNative` managed helper is removed.
- [x] `Function.prototype.call` and `Function.prototype.bind` pass strict
      adapter probes.
- [x] Lowered `for...of` uses GC-mode QuoteLang `forOfIter`, including custom
      iterator and string materialization strict probes, with no managed
      iterator lookup or callback re-entry.
- [x] `RegExp` construction plus `RegExp.prototype.toString/source/flags/test/exec`
      are owned by GC-mode QuoteLang (`Js.QuoteLang.RegExpRuntime`) and pass a
      strict constructor/prototype probe. Regex bytecode execution remains a
      native JIT builtin; the JS-visible surface no longer calls back into
      managed code. Bootstrap now uses only a JIT `regex_compile` placeholder
      to carry the prototype until QuoteLang installs the real constructor;
      managed regex heap inspection/allocation is gone from `ObjectDef`.
- [x] `Reflect.ownKeys`, `Reflect.getPrototypeOf`, and `Reflect.get` pass
      strict probes.
- [x] `Reflect.has`, `Reflect.set`, `Reflect.deleteProperty`,
      `Reflect.apply`, `Reflect.construct`, `Reflect.defineProperty`,
      `Reflect.setPrototypeOf`, `Reflect.isExtensible`,
      `Reflect.preventExtensions`, and Object freeze/seal/extensibility
      statics use JIT builtins and pass a strict focused probe.
- [x] `Object.getPrototypeOf` and `Object.create` bootstrap statics use
      JIT-owned builtins and pass strict v4 coverage.
- [x] `Object()` and `new Object()` use a JIT-owned constructor builtin and
      pass strict v4 coverage.
- [x] `String()` and `Boolean()` use JIT-owned constructor builtins and pass
      strict v4 coverage.
- [x] `Symbol`, `Symbol.for`/`Symbol.keyFor`, well-known symbols, and
      `Symbol.prototype.toString`/`valueOf` are installed from GC-mode
      QuoteLang over opaque symbol allocation/context-publication helpers and
      pass strict v4 coverage. The old bootstrap managed Symbol scaffold has
      been removed, so `ObjectDef` no longer creates a temporary managed
      Symbol constructor before the QuoteLang surface is installed.
- [x] URI globals are installed from GC-mode QuoteLang and pass strict v4
      coverage without managed callbacks or runtime JavaScript source.
- [x] `Object.keys`/`Object.values`/`Object.entries` avoid bootstrap managed
      callbacks, are overlaid from GC-mode QuoteLang, and pass strict v4
      coverage.
- [x] Full `ObjectDef` core prototype suite passes with strict mode.
      `--sim-jsruntime-test` reports `JS Runtime Regression Tests` as
      `113/113 passed`; the surrounding sim harness still has unrelated
      sandbox HTTP permission failures.
- [x] Full DOM/browser bootstrap suite passes with strict mode.
      `JS_MANAGED_BOUNDARY_STRICT=1 JS_QUOTELANG_DOM_FULL_BROWSER=1
      --dom-fixture-test` passes `5/5`.
- [x] Full DOM/browser platform hooks pass under strict mode.
      `--dombridge-modern-core-test` covers the full-browser QuoteLang path
      with `innerWidth`/`innerHeight`, scroll functions, location/history,
      and the primitive test-report channel. Baseline V4 global binding reads
      now invoke accessor getters like property reads, and the legacy global
      dynamic mirror no longer overrides JIT-owned accessors.
- [x] Full DOM/browser `matchMedia` uses a primitive/text-slot host query
      instead of the legacy `bc_match_media` string-decoding callback; strict
      platform coverage checks viewport-dependent true/false results.
- [ ] Strict boundary mode can become default for runtime tests.

## Design Work

- [x] Record the separation rule and ownership model.
- [x] Keep the existing class/prototype descriptor shape as a scaffold.
- [x] Define the safe direction for class/prototype realization.
- [x] Restore the Baseline V4 GC frame contract: explicit tagged local roots,
      raw/intermediate slots not walked.
- [x] Align native IC arena GC invalidation with the allocator slot stride.
- [x] Add explicit QuoteLang builtin mode annotations: `RuntimeGc` and
      `LowLevelNoGc`.
- [x] Make CPS registered-builtin call safepoints annotation-driven:
      `RuntimeGc`/legacy calls publish roots, `LowLevelNoGc` calls do not.
- [ ] Convert legacy raw builtins onto one of the two annotated modes.
- [x] Pick JSON as the first GC QuoteLang experiment.
- [x] Add initial opaque `JsHeap.Value`/`Name`, `JsObjectDef`, and `JsClass` handles.
- [x] Add an opaque current-call `JsArgs` API for QuoteLang stdlib methods
      that need exact rest-argument behavior without managed wrappers.
- [x] Add QuoteLang shape-aware property/global publication helpers using `Name` handles.
- [x] Add JIT-owned default object allocation and own-data property materialization primitives for QuoteLang/JSON.
- [x] Add opaque QuoteLang heap helpers for value kind, string access, array access, enumerable keys, and own-key value lookup.
- [ ] Define the final opaque `Js.Val`/`Js.Args`/`Js.Class` QuoteLang API.
- [ ] Define branded object/internal-slot handles.
- [x] Define initial immutable linked-buffer QuoteLang access APIs.
- [x] Define primitive-only host fetch request emission APIs.
- [x] Replace remaining per-code-unit host fetch envelope emission with an
      immutable buffer-chain handoff.
- [ ] Define a source-snippet ban and CI/audit rule for runtime files.

## JSON Lane

- [x] Add a QuoteLang-owned JSON AST experiment.
- [x] Add GC-mode lowering probes for JSON DUs/records.
- [x] Model JSON input as primitive buffer handles plus byte access markers.
- [ ] Implement shared-buffer byte/slice builtins on the JIT side.
- [ ] Add recursive JSON scanner/parser in QuoteLang GC mode.
- [ ] Preserve JSON strings/numbers as immutable-buffer slices.
- [ ] Add QuoteLang materializer from JSON AST to opaque JS values.
- [x] Replace managed `JSON.parse` in `ObjectDef`.
- [x] Replace managed `JSON.stringify` in `ObjectDef`.
- [x] Move `JSON.stringify` off inline tag/shape/array/string decoding and onto JIT-side semantic helpers.
- [x] Remove managed FuncTable-index handoff from JSON object installation;
      JSON methods are QuoteLang-created function objects.
- [x] Remove the QuoteLang `functionFromIndex` marker from the runtime DSL.
- [x] Delete `System.Text.Json` runtime dependency from JS runtime.

## Stdlib Lane

- [x] Establish GC-mode QuoteLang as the stdlib authoring layer: runtime code
      should look like JS semantics written in F# over `JsHeap.Value`, not raw
      tag/layout manipulation.
- [x] Move Array callback methods, sort, and concat to a piped
      `JsObjectDef` installation over `Array.prototype`.
- [x] Move `Array.prototype.keys/values/entries/indexOf/includes/join/fill/
      slice/reverse/flat/unshift/splice` into the same GC-mode QuoteLang
      installation.
- [x] Move Array `Symbol.iterator` into the same GC-mode QuoteLang
      installation.
- [x] Publish `Map` and `Set` from GC-mode QuoteLang (`CollectionRuntime`)
      with ordinary heap storage, callback invocation through `JsHeap.call*`,
      and JIT-owned iterators.
- [x] Publish `WeakMap` and `WeakSet` from GC-mode QuoteLang
      (`CollectionRuntime`) so modern object-key operations no longer use
      managed hidden slots or weak-map native stores.
- [x] Install the core `Promise` surface from GC-mode QuoteLang for the strict
      runtime path; pending executor resolver callbacks, static combinator
      reactions, and handler dispatch stay in the JIT microtask queue.
- [x] Add a proper opaque `JsArgs`/rest-argument API so vararg-exact methods
      (`unshift`, `splice`, `concat`) do not have fixed compatibility arities.
- [x] Move practical `String.prototype` methods into GC-mode QuoteLang over
      opaque `JsHeap` string helpers, and fix Baseline V4 direct named reads so
      string literal method calls and default global binding reads do not depend
      on managed-owned name strings.
- [x] Move `String.prototype.replace/match/search/split` into GC-mode
      QuoteLang over the native regex VM builtins, including callback
      replacement and regex capture split coverage in strict mode.
- [x] Move the lowered `for...of` helper into GC-mode QuoteLang, so iterator
      calls and materialization happen on the JIT side.
- [x] Move the reachable `RegExp` constructor/prototype surface into GC-mode
      QuoteLang, leaving only the raw regex VM builtins below the JS-visible
      boundary.
- [x] Move the reachable `Number` constructor, Number static/prototype
      methods, and global numeric parse/check helpers into GC-mode QuoteLang,
      and route `JsHeap.numberFromFloat64Bits` through the JIT numeric
      constructor so integer results stay as primitive SMIs instead of forced
      heap-number allocations. The constructor now reads actual argument count
      through `JsArgs.current()` so `Number()` and `Number(undefined)` have
      distinct JS-visible results without managed involvement.
- [x] Move the reachable `Math` object surface into GC-mode QuoteLang so
      constants and method dispatch are ordinary JIT-owned heap properties,
      while low-level numeric helpers stay behind opaque `JsHeap`/`Float`
      markers.
- [x] Move the core `console` object into GC-mode QuoteLang over opaque
      console-buffer markers, and remove the JS-visible managed
      `console.log/warn/error` callback surface from `ObjectDef`.
- [x] Move the core `performance` object into GC-mode QuoteLang over an opaque
      primitive host-clock marker, and remove the managed `performance.now`
      object/callback construction from `ObjectDef` and the legacy browser
      bridge.
- [x] Move the core `Date` object into GC-mode QuoteLang over an opaque
      primitive wall-clock marker, and remove the managed Date constructor,
      prototype methods, static methods, hidden timestamp slot usage, and
      browser-bridge Date override.
- [ ] Fix the strict Baseline V4 heap-number stringification crash
      (`'' + 3.5`); the modern Number migration avoids introducing managed
      wrappers for it, but the JIT `num_to_str` path still needs hardening.
- [ ] Fix the full-suite strict Baseline V4 `js_add_slow` string-concat crash
      observed in a long primitive `+ ':' +` assertion chain. The public Array
      constructor migration uses `join` in its regression test so this
      unrelated arithmetic/stringification fault stays isolated.
- [ ] Fix strict Baseline V4 heap-number relational comparison for fractional
      values (`let r = Math.random(); r < 1` currently reports false even when
      `Math.floor(r) === 0`).
- [x] Remove the opt-in `JS_OBJECTDEF_ERGONOMIC`/`JS_OBJECTDEF_NATIVE`
      prototype experiments that installed managed/raw test methods such as
      `pushNative2` and `pushNativeQ` onto Object/Array prototypes.
- [ ] Decide whether public `push/pop/shift` stay raw low-level array
      primitives or get QuoteLang stdlib wrappers over lower-level intrinsics.
- [ ] Extract common QuoteLang stdlib helpers for truthiness, length coercion,
      callback invocation, and array-like iteration.

## Network Lane

- [x] Fetch completion delivers primitive status/header/body handles only.
- [x] Response construction and promise settlement happen in QuoteLang/JIT code.
- [x] Response body reads consume immutable linked buffers without managed JS value access.
- [x] Fetch and response body methods now return real QuoteLang Promise objects
      instead of bespoke thenable wrapper objects.
- [x] Add GC-mode QuoteLang `Response` materialization experiment over immutable buffer-chain handles.
- [x] Add GC-mode lowering smoke for host fetch request primitives.
- [x] Install QuoteLang `Response` construction on the fetch completion path.
- [x] Move fetch/XHR request bodies from embedded text in the abstract HTTP
      message to immutable buffer-chain handles. `BRHTTP2` request envelopes
      carry `chain:<id>`, the managed HTTP layer streams those segments as
      scatter/gather request content, and ownership is released after send.
- [x] Remove fetch-specific request-body writer primitives. QuoteLang now uses
      the shared HostBuffer builder for request bodies, so fetch/XHR bodies and
      envelopes share the same primitive buffer handoff path.
- [x] Move fetch/XHR abstract HTTP request envelopes off fetch-specific
      per-code-unit managed buffering. QuoteLang now builds the envelope with
      the shared HostBuffer builder and transfers it as one immutable
      buffer-chain handle to the managed HTTP layer.
- [x] WebSocket events deliver primitive socket/message handles only.
- [x] WebSocket JS events/callbacks are constructed and dispatched in QuoteLang/JIT code.
- [x] WebSocket connect URL/protocol text uses immutable buffer-chain handles
      from the shared HostBuffer builder; the old WebSocket-specific
      per-code-unit connect primitives are removed.
- [x] WebSocket outbound text/binary sends build immutable buffer-chain handles
      from QuoteLang via the shared HostBuffer builder; managed sends the
      segments asynchronously and releases ownership after send.
- [x] Managed networking never receives JS closures, objects, or value bits.
- [x] Strict network suite covers fetch, XHR, and WebSocket under
      `JS_MANAGED_BOUNDARY_STRICT=1`.
- [x] Add strict fetch POST echo coverage for non-ASCII/surrogate-pair request
      bodies crossing as immutable buffer chains.
- [x] Add strict WebSocket echo coverage for non-ASCII text and binary payloads
      crossing as immutable buffer chains.

## DOM Lane

- [x] Add GC-mode QuoteLang DOM object/event surface backed by primitive host node handles.
- [x] Keep DOM mutation/query IPC on primitive handles, text slots, ring-buffer messages, and immutable buffer-chain handles.
- [x] Add headless DOM fixture coverage for mutation, queries, host-dispatched events, and pixel output.
- [x] Dispatch host mouse/input/wheel/scroll/resize/focus/custom events through the QuoteLang ring event driver.
- [x] Remove legacy wrapper fallback from the modern ring event driver.
- [x] Preserve custom-event `bubbles`/`cancelable` flags in the ring payload.
- [x] Update modern focus/blur dispatch to maintain `document.activeElement` on the JIT-owned document object.
- [x] Move `document.head`, `document.currentScript`, `document.readyState`,
      `document.scripts`, and `document.hasFocus()` onto primitive HostDom
      state consumed by the QuoteLang DOM surface.
- [x] Add an opt-in full-browser QuoteLang DOM bootstrap smoke
      (`JS_QUOTELANG_DOM_FULL_BROWSER=1`) that exercises parser
      `currentScript`, document readiness, script lists, lookup, and mutation
      through the primitive test-report channel.
- [x] Suppress legacy host-element accessor/prototype installation and native
      root event method patching in the opt-in full-browser QuoteLang DOM path.
- [x] Cover opt-in full-browser lifecycle dispatch through the QuoteLang
      `EventTarget` surface, including `document.hidden`,
      `document.visibilityState`, `window.document`, `globalThis`, and
      `document.defaultView`.
- [x] Fix the QuoteLang `EventTarget` parent path so `document` bubbles to
      `window` instead of self-cycling through host-node fallback.
- [x] Move opt-in full-browser lifecycle dispatch (`readystatechange`,
      `DOMContentLoaded`, `load`, `script-load-dpj`) onto the primitive
      ring-event driver instead of compiling managed JS source snippets.
- [x] Move opt-in full-browser `location`, `history`, `screen`, `navigator`,
      `NodeFilter`, document URL/title, and document collection surfaces into
      QuoteLang, with page URL text crossing as immutable buffer-chain handles.
- [x] Stop running the legacy managed window bootstrap object installer in the
      opt-in full-browser QuoteLang DOM path.
- [x] Make the full-browser QuoteLang DOM path the Baseline V4 default; the
      legacy managed DOM bootstrap is now an explicit
      `JS_QUOTELANG_DOM_FULL_BROWSER=0` compatibility path.
- [x] Add fail-fast guards around the legacy full-browser DOM bootstrap
      helpers (`installDocumentSurfaceFromJit`, bridge global publication,
      document/window bootstrap accessors, prototype repair, and document
      hydration) so accidental modern-path calls stop before managed code can
      inspect heap/global/tagged DOM state.
- [x] Move full-browser window platform hooks into the QuoteLang DOM surface.
      `innerWidth`/`innerHeight`, `outerWidth`/`outerHeight`, `scrollTo`,
      `scroll`, `scrollBy`, location navigation, reload, and history
      navigation now cross through primitive HostDom callbacks plus text slots
      instead of managed wrappers or JS-value readback.
- [x] Move full-browser `matchMedia` onto HostDom text-slot IPC. Managed code
      evaluates the media query against host viewport primitives and returns
      only a primitive boolean.
- [ ] Replace the full browser legacy DOM bootstrap and element-specific accessors with the QuoteLang DOM surface.
- [ ] Move layout/query callbacks that still need host render state behind primitive managed callbacks only.
- [ ] Quarantine or delete legacy `bridgeWrapNode`/`hostHandleOf`/document-active-element helpers after full-browser migration.

## Class/Prototype Lane

- [ ] Split descriptor metadata from managed realization.
- [x] Add no-managed class/prototype DSL lowering for values, methods, constructor links, and instance creation.
- [x] Add no-managed object/prototype definition lowering for data, method, frozen, and accessor descriptors.
- [x] Add no-managed shape-aware assignment and `globalThis` publication helpers.
- [ ] Add safe QuoteLang getter/setter/constructor descriptors.
- [ ] Quarantine `RuntimeMethod`, `ManagedServiceMethod`, and `SourceMethod`.
      The unused class-descriptor `SourceMethod` variant/helper has been
      removed; direct legacy source-method compilation remains quarantined in
      `ObjectDef`/`BrowserDomBridge` until those surfaces are ported.
- [ ] Move class/prototype realization into JIT-owned runtime APIs.
- [ ] Port `Response` as the first declarative runtime class.
- [ ] Port `WebSocket` after `Response`.
- [ ] Audit DOM classes/prototypes for managed wrappers and source snippets.

## Managed Runtime Removal Lane

- [ ] Audit `LegacyManagedRuntime` call sites by category.
- [x] Add a checked-in generated inventory for managed boundary violations so
      this tracker can be updated mechanically. Regenerate
      `notes/managed-boundary-inventory.md` with
      `scripts/generate_managed_boundary_inventory.sh`.
- [ ] Replace property get/set/readback helpers with QuoteLang JS APIs.
- [ ] Replace managed temporary roots used only for heap mutation.
- [ ] Delete or shrink `ObjectDef` managed mutation helpers.
- [ ] Remove source-method compilation from runtime bootstrapping.
- [ ] Remove JS-value wrappers from managed callback surfaces.
      Legacy media `play()` no longer fabricates a bespoke managed thenable;
      it uses the real Promise surface while the remaining media
      methods/accessors stay quarantined for the DOM media port.

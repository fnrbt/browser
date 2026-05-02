# Baseline V3 OSR frame-state model

OSR is an external entry into a continuation. It is only valid when the source activation can materialize every value required by the target continuation.

## Rule

An OSR point is a stricter GC safepoint:

1. every live JS value required after the point is in a known tagged/rootable location;
2. every such value has an abstract frame-state slot identity;
3. no required value exists only as an untracked native intermediate;
4. native intermediates are either dead, recomputable, or already converted/spilled to tagged JS values.

GC metadata answers "where are the roots?". OSR metadata also answers "what does each root mean?".

## Abstract frame state

The shared state model is slot based, similar to bytecode VM frame states:

```text
FrameState(point):
  this
  arg[i]
  local[i]
  capture[i]
  eval[i]
  control[i]
  const(bits)
  globalThis
  asyncPromise
  closure(function, captures...)
  box(name, initial)
```

Unnamed intermediates are not matched by source names. If a nested expression has live partial state, that state must appear as `eval[i]` or `control[i]`. The identity of an unnamed temp is therefore `(osrPointId, evalIndex)` or `(osrPointId, controlIndex)`.

## Compiler contract

Baseline and optimizing/CPS code do not need to share a physical frame layout. They must share the abstract frame state.

```text
B3 physical frame/root/eval homes
  -> B3 snapshot arrays keyed by frame-state slots
  -> OSR descriptor maps continuation captures to frame-state slots
  -> continuation closure/env values
```

The CPS/Linearity pipeline remains the authority for the target continuation. B3 remains a simple baseline compiler. The bridge is the frame-state descriptor, not string-name guessing and not making B3 compile CPS.

## Current direction: canonical value points

The recurring rule is broader than the await resume slot: if a value must survive OSR, JSIR must define its canonical value point. Later phases may rename, duplicate, or lower that value, but they must preserve the origin.

```text
JSIR canonical value point
  -> FrameSlotOrigin
  -> B3 snapshot slot / constant / reconstructible closure
  -> numbered continuation capture
```

The model already covers pending await values, resume values, eval stack slots, control stack slots, and completion kind/value slots. Continuation closure captures are now represented with `ContinuationCaptureDescriptor { Index; Origin }`: every capture needed by the selected `AwaitResume` continuation is numbered in closure order and assigned a JSIR-defined `FrameSlotOrigin`. Capture planning should continue shrinking toward a purely mechanical `capture[i].origin -> snapshot atom` conversion, not generated-label, alias, or source-name inference.

## Legal safepoints

Initially support only tagged JS frame-state slots:

- source params/locals/captures;
- explicit B3 eval-stack homes (`eval[i]`);
- explicit control slots (`control[i]`);
- constants;
- continuation closures reconstructible from the same descriptor;
- mutable boxes reconstructible from explicit `FrameBox` origins and shared by box label within one OSR invocation.

Do not enter OSR if the continuation requires a value with no frame-state source.

## Await and loops

Await is just one OSR producer. Await inside a loop is not a different mechanism. The continuation may require loop/control values. Those values must be materialized as frame-state slots. If Linearity says an `AwaitResume` closure captures a loop continuation and branch temps, OSR must reconstruct that closure and populate its captures from `local`, `eval`, `control`, `const`, or nested `closure` sources.

## Current migration notes

The older implementation matched continuation captures by generated/source names. This only works for simple linear cases. The current migration adds explicit capture atoms, transitive continuation closure reconstruction, B3 `OsrFrameSlot` metadata, and a shared `Js.IR.FrameState` origin registry. `CpsEmit` now seeds origins for function params, source locals, SSA phi results, simple copies, constants, and await resume values. Linearity records `ClosureCaptureOrigins` on `AwaitResumeInfo`, and the OSR compiler converts those origins into capture atoms before closure construction.

A canonical JSIR frame-state walker (`JsIRFrameState`) now defines the intended left-to-right abstract eval stack and emits safepoint descriptors. Dump it with `JS_BASELINE_V3_OSR_DUMP_JSIR_FRAMESTATE=/tmp/jsir-fs.txt`. B3 seeds those descriptors at compile start and attaches the matching canonical pending/eval-stack origins to each `OsrPointInfo`. `FrameGlobalThis` and `FrameThis` are explicit, CPS phi origin propagation merges same-origin/constant phi inputs, linearity copies preserve origins, and await-resume capture analysis now distinguishes meaningful post-resume uses from dead environment/plumbing values. The old generated-name capture fallback has been removed. Remaining unknown captures now make real OSR compilation fail across the selected continuation, reachable reconstructed closures, and original-env reconstruction instead of guessing; snapshot materialization also hard-fails if an unresolved capture reaches it.

Real OSR supports return-completion through `finally` (including finally-return override) and throw-completion through `finally`. Post-await throws are lowered to the internal throw-completion marker array; managed outer-promise settlement decodes that marker and rejects the async function promise. OSR continuation rewriting drops stale `pop_catch` operations for catch frames that existed before the suspended await, so the microtask continuation does not corrupt the current catch chain. Direct-call helper functions included in the OSR module read `globalThis` through their `this` parameter when needed, and reconstructed `this` falls back to the live global object for sloppy top-level async calls.

Finally-state boxes are now explicit frame-state values (`FrameBox` -> `OsrCaptureBox`). Snapshot materialization allocates these boxes and memoizes them by box label for a single OSR invocation, so the resume continuation and direct-call finally helper share the same mutable completion-state cells. If a real continuation returns the outer async promise after settling it internally (e.g. finally-return override), managed settlement notifies pending children of the already-settled promise rather than ignoring the self-result.

Throw-completion real OSR can be temporarily disabled with `JS_BASELINE_V3_OSR_DISABLE_THROW_COMPLETION=1`, which caches an empty continuation. Finally throw overrides are propagated by detecting direct-call helpers whose OSR body always returns a throw marker and making the caller halt with that marker result. Nested `try/finally` across await is covered for both throw-preserving side effects and outer finally-return override. `finally { return undefined; }` is also covered: self-settled outer-promise notification handles the returned outer promise and propagates the resolved `undefined` value to pending children.

Remaining semantic gaps: rejection of the awaited promise itself still bypasses real resume continuation invocation for non-throw await contexts and directly rejects the outer async promise. `throw await rejectedP` through `finally` now invokes the real throw-completion continuation, so side effects and single-level overrides run. But `try { return await rejectedP } finally { ... }` still does not execute the `finally` body through OSR. Supporting this needs a rejected-await resume mode that injects a throw completion into the selected continuation rather than treating rejected awaited state as a managed shortcut. Also, nested `finally { throw ... }` override over an inner finally throw marker still needs marker propagation through reconstructed closure-call chains, not only direct-call helpers.

The next required replacement is:

```text
Capture label -> guessed source-name match
```

with:

```text
Linearity capture -> FrameSlotOrigin -> snapshot slot
```

where `FrameSlotOrigin` is one of the abstract frame-state slots above. Catch bindings now use source binders through HL lowering, so `catch(e) { return await p + e; }` propagates as a normal `FrameLocal e` instead of requiring generated-label recovery. Capture atom normalization no longer uses fuzzy source-name matching for params/locals/captures; unresolved labels must already have explicit frame-state origins or fail closed.

OSR env-parameter handling no longer relies on `env_*` name checks: capture planning and selected-continuation descriptor construction identify Linearity closure environment parameters structurally from `LLetEnvGet` users and map those values to `FrameEnv`. Naively tagging all env parameters with `FrameEnv` at creation sites still changes loop/escaping continuation reconstruction, so the origin is applied only at descriptor/capture-planning boundaries for now. Some older non-OSR Linearity function-parameter classification still recognizes generated `env` parameter names; that is separate cleanup from OSR frame-state materialization.

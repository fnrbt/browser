# Async `try/finally` and Baseline V3 OSR

This note explains the interaction between JavaScript `async`/`await`, `try/finally` completion semantics, and Baseline V3 real await-resume OSR.

## Why this is tricky

`await` suspends in the middle of an expression or statement, but `try/finally` means resuming is not just “continue with a value”. The suspended activation may also carry an in-flight completion:

- normal completion
- return completion
- throw completion
- eventually break/continue completion

A `finally` block observes and may override that completion:

```js
try { return await p; } finally { sideEffect(); }   // preserves return
try { return await p; } finally { return 99; }      // overrides return
try { throw await p; } finally { sideEffect(); }    // preserves throw
try { throw await p; } finally { return 99; }       // overrides throw
try { throw await p; } finally { throw 99; }        // overrides throw
```

Real OSR enters after the original stack is gone. Therefore, any completion state that `finally` needs must be represented explicitly in the OSR frame-state descriptor and reconstructed for the resumed continuation.

## Architecture rule

The compiler must not recover semantics from generated names. For async/finally OSR, the source of truth is the canonical JSIR frame-state descriptor:

```text
pending=<awaited promise/value>
resume=<where the await result appears>
eval=[...]
control=[completionKind[...], completionValue[...], ...]
```

For example:

```text
control=[completionKind[throw], completionValue[eval[0]]]
```

means the await result is the value of a throw completion. B3 simply records snapshot slots; the real OSR compiler consumes descriptors and materializes the selected Linearity continuation.

## Strategy pivot: `AwaitOutcome`, not syntax cases

Do not continue growing OSR by source shape. If fixing a new test requires a branch for `return await`, `throw await`, statement `await`, `finally { return ... }`, or `catch`, the design is moving in the wrong direction.

The tractable OSR boundary is:

```text
B3 snapshot + await outcome -> one CPS/Linearity resume continuation -> one boundary result
```

B3 remains a snapshot producer. It must not compile or classify async/finally/catch semantics. Managed OSR should invoke the same selected continuation for both fulfilled and rejected settlement, passing an explicit await outcome:

```text
AwaitOutcome = Fulfilled(value) | Rejected(reason)
```

The continuation then lowers that outcome mechanically:

```text
Fulfilled(v) -> bind the await result to v and continue
Rejected(e)  -> enter the normal local throw/catch/finally path with e
```

Only after local catch/finally semantics have run should an uncaught throw be converted to the OSR boundary throw marker. Throw markers are a boundary encoding for returning from the microtask continuation without native unwinding; they are not the mechanism for local JS exception semantics.

Target runtime settlement should become boring:

```text
result = invoke resume(snapshot, AwaitOutcome)
Value(v)        -> resolve outer async promise
ThrowMarker(e)  -> reject outer async promise
Promise(p)      -> adopt/notify according to promise state
outerPromise    -> notify already-settled children
```

The long-term goal is to delete runtime checks such as "is this a completion OSR point?" from semantic dispatch. Descriptors should map values and control state; they should not make managed code infer JS source syntax.

## Runtime shape

At a pending await OSR point, the snapshot carries:

```text
slot 0  OSR point id
slot 1  awaited/pending promise/value
slot 2  this
slot 3  argc
slot 4  locals array
slot 5  ftIdx
slot 6  args/parameter array
slot 7  control-state array
slot 8  eval-stack array
slot 9  captures/env array
slot 10 outer async Promise
slot 11 original B3 function env
```

For real await-resume OSR, managed code reconstructs:

- selected continuation closure
- transitive continuation/helper closures
- explicit captures
- original env captures if needed
- mutable completion boxes if needed

Then it queues a microtask resume closure on the awaited promise. When the promise settles, the OSR microtask invokes the compiled continuation wrapper.

## Completion state

`try/finally` lowering uses explicit completion state. The canonical descriptor carries:

```text
FrameCompletionKind CompletionReturn | CompletionThrow | ...
FrameCompletionValue <origin>
```

Capture planning maps these origins to OSR capture atoms. Completion value can be:

- the resume value (`awaited` result)
- an eval stack slot
- a local/arg/capture
- a constant
- a property/global/env-derived value

Unsupported or unresolved captures must fail closed; snapshot materialization hard-fails if an unresolved capture reaches it.

## Mutable boxes

Some finally lowering uses mutable boxes to communicate override state between the try/finally driver and a direct-call helper. Example shape:

```text
finDidBox = box(false)
finValBox = box(undefined)
fin() mutates boxes
caller checks finDidBox and reads finValBox
```

OSR must not allocate separate boxes for each reconstructed closure. The same logical box must be shared between:

- selected resume continuation
- escaping continuation closures
- direct-call finally helper closures

Current mechanism:

```text
FrameBox(name, initial) -> OsrCaptureBox(label, initial)
```

Snapshot materialization allocates the box and memoizes it by `label` for the current OSR invocation. Any closure capture referring to the same label gets the same heap box.

## Throw markers

Raw exception unwinding is not safe from the OSR microtask continuation. A real OSR continuation should return a normal tagged value to managed code.

Therefore post-await throws are converted to a synthetic throw marker array:

```text
[throwMarker, reason]
```

Managed outer-promise settlement decodes this marker and rejects the async function promise.

Important rewrites:

1. The selected resumed body rewrites post-await `LThrow` to throw-marker arrays.
2. Any remaining raw `LThrow` in the OSR-included helper functions is also rewritten to marker arrays.
3. Direct calls to helper functions that always halt with a throw marker are rewritten so the caller halts with that marker result. This preserves finally throw override semantics.

Without #3, this case rejects with the original throw instead of the finally override:

```js
async function f(){
  try { throw await p; }
  finally { throw 99; }
}
```

## Stale catch frames

The native catch stack from the original activation does not exist when a promise microtask resumes the OSR continuation. If the resumed body executes a stale `pop_catch`, it can corrupt the current catch chain or crash.

The OSR await-resume rewrite drops stale `pop_catch` operations for catch frames that existed before the suspended await. New catch scopes introduced inside the resumed continuation still behave normally.

## `this` and `globalThis`

Finally helper functions and direct calls can need `globalThis`.

Problems:

- `load_global_this` may read context state in a way that is not appropriate for reconstructed helper code.
- The original JS sloppy `this` may be `undefined` in the snapshot even though semantic `this` should be globalThis.

Current handling:

- Function `this` params are seeded as `FrameThis`.
- OSR `this` materialization falls back to live `globalThis` when the snapshot `this` slot is `undefined`.
- Direct-call helper functions included in the OSR module rewrite `load_global_this` to their `this` parameter.

## Outer promise settlement

The real continuation result can be:

1. throw-marker array → reject outer promise
2. distinct resolved/rejected promise → adopt state
3. plain value → resolve outer promise
4. outer async promise itself → notify children of its already-settled state

Case #4 is important for finally-return overrides. Generated async code may settle the outer promise internally and return the same promise. Managed OSR must not ignore this just because `result == outerPromise`; it must notify pending children if the promise is already resolved/rejected.

Rejected non-completion awaits suppress outer-promise child notification only when the compiled continuation plan exposes an explicit rejected-control entry. This keeps statement/expression-await `catch` and `finally { return ... }` behavior observable without inferring behavior from a generic non-empty control stack. It should still disappear when `AwaitOutcome` is represented in the continuation and boundary result directly.

## Currently covered cases

Passing gated regressions include:

```js
async function f(){ try { return await p; } finally { flag = 1; } }
async function f(){ try { return await p; } finally { return 99; } }
async function f(){ try { return await p; } finally { throw 99; } }

async function f(){ try { throw await p; } finally { flag = 1; } }
async function f(){ try { throw await p; } finally { return 99; } }
async function f(){ try { throw await p; } finally { return undefined; } }
async function f(){ try { throw await p; } finally { throw 99; } }

async function f(){
  try { try { throw await p; } finally { a = 1; } }
  finally { b = 2; }
}

async function f(){
  try { try { return await p; } finally { a = 1; } }
  finally { return 99; }
}
```

Latest focused validation at time of writing:

```text
Await OSR gated tests:            79/79 passed
Combined invoke + promise resume: 79/79 passed
General B3 tests:                27/27 passed
```

Run the await OSR gate with the promise-resume scaffold, not the direct invoke scaffold:

```text
JS_BASELINE_V3=1 JS_BASELINE_V3_OSR_PROMISE_RESUME_SCAFFOLD=1 JS_BASELINE_V3_AWAIT_OSR_SCAFFOLD=1 dotnet run --project app/App.fsproj -- --test
```

Adding `JS_BASELINE_V3_OSR_INVOKE_SCAFFOLD=1` to that gate exercises the combined direct-invoke + promise-resume mode. Pending awaits still follow promise-resume suspension semantics in that mode; direct invocation is suppressed for pending outcomes.

## Current state: rejected awaited promise

A rejected awaited promise normally takes a managed shortcut:

```text
awaitedState == Rejected -> reject outer async promise
```

That bypasses real continuation invocation. For OSR points whose canonical control state is already a completion (`return await p` or `throw await p`), the runtime now invokes the real continuation on rejected awaited state too, so `finally` side effects and single-level return/throw overrides are handled normally. Nested finally throw overrides are covered.

For a non-completion await, the OSR compiler can synthesize a rejected-control entry when the selected await descriptor has a rejected handler and the safepoint is not already carrying an explicit completion kind. The rejected entry stores the rejection reason in the local exception slot, enters the recorded catch/finally control continuation, and still lets local completion overrides run before boundary settlement.

Rejected-entry inlining can introduce free variables that were not needed by the original fulfilled resume body. The selected await-resume closure must extend its capture list and prepend matching environment loads only for the synthesized rejected body path; doing this broadly changes completion-style `return await` / `throw await` continuation environments and regresses finally completion tests.

Expression awaits inside catch/finally paths can reach rejected handler continuations whose parameters are still live. In that case the rejected-entry rewrite substitutes the rejected reason for the handler's first parameter and substitutes `undefined` for the remaining phi parameters before entering the local handler path. This keeps expression shapes such as call arguments, array elements, and computed object keys on the same explicit rejected-control-entry bridge without adding source-shape branches.

The current Linearity implementation keeps the rejected-resume mechanics factored into small helpers: use analysis, dead-parameter body lookup, continuation-parameter substitution, rejected body discovery, and rejected-entry construction. The refactor is intended to preserve behavior while making the temporary bridge easier to delete when explicit `AwaitOutcome` resume is introduced.

Previously closed gaps:

1. Rejected statement await with side-effect-only finally:

```js
async function f(){ try { await rejectedP; } finally { flag = 1; } }
```

The synthesized rejected-control entry now runs the finally body and preserves the original rejected completion when the finally body does not override it.

2. Rejected statement await entering catch:

```js
async function f(){ try { await rejectedP; return 1; } catch (e) { return e + 1; } }
```

The synthesized rejected-control entry now enters the lowered local catch path instead of calling the fulfilled continuation with the rejection reason.

The long-term design should still converge on `AwaitOutcome`, not on additional runtime source-shape branches.

The first behavior-preserving step is in place at the managed OSR entry boundary: `Compile.fs` now constructs an explicit `OsrAwaitPending(value)`, `OsrAwaitFulfilled(value)`, or `OsrAwaitRejected(reason)` and threads that outcome through `BaselineV3OsrContinuation.tryCompileRealAwaitContinuation`, continuation shape construction, and capture planning. The cache key and downstream planner still derive the existing fulfilled/rejected resume mode from the outcome, and the continuation ABI still receives the value/reason in the old shape. This centralizes outcome classification before the larger wrapper/Linearity change.

The Linearity boundary now receives an explicit `AwaitResumeOsrInput` record rather than positional continuation/value/marker/rejected-continuation arguments. The record still carries the current bridge shape, but it gives the next ABI change one place to grow from instead of spreading outcome-related positional parameters across the shape builder.

The wrapper ABI now passes `(continuationClosure, outcomeTag, outcomeValue)` to the real await wrapper, and the wrapper forwards both `outcomeTag` and `outcomeValue` into the lifted continuation.

The next step threads `outcomeTag` into the lifted await-resume continuation itself. Rejected non-completion await OSR plans with a recorded rejected handler now synthesize a continuation body that branches on `outcomeTag`: fulfilled/pending outcomes bind the resume value normally, while rejected outcomes enter the rejected-control-entry bridge. Broadening this to pending/fulfilled-compiled plans regressed descriptor-heavy rejected awaits and needs a more precise capture/descriptor treatment before re-enabling.

The managed OSR entry now uses shared `AwaitOutcome`/plan predicates (`isPendingAwaitOutcome`, `isRejectedAwaitOutcome`, `canHandleRejectedAwaitOutcome`, `shouldSuppressRejectedAwaitOuterChildren`) instead of open-coded raw promise-state checks for invocation and rejected outer-child suppression. Promise state is still read at the boundary to construct the outcome and decide pending queueing, but downstream decisions are outcome-shaped.

Direct promise field writes for rejected-resume child suppression and pending-state reset now live behind `BaselineV3OsrPromise` helpers, keeping `Compile.fs` focused on OSR orchestration rather than promise layout details.

`Compile.fs` now constructs `AwaitOutcome` in a single boundary helper before planning/invocation; downstream OSR entry logic no longer carries a raw awaited-promise state variable.

Outer-promise settlement from an OSR result is extracted behind `baselineV3SettleOuterPromiseFromOsrResult`, keeping `baselineV3OsrEnterCallback` focused on snapshot decoding, queueing, invocation, and tracing.

The settlement helper now receives its promise-settle functions, promise-resume gate, and throw-completion marker through `BaselineV3OsrOuterSettleInput`, so it no longer depends directly on `Compile.fs` mutable promise callbacks. It now lives in `BaselineV3OsrSettlement.fs`, and pending-await queueing plus continuation invocation are extracted behind small `Compile.fs` helpers so `baselineV3OsrEnterCallback` reads more like orchestration.

When the direct invoke scaffold and promise-resume scaffold are both enabled, pending awaits must still follow promise-resume suspension semantics. Direct invocation is suppressed for pending outcomes in that combined mode; otherwise the same pending await is both queued and invoked immediately, corrupting later heap/property reads.

The OSR entry now classifies that control flow once with `BaselineV3OsrResumeDecision` in `BaselineV3OsrTypes.fs`. The decision records whether the await should suspend as pending, whether the continuation should be invoked immediately, and whether rejected outer-promise children should be detached/restored around invocation. `Compile.fs` consumes that decision for queueing, invocation, rejected child suppression, and pending outer-promise return, instead of recomputing related booleans at each step. Settlement remains in `BaselineV3OsrSettlement.fs` and still handles the result independently.

Rejected-control-entry substitution now treats `LDrop` as a real consumption site for continuation parameters: dropped replacement constants disappear, while dropped replacement variables retarget to the replacement variable. This is intentionally scoped to `substituteContParams`; the broader stale-catch cleanup remains limited to the known unmatched `pop_catch` shape.

The Linearity OSR regression coverage now also checks that matched post-resume `push_catch`/`pop_catch` pairs survive the stale-pop cleanup. This keeps the cleanup contract explicit: remove catch pops for frames from the abandoned activation, but preserve catch scopes introduced by the resumed continuation itself.

Desired model:

```text
fulfilled await: AwaitOutcome.Fulfilled(value)
rejected await:  AwaitOutcome.Rejected(reason)
```

Two rejected-resume experiments were rejected:

1. Replacing the selected `LLetAwait` with a raw `LThrow` was not sufficient. Global OSR throw-marker rewriting and local catch/finally lowering interact, and raw injection either bypasses local machinery or turns local exceptions into boundary markers too early.
2. Passing a simple `outcomeTag + value` to the wrapper and branching every rejected await to local `LThrow` regressed existing rejected completion/finally cases. The test gate fell from `65/65` to `56/65`; failures included rejected `return await`/`throw await` through finally producing `NaN`, losing finally overrides, or preserving the original reason instead of the override.
3. Narrowing `outcomeTag + value` to rejected non-completion await points preserved most completion cases but still regressed `try { await rejectedP; } finally { return 99; }` (`64/65`, expected `99`, got rejection reason `7`). The Linearity dump showed why: the selected `LLetAwait` resume body contains only the fulfilled post-await body. The rejected/catch/finally driver lives in surrounding lowered control flow (`push_catch`/handler continuations and completion boxes), so branching the selected resume body to `LThrow(reason)` still bypasses the finally-return override path and falls out as a boundary throw marker.

The failure means `AwaitOutcome` cannot be bolted on after the current completion-state capture as a broad replacement for the selected `LLetAwait`. Rejected completion OSR points already encode an in-flight return/throw completion in descriptor control slots, and rejected statement awaits need to re-enter the surrounding catch/finally driver rather than the fulfilled resume body. The current bridge therefore represents selected statement awaits with two continuation entries: the fulfilled resume body and an explicit rejected handler/control entry. Only after that local driver runs should uncaught escapes become boundary throw markers.

2. Nested `finally { throw ... }` override over an inner finally throw marker is handled by skipping direct throw-marker propagation when the call continuation resumes an outer closure continuation. The inner marker can then flow into the reconstructed outer continuation, whose own throwing finally helper is allowed to override it.

## Design invariants

- B3 remains simple: record snapshots and descriptors; do not compile CPS/finally semantics in B3.
- Names are opaque. Do not infer behavior from generated labels or source variable names.
- Await is special only as a suspension boundary.
- Await resume is by explicit `AwaitOutcome`, not by source syntax classification.
- Completion state belongs in frame-state descriptors, not ad-hoc runtime guesses.
- Local catch/finally semantics run before throw-marker boundary encoding.
- Native `RSP` temp-root frames must not survive across await.
- Unknown/unmapped captures fail closed.
- Closure captures and boxes must be explicit and materialized deterministically.
- Raw exception unwinding should not be entered from OSR microtask continuations; use marker results.

## Useful files

- `compiler/IR/FrameState.fs`
- `compiler/IR/Linearity.fs`
- `compiler/IR/CpsEmit.fs`
- `js/Compile/JsIRFrameState.fs`
- `js/Compile/BaselineV3OsrTypes.fs`
- `js/Compile/BaselineV3OsrCapturePlan.fs`
- `js/Compile/BaselineV3OsrSnapshot.fs`
- `js/Compile/BaselineV3OsrMaterialize.fs`
- `js/Compile/BaselineV3OsrPromise.fs`
- `js/Compile/BaselineV3OsrRuntime.fs`
- `js/Compile/BaselineV3OsrLinearityRewrite.fs`
- `js/Compile/BaselineV3OsrContinuationShape.fs`
- `js/Compile/BaselineV3OsrCompletion.fs`
- `js/Compile/BaselineV3OsrContinuation.fs`
- `js/Compile/BaselineV3OsrSettlement.fs`
- `js/Compile/Compile.fs` still owns the OSR entry callback, continuation cache, and high-level invoke/settle orchestration. Heap materialization has been split to `BaselineV3OsrMaterialize.fs`; raw promise pointer/settle/notify helpers have been split to `BaselineV3OsrPromise.fs`; microtask closure snapshot decoding has started moving to `BaselineV3OsrRuntime.fs`.

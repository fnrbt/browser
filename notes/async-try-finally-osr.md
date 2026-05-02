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
Await OSR gated tests: 59/59 passed
General B3 tests:     22/22 passed
```

## Current gap: rejected awaited promise

A rejected awaited promise normally takes a managed shortcut:

```text
awaitedState == Rejected -> reject outer async promise
```

That bypasses real continuation invocation. For OSR points whose canonical control state is already a throw completion (`throw await p`), the runtime now invokes the real continuation on rejected awaited state too, so `finally` side effects and single-level return/throw overrides are handled normally. Nested `finally` side effects also run for rejected `throw await`.

Remaining gaps:

1. Rejected await in a non-throw syntactic context, for example:

```js
async function f(){
  try { return await rejectedP; }
  finally { flag = 1; }
}
```

This still needs a rejected-await resume mode that injects a throw completion into the selected continuation rather than treating rejected awaited state as a managed shortcut.

```text
fulfilled await: inject ResumeValue(value)
rejected await:  inject throw completion with reason
```

Then the same descriptor/control-stack machinery can drive finally execution and override behavior for all rejected-await contexts.

2. Nested `finally { throw ... }` override over an inner finally throw marker is still incomplete. Direct-call helpers that always return a throw marker are propagated, but nested escaping-continuation/helper chains can still preserve the inner marker instead of the outer overriding marker. This needs marker propagation through reconstructed closure calls, not just direct calls.

## Design invariants

- B3 remains simple: record snapshots and descriptors; do not compile CPS/finally semantics in B3.
- Names are opaque. Do not infer behavior from generated labels or source variable names.
- Await is special only as a suspension boundary.
- Completion state belongs in frame-state descriptors, not ad-hoc runtime guesses.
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
- `js/Compile/Compile.fs` still owns the OSR entry callback, continuation cache, and high-level invoke/settle orchestration. Heap materialization has been split to `BaselineV3OsrMaterialize.fs`; raw promise pointer/settle/notify helpers have been split to `BaselineV3OsrPromise.fs`; microtask closure snapshot decoding has started moving to `BaselineV3OsrRuntime.fs`.

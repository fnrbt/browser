# Baseline JIT Completion Checklist

Goal: direct baseline execution should be `AST -> JsIR -> BaselineJIT` for baseline page and bridge code, with no `JsIR -> HL` fallback and no `BaselineRuntimeExec` execution path.

## Direct-baseline guard

- `JS_BASELINE_NO_HL_FALLBACK=1`
- When enabled, any direct-baseline `JsIR -> HL` fallback in `BaselineJIT.fs` throws immediately with the current `ftIdx`, fallback kind, reason, and shape.
- Use this to enforce the clean split while finishing feature coverage.

## Runtime-exec history to mirror

These commits are the parity reference, not the target architecture:

- `8871485` `Add runtime-backed baseline v2 scaffold`
- `009b1b7` `Route baseline runtime object literals through ObjectDef`
- `7805acd` `Add JIT-backed arrays to baseline runtime exec`
- `7bdec73` `Fix runtime-backed DOM query and computed style hooks`
- `3d2d99d` `Fix baseline runtime exec for-in and non-callable calls`
- `feeedaa` `Advance baseline runtime exec YouTube compat`
- `dc76517` `Share baseline runtime exec with intrinsic prototypes`

Supporting shared-runtime commits that baseline JIT also needs semantically:

- `4301d4a` `Fix for-of on strings: add String.prototype chain walk in obj_get_by_name`
- `206f4fc` `Fix array iterators, Object.keys ordering, negative zero, and String.normalize`
- `436c226` `Object.getOwnPropertySymbols, grid auto-fill, unshift fix, regression tests`
- `89d4dc9` `dyn_compile context isolation, MessageChannel, forOf iterator, ESM re-exports`
- `d8146fe` `Clear ExceptionHandlerChain between JIT invocations, increase microtask stack`

## Semantic parity buckets

1. Object and array materialization
- Object literals must route through shared `ObjectDef` semantics.
- Array literals and array-like construction must use shared runtime-backed allocation and indexing.
- Bridge helpers that construct arrays or typed arrays should not depend on compatibility prelude semantics.

2. Call, construct, delete, and error semantics
- Non-callable calls must throw through shared runtime paths.
- Constructor calls must allocate `this` and honor object-like constructor returns.
- `delete`, `in`, and `instanceof` must stay on shared runtime semantics.

3. Prototype and intrinsic lookup
- Reads and prototype discovery must prefer intrinsic constructor prototypes when appropriate.
- `Object.getPrototypeOf` and ordinary property lookup need the same fallback/proto-chain behavior as the shared runtime.

4. Iterators, symbols, and enumeration
- `for..of`, `for..in`, string iteration, array iteration, and helper iterators must match shared runtime behavior.
- `Object.keys/values/entries`, `Object.getOwnPropertySymbols`, and symbol filtering/order must match shared runtime behavior.

5. DOM and bridge parity
- DOM query, `children`, `classList`, `style`, `getComputedStyle`, and wrapper identity paths must work through shared bridge/runtime hooks.
- Baseline bridge code should not need separate semantics from the F#/QuoteLang runtime.

6. Invocation hygiene
- JIT invocation state, exception handler chain management, and stack sizing must match the shared runtime expectations across repeated invocations.

## Remaining direct-baseline gaps

These are the current explicit non-completion points for direct baseline:

### A. `JsAstToJsIR` lowering gaps

From `js/Compile/JsAstToJsIR.fs`:

- object spread mixed with getters/setters
- naked `ESpread` nodes that survive desugaring
- imports
- re-export forms

These should be lowered directly into JsIR-compatible forms or explicitly handled outside baseline entry points.

### B. `BaselineJIT` direct-path fallbacks

Direct baseline still contains `JsIR -> HL` fallback paths in `js/Compile/BaselineJIT.fs`.

Current fallback classes:

- generic `try/catch/finally` statement path
- labeled `break` fallback when label target resolution fails
- labeled `continue` fallback when label target resolution fails
- loop/with fallback bucket
- generic expression fallback bucket

The new `JS_BASELINE_NO_HL_FALLBACK=1` guard exists to flush these out systematically.

## Completion order

1. Run direct baseline with `JS_BASELINE_NO_HL_FALLBACK=1`.
2. Remove every fallback class in `BaselineJIT.fs`.
3. Remove every unsupported lowering used by page or bridge code in `JsAstToJsIR.fs`.
4. Re-check semantic parity against the runtime-exec commit buckets above.
5. Only after the direct baseline path is structurally complete, investigate any remaining runtime miscompiles or crashes.

# Baseline v3 mid-function OSR plan

Goal: let BaselineJIT3 stop at a source-level suspension/tier point and hand execution to the existing HL/CPS/optimizing pipeline without constructing an optimized machine frame.

## First target

Async/await correctness:

1. B3 may enter an async function.
2. At `await`, B3 evaluates the awaited expression.
3. B3 materializes a heap/rooted activation snapshot.
4. Runtime compiles/looks up a CPS resume continuation for `(ftIdx/function, osrPointId)`.
5. CPS continuation performs await lowering/resume and owns the rest of the async function.

This is intentionally `B3 frame -> snapshot -> CPS continuation`, not direct optimized-frame construction.

## Metadata currently started

`BaselineJIT3` now has an initial `OsrPointInfo` registry:

- `Id`
- `FunctionName`
- `Kind` (`AwaitPoint`, `YieldPoint`, `HotLoopPoint`)
- local names
- captured names
- B3 eval-stack depth
- async flag

`EAwait` currently registers an `AwaitPoint` before the existing defensive pending-await abort path. This is phase-1 metadata only; behavior is unchanged.

Enable trace with:

```bash
JS_BASELINE_V3_TRACE_OSR=1
```

## Required next pieces

### 1. Snapshot/frame-state format

A GC-safe heap/rooted object/array plus a frame-state descriptor. OSR points are stricter GC safepoints: all required JS values must be tagged/rootable and named by abstract frame slots.

Minimum snapshot fields:

- function/tier id or FuncTable index
- osr point id
- `this`
- arg count + args
- local slot values
- capture/env values or closure object
- eval-stack values (`eval[i]` names unnamed expression intermediates by stack position)
- active exception/control context (`control[i]`)
- pending await/yield value

Descriptor slots are `this`, `arg[i]`, `local[i]`, `capture[i]`, `eval[i]`, `control[i]`, constants, and reconstructible continuation closures. Continuation captures should be numbered in closure order and mapped directly to these JSIR-defined canonical value points. See `baseline-v3-osr-frame-state.md`.

### 2. B3 snapshot emitter

At an OSR point:

- spill TOS/NEXT/eval-stack homes
- copy locals and captures according to `OsrPointInfo`
- store pending await/yield value
- call `osr_enter(ftIdx, osrPointId, snapshot)`
- return result / propagate throw according to normal B3 conventions

### 3. CPS continuation compiler

Add compiler entry:

```fsharp
compileOsrContinuation : TierUpFunctionInfo -> osrPointId:int -> CompiledFunc
```

It should compile a wrapper function that takes a snapshot, restores locals, and jumps to the CPS continuation corresponding to the OSR point.

### 4. Runtime cache

`osr_enter` should cache by `(ftIdx, osrPointId)`:

- missing: compile CPS continuation and install
- hit: call continuation

Current scaffold:

- `blv3_osr_enter_snapshot(snapshot)` is registered as a managed trampoline from `Compile.initBaselineV3OsrEnter`.
- Await snapshots now include the current FuncTable index as slot 5, a parameter/argument-value array as slot 6, control-state array as slot 7, eval-stack array as slot 8, capture/env array as slot 9, and scaffold outer promise as slot 10, in addition to point id, awaited value, `this`, argc, and locals.
- The hook decodes the snapshot point id, FuncTable index, and locals length for tracing.
- `compileBaselineV3OsrContinuation` now caches by `(ftIdx, osrPointId)` and compiles a continuation-shaped HL/CPS entry named `__blv3_osr_cont_<ftIdx>_<point>`.
- The scaffold entry accepts the snapshot as its logical activation and decodes point id, awaited value, `this`, argc, locals array, and function index into HL bindings.
- B3 now records an `OsrFrameSlot` list on each point (`this`, args, locals, captures, eval slots, control slots). The snapshot already carries arrays for these slot classes; the remaining migration is to carry the same frame-state origins through CPS/Linearity and into numbered continuation captures instead of relying on generated/source name matching.
- The initial post-await tail planner recognizes top-level `await` expression/assignment/return shapes and records resume shape plus tail length in the scaffold frame.
- For the narrow `var/let x = await p; return <simple expr>` and `return await p` shapes, the scaffold can lower the simple return expression and produce that value from the continuation entry.
- `JS_BASELINE_V3_OSR_PROMISE_RESUME_SCAFFOLD=1` installs a native microtask closure as the awaited promise continuation. On settlement, the closure re-enters the managed OSR hook with the saved snapshot, which invokes the cached HL/CPS continuation. Managed Promise settlement also drains this native continuation slot.
- The scaffold has grown into real CPS/Linearity await-resume continuation invocation for many async/finally cases. The next simplification is not more source-shape handling; it is to make the continuation entry consume an explicit `AwaitOutcome = Fulfilled(value) | Rejected(reason)`. B3 should keep recording snapshots only. Managed OSR should invoke `resume(snapshot, AwaitOutcome)` and settle the outer promise from a small boundary result (`Value`, `ThrowMarker`, or `Promise`). A broad first attempt that passed `outcomeTag + value` to the wrapper and rewrote rejected resumes to local `LThrow` was rolled back because it regressed rejected completion/finally tests (`56/65`). A narrower non-completion-only attempt still failed rejected statement-await `finally { return ... }` (`64/65`) because the selected await resume body is only the fulfilled path; the rejected/finally driver lives in surrounding lowered control flow. The current bridge records an explicit rejected handler/control continuation entry for statement awaits and keys rejected non-completion runtime handling on that descriptor bit rather than on control-stack shape.
- `JS_BASELINE_V3_OSR_INVOKE_SCAFFOLD=1` enables an experimental smoke path: B3 skips the defensive await abort after `osr_enter`, and the managed OSR hook invokes the scaffold continuation with the snapshot. This is intentionally gated because it returns the scaffold frame rather than performing JS async resume semantics.
- Under `JS_BASELINE_V3_AWAIT_OSR_SCAFFOLD=1`, B3 uses a managed promise-state probe for await OSR experiments so managed Promise objects with Smi-tagged state slots are decoded correctly. This avoids the old false-resolved path and lets pending awaits reach `osr_enter`.
- This overrides the quote-builtin placeholder of the same name after builtin initialization.

### 5. Later: hot-loop OSR

Use the same snapshot/continuation protocol at loop backedges after a hot counter threshold.

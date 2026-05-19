# Architecture Options

## Problem Restatement

Rejected `await` inside `try`/`catch`/`finally` is not a data-value problem. It is a suspended control-effect problem.

The current real await OSR path can reconstruct a fulfilled `AwaitResume` continuation. That works when the suspended computation is equivalent to "bind awaited value and continue." It fails when rejection should enter surrounding exception/finally control because the selected `LLetAwait` resume body is only the fulfilled path. Injecting a local throw into that body bypasses the lowered handler/finally driver and becomes a boundary rejection.

The research consensus is clear: OSR designs stay tractable when they define an abstract execution state and preserve mappings to it. They become fragile when the runtime infers semantics from concrete generated code shape.

## Design Principles From Research

- Separate state extraction from state mapping. B3 extracts physical/rooted state; descriptor/Linearity maps it into the target abstract state.
- Put frame/control state in IR early. Graal-style `FrameState` nodes survive optimization and avoid later source-shape recovery.
- Anchor OSR only at semantic state boundaries. Like Graal state-split nodes, `await`, calls, throws, handler entry/exit, and completion updates are boundaries.
- Prefer continuation calls over stack surgery. OSRKit validates our function-call/tail-call OSR approach.
- Treat exceptions as explicit continuations. Double-barrelled CPS says normal return and exception flow are separate continuation parameters.
- Use a boring canonical target for hard cases. Self deoptimizes to unoptimized frames because every source slot has an unambiguous home.

## Option A: Keep B3 Dumb, Add Paired Await Entries In Linearity

Shape:

```text
AwaitPointDescriptor:
  id
  pendingOrigin
  fulfilledEntry: ContinuationEntry
  rejectedEntry: ContinuationEntry
  frameState: data slots + control slots
```

Runtime:

```text
onFulfilled(v) -> invoke fulfilledEntry(snapshot, v)
onRejected(e)  -> invoke rejectedEntry(snapshot, e)
```

Pros:

- Minimal conceptual change from current implementation.
- Keeps B3 as snapshot producer.
- Matches double-barrelled CPS directly: `await` captures `k_return` and `k_throw`.
- Deletes rejected-await runtime bridge cases.

Cons:

- Requires Linearity/CPS to expose rejected continuation entry for each await.
- Might be hard when rejected path is not a single named continuation after lowering.
- Still needs descriptor support for handler/finally boxes and completion state.

Expected experiments:

- Dump Linearity around rejected statement-await cases and determine whether there is an existing label/body that corresponds to rejected handler/finally driver.
- If present, test whether compiling that label as an OSR target plus passing `reason` reaches catch/finally.
- If absent, identify where CPS lowering discards/inline-embeds the rejected continuation.

## Option B: B3 Captures Handler Stack, Runtime Dispatches Rejection

Shape:

```text
Snapshot:
  data slots
  handlerStack: [handlerFrame...]

onRejected(e): runtime interprets handlerStack and jumps/calls handler helper
```

Pros:

- Could solve rejection uniformly if handler frames are explicit enough.
- B3 becomes "smarter" about active exception context.

Cons:

- Dangerous direction: runtime starts interpreting JS control semantics.
- Duplicates CPS/Linearity exception/finally lowering.
- Likely grows cases for catch, finally, return override, throw override, break/continue.
- Violates the current division where CPS owns post-await semantics.

Conclusion: not recommended except as a diagnostic model. It reduces one immediate problem by moving semantic complexity into B3/runtime.

## Option C: Canonical Mini-CPS OSR Target

Shape:

```text
AwaitPointDescriptor:
  canonicalPc
  env/data slots
  controlState = completion + handler stack + continuation id

Target:
  small unoptimized CPS interpreter/driver for the rest of the function
```

Pros:

- Mirrors Self's "deoptimize to boring unoptimized target" approach.
- Avoids selecting arbitrary optimized Linearity subtrees.
- Gives every control state one canonical destination.
- Good fallback when optimized/selected continuation lacks a rejected entry.

Cons:

- Larger new subsystem.
- Could duplicate part of CPS evaluator/codegen.
- Performance worse for OSR resumes, though await OSR is correctness-first.

Conclusion: promising as fallback if paired entries are unavailable. Do not build first unless experiments prove Linearity cannot expose handler continuations.

## Option D: Make B3 IR Meet CPS Halfway With Control-State Nodes

Shape:

```text
B3 semantic frame-state nodes:
  OsrStateSplit(awaitId, normalK, throwK, controlState)
  OsrHandlerPush(handlerId)
  OsrHandlerPop(handlerId)
  OsrCompletionSet(kind, valueOrigin)
```

Pros:

- Graal-like: frame/control state is explicit in IR, not recovered from lowered code.
- Gives snapshots semantic control identity without making B3 compile CPS.
- Could support future hot-loop OSR and generators.

Cons:

- More invasive than adding descriptor metadata in Linearity.
- Risk of overbuilding if only await OSR needs it now.

Conclusion: correct long-term direction, but the first implementation can be descriptor-side only. Add B3 control-state nodes only when descriptor data cannot be sourced from JSIR/CPS reliably.

## Recommended Plan

1. Keep B3 as extraction/snapshot producer.
2. Add an explicit abstract await state in descriptors: `awaitId`, `pending`, `fulfilledTarget`, `rejectedTarget`, `dataSlots`, `controlSlots`.
3. Teach Linearity/CPS to expose or synthesize the rejected target for each await. This is the key work.
4. Make the OSR wrapper double-barrelled: fulfilled callback calls normal target, rejected callback calls handler target.
5. Keep throw markers only at the OSR boundary after local catch/finally semantics have run.
6. If no rejected target can be found for a case, fall back to a canonical mini-CPS/unoptimized continuation for that await point instead of adding a runtime semantic case.

## Success Criteria

- Rejected statement await with side-effect-only `finally` preserves rejection after running finally.
- Rejected statement await entering `catch` returns catch result.
- Existing completion/finally override cases continue passing.
- No managed runtime branch asks "is this return-await/throw-await/statement-await/finally-return?".
- Descriptor selection failure is explicit and closed, not guessed from names.

## Experiment Log

### Rejected Statement Await Dumps

Focused experiments:

- `experiments/rejected-statement-finally-sideeffect.js`
- `experiments/rejected-statement-catch.js`

Observed Linearity shape for both cases:

```text
LLetCont K_stmt(..., AwaitResume, ...
  LLetAwait(awaited, p, asyncPromise, K_stmt, fulfilledResumeBody))
```

The selected `AwaitResume` body contains the fulfilled post-await body only. For the catch case, the resume body returns `1`; the catch handler is not exposed as a rejected await entry. For the side-effect-only finally case, the resume body settles the async promise through the normal fulfilled path; it does not preserve a rejected completion after finally runs.

The normal non-OSR lowering handles rejected awaits differently: `LowerToLowIR` lowers the rejected state of `LLetAwait` to `ThrowWithUnwind` while the original catch/finally stack is still installed. Real OSR resumes from a standalone wrapper after the original activation is gone, so simply calling the selected continuation cannot recreate that live unwind state.

The pre-OSR Linearity dump makes this more specific. In the catch experiment, the active catch setup is in the body that creates/calls the await continuation:

```text
letcont K_beforeAwait() =
  letcont[await-resume] K_await(env) =
    let awaited = await p (resume=K_await) in
      ... handler/post-await body ...
  in
  closure(K_await, ...)
  await p (resume=K_await) in ...
in
push_catch:handler
K_beforeAwait()
```

OSR invokes `K_await` directly. That skips the `push_catch` installation. The handler body may be reachable as a label inside the post-await body, but the native handler frame that points to it is not installed in the OSR wrapper activation.

Implication:

- There is no existing rejected continuation entry in the selected current Linearity output for these statement-await cases.
- A local `LThrow(reason)` inserted into the fulfilled resume body is the wrong abstraction; it either lacks the original handler stack or gets converted to an OSR boundary throw marker before local catch/finally semantics run.
- The current bridge synthesizes an explicit rejected await entry for statement awaits and keys rejected non-completion runtime handling on that descriptor bit. A future `AwaitOutcome` implementation should make that two-entry model first-class rather than relying on bridge-specific rewriting.

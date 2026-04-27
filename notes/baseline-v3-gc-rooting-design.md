# Baseline V3 GC Rooting Design

## Goal

Make `BaselineJIT3` work with the existing JS heap collector without stack maps.

The current collector does not discover roots from PC→stackmap metadata. It expects
exact roots to be published explicitly through the spill-chain rooted at:

- `ContextOffsets.GcRootSpillBase`
- `ContextOffsets.GcRootSpillCount`

That means baseline-v3 must use the same root-reporting contract as the existing
LowCodeGen/optimizing path, even if its compiler structure is completely different.

## Core Observation

The GC does not need to know where raw pointers are.

It only needs to know which machine locations currently hold tagged JS values.

Tagged JS values may be:

- immediates like `undefined`, `null`, booleans, smis
- heap references encoded as tagged JS values

The collector can distinguish those itself. The compiler/runtime contract is only:

- publish every live tagged JS value at GC safepoints
- do not publish native scratch values as if they were JS values

## Target Baseline Shape

Baseline-v3 should be organized around:

1. one normal x64 frame off `RBP`
2. one JS-value evaluation stack
3. one separate native scratch area
4. `TOS`/`NEXT` cached in registers

### JS-value side

These locations are GC-visible:

- JS locals / arguments / env slots
- JS eval-stack spill area in the frame
- fixed home slots for `TOS`
- fixed home slots for `NEXT`

Every location in the GC-visible JS-value region must always contain:

- a valid tagged JS value
- or `undefined`

This avoids stack depth maps and per-slot liveness maps for the JS-value stack.

### Native side

These locations are GC-invisible:

- helper scratch slots
- counters
- offsets
- addresses
- loop/index temporaries
- IC scratch

Native scratch is not part of the semantic eval stack.
It only exists inside atomic lowerings.

## Frame Model

Conceptually:

- saved regs / prologue area
- fixed JS locals area
- fixed JS eval-stack area
- fixed `TOS` home slot
- fixed `NEXT` home slot
- native scratch area

`RSP` remains the normal machine call stack.
The JS-value and native areas are logical regions inside the `RBP`-relative frame.

## JS Eval Stack Model

The semantic evaluation stack is the JS stack.

Use:

- `TOS` register
- `NEXT` register
- deeper JS values in the JS eval-stack spill area

This is a single logical JS stack:

- depth 0: no JS values live in `TOS`/`NEXT`
- depth 1: top in `TOS`
- depth 2+: top in `TOS`, next in `NEXT`, older entries in JS spill slots

Native intermediates are not a second evaluation stack.
They are only temporary scratch within individual emitted sequences.

## Safepoint Contract

At every GC-capable safepoint:

1. materialize `TOS` and `NEXT` into their fixed home slots
2. ensure every slot in the JS-value region contains a tagged JS value or `undefined`
3. publish a spill-frame that points at the whole JS-value region
4. make the GC-capable call
5. restore `TOS`/`NEXT` from their home slots if needed

Under this design, the collector does not need:

- stack maps
- JS stack depth metadata
- per-slot root bitmaps

because it can conservatively walk the whole JS-value region.

## Why This Works

The current collector already understands exact spill frames of the form:

- `[prev][count][root0][root1]...`

LowCodeGen computes minimal root sets and spills only live roots.

Baseline-v3 does not need to be that precise.
It can publish a larger but structurally simple root set:

- all JS locals
- all JS eval-stack slots
- `TOS`/`NEXT` home slots

As long as every one of those slots always contains a valid tagged JS value or
`undefined`, scanning the whole region is safe.

## Tradeoff

This is intentionally simpler than the optimizing path.

Pros:

- no stack maps
- no exact stack-depth tracking for GC
- no per-safepoint root liveness computation
- much simpler baseline compiler invariants

Cons:

- larger root sets
- more memory traffic at safepoints
- fixed JS eval-stack capacity must be chosen

That trade is acceptable for baseline.

## Current Baseline V3 Mismatch

Current `BaselineJIT3` does not follow this contract.

Observed shape today:

- one scratch-heavy frame with many ad hoc slots
- builtin calls emitted through `emitBuiltinCall*`
- no GC spill-chain publication around baseline builtin/runtime calls
- no dedicated JS-value region vs native scratch region
- no fixed JS-value home slots for `TOS`/`NEXT`

This means it currently shares the heap/runtime with the optimizing path but not
the same root-reporting protocol.

That is the integration bug.

## Conversion Plan

### Phase 1: Define the frame contract

1. Reserve explicit frame regions in `BaselineJIT3.fs`:
   - JS locals region
   - JS eval-stack region
   - `TOS` home slot
   - `NEXT` home slot
   - native scratch region
2. Stop using a single scratch slab for both JS values and native temporaries.
3. Introduce explicit frame-layout helpers for:
   - JS local slot address
   - JS eval-stack slot address
   - `TOS` home slot
   - `NEXT` home slot
   - native scratch slot address

### Phase 2: Make JS-value storage typed by construction

1. Classify function/body slots into:
   - JS-value locals
   - native scratch slots
2. Ensure JS locals always store tagged JS values only.
3. Fill unused JS local / JS eval-stack slots with `undefined` in the prologue.
4. Never store native scratch into JS-value slots.

### Phase 3: Introduce a real JS eval-stack abstraction

1. Add compiler-state fields for:
   - logical JS stack depth
   - whether `TOS` is live
   - whether `NEXT` is live
2. Replace ad hoc expression scratch flow with helpers like:
   - `pushJsValueFromRax`
   - `popJsValueToRax`
   - `materializeTopRegs`
   - `reloadTopRegs`
3. Treat `TOS`/`NEXT` as cached top entries of the one logical JS stack.
4. Keep native intermediates local to atomic lowerings only.

### Phase 4: Define safepoints conservatively

Initially treat all of these as GC-capable:

- builtin/runtime calls
- helper calls
- JS calls
- construct calls
- closure/object/array allocation paths

Do not try to be clever at first.

### Phase 5: Publish the whole JS-value region at safepoints

Add one baseline helper that:

1. writes `TOS`/`NEXT` to home slots
2. points the spill-chain at a frame containing the full JS-value region
3. calls the target
4. restores the previous spill-chain head
5. reloads `TOS`/`NEXT` if needed

For baseline, `rootCount` should simply be:

- number of JS local slots
- plus JS eval-stack slots
- plus `TOS` home slot
- plus `NEXT` home slot

No liveness filtering required at first.

### Phase 6: Rewrite builtin call emitters

Current helpers like:

- `emitBuiltinCall0`
- `emitBuiltinCall1FromRax`
- `emitBuiltinCall2RdiRsi`
- `emitBuiltinCall3RdiRsiRdx`
- `emitBuiltinCall4RdiRsiRdxRcx`

must stop being raw call wrappers.

They need a GC-safe entry path that:

- materializes the JS-value state
- publishes the spill frame
- performs the call
- restores state

This is the main mechanical integration point.

### Phase 7: Clean up expression lowering

Once the JS stack exists, convert emission to target it directly:

- literals push JS values
- binary ops consume `TOS`/`NEXT`
- property/index ops consume/produce JS values
- helper paths use native scratch only internally

This is the point where the current scratch-frame lowering gets simplified.

### Phase 8: Tighten only after correctness

After baseline is GC-correct:

1. classify some calls as non-GC-capable
2. reduce unnecessary safepoints
3. optionally shrink root publication
4. only later consider more exact liveness

Do not start there.

## Immediate Mechanical Work Items

1. Add explicit frame layout constants for:
   - JS locals base
   - JS eval-stack base
   - `TOS` home
   - `NEXT` home
   - native scratch base
2. Replace current scratch-slot usage with typed helpers.
3. Add baseline JS-stack push/pop/materialize helpers.
4. Add one `emitGcSafeCall` helper and route all `emitBuiltinCall*` through it.
5. Audit every baseline callsite and mark it:
   - GC-capable
   - non-GC-capable
   Start by treating all as GC-capable.

## Non-Goals

This design does not try to:

- make baseline as precise as the optimizing path
- introduce stack maps
- make GC discover roots directly from baseline machine frames
- optimize away `undefined` filling or whole-region scanning yet

The target is a simple, correct baseline GC contract first.

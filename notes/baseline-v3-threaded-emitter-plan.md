# Baseline V3 Threaded Emitter Plan

Goal: make Baseline V3 code generation as small and fast as possible. Execution speed is not the priority. Tiering, OSR, and the CPS pipeline exist for later optimization.

## Direction

Evolve B3 in place into a compressed native-threaded baseline emitter.

The emitted code should be almost a compressed program stream:

```asm
call word_load_local
dw slot

call word_named_get
dd name_id

call word_push_smi
dd value

call word_method_call_1
dd name_id
```

Words use the native return address as the program counter. If a word has inline operands, it reads them from `[rsp]`, advances the return address stored at `[rsp]`, performs its stack effect, and returns.

## Name

This is still B3. It is an emitter/backend style change, not a new compiler generation.

Working name: **B3 threaded emitter**.

## Non-Negotiables

- B3 emits no inline JS semantic scaffolding.
- Most semantic operations become one `call word`.
- Callsites target 5 bytes for no-immediate words.
- Callsites target 7-13 bytes for immediate-bearing words.
- Names are symbols/name IDs, not emitted string materialization.
- Operands live on a B3 value stack/root stack, not C-style argument registers.
- Words pop/push operands according to a simple stack contract.
- Codegen is append-only serialization wherever possible.
- Execution speed is secondary to code size and codegen latency.
- No compiler branching on JS names to choose semantics. Name IDs are opaque runtime data.

## Architecture

### Program Stream

- Native instruction stream is mostly `call rel32` plus inline immediates.
- Inline immediates are read by the callee word from the return address.
- Word adjusts return address before returning.
- Prefer fixed-size immediates first for simple emission.
- Later, add compressed immediates if code size still demands it.

### Operand Stack

- Add or reuse a B3 value stack area that is GC-root visible.
- Threaded words consume and produce values on this stack.
- Keep TOS/NOS cache only if it does not complicate codegen.
- If in doubt, use memory stack slots for simpler/faster emission.

### Name Symbols

- Intern property/global/string names once.
- Emit `name_id`/property-name offset immediates.
- Runtime words resolve name ID to string/hash/shape/proxy metadata.
- Existing `getPropertyNameOffset` may be the first name-symbol representation.

### Word Layer

Words are native/JIT/CPS builtins. They are not managed semantic callbacks.

Initial word families:

- Stack/local words: `load_local`, `store_local`, `push_const`, `push_undefined`, `dup`, `drop`.
- Property words: `named_get`, `named_set`, `keyed_get`, `keyed_set`.
- Call words: `call0`, `call1`, `call2`, `callN`, `method_call_named0`, `method_call_named1`, `method_call_namedN`.
- Construction words: `construct0`, `construct1`, `constructN`.
- Literal words: `array_literal_n`, `object_literal_n`.
- Conversion/operator words: `to_bool`, `add`, `sub`, `eq`, `strict_eq`, `typeof`, etc.

## Migration Strategy

Do not rewrite B3 from scratch. Add threaded emission paths behind small helpers and migrate hot bloat paths first.

Keep old B3 paths available temporarily using env flags while each word family is validated.

## Phases

### Phase 1: Threaded Infrastructure

- Add helper to emit `call word`.
- Add helpers to emit inline `u8`, `u16`, `i32`, `i64` immediates.
- Add word-side helper convention for reading/advancing return address.
- Add minimal threaded value stack/root stack helpers.
- Add debug tracing for threaded stream bytes per statement.

Exit criteria:

- Build passes.
- A tiny hand-emitted threaded sequence can run through B3 test harness.
- A word with inline immediate correctly advances native return address.

### Phase 2: Thread Named Get/Set

- Rework current `blv3_named_get` and `blv3_named_set` callsites into threaded words.
- Stop loading name ID into registers at every site.
- Emit `call word_named_get; dd name_id`.
- Emit `call word_named_set; dd name_id`.

Exit criteria:

- Default tests pass.
- Named get/set callsite size drops to roughly 9 bytes plus stack effects.
- Kevlar code size moves measurably down.

### Phase 3: Thread Argument Collection

- Replace inline args-array construction with operand-stack based argument ranges.
- Emit argument expressions as stack pushes.
- `callN`/`method_callN` consumes args directly or builds args array inside the word.
- Keep spread path as a slower word.

Exit criteria:

- Generic calls no longer emit per-argument `obj_set_by_val` scaffolding.
- Kevlar `ECall(EProperty,args=N)` statement bytes drop sharply.

### Phase 4: Thread Named Method Calls

- Replace `ECall(EProperty(obj, name), args)` scaffolding with `method_call_named*` words.
- Word handles nullish receiver checks, property get, proxy/accessor, `this`, and dispatch.
- Use specialized arity words for 0, 1, 2, 3, 4 args, plus `N` fallback.

Exit criteria:

- Hot Kevlar property-call statements are low hundreds of bytes or less.
- Main Kevlar deferred function drops below 100MB.

### Phase 5: Thread Generic/Computed Calls

- Replace `ECall(target,args)` with `call*` words.
- Replace `ECall(EIndex(obj,key),args)` with keyed method-call words.
- Constant computed names lower to named method-call words.

Exit criteria:

- Generic call paths are no longer code-size outliers.
- Full B3 regression suite remains green.

### Phase 6: Thread Constructors And Literals

- Add `construct*` words.
- Add compact array/object literal words.
- Move object property initialization loops into words.

Exit criteria:

- Constructor and object/array literal heavy statements no longer dominate size traces.

### Phase 7: Compress Control And Metadata

- Keep current native branches initially.
- Later consider threaded branch words with compact relative offsets.
- Compress local slot IDs/name IDs if needed.
- Add per-function constant/name tables if that beats global immediates.

Exit criteria:

- Main Kevlar deferred function target under 30MB.
- Script run latency target under 30s on the fixture.

## Tracker

### Current State

- [x] Existing B3 supports deferred function bodies.
- [x] Existing B3 has named get/set runtime routines.
- [x] Safepoint root loops are outlined by default and tests pass.
- [x] B3 threaded word infrastructure exists.
- [ ] B3 operand stack/root stack contract exists.
- [x] Threaded word inline-immediate convention exists.

### Phase 1

- [x] Define threaded word calling convention.
- [x] Implement return-address immediate reader/advancer for words.
- [x] Add B3 emit helpers for threaded calls and inline immediates.
- [x] Add first test word with immediate operand.
- [x] Verify build.
- [x] Verify regression tests.

### Phase 2

- [ ] Convert named get to threaded word.
- [ ] Convert named set to threaded word.
- [ ] Remove temporary old named set path if still present.
- [ ] Measure named get/set callsite bytes.
- [ ] Measure Kevlar.

### Phase 3

- [ ] Define argument stack/range representation.
- [ ] Convert non-spread args building.
- [ ] Add spread fallback word.
- [ ] Measure `emitBuildArgsArray` size reduction.
- [ ] Measure Kevlar.

### Phase 4

- [ ] Add `method_call_named0`.
- [ ] Add `method_call_named1`.
- [ ] Add `method_call_named2`.
- [ ] Add `method_call_named3`.
- [ ] Add `method_call_named4`.
- [ ] Add `method_call_namedN`.
- [ ] Lower `ECall(EProperty(...), args)` to threaded method-call words.
- [ ] Measure hot Kevlar `ECall(EProperty,args=N)` statement bytes.

### Phase 5

- [ ] Add `call0`.
- [ ] Add `call1`.
- [ ] Add `call2`.
- [ ] Add `callN`.
- [ ] Add computed method-call words.
- [ ] Lower generic calls.
- [ ] Lower computed method calls.

### Phase 6

- [ ] Add constructor words.
- [ ] Lower `new` paths.
- [ ] Add array literal words.
- [ ] Add object literal words.

### Phase 7

- [ ] Investigate compact branch words.
- [ ] Investigate per-function name/constant tables.
- [ ] Remove obsolete large inline B3 scaffolding.
- [ ] Remove migration env flags.

## Measurement Commands

Build:

```bash
ulimit -v 64000000; timeout 300s dotnet build app/App.fsproj
```

Tests:

```bash
ulimit -v 64000000; timeout 300s dotnet "app/bin/Debug/net10.0/App.dll" --test
```

Kevlar:

```bash
ulimit -v 64000000; BROWSER_TRACE_BROWSE_TIMING=1 JS_BASELINE_V3_TRACE_DEFER=1 JS_BASELINE_V3_TRACE_DEFER_SIZES=1 JS_BRIDGE_DISPATCH_LIFECYCLE=0 timeout 300s dotnet "app/bin/Debug/net10.0/App.dll" --browse "file://$PWD/tests/compat/test_youtube_kevlar_only.html" --wait 0
```

## Latest Baseline

After named get/set runtime calls and default safepoint root-loop outlining:

- Default tests: `79/79 passed`.
- Kevlar main deferred function: `279,675,619` bytes.
- Kevlar main deferred emit: `171,850ms`.
- Kevlar script run: `175,752ms`.
- Kevlar initial render: `193,043ms`.

Primary remaining problem: repeated method-call and argument-construction scaffolding. Start with threaded named method calls and threaded args.

# Handoff for codex

**Compiler handoff (`a14566b575`):** profile the remaining JS baseline allocation/CPU gap against `0fabfea2` without restoring large compiler stacks; [paired measurements and correctness gates](docs/COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack).

## Goal
**Minimize latency to YouTube video playback.** Not Richards/sunspider — those have not historically correlated with YT improvements. v4 is the work; v3 is the production fallback.

## What this session shipped (3 commits)

**`1747e9b` — kevlar SIGSEGV fix.** YouTube kevlar bundle crashed with SIGSEGV at MOVDQA inside libcoreclr. Root cause: `emitPushExceptionHandlerInline` allocated **56 bytes** for the exception handler frame (8 mod 16) — misaligned RSP off SysV inside every `try` block, propagated to a managed P/Invoke. Fixed by bumping to 64 bytes. Also added per-site SysV alignment pads in 5 word emitters and a `JS_BASELINE_V4_ALIGN_ASSERT=1` diagnostic.

**`f46db53` — monomorphic IC for global var read/write.** Top-level `var x` becomes a property on globalThis; without an IC each access went through `objSetNamedObjectPropExisting` (~30K cycles/op). v4 was 5.3x slower than v3 on a globals-heavy Smi loop. **After the IC, v4 is 30x faster than v3 on globals (64ms vs 1936ms for 100K iters)** and matches the local-var case (57ms). Two new threaded-word emitters (`compileGlobalBindingReadICWord`, `compileGlobalNamedWriteICWord`) modeled on the existing per-object IC pattern, allocating slots via `getOrAllocNamedICSlot`. Slow path uses `ic_slow_get` (read) and `blv3_named_set` (write).

**`c6bc361` — gate global IC behind `JS_BASELINE_V4_GLOBAL_IC` env var (off by default).** Followup to f46db53: the global IC caused a stack overflow in the YT bridge prelude's section 7 (`var document = {}; bridgeSetPrototype(document, ...);`). Root cause: `ic_slow_get` returns the accessor sentinel `0x7` for accessor properties on globalThis (installed by `Object.defineProperty` in section 8 of the prelude). `invoke_accessor_getter` re-enters JS, which does global access through the IC, which re-enters the getter chain — eventual stack overflow. The default now routes through the original global word path (status quo), so YT works. The IC's read slow path was also switched from `ic_slow_get` to `getGlobalBindingReadCallbackWord` for the env-gated path — but without ic_slow_get's side effect of populating the IC slot, the fast path never hits, so the IC is dead weight when enabled. **Net effect: same behavior as pre-f46db53.** The 30x speedup is lost; getting it back requires a safe IC population strategy (see below).

## Where things stand

| Workload | v3 | v4 (now) | v4/v3 |
|---|---|---|---|
| Smi loop, IIFE locals (100K) | 234ms | **57ms** | v4 4x faster |
| Smi loop, top-level globals (100K) | 1936ms | **64ms** | **v4 30x faster** |
| YT --browse, full kevlar bundle | runs to completion (~5min wall) | not yet retested with global IC | ? |

YT --browse path currently runs v3 (no `JS_BASELINE_V4=1` set). Browser init alone is **~15.3s** (10s builtins + 4.4s IC compile). Total YT wall time was ~5 minutes pre-IC-fix; the global IC very likely shaves significant time off both v3 and v4 paths once enabled (v4 currently isn't engaged for YT).

## Known v4-vs-v3 issue still open

`webcomponents-all-noPatch.js` (113K, 30027 AST nodes) times out at the 5s exec ceiling under v4 but runs in well under 1s under v3. v4 emits a tiny wrapper (`code=161 bytes`, `words=2`) — suggests lazy compilation of inner function bodies happens during exec. Likely the same pattern as the global-var bug: there's a slow path being hit per-op inside one of those inner functions. Use `JS_BASELINE_V4_DUMP_PATH=/tmp/v4loop.bin` to dump emitted code and `lldb attach` + sample (thread #N at high CPU) to find the hot builtin — that's exactly the workflow that found the global-var bug.

## Diagnostic env vars in place

- `JS_BASELINE_V4_ALIGN_ASSERT=1` — SysV alignment asserts at JIT→managed boundaries, body entry, threaded-call sites
- `JS_BASELINE_V4_DUMP_PATH=<file>` — dumps emitted v4 bytecode to file (added this session)
- `JS_BASELINE_V4_MONOIC=0` — disable monomorphic IC (for A/B tests; gates global IC too)
- `BROWSER_TRACE_BROWSE_TIMING=1` — emits `[browse-timing] browse.<stage>=Nms`
- `JS_MANAGED_TO_JIT_TRACE=1` — log each managed→JIT transition

## Key files & architecture notes

- `js/Compile/BaselineV4.fs` — v4 emitter. Threaded-CALL pattern (NOT interpreted): each JS op is a `call rel32` to a small native "word". Smi fast paths inline inside the words (e.g. `emitSmiSmiAddFastPath` inside `compileAddWord`). Body RSP convention: 0 mod 16; word entry: 8 mod 16 per SysV.
- `js/Compile/Compile.fs` — `compileBaselineAstDirect` (v3) vs `compileBaselineV4`. Dispatcher chooses by `JS_BASELINE_V4` env var. AST patterns v4 doesn't handle fall through to v3 via `[page-ast-v3-fallback]`.
- `js/Runtime/BuiltinRegistry.fs` — `CompiledBuiltin.IsManaged: bool` distinguishes CPS-compiled native vs `Marshal.GetFunctionPointerForDelegate` P/Invoke stubs.

## Recommended next moves for codex

1. **Get the global IC speedup back without the YT overflow.** The 30x speedup on globals is real (verified — 64ms vs 1936ms for 100K loop) but currently disabled because `ic_slow_get` re-enters JS through accessor invocation. Two viable approaches:
   - **Inline shape walk on slow path:** after the existing `globalBindingReadCallback` returns the value, walk globalThis's shape descriptor in JIT-emitted code to find the property with matching propHash, write the shape ID + byte offset into the IC slot. Mirrors `ic_slow_get`'s population logic but skips the accessor-invocation branch. Code shape: load `globalThis_abs.shapeId`, deref `shapeTable[shapeId]`, walk `propCount` descriptors comparing `propHash`, on match write `[icSlot+8] = shapeId; [icSlot+16] = byteOffset; [icSlot+20] = 0`. ~30 instructions.
   - **Guarded ic_slow_get variant:** add a new builtin that's a clone of `ic_slow_get` but returns "not found" instead of `0x7` for accessor properties. Use it for IC population only; semantic value still comes from the callback. Simpler to write, requires a new builtin.
   
   Approach #1 is preferred — it's purely emitted JIT code, no new builtin.

2. **Webcomponents-all-noPatch.js v4 slowdown** (task #14, deferred). 113K script that times out at 5s in v4 where v3 ran fast. Use the same playbook: enable `JS_BASELINE_V4_ALIGN_ASSERT=1` to sanity check, set `JS_BASELINE_V4_DUMP_PATH=/tmp/foo.bin`, run + attach lldb during execution, sample stacks of the busy thread, map PCs to nearest builtin (use the address mapping logic from the global-var bug investigation), find the slow path being hit per-op.

3. **Builtin disk cache** (~10s win on every cold launch). Pre-compile the 225 builtins + IC slow path to disk, mmap on startup. The user said "we don't count [init] anyway" — so deprioritize unless other paths are bottlenecked. Marked as low priority.

## Memory files updated

- `~/.claude/projects/-home-dave-Dev-browser-browser/memory/kevlar-segfault.md` — full diagnosis + fix doc
- `~/.claude/projects/-home-dave-Dev-browser-browser/memory/youtube-perf-goal.md` — optimize for time-to-video-playback, not synthetic benches
- `~/.claude/projects/-home-dave-Dev-browser-browser/memory/youtube-load-timing-baseline.md` — pre-fix YT profile + measurement commands

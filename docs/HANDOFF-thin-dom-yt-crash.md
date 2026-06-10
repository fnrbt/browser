# Handoff: thin-DOM YouTube playback crash hunt (WIP)

**Date:** 2026-06-10. **Branch:** `wip-thin-dom` (WIP commit at HEAD; linear extension of local `master`, no divergence).
**Active goal:** get YouTube playback working under `JS_THIN_DOM=1` — confirm video
frames decode + display visually (headed run + `dotnet fsi tools/browser-ctl.fsx
screenshot`), then summarize performance. Blocked on one remaining crash (§3).

---

## 1. Where things stand

The thin batched-boundary DOM (`docs/DOM-BATCHED-BOUNDARY-DESIGN.md`) is at full YT
script parity: all 50 watch-page scripts execute under `JS_THIN_DOM=1`, the app
boots, the player bootstraps, timers fire, the `vid-decoder` process spawns
(`[vid-decoder] ready (slots=4)` in logs). **One nondeterministic SIGSEGV remains**:
~40-60% of runs, ~3-5 min in, during the player's promise/await polling loop.
Surviving runs grind on without frames progressing to display confirmation (frame
display was never reached/verified this session — that's the remaining goal work
after the crash fix).

Task ladder: P1 (ring+applier) and P2 (lifecycle/reclaim) done. P3 (YT parity) is
this crash. P4 (delete legacy QuoteLang DOM) is blocked on porting events/media/
customElements/URL/observers/getComputedStyle/NodeFilter out of the legacy thunk.
P5 (delete HostDom markers + flag) after P4.

## 2. Test/run commands

- Build: `dotnet build app/App.fsproj`
- Suite: `dotnet run --project app/App.fsproj -- --test`
  Expected: 135/135, 48/49, 11/12, 44/44, 381/383 — the 4 failures are
  PRE-EXISTING (toStringTag surface, FileReader readAsArrayBuffer fixture, two
  IC-counter expectation tests). `JIT snapshot reload relocates occupied exec
  base` fails with ENOSPC if /tmp (1GB tmpfs) is full — clean dumps out of /tmp.
- Repro: `JS_THIN_DOM=1 timeout 420 systemd-run --user --scope -p MemoryMax=24G
  dotnet run --project app/App.fsproj --no-build -- "https://www.youtube.com/watch?v=dQw4w9WgXcQ"`
  ALWAYS background + time/memory limits (CLAUDE.md rule — runs have OOM-killed the VM).
- Hunt loop pattern: see `/tmp/crash-hunt*.sh` (v9 = ring recorder; v12 = gdb
  babysitter). These live in /tmp and die with the VM — recreate from §6 if gone.
- Snapshot: `.cache/js-runtime-blv4.snap`, auto-invalidated by content hash over
  `js/Runtime/Builtins.fs` + `compiler/` (incl. LowCodeGen.fs, RuntimeContextLayout
  via IR). Any edit there ⇒ next run cold-compiles (~8 min in --test) and re-saves.
  `js/Compile/BaselineV4.fs` is NOT hashed (per-script runtime compiler).

## 3. The remaining crash — everything known

### Symptoms (three observed signatures, one underlying bug presumed)
1. **rip=3 / rax=3 / cr2=3** (instruction fetch at 3 = jump/call/ret to the
   tagged `undefined` value). Seen twice with an IDENTICAL register fingerprint:
   `rdi=0xa rcx=0x1d r10=0x80 r9=8 rdx=8 r8=2 r11=-0x58 rbx≈0x2006xxxx`
   and **r13==rsp** (once r13=rsp+8). Deterministic within the path.
2. **Garbage `thisArg` read in a callee prologue**: fault inside
   `B_normalize_heap_value` or a callee's kind-dispatch, dereferencing
   `heapBase + low32(garbage)`. Garbage values seen: `0x5e180000`, `0x743ab000`
   (both look like low-32 of page-aligned 64-bit pointers; never valid compressed
   refs — heap is 1GB+perm ≈ max offset ~0x48000000).
3. Grind mode (no crash, no progress) — likely same corruption, non-fatal flavor.

### Hard facts from instrumentation
- **GC is NOT required**: crash occurred with minor-GC count = 0 (slot-163 counter).
  GC bursts (0→3) happen ~25s in on most runs; crashes happen with and without.
- **The fn_apply flight recorder** (`JS_FNAPPLY_TRACE=1`, §5) shows the fatal
  dispatch loop (newest entries before death, hunt9):
  `JS_b4_ft18854_<b4-fn-5031>(this=fresh obj each iter)` →
  `JS_b4_ft41390_w(this=undefined)` → **unmapped QuoteLang fn A** →
  (repeat) → fatal entry = **unmapped QuoteLang fn B** `(this=0x2003b670, stable)`.
  The "unmapped" callees are **snapshot-segment QuoteLang-compiled closures** (no
  perf-map entries; identified by extracting bytes from a live probe process).
- The fatal callee (snapshot delta **+0x2bee889 from `B_gc_collect_minor`**) is a
  **promise-runtime function** (`compiler/QuoteLang/BrowserPromiseRuntime.fs`):
  ≥2 args, reads arg0 fields at +0x14/+0x18, calls obj_get_by_name /
  hidden_slot_set / obj_create / arr_alloc. Disassembly: `/tmp/hook-fatal.asm`
  (function entry at vma offset +0x400 in the .bin), extraction script
  `/tmp/extract-hook3.py` (must run as PARENT of the app — Yama ptrace_scope=1).
  Second unmapped fn at delta +0x2c12b75 (`/tmp/hook-other.asm`).
- Its own indirect calls are all `movabs rax, <builtin>; call rax` (immediate
  targets — cannot jump to 3). **No nested fn_apply dispatch was recorded after
  the fatal entry** ⇒ the crash happens inside that function or a builtin it
  calls, NOT via another validated JS dispatch.
- The **B4 stack canary** (`JS_B4_STACK_CHECK=1`: per-threaded-call rsp-neutrality
  + R13≥valueStackBase checks, ud2 on violation) is **suite-clean and never fired
  on YT** ⇒ no B4-body value-stack drift at call sites. Note its blind spot: a
  word whose INTERNAL consumption exceeds live depth crashes inside the word
  before any checkpoint.
- Audited-and-validating dispatch paths (all check tag/kind/code before jumping):
  fn_apply (3 sites, now also flight-recorded), compileCallFromStackWord,
  compileJsFunctionCallMethodAdapter, invoke_accessor_getter/setter,
  bound_call_invoker, catch-dispatch (jmp r8 — regs don't match), QuoteLang
  call1/2/3 (lower to fn_apply). compileMicrotaskCaller did NOT validate the
  FuncTable-loaded pointer — now guarded (skips code<64KB) and flight-recorded
  (site 4); crash persisted ⇒ not (only) that.
- `r13==rsp` at rip=3 + B4 geometry (body rsp == valueStackBase, value stack
  grows UP, word retaddr at base-8) ⇒ consistent with a **value-stack underflow
  inside a word** (store at [r13] hits the word's own return slot, ret pops the
  stored undefined). This is the leading mechanical hypothesis for signature 1.
- Signature 2's garbage `this` came through a **QuoteLang caller** (R13=0 at
  fault — R13 is a general-purpose reg in LowCodeGen code, never 0 in B4 bodies).

### Ruled out (with the evidence)
- **GC missed-root corruption as THE cause** — multiple real GC bugs were found
  and FIXED (§4), but crashes persist and occur with gcCount=0.
- Stub cache staleness across worlds — `cloneRuntimeImage` clears it.
- FuncTable zero-entries via lazy stub — `jmp rax` now ud2-guards targets <64KB;
  crash signature unchanged (no SIGILL).
- Catch-handler dispatch, bound functions, accessor invokers — all validate.
- Media events / timers — queue-based (ConcurrentQueue → ring; timer callbacks
  live in-heap; "managed never stores or invokes timer callbacks").
- createdump types 2/4 — FAIL on this process unconditionally (~17-23s then
  "Writing dump FAILED"), even with disk space. Type 1 works but NEVER captures
  the fault-time JS-thread stack pages (the handler runs on the altstack; only
  altstack-vicinity pages get included). This is why every dump analysis stalled
  at "stack not in core".

### In-flight instrument (stopped mid-hunt by user request)
**gdb babysitter** — the decisive tool, one false-positive iteration done:
- App grants ptrace: `JS_ALLOW_PTRACE=1` → `prctl(PR_SET_PTRACER_ANY)`
  (app/src/BrowserApp.fs, top of `run`).
- `/tmp/gdb-catch.py`: gdb python that attaches ~60s in, passes CLR signals
  (SIG33-35, SIGUSR, SIGPWR, SIGXCPU), **redelivers benign .NET SIGSEGVs**
  (`signal SIGSEGV` when rip is sane and r14≠0x500000000590 — the CLR uses SEGV
  internally for null-ref translation; first naive version false-positived on
  one), and on the REAL fault (rip<0x100000 or r14==heapBase or SIGILL) dumps:
  registers, 512 stack words, r13 vicinity, **disasm at [rsp]-64** (= the caller
  of the bad jump — the artifact that directly names the bug).
- Driver: `/tmp/crash-hunt12.sh`. Next step is literally: run it, wait for
  "REAL CRASH CAUGHT" in `/tmp/gdb-catch-N.log`, read the caller disasm,
  symbolize stack words against that run's `/tmp/perf-<pid>.map`, fix the bug.

## 4. Fixes landed this session (all suite-green, keep them)

Real bugs fixed (each independently worth keeping):
1. **GC context-slot walk gaps** (js/Runtime/Builtins.fs, gc_collect_minor):
   bridge-callback loop extended 7→13 slots (adds WebRtcDispatchHandler,
   ExceptionValue, BridgeSymbolScriptStarted/CeUp/HostHandle/AttrStore) + new
   5-slot symbol loop (SymbolProto, Symbol.iterator/toPrimitive/toStringTag/
   hasInstance values). These held JS values the GC neither traced nor rewrote;
   stale refs survive via forwarding chases until memory recycling ⇒ delayed
   corruption. RULE: any ctx slot holding a JS value MUST be in the GC walk.
2. **Raw ints as GC roots** (compiler/CodeGen/LowCodeGen.fs `classifyPrimResult`):
   `dom_*` builtins (except `dom_weak_get`) + js_value_kind/js_string_length_value/
   js_string_char_code_at/js_array_length_value now non-root (raw ids/lengths
   ≡0 mod 8 alias young-space offsets; the GC would "evacuate" them, rewriting
   the int AND stomping a forward marker mid-object). `LetLoad`/`LetHeapLoad`
   W8/W16 results also non-root (only W32 can be a compressed ref).
3. **compileMicrotaskCaller unvalidated dispatch** (js/Compile/Compile.fs):
   FuncTable-loaded code pointer now range-checked (skip if <64KB).
4. **resetBuiltinPerfCounters** no longer wipes persistent slots 161-164.

Diagnostics added (env-gated, zero default overhead):
- **Slot 163**: monotone minor-GC counter; printed as `[gc-minor-count]` by the
  JS_PERFMAP_INTERVAL_MS dumper thread (app/src/BrowserApp.fs).
- **Slot 164** + `JS_STUB_CACHE_OFF=1`: objStubProbe kill switch (runtime flag,
  snapshot-safe).
- **Slot 165** + `JS_FNAPPLY_TRACE=1`: fn_apply flight recorder → file-backed
  MAP_SHARED page `/tmp/fnapply-trace.bin` (survives crashes). Ring: [0]=cursor,
  entries at +64, 64×32B `[calleeCodeAddr][thisArg][siteId][0]`,
  newest=(cursor-1)&63. Sites: 1=method-adapter, 2=fn_apply-spread,
  3=fn_apply-zeroargs, 4=microtask-caller. Emitter: `emitFnApplyTraceStore`
  (js/Compile/Compile.fs); setup in Builtins.fs (`fnApplyTraceSlotAddr`).
- **JS_B4_STACK_CHECK=1**: B4 canary (BaselineV4.fs): per-threaded-call
  rsp-neutrality vs shadow slot [rbp-72] (`rspCheckDisp`; fixedInternalLocalBytes
  bumped 64→72) + R13≥valueStackBase; re-saved at try push/pop + catch entry;
  ud2 on violation. Suite-clean.
- **Lazy-stub guard**: ud2 if FuncTable entry <64KB before `jmp rax`
  (BaselineV4.fs ~11640).
- **JS_ALLOW_PTRACE=1**: prctl(PR_SET_PTRACER_ANY) for the gdb babysitter.

## 5. Crash-analysis toolkit (scripts in /tmp — recreate if lost)

- `/tmp/analyze-full.py <core> <map>` — ELF core analyzer: finds the x86-64
  sigcontext by signature (cs=0x33 @+0x10, trapno∈{6,13,14} @+0x20, err≤0x1f;
  regs start at sig-0x80, order r8..r15,rdi,rsi,rbp,rbx,rdx,rax,rcx,rsp,rip,
  efl,csgsfs,err,trapno,oldmask,cr2), prints regs + symbolized stack + rbp chain
  + r13 vicinity. NOTE: DOTNET type-1 "minidumps" are actually ELF cores; the
  thread's live context is post-handler, hence the sigcontext scan.
- Ring reader: see the python in the session for decoding fnapply-trace.bin.
- `/tmp/extract-hook3.py` — identifies snapshot-segment code: spawns the app AS
  A CHILD (Yama needs the reader to be an ancestor), waits for the perf map,
  reads `/proc/<pid>/mem` at `B_gc_collect_minor_base + delta`. Deltas are
  snapshot-stable (same .snap file ⇒ same intra-segment layout).
- JIT conventions for reading dumps: callee args `[rbp+16]=thisArg,
  [rbp+24]=argCount, [rbp+32+]=args(+closure)`; R14=HeapBase=0x500000000590
  (ContextSize=0x590, ctx fields at [r14-0x590+off]); R12=allocPtr; R13=B4 value
  stack ptr (general-purpose in QuoteLang code); values: low-3-bit tags, tag 0 =
  compressed heap ref (offset from HeapBase), Smi=(v<<3)|1, undefined=3;
  heap-object headers: byte0=tag (2=object, 4=array, 7=forwarded, 1=string,
  3=function), [+4]=shapeId/fwd-offset, [+8]=props compressed ptr.
- Perf maps: `JS_PERFMAP=1 JS_PERFMAP_INTERVAL_MS=5000` → `/tmp/perf-<pid>.map`
  (survives crash). GAP: snapshot-segment QuoteLang closures (function-value
  hooks, promise runtime internals) have NO entries — only `B_*` builtins and
  `JS_b4_ft*` page functions. Fixing that gap would have saved hours.

## 6. Recommended next steps (in order)

1. **Run the gdb babysitter to conclusion**: `/tmp/crash-hunt12.sh` (or recreate:
   loop { launch YT with JS_THIN_DOM=1 JS_ALLOW_PTRACE=1 JS_FNAPPLY_TRACE=1
   JS_PERFMAP=1 JS_PERFMAP_INTERVAL_MS=5000; sleep 60; gdb -p $pid -batch -x
   /tmp/gdb-catch.py; }). Expect 1-3 attempts per catch. The `disasm at [rsp]-64`
   in the catch log is the answer: it shows the instruction sequence that
   transferred control to 3.
2. From the caller bytes, classify: B4 word tail (`mov [r13],rax; add r13,8; ret`
   right before — value-stack underflow in that word ⇒ find which word via the
   preceding `movabs r11,<word>; call r11` in the JS function body and audit its
   emitter's net stack effect on all paths), vs QuoteLang `call rax/rsi` with a
   runtime-loaded target (audit that loader), vs async/OSR resume (audit
   `emitBuildAwaitResumeClosure` / `runReaction`'s OSR branch — the loop IS
   promise/await-driven, `BrowserPromiseRuntime.fs:212-283`).
3. After the fix: suite + 6×420s YT runs crash-free, then the GOAL work: headed
   run, watch for vid-decoder frame activity, browser-ctl screenshot to visually
   confirm frames, write the perf summary (thin thunk ~1-2s vs legacy 33-40s
   compile; snapshot 385MB story; crossings batched; churn fix shapeDelta
   49790→32).
4. Cleanups queued behind the fix: perf-map entries for QuoteLang closures
   (the §5 gap); remove/flag-off the temporary thinDomPolyfillDiag fixture;
   P4/P5 per task list.

## 7. Gotchas that cost time (don't repeat)

- /tmp is a 1GB tmpfs: dumps there break the snapshot-reload test with ENOSPC
  (looks like a regression; it isn't). Keep dumps in `.tmp/` (repo, disk).
- `pgrep/pkill -f` patterns matching your own wrapper kill your own shell
  (exit 144) — use bracket trick: `pgrep -f "net10.0/[A]pp http"`.
- `systemd-run --scope` rejects `-p LimitCORE=...` ("Unknown assignment") but
  inherits the caller's `ulimit -c`.
- Apport: unpackaged=true in ~/.config/apport/settings makes it write .crash
  for our App, but it did NOT embed the core (cause unknown, log root-only).
- The CLR raises benign SIGSEGVs internally — any SIGSEGV-catching tool must
  redeliver those (see gdb-catch.py heuristic) or it false-positives.
- `JsHeap.stringLiteral` needs compile-time literals; managed primitives can't
  be lowered from inlined quotation helpers ("Invalid primop: LowBuiltin") —
  use function-value hooks in hidden slots (domThinParentFn=134, domThinIdToHandleFn=135).
- fn_apply pushes args with `movsxd` (sign-extends 32-bit elements); masks
  `&0xffffffff` before decompress are sign-extension handling, not tag checks.
- Builtins.fs/compiler edits ⇒ snapshot rebuild (~8 min). BaselineV4.fs edits ⇒ no rebuild.

## 8. File inventory (this WIP commit)

New: `compiler/QuoteLang/{DomRing,DomRingLayout,ThinDomRuntime}.fs`,
`app/src/DomCommandRing.fs`, `docs/DOM-BATCHED-BOUNDARY-DESIGN.md`, this file.
Modified (thin DOM + fixes + diagnostics): `js/Runtime/Builtins.fs`,
`js/Compile/{Compile,BaselineV4}.fs`, `compiler/CodeGen/LowCodeGen.fs`,
`compiler/QuoteLang/{Compile,JsHeap,BrowserDomRuntime,TypedPtr}.fs`,
`app/src/{BrowserApp,BrowserDomBridge,Main,Sim/DomFixtureTests}.fs`,
`js/Runtime/Snapshot.fs`, project files.

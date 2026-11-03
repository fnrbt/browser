# Handoff: thin-DOM YouTube playback (thin DOM + MSE)

> Note (2026-11-03): historical. `decoder/vid-decoder` was removed; video is unsupported (no decoder), so `--wait-video-frame` always times out. See docs/ARCHITECTURE-BOUNDARY.md.

**Date:** 2026-06-10. **Branch:** `wip-thin-dom` (WIP commit at HEAD; linear extension of local `master`, no divergence).
**Current status:** YouTube playback works under `JS_THIN_DOM=1` in headless
`--browse`: MSE appends, the persistent decoder returns metadata, decoded frames
are produced, and `--wait-video-frame` hits. Thin mode no longer prepares,
installs, or persists the old `quotelang-dom-install` thunk; the rebuilt browser
runtime snapshot is 118M with the thin-DOM CPS thunk included, still far below
the previous hundreds-of-MB snapshot. The old crash hunt below is historical
context, not the current blocker.

---

## 1. Where things stand

The thin batched-boundary DOM (`docs/DOM-BATCHED-BOUNDARY-DESIGN.md`) now gets the
YouTube watch page through script execution, Polymer/custom-elements setup, MSE
source-buffer appends, and video decode/display. This is still the thin-DOM path:
events, media/MSE, custom elements, URL/search params, observers, platform
globals, and document/element constructors live in `ThinDomRuntime.fs`. The old
9k-line `BrowserDomRuntime.fs` still exists for the non-thin path only.

The zero-copy media path is preserved. `SourceBuffer.appendBuffer` converts the
JS value with `byteChain`; when the value carries an `arrayBufferHostChain`,
subarray/slice retain or slice that immutable host chain and hand it to
`HostDom.mediaMseAppend`. The builder/copy fallback only applies to JS-created
byte arrays without a host chain.

Snapshot facts from the latest cold run:

- `.cache/js-runtime-blv4.snap`: 118M
- `[snapshot] wrote QuoteLang runtime extension (13 thunks, 122897393 bytes) ...`
- Includes `quotelang-thin-dom-install`; excludes `quotelang-dom-install`.
- Line counts: `ThinDomRuntime.fs` 4123 lines; `BrowserDomRuntime.fs` 9808 lines.

Warm snapshot timing after including thin DOM:

- `[snapshot] restored QuoteLang runtime extension thunks=13`
- `[init] heap+jit=722ms builtins=0ms ic=9ms prelude=0ms total=731ms`
- `[browse-timing] applyInlineScripts.installModernDomCore=1191ms`
- `[browse-timing] applyInlineScripts.done=7623ms`
- `[browse-timing] browse.waitVideoFrame=15119ms`
- No warm `quotelang-thin-dom-install` compile log.

Deterministic HTTP trace replay is now available for CPU/idle timing without
network/cache policy noise:

- Record: `BROWSER_HTTP_TRACE_MODE=record BROWSER_HTTP_TRACE_DIR=.tmp/http-trace-yt-thin`
- Replay: `BROWSER_HTTP_TRACE_MODE=replay BROWSER_HTTP_TRACE_DIR=.tmp/http-trace-yt-thin`
- The trace records exact served response bytes. `googlevideo.com/videoplayback`
  is keyed by media request occurrence rather than SABR body bytes, because the
  body carries volatile client state. Duplicate GET resources can replay
  occurrence #1 if a later identical occurrence was not recorded.
- Latest replay trace: 25 responses / 18M, no `HTTP trace miss`, frame hit.
  `loadUrlIntoState.fetchBytes=224ms`, `installModernDomCore=1336ms`,
  `applyInlineScripts.done=7561ms`, `navigate.done=8288ms`,
  `browse.waitVideoFrame=8293ms`.

Verified command:

```sh
env JS_THIN_DOM=1 VID_TRACE_DECODE=1 JS_TRACE_MEDIA=1 BROWSER_TRACE_BROWSE_TIMING=1 \
  BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=25 \
  timeout 260 systemd-run --user --scope -p MemoryMax=24G \
  dotnet run --project app/App.fsproj --no-build -- \
  --browse "https://www.youtube.com/watch?v=dQw4w9WgXcQ" \
  --wait-video-frame 10000 --wait 0 --out .tmp/yt-thin-snapinc-warm-render
```

Observed in the warm run:

- `[media] mse-append mse=2 chain=5950 bytes=700 total=700`
- `[media] mse-append mse=2 chain=6055 bytes=43248 total=43948`
- `[media] mse-append mse=2 chain=6058 bytes=42613 total=86561`
- `[vid-decode] frame node=815 slot=0 size=256x144 pts=0 frames=1`, then more frames
- `[browse-video-wait] hit elapsed=2ms timeout=10000ms`
- `Wrote .tmp/yt-thin-snapinc-warm-render/browse-initial.png`

Important: include `--browse`. Passing the URL as argv[0] starts the headful path;
that path ignores `--wait-video-frame`, which made earlier timeout logs look like
the frame wait was failing even after decode was already working.

Task ladder: P1/P2 done. P3 YT playback is headless-verified. P4's thin-mode
goal is done: the legacy QuoteLang DOM is not part of thin startup or the thin
snapshot. Remaining cleanup is optional/non-thin-path work: delete or quarantine
`BrowserDomRuntime.fs` after deciding whether the legacy mode still needs to
exist. P5 (delete HostDom markers + flag) follows that compatibility decision.

## 2. Test/run commands

- Build: `dotnet build app/App.fsproj`
- Suite: `dotnet run --project app/App.fsproj -- --test`
  Expected: 135/135, 48/49, 11/12, 44/44, 381/383 — the 4 failures are
  PRE-EXISTING (toStringTag surface, FileReader readAsArrayBuffer fixture, two
  IC-counter expectation tests). `JIT snapshot reload relocates occupied exec
  base` fails with ENOSPC if /tmp (1GB tmpfs) is full — clean dumps out of /tmp.
- Repro/verification: use the `--browse` command from §1. Do not omit `--browse`
  when checking `--wait-video-frame`; otherwise the wait flag is ignored.
  ALWAYS background + time/memory limits (CLAUDE.md rule — runs have OOM-killed the VM).
- Historical crash-hunt scripts were `/tmp/crash-hunt*.sh` (v9 = ring recorder;
  v12 = gdb babysitter). They live in /tmp and die with the VM; recreate only if
  investigating a new crash, not for the verified thin-DOM playback path.
- Snapshot: `.cache/js-runtime-blv4.snap`, auto-invalidated by content hash over
  `js/Runtime/Builtins.fs` + `compiler/` (incl. LowCodeGen.fs, RuntimeContextLayout
  via IR). Any edit there ⇒ next run cold-compiles (~8 min in --test) and re-saves.
  The latest thin browser extension cold compile logged
  `quotelang-thin-dom-install` at ~41s and saved a 118M snapshot. Warm runs
  restore that thunk from the runtime extension instead of compiling it.
  `js/Compile/BaselineV4.fs` is NOT hashed (per-script runtime compiler).

## 3. Historical crash notes

The notes below describe the earlier nondeterministic crash hunt. The current
thin-DOM YouTube path no longer appears blocked there; the verified failure mode
after the DOM fixes was the MSE stream open parking inside FFmpeg probing.

### 2026-06-10 Codex thin-standalone update
- Removed the old DOM thunk from thin startup/snapshot persistence. In
  `JS_THIN_DOM=1`, `BrowserDomBridge` filters out `quotelang-dom-install`, runs
  the event loop/core/browser thunks, then installs `ThinDomRuntime` as the DOM
  surface.
- Added `quotelang-thin-dom-install` to the thin runtime-extension thunk set and
  registered thin DOM primitive builtins before thunk preparation, so thin DOM is
  CPS-compiled once into the snapshot and restored on warm startup.
- Moved the remaining YouTube-required browser surface into the thin runtime:
  event classes/dispatch, media/MSE, custom elements, URL/search params,
  observers, `getComputedStyle`, `NodeFilter`, document constructors, and common
  platform globals (`navigator`, `location`, storage, crypto, trustedTypes,
  matchMedia, etc.).
- Preserved host-chain media buffers: `byteChain` retains/slices
  `arrayBufferHostChain` for subarray/slice and `appendBuffer`, so MSE receives
  the same immutable host buffer chain produced by fetch/scatter-gather. Only
  JS-only fallback data is copied into a builder chain.
- Adjusted runtime-extension snapshot saving so a loaded snapshot with stale or
  missing thunks is replaced by the requested thunk set; this is what let thin
  mode both drop the old 9k DOM thunk and include the thin DOM thunk correctly.
- Verification:
  `dotnet build app/App.fsproj --no-restore` passes.
  The headless YouTube command above hits `--wait-video-frame`; warm end-to-end
  browse start to video frame is 15119ms in the latest run.
  MSE appends arrived as host chains and the decoder produced metadata plus
  decoded frames.
- Residual nonfatal page errors remain in YouTube webcomponents/kevlar chunks:
  `TypeError: Cannot read properties of undefined` around `.prototype` access.
  They did not block MSE append, decode, or the frame wait.

### 2026-06-10 Codex continuation update
- Added thin `ShadowRoot`/`DocumentFragment` wrappers and shadow-root traversal
  so Polymer's shadow-root probes and selectors see the expected wrapper
  identities.
- Added thin `Element.matches` plus `matchesSelector`/vendor aliases. This fixed
  the YouTube/Polymer path where `Faw = Element.prototype.matches || ...` became
  undefined and later threw on `.call`.
- Fixed the decoder/MSE blocker in `decoder/vid-decoder/main.zig`: bounded stream
  probing with an FFmpeg interrupt callback and mapped the same 128 MiB size as
  the browser-side MSE data buffer. Before this, MSE appended bytes but
  `open-stream` could park without returning metadata/wait/error.
- Rebuilt the static `decoder/vid-decoder/vid-decoder` with `./build.sh`.
- Verification:
  `dotnet build app/App.fsproj --no-restore` passes.
  `dotnet run --project app/App.fsproj --no-build -- --dom-fixture-test` remains
  at the known baseline: 12/13 passed; only pre-existing
  `FileReader readAsArrayBuffer` fails. Thin DOM fixtures pass.
  Correct headless YouTube `--browse` command hits `--wait-video-frame` and
  writes a screenshot containing the decoded video frame.

### 2026-06-10 continuation update
- A B4 stack-depth guard caught the current failure inside
  `JS_b4_compileCallNoThisFromStackWord`: the outer one-arg call had only one
  live value. The surviving value was the already-concatenated error-message
  argument, so the missing slot is the callee for the outer call.
- The failing body was identified as `ft=18834`, an iterator helper:
  `if (Symbol.iterator && d[Symbol.iterator]) return A.call(d); if (typeof d.length == "number") return { next: n0V(d) }; throw Error("c`" + String(d));`
  The failing byte stream is the final `Error("c`" + String(d))` path:
  `GlobalBindingReadIC(Error)`, literal push, `GlobalBindingReadIC(String)`,
  `LoadLocal d`, inner `CallNoThis(String,1)`, `Add`, outer
  `CallNoThis(Error,1)`, `Throw`.
- Added an improved local GDB catcher (`.tmp/gdb-catch.py`) that decodes B4
  threaded streams and, when the process is live, resolves name-symbol operands.
- Added an env-gated B4 effect checker in `js/Compile/BaselineV4.fs`:
  `JS_B4_EFFECT_CHECK=1`. It checks selected word stack deltas
  (global read `+1`, add `-1`, call net deltas). It is default-off; the extra
  scratch slot is reserved only when the flag is enabled.
- Reduced probes for the exact helper shape were added under `.tmp/`:
  `ft18834_iterator_error_probe.js`,
  `ft18834_iterator_error_custom_to_string_probe.js`, and
  `ft18834_iterator_error_stress_probe.js`. All pass with
  `JS_B4_STACK_CHECK=1`, including with `JS_B4_EFFECT_CHECK=1`; the page-level
  state/corruption is still required to trigger the bug.
- Verification from this continuation:
  `dotnet build app/App.fsproj` succeeds; the three reduced probes pass.
  Three bounded YT hunts with the effect checker and another bounded normal
  hunt with the improved GDB decoder did not reproduce after the earlier
  `ft18834` crash.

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

1. Run the broader suite when convenient:
   `dotnet run --project app/App.fsproj -- --test`. Expect the known baseline
   failures listed in §2 unless they have been fixed separately.
2. Do several bounded YouTube runs with the §1 command to catch any remaining
   timing-sensitive startup issues. The single verified run already hit MSE,
   metadata, decoded frames, and `--wait-video-frame`.
3. Decide whether non-thin/legacy mode still needs to exist. If not, delete or
   quarantine `BrowserDomRuntime.fs` and the non-thin install path. If yes, keep
   it explicitly as compatibility code and leave thin mode filtering in place.
4. Clean up temporary diagnostics and compatibility markers once the compatibility
   decision is made: thin DOM flag plumbing, HostDom transitional markers, and
   any stale crash-hunt scripts/docs that no longer describe active work.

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

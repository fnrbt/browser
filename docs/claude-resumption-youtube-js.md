# Claude resumption: YouTube JS/runtime/browser path

Date: 2026-05-29
Current commit before this document: `32efbf8 Tighten await OSR and browser runtime progress`
Repository: `/home/dave/Dev/browser/browser`

## Objective

Restore YouTube video frames from navigation with acceptable latency. This requires correctness and performance across:

- JS runtime validation and async/await OSR/tier-up behavior.
- Robust hot snapshot/base heap startup.
- Browser DOM/media/WebAnimations behavior sufficient for YouTube watch-page app/player bootstrap.
- Actual decoded/rendered video frames, not just DOM/player bootstrap.

This objective is not complete. Current state has made meaningful JS/runtime and browser bootstrap progress, but YouTube is still not verified to decoded frames.

## Current commit and working tree expectations

The source/runtime changes up to this handoff were committed as:

```text
32efbf8 Tighten await OSR and browser runtime progress
```

That commit includes the tracked source/doc changes only. At the time of commit, these untracked generated/cache artifacts were intentionally not committed:

```text
.tmp/bench-generated/b4_standard_js.js
0
scripts/__pycache__/bench_b4_standard_js.cpython-313.pyc
```

The file named `0` appeared to be binary snapshot-like data and should not be added blindly.

This resumption document is being written after that commit, by user request. If it matters to your workflow, check `git status --short` and decide whether to commit this document separately.

## Most recent validated JS/runtime state

Full JS runtime validation passed after the latest await OSR change:

```text
Results: 300/300 passed, 0 failed
```

Focused validation also passed for the newly added resolved-await OSR regression:

```bash
dotnet build app/App.fsproj >/tmp/build-await-osr.log && \
  timeout 120s dotnet app/bin/Debug/net10.0/App.dll --await-deferred-body-test
```

Full suite command that passed:

```bash
timeout 300s dotnet app/bin/Debug/net10.0/App.dll --jsruntime-test
```

Observed hot snapshot behavior during that full suite:

```text
[snapshot] loaded /home/dave/Dev/browser/browser/.cache/js-runtime-blv4.snap
[snapshot] patched 65 process-local external call targets
[snapshot] relocated 11557 embedded JIT addresses
[init] heap+jit roughly 270-450ms, builtins=0ms, ic=0ms/1ms, prelude=0ms
[snapshot] restored QuoteLang runtime extension thunks=12
```

This means fixed-address JIT reload flakiness was not observed in that full run. Do not infer that cold startup is solved; stale/missing snapshot cold compile remains much slower.

## Await OSR / tier-up status

The intended model is:

- Run B4/baseline quickly through outer async layers.
- At `await`, first check the promise state.
- If the awaited value is already fulfilled, continue in B4.
- If rejected, throw through the normal semantic path.
- Only if pending/unresolved, install the await-resume continuation and suspend/OSR.
- Eventually, descriptor/materialization should happen at the actual pending-await boundary using canonical JSIR/frame slots shared by B4 and CPS.

What is currently implemented and validated:

- `js/Compile/BaselineV4.fs` no longer installs an await-resume continuation before checking promise state.
- Resolved awaits now stay on the B4 state-check path and continue without calling `Promise.__setContinuationAny`.
- Pending awaits still build/install the await-resume closure.
- `app/src/Sim/JsRuntimeTests.fs` has regression `testBaselineAwaitOsrOnlySuspendsPendingAwait`.
- That regression verifies `await Promise.resolve(5)` returns the right value and records zero `Promise.__setContinuationAny` installs.

Important remaining gap:

- Descriptor materialization still happens earlier than the final design wants in parts of the pipeline.
- The final design should materialize/snapshot only when a real pending await is hit at runtime.
- Avoid new expression-context case explosions. The direction is canonical JSIR/frame-origin/de-Bruijn-ish slots shared by B4 and CPS, not matching on lots of AST/context variants.

Relevant files:

```text
js/Compile/BaselineV4.fs
js/Compile/BaselineOsr.fs
js/Compile/Compile.fs
js/Compile/JsIR.fs
js/Compile/JsIRFrameState.fs
app/src/Sim/JsRuntimeTests.fs
```

Useful existing scaffold to inspect later:

```text
js/Runtime/BuiltinRegistry.fs
```

Look for OSR snapshot/enter related builtins such as `baseline_osr_snapshot*` and `baseline_osr_enter_snapshot`. Some are scaffold/placeholder and not fully wired.

## Tracker status

The active tracker is:

```text
docs/js-runtime-issue-tracker.md
```

It now records:

- Full JS runtime suite after pending-only await continuation install: `300/300`.
- Baseline awaits check promise state before installing continuation.
- Remaining gap: runtime materialization/snapshot at pending-await boundary.
- YouTube frames still not restored.
- Current YouTube latency blocker still page execution/app scheduler/hydration, not confirmed media decode.

Keep this tracker current when fixing gaps or validating milestones.

## Most recent YouTube probe

The latest controlled YouTube probe was run without heavy per-op perf counters, to avoid observer overhead:

```bash
timeout 220s env \
  JS_BROWSER_PRE_SCRIPT_FILE=/tmp/yt-pre-dump-range-next.js \
  JS_BROWSER_PRINT_PROBES=1 \
  JS_BROWSER_TRACE_YT_APP_CREATE=1 \
  JS_BASELINE_EXEC_TIMEOUT_MS=120000 \
  BROWSER_TRACE_BROWSE_TIMING=1 \
  dotnet app/bin/Debug/net10.0/App.dll \
    --browse 'https://www.youtube.com/watch?v=dQw4w9WgXcQ' \
    --out /tmp/yt-nav-probe-await-pending-only-wait10s \
    --wait 10000
```

The user interrupted while waiting through the post-navigation phase. The command may or may not still be running depending on timeout timing; check before starting another long probe.

Observed milestones from that run:

```text
loadUrlIntoState.fetchBytes=888ms
loadContent.fetchScripts=277ms
applyInlineScripts.newWorld=1008ms
installModernDomCore=1130ms
installFetchXhr=1144ms
installWebSocket=1146ms
installWebRtc=1150ms
scriptHandles=1153ms
```

Hot snapshot/browser setup was good:

```text
[snapshot] loaded .cache/js-runtime-blv4.snap
[init] heap+jit=431ms builtins=0ms ic=15ms prelude=0ms total=446ms
[snapshot] restored QuoteLang runtime extension thunks=12
```

Player/base.js milestone:

```text
script#24 player base.js len=2478765
compile=4653ms exec=611ms total=5265ms
lazyCompiles=250 lazyCompile=60ms
```

Player bootstrap script milestone:

```text
script#26 len=1145
exec=5542ms total=5543ms
lazyCompiles=1068 lazyCompile=413ms
```

During script#26, YouTube queried media capabilities and MediaSource support. This shows we are getting into player capability detection:

```text
mediaCapabilities.decodingInfo request type=media-source video=video/mp4; codecs="av01.0.12M.08"
MediaSource.isTypeSupported video/mp4; codecs="avc1.42001E" => true
MediaSource.isTypeSupported audio/mp4; codecs="mp4a.40.2" => true
MediaSource.isTypeSupported video/webm; codecs="vp9" => true
```

It also dynamically fetched player side modules:

```text
offline.js
remote.js
miniplayer.js
```

Kevlar app bundle milestone:

```text
script#37 kevlar len=9760904
compile=3835ms exec=41746ms total=45581ms
lazyCompiles=1368 lazyCompile=4347ms
shapes +177393
transitions +38610
```

After script#37, custom element classes were registered:

```text
[yt-pre-define3] ytd-page-manager ctor=classExprTmp1
[yt-pre-define3] ytd-watch-flexy ctor=classExprTmp1
[yt-pre-define3] ytd-app ctor=classExprTmp1
```

After lifecycle, summary:

```text
[js-metrics] summary classicScripts=51 modules=0 chars=13822866
setup=1155ms
compile=9328ms
exec=48857ms
lazyCompiles=2862 lazyCompile=5006ms
scriptTotal=58208ms
totalApply=64294ms
[browse-timing] applyInlineScripts.done=64305ms
[browse-timing] navigate.done=66315ms
[browse-timing] updateContent.layout roughly 4.9s
[browse-timing] browse.performNavigate=71307ms
```

Probe state after script#37 and after lifecycle:

```text
ytInitialData exists after lifecycle.
yt.player.Application.create exists after script#37.
ytd-app class registered.
ytd-page-manager class registered.
ytd-watch-flexy class registered.
video element exists.
```

But not enough for playback:

```text
ytApp.result=undefined
player API undefined
no confirmed Application.create completion
no confirmed ytd-app/watch-flexy/page-manager instantiated in DOM
no media segment fetches observed
no SourceBuffer.appendBuffer observed
no decoded/rendered frames observed
```

Interpretation:

- We are past basic JS load and player capability probing.
- We are not yet in actual MSE media segment/decode/frame playback.
- The current long pole is YouTube app execution/scheduler/custom-element hydration, especially script#37 and post-navigation timers/jobs.
- Media bridge may still have future bugs, but current evidence does not show it as the immediate blocker because playback has not progressed to segment append/decode.

## Chrome comparison / performance interpretation

Do not focus on base heap startup first unless new evidence contradicts this. In current hot runs:

- Snapshot startup is hundreds of ms.
- Browser JS world setup is about 1.1s.
- `applyInlineScripts` is about 64s.
- Kevlar script#37 is about 45.6s, mostly execution.
- Layout/paint is also slow, about 4.5-5s, but not the main 45s blocker.

Chrome is fast because V8/Blink have mature tiering, hidden classes, ICs, optimized DOM/WebComponents, code caching, and native lifecycle/layout. There is no fundamental reason pure JS property/class/prototype work should be minutes. If it is slow here, our fast paths are incomplete or not being hit.

Likely pure-JS/runtime causes to investigate:

- Named get/set IC coverage too narrow.
- Prototype-chain reads falling back to generic lookup.
- Shape transition path too expensive.
- `Object.defineProperty` / class / constructor / prototype setup routed through slow descriptor machinery.
- Closure/Polymer inheritance setup missing a fast path.
- Hot scheduler callbacks staying in B4 without enough tier-up/OSR/optimized path.

Counters worth adding around script#37 and post-navigation callbacks:

```text
named get IC hit/miss
named set IC hit/miss
method read IC hit/miss
prototype-chain lookup count and depth
shape transition count and elapsed time
defineProperty/defineProperties count and elapsed time
constructor/class/prototype helper count
slow builtin/property helper count
timer/scheduler callback id/name/duration
DOM mutation message count
DOM query delegate count
custom-element reaction count
layout invalidation count
```

Do not add huge permanent logging. Prefer env-gated counters/summaries that can be enabled only for YouTube probes.

## DOM boundary / batching hypothesis

The useful mental model is:

```text
DOM mutations -> ring/message queue into host DOM
DOM queries -> delegate/callout to host, returning handles/primitives
```

Potential batching wins:

- Batch DOM mutations per script/microtask/timer turn.
- Coalesce repeated `setAttribute`, style writes, class changes, append/remove/append cycles.
- Drain custom-element lifecycle reactions in batches instead of recursive per-mutation crossings.
- Add small query bundles/caches for predictable property groups such as node relationships and attributes.

Constraint:

- JS can observe DOM state immediately after a mutation, so queries either need pending mutations flushed, answered from an overlay, or more DOM state mirrored in JIT-owned shadow structures.

Current suspicion:

- DOM batching may help, especially in Polymer/custom-elements hydration.
- However, current metrics show massive pure JS shape/property/class churn too, so do not assume DOM boundary is the only blocker.

## Browser/media regression status

Already tracked as added/passing in `docs/js-runtime-issue-tracker.md`:

- Host-buffer-chain fetch decode regression for `Response.arrayBuffer()`, `Uint8Array` views, and `ReadableStream` chunks.
- Fetch-completion ordering regressions.
- Timer-loop and timer-callback microtask ordering regressions.
- Headless wait regression/API.
- `insertBefore(node, null)` video-node append regression.
- DOM Range/Selection regressions for YouTube patterns.

Still not verified:

- Actual YouTube decoded/rendered frames.
- Full media bridge through MSE segment fetch, `SourceBuffer.appendBuffer`, decoder, and rendered frame.
- Host handle lifetime/refcount behavior under browser e2e load.
- WebAnimations behavior model/timer hooks/style application/finished promises for YouTube patterns.

## Dynamic code / source compilation status

Current known gaps:

- `eval` binding exists as inert enough for YouTube to move past `missingGlobalName=eval`.
- Dynamic `Function` remains intentionally inert.
- Dynamic import wrapper resolves on JIT side, but real module loading still needs host IPC/primitive-buffer plumbing.
- Runtime-created JS snippets/source compilation hits remain to audit/burn down.
- Generated inventory had zero managed heap/value/object/re-entry violations, but runtime JS source compilation hits and primitive callback registrations remain.

Do not claim dynamic code is complete.

## Recommended next work sequence

### 1. Do not re-run full validation immediately

Recent full JS runtime validation already passed `300/300`. Re-run only after a source change that can plausibly affect runtime semantics or if you need fresh proof for a commit.

### 2. Identify the current post-navigation scheduler blocker

Add env-gated instrumentation for timer/scheduler callbacks and possibly named property/helper counters. The goal is to answer:

- Which callback/job consumes the post-navigation minutes?
- Is it one huge callback, repeated timers, or a starvation/settle bug?
- Is the app hydration queue advancing or stuck?
- Are custom-element reactions firing?
- Does `yt.player.Application.create` get called? If yes, does it return or throw?

Good probes to preserve:

- `ytApp.result`
- player API state
- `ytd-app`, `ytd-watch-flexy`, `ytd-page-manager` instances
- `Application.create/createAlternate` call/return/throw
- media segment fetches
- MSE `addSourceBuffer` and `appendBuffer`
- decoder frame counters

### 3. If counters point at pure JS property/prototype slow path

Fix the top fast-path miss with a focused regression first. Do not add broad speculative optimizations without a counter.

Likely high-value targets:

- Polymorphic prototype-chain read IC.
- Named set IC for constructor/class/prototype initialization.
- Shape transition cache for repeated Closure object layout patterns.
- Faster data descriptor definition for common `Object.defineProperty` cases.
- Avoid repeated generic property descriptor allocation on hot reads/writes.

### 4. If counters point at DOM/custom-element boundary

Add or improve batching with regression coverage before returning to YouTube. Focus on correctness-preserving batching at turn boundaries:

- Script end.
- Microtask checkpoint.
- Timer callback end.
- Await/yield boundary.
- Layout/paint request.

Be careful with immediate reads after writes. Either flush before query or answer from a pending-mutation overlay.

### 5. If app/player creation begins and reaches media

Switch attention to media bridge only after evidence shows playback reaches media segment/MSE/decode. At that point instrument:

- Network response body path.
- `Response.arrayBuffer()` and stream consumption.
- `MediaSource.addSourceBuffer`.
- `SourceBuffer.appendBuffer` payload representation.
- Decoder submission and frame-ready/render path.

Keep the earlier zero-copy/lazy-assembly design in mind:

- Host immutable buffer chains should remain zero-copy as long as possible.
- ArrayBuffer may need a segmented/lazy-materialized internal representation.
- Assemble/swap to flat bytes only when forced, such as mutation or APIs requiring contiguous storage.

## Commands to use carefully

Controlled YouTube probe, no heavy op counters:

```bash
timeout 220s env \
  JS_BROWSER_PRE_SCRIPT_FILE=/tmp/yt-pre-dump-range-next.js \
  JS_BROWSER_PRINT_PROBES=1 \
  JS_BROWSER_TRACE_YT_APP_CREATE=1 \
  JS_BASELINE_EXEC_TIMEOUT_MS=120000 \
  BROWSER_TRACE_BROWSE_TIMING=1 \
  dotnet app/bin/Debug/net10.0/App.dll \
    --browse 'https://www.youtube.com/watch?v=dQw4w9WgXcQ' \
    --out /tmp/yt-nav-probe-await-pending-only-wait10s \
    --wait 10000
```

Full JS runtime validation, only when needed:

```bash
timeout 300s dotnet app/bin/Debug/net10.0/App.dll --jsruntime-test
```

Focused await OSR validation:

```bash
timeout 120s dotnet app/bin/Debug/net10.0/App.dll --await-deferred-body-test
```

## Communication notes from the user

The user has been explicit about architectural constraints:

- Avoid magic names and pattern matching on ad hoc context names.
- Avoid OSR expression-context case explosion.
- Prefer canonical JSIR/frame slot assignment shared between B4 and CPS.
- B4 must stay fast and peel outer async layers before unresolved awaits.
- Only bail to CPS/optimizing when an actual unresolved await is hit.
- Add regression coverage for lacking areas before returning to YouTube.
- For host buffer chains, if JS heap ownership is required, use a real JS heap finalizer/cleaner-style non-resurrecting releaser; do not confuse this with CLR finalizers.
- Keep zero-copy paths in mind from NIC/network response through video decode.

Do not overclaim progress. In particular:

- OSR is improved, not fully final.
- Snapshot hot path is good, but cold stale/missing snapshot is still slow.
- YouTube app classes register, but video frames are not restored.
- Media bridge has regressions, but full MSE/decode path is not proven.

## Current best diagnosis

The immediate blocker is not fixed-address snapshot reload and probably not media decode yet. The current evidence points to slow or stuck YouTube app/scheduler/custom-element hydration after large Kevlar execution:

- Kevlar `script#37` executes in about 45.6s, with 41.7s execution.
- After lifecycle, `ytInitialData` and `yt.player.Application.create` exist.
- Registered classes exist for `ytd-app`, `ytd-watch-flexy`, and `ytd-page-manager`.
- App/player result is still undefined.
- No media segment/decode/frame evidence exists.

Next best move: instrument scheduler/timer/custom-element/app creation enough to find the callback or lifecycle edge that prevents reaching player creation quickly, then fix the measured top cause with regression coverage.

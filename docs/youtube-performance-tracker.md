# YouTube Performance Tracker

Date started: 2026-06-05

Objective:
- Reduce real YouTube watch-page latency to an acceptable snapshot-load-to-first-visible-frame time.
- Preserve generic browser/runtime behavior; no YouTube-specific shortcuts.
- Commit each verified source fix separately.

## Current Baseline

Warm YouTube run at commit `c6dd474` plus current untracked notes, before the active dyn-map skip edit:

- Command shape:
  - `BROWSER_TRACE_BROWSE_TIMING=1`
  - `JS_BASELINE_EXEC_TIMEOUT_MS=120000`
  - `--browse https://www.youtube.com/watch?v=dQw4w9WgXcQ`
  - `--wait 10000`
- Result:
  - `/usr/bin/time`: `elapsed=72.10 user=70.57 sys=2.81 maxrss=2231288`
  - screenshot: `.tmp/current/youtube-warm-current/browse-initial.png`
  - screenshot shows decoded video frame.
  - `setup=1358ms`
  - `scriptTotal=45479ms`
  - `totalApply=55821ms`
  - `navigate.done=57661ms`
  - `browse.wait=67677ms`
  - `browse.renderFrameInitial=71654ms`
  - `renderFrame.contentReady=3696ms`
  - `renderFrame.renderSingleOnly=212ms`
  - `renderFrame.writePngOnly=62ms`

Hot scripts:
- Player `base.js`, script #23:
  - `compile=4195ms exec=655ms total=4850ms`
- Kevlar, script #36:
  - `compile=3895ms exec=31671ms total=35567ms`
  - shapes `+14467`
  - transitions `+7652`

## Active Experiments

No source experiment is currently active. Next candidate should start from the backlog below and get its own before/after row before editing.

## Investigated, Kept As Fixes

### F1. Skip no-map dyn-map helper calls on named property paths

Status: validated, ready to commit.

Files touched:
- `js/Runtime/Builtins.fs`

Hypothesis:
- `objGetShapeChain` must check own dynamic-map properties before prototype traversal so dynamic own props shadow prototype props.
- But when a tag-2 object has no dyn map, calling `objDynMapGet` is avoidable overhead.
- Current perf counters show a large no-map component:
  - script #36 `dynGet calls=579466`
  - `withMap=351170`
  - `noMap=228296`

Change:
- On own shape miss, inspect the typed `JsObjectHeader` dyn-map slot for heap-tag-2 objects.
- If the dyn-map ref is zero or non-heap, skip `objDynMapGet` and continue to prototype traversal.
- Preserve old helper path for tag 5 until its exact slot layout is verified.
- On named writes, inspect the same dyn-map slot before doing the cross-tier `objDynMapGet` duplicate check.
- If the object has no dyn map, write directly to the named shape path.

Correctness smoke:
- Scratch file: `.tmp/current/dynmap-proto-smoke.js`
- Result:
  - `1,7,3,1,2,7,11,true,false`
- Meaning:
  - shape-only object still reads inherited `x/y`,
  - own shape property `z` still works,
  - dynamic own `x` still shadows prototype `x`,
  - dynamic `other` still works,
  - inherited `y` is not reported as own.

Warm YouTube comparison with builtin counters, `--wait 0`:
- Before:
  - `/usr/bin/time`: `elapsed=65.08 user=73.20 sys=2.80 maxrss=2199620`
  - `scriptTotal=47792ms`
  - `totalApply=58139ms`
  - `browse.performNavigate=60743ms`
  - script #36 `dynGet calls=579466 withMap=351170 noMap=228296 hits=91608 probes=477874`
- After:
  - `/usr/bin/time`: `elapsed=62.40 user=71.50 sys=2.80 maxrss=2153468`
  - `scriptTotal=46680ms`
  - `totalApply=55925ms`
  - `browse.performNavigate=58108ms`
  - script #36 `dynGet calls=539788 withMap=351170 noMap=188618 hits=91608 probes=478181`
- Read:
  - no-map dyn-get calls dropped by `39678`.
  - `totalApply` improved by about `2214ms`.
  - `browse.performNavigate` improved by about `2635ms`.

Warm YouTube comparison without builtin counters, `--wait 10000`:
- Before:
  - `/usr/bin/time`: `elapsed=72.10 user=70.57 sys=2.81 maxrss=2231288`
  - `scriptTotal=45479ms`
  - `totalApply=55821ms`
  - `navigate.done=57661ms`
  - `browse.renderFrameInitial=71654ms`
- After:
  - `/usr/bin/time`: `elapsed=72.22 user=71.44 sys=3.20 maxrss=2212708`
  - screenshot: `.tmp/current/youtube-dynskip2-warm/browse-initial.png`
  - screenshot shows a decoded video frame.
  - `scriptTotal=45984ms`
  - `totalApply=55257ms`
  - `navigate.done=57816ms`
  - `browse.renderFrameInitial=71794ms`
- Read:
  - `totalApply` improved by about `564ms`.
  - End-to-end screenshot timing is effectively neutral because the command includes a fixed `--wait 10000` and render/layout noise.

Full validation:
- `dotnet build app/App.fsproj` passed.
- Focused dyn-map/prototype smoke passed.
- Full JS runtime suite: `376/376 passed, 0 failed`.

## Hypotheses Investigated And Discarded

### D1. The `setup=125s` class timing is a YouTube setup regression

Status: discarded.

Experiment:
- Added scratch page `.tmp/current/setup-probe.html` with one tiny inline script.
- Ran cold and warm with `BROWSER_TRACE_BROWSE_TIMING=1`, `--wait 0`.

Cold result after `.cache` deletion:
- `/usr/bin/time`: `elapsed=153.23 user=192.83 sys=12.22 maxrss=8238484`
- `applyInlineScripts.setup=151808ms`
- many snapshot writes, ending with a ~383 MB runtime snapshot.

Warm result on same page:
- `/usr/bin/time`: `elapsed=2.61 user=1.97 sys=0.85 maxrss=1190008`
- snapshot loaded.
- `[init] heap+jit=638ms builtins=0ms ic=15ms prelude=0ms total=653ms`
- `applyInlineScripts.setup=1290ms`

Conclusion:
- The scary setup number was cold snapshot/runtime-extension generation after cache deletion.
- Warm YouTube setup is about 1.3s, so setup is not the next source-level lever.

## Investigated, Kept As Baseline Knowledge

### K1. Playback correctness is currently present

Evidence:
- Warm YouTube screenshot `.tmp/current/youtube-warm-current/browse-initial.png` shows a decoded video frame.

Consequence:
- Current work should optimize latency without regressing decoded-frame playback.

### K2. Current warm bottleneck is JS execution, especially Kevlar

Evidence:
- Warm baseline:
  - `scriptTotal=45479ms`
  - Kevlar script #36 total `35567ms`, exec `31671ms`
- Builtin perf run:
  - `/usr/bin/time`: `elapsed=65.08 user=73.20 sys=2.80 maxrss=2199620`
  - `scriptTotal=47792ms`
  - `totalApply=58139ms`
  - `browse.performNavigate=60743ms`
  - script #36 `ops: get=133236 set=83725 flags=48107 icSlow=87520`

Consequence:
- Prefer small, measurable runtime/property/call-path improvements over DOM setup work.

## Candidate Backlog

### B1. Stop headless `--wait` once first decoded frame is available

Status: candidate, not started.

Rationale:
- Current headless baseline includes fixed `--wait 10000`.
- The screenshot has a decoded frame after that wait, but we have not measured when the first frame became available.
- A generic early-exit condition could improve iteration-loop latency without changing page semantics.

Risks:
- `--wait` currently means fixed sleep plus settle ticks; changing default semantics could surprise tests or debugging workflows.
- Safer shape may be an opt-in flag/env var first.

### B2. Direct/fast JS call path for narrow plain B4 function calls

Status: candidate, not started this session.

Rationale:
- Previous handoff points at call overhead as a likely larger lever.

Constraints:
- Keep ordinary closure object semantics.
- Root eval stack before entering callee.
- Refresh runtime registers after return.
- Verify with GC/rooting smokes before YouTube.

### B3. Leaf helper profiling

Status: candidate, not started this session.

Possible targets from previous and current counters:
- `obj_get_by_name`
- `objDynMapGet`
- `obj_get_prop_flags`
- `B_arr_get_index`
- `B_to_string`
- `B_js_add_slow`
- `B_has_own_property_lookup`

Risk:
- Previous branchy micro-fast-paths reportedly regressed full YouTube timing, so each candidate needs a warm watch-page comparison.

## Validation Rules

For each source fix:
- Build must pass.
- Run a focused correctness smoke covering the changed semantics.
- Run a warm YouTube comparison.
- Confirm decoded frame still appears when the change is intended to affect playback path.
- Commit only the validated fix and relevant tracker update.

# YouTube Performance Tracker

Started: 2026-06-05
Last updated: 2026-06-05

Objective:
- Reduce real YouTube watch-page latency from snapshot load to first decoded visible video frame.
- Keep changes generic browser/runtime fixes. No YouTube-specific shortcuts.
- Commit each verified source fix separately.
- Track failed experiments with enough detail that we do not repeat them.

## Measurement Protocol

Primary page:
- `https://www.youtube.com/watch?v=dQw4w9WgXcQ`

Useful command shape:
- `BROWSER_TRACE_BROWSE_TIMING=1`
- `JS_BASELINE_EXEC_TIMEOUT_MS=120000`
- `--browse https://www.youtube.com/watch?v=dQw4w9WgXcQ`

Timing fields to compare:
- `applyInlineScripts.newWorld`
- `scriptTotal`
- `totalApply`
- `browse.performNavigate` / `navigate.done`
- `browse.wait`
- `browse.renderFrameInitial`

Correctness proof needed:
- A screenshot alone is not enough unless it is known to be decoded video, not poster/player UI.
- Prefer a trace that proves media bytes were appended and a decoder frame was produced.
- Current useful media trace flags:
  - `JS_TRACE_MEDIA=1`
  - `JS_BROWSER_TRACE_YT_APP_CREATE=1`

## Current Situation

Last committed source fix:
- Add a WeakMap object-key index for Polymer/custom-element metadata caches.

Latest verified source fix:
- Add a WeakMap object-key index for Polymer/custom-element metadata caches.

Current uncommitted source experiments:
- Opt-in `--wait-video-frame` browse flag plumbing.
- MediaSource instance tracing/debug hooks. Debug only; do not commit as a fix.
- Hot-script activation/property diagnostics. Debug only unless promoted to a generic diagnostic flag.

Current high-leverage latency read:
- Warm YouTube is still dominated by main JS execution in `script#36`, not media decode, but the first large steady-state reduction landed.
- Hot function dumps showed Polymer/custom-element metadata caches using a global WeakMap. WeakMap was linear for object keys.
- Adding a hidden object-key index to WeakMap moved warm `script#36 exec` from about `32.7-33.1s` down to `22.7s`, and initial render from about `62.6-63.2s` down to `53.2s`.
- The next large lever should again come from hot generated-function attribution, not count-only property-helper shaving.

Current media/playback status:
- Recent corrected YouTube trace reaches MSE creation, object URL attach, `play()`, and `addSourceBuffer`.
- Earlier "no addSourceBuffer" reads were caused by tracing the prototype; this bridge installs MediaSource methods as own instance methods.
- YouTube creates WebM audio/video source buffers.
- Unsupported AV1 `addSourceBuffer` attempts still throw `NotSupportedError`; DOM event dispatch now keeps later listeners/tasks from being aborted by those throws.
- Local MSE bridge append/decode regression now passes again.
- Live YouTube still has no current evidence of `googlevideo`/`videoplayback` segment fetch, `appendBuffer`, `mse-append`, or decoded-frame output.
- Treat current live YouTube as blocked between source-buffer setup and media segment request/append until a fresh live trace proves otherwise.

Latest fixed-wait YouTube probe after restoring the decoder binary:
- Command shape: `BROWSER_TRACE_BROWSE_TIMING=1 --browse youtube --wait 10000`
- `/usr/bin/time`: `elapsed=72.80`
- `navigate.done=58410ms`
- `browse.wait=68424ms`
- `browse.renderFrameInitial=72412ms`
- Screenshot: `.tmp/current/youtube-fixed-wait-after-decoder/browse-initial.png`
- Read: screenshot shows player UI/image, but decoded video is not proven.

Latest media trace:
- Command shape: `BROWSER_TRACE_BROWSE_TIMING=1 JS_BASELINE_EXEC_TIMEOUT_MS=120000 JS_BROWSER_TRACE_YT_APP_CREATE=1 JS_TRACE_MEDIA=1 --browse youtube --wait 10000`
- `/usr/bin/time`: `elapsed=82.02`
- `applyInlineScripts.done=62265ms`
- `navigate.done=65231ms`
- `browse.wait=75240ms`
- `browse.renderFrameInitial=81567ms`
- Trace showed:
  - `[media] mse-create`
  - `[media] mse-attach`
  - `[media] play`
  - MediaSource `sourceopen` dispatch
  - WebM `addSourceBuffer` for audio and video
- Trace did not show:
  - `googlevideo`
  - `videoplayback`
  - `appendBuffer`
  - `mse-append`
  - decoded video frame

## Active Experiments

### A2. Opt-in headless wait-until-video-frame mode

Status: in progress, unvalidated.

Files touched:
- `platform/src/VideoDecode.fs`
- `engine/BrowserServices.fs`
- `app/src/BrowserApp.fs`

Hypothesis:
- The fixed `--wait 10000` costs iteration time after navigation.
- A generic opt-in wait can pump browser async work until any video session has a decoded frame, then render immediately.

Current implementation shape:
- Add `Platform.VideoDecode.hasDecodedFrame`.
- Expose it as `Browser.VideoService.hasDecodedFrame`.
- Add `--wait-video-frame MS` to headless browse.
- During the wait, call `Browser.VideoService.getFramebuffers()` so the predicate also ticks frame retrieval.

What happened so far:
- First YouTube attempt got stuck before reaching the new wait during script execution.
- Bounded retry reached the wait but failed because `decoder/vid-decoder/vid-decoder` had been removed during disk cleanup.
- Rebuilt the decoder with `decoder/vid-decoder/build.sh`.
- Decoder then started, but `--wait-video-frame 20000 --wait 0` timed out.
- Added framebuffer polling during the wait.
- Later retry hit the outer timeout before the new wait, so the flag is still not validated.

Current blocker:
- Live YouTube is not yet appending media bytes, so waiting for decoded frames cannot prove anything useful.

Validation target:
- Build passes.
- Warm YouTube with `--wait-video-frame 20000 --wait 0` reaches a decoder frame and renders it.
- Compare against fixed `--wait 10000` on `elapsed` and `browse.renderFrameInitial`.

The next live YouTube trace should start from the committed local MSE bridge baseline plus only the specific fix under test. Keep debug tracing temporary unless it becomes a generic diagnostic flag worth committing.

### A3. Find the media segment request trigger after source-buffer setup

Status: active investigation, no source fix yet.

Hypothesis:
- After `sourceopen` and source-buffer creation, YouTube should schedule player/network work that requests media segments and eventually calls `appendBuffer`.
- Since the current trace has source buffers but no `googlevideo`/`videoplayback` requests, the next blocking bug is probably in async scheduling, fetch/XHR flow, player state progression, or an exception after source-buffer setup.

Useful next probes:
- Run live YouTube with async-throw tracing enabled.
- Add temporary generic tracing around fetch/XHR open/send/complete for media URLs.
- Trace `SourceBuffer.appendBuffer` on returned source-buffer instances, but do not treat missing appends as the root cause until media URL fetches are understood.

Rejected shortcut:
- Do not special-case YouTube URLs or player code.

## Investigated, Kept As Fixes

### F5. Add WeakMap object-key index for Polymer metadata caches

Status: verified locally.

Files:
- `compiler/QuoteLang/CollectionRuntime.fs`
- `compiler/QuoteLang/JsHeap.fs`
- `app/src/Sim/JsRuntimeTests.fs`

Hypothesis:
- YouTube `script#36` spends a large fraction of execution in Polymer/custom-element setup.
- Hot JIT samples concentrated in `ft24987 D`, `ft19092`, and `ft1418`.
- Dumped `ft24987 D` is a two-level metadata cache:
  - outer `H.get(l)` / `H.set(l, new h)`
  - inner `B.get(t)` / `B.set(t, new h)`
- `Map` already had a string-key index, but `WeakMap` object-key lookup was a linear scan over hidden key/value arrays. A global metadata WeakMap keyed by prototypes/classes can become quadratic during custom-element registration.

Change:
- Add hidden per-object WeakMap identity keys.
- Add a hidden null-prototype object index table on WeakMap instances after the collection crosses the same small threshold used by Map/Set string indexes.
- Keep the existing key/value arrays as storage and rebuild the index on delete when needed.

Validation:
- `dotnet build app/App.fsproj` passed.
- Standalone smoke returned `v95:false:y25:true`.
- Full JS runtime suite: `377/377 passed`, `/usr/bin/time elapsed=58.82`.
- First YouTube run after the source change paid a one-time browser runtime-extension save:
  - `installModernDomCore=64000ms`
  - `script#36 exec=22253ms`
  - not end-to-end comparable because of the snapshot write.
- True warm YouTube `--wait 0` after snapshot refresh:
  - `/usr/bin/time`: `elapsed=53.56`
  - `installModernDomCore=1303ms`
  - `script#36 compile=3937ms`, `exec=22730ms`, `total=26668ms`
  - `applyInlineScripts.done=46511ms`
  - `browse.performNavigate=49139ms`
  - `browse.renderFrameInitial=53202ms`

Comparison:
- Previous comparable warm baselines:
  - `youtube-dynmap-detail-warm`: `script#36 exec=33091ms`, `applyInlineScripts.done=56344ms`, `renderFrameInitial=63186ms`
  - `youtube-getflags-nomap-warm`: `script#36 exec=32699ms`, `applyInlineScripts.done=56109ms`, `renderFrameInitial=62649ms`
- WeakMap index warm:
  - `script#36 exec=22730ms`
  - `applyInlineScripts.done=46511ms`
  - `renderFrameInitial=53202ms`

Read:
- This is the first confirmed large steady-state YouTube JS execution win in this session.
- It also explains the Polymer/shape confusion: the hot work was not just shape creation count; it was runtime metadata lookup during custom-element/property registration.
- Remaining latency is still large enough for another high-leverage pass, but this fix moved about `9.5-10s` on the important path.

### F4. Batch browser QuoteLang runtime-extension snapshot saves

Status: verified locally.

Files:
- `app/src/BrowserDomBridge.fs`

Hypothesis:
- Stale snapshots and source-change runs were paying a large setup penalty because each newly compiled browser QuoteLang thunk saved the full runtime-extension snapshot immediately.
- The snapshot is roughly 383 MB, so repeated synchronous writes are a high-leverage iteration-loop and first-run-after-change problem.

Change:
- In `prepareAllBrowserQuoteLangRuntimeThunks`, record whether any thunk compiled during the loop.
- Recapture and save the runtime extension once after the loop instead of once per thunk plus once after the loop.

Validation:
- `dotnet build app/App.fsproj` passed.
- A stale-snapshot run after the source change compiled missing thunks and emitted only one `[snapshot] wrote QuoteLang runtime extension (13 thunks, 383042028 bytes)` line.
- A true warm run loaded the refreshed snapshot with no extension writes:
  - `/usr/bin/time`: `elapsed=77.21`
  - `applyInlineScripts.newWorld=1727ms`
  - `applyInlineScripts.installModernDomCore=1841ms`
  - `applyInlineScripts.done=67333ms`
  - `browse.performNavigate=69645ms`
  - `browse.renderFrameInitial=76771ms`

Read:
- This is a real high-leverage setup/iteration-loop fix.
- It does not reduce steady-state `script#36` execution; latest true warm run still had `script#36 total=41523ms`, `compile=4579ms`, `exec=36943ms`, `lazyCompile=5497ms`.

### F1. Skip no-map dyn-map helper calls on named property paths

Status: committed as `fd3f065`.

Files:
- `js/Runtime/Builtins.fs`

Hypothesis:
- `objGetShapeChain` must check own dynamic-map properties before prototype traversal so dynamic own props shadow prototype props.
- But when a tag-2 object has no dyn map, calling `objDynMapGet` cannot find anything and is avoidable overhead.

Change:
- On own shape miss, inspect the typed `JsObjectHeader` dyn-map slot for heap-tag-2 objects.
- If the dyn-map ref is zero or non-heap, skip `objDynMapGet` and continue to prototype traversal.
- Preserve the old helper path for tag 5 until its exact slot layout is verified.
- Apply the same guard to named-write cross-tier duplicate checking.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused dyn-map/prototype smoke returned `1,7,3,1,2,7,11,true,false`.
- Full JS runtime suite: `376/376 passed`.

Warm YouTube builtin-counter comparison, `--wait 0`:
- Before:
  - `/usr/bin/time`: `elapsed=65.08`
  - `scriptTotal=47792ms`
  - `totalApply=58139ms`
  - `browse.performNavigate=60743ms`
  - script #36 `dynGet calls=579466 withMap=351170 noMap=228296`
- After:
  - `/usr/bin/time`: `elapsed=62.40`
  - `scriptTotal=46680ms`
  - `totalApply=55925ms`
  - `browse.performNavigate=58108ms`
  - script #36 `dynGet calls=539788 withMap=351170 noMap=188618`

Read:
- Avoided `39678` no-map dyn-get helper calls in script #36.
- Improved `totalApply` by about `2214ms` in the builtin-counter run.
- Improved `browse.performNavigate` by about `2635ms` in the builtin-counter run.
- Normal fixed-wait end-to-end screenshot timing stayed effectively neutral because `--wait 10000` dominates the tail.

### F2. Restore GIF-backed local MSE append/decode coverage

Status: committed as `f536dc2`.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`
- `app/src/Sim/ChromeTests.fs`

Hypothesis:
- Local MSE bridge regressions are closer to the current YouTube playback failure than another blind JS-performance edit.
- If the bridge cannot pass its own source-buffer/append tests, live YouTube append/decode tracing is not trustworthy.

Change:
- Added `video/gif` to `mediaTypeSupportScore`.
- Updated two stale bridge lifecycle assertions so immediate `video.src` replacement no longer requires `old-open:open` for the detached old `MediaSource`.

Reference check:
- Chromium headless immediate replacement produced `new-open:open|old=closed|new=open`.
- This supports requiring live/new `sourceopen`, stale append suppression, and decode, but not requiring the old queued `sourceopen` to fire.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--dombridge-callback-surface-test mse-media-bridge-regression` passed.

Read:
- This does not prove live YouTube playback by itself.
- It restores the focused local bridge suite so the next YouTube trace can be interpreted against a passing append/decode baseline.

### F3. Isolate DOM event-listener exceptions during dispatch

Status: committed source fix.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`
- `app/src/Sim/ChromeTests.fs`

Hypothesis:
- Browser event dispatch must isolate listener exceptions. A throwing listener should be reported but should not abort the rest of the dispatch/task.
- YouTube tries unsupported AV1 `addSourceBuffer` during `sourceopen`; if that exception aborts the host dispatch, later player work can be skipped.

Change:
- Dispatch `addEventListener` listeners through `JsHeap.call1Protected`.
- If a listener object has `handleEvent`, dispatch that through `call1Protected` with the listener object as `this`.
- Dispatch inline `on<event>` handlers through `call1Protected`.
- Current short-term behavior consumes the exception after `takeException`; browser-grade reporting to `window.onerror` can be a follow-up.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--dombridge-callback-surface-test event-listener-exception-isolation` passed warm.
- `--dombridge-callback-surface-test mse-media-bridge-regression` passed.
- Live YouTube instance trace then showed `sourceopen` completion and WebM audio/video source buffers.

Read:
- This is a real generic correctness fix.
- It does not complete playback by itself: the latest trace still lacks media segment fetches/appends.

## Hypotheses Investigated And Discarded

### D8. Hot `objDynMapLiveCount` helper calls are the main `script#36` wall

Status: investigated; not a high-leverage fix. Source currently still dirty as an experiment.

Hypothesis:
- `script#36` had `objDynMapLiveCount` around `237045` calls.
- Named-write and defineProperty paths only needed a boolean "does this object already have dynamic-map entries?", so direct dyn-map slot reads might remove a large helper-call bucket.

Change tested:
- Replaced hot `objDynMapLiveCount liveObjOff > 0L` checks in named-write/defineProperty paths with direct `JsObject` dyn-map slot reads and `JsDynMapHeader.Reserved0` live-count checks.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused `.tmp/current/dynmap-counter-smoke.js` returned `417`.

Warm YouTube result:
- `script#36 liveCount` dropped from `237045` to `6789`.
- `script#36 exec=32836ms`, versus counter-baseline `33091ms`.
- `applyInlineScripts.done=56192ms`, versus counter-baseline `56344ms`.
- `browse.performNavigate=58502ms`, versus counter-baseline `59185ms`.
- `browse.renderFrameInitial=62829ms`, versus counter-baseline `63186ms`.

Conclusion:
- This removed a large call count but did not materially move latency.
- Live-count helper calls are not the current high-leverage wall.

### D9. `objDynMapGetFlags` no-map nested lookup is the main `script#36` wall

Status: investigated; not a high-leverage fix. Source currently still dirty as an experiment.

Hypothesis:
- `script#36` had about `277979` dyn-map flag lookups and about `188626` dyn-map no-map gets.
- `objDynMapGetFlags` called `objDynMapGet` before proving a dyn map exists, so skipping the nested lookup on no-map objects might cut a meaningful chunk of runtime.

Change tested:
- Added a central no-map guard inside `objDynMapGetFlags`.
- If the receiver has no valid dyn-map ref, the helper clears `PropertyLookupFound` and returns `-1` without calling `objDynMapGet`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused `.tmp/current/dynmap-counter-smoke.js` returned `417`.
- Smoke counters moved as intended: `dynGet` fell from `13` to `7`, `dynGetNoMap` to `0`.

Warm YouTube result:
- `script#36 dynGet calls` dropped from about `539839` to `414235`.
- `script#36 dynGet noMap` dropped from about `188626` to `63065`.
- `script#36 exec=32699ms`, versus counter-baseline `33091ms`.
- `applyInlineScripts.done=56109ms`, versus counter-baseline `56344ms`.
- `browse.performNavigate=58642ms`, versus counter-baseline `59185ms`.
- `browse.renderFrameInitial=62649ms`, versus counter-baseline `63186ms`.

Conclusion:
- This is a small generic cleanup at best, not the big latency lever.
- Large helper-count reductions in this path are not explaining the remaining roughly `33s` `script#36` execution.

### D6. DefineProperty data-descriptor fanout guard fixes YouTube shape churn

Status: discarded; source reverted.

Hypothesis:
- `Object.defineProperty` with runtime-looking data-descriptor names might bypass the existing shape/dynamic-map split and create many shape transitions.
- A per-parent fanout guard could route high-fanout descriptor-defined fields to the dynamic map with descriptor flags.

Validation:
- Focused smoke passed:
  - result `1780`
  - `shapeDelta=35`
  - `defineFlags=32`
  - `dynSet=8`
- Full JS runtime suite passed: `376/376 passed`.

YouTube result:
- Cold shape-profile pass: `script#36 shapes=+14446`, `transitions=+7630`, `shapeOrigins named=4220 propFlags=1867 defineFlags=3410`.
- Warm pass: `elapsed=64.30`, `script#36 total=37481ms`, `exec=33586ms`.

Conclusion:
- This did not materially reduce YouTube shape creation or improve latency.
- The defineProperty descriptor path is not the main source of the current `script#36` wall.

### D7. Name-fanout guard for ordinary named writes reduces latency

Status: discarded; source reverted.

Hypothesis:
- A name such as `superClass_` appearing on thousands of distinct parent shapes could be causing combinatorial shape growth.
- Once the same name is added to many distinct parent shapes, route later writes for that name to the dynamic map.

Validation:
- Focused smoke passed:
  - result `2415`
  - `named=65`
  - `dynSet=6`

YouTube result:
- Shape counts improved structurally:
  - `script#36 shapes=+10488`, down from about `+14502`.
  - `transitions=+3727`, down from about `+7680`.
  - `superClass_` capped at `64` shape transitions.
- Latency got much worse on true warm YouTube:
  - `elapsed=83.29`
  - `script#36 total=45046ms`
  - `exec=41059ms`
  - `applyInlineScripts.done=67500ms`
  - `browse.performNavigate=70206ms`
  - `browse.renderFrameInitial=82659ms`
- Dynamic-map traffic increased:
  - `dynGet` about `635725`
  - `dynSet` about `141053`
  - `icSlow` about `103365`

Conclusion:
- Shape count alone is not the latency lever.
- Moving hot field-like properties from shapes to the dynamic map is actively bad with the current dynamic-map/property access cost.
- The next promising direction is optimizing or precisely measuring the dynamic-map/property helper path, not adding broader demotion heuristics.

### D1. Warm setup is the steady-state YouTube bottleneck

Status: discarded, with a follow-up source fix kept as F4.

Experiment:
- Used `.tmp/current/setup-probe.html`, a tiny page with one inline script.
- Ran cold and warm with `BROWSER_TRACE_BROWSE_TIMING=1 --wait 0`.

Cold result after `.cache` deletion:
- `/usr/bin/time`: `elapsed=153.23`
- `applyInlineScripts.setup=151808ms`
- Large snapshot writes ended with a roughly 383 MB runtime snapshot.

Warm result:
- `/usr/bin/time`: `elapsed=2.61`
- Snapshot loaded.
- `[init] heap+jit=638ms builtins=0ms ic=15ms prelude=0ms total=653ms`
- `applyInlineScripts.setup=1290ms`

Conclusion:
- The scary setup number was cold snapshot/runtime-extension generation after cache deletion.
- Warm YouTube setup is around 1.3-1.8s once the snapshot is current, so setup is not the next steady-state page-latency lever.
- A related stale-snapshot source-change issue was real: repeated full snapshot saves during missing-thunk compilation. That was fixed in F4.

### D2. Fixed-wait screenshot alone proves decoded YouTube playback

Status: discarded as proof.

Reason:
- Recent fixed-wait screenshots show the YouTube player image/UI, but screenshots do not distinguish decoded video from poster/player UI.
- Current corrected media traces prove MSE attach, `play()`, and source-buffer creation.
- They still do not prove `appendBuffer`, `mse-append`, or a decoded frame during live YouTube.

Conclusion:
- Continue using screenshots as visual sanity checks, but require append/decode trace evidence for playback correctness.

### D3. `--wait-video-frame` can be validated before the append path works

Status: blocked/discarded for now.

Reason:
- The opt-in wait depends on an actual decoded frame.
- Current live YouTube trace does not show appended media bytes, so timeout is expected and not a useful performance result.

Conclusion:
- Resume A2 after A3 proves local and live append/decode progress.

### D4. Prototype-level MediaSource tracing proves `addSourceBuffer` is absent

Status: discarded.

Experiment:
- Added temporary tracing around MediaSource prototype methods while running live YouTube.
- The trace showed MSE create/attach/play but no `addSourceBuffer`.

Bug in the experiment:
- This DOM bridge installs MediaSource methods as own methods on each MediaSource instance.
- Prototype wrappers missed the real calls.

Corrected result:
- Instance-level tracing around the MediaSource object passed to `URL.createObjectURL` showed `sourceopen` dispatch and WebM audio/video `addSourceBuffer` calls.

Conclusion:
- Do not use prototype-only MediaSource tracing to infer missing player behavior in this runtime.

### D5. Broad timer budget pumping unlocks YouTube media fetches cheaply

Status: discarded as a near-term lever.

Experiment:
- Ran live YouTube with `BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=50 --wait 10000`.
- Ran live YouTube with `BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=5 --wait 5000`.

Results:
- 50 ms budget: no media URL fetch/appends; `browse.wait=161357ms`; elapsed about 169s.
- 5 ms budget: no media URL fetch/appends; `browse.wait=124155ms`; elapsed about 132s.

Conclusion:
- Broad page timer pumping makes the iteration loop much slower and did not unlock media append/decode.
- Prefer targeted async/fetch/player-state tracing over larger generic timer budgets.

## Candidate Backlog

### B1. Complete the live MSE/network path

Rationale:
- YouTube currently gets to MSE attach/play/source-buffer creation but not media URL fetch, append, or decode.
- Local bridge append/decode tests pass after `video/gif` support.

Risk:
- Sourceopen/sourceclose ordering and async exception behavior can affect page scripts. Validate with focused bridge tests and a live YouTube media trace.

### B2. Stop headless wait on first decoded frame

Rationale:
- Current fixed `--wait 10000` makes correctness iteration slower than necessary once decoded-frame detection works.

Dependency:
- Needs actual append/decode evidence first.

### B3. Direct/fast JS call path for narrow plain function calls

Rationale:
- Warm YouTube remains dominated by JS execution, especially Kevlar.

Constraints:
- Keep ordinary closure object semantics.
- Root eval stack before entering callee.
- Refresh runtime registers after return.
- Verify with GC/rooting smokes before YouTube.

### B4. Leaf helper profiling

Possible targets:
- `obj_get_by_name`
- `objDynMapGet`
- `obj_get_prop_flags`
- `B_arr_get_index`
- `B_to_string`
- `B_js_add_slow`
- `B_has_own_property_lookup`

Risk:
- Previous branchy micro-fast-paths reportedly regressed full YouTube timing, so each candidate needs a warm watch-page comparison.

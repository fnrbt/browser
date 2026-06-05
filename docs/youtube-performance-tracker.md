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
- `fd3f065 Skip dyn-map probes when objects have no map`

Current uncommitted source experiments:
- Opt-in `--wait-video-frame` browse flag plumbing.

Current media/playback status:
- Recent YouTube trace reaches MSE creation, object URL attach, and `play()`.
- The same trace did not show `addSourceBuffer` or `appendBuffer`.
- Local MSE bridge append/decode regression now passes again.
- Treat current live YouTube as blocked upstream of actual decode until a fresh live trace shows append/decoder-frame evidence.

Latest fixed-wait YouTube probe after restoring the decoder binary:
- Command shape: `BROWSER_TRACE_BROWSE_TIMING=1 --browse youtube --wait 10000`
- `/usr/bin/time`: `elapsed=72.80`
- `navigate.done=58410ms`
- `browse.wait=68424ms`
- `browse.renderFrameInitial=72412ms`
- Screenshot: `.tmp/current/youtube-fixed-wait-after-decoder/browse-initial.png`
- Read: screenshot shows player UI/image, but decoded video is not proven.

Latest media trace:
- `/usr/bin/time`: `elapsed=73.63`
- `navigate.done=59002ms`
- `browse.wait=69008ms`
- `browse.renderFrameInitial=73147ms`
- Trace showed:
  - `[media] mse-create`
  - `[media] mse-attach`
  - `[media] play`
- Trace did not show:
  - `addSourceBuffer`
  - `appendBuffer`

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

No other source experiment is active. The next live YouTube trace should start from the committed local MSE bridge baseline.

## Investigated, Kept As Fixes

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

Status: validated.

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

## Hypotheses Investigated And Discarded

### D1. The 125s setup class timing is a YouTube setup regression

Status: discarded.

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
- Warm YouTube setup is around 1.3s, so setup is not the next source-level lever.

### D2. Fixed-wait screenshot alone proves decoded YouTube playback

Status: discarded as proof.

Reason:
- Recent fixed-wait screenshots show the YouTube player image/UI, but the media trace only proves MSE attach and `play()`.
- There is no current trace evidence for `addSourceBuffer`, `appendBuffer`, or a decoded frame during live YouTube.

Conclusion:
- Continue using screenshots as visual sanity checks, but require append/decode trace evidence for playback correctness.

### D3. `--wait-video-frame` can be validated before the append path works

Status: blocked/discarded for now.

Reason:
- The opt-in wait depends on an actual decoded frame.
- Current live YouTube trace does not show appended media bytes, so timeout is expected and not a useful performance result.

Conclusion:
- Resume A2 after A3 proves local and live append/decode progress.

## Candidate Backlog

### B1. Complete MSE lifecycle repair

Rationale:
- YouTube currently gets to MSE attach/play but not append/decode.
- Local bridge tests now mostly pass after `video/gif` support, but source replacement ordering still fails.

Risk:
- Sourceopen/sourceclose ordering can affect page scripts. Validate with focused bridge tests and a live YouTube media trace.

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

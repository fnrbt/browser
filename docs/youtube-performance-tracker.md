# YouTube Performance Tracker

Started: 2026-06-05
Last updated: 2026-06-06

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
- Direct custom-element registry lookup/define path for Polymer-heavy pages.

Latest verified source fix:
- Removed the custom-element registry's linear registered-name canonicalization from direct `define`/`get` paths.

Current uncommitted source experiments:
- Opt-in `--wait-video-frame` browse flag plumbing.
- MediaSource instance tracing/debug hooks. Debug only; do not commit as a fix.
- Hot-script activation/property diagnostics. Debug only unless promoted to a generic diagnostic flag.

Current high-leverage latency read:
- Warm YouTube is still dominated by main JS execution in `script#36`, not media decode.
- The WeakMap object-key index was the first large steady-state reduction: warm `script#36 exec` moved from about `32.7-33.1s` down to `22.7s`, and initial render from about `62.6-63.2s` down to `53.2s`.
- The host-chain/DataView fix removed a later 50s-scale fetch-completion regression from the zero-copy path:
  - bad lazy-host-chain runs had `script#25`/`26`/`27.readyAsync` around `49-53s` and often timed out before `script#36`.
  - after the fix, staged warm run has `script#25.readyAsync=1187ms`, `script#26.readyAsync=289ms`, `script#27.readyAsync=284ms`, and reaches `script#36`.
  - full staged-state JS runtime suite passed: `377/377`.
- The custom-element registry fix removed another generic Polymer-heavy registration cost:
  - post-DataView staged warm baseline: `script#36 exec=23003ms`, `applyInlineScripts.done=42297ms`, `browse.renderFrameInitial=48443ms`.
  - cleaned final warm run: `script#36 exec=20270ms`, `applyInlineScripts.done=39761ms`, `browse.renderFrameInitial=46351ms`.
  - two earlier confirming runs before dead-code cleanup were in the same range: `script#36 exec=20523ms/20288ms`, `applyInlineScripts.done=39877ms/39215ms`, `renderFrameInitial=46069ms/45677ms`.
- The next high-leverage target is still `script#36` execution/lazy-compile attribution, not fetch-completion dispatch or more small byte-buffer cleanup.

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

### A4. Lazy host-chain-backed ArrayBuffer / typed-array path

Status: committed as `b6faf7a Fix host-backed DataView reads`.

Hypothesis:
- Fetch response streams already arrive as immutable host buffer chains, and consumers often wrap/slice/append those chunks before mutating them.
- The current `chainBackedArrayBuffer` path defeats this by copying every byte into `__arrayBufferData` immediately.
- Keeping the host chain attached and materializing JS byte storage only on first destructive write, or when an operation truly needs mutable indexed storage, should reduce async stream latency and help the eventual media append path.

Evidence:
- Warm function-slot sampler after the WeakMap fix:
  - `/usr/bin/time elapsed=54.56`
  - `script#36 compile=3931ms`, `exec=23427ms`, `total=27359ms`
  - `applyInlineScripts.done=47524ms`
  - `browse.renderFrameInitial=54187ms`
- Stream-related async buckets:
  - `script#25.readyAsync` / `browser-ring-event` about `3.0s`
  - `script#27.readyAsync` about `1.7s`
  - top sampled body is the player stream pump, equivalent to `reader.read().then(onChunk, onError).then(...)`.
- Current implementation:
  - `chainBackedArrayBuffer` calls `hostChainByteArray`.
  - `hostChainByteArray` loops over the full chain with `HostBuffer.byteAt` and writes each byte into a JS array.
  - Host-chain metadata is still stored afterward, so the object is both copied and host-backed.

Correctness requirements:
- Numeric reads from `Uint8Array`/friends and `DataView` must read from host-chain storage when JS byte storage is not materialized.
- Numeric writes must materialize a mutable JS byte array before mutating.
- Existing host-chain metadata must keep working for `byteBodyChain`, `SourceBuffer.appendBuffer`, fetch clone/arrayBuffer, and outgoing network/body paths.

Implemented first pass:
- `chainBackedArrayBuffer` no longer eagerly fills `__arrayBufferData`.
- Typed-array indexed reads can read host-backed buffers.
- Typed-array indexed writes materialize/copy-on-write before mutation.
- Snapshot guard: generic no-op `browser_buffer_*` stubs are not installed over loaded browser QuoteLang extension placeholders; BrowserDomBridge patches those to real callbacks.

Implemented second pass:
- `new Uint8Array(hostBackedUint8Array)` now creates an independent host-buffer slice when the source typed array is the same constructor and the source buffer has not materialized.
- `TypedArray.prototype.slice` now creates an independent host-buffer slice for unmaterialized host-backed sources.
- Both paths fall back to the old element-copy behavior once `__arrayBufferData` is materialized, preserving copy semantics after indexed mutation.

Validation passed:
- `fetch-host-backed-uint8array`
  - now covers host-backed `new Uint8Array(chunk)` and `chunk.slice(...)`, plus source/copy mutation isolation.
- `fetch-host-chain-decode`
- `fetch-lazy-body`
- Full JS runtime suite from regenerated browser-extension snapshot: `377/377`, `elapsed=162.61`.

Negative YouTube result:
- Warm YouTube `--wait 0` timed out at 180s before reaching the main Kevlar `script#36`.
- Partial timing:
  - `script#25.run` about `3386ms`
  - `script#25.readyAsync` about `52310ms`
  - `script#26.readyAsync` about `50818ms`
  - `script#27.readyAsync` about `49729ms`
- Previous warm readyAsync buckets were low single-digit seconds.
- After the constructor/slice fast paths, warm YouTube still timed out at 180s:
  - `script#25.run` `3391ms`
  - `script#25.readyAsync` `53242ms`
  - `script#26.readyAsync` `50871ms`
  - `script#27.readyAsync` `48742ms`
  - no `script#36` before timeout
  - process CPU was saturated: `/usr/bin/time elapsed=180.32 user=181.97 sys=2.56`

Follow-up attribution:
- Host-buffer primitive counters during the 50s readyAsync drains were far too small to explain the wall:
  - after `script#25`: `length=188`, `u8=4188`, `slice=12`, `sliceBytes=163`, release/build calls in the low thousands
  - after `script#26`: `length=168`, `u8=2079`, `slice=12`, `sliceBytes=163`
- Tick splitting showed the wall is not sweep or the final microtask checkpoint:
  - `post-script#25-ready-async.sweep-async` about `2ms`
  - `post-script#25-ready-async.drain-browser-events` about `51107ms`
  - `post-script#25-ready-async.microtask-checkpoint` about `0ms`
- The long drain begins with one completed fetch waiting (`fetch=0/1/1/1`) and ends after new fetch work has been spawned (`fetch=4/0/5/1`).
- Per-event timing confirms this is individual fetch-completion dispatch, not broad ring-drain overhead:
  - `fetchId=1`, `type=96/FetchResponse`, payload `38`, elapsed `49592ms`
  - `fetchId=2`, `3`, `4`, and `6` take only `5-10ms`
  - `fetchId=5`, payload `38`, elapsed `50466ms`

JIT/body-dump attribution:
- `browser-ring-event` `func.Invoke` returned in about `3ms`, then draining 13 microtasks took about `69245ms`.
- 100% of samples during that drain were `ft=3679`, a YouTube uint32 parser helper:
  - `uM4=function(R,H){R.focus(H);return qn(R,H,4)?rr4(R).getUint32(H-R.Y):256*(256*(256*xo(R,H)+xo(R,H+1))+xo(R,H+2))+xo(R,H+3)}`
- The repeated hot names were `buffer`, `byteOffset`, `__arrayBufferData`, and `__typedArrayBytesPerElement`, with about 140k named gets and 23k numeric gets per 2s sample.
- The surrounding YouTube media scan advances with `b += T || 1`; if `DataView.getUint32` reads zero from lazy host-backed data, the scan degrades from media-box jumps to byte-by-byte scanning.

Updated likely cause:
- `TextDecoder.decode` already has a host-chain-aware `byteChain`, so the obvious decoder path is not the missing piece.
- Constructor, slice, typed-array `.set`, and generic fetch dispatch are no longer enough to explain the regression.
- The high-leverage bug is that DataView reads still assume materialized `__arrayBufferData`; lazy host-backed ArrayBuffers intentionally leave that slot `undefined`.
- `DataView.getUint32` also rereads `buffer`, `byteOffset`, and `__arrayBufferData` once per byte, which amplifies the parser path.
- Next fix `DataView.getUint32` and adjacent DataView reads to read host-backed ArrayBuffers directly, then remeasure the warm YouTube fetch-completion path.

Conclusion:
- Implemented host-backed `DataView.getUint32` over lazy ArrayBuffers and removed the per-byte metadata lookup inside that builtin.
- Focused tests passed:
  - `fetch-host-backed-uint8array`
  - `fetch-host-chain-decode`
  - `fetch-lazy-body`
- Warm YouTube result after the fix:
  - `script#25.readyAsync=1196ms`, with `FetchResponse fetchId=1 elapsed=1141ms`
  - `script#26.readyAsync=276ms`
  - `script#27.readyAsync=293ms`
  - `script#36 compile=4010ms`, `exec=22396ms`, `total=26407ms`
  - `applyInlineScripts.done=42307ms`
  - `browse.renderFrameInitial=48884ms`
- Staged-state validation without diagnostic bridge tracing:
  - `script#25.readyAsync=1187ms`
  - `script#26.readyAsync=289ms`
  - `script#27.readyAsync=284ms`
  - `script#36 compile=3932ms`, `exec=23003ms`, `total=26935ms`
  - `applyInlineScripts.done=42297ms`
  - `browse.renderFrameInitial=48443ms`
  - full JS runtime suite: `377/377`
- Before this fix, the bad lazy-host-chain runs spent about `49-53s` in each of the early readyAsync/fetch-completion buckets and often timed out before `script#36`.
- The next high-leverage target is back to `script#36` execution/lazy-compile attribution.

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

### F6. Direct custom-element registry lookup/define path

Status: verified locally.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`

Hypothesis:
- Post-DataView JIT sampling put a large `script#36` share in Polymer/custom-element registration:
  - `ft1417` about `20.7%`, the custom-element registration wrapper ending in `customElements.define`.
  - `ft19091` about `25%`, a huge Kevlar top-level init body that includes registration/setup work.
- `customElementRegisteredName` linearly scanned all registered custom-element names on direct registry lookups/defines.
- YouTube/Polymer registers many custom elements, so a per-define/per-get name scan can become O(N^2) string equality work inside the sampled registration path.

Change:
- Use the definitions object directly by normalized custom-element name for `customElementCtorForName`, `customElementNameForCtor`, and `customElementRegistryDefine`.
- Remove the now-unused `customElementRegisteredName` linear scan helper.
- This is generic CustomElementRegistry behavior, not a YouTube-specific shortcut.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused custom-element surface test passed after the source cleanup and snapshot refresh:
  - `--dombridge-callback-surface-test custom-element-disable-template`
- Broader render/runtime suite passed before the final dead-code removal:
  - `--chrome-render-jsruntime-test`
  - `377/377 passed`
- Final cleaned warm YouTube run:
  - `script#25.readyAsync=1121ms`
  - `script#26.readyAsync=293ms`
  - `script#27.readyAsync=282ms`
  - `script#36 compile=3866ms`, `exec=20270ms`, `total=24136ms`, `lazyCompile=4209ms`
  - `applyInlineScripts.done=39761ms`
  - `browse.performNavigate=42210ms`
  - `browse.renderFrameInitial=46351ms`
  - `/usr/bin/time elapsed=46.76`

Comparison:
- Post-DataView staged warm baseline:
  - `script#36 exec=23003ms`
  - `applyInlineScripts.done=42297ms`
  - `browse.renderFrameInitial=48443ms`
- Confirming runs with the same source change before dead-code cleanup:
  - run 1: `script#36 exec=20523ms`, `applyInlineScripts.done=39877ms`, `renderFrameInitial=46069ms`, `elapsed=46.47`
  - run 2: `script#36 exec=20288ms`, `applyInlineScripts.done=39215ms`, `renderFrameInitial=45677ms`, `elapsed=46.17`

Read:
- This is a real multi-second steady-state win in the main YouTube JS path.
- It also gives a concrete explanation for the Polymer registration bucket that is not shape-count speculation: the registry itself was doing repeated linear name canonicalization while Polymer registered many elements.
- Remaining latency is still large; the next high-leverage work needs finer attribution inside `script#36` and lazy compile, especially the broad `ft19091` top-level setup bucket.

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

### D11. Array.sort comparator calls are slow because each compare allocates a fresh args array

Status: investigated; source reverted.

Hypothesis:
- Post-WeakMap JIT samples showed `ft25349` spending about two seconds around:
  - `Object.keys(b7s).sort(UEL)`
  - `Object.keys(WjS).sort(UEL)`
  - `V.join("|")`
- The comparator is simple minified code: `UEL=function(q,D){return q<D?1:-1}`.
- `JsHeap.call2` currently lowers to `HL.JsNewArray [arg0; arg1]` plus generic `fn_apply`, so a sort comparator can allocate one transient array per comparison.

Change tested:
- In QuoteLang `Array.prototype.sort`, allocate one internal two-slot `compareArgs` array per sort and reuse it for comparator dispatch via `JsHeap.call`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Full JS runtime suite passed: `377/377`, `/usr/bin/time elapsed=94.22`.

Warm YouTube result:
- First browser run after the source change paid a runtime-extension save and was ignored for end-to-end comparison.
- True warm run:
  - `/usr/bin/time`: `elapsed=53.52`
  - `script#36 compile=3860ms`, `exec=22688ms`, `total=26548ms`
  - `applyInlineScripts.done=46443ms`
  - `browse.performNavigate=48650ms`
  - `browse.renderFrameInitial=53137ms`
- Comparable post-WeakMap warm baseline:
  - `script#36 exec=22730ms`
  - `applyInlineScripts.done=46511ms`
  - `browse.renderFrameInitial=53202ms`

Conclusion:
- This is noise-level improvement, not a high-leverage fix.
- Avoiding comparator argument-array allocation alone does not explain the remaining warm latency.

### D10. Immediate customElements.define document queries are the next large wall

Status: investigated; source still has temporary diagnostics in `app/src/BrowserDomBridge.fs`.

Hypothesis:
- Post-WeakMap hot samples shifted toward Polymer/custom-element registration (`ft1418`, `ft19092`).
- Our `customElements.define` immediately calls `customElementUpgradeRootByName`, which runs `querySelectorAll` for the just-defined tag.
- If Polymer registers many elements before the DOM needs upgrading, one document query per definition could cost seconds.

Probe:
- Added env-gated host timing around `browser_dom_query_selector_all_count` and `browser_dom_query_selector_all_nth`.
- Ran live YouTube with `JS_TRACE_DOM_QUERY_TIMING=1`.

Result:
- The run paid a stale runtime snapshot setup and was not end-to-end comparable.
- The actual query totals were small:
  - `qsaCount calls=1168`
  - `qsaCount ms=99`
  - `qsaCount rows=1671`
  - `qsaNth calls=1671`
  - `qsaNth ms=5`
  - `selectors=1126`
- Hot custom-element tag selectors were effectively `0ms`.
- The same run's `script#36` stayed in the normal post-WeakMap range: `exec=22831ms`.

Conclusion:
- Immediate custom-element document queries are not the remaining high-leverage wall.
- The Polymer/custom-element hot time is inside JS/runtime registration work, not host DOM selector scans.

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

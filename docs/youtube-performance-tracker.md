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

Latest live playback boundary:
- Artifact `.tmp/current/youtube-relcmp-fix.*`.
- Command ended with signal 11 after `elapsed=126.23`.
- Generic relational fix is verified:
  - `undefined >= 0` is now false.
  - YouTube's omitted `AN(..., A=undefined)` media-slice length now falls back to `range.length`.
  - `indexInfo` slices now have real lengths: audio `len_371 range_259-629`, video `len_488 range_700-1187`.
- The old `len_undefined` / zero-length `indexInfo` failure is gone.
- Current blocker is later in UMP index parsing:
  - audio index parsing still throws `RangeError: Offset is outside the bounds of the DataView` with the real 371-byte slice.
  - no `SourceBuffer.appendBuffer`, no `[media] mse-append`, and no decoded frame before the signal 11 exit.
- Current failure boundary is therefore valid-length `indexInfo` DataView parsing -> queue drain / append, not omitted slice length.

Active probe:
- `fetch-stream-youtube-byte-queue` is a focused DOM callback surface test for the player-style path:
  - `fetch(...).body.getReader().read()` loop to EOF.
  - append host-backed `Uint8Array` chunks to a YouTube-style `JQ` queue.
  - widen adjacent views with `new Uint8Array(buffer, byteOffset, length + next.length)`.
  - split host-backed views and parse one-byte/five-byte KAI values through indexed reads and `DataView`.
- If this probe fails, fix the generic stream/typed-array/DataView path before another full YouTube run.
- If it passes, continue into actual UMP message handling and player error/reporting.

Latest verified source fix:
- `TypedArray.prototype.set` now preserves host-backed immutable bytes for the safe full-buffer same-type case.
  - shape covered: `target = new Uint8Array(source.length); target.set(hostBackedSource.subarray(...))`.
  - implementation: when source/target constructors and element widths match, target offset is zero, target view covers the whole target buffer, and the source buffer is an unmaterialized host chain, `set` installs a retained `browser_buffer_slice` on the target ArrayBuffer instead of looping through `obj_get_by_val`/`obj_set_by_val` per byte.
  - mutation boundary remains copy-on-write: later indexed writes/DataView setters materialize the target ArrayBuffer through the existing materializer.
  - validation:
    - `dotnet build app/App.fsproj --no-restore` passed.
    - `--dombridge-callback-surface-test fetch-host-backed-typedarray-set-compact` passed.
    - `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed.
  - YouTube warm timing:
    - `script#36 total=15380ms`, `exec=14068ms`.
    - `navigate.done=30670ms`, `browse.renderFrameInitial=33088ms`.
    - early ready-async host byte reads dropped to `script#25 u8=3403`, `script#26 u8=1304`, from earlier notes around `4188`/`2079`.
  - Read: this is a real zero-copy/mutation-boundary fix, but not the main startup-latency lever.

Previous verified source fix:
- BaselineV4 ordered relational comparisons now preserve the unordered `NaN`/`undefined` case for `<=` and `>=`.
  - reason: the player uses `A >= 0 ? A : range.length`; omitted `A` must not satisfy `>= 0`.
  - implementation: added `jsLessOrEqual`; BaselineV4 maps `<=` to it and `>=` to operand-swapped `jsLessOrEqual`; Smi/Smi comparisons keep direct fast paths.
  - validation: `dotnet build app/App.fsproj --no-restore`; focused probe returned `false:true:false:630:630`; `--jsruntime-test` passed `381/381`, elapsed `59.10s`.

Previous verified source fix:
- Host immutable buffer chains now preserve append/slice structure as graph nodes.
  - reason: the intended zero-copy path is host immutable buffer chain -> ArrayBuffer hidden host backing -> subarray/slice/range views -> non-destructive append -> materialize only on mutation or explicit native byte-array read.
  - implementation: `SharedMemory` chain entries are now `SegmentList`, `SliceView`, or `AppendView`; `append` retains child chains, `slice` retains the source chain with a range, and native consumers can still flatten to `ArraySegment<byte>` lists without copying bytes.
  - validation: `dotnet build app/App.fsproj --no-restore`; `--dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append`; `fetch-host-backed-uint8array`; `fetch-host-chain-decode`; `fetch-arraybuffer-mse`.

Previous verified source fix:
- `ArrayBuffer.prototype.slice` preserves host-backed immutable buffer-chain ranges.
  - reason: YouTube/media code can slice raw ArrayBuffers, not only typed arrays; before this, raw `ArrayBuffer.slice` was missing, so a zero-copy host chain could not reliably pass through ArrayBuffer range operations before Blob/MSE append.
  - implementation: added `js_array_buffer_slice`; mutable buffers copy into a fresh backing Arr, while host-backed immutable buffers call `browser_buffer_slice` and create a new hidden host-chain backed ArrayBuffer.
  - bug found/fixed: the first install used `JsEntityDef.methodBuiltin2`, which creates a plain function adapter and does not pass the receiver. The builtin received `start` as `thisArg` and returned `undefined`. The method is now installed with `defineNativeBuiltinMethodProperty2`, matching typed-array/DataView prototype methods.
  - validation: `dotnet build app/App.fsproj --no-restore`; focused JS smoke returned `4:4:99:4:2:[object ArrayBuffer]:false`; `--dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.

Earlier verified source fix:
- Host-backed `DataView.getUint8` reads immutable ArrayBuffer chains.
  - reason: YouTube SABR/UMP parser code uses `DataView(...).getUint8(...)`; host-backed fetch chunks already worked through `Uint8Array` indexing and `DataView.getUint32`, but `getUint8` could fall through to zero when backing data was still host-backed.
  - validation: `dotnet build app/App.fsproj`; `--dombridge-callback-surface-test fetch-host-backed-uint8array`; `--chrome-render-jsruntime-test` passed `378/378`, elapsed `157.18s`.
  - live YouTube artifact `.tmp/current/youtube-getuint8-media.*`: repeated `googlevideo.com/videoplayback` UMP fetch responses and MSE create/attach/play cycles, but still no `appendBuffer`, no `[media] mse-append`, no decoded frame; process exited signal 11 after `150.79s`.
  - caveat: this live run is not a latency number (`applyInlineScripts.done=126091ms`) because source/snapshot state and tracing made it heavily perturbed.

Previous committed source fix:
- `134ad18 Use bulk copy for JS strings`.

Previous committed source fixes:
- `a14cb5e Index pseudo-element style matching`.

Earlier pseudo-element fix:
- Indexed pseudo-element style lookup is committed as `a14cb5e`.
  - before: `rootOptimized total=3932ms`, `pseudoMs=2642ms`, `styleMs=1023ms`, `renderFrameInitial=38503ms`.
  - after: `rootOptimized total=2029ms`, `pseudoMs=781ms`, `styleMs=1021ms`, `renderFrameInitial=37205ms`.
  - current later run: first layout about `2042ms`.
  - cause: optimized layout used indexed matching for normal element styles but still full-scanned the full ~20k-rule stylesheet twice per element for `::before`/`::after`.
  - validation: `dotnet build app/App.fsproj`; `--test` passed including new indexed/full-scan pseudo equivalence coverage.
- Map/Set object-key indexes are committed as `29ae0bb`.

Current high-leverage answer:
- Do not chase more small helper cleanup without new proof. The remaining latency is dominated by `script#36` execution, not layout or repeated-helper cache misses.
- Latest site-marker run after the pseudo fix:
  - artifact: `.tmp/current/youtube-current-site-markers-10ms.*`
  - `/usr/bin/time elapsed=40.97`
  - `applyInlineScripts.done=35864ms`
  - `browse.renderFrameInitial=40511ms`
  - `script#36 compile=1277ms`, `exec=18618ms`, `total=19895ms`, `lazyCompile=2950ms`.
- Largest concrete sampled regions:
  - top-level/default_kevlar_base setup: about `28%` function samples.
  - main/unknown top-level write: `13.6%`.
  - generated RegExp/table setup: `new RegExp(...)` `10.7%`; `Object.keys(...).join(...)` `9.3%`.
  - Polymer/custom-element metadata/class setup cluster: visible but split across bodies.
- Already discarded under these labels:
  - repeated RegExp cache: hits were real, no material page movement.
  - Object.keys one-pass: no win/slightly worse.
  - Array.join/sort/helper cleanup: noise.
  - dyn-map helper count shaving: not justified without wall-time proof.
- Next high-leverage step:
  - add coarse wall attribution inside `script#36` hot generated bodies/sites to separate one huge generated setup algorithm from broad BaselineV4/property/call overhead.
  - only implement the next fix after that attribution names a multi-second bucket.

Previous pseudo-element fix notes:
  - before: `rootOptimized total=3932ms`, `pseudoMs=2642ms`, `styleMs=1023ms`, `renderFrameInitial=38503ms`.
  - after: `rootOptimized total=2029ms`, `pseudoMs=781ms`, `styleMs=1021ms`, `renderFrameInitial=37205ms`.
  - cause: optimized layout used indexed matching for normal element styles but still full-scanned the full ~20k-rule stylesheet twice per element for `::before`/`::after`.
  - validation: `dotnet build app/App.fsproj`; `--test` passed including new indexed/full-scan pseudo equivalence coverage.

Current uncommitted source experiments:
- Opt-in `--wait-video-frame` browse flag plumbing.
- MediaSource instance tracing/debug hooks. Debug only; do not commit as a fix.
- Hot-script activation/property diagnostics. Debug only unless promoted to a generic diagnostic flag.
- `BROWSER_TRACE_LAYOUT_PROFILE=1` layout timing is generic and currently useful for the first-render bucket.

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
- Page-script parse-ahead is the next measured seconds-scale win:
  - same-build warm control with preparse disabled: `elapsed=48.27`, `applyInlineScripts.done=41225ms`, `browse.renderFrameInitial=47824ms`.
  - preparse enabled/no trace: `elapsed=43.97`, `applyInlineScripts.done=37281ms`, `browse.renderFrameInitial=43498ms`.
  - `script#36 compile` dropped from `4048ms` to `1287ms`; `script#36 total` dropped from `25070ms` to `22142ms`.
  - `script#23 compile` dropped from `4405ms` to `3226ms`.
- Incremental lazy shape-table sync is another measured seconds-scale win:
  - before: post-preparse/default warm had `applyInlineScripts.done=37129-37281ms`, `browse.renderFrameInitial=43498-43499ms`, `script#36 lazyCompile=4209-4243ms`.
  - after: final exact-source warm run has `applyInlineScripts.done=33360ms`, `browse.renderFrameInitial=41827ms`, `script#36 lazyCompile=2034ms`.
  - lazy split proved the problem was shape sync, not child-stub installation: sync time dropped from `3390ms` to `19ms` in traced callbacks.
- After incremental lazy shape sync, the next high-leverage target is still `script#36` execution attribution or the remaining `~1.6s` large lazy body compile, not fetch-completion dispatch or more small byte-buffer cleanup.
- First-render layout had one real generic win:
  - pseudo-element matching bypassed the stylesheet index and repeatedly scanned the full YouTube stylesheet.
  - indexed pseudo matching reduced pseudo work from `2642ms` to `781ms` and first layout from `3932ms` to `2029ms`.
  - remaining first layout is now about `2s`, so the larger lever is again `script#36` execution, not more layout micro work unless profiling names another seconds-scale sub-bucket.
- Current-source 10ms JIT attribution after the indexed pseudo fix:
  - artifact: `.tmp/current/youtube-current-jit-site-10ms.*`
  - `script#36 compile=1115ms`, `exec=17595ms`, `total=18710ms`.
  - function-level samples still cluster in top-level/default_kevlar_base setup (`ft=19093`, `28.3%`), generated RegExp/table setup (`ft=25350`, `12.2%`), and Polymer/custom-element metadata/class setup (`ft=1416`, `ft=24988 D`, `ft=20371`, `ft=45141`).
  - This run missed `JS_BASELINE_V4_TRACE_SITE_MARKERS=1`, so use the earlier site-marker run for concrete source-site names and include that flag in the next attribution pass.
  - The repeated-RegExp cache and Object.keys/Array.join experiments remain discarded; the unresolved question is whether the one huge unique alternation compile is seconds-scale, or whether the larger fix is metadata/call/property dispatch in Polymer setup.
- The latest committed generic runtime fix attacks a sampled `Map.set`/Polymer setup bucket:
  - Existing `Map`/`Set` had string-key indexes but object/function/array keys still used linear backing-array scans.
  - `WeakMap` already had an object-key index; the fix adds equivalent hidden object-index tables for ordinary `Map` and `Set`.
  - Validation passed: `dotnet build app/App.fsproj`, `--chrome-render-jsruntime-test` `378/378`.
  - Warm YouTube after the fix:
    - run 1: `elapsed=39.58`, `applyInlineScripts.done=32302ms`, `browse.renderFrameInitial=39131ms`, `script#36 exec=16546ms`.
    - run 2: `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`, `script#36 exec=16939ms`.
  - Caveat: live YouTube served different Kevlar bundle variants, so exact deltas are not a perfect A/B; still, this is a generic algorithmic fix tied to a sampled hot bucket and movement is seconds-scale.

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

### A13. Host immutable buffer chain graph

Status: verified source fix; no fresh live YouTube playback proof yet.

Hypothesis:
- The zero-copy byte path should be a graph of immutable host buffers, range views, and appends.
- The previous host chain avoided byte copies, but `slice` created new segment descriptors and `append` flattened child segment lists into a new flat chain.
- Keeping `SliceView` and `AppendView` nodes should preserve non-destructive composition through Blob/MSE paths until JS mutation explicitly materializes an ArrayBuffer.

Implementation:
- Replaced flat host-chain entries in `engine/SharedMemory.fs` with immutable graph nodes:
  - `SegmentList` for original host-owned immutable byte segments.
  - `SliceView` for range views over an existing chain.
  - `AppendView` for non-destructive concatenation of two retained child chains.
- `releaseImmutableBufferChain` now releases child chain references recursively.
- `immutableBufferChainByteAt`, `immutableBufferChainSegments`, and `readImmutableBufferChain` now traverse the graph.
- Native consumers such as MSE still receive `ArraySegment<byte>` lists and only copy when they explicitly request a byte array.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-uint8array` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-chain-decode` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-arraybuffer-mse` passed.

Read:
- This implements the requested append/subarray/slice graph at the host immutable-buffer layer.
- JS-visible ArrayBuffer state still uses hidden `arrayBufferHostChain/Offset/Length` metadata; mutation still goes through the existing materialize-on-write path.
- This is a generic zero-copy infrastructure fix, not proof that YouTube reaches `SourceBuffer.appendBuffer`.

### A12. Zero-copy `ArrayBuffer.prototype.slice`

Status: verified source fix; no fresh live YouTube playback proof yet.

Hypothesis:
- The zero-copy byte path must be a graph of immutable host chains, ranges, and appends.
- Typed-array `subarray`/`slice` already had partial host-chain support, but raw `ArrayBuffer.prototype.slice` was missing.
- Media parsers or Blob/MSE plumbing that slice raw ArrayBuffers could either fail outright or force flattening before append.

Implementation:
- Added `createJsArrayBufferSliceBuiltin`.
- Mutable backing Arr source:
  - clamps `start`/`end` and copies bytes into a fresh ArrayBuffer.
- Host-backed immutable source:
  - validates hidden `arrayBufferHostChain`, offset, and length metadata.
  - creates a new host-chain range with `browser_buffer_slice`.
  - stores the new chain metadata in hidden slots and leaves mutable `arrayBufferData` undefined until mutation.
- Installed the prototype method with `defineNativeBuiltinMethodProperty2`.
  - The first implementation used `JsEntityDef.methodBuiltin2`; that was wrong because it creates a plain function adapter and drops the receiver.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --run .tmp/current/arraybuffer-slice-smoke.js` returned:
  - `4:4:99:4:2:[object ArrayBuffer]:false`
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.
  - The test fetches host-backed bytes, slices the raw chunk buffer into head/raw/tail ranges, mutates the original and a slice, and verifies `Blob([head, raw, tail]).arrayBuffer()` sees the expected copy-on-write bytes while public implementation names stay absent.

Read:
- This closes a real zero-copy graph gap: raw ArrayBuffer ranges can now stay as host-chain views until mutation.
- This still is not proof of YouTube first decoded frame; next live work needs to rerun the watch page/media trace from this faster, cleaner byte path.

### A11. Host-backed `DataView.getUint8`

Status: verified source fix, playback still blocked later.

Hypothesis:
- The zero-copy fetch path wraps immutable host buffer chains in ArrayBuffers.
- YouTube's SABR/UMP media parser uses byte-level `DataView.getUint8` reads.
- `Uint8Array` indexing and `DataView.getUint32` already handled host-backed chunks, but `DataView.getUint8` did not; it could read missing `__arrayBufferData` and return zero.

Implementation:
- Updated `createJsDataViewGetUint8Builtin` so both fast slot layouts and the slow fallback read `__arrayBufferHostChainId`, `__arrayBufferHostOffset`, and `__arrayBufferHostLength`.
- When host metadata is valid and the byte index is in range, the builtin reads the byte through `browser_buffer_u8`.
- Preserved materialization-on-mutation behavior; this only fixes immutable reads before mutation.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused guard passed: `--dombridge-callback-surface-test fetch-host-backed-uint8array`.
  - The test now asserts `DataView.getUint8` on the original host-backed chunk and on a subarray-offset view, before and after indexed mutation materializes backing data.
- Broader suite passed: `--chrome-render-jsruntime-test`, `378/378`, elapsed `157.18s`.

Live YouTube result:
- Artifact: `.tmp/current/youtube-getuint8-media.*`
- Reached repeated `googlevideo.com/videoplayback` SABR/UMP fetch responses (`application/vnd.yt-ump`, including 771257-byte and 331086-byte bodies).
- Repeated MSE create/attach/play cycles continued.
- Still no observed `appendBuffer`, no `[media] mse-append`, and no decoded frame.
- Process exited with signal 11 after `150.79s`.
- This run is not a latency comparison: `applyInlineScripts.done=126091ms` due source/snapshot/tracing perturbation.

Read:
- This was a real generic zero-copy correctness fix and moves the suspected failure point later.
- Next playback work should instrument parser/reset behavior after host-backed chunk reads, with minimal tracing, and separately chase the signal-11 crash.

### A10. Bulk `Str.copy` lowering with LowCodeGen `MemCopy`

Status: verified for this commit.

Hypothesis:
- YouTube still spends most time executing `script#36`.
- Native perf with `JS_PERFMAP=1` showed `B_js_add_slow` as the top self bucket at `9.06%`.
- `js_add_slow` string concat allocates a flat destination string and calls `Str.copy` twice.
- The old `Str.copy` lowering emitted a W16 per-code-unit loop, so generic string concat/copy was much slower than necessary.

Implementation:
- Added LowCodeGen `LowBuiltin "MemCopy"` lowering to `rep movsb`.
- Preserves `RDI`/`RSI`; uses `RCX` as byte count and returns zero in `RAX`.
- Replaced `Str.copy` W16 loop lowering with UTF-16 payload byte address calculation:
  - `src + 4 + (srcOff << 1)`
  - `dst + 4 + (dstOff << 1)`
  - `byteLen = len << 1`
- Existing `Str.copy` call sites copy into newly allocated destination strings, so the non-overlap memcpy path matches current use.

Focused benchmark:
- before:
  - `append-small dt=1967ms`
  - `pair-concat dt=65ms`
  - `build-url-ish dt=41ms`
- after, hot, with discarded regex split-chain behavior removed:
  - `append-small dt=64ms`
  - `pair-concat dt=41ms`
  - `build-url-ish dt=31ms`
  - `/usr/bin/time elapsed=1.45`

YouTube result:
- First run after source change rewrote the QuoteLang runtime extension and is not end-to-end comparable:
  - artifact `.tmp/current/youtube-memcopy-warm.*`
  - `elapsed=96.68`
  - `setup=63127ms`
  - `applyInlineScripts.done=90733ms`
  - `browse.renderFrameInitial=95997ms`
  - `script#36 exec=13478ms`
- Comparable warm run:
  - artifact `.tmp/current/youtube-memcopy-warm2.*`
  - `elapsed=33.18`
  - `applyInlineScripts.done=28119ms`
  - `browse.performNavigate=30258ms`
  - `updateContent.layout=2078ms`
  - `browse.renderFrameInitial=32747ms`
  - `script#36 compile=1308ms`, `exec=13521ms`, `total=14830ms`, `lazyCompile=1991ms`
- Recent low-overhead warm comparisons:
  - `.tmp/current/youtube-map-object-index-warm2.*`: `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`, `script#36 exec=16939ms`.
  - `.tmp/current/youtube-perfmap-native.*`: `elapsed=40.16`, `applyInlineScripts.done=32990ms`, `browse.renderFrameInitial=38879ms`, `script#36 exec=17264ms`.

Validation:
- `dotnet build app/App.fsproj` passed after removing the discarded regex split-chain behavior.
- Focused concat smoke passed after removing the regex behavior experiment.
- Current-tree full app test passed `378/378`, elapsed `183.96s`.

Conclusion:
- This is a real generic seconds-scale improvement on the path from snapshot load to first render.
- This fix is scoped to `compiler/CodeGen/LowCodeGen.fs`, `compiler/QuoteLang/Compile.fs`, and notes.
- The dirty regex trace diagnostics and `.tmp` artifacts are not part of this fix.

### A9. Large alternation regex VM split-chain skip

Status: investigated; not a YouTube latency fix. Behavior experiment has been removed from source.

Hypothesis:
- The 10ms site-marker sampler repeatedly pointed at generated HTML entity setup in `script#36`, especially `Object.keys(...).join(...)` and `new RegExp(...)`.
- YouTube's huge entity alternation might be spending seconds either compiling or executing the regex.

Evidence:
- Exact extracted entity pattern:
  - length `18390`
  - pipes `2126`
  - exact `new RegExp(p, "g").test("&amp;")`: `183ms`
- Full isolated decoder before the VM experiment:
  - setup `344ms`
  - plain no-entity replace loop `205ms`
  - encoded replace loop `33331ms` for 100 calls
- Split benchmark before the VM experiment:
  - `testBig=13309ms`
  - `bigString=8095ms`
  - `bigCb=8099ms`

Experiment:
- In the regex VM `SPLIT` instruction, skip chained alternation branches whose first branch starts with consecutive literal `CHR` bytecode that cannot match the current string position.
- This preserves alternation order because it only skips branches proven impossible by their literal prefix.

Validation:
- `dotnet build app/App.fsproj` passed.
- Regex smoke passed for the exact large entity regex plus ordinary alternation, `?`, and `*` cases.
- Full app test passed: `378/378`.

Microbench result:
- Split benchmark:
  - `testBig=13309ms -> 2623ms`
  - `bigString=8095ms -> 1505ms`
  - `bigCb=8099ms -> 1516ms`
- Full decoder:
  - encoded replace loop `33331ms -> 7279ms`

YouTube result:
- Baseline artifact `.tmp/current/youtube-current-site-markers-10ms.*`:
  - `elapsed=40.97`
  - `applyInlineScripts.done=35864ms`
  - `browse.renderFrameInitial=40511ms`
  - `script#36 compile=1277ms`, `exec=18618ms`, `total=19895ms`, `lazyCompile=2950ms`
- Experiment artifact `.tmp/current/youtube-regex-splitchain-site-10ms.*`:
  - `elapsed=41.67`
  - `applyInlineScripts.done=36405ms`
  - `browse.renderFrameInitial=41168ms`
  - `script#36 compile=1356ms`, `exec=19177ms`, `total=20534ms`, `lazyCompile=3244ms`

Conclusion:
- The regex VM path is a real isolated pathology, but it does not materially move the current YouTube watch-page latency.
- Do not keep chasing generated HTML entity regex execution as the next YouTube lever without new evidence.
- The remaining high-leverage target is still coarse/native wall attribution inside `script#36` top-level/default_kevlar_base and Polymer/custom-element setup.

### A8. Map/Set object-key indexes

Status: committed as `29ae0bb Index Map and Set object keys`.

Hypothesis:
- The 10ms `script#36` sampler showed `Map.set`/Polymer setup as a concrete hot site.
- The collection runtime indexed string keys for `Map`/`Set`, but object/function/array keys still used linear scans over backing arrays.
- YouTube/Polymer setup commonly uses object/function keys in collection metadata, so ordinary `Map`/`Set` object keys need the same indexed path as `WeakMap`.

Implementation:
- Added hidden slots for `mapObjectIndex` and `setObjectIndex`.
- Reused `weakCollectionObjectKey` to assign stable hidden string keys to object-like values.
- `Map.get/has/set/delete` and `Set.has/add/delete` consult object-index tables after the existing threshold.
- Delete/clear rebuild or clear the object indexes like the existing string indexes.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--chrome-render-jsruntime-test` passed `378/378`, elapsed `97.85s`.
- Added regression: `strict v4 Map and Set object indexes track overwrite delete and GC`.

Measurements:
- First run after the source change rebuilt/saved the QuoteLang runtime extension, so end-to-end timing was not comparable:
  - `elapsed=102.65`, `setup=63312ms`, `applyInlineScripts.done=95015ms`, `script#36 exec=17187ms`.
- Comparable warm run 1:
  - `elapsed=39.58`, `applyInlineScripts.done=32302ms`, `browse.renderFrameInitial=39131ms`.
  - `script#36 compile=1249ms`, `exec=16546ms`, `total=17795ms`, `lazyCompile=1888ms`.
- Comparable warm run 2:
  - `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`.
  - `script#36 compile=1351ms`, `exec=16939ms`, `total=18290ms`, `lazyCompile=1932ms`.
- Baseline before this fix, after incremental lazy shape sync:
  - `elapsed=42.29`, `applyInlineScripts.done=33360ms`, `browse.renderFrameInitial=41827ms`.
  - `script#36 compile=1255ms`, `exec=18199ms`, `total=19454ms`, `lazyCompile=2034ms`.

Caveat:
- Live YouTube served different Kevlar bundle variants across these runs. Treat the exact delta as directional, not a perfect A/B.
- The fix is still worth keeping because it removes a clear O(N) object-key collection path and the measured warm page movement is seconds-scale.

### A7. Incremental BaselineV4 lazy shape-table sync

Status: committed as `ef83f92 Sync only new compile-time shapes`.

Hypothesis:
- BaselineV4 lazy callbacks compile small function bodies but repeatedly call `syncShapeTable`.
- `syncShapeTable` rewrites all managed shape descriptors in the compile registry on every sync.
- For YouTube, many lazy callbacks create only one new shape, so full-registry resync makes callback cost grow with total managed shapes.

Evidence:
- Warm split trace before the fix:
  - `script#36 lazyCompile=4299ms`
  - page lazy compile total `5559ms`
  - traced callbacks total `elapsed_ms=5394`, `compile_ms=1807`, `sync_ms=3390`, `install_ms=11`
  - largest callback `ft=19091`: `elapsed=1641ms`, `compile=1609ms`, `sync=20ms`, `install=11ms`, `childStubs=25254`
- Read:
  - Child-stub installation is not the big cost.
  - The repeated shape sync is the seconds-scale bucket.

Implementation:
- In `syncShapeTable`, compute `currentCount` from runtime `ShapeCount` at sync entry.
- Filter to `shapesToSync` where `shape.Id >>> 8 >= currentCount`.
- Assign overflow blocks and write descriptors only for `shapesToSync`.
- Keep `newCount = max nextCounter (max totalEntries currentCount)` so runtime allocation remains above managed shapes and existing overflow blocks remain retained.

Measurements:
- Refresh run with temporary split trace after the fix:
  - `script#36 compile=1181ms`, `exec=18252ms`, `total=19433ms`, `lazyCompile=1908ms`
  - page lazy compile total `2410ms`
  - traced callbacks total `elapsed_ms=1891`, `compile_ms=1766`, `sync_ms=19`, `install_ms=94`
- Warm no-trace run:
  - `/usr/bin/time elapsed=40.56`
  - `applyInlineScripts.done=33347ms`
  - `browse.renderFrameInitial=40157ms`
  - `script#36 compile=1327ms`, `exec=18082ms`, `total=19410ms`, `lazyCompile=1912ms`
  - page lazy compile total `2445ms`
- Final exact-source warm run after removing temporary split trace:
  - `/usr/bin/time elapsed=42.29`
  - `applyInlineScripts.done=33360ms`
  - `browse.renderFrameInitial=41827ms`
  - `script#36 compile=1255ms`, `exec=18199ms`, `total=19454ms`, `lazyCompile=2034ms`
  - page lazy compile total `2530ms`

Validation:
- `dotnet build app/App.fsproj` passed.
- `--chrome-render-jsruntime-test` passed: `377/377`, `/usr/bin/time elapsed=162.56`.

Next:
- Do not keep the temporary lazy split trace in source; the proof is captured here.
- Remaining candidates: the `~1.6s` `ft=19091` body compile and better attribution inside the remaining `script#36 exec`.
- Post-fix site-marker attribution still shows generated regex setup (`new RegExp(...)` and `Object.keys(...).join(...)`) as the largest concrete source region, but the one-pass `Object.keys` experiment in D18 did not move timing.

### A6. Large page-script parse-ahead for BaselineV4

Status: committed as `7d965c6 Preparse large page scripts`.

Hypothesis:
- YouTube's main page load still pays several seconds parsing very large classic scripts on the critical script-application path.
- The browser fetches all parser-blocking scripts before DOM/bridge setup, so large script parsing can be overlapped with other page setup and runtime snapshot load.
- The normal compiler can consume the exact same source string's parsed AST later, preserving script behavior.

Implementation:
- `BrowserApp.loadContent` clears any previous preparse map after script fetch, then schedules large non-module scripts.
- `Compile.preparsePageScripts` stores `Task<Result<Program, exn>>` by exact source string in a concurrent dictionary.
- `compileWithFunctionsCore` and browser `compilePageScriptCore` both call `parseWithPreparseCache`.
- Parser mutable temp/private-field state is now thread-local so concurrent parser tasks do not share counters/maps.
- Gate is default-on for large scripts with `JS_BASELINE_V4_PREPARSE=0` as the opt-out; default size threshold is `500000` chars via `JS_BASELINE_V4_PREPARSE_MIN_LENGTH`.

Measurements:
- Initial refresh after wiring page-script consumption rebuilt the runtime snapshot and is not end-to-end comparable, but proved cache consumption:
  - `b4-preparse consume len=2480425 wait=0ms completed=true`
  - `b4-preparse consume len=9807833 wait=0ms completed=true`
  - `script#23 compile=2676ms`, `total=3356ms`
  - `script#36 compile=1100ms`, `total=21896ms`
- Same-build warm A/B:
  - preparse disabled: `/usr/bin/time elapsed=48.27`, `applyInlineScripts.done=41225ms`, `browse.renderFrameInitial=47824ms`.
  - preparse enabled, no trace: `/usr/bin/time elapsed=43.97`, `applyInlineScripts.done=37281ms`, `browse.renderFrameInitial=43498ms`.
  - delta: about `3.9s` off inline script application and about `4.3s` off first render.
- Default-on warm run after snapshot refresh, without explicitly setting `JS_BASELINE_V4_PREPARSE`:
  - `/usr/bin/time elapsed=43.97`, `applyInlineScripts.done=37129ms`, `browse.renderFrameInitial=43499ms`.
  - `script#36 compile=1288ms`, `exec=20969ms`, `total=22258ms`, `lazyCompile=4243ms`.
- Main bundle:
  - disabled `script#36 compile=4048ms`, `exec=21021ms`, `total=25070ms`, `lazyCompile=4359ms`.
  - enabled `script#36 compile=1287ms`, `exec=20854ms`, `total=22142ms`, `lazyCompile=4209ms`.
- Player bundle:
  - disabled `script#23 compile=4405ms`, `total=5085ms`.
  - enabled `script#23 compile=3226ms`, `total=3917ms`.

False starts / caveats:
- First implementation only wired `compileWithFunctionsCore`; browser page scripts use `compilePageScriptCore`, so scheduled parses finished but were never consumed.
- `JS_BASELINE_V4_DEFER_BODIES=0` is not a substitute: it broke the player bundle with `push_catch references unknown handler continuation: K_B214$1` and only moved lazy cost into compile.
- This is not a complete page-load solution; `script#36 exec` remains around `20-21s` and lazy compile remains around `4-5s`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Default-on warm YouTube run completed with no script error.
- `--chrome-render-jsruntime-test` passed: `377/377`, `/usr/bin/time elapsed=159.51`.

Next:
- Use remaining attribution/code-cache work for the next lever; parse-ahead does not address the remaining `20-21s` `script#36 exec` or `4-5s` lazy-compile cost.

### A5. RegExp construction/compile attribution in `script#36`

Status: investigated; cache implementation reverted. See D13.

Hypothesis:
- The remaining warm latency is still dominated by YouTube's main Kevlar bundle.
- Site-marker attribution points at `new RegExp(...)` in the main setup path strongly enough to justify direct regex-compile measurement before any more small runtime cleanup.

Evidence:
- Latest clean source baseline after the custom-element registry fix:
  - `script#36 compile=3866ms`, `exec=20270ms`, `total=24136ms`, `lazyCompile=4209ms`
  - `applyInlineScripts.done=39761ms`
  - `browse.renderFrameInitial=46351ms`
- Opt-in site-marker run is not end-to-end comparable because marker/snapshot overhead was large, but it split `script#36` into concrete sites:
  - `script#36 compile=3745ms`, `exec=22204ms`, `total=25950ms`, `lazyCompile=5382ms`
  - top concrete site: `ft=25350 site=10`, `VarDecl[x=Call(Construct,false,Var(RegExp),2)]`, `20 samples / 9.1%`
  - nearby broad setup site: `Object.keys(...).join(...)`, `17 samples / 7.7%`
- The matching body dump builds a large entity-style regex:
  - `Object.keys(b7s).sort(...)`
  - `Object.keys(WjS).sort(...)`
  - appends `;` / `;?`
  - `new RegExp("&(?:" + V.join("|") + "|#[xX][\\da-fA-F]+;?|#\\d+;?)", "g")`
- Direct `regex_compile` trace on a warm YouTube run:
  - `/usr/bin/time`: `elapsed=47.47`, `user=55.97`, `sys=2.83`, `maxrss=2195132`
  - `script#36 compile=3811ms`, `exec=20737ms`, `total=24549ms`, `lazyCompile=4099ms`
  - `applyInlineScripts.done=40581ms`
  - `browse.renderFrameInitial=47019ms`
  - `script#36` regex compiles: `count=1462`, `repeat=1092`, `unique=370`, `totalLen=48679`, `maxLen=18390`, `maxPipes=2126`, `maxBcLen=49848`, `failed=1`, `probes=1552`
  - top repeated `script#36` patterns:
    - `count=494 len=6 flags=1 pipes=0 hash=0x6F63845230A9F146`
    - `count=347 len=7 flags=1 pipes=0 hash=0xFFEBCA46E0C204FC`
    - `count=94 len=17 flags=0 pipes=0 hash=0xBBF9A1DDBD9E7A15`
    - `count=44 len=4 flags=0 pipes=0 hash=0xD943FFFE2858E7DC`

Read:
- The hot `join` site is probably setup for a regex constructor, not the fix target itself.
- The direct counters made a generic RegExp compiled-bytecode cache worth testing, but that experiment did not move YouTube latency enough to keep.
- Repeated same pattern/flags are common, but the repeats are mostly small and cheap in aggregate.
- One/few huge unique alternation patterns are present, but the cache result makes RegExp less likely to be the next seconds-scale lever unless a separate timing probe proves the huge unique compile dominates.

Next probe:
- Do not pursue more RegExp work without direct timing for the huge unique compile.
- Prefer page-script compile/lazy-compile/code-cache work or better attribution inside the remaining `script#36` top-level setup.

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

Zero-copy view-graph target:
- Treat all immutable byte movement as views over a buffer graph, not as flat copied JS byte arrays.
- Base nodes are immutable host buffer chains.
- `subarray` is a range/view over the same ArrayBuffer identity and must alias the original.
- `slice` creates a new ArrayBuffer identity, but can physically be a range over the immutable backing until that new buffer is mutated.
- Append/concat is a non-destructive node over existing chains/ranges; it should not flatten unless a consumer requires contiguous mutable bytes.
- Reads should resolve through the graph; writes, DataView setters, or indexed mutation should materialize only the affected ArrayBuffer.
- `SourceBuffer.appendBuffer` should preserve chains/ranges through the JS/DOM boundary; long term, the decoder/MSE side should accept chain segments directly instead of copying into an intermediate `DataBuffer`.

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

### D18. One-pass `Object.keys` for ordinary objects removes the generated-regex setup cost

Status: discarded; source reverted.

Hypothesis:
- Post-`ef83f92` attribution still shows `Object.keys(...).join(...)` near the top of `script#36`.
- `obj_keys` currently scans shape properties once to count keys and again to fill the result array.
- For ordinary non-function objects, allocating `propCount + mapCount`, filling in one pass, and trimming length might remove enough work from YouTube's generated-regex setup to matter.

Evidence:
- Post-sync site-marker attribution:
  - instrumented run: `elapsed=44.77`, `applyInlineScripts.done=37119ms`, `browse.renderFrameInitial=44288ms`
  - `script#36 compile=1329ms`, `exec=20021ms`, `total=21351ms`, `lazyCompile=3136ms`
  - top concrete sites included `new RegExp(...)` at `10.1%`, `Object.keys(...).join(...)` at `8.9%`, and `Map.set` at `3.8%`.

Experiment:
- Added an ordinary-object fast path in `obj_keys`:
  - skip the count pass for non-function objects.
  - allocate an upper-bound array with `propCount + mapCount`.
  - fill eligible shape keys and dynamic-map keys once.
  - trim with `Arr.setLength`.
- Build passed.

Measurements:
- Warm run 1:
  - `/usr/bin/time elapsed=41.09`
  - `applyInlineScripts.done=33818ms`
  - `browse.renderFrameInitial=40678ms`
  - `script#36 compile=1412ms`, `exec=18237ms`, `total=19650ms`, `lazyCompile=1882ms`
- Warm run 2:
  - `/usr/bin/time elapsed=41.26`
  - `applyInlineScripts.done=33935ms`
  - `browse.renderFrameInitial=40783ms`
  - `script#36 compile=1284ms`, `exec=18369ms`, `total=19653ms`, `lazyCompile=1993ms`
- Committed incremental-sync baseline for comparison:
  - final warm `applyInlineScripts.done=33360ms`
  - `browse.renderFrameInitial=41827ms`
  - `script#36 total=19454ms`

Read:
- No clear win; script application and `script#36 total` were slightly worse.
- The first-render improvement is within page/load variance and not supported by the script-level timing.
- Do not chase `Object.keys` enumeration further without stronger timing proof.
- Source experiment was reverted and `dotnet build app/App.fsproj` passed afterward.

### D13. Generic RegExp compiled-bytecode cache removes a seconds-scale `script#36` cost

Status: investigated; source reverted.

Hypothesis:
- `script#36` compiled 1462 regexes, with 1092 repeated pattern/flag pairs.
- A generic cache of compiled RegExp bytecode could skip repeated `regex_compile` work while still allocating a fresh RegExp object per construction.

Change tested:
- Added a native bounded cache keyed by pattern code units plus parsed flags.
- Cache entries stored copied pattern code units and copied regex bytecode outside the JS heap.
- Cache hits allocated a fresh heap RegExp object and copied bytecode into it, preserving identity, `lastIndex`, source/flags, and expando behavior.

Validation:
- Build passed.
- Focused smoke passed repeated RegExp construction, object identity, independent `lastIndex`, source/flags, expandos, and repeated alternation matching.

Measurements:
- Pre-cache warm regex trace:
  - `script#36 compile=3811ms`, `exec=20737ms`, `total=24549ms`, `lazyCompile=4099ms`
  - `applyInlineScripts.done=40581ms`
  - `browse.renderFrameInitial=47019ms`
  - `regexCompile count=1462 repeat=1092 unique=370 maxLen=18390 maxPipes=2126 maxBcLen=49848 failed=1`
- Cache-enabled warm run after browser-extension snapshot was warm:
  - `/usr/bin/time elapsed=47.66`, `user=54.77`, `sys=2.74`, `maxrss=2198476`
  - `script#36 compile=3843ms`, `exec=21015ms`, `total=24859ms`, `lazyCompile=4308ms`
  - `applyInlineScripts.done=40165ms`
  - `browse.renderFrameInitial=47183ms`
  - `script#36 cache calls=1462 hit=1094 miss=368 insert=368 tableFull=0 arenaFull=0`
- Cache-disabled comparison on the same wrapper source:
  - `/usr/bin/time elapsed=48.57`, `user=56.33`, `sys=2.95`, `maxrss=2251788`
  - `script#36 compile=3910ms`, `exec=20881ms`, `total=24791ms`, `lazyCompile=4204ms`
  - `applyInlineScripts.done=41489ms`
  - `browse.renderFrameInitial=48107ms`

Read:
- The cache got real hits but did not reduce warm latency materially.
- Repeated regex compiles are not the next high-leverage fix.
- Reverted the cache implementation; keep only the attribution result.

### D12. `Array.prototype.join` fast path for dense string arrays fixes the hot regex setup site

Status: investigated; source reverted.

Hypothesis:
- Site-marker attribution showed a hot `Object.keys(...).join("|")` site feeding a large generated regex.
- A direct dense-string `Array.prototype.join` path might avoid enough temporary allocation/conversion to move `script#36`.

Change tested:
- Added a fast path to `method_arr_join` for dense arrays containing strings/nullish values after separator conversion.
- Kept generic behavior as fallback.

Validation:
- Build passed.
- Focused smoke matched current engine behavior.
- True warm YouTube after snapshot refresh:
  - `/usr/bin/time elapsed=46.87`
  - `script#36 compile=3896ms`, `exec=20361ms`, `total=24258ms`, `lazyCompile=4297ms`
  - `applyInlineScripts.done=39679ms`
  - `renderFrameInitial=46450ms`

Read:
- This is baseline/noise against the clean custom-element run (`script#36 exec=20270ms`, `renderFrameInitial=46351ms`).
- Reverted. The stronger lead is the following `new RegExp(...)` compile, not `join` itself.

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

## 2026-06-06 Dyn-Map Key Canonicalization

Status: fixed as a small generic cleanup; not the next big YouTube lever.

Change:
- On a successful `objDynMapGet` live-entry hit, if the stored bucket key is string-equal but not pointer-equal to the lookup string, rewrite the bucket key to the lookup string and record that canonical key as the last hit.
- This matches the existing own-dyn-map IC cache behavior and preserves JS semantics because object property keys are compared by string value, not string object identity.

Focused evidence:
- Reproducer: dynamic write with `String.fromCharCode(102, 111, 111)`, then repeated `Object.getOwnPropertyDescriptor(o, "foo")`.
- Before: `dynGet=20012`, `stringEq=20004`.
- After: `dynGet=20012`, `stringEq=3`.
- Warm loop stayed fast after refreshing the snapshot: `elapsed=1.48`.

YouTube evidence:
- Previous comparable hot-script run: `script#36 total=15074ms`, `exec=13753ms`, `stringEq=128770`, `navigate.done=30235ms`.
- After this fix: `script#36 total=15236ms`, `exec=13996ms`, `stringEq=128310`, `navigate.done=31291ms`.

Conclusion:
- This fixes a real pathological descriptor/dyn-map lookup case.
- It does not materially reduce current YouTube latency, so the next lever is still elsewhere in the `script#36` execution path.

## 2026-06-06 Shape Descriptor Hash Scan

Status: fixed as a generic descriptor/flags helper cleanup; not a material YouTube latency lever by itself.

Change:
- Removed backwards full string-compare fallbacks from shape descriptor scans in property flags / descriptor helpers.
- `Object.getOwnPropertyDescriptor` now hashes the lookup name and checks descriptor `NameHash` instead of comparing every descriptor name string on misses.
- This matches the rest of the runtime's shape lookup contract, where descriptor hashes are the primary property identity key.

Focused evidence:
- Reproducer: object literal with 30 fixed shape properties, then 200k missing `Object.getOwnPropertyDescriptor` calls.
- Before: warm `elapsed=5.33`.
- After: warm `elapsed=2.28`.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Descriptor/defineProperty smoke returned `2:true:true:true:2:false:false:false:true:2`, preserving existing flag behavior.
- `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed; warm browser snapshot loop returned to `elapsed=2.92`.

YouTube evidence:
- Previous comparable after dyn-map key canonicalization: `script#36 total=15236ms`, `exec=13996ms`, `navigate.done=31291ms`.
- After this fix: `script#36 total=15228ms`, `exec=14003ms`, `navigate.done=30863ms`.

Conclusion:
- Good focused cleanup, but current YouTube startup latency remains dominated by other `script#36` execution work.

## 2026-06-06 Descriptor No-Map Fallback Guard

Status: fixed as a generic descriptor/flags helper guard; focused win, not a material YouTube latency lever.

Change:
- `obj_get_prop_flags` now checks whether the object actually has a valid dynamic-map header before calling `objDynMapGetFlags` after a shape miss.
- `Object.getOwnPropertyDescriptor` now performs the same map-ref/tag guard before probing the dynamic map fallback.
- This keeps descriptor/flags misses on fixed-shape objects from doing a guaranteed-failing dynamic-map lookup.

Focused evidence:
- Reproducer: object literal with 30 fixed shape properties, then 200k missing `Object.getOwnPropertyDescriptor` calls.
- Before this guard, after the descriptor hash-scan fix: warm `elapsed=2.28`, with `dynGet=200007` and `dynGetNoMap=200000`.
- After: warm `elapsed=2.12`, with `dynGet=7`, `dynGetWithMap=7`, `dynGetNoMap=0`.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Descriptor/defineProperty smoke returned `2:true:true:true:2:false:false:false:true:2`.
- `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed; warm browser snapshot loop returned `elapsed=2.79`.

YouTube evidence:
- Previous comparable after descriptor hash scan: `script#36 total=15228ms`, `exec=14003ms`, `navigate.done=30863ms`, `flags get=277892`, `dynGet noMap=62790`.
- After this guard: `script#36 total=15190ms`, `exec=13826ms`, `navigate.done=30925ms`, `flags get=265430`, `dynGet noMap=62780`.

Conclusion:
- This removes a real local descriptor miss pathology.
- Current YouTube latency barely moves, so the next fix still needs to target a larger `script#36` execution bucket.

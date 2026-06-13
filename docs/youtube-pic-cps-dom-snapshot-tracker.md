# YouTube PIC / CPS / DOM Snapshot Tracker

Date: 2026-06-10

Goal: exercise the RIP-relative/PIC snapshot path on the deterministic YouTube replay, then rotate through the follow-up work without spending the whole session on one item.

## Workstreams

### 1. YouTube Replay As PIC Stress Test

Status: initial pass complete; follow-up needed for remaining full-extension relocations and media replay progress.

Command shape:

```sh
env JS_THIN_DOM=1 VID_TRACE_DECODE=1 JS_TRACE_MEDIA=1 BROWSER_TRACE_BROWSE_TIMING=1 \
  BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=25 \
  BROWSER_HTTP_TRACE_MODE=replay BROWSER_HTTP_TRACE_DIR=.tmp/http-trace-yt-thin \
  timeout 260 systemd-run --user --scope -p MemoryMax=24G \
  dotnet run --project app/App.fsproj --no-build -- \
  --browse "https://www.youtube.com/watch?v=dQw4w9WgXcQ" \
  --wait-video-frame 10000 --wait 0 --out .tmp/yt-pic-replay-render
```

Checks:
- No `[snapshot] relocated ... embedded JIT addresses`: not yet satisfied for the full thin runtime snapshot.
- No `HTTP trace miss`: satisfied in the warm replay.
- `--wait-video-frame` hits: not yet; warm replay still timed out at 10s.
- MSE append uses host chains: current code path is chain-shaped, but warm replay did not reach append.

Measurements:
- Cold local JS page rebuild after the PIC changes saved a base runtime snapshot of 39,961,136 bytes / 38.1 MB with zero relocations.
- The full QuoteLang/thin runtime extension snapshot is 122,639,647 bytes / 117.0 MB logical total. JIT code is 116.1 MB; runtime image heap/shapes are only about 0.9 MB.
- Fresh full-extension rebuild still reports 60 embedded JIT relocations. The first chain starts at `seg0+0x954BD3 -> seg0+0x25480A3` and then continues through thin-DOM function addresses.
- Warm YouTube replay loaded the snapshot, patched 66 process-local external call targets, and relocated 66 embedded JIT addresses. That is lower than the old large relocation story, but still not PIC-clean.

Code touched in this pass:
- `CodeBuffer` now tracks `MovAddressPatches`.
- `Jit.WriteCodeWithPatches` can rewrite `movabs reg, jitTarget` slots into RIP-relative `lea reg, [rip+disp32]` plus nops.
- B4 activation stubs now emit actual function addresses through `EmitMovAddrSlot`.

Next actions:
- Map the remaining 60 relocation source offsets to perf-map labels. They look like a small chain of activation/lazy function entry points, but they are not eliminated by the B4 activation-stub patch.
- Add a diagnostic mode in snapshot relocation scanning that prints nearest source and target labels. That should avoid guessing from raw segment offsets.
- Keep process-local external callback patching separate from embedded JIT-to-JIT relocations; external callbacks are expected to remain process-local.

### 2. CPS Machine-Code Bloat

Status: measured; first offender class identified.

Questions:
- Which CPS-generated functions dominate code bytes in the runtime extension and YouTube replay?
- How much of that is structural duplication from continuation labels, call wrappers, prologue/epilogue shape, or repeated root/safepoint code?
- What is the smallest local change that reduces bytes without destabilizing B4 or zero-copy media?

First measurements to collect:
- Top compiled builtins/functions by code size.
- Total JIT code bytes in base runtime and thin runtime extension.
- Byte-per-node / block count outliers from existing `jit-codegen` and label logs.

Measured from `.tmp/current_builtin_labels.out` as contiguous top-level function ranges in the base builtin batch:

```text
  1,941,739 bytes labels=12060 cont=12059 regex_compile$1
    431,913 bytes labels= 3981 cont= 3980 regexVmRun$1
    318,015 bytes labels= 2809 cont= 2808 loose_eq$1
    287,241 bytes labels= 3192 cont= 3191 num_to_str$1
    198,441 bytes labels=  667 cont=  666 js_add_slow$1
    195,965 bytes labels= 1665 cont= 1664 to_string$1
    187,684 bytes labels= 2089 cont= 2088 to_number$1
    179,102 bytes labels= 1196 cont= 1195 method_str_split$1
    139,964 bytes labels= 2801 cont= 2800 baseline_osr_snapshot7$1
    102,884 bytes labels= 1387 cont= 1386 str_match_re$1
```

The signal is structural: many functions have one continuation label per small statement/join and generate thousands of tiny blocks. Thin DOM cold compile was worse in aggregate: `quotelang-thin-dom-install` produced 73,011,207 bytes of code, 39,862 labels, and 88,386 blocks.

Next actions:
- Add the same contiguous top-level span report for runtime-extension thunks, not only base builtins.
- Attack continuation lowering/codegen duplication before hand-optimizing individual DOM APIs. The most likely wins are shared prologue/epilogue/root-safepoint stubs and avoiding emitted labels for empty or single-use joins.
- Be careful not to regress B4 page-script compile speed; this bloat is mostly QuoteLang/CPS runtime code.

### 3. DOM Install Into Base Heap Image

Status: assessed; feasible but needs a split between immutable DOM surface and per-document rebinding.

Question:
- Can the document/global/window DOM surface be fully installed once, then burned into the copyable heap template so per-document setup is mostly clone/reset work?

Initial hypothesis:
- Static constructors/prototypes/names are good candidates for the base image.
- Per-document host handles, wrapper caches, live document/body/html node ids, event queues, timers, observer lists, and media state probably need reset/rebind hooks after clone.

First checks:
- Identify what `installModernDomCore` still does on warm snapshot startup.
- Separate immutable JS surface install from per-document host state wiring.

Findings:
- `Program.runtimeImage` already captures heap/context/shape/validity bytes for new mutable JS worlds.
- Disk snapshots currently persist JIT code plus optional runtime-extension image, but `js/Runtime/Snapshot.fs` explicitly says the base disk snapshot does not serialize heap content, context bytes, shape table, or validity cells.
- Warm YouTube replay spends about 1.03s in setup before scripts: `applyInlineScripts.newWorld=985ms`, `installModernDomCore=1031ms`, `scriptHandles=1036ms`.
- The cold local JS page shows why this must be pre-baked: `installModernDomCore=68.5s` when it has to compile and save thunks; warm gets this down to about 1s but still runs per-document DOM installation.

Current per-document work in `installThinDomSurfaceWithRegisteredBuiltins`:
- Runs `quotelang-thin-dom-install` against the current heap.
- Calls `BridgeClass.syncAllocPtr`.
- Resets and activates `DomCommandRing`.
- Binds the page root and factory.
- Seeds `body`, `documentElement`, and `head` ids.
- Installs the script-attached hook for dynamic scripts.

Assessment:
- The static JS surface should move into a post-DOM runtime image: constructors, prototypes, globals, media/fetch classes, event classes, and immutable shapes.
- The per-document rebind hook still has to reset/reroot command ring state, host handles/factory, wrapper caches, live body/html/head ids, timers, observer/media state, and fetch queues.
- The likely design is a "browser document template image" captured after immutable DOM surface install, then a small per-document `rebindDocumentWorld` step.

### 4. Base Heap Image Shrink / Compression

Status: measured.

Questions:
- Is snapshot size mostly JIT code, runtime-extension heap/shapes, or serialized heap image?
- Can the on-disk image be compressed without hurting load-to-video latency?
- Can cold/warm snapshot omit or compact tables that are rebuilt cheaply?

First measurements:
- Current full thin snapshot size and `[snap-size]` sections after PIC changes.
- Compression ratios and decompression time for a representative snapshot.
- Runtime-extension thunk code/heap contribution.

Measured full thin snapshot:

```text
raw snapshot:        122,639,647 bytes
zstd -1:              8,284,799 bytes, compress 0.037s, decompress 0.034s
gzip default:        22,868,014 bytes, compress 3.373s, decompress 0.294s
```

Takeaway:
- Fast zstd is a strong default: about 6.8% of raw size and roughly 34ms decompression here.
- Gzip is not competitive for this path.
- Shrinking code is still important because mapped/executable JIT bytes dominate runtime memory, but on-disk snapshot size can be fixed quickly with zstd framing.

### 5. No-Network YouTube CPU Idle / Latency Segments

Status: measured; main idle path identified.

Questions:
- With trace replay removing network, which segments still wait or idle?
- What part of `browse.waitVideoFrame` is script execution, event-loop scheduling, MSE open/probe, decoder wait, or timer budget?
- Are there forced sleeps/timer waits left in the replay path?

First measurements:
- `[browse-timing]` segments from replay.
- `loadUrlIntoState.fetchBytes`, `applyInlineScripts.done`, `navigate.done`, `browse.waitVideoFrame`.
- Media append/decode timestamps around first frame.

Warm deterministic replay with `.tmp/http-trace-yt-thin`:

```text
loadUrlIntoState.fetchBytes       219ms
applyInlineScripts.newWorld       985ms
installModernDomCore             1031ms
applyInlineScripts.done          6658ms
loadContent.applyInlineScripts   6949ms
loadContent.parseExternalCss     7244ms
navigate.done                    7486ms
browse.waitVideoFrame           17498ms
browse.renderFrameInitial       18264ms
```

JS summary:

```text
classicScripts=50 chars=13,884,887 setup=1037ms compile=850ms exec=1843ms
lazyCompiles=2446 lazyCompile=341ms scriptTotal=2712ms processMessages=0ms lifecycle=38ms totalApply=6655ms
```

Media/network observations:
- No `HTTP trace miss` lines in the warm replay.
- The trace corpus has three `googlevideo.com/videoplayback` POST responses with `contentType=application/vnd.yt-ump`: 456,733 bytes, 456,733 bytes, and 902 bytes.
- Warm replay reached `[media] mse-create`, `[media] mse-attach`, and `[media] play`, but no `[media] mse-append` and no `[vid-decode]` frame lines.
- At timeout, a timer callback logged `fetch=1/0`; one fetch was still active and no completed fetch was pending.
- `browse.waitVideoFrame` is dominated by the explicit 10s polling wait after navigation, not CPU. The current no-network replay is therefore not yet a true "CPU-only to first video frame" trace.

Next actions:
- Rerun with `JS_TRACE_FETCH_PRIMITIVES=1`, `JS_TRACE_FETCH_RESPONSE_SUMMARY=1`, and `JS_TRACE_FETCH_REQUEST_SUMMARY=1` to see which fetch id remains active and whether UMP response delivery is blocked before JS consumption.
- Keep `JS_BROWSER_TRACE_YT_UMP_SOURCE=1` available for the next pass if fetch delivery completes but UMP parsing does not reach `SourceBuffer.appendBuffer`.
- If the goal is a fully deterministic video-frame benchmark, the replay harness should drive the exact same starting HTML and resource sequence and expose pending fetch/media state at timeout.

## Running Notes

- 2026-06-10: Base runtime-only snapshot after PIC work saved at 39,961,136 bytes / 38.1 MB with zero embedded JIT relocations. Load patched only process-local external targets.
- 2026-06-10: Fresh full thin snapshot rebuild still has 60 embedded JIT-to-JIT relocations. The first attempted fix covered B4 activation stubs but did not remove these remaining full-extension relocation chains.
- 2026-06-10: Warm no-network YouTube replay is 18.3s to initial render and times out waiting for video at 17.5s. Rough split: 7.5s navigation/setup/scripts/CSS, 10.0s explicit video-frame wait, 0.76s render/write PNG.
- 2026-06-10: Zero-copy constraint to preserve: fetch returns byte segments, wraps them in host-owned immutable buffer chains for JS, supports chain slicing/appending, and MSE append consumes `immutableBufferChainSegments` into decoder-owned buffers. Do not replace this with JS byte-array assembly.

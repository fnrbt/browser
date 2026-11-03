# Work status and queue

## Handoff, 2026-11-03 (paused at the user's request)

Master is green at 36a742dc + docs (every gate in CLAUDE.md; baselines there). All verification was done in clean
worktrees (`~/Dev/browser-verify`, `~/Dev/browser-verify2`), never in an agent's worktree. Merged 2026-11-02/03:
generational GC, raw-data payloads, faster promotion (3.3 ms/MiB), render batches 2-3, FCS backend scaling, thin-DOM
front-end fix, linear closure conversion, runtime snapshot built by the app build (first launch: seconds), the renderer
split (engine/ = VM corpus, host in engine/host; the whole layout engine on FCS at 97% of .NET), engine-in-VM step 1
(opt-in engine snapshot `-p:EngineSnapshot=true`, `App --engine-diff`), Rbt.Widgets 0.2.4 (PDF via Rbt.Pdf.Render).

Unmerged branches, each with its next step (WIP commits say more in their messages):

| Branch (worktree) | Tip | State and next step |
|---|---|---|
| `engine-vm-oracle` (browser-pkgs) | 0aee8a2e WIP | Oracle tooling done (`tools/engine-oracle-gate.sh`, page recorder; corpus in `~/Dev/engine-corpus`). Unbuilt change: 24 engine catch-alls let the VM's array-size error through (the CSS parser was silently dropping big stylesheets). Next: run `td/or/run3.sh` per the WIP message, fill allowlists, write the corpus hash manifest, isolate the Wikipedia stack overflow (223 KB CSS), then plan step 2 (script-free pages in the VM). Last run: sim 76/82 cases differ, lobste.rs 0 diffs, others differ. |
| `fcs-unicode-char` (browser-fcs) | d5d3603c WIP | Unfinished, unbuilt: Char/String classification and case functions Unicode-correct in the typed front-end (cause of all 152 Wikipedia `--engine-diff` diffs). Next: finish, BMP-wide sweep rows vs .NET, audit LayoutIntrinsics.fs for ASCII shortcuts. Based on c05a98cf: rebase onto master first. |
| (FCS, not started) | | `match s with "" -> ...` never matches in the VM (repro `emptyStringMatchBench`, kept out of the sweep table): most of the sim-suite oracle diffs. Wrong answer: priority with the Unicode fix. |
| `fcs-js-sep-2` (branch only) | be5846cc | FCS/JS separation families 6 and 7 done, not verified or merged; plan for 8-19 in docs/FCS-JS-SEPARATION-AUDIT.md. ClosureConvert.fs is this stream's file. |
| `gc-stress-2048` (browser-raw) | 04523810 WIP | Diagnostics only, do not merge. Repro `x2.js` fails at JS_GC_STRESS=1400; stale callee after one collection requested from `B_microtask_enqueue+0x369`. Next: run `pl.sh` with x2.js, disassemble the requesting call site. |
| `image-fsharp` (browser-img) | 4768a7ac | Rbt.Image replaces the Zig decoders; `decoder/` deleted, video unsupported until VA-API. Needs Rbt.Widgets 0.2.5 (below), then verification in a clean worktree (include stress gates and the full sweep) and merge. |

Package releases ready, in order (publish = tag push; confirm each on the feed before the next):
1. Rbt.Image 0.1.0 is on the feed (the user added rbt-image's Forge ref-action policy, 2026-11-03).
2. rbt-pdf branch `image-fsharp` (59bd55c): merge to master, tag v0.1.8 (Rbt.Pdf + Rbt.Pdf.Render on Rbt.Image, no native client).
3. rbt-widgets branch `image-fsharp` (3f34b3f): merge, tag v0.2.5 (depends on Rbt.Pdf.Render 0.1.8; Platform's decoder copy removed).
4. Browser `image-fsharp`: bump to Rbt.Widgets 0.2.5 (one line), build with `-p:RestoreNoHttpCache=true`.

Per-area detail lives in the documents named here; this file is the index and the queue.

The destination and the roadmap toward it are in `docs/ARCHITECTURE-BOUNDARY.md`; the roadmap's order overrides the queue below
wherever they differ. The collector measurement, FCS text throughput and the FCS / JS separation come before rendering fixes.

## Where each area stands

- **GC** (CLAUDE.md, GC section). Gaps 3 (unchecked allocation builders) and 4 (the dyn-prop side table, deleted) are
  closed; symbol keys already used an id, not an address (the 2048 note about them was stale). Managed code holding JS
  values across JIT calls has one helper, `Js.Runtime.Roots.withRoots`; trap mode at 4096 (cold start) on the DOM fixture
  and surface suites and on a lobste.rs browse finds no other site. Stress gate green at 4096, 16384, 65536; DOM leg green
  at 65536. 2048 and the DOM leg at 4096 fail as they did before this work: see the queue.
- **JS engine cleanup** (`docs/ENV-FLAGS.md`, Status section). The engine reads 250 environment flags, down from 370.
  Dead IR kinds, the contification pass, orphaned modules and microbenchmark instrumentation are deleted.
  Remaining: registered builtins nothing calls, and the 2026-05-26..06-08 special cases (DOM selector caches, custom-element caches, string-add fast paths) not yet reviewed.
- **Suspension** (`docs/SUSPENSION-DESIGN.md`). Generators and async run on baseline activations (S0-S5 done).
  Remaining: S6 (async generators, for await), top-level await.
- **FCS** (`docs/FCS-TYPED-FRONTEND-PLAN.md`, dated status section). The legacy untyped front-end is deleted (branch
  `fcs-legacy-delete`, B4); `sweep.sh` compares .NET with the typed front-end. Two rows are refused, loudly, as they
  always were: `environment-default` (Stopwatch) and `regex-replace` (Regex is JavaScript-domain builtins); the old
  sweep never counted them. `environment-default` is fixed (`fcs-text-speed`). Dictionary, HashSet and PhysicalHash are
  hash tables, Set and Map balanced trees; unicode-mini 79%, full-stack 28%, shaper parse rows 65%. Below target:
  bidi 28%, opentype-binary-reader 24%, opentype-font-load 17%.
- **Packages.** Rbt.EventLoop 0.2.0 (modules `Rbt.EventLoop.EventLoop` / `Rbt.EventLoop.WlCore`), Rbt.Widgets.Platform 0.2.0
  (assembly `Rbt.Widgets.Platform.dll`, so the browser no longer excludes its assets) and Rbt.Wisp 0.1.1 (package id Rbt.Wisp,
  namespace Wisp) come from Forge. The browser stays on Rbt.Widgets 0.1.1: a rbt-widgets v0.2.0 tag was pushed but its
  Rbt.Widgets publish did not appear on the feed (Rbt.Widgets.Platform 0.2.0 did); nothing here depends on it.
- **Shell port to Wisp.** The chrome strip is ported (f4e04252). Defaults taken: new widgets go into Wisp; the PDF
  viewer stays on Rbt.Widgets for now.

## Queue (known bugs and next work, roughly by priority)

0. Finish the branches in the handoff table above. After image-fsharp: the browser's platform/ duplicates
   Rbt.Widgets.Platform's windowing (X11/Wayland window and client, ShmBuffer; near-identical): take windowing from the
   package, keep only browser-specific media/WebRTC here. After stress-2048: the heap-layout audit and unification
   (docs/HEAP-LAYOUTS.md, one layout per purpose), which also lifts the 65,534-element array limit the VM engine hits on
   docs.python.org. Engine-in-VM continues per docs/ARCHITECTURE-BOUNDARY.md (agreed: script-free pages first; cutover
   at 1.25x of .NET).
   Rendering gap found by the image work: `<picture>` and `srcset`/`sizes` are not implemented (the `<img src>` is
   always used), so responsive images never pick a source and AVIF-first pages work only by accident.
1. GC: generational collector merged (e375b126), raw-data payloads (5b01dcc6). Next: incremental or idle full collection.
   Found and not fixed (all also on master before the gap work):
   - stress 2048: `function-length-with-defaults-and-rest` and `Map backed module registration stores derived class
     expression` fail with `Cannot read properties of undefined`; trap mode: a stale callee in `fn_apply` (CLAUDE.md).
   - DOM leg at 4096: `Scheduler-style timer callback drains hot job records within budget` exceeds `icSlow < 512`.
   - `js_add_slow_runtime` holds `pa` (a JS value) across `coerce_toPrimitive b`, which can call user code that collects.
   - `o[array] = v` stores under the key "" (and `Object.keys` of `{[[1,'b',true]]: 1}` is `[""]`, not `["1,b,true"]`).
   - Bounded raw bumps kept on purpose (their callers do not expect a collection): an object's first dyn map, a function's
     lazy `.prototype`. Hundreds in a row with no checked allocation between them eat into the 64 KB reserve.
2. FCS: the typed front-end refusals blocking IncrementalLayout (`render:flexCacheBench`); inline `ResizeArray` allocation
   and reads; `regex-replace` stays refused on purpose.
3. Cleanup: the remaining items in docs/ENV-FLAGS.md Status; `__forceMinorGC` is matched by name in BaselineV4.fs
   (against the names-opaque rule): replace it with a runtime builtin that collects.
4. Correctness, found and not fixed:
   - baseline: `-x` is computed as `0 - x` (so `-0` is `+0`); Proxy get traps ignored on named reads.
   - HL: arithmetic on an object calls `toString` but never `valueOf`; `-"1.25"` gives `-1` (`js_mul_slow` parses
     integers only); `Object.is` wrong for a computed `-0`; a getter read in a top-level loop gives `undefined`;
     `keyword-named-methods-and-properties` (an accessor named `get`) is an HL xfail.
   - repros still failing: `tests/repro/array-expando-lost-on-push-relocation.js`,
     `number-wrapper-object-valueof-crashes.js` (hangs), `string-to-number-long-digit-strings.js`.
5. Performance: primitive-receiver method calls about 12-20% slower than before the iterator work (cause not found);
   `concat` +18%, `'' + n` +7%; layout of react.dev (about 30 s).
6. Rendering: lobste.rs story titles overlap their tag badges and inline words run together (also on master before
   the package switch). react.dev's text (WOFF2 webfonts with the glyf transform,
   `tests/repro/react-dev/truetype-woff2-webfont-no-outlines.html`) draws in its own fonts since Rbt.OpenType.Core
   0.1.6 (branch text-core-packages).
7. Regex engine gaps (sticky flag, named groups, exec index/input); core-js still replaces 14 natives, mostly the
   RegExp family.
8. Suspension S6 and top-level await.

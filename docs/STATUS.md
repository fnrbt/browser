# Work status and queue

Handoff note, 2026-10-21. Work was wound down at the user's request; every branch listed below is merged into master
and every gate in CLAUDE.md was green on the merged result. Per-area detail lives in the documents named here;
this file is the index and the queue.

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

0. In flight 2026-11-03 (branches not yet merged): gc-promotion (promotion 5.4 -> 3.3 ms/MiB), fcs-text-speed (backend
   scaling: CpsOptimize trampoline, closure conversion 609 s -> 13 s), render-fixes-3, fcs-renderer-split (renderer
   types out of the VM corpus), thin-dom-startup (first page load spends ~4 min compiling the thin DOM), gc-stress-2048,
   image-fsharp (Rbt.Image replaces the Zig decoders; video unsupported until VA-API; docs/ARCHITECTURE-BOUNDARY.md).
   After image-fsharp: the browser's platform/ duplicates Rbt.Widgets.Platform's windowing (X11/Wayland window and
   client, ShmBuffer; near-identical): take windowing from the package, keep only browser-specific media/WebRTC here.
   Then the heap-layout audit and unification (docs/HEAP-LAYOUTS.md, one layout per purpose).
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

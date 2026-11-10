# Work status and queue

## Handoff, 2026-11-04 (paused at the user's request)

Master (this commit) is green: every gate in CLAUDE.md at its baseline, and after the last merges the combined master
was checked again (sweep rows=199 WRONG=0, repr 304 ok, test-cps 158). All verification is done in clean worktrees
(`~/Dev/browser-verify`, `~/Dev/browser-verify2`, both left detached at master), never in an agent's worktree. No job,
agent or headed browser of this stream is running.

Merged 2026-11-03/04: `image-fsharp` (d7f780b7: images decoded in-process by Rbt.Image, Zig decoders and video decoder
removed, img load/error events, broken-image alt text; on Rbt.Pdf 0.1.8 and Rbt.Widgets 0.2.5, both released);
`fcs-empty-string-match` (8096afba: FCS lowers `match s with "" ->` to `s <> null && s.Length = 0`, and the typed
front-end compared with null through str_eq; null strings in `=` and `compare` fixed too); `platform-dedupe` (1fa4f9b2:
windowing from Rbt.Widgets.Platform, platform/ keeps media and WebRTC); `fcs-js-sep-2` (5ddf0b10, separation families
6-7); `fcs-unicode-char` (bc51d7db: Char/String classification, case, Trim and ignore-case Unicode-correct; Wikipedia
Flexbox `--engine-diff` 0 of 10722 ops differ, VM 1.07x .NET).

Unmerged branches, each with its next step:

| Branch (worktree) | Tip | State and next step |
|---|---|---|
| `fcs-js-sep-3` (browser-sep3) | fd06504e | Separation families 8-11 (F# 803 -> 214, JS 1945 -> 1661 names in compiler/IR + CodeGen), master 84537dd6 merged in. Agent's checks: output-hash identical to master on all three legs, per-name builtin-query equivalence (759 names), conformance, HL, --test, test-cps 158, unicode + render sweep groups. My independent verification was stopped at the build: run the recipe below plus output-hash (master vs the test merge, identical on all three legs) and `repr-table.sh`, then merge. After merging, other worktrees may need `compiler/obj/Debug/net10.0/ref` and `refint` deleted (stale reference assembly after the LowIR renames). Next family: 12 (F# CSE rules in LowIROptimize). |
| `engine-vm-oracle` (browser-pkgs) | e6ffffce | Rebased on master; the oracle gate passes (`tools/heavy.sh -t 5400 -m 12 tools/engine-oracle-gate.sh`): sim 82/82 equal, corpus bbc / lobsters / mdn / wikipedia 0 ops differ (VM/.NET 0.6-1.1, cold .NET), react 2627 ops (compiler bug 2 below), github and python-docs allowlisted (65,534-element limit, fail loudly). Fixed: Wikipedia stack overflow (`@supports` split on a string array, see bug 1), catch-alls rethrow the VM capacity error. Agent ran --test and the full sweep (201 rows WRONG=0). My verification was stopped at the build: rerun build, conformance, --test, sweep, oracle gate in a clean worktree, then merge. Then step 2 (script-free pages in the VM). |
| `fcs-lower-ascii` (browser-low) | ce4997e9 WIP | String.ToLower/ToUpper(Invariant): one ASCII scan, 4 units at a time, unchanged string returned as is, else the Unicode path. tokenizeHtml typed/.NET 79.9% (master 71.1%, before the Unicode fix 76.4%; noisy machine). Verified: builds, unicode sweep group, lang gate. Next: full sweep, then merge. |
| `gc-stress-2048` (browser-raw) | 04523810 WIP | Diagnostics only, do not merge. Repro `x2.js` fails at JS_GC_STRESS=1400; stale callee after one collection requested from `B_microtask_enqueue+0x369`. Next: run `pl.sh` with x2.js, disassemble the requesting call site. |

FCS compiler bugs found by the oracle (repros in experiments/fcs-renderer/src/FSharpRenderFixesBench.fs on
`engine-vm-oracle`, WRONG today, kept out of the sweep table; each has the row line to add once fixed). Fix after
`fcs-js-sep-3` is merged (same TypedLower code):
1. `stringArraySeparatorSplitBench`: `String.Split(string[], options)` returns the input whole (TypedLower's Split passes
   the array where the helper expects a string, `charOrString args.Head`).
2. `floatParseInvalidBench`: float parsing is JS parseFloat-like: `Double.TryParse "100%"` is true with 100, `float ""` is
   NaN instead of throwing. react.dev: `<svg height="100%">` gets 100px.
3. `mathRoundMidpointBench`: `Math.Round(x, MidpointRounding.AwayFromZero)` compiles as `Math.Round(x, 1)` (the enum
   constant taken as digits): rgba alpha 0.7 gives 178, not 179.
Also open: typed `compare` of two strings where one is a proper prefix of the other gives the right sign, not .NET's
exact value; culture ignore-case compares fold to lower case (no collation); two off-by-default ASCII
`s.ToLower() = "lit"` rewrites (JS_FSHARP_STRING_EQ_LOWER_LIT_BUILTIN, JS_HL_LOWERCASE_LITERAL_TESTS); `s.Split()` with
no separators unverified. The VM's 65,534-element fixed-array limit (github CSS tokens, python-docs display list) goes
with the heap-layout unification (queue item 0).

Verification recipe (what each merge above went through). In `~/Dev/browser-verify` (or `-verify2`): `git checkout
--detach master && git merge --no-ff <branch>` (a test merge; never verify in the agent's worktree), print head and dirty
count at start and end, every step through `tools/heavy.sh` in the background, and STOP if the app build has an error
(otherwise the gates run stale binaries and look green). Steps: `dotnet build app/App.fsproj`; `python3
tools/lang-name-gate.py`; `--suspend-conformance-test` (and `SUSPEND_TIER=hl`); `--test`; `tools/gc-stress-gate.sh 16384`;
test-cps (build test-cps/Test.fsproj, then `JS_SNAPSHOT_AUTO=0 dotnet run --no-build --project test-cps/Test.fsproj`);
build experiments/fcs-renderer/FSharpLayoutCompiler, then `experiments/fcs-renderer/sweep.sh` (heavy.sh -t 10800 -m 10;
about 95 minutes, render:flexCacheBench alone about 5); `--browse` a page or two without script errors. For a mechanical
compiler change also `tools/output-hash.sh` on master and on the test merge, then `--compare`. For engine/ changes also
`dotnet build app/App.fsproj -p:EngineSnapshot=true` and `tools/engine-oracle-gate.sh` (once merged). For a visual change, a
headed screenshot (Xvfb :97, CLAUDE.md "Visual Bug Workflow"). Merge with `--no-ff`, results in the merge message.

Order when resuming: verify + merge `fcs-js-sep-3`, `engine-vm-oracle`, `fcs-lower-ascii` (each in a clean worktree,
each on top of the previous merge); then the three compiler bugs; then engine-in-VM step 2.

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

0. Finish the branches in the handoff table above. After stress-2048: the heap-layout audit and unification
   (docs/HEAP-LAYOUTS.md, one layout per purpose), which also lifts the 65,534-element array limit the VM engine hits on
   docs.python.org. Engine-in-VM continues per docs/ARCHITECTURE-BOUNDARY.md (agreed: script-free pages first; cutover
   at 1.25x of .NET).
   Responsive images (branch picture-srcset): `<img srcset sizes>` and `<picture><source>` select their source in
   `engine/ImageSource.fs` (x and w descriptors, `sizes` with media conditions and calc(), `type` support = what Rbt.Image
   decodes plus SVG, so AVIF sources are skipped). Selection runs when the box tree is built (the box's `src` is the
   chosen URL, so layout, paint and the DOM bridge's load all agree), with the layout viewport and the zoom as the device
   pixel ratio; a resize or zoom re-selects only where layout rebuilds the img box (no dedicated re-selection hook).
   `img.currentSrc` is not exposed.
1. GC: generational collector merged (e375b126), raw-data payloads (5b01dcc6). Next: incremental or idle full collection.
   Found and not fixed (all also on master before the gap work):
   - stress 2048: `function-length-with-defaults-and-rest` and `Map backed module registration stores derived class
     expression` fail with `Cannot read properties of undefined`; trap mode: a stale callee in `fn_apply` (CLAUDE.md).
   - DOM leg at 4096: `Scheduler-style timer callback drains hot job records within budget` exceeds `icSlow < 512`.
   - `js_add_slow_runtime` holds `pa` (a JS value) across `coerce_toPrimitive b`, which can call user code that collects.
   - `o[array] = v` stores under the key "" (and `Object.keys` of `{[[1,'b',true]]: 1}` is `[""]`, not `["1,b,true"]`).
   - Bounded raw bumps kept on purpose (their callers do not expect a collection): an object's first dyn map, a function's
     lazy `.prototype`. Hundreds in a row with no checked allocation between them eat into the 64 KB reserve.
2. FCS: (`render:flexCacheBench`, the whole layout engine, is green on master: about 5 minutes a run, most of a sweep's time.) Inline `ResizeArray` allocation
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

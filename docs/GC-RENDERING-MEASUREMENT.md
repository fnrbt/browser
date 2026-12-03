# Can the JS collector carry the rendering engine?

Roadmap step 1 of `docs/ARCHITECTURE-BOUNDARY.md`. Measured 2026-11-02 on branch `gc-pause-measure`, on a shared
10-core machine with 25 GiB of memory.

## Result

**No, not as a two-space copier.** It costs about 3 ms per MiB of live data, so a 16 ms frame holds 5 MiB of live data
at most, and a 4 ms share of a frame holds 1.2 MiB. A long Wikipedia article needs 17 to 271 MiB, depending on how lean
the engine's records become. A tuned copier would still take 1 ms/MiB.

**Recommendation: option (b), a nursery plus an old space, before DOM, style and layout move (roadmap step 5).** The
collector's dormant promotion path already gives 0.33 ms median nursery pauses with 500 MiB in old space, and it runs the
same graph 14 times faster overall. It is not ready to ship: it crashes with a 4 MB nursery (5 of 5 runs), and its dirty
card scan walks the old space linearly. Details under [Recommendation](#recommendation).

Two engine problems must be fixed before the move as well, whatever the collector: live data is 7 to 15 times what lean
records would need, and every layout pass reallocates everything.

## Method

| Part | How |
|---|---|
| Pause times | `JS_GC_PAUSE_LOG=<file>[,young=<MB>]` in `gc_collect_minor`. Clock stamps at each phase end, from a raw `clock_gettime` system call (`gc_clock`). One load per site when off. |
| Object graph | **FCS path**, not JS objects: `experiments/gc-measure/FSharpGcGraphBench.fs`. Packed records with root masks, cons cells, options and JS strings, in the shapes of the DOM, style and layout records. Maps are written as the sorted pair lists the VM's `Map` is. |
| Graph integrity | A checksum over the whole graph after the last collection. It was identical in all runs of a configuration, and identical between the copier and the promoting collector at 20 frames. |
| Collection frequency | `JS_GC_STRESS` sets the bytes between collections (16 and 64 MiB tested; pause does not depend on it). |
| Churn | Per round, 200,000 short-lived layout records, plus one mutated node spread across the heap. |
| Real pages | `BROWSE_GC_CENSUS` on `--browse`, .NET build. `experiments/gc-measure/VmCensus.fs` walks the live .NET objects by reflection and prices each one at its FCS layout. |
| Allocation | .NET bytes on the engine thread for one pass (`GC.GetAllocatedBytesForCurrentThread`). |

Pause results are 5 runs per configuration, median over all collections in a bin, plus the worst. Wall and thread CPU
time agree within about 1%, so machine noise is small; run-to-run spread of the top-bin median was under 2% (3.8% for one
text-heavy configuration).

The VM prices are a **model**: 8 bytes header plus 4 per slot (float and int64 take 2 slots), 16 per cons or `Some`, 32 per
`Map` entry, 4 + 2 per UTF-16 unit for strings. Immediates cost nothing. Objects are counted once, by identity. No real
page has run through the FCS build yet.

### Reproduce

Everything goes through `tools/heavy.sh`, in the background.

```
tools/heavy.sh -m 8 dotnet build app/App.fsproj
tools/heavy.sh -m 8 dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj
python3 experiments/gc-measure/gen-spec-page.py 5000 /tmp/spec.html
tools/heavy.sh -t 3000 -m 16 experiments/gc-measure/run-census.sh /tmp/gc-data /tmp/spec.html
tools/heavy.sh -t 10000 -m 8 experiments/gc-measure/run-matrix.sh /tmp/gc-matrix 5     # about 2 hours
python3 experiments/gc-measure/analyze.py /tmp/gc-matrix copier-text1 copier-text0 copier-text8 copier-int64 gen-young16 gen-young64
gcc -O2 -o /tmp/copier experiments/gc-measure/copier.c && tools/heavy.sh -m 4 /tmp/copier 100 6
```

Raw data is in `experiments/gc-measure/data/`: censuses, `matrix-tables.txt`, `matrix-runs.txt`, `pause-logs.tar.xz`.

## 1. Data volume

Counts are real; bytes are modelled in MiB. "VM" is everything the engine holds on the proposed heap: DOM, style sheet,
layout tree, layout cache and box map. "Lean" drops the layout cache and the computed-style Maps from layout, which is
roughly what packed style records would leave.

| Page | DOM nodes | Elements | Text nodes | Layout boxes | Text boxes | Distinct `Style` | VM | Lean | VM bytes per DOM node | Lean |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| lobste.rs | 2,207 | 833 | 1,374 | 1,481 | 847 | 132 | 8.9 | 1.1 | 4,232 | 509 |
| react.dev | 2,580 | 1,844 | 711 | 3,683 | 2,337 | 453 | 20.8 | 3.0 | 8,441 | 1,225 |
| Wikipedia, World War II | 32,805 | 16,865 | 15,922 | 44,952 | 33,596 | 1,644 | 270.6 | 17.5 | 8,650 | 560 |
| Synthetic spec, 13.8 MB | 590,610 | 277,548 | 313,062 | 2,933,331 | 2,683,213 | 39,971 | 761 or more | 445 | 1,351 or more | 790 |

The spec row leaves out the layout cache, because pricing it ran out of memory at a 14 GiB cap. With Wikipedia's ratio of
cache to layout it would add about 1.2 GiB.

Text runs: `InlineBox.TextRun` is not retained. It survives as the text boxes above, and as glyph runs in the display list
(1.4 million `DrawGlyphs` on the spec page). The display list is priced separately because it leaves the VM: 0.2, 1.0 and
573 MiB on lobste.rs, react.dev and spec. Wikipedia's priced at 0.0 in both census runs; I did not find out why, so
ignore that figure.

Where the bytes go:

- **`Map` entries dominate.** On Wikipedia 6.5 million entries take 208.6 of 288 MB (model bytes before the off-VM roots
  are removed). Every box carries its computed style as a `Map<string, Value>`.
- **The layout cache holds about 15 times the tree.** lobste.rs: 14,977 `MLayoutBox` for 1,481 in the tree. Wikipedia:
  682,132 for 44,952.
- **The DOM itself is small**: 9.1 MiB on Wikipedia, 3% of the VM total.
- **JS is small on these pages**: 0.13 MiB live on lobste.rs, 1.2 on react.dev, 0.15 on Wikipedia. It allocated 0.3 to
  4 MB during the load. JS-heavy applications were not measured.

### After the layout-cache and style-sharing fixes

Branch `render-fixes`, 2026-11-02, same census (`run-census.sh`, .NET build, same model). The fixes: the layout cache
hits in the app and keeps the computed box instead of a copy of its subtree; equal computed styles are one `Map`;
an element starts from an inherited base shared per parent; `::before` / `::after` and `:is()` stop creating a box
for every element on react.dev. Raw data: `experiments/gc-measure/data/after-render-fixes/`.

| Page | VM MiB before | VM MiB after | Layout cache MiB before → after | Cache boxes per tree box before → after | `Map` entries in the layout tree before → after |
|---|---:|---:|---:|---:|---:|
| lobste.rs | 9.1 | 2.3 | 5.3 → 0.8 | 9.1 → 2.3 | 80,579 → 6,709 |
| react.dev | 21.7 | 10.0 | 11.5 → 4.4 | 18.2 → 3.1 | 202,983 → 54,533 |
| Wikipedia, World War II | 270.6 | 42.5 | 167.9 → 23.0 | 14.2 → 2.6 | 2,770,779 → 64,651 |

One pass, median time and .NET bytes allocated on the engine thread, before → after:

| Page | Full relayout | Restyle 1 node | Restyle 20 nodes | Scroll repaint |
|---|---|---|---|---|
| lobste.rs | 524 ms, 522 MB → 256 ms, 121 MB | 563 ms, 522 MB → 222 ms, 120 MB | 546 ms → 218 ms | 11 ms → 15 ms |
| react.dev | 32.8 s, 27.3 GB → 2.6 s, 2.2 GB | 34.0 s, 27.2 GB → 0.73 s, 0.76 GB | 35.7 s → 2.0 s | 0.58 s → 0.65 s |
| Wikipedia | 68.7 s, 50.3 GB → 14.0 s, 10.8 GB | 59.0 s, 47.6 GB → 3.8 s, 4.0 GB | 58.4 s → 6.2 s | 3.2 s → 3.4 s |

lobste.rs restyles still cost about a full pass. Its style sheet has `:has()` rules; why a one-node change there still
reaches most of the page was not investigated. "VM" counts as before (DOM, style sheet, layout tree, layout cache, box map, display list).

## 2. Collection cost

### Pause against live set: the current copier

Median of 5 runs, milliseconds. Every collection in every bin exceeded both 4 ms and 16 ms.

| Live MiB | p50 | p95 | Worst | ms/MiB |
|---:|---:|---:|---:|---:|
| 10 | 30.7 | 40.0 | 62.9 | 2.98 |
| 51 | 152.8 | 182.3 | 259.9 | 2.99 |
| 102 | 309.5 | 367.9 | 510.9 | 3.03 |
| 204 | 614.1 | 772.3 | 861.7 | 3.01 |
| 510 | 1,502.5 | 1,566.9 | 1,633.7 | 2.94 |

It is linear: **pause = 0.3 ms + about 3 ms/MiB.**

| Effect | Measured |
|---|---|
| Records only, short ids as text | 3.16 ms/MiB (1,608 ms at 510 MiB) |
| Default text, 62 characters per node | 2.95 ms/MiB |
| Text-heavy, about 500 characters per node | 1.98 ms/MiB |
| 64 MiB between collections instead of 16 | Same (1,520 ms at 510 MiB) |
| First touch of to-space | Twice the warm pause (61.8 against about 31 ms at 10 MiB, page faults) |
| Empty heap | 0.3 ms: roots, nearly all the shape table |
| Real pages, forced collection | Roots 0.55 ms (lobste.rs) and 1.16 ms (react.dev); weak table 0.09 to 0.15; inline caches 0.2 on react.dev |
| Hand-written C copier, same kind of mix, -O2 (`copier.c`) | 1.0 ms/MiB at 100 and 500 MiB, 0.4 at 10. A bound for tuning, not this project's code |

The collector is compiled through QuoteLang and is 3 times slower than the C reference. Tuning is worthwhile but
cannot change the conclusion.

### Card table

The table exists but does nothing in this configuration. The old generation is empty (the heap is split into two
semispaces), so barriers filter every store and `dirty_cards` stayed 0 in copier runs. Card cost today is the barrier's
range check, which I did not measure separately.

With the promotion path on, across 5 runs of each nursery size:

| Item | Measured |
|---|---|
| Clearing cards | p50 0.5 µs, worst 3.5 ms (a dirty range of about 400,000 cards) |
| Dirty scan | **Linear in the old generation up to the highest dirty card.** There is no table of object starts, so one dirty card costs a walk of every older object |
| Dirty scan, one dirty card, 500 MiB old, 64 MiB nursery | 51 ms median |
| Dirty scan, 500 MiB old, 16 MiB nursery | p99 136 ms, worst 149 ms |

### How often collections occur

Bytes per pass on .NET. VM figures assume half the .NET size, because references are 4 bytes instead of 8 and headers
are 8 instead of 16; that factor is derived from the layouts, not measured.

| Pass | lobste.rs | react.dev | Wikipedia |
|---|---:|---:|---:|
| Full relayout, MB | 522 | 27,322 | 50,306 |
| Restyle 1 node, MB | 522 | 27,194 | 47,632 |
| Restyle 20 nodes, MB | 522 | 27,194 | 47,632 |
| Repaint on scroll, MB | 9.2 | 717 | 3,695 |
| Time of one relayout on .NET, ms | 524 | 32,849 | 68,684 |
| Time of one repaint on .NET, ms | 11 | 575 | 3,223 |

Repetitions: 3 relayouts, 6 of each restyle, 10 repaints in one process. Spec page: one repaint, 23.8 GB and 30.6 s.

- **Plain scrolling allocates next to nothing.** It only changes a transform; only pages with sticky elements or fixed
  backgrounds repaint.
- **The incremental layout cache never hits in the app.** The layout profile shows `cacheHits=0` with `layoutCacheIn=1779`,
  so restyling one node costs a full layout. Style takes 450 of 524 ms on lobste.rs. This is why the first two rows match.
  The cause is not investigated here.
- **No page used a real animation.** Restyle passes stand in for animation frames, and they are not representative
  until the cache works.

## 3. Frame budget

The copier, with the default 512 MiB semispace. Pause comes from the linear fit, scaled to each page's live set; collections
per pass come from the VM allocation above.

| Page | Live MiB | Pause | Collections per relayout | GC per relayout | Repaint: frames between collections |
|---|---:|---:|---:|---:|---:|
| lobste.rs | 8.9 | 27 ms | 0.5 | 13 ms | 114 |
| react.dev | 20.8 | 63 ms | 27 | 1.7 s | 1.4 |
| Wikipedia | 270.6 | 812 ms | 100 | 81 s | 0.14 (7 per frame) |
| Spec | 761 or more | 2.3 s or more | - | - | **Does not fit** |

The spec page's live data exceeds the 512 MiB semispace, so it ends the process (`FATAL: JS heap out of memory`). The heap
size is an `int`, which caps a semispace near 1 GiB; with the layout cache spec data cannot fit in that either.

If the records were lean, with no other change:

| Page | Lean MiB | Copier today | C-quality copier |
|---|---:|---:|---:|
| lobste.rs | 1.1 | 3.6 ms | about 1 ms |
| react.dev | 3.0 | 9 ms | about 3 ms |
| Wikipedia | 17.5 | 53 ms | about 17 ms |
| Spec | 445 | 1.3 s | about 445 ms |

**Largest acceptable live set with the copier: 5 MiB to use a whole 16 ms frame, 1.2 MiB to stay within a 4 ms share.**
The 4 ms share is my choice of "acceptable", since layout and paint need the rest of the frame. No page in the test set
qualifies today. Only lobste.rs would after slimming, and only if JS stays near zero.

## 4. Options

Pause figures are measured unless marked as estimates. Effort figures are my judgement, not measurements.

| | Pause | Cost in this codebase | Risk |
|---|---|---|---|
| **(a) Keep the copier** | 3 ms/MiB; 1 ms/MiB if tuned to the C reference. Wikipedia lean 17 ms at best; spec 445 ms | Lowest: days to weeks of collector tuning | Low risk, but it does not reach the budget on large pages |
| **(b) Nursery + old space** | Churn: **0.33 ms p50 at 500 MiB old**, unchanged from 10 MiB. Promotion 2.2 ms/MiB of survivors. Full old collection: copier cost, 3 ms/MiB, unless made incremental | Medium: see below | Medium: barrier coverage is unproven, and a crash exists |
| **(c) Non-moving old space** | Same nursery as (b). Old marking estimated around 1 ms/MiB, not measured; incremental marking could bound it | Highest: free-list allocation, a sweeper, fragmentation, a new marking barrier if incremental, and a different promotion path | High. It gives up the "everything moves" model that the rooting rules and gates are built on |
| **(d) Arena for layout data** | Removes layout from tracing. Wikipedia lean keeps 10 MiB of DOM and style: 30 ms under the copier, so not enough alone. Largest gain is avoiding promotion of replaced trees | High: layout is ordinary F#, so the compiler needs an allocation context and an escape check, and references out of the arena must stay valid | High: a reference escaping a reset arena corrupts memory, and nothing checks for it today |

### What (b) needs here

Rooting rules do not change: young objects still move and every root is still found the same way.

| Work | Why |
|---|---|
| Find and fix the 4 MB nursery crash, then gate on it | See below |
| Object-start table for cards | The linear dirty scan costs up to 149 ms |
| Old-space collection | The old space is never collected today. Start with the existing copy, at idle or on navigation |
| Stop clearing every inline cache per collection | Frequent nursery collections would keep ICs cold. Refill cost is not measured |
| Runtime image layout | A snapshot holds the default layout, so these runs needed `JS_SNAPSHOT_AUTO=0`, about 95 s of start-up |
| Heap sizing | The heap size is an `int`; the spec page needs more |
| Side tables | The dyn-prop table and shape table are scanned at each collection. 0.28 ms per nursery collection is acceptable; they should not grow |

### Measured promotion path

`JS_GC_PAUSE_LOG=<file>,young=<MB>` makes the existing path run: all survivors promote at first copy, and the old space is
never collected. Median of 5 runs.

| Nursery | Old MiB | Churn p50 | Churn p95 | Churn p99 | Worst churn | Promoting p50 | Worst promoting |
|---|---:|---:|---:|---:|---:|---:|---:|
| 16 MiB | 10 | 0.33 | 0.43 | 0.52 | 3.41 | | |
| 16 MiB | 104 | 0.34 | 20.0 | 24.8 | 35.4 | | |
| 16 MiB | 515 | 0.33 | 109.4 | 136.2 | 149.4 | 130 ms for 13.8 MiB | 268 ms |
| 64 MiB | 515 | 51.3 | 125.1 | 134.9 | 178.6 | 370 ms for 51.3 MiB | 561 ms |

- Pauses above the p50 come from the linear dirty scan. Each churn round dirties one node.
- Pure promotion is 2.2 ms/MiB (the first 20.6 MiB promoted in 44.8 ms, when the old space is still small). The 8 to 10
  ms/MiB of the "promoting" column includes the scan, because appending to the graph's array dirties a card at the end of old space.
- The 16 MiB nursery beats 64 MiB here because fewer of its collections find a dirty card, so most skip the scan.
- Total run: 20 s against 80 s for the 64 MiB copier and 153 s for the 16 MiB copier at half the frames, about **14 times
  faster** at equal frames in the pilot (19 s against 276 s).

**Open bug.** `young=4` crashes in 5 of 5 runs. Under `JS_GC_POISON=2` the fault is a read in `blockChecksum` through a
reference left pointing into the evacuated nursery, from an object in old space. So an old-to-young store went unrecorded,
or a dirty object was not rescanned. The F# field store does have its barrier; the root cause is not found. The 16 and 64 MiB
runs passing is not proof of safety, since they make fewer collections while a block is built.

### A warning about (b) on the current engine

The churn scenario has low survival. A relayout that replaces the tree does not: the new tree survives the nursery and
promotes, and the old one becomes garbage in old space. With 92 MiB of layout tree on Wikipedia, that is 200 ms of promotion
per relayout, and regular old-space collections. So (b) depends on working incremental layout and lean records.

### Off-heap text and images

| Measure | lobste.rs | react.dev | Wikipedia | Spec |
|---|---:|---:|---:|---:|
| Strings, MiB | 0.25 | 0.94 | 5.1 | 55 |
| Share of VM data | 3% | 5% | 2% | 7% |
| Share of lean data | 23% | 31% | 29% | 12% |

Strings copy at about two-thirds of the record cost per byte, so moving all text off-heap saves at most 20% of a pause on lean
data, and only under a copier. Under (b), old strings are not copied at all. **Text can stay on the heap for now.** It has
a real cost elsewhere: JS strings and DOM text would need a shared representation off-heap. Image and font bytes must stay off-heap, as
`docs/ARCHITECTURE-BOUNDARY.md` already says; the census confirms that decoded font tables otherwise appear in the graph
(3.0 MB of byte arrays on lobste.rs before they were excluded).

## Recommendation

**Build option (b) before DOM, style and layout move. Keep the copying old space for now, and leave (c) and (d) out.**

It must come first because the move would put 20 to 800 MiB behind a collector whose pause is 60 ms to 2.4 s, and it cannot
fit the largest case at all. Step 5 of the roadmap should depend on these exit conditions:

1. The promotion path passes with 4 MiB and 1 MiB nurseries, the conformance gate, and stress under promotion.
2. Dirty scan cost depends on dirty cards, not old-space size: under 1 ms with 500 MiB old.
3. Churn p99 is under 4 ms at 500 MiB old.
4. The engine fixes below are done, so survivors per frame are small.

Engine work that is required whichever collector is used, and can start now under the rules in
`docs/ARCHITECTURE-BOUNDARY.md`:

1. Make the incremental layout cache hit in the app path.
2. Stop the cache holding 15 times the tree.
3. Replace per-box computed `Map`s with shared packed records.

Revisit (d) if promotion stays above about 1.6 MiB per frame, which is the survivor volume a 4 ms pause allows at 2.2 ms/MiB.
Revisit (c) if old-space collections at idle prove too long or too frequent.

## What could not be measured

- **A real page through the FCS build.** It doesn't run yet, so all VM bytes are a model, and the 0.5 allocation factor is
  derived from layouts.
- **FCS allocation behaviour.** The .NET numbers contain all of today's inefficiencies, which the destination should not keep.
- **Real animation or JS-heavy pages.** No CSS animation scenario; no application-scale JS heap. JS live sets here are at
  most 1.2 MiB and any real one adds directly.
- **Lean allocation rates.** The lean sizes are computed by subtraction. No engine with these fixes exists.
- **Spec page**: layout cache size and relayout cost. Census limited by memory.
- **Page repetition.** Each census ran once per page. lobste.rs and Wikipedia were also run a second time, with the same
  allocation and similar times. Pass timings are repetitions in one process, not 5 separate runs: the 5-run rule was applied to the
  pause matrix and not to the censuses.
- **Costs of (b) on the mutator**: the barrier's cost per store and the inline-cache refill cost after each collection.
- **Old-space collection, (c) and (d).** Neither exists. Their figures are estimates.
- **Root cause of the 4 MiB crash.**
- **Real pause data during page load.** At 512 MiB per semispace no natural collection occurred on these pages; the only
  collection was the forced one at the end.

Status of the checks on this branch, with the hook off: `--test` sim 259/262, chrome 51/51, dom-fixture 10/13, storage 44/44,
jsruntime 434/436 (the known failures, exit 1); conformance total=857 pass=813 xfail=44, exit 0. Not run: GC stress gates, the
small-heap gate, HL tier conformance, the FCS sweep. The conformance summary printed `accessor-setter overflow=0`, where CLAUDE.md
says 2; this change does not touch that table, and it was not compared with master.

## The generational collector (branch `gc-generational`)

Option (b) as built. Facts of the design are in CLAUDE.md ("GC"); this section records what was found and measured.

### Layout and policy

`[context][nursery 0][nursery 1][old 0][old 1][permanent]`, one reservation (default 1960 MiB heap: two 16 MiB nursery
spaces, two 964 MiB old spaces, permanent space capped at 80 MiB so every offset stays a positive 32-bit number). Pages are
touched as they are used.

- **Nursery collection**: everything live in the nursery is promoted to the old space in use (no aging). Roots, then the
  dirty cards, then a Cheney scan over what was promoted. Nothing young remains, so every card is clean afterwards and the
  nursery the mutator allocates in next starts empty. The two nursery spaces alternate only so that poisoning and the trap
  mode have an evacuated space to protect.
- **Full collection**: when a nursery collection would take old space past `GcOldLimit` (or one is requested: the runtime
  image capture, `Compile.forceFullCollection`), the old space in use is condemned too and everything live is copied to the
  other old space. Afterwards `GcOldLimit = live + max(live, 32 MiB)`, capped at the space; the evacuated space is given
  back to the system (`madvise(MADV_DONTNEED)`, `gc_release_range`), poisoned (`JS_GC_POISON=1`) or made inaccessible (`=2`).
- **Large objects**: a block that does not fit the nursery after a collection (`AllocBytes`: arrays, strings, argument
  lists) is allocated in old space (`gc_old_alloc`); the collection before it knows the size (`GcPendingLarge`) and runs as
  a full one if old space would not have room. No room after that: the catchable RangeError, as before. Live data that does
  not fit an old space: `FATAL: JS heap out of memory` (exit 134).
- **Remembered set**: a card byte per 512 bytes of heap and a summary byte per 2 MiB, both set by the write barrier.
  A nursery collection reads the summary, then only the cards under a set summary byte, so its cost follows the dirty cards.
- **Object maps of old space**: a bit per 8 bytes where an object starts, and per card the reference of the object over
  the card's first byte. Written when an object is promoted or allocated in old space. A dirty card is scanned through
  them, clipped to the card: no walk from the start of old space, no object size read from a header (an array's length
  changes in old space), and a large array is not scanned whole for one dirty card.
- **Inline caches**: a nursery collection keeps them; it empties only a cache that holds a young cached value (the value of
  an inherited property). A full collection empties all of them, as every collection did before.
- **Runtime image**: captured right after a full collection, so it is old space: the bytes, their object maps, the nursery
  empty. A new world starts with clean cards and the image's maps.

### The 4 MiB nursery crash: cause

Not a missing barrier on the F# path. The old dirty-card scan walked old space object by object, sizing each from its
header. When an array in old space grows, its old copy becomes a forwarding stub (tag 7) and the forward reference
overwrites word +4, which held the array's capacity; the stub then reports `8 + length * 4` bytes instead of
`8 + capacity * 4`, and the walk lands in the array's unused capacity. Every dirty object after that point was never
rescanned and its old-to-young references went stale. Found with the new verifier (`JS_GC_VERIFY=1`): at the second
collection of the graph bench it stopped on a word that is no header, just after the stub at heap offset 0x8014D8 (header
00274207, length 39, size computed 168). The same walk had blinded the first verifier, which therefore reported no stale
reference. Fix: the object maps above. Nothing walks old space by object sizes any more: the dirty-card scan and the verifier go
through the start bits and the cover table, a full collection and a nursery collection scan only what they copied (sizes
read at copy time, from objects the mutator is not changing), and the runtime image is raw bytes plus the maps. So the
stub is left as it is: its slotCount is the array's length, which is what code that meets an unforwarded stub reads (a
version that wrote the capacity there was tried and dropped).

Regression test: `tests/gc-small-heap/old-to-young-stores.js` (stores of every kind into old objects, pushes that relocate
an old array). On the verifier-only commit (98a68ea8) under promotion it fails with "Uncaught JavaScript exception".

### Store paths and their barrier

| Store path | Barrier | How it is enforced |
|---|---|---|
| Optimizing tier and runtime builtins: generic LowIR `Store` / `HeapStore` of 32 or 64 bits | Five-byte direct call to a non-collecting leaf shared within the emitted code blob | Same slot/value checks and both card marks. No call for statically exempt stores (such as a tagged non-reference, a literal address, or the collector's own stores). The leaf moves with its callers when restoring a snapshot. |
| CPS closure construction | No barrier per capture for closures up to 4096 bytes | One checked nursery allocation; captures are rooted for the check and initialization cannot collect. Larger closures use `AllocBytes`, which may return old space, and ordinary barriered stores. Later mutations are ordinary stores in both cases. |
| 64-bit stores (two slots, or a raw word) into old space | Marks the card when the target is old, whatever the value | Same; conservative |
| F# pack inline emitters (`fsharp_private_field_set_unchecked`, `fsharp_array_set`) | `storeBarrierBytes` on the slot | Hand-emitted; the Smi variants store no reference |
| QuoteLang `writeBarrier` calls in builtins (about 70) | No card marking; kept as a rooting hint | The store after each carries the barrier. The call is what made the stored value a reference by use (it read `heapBase + value`); now it stores the value into the reference-mark context slot. Turning it into a no-op left values unrooted (the conformance case `symbol-tostring-literal-across-a-call` failed under stress: a descriptor built with a stale value) |
| Hand-written card marking in builtins (`maybeMarkWrite*`, 3 copies) | Removed | Same |
| Baseline tier (BaselineV4): named-write IC hit, global named-write IC hit, array element write (small and large), closure environment slot write | `storeBarrierBytes` after the store | **Had no barrier at all before.** `tools/gc-store-lint.sh` fails on any 32-bit store whose base is not RBP/RSP/R13/R14 without a barrier or a reason |
| Baseline / adapters: stores into objects bump-allocated by the same code with no safepoint since (object literals, rest arrays, argument arrays, environments, accessor and proxy argument arrays) | None needed (young) | Marked `// gc-store: fresh`, checked by the lint |
| Baseline: generator state words, coroutine suspend kind | None (Smi) | `// gc-store: smi` |
| Activations copied to the heap (`coro_save_frame`, QuoteLang) | Barrier by construction | |
| `MemCopy` (`rep movsb`) | Only string bodies | No references copied |
| Managed writes into the heap (`Heap.AllocRaw` users, `BridgeClass`, `RuntimeWorld`) | None needed | They initialize objects they just allocated, with Smis or immediates; an allocation the nursery has no room for goes to old space (`Heap.AllocOld`) with the object maps updated |
| Managed caches holding references (name tables, prop-name string cache) | n/a | Permanent-space strings; not changed |
| Native tables holding references: shape descriptor names, accessor-setter overflow, native roots, context slots, DOM weak table | Roots or weak, scanned by every collection | Unchanged; the shape table scan is about 0.3 ms per collection |
| Inline caches | Cached inherited values: a nursery collection empties a cache that holds a young one | `holdsYoung` in the collector |
| Snapshot / runtime image | Captured after a full collection: no young objects, no dirty card | |

### Reference-preserving 32-bit conversions

The raw-integer analysis must propagate reference use through both `(x << 32) >> 32`
and `(x << 32) >>> 32` in 64-bit LowIR. The conversion result preserves the reference's
low 32 bits; the left-shifted intermediate does not. Propagation therefore connects
the result directly to the original input, not to that intermediate. Integer-only
uses and unrelated shifts remain raw.

This omission surfaced in `proxy_prepare_set_call`: target and handler loads were
recognized references but excluded from the final bitmap as raw integers. Collection
while allocating the call package left stale arguments for the style setter.
The signed and unsigned regressions in `LowCodeGenGcBitmapTests.fs` force collection,
then compare the converted reference against a separately rooted original before
reading its payload. Both pass, as does the full `test-cps` run. Production lifecycle
revalidation is tracked separately in `docs/STATUS.md`.

### Other places that assumed a two-space heap

Found and fixed, each with the case that showed it:

- `gc_addr_to_ref` (re-deriving raw addresses across safepoints) took any address above the allocation pointer as "not an
  object"; old space lies above the nursery. Now it recognizes old-space addresses.
- `fn_apply` and the call adapters rejected a callee or an argument array above the allocation pointer (TypeError on every
  call after the image moved to old space). Their bound is the end of the heap now.
- `AllocPtrSet`, `Arr.finish`, `Str.finish` and the in-place array growth of `arr_push` and friends moved the allocation
  pointer to the end of an old object. `AllocPtrSet` now ignores an end in old space.
- In-place array growth relocated every array in old space on every write (`aligned > allocEnd` is always true there): a
  quadratic loop under stress (the conformance case `holey-array-concat-relocates-past-32768-elements` timed out). An old
  array now grows in place within its capacity.
- `js_object_get_own_property_descriptor` built the descriptor next to a target in old space (`target + 512`), in old space.
  Its values are now read before the descriptor is built, and its reference parameters are declared.
- The element write of `obj_set_by_val` extended an array in place when its end was not below the allocation pointer:
  for an array in old space that overwrote the next object.
- `a.length = n` compared with the nursery size (a RangeError past 4 M elements with a 16 MiB nursery); now with old space.

### Raw payloads (branch `gc-raw-data`)

The backing store of an ArrayBuffer is an array of Smi-encoded bytes. Three of its four allocators wrote `mkSmi byteLength`
at +4, which is the capacity word of a small array and the raw `Length` of a large one (65535 elements or more), so a large
backing store reported eight times its length: the collector read 8n slots, past the array into the next objects (a
`Uint8Array(66000)` made one run read 559,291 array elements against 31,040 for the same script without it; in the 4 MB
small heap the test ended with a segmentation fault). `Arr.createRaw` writes the array header with magic 0x44; gcScanObject
skips such an array, `gcIsValidForwardableHeader` accepts it, and its size is that of any array. The three allocators no longer
write +4 (as `arr_alloc` already said). Not changed: a box holding an interior address (the verifier's other false positive)
is still read as a reference; that needs the type of the boxed variable in the compiler.

Gates on gc-raw-data (on master e375b126): conformance total=862 pass=818 xfail=44; HL pass=404 xfail=453 skipped=5; `--test` sim
275/275, chrome 51/51, dom-fixture 10/13, storage 44/44, jsruntime 434/436; gc-store-lint green; stress gate status 0 at 4096,
16384 and 65536, and at 16384 with 4 MiB and 1 MiB nurseries; DOM stress gate (65536) status 0; small-heap gate 13/13; test-cps 0 FAIL;
FCS sweep rows=181 green=179 typed-FAIL=2 WRONG=0; `--browse` lobste.rs, HN, react.dev and Wikipedia World War II with no script errors.

### Measured (graph bench, 500 MiB live, 2026-11-02)

`experiments/gc-measure/FSharpGcGraphBench.fs`, n = 1005020 (the matrix's `gen` configuration), heap 1400 MiB, one run per
nursery size on the shared machine; checksum 2514927506560 in every run, the same as the matrix's copier and promotion
runs. Pauses from `JS_GC_PAUSE_LOG` (the log now has a `full` column and `promoted` instead of `live`), collections with
400 MiB or more in old space. "Churn" = less than 0.5 MiB promoted.

| Nursery | Churn p50 | Churn p95 | Churn p99 | Churn max | Promoting p50 (MiB promoted) | Card scan max | Wall |
|---|---:|---:|---:|---:|---:|---:|---:|
| 4 MiB | 0.35 ms | 0.49 | 0.59 | 0.74 | 18.4 ms (3.4) | 0.08 ms | 21.1 s |
| 16 MiB | 0.34 | 0.42 | 0.51 | 0.52 | 79.7 ms (13.8) | 0.12 ms | 20.3 s |
| 1 MiB (before the collector fix below) | 0.34 | 0.51 | 0.60 | 5.24 | 7.5 ms (0.8) | 5.5 ms | 31.0 s |

- **Targets**: churn p99 under 4 ms with 500 MiB old: 0.59 ms (was 136 ms). Card scan under 1 ms with 500 MiB old: 0.12 ms
  at most (was 149 ms). The 4 MiB nursery crash: gone, and the bench runs clean under `JS_GC_VERIFY=1` with 4 MiB and
  1 MiB nurseries (n = 1002020; at full size the verifier's walk of 500 MiB per collection takes longer than the bench's
  15-minute limit).
- **The floor is the roots** (0.28 ms p50: the shape table's descriptor names, the context slots, the root frames).
- **Promotion costs about 5.5 to 6 ms per MiB**, against the 2.2 measured for the old promotion path: every promoted
  object now sets its start bit and, when it crosses a card, the cover entries, through three context loads. Not tuned.
  A frame that promotes 3.4 MiB still takes 18 ms.
- **Full collections cost about 4.6 ms per MiB** (2.1 s for 460 MiB), at the points where old space doubled. They are
  where the 16 ms frame is lost on a page that keeps growing; they run only when the limit is reached.
- The first version marked a card for every word the collector itself copied (its local functions had the barrier):
  942,617 dirty cards and 1.4 s for the nursery collection after a full one. Fixed before the numbers above.

### Promotion speed (branch `gc-promotion`)

Promotion cost 5.4 ms/MiB and a full collection 4.8 against the old copier's 3 (graph bench, n = 1003020, 100 MiB, 16 MiB
nursery, thread CPU time per MiB promoted; the bench is the F# graph of `FSharpGcGraphBench.fs`, records with root masks).
Where the time went: `perf_event_open` is not allowed here (`perf_event_paranoid` 4), so `tools/gcsample` samples the
instruction pointer with SIGPROF (`LD_PRELOAD=libgcsample.so`, `GCSAMPLE_OUT`; `report.py` names JIT functions from
`JS_PERFMAP=1` and annotates the disassembly). The collector's own code is what the code generator makes of it: every
intermediate value goes through a frame slot (`mov [rbp-x], rax` / `mov rax, [rbp-x]`), every call pushes its arguments
(`gcScanObject` takes 11), and the register saves around a call cost more than a short body. Of the samples in the collector,
`gcForwardVal` took 45% (two thirds of them stalls: the header load of the object being copied, a cache miss, and the first
stores into old space), `gcScanObject` 40%, `gcObjectSizeAt` and the header validity check 12%.

What was changed, each step measured (promoting / full ms per MiB, three runs each, the spread between runs about 0.1):

| Step | Promoting | Full |
|---|---:|---:|
| Before (ece4131e) | 5.43 | 4.81 |
| Object maps built in the Cheney walk instead of per forwarded object; slot loops test the range before calling; common kinds first in the size dispatch | 5.13 to 5.42 | 4.7 to 4.95 |
| Transparent huge pages for the heap (`madvise(MADV_HUGEPAGE)`; `JS_HEAP_THP=0` turns it off) | 4.5 to 4.8 | 4.05 to 4.45 |
| `gc_next_ref` (hand-assembled slot filter with the aggregates' root mask), `gc_copy` (hand-assembled word copy), `gc_prefetch_range` (the referents of the objects copied since the last request, up to 2 KiB ahead of the walk, are prefetched) | 4.06 to 4.10 | 4.09 to 4.19 |
| The Cheney walk handles objects, closures, property arrays and F# aggregates inline (one header decode, no `gcObjectSizeAt` / `gcScanObject` call) | **3.31 to 3.37** | **3.25 to 3.33** |

Tried and dropped: a `rep movsb` copy and a per-object prefetch pass before the slot loop (inside the loop the prefetches are
issued just before the first use, so they overlap only the misses of one object: no gain over the plain loop). The
lookahead has to be several objects ahead of the walk, which is what the Cheney queue offers.

500 MiB (n = 1005020, heap 1400 MiB, one run per nursery, collections with 400 MiB or more in old space), 16 MiB and 4 MiB
nurseries, checksum 2514927506560 as before:

| Nursery | Churn p50 | p95 | p99 | max | Promoting p50 (MiB promoted) | ms/MiB | Card scan max | Full ms/MiB | Wall |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 16 MiB | 0.31 ms | 0.35 | 0.47 | 0.47 | 44.3 ms (13.8) | 3.29 | 0.03 ms | 3.21 | 16.7 s |
| 4 MiB | 0.30 | 0.32 | 0.34 | 0.44 | 10.7 ms (3.4) | 3.18 | 0.01 ms | 3.19 | 17.7 s |

Before, in the same bench: 79.7 ms for 13.8 MiB and 18.4 ms for 3.4 MiB promoted (5.5 to 6 ms/MiB), a full collection of 460 MiB
2.1 s (now about 1.5 s), wall 20.3 s and 21.1 s. Promotion is within 1.1 times of the old copier's 3 ms/MiB, and a full collection
now costs what a promotion does: they are the same code.

Not changed: the roots (0.28 ms p50), the dirty-card scan, the order objects are copied in. Every hand-assembled helper
is used only with `JS_GC_VERIFY` off (the verifier's per-slot checks live in the general path), so the stress gate also runs
with `GC_STRESS_VERIFY=0`.

Gates on gc-promotion (on gc-raw-data, which is on master ece4131e): conformance total=862 pass=818 xfail=44; HL pass=404 xfail=453
skipped=5; `--test` sim 284/284, chrome 51/51, dom-fixture 10/13, storage 44/44, jsruntime 434/436; gc-store-lint green; stress gate
status 0 at 4096, 16384 and 65536, at 16384 with 4 MiB and 1 MiB nurseries, and with the verifier off at 4096 and 16384; DOM stress
gate (65536) status 0; small-heap gate 13/13; test-cps 0 FAIL; FCS sweep rows=182 green=179 typed-FAIL=3 WRONG=0 (the new typed
refusal, `render:fontSizeCanonicalBench`, came with the render-fixes row, not with this branch); `--browse` lobste.rs, HN,
react.dev and Wikipedia World War II with no script errors.

### Mutator cost of the barrier

- `--jsruntime-test` wall time, three runs each on the shared machine: 41.1 / 35.9 / 41.7 s on gc-generational, 56.4 /
  43.5 / 37.6 s on master (f2562017). The spread between runs is larger than any difference.
- Store microbench (2 million named stores on the baseline tier, `wb.js` in the session notes): a Smi into an old object
  1220 ms, a young object into an old object (the marking path) 1412 ms, a Smi into a young object 1214 ms. The checks cost
  nothing measurable next to the baseline tier's named-store path; the marking path about 16% of it here.
- Inline caches: a nursery collection keeps them. The jsruntime IC counter test that exceeded its bound under
  `JS_GC_STRESS=4096` because every collection emptied the caches (`computed-write`) now passes there; only the two
  named-write ones that fail without stress remain.

### Gates on gc-generational (rebased onto master f2562017)

Conformance total=861 pass=817 xfail=44; HL pass=403 xfail=453 skipped=5; `--test` sim 274/274, chrome 51/51, dom-fixture
10/13, storage 44/44, jsruntime 434/436; test-cps exit 0; stress gate status 0 at 4096, 16384 and 65536, and at 16384
with 4 MiB and 1 MiB nurseries (verifier on); DOM stress gate (65536) status 0; FCS sweep rows=163 green=155
typed-FAIL=8 WRONG=0; `--browse` lobste.rs, react.dev and a Wikipedia article with no script errors; small-heap gate 12/12
after `global-object-dictionary-grows-past-the-reserve` went from 30,000 to 12,000 globals (its README says why: an
old space of a 4 MB heap is 1.75 MB, a semispace was 2 MB).

## Value kinds (branches typed-lowir-2 to typed-lowir-7)

GC roots moved from usage inference to kinds stated where values are made; since typed-lowir-7 the kinds
decide alone (the last section). A LowIR register is `VReg = { Id; Kind; Source }`: Kind Value / Ref / Int /
RawAddr / Float. Up to typed-lowir-6 Source was Stated or Assumed, a stated kind decided whether the register
was a root and an assumed one was left to the usage inference of LowCodeGen (`computeKnownRefVRegs`,
`computeRawIntegerVRegs`, "references by use"); `JS_GC_KIND_CHECK` compared the two. The sections below are
that history.

What states a kind (typed-lowir-5):
- Layout fields. `StructField.Kind`: a field marked `[<Js.IR.StructLayout.TaggedValue>]` holds a tagged value,
  every other integer field an integer. Typed reads state it (field pointers carry it as `TFieldPtr`, a one-field
  struct its field's, the JsObject / JsPropsArray / JsArray accessors their field's, a header word Int). The raw
  runtime reads shape PropCount / Flags, the large array layout's length and capacity and the regex capture
  positions (`RegexCapture`) through layouts; the `and 0x7FFFFFFF` read masks of dd397258 are gone.
  RuntimeContext marks its root fields; `Builtins.contextRootSlotNames` is derived from the marks.
- An 8- or 16-bit load is an integer; `heapRef abs` (and every heap reference the QuoteLang compiler makes) is a
  reference; an integer width conversion keeps its operand's kind; in the GC-managed QuoteLang mode an int64 /
  int32 is an integer.
- The kind is on the binder: an `Ident` carries the kind of what it binds (a function definition's name: what calls
  return), and every renaming pass keeps it (`Ident.renamed`); there is no table of kinds by name. ClosureConvert's
  closures and boxes are Ref, and a typed alias of an untyped temporary gets a register of its own.

Kind checker, cold runtime (live-at-safepoint registers that disagree with the inference):

| | kind Value/Ref, not rooted (assumed) | kind Int, rooted (assumed) | stated, disagreeing |
|---|---|---|---|
| typed-lowir-4 (master 1c41daba) | 127 | 799 | 0 |
| typed-lowir-5, kinds in a global table (IdentKinds) | 110 | 239 | 0 |
| typed-lowir-5, kinds on the binders | 94 | 239 | 0 |

Stack maps: 7638 maps, root slots 45959 -> 45933.

Gates on typed-lowir-5 (f6446652): conformance 891/850/41; HL 436/448/2 fail/5 skipped; `--test` sim 333/333,
chrome 58/58, dom-fixture 9/13, storage 44/44, jsruntime 440/443; stress gate 4096, 16384, 16384 with the verifier off
and 16384 with every 4th collection full: conformance identical, jsruntime status 1 only from `strict v4 named read
IC caches prototype dynamic-map fields`; small-heap 16/16; test-cps 0 FAIL; FCS sweep 237 rows 0 WRONG
(regex-replace refused); repr-table 304 ok; engine oracle sim 82 + corpus 7, 0 failing; trap mode (4096)
`--dom-fixture-test` no fault, 8/13 as on master (the lifecycle reclaim count differs under forced collections there
too); lang-name gate no worse than master.

What typed-lowir-6 states:
- `Val` is a type of its own (compiler/QuoteLang/Val.fs, namespace Js.QuoteLang; QuoteLang.Val and
  Js.Runtime.Context.Val are aliases of it): a struct over int32, `int32 v` / `int64 v` / `uint32 v` its
  bits, `Val bits` to state that bits are a JS value, no arithmetic or ordering (a tag test is
  `int32 v &&& 7`). QuoteLang tracks it as a 32-bit value and states it a JS value; `Val bits` binds an
  identifier stated Value. `load32i` returns a Val stated Value; `load32int` reads a 32-bit integer
  (header words, slot indexes, flags, counts, capacities, shape ids, bytecode lengths); `store32i` takes the
  raw int32 word; `mkSmi: int32 -> Val`, `decodeSmi: Val -> int32`; JsObject.propsRef and
  JsForwarding.forwarded return Val.
- int64 / int32 are integers in every QuoteLang mode. The raw runtime's JS values are Vals: the builtin
  stubs of js/Runtime/Builtins.fs, the parameters the old `referenceParameterDeclarations` list declared
  (deleted, with BuiltinMetadata.declareReferenceParameters), the coercion group, and every local the
  checker found held across a collecting call. A builtin's parameters carry their kinds
  (`QLang.parameterIdent`); the JsHeap value constructors are bound to identifiers stated Value.
- The checker also counts registers live across calls of functions and addresses that may collect (it
  missed loose_eq holding its first operand across a user valueOf). Run it against the pure use inference
  (`JS_GC_ROOTS_BY_USE=1 JS_SNAPSHOT_AUTO=0 JS_GC_KIND_CHECK=2`; the normal run's inference already reads
  stated kinds); `=2` names each register by its source identifier.

Kind checker against the pure use inference, cold runtime (typed-lowir-6, 433574b4):

| | kind Int, inference roots | kind Value, inference does not | assumed Value, not rooted | assumed Int, rooted |
|---|---|---|---|---|
| step 2 (raw runtime typed) | 27 | 149 | 26 | 0 |

The 27 are integers the inference over-roots (shape ids, JSON positions, bytecode lengths, flags, an
address, readOwnRawSlotValue's int64 sentinel holder, the date runtime's month); the 149 are JS values the
inference left unrooted (results of obj_get_by_name / hidden_slot_get / prototype lookups, conversion
temporaries). Normal run: root slots 45933 (master) -> 45948 (step 1) -> 46026 (step 2), verify errors 0.

What is left before the inference can go:
- 05bc9793 states the result kinds of builtin names (QLang.builtinNameIdent) and of callIndirectN
  (an integer, by the marker's type); 19 assumed results are left, CallIndirect / JsCallIndirect
  results the CPS pipeline makes (JS values).
- The front-ends other than QuoteLang state no kinds: the FCS front-end (TypedLower: it knows its
  value shapes, `shapeIsGcRoot`, and marks reference values through the context slot instead), the HL
  tier (JsIRToHL), the F# pack and test-cps's hand-written LowIR. Letting every kind decide (assumed
  ones too) passed the runtime gates but failed 8 test-cps tests (integers became roots), so the
  inference stays the fallback for assumed kinds until those front-ends state theirs.
- The use fallback for assumed kinds (LowOp results, internal temporaries), computeKnownRefVRegs,
  computeRawIntegerVRegs (which also still overrides stated roots in the stack maps), the QuoteLang
  reference-parameter marks (`markReferenceParameters`, `writeBarrier`'s mark store, the coercion
  group's `referenceMarkOffset` stores) and the array-header write masks (`arrayIntField`).
- Layout fields that hold JS values are int32 with `[<TaggedValue>]`; typing them `Val` would let a
  field read's F# type state what the layout states.

### typed-lowir-7: the kinds decide, the inference is gone

Every register's kind is stated by its creator (`KindSource.Assumed` is deleted; Source is Stated, or Pending
until a label is built) and a register is a root exactly when its kind is Value or Ref (`isRootReg`). A register
no one states a kind for is a compile-time error (`LowerToLowIR.unstated`, `LowIR.primResult`). Deleted:
RootKindTable and `JS_GC_ROOTS_BY_USE`, the parameter / return / label root inference
(`inferFunctionRootInfo`, `externalBuiltinParamRoots`), `computeRawIntegerVRegs` (`JS_GC_RAWINT`),
`computeKnownRefVRegs` and `AddrAnalysis.KnownRefs` (`JS_GC_KNOWNREFS`, `JS_GC_HEAPNODE_REFS`), the unrooted-value
lint, the QuoteLang reference-parameter marks (`markReferenceParameters`, the `writeBarrier` marker, the coercion
group's mark stores, `RuntimeContextLayout.ReferenceParameterMarkSlot`), the `arrayIntField` masks, and
TypedLower's `markReferenceValues`.

What states the kinds that were left to the inference:
- A sized integer operation's result is an integer; every load states its kind (`LoadKind` has no width default:
  QuoteLang markers their F# result type, internal tag / length / byte reads Int, function-pointer cells RawAddr).
- QuoteLang: a call of a builtin or a closure is bound to an identifier stating what its F# type holds
  (`stateCallResult`; calls of local functions keep their tail position and take the function name's kind);
  builtin results the compiler uses internally are bound with `statedJsValue`; host builtins return tagged values;
  Smis (`mkSmi`) and `Val` conversions are JS values; `Ptr` / `Arr` / nativeint are addresses; records and tuples
  heap references; opaque host handles integers.
- The HL tier (JsIRToHL) states every identifier a JS value and binds builtin results.
- The FCS front-end states binders, parameters and function names from their value shapes.
- Passes: ClosureConvert, which turns a call of a known local function into a call of its closure, puts the
  function's result kind (its definition's name) on the closure-call node (`EInternalClosureCall` /
  `EPlainClosureCall` carry `result: ValueKind voption`; `callResult`): the call stays where it is, a tail call
  stays one, and no later pass has to recover the callee. CoreToCFG's call temporaries rename the called
  function's name (a call by name) or state the node's result kind (a closure call); assignment temporaries
  rename the assigned variable, discarded results are Int (nothing reads them), the inline-dispatch return value
  renames the function. Linearity's call-result temporaries rename the continuation's parameter; CpsEmit's
  escaping-continuation call result renames the function; HLToCore's thrown value is Value. A call of a function
  VALUE whose target no definition names states its result at the call site (FCS `closureValueCall`, QuoteLang
  `stateCallResult`). (The first version followed callees through closures, boxes, environment slots and lifted
  bodies in CoreToCFG, `collectFunctionBindings`, and closure variables in LowerToLowIR, `ClosureFunctions`; it
  missed calls through a box loaded from an environment slot, which ClosureConvert makes for captured sibling
  closures: 15 FCS sweep rows and the engine snapshot were refused. Both are deleted.) The closure environment
  (`Ident.closureEnv`) is stated a reference: a function lambda-lifted out of a closure-converted body receives it
  as a capture parameter, which had no kind (two more render rows). The FCS front-end states what the engine
  snapshot left unstated behind those errors: the call of the module's saved entry closure (the entry's result
  kind) and the JS interop builtins whose metadata states no result (`javaScriptValueBuiltin`: js_not, js_in,
  load_global_this, runtime_length, ...).
- A box (ClosureConvert, for a variable an escaping closure assigns) has one 32-bit slot that the collector traces
  as a JS value. A variable stated Int / RawAddr / Float that a pack does not tag (the F# pack tags raw floats) is
  a compile-time error when it is boxed (`wrapBoxInit`): its bits would be truncated, and a multiple of 8 would be
  traced as a reference. The one case in the runtime, the count in `chainToTextAndRelease`
  (BrowserNetworkRuntime.fs, twice), is now a tagged value.

Checks that replace the inference: `JS_GC_KIND_CHECK` / `JS_GC_VERIFY` report a register stated Int / RawAddr /
Float that is live across a safepoint and used as a reference (heap load / store operand, `x + heapBase`, a
builtin's reference argument, a copy into a register stated a JS value, a root parameter of a callee).
`JS_GC_VERIFY` also makes the collector check every stack-map root: a tag-0 value in the nursery or old space
(outside the nursery evacuated by the previous collection) must start an object (FATAL reason 10). An object this
collection has already copied, reached first from another root (a deeper root frame holding the same reference),
starts with the forwarding marker; the check follows it and tests the copy's header (`gcRootStartsObject`). Without
that, the generator activation in `resume` (CoroutineRuntime.fs), copied through the resumed body's root frame,
was reported as 0x3E98 (gc-root-3e98). The use check found two
groups of mis-stated values in the runtime while the inference still rooted them (Smis built with integer
operations and passed as JS values; `Val (int32 x)` whose binder the CPS passes dropped): both are stated now;
cold runtime: 0 use errors.

Stack maps (cold runtime): 7638 maps, root slots 46026 (master) -> 46314 (Smis and other tagged immediates now
stated JS values are roots; an integer that the inference rooted is not).


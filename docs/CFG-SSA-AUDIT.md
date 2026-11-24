# CFG and SSA algorithmic audit (x64)

Scope: `CoreToCFG.convert` through `CpsEmit.emitFunction` / `emitMain`, including exception edges. Reference is `8d1d20f75f`, which already includes pruned SSA and the LowIR liveness worklist. Parser, HL-to-Core and downstream CPS/LowIR optimization are not covered. Synthetic workload sizes below describe input shape, not timing thresholds. Timings are machine-dependent; output size and repeated graph visits are more useful regression signals.

| Pass | Result | Evidence / remaining bound |
|---|---|---|
| Core → CFG: captures and reachability | Propagate lifted captures back through caller edges; enqueue reachable closures rather than sweeping every function; flatten sequence prefixes. | One capture shared along a 256-function chain: 795 MB → 4.35 MB allocated. A dense graph with overlapping captures can still propagate accumulated sets repeatedly; this is not a general linear-time bound. |
| Core → CFG: ordinary control and expression evaluation | Use explicit work stacks, preserving evaluation and join order; track try/control depths rather than recomputing lengths. | Blocks and try formerly overflowed at depth 1,024; nested arithmetic at 2,048. Flat statements and wide argument lists scaled with emitted statements/atoms, not quadratically. |
| CFG assembly | Construct the reachable graph and compute predecessors once; index definitions once in SSA, not before pruning. Hash distinct handlers, keeping existing order and edge multiplicity. | On one block with 256/512/1,024 distinct handlers, the old deduplication needed 32,640/130,816/523,776 comparisons. Reachability no longer uses the native call stack. |
| Dominators / frontiers | Lengauer–Tarjan on compact reachable DFS indices; stop a frontier walk when an earlier walk for that join already covered its ancestors. | On 1,024-block fan-in, the old immediate-dominator solver took 1,049,600 ancestor hops. Frontier traversal took 524,800 visits for linear-size output; it now takes 2,047. Explicit frontier output itself can be large. Production entries have no predecessors; testing arbitrary entry backedges requires care because SSA has no synthetic preheader. |
| SSA placement / renaming | Index definitions and upward-exposed uses once. Skip liveness if there is no candidate frontier; otherwise query liveness at join entries on a compressed CFG. Rename iteratively, undoing local pushes on exit; propagate dead-phi liveness using a worklist. | No-join chains emit zero phis even with many live variables. An `n`-way join with `n` genuinely live phis needs `n²` edge arguments: the 256-way case emits all 65,536. Removing that output would be incorrect. |
| SSA → CPS readoff | Determine sibling dependencies from actual incoming edges and dominance intervals, not repeated whole-subtree scans. Preserve sibling tie order and cycle fallback. Remove the unused loop-header scan and the escape pass that had no possible seed. | On a 4,097-block comb, 838 → 14 ms; `D(D+1)` subtree visits became `2D` incoming edges. A separate regression checks handler scope on an exception-only edge. |


The local-function capture path was tested separately from top-level lowering. It previously still overflowed at 16,384 nested operand nodes after the first control-stack fix. Its expression collectors now use an iterative traversal and the 16,384-node case completes. This is not a claim that every compiler pass handles arbitrary nesting. A separate, unconfirmed correctness risk from inspection: `maxMakeClosureCapsTerm` returns zero rather than descending through some control forms (e.g. block/loop/try). No source-level miscompile was demonstrated for that observation.

`CoreToCFG` now collects captures and outgoing definite bindings in the same
iterative walk. A journal restores bindings at loops and joins. Only definitions
introduced on both paths survive a join; catch parameters and local function
names are not outgoing definitions. A nested function still sees bindings
definitely established by its `letrec` continuation. No definition-only walk
of the preceding subtree is needed.

On a nested sequence/block prefix growing from depth 256 to 512, the former
analysis allocated 48.7 → 213.6 MB; the new one allocated 148 → 304 kB.
Across 929 AVIF units the entire Core-to-CFG pass fell from 1.280 to 0.816 s
and from 1.292 GB to 382 MB. Definition 317 alone fell from 161 to 74 ms
with the same 17,404 function blocks. The native unit payloads matched; cold
compile averaged 16.73 → 16.54 s in two runs per version, a difference
smaller than the spread of the reference runs.

## Per-variable liveness across two joins

A nested-if CFG can have an inner join that does not dominate a read beyond an outer join. The former dominance shortcut declined, then walked the shared tail once per variable: quadratic work despite linear output. Phi placement needs an answer only at joins, never in the middle of a single-predecessor, single-successor path. Contract those paths once. Within each path a variable is live at the start if an exposed read occurs at or before its first definition, or if there is no definition and it is live on exit. Propagate over predecessor paths until no new starts are marked. This handles different variable footprints, loops and reads before an overwrite without visiting the whole tail per variable. It does **not** eliminate repeated visits to branches when many variables are live across them.

`SSA_NESTED_SCALING=1` in `test-cps` measures the nested joins with each variable read at a distinct tail position; half are overwritten before that read. The ordinary suite checks both phi families, their predecessor values, the effect of each overwrite, and the final uses.

Warm median of five runs (one discarded warm-up, .NET tiered compilation disabled): at 256/512/1,024 variables, `constructSSA` alone went from 3.66/11.24/35.47 ms to 2.74/7.75/16.82 ms. On the stock decoder, SSA was essentially unchanged: 8.418 → 8.385 s; cold writer 160.0 → 165.6 s (single runs, other verification overlapped). All 929 emitted units matched after the build stamp. Across 512 generated CFGs, all 26,586 placed phi names and locations matched the prior build. The independent value oracle passed 24 executions.

## Stock AVIF decoder: full cold CPS compile

Reference `8d1d20f75f` and the audited compiler ran sequentially on the same host, input, driver and trace settings. Stage numbers sum whole-millisecond per-unit timers. Wall times are one pair, not isolated benchmark medians; other verification ran concurrently for part of the reference run.

| Stage | Reference (s) | Audited (s) |
|---|---:|---:|
| Core → CFG lowering | 5.709 | 7.231 |
| CFG assembly | 10.231 | 0.508 |
| Dominators / frontiers | 0.555 | 0.544 |
| SSA | 17.300 | 8.203 |
| SSA → CPS readoff | 4.694 | 1.349 |
| Whole cold writer | 185.401 | 158.896 |

Core → CFG **regressed on this module** despite the synthetic deep/wide wins. Its common shallow lowering path warrants a separate profile. This workload compiles, not decodes. All 929 serialized units compared byte-identical after excluding the 58-byte build stamp; both writers reported 39,167,891 emitted bytes.

Verification: 225 CPS checks; 805 independent dominator/frontier comparisons; 24 CFG-vs-SSA executions. With a freshly built runtime snapshot, all 891 HL conformance case outcomes matched the reference (including its 5 failures and 1 unexpected pass), and all 1,002 captured HL main bodies were byte-identical to the pre-audit capture. With the diagnostic machine-code capture enabled and a stale snapshot, cold HL startup faulted on both versions before the first case; that path is not a passing test.

## Whole-pipeline audit after `8b81b537`

The earlier 165.6 s run used a traced Debug build. A Release cold writer compiled the same module in 97.6 s before these changes. Do not subtract the two to estimate an algorithmic improvement. The gap in the old `Pipeline.compile` timers includes `CpsOptimize`: the CFG timer stopped before running that optimizer.

Final paired cold builds (Release, separate processes, same stock decoder, `DOTNET_gcServer=0`, `WASM_TIER=cps WASM_COMPILE_PROFILE=1`): **103.80 s → 78.88 s**. By stage (seconds): Wasm translation 2.64 → 1.30, Pipeline 44.83 → 36.83, linearization 1.19 → 1.18, LowIR lowering and optimization 28.68 → 20.51, native code generation 26.14 → 18.74. The 929 serialized units still match except for the 58-byte build stamp; emitted code is 39,167,891 bytes. These are compiler times, not decode latencies.

| Profile finding | Change and scope |
|---|---|
| LowIR scanned unrelated facts on register redefinition and copied fact tables at forks. | Index dependencies by register. Roll back only branch-local changes; a scoped reset swaps dictionaries. At 4,096 rebindings the reference took 255 ms; a rollback-only implementation took 158 ms; the reverse index took 4.24 ms. |
| The first reference index **worsened** branch allocation. | With 1,024 aliases and 1,024 independent conditional exits, the reference allocated 89.4 MB; the first patch allocated 269.5 MB rebuilding reference indexes. The final version allocated 1.81/3.72/7.66 MB at 256/512/1,024. All return values checked. |
| Lowering rescanned nested continuation bodies to decide whether a continuation had one direct use. | Index use positions and owning bodies once, then query subtree intervals. Capture per-function compiler switches outside the node loop. |
| Label liveness recomputed whole bodies; on cycles convergence cost depended on traversal order. | Summarize local uses and edge filters, collapse strongly connected components of unfiltered edges, then propagate only new facts. Implicit first-block entries see raw live-ins; explicit jumps before parameter lowering see parameter-filtered live-ins. At 256 labels, old forward/reverse rings allocated 2.02/769.50 MB; an intermediate version regressed to 100 MB/8.88 GB. Final: 0.70 MB in either direction, with all 65,536 memberships checked. |
| Wide label groups used linked-list indexing; nested branches concatenated growing lists of safepoints. | Index the group once. Append safepoint chains without copying either subtree; retain callback and stack-map order. Cache register-allocation options per function and instruction sizes across jump-relaxation iterations. |
| CPS optimizer rebuilt continuation facts and walked trees for passes with no eligible candidate. | Reuse facts only while the immutable input is unchanged. In the reference, of 2,156 iterations parameter pruning changed one; unused-continuation removal changed none. |
| Core lowering revisited pure sequence prefixes; metadata scans ran with no eligible closures. | Cache control-flow queries, flatten statement sequences without repeated append, skip unnecessary capture scans. Propagate transitive boxing and nested closure escape over affected edges, rather than sweeping every function again. |
| SSA sorted every defined name. | Discover exposed reads first. Decoder function 317 had 190,687 defined variables but just 10,511 with exposed reads. Variables read only after a same-block definition cannot need a phi. |
| Two core-boundary checks traversed the identical HighLang tree; successful validation formatted child labels. | Retain the check at `HLToCore` entry. Build detailed paths only on a warning. Wasm-specific validation remains. Local operands now index an array (170,997 source accesses, eliminating 1,462,003 list hops on this decoder). |

Other differential checks: 400 generated LowIR optimizer inputs produced identical optimized trees; 400 generated label graphs in both lowering modes produced the same 25,599 output rows. Release `test-cps` printed 224 `PASS:` lines; the Wasm tier contract passed. For left-nested pure sequences of 1,024 items, `HLToCore` allocation fell from 17.0 MB to 0.46 MB.

The shared compiler also matched all 31 runtime and 186 FCS reference hashes. The 891 JS HL case outcomes were unchanged (433 pass, 447 expected failures, one unexpected pass, five failures, five skipped); all 1,002 captured HL main bodies were byte-identical.

The fixes do not give a linear bound for the whole compiler. In particular, an actual register **redefinition** may invalidate many facts; label propagation still depends on the live data crossing edges; spill coloring and required phi outputs can grow with interference and fan-in. Instruction selection, safety checks and emitting 39 MB of code are real work, not evidence by themselves of a complexity bug.

Final EventPipe profile, separate from wall-clock timing: of 56,554 sampled stacks containing compiler frames, 11,921 included LowIR optimization, 9,462 CPS optimization (5,131 cleanup), 1,328 SSA rename, 1,034 phi placement, and 1,043 label live-in analysis. Inclusive counts overlap and are not elapsed times. SSA no longer explains most of the cold compile. The remaining optimizer work spans several whole-IR passes; these measurements do not establish that each pass is linear on every input.

## Optimizer reuse, spill reloads and tagged stores after `8bcc9cad`

The 1,170,930-byte decoder really emitted 39,167,891 native bytes. Counts below are over the 929 serialized instruction payloads, not the artifact header, relocations or managed allocations.

| CPS x64 output | Reference | Changed |
|---|---:|---:|
| Adjacent same-register, same-slot frame reloads (excluding direct entry targets) | 1,002,389 | 17,036 |
| Narrow card-mark sequences | 117,720 | 228 |
| Wide card-mark sequences | 3,695 | 3,695 |
| Native bytes | 39,167,891 | 25,623,471 |

Spill stores are retained. Reload elision happens before encoding and only within a single CFG block; branch checks can begin in a different block even when their final machine instructions are adjacent. The barrier proof is independent: for a 32-bit store, the single definition of the stored word ORs in a nonzero tag bit. Function parameters, redefinitions and the upper half of a wide store have no such proof. The forced-collection regressions check that both a rebound young reference and a young reference in the upper word reach old space through the remembered set.

No-op LowIR bodies no longer take a second optimization round. A 2,048-store unchanged body went from 4.22 MB to 2.11 MB allocated; the first round still constructs temporaries. The pass-reuse-only decoder artifact was byte-identical to the reference except for the build stamp. On decoder body 317, CPS cleanup visited 222,772 candidate nodes in round three (eight continuations had just been inlined), then zero in round four on the unchanged input.

On 512-element fixtures, allocated bytes fell from 33.22 MB to 1.09 MB for nested label specialization, 62.94 MB to 0.94 MB for a shared jump tail, and 11.08 MB to 0.31 MB for straight-line range definitions. New or rewritten groups without an edge interval are still scanned exactly; no blanket linear bound for all inputs is claimed.

The integrated artifact was byte-identical (apart from the assembly stamp) to one built with only the two codegen changes. The typed VM prepared and linked all 929 CPS units; its 722×1,024 pixel output matched all 2,957,312 reference bytes by SHA-256. Two individual page runs reported 9,078 ms before and 5,745 ms after for package decode, including link/instantiation; concurrent machine load differed, so these are not a controlled codec speedup.

Sequential Release trials (`WASM_TIER=cps`, `WASM_COMPILE_PROFILE=1`, `DOTNET_gcServer=0`, fresh process each): reference 73.48 / 71.74 s; final 76.07 / 69.70 s. Mean 72.61 → 72.89 s: no demonstrated whole-module compile speedup and the 60-second target was not reached. Single isolated runs: reuse 72.86 s, reload elision 72.13 s, barrier elision 71.87 s. Stage means before/after: Pipeline 33.59/33.84 s, LowIR 19.08/19.24 s and codegen 17.27/17.20 s. Do not infer seconds saved from avoided native bytes or allocation on artificial fixtures.

The default CPS suite passed, and all 891 HL case outcomes matched the reference including its existing failures. An additional snapshot-disabled HL world-reset experiment exited 139 on both the reference and the changed compiler; it is not counted as a pass. The final decoder profile still contained 10,506 LowIR body-optimization and 8,211 CPS iteration samples out of 51,436 sampled compiler stacks (inclusive counts). Code size alone does not explain compile time.

## Keeping tagged Wasm memory accesses compact

Same decoder, same 929 CPS units. Counts are the sum of the per-unit
`[cps-opt]` input and output counts, not Wasm instructions or peak live nodes.

| Whole decoder | Previous lowering | Compact stores | Compact loads and stores |
|---|---:|---:|---:|
| CPS nodes before optimization | 2,918,132 | 2,196,494 | 1,839,884 |
| CPS nodes after optimization | 2,454,376 | 1,727,019 | 1,382,568 |
| Native bytes | 25,623,471 | 21,590,266 | 19,411,002 |
| Largest native frame (bytes) | 1,136 | 1,584 | 1,568 |

The semantic change is in the [Wasm pack](WASM-TIER-UP.md#checked-memory-in-cps),
not a pattern for the shared optimizer to rediscover. The whole-module frame
maximum grew but stays below the unchanged 8,192-byte checked limit. The baseline
artifact from the final compiler matched the previous baseline payload byte for
byte after its 58-byte header.

Release cold writer (`WASM_TIER=cps WASM_COMPILE_PROFILE=1 DOTNET_gcServer=0`,
fresh output and process, no node tracing): final **44.85 s**, reference
**79.36 s**, final **46.28 s**, run serially in that order. The two final
artifacts were identical. Mean final time was 45.57 s (43% below the interleaved
reference); two earlier reference trials were 72.61 and 79.95 s. The gain was
not confined to the assembler: `Pipeline.compile` fell from 36.90 to 22.57 s,
LowIR lowering/optimization from 21.15 to 10.31 s, and code generation from
18.49 to 10.86 s (final values are two-run means).

In consecutive `wasm-avif-page-gate.mjs --typed-vm` runs both document workers
consumed all 929 prepared CPS units. Package decode (including linking and
instantiation, excluding cold compilation) was 5.155 s before and 4.135 s
after, one run each. Both produced the pinned SHA-256
`5e58eb117a175dea0945589e952abd9ccc807a5cc9993306d43acf51d36bb1d6`
over all 2,957,312 RGBA bytes. This is pixel evidence, not a steady-state
codec benchmark.

## Sharing checked-memory trap exits

On the same AVIF decoder, the frontend now emits a valueless break to one
out-of-bounds handler per affected function. Core-to-CFG can use that target
directly, without constructing a block for an empty branch arm. No access or
bounds test is removed. The sum includes all 929 units and their host entries.

| Whole decoder | `1427082374` | Shared exits |
|---|---:|---:|
| HighLang expression occurrences | 3,124,193 | 2,642,435 |
| Core-to-CFG blocks before pruning | 374,274 | 153,588 |
| Optimized LowIR out-of-bounds stores followed by return-zero | 61,436 | 695 |
| Emitted native bytes | 19,411,002 | 17,185,879 |

The 695 remaining stores belong to 695 units. CFG totals sum all 1,858
`[cps-phase]` rows with `JS_CPS_PHASE_TRACE=1 JS_CPS_PHASE_TRACE_MS=0`;
these are **not** reachable-block counts after CFG pruning. Separate fresh
Release cold writers without phase tracing, run serially: changed 38.39 s,
reference 41.99 s, changed 36.68 s. The two changed outputs matched byte for
byte. Mean changed time was 37.54 s (10.6% below reference); the largest
frame remained 1,568 bytes.

## Packed tagged-byte stores

The Wasm CPS x64 emitter tags up to eight bytes together in SSE2 word
lanes, then widens to 32-bit backing slots. Stores are unaligned and exactly
cover the checked range. One-byte stores use scalar code. No helper calls,
optional CPU features, bounds-check changes or load changes.

| Logical width | Decoder sites | Old inline bytes | New inline bytes |
|---|---:|---:|---:|
| 1 | 1,542 | 21 | 14 |
| 2 | 11,682 | 46 | 38 |
| 4 | 6,894 | 96 | 38 |
| 8 | 10,380 | 196 | 52 |

The counts exclude operand setup. The sum of the per-site savings equals
the entire native-code reduction: 17,185,879 to 15,186,657 bytes in 929
units. Serial fresh Release CPS compiles (changed, reference, changed):
37.87, 37.62, 37.89 s; no measured compile-time improvement.

Typed browser, one codec instance per build, three `codec.decode(input, 8)`
calls after instantiation: reference 2,872 / 2,703 / 2,549 ms; packed stores
3,349 / 2,680 / 2,500 ms. Each of the six pixel uploads matched the pinned
2,957,312-byte RGBA digest. These runs establish correctness and a code-size
win, not a consistent decode-time improvement.

## Compact checked addressing

The 61,436 checked scalar accesses now use Wasm pack operations for the
effective address, current-length comparison and success-only backing-address
calculation. The shared control-flow graph still owns each branch and its
out-of-bounds target. See [checked memory in CPS](WASM-TIER-UP.md#checked-memory-in-cps).

| Whole AVIF decoder | `b9a436999c` | Compact addressing |
|---|---:|---:|
| CPS nodes before optimization | 1,509,988 | 1,079,936 |
| CPS nodes after optimization | 1,195,613 | 753,755 |
| Emitted native bytes | 15,186,657 | 11,544,194 |
| Largest native frame (bytes) | 1,568 | 1,552 |

Fresh Release cold writers ran serially: changed 28.06 s, reference 37.52 s,
changed 27.53 s. Both changed artifacts matched byte for byte. Changed stage
means versus reference: Pipeline 15.23 vs 18.22 s, LowIR 4.32 vs 8.18 s,
codegen 6.90 vs 9.56 s. Separate node-traced runs counted all 929 units.

## Branch-only bounds checks and the origin of discarded bindings

The Wasm pack supplies a flags-only form of the same unsigned memory-length
comparison it uses for a raw 0/1 result. Both codegen paths use it when the
fresh result feeds a raw branch and is dead in its successors. Neither the
length read nor the check is removed.

Counting instruction sequences within each of the 929 serialized unit bodies:
60,789 compares now branch directly, replacing every immediate boolean retest;
647 still produce a value. Native size fell from 11,544,194 to 11,053,549 bytes
(4.25%). Fresh Release cold writers, changed / reference / changed: 27.59 /
27.56 / 28.61 s. No demonstrated compile-time win.

In a separate diagnostic build of `2d330f664c`, marking snapshot binders at
Wasm `local.get` and recording actual let deletions in `CpsOptimize` accounted
for all 212,169 reported events. Of those, 132,788 (62.6%) were marked
snapshots, all resolving to variable aliases. This is **after SSA**: replacing
a mutable-local read with a deferred read before SSA is not equivalent if a
write intervenes before the operand is consumed.

## Forwarding variable copies during SSA rename

The renamer records the version visible **at the copy** instead of creating
a fresh name and emitting a single-variable copy. Dominator-scope exit still
restores the previous binding, and outgoing phi arguments use the saved
version. Unbound sources and copies that would lose the target's stated
value kind keep their explicit binding. This is a shared compiler rule; the
Wasm frontend still snapshots `local.get` when the instruction executes.

| Whole AVIF decoder | `1c8e74be02` | SSA forwarding |
|---|---:|---:|
| Input CPS nodes | 1,079,936 | 897,248 |
| Let bindings removed in CPS cleanup | 212,169 | 29,481 |
| Output CPS nodes | 753,755 | 753,755 |
| Native bytes | 11,053,549 | 11,053,549 |

Fresh serial Release cold writers: changed 26.27 s, reference 27.54 s,
changed 26.14 s (mean changed 26.20 s, 4.8% below reference).
`Pipeline.compile` took 13.83 s on average versus 15.46 s. The complete
929-unit serialized payload was byte-identical after the build stamp.

## Reducing Wasm work before SSA

Within a straight-line segment, repeated `local.get` instructions reuse the
already captured value. A `local.set` invalidates that local's capture without
changing operands already on the stack; `local.tee` supplies its own captured
value. Block arms, loop bodies and continuations start with independent caches.
The cache grows with the number of locals touched, not the number declared.

With this and fused tagged address/access emission, the Release AVIF cold
writer emitted **10,612,859 bytes** (440,690 fewer than SSA forwarding alone,
4.0%). Its maximum frame was 1,872 bytes, up from 1,552, below the unchanged
8,192-byte limit. `tools/wasm-avif-page-gate.mjs` reports `combined_ms` after
the pixel hash matches: cold writer time plus the page's first package decode,
including decoder initialization and linking, excluding browser startup and
the input-image fetch. A baseline-only result is not a full CPS result.

CPS checked-end reuse removes 26,293 of 61,436 AVIF bounds branches before
CFG construction. It drops facts at control boundaries, calls and growth; it
does not move a check to an earlier instruction. Together with exact-width
packed tagged accesses this lowers CPS output to **9,259,595 bytes**. Baseline
does not use these facts: sharing the tagged emitters, shortening its address
check and using disp8 for nearby frame slots reduces its output from
14,230,253 to **7,722,890 bytes** for the same 929 units.

In the initial implementation, 906 of 929 Core units passed a bounded proof that
their singleton function was closed and called directly. They bypassed general
closure conversion; the others took the general path. The serialized CPS payload after
the build stamp was byte-identical. In two Release typed-VM runs bracketing
a reference run, cold CPS compile took 20.14–20.45 s versus 22.04 s.

The proof now visits function-body terms on an explicit work stack. A pending
sibling records a scope mark so bindings from the preceding subtree cannot
hide captures; straight-line descent needs no return frame. Expression and entry
checks retain their previous limits. All 929 decoder units now pass, including
definitions 303, 317 and 800. In a matched Release pass census, closure conversion
took 1.717 → 0.259 s and allocated 1.223 → 0.141 GB. Two cold writes per version
(reference, changed, changed, reference) averaged 18.56 → 16.56 s; the serialized
payloads remained identical after the build stamp.

Decode time is separate: constructing a `Uint8Array` or `Uint8ClampedArray`
from a compatible unsigned byte view bulk-copies its backing slots into a new
buffer. Signed, wider, and array-like sources keep element conversion. With
both changes, `tools/wasm-avif-page-gate.mjs --typed-vm` measured cold compile
plus first package decode at 3.37–3.53 s baseline and 22.74–22.94 s CPS
(interleaved reference: 4.70 s and 26.13 s). These are page-gate intervals,
not bare decoder CPU times or whole-process startup times.

### Where the decoder's blocks go

At `37728f2e06`, definition 317 (module index 348, after 31 imports) had
37,251 Wasm instructions, 17,404 raw CFG blocks, and 12,355 reachable blocks.
CPS optimization reduced its 12,355 continuations to 3,847. The median unit
by native size, definition 839, went from 35 to 14. Across all 929 units CPS
went from 92,862 continuations to 38,813. Native CFG blocks count a different
thing: of 350,460, 199,849 had no instruction before the terminator. Such a
block may still perform a jump; this is not a count of dead machine code.

One cost of nested labels was independent of final code size: applying the
register-kind resolver at each join meant 9,799,643 subtree node visits over
513,453 pre-optimization LowIR nodes. The lowerer now skips resolution until
a parameter can actually have a pending kind. With just this change, lowering
the decoder allocated 3.03 GB instead of 3.81 GB (decimal, current managed
thread); the serialized payload after the build stamp was identical.

CPS read-off now splices a dominator leaf directly into its sole ordinary
incoming edge if it is neither a handler nor a phi block. This avoids building
27,696 continuations (55,392 CPS nodes) on this decoder; shared targets retain
one named body. On x64, reusing the current block for the first branch test and
not allocating discarded label continuations cut native CFG blocks from
350,460 to 276,890. The two changes together emitted 9,164,521 bytes. Counting
the final x64 instructions, rather than CFG edges, shows *the same* 73,817
conditional jumps and 47,715 unconditional jumps. Most of the size saving was
16,835 fewer `mov` instructions (95,051 bytes), not deleted jumps.

Two serial cold-writer runs per build (reference, changed, changed, reference)
averaged 25.71 → 24.67 s of process CPU (user + system, including startup).
The typed-browser timings did not establish an end-to-end win: cold compile
plus first decode was 25.04/28.46 s before and 25.39/30.94 s after. All four
pixel hashes matched. In the new payload 309,507 frame-relative `mov` reads
and 284,953 writes account for 3,423,442 bytes. That is a size target, not a
count of safely removable spills.

### Forwarding local results

Recycling a dead R10/R11 input for a new result was tried and rejected. With
adjacent reload forwarding enabled, recycling saved only 2,498 native bytes,
increased frame stores by 331, and allocated another 54 MB during codegen.
Fewer spills at one producer did not imply fewer spills later.

Adjacent spill store/load forwarding alone retains the store but passes its
value directly to the requested register rather than reading the slot again.
This is valid only within the same native block with nothing intervening.
Sized integer operations also skip the caller-save analysis they never use.

The retained optimization avoids the store itself. An integer operation, raw
load, or pointer addition can leave a single-definition, non-root result in
RAX for the first operand of the next integer operation or the address of
the next load. The consumer must not need the value again. The rule does not
extend across branches, joins, calls, or safepoints.

On the full AVIF decoder, x64 frame-relative `mov` reads fell from 309,507 to
303,083 and writes from 284,953 to 233,502; emitted code fell from 9,164,521
to 8,812,119 bytes. Cumulative managed allocations on the codegen thread fell
from 5.93 GB to 5.54 GB. Two interleaved cold writes per version averaged
5.43 → 5.19 s in x64 codegen, but 19.51 → 19.62 s in the complete compiler.
In the typed browser the same comparison (reference, changed, changed,
reference) averaged 22.00 → 22.22 s for cold compile plus first package
decode; all four RGBA hashes matched. No end-to-end speedup was measured.

### Core name lookup and 32-bit immediates

`CoreUniquify` uses one dictionary of visible binders and restores previous
entries when leaving their lexical scope. This keeps the binding's value kind,
including for generated identifiers. In isolated Release runs over the decoder,
this pass took 0.217 s versus 0.770 s; all 929 serialized unit payloads after
the build stamp were byte-identical.

The x64 backend uses sign-extended imm8 or full imm32 operands for 32-bit
integer arithmetic and bitwise operations with a literal, without a second
register load. A zero immediate still executes a 32-bit instruction to clear
the upper bits. In isolation this removed 61,468 bytes from the decoder.

For checked Wasm memory accesses with zero static offset the guard and access
consume the same unsigned i32 base directly. A computed operand is still
evaluated once, and the backing pointer is read only on the successful arm.
Nonzero offsets still use a wide sum so the bounds check cannot wrap.

On the 929-function decoder, CPS optimizer input fell from 648,955 to 632,852
nodes and output from 566,762 to 549,941. Together these changes reduced
native code from 8,812,119 to 8,623,459 bytes. Four typed-browser runs
(reference, changed, changed, reference) averaged 19.11 → 18.30 s for cold
compilation and 21.49 → 20.71 s including first package decode. Decode alone
varied from 2.21 to 2.54 s; no decode speedup was established.

### Integer keys in codegen liveness

`LowCodeGen` keeps label, free-register and safepoint liveness as immutable
sets of register IDs. Register equality and ordering were already by ID;
the change avoids boxing a `VReg` on comparisons. The existing label-discovery
walk records each ID's original register for consumers that need its kind or
source. GC root eligibility is unchanged; typed live arrays retain ID order.

Four Release cold writes of the AVIF decoder (reference, changed, changed,
reference) averaged 5.24 → 4.36 s in codegen and 19.19 → 18.08 s overall.
All 929 serialized units matched after the 58-byte build stamp. In separate
EventPipe allocation/GC runs, sampled allocations fell from 15.32 to 13.33 GB
and boxed `VReg` from 2.41 to 0.63 GB. GC pauses totaled 4.69 → 4.57 s in
that single traced pair; the time gain is not explained by pause reduction alone.

Spill planning now visits each binding's live IDs with `Set.iter` and a
callback shared across bindings, rather than allocating a tree enumerator
per binding. On the 929-unit AVIF cold compile, sampled allocation fell
from 11.34 to 10.84 GB overall and from 3.37 to 2.87 GB in codegen.
Payloads after the build stamp and ordered root-map probes matched. Peak RSS
did not improve, and a 128 MiB managed-heap cap still failed in function 317.

### Integer keys in LowIR dead-binding elimination

`LowIROptimize.optimizeExpr` tracks free register IDs; the LowIR operands
retain their kinds and sources. On the stock AVIF decoder, timing just the
2,787 production calls to this pass gave 1.124 → 0.709 s and 1,214 → 670 MB
allocated on the compiler thread. Separate uninstrumented cold writes took
16.64 / 17.99 s before and 16.66 / 16.86 s after: the ranges overlap.
All 929 serialized unit payloads matched after the build stamp.

### Scoped HighLang renames

`HLToCore.FreshGen` stores the current renamed binder in a typed dictionary.
Popping a scope undoes its writes in reverse order, restoring the previous
binder including its kind. The declared-variable and known-function sets
still use their original persistent snapshots.

Across the 929 AVIF units, `HLToCore.convert` allocated 1.605 GB before
and 0.905–0.906 GB after. Stage times were 2.20 / 2.51 s before and
1.99 / 2.45 s after; separate cold builds were 19.93 / 18.75 s before
and 20.66 / 17.58 s after. Neither timing range separates. All unit payloads
matched after the build stamp.

### Direct integer-add and spill emission

The stock decoder produced 1,551,763 `jitFlattenS` leaves. The ordinary
primitive-result path alone flattened 555,052 `Instr` and 188,192 `SpillLoad`
leaves inside sequences. Optimized LowIR contained 56,030 W32/W64 adds.
Native CFG emission writes ordinary adds, operand loads and result stores
directly; structured and direct adds share instruction selection. The direct
primitive-branch option is read per compilation, not per primitive.

Release cold writes in reference / flag / both / both / flag / reference
order averaged 4.54 / 4.41 / 4.23 s in codegen and 16.87 / 16.37 / 16.00 s
overall. Two runs per version; the earlier flag-only comparison had
overlapping timings. All 929 unit payloads matched after the build stamp.

## Reproduction

Run through `tools/heavy.sh` in the background with time and memory limits. Build `compiler/Compiler.fsproj` before using FSI probes.

- `dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_branch_facts.fsx` checks fork isolation and true rebindings at increasing sizes.
- `dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_cyclic_liveins.fsx` checks the complete live-in set on forward and reverse rings. Equal results can conceal very different convergence costs.
- `dotnet fsi -r:compiler/bin/Release/net10.0/Compiler.dll tests/repro/lowir_optimizer_scaling.fsx` checks nested and shadowed targets, jump chains and cycles, and signed range inputs across branch arms.

- `dotnet fsi tools/core-to-cfg-complexity.fsx capture-chain 256`: vary size and shape; `CFG_FINGERPRINT=1` compares CFG output on small cases.
- `dotnet fsi tests/repro/dominators_complexity.fsx`: independent dominator/frontier oracle and adversarial graphs.
- `dotnet fsi tests/repro/ssa_value_oracle.fsx`: compare original CFG evaluation with SSA evaluation, including simultaneous predecessor-selected phi values and ordered store observations.
- `dotnet run --project test-cps/Test.fsproj`: deep chains, exception overlap, SSA shared tails, true quadratic output, lexical scoping and CPS readoff regressions. `-- --cfg-assembly-bench` isolates CFG assembly.

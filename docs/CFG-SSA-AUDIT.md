# CFG and SSA algorithmic audit (x64)

Scope: `CoreToCFG.convert` through `CpsEmit.emitFunction` / `emitMain`, including exception edges. Reference is `8d1d20f75f`, which already includes pruned SSA and the LowIR liveness worklist. Parser, HL-to-Core and downstream CPS/LowIR optimization are not covered. Synthetic workload sizes below describe input shape, not timing thresholds. Timings are machine-dependent; output size and repeated graph visits are more useful regression signals.

| Pass | Result | Evidence / remaining bound |
|---|---|---|
| Core → CFG: captures and reachability | Propagate lifted captures back through caller edges; enqueue reachable closures rather than sweeping every function; flatten sequence prefixes. | One capture shared along a 256-function chain: 795 MB → 4.35 MB allocated. A dense graph with overlapping captures can still propagate accumulated sets repeatedly; this is not a general linear-time bound. |
| Core → CFG: ordinary control and expression evaluation | Use explicit work stacks, preserving evaluation and join order; track try/control depths rather than recomputing lengths. | Blocks and try formerly overflowed at depth 1,024; nested arithmetic at 2,048. Flat statements and wide argument lists scaled with emitted statements/atoms, not quadratically. |
| CFG assembly | Construct the reachable graph and compute predecessors once; index definitions once in SSA, not before pruning. Hash distinct handlers, keeping existing order and edge multiplicity. | On one block with 256/512/1,024 distinct handlers, the old deduplication needed 32,640/130,816/523,776 comparisons. Reachability no longer uses the native call stack. |
| Dominators / frontiers | Lengauer–Tarjan on compact reachable DFS indices; stop a frontier walk when an earlier walk for that join already covered its ancestors. | On 1,024-block fan-in, the old immediate-dominator solver took 1,049,600 ancestor hops. Frontier traversal took 524,800 visits for linear-size output; it now takes 2,047. Explicit frontier output itself can be large. Production entries have no predecessors; testing arbitrary entry backedges requires care because SSA has no synthetic preheader. |
| SSA placement / renaming | Index definitions and upward-exposed uses once. Skip liveness if there is no candidate frontier; use dominance intervals only when they *prove* live/dead. Rename iteratively, undoing local pushes on exit; propagate dead-phi liveness using a worklist. | No-join chains emit zero phis even with many live variables. An `n`-way join with `n` genuinely live phis needs `n²` edge arguments: the 256-way case emits all 65,536. Removing that output would be incorrect. See open case below. |
| SSA → CPS readoff | Determine sibling dependencies from actual incoming edges and dominance intervals, not repeated whole-subtree scans. Preserve sibling tie order and cycle fallback. Remove the unused loop-header scan and the escape pass that had no possible seed. | On a 4,097-block comb, 838 → 14 ms; `D(D+1)` subtree visits became `2D` incoming edges. A separate regression checks handler scope on an exception-only edge. |


The local-function capture path was tested separately from top-level lowering. It previously still overflowed at 16,384 nested operand nodes after the first control-stack fix. Its expression collectors now use an iterative traversal and the 16,384-node case completes. This is not a claim that every compiler pass handles arbitrary nesting. A separate, unconfirmed correctness risk from inspection: `maxMakeClosureCapsTerm` returns zero rather than descending through some control forms (e.g. block/loop/try). No source-level miscompile was demonstrated for that observation.

## Open: per-variable liveness across two joins

A real nested-if CFG can have an inner candidate join that does not dominate a read beyond an outer join. The interval shortcut correctly declines. For `N` variables used after a shared tail of length `N`, the fallback can walk that same tail once per variable: quadratic work despite linear output. At 128/256/512 variables it emitted 512/1,024/2,048 phi arguments and took 3.01/9.20/28.23 ms. `testNestedJoinScaling` retains the case. A cache that only hits for consecutive variables with identical footprints would hide this example but not fix the order-independent problem.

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

Core → CFG **regressed on this module** despite the synthetic deep/wide wins. Profile its common shallow lowering path separately from the nested-join SSA fallback before making more changes. This workload compiles, not decodes. All 929 serialized units compared byte-identical after excluding the 58-byte build stamp; both writers reported 39,167,891 emitted bytes.

Verification: 225 CPS checks; 805 independent dominator/frontier comparisons; 24 CFG-vs-SSA executions. With a freshly built runtime snapshot, all 891 HL conformance case outcomes matched the reference (including its 5 failures and 1 unexpected pass), and all 1,002 captured HL main bodies were byte-identical to the pre-audit capture. With the diagnostic machine-code capture enabled and a stale snapshot, cold HL startup faulted on both versions before the first case; that path is not a passing test.

## Reproduction

Run through `tools/heavy.sh` in the background with time and memory limits. Build `compiler/Compiler.fsproj` before using FSI probes.

- `dotnet fsi tools/core-to-cfg-complexity.fsx capture-chain 256`: vary size and shape; `CFG_FINGERPRINT=1` compares CFG output on small cases.
- `dotnet fsi tests/repro/dominators_complexity.fsx`: independent dominator/frontier oracle and adversarial graphs.
- `dotnet fsi tests/repro/ssa_value_oracle.fsx`: compare original CFG evaluation with SSA evaluation, including simultaneous predecessor-selected phi values and ordered store observations.
- `dotnet run --project test-cps/Test.fsproj`: deep chains, exception overlap, SSA shared tails, true quadratic output, lexical scoping and CPS readoff regressions. `-- --cfg-assembly-bench` isolates CFG assembly.

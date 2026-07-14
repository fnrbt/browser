# OSR / tier-up canonicalization: JsIR is the identity authority

Date: 2026-07-14. Branch: `spec-compliance-experimental`. Implements A1/A3/A4 of
`docs/IR-NORMALIZATION-PLAN.md`.

## The rule

**JsIR nodes carry identity. Nothing downstream re-derives it.**

A suspension point (await/yield) and a function are *named by the JsIR node that
created them*. Both tiers (BaselineV4 and the HL/CPS tier) refer to a safepoint by
that name. No walk-order counting, no per-function cursors, no name sorting, no
reference-identity side tables.

## What is wrong today

Identity is reconstructed, independently, four different ways — and they agree only
by coincidence:

1. **Await site identity = walk-order counter.** `JsIRFrameState.addAwaitSites`
   (`js/Compile/JsIRFrameState.fs:680-693`) assigns `SiteId = nextSite + i` while
   walking. `JsIR.exprContainsAwaitOrdinal` (`js/Compile/JsIR.fs:306`) recounts
   ordinals on demand.
2. **Function identity = reference-equality side table.**
   `buildCanonicalFunctionInfoMap` (`js/Compile/JsIRFrameState.fs:563-572`) keys a
   `Dictionary<J.FuncDef, _>(HashIdentity.Reference)`. Any structural rewrite of the
   JsIR tree loses the mapping and silently degrades to `Ordinal = -1` /
   `"<anonymous>"` (`:588`). The await-descriptor path *prunes* JsIR, i.e. it builds
   new nodes — so it is precisely the path that breaks this.
3. **Baseline↔JsIR correlation = per-function monotonic cursor.**
   `BaselineOsr.tryTakeCanonicalAwaitSite` (`js/Compile/BaselineOsr.fs:103-109`)
   assumes "the Nth OSR point registered for function *named* F is the Nth await site
   in F's JsIR". Ditto `awaitResumeDescriptorCursor` (`:133-135`). Keyed by function
   *name* — so two functions with the same name share a cursor.
4. **Frame slot order = alphabetical sort of variable names.**
   `sortedSnapshotLocalNames` / `sortedSnapshotCaptureNames`
   (`js/Compile/BaselineV4.fs:9341-9355`) `Seq.sort` the local names; both tiers sort
   independently and agree by accident. Temps are excluded by matching the `"$b4$"`
   *name prefix* — the compiler branching on a name, which `CLAUDE.md` forbids.

Consequences: renaming a local reorders the frame; duplicate function names alias
OSR state; any JsIR rewrite desynchronizes the tiers. This is the ~3-4k-line
"reconciliation tax" the plan calls out.

## The contract

### A1 — stamp identity at construction

`JsAstToJsIR` is the single construction point for JsIR. It stamps, from a
deterministic per-program counter (same AST ⇒ same ids):

- `FuncDef.FuncId: int` — every function, including the top-level program body.
- `EAwait of siteId: int * Expr`
- `EYield of siteId: int * Expr option`
- `EYieldStar of siteId: int * Expr`

Ids are *fields on the node*, so they survive any structural rewrite (pruning,
lifting, resume-continuation extraction). This is the whole point: a rewritten tree
keeps its identity.

### A3 — one frame layout, keyed by SiteId

`JsIRFrameState` derives, once, a `Map<SiteId, Safepoint>` where the safepoint's
frame layout (locals, captures, eval stack, control stack) is in **JsIR declaration
order**, not sorted-by-name order. Both tiers consume that map:

- BaselineV4, emitting `EAwait(siteId, _)`, registers the OSR point *with that
  siteId* and lays out its frame from the canonical safepoint.
- The HL/CPS tier looks up the same siteId.

Then delete, rather than repair:
- `BaselineOsr.tryTakeCanonicalAwaitSite` + `jsirFrameSafepointCursor`
- `awaitResumeDescriptorCursor` + `awaitResumeDescriptorsByFunction`
- `JsIRFrameState.buildCanonicalFunctionInfoMap` / `buildCanonicalFunctionNameMap`
  (reference dictionaries) — read `fn.FuncId` instead
- `JsIR.exprContainsAwaitOrdinal` and the ordinal plumbing
- `sortedSnapshotLocalNames` / `sortedSnapshotCaptureNames` alphabetical matching

### A4 — resume continuation is just a compile at an entry point

Once a safepoint has a stable name, the resume continuation for site *S* is
`compile(JsIR, entry = S)`. The descriptor-materialization machinery
(`descriptorJsIrForAwaitSite` + resume-continuation lifting, `Compile.fs:3729-4900`,
~1170 lines) collapses to that.

## Corollary: a synthesized function is a distinct function

**If a pass synthesizes a new function, it MUST allocate a fresh `FuncId`** — past every id the
front end stamped. Do not reuse the id of the function you are rewriting.

This is not theoretical. `rewriteGeneratorFunction` (JsIRToHL) turns a generator into an ordinary
function returning an iterator whose `next`/`return`/`throw`/`@@iterator` are four *synthesized*
functions — and it gave all four `FuncId = fn.FuncId`, the generator's own id. Because the
anonymous-function path derives the HL binder from the FuncId, **five functions bound the same
ident**. Nothing downstream re-uniquifies it (`CoreUniquify` re-freshens only *source* binders;
`ClosureConvert` keys per-function state by ident). Two bugs followed:

- **Compile failure** for anonymous generator expressions: the helper letrecs nest inside the
  generator's letrec of the same ident, so ClosureConvert's `preReplaceMap` rewrote the helper's
  self-reference into the *enclosing* closure's. The helper then had no value-use, never escaped,
  got no environment, and its body kept a raw `EVar genState` with no slot.
- **A silent wrong answer** even for *named* generators: the four helpers collided in
  ClosureConvert's `simpleEscapingSingletonCache` (keyed by `struct(f.Name, captureList)`), so
  `it.return(42)` ran `next()`'s body and returned `{value:1,done:false}`.

Fixed in `e59e633b` (the baseline async rewrite already used the fresh-id pattern; the generator
rewrite did not).

## Invariants to assert

- Every `EAwait`/`EYield`/`EYieldStar` reachable in a compiled program has a siteId
  present in the canonical safepoint map. (A miss is a bug, not a fallback.)
- Ids are dense and deterministic: recompiling the same AST yields the same ids.
- No compiler code branches on a variable/function *name* to decide frame layout.

## Status — the contract now holds end-to-end (2026-07-14)

| Item | Commit | Net lines |
|---|---|---:|
| A1/A3 — stamp identity at construction; one frame layout keyed by SiteId | `c84173bc` | −322 |
| A4 — collapse the resume-descriptor machinery; delete its fallbacks | `466715bc` | −410 |
| A5 — thread the siteId to the CPS frame boundary; delete the queue layer | `b7267afa` | −159 |

The chain is now: `JsIR EAwait(siteId, _)` → `HL.Await(_, {SiteId})` → `Core.TAwait` →
`CfgIR.SAwait` → the CPS frame-metadata scope, keyed by `(FuncId, SiteId)`. Nothing
between those points re-derives identity. A missing or ambiguous id is a hard
`failwithf`, never a fallback.

**Latent bugs this surfaced and killed** (each was invisible while identity was
reconstructed):
- The await-descriptor path *prunes* JsIR, so the `HashIdentity.Reference` function
  table silently degraded to `Ordinal = -1` on exactly the path that used it.
- `functionCaptureShellsFromPrefix` and `JsIRFrameState.collectChildFunctions` were two
  copies of one walk that **disagreed** — the former walked a method call's receiver
  twice (`this` aliases it), emitting duplicate closure shells.
- `EYield` sites also produce safepoints, so the old pop-order queue let an **await
  consume a yield's descriptor** in a function containing both.
- `descriptorJsIrForAwaitSite` silently fell back to **recompiling the whole program**
  on a safepoint-map miss.

## Gates

- `test-cps` 0 FAIL.
- app `--jsruntime-test` FAIL count no worse than the recorded baseline (11-12; see
  the `spec-branch-test-baseline` memory) — these suites exit 134/139 *after*
  printing results, so read counts, not exit codes.
- `--sim-jsruntime-test` await/OSR battery no worse than baseline.
- Browse smoke renders (`--browse <url> --out <dir>` → `browse-initial.png`).
- Never run unbounded; always `timeout`. Never kill the VM.

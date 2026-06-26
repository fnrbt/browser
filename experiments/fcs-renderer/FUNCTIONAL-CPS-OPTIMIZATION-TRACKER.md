# Functional CPS Optimization Tracker

Date: 2026-06-16

This tracker is for continuation/functional optimizations and representation
questions. It is separate from the general code-shape tracker so we do not lose
which ideas came from CPS/join-point literature, how they map to F# semantics,
and what happened when tried.

## Sources

| Source | Relevant idea |
|---|---|
| Andrew Kennedy, [Compiling with Continuations, Continued](https://www.ccs.neu.edu/home/shivers/cs6983/papers/compilingwithcontinuationscontinued.pdf) | Distinguish ordinary functions from second-class continuations; continuations are jump targets; beta/eta rewrites and graph simplification are cheap in CPS. |
| Appel and Jim, [Continuation-Passing, Closure-Passing Style](https://www.cs.princeton.edu/~appel/papers/cpcps.pdf) | CPS reducer inventory: static record select, beta reduction, eta reduction, constant switch/primop folding, function argument removal, tuple-argument flattening. |
| Fluet and Weeks, [Contification Using Dominators](https://www.cs.cornell.edu/people/fluet/research/contification/ICFP01/icfp01.pdf) | Convert functions that always return to the same place into continuations, exposing loop/control structure. |
| Sabry and Felleisen, [The Essence of Compiling with Continuations](https://www.cs.rice.edu/~javaplt/311/Readings/essence-retro.pdf) | Administrative reductions and the ANF/local-CPS compromise; use CPS where known continuations matter. |
| Maurer, Downen, Ariola, Peyton Jones, [Compiling without Continuations](https://pauldownen.com/publications/pldi17.pdf) | Join points are second-class continuations; preserving join-point identity avoids fragile inlining-threshold behavior. |

## Current Findings

The parser workload does contain functional-CPS redexes, but the first tried
linear-CPS shrinking pass is not the main source of bloat. It is worth keeping
because it simplifies IR before lowering and applies equally to F# and JS CPS.

The predicate-sinking experiment confirmed that many compare-as-value redexes
exist, but the rewrite is not a default keeper as implemented. It displaces the
existing LowIR compare-branch recovery, shrinks code slightly, improves HTML
slightly, and regresses CSS slightly. The direction is still right; the current
rewrite shape is not.

The linear continuation-parameter pruning experiment found real dead join
parameters, but did not change final parser code size or throughput. In the
current linear representation, removed value arguments become caller-side
`LDrop`s to preserve linear accounting, and those drops lower away just like
the removed parameters did. Keep the pass opt-in until one-shot joins are a
block graph with an explicit label ABI to prune.

The CPS `CpsLetRec` contification pass existed in the build but was not wired
into the pipeline. After fixing its alpha-renamer and adding an opt-in gate, the
parser traces show zero effect: current FCS local functions have already been
extracted/lambda-lifted or CFG-lowered before this CPS pass can see them.

Generated-code inspection continues to matter. The current corrected parser
rows show the FCS semantic split is still the main live issue. CSS parse now
has the right checksum at 1/20/100 iterations (`1,868` per parse; `100.13/s`
on the 100-iteration sample), after a typed lexer-char lowering fix stopped
`@media` from becoming `"medi"`. The 500-iteration CSS parse row currently
exits `139` after compilation, so treat that as heap/GC pressure to investigate,
not as a parser semantic failure. CSS tokenize is `42,758` bytes / `236` labels /
`150.62/s`, HTML parse is `54,039` bytes / `343` labels / `535.06/s`, and HTML
tokenize is `31,366` bytes / `208` labels / `881.93/s`, all with stable
checksums on the 500-iteration rows that complete.
The important recent lesson is not a functional-CPS rewrite; it is that
generated-code inspection and checksum diagnostics caught a backend
fixed-register primitive bug. Inline `MemCopy` clobbered `RDI`/`RSI` operands
before reading all inputs, and local RA register reuse only made that bug
visible. A later generated-code inspection found redundant destination-tag
guards on fresh `heap_ref_from_abs_ptr` stores; that became a small default
codegen keeper, not a functional-CPS pass. The next code-shape inspection found
duplicated allocation slow-path GC trampoline call sequences; factoring the
invariant call sequence into one helper removed more code, but parser throughput
samples stayed flat to slightly down. Later codegen inspections split literal
call values from literal call targets, removed redundant GC bitmap-frame
metadata materialization, selected zero-test branches for explicit raw `0/1`
F# string predicate results, and removed redundant `movzx rax, al` after
`xor rax, rax; sete al` in those helpers. The latest inspection added a narrow
fresh-F#-aggregate field-forwarding hook and compact F# aggregate header/root
mask stores, moved JIT allocation slow-path `RBX` preservation into the shared
GC helper, tightened HighLang/CPS/LowIR truthiness boundary tests, and directly
branched typed F# string-literal predicates. These are backend/code-shape wins
plus semantic guards, not permission to mix F# values with JS truthiness or JS
array/object representation. A follow-up CPS/LowIR audit found constant branch
folding and bool label-param splitting still using `lit <> 0`; those now fold
or route only the canonical literal set for the branch node (`0`/`1` for raw
bool branches, `false = 4`/`true = 5` for normalized JS-bool branches). The
latest generated-code inspection found an
FCS coverage bug in CSS color parsing: typed `char` values from `string.[i]`
were being routed through numeric string conversion, and
`Convert.ToByte(str, 16)` was not expanding tupled method arguments. That fix
introduced `CharValue` and radix lowering, shrinking CSS while keeping checksums
stable. HTML parse/tokenize also kept stable checksums but sampled slower, so
the current stop point is a correctness/code-shape checkpoint, not a claimed
functional-CPS throughput win.

The latest FCS cleanup moved more parser semantics out of JS-shaped
conveniences: typed scalar string conversion now uses F# int/char string
builtins, lexer helpers preserve `CharValue` for local `peek`/`advance`
patterns, F# record update copies known record fields instead of guessing JS
objects, FCS local functions lower through named closure values instead of raw
`HL.Lambda`, and targeted library coverage now includes `Option.defaultValue`,
`Array.tryHead`, `List.mapi`, `List.collect`, `ResizeArray.Clear`, and ordinal
ignore-case `IndexOf`. These are source semantic fixes that feed the existing
CPS/LowIR path; they do not change the recommendation to keep serious local
optimization in linear CPS/LowIR/codegen until private data and pinned
boundaries are explicit.

The typed raw-float experiment reinforces that recommendation. FCS now has a
separate `RawFloat64Value` for local typed F# float bits, while `FloatValue`
continues to mean a tagged JS/F# number value. Raw float intrinsics are now
opt-in rather than default because layout-sized code exposed unresolved local
numeric-shape and branch-result adaptation holes. The optimizer win is not from
special-casing text-stack helpers; it is from carrying representation evidence
far enough to lower `+`, `*`, `/`, comparisons, `sqrt`, and unary negation to
raw float intrinsics, then converting at explicit boundaries. The concrete bugs
found were boundary bugs: direct F# helper calls needed argument adaptation when
callee parameter inference chose raw float but the caller held a tagged value,
generic/unknown F# helper parameters needed raw floats boxed before being stored
as ordinary values, F# array stores needed to box raw float values before
writing root aggregate slots, and source-closed direct layout still found
helper/branch shapes that made raw mode corrupt vertical geometry. The layout
`Sides.zero`/default-margin regression was the generic-boundary version of this:
`Sides.uniform 0.0` accepted an unknown/generic value parameter, so raw `0.0`
bits were stored where later code expected boxed F# numbers. Keep this as
evidence for richer typed/source metadata before whole program rewrites; do not
let one HighLang node mean different things depending on whether it came from JS
or F#.

A follow-up semantics cleanup split condition forms explicitly: JS-bool
branches, raw F#/helper scalar-bool branches, and JS truthiness branches now
have separate HighLang forms, with the split preserved through Core, CFG, CPS,
Linear CPS, LowIR, and codegen. This is still not a general predicate branch
representation for compares, but it removes one overloaded boolean contract
from the shared IR.

The next cleanup made that boundary queryable instead of only encoded in node
names. HighLang has a semantic-domain classifier for F#, JavaScript, shared ABI,
runtime, machine, source-neutral, and unknown operations, with validation
warnings for F#-owned trees that contain JS semantics or JS-bool branch nodes.
CPS, Linear CPS, and LowIR primitive nodes expose the same classifier from their
builtin names and closed primop cases. This is a bridge, not the final metadata
representation.

The latest layout-source closure pass also fixed a qualified-name fallback that
collapsed unresolved non-local members to their final segment. That made
`Browser.MathLayout.measure` appear as a bare local `measure` capture during
LowIR closure lowering. The fallback now preserves the qualified path for
non-local unresolved members; callers must still include the real source module
or define an explicit ABI boundary. This is the same semantic direction as the
F#/JS split: source names should not silently mean different things depending on
which partial bundle happened to be compiled.

The first layout-engine slices now compile through FCS entry benchmarks with
managed .NET parity checks. `BoxModel` helper coverage matches checksum
`6,323,221,539` at 1,000,000 iterations but is slower than .NET
(`2,352,468/s` vs `4,583,846/s`). `Units` conversion/calc coverage matches
checksum `56,045,665,350` and is slightly faster than .NET in this microbench
(`951,843/s` vs `923,287/s`). Getting `Units` through FCS required typed
generic `option`/`list` element shapes, float-aware `List.min`/`List.max`,
declared return-shape seeding for recursive typed top-level helpers, and
narrow explicit W32 integer support. Signed/unsigned integer semantics are
still not split beyond the existing signed lowering.

`Cascade.valueToStyle` is now the first wider style-conversion slice through the
same FCS/CPS path. The current 10-iteration probe matches .NET checksum
`794,263`, with FCS at `2,824.30/s` versus .NET at `14,947.68/s`. This is a
coverage/correctness checkpoint, not a performance win. The port exposed two
semantic-shape issues that are good guidance for the F#/JS split: typed F#
`TrimStart(char)`/`TrimEnd(char)` must not route through JS whitespace trim, and
curried local helpers returning match lambdas need either better lowering or
source shapes that become real multi-argument functions before CPS. The slice
still emits cold-path undefined warnings for regex/list/qualified-union code
(`Groups`, `Matches`, `Style`, `cast`, `contains`, `empty`, `tryPick`), so the
next layout chunks should keep generated-code inspection in the loop.

`TextLayout` is now a measured-run layout slice through the same path. The
combined 10-iteration probe matches .NET checksum `882,432`; FCS runtime is
`11,674/s` versus .NET `81,766/s`, so this is coverage and benchmark surface,
not a speed result. The parity work reinforced the same semantic direction:
string enumeration must be typed as `CharValue`, F# `String.Split(char[],
StringSplitOptions.RemoveEmptyEntries)` cannot be modeled as JS `split`,
`String.concat` over F# arrays/lists cannot call JS `Array.join`, and list `@`
/ `List.take` need real list lowering. These fixes made focused transform,
segment, break-word, case, and legacy-line probes match managed checksums.

The next combined slice runs hardcoded HTML through `HtmlParser.parse`, DOM text
segment collection, synthetic text measurement, and `TextLayout.layoutSegmentsWithBreak`.
`htmlTextLayoutBench` now matches .NET for 1/2/5/10/1000 iterations; the
1,000-iteration checksum is `420,833,172`, with FCS at `20,105/s` versus .NET
at `31,321/s` on this checkpoint. The important bug was semantic, not layout:
`Some name = stopTag` in `HtmlParser.parseChildrenNs` exposed weak option
equality/shape preservation, so FCS ignored matching close tags and nested later
siblings under the first heading. Ordered segment/newline probes now catch this;
option construction preserves `OptionValue` shape and option equality compares
`Some` payloads.

The first `../text` engine slices can now be consumed in place. FCS input
expansion understands explicit `.fsproj` `ProjectReference`/`Compile` items, so
`../text/engine/Text.Engine.fsproj` can feed an entry benchmark without copying
sources into the browser tree. The current expansion is intentionally simple
and not full MSBuild evaluation; full project references are also expensive
for tiny entries, so source-entry DCE is necessary but not sufficient for fast
iteration. The `advanceAt`/`measureRange` range probe matches .NET at
1,000,000 iterations. The metrics probe, which crosses `Text.Engine` into a
synthetic `Shaper.ParsedFont`, exposed a backend representation bug rather than
a CPS rewrite opportunity: signed F# `int` fields stored in compact 32-bit SMI
slots must be sign-extended on field get before untagging/widening. That fix
belongs in codegen and is covered by the F# aggregate tests.

The current text-stack bottlenecks are still representation and local codegen
issues, not evidence for source-library shortcuts. The named OpenType reader
bridge and Unicode/Shaper body substitutions have been removed; probes that
need UCD embedded data now stop at the real `GetExecutingAssembly` resource
boundary. Direct `byte[]` microbenches show the generic path is improving:
range-proven byte indexing and big-endian `u16` assembly now beat the local
.NET microbench after unchecked-byte reads, power-of-two remainder masking, a
generic `u16` lane fold, and range-proven non-negative W32 sign-clean removal.
The default/`JS_LOWIR_OPT_SIGN_CLEAN=0` split is `645.87M/s` versus
`380.19M/s` for direct byte indexing, and `410.71M/s` versus `287.97M/s` for
`u16` assembly. `Text.Engine.metrics` improves with the generic SMI repack fold,
but remains dominated by tagged SMI/raw-int/tagged-float crossings and
`fsharp_float_arith` helper calls. The next useful work is therefore typed F#
float/raw-int representation cleanup and repeated field/string-length CSE or
hoisting across branchy helpers, not another functional-CPS eta or source-name
rewrite.

The repeated field/string-length CSE part now has explicit LowIR coverage:
within one effect segment, pure private immutable field reads and F#/JS string
length reads are value-numbered after alias canonicalization; across calls,
stores, allocation-pointer changes, JS effects, and unproven joins the facts are
cleared. The focused text-stack probes show this is a useful local cleanup
(`textEngineFSharpConstructsProbeBench` 0.520ms default versus 0.647ms with
`JS_LOWIR_OPT_CSE=0`; `textEngineListLengthProbeBench` 0.322ms versus 0.331ms),
but the larger shape entry needs the unrelated `GetExecutingAssembly` lowering
blocker fixed before claiming whole-stack impact. Loop-invariant hoisting and
cross-branch sharing remain a separate block-form/code-motion question.

| Finding | Evidence | Direction |
|---|---|---|
| Branch predicates are materialized as boolean values too often. | Opt-in linear sinking found 830 CSS and 122 HTML compare predicates. Raw-bool branch forms are now explicit, but compare results still often flow through `cmp; setcc; movzb; store; reload; cmp; je` when a compare result is separated from the branch. | Add an explicit predicate-branch CPS/linear/LowIR form for compare/test expressions, or improve block lowering, instead of relying on expression-shape sinking alone. |
| Text-stack hot paths expose scalar representation crossings. | `Text.Engine.lineHeight` still turns SMI fields into raw ints, retags an intermediate, calls `fsharp_float_arith` for `*` and `/`, then callers often use `number_to_int_raw` for checksum scaling. Direct byte-index optimized code now uses unchecked byte reads, generic `u16`/`u32` byte-lane reads, and range-proven non-negative W32 sign-clean removal. | Add typed F# raw-float/raw-int lowering contracts and field/string-length CSE. Keep this separate from source project names; the same rules must apply to any F# source with the same typed shapes. |
| Linear CPS encodes `dup/drop` as syntax. | The linearizer inserts administrative nodes purely for value-use accounting; lowering mostly aliases variable-source `dup`, and RA/codegen should own copy pressure. | Treat linear use/liveness as analysis metadata where possible. Keep explicit duplication only when a real value split must be staged; do this as a representation project, not as part of the condition-semantics split. |
| One-shot continuations lower through nested expression shape, not a block graph. | `LLetCont` can become `MultiLabel [__body; join]`, then later LowIR/codegen tries to recover jump shape. | Normalize one-shot continuations to a join-point/block graph with block parameters before LowIR. |
| Catch edges now carry continuation identifiers directly. | `CpsPushCatch`/`CpsPopCatch` and `LPushCatch`/`LPopCatch` replace the old `push_catch:K`/`pop_catch` builtin encoding before LowIR lowering. | Keep exception handlers as typed control-flow edges; do not reintroduce builtin-name label coupling when normalizing joins/blocks. |
| Continuation/value namespaces are not fully separated. | Optimizers must mark continuations unsafe when names are taken as closures/function addresses. | Make continuation kinding explicit: second-class one-shot continuations cannot flow as values; escaping/await continuations enter closure conversion deliberately. |
| Continuation reference accounting was incomplete. | `continuationRefs` did not count `LLetFuncAddr(_, K, _)`, so dead-cont cleanup could delete an address-taken continuation. Fixed and covered by regression. | Do not infer continuation liveness from direct `AppCont` shape alone; make escaping/lifted continuation references explicit in the IR. |
| Pre-linear CPS and linear/LowIR both do continuation cleanup. | Existing `CpsOptimize` has admin, forward, inline, multi-inline, param prune, cleanup; LowIR also inlines single-use one-shot continuations. | Keep pre-linear cleanup for source administrative noise, but move serious join-point normalization to linear CPS/block form. |
| Syntactic use counts over branches create avoidable pressure. | Values used in mutually exclusive paths still force duplication bookkeeping before backend liveness knows the control flow. | Prefer block liveness and RA coalescing over early explicit splitting. |
| CPS-level contification is at the wrong stage for current parser code. | `JS_CPS_CONTIFY=1` traces were `32588->32588` nodes / `10654->10654` conts for CSS and `5438->5438` / `1733->1733` for HTML. The pass sees `CpsLetRec`, but CoreToCFG already extracts/lambda-lifts current local functions. | Move local-function contification before CoreToCFG extraction, or revive a correct block/inline-dispatch path in Core/CFG. |

## Representation Red Flags

These are the obvious CPS/linear-CPS representation problems surfaced while
looking at the parser code shape. They are not all proven correctness bugs, but
they are the places where the IR is making later optimization fragile or too
expensive.

| Red flag | Evidence | Why it is wrong-shaped | Direction |
|---|---|---|---|
| Catch edges used to be string-encoded builtins. | Fixed in this checkpoint: optimizers and lowering now see structured catch push/pop nodes carrying handler continuation ids, and tests construct those nodes directly. | Control-flow edges should not be hidden inside builtin names; every continuation rewrite should see the real edge. | Keep the typed catch nodes while building the next tree-shaped block/join representation. |
| `dup/drop` are linear syntax. | `LLetDup`/`LDrop` appear throughout linear CPS; lowering aliases variable-source `dup` and erases `drop`. | This is mostly use-count bookkeeping, but it pollutes optimization and duplicates liveness/RA concerns. | Move ordinary duplication/death to liveness/RA metadata; keep explicit nodes only when a real value split must be materialized. |
| One-shot continuations are nested expressions, not block graph nodes. | LowIR lowering creates `MultiLabel` `__body`/`join` shapes and later optimizers recover jump-only labels. | Join points are second-class control-flow blocks with parameters; encoding them as scoped nested lets makes simple CFG cleanup late and shape-sensitive. | Normalize one-shot continuations to explicit block/join form before LowIR. |
| LowIR labels have params but `Goto` has no args. | Continuation calls lower to `LetAtom param = arg; ...; Goto label`; a new LowIR pass had to recover constant label params by scanning immediate assignment chains. | Join/block arguments should be part of the control edge. Encoding edge arguments as ordinary lets makes constant propagation, parameter pruning, and copy coalescing shape-sensitive. | Give LowIR/block-form joins argument-carrying jumps, or move this representation into an explicit linear block graph before LowIR. |
| JIT CFG labels used to mix placement roots with local join names. | The HTML text-layout slice emitted structured-asm `implicit ret` warnings for empty `join_K_*` blocks even though the real `MultiLabel` bodies existed. The direct CFG emitter was publishing every local label as a placement root, and `PushCatch` stubs jumped to unscoped handler names instead of the current function's scoped join label. | Local joins are second-class control-flow labels, not module entrypoints. Treating them as placement roots makes dead or mismatched labels executable; resolving catch joins outside the function scope bypasses the real tree-shaped join body. | Fixed by tracking explicit root labels (`<main>` and function entries) separately from resolvable local labels, and by making `PushCatch` stubs jump to the scoped handler join. |
| Branch conditions still lack predicate payloads. | Predicate sinking found hundreds of compare-to-branch cases; LowIR still recovers 341 CSS and 64 HTML compare branches in default parser rows. Raw-bool versus JS-bool branch kind is now explicit, but the condition is still a value. | `LIfJsBool`/`LIfRawBool` avoid mixing JS/F# boolean contracts, but typed compares still materialize bool values unless a later pass recognizes the producer. | Add an explicit predicate branch form or direct compare branch lowering for compare/test operations. |
| Continuation kinding is too overloaded. | `OneShot`, `AwaitResume`, and `Escaping` share `CpsLetCont`/`LLetCont`, and optimizers must blacklist escaping/await cases. | Second-class join points and heap/lifted continuations have different invariants. Mixing them invites over-conservative or unsafe rewrites. | Split second-class joins from escaping/lifted continuations before serious join optimization. |
| Continuation references are discovered by broad tree scans. | `continuationRefs` has to know about `LAppCont`, `LLetFuncAddr`, direct calls, closure calls, await, and catch handler encodings. It already missed address-taken continuations once. | A second-class join point should have only control-flow references; a lifted/escaping continuation should be explicitly converted to a value. | Split join references from value references and make address-taking a distinct conversion. |
| CPS contification had a stale alpha-renamer. | `Contification.renameBody` renamed nested binders without scoped environments and did not rename `CpsAppFun`, `CpsLetFuncAddr`, or `CpsLetMakeClosure` labels. | Moving functions into continuation scope requires capture-avoiding renaming of both value binders and function/continuation labels. | Fixed with a scoped immutable-map renamer and regression tests before adding the opt-in gate. |
| Local-function lowering bypasses CPS contification. | `CoreToCFG` currently forces capturable inline functions into lambda lifting (`capturableInline = []`), with comments citing inline-dispatch renaming bugs. | This means local F# helper functions become calls before the functional CPS optimizer can turn them into second-class joins. | Revisit Core/CFG local-function representation; do not expect a late `CpsLetRec` pass to affect parser hot code. |
| Lambda-lifted F# unit parameters used JS missing-argument padding. | CSS attribute selectors with string values stopped before the value token, causing one normal declaration to be lost per generated rule (`1608` vs managed `1868`). The lifted local helper expected raw F# unit (`0`) but the direct-call padding supplied JS `undefined` (`3`). | `undefined` is valid for JS missing `this`/argument traffic, but F# unit-pattern parameters are raw unit. Sharing the filler silently changes extracted local helper control flow. | Keep JS `undefined` padding only for `this`/JS-shaped calls. Non-`this` lambda-lifted F# direct-call padding now uses raw unit for omitted original params before captures. |
| Typed F# lowering sometimes routes through JS helper shapes. | Fixed cases include F# scalar string conversion, `string hex.[i]`, tupled `Convert.ToByte(str, radix)`, lexer `peek`/`advance` char preservation, and known F# record updates. The old number-to-string lowering used `HL.JsNewArray [value]` plus `method_arr_join`, and that same fallback made `StringBuilder.Append(char)` append the wrong string for CSS `@media`. | This is not the F# array/list bug, but it is still a typed F# operation expressed with JS array/stringification semantics. It confuses representation audits and optimizer legality, and it hid parser checksum bugs. | Keep `CharValue` distinct from `IntValue`, expand known tupled .NET method arguments before conversion lowering, keep scalar string conversion on F# helpers, and add typed source-pattern lowering rather than JS helper conveniences. |
| CSS full parse now stresses heap/GC at 500 iterations. | `parseCssShapeBench css 1/20/100` produces the correct `1,868` per-parse checksum; `css 500` compiles and then exits `139`. Tokenize and HTML 500 rows complete. | The semantic bug was fixed, but the larger object graph now exposes runtime pressure that the older checksum-0 parser path avoided. This is a runtime/lifetime/GC investigation, not evidence for another source parser shortcut. | Reproduce with allocation/GC tracing, then decide whether the fix belongs in runtime heap pressure, private aggregate lifetime, or benchmark harness iteration strategy. |
| LowIR `LetJsNewArray` was overloaded. | Fixed for fixed F# arrays, tuples, cons cells, records, and unions: `LowerToLowIR` emits `LetFSharpPackedAggregate`, and LowCodeGen's defensive fallback maps hand-written `LetPrim fsharp_*_new` to the same node. `ResizeArray` is separate remaining debt and currently uses a private JS-array-backed vector path. | One node formerly meant both "JS array object" and "packed F# aggregate allocation", hiding representation intent and making array/list/record audits fragile. `ResizeArray` must not be used as evidence that fixed F# arrays/lists are JS arrays. | Keep the semantic split. Add a dedicated physical layout for `ResizeArray`/dynamic vectors behind F#-named operations. |
| Large JS array initializer offset was wrong in CPS codegen. | The non-inlined `LetJsNewArray` path called `arr_alloc`, then wrote initialized elements at `+8` unconditionally. Large arrays have map ref before `LargeArrayData`, so `+8` is capacity and `+12` is map ref. | This was a concrete representation bug: generated CPS code could corrupt large-array headers when initialization used the fallback path. | Fixed by using shared `TypedPtr.Offsets.ArrayData` / `LargeArrayData`; test coverage now exercises large `arr_get_index` layout. |
| Scalar builtin results default to roots unless classified. | `classifyPrimResult` defaults unknown builtins to "maybe root"; array scalar builtins such as `arr_len_smi`, `arr_len`, `arr_shape`, and `arr_has_index` needed explicit scalar classification. | This is safe for unknown JS values but wrong-shaped for backend scalar facts; raw ints that look like heap offsets can poison precise root maps. | Keep root result classification explicit for every new raw/Smi/tag/length builtin. |
| Bitmap root frames still carried legacy context-count traffic. | Generated bitmap frame push wrote both the bitmap frame header and `GcRootSpillCount`, even though the GC walker uses the frame header sentinel and bitmap words for these frames. | This was not a semantic bug, but it bloated every nonempty root-frame prologue and blurred the distinction between legacy copied-root frames and precise stack-map frames. | Fixed by omitting the context-count write on bitmap push; pop still clears the legacy field for mixed baseline/CPS compatibility. |
| Inline LowIR primitives can silently clobber allocatable homes. | `MemCopy` loaded the destination into `RDI` before reading source/length operands; `RDI`/`RSI` are allocatable homes. Dynamic `str_concat("</", "script")` became `"</"` and HTML skipped `</body></html>`. | A primitive lowering is a mini calling convention. Fixed machine registers cannot be used as scratch before all operands have been staged away from allocatable homes, unless RA/codegen knows about the clobber. | Fixed for `MemCopy` by staging operands through non-allocatable scratches first. Audit other fixed-register primitives such as `div`/`idiv`, call shuffles, and string/memory helpers. |
| Literal call values and literal call targets were conflated. | Registered builtin and JS-call argument paths used `loadCallTargetTo`, so parser substring arguments such as `9` and `17` emitted 10-byte `movabs` address-slot patch sites. | A literal executable address may need a patchable target slot; an ordinary argument value should be loaded as a value. Treating all literals as targets bloats code and obscures ABI intent. | Fixed by adding `loadCallValueTo` for arguments/`this` and keeping `loadCallTargetTo` for true indirect call targets. |
| Local RA register reuse can expose hidden codegen clobbers. | CSS media query accumulation compiled to `"screen"` only before the `MemCopy` fix: `parseCssFirstMediaQueryLengthBench` returned `6` with register reuse, but `33` with `JS_CODEGEN_LOCAL_RA=0`, `JS_CODEGEN_LOCAL_RA_RELEASE=0`, or `JS_CODEGEN_LOCAL_RA_REG_REUSE=0`. | The confirmed bug was not local RA itself; register reuse kept later operands in `RDI`/`RSI`, making the inline primitive clobber visible. Treat local RA failures as a prompt to audit fixed-register lowerings and lifetime facts. | Local RA register reuse is default-on again after the `MemCopy` fix; keep `JS_CODEGEN_LOCAL_RA_REG_REUSE=0` as a diagnostic opt-out and add focused clobber/liveness tests for future primitives. |
| Pure builtin metadata missed unchecked F# string helpers. | Linear purity/fact-preservation lists included checked `fsharp_string_length_value`/`fsharp_string_char_code_at` but not FCS-emitted unchecked `fsharp_string_length_unchecked_value`/`fsharp_string_char_code_at_unchecked`. | Optimizers saw no-GC/no-effect string reads as possible fact killers, which makes linear field/aggregate cleanup unnecessarily fragile in parser loops. | Fixed in linear metadata with a regression test. The broader field-forwarding pass remains gated because it currently blocks better LowIR SMI update folds. |
| FCS list indexed access was raw aggregate indexing. | `lowerDotIndexedGet` sent every non-string `x.[i]` through `arrayGetRaw`; for a cons list, `xs.[1]` read the tail slot instead of the second element. | This was a semantic bug, not an optimization issue. F# list indexing must traverse cons cells. | Fixed for `ListValue`; smoke coverage now includes literal-list indexing and `Array.toList` indexing. |
| Collection value shapes were too coarse. | `OptionValue`, `ArrayValue`, `ArrayBackedListValue`, and `ListValue` now carry element shape from typed FCS sources; `Units.evalCalc` depends on `float option` and `float list` staying typed through recursive calls and `List.min`/`List.max`. | The previous scalar tags made indexed/list elements look like compatibility ints and misled method, arithmetic, and record/DU lowering. Remaining debt is in fallback paths and less-typed `MapValue`/`ResizeArray` traffic. | Keep propagating typed element shapes, remove compatibility int fallbacks when coverage permits, and type dynamic-vector/map paths behind F# semantics. |
| `ArrayBackedListValue` is a transient proof, not a list representation. | `Array.toList` may temporarily avoid materialization for length/item-style consumers. | It is only valid when F# list identity, cons/tail structure, and sharing are unobserved. It must not become the general representation of lists. | Keep conversions explicit; materialize nil/cons when a consumer observes list structure. |
| String value representation is too implicit at builtin boundaries. | `Str.open_` in QuoteLang lowering is effectively offset plus heap base; typed F# string methods rely on callers providing a real string value. A trial `ToLower() = literal` fast path passed isolated primitive tests but changed full CSS parser checksum when inlined; the branchless inline form still produced checksum 922/1000 at 500 full parses. Separately, dynamic string concat after GC exposed the fixed-register `MemCopy` clobber until operand staging was fixed. | String method semantics, forwarding behavior, and builtin ABI facts are not explicit enough in the IR. A pure/no-GC/read-only string helper is not automatically safe as a hot call or codegen special case. | Keep source-shaped string rewrites opt-in only. Add full parser checksum tests before defaulting string fast paths; audit precompiled builtin call ABI/stack behavior and make forwarding/clobber contracts explicit in codegen helpers. |

## Optimization Inventory

| Optimization | Applies to F#? | Applies to JS CPS? | Best stage | Status |
|---|---|---|---|---|
| Administrative continuation beta-reduction | Yes; semantics-neutral for one-shot joins. | Yes. | CPS optimizer, then linear cleanup. | Existing in `CpsOptimize`; keep as pre-linear cleanup. |
| Continuation eta/forwarding | Yes for non-escaping one-shot continuations. | Yes. | Linear CPS / block join normalization. | Implemented as `JS_LINEAR_CONT_SHRINK`, default-on. Small but safe measured win. |
| Single-use continuation inlining | Yes for one-shot, non-recursive continuation calls. | Yes. | Linear CPS or LowIR lowering. | Existing LowIR one-shot inliner default-on; should eventually move into block normalizer. |
| Small multi-use continuation inlining | Sometimes; can clone branch/field traffic. | Sometimes; riskier for tiered JS. | CPS optimizer with strict size budget. | Existing pre-linear gated-by-size pass. Keep conservative. |
| Dead continuation removal | Yes for unreferenced one-shot continuations not used as handlers. | Yes. | CPS and linear CPS. | Existing pre-linear; implemented in linear shrink pass too. |
| Continuation parameter pruning | Yes when all calls are known and one-shot. | Yes for local joins. | Linear block/join graph before lowering. | Existing pre-linear. Linear opt-in `JS_LINEAR_CONT_PRUNE_PARAMS=1` removed dead params but did not shrink emitted parser code; keep gated until block/join normalization. |
| Predicate primop branches | Yes; preserves typed F# comparisons while avoiding bool materialization. | Yes for JS predicates where semantics are exact. | Linear CPS / LowIR branch lowering. | Implemented as opt-in `JS_LINEAR_PRED_BRANCH=1`; mixed A/B, so not default. Need explicit branch form or block normalizer. |
| Static constructor/projection reduction | Yes for private F# records/DUs/tuples with normal F# observable values. | Only for JS object/array literals when JS semantics allow. | Linear CPS, with representation facts. | Partly existing for F# aggregate fast paths; must not use JS arrays for F# data. |
| Contification of local functions | Yes for local/private functions whose return continuation is unique. | Only local/non-escaping JS functions; not open-world public calls. | Before CoreToCFG extraction or in a block/join normalizer. | Opt-in `JS_CPS_CONTIFY=1` now exists and has focused tests, but parser A/B is a no-op at current CPS stage. |
| Arity raising / tuple argument flattening | Yes for private functions and private tuples with F# representation proof. | Rare; JS call arity/arguments are observable. | Linear CPS or whole-program contract. | Research only. Needs pinned-boundary checks. |
| Join-point case/context sharing | Yes; avoids duplicating work around pattern matches and `if`. | Yes. | FCS/HighLang CPS conversion and CPS optimizer. | Likely partly present; inspect parser `if`/match shapes before changing. |
| Let-floating/code motion of pure bindings | Yes with effect/lifetime proof; CPS evaluation order makes this harder. | Limited by JS effects and observable coercions. | Linear CPS block graph. | Research only; use after predicate-branch fix. |
| Loop-invariant pure scalar hoisting | Yes for typed pure reads such as string length when loop params are not used. | Yes for pure JS scalar reads with exact semantics. | Linear CPS block graph. | Narrow `JS_LINEAR_LOOP_INVARIANT_HOIST=1` exists and found HTML opportunities, but parser A/B is neutral/negative, so it stays opt-in. |

## Tried This Detour

### Linear Continuation Eta/Forwarding

Pass: `optimizeLinearContinuationsWithStats` in `compiler/IR/Linearity.fs`.

Gate: default-on. Opt-out with `JS_LINEAR_CONT_SHRINK=0`; trace with
`JS_LINEAR_CONT_SHRINK_TRACE=1`.

Rewrite:

```text
letcont K(p...) = J(args(p...)) in body[K(...)]
  => body[J(args(...))]
```

The pass also removes dead one-shot continuations after retargeting. It refuses
to touch continuations referenced by structured catch pushes, `AwaitResume`, or
`Escaping` continuations.

Tests:

- Eta forwarding.
- Eta forwarding through trivial `let` aliases.
- Structured catch handler preservation.
- Environment opt-out.
- Full `test-cps` suite.

Parser A/B, 500 iterations:

| Entry | Gate | forwarded | retargeted | code | labels | speed | checksum |
|---|---|---:|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | on | 71 | 72 | 400,899 | 1,828 | 117.92/s | 934,000 |
| CSS `parseCssShapeBench` | off | 0 | 0 | 400,927 | 1,829 | 117.80/s | 934,000 |
| HTML `parseHtmlShapeBench` | on | 9 | 9 | 66,706 | 318 | 585.76/s | 5,209,500 |
| HTML `parseHtmlShapeBench` | off | 0 | 0 | 66,736 | 318 | 584.15/s | 5,209,500 |

Interpretation: definite keep as a simplifier, but not a large bloat fix. The
remaining hot bloat is not just eta-forwarding continuations; it is the
compare-as-value shape and block/join lowering shape.

### Linear Continuation Parameter Pruning

Pass: part of `optimizeLinearContinuationsWithStats` in
`compiler/IR/Linearity.fs`.

Gate: opt-in with `JS_LINEAR_CONT_PRUNE_PARAMS=1`; default-off. Trace through
`JS_LINEAR_CONT_SHRINK_TRACE=1`.

Rewrite:

```text
letcont K(used, dead) = ... used ... in body[K(a, b)]
  => letcont K(used) = ... used ... in body[drop b; K(a)]
```

The pass only prunes one-shot continuations whose direct applications all have
known exact arity. It preserves catch handlers and treats address-taken or
otherwise escaping continuations as unsafe. Caller-side `LDrop`s preserve
linear accounting for removed variable arguments.

Tests:

- Dead continuation parameter pruning.
- Environment opt-out.
- `push_catch` handler parameter preservation.
- Address-taken continuation preservation.
- Full `test-cps` suite.

Parser A/B, 500 iterations:

| Entry | Gate | paramsRemoved | argsRemoved | argDropsInserted | code | labels | speed | checksum |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | off/default | 0 | 0 | 0 | 401,194 | 1,828 | 116.41/s | 934,000 |
| CSS `parseCssShapeBench` | on | 153 | 153 | 153 | 401,194 | 1,828 | 116.10/s | 934,000 |
| HTML `parseHtmlShapeBench` | off/default | 0 | 0 | 0 | 66,706 | 318 | 581.73/s | 5,209,500 |
| HTML `parseHtmlShapeBench` | on | 22 | 22 | 22 | 66,706 | 318 | 583.53/s | 5,209,500 |

Interpretation: correct research pass, not a default keeper yet. It proves dead
join parameters are present, but the current linear representation turns the
savings into erased caller-side drops and final LowIR/codegen is unchanged.
Revisit after one-shot continuations are explicit block/join nodes with a
prunable label parameter ABI.

### Linear Predicate Compare Sinking

Pass: `optimizeLinearPredicateBranchesWithStats` in
`compiler/IR/Linearity.fs`.

Gate: opt-in with `JS_LINEAR_PRED_BRANCH=1`; trace with
`JS_LINEAR_PRED_BRANCH_TRACE=1`.

Rewrite:

```text
let c = ICmp(a,b) in <administrative letcont/let/drop> if c then T else F
  => <administrative letcont/let/drop> let c = ICmp(a,b) in if c then T else F
```

The pass only sinks typed `W64` signed/unsigned compares across administrative
nodes. It does not cross calls, stores, allocation, JS property/array ops,
arbitrary builtins, or bindings that consume the compare inputs.

Tests:

- Sinks a compare across a `letcont` definition into the branch.
- Refuses to cross an effectful builtin.
- Covered by the full `test-cps` suite with the gate enabled only for these
  focused tests.

Parser A/B, 500 iterations:

| Entry | Gate | compareBranchesSunk | LowIR cmpBranch | code | labels | speed | checksum |
|---|---:|---:|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | off/default | 0 | 341 | 400,899 | 1,828 | 118.09/s | 934,000 |
| CSS `parseCssShapeBench` | on | 830 | 0 | 400,824 | 1,828 | 115.97/s | 934,000 |
| HTML `parseHtmlShapeBench` | off/default | 0 | 64 | 66,706 | 318 | 590.61/s | 5,209,500 |
| HTML `parseHtmlShapeBench` | on | 122 | 0 | 66,641 | 318 | 597.08/s | 5,209,500 |

Interpretation: not a default keeper. The redex is real and common, but this
particular linear rewrite duplicates work already recovered by LowIR and gives
mixed throughput: CSS regresses, HTML improves within normal benchmark noise.
Keep it as an opt-in research pass and use the result to justify a better
predicate branch representation or block normalizer.

### CPS LetRec Contification

Pass: `Contification.contify` in `compiler/IR/Contification.fs`, now wired
behind an explicit `JS_CPS_CONTIFY=1` pipeline gate. Trace with
`JS_CPS_CONTIFY_TRACE=1`.

Rewrite target:

```text
letrec f(x...) = ... halt v ...
in letcont K(r) = halt r in f(a...) -> K
  => letcont f(x...) = ... halt v ...
     in letcont K(r) = halt r in f(a...)
```

This is deliberately narrower than full dominator-based contification. It only
handles non-escaping local `CpsLetRec` functions whose calls are tail calls to a
direct halt continuation.

Fixes before testing:

- Replaced the stale mutable-dictionary alpha-renamer with a scoped renamer.
- Renamed function-label references in `CpsAppFun`, `CpsLetFuncAddr`, and
  `CpsLetMakeClosure`.
- Added focused tests for tail contification, non-tail rejection, and nested
  `letrec` reference renaming.

Parser A/B, 500 iterations:

| Entry | Gate | CPS nodes | CPS conts | code | labels | speed | checksum |
|---|---|---:|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | off/default | n/a | n/a | 401,194 | 1,828 | 114.45/s | 934,000 |
| CSS `parseCssShapeBench` | on | 32,588 -> 32,588 | 10,654 -> 10,654 | 401,194 | 1,828 | 116.19/s | 934,000 |
| HTML `parseHtmlShapeBench` | off/default | n/a | n/a | 66,706 | 318 | 590.18/s | 5,209,500 |
| HTML `parseHtmlShapeBench` | on | 5,438 -> 5,438 | 1,733 -> 1,733 | 66,706 | 318 | 578.37/s | 5,209,500 |

Interpretation: correct to keep as an opt-in research harness, but not a current
parser optimization. The pass is too late for the hot FCS local functions:
CoreToCFG has already extracted/lambda-lifted them, and the old inline-dispatch
path is forcibly disabled because of previous renaming bugs. The useful next
move is not to make this pass more aggressive at CPS; it is to represent
non-escaping local functions as block/join candidates before CoreToCFG erases
that structure.

## Current Yardstick

.NET parser yardstick from the current parser-source row:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 117.99/s | 198.48/s | 59.4% | 138.94/s |
| HTML `parseHtmlShapeBench` | 582.66/s | 1,168.55/s | 49.9% | 817.99/s |

After fixing FCS list indexing and rerunning the .NET yardstick in the same
session:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 116.41/s | 217.40/s | 53.5% | 152.18/s |
| HTML `parseHtmlShapeBench` | 581.73/s | 1,085.69/s | 53.6% | 759.98/s |

After adding default JS array ABI fast paths in LowCodeGen and refreshing the
.NET parser yardstick:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 160.47/s | 206.94/s | 77.5% | 144.86/s |
| HTML `parseHtmlShapeBench` | 791.11/s | 1,334.64/s | 59.3% | 934.25/s |

After compacting those JS array ABI fast paths from structured label-heavy
LowIR into raw rel8 codegen snippets:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 162.19/s | 206.94/s | 78.4% | 144.86/s |
| HTML `parseHtmlShapeBench` | 800.78/s | 1,334.64/s | 60.0% | 934.25/s |

After adding conservative direct-call return-root inference in LowCodeGen:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 165.84/s | 206.94/s | 80.1% | 144.86/s |
| HTML `parseHtmlShapeBench` | 804.06/s | 1,334.64/s | 60.2% | 934.25/s |

After adding the LowIR private SMI field-update fold:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 165.08/s | 206.94/s | 79.8% | 144.86/s |
| HTML `parseHtmlShapeBench` | 816.07/s | 1,334.64/s | 61.1% | 934.25/s |

With live caller-save pruning, literal-shift immediate codegen, LowIR literal
atom forwarding, exception-chain slot pruning, and the private SMI field-update
fold default-on, the refreshed parser yardstick is:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 176.57/s | 237.17/s | 74.4% | 166.02/s |
| HTML `parseHtmlShapeBench` | 895.33/s | 1,395.05/s | 64.2% | 976.54/s |

After adding literal W64 ALU immediate instruction selection in codegen:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 181.40/s | 237.17/s | 76.5% | 166.02/s |
| HTML `parseHtmlShapeBench` | 907.03/s | 1,395.05/s | 65.0% | 976.54/s |

After raw private DU tag codegen and same-program direct-call register
arguments became default-on:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 177.00/s | 237.17/s | 74.6% | 166.02/s |
| HTML `parseHtmlShapeBench` | 898.59/s | 1,395.05/s | 64.4% | 976.54/s |

After keeping the HighLang lower-literal string-test rewrite opt-in/default-off:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 177.45/s | 237.17/s | 74.8% | 166.02/s |
| HTML `parseHtmlShapeBench` | 896.18/s | 1,395.05/s | 64.2% | 976.54/s |

After compacting GC bitmap root-frame metadata immediates in codegen:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 180.55/s | 237.17/s | 76.1% | 166.02/s |
| HTML `parseHtmlShapeBench` | 921.30/s | 1,395.05/s | 66.0% | 976.54/s |

After removing the redundant bitmap root-frame context-count store:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 177.34/s | 237.17/s | 74.8% | 166.02/s |
| HTML `parseHtmlShapeBench` | 935.22/s | 1,395.05/s | 67.0% | 976.54/s |

Interpretation: this root-frame work was a code-shape improvement first, not a
proven CSS throughput improvement. CSS/HTML code shrank to `333,847`/`56,676`
bytes and labels stayed at `1,312`/`226`; CSS speed stayed inside the noisy band
while HTML moved in the right direction.

Current corrected parser yardstick after exact call root frames, JS Array
`method_arr_push` fast paths, the LowIR F# aggregate allocation split, the
inline `MemCopy` operand-staging fix, fresh heap-ref `HeapStore` guard elision,
the shared allocation GC trampoline helper, literal call-value loading,
direct signed-immediate GC root-frame stack stores, raw string-predicate RAX
branch lowering, compact string-predicate `setcc` materialization, F# packed
aggregate field/header cleanup, compact push-built GC bitmap frames, and
root-frame pop/alignment-pad instruction selection, allocation slow-path live
caller-save pruning, shared GC helper RBX preservation, and HighLang/CPS/LowIR
truthiness boundary guards, direct F# string-literal predicate branches, and
typed FCS char/radix conversion lowering:

| Entry | CPS default | .NET | CPS/.NET | 70% target |
|---|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 370.51/s | 203.59/s | 182.0% | 142.51/s |
| HTML `parseHtmlShapeBench` | 1,110.09/s | 1,295.16/s | 85.7% | 906.61/s |
| HTML `tokenizeHtmlBench` | 2,102.21/s | 2,931.62/s | 71.7% | 2,052.13/s |

The latest gains are still backend/LowIR/codegen/FCS coverage fixes, not
evidence that functional CPS cleanup is done. HTML tokenize is close enough to
the 70% line that the next checkpoint should remeasure before interpreting
throughput movement.

### Linear Loop-Invariant String-Length Hoist

Pass: `optimizeLinearLoopInvariantHoistsWithStats` in
`compiler/IR/Linearity.fs`, gated by `JS_LINEAR_LOOP_INVARIANT_HOIST=1`.

This is a narrow functional-CPS LICM experiment. It hoists
`fsharp_string_length_unchecked_value`, `fsharp_string_length_value`, and
`js_string_length_value` from the top of self-recursive one-shot continuation
loops when the string argument is loop-invariant and the outer body
unconditionally enters the continuation.

The pass found real HTML shape in `decodeEntities`
(`stringLengthsHoisted=2`), but default parser A/B did not improve:

| Entry | Gate | hoisted | code | labels | speed | checksum |
|---|---|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | off/default | 0 | 333,847 | 1,312 | 176.68/s | 934,000 |
| CSS `parseCssShapeBench` | on | not traced in full run | 333,875 | 1,312 | 177.47/s | 934,000 |
| HTML `parseHtmlShapeBench` | off/default | 0 | 56,652 | 226 | 931.07/s | 5,209,500 |
| HTML `parseHtmlShapeBench` | on | 2 in `decodeEntities` trace | 56,656 | 226 | 915.75/s | 5,209,500 |

Result: keep the implementation and focused tests, but keep it opt-in. The
current expression-shaped transform is too narrow to be a default keeper. Revisit
on an explicit block/join graph where loop headers, entries, and live ranges are
visible before lowering.

Current recheck: the focused tests still cover hoisting and loop-variant
rejection. `parseHtmlShapeBench html 500` can show a checksum-stable win in one
sample (`457.49/s -> 505.13/s`) while growing code `55,087 -> 55,127` bytes,
but shorter repeats were noisy and CSS `parseCssShapeBench css 100` currently
exits `139` for both default and hoist-on after codegen. Keep the pass gated and
defer a broader LICM attempt until block/join normalization gives the hoist one
shared preheader and clearer register-pressure behavior.

LowIR jump-label cleanup now also promotes unprotected jump-only `MultiLabel`
entry blocks to their target block. This removes a concrete late artifact and
has focused coverage, including interaction with boolean label-param splitting
and tagged JS false. It did not move `parseHtmlShapeBench` code size or labels
in a 500-iteration A/B (`55,087` bytes / `281` labels either way), so treat it
as cleanup, not proof that block/join normalization is solved.

Hot parser dumps still show administrative `LLetDup` chains, repeated F#
aggregate field reads, and string length/char builtins in loops.

## Next Bets

1. Replace the opt-in predicate sinking experiment with an explicit predicate
   branch form or block lowering path for compare/test producers:
   `let c = ICmp(a,b) in ... if c ...` where `c` is only used by the branch
   should lower to a branch over the compare without depending on fragile
   nested expression shape. The new raw-bool branch forms solve the
   F#/JS-condition contract, not this compare-predicate representation problem.
2. Move local-function contification earlier than CoreToCFG extraction, or
   revive Core/CFG inline dispatch as a correct block/join representation. The
   current `CpsLetRec` pass is too late for parser local helpers.
3. Normalize one-shot continuations into explicit block/join form before LowIR.
   Then run beta/eta, parameter pruning, and dead block removal on that graph.
4. Audit `dup/drop` as IR syntax. Move copy pressure to liveness/RA where
   possible, especially across mutually exclusive branches. Keep this separate
   from semantics work until linear ownership/liveness metadata is explicit.
5. Inspect repeated F# aggregate and string builtins in the hot parser loops.
   Keep proven forwarding/CSE in linear CPS or LowIR; avoid source-shaped parser
   rewrites unless FCS has exact typed/source evidence.

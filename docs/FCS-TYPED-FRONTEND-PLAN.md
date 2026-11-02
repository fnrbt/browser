# FCS front-end: migrate to the typed tree

Date: 2026-07-14. Branch: `spec-compliance-experimental`. This is item P2 of
`docs/IR-NORMALIZATION-PLAN.md`, planned in detail. Target: correctness + ≥70% of .NET
throughput on the layout/text stack.

## The problem, precisely

`experiments/fcs-renderer/FSharpLayoutCompiler/Program.fs` (43,712 lines) is the F#→HighLang
front-end. It:

1. **Never type-checks.** It calls `checker.ParseFile` only (`:27784-27800`) — the untyped
   FCS AST.
2. **Doesn't even match `SynExpr`.** It reflects over the AST as `obj` and dispatches on
   union-case-name *strings*: `caseName` (`:690`), `unionCaseAndFields` (`:567`),
   `childrenOf` (`:614`), `lowerExprWithShapeCore (env: LowerEnv) (expr: obj)` (`:8993`),
   with arms like `| "App" ->` (`:2517`), `| "LetOrUse" ->` (`:9316`), behind a
   `ConditionalWeakTable` reflection cache (`:552-559`).
3. **Therefore reimplements the F# type system**: a 43-case `ValueShape` lattice (`:60-102`)
   *inferred* via capped fixpoints (`inferExprShape` `:12122`, ~996 lines;
   `inferTopLevelFunctionParamShapes` `:13469`; iteration limit **4**, `:1490`). 433
   `UnknownValue` sites, 482 `failwith` gaps.
4. **Therefore dispatches on names**, with ~3,500 lines of hand-rolled shadow-aware
   "identity gates" so a local named `op_LessThan`/`map`/`sprintf` isn't mistaken for the
   FSharp.Core one (`classifyFSharpCallableReference` `:7851-7907`, master table
   `:7525-7738`, ~60 `shouldLowerResolvedXxx` gates `:8027-8300`).

A lost shape becomes generic runtime dispatch — that is simultaneously the correctness bug
factory (e.g. `source |> List.choose f` inferred `UnknownValue` ⇒ `.Length` fell through to
`runtime_length`, which only understands JS arrays/strings ⇒ wrong length for cons lists) and
the perf cliff.

Measured vs .NET (target 70%): CSS/HTML parsers 82–150% (fine); **BoxModel 51.3%,
`Cascade.valueToStyle` 18.9%, `TextLayout` 14.3%, `Text.Engine` metrics 25.9%, range/advance
39.4%**.

The 86 "identity follow-up" entries in `experiments/fcs-renderer/CPS-OPTIMIZATION-TRACKER.md`
are a recurring tax — one gate + one shadow regression test + a full recheck, each — that the
type checker makes **zero**.

## Why symbol matching here is not a CLAUDE.md violation

CLAUDE.md forbids *the JS compiler* from branching on names, because in JS a name is an opaque
runtime value. Here, `mfv.DeclaringEntity.FullName = "Microsoft.FSharp.Collections.ListModule"
&& mfv.CompiledName = "Map"` is a **checker-resolved symbol identity** — post-resolution and
shadow-proof by construction. It is exactly what the 3,500-line gate machinery is trying, and
failing, to reconstruct.

## What the typed tree gives (verified against FSharp.Compiler.Service 43.12.204 on disk)

`FSharpChecker.Create(keepAssemblyContents = true)` → `ParseAndCheckProject` →
`AssemblyContents.ImplementationFiles` → `FSharpExpr`, matched via `FSharpExprPatterns`.

- **`FSharpExpr.Type` on every node** — replaces `inferExprShape` and both fixpoints outright.
- **`DecisionTree`/`DecisionTreeSuccess`** — the real decision tree with shared tests and
  shared targets, replacing today's naive sequential if-chain (`lowerUnionMatchValue`
  `:26550-26610`) which re-tests per clause, silently falls through to a default (`:26595`),
  and cannot bind or-patterns (`:27177`).
- **`Call` carries `typeArgs1`/`typeArgs2`** — real generic instantiations, so monomorphization
  becomes keying specializations by `(mfv, typeArgs)`. Today's substitute is call-site
  *observation* with a 4-iteration fixpoint that silently gives up.
- **`FSharpEntity`/`FSharpField.FieldType`** — real record/union/struct layout, replacing
  `TypeShapes` built from *syntax* (`collectTypeShapesFiltered` `:2698`), which cannot see
  through aliases it didn't collect and needs a CLR-reflection hack for referenced assemblies
  (`:983`).

**Do NOT use `GetOptimizedAssemblyContents`** — it runs the F# optimizer (inlining/beta
reduction) and destroys the source structure the intrinsic recognizers depend on. Use
unoptimized contents; our own CPS pipeline does the optimizing.

### Gotchas to budget for
1. `DebugPoint` wraps subexpressions — need one uniform `stripDebugPoints`.
2. byref/out-params: `Int32.TryParse` idioms arrive as `AddressOf`/`AddressSet`.
3. `sprintf` arrives as `NewObject(PrintfFormat…)` + a `Call`; the literal format string is
   still a `Const`.
4. `seq { }` desugars to builder calls / `GeneratedSequenceBase` object expressions. Corpus
   exposure is small (shaper/opentype only; **zero** in `engine/*.fs`).
5. `let inline`/SRTP would surface as `TraitCall`/`CallWithWitnesses`. Verified: the corpus's
   inline hot spots (`text/shaper/BinaryReader.fs`, `engine/Cascade.fs`, `TrieReader.fs`) have
   **zero `^T` constraints**. Fail-fast initially.
6. `ILAsm` leaks for a few primitives; array indexing arrives as a `Call` to
   `IntrinsicFunctions.GetArray` (fine — symbol-keyed).
7. `for x in xs` is desugared to `GetEnumerator`/`MoveNext`/`Current` *before we see it*. Today
   `lowerForEach` (`:10841-10952`) assumes array-like for unknown shapes with **no
   `IEnumerable` fallback at all** — a lazy seq is silently miscompiled today. With exact
   scrutinee types this becomes soundly dispatched (cons-walk / indexed / real enumerator).

## Where this actually moves the perf numbers

- **`Cascade.valueToStyle` 18.9%** — match-heavy DU/record code. Tracker: `fsharp_private_
  immutable_field_get`+`_unchecked` = 19,445 linear builtin uses, `fsharp_private_union_tag` =
  4,321. Decision trees share tag reads across clauses; exact shapes kill the `UnknownValue`
  fallbacks; typed field layouts allow raw slot reads.
- **`TextLayout` 14.3%** — its documented debt (`for c in text`, `String.Split`, `String.concat`,
  list `@`) is precisely "dispatch went generic because the shape was unknown".
- **`Text.Engine` 25.9%/39.4%** — tagged-SMI/raw-int/boxed-float crossings. The raw-float
  experiment (`RawFloat64Value`) currently *loses* because raw floats leak into `UnknownValue`
  params and get boxed (`adaptCallArgumentForParamShape` `:21264`). With every expression
  typed, the box/unbox boundary is computed from declarations, not guessed — raw float can
  default on.

## ⚠ MEASURED 2026-07-14: the perf thesis is FALSE. Types buy correctness, not speed.

The plan below was written on the thesis that *the layout/text rows are slow because the
front-end loses types*. **That is false**, and it was measured on the first real row brought up
under both front-ends.

`boxmodel`, 1,000,000 iterations, best-of-3, **all three checksums identical (6323221539)**:

| | tagged float (default) | raw float (`JS_FSHARP_RAW_FLOAT_INTRINSICS=1`) |
|---|---|---|
| .NET managed | **8,060,479/s** | — |
| legacy-compiled | 2,216,753/s (**27.5%**) | 3,977,511/s (**49.3%**) |
| typed-compiled | 2,319,958/s (**28.8%**) | 3,832,394/s (**47.5%**) |
| **typed / legacy** | **1.05×** | **0.96×** |

Flat: +5% on the default path, −4% with raw floats. Both front-ends reach the *same shared
emitters* and emit essentially the same code, so exact shapes change almost nothing at the
instruction level.

**What actually moves the row is REPRESENTATION: raw floats are worth 1.8×, on BOTH legs.**

So the correct model is:

> **Real types are what make the representation levers SAFE to pull — they are not themselves a
> lever.**

That is not a consolation prize; it is load-bearing. Bringing up `boxmodel` under the typed
front-end surfaced, in the *generic* `max` used by a fold, a `NewTuple` allocated with the
all-roots GC mask `0xF` over slots holding **raw small integers** — the collector was being told
to trace `1, 3, 4` as pointers. Cause: a generic body's types are type *variables*, so every
shape was `UnknownValue`, whose GC-root bit is set. (The legacy front-end never hit it only
because its call-site shape-observation fixpoint *accidentally* monomorphises.) Pulling the
raw-float / typed-field-layout levers without real types is how you get exactly that class of
delayed heap corruption.

### What this means for the remaining plan
- **T7 (representation) is the whole perf story**, not the tail of it. Raw-float default-on,
  typed field layouts, `[<Struct>]` records, element-typed arrays. Raw float alone takes boxmodel
  27.5% → 49.3%; the 70% target needs the rest.
- **UPDATE 2026-07-14: boxmodel reached ~96% of .NET.** The lever after raw-float was NOT a
  representation change at all — it was inlining the `fsharp_float_unbox_raw` builtin in codegen.
  It was registered with plain `define`, defaulted to `MaySafepoint`, and so every unbox (20 per
  boxmodel iteration) was wrapped in a sync-allocPtr + 7 caller-saved pushes + a GC root frame —
  ~127 ns, which was the entire remaining gap. Inlined as a load (`LowCodeGen.fs`, commit
  `e225749d`); 20 calls/iter → 0; 50.8% → 92.6%, later ~96% three-way. GC-safe because the
  inlined sequence only loads/computes (cannot collect), and the builtin was added to
  `lowBuiltinIsInlineOnlyCodegen` so its now-absent call-safepoint no longer shifts later root
  sets by one. So: after the obvious representation levers, PROFILE — the next win may be a
  call-overhead / safepoint-bookkeeping problem, not a layout one.
- **The typed leg now type-checks the real engine corpus** (166 errors → 0, commit `14c3cb8d`).
  References are resolved via `dotnet msbuild -t:ResolveReferences` (the evaluated compile list +
  resolved reference closure), NOT a raw-XML `.fsproj` scrape (which ignores MSBuild `Condition`s
  and cannot know the reference closure) and NOT a wildcard over the output dir (which
  double-defines every corpus type). This is the prerequisite for inline-f64 slots (below).
- **The 70-row three-way sweep is committed** as `experiments/fcs-renderer/sweep.sh` +
  `sweep-rows.tsv` (self-verifying against `Program.fs`), exiting non-zero on any *wrong answer*
  (loud failures are tolerated). It was previously nowhere in the tree — the project's main
  correctness gate lived in agents' heads, and two agents in a row guessed the row→sources recipe
  wrong. This is now the gate.
- **Next perf lever — inline-f64 record slots — is unblocked but typed-only.** Aggregate slots
  are 32-bit (`LowCodeGen.fs`, `movMemDisp32Reg32`), so a raw f64 needs two consecutive slots.
  boxmodel's hot floats live in the *generic* `Sides<'T>`, instantiated as both `Sides<float>`
  (4 floats → 8 slots) and `Sides<Border>` (4 refs → 4 slots) — so the slot index of every field
  after a float depends on the instantiation, and a lost instantiation is a *wrong slot* (another
  field's bits, or half an f64 read as a pointer), not a wrong shape. Needs: two-slot lo/hi layout
  in LayoutEmit (which today boxes `RawFloat64Value`); a per-monomorphization field→offset map;
  the GC mask contributing two NON-root slots (LayoutEmit owns it — never hand-roll); and codegen
  emitting two 32-bit stores per inline-f64 field.
- **T1–T6 are justified by correctness, not speed.** And that case is strong (see below).
- Do NOT expect the typed front-end to move a row's throughput on its own. Measure every
  representation change; do not assume.

## Correctness: this is where the typed tree pays

Bugs found only because the typed front-end forced the issue — several are silent-wrong-answer
or heap-corruption class:
- The generic-`max` all-roots GC mask over raw ints (above).
- **FCS interleaves bindings *between* the lambdas of a curried chain**, and tuple-typed
  parameters are compiled **flattened** (`max: Score -> Score -> Score` over
  `Score = int*int*int*int` has **eight** parameters). Both lambda-peelers stopped at the first
  non-`Lambda`, so a two-parameter folder became a one-parameter closure — then got applied to
  two arguments. An arity mismatch in HL is not an error, it is a wrong number.
- **A property access is not a function call.** FCS gives `value.IsNone` as
  `Application(Call(get_IsNone,[value]),[unit])`; we lowered the property and then *called the
  resulting bool*. Affects every instance property in the corpus.
- **FCS symbol identity does not round-trip through a Dictionary for a module-level value** —
  `Equals` says yes, `GetHashCode` disagrees. It happens to work for functions, which is why
  T3/T4 never saw it. Key top-level tables by *declaration site*.
- The typed checker **needs the real assembly references** (`engine/DrawOp.fs` says
  `type ImageBitmap = Renderer.Types.Framebuffer`). Reference them explicitly — a wildcard over
  the output directory gives every corpus type a second definition.

And three **legacy** bugs it flushed out, which the checksum tracker never caught:
- **Record-by-field-name inference ignored lexical scope**: `Browser.DrawOp.Color` and
  `Renderer.Types.Color` are both `{R;G;B;A}`, so an identical record *in a different repository*
  silently killed the boxmodel row. Neither is ambiguous in F# — only one is in scope.
- **A nested module did not inherit the file's `open`s**, and `open global.Unicode` surfaces its
  qualifier as the escaped ident `` `global` ``, so the opened path never matched any module.
- **The call emitter minted an HL `Var` from a shape-map key**, which may be a call-site alias
  rather than a binding → a dangling variable.

## Sequenced steps (each independently landable, each checksum-gated)

The oracle already exists and is exactly right: `check-fsharp-text-matrix.sh` runs each row
twice — `--benchmark-dotnet-layout` (real .NET as ground truth) vs
`--benchmark-fsharp-layout-entry-many` (our pipeline) — and hard-fails on `checksum=` mismatch.
The typed front-end slots in as a third leg (opt-in behind `JS_FSHARP_TYPED_FRONTEND=1` until
T8 stage 1 made it the default; legacy is now the opt-out `JS_FSHARP_TYPED_FRONTEND=0`); every step
gates on **typed checksum == legacy checksum == .NET checksum**.

New files (`TypedFrontend.fs`, `TypedLower.fs`, `SymbolKeys.fs`) — do **not** grow Program.fs.

- **T1. Typed check layer + node census.** `ParseAndCheckProject` over the real corpus; census
  every `FSharpExpr` kind, with file:line for the risky ones (ObjectExpr, TraitCall,
  CallWithWitnesses, ILAsm, AddressOf/Set). *This census is the definitive risk inventory for
  the whole migration.*
- **T2. Identity differential** (diagnostic, zero codegen risk). For each `Call`, compare the
  checker's resolved symbol against the legacy name-based classifier's verdict. Every
  divergence is either a latent miscompile today or a gate the symbol table must cover.
  Note `:7866-7874` silently annihilates the whole semantic-fact set on a name collision, with
  no diagnostic.
- **T3. Typed lowering skeleton, one row green.** Core nodes; `DecisionTree` lowered naively
  first; all calls through the generic path; everything else `failwithf`. Shapes from
  `shapeOfFSharpType expr.Type`. Correctness only — perf may regress here.
- **T4. Symbol-keyed intrinsics** (the unlock). One `(entityFullName, compiledName) →
  operation-enum` table routing into the **existing ~8k lines of intrinsic emitter bodies**.
  The whole shadow-gate test family then passes *by construction* — a local `sprintf` is simply
  a different symbol.
- **T5. Decision trees done right** — shared targets as join points; recover bucketed
  string-literal dispatch and `TryGetValue`/`TryParse` match fusion on the desugared idioms.
- **T6. Foreach/enumerator recovery** + bring up the text-stack rows.
- **T7. Representation** (the 70% push): exact element shapes; raw-float default-on; typed
  field layouts with exact GC masks; monomorphization by `(mfv, typeArgs)`; `[<Struct>]`
  records unboxed. **Real types are the prerequisite for this, not the implementation** —
  budget T7 as the second half of the effort. This is where the 14–51% rows climb.
- **T8. Deletion.** Flip default; delete the reflection substrate, SynType/TypeShapes
  collection, shape inference, identity machinery, syntactic match/foreach lowering, and the
  obsolete shadow-fixture suites.

### T8 status, 2026-10-03: stage 1 (flip the default) done; stage 2 (deletion) BLOCKED

The typed front-end is now the default for every entry-based path (`buildHighLangEntry`);
`JS_FSHARP_TYPED_FRONTEND=0` is the explicit legacy opt-out. `sweep.sh` is row-for-row
unchanged by the flip (the typed leg now runs with the flag unset).

The legacy front-end cannot be deleted yet. Measured, not guessed - each of these passes (or
at least runs) on legacy and is refused, loudly, by the typed front-end:

1. **The text stack (T6 is not finished).** All 11 `check-fsharp-text-matrix.sh` rows are
   refused: a top-level value cycle through `Rbt.Unicode.Ucd.coreOff`, `NewObject` of a class
   (`Rbt.OpenType.Binary.R`), `Array.init` with no symbol-table entry, and 732 type errors on
   the public `Rbt.Shaper` project. The script is pinned to legacy.
2. **Parser rows.** `tokenizeHtmlBench` needs `TryWith` (`engine/HtmlParser.fs`), which
   TypedLower does not lower. `tokenizeCssBench` does not type-check: the bench calls
   `CssParser.nextToken`, which is `private` - the untyped front-end never noticed.
3. **The shared-DOM / document-world / Artifact harness has no typed path at all.**
   `buildHighLang`, `lowerDocumentWorld` and `buildSharedDomApiHighLang` are whole-file legacy
   lowerings that never consult the flag, and TypedLower refuses the shared hidden-slot record
   model outright (`recordFieldsOf`: "shared DOM record ... not in T3"). The plan's "reusable"
   bucket (d) therefore still stands on bucket (a)-(c).
4. **Most `--check-*` suites never go through the front door.** Only
   `--check-fsharp-condition-semantics` lowers through `buildHighLangEntry` (it passes on typed).
   At least nine (map-ops, float-ops, unicode-ucd, native-abi, member-calls, union-constructors,
   collection-dispatch, char-predicates, scalar-operators - ~9k lines) call the legacy lowering's
   own functions (`lower*`, `inferExprShape`, `LowerEnv`, the `classify`/`shouldLower` gates), so
   they neither exercise the typed front-end nor survive deleting the legacy one. Each needs a
   decision: port its fixture to an entry-based typed check, or retire it as legacy-only. The
   lowered-source half of `--check-fsharp-frontend-boundary` is pinned to legacy (item 3). The
   rest (pinned-contracts, signedness, equality, lanes) are emitter/contract-level and have not
   been triaged.

### T8 status, 2026-10-04: blockers 1 and 2 mostly cleared; what still blocks stage 2

Measured on branch `fcs-typed-gaps`. Sweep: `rows=85 green=67 typed-FAIL=0
legacy-fail(baseline)=15 legacy-WRONG(known)=3 legacy-REGRESSION=0 WRONG=0`.

**What the typed front-end gained** (all in `TypedLower.fs` / `SymbolKeys.fs`, each with a sweep
row in `src/FSharpTypedConstructsBench.fs`, group `constructs`): `try/with` and `try/finally`
(`HL.Try` as a statement, the result in a variable both arms assign - used as a value the node
keeps only 32 bits of a 64-bit result; `reraise` rethrows the handler's bound exception; exceptions are a
`[type chain; message]` cell so `:? T` and `ex.Message` work), classes with a primary constructor
(an instance is a compact record of the entity's fields; the constructor body is a corpus function
taking `this`), `lazy` (a memoising cell), ref cells for `let mutable` locals captured by a closure
value, `Array.init`/`List.init`/`Array.sub`/`Array.blit`, anonymous records, structural `hash` and
identity `PhysicalHash`, module-level values in LAYERED initialisation order (the "cycle through
`Ucd.coreOff`" was an artefact of having exactly one value layer), unique identifiers for
getter/setter/overload specialisations, and `Rbt.Unicode.Ucd.*` as symbol-keyed runtime builtins.
`JS_FSHARP_TYPED_COLLECT_GAPS=1` lists every unsupported construct reachable from an entry.

**Text matrix** (`check-fsharp-text-matrix.sh`, now on the typed front-end): typed matches .NET on
6 of 11 rows (unicode-mini, bidi-ucd-sample, shaper-loose-api-probe, the three opentype rows) and
refuses the other five loudly; legacy passes none (it was 1). The "732 type errors" were not a
project-resolution problem: the two public-shaper benches lived in a file that also opens the text
engine, which those rows do not compile. They moved to `src/FSharpShaperPublicBench.fs`.

**Parser benches**: `tokenizeHtmlBench` 1806500 and `tokenizeCssBench` 11352500 on typed, equal to
legacy and .NET. `parseHtmlShapeBench` / `parseCssShapeBench` still fail on BOTH legs.

**Wrong-answer sources found on the way** (none is a typed-lowering bug; all predate this work):

- `failwith` is the constant 0 on the legacy front-end (3 sweep rows, `KNOWN_LEGACY_WRONG`).
- String `+` on the typed front-end added the two references as integers. Fixed.
- An array longer than 65534 elements made the allocator return 0, which was then indexed. The
  815 KB UCD table did exactly that: legacy's 3600-instead-of-0. Now a thrown error
  (`LayoutIntrinsics.fsharpFixedArrayAlloc`).
- An exception nothing caught came back as `checksum=<thrown value>`. Now a harness failure
  (`Program.fs guardUncaughtException`).
- NOT fixed, typed refuses instead: the shared `eqExpr` compares unions by TAG ONLY, so
  `Tag 1u = Tag 2u` is true and `Set.contains`/`Map.tryFind`/`List.contains` over such a type
  match anything (`TypedLower.refuseTagOnlyEquality`).
- NOT fixed, NOT refused (a T7 representation item): a signed int field of a record, union or
  class lives in a 32-bit SMI slot and keeps 29 bits; an int in a list cell or a closure capture
  keeps 32. `{ B = 0x7FFFFFF2 }.B` reads back -14. Records and lists compare by reference.

**What still blocks deleting the legacy front-end** (`Program.fs` line numbers as of this note):

1. Whole-file paths with no typed equivalent - `buildHighLang` (:19408), `buildSharedDomApiHighLang`
   (:20424), `lowerDocumentWorld` (:23458) and the lowered-source half of
   `--check-fsharp-frontend-boundary` (:33997). They need, in the typed front-end: the shared
   hidden-slot `DomNode` record model (`TypedLower.recordFieldsOf` refuses it), the union
   projection of `kind: NodeKind`, and symbol-keyed `Native.*` intrinsics (every fixture except
   `SharedDomLowering.fs` declares them). Nothing outside `experiments/fcs-renderer` uses them.
   Estimate: 600-900 lines of typed lowering plus harness glue, or retire the smokes with their
   ~2,000 lines of runner code.
2. Eleven `--check-*` suites call legacy lowering functions directly (member-calls :26189,
   collection-dispatch :29994, scalar-operators :32889, union-constructors :29209, unicode-ucd
   :25920, native-abi :26063, and the legacy halves of map-ops :25197, float-ops :25244/:25402,
   signedness :24949/:24970, pinned-contracts :24765, lanes :25554). `--check-fsharp-char-predicates`
   was retired. Port the `real*` assertions as entry-based typed fixtures (~500 lines of driver),
   delete the shadow-gate assertions (~6,500 lines) with the front-end they test.
3. `parseFSharpMany` (:18981) is how `TypedLower.setSourcePaths` gets called; one line has to
   survive the deletion.

Not blockers for the deletion (legacy does not pass them either), but open for M3: the five
refused text rows need structural equality for unions with fields, and after that hit a
ClosureConvert limit (a closure inside a function of an inner LetRec group calling a function of
an outer group: "..._closbox used but not defined"); the two parse-shape benches need
`ResizeArray.IndexOf/Remove` with F# equality, `List.partition`, and monomorphisation of a generic
function reached only through a generic caller (`ParserCombinators.matchTok`).

### T7 status, 2026-10-04 (branch `fcs-representation`): exact integers, structural equality, 11/11 text rows

**Measured first.** `experiments/fcs-renderer/repr-table.sh` runs one function per (integer type,
container) of `src/FSharpReprBench.fs` - 8 integer types x 38 containers / operations, boundary
values in each - on .NET and through the typed front-end. Before: 150 cells equal to .NET,
**96 silently wrong, 58 refused** (10 of those crashed the process). After: 304 / 304 equal.
The surprises beyond the known list: `sbyte` / `int16` arithmetic did not wrap; signed 8- and
16-bit values came back zero-extended from tuples, lists, options and arrays; an unsigned record
or class field crashed (it was read through a getter that chases forwarding pointers on the
loaded VALUE); `ResizeArray` / `Stack` / `HashSet` / `Dictionary` kept 29 bits; `HashSet.Add`
answered unit, `Dictionary` set appended instead of replacing (so `Count` counted writes);
`Set.ofList` was the identity (duplicates, insertion order) and `Map.fold` ran in insertion
order; `List.distinct` returned a resize array where a list was promised; `uint64` printed and
converted to float as signed; `hash` of an integer was not F#'s; `"a" < "b"` compared addresses.

**Representation** (stated in full in `LayoutEmit.fs`, EXACT INTEGERS). The invariant: a slot the
collector scans holds a reference, 0 or an SMI; raw integer bits live only in slots whose mask
bit is clear. So: an integer of up to 32 bits is one raw slot in a record / union / class field
and in a tuple / list / option / array element; an int64 is two raw slots in a field (the inline
f64 layout) and a `scannedSlotInt` - an SMI when it fits 29 bits, else a reference to a two-slot
raw box - in an element slot; every integer in a JS-array-backed collection is a
`scannedSlotInt`; the raw scalars a closure captures travel in one capture RECORD with an exact
layout, a captured mutable scalar is a ref cell, a module-level scalar a one-field cell. The
32-bit mask cannot describe every aggregate of more than 32 slots: those are laid out references
first, or (more than 31 references, e.g. `Browser.Style.Style`) with every slot scanned and the
scalars in scanned-slot form. Loads of raw integer slots use the getters whose result the
backend never roots.

**Structural equality / comparison** are generated from the type (`TypedLower.fs`, STRUCTURAL
EQUALITY AND COMPARISON): one function per composite shape, recursing through its parts, hooked
into the shared emitters (`eqExpr`, the ordering emitters, `Set.add`, `Map.add`), so
`List.contains`, `distinct`, `Dictionary` lookup, `sort`, `max` all use them. Set and Map are
cons lists kept strictly ascending in that order. `[<CustomEquality>]` / `[<CustomComparison>]`
/ an overridden `Equals` are refused; the "tag-only equality" refusal is gone.

**Text matrix: 11 of 11 rows equal .NET.** Beyond equality the four shaper rows needed: the
module's functions in ONE LetRec group with the module-level values in a module record (the
layers were what produced "`_closbox` used but not defined" - ClosureConvert was not changed),
and operands evaluated left to right (`compiler/FSharp/HighLangOptimize.fs`: an inlined method
body in a later operand ran before a call in an earlier one, so a big-endian reader assembled
its bytes out of order).

**Also:** `sprintf` / `failwithf` with any number of conversions (`%d %u %x %s %c %b %f %.Nf %g
%A`, widths and flags; fixed notation from the exact value of the double), F# exception
declarations with fields, a handler always binds an exception value (a thrown string or foreign
value is wrapped), `ref` cells, `box` / `unbox` of scalars, more Set / Map operations.

**Gates.** `sweep.sh`: `rows=142 green=73 typed-FAIL=0 legacy-fail(baseline)=39
legacy-WRONG(known)=30 legacy-REGRESSION=0 WRONG=0` (the 85 earlier rows unchanged: 67 / 15 / 3;
57 new rows in groups `repr` and `exact`, on which the legacy front-end refuses 24 and is wrong
on 27). `check-fsharp-text-matrix.sh`: ok. `repr-table.sh`: 304 ok. Under
`JS_GC_STRESS=65536 JS_GC_POISON=1` the typed leg matches .NET on `repr` (38), `constructs` (10)
and `exact` except `exception-values`, which faults: an exception thrown out of a callee that
has allocated, then a collection - the unmodified tree faults on the same shape
(`failwith ("a" + string i)` in a callee, caught by the caller), so it is a collector / unwind
fault, not a layout one. Throughput is unchanged within noise (boxmodel 8.5-9.2M runs/s typed vs
7.9-8.5M .NET; textlayout, both tokenizers and the opentype rows as before).

**Not done.** Throughput: the opentype binary reader row is at ~13% of .NET and the time is in
`String(char[])` - two runtime calls per character (`tag-only` 10% of .NET, `u16-only` 75%); one
builtin that builds a string from code units would remove it, and needs a name in the shared
`BuiltinMetadata`. `%g` outside 1e-5..1e6 and `%e` are not formatted (the first throws, the
second is refused). An array index out of range still reads a sentinel instead of throwing.
`[<CustomEquality>]` types are refused, not lowered.

### Throughput, 2026-10-04 (branch `fcs-speed-and-legacy`): a repeatable table, and what it shows

**The earlier per-row percentages were not throughputs.** Seven text rows ignored their iteration
argument, the others ran for milliseconds, and .NET's tiered JIT had not warmed up, so the
ratios mixed start-up with steady state in both directions (`unicode-mini` "4%" was module
initialisation; `opentype-binary-reader` "14%" was measured against a cold .NET that is 2.6x
faster once warm). `experiments/fcs-renderer/throughput.sh` runs every row three times per leg
at a count that is at least a second of work, prints medians and the ratio, and flags a run
that is too short. The seven benches now loop (`...BenchOnce` is the old body; one iteration
gives the old checksum, so the text matrix is unchanged), `textEngineFullStackSmokeBench` runs
its smoke `iterations` times, and `--benchmark-dotnet-tokenizers` is the .NET leg of the two
tokenizer rows.

| row | iterations | before: .NET / typed runs/s | ratio | after: .NET / typed runs/s | ratio |
|---|---:|---|---:|---|---:|
| boxmodel | 10,000,000 | 8,407,630 / 9,384,298 | 112% | 8,602,059 / 9,048,595 | 105% |
| textlayout | 150,000 | 118,452 / 51,963 | 44% | 112,188 / 63,916 | 57% |
| unicode-mini | 2,000,000 | 697,821 / 228,096 | 33% | 658,835 / 222,021 | 34% |
| bidi-ucd-sample | 60,000 | 14,490 / 3,828 | 26% | 14,446 / 4,318 | 30% |
| full-stack-smoke | 3,000 | 4,391 / 108 | 2.4% | 4,323 / 108 | 2.5% |
| shaper-parse-tiny (and the three like it) | 60,000 before, 6,000 after | 108,822 / 555 | 0.5% | 51,735 / 5,194 | 10% (quadratic, see below) |
| shaper-loose-api-probe | 5,000,000 | 3,392,702 / 3,796,283 | 112% | 3,835,505 / 3,905,450 | 102% |
| opentype-full-smoke | 30,000 | 61,764 / 11,336 | 18% | 65,619 / 16,594 | 25% |
| opentype-font-load | 250,000 | 906,126 / did not finish | - | 910,726 / 123,940 | 14% |
| opentype-binary-reader | 15,000,000 | 38,086,204 / 2,154,762 | 5.7% | 38,102,302 / 9,526,828 | 25% |
| tokenizeHtml | 1,000 | 1,015 / 460 | 45% | 975 / 647 | 66% |
| tokenizeCss | 1,000 | 169 / 87 | 51% | 153 / 131 | 85% |

boxmodel moved 9.38M -> 9.05M between the two sessions with nothing on its path changed; the
machine is shared and the two tables were taken hours apart.

**Where the time goes.** `perf` is not installed, so: `experiments/fcs-renderer/tools/sprof.c`
(`gcc -O2 -shared -fPIC -o sprof.so sprof.c`) is a SIGPROF sampler preloaded into the harness
(`LD_PRELOAD=sprof.so SPROF_OUT=<samples>`); `JS_FSHARP_SYMBOLS=<file>` makes the harness write
every code label and runtime-builtin address, plus the time window of the compiled entry's run;
`tools/sprof-symbolize.py <samples> <file>` attributes the samples inside that window. Samples
outside generated code (the collector, managed code) show as one line.

- `tokenizeCss`, before: 41% inside `method_arr_push` - every `ResizeArray.Add` /
  `StringBuilder.Append` was a full runtime call, because the F# name
  (`fsharp_resize_array_push`) is an alias the code generator's inline append did not know.
  The pack now emits it as the runtime's push primop (inline store while the array has reserved
  capacity). After: push 12% + inline append 7%, `fsharp_array_set` 10%,
  `fsharp_string_builder_to_string` 10%, collector / managed 15%.
- `tokenizeHtml`, before: 23% `method_str_toLowerCase`, 17% push, 15% collector / managed, 6%
  `method_str_replace`, 6% substring. `engine/HtmlParser.fs` lowers its whole 30 KB input once
  per raw-text element. `fsharp_string_to_lower` / `_to_upper` are now F#-pack builtins that
  return the string itself when nothing changes and convert four code units per step. After:
  collector / managed 23%, to_lower 14%, replace 9%, substring 6%.
- `opentype-binary-reader`, before: `String(char[])` made one `str_fromCharCode` and one
  `str_concat` call per character. `fsharp_string_from_char_array` builds the string in one
  call. After: 23% in that builtin, 19% in `Ascii.stringFromBytes` (the `Array.init` closure
  loop), 8% array allocation, 26% collector / managed. .NET is at 38M iterations/s; the row
  allocates an object, a char array and a string per iteration.
- `unicode-mini`: 72% inside the UCD runtime builtins (`fsharp_ucd_lookup2_table` 20%,
  `lookup4_table` 19%, `binary_search` 16%, `find_table` 14% - a linear scan of the table
  directory on EVERY lookup), bench body 9%. Not changed. Leads: resolve the table offset once
  (the tag is a constant at every call site), and register the lookups as no-safepoint
  builtins (`BuiltinRegistry.defineLowLevel` is private to the JS runtime's file).
- The four shaper parse rows are QUADRATIC in the iteration count on the compiled leg (2,000
  iterations 155 ms, 8,000 2.1 s, 20,000 12.5 s): 50% of the time is
  `fsharp_resize_array_get_index` and 16% the PhysicalHash lookup function. Each iteration
  parses a fresh font; the shaper caches per font identity; and here `Dictionary` is an
  association list and `PhysicalHash` a linear identity table that never shrinks.
  `full-stack-smoke` (2.5%) is the same shape. These need hash tables, not tuning.

**What changed** (all in the F# pack, `TypedLower.fs` and the benches):
`fsharp_string_from_char_array`, `fsharp_string_to_lower`, `fsharp_string_to_upper`
(`js/FSharpRuntime/`), an inline emitter for `fsharp_resize_array_push`
(`compiler/FSharp/FSharpCodeGen.fs`), and `compiler/FSharp/FSharpBuiltinFacts.fs`: the pack now
supplies a new builtin's metadata (semantic domain, which arguments are references, whether
the result is one) through `LanguagePack.BuiltinFacts`, so a new F# builtin does not add a name
to the shared `compiler/IR/BuiltinMetadata.fs`. That needed one generic hunk there (a lookup
table that is empty unless a pack is installed) and one in `compiler/Backend.fs`; the JS
runtime's 27 compile records are identical before and after. Two sweep rows gate the new
builtins (`string-of-chars`, `string-case`); the legacy front-end refuses both, so the sweep
reads `rows=144 green=73 typed-FAIL=0 legacy-fail(baseline)=41 legacy-WRONG(known)=30
legacy-REGRESSION=0 WRONG=0` (the 142 earlier rows unchanged).

**Targets not met.** `opentype-binary-reader` 25% and `unicode-mini` 34% (target 50%);
`tokenizeHtml` 66% (target 70%; `tokenizeCss` 85%).

**Found, not fixed.** `.Head` / `.Tail` of an empty list does not throw on the compiled leg
(`textEngineMixedBidiRunDetailBench` walks off the end of a list when its argument exceeds the
number of runs: .NET throws "The input list was empty", the compiled leg returns a number).
Same class as the array index out of range.

**Not started on this branch:** balanced-tree `Set` / `Map`, array bounds checks, and the
whole of the legacy front-end retirement (suite triage, DOM port, deletion). For the retirement:

- `experiments/fcs-renderer/src/DocumentWorldLayout.fs` is NOT valid F#, so the typed
  front-end cannot take it as it is: `if Native.dwStringEquals a b then` uses an `int64` as a
  condition, `node = null` compares a record with `null`, and several `int64`-returning calls
  are used as statements. The untyped front-end never noticed. The port has to rewrite the
  fixture (bool-returning `Native.*` predicates, a null test the checker accepts) before the
  lowering questions even start.
- The three whole-file paths all build `LetRec(every function); <root>; call entry` - the same
  shape as `TypedLower.buildEntryMain entry [rootExpr]`. What the typed front-end lacks is the
  hidden-slot record (`recordFieldsOf` / `recordLayoutOf`), the projection of a union-typed
  field of it (`FieldGet` feeding `UnionCaseTest` / `UnionCaseGet`, `FieldSet` from
  `NewUnionCase`), and `Native.*` calls (module functions whose body is `failwith`).
- `--run-shared-dom-api` FAILS on the legacy path today (exit 1, "HighLang semantic validation
  ... `obj_get_by_val` [DisallowedSemanticDomain/javascript]"); the other DOM smokes pass.
- None of the fifteen `--check-*` suites compiles and runs anything: they inspect lowered IR,
  shapes, or resolver results. `condition-semantics`, `equality` and the first half of
  `frontend-boundary` do not touch the legacy front-end. Roughly 390 assertions are shadow
  gates or resolver facts (they die with the front-end), about 240 assert "the real call
  lowered to builtin X" (behaviour worth keeping as run-and-compare rows; about half of the
  operations they name have no sweep row yet), and about 150 call shared emitters directly on
  hand-built values and survive unchanged.

### Array bounds, 2026-10-20 (branch `fcs-speed-and-legacy`)

`a.[i]` and `a.[i] <- v` on an F# array now throw `IndexOutOfRangeException` when `i` is outside
`0 .. a.Length - 1` (TypedLower ARRAY BOUNDS); the unchecked read returned a sentinel and the
unchecked write stored past the array. The test is one compare: the low 32 bits of the
sign-extended index, read as unsigned, against the length (an inline header load). A write's
value is evaluated before the check, as in .NET. Nothing is hoisted or elided yet - the front-end
does not prove `for i in 0 .. a.Length - 1` ranges. Sweep row `array-bounds` (reads and writes of
int, float, byte and string arrays at -1, Length, Int32.MaxValue, Int32.MinValue; caught as
`:? IndexOutOfRangeException`); the legacy front-end computes a wrong number on it (no check),
recorded in `KNOWN_LEGACY_WRONG`. Cost, same session, three runs each, checks on vs
`JS_FSHARP_ARRAY_BOUNDS=0` (medians): boxmodel 9.21M vs 9.15M runs/s, textlayout 65.1k vs 65.2k,
tokenizeHtml 703 vs 694, tokenizeCss 134 vs 128 - within noise; opentype-binary-reader 8.51M vs
9.45M (-10%: several byte reads per iteration, each checked). Strings (`s.[i]`) and `.Head` /
`.Tail` of an empty list still do not throw.

### Status, 2026-10-21 (branch `fcs-speed-and-legacy`, rebased onto master eb201d71)

**Throughput now** (`throughput.sh`, three runs per leg, medians, tip 1589a5a6; machine shared,
compare ratios): boxmodel 99.6% (8.20M vs 8.23M runs/s), textlayout 57.7%, unicode-mini 33.8%,
bidi-ucd-sample 26.7%, full-stack-smoke 2.4%, shaper parse rows 7.6-10.4% (quadratic, see the
throughput note above), shaper-loose-api-probe 111.4%, opentype-full-smoke 26.4%,
opentype-font-load 14.4%, opentype-binary-reader 25.9%, tokenizeHtml 70.4%, tokenizeCss 85.9%.
Before this branch (same script, 2026-10-04): textlayout 44%, unicode-mini 33%, bidi 26%,
opentype-full 18%, opentype-font-load did not finish, opentype-binary-reader 5.7%, tokenizeHtml
45%, tokenizeCss 51%.

**Legacy front-end: what is retired, what remains** (historical: deleted on 2026-11-02, see below).
- Moved to the typed front-end (the legacy builders are now reached only with
  `JS_FSHARP_TYPED_FRONTEND=0`): every whole-file path - `buildHighLang` (the `<in> <out>`
  artifact compile, `--dump-hl`, `--run-shared-dom`, `--benchmark-render`,
  `--benchmark-fsharp-runtime`), `buildSharedDomApiHighLang` (`--run-shared-dom-api`),
  `lowerDocumentWorld` (`--run-document-world[-trace|-css-trace]`, `--benchmark-document-world`)
  - through `buildWholeFileRender` / `buildWholeFileSharedDomApi` / `buildWholeFileDocumentWorld`;
  the lowered-source half of `--check-fsharp-frontend-boundary`. The DOM harness no longer reads
  legacy `TypeShapes` (DomSchema / DomLowering instead).
- Still legacy and still in Program.fs: the legacy branches above and `buildHighLangEntryWith
  false` / `buildHighLangEntryLegacy`; `--identity-diff`; `--scan`, `--dump-bindings`,
  `--dump-shapes`, `--dump-type-shapes-many`, `--dump-function-shapes-many`,
  `--list-entry-bindings-many`, `--dump-lowered-function-many`; the suites that call legacy
  lowering directly - `--check-fsharp-lanes`, `-unicode-ucd`, `-native-abi`, `-member-calls`,
  `-union-constructors`, `-collection-dispatch`, `-scalar-operators` entirely, and the legacy
  halves of `--check-pinned-contracts` (`sharedRecordStorageName`, `recordFieldRawGetWithShape`),
  `-signedness` (`numericIntConstraintShape`, `opWithIntShape`, `compactRecordFieldStoresRaw`,
  `recordFieldStoredValue`), `-map-ops` (`lowerMapTryFindValue` on a `LowerEnv`) and `-float-ops`
  (the `staticFloatMath` gate loop, `shapeOfParam`, `lowerRecordFieldGet` on a `LowerEnv`).
  Their behaviour is now gated by the `libops` sweep rows; the rest of each is a shadow gate or a
  resolver/shape fact of the legacy front-end and dies with it. `--check-fsharp-equality` and
  `-condition-semantics` do not touch the legacy front-end and stay.
- A reachability pass (`let` bindings reachable from `main` by name, over Program.fs and the
  emitter files) finds about 7,000 lines of Program.fs already unreachable on this tree, before
  any of the above is removed.

**Next steps, in order.**
1. Delete the legacy CLI arms and suites listed above and trim the four mixed suites; make
   `buildHighLangEntry` typed-only and remove `JS_FSHARP_TYPED_FRONTEND` / `TypedLower.isEnabled`;
   keep `expandFSharpInputPaths` + `TypedLower.setSourcePaths` from `parseFSharpMany` and drop the
   untyped parse; then remove unreachable bindings to a fixpoint (build after each round).
2. Remove the legacy leg of `sweep.sh` / `three-way.sh` (two legs; `BASELINE_LEGACY_FAIL` and
   `KNOWN_LEGACY_WRONG` go), and the legacy mode of the shared emitters (`exactIntegerSlots ()`
   and the structural hooks become unconditional); then list the F#-pack passes and builtins
   whose input the typed front-end never produces, with the builtin-name census as evidence.
3. `Dictionary` / `HashSet` and the `PhysicalHash` table as hash tables (the shaper and
   full-stack rows are quadratic without them); balanced-tree `Set` / `Map` with 1e4-1e5 element
   sweep rows.
4. UCD lookups: resolve the table offset once per call site and register the lookups no-safepoint
   (unicode-mini, bidi); `.Head` / `.Tail` of an empty list and `s.[i]` out of range must throw;
   bounds-check elision for `for i in 0 .. a.Length - 1`.

**Gates last run** (all on the rebased tip 1589a5a6 unless stated): four projects build with 0
errors; `sweep.sh` rows=155 green=74 typed-FAIL=0 legacy-fail(baseline)=50
legacy-WRONG(known)=31 legacy-REGRESSION=0 WRONG=0; `repr-table.sh` ok=304 WRONG=0 refused=0;
`check-fsharp-text-matrix.sh` 11 rows equal .NET; tokenizers 1806500 / 11352500; the 14
`--check-fsharp-*` suites pass; typed leg of constructs (13) / repr (38) / exact (19) equal .NET
under `JS_GC_STRESS=65536 JS_GC_POISON=1`; every DOM / whole-file smoke as recorded above (SVG
and PPM byte-identical to the legacy path's); JS: `--suspend-conformance-test` total=855 pass=811
xfail=44 fail=0, `SUSPEND_TIER=hl` pass=382 xfail=465 skipped=8, `--test` sim 259/262 chrome
51/51 dom-fixture 10/13 storage 44/44 jsruntime 434/436, `--call-convention-test` PASS, test-cps
exit 0; the JS runtime's 29 compile records (`codeHash=`, ASLR off, no snapshot) identical with
and without this branch's two shared-backend hunks.

### Status, 2026-11-02 (branch `fcs-legacy-delete`): B4 done, the legacy front-end is deleted

Program.fs went from 34,485 lines to 5,846,
FSharpLayoutCompiler/*.fs from 52,667 lines to 19,980.

**Gates** (tip of the branch; each through `tools/heavy.sh`, one at a time): the four projects
build with 0 errors; `sweep.sh` rows=157 green=155 typed-FAIL=2 WRONG=0 (the two refusals below;
every row that equalled .NET still does, plus the two new rows); `repr-table.sh` ok=304 WRONG=0
refused=0; `check-fsharp-text-matrix.sh` 11 rows equal .NET; DOM smokes, whole-file smokes and
benches: SVG, PPM and `.mc` hashes identical to master, node counts and checksums identical; the
7 surviving `--check-*` suites pass; test-cps exit 0; `--test` sim 259/262, chrome 51/51,
dom-fixture 10/13, storage 44/44, jsruntime 434/436; `--suspend-conformance-test` total=857
pass=813 xfail=44 fail=0. Not run: the stress gates, `SUSPEND_TIER=hl`. The runtime builtins changed
only in the F# pack.

**Deleted.** `--scan`, `--dump-bindings`, `--dump-shapes`, `--dump-type-shapes-many`,
`--dump-function-shapes-many`, `--list-entry-bindings-many`, `--dump-lowered-function-many`,
`--identity-diff` (with `TypedFrontend.IdentityLog`, `typedCallIdentities` and
`reportIdentityDiff`); the suites `--check-fsharp-lanes`, `-unicode-ucd`, `-native-abi`,
`-member-calls`, `-union-constructors`, `-collection-dispatch`, `-scalar-operators`; the legacy halves of
`--check-pinned-contracts`, `-signedness`, `-map-ops`, `-float-ops`; `JS_FSHARP_TYPED_FRONTEND`,
`TypedLower.isEnabled`, `buildHighLang`, `buildSharedDomApiHighLang`, `lowerDocumentWorld`, the
untyped parse, `LowerEnv` and the whole untyped lowering, resolver and shape inference, the
reflection over external assemblies for `TypeShapes`. `parseFSharpMany` became `setFSharpSources`
(`expandFSharpInputPaths` + `TypedLower.setSourcePaths`, no parse). Unreachable bindings went by a
name-reachability pass from `main` over the compiler's files, in F# file order (a name refers to
something earlier in its file, in its `let rec` group, or in an earlier file), to a fixpoint.

**Emitters.** Exact integers are unconditional (`exactIntegerSlots`, `withExactIntegerSlots` are
gone), `Set.add` / `Map.add` are the hook (the unordered emitters are gone), a runtime error is
always the `__FSharpExn` record. `structuralEqualityHook` / `structuralCompareHook` stay `option`:
`None` is how a scalar reaches the shape-driven code.

**Sweep.** `sweep.sh` / `three-way.sh` compare .NET with the typed leg; `BASELINE_LEGACY_FAIL` and
`KNOWN_LEGACY_WRONG` are gone. They run rows one at a time, as does `repr-table.sh`.

**Correction to every earlier sweep line in this file.** `typed-FAIL=0` was never true. The old
verdict chain tested "legacy failed and is on the baseline list" before "typed failed", so a row
both legs refused was counted as `legacy-fail(baseline)`. Two rows were hidden that way, and the
two-legged sweep reports them: `environment-default` (`System.Diagnostics.Stopwatch.StartNew`, in a
branch that does not run: no symbol-table entry) and `regex-replace` (`Regex.Replace`, deliberately
not routed: its emitters are JavaScript-domain builtins, which F# validation refuses; see the note
in TypedLower at the instance-member table). They are loud refusals, not wrong answers, and they
fail the same way on master. The Regex emitters (`lowerRegexReplaceValue` & co) were reachable only
from the legacy front-end and are deleted; bringing Regex to the typed leg is a decision about
letting a JavaScript-domain builtin into an F# module, not a port.

**Switches** (`docs/ENV-FLAGS.md`): 44 of the 53 `JS_FSHARP_*` names are gone, plus
`JS_FSHARP_ARRAY_BOUNDS` and `JS_FSHARP_STRING_FROM_CHAR_ARRAY`. Kept: the diagnostics, `FAST_ITERATION` and
`EXPAND_PROJECT_REFERENCES` (opt-ins), and the two default-OFF string literal opt-ins
`STRING_EQ_LIT_VALUE_BUILTIN` / `STRING_EQ_LOWER_LIT_BUILTIN`, which are not off paths of a default.
Removing the default-on ones left `--dump-hl`, the SVG, PPM and `.mc` outputs byte-identical.

**F# pack.** Census: the names in the optimized Low IR of every sweep row and three text rows, read against
the emitter sources (a name missing from Low IR alone proves nothing: many are inlined earlier). Deleted:
`fsharp_object_new`, `fsharp_regex_empty_match`, `fsharp_resize_array_pop` / `_index_of` / `_index_of_from`,
`fsharp_float_to_int_raw`, the 19 `fsharp_float_<math>` aliases, `fsharp_future_helper`, and the two
static-string lookups with their tables, inline emitters and test-cps cases. Candidates left in place because
test-cps exercises their inline emitters directly, and removing them takes those tests too:
`fsharp_string_starts_with_lit` / `ends_with_lit` and lower-case forms (`HL.FSharpStringStartsWithLit` /
`EndsWithLit` are never constructed), `fsharp_union_tag`, `fsharp_compact_field_set_smi`,
`fsharp_private_field_set_smi`. The Linear and LowIR passes stay: they run on the typed output.

**Empty list and string index.** `.Head` / `.Tail` of `[]` throw InvalidOperationException,
`List.head` / `List.tail` ArgumentException, with .NET's messages (`listNonEmptyOrThrow`); a list
PATTERN has no test, the match has made it. `s.[i]` out of range throws IndexOutOfRangeException
(`stringCharChecked`, the same one-compare test as an array). Sweep rows `string-bounds`,
`list-empty-head-tail`. Cost, against master, three runs each, medians (machine shared): tokenizeHtml
644 vs 695 runs/s after, tokenizeCss 129 vs 132, textlayout 59.3k vs 62.5k: no loss within noise, though the
check does stop the HL inliner inlining a small `peek` around `s.[i]` (`--dump-hl` of FSharpHtmlParserBench).
Tokenizer checksums are the recorded ones (1806500 / 11352500 at 500 iterations; 3613000 / 22705000 at 1000).

### Status, 2026-11-02 (branch `fcs-text-speed`): text throughput, roadmap step 2

**Throughput** (`throughput.sh`, three runs per leg, medians; both tables in one session of a shared
machine, compare ratios; the four shaper rows moved from 6,000 to 60,000 iterations, so their .NET
leg is warm in the second table and their ratio is not comparable to the 0.5% or 10% above):

| row | before: .NET / typed runs/s | ratio | after: .NET / typed runs/s | ratio |
|---|---|---:|---|---:|
| boxmodel | 8,086,093 / 8,539,418 | 105.6% | 7,970,733 / 8,530,536 | 107.0% |
| textlayout | 114,280 / 66,357 | 58.1% | 104,861 / 63,624 | 60.7% |
| unicode-mini | 663,548 / 225,061 | 33.9% | 643,528 / 509,385 | 79.2% |
| bidi-ucd-sample | 14,263 / 3,734 | 26.2% | 14,479 / 4,027 | 27.8% |
| full-stack-smoke | 4,194 / 105 | 2.5% | 3,828 / 1,086 | 28.4% |
| shaper-parse-tiny | 54,144 / 5,135 | 9.5% | 102,764 / 65,750 | 64.0% |
| shaper-parse-tiny-mask | 53,089 / 5,033 | 9.5% | 100,640 / 66,761 | 66.3% |
| shaper-loose-parse | 54,895 / 5,143 | 9.4% | 98,219 / 64,939 | 66.1% |
| shaper-loose-failures | 53,834 / 4,876 | 9.1% | 101,209 / 64,658 | 63.9% |
| shaper-loose-api-probe | 3,595,160 / 3,953,793 | 110.0% | 3,432,550 / 3,756,997 | 109.5% |
| opentype-full-smoke | 79,977 / 16,381 | 20.5% | 66,522 / 18,960 | 28.5% |
| opentype-font-load | 918,483 / 124,797 | 13.6% | 845,562 / 145,640 | 17.2% |
| opentype-binary-reader | 36,003,929 / 8,014,766 | 22.3% | 32,637,509 / 7,805,894 | 23.9% |
| tokenizeHtml | 1,000 / 678 | 67.8% | 948 / 707 | 74.6% |
| tokenizeCss | 166 / 130 | 78.6% | 161 / 125 | 77.8% |

**Why full-stack-smoke was at 2.4%.** The shaper's caches. The row's parts were far higher because
each part runs one smoke with few distinct keys; the full stack adds a key per iteration:
`pipelineFontCache`, `featureCache` and `layoutCache` are Dictionaries, each `Dictionary` lookup was a
scan of every entry from the end, through a builtin call per entry, and `PhysicalHash` was a scan of
every object ever hashed. The row's time grew with the square of the iteration count (`typed` was 28 s
at 3,000 iterations, 2.7 s now). With hash tables it is linear, and it sits with its slowest part, bidi.

**Hash tables** (TypedLower, HASH TABLES). A `Dictionary` or `HashSet` is a cell over entries in slot
order and a bucket array of chains; an entry is a record that reads as a (key, value) tuple. Enumeration
order is .NET's: slots in order, a removed entry's slot taken, last removed first, by the next addition.
New on the way: `Remove`, `.Keys`, `.Values`, foreach over a Dictionary, `Add` of a present key and the
indexer on a missing key throw as in .NET. A float key is equal to itself when nan and -0.0 is 0.0
(Double.Equals). `structuralHash` is generated from the shape, as equality is. A value with no structural
hash (a class instance) hashes by identity, so it stays usable as a key. A bucket is chosen by
multiplying by the golden ratio: an int key is its own hash, and a power-of-two table on the low bits
would pile up multiples of 4096. Not matched: a null key does not throw; changing a collection while
enumerating it does not throw (enumeration runs over a list snapshot). Limit: a compact array holds 65534
elements, so buckets stop at 2^15 and chains lengthen past that (about 3 at 10^5 entries, 30 at 10^6).

**PhysicalHash** is that table keyed on the reference. The collector moves keys, so the first lookup
after a collection (`fsharp_gc_count` differs from the stamp) takes each entry's hash again and rebuilds
the buckets; the pass repeats if a collection overtakes it. It still holds what it was asked about
strongly, for the life of the process; a weak table needs collector support and was not done.

**Set and Map** (TypedLower, SETS AND MAPS) are AVL trees as in FSharp.Core: `TypedSetValue` is a new
shape, a node carries its size, add and remove copy one path. Everything that walks the elements walks
the sorted list `treeToList` builds, which equality, comparison and hashing need anyway (equal trees can
differ in shape). A tree or hash table widened to `seq` converts at the Coerce, because a value of static
type seq is a cons list. `Map.find` of a missing key throws. Rows: 30,000-element Set and Map.

**Unicode lookups.** 72% of unicode-mini was the UCD builtins. Why each lookup rescanned the directory:
the tag is a constant in the builtin, but the offset depends on the ucd.dat the process loaded, and the
builtins were written against that file alone, so nothing resolved a tag once. The tag's directory
position is now taken when the builtin is defined and checked against the directory at each call (two
loads and a compare, a scan only if the file differs), which stays correct with a stale snapshot. The
lookups are registered no-safepoint (`defineBuiltinsNoGc`): they read pinned tables and allocate nothing,
so a call needs no root frame. Both are in the runtime, so they apply to every caller of every property.

**Higher-order emitters on arrays.** `Array.exists`, `tryFind`, `tryFindIndex`, `tryPick`, `fold`, `iter`
built a cons list of the whole array first, on every call. `sourceCursor` walks an array or ResizeArray
by index. String equality is a generated function: the same reference, a null or a different length
answer without the runtime call.

**`environment-default`.** Stopwatch is a cell over the host clock (millisecond resolution; ticks in
nanoseconds, this platform's `Stopwatch.Frequency`). After it the row needed
`Environment.GetEnvironmentVariable`: the environment does not cross the VM boundary, so every variable
reads as unset. That differs from .NET for a variable that is set; it is a decision, not a gap.

**Where the time goes now** (`tools/sprof.c`). bidi-ucd-sample is flat apart from 12.7% in
`arr_alloc_empty_capacity`, one runtime call per `ResizeArray()` (capacity 4, filled with holes); an inline
allocation is the lead, and it touches the shared lowering of `fsharp_resize_array_new`. Every
`ResizeArray` read is a call to `arr_get_index`, the same class as the push that was fixed earlier (2.5%
here). opentype-binary-reader: 24% `Ascii.stringFromBytes` (`Array.init`, then `String(char[])`), 19%
`fsharp_string_from_char_array`, 13% collector and managed: an object, an array and a string per
iteration, against .NET's 30 ns; nothing general found short of inline allocation.

**GC.** The collections rows found two classes of collector bug, both general:

- A raw integer stored into a slot with the REFERENCE field store (`fsharp_private_field_set_unchecked`)
  makes the backend treat the value, and every argument it came from, as a reference; the collector
  then rewrites keys like 0, 7, 14 when they equal the offset of a young object. Hash-table slots
  are read and written with the getter and setter their root bit selects (`slotBitsOf` /
  `slotSetOf`). The same pattern exists, untouched, in the UCD resource stream cell
  (`lowerUcdResourceStreamRead`, `fsharpPackedFieldSet stream 0L`).
- Under `JS_GC_STRESS=65536 JS_GC_POISON=2` the new row `recursive-capture-self-call` faults with a
  stale heap access in the closure-converted `go` of `languageRangeMatches` (a recursive closure that
  captures a BOXED local). A closure capturing a scalar or a parameter does not fault (probe
  `R.fs`). Before this branch that path returned garbage anyway (the double box below). NOT FIXED.

**Silent miscompile fixed: a captured local boxed twice** (`compiler/IR/ClosureConvert.fs`). In a chain
of sibling terms, the TLetRec that makes a captured, mutated local a box hoists one allocation to the
chain's start and rewrites the earlier siblings; the sibling that introduced the box kept its first-
pass form, which allocated the box again from the variable's unboxed value. The closure read the
second box, which the stored value never reached. It hit any local recursive function that is
closure-converted (a non-tail self-call and a capture) and captures a local bound to something with
control flow (`Array.init`, `Split`): render-fixes' CSS language-range matcher `star`. Integer
reductions with parameter captures did not reproduce it; one with `let tags = Array.init ...` does.
The tail-call analysis next to it is now position-aware (a call on the left of a TSeqTerm, in a loop
body or in a protected body is not a tail call). Sweep row `recursive-capture-self-call`.

**`DomNode`.** The front-end refused any record compiled as `DomNode` as the experiment's shared DOM
record; it is that record only by full type name now. Sweep row `record-named-domnode`.

**The layout engine on the typed leg** (`render:flexCacheBench`). Supported on the way: `Dictionary`/
`HashSet` constructors with a comparer that is the table's own equality (`HashIdentity.Reference` for
a reference key, `StringComparer.Ordinal` for a string key), `Environment.GetEnvironmentVariable`
(unset, see above), `Stopwatch` with `GetTimestamp` and `Frequency`, the `StringBuilder` indexer and
length (`sb.Length` was the number of appended PARTS: a silent wrong answer), `Option.forall` /
`exists` / `iter` / `filter` / `count`, `String.replicate`, `Seq.max` / `min` over any sequence,
`Array.contains` / `Seq.contains` (routed as `List.contains`, which takes only lists), `int s` /
`float s` of a string, and a type variable instantiated by name when FCS hands out another object
than the function's own generic parameter (`ParserCombinators.expect`). Sweep row `render-surface`.
The row is still refused; `JS_FSHARP_TYPED_COLLECT_GAPS=1` lists what is left (45 sites):
`String.TrimEnd` / `TrimStart` / `Trim` with characters (26), `Byte.Parse` with a number style (6),
`String.Equals` instance (3), `String.map`, `StringBuilder.Append` overload, `String.Insert` / `Remove`,
`String.IndexOf` overload, `String.EndsWith` with a comparison, `SortedSet`, and two calls into
`Rbt.Bidi`, which the engine takes as a package: its sources are not in the row's compilation, and
adding them next to the package assembly would define its types twice.

**Shared files changed** (each named in its commit): `compiler/IR/ClosureConvert.fs` (the double box,
the tail-call positions); `js/Runtime/BuiltinRegistry.fs` (`defineBuiltinsNoGc`: a raw-memory group
recorded as no-GC); `js/Runtime/Builtins.fs` (`gcMinorCountAddr`). Everything else is in the F# pack
(`js/FSharpRuntime`, `compiler/FSharp/FSharpBuiltinFacts.fs`) and the experiment.

**Gates** (rebased onto master 47d0527f, tip 6139f8d9, each through `tools/heavy.sh`): `sweep.sh`
rows=180 green=178 typed-FAIL=2 WRONG=0 (`regex-replace`, refused on purpose, and `render:flexCacheBench`,
above); `repr-table.sh` ok=304; `check-fsharp-text-matrix.sh` 11 rows equal .NET; the `--check-fsharp-*`
suites pass; test-cps exit 0; `--test` sim 271/271, chrome 51/51, dom-fixture 10/13, storage 44/44,
jsruntime 434/436; `--suspend-conformance-test` total=857 pass=813 xfail=44. Under
`JS_GC_STRESS=65536 JS_GC_POISON=1`: collections 17/17, exact 19/19, repr 38/38, constructs 15/16
(`recursive-capture-self-call`, above); collections 16/16 at 4096 before the rebase. Throughput after
the rebase, same script, ratios within noise of the second table above (unicode-mini 76.0%, full-stack
28.8%, shaper rows 60.6-68.9%, opentype-binary-reader 27.5%).


### Status, 2026-11-02, backend scaling (branch `fcs-text-speed`): render:flexCacheBench

**Measured on the whole layout engine** (render:flexCacheBench, 1011 functions), with the bidi
package compiled from source. Before: closure conversion 609 s, then "Stack overflow." in
`CpsOptimize.cleanupExprs` on the 1 GB compile thread. After: closure conversion 13 s, total
compile 119 s (CPS passes and SSA 53 s, codegen 46 s), and the row runs with .NET's checksum
(1148347339272503033, 190 runs/s).

- `cleanupExprs` runs on a trampoline (explicit continuations), so its stack depth no longer depends
  on the size of a function. Output hashes identical.
- Closure conversion: `Set.difference` walks its second set (the large one here), so the free-variable
  walk was quadratic in the length of a body; the sibling pre-replacement rewrote the rest of a function
  at every nested local function; and the per-group analyses of the whole remaining body were recomputed
  at every nesting level. Now: a linear `setMinus`, untouched terms returned as they are, analyses
  memoized per term. Output hashes identical.
- The structural hash of a record or tuple held 2^n copies of its first field's hash (`hashCombine` used
  its accumulator twice): 300 000 nodes for 18 fields, which overflowed the stack of the F# linear pass
  `optimizeLinearFSharpAggregates`. The accumulator is let-bound. That pass, and the other recursive
  passes after CPS, still recurse once per node; no row reaches their limit now.

**Why the sweep row still refuses.** On master the engine also references Rbt.Renderer 0.1.4, which ships
no sources and depends on all of the rbt-text Core packages. Its assembly names their types by assembly,
so those packages cannot be compiled from source in the same compilation (FS0074 on RendererBackend.fs).
ProjectResolve now keeps every package an assembly-only package depends on as an assembly, and so
`Rbt.Bidi.Algorithm.resolveWith` has no body for the typed lowering. The way out is a design decision:
compile such packages as separate units checked against the same assemblies and link their bodies by
symbol (not by declaration site, which TopKey uses today), or take the renderer's text types out of the
engine's VM corpus.

### Status, 2026-11-02, second round (branch `fcs-text-speed`): GC, package sources, the layout engine

**The closure fault under GC stress, fixed.** Trap mode (`JS_GC_POISON=2`) put the stale access in the
closure-converted `go` of `languageRangeMatches`: its capture slot held a pointer into the evacuated
space. The parameter-root inference of LowCodeGen did not count the value of a 32-bit `HeapStore` as a
reference use, so a parameter whose only use was to be captured was no root across the allocations
before `make_closure`, and the closure captured its copy from before a collection. A 32-bit heap-node
store puts a JS value in a traced slot (a capture, a box), so its value is a reference by use now
(`JS_GC_HEAPSTORE_VALUE_REFS=0` switches it off). The UCD resource stream's raw position is read and
written with the raw field accesses. `sweep.sh`: a row with `stress` in a fifth column runs its typed
leg again under `JS_GC_STRESS=65536 JS_GC_POISON=1`; seven rows are marked, the closure row among them.

**Package sources** (ProjectResolve, PACKAGE SOURCES). The VM compilation takes a referenced Rbt.*
package that ships its sources (the rbt-text Core packages, under `fable/`) from them, as ordinary .NET
F# (FABLE_COMPILER is not defined), and drops its assembly: the project's restore output
(project.assets.json) gives its direct packages; `package:<Id>` inputs use this application's .deps.json.
The engine references `Rbt.Bidi.Core` instead of `Rbt.Bidi` (same modules; `Rbt.Bidi` ships no sources).
The text rows read `package:Rbt.Text.Engine`, `package:Rbt.Shaper.Core`, `package:Rbt.OpenType.Core`: no
sibling checkout is needed; the text matrix is 11 rows equal to .NET on them.

**The layout engine on the typed leg** (`render:flexCacheBench`). The remaining refusals are supported:
Trim / TrimStart / TrimEnd with characters, the String instance Equals, StartsWith / EndsWith / IndexOf
with a StringComparison, Insert / Remove, String.map, integer Parse with NumberStyles, StringBuilder
Append(char, n) and Append(s, start, count), SortedSet (a cell over a Set's tree), user-defined
equality and hash ([<CustomEquality>]: the type's Equals and GetHashCode are called; the `:? T` test of
the Equals argument is decided because the lowering only passes a T, KNOWN ARGUMENT TYPES), and
HashCode.Combine / RuntimeHelpers.GetHashCode. Sweep row `string-overloads`. HighLang's semantic
validation formatted a path and a `%A` node name for every node; on the whole engine it did not finish in
20 minutes, now about a minute (formatted only for a warning). It then refused, correctly, the
JavaScript-domain array accessors the F# lowering used for String.Split results; they use the F# names.
The row now gets through the front-end and validation and stops with a STACK OVERFLOW in the CPS
optimizer (`CpsOptimize.cleanupExprs`, the recursive `go`), on its 1 GB compile thread: the next blocker.

**bidi.** `ResizeArray()` is the inline allocation of `[]` (LetJsNewArray) instead of a runtime call
(12.7% of bidi; it is gone from the profile), and an element read is a no-safepoint builtin. The
ratios move with the machine's load more than with this: one session gave bidi-ucd-sample 35.3%,
textlayout 73.6%, full-stack-smoke 32.4%; the gate run on the rebased tip 30.3%, 60.6%, 29.7% (the .NET
leg of textlayout ran at 60.6k and at 96.7k runs/s in the two). Bidi is still under 40%; its profile is
flat now (resize-array reads 2.7%, compact-array allocation 3.3%).

**Gates** (rebased onto master e539dc28): `sweep.sh` rows=189 green=187 typed-FAIL=2 WRONG=0
(`regex-replace`, refused on purpose; `render:flexCacheBench`, above; the seven `[gc-stress]` rows green);
`repr-table.sh` ok=304; text matrix 11 rows equal .NET (package sources); the `--check-fsharp-*` suites
pass; test-cps exit 0; `--test` sim 275/275, chrome 51/51, dom-fixture 10/13, storage 44/44, jsruntime
434/436; `--suspend-conformance-test` total=861 pass=817 xfail=44; exact and repr green under
`JS_GC_STRESS=65536 JS_GC_POISON=1`. Throughput (same script): boxmodel 103%, unicode-mini 75%, shaper
rows 64-68%, opentype-full-smoke 34%, opentype-font-load 19%, opentype-binary-reader 24%, tokenizeHtml
75%, tokenizeCss 86%.

**Shared files this round:** compiler/CodeGen/LowCodeGen.fs (the heap-store rule and its switch),
compiler/IR/HighLang.fs (validateSemantics), compiler/IR/LowerToLowIR.fs (one line, ResizeArray
construction).

## Scope: what dies

| Bucket | Lines |
|---|---:|
| (a) untyped-AST plumbing + lowering skeleton | ~10–11k |
| (b) hand-rolled type/shape inference | ~6,000 |
| (c) name-based identity gates (+3–4k shadow tests downstream) | ~3,500 |
| (d) genuinely reusable (HL helpers, ~8k intrinsic emitter bodies, bench/DOM/CLI harness, Artifact) | ~14k |

**Deleted outright: ~14–15k lines**, and the surviving lowering shrinks structurally (no
expected-shape threading, no arity guessing, no fixpoints). Expected net: Program.fs shrinks by
**well over 20k lines** while *gaining* correctness guarantees.

## Why full migration over the cheap hybrid

The cheap path (keep the untyped lowering; call the checker only to resolve symbol identity and
leaf types) does kill the identity treadmill and binding-level `UnknownValue` collapses — it is
roughly T1+T2 plus range→shape plumbing. But it **cannot reach 70%**: the measured gaps are
*representation* problems on interior expressions (boxed float traffic, tagged SMI fields,
generic dispatch, if-chain matches). Symbol uses type only *identifiers*; every intermediate
expression still flows through the inference fixpoints, so boxing-on-unknown stays, matches stay
sequential, arity stays guessed, and monomorphization stays impossible (symbol uses don't expose
per-use instantiations; `FSharpExpr.Type` does). It also permanently couples two sources of
truth through range-matching glue — a new fragility class replacing the old one.

T1/T2 of the full plan *are* the cheap path's deliverables, so the staged plan captures its
early value while de-risking the rest. Nothing is throwaway if the T1 census surfaces a genuine
blocker.

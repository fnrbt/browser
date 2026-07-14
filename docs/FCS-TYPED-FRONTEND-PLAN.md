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

## Sequenced steps (each independently landable, each checksum-gated)

The oracle already exists and is exactly right: `check-fsharp-text-matrix.sh` runs each row
twice — `--benchmark-dotnet-layout` (real .NET as ground truth) vs
`--benchmark-fsharp-layout-entry-many` (our pipeline) — and hard-fails on `checksum=` mismatch.
The typed front-end slots in as a third leg behind `JS_FSHARP_TYPED_FRONTEND=1`; every step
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
